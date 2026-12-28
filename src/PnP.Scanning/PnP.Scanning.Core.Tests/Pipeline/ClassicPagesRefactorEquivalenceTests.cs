#nullable enable
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PnP.Scanning.Core.ClassicPages.Analysis.Module;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.List;
using PnP.Scanning.Core.ClassicPages.Contracts.Module;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using PnP.Scanning.Core.ClassicPages.Contracts.Site;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using Xunit;

namespace PnP.Scanning.Core.Tests.Pipeline;

/// <summary>Locks deterministic v4 replay and unchanged ASPX/Posts publication and evidence merging against the v3 baseline.</summary>
public sealed class ClassicPagesRefactorEquivalenceTests
{
    private const string Site = "https://contoso.sharepoint.com/sites/golden";
    private static readonly Guid Assessment = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid Snapshot = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid SiteId = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid WebId = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid LibraryId = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly Guid PostsId = Guid.Parse("40000000-0000-0000-0000-000000000002");
    private static readonly DateTime Observed = new(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Replays fixed bytes offline and preserves native identities, mapping arithmetic and the exact existing report envelope.</summary>
    [Fact]
    public async Task V4_replay_retains_unchanged_aspx_posts_publication_bytes()
    {
        MemorySnapshot snapshot = Fixture();
        string sourceHash = SourceHash(snapshot.Records);
        ClassicPageAnalysisModule module = new();
        await module.PrepareAsync(snapshot, default);
        foreach (SourceRecord source in snapshot.Records)
            snapshot.Results.Add(await module.AnalyzeAsync(source, VersionedJson.Empty, default));
        await module.FinalizeAsync(snapshot, snapshot, snapshot, VersionedJson.Empty, default);

        Assert.Equal(sourceHash, SourceHash(snapshot.Records));
        Assert.Equal(2, snapshot.Reports.Count);
        AnalysisReportRow webReport = Assert.Single(snapshot.Reports, r => r.Kind == "ClassicCompatibilityWeb");
        AnalysisReportRow scopeReport = Assert.Single(snapshot.Reports, r => r.Kind == "ClassicCompatibilityScope");
        Assert.Equal("00000000|" + CollectionJson.WebKey(Site, "/"), webReport.Key);
        Assert.Equal(0, webReport.Ordinal);
        Assert.Equal("assessment", scopeReport.Key);
        Assert.Equal(0, scopeReport.Ordinal);
        // Verify deterministic replay by running a second independent analysis over the same sealed bytes.
        MemorySnapshot replay = Fixture();
        ClassicPageAnalysisModule second = new();
        await second.PrepareAsync(replay, default);
        foreach (SourceRecord source in replay.Records)
            replay.Results.Add(await second.AnalyzeAsync(source, VersionedJson.Empty, default));
        await second.FinalizeAsync(replay, replay, replay, VersionedJson.Empty, default);
        string resultHash = Hash(Encoding.UTF8.GetBytes(VersionedJson.From(snapshot.Results).Json));
        string publicationDigest = AnalysisReportDigest.Compute(snapshot.Reports);
        Assert.Equal(resultHash, Hash(Encoding.UTF8.GetBytes(VersionedJson.From(replay.Results).Json)));
        Assert.Equal(publicationDigest, AnalysisReportDigest.Compute(replay.Reports));
        // Golden hashes for v2 streaming format (ordinal-prefixed ClassicCompatibilityWeb + ClassicCompatibilityScope with parsed AspxEvidenceJson).
        Assert.True(
            resultHash == "391150ab95a6215cb9bf9ad64dab42ee3bd0860053dcdb958fa9745c52383fb2" &&
            publicationDigest == "3f25c6ebd779e923147e79bdae5b480f692a23f7e48beb534cc89535541c599b",
            $"Results={resultHash}; Publication={publicationDigest}");
        JsonElement[] pages = webReport.Payload.Value.GetProperty("Pages").EnumerateArray().ToArray();
        Assert.Equal(4, pages.Length);
        Assert.Equal(2, pages.Count(page => page.GetProperty("SourceKind").GetString() == "ListItem"));
        Assert.Equal(
            38,
            pages.Single(page => page.GetProperty("PageName").GetString() == "Golden page")
                .GetProperty("MappingPercentage")
                .GetDouble());
        // Verify OriginalBytes were parsed into handler metadata and stripped from published SPFiles.
        JsonElement[] files = webReport.Payload.Value.GetProperty("Files").EnumerateArray().ToArray();
        Assert.All(
            files,
            f =>
            {
                string? evidenceJson = f.GetProperty("AspxEvidenceJson").GetString();
                if (evidenceJson != null)
                {
                    AspxPageEvidence evidence = JsonSerializer.Deserialize<AspxPageEvidence>(evidenceJson)!;
                    Assert.Null(evidence.OriginalBytes);
                    Assert.Equal("System.Web.UI.Page", evidence.PageHandler);
                }
            });
    }

    /// <summary>
    /// R2 #6: Many-site report finalization spills site-level scope discovery into bounded chunks (&lt;= 1,000 rows each)
    /// rather than retaining all site discovery rows in one giant Scope payload, while computing exact Summary totals.
    /// </summary>
    [Fact]
    public async Task Many_site_finalization_spills_scope_discovery_into_bounded_chunks()
    {
        const int siteCount = 1150;
        string[] siteUrls = Enumerable.Range(0, siteCount)
            .Select(i => $"https://contoso.sharepoint.com/sites/many-{i:D4}")
            .ToArray();
        SiteCollectionScope[] sites = siteUrls
            .Select((url, idx) => new SiteCollectionScope(
                url,
                idx == 0 ? [new(url, "/", "STS#0")] : [],
                idx == 0 ? SourceReadState.Complete : new SourceReadState("Denied", "403"),
                [
                    new DiscoveryEvidence
                    {
                        ScanId = Assessment,
                        SiteUrl = url,
                        WebUrl = "",
                        RecordKey = $"template-policy:{idx:D4}",
                        RowType = DiscoveryRowType.Scope,
                        ScopeType = "WebTemplate",
                        ObservationMethod = "SiteEnumeration",
                        DiscoveryStatus = "Complete",
                        EvidenceJson = "{\"template\":\"STS#0\",\"policy\":\"enumerated\"}",
                        ObservedAtUtc = Observed,
                    },
                ]))
            .ToArray();
        string firstWebKey = CollectionJson.WebKey(siteUrls[0], "/");
        WebFacts firstWeb = new(
            siteUrls[0],
            "/",
            "STS#0",
            SiteId,
            WebId,
            Observed,
            [],
            [],
            null,
            SourceReadState.NotAttempted,
            null,
            SourceReadState.NotAttempted,
            null,
            0,
            null,
            SourceReadState.NotAttempted,
            SourceReadState.Complete);
        DiscoveryEvidence selection = new()
        {
            ScanId = Assessment,
            SiteUrl = "",
            WebUrl = "",
            RecordKey = "assessment:site-selection",
            RowType = DiscoveryRowType.Scope,
            ScopeType = "SiteSelection",
            ObservationMethod = "SiteList",
            DiscoveryStatus = "Complete",
            ExpectedChildCount = siteCount,
            ObservedChildCount = siteCount,
            ObservedAtUtc = Observed,
        };
        ClassicCollectionScope scope = new(
            siteUrls,
            sites,
            true,
            new ClassicCollectionOptions(false, true, true, false, 14),
            Observed,
            Observed,
            [selection],
            ClassicComponentsRequested: false);
        MemorySnapshot snapshot = new(
        [
            Record(1, "CollectionScope", "assessment", scope),
            Record(2, "WebFacts", firstWebKey, firstWeb),
            Record(3, "FileInventory", firstWebKey, new WebFileInventory(siteUrls[0], "/", [], [])),
            Record(4, "ListItemQueries", firstWebKey, new WebListItemQueries(siteUrls[0], "/", [], SourceReadState.Complete)),
        ]);

        ClassicPageAnalysisModule module = new();
        await module.PrepareAsync(snapshot, default);
        await module.FinalizeAsync(snapshot, snapshot, snapshot, VersionedJson.Empty, default);

        AnalysisReportRow[] discoveryChunks = snapshot.Reports
            .Where(r => r.Kind == "ClassicCompatibilityDiscovery")
            .ToArray();
        Assert.True(discoveryChunks.Length >= 2, "Expected site-level discovery to spill across bounded chunks.");
        int chunkedRows = 0;
        foreach (AnalysisReportRow chunk in discoveryChunks)
        {
            int count = chunk.Payload.Value.GetArrayLength();
            Assert.InRange(count, 1, 1000);
            chunkedRows += count;
        }

        Assert.Equal(siteCount * 2, chunkedRows);
        AnalysisReportRow scopeReport = Assert.Single(snapshot.Reports, r => r.Kind == "ClassicCompatibilityScope");
        JsonElement[] inlineDiscovery = scopeReport.Payload.Value
            .GetProperty("ScopeDiscovery")
            .EnumerateArray()
            .ToArray();
        Assert.True(inlineDiscovery.Length <= 5, "Scope payload should retain only assessment-level rows after spill.");
        // R3 #7: Verify the compacted Scope itself drops per-site Webs and enumeration Evidence arrays after spill.
        foreach (JsonElement serializedSite in scopeReport.Payload.Value
                     .GetProperty("Scope")
                     .GetProperty("SiteCollections")
                     .EnumerateArray())
        {
            Assert.Equal(0, serializedSite.GetProperty("Webs").GetArrayLength());
            Assert.Equal(0, serializedSite.GetProperty("Evidence").GetArrayLength());
        }
        JsonElement summaryRow = Assert.Single(
            inlineDiscovery,
            row => row.GetProperty("RecordKey").GetString() == "summary:coverage");
        Assert.Equal("Incomplete", summaryRow.GetProperty("DiscoveryStatus").GetString());
        using JsonDocument evidence = JsonDocument.Parse(summaryRow.GetProperty("EvidenceJson").GetString()!);
        Assert.Equal(siteCount - 1, evidence.RootElement.GetProperty("incompleteScopeCount").GetInt32());
        Assert.Equal(siteCount - 1, evidence.RootElement.GetProperty("incompleteSiteCollectionCount").GetInt32());
    }

    /// <summary>Preserves null, omitted, failed, conflicting, multiline and time evidence through one pure consolidation algorithm.</summary>
    [Fact]
    public void Physical_evidence_merge_keeps_the_baseline_bytes_and_does_not_mutate_inputs()
    {
        PhysicalFileFacts first = File(1, "page.aspx", 1);
        first.NoExecuteRaw = " 1 ";
        first.NoExecuteSource = "SPO.ListItem.NoExecute";
        first.NoExecuteReadState = "Available";
        first.WikiFieldHasValue = true;
        first.ItemMetadataFieldStatesJson = "{\"NoExecute\":\"value\",\"WikiField\":\"value\"}";
        first.ProvenanceJson = "[{\"z\":2,\"a\":{\"second\":2,\"first\":1}}]";
        PhysicalFileFacts second = CollectionJson.Convert<PhysicalFileFacts>(first);
        second.ObservedAtUtc = Observed.AddMinutes(2);
        second.FirstObservedAtUtc = default;
        second.ServerRelativeUrl = "/sites/golden/Pages/renamed.aspx";
        second.NoExecuteRaw = null;
        second.NoExecuteReadState = "Null";
        second.WikiFieldHasValue = false;
        second.ItemMetadataFieldStatesJson = "{\"NoExecute\":\"null\",\"WikiField\":\"null\"}";
        second.ProvenanceJson = "[{\"source\":\"metadata\"}]";
        second.FileErrorDetail = "403 while reading\noriginal multiline evidence";
        PhysicalFileFacts omitted = CollectionJson.Convert<PhysicalFileFacts>(second);
        omitted.ItemMetadataFieldStatesJson = "{\"NoExecute\":\"omitted\",\"WikiField\":\"omitted\"}";
        omitted.NoExecuteReadState = "NotReturned";
        omitted.ObservedAtUtc = Observed.AddMinutes(3);
        string original = JsonSerializer.Serialize(new[] { first, second, omitted });

        PhysicalFileFacts merged = PhysicalFileConsolidator.Consolidate(null, first);
        merged = PhysicalFileConsolidator.Consolidate(merged, second);
        merged = PhysicalFileConsolidator.Consolidate(merged, omitted);
        string mergedJson = JsonSerializer.Serialize(merged);
        Assert.Equal(original, JsonSerializer.Serialize(new[] { first, second, omitted }));
        Assert.Equal(mergedJson, JsonSerializer.Serialize(PhysicalFileConsolidator.Consolidate(merged, omitted)));
        Assert.Equal("Null", merged.NoExecuteReadState);
        Assert.Null(merged.NoExecuteRaw);
        Assert.False(merged.WikiFieldHasValue);
        Assert.Equal(Observed, merged.FirstObservedAtUtc);
        Assert.Equal(Observed.AddMinutes(3), merged.ObservedAtUtc);
        Assert.Equal("ChangedDuringScan", merged.CoverageState);
        string mergedHash = Hash(Encoding.UTF8.GetBytes(mergedJson));
        Assert.Equal("bff7e5f0946e3001c57a3ae90148113682cfb91b8212d6f6f571f7d68255a09f", mergedHash);
    }

    /// <summary>Retains the legacy distinction between missing, explicitly null and empty BSN fields.</summary>
    [Theory]
    [InlineData("missing", ClassicPageRules.ASPXPage)]
    [InlineData("null", ClassicPageRules.ASPXPage)]
    [InlineData("empty", ClassicPageRules.WikiPage)]
    [InlineData("number", ClassicPageRules.ASPXPage)]
    public void Legacy_item_field_classification_keeps_its_null_and_scalar_rules(string state, string expected)
    {
        Dictionary<string, object?> fields = [];
        if (state == "null") fields["BSN"] = null;
        if (state == "empty") fields["BSN"] = "";
        if (state == "number") fields["BSN"] = 265;
        Assert.Equal(expected, ClassicPageRules.GetPageType(fields));
    }

    /// <summary>Constructs fixed synthetic receipts including a file-only object, shared renderer items and eight ordered parts.</summary>
    private static MemorySnapshot Fixture()
    {
        ClassicCollectionOptions options = new(false, true, true, false, 14);
        WebFacts web = new(
            Site,
            "/",
            "STS#0",
            SiteId,
            WebId,
            Observed,
            [],
            [],
            "Pages/page.aspx",
            SourceReadState.Complete,
            true,
            SourceReadState.Complete,
            null,
            0,
            null,
            SourceReadState.NotAttempted,
            SourceReadState.Complete);
        SiteCollectionScope siteScope = new(Site, [new(Site, "/", "STS#0")], SourceReadState.Complete);
        DiscoveryEvidence selection = new()
        {
            ScanId = Assessment,
            RecordKey = "assessment:site-selection",
            RowType = DiscoveryRowType.Scope,
            ScopeType = "SiteSelection",
            Url = Site,
            DiscoveryStatus = "Complete",
            ObservationMethod = "DeclaredSites",
            ExpectedChildCount = 1,
            ObservedChildCount = 1,
            ObservedAtUtc = Observed,
        };
        ClassicCollectionScope scope = new(
            [Site],
            [siteScope],
            true,
            options,
            Observed.AddDays(-14),
            Observed,
            [selection]);
        PhysicalFileFacts file = File(1, "page.aspx", 1);
        DiscoveryEvidence candidate = new()
        {
            ScanId = Assessment,
            SiteUrl = Site,
            WebUrl = "/",
            RecordKey = "page:golden",
            RowType = DiscoveryRowType.Page,
            ScopeType = "File",
            Url = file.ServerRelativeUrl,
            FileName = file.FileName,
            SiteCollectionId = SiteId,
            WebId = WebId,
            ListId = LibraryId,
            ListItemId = 1,
            FileUniqueId = file.FileUniqueId,
            DiscoveryStatus = "Discovered",
            CustomizedPageStatus = "Uncustomized",
            ObservedAtUtc = Observed,
        };
        ClassicPageWebPartSource[] parts = Enumerable.Range(0, 8)
            .Select(ordinal =>
            {
                string type = ordinal < 3
                    ? "Microsoft.SharePoint.WebPartPages.ContentEditorWebPart, Microsoft.SharePoint, Version=16.0.0.0, Culture=neutral, PublicKeyToken=71e9bce111e9429c"
                    : "Contoso.Widget, Contoso";
                return new ClassicPageWebPartSource(
                    new Guid(ordinal + 1, 0, 0, new byte[8]),
                    "part-" + ordinal,
                    "Main",
                    ordinal,
                    "Part " + ordinal,
                    false,
                    false,
                    "All",
                    [],
                    $"<webParts xmlns=\"http://schemas.microsoft.com/WebPart/v3\"><webPart><metaData><type name=\"{type}\" /></metaData></webPart></webParts>",
                    SourceReadState.Complete);
            })
            .ToArray();
        FilePageEvidence enrichment = new(
            Site,
            "/",
            candidate.RecordKey,
            LibraryId,
            "Pages",
            "/sites/golden/Pages",
            new()
            {
                ["ID"] = SourceField.Of("Int32", 1),
                ["FileRef"] = SourceField.Of("String", file.ServerRelativeUrl),
                ["Title"] = SourceField.Of("String", "Golden page"),
                ["HTML_x0020_File_x0020_Type"] = SourceField.Of("String", "SharePoint.WebPartPage.Document"),
            },
            [],
            parts,
            SourceReadState.Complete,
            SourceReadState.Complete,
            null,
            SourceReadState.NotAttempted);
        ListItemQueryScope query = new(
            PostsId,
            "Posts",
            "/sites/golden/Lists/Posts",
            ListItemQueryKind.Posts,
            301,
            "/sites/golden/Lists/Posts/Post.aspx");
        ListItemBatch items = new(
            Site,
            "/",
            PostsId,
            query.ListTitle,
            query.ListUrl,
            [Item(1), Item(2)],
            null,
            SourceReadState.Complete,
            ListItemQueryKind.Posts,
            301,
            query.DisplayFormUrl);
        string webKey = CollectionJson.WebKey(Site, "/");
        return new(
        [
            Record(1, "CollectionScope", "assessment", scope),
            Record(2, "WebFacts", webKey, web),
            Record(
                3,
                "FileInventory",
                webKey,
                new WebFileInventory(Site, "/", [candidate], [file, File(2, "inventory-only.aspx", null)])),
            Record(4, "FileEnrichment", webKey + "|" + candidate.RecordKey, enrichment),
            Record(5, "ListItemQueries", webKey, new WebListItemQueries(Site, "/", [query], SourceReadState.Complete)),
            Record(6, "ListItems", webKey + "|" + PostsId.ToString("D") + "|0", items),
        ]);
    }

    /// <summary>Creates an independent Posts item whose shared renderer is a declaration, not physical identity.</summary>
    private static ListItemFacts Item(int id) =>
        new(id, new() { ["ID"] = SourceField.Of("Int32", id), ["Title"] = SourceField.Of("String", "Post " + id), });

    /// <summary>Creates stable physical facts with exact original ASPX bytes and explicit role evidence.</summary>
    private static PhysicalFileFacts File(int id, string name, int? item) =>
        new()
        {
            ScanId = Assessment,
            SiteCollectionId = SiteId,
            WebId = WebId,
            FileUniqueId = new Guid(id, 0, 0, new byte[8]),
            ListId = item.HasValue ? LibraryId : null,
            ListItemId = item,
            SiteUrl = Site,
            WebUrl = "/",
            FileName = name,
            ServerRelativeUrl = "/sites/golden/Pages/" + name,
            FileReadState = "Complete",
            ItemMetadataReadState = "NotRequested",
            NoExecuteReadState = "NotRequested",
            CoverageState = "Observed",
            FirstObservedAtUtc = Observed,
            ObservedAtUtc = Observed,
            AspxEvidenceJson = JsonSerializer.Serialize(
                new AspxPageEvidence(
                    "Available",
                    null,
                    null,
                    "DefaultAssumed",
                    null,
                    null,
                    null,
                    false,
                    false,
                    false,
                    "Complete",
                    Observed,
                    OriginalBytes: [60, 37, 64, 32, 80, 97, 103, 101, 32, 37, 62])),
        };

    /// <summary>Wraps a source in the unchanged v3 envelope with a stable observation ID and original byte digest.</summary>
    private static SourceRecord Record<T>(int ordinal, string kind, string key, T input)
    {
        byte[] bytes = CollectionJson.Bytes(input);
        return new(
            new Guid(ordinal, 0, 0, new byte[8]),
            Snapshot,
            kind + ":" + key,
            null,
            AcquisitionStatus.Complete,
            VersionedJson.From(new { kind, key }),
            new(bytes.Length, Hash(bytes), bytes),
            null);
    }

    /// <summary>Hashes the exact captured source envelopes in declared receipt order.</summary>
    private static string SourceHash(IEnumerable<SourceRecord> records) =>
        Hash(
            Encoding.UTF8.GetBytes(
                string.Join('\n', records.Select(record => Encoding.UTF8.GetString(record.Artifact.GetBytes()!)))));

    /// <summary>Produces the existing lowercase SHA-256 representation.</summary>
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>Provides only detached snapshot, committed-result and publication capabilities; no network services exist.</summary>
    private sealed class MemorySnapshot(SourceRecord[] records)
        : ISnapshotReader, IAnalysisResultReader, IAnalysisReportWriter
    {
        internal SourceRecord[] Records { get; } = records;
        internal List<AnalysisResult> Results { get; } = [];
        internal IReadOnlyList<AnalysisReportRow> Reports { get; private set; } = [];

        /// <summary>Opens the fixed v3 manifest without acquiring or rewriting source data.</summary>
        public Task<SnapshotInfo> OpenAsync(CancellationToken cancellationToken) =>
            Task.FromResult(
                new SnapshotInfo(
                    Assessment,
                    Snapshot,
                    ClassicContentContract.ModuleKey,
                    ClassicContentContract.InputVersion,
                    VersionedJson.Empty,
                    "fixed-manifest",
                    Records.Select(record => record.ObservationId)));

        /// <summary>Returns the exact previously captured observation.</summary>
        public Task<SourceRecord> ReadAsync(Guid observationId, CancellationToken cancellationToken) =>
            Task.FromResult(Records.Single(record => record.ObservationId == observationId));

        public Task<SourceRecord?> TryReadByIdentityAsync(string sourceIdentity, CancellationToken cancellationToken) =>
            Task.FromResult(Records.SingleOrDefault(record => record.SourceIdentity == sourceIdentity));

        public async IAsyncEnumerable<SourceRecord> ReadByPrefixAsync(
            string identityPrefix,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (SourceRecord record in Records
                         .Where(record => record.SourceIdentity.StartsWith(identityPrefix, StringComparison.Ordinal))
                         .OrderBy(record => record.SourceIdentity, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return record;
            }

            await Task.CompletedTask;
        }

        public async IAsyncEnumerable<ObservationHeader> StreamHeadersAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (SourceRecord record in Records.OrderBy(r => r.SourceIdentity, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new(
                    record.ObservationId,
                    record.SourceIdentity,
                    record.AcquisitionStatus,
                    CollectionJson.Kind(record));
            }

            await Task.CompletedTask;
        }

        /// <summary>Returns deterministic committed results in original source order.</summary>
        public Task<IReadOnlyList<AnalysisResult>> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AnalysisResult>>(Results);

        Task<AnalysisResult?> IAnalysisResultReader.TryReadByIdentityAsync(string sourceIdentity, CancellationToken cancellationToken)
        {
            SourceRecord? record = Records.SingleOrDefault(r => string.Equals(r.SourceIdentity, sourceIdentity, StringComparison.Ordinal));
            if (record == null) return Task.FromResult<AnalysisResult?>(null);
            return Task.FromResult(Results.SingleOrDefault(r => r.ObservationId == record.ObservationId));
        }

        public async IAsyncEnumerable<AnalysisResult> StreamByIdentityPrefixAsync(
            string identityPrefix,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Dictionary<Guid, string> identities = Records.ToDictionary(r => r.ObservationId, r => r.SourceIdentity);
            foreach (AnalysisResult result in Results
                         .Where(r => identities.TryGetValue(r.ObservationId, out string? id) &&
                                     id.StartsWith(identityPrefix, StringComparison.Ordinal))
                         .OrderBy(r => identities[r.ObservationId], StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return result;
            }

            await Task.CompletedTask;
        }

        /// <summary>Captures the immutable report rows for byte-level comparison.</summary>
        public Task PublishAsync(IReadOnlyList<AnalysisReportRow> rows, CancellationToken cancellationToken)
        {
            Reports = rows;
            return Task.CompletedTask;
        }

        public async Task PublishStreamingAsync(
            IAsyncEnumerable<AnalysisReportRow> rows,
            CancellationToken cancellationToken)
        {
            List<AnalysisReportRow> collected = [];
            await foreach (AnalysisReportRow row in rows.WithCancellation(cancellationToken))
                collected.Add(row);
            Reports = collected;
        }
    }
}