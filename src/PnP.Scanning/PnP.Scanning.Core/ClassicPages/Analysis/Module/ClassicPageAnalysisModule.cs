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
            // A page whose source or list role could not be determined leaves the files of the web not all assessed
            // too. Parsed unmapped handlers keep PageHandler in aspx.csv (internal Experience = Unknown,
            // ImpactStatus = Excluded) without marking the web unassessed.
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
            int skippedRecords = 0;
            ClassicAuditPageStats[] output = complete
                ? ClassicPageAuditAnalysis.Parse(input.Body, out skippedRecords, assessmentId)
                : [];
            return new AnalysisResult(
                source.ObservationId,
                complete ? AnalysisOutcome.Analyzed : AnalysisOutcome.Unknown,
                complete
                    ? "Audit events reduced using pinned chunk coverage."
                    : "Audit chunk acquisition is incomplete.",
                skippedRecords > 0
                    ? VersionedJson.From(new { kind, input.Chunk, output, skippedRecords })
                    : VersionedJson.From(new { kind, input.Chunk, output }));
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

        // Stream site-level and web-level discovery directly in deterministic SiteUrl -> WebUrl UTF-8 binary order
        // without pre-building tenant-wide dictionaries or eager web arrays. Small assessments (<= DiscoveryChunkRowLimit
        // scope-level rows) keep all scope discovery inside ClassicCompatibilityScope for byte-identical compatibility;
        // large tenants spill site-level scope discovery into bounded DiscoveryChunkRowLimit chunks as sites stream.
        Dictionary<(string, string, string RecordKey), DiscoveryEvidence> inlineScopeDiscoveries = [];
        long inlineScopeBytes = 256;
        bool scopeDiscoverySpilled = false;
        bool anyChunkedOrFragmentedRows = false;
        int scopeChunkOrdinal = 0;
        int webOrdinal = 0;
        int discoveryGlobalOrdinal = 0;

        List<DiscoveryEvidence> scopeChunkBuffer = [];
        long scopeChunkBytes = 64;

        // Feed assessment-level scope evidence (SiteUrl == "", e.g., assessment:site-selection / assessment:page-selection)
        // first, accounting for its exact UTF-8 byte footprint and retaining any site-scoped rows from scope.Evidence
        // in bounded site-keyed order only if present.
        Dictionary<string, List<DiscoveryEvidence>>? extraScopeEvidenceBySite = null;
        foreach (DiscoveryEvidence row in scope.Evidence)
        {
            if (string.IsNullOrEmpty(row.SiteUrl))
            {
                inlineScopeDiscoveries[("", row.WebUrl ?? "", row.RecordKey)] = row;
                inlineScopeBytes += JsonSerializer.SerializeToUtf8Bytes(row).Length + 1;
                coverage.Add(row);
            }
            else
            {
                extraScopeEvidenceBySite ??= new(StringComparer.OrdinalIgnoreCase);
                string siteKey = row.SiteUrl.TrimEnd('/');
                if (!extraScopeEvidenceBySite.TryGetValue(siteKey, out List<DiscoveryEvidence>? list))
                {
                    list = [];
                    extraScopeEvidenceBySite[siteKey] = list;
                }

                list.Add(row);
            }
        }

        coverage.FlushCurrentWeb();

        // Stream sites in ONE unified pass ordered by exact original case-sensitive UTF-8 BINARY SiteUrl so:
        // 1. Each site's site-level discovery rows AND Web discovery rows feed CoverageAccumulator contiguously
        //    (preserving LocationTally's per-site deduplication without double-counting incomplete sites!).
        // 2. Web publication ordinals align 1:1 with SQLite's ORDER BY SiteUrl COLLATE BINARY merge cursor in
        //    ClassicReportCsvProjection publishing export (even for mixed-case URLs like /sites/Zulu vs /sites/alpha).
        // 3. When deferred SiteCollectionScope receipts exist, one single batched ReadPrefixAsync scan populates an
        //    OS-auto-deleted anonymous SQLite temp table (O(1) managed RAM, zero per-site assessment.db point queries)
        //    that serves both this pass AND StreamScopeReportRowsAsync below.
        int[] siteBinaryOrder = Enumerable.Range(0, scope.SiteCollections.Length).ToArray();
        Array.Sort(
            siteBinaryOrder,
            (left, right) => AnalysisReportDigest.Utf8Ordinal.Compare(
                scope.SiteCollections[left].SiteUrl,
                scope.SiteCollections[right].SiteUrl));

        bool anyDeferredSiteReceipts = scope.SiteCollections.Any(scope.NeedsReceiptResolution);
        Func<string, SiteCollectionScope?>? receiptLookup = null;
        IDisposable? receiptHandleTemp = null;
        if (anyDeferredSiteReceipts)
        {
            (receiptLookup, receiptHandleTemp) = await ClassicCompatibility.BuildDeferredSiteReceiptLookupAsync(
                source.ReadPrefixAsync("SiteCollectionScope:", token),
                token);
        }

        using IDisposable? receiptHandle = receiptHandleTemp;
        SiteCollectionScope ResolveDeferredReceipt(string expectedSiteUrl) =>
            receiptLookup!(expectedSiteUrl) ??
            throw new SnapshotIntegrityException($"Deferred SiteCollectionScope receipt is missing for '{expectedSiteUrl}'.");

        for (int siteCursor = 0; siteCursor < siteBinaryOrder.Length;)
        {
            string currentSiteKey = scope.SiteCollections[siteBinaryOrder[siteCursor]].SiteUrl.TrimEnd('/');
            int groupEnd = siteCursor + 1;
            while (groupEnd < siteBinaryOrder.Length &&
                   string.Equals(
                       scope.SiteCollections[siteBinaryOrder[groupEnd]].SiteUrl.TrimEnd('/'),
                       currentSiteKey,
                       StringComparison.OrdinalIgnoreCase))
                groupEnd++;

            // Collect and feed this site's scope-level discovery rows first.
            Dictionary<(string, string, string RecordKey), DiscoveryEvidence> thisSiteScopeRows = [];
            if (extraScopeEvidenceBySite != null &&
                extraScopeEvidenceBySite.Remove(currentSiteKey, out List<DiscoveryEvidence>? extra))
            {
                foreach (DiscoveryEvidence row in extra)
                    thisSiteScopeRows[(row.SiteUrl ?? "", row.WebUrl ?? "", row.RecordKey)] = row;
            }

            List<WebScope> siteWebs = [];
            for (int i = siteCursor; i < groupEnd; i++)
            {
                SiteCollectionScope stubSite = scope.SiteCollections[siteBinaryOrder[i]];
                SiteCollectionScope site = scope.NeedsReceiptResolution(stubSite)
                    ? ResolveDeferredReceipt(stubSite.SiteUrl)
                    : stubSite;
                siteWebs.AddRange(site.Webs);
                foreach (DiscoveryEvidence row in site.Evidence ?? [])
                    thisSiteScopeRows[(row.SiteUrl ?? "", row.WebUrl ?? "", row.RecordKey)] = row;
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
                thisSiteScopeRows[(siteRow.SiteUrl, siteRow.WebUrl, siteRow.RecordKey)] = siteRow;
            }

            foreach (DiscoveryEvidence row in thisSiteScopeRows.Values)
            {
                coverage.Add(row);
                long rowBytes = JsonSerializer.SerializeToUtf8Bytes(row).Length + 1;
                if (!scopeDiscoverySpilled)
                {
                    inlineScopeDiscoveries[(row.SiteUrl ?? "", row.WebUrl ?? "", row.RecordKey)] = row;
                    inlineScopeBytes += rowBytes;
                    if (inlineScopeDiscoveries.Count > DiscoveryChunkRowLimit ||
                        inlineScopeBytes > ClassicCompatibility.MaxReportRowBytes)
                    {
                        // Spill accumulated site-scoped rows into bounded DiscoveryKind chunks so large tenants or
                        // verbose site-enumeration errors never build one giant Scope payload.
                        scopeDiscoverySpilled = true;
                        KeyValuePair<(string, string, string), DiscoveryEvidence>[] toSpill = inlineScopeDiscoveries
                            .Where(kv => !string.IsNullOrEmpty(kv.Key.Item1))
                            .OrderBy(kv => kv.Key.Item1, StringComparer.Ordinal)
                            .ThenBy(kv => kv.Key.Item2, StringComparer.Ordinal)
                            .ThenBy(kv => kv.Key.Item3, StringComparer.Ordinal)
                            .ToArray();
                        foreach (var kv in toSpill)
                        {
                            inlineScopeDiscoveries.Remove(kv.Key);
                            long itemBytes = JsonSerializer.SerializeToUtf8Bytes(kv.Value).Length + 1;
                            if (scopeChunkBuffer.Count > 0 &&
                                (scopeChunkBuffer.Count >= DiscoveryChunkRowLimit ||
                                 scopeChunkBytes + itemBytes > ClassicCompatibility.MaxReportRowBytes))
                            {
                                foreach (AnalysisReportRow chunkRow in ClassicCompatibility.CreateDiscoveryChunkReportRows(
                                             "scope", ref scopeChunkOrdinal, ref discoveryGlobalOrdinal, scopeChunkBuffer, DiscoveryChunkRowLimit))
                                {
                                    if (chunkRow.Kind == ClassicCompatibility.DiscoveryFragmentKind)
                                        anyChunkedOrFragmentedRows = true;
                                    yield return chunkRow;
                                }
                                scopeChunkBuffer.Clear();
                                scopeChunkBytes = 64;
                            }

                            scopeChunkBuffer.Add(kv.Value);
                            scopeChunkBytes += itemBytes;
                        }
                    }
                }
                else
                {
                    if (scopeChunkBuffer.Count > 0 &&
                        (scopeChunkBuffer.Count >= DiscoveryChunkRowLimit ||
                         scopeChunkBytes + rowBytes > ClassicCompatibility.MaxReportRowBytes))
                    {
                        foreach (AnalysisReportRow chunkRow in ClassicCompatibility.CreateDiscoveryChunkReportRows(
                                     "scope", ref scopeChunkOrdinal, ref discoveryGlobalOrdinal, scopeChunkBuffer, DiscoveryChunkRowLimit))
                        {
                            if (chunkRow.Kind == ClassicCompatibility.DiscoveryFragmentKind)
                                anyChunkedOrFragmentedRows = true;
                            yield return chunkRow;
                        }
                        scopeChunkBuffer.Clear();
                        scopeChunkBytes = 64;
                    }

                    scopeChunkBuffer.Add(row);
                    scopeChunkBytes += rowBytes;
                }
            }

            coverage.FlushCurrentWeb();

            // Immediately stream this site's Webs in deterministic SiteUrl -> WebUrl UTF-8 BINARY order so
            // coverage stays contiguous per site AND Web ordinals match SQLite BINARY publishing summaries.
            siteWebs.Sort((left, right) =>
            {
                int cmp = AnalysisReportDigest.Utf8Ordinal.Compare(left.SiteCollectionUrl, right.SiteCollectionUrl);
                return cmp != 0 ? cmp : AnalysisReportDigest.Utf8Ordinal.Compare(left.WebUrl, right.WebUrl);
            });

            foreach (WebScope webScope in siteWebs)
            {
                string webKey = CollectionJson.WebKey(webScope.SiteCollectionUrl, webScope.WebUrl);
                Dictionary<(Guid Site, Guid File), string>? preResolvedAspx =
                    await ReadPreResolvedAspxAsync(results, webKey, token);
                ClassicWebContext webCtx = await ClassicWebStreaming.LoadWebContextAsync(
                    source,
                    webKey,
                    assessmentId,
                    resolveAspxSources: preResolvedAspx == null,
                    token,
                    preResolvedAspx);
                (IReadOnlyList<AnalysisReportRow> webRows, DiscoveryEvidence[] nonPageDiscoveries) =
                    await BuildWebReportRowsAsync(webCtx, webOrdinal++, scope, results, coverage, token);
                foreach (AnalysisReportRow webRow in webRows)
                {
                    if (webRow.Kind == ClassicCompatibility.WebContinuationKind)
                        anyChunkedOrFragmentedRows = true;
                    yield return webRow;
                }

                int chunkOrdinal = 0;
                foreach (AnalysisReportRow discRow in ClassicCompatibility.CreateDiscoveryChunkReportRows(
                             webKey, ref chunkOrdinal, ref discoveryGlobalOrdinal, nonPageDiscoveries, DiscoveryChunkRowLimit))
                {
                    if (discRow.Kind == ClassicCompatibility.DiscoveryFragmentKind)
                        anyChunkedOrFragmentedRows = true;
                    yield return discRow;
                }
            }

            siteCursor = groupEnd;
        }

        // Feed any remaining site-level discovery rows from scope.Evidence whose site had no SiteCollectionScope entry
        // using the exact same row- and 2 MiB byte-bounded spill/fragmentation logic as primary site rows.
        if (extraScopeEvidenceBySite != null && extraScopeEvidenceBySite.Count > 0)
        {
            foreach (KeyValuePair<string, List<DiscoveryEvidence>> remaining in extraScopeEvidenceBySite
                         .OrderBy(pair => pair.Key, AnalysisReportDigest.Utf8Ordinal))
            {
                foreach (DiscoveryEvidence row in remaining.Value)
                {
                    coverage.Add(row);
                    long rowBytes = JsonSerializer.SerializeToUtf8Bytes(row).Length + 1;
                    if (!scopeDiscoverySpilled)
                    {
                        inlineScopeDiscoveries[(row.SiteUrl ?? "", row.WebUrl ?? "", row.RecordKey)] = row;
                        inlineScopeBytes += rowBytes;
                        if (inlineScopeDiscoveries.Count > DiscoveryChunkRowLimit ||
                            inlineScopeBytes > ClassicCompatibility.MaxReportRowBytes)
                        {
                            scopeDiscoverySpilled = true;
                            KeyValuePair<(string, string, string), DiscoveryEvidence>[] toSpill = inlineScopeDiscoveries
                                .Where(kv => !string.IsNullOrEmpty(kv.Key.Item1))
                                .OrderBy(kv => kv.Key.Item1, StringComparer.Ordinal)
                                .ThenBy(kv => kv.Key.Item2, StringComparer.Ordinal)
                                .ThenBy(kv => kv.Key.Item3, StringComparer.Ordinal)
                                .ToArray();
                            foreach (var kv in toSpill)
                            {
                                inlineScopeDiscoveries.Remove(kv.Key);
                                long itemBytes = JsonSerializer.SerializeToUtf8Bytes(kv.Value).Length + 1;
                                if (scopeChunkBuffer.Count > 0 &&
                                    (scopeChunkBuffer.Count >= DiscoveryChunkRowLimit ||
                                     scopeChunkBytes + itemBytes > ClassicCompatibility.MaxReportRowBytes))
                                {
                                    foreach (AnalysisReportRow chunkRow in ClassicCompatibility.CreateDiscoveryChunkReportRows(
                                                 "scope", ref scopeChunkOrdinal, ref discoveryGlobalOrdinal, scopeChunkBuffer, DiscoveryChunkRowLimit))
                                    {
                                        if (chunkRow.Kind == ClassicCompatibility.DiscoveryFragmentKind)
                                            anyChunkedOrFragmentedRows = true;
                                        yield return chunkRow;
                                    }
                                    scopeChunkBuffer.Clear();
                                    scopeChunkBytes = 64;
                                }

                                scopeChunkBuffer.Add(kv.Value);
                                scopeChunkBytes += itemBytes;
                            }
                        }
                    }
                    else
                    {
                        if (scopeChunkBuffer.Count > 0 &&
                            (scopeChunkBuffer.Count >= DiscoveryChunkRowLimit ||
                             scopeChunkBytes + rowBytes > ClassicCompatibility.MaxReportRowBytes))
                        {
                            foreach (AnalysisReportRow chunkRow in ClassicCompatibility.CreateDiscoveryChunkReportRows(
                                         "scope", ref scopeChunkOrdinal, ref discoveryGlobalOrdinal, scopeChunkBuffer, DiscoveryChunkRowLimit))
                            {
                                if (chunkRow.Kind == ClassicCompatibility.DiscoveryFragmentKind)
                                    anyChunkedOrFragmentedRows = true;
                                yield return chunkRow;
                            }
                            scopeChunkBuffer.Clear();
                            scopeChunkBytes = 64;
                        }

                        scopeChunkBuffer.Add(row);
                        scopeChunkBytes += rowBytes;
                    }
                }

                coverage.FlushCurrentWeb();
            }
        }

        if (scopeChunkBuffer.Count > 0)
        {
            foreach (AnalysisReportRow chunkRow in ClassicCompatibility.CreateDiscoveryChunkReportRows(
                         "scope", ref scopeChunkOrdinal, ref discoveryGlobalOrdinal, scopeChunkBuffer, DiscoveryChunkRowLimit))
            {
                if (chunkRow.Kind == ClassicCompatibility.DiscoveryFragmentKind)
                    anyChunkedOrFragmentedRows = true;
                yield return chunkRow;
            }

            scopeChunkBuffer.Clear();
        }

        // Stream AuditPage results in row- and exact-JSON-byte-bounded chunks so non-ASCII escaping and large
        // user-hash arrays never cause a serialized audit report row to exceed the 2 MiB budget.
        const long auditChunkByteLimit = 2L * 1024 * 1024;
        const long auditEnvelopeOverhead = 64;
        List<ClassicAuditPageStats> auditBuffer = new(AuditChunkRowLimit);
        long auditBufferBytes = auditEnvelopeOverhead;
        int auditOrdinal = 0;
        long unrecognizedAuditRecords = 0;
        await foreach (AnalysisResult result in results.StreamByIdentityPrefixAsync("AuditPage:", token))
        {
            using JsonDocument doc = JsonDocument.Parse(result.Payload.Json);
            JsonElement value = doc.RootElement.GetProperty("value");
            if (value.GetProperty("kind").GetString() != "AuditPage") continue;
            if (value.TryGetProperty("skippedRecords", out JsonElement skippedEl) &&
                skippedEl.ValueKind == JsonValueKind.Number &&
                skippedEl.TryGetInt64(out long pageSkipped) &&
                pageSkipped > 0)
                unrecognizedAuditRecords += pageSkipped;
            ClassicAuditPageStats[]? stats = value.GetProperty("output").Deserialize<ClassicAuditPageStats[]>();
            if (stats == null || stats.Length == 0) continue;
            foreach (ClassicAuditPageStats stat in stats)
            {
                long statBytes = JsonSerializer.SerializeToUtf8Bytes(stat).Length + 1;
                if (auditBuffer.Count > 0 &&
                    (auditBuffer.Count >= AuditChunkRowLimit || auditBufferBytes + statBytes > auditChunkByteLimit))
                {
                    yield return ClassicCompatibility.CreateAuditReportRow(auditOrdinal++, auditBuffer.ToArray());
                    auditBuffer.Clear();
                    auditBufferBytes = auditEnvelopeOverhead;
                }

                auditBuffer.Add(stat);
                auditBufferBytes += statBytes;
            }
        }

        if (auditBuffer.Count > 0)
        {
            yield return ClassicCompatibility.CreateAuditReportRow(auditOrdinal++, auditBuffer.ToArray());
            auditBuffer.Clear();
        }

        // Emit finalized scope & coverage row(s) once all Webs have contributed to CoverageAccumulator. When site-level
        // scope discovery spilled into bounded DiscoveryKind chunks or the site list exceeds 2 MiB (e.g. 10,000+ sites),
        // CreateScopeReportRows emits bounded <= 2 MiB ScopeSiteChunkKind rows alongside a compact primary Scope row.
        DiscoveryEvidence summaryRow = coverage.Build(assessmentId, scope.AuditWindowEnd);
        inlineScopeDiscoveries[("", "", summaryRow.RecordKey)] = summaryRow;
        DiscoveryEvidence[] orderedScopeDiscovery = inlineScopeDiscoveries.Values
            .OrderBy(x => x.SiteUrl, StringComparer.Ordinal)
            .ThenBy(x => x.WebUrl, StringComparer.Ordinal)
            .ThenBy(x => x.RecordKey, StringComparer.Ordinal)
            .ToArray();
        ClassicCollectionScope publishedScope = scopeDiscoverySpilled
            ? scope with
            {
                SiteCollections = scope.SiteCollections
                    .Select(site => site with { Webs = [], Evidence = [] })
                    .ToArray(),
                Evidence = scope.Evidence.Where(row => string.IsNullOrEmpty(row.SiteUrl)).ToArray(),
            }
            : scope;
        await foreach (AnalysisReportRow scopeRow in ClassicCompatibility.StreamScopeReportRowsAsync(
                           publishedScope,
                           orderedScopeDiscovery,
                           summary.AuditChunkObservationIds,
                           resolveSiteAsync: receiptLookup != null
                               ? (stub, _) => Task.FromResult(ResolveDeferredReceipt(stub.SiteUrl))
                               : null,
                           streamReceiptsAsync: null,
                           requiresChunkedFormat: anyChunkedOrFragmentedRows,
                           unrecognizedAuditRecordCount: unrecognizedAuditRecords,
                           token: token))
            yield return scopeRow;
    }

    /// <summary>Reads compact already-parsed ASPX evidence from the Web's exact FileInventory AnalysisResult so AspxSource is never reparsed and child prefixes never collide.</summary>
    private static async Task<Dictionary<(Guid Site, Guid File), string>?> ReadPreResolvedAspxAsync(
        IAnalysisResultReader results,
        string webKey,
        CancellationToken token)
    {
        AnalysisResult? result = await results.TryReadByIdentityAsync("FileInventory:" + webKey, token);
        if (result == null) return null;
        using JsonDocument doc = JsonDocument.Parse(result.Payload.Json);
        JsonElement value = doc.RootElement.GetProperty("value");
        if (value.GetProperty("kind").GetString() != "FileInventory" ||
            !value.TryGetProperty("parsedAspx", out JsonElement parsed) ||
            parsed.ValueKind != JsonValueKind.Object)
            return null;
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

    private async Task<(IReadOnlyList<AnalysisReportRow> WebRows, DiscoveryEvidence[] NonPageDiscoveries)> BuildWebReportRowsAsync(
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

        IReadOnlyList<AnalysisReportRow> webRows = ClassicCompatibility.CreateWebReportRows(
            webCtx.WebKey,
            ordinal,
            webCtx.Web,
            pages,
            orderedParts,
            pageDiscoveries,
            orderedFiles,
            webCtx.Components);
        return (webRows, nonPageDiscoveries);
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