using PnP.Scanning.Core.ClassicPages.Contracts.Module;
#nullable enable
using System.Runtime.CompilerServices;
using System.Text.Json;
using PnP.Scanning.Core.ClassicPages.Analysis.Audit;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Contracts.Audit;
using PnP.Scanning.Core.ClassicPages.Contracts.List;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Site;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;
using PnP.Scanning.Core.Discovery;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Scanners.WebPartMapping;

namespace PnP.Scanning.Core.ClassicPages.Analysis.Module;

/// <summary>
/// Analyzes detached Classic page evidence one Web at a time using a bounded LRU Web cache and publishes
/// streamed per-Web compatibility report rows in O(threads x 1 Web) memory.
/// </summary>
internal sealed class ClassicPageAnalysisModule : IAnalysisModule, IAnalysisSnapshotPreparation, IAnalysisFinalizer
{
    private const int WebCacheCapacity = 16;
    private const int DiscoveryChunkRowLimit = 1000;
    private const int AuditChunkRowLimit = 500;

    private ClassicStreamingSummary summary = null!;
    private ClassicWebStreaming.ObservationSource snapshotSource = null!;
    private Guid assessmentId;
    private readonly WebPartMappingManager mapping = new();
    private readonly object cacheLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, Lazy<Task<ClassicWebLite>> Task)>> webCache =
        new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, Lazy<Task<ClassicWebLite>> Task)> cacheOrder = new();

    public string ModuleKey => ClassicContentContract.ModuleKey;
    public string RuleVersion => ClassicContentContract.RuleVersion;

    /// <summary>
    /// Validates the selected snapshot one Web at a time and retains only compact scope and audit-chunk metadata.
    /// </summary>
    public async Task PrepareAsync(ISnapshotReader snapshot, CancellationToken cancellationToken)
    {
        SnapshotInfo manifest = await snapshot.OpenAsync(cancellationToken);
        if (manifest.ModuleKey != ModuleKey || manifest.InputVersion != ClassicContentContract.InputVersion)
            throw new NotSupportedException(
                $"Rule '{RuleVersion}' requires '{ClassicContentContract.InputVersion}'; snapshot '{manifest.InputVersion}' is not reinterpreted as the new object contract.");
        assessmentId = manifest.AssessmentId;
        snapshotSource = ClassicWebStreaming.ObservationSource.FromSnapshot(snapshot);
        summary = await ClassicWebStreaming.ValidateAsync(snapshotSource, assessmentId, cancellationToken);
    }

    /// <summary>
    /// Dispatches one saved source kind using lightweight per-Web caching and parses each AspxSource exactly once.
    /// </summary>
    public async Task<AnalysisResult> AnalyzeAsync(
        SourceRecord source,
        VersionedJson parameters,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string kind = CollectionJson.Kind(source);
        if (kind == "FileEnrichment")
        {
            FilePageEvidence input = CollectionJson.Read<FilePageEvidence>(source.Artifact.GetBytes());
            string key = CollectionJson.WebKey(input.SiteUrl, input.WebUrl);
            ClassicWebLite webLite = await GetWebLiteAsync(key, cancellationToken);
            FilePageAnalysis output = FilePageProjection.Analyze(
                assessmentId,
                webLite.Web,
                webLite.FileCandidates[key + "|" + input.DiscoveryKey],
                input,
                summary.Scope.Options,
                mapping);
            AnalysisOutcome outcome = FileOutcome(output);
            return new AnalysisResult(
                source.ObservationId,
                outcome,
                output.Error ?? output.Discovery?.AssessmentStatus ?? "Analyzed",
                VersionedJson.From(new { kind, output }));
        }

        if (kind == "ListItems")
        {
            ListItemBatch input = CollectionJson.Read<ListItemBatch>(source.Artifact.GetBytes());
            string key = CollectionJson.WebKey(input.SiteUrl, input.WebUrl);
            ClassicWebLite webLite = await GetWebLiteAsync(key, cancellationToken);
            ClassicPageRow?[] pages = input.Items.Select(item =>
                    ListItemPageProjection.Analyze(assessmentId, input, item, webLite.Web, summary.Scope.Options))
                .ToArray();
            return new AnalysisResult(
                source.ObservationId,
                input.State.Succeeded ? AnalysisOutcome.Analyzed : AnalysisOutcome.Unknown,
                input.State.Error ?? input.State.Status,
                VersionedJson.From(new { kind, pages }));
        }

        if (kind == "FileInventory")
        {
            WebFileInventory input = CollectionJson.Read<WebFileInventory>(source.Artifact.GetBytes());
            string key = CollectionJson.WebKey(input.SiteUrl, input.WebUrl);
            Dictionary<(Guid Site, Guid File), PhysicalFileFacts> webFiles =
                await ClassicWebStreaming.LoadWebFilesWithAspxAsync(
                    snapshotSource,
                    key,
                    input,
                    assessmentId,
                    cancellationToken);
            Dictionary<string, string> parsedAspx = new(StringComparer.Ordinal);
            foreach (PhysicalFileFacts file in webFiles.Values)
                if (file.AspxEvidenceJson != null)
                    parsedAspx[file.SiteCollectionId.ToString("D") + "|" + file.FileUniqueId.ToString("D")] =
                        file.AspxEvidenceJson;
            PhysicalFileAnalysis[] files = (input.Files ?? []).Select(file => PhysicalFileAnalysisRules.Analyze(
                    webFiles[(file.SiteCollectionId, file.FileUniqueId)]))
                .ToArray();
            var coverage = input.Evidence
                .Where(row => row.RowType is DiscoveryRowType.Scope or DiscoveryRowType.Gap)
                .Select(row => (RowType: row.RowType.ToString(), row.DiscoveryStatus))
                .Distinct()
                .OrderBy(item => item.RowType, StringComparer.Ordinal)
                .ThenBy(item => item.DiscoveryStatus, StringComparer.Ordinal)
                .Select(item => new { item.RowType, item.DiscoveryStatus })
                .ToArray();
            // The shared rule decides, as for the report warning and the Summary: a lookup of metadata only, a
            // listing the second listing recovered and a refusal a reviewed rule expects are no gap.
            bool incomplete = CoverageGapRules.AnyGap(input.Evidence);
            // A page the classifier cannot place leaves the files of the web not all assessed too. The result names
            // each such page and why, instead of the words of a web whose files were all classified.
            UnclassifiedPages.Entry[] unclassified = files
                .Where(file => UnclassifiedPages.IsUnclassified(file.Classification))
                .Select(file =>
                {
                    PhysicalFileFacts facts = webFiles[(file.SiteCollectionId, file.FileUniqueId)];
                    return new UnclassifiedPages.Entry(
                        facts.ServerRelativeUrl,
                        file.Classification!.Reason,
                        UnclassifiedPages.Handler(facts.AspxEvidenceJson),
                        UnclassifiedPages.SourceReadState(facts.AspxEvidenceJson));
                })
                .ToArray();
            string reason = incomplete
                ? "Discovery coverage includes incomplete acquisition evidence." +
                  (unclassified.Length > 0 ? " " + UnclassifiedPages.Describe(unclassified) : "")
                : unclassified.Length > 0
                    ? UnclassifiedPages.Describe(unclassified)
                    : "Physical file facts classified independently of page admission.";
            return new AnalysisResult(
                source.ObservationId,
                incomplete || unclassified.Length > 0 ? AnalysisOutcome.Unknown : AnalysisOutcome.Analyzed,
                reason,
                VersionedJson.From(new { kind, files, coverage, parsedAspx }));
        }

        if (kind == "AuditPage")
        {
            ClassicPageAuditPageSource input =
                CollectionJson.Read<ClassicPageAuditPageSource>(source.Artifact.GetBytes());
            bool complete = summary.AuditChunks[input.Chunk].Status == "succeeded";
            ClassicAuditPageStats[] output = complete ? ClassicPageAuditAnalysis.Parse(input.Body) : [];
            return new AnalysisResult(
                source.ObservationId,
                complete ? AnalysisOutcome.Analyzed : AnalysisOutcome.Unknown,
                complete
                    ? "Audit events reduced using pinned chunk coverage."
                    : "Audit chunk acquisition is incomplete.",
                VersionedJson.From(new { kind, input.Chunk, output }));
        }

        bool success = source.AcquisitionStatus == AcquisitionStatus.Complete;
        return new AnalysisResult(
            source.ObservationId,
            success ? AnalysisOutcome.NotApplicable : AnalysisOutcome.Unknown,
            source.AcquisitionError ?? (success ? "Source evidence retained" : source.AcquisitionStatus.ToString()),
            VersionedJson.From(new { kind }));
    }

    /// <summary>
    /// Streams per-Web compatibility rows, chunked audit rows, and scope/coverage metadata into the atomic
    /// publication transaction without ever materializing a tenant-wide payload in memory.
    /// </summary>
    public async Task FinalizeAsync(
        ISnapshotReader snapshot,
        IAnalysisResultReader results,
        IAnalysisReportWriter reports,
        VersionedJson parameters,
        CancellationToken token)
    {
        ClearCache();
        ClassicWebStreaming.ObservationSource source = ClassicWebStreaming.ObservationSource.FromSnapshot(snapshot);
        await reports.PublishStreamingAsync(StreamReportRowsAsync(source, results, token), token);
    }

    private async IAsyncEnumerable<AnalysisReportRow> StreamReportRowsAsync(
        ClassicWebStreaming.ObservationSource source,
        IAnalysisResultReader results,
        [EnumeratorCancellation] CancellationToken token)
    {
        ClassicCollectionScope scope = summary.Scope;
        DiscoveryEvidenceRules.CoverageAccumulator coverage = new();

        // Build scope-level discovery rows (site selection, site enumeration, site evidence) and feed CoverageAccumulator
        // strictly in (SiteUrl, WebUrl) order so site-level and web-level gaps for each site are tallied consecutively
        // in O(1 Web / 1 Site) memory.
        Dictionary<(string, string, string RecordKey), DiscoveryEvidence> scopeDiscoveries = [];
        List<DiscoveryEvidence> assessmentLevelRows = [];
        Dictionary<string, List<DiscoveryEvidence>> siteLevelRows = new(StringComparer.OrdinalIgnoreCase);

        void TrackScopeRow(DiscoveryEvidence row)
        {
            scopeDiscoveries[(row.SiteUrl ?? "", row.WebUrl ?? "", row.RecordKey)] = row;
            if (string.IsNullOrEmpty(row.SiteUrl))
            {
                assessmentLevelRows.Add(row);
            }
            else
            {
                string key = row.SiteUrl.TrimEnd('/');
                if (!siteLevelRows.TryGetValue(key, out List<DiscoveryEvidence>? list))
                {
                    list = [];
                    siteLevelRows[key] = list;
                }

                list.Add(row);
            }
        }

        foreach (DiscoveryEvidence row in scope.Evidence) TrackScopeRow(row);
        foreach (SiteCollectionScope site in scope.SiteCollections)
        {
            foreach (DiscoveryEvidence row in site.Evidence ?? []) TrackScopeRow(row);
            DiscoveryEvidence siteRow = new()
            {
                ScanId = assessmentId,
                SiteUrl = site.SiteUrl,
                WebUrl = "",
                RecordKey = "assessment:webs:" + DiscoveryHash.Of(site.SiteUrl),
                RowType = DiscoveryRowType.Scope,
                ScopeType = "SiteCollection",
                Url = site.SiteUrl,
                ObservationMethod = "EnumerateWebs",
                DiscoveryStatus = site.State.Status,
                ErrorDetail = site.State.Error,
                ExpectedChildCount = site.State.Succeeded ? site.Webs.Length : null,
                ObservedChildCount = site.State.Succeeded ? site.Webs.Length : null,
                ObservedAtUtc = scope.AuditWindowEnd,
            };
            TrackScopeRow(siteRow);
        }

        foreach (DiscoveryEvidence row in assessmentLevelRows) coverage.Add(row);
        coverage.FlushCurrentWeb();

        // Stream sites and their Webs in deterministic SiteUrl -> WebUrl UTF-8 binary order matching SQLite ORDER BY SiteUrl.
        var orderedSites = scope.SiteCollections
            .GroupBy(site => site.SiteUrl.TrimEnd('/'), StringComparer.OrdinalIgnoreCase)
            .Select(group => (
                SiteKey: group.Key,
                SortSite: group.Select(s => s.SiteUrl).Min(AnalysisReportDigest.Utf8Ordinal)!,
                Webs: group.SelectMany(site => site.Webs)
                    .Select(web => (Site: web.SiteCollectionUrl, Web: web.WebUrl,
                        Key: CollectionJson.WebKey(web.SiteCollectionUrl, web.WebUrl)))
                    .OrderBy(item => item.Site, AnalysisReportDigest.Utf8Ordinal)
                    .ThenBy(item => item.Web, AnalysisReportDigest.Utf8Ordinal)
                    .ToArray()))
            .OrderBy(item => item.SortSite, AnalysisReportDigest.Utf8Ordinal)
            .ToArray();

        HashSet<string> emittedSiteKeys = new(StringComparer.OrdinalIgnoreCase);
        int webOrdinal = 0;
        int discoveryGlobalOrdinal = 0;
        foreach (var siteGroup in orderedSites)
        {
            emittedSiteKeys.Add(siteGroup.SiteKey);
            if (siteLevelRows.TryGetValue(siteGroup.SiteKey, out List<DiscoveryEvidence>? siteRows))
            {
                foreach (DiscoveryEvidence row in siteRows) coverage.Add(row);
                coverage.FlushCurrentWeb();
            }

            foreach (var webItem in siteGroup.Webs)
            {
                Dictionary<(Guid Site, Guid File), string>? preResolvedAspx =
                    await ReadPreResolvedAspxAsync(results, webItem.Key, token);
                ClassicWebContext webCtx = await ClassicWebStreaming.LoadWebContextAsync(
                    source,
                    webItem.Key,
                    assessmentId,
                    resolveAspxSources: preResolvedAspx == null,
                    token,
                    preResolvedAspx);
                (AnalysisReportRow webRow, DiscoveryEvidence[] nonPageDiscoveries) =
                    await BuildWebReportRowsAsync(webCtx, webOrdinal++, scope, results, coverage, token);
                yield return webRow;

                int chunkOrdinal = 0;
                for (int offset = 0; offset < nonPageDiscoveries.Length; offset += DiscoveryChunkRowLimit)
                {
                    int count = Math.Min(DiscoveryChunkRowLimit, nonPageDiscoveries.Length - offset);
                    DiscoveryEvidence[] slice = new DiscoveryEvidence[count];
                    Array.Copy(nonPageDiscoveries, offset, slice, 0, count);
                    yield return ClassicCompatibility.CreateDiscoveryChunkReportRow(
                        webItem.Key,
                        chunkOrdinal++,
                        discoveryGlobalOrdinal++,
                        slice);
                }
            }
        }

        // Feed any remaining site-level discovery rows whose site had no SiteCollectionScope entry.
        foreach (KeyValuePair<string, List<DiscoveryEvidence>> remaining in siteLevelRows
                     .Where(pair => !emittedSiteKeys.Contains(pair.Key))
                     .OrderBy(pair => pair.Key, AnalysisReportDigest.Utf8Ordinal))
        {
            foreach (DiscoveryEvidence row in remaining.Value) coverage.Add(row);
            coverage.FlushCurrentWeb();
        }

        // Stream AuditPage results in bounded chunks so audit data never builds one giant JSON string.
        List<ClassicAuditPageStats> auditBuffer = new(AuditChunkRowLimit);
        int auditOrdinal = 0;
        await foreach (AnalysisResult result in results.StreamByIdentityPrefixAsync("AuditPage:", token))
        {
            using JsonDocument doc = JsonDocument.Parse(result.Payload.Json);
            JsonElement value = doc.RootElement.GetProperty("value");
            if (value.GetProperty("kind").GetString() != "AuditPage") continue;
            ClassicAuditPageStats[]? stats = value.GetProperty("output").Deserialize<ClassicAuditPageStats[]>();
            if (stats == null || stats.Length == 0) continue;
            foreach (ClassicAuditPageStats stat in stats)
            {
                auditBuffer.Add(stat);
                if (auditBuffer.Count >= AuditChunkRowLimit)
                {
                    yield return ClassicCompatibility.CreateAuditReportRow(auditOrdinal++, auditBuffer.ToArray());
                    auditBuffer.Clear();
                }
            }
        }

        if (auditBuffer.Count > 0)
        {
            yield return ClassicCompatibility.CreateAuditReportRow(auditOrdinal++, auditBuffer.ToArray());
            auditBuffer.Clear();
        }

        // Emit finalized scope & coverage row once all Webs have contributed to CoverageAccumulator.
        DiscoveryEvidence summaryRow = coverage.Build(assessmentId, scope.AuditWindowEnd);
        scopeDiscoveries[("", "", summaryRow.RecordKey)] = summaryRow;
        DiscoveryEvidence[] orderedScopeDiscovery = scopeDiscoveries.Values
            .OrderBy(x => x.SiteUrl, StringComparer.Ordinal)
            .ThenBy(x => x.WebUrl, StringComparer.Ordinal)
            .ThenBy(x => x.RecordKey, StringComparer.Ordinal)
            .ToArray();
        yield return ClassicCompatibility.CreateScopeReportRow(
            scope,
            orderedScopeDiscovery,
            summary.AuditChunkObservationIds);
    }

    /// <summary>Reads compact already-parsed ASPX evidence from the Web's FileInventory AnalysisResult so AspxSource is never reparsed.</summary>
    private static async Task<Dictionary<(Guid Site, Guid File), string>?> ReadPreResolvedAspxAsync(
        IAnalysisResultReader results,
        string webKey,
        CancellationToken token)
    {
        await foreach (AnalysisResult result in results.StreamByIdentityPrefixAsync("FileInventory:" + webKey, token))
        {
            using JsonDocument doc = JsonDocument.Parse(result.Payload.Json);
            JsonElement value = doc.RootElement.GetProperty("value");
            if (value.GetProperty("kind").GetString() != "FileInventory" ||
                !value.TryGetProperty("parsedAspx", out JsonElement parsed) ||
                parsed.ValueKind != JsonValueKind.Object)
                continue;
            Dictionary<(Guid Site, Guid File), string> map = [];
            foreach (JsonProperty prop in parsed.EnumerateObject())
            {
                int sep = prop.Name.IndexOf('|');
                if (sep > 0 &&
                    Guid.TryParse(prop.Name.AsSpan(0, sep), out Guid siteId) &&
                    Guid.TryParse(prop.Name.AsSpan(sep + 1), out Guid fileId) &&
                    prop.Value.GetString() is string json)
                    map[(siteId, fileId)] = json;
            }

            return map;
        }

        return null;
    }

    private async Task<(AnalysisReportRow WebRow, DiscoveryEvidence[] NonPageDiscoveries)> BuildWebReportRowsAsync(
        ClassicWebContext webCtx,
        int ordinal,
        ClassicCollectionScope scope,
        IAnalysisResultReader results,
        DiscoveryEvidenceRules.CoverageAccumulator coverage,
        CancellationToken token)
    {
        List<ClassicPageRow> pageCandidates = [];
        List<ClassicPageWebPartRow> parts = [];
        Dictionary<(string, string, string RecordKey), DiscoveryEvidence> discoveries = webCtx.Evidence
            .ToDictionary(row => (row.SiteUrl ?? "", row.WebUrl ?? "", row.RecordKey));

        await foreach (AnalysisResult result in results.StreamByIdentityPrefixAsync(
                           "FileEnrichment:" + webCtx.WebKey + "|",
                           token))
        {
            using JsonDocument doc = JsonDocument.Parse(result.Payload.Json);
            JsonElement value = doc.RootElement.GetProperty("value");
            if (value.GetProperty("kind").GetString() != "FileEnrichment") continue;
            FilePageAnalysis output = value.GetProperty("output").Deserialize<FilePageAnalysis>()!;
            if (output.Page != null) pageCandidates.Add(output.Page);
            parts.AddRange(output.Parts);
            if (output.Discovery != null)
            {
                DiscoveryEvidence row = output.Discovery;
                discoveries[(row.SiteUrl, row.WebUrl, row.RecordKey)] = row;
            }
        }

        await foreach (AnalysisResult result in results.StreamByIdentityPrefixAsync(
                           "ListItems:" + webCtx.WebKey + "|",
                           token))
        {
            using JsonDocument doc = JsonDocument.Parse(result.Payload.Json);
            JsonElement value = doc.RootElement.GetProperty("value");
            if (value.GetProperty("kind").GetString() != "ListItems") continue;
            foreach (JsonElement page in value.GetProperty("pages").EnumerateArray())
            {
                if (page.ValueKind == JsonValueKind.Null) continue;
                pageCandidates.Add(page.Deserialize<ClassicPageRow>()!);
            }
        }

        if (!webCtx.Web.State.Succeeded)
        {
            DiscoveryEvidence failedWeb = new()
            {
                ScanId = assessmentId,
                SiteUrl = webCtx.Web.SiteUrl,
                WebUrl = webCtx.Web.WebUrl,
                RecordKey = "assessment:web:" + DiscoveryHash.Of(webCtx.Web.SiteUrl, webCtx.Web.WebUrl),
                RowType = DiscoveryRowType.Scope,
                ScopeType = "Web",
                Url = webCtx.Web.SiteUrl.TrimEnd('/') + webCtx.Web.WebUrl,
                DiscoveryStatus = webCtx.Web.State.Status,
                ErrorDetail = webCtx.Web.State.Error,
                ObservationMethod = "WebMetadata",
                ObservedAtUtc = scope.AuditWindowEnd,
            };
            discoveries[(failedWeb.SiteUrl, failedWeb.WebUrl, failedWeb.RecordKey)] = failedWeb;
        }

        AddWebItemAcquisitionEvidence(webCtx, scope, discoveries);
        foreach (DiscoveryEvidence row in discoveries.Values) coverage.Add(row);
        coverage.FlushCurrentWeb();

        ClassicPageRow[] pages = PageContentProjection.BuildForWeb(
            assessmentId,
            scope.Options,
            webCtx.Web,
            webCtx.Files,
            pageCandidates);
        ClassicPageWebPartRow[] orderedParts = parts
            .OrderBy(x => x.SiteUrl, StringComparer.Ordinal)
            .ThenBy(x => x.WebUrl, StringComparer.Ordinal)
            .ThenBy(x => x.PageUrl, StringComparer.Ordinal)
            .ThenBy(x => x.WebPartIndex)
            .ToArray();
        DiscoveryEvidence[] pageDiscoveries = discoveries.Values
            .Where(x => x.RowType == DiscoveryRowType.Page)
            .OrderBy(x => x.SiteUrl, StringComparer.Ordinal)
            .ThenBy(x => x.WebUrl, StringComparer.Ordinal)
            .ThenBy(x => x.RecordKey, StringComparer.Ordinal)
            .ToArray();
        DiscoveryEvidence[] nonPageDiscoveries = discoveries.Values
            .Where(x => x.RowType != DiscoveryRowType.Page)
            .OrderBy(x => x.SiteUrl, StringComparer.Ordinal)
            .ThenBy(x => x.WebUrl, StringComparer.Ordinal)
            .ThenBy(x => x.RecordKey, StringComparer.Ordinal)
            .ToArray();
        PhysicalFileFacts[] orderedFiles = webCtx.Files.Values
            .OrderBy(x => x.SiteCollectionId)
            .ThenBy(x => x.FileUniqueId)
            .ToArray();

        AnalysisReportRow webRow = ClassicCompatibility.CreateWebReportRow(
            webCtx.WebKey,
            ordinal,
            webCtx.Web,
            pages,
            orderedParts,
            pageDiscoveries,
            orderedFiles,
            webCtx.Components);
        return (webRow, nonPageDiscoveries);
    }

    private void AddWebItemAcquisitionEvidence(
        ClassicWebContext webCtx,
        ClassicCollectionScope scope,
        Dictionary<(string Site, string Web, string RecordKey), DiscoveryEvidence> evidence)
    {
        void Add(string recordKey, Guid? listId, Contracts.Shared.SourceReadState state, string stage)
        {
            DiscoveryEvidence row = new()
            {
                ScanId = assessmentId,
                SiteUrl = webCtx.Web.SiteUrl,
                WebUrl = webCtx.Web.WebUrl,
                RecordKey = recordKey,
                SiteCollectionId = webCtx.Web.SiteCollectionId == Guid.Empty ? null : webCtx.Web.SiteCollectionId,
                WebId = webCtx.Web.WebId == Guid.Empty ? null : webCtx.Web.WebId,
                ListId = listId,
                ListItemId = null,
                RowType = DiscoveryRowType.Gap,
                ScopeType = "List",
                DiscoveryStatus =
                    state.Status is "Denied" or "Failed" or "Partial" or "Cancelled" ? state.Status : "Unknown",
                AssessmentStatus = "Unknown",
                ErrorStage = stage,
                ErrorCodes = "content_acquisition_incomplete",
                ErrorDetail = state.Error ?? state.Status,
                ObservationMethod = stage,
                ObservedAtUtc = scope.AuditWindowEnd,
            };
            evidence[(webCtx.Web.SiteUrl, webCtx.Web.WebUrl, recordKey)] = row;
        }

        if (!webCtx.ItemQueries.State.Succeeded && !scope.Options.HomePageOnly)
            Add($"content:query-scope:{webCtx.WebKey}", null, webCtx.ItemQueries.State, "ListItemQueries");
        foreach (ListItemBatch batch in webCtx.ItemBatches)
            if (!batch.State.Succeeded)
                Add($"content:{batch.ListId:D}:{batch.PageOrdinal}", batch.ListId, batch.State, "ListItemAcquisition");
    }

    private async Task<ClassicWebLite> GetWebLiteAsync(string webKey, CancellationToken token)
    {
        Lazy<Task<ClassicWebLite>> loader;
        lock (cacheLock)
        {
            if (webCache.TryGetValue(webKey, out LinkedListNode<(string Key, Lazy<Task<ClassicWebLite>> Task)>? node))
            {
                cacheOrder.Remove(node);
                cacheOrder.AddFirst(node);
                loader = node.Value.Task;
            }
            else
            {
                loader = new Lazy<Task<ClassicWebLite>>(() =>
                    ClassicWebStreaming.LoadWebLiteAsync(
                        snapshotSource,
                        webKey,
                        CancellationToken.None));
                LinkedListNode<(string Key, Lazy<Task<ClassicWebLite>> Task)> created = new((webKey, loader));
                cacheOrder.AddFirst(created);
                webCache.Add(webKey, created);
                while (webCache.Count > WebCacheCapacity)
                {
                    LinkedListNode<(string Key, Lazy<Task<ClassicWebLite>> Task)> oldest = cacheOrder.Last!;
                    cacheOrder.RemoveLast();
                    webCache.Remove(oldest.Value.Key);
                }
            }
        }

        Task<ClassicWebLite> loadTask = loader.Value;
        try
        {
            return await loadTask.WaitAsync(token);
        }
        catch
        {
            if (loadTask.IsFaulted || loadTask.IsCanceled)
                EvictIfSame(webKey, loader);
            throw;
        }
    }

    private void EvictIfSame(string webKey, Lazy<Task<ClassicWebLite>> loader)
    {
        lock (cacheLock)
        {
            if (webCache.TryGetValue(webKey, out LinkedListNode<(string Key, Lazy<Task<ClassicWebLite>> Task)>? node) &&
                ReferenceEquals(node.Value.Task, loader))
            {
                cacheOrder.Remove(node);
                webCache.Remove(webKey);
            }
        }
    }

    private void ClearCache()
    {
        lock (cacheLock)
        {
            webCache.Clear();
            cacheOrder.Clear();
        }
    }

    /// <summary>Distinguishes inapplicable modern content, failed enrichment and partially assessed Pages without masking errors.</summary>
    private static AnalysisOutcome FileOutcome(FilePageAnalysis output)
    {
        if (output.Modern) return AnalysisOutcome.NotApplicable;
        if (output.Error != null) return output.Page == null ? AnalysisOutcome.Failed : AnalysisOutcome.Unknown;
        return output.Page == null ? AnalysisOutcome.NotApplicable : AnalysisOutcome.Analyzed;
    }
}