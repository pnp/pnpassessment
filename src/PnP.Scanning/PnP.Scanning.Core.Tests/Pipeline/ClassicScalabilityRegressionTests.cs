#nullable enable
using System.Globalization;
using System.Text;
using System.Text.Json;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.ClassicPages;
using PnP.Scanning.Core.ClassicPages.Analysis.Module;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Collection.File;
using PnP.Scanning.Core.ClassicPages.Collection.Module;
using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Contracts.List;
using PnP.Scanning.Core.ClassicPages.Contracts.Module;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using PnP.Scanning.Core.ClassicPages.Contracts.Site;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;
using PnP.Scanning.Core.Pipeline.Analysis.Module;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Orchestration;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;
using Xunit;

namespace PnP.Scanning.Core.Tests.Pipeline;

/// <summary>
/// Regression tests for bounded O(1 Web) memory, streaming manifests, per-Web report rows, gzip compression,
/// and single-copy ASPX source byte persistence.
/// </summary>
[Trait("Category", "Pipeline")]
public sealed class ClassicScalabilityRegressionTests
{
    [Fact]
    public void CollectionJson_compresses_realistic_aspx_and_handles_small_incompressible_and_corrupt_json()
    {
        // Realistic SharePoint WebPartPage markup with unique GUIDs, zones, web part XML, and varied properties.
        StringBuilder realistic = new();
        realistic.AppendLine("<%@ Page Language=\"C#\" Inherits=\"Microsoft.SharePoint.WebPartPages.WebPartPage, Microsoft.SharePoint\" %>");
        realistic.AppendLine("<%@ Register TagPrefix=\"WebPartPages\" Namespace=\"Microsoft.SharePoint.WebPartPages\" %>");
        realistic.AppendLine("<asp:Content ContentPlaceHolderId=\"PlaceHolderMain\" runat=\"server\">");
        for (int i = 0; i < 60; i++)
        {
            realistic.AppendLine(
                $"<WebPartPages:XsltListViewWebPart runat=\"server\" ID=\"g_{Guid.NewGuid():N}\" Title=\"Sales Report {i}\" " +
                $"ListName=\"{{{Guid.NewGuid():D}}}\" ViewGuid=\"{{{Guid.NewGuid():D}}}\" FrameType=\"Default\" ChromeType=\"TitleOnly\">" +
                $"<ParameterBindings><ParameterBinding Name=\"Item{i}\" Location=\"QueryString(id{i})\" DefaultValue=\"{i * 37}\" /></ParameterBindings>" +
                $"</WebPartPages:XsltListViewWebPart>");
        }
        realistic.AppendLine("</asp:Content>");

        AspxPageEvidence evidence = new(
            "Available",
            null,
            null,
            "PendingAnalysis",
            null,
            null,
            101,
            false,
            false,
            false,
            "Complete",
            DateTime.UnixEpoch,
            Encoding.UTF8.GetBytes(realistic.ToString()));

        byte[] compressed = CollectionJson.Bytes(evidence);
        byte[] plain = Encoding.UTF8.GetBytes(VersionedJson.From(evidence).Json);

        Assert.True(CollectionJson.IsGzip(compressed));
        Assert.True(compressed.Length < plain.Length / 2, $"Expected >2x compression on realistic ASPX, got {compressed.Length} vs {plain.Length}");

        AspxPageEvidence fromGzip = CollectionJson.Read<AspxPageEvidence>(compressed);
        AspxPageEvidence fromPlain = CollectionJson.Read<AspxPageEvidence>(plain);
        Assert.Equal(evidence.OriginalBytes, fromGzip.OriginalBytes);
        Assert.Equal(evidence.OriginalBytes, fromPlain.OriginalBytes);

        // Small payload & incompressible random bytes round-trip cleanly without error.
        byte[] small = CollectionJson.Bytes(new { ok = true });
        Assert.True(CollectionJson.Read<JsonElement>(small).GetProperty("ok").GetBoolean());
        byte[] randomBytes = new byte[4096];
        new Random(42).NextBytes(randomBytes);
        byte[] randomCompressed = CollectionJson.Bytes(randomBytes);
        Assert.Equal(randomBytes, CollectionJson.Read<byte[]>(randomCompressed));

        // Malformed plain and gzipped JSON at root, nested value, or EOF normalizes to SnapshotIntegrityException.
        static byte[] GzipUtf8(string text)
        {
            using MemoryStream ms = new();
            using (System.IO.Compression.GZipStream gz = new(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                gz.Write(Encoding.UTF8.GetBytes(text));
            return ms.ToArray();
        }

        foreach (string malformed in new[]
                 {
                     "{not-valid-json",
                     "{\"schemaVersion\":1,\"value\":{\"items\":[}}",
                     "{\"schemaVersion\":1,\"value\":{\"nested\":{\"x\":}}}",
                     "{\"schemaVersion\":1,\"value\":{\"a\":1",
                 })
        {
            SnapshotIntegrityException plainErr = Assert.Throws<SnapshotIntegrityException>(() =>
                CollectionJson.Read<JsonElement>(Encoding.UTF8.GetBytes(malformed)));
            Assert.IsAssignableFrom<JsonException>(plainErr.InnerException);

            SnapshotIntegrityException gzipErr = Assert.Throws<SnapshotIntegrityException>(() =>
                CollectionJson.Read<JsonElement>(GzipUtf8(malformed)));
            Assert.IsAssignableFrom<JsonException>(gzipErr.InnerException);
        }

        // Non-object roots and invalid/missing envelope metadata throw ArgumentException.
        foreach (string badEnvelope in new[]
                 {
                     "[1,2,3]",
                     "\"scalar\"",
                     "null",
                     "{\"schemaVersion\":0,\"value\":\"x\"}",
                     "{\"schemaVersion\":\"bad\",\"value\":\"x\"}",
                     "{\"value\":\"x\"}",
                     "{\"schemaVersion\":1}",
                 })
        {
            Assert.Throws<ArgumentException>(() =>
                CollectionJson.Read<JsonElement>(Encoding.UTF8.GetBytes(badEnvelope)));
            Assert.Throws<ArgumentException>(() =>
                CollectionJson.Read<JsonElement>(GzipUtf8(badEnvelope)));
        }

        // Syntactically valid JSON rejected by a domain converter propagates the original JsonException.
        string badRowTypeJson = "{\"schemaVersion\":1,\"value\":{\"RecordKey\":\"k\",\"RowType\":1}}";
        Assert.Throws<JsonException>(() =>
            CollectionJson.Read<DiscoveryEvidence>(Encoding.UTF8.GetBytes(badRowTypeJson)));
        Assert.Throws<JsonException>(() =>
            CollectionJson.Read<DiscoveryEvidence>(GzipUtf8(badRowTypeJson)));
    }

    [Fact]
    public async Task Large_aspx_source_bytes_live_once_compressed_and_never_leak_into_inventory_reports_spfiles_or_csv()
    {
        using StoreCase data = new("classic-aspx-single-copy");
        Guid siteId = Guid.NewGuid();
        Guid webId = Guid.NewGuid();
        Guid fileId = Guid.NewGuid();
        string siteUrl = "https://contoso.sharepoint.com/sites/largeaspx";
        string webKey = CollectionJson.WebKey(siteUrl, "/");

        // 512 KB ASPX payload simulating large custom pages.
        string rawMarkup = "<%@ Page Language=\"C#\" Inherits=\"Microsoft.SharePoint.WebPartPages.WebPartPage\" %>\n" +
                           string.Concat(Enumerable.Repeat("<div>classic content block</div>\n", 16000));
        byte[] rawBytes = Encoding.UTF8.GetBytes(rawMarkup);
        string expectedSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rawBytes)).ToLowerInvariant();

        AspxPageEvidence fullEvidence = new(
            "Available",
            null,
            null,
            "PendingAnalysis",
            null,
            null,
            101,
            false,
            false,
            false,
            "Complete",
            DateTime.UnixEpoch,
            rawBytes);
        string fullEvidenceJson = JsonSerializer.Serialize(fullEvidence);
        string strippedEvidenceJson = FileInventoryReader.StripOriginalBytes(fullEvidenceJson);
        Assert.True(strippedEvidenceJson.Length < 512);
        Assert.Null(JsonSerializer.Deserialize<AspxPageEvidence>(strippedEvidenceJson)!.OriginalBytes);

        // Seed collection snapshot matching production FileInventoryReader (AspxSource holds raw bytes; FileInventory holds stripped metadata).
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);
        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment",
            new ClassicCollectionScope(
                [siteUrl],
                [new SiteCollectionScope(siteUrl, [new WebScope(siteUrl, "/", "STS#0")], SourceReadState.Complete)],
                true,
                new ClassicCollectionOptions(false, true, true, false, 14, ""),
                DateTime.UnixEpoch,
                DateTime.UnixEpoch,
                []));
        await CommitAsync(writer, assessmentId, "WebFacts", webKey,
            new WebFacts(siteUrl, "/", "STS#0", siteId, webId, DateTime.UnixEpoch, [], [], "SitePages/Home.aspx",
                SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null, SourceReadState.NotAttempted,
                SourceReadState.Complete));
        await CommitAsync(writer, assessmentId, "AspxSource", $"{siteId:D}|{fileId:D}", fullEvidenceJson);
        await CommitAsync(writer, assessmentId, "FileInventory", webKey,
            new WebFileInventory(
                siteUrl,
                "/",
                [],
                [
                    new PhysicalFileFacts
                    {
                        ScanId = assessmentId,
                        SiteCollectionId = siteId,
                        FileUniqueId = fileId,
                        WebId = webId,
                        SiteUrl = siteUrl,
                        WebUrl = "/",
                        ServerRelativeUrl = "/sites/largeaspx/SitePages/Large.aspx",
                        FileName = "Large.aspx",
                        Length = rawBytes.LongLength,
                        FileReadState = "Available",
                        CoverageState = "Observed",
                        AspxEvidenceJson = strippedEvidenceJson,
                    },
                ]));
        await CommitAsync(writer, assessmentId, "ListItemQueries", webKey,
            new WebListItemQueries(siteUrl, "/", [], SourceReadState.Complete));

        // Verify FileInventory BLOB on disk is tiny while AspxSource is heavily compressed.
        using (ScanContext db = data.Store.CreateContext(assessmentId, readOnly: true))
        {
            SourceObservationRow inventoryRow = await db.SourceObservations.SingleAsync(x => x.SourceIdentity == "FileInventory:" + webKey);
            SourceObservationRow aspxSourceRow = await db.SourceObservations.SingleAsync(x => x.SourceIdentity == $"AspxSource:{siteId:D}|{fileId:D}");
            Assert.True(inventoryRow.Length < 4096, $"FileInventory BLOB should be tiny, was {inventoryRow.Length}");
            Assert.True(aspxSourceRow.Length < rawBytes.Length / 10, $"AspxSource BLOB should be compressed, was {aspxSourceRow.Length} vs {rawBytes.Length}");
        }

        await writer.SealAsync(default);
        Guid analysisRunId = await StartClassicAnalysisAsync(data.Store, assessmentId, snapshotId);

        ClassicPageAnalysisModule module = new();
        await new AnalysisExecutor().ExecuteAsync(
            module,
            data.Store.SnapshotReader(assessmentId, snapshotId),
            data.Store.ResultWriter(assessmentId, analysisRunId),
            VersionedJson.Empty,
            threads: 2,
            default);
        await module.FinalizeAsync(
            data.Store.SnapshotReader(assessmentId, snapshotId),
            data.Store.ResultReader(assessmentId, analysisRunId),
            data.Store.ReportWriter(assessmentId, analysisRunId),
            VersionedJson.Empty,
            default);
        await data.Store.FinishAnalysisAsync(assessmentId, analysisRunId);
        await data.Store.MaterializeClassicAsync(assessmentId, analysisRunId, default);

        using ScanContext check = data.Store.CreateContext(assessmentId, readOnly: true);
        // Report rows, SPFiles, and exported aspx.csv must carry parsed handler/SHA256 with ZERO OriginalBytes.
        SPFile savedFile = await check.SPFiles.SingleAsync();
        Assert.NotNull(savedFile.AspxEvidenceJson);
        Assert.True(savedFile.AspxEvidenceJson!.Length < 1024);
        AspxPageEvidence materialized = JsonSerializer.Deserialize<AspxPageEvidence>(savedFile.AspxEvidenceJson)!;
        Assert.Null(materialized.OriginalBytes);
        Assert.Equal("Microsoft.SharePoint.WebPartPages.WebPartPage", materialized.PageHandler);
        Assert.Equal(expectedSha, materialized.SourceSha256);

        string exportDir = Path.Combine(data.DirectoryPath, "export");
        Directory.CreateDirectory(exportDir);
        await ClassicReportCsvProjection.ExportAsync(
            check,
            assessmentId,
            exportDir,
            new CsvConfiguration(CultureInfo.InvariantCulture) { Delimiter = "," });
        string aspxCsv = await File.ReadAllTextAsync(Path.Combine(exportDir, ClassicReportCsvProjection.AspxCsv));
        Assert.True(aspxCsv.Length < 4096, $"aspx.csv must not embed raw ASPX bytes (was {aspxCsv.Length} bytes)");
        Assert.Contains("Microsoft.SharePoint.WebPartPages.WebPartPage", aspxCsv);
        Assert.Contains(expectedSha, aspxCsv);
    }

    [Fact]
    public async Task Streaming_manifest_and_per_web_report_rows_stay_bounded_across_many_webs()
    {
        const int webCount = 24;
        using StoreCase data = new("classic-scale-many-webs");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);

        List<SiteCollectionScope> siteScopes = [];
        List<string> siteUrls = [];
        for (int s = 0; s < 6; s++)
        {
            string siteUrl = $"https://contoso.sharepoint.com/sites/scale-{s:D2}";
            siteUrls.Add(siteUrl);
            List<WebScope> webs = [];
            for (int w = 0; w < webCount / 6; w++)
                webs.Add(new WebScope(siteUrl, w == 0 ? "/" : $"/sub{w}", "STS#0"));
            siteScopes.Add(new SiteCollectionScope(siteUrl, webs.ToArray(), SourceReadState.Complete));
        }

        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment",
            new ClassicCollectionScope(
                siteUrls.ToArray(),
                siteScopes.ToArray(),
                true,
                new ClassicCollectionOptions(false, true, true, false, 14, ""),
                DateTime.UnixEpoch,
                DateTime.UnixEpoch,
                []));

        foreach (SiteCollectionScope site in siteScopes)
        {
            Guid siteId = Guid.NewGuid();
            foreach (WebScope web in site.Webs)
            {
                Guid webId = Guid.NewGuid();
                Guid fileId = Guid.NewGuid();
                string webKey = CollectionJson.WebKey(site.SiteUrl, web.WebUrl);
                string pagePath = (web.WebUrl == "/" ? "" : web.WebUrl) + "/SitePages/Home.aspx";
                byte[] markup = Encoding.UTF8.GetBytes("<%@ Page Language=\"C#\" Inherits=\"Microsoft.SharePoint.WebPartPages.WikiEditPage\" %>");
                string fullEvidence = JsonSerializer.Serialize(new AspxPageEvidence(
                    "Available", null, null, "PendingAnalysis", null, null, 101, false, false, false,
                    "Complete", DateTime.UnixEpoch, markup));

                await CommitAsync(writer, assessmentId, "WebFacts", webKey,
                    new WebFacts(site.SiteUrl, web.WebUrl, "STS#0", siteId, webId, DateTime.UnixEpoch, [], [],
                        "SitePages/Home.aspx", SourceReadState.Complete, false, SourceReadState.Complete, null,
                        1033, null, SourceReadState.NotAttempted, SourceReadState.Complete));
                await CommitAsync(writer, assessmentId, "AspxSource", $"{siteId:D}|{fileId:D}", fullEvidence);
                await CommitAsync(writer, assessmentId, "FileInventory", webKey,
                    new WebFileInventory(
                        site.SiteUrl,
                        web.WebUrl,
                        [],
                        [
                            new PhysicalFileFacts
                            {
                                ScanId = assessmentId,
                                SiteCollectionId = siteId,
                                FileUniqueId = fileId,
                                WebId = webId,
                                SiteUrl = site.SiteUrl,
                                WebUrl = web.WebUrl,
                                ServerRelativeUrl = $"/sites/scale{pagePath}",
                                FileName = "Home.aspx",
                                Length = markup.LongLength,
                                FileReadState = "Available",
                                CoverageState = "Observed",
                                AspxEvidenceJson = FileInventoryReader.StripOriginalBytes(fullEvidence),
                            },
                        ]));
                await CommitAsync(writer, assessmentId, "ListItemQueries", webKey,
                    new WebListItemQueries(site.SiteUrl, web.WebUrl, [], SourceReadState.Complete));
            }
        }

        await writer.SealAsync(default);
        using (ScanContext db = data.Store.CreateContext(assessmentId, readOnly: true))
        {
            SourceSnapshotRow snap = await db.SourceSnapshots.SingleAsync();
            Assert.True(snap.ManifestJson!.Length < 512, $"ManifestJson must stay O(1), was {snap.ManifestJson.Length}");
            Assert.True(snap.MemberIdsJson!.Length < 256, $"MemberIdsJson must stay O(1), was {snap.MemberIdsJson.Length}");
        }

        Guid analysisRunId = await StartClassicAnalysisAsync(data.Store, assessmentId, snapshotId);
        ClassicPageAnalysisModule module = new();
        await new AnalysisExecutor().ExecuteAsync(
            module,
            data.Store.SnapshotReader(assessmentId, snapshotId),
            data.Store.ResultWriter(assessmentId, analysisRunId),
            VersionedJson.Empty,
            threads: 4,
            default);
        await module.FinalizeAsync(
            data.Store.SnapshotReader(assessmentId, snapshotId),
            data.Store.ResultReader(assessmentId, analysisRunId),
            data.Store.ReportWriter(assessmentId, analysisRunId),
            VersionedJson.Empty,
            default);
        await data.Store.FinishAnalysisAsync(assessmentId, analysisRunId);
        await data.Store.MaterializeClassicAsync(assessmentId, analysisRunId, default);

        using ScanContext verify = data.Store.CreateContext(assessmentId, readOnly: true);
        Assert.Equal(webCount, await verify.AnalysisReportRows.CountAsync(r => r.Kind == ClassicCompatibility.WebKind));
        Assert.Equal(1, await verify.AnalysisReportRows.CountAsync(r => r.Kind == ClassicCompatibility.ScopeKind));
        Assert.Equal(webCount, await verify.ClassicPages.CountAsync());
        Assert.Equal(webCount, await verify.ClassicWebSummaries.CountAsync());
        Assert.Equal(6, await verify.ClassicSiteSummaries.CountAsync());

        string exportDir = Path.Combine(data.DirectoryPath, "scale-export");
        Directory.CreateDirectory(exportDir);
        await ClassicReportCsvProjection.ExportAsync(
            verify,
            assessmentId,
            exportDir,
            new CsvConfiguration(CultureInfo.InvariantCulture) { Delimiter = "," });
        Assert.Equal(webCount + 1, (await File.ReadAllLinesAsync(Path.Combine(exportDir, ClassicReportCsvProjection.PagesCsv))).Length);
        Assert.Equal(webCount + 1, (await File.ReadAllLinesAsync(Path.Combine(exportDir, ClassicReportCsvProjection.AspxCsv))).Length);
        Assert.Equal(6 + 1, (await File.ReadAllLinesAsync(Path.Combine(exportDir, "classicsitesummaries.csv"))).Length);
    }

    [Fact]
    public void CollectionJson_rejects_empty_and_corrupt_gzip_payloads()
    {
        Assert.Throws<SnapshotIntegrityException>(() => CollectionJson.Read<string>(Array.Empty<byte>()));
        Assert.Throws<SnapshotIntegrityException>(() => CollectionJson.Read<string>([0x1F, 0x8B, 0x08, 0x00, 0xFF]));
        byte[] corruptDeflate = [0x1F, 0x8B, 0x08, 0x00, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0];
        Assert.Throws<SnapshotIntegrityException>(() => CollectionJson.Read<string>(corruptDeflate));
    }

    [Fact]
    public async Task PublishStreamingAsync_validates_idempotent_replay_and_rejects_changed_or_truncated_replay()
    {
        using StoreCase data = new("classic-streaming-replay");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);
        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment", new { ok = true });
        SnapshotInfo sealedInfo = await writer.SealAsync(default);
        Guid analysisRunId = await StartClassicAnalysisAsync(data.Store, assessmentId, snapshotId);

        IAnalysisResultWriter resultWriter = data.Store.ResultWriter(assessmentId, analysisRunId);
        foreach (Guid id in sealedInfo.ObservationIds)
            await resultWriter.WriteAsync(
                new AnalysisResult(id, AnalysisOutcome.Analyzed, "ok", VersionedJson.From(new { ok = true })),
                default);

        AnalysisReportRow[] rows =
        [
            new("RowA", "k1", 0, VersionedJson.From(new { n = 1 })),
            new("RowB", "k2", 1, VersionedJson.From(new { n = 2 })),
        ];

        static async IAsyncEnumerable<AnalysisReportRow> Stream(IEnumerable<AnalysisReportRow> items)
        {
            foreach (AnalysisReportRow item in items)
                yield return item;
            await Task.CompletedTask;
        }

        IAnalysisReportWriter reportWriter = data.Store.ReportWriter(assessmentId, analysisRunId);
        await reportWriter.PublishStreamingAsync(Stream(rows), default);
        // Exact replay succeeds without buffering all rows in memory.
        await reportWriter.PublishStreamingAsync(Stream(rows), default);
        // Truncated replay fails.
        await Assert.ThrowsAsync<SnapshotIntegrityException>(() =>
            reportWriter.PublishStreamingAsync(Stream(rows.Take(1)), default));
        // Mutated payload replay fails.
        await Assert.ThrowsAsync<SnapshotIntegrityException>(() =>
            reportWriter.PublishStreamingAsync(
                Stream([rows[0], rows[1] with { Payload = VersionedJson.From(new { n = 999 }) }]),
                default));
        // Duplicate (Kind, Key) fails with ArgumentException.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            reportWriter.PublishStreamingAsync(Stream([rows[0], rows[0]]), default));
    }

    [Fact]
    public async Task Legacy_v1_snapshot_format_is_rejected_with_explicit_version_error()
    {
        using StoreCase data = new("classic-v1-snapshot-rejection");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);
        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment", new { ok = true });
        await writer.SealAsync(default);

        // Downgrade FormatVersion to 1 (simulating a snapshot sealed by v1.17.0).
        using (ScanContext db = data.Store.CreateContext(assessmentId))
        {
            SourceSnapshotRow snap = await db.SourceSnapshots.SingleAsync();
            Assert.Equal(SnapshotManifest.CurrentFormatVersion, snap.FormatVersion);
            snap.FormatVersion = SnapshotManifest.LegacyFormatVersion;
            snap.ManifestJson = "{\"FormatVersion\":1,\"Members\":[]}";
            snap.ManifestDigest = SnapshotManifest.Digest(snap.ManifestJson);
            await db.SaveChangesAsync();
        }

        ISnapshotReader reader = data.Store.SnapshotReader(assessmentId, snapshotId);
        NotSupportedException ex = await Assert.ThrowsAsync<NotSupportedException>(() => reader.OpenAsync(default));
        Assert.Contains("format version 1", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compatibility_mappers_preserve_every_property_of_SPFile_and_ClassicPageWebPart()
    {
        PhysicalFileFacts file = new()
        {
            SiteCollectionId = Guid.NewGuid(),
            FileUniqueId = Guid.NewGuid(),
            ScanId = Guid.NewGuid(),
            WebId = Guid.NewGuid(),
            ListId = Guid.NewGuid(),
            FolderUniqueId = Guid.NewGuid(),
            ListItemId = 42,
            Length = 123456L,
            SiteUrl = "https://contoso.sharepoint.com/sites/a",
            WebUrl = "/sub",
            ServerRelativeUrl = "/sites/a/sub/Pages/Default.aspx",
            FileName = "Default.aspx",
            ContentTypeId = "0x010100C5",
            CustomizedPageStatus = "Customized",
            SetupPath = "SiteTemplates\\STS\\default.aspx",
            FileReadState = "Available",
            FileErrorCodes = "E1",
            FileErrorDetail = "detail",
            ProvenanceJson = "[{\"s\":\"test\"}]",
            CoverageState = "Observed",
            FirstObservedAtUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            ObservedAtUtc = new DateTime(2026, 1, 3, 4, 5, 6, DateTimeKind.Utc),
            ClientSideApplicationId = "b6917cb1-93a0-4b97-a84d-7cf49975d4ec",
            HtmlFileType = "SharePoint.WebPartPage.Document",
            FileType = "aspx",
            BSN = "10",
            WikiFieldHasValue = true,
            ItemMetadataReadState = "Available",
            ItemMetadataFieldStatesJson = "{\"NoExecute\":\"value\"}",
            NoExecuteRaw = "0",
            NoExecuteSource = "SPO.ListItem.NoExecute",
            NoExecuteReadState = "Available",
            AspxEvidenceJson = "{\"PageHandler\":\"System.Web.UI.Page\"}",
        };
        SPFile mappedFile = ClassicCompatibility.ToSPFile(file);
        foreach (System.Reflection.PropertyInfo destProp in typeof(SPFile).GetProperties())
        {
            System.Reflection.PropertyInfo? srcProp = typeof(PhysicalFileFacts).GetProperty(destProp.Name);
            Assert.NotNull(srcProp);
            Assert.Equal(srcProp!.GetValue(file), destProp.GetValue(mappedFile));
        }

        ClassicPageWebPartRow part = new()
        {
            ScanId = Guid.NewGuid(),
            SiteUrl = "https://contoso.sharepoint.com/sites/a",
            WebUrl = "/",
            PageUrl = "/sites/a/SitePages/Home.aspx",
            WebPartIndex = 3,
            WebPartType = "Microsoft.SharePoint.WebPartPages.ContentEditorWebPart",
            WebPartTypeShort = "ContentEditorWebPart",
            WebPartTitle = "Banner",
            WebPartProperties = "{\"Content\":\"Hello\"}",
            ZoneId = "TopZone",
            Row = 1,
            Column = 2,
            Order = 5,
            Hidden = true,
            IsClosed = true,
            IsMappable = true,
        };
        ClassicPageWebPart mappedPart = ClassicCompatibility.ToLegacyWebPart(part);
        foreach (System.Reflection.PropertyInfo destProp in typeof(ClassicPageWebPart).GetProperties())
        {
            System.Reflection.PropertyInfo? srcProp = typeof(ClassicPageWebPartRow).GetProperty(destProp.Name);
            Assert.NotNull(srcProp);
            Assert.Equal(srcProp!.GetValue(part), destProp.GetValue(mappedPart));
        }
    }

    [Fact]
    public async Task PublishingLayoutReader_lru_eviction_preserves_active_site_seeds_beyond_capacity()
    {
        PnP.Scanning.Core.ClassicPages.Collection.Page.PublishingLayoutReader reader = new(maxEntries: 16);
        Guid activeSite = Guid.NewGuid();
        Uri activeSiteUri = new("https://contoso.sharepoint.com/sites/active");
        string activeLayout = "/sites/active/_catalogs/masterpage/CustomLayout.aspx";
        reader.Seed(activeSite, activeLayout, "Customized");

        // Exceed capacity with 40 other sites while keeping activeSite recently used.
        for (int i = 0; i < 40; i++)
        {
            reader.Seed(Guid.NewGuid(), $"/sites/other{i}/_catalogs/masterpage/Layout{i}.aspx", "Uncustomized");
            if (i % 5 == 0) reader.Seed(activeSite, activeLayout, "Customized");
        }

        int liveCalls = 0;
        ClassicPublishingLayoutSource result = await reader.ReadAsync(
            activeSite,
            activeSiteUri,
            activeLayout,
            _ =>
            {
                liveCalls++;
                return Task.FromResult("LiveFallback");
            },
            default);
        Assert.Equal(0, liveCalls);
        Assert.Equal("Customized", result.CustomizedPageStatusRaw);
    }

    [Fact]
    public void ResolveOwnerSite_matches_longest_prefix_in_o1_path_depth()
    {
        Dictionary<string, string> lookup = PipelineStore.BuildSitePrefixLookup(
        [
            "https://contoso.sharepoint.com",
            "https://contoso.sharepoint.com/sites/hr",
            "https://contoso.sharepoint.com/sites/hr/subsite",
        ]);
        Assert.Equal(
            "https://contoso.sharepoint.com/sites/hr/subsite",
            PipelineStore.ResolveOwnerSite("https://contoso.sharepoint.com/sites/hr/subsite/Pages/Default.aspx?ID=1", lookup));
        Assert.Equal(
            "https://contoso.sharepoint.com/sites/hr",
            PipelineStore.ResolveOwnerSite("https://contoso.sharepoint.com/sites/hr/SitePages/Home.aspx#top", lookup));
        Assert.Equal(
            "https://contoso.sharepoint.com",
            PipelineStore.ResolveOwnerSite("https://contoso.sharepoint.com/SitePages/Root.aspx", lookup));
        Assert.Null(PipelineStore.ResolveOwnerSite("https://other.sharepoint.com/sites/hr/Home.aspx", lookup));
    }

    [Fact]
    public async Task Report_digest_ordering_matches_ordinal_binary_collation_for_mixed_case_keys()
    {
        using StoreCase data = new("classic-digest-collation");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);
        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment", new { ok = true });
        SnapshotInfo sealedInfo = await writer.SealAsync(default);
        Guid analysisRunId = await StartClassicAnalysisAsync(data.Store, assessmentId, snapshotId);

        IAnalysisResultWriter resultWriter = data.Store.ResultWriter(assessmentId, analysisRunId);
        foreach (Guid id in sealedInfo.ObservationIds)
            await resultWriter.WriteAsync(
                new AnalysisResult(id, AnalysisOutcome.Analyzed, "ok", VersionedJson.From(new { ok = true })),
                default);

        // Mixed-case & punctuation keys where case-insensitive vs BINARY/Ordinal collation diverge ('Z' < '_' < 'a' < '~').
        AnalysisReportRow[] rows =
        [
            new("k", "a", 0, VersionedJson.From(new { v = 1 })),
            new("k", "Z", 1, VersionedJson.From(new { v = 2 })),
            new("k", "_", 2, VersionedJson.From(new { v = 3 })),
            new("k", "~", 3, VersionedJson.From(new { v = 4 })),
            new("K", "a", 4, VersionedJson.From(new { v = 5 })),
        ];

        static async IAsyncEnumerable<AnalysisReportRow> Stream(IEnumerable<AnalysisReportRow> items)
        {
            foreach (AnalysisReportRow item in items) yield return item;
            await Task.CompletedTask;
        }

        await data.Store.ReportWriter(assessmentId, analysisRunId).PublishStreamingAsync(Stream(rows), default);
        using ScanContext db = data.Store.CreateContext(assessmentId, readOnly: true);
        AnalysisRunRow run = await db.AnalysisRuns.SingleAsync();
        Assert.Equal(AnalysisReportDigest.Compute(rows), run.ReportDigest);
        IReadOnlyList<AnalysisReportRow> readBack =
            await data.Store.ReportReader(assessmentId, analysisRunId).ReadAsync(default);
        Assert.Equal(rows.Length, readBack.Count);
    }

    [Fact]
    public async Task AcquisitionJournal_deduplicates_repeated_identity_during_fresh_collection()
    {
        using StoreCase data = new("classic-journal-fresh-dedup");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ICollectionJournal journalWriter = data.Store.CollectionJournal(assessmentId, snapshotId, collectionId);
        AcquisitionJournal journal = new(new CollectionContext(
            ClassicContentFixture.MakeOptions(),
            VersionedJson.Empty,
            null,
            new ForbiddenOnlineEnvironment(),
            assessmentId,
            journalWriter));
        await journal.InitializeAsync(default);

        int calls = 0;
        string first = await journal.ReadOrAcquireAsync("WebFacts", "https://contoso.sharepoint.com/sites/a|/", () =>
        {
            calls++;
            return Task.FromResult("acquired-once");
        }, default);
        string second = await journal.ReadOrAcquireAsync("WebFacts", "https://contoso.sharepoint.com/sites/a|/", () =>
        {
            calls++;
            return Task.FromResult("should-not-run");
        }, default);

        Assert.Equal(1, calls);
        Assert.Equal("acquired-once", first);
        Assert.Equal("acquired-once", second);
        using ScanContext db = data.Store.CreateContext(assessmentId, readOnly: true);
        Assert.Equal(1, await db.SourceObservations.CountAsync());
    }

    [Fact]
    public async Task StreamHeadersAsync_keyset_pagination_returns_all_observations_in_binary_order_across_multiple_batches()
    {
        const int total = 1100; // 2 full 512-row pages + 76-row final page
        using StoreCase data = new("classic-keyset-pagination");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        string[] prefixes = ["A", "Z", "_", "a", "~"];
        List<string> expected = new(total);
        using (ScanContext db = data.Store.CreateContext(assessmentId))
        {
            byte[] payload = CollectionJson.Bytes(new { ok = true });
            string sha = SnapshotManifest.Digest(payload);
            for (int i = 0; i < total; i++)
            {
                string identity = $"{prefixes[i % prefixes.Length]}:item:{i:D4}";
                expected.Add(identity);
                db.SourceObservations.Add(new SourceObservationRow
                {
                    ObservationId = Guid.NewGuid(),
                    SnapshotId = snapshotId,
                    SourceIdentity = identity,
                    AcquisitionStatus = AcquisitionStatus.Complete,
                    MetadataJson = VersionedJson.From(new { kind = "Synthetic", key = i }).Json,
                    RawBytes = payload,
                    Length = payload.LongLength,
                    Sha256 = sha,
                });
            }

            PhaseRunRow run = await db.PhaseRuns.SingleAsync(x => x.RunId == collectionId);
            run.CompletedRecords = total;
            await db.SaveChangesAsync();
        }

        expected.Sort(StringComparer.Ordinal);

        // Verify collection journal keyset pagination before sealing.
        ICollectionJournal journal = data.Store.CollectionJournal(assessmentId, snapshotId, collectionId);
        List<string> journalOrder = [];
        await foreach (ObservationHeader header in journal.StreamHeadersAsync(default))
            journalOrder.Add(header.SourceIdentity);
        Assert.Equal(expected, journalOrder);

        // Seal and verify sealed snapshot reader keyset pagination.
        await data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId).SealAsync(default);
        ISnapshotReader reader = data.Store.SnapshotReader(assessmentId, snapshotId);
        List<string> readerOrder = [];
        await foreach (ObservationHeader header in reader.StreamHeadersAsync(default))
            readerOrder.Add(header.SourceIdentity);
        Assert.Equal(expected, readerOrder);
    }

    [Fact]
    public async Task EphemeralAuditIndex_aggregates_over_10000_unique_users_without_materializing_user_arrays()
    {
        using StoreCase data = new("classic-audit-high-users");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);
        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment", new { ok = true });
        SnapshotInfo sealedInfo = await writer.SealAsync(default);
        Guid analysisRunId = await StartClassicAnalysisAsync(data.Store, assessmentId, snapshotId);

        IAnalysisResultWriter resultWriter = data.Store.ResultWriter(assessmentId, analysisRunId);
        foreach (Guid id in sealedInfo.ObservationIds)
            await resultWriter.WriteAsync(
                new AnalysisResult(id, AnalysisOutcome.Analyzed, "ok", VersionedJson.From(new { ok = true })),
                default);

        string pageUrl = "https://contoso.sharepoint.com/sites/busy/SitePages/Hot.aspx";
        string[] users1 = Enumerable.Range(0, 6500).Select(i => $"u{i:D6}").ToArray();
        string[] users2 = Enumerable.Range(5500, 6500).Select(i => $"u{i:D6}").ToArray(); // 1,000 overlap => 12,000 unique

        static async IAsyncEnumerable<AnalysisReportRow> Stream(IEnumerable<AnalysisReportRow> items)
        {
            foreach (AnalysisReportRow item in items) yield return item;
            await Task.CompletedTask;
        }

        AnalysisReportRow[] rows =
        [
            ClassicCompatibility.CreateAuditReportRow(0, [new Core.ClassicPages.Analysis.Audit.ClassicAuditPageStats(pageUrl, 7000, 1, 5, users1)]),
            ClassicCompatibility.CreateAuditReportRow(1, [new Core.ClassicPages.Analysis.Audit.ClassicAuditPageStats(pageUrl, 8000, 0, 7, users2)]),
        ];
        await data.Store.ReportWriter(assessmentId, analysisRunId).PublishStreamingAsync(Stream(rows), default);

        using ScanContext db = data.Store.CreateContext(assessmentId, readOnly: true);
        await using EphemeralAuditIndex index = await EphemeralAuditIndex.BuildAsync(
            db,
            analysisRunId,
            ["https://contoso.sharepoint.com/sites/busy"],
            default);
        string locatorKey = Core.ClassicPages.Analysis.Audit.ClassicPageAuditAnalysis.LocatorKey(pageUrl);
        AggregatedAuditUsage? usage = index.LookupAggregated(locatorKey, null);
        Assert.NotNull(usage);
        Assert.Equal(15000, usage!.Value.Views);
        Assert.Equal(1, usage.Value.Creates);
        Assert.Equal(12, usage.Value.Edits);
        // Distinct user counts saturate at ClassicPageAuditAnalysis.MaxUniqueUsers (10,000) identically across SQLite & CSV.
        Assert.Equal(Core.ClassicPages.Analysis.Audit.ClassicPageAuditAnalysis.MaxUniqueUsers, usage.Value.UniqueUsers);
    }

    [Fact]
    public async Task Audit_materialization_aggregates_over_500_locators_across_chunks_with_partial_status()
    {
        const int locatorCount = 550; // crosses 500-row keyset materialization batch boundary
        using StoreCase data = new("classic-audit-550-locators");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);

        string siteUrl = "https://contoso.sharepoint.com/sites/auditscale";
        Guid siteId = Guid.NewGuid();
        Guid webId = Guid.NewGuid();
        string webKey = CollectionJson.WebKey(siteUrl, "/");
        DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime mid = new(2026, 1, 8, 0, 0, 0, DateTimeKind.Utc);
        DateTime end = new(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);

        ClassicCollectionScope scope = new(
            [siteUrl],
            [new SiteCollectionScope(siteUrl, [new WebScope(siteUrl, "/", "STS#0")], SourceReadState.Complete)],
            true,
            new ClassicCollectionOptions(false, false, true, false, 14, ""),
            start,
            end,
            []);
        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment", scope);
        await CommitAsync(writer, assessmentId, "WebFacts", webKey,
            new WebFacts(siteUrl, "/", "STS#0", siteId, webId, start, [], [], "SitePages/Home.aspx",
                SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null, SourceReadState.NotAttempted,
                SourceReadState.Complete));
        await CommitAsync(writer, assessmentId, "FileInventory", webKey, new WebFileInventory(siteUrl, "/", [], []));
        await CommitAsync(writer, assessmentId, "ListItemQueries", webKey,
            new WebListItemQueries(siteUrl, "/", [], SourceReadState.Complete));
        await CommitAsync(writer, assessmentId, "AuditChunk", "0",
            new Core.ClassicPages.Contracts.Audit.ClassicPageAuditChunkSource(0, start, mid, "q0", "succeeded", null));
        await CommitAsync(writer, assessmentId, "AuditChunk", "1",
            new Core.ClassicPages.Contracts.Audit.ClassicPageAuditChunkSource(1, mid, end, "q1", "failed", "PartialTimeout"));

        SnapshotInfo sealedInfo = await writer.SealAsync(default);
        Guid analysisRunId = await StartClassicAnalysisAsync(data.Store, assessmentId, snapshotId);
        IAnalysisResultWriter resultWriter = data.Store.ResultWriter(assessmentId, analysisRunId);
        Guid[] auditChunkIds;
        using (ScanContext db = data.Store.CreateContext(assessmentId, readOnly: true))
        {
            auditChunkIds = await db.SourceObservations
                .Where(x => x.SnapshotId == snapshotId && x.SourceIdentity.StartsWith("AuditChunk:"))
                .Select(x => x.ObservationId)
                .ToArrayAsync();
        }
        foreach (Guid id in sealedInfo.ObservationIds)
            await resultWriter.WriteAsync(
                new AnalysisResult(id, AnalysisOutcome.Analyzed, "ok", VersionedJson.From(new { kind = "Synthetic" })),
                default);

        // Build 550 locators split across 2 audit chunks, with first 50 locators overlapping across both chunks.
        Core.ClassicPages.Analysis.Audit.ClassicAuditPageStats[] chunk0 = Enumerable.Range(0, 300)
            .Select(i => new Core.ClassicPages.Analysis.Audit.ClassicAuditPageStats(
                $"{siteUrl}/SitePages/Page{i:D4}.aspx", 2, 1, 0, ["u1", "u2"]))
            .ToArray();
        Core.ClassicPages.Analysis.Audit.ClassicAuditPageStats[] chunk1 = Enumerable.Range(0, 50)
            .Select(i => new Core.ClassicPages.Analysis.Audit.ClassicAuditPageStats(
                $"{siteUrl}/SitePages/Page{i:D4}.aspx", 3, 0, 1, ["u2", "u3"]))
            .Concat(Enumerable.Range(300, locatorCount - 300)
                .Select(i => new Core.ClassicPages.Analysis.Audit.ClassicAuditPageStats(
                    $"{siteUrl}/SitePages/Page{i:D4}.aspx", 1, 0, 0, ["u1"])))
            .ToArray();

        static async IAsyncEnumerable<AnalysisReportRow> Stream(IEnumerable<AnalysisReportRow> items)
        {
            foreach (AnalysisReportRow item in items) yield return item;
            await Task.CompletedTask;
        }

        AnalysisReportRow[] reportRows =
        [
            ClassicCompatibility.CreateWebReportRow(
                webKey,
                0,
                new WebFacts(siteUrl, "/", "STS#0", siteId, webId, start, [], [], "SitePages/Home.aspx",
                    SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null,
                    SourceReadState.NotAttempted, SourceReadState.Complete),
                [],
                [],
                [],
                [],
                null),
            ClassicCompatibility.CreateAuditReportRow(0, chunk0),
            ClassicCompatibility.CreateAuditReportRow(1, chunk1),
            ClassicCompatibility.CreateScopeReportRow(scope, [], auditChunkIds),
        ];

        await data.Store.ReportWriter(assessmentId, analysisRunId).PublishStreamingAsync(Stream(reportRows), default);
        await data.Store.FinishAnalysisAsync(assessmentId, analysisRunId);
        await data.Store.MaterializeClassicAsync(assessmentId, analysisRunId, default);

        using ScanContext check = data.Store.CreateContext(assessmentId, readOnly: true);
        // 550 locator rows + 1 partial-status site sentinel row.
        Assert.Equal(locatorCount + 1, await check.ClassicPageAuditUsages.CountAsync());
        ClassicPageAuditUsage overlapped = await check.ClassicPageAuditUsages
            .SingleAsync(x => x.PageUrl == "/sites/auditscale/SitePages/Page0000.aspx");
        Assert.Equal(5, overlapped.AuditViewsCount);
        Assert.Equal(1, overlapped.AuditCreatesCount);
        Assert.Equal(1, overlapped.AuditEditsCount);
        Assert.Equal(3, overlapped.AuditUniqueUsers);
        Assert.Equal("partial", overlapped.QueryStatus);
        Assert.Equal("PartialTimeout", overlapped.SkipReason);
    }

    [Fact]
    public async Task Large_non_page_discovery_is_chunked_and_file_inventory_analysis_result_stays_compact()
    {
        const int scopeRowCount = 2500; // expects 3 ClassicCompatibilityDiscovery chunks (1000 + 1000 + 500)
        using StoreCase data = new("classic-discovery-chunking");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);

        string siteUrl = "https://contoso.sharepoint.com/sites/manyfolders";
        Guid siteId = Guid.NewGuid();
        Guid webId = Guid.NewGuid();
        string webKey = CollectionJson.WebKey(siteUrl, "/");

        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment",
            new ClassicCollectionScope(
                [siteUrl],
                [new SiteCollectionScope(siteUrl, [new WebScope(siteUrl, "/", "STS#0")], SourceReadState.Complete)],
                true,
                new ClassicCollectionOptions(false, true, true, false, 14, ""),
                DateTime.UnixEpoch,
                DateTime.UnixEpoch,
                []));
        await CommitAsync(writer, assessmentId, "WebFacts", webKey,
            new WebFacts(siteUrl, "/", "STS#0", siteId, webId, DateTime.UnixEpoch, [], [], "SitePages/Home.aspx",
                SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null, SourceReadState.NotAttempted,
                SourceReadState.Complete));

        DiscoveryEvidence[] denseScopes = Enumerable.Range(0, scopeRowCount)
            .Select(i => new DiscoveryEvidence
            {
                ScanId = assessmentId,
                SiteUrl = siteUrl,
                WebUrl = "/",
                RecordKey = $"folder:{i:D5}",
                RowType = DiscoveryRowType.Scope,
                ScopeType = "Folder",
                Url = $"/sites/manyfolders/Shared Documents/Folder_{i:D5}",
                DiscoveryStatus = "Complete",
                EvidenceJson = $"{{\"folderIndex\":{i},\"detail\":\"{new string('x', 512)}\"}}",
                ObservedAtUtc = DateTime.UnixEpoch,
            })
            .ToArray();

        await CommitAsync(writer, assessmentId, "FileInventory", webKey,
            new WebFileInventory(siteUrl, "/", denseScopes, []));
        await CommitAsync(writer, assessmentId, "ListItemQueries", webKey,
            new WebListItemQueries(siteUrl, "/", [], SourceReadState.Complete));

        await writer.SealAsync(default);
        Guid analysisRunId = await StartClassicAnalysisAsync(data.Store, assessmentId, snapshotId);
        ClassicPageAnalysisModule module = new();
        await new AnalysisExecutor().ExecuteAsync(
            module,
            data.Store.SnapshotReader(assessmentId, snapshotId),
            data.Store.ResultWriter(assessmentId, analysisRunId),
            VersionedJson.Empty,
            threads: 2,
            default);
        await module.FinalizeAsync(
            data.Store.SnapshotReader(assessmentId, snapshotId),
            data.Store.ResultReader(assessmentId, analysisRunId),
            data.Store.ReportWriter(assessmentId, analysisRunId),
            VersionedJson.Empty,
            default);
        await data.Store.FinishAnalysisAsync(assessmentId, analysisRunId);
        await data.Store.MaterializeClassicAsync(assessmentId, analysisRunId, default);

        using ScanContext check = data.Store.CreateContext(assessmentId, readOnly: true);
        // FileInventory AnalysisResult must stay compact (deduplicated coverage summary, not 2,500 full Scope JSON blobs).
        AnalysisResultRow inventoryResult = (await check.AnalysisResults.AsNoTracking().ToListAsync())
            .Single(row => new VersionedJson(row.PayloadJson).Value.GetProperty("kind").GetString() == "FileInventory");
        Assert.True(inventoryResult.PayloadJson.Length < 4096,
            $"FileInventory AnalysisResult should be compact, was {inventoryResult.PayloadJson.Length} bytes");

        // ClassicCompatibilityWeb stays tiny; non-Page discovery rows are emitted in 3 chunks (1000 + 1000 + 500).
        AnalysisReportRowEntry webRow = await check.AnalysisReportRows.AsNoTracking()
            .SingleAsync(r => r.Kind == ClassicCompatibility.WebKind);
        Assert.True(webRow.PayloadJson.Length < 4096,
            $"ClassicCompatibilityWeb should not embed 2,500 Scope rows, was {webRow.PayloadJson.Length} bytes");
        Assert.Equal(3, await check.AnalysisReportRows.CountAsync(r => r.Kind == ClassicCompatibility.DiscoveryKind));
        Assert.Equal(scopeRowCount, await check.ClassicPageDiscoveries.CountAsync(d => d.ScopeType == "Folder"));
    }

    [Fact]
    public async Task Mixed_discovery_types_across_multiple_webs_preserve_exact_parity_and_determinism()
    {
        using StoreCase data = new("classic-discovery-mixed-parity");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);

        (string SiteUrl, string WebUrl, string Slug, int ExtraScopeCount)[] webs =
        [
            ("https://contoso.sharepoint.com/sites/alpha", "/", "alpha-root", 1050), // crosses 1000-row chunk boundary
            ("https://contoso.sharepoint.com/sites/alpha", "/sub", "alpha-sub", 15),
            ("https://contoso.sharepoint.com/sites/alpha-2", "/", "alpha2-root", 10), // prefix-adjacent site URL
        ];

        SiteCollectionScope[] siteScopes = webs
            .GroupBy(w => w.SiteUrl, StringComparer.Ordinal)
            .Select(g => new SiteCollectionScope(
                g.Key,
                g.Select(w => new WebScope(w.SiteUrl, w.WebUrl, "STS#0")).ToArray(),
                SourceReadState.Complete))
            .ToArray();

        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment",
            new ClassicCollectionScope(
                siteScopes.Select(s => s.SiteUrl).ToArray(),
                siteScopes,
                true,
                new ClassicCollectionOptions(false, true, true, false, 14, ""),
                DateTime.UnixEpoch,
                DateTime.UnixEpoch,
                []));

        List<DiscoveryEvidence> expectedAll = [];
        Dictionary<string, HashSet<string>> expectedPageKeysByWeb = new(StringComparer.Ordinal);

        foreach ((string siteUrl, string webUrl, string slug, int extraScopes) in webs)
        {
            Guid siteId = Guid.NewGuid();
            Guid webId = Guid.NewGuid();
            string webKey = CollectionJson.WebKey(siteUrl, webUrl);
            await CommitAsync(writer, assessmentId, "WebFacts", webKey,
                new WebFacts(siteUrl, webUrl, "STS#0", siteId, webId, DateTime.UnixEpoch, [], [], "SitePages/Home.aspx",
                    SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null, SourceReadState.NotAttempted,
                    SourceReadState.Complete));

            List<DiscoveryEvidence> webEvidence = [];
            HashSet<string> pageKeys = new(StringComparer.Ordinal);
            expectedPageKeysByWeb[webKey] = pageKeys;

            // Mix all five discovery row types with distinct properties, statuses, and payloads.
            Guid libraryId = Guid.NewGuid();
            List<PhysicalFileFacts> pageFiles = [];
            List<(string RecordKey, FilePageEvidence Evidence)> pageEnrichments = [];
            for (int p = 0; p < 3; p++)
            {
                Guid fileId = Guid.NewGuid();
                string key = $"page:{slug}:{p:D2}";
                string serverRelativeUrl = $"/sites/{(slug.StartsWith("alpha2") ? "alpha-2" : "alpha")}{(webUrl == "/" ? "" : webUrl)}/SitePages/Modern_{p}.aspx";
                pageKeys.Add(key);
                pageFiles.Add(new PhysicalFileFacts
                {
                    ScanId = assessmentId,
                    SiteCollectionId = siteId,
                    WebId = webId,
                    FileUniqueId = fileId,
                    ListId = libraryId,
                    ListItemId = p + 1,
                    SiteUrl = siteUrl,
                    WebUrl = webUrl,
                    FileName = $"Modern_{p}.aspx",
                    ServerRelativeUrl = serverRelativeUrl,
                    FileReadState = "Complete",
                    ItemMetadataReadState = "NotRequested",
                    NoExecuteReadState = "NotRequested",
                    CoverageState = "Observed",
                    FirstObservedAtUtc = DateTime.UnixEpoch,
                    ObservedAtUtc = DateTime.UnixEpoch,
                });
                webEvidence.Add(new DiscoveryEvidence
                {
                    ScanId = assessmentId,
                    SiteUrl = siteUrl,
                    WebUrl = webUrl,
                    RecordKey = key,
                    RowType = DiscoveryRowType.Page,
                    ScopeType = "File",
                    ParentScopeKey = $"scope:{slug}:00000",
                    Url = serverRelativeUrl,
                    SiteCollectionId = siteId,
                    WebId = webId,
                    ListId = libraryId,
                    FileUniqueId = fileId,
                    FileName = $"Modern_{p}.aspx",
                    PageType = ClassicPageRules.ModernPage,
                    ObservationMethod = "FolderFiles",
                    DiscoveryStatus = "Discovered",
                    AssessmentStatus = "NotApplicable",
                    EvidenceJson = $"{{\"web\":\"{slug}\",\"page\":{p}}}",
                    ObservedAtUtc = DateTime.UnixEpoch.AddMinutes(p),
                });
                pageEnrichments.Add((key, new FilePageEvidence(
                    siteUrl,
                    webUrl,
                    key,
                    libraryId,
                    "SitePages",
                    $"/sites/{(slug.StartsWith("alpha2") ? "alpha-2" : "alpha")}{(webUrl == "/" ? "" : webUrl)}/SitePages",
                    new()
                    {
                        ["ID"] = SourceField.Of("Int32", p + 1),
                        ["FileRef"] = SourceField.Of("String", serverRelativeUrl),
                        ["Title"] = SourceField.Of("String", $"Modern {p}"),
                        ["ClientSideApplicationId"] = SourceField.Of("String", "b6917cb1-93a0-4b97-a84d-7cf49975d4ec"),
                    },
                    [],
                    [],
                    SourceReadState.Complete,
                    SourceReadState.Complete,
                    null,
                    SourceReadState.NotAttempted)));
            }

            for (int i = 0; i < extraScopes; i++)
            {
                DiscoveryRowType kind = (i % 4) switch
                {
                    0 => DiscoveryRowType.Scope,
                    1 => DiscoveryRowType.Pagination,
                    2 => DiscoveryRowType.Reference,
                    _ => DiscoveryRowType.Gap,
                };
                string status = kind == DiscoveryRowType.Gap ? "Incomplete" : "Complete";
                webEvidence.Add(new DiscoveryEvidence
                {
                    ScanId = assessmentId,
                    SiteUrl = siteUrl,
                    WebUrl = webUrl,
                    RecordKey = $"{kind.ToString().ToLowerInvariant()}:{slug}:{i:D5}",
                    RowType = kind,
                    ScopeType = kind == DiscoveryRowType.Scope ? "Folder" : kind.ToString(),
                    ParentScopeKey = $"root:{slug}",
                    Url = $"{(webUrl == "/" ? "" : webUrl)}/Shared Documents/{kind}_{i:D5}",
                    SiteCollectionId = siteId,
                    WebId = webId,
                    ObservationMethod = kind == DiscoveryRowType.Pagination ? "RestNextLink" : "FolderWalk",
                    DiscoveryStatus = status,
                    ExpectedChildCount = kind == DiscoveryRowType.Scope ? i + 1 : null,
                    ObservedChildCount = kind == DiscoveryRowType.Scope ? i + 1 : null,
                    ErrorStage = kind == DiscoveryRowType.Gap ? "Discovery" : null,
                    ErrorCodes = kind == DiscoveryRowType.Gap ? "AccessDenied" : null,
                    ErrorDetail = kind == DiscoveryRowType.Gap ? $"Denied on {slug} #{i}" : null,
                    EvidenceJson = $"{{\"web\":\"{slug}\",\"kind\":\"{kind}\",\"index\":{i}}}",
                    ObservedAtUtc = DateTime.UnixEpoch.AddSeconds(i),
                });
            }

            expectedAll.AddRange(webEvidence);
            await CommitAsync(writer, assessmentId, "FileInventory", webKey,
                new WebFileInventory(siteUrl, webUrl, webEvidence.ToArray(), pageFiles.ToArray()));
            foreach ((string key, FilePageEvidence enrichment) in pageEnrichments)
                await CommitAsync(writer, assessmentId, "FileEnrichment", webKey + "|" + key, enrichment);
            await CommitAsync(writer, assessmentId, "ListItemQueries", webKey,
                new WebListItemQueries(siteUrl, webUrl, [], SourceReadState.Complete));
        }

        await writer.SealAsync(default);

        async Task<(Guid RunId, string Digest)> RunAnalysisAsync()
        {
            Guid runId = await StartClassicAnalysisAsync(data.Store, assessmentId, snapshotId);
            ClassicPageAnalysisModule module = new();
            await new AnalysisExecutor().ExecuteAsync(
                module,
                data.Store.SnapshotReader(assessmentId, snapshotId),
                data.Store.ResultWriter(assessmentId, runId),
                VersionedJson.Empty,
                threads: 2,
                default);
            await module.FinalizeAsync(
                data.Store.SnapshotReader(assessmentId, snapshotId),
                data.Store.ResultReader(assessmentId, runId),
                data.Store.ReportWriter(assessmentId, runId),
                VersionedJson.Empty,
                default);
            await data.Store.FinishAnalysisAsync(assessmentId, runId);
            using ScanContext digestDb = data.Store.CreateContext(assessmentId, readOnly: true);
            string digest = (await digestDb.AnalysisRuns.AsNoTracking().SingleAsync(r => r.AnalysisRunId == runId)).ReportDigest!;
            return (runId, digest);
        }

        (Guid firstRunId, string firstDigest) = await RunAnalysisAsync();
        (Guid secondRunId, string secondDigest) = await RunAnalysisAsync();
        Assert.Equal(firstDigest, secondDigest);

        await data.Store.MaterializeClassicAsync(assessmentId, secondRunId, default);

        using ScanContext check = data.Store.CreateContext(assessmentId, readOnly: true);

        // 1. Every ClassicCompatibilityWeb contains only its own Page discovery rows (zero non-Page rows).
        AnalysisReportRowEntry[] webEntries = await check.AnalysisReportRows.AsNoTracking()
            .Where(r => r.AnalysisRunId == secondRunId && r.Kind == ClassicCompatibility.WebKind)
            .ToArrayAsync();
        Assert.Equal(webs.Length, webEntries.Length);
        foreach (AnalysisReportRowEntry webEntry in webEntries)
        {
            ClassicCompatibilityWebPayload payload =
                new VersionedJson(webEntry.PayloadJson).DeserializeValue<ClassicCompatibilityWebPayload>()!;
            string webKey = CollectionJson.WebKey(payload.Web.SiteUrl, payload.Web.WebUrl);
            Assert.All(payload.Discovery, d => Assert.Equal("Page", d.RowType));
            Assert.Equal(
                expectedPageKeysByWeb[webKey].OrderBy(k => k, StringComparer.Ordinal),
                payload.Discovery.Select(d => d.RecordKey).OrderBy(k => k, StringComparer.Ordinal));
        }

        // 2. ClassicCompatibilityDiscovery chunks: 2 for alpha-root (1000 + 50), 1 for alpha-sub (15), 1 for alpha2-root (10) = 4 total.
        AnalysisReportRowEntry[] discoveryChunks = await check.AnalysisReportRows.AsNoTracking()
            .Where(r => r.AnalysisRunId == secondRunId && r.Kind == ClassicCompatibility.DiscoveryKind)
            .OrderBy(r => r.Ordinal)
            .ToArrayAsync();
        Assert.Equal(
            new[]
            {
                "https://contoso.sharepoint.com/sites/alpha|/|000000",
                "https://contoso.sharepoint.com/sites/alpha|/|000001",
                "https://contoso.sharepoint.com/sites/alpha|/sub|000000",
                "https://contoso.sharepoint.com/sites/alpha-2|/|000000",
            },
            discoveryChunks.Select(c => c.RowKey).ToArray());

        // 3. Exact field-for-field parity in materialized ClassicPageDiscoveries (no drops, no duplicates).
        ClassicPageDiscovery[] materialized = await check.ClassicPageDiscoveries.AsNoTracking().ToArrayAsync();
        Dictionary<string, ClassicPageDiscovery> byKey = materialized.ToDictionary(d => d.RecordKey, StringComparer.Ordinal);
        Assert.Equal(materialized.Length, byKey.Count);

        foreach (DiscoveryEvidence expected in expectedAll)
        {
            ClassicPageDiscovery actual = Assert.Contains(expected.RecordKey, byKey);
            Assert.Equal(expected.SiteUrl, actual.SiteUrl);
            Assert.Equal(expected.WebUrl, actual.WebUrl);
            Assert.Equal(expected.RowType.ToString(), actual.RowType);
            Assert.Equal(expected.ScopeType, actual.ScopeType);
            Assert.Equal(expected.ParentScopeKey, actual.ParentScopeKey);
            Assert.Equal(expected.Url, actual.Url);
            Assert.Equal(expected.SiteCollectionId, actual.SiteCollectionId);
            Assert.Equal(expected.WebId, actual.WebId);
            Assert.Equal(expected.FileUniqueId, actual.FileUniqueId);
            Assert.Equal(expected.FileName, actual.FileName);
            Assert.Equal(expected.PageType, actual.PageType);
            Assert.Equal(expected.ObservationMethod, actual.ObservationMethod);
            Assert.Equal(expected.DiscoveryStatus, actual.DiscoveryStatus);
            Assert.Equal(expected.AssessmentStatus, actual.AssessmentStatus);
            Assert.Equal(expected.ExpectedChildCount, actual.ExpectedChildCount);
            Assert.Equal(expected.ObservedChildCount, actual.ObservedChildCount);
            Assert.Equal(expected.ErrorStage, actual.ErrorStage);
            Assert.Equal(expected.ErrorCodes, actual.ErrorCodes);
            Assert.Equal(expected.ErrorDetail, actual.ErrorDetail);
            Assert.Equal(expected.EvidenceJson, actual.EvidenceJson);
            Assert.Equal(expected.ObservedAtUtc, actual.ObservedAtUtc);
        }

        // 4. ReadClassicReportSourceAsync (test helper) also retains every seeded discovery record.
        ClassicReportSource? reportSource = await PipelineStore.ReadClassicReportSourceAsync(check, assessmentId, default);
        Assert.NotNull(reportSource);
        HashSet<string> sourceKeys = reportSource!.Publication.Discovery
            .Select(d => d.RecordKey)
            .ToHashSet(StringComparer.Ordinal);
        foreach (DiscoveryEvidence expected in expectedAll)
            Assert.Contains(expected.RecordKey, sourceKeys);
    }

    [Fact]
    public async Task Sqlite_payload_scans_use_indexes_with_zero_temp_btree_sorts()
    {
        using StoreCase data = new("classic-query-plan-no-temp-sort");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        await CommitAsync(data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId),
            assessmentId, "CollectionScope", "assessment", new { ok = true });

        using ScanContext db = data.Store.CreateContext(assessmentId, readOnly: true);
        System.Data.Common.DbConnection conn = db.Database.GetDbConnection();
        await conn.OpenAsync();

        async Task<string> ExplainAsync(string sql)
        {
            using System.Data.Common.DbCommand cmd = conn.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
            List<string> details = [];
            using System.Data.Common.DbDataReader reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                details.Add(reader.GetString(3));
            return string.Join(" | ", details);
        }

        string snapshotPlan = await ExplainAsync(
            "SELECT ObservationId, RawBytes FROM SourceObservations WHERE SnapshotId = '00000000-0000-0000-0000-000000000001' ORDER BY SourceIdentity");
        string webReportPlan = await ExplainAsync(
            "SELECT RowKey, PayloadJson FROM AnalysisReportRows WHERE AnalysisRunId = '00000000-0000-0000-0000-000000000001' AND Kind = 'ClassicCompatibilityWeb' ORDER BY RowKey");
        string digestPlan = await ExplainAsync(
            "SELECT Kind, RowKey, Ordinal, PayloadJson FROM AnalysisReportRows WHERE AnalysisRunId = '00000000-0000-0000-0000-000000000001' ORDER BY Kind, RowKey");
        string discoveryExportPlan = await ExplainAsync(
            "SELECT RecordKey, EvidenceJson FROM ClassicPageDiscoveries WHERE ScanId = '00000000-0000-0000-0000-000000000001' AND RowType = 'Scope' ORDER BY RecordKey");

        Assert.DoesNotContain("TEMP B-TREE", snapshotPlan, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TEMP B-TREE", webReportPlan, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TEMP B-TREE", digestPlan, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TEMP B-TREE", discoveryExportPlan, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReportManager_export_uses_no_tracking_validates_before_writing_and_exports_cleanly()
    {
        using StoreCase data = new("classic-report-manager-notracking");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);

        string siteUrl = "https://contoso.sharepoint.com/sites/exportcheck";
        Guid siteId = Guid.NewGuid();
        Guid webId = Guid.NewGuid();
        string webKey = CollectionJson.WebKey(siteUrl, "/");

        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment",
            new ClassicCollectionScope(
                [siteUrl],
                [new SiteCollectionScope(siteUrl, [new WebScope(siteUrl, "/", "STS#0")], SourceReadState.Complete)],
                true,
                new ClassicCollectionOptions(false, true, true, false, 14, ""),
                DateTime.UnixEpoch,
                DateTime.UnixEpoch,
                []));
        await CommitAsync(writer, assessmentId, "WebFacts", webKey,
            new WebFacts(siteUrl, "/", "STS#0", siteId, webId, DateTime.UnixEpoch, [], [], "SitePages/Home.aspx",
                SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null, SourceReadState.NotAttempted,
                SourceReadState.Complete));
        await CommitAsync(writer, assessmentId, "FileInventory", webKey, new WebFileInventory(siteUrl, "/", [], []));
        await CommitAsync(writer, assessmentId, "ListItemQueries", webKey,
            new WebListItemQueries(siteUrl, "/", [], SourceReadState.Complete));
        await writer.SealAsync(default);

        Guid analysisRunId = await StartClassicAnalysisAsync(data.Store, assessmentId, snapshotId);
        string exportDir = Path.Combine(data.DirectoryPath, "export-out");
        Directory.CreateDirectory(exportDir);
        string sentinelCsv = Path.Combine(exportDir, "discovery.csv");
        await File.WriteAllTextAsync(sentinelCsv, "SENTINEL");

        // Incomplete analysis must fail BEFORE touching existing CSVs in exportDir.
        using (ScanContext checkIncomplete = data.Store.CreateContext(assessmentId, readOnly: true))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ReportManager.ExportClassicReportDataAsync(
                    checkIncomplete,
                    assessmentId,
                    exportDir,
                    new CsvConfiguration(CultureInfo.InvariantCulture)));
        }
        Assert.Equal("SENTINEL", await File.ReadAllTextAsync(sentinelCsv));

        ClassicPageAnalysisModule module = new();
        await new AnalysisExecutor().ExecuteAsync(
            module,
            data.Store.SnapshotReader(assessmentId, snapshotId),
            data.Store.ResultWriter(assessmentId, analysisRunId),
            VersionedJson.Empty,
            threads: 2,
            default);
        await module.FinalizeAsync(
            data.Store.SnapshotReader(assessmentId, snapshotId),
            data.Store.ResultReader(assessmentId, analysisRunId),
            data.Store.ReportWriter(assessmentId, analysisRunId),
            VersionedJson.Empty,
            default);
        await data.Store.FinishAnalysisAsync(assessmentId, analysisRunId);
        await data.Store.MaterializeClassicAsync(assessmentId, analysisRunId, default);

        using (ScanContext exportDb = data.Store.CreateContext(assessmentId, readOnly: true))
        {
            await ReportManager.ExportClassicReportDataAsync(
                exportDb,
                assessmentId,
                exportDir,
                new CsvConfiguration(CultureInfo.InvariantCulture));
            // Production export must leave zero entities tracked in EF Core's ChangeTracker.
            Assert.Empty(exportDb.ChangeTracker.Entries());
        }

        Assert.True(File.Exists(Path.Combine(exportDir, "aspx.csv")));
        Assert.True(File.Exists(Path.Combine(exportDir, "classicpages.csv")));
        Assert.True(File.Exists(Path.Combine(exportDir, "classicpagewebparts.csv")));
        Assert.True(File.Exists(Path.Combine(exportDir, "classicwebsummaries.csv")));
        Assert.True(File.Exists(Path.Combine(exportDir, "classicsitesummaries.csv")));
        Assert.True(File.Exists(Path.Combine(exportDir, "classicpagessummary.json")));
    }

    [Fact]
    public async Task Finished_legacy_v1_assessment_exports_read_only_while_v1_mutation_and_analysis_stay_rejected()
    {
        using StoreCase data = new("classic-v1-readonly-export");
        Guid assessmentId = Guid.NewGuid();
        Guid snapshotId = Guid.NewGuid();
        Guid analysisRunId = Guid.NewGuid();
        string siteUrl = "https://contoso.sharepoint.com/sites/legacyv1";
        Guid siteId = Guid.NewGuid();
        Guid webId = Guid.NewGuid();
        string webKey = CollectionJson.WebKey(siteUrl, "/");

        ClassicCollectionScope scope = new(
            [siteUrl],
            [new SiteCollectionScope(siteUrl, [new WebScope(siteUrl, "/", "STS#0")], SourceReadState.Complete)],
            true,
            new ClassicCollectionOptions(false, true, true, true, 14, ""),
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            []);
        WebFacts web = new(siteUrl, "/", "STS#0", siteId, webId, DateTime.UnixEpoch, [], [], "SitePages/Home.aspx",
            SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null, SourceReadState.NotAttempted,
            SourceReadState.Complete);

        // Seed a finished v1 (1.17.0-shape) snapshot + single-row ClassicCompatibility publication.
        Directory.CreateDirectory(Path.GetDirectoryName(data.Store.DatabasePath(assessmentId))!);
        using (ScanContext db = data.Store.CreateContext(assessmentId))
        {
            await db.Database.MigrateAsync();
            byte[] scopeBytes = Encoding.UTF8.GetBytes(VersionedJson.From(scope).Json);
            SourceObservationRow obs = new()
            {
                ObservationId = Guid.NewGuid(),
                SnapshotId = snapshotId,
                SourceIdentity = "CollectionScope:assessment",
                AcquisitionStatus = AcquisitionStatus.Complete,
                MetadataJson = VersionedJson.From(new { kind = "CollectionScope", key = "assessment" }).Json,
                RawBytes = scopeBytes,
                Length = scopeBytes.LongLength,
                Sha256 = SnapshotManifest.Digest(scopeBytes),
            };
            SourceSnapshotRow snapshot = new()
            {
                AssessmentId = assessmentId,
                SnapshotId = snapshotId,
                ModuleKey = ClassicPageModule.Key,
                InputVersion = ClassicContentContract.InputVersion,
                FormatVersion = SnapshotManifest.LegacyFormatVersion,
                ScopeJson = VersionedJson.From(new { scope = "v1" }).Json,
                CreatedAtUtc = DateTime.UtcNow,
                IsSealed = true,
                SealedAtUtc = DateTime.UtcNow,
            };
            SnapshotManifest v1Manifest = SnapshotManifest.Build(snapshot, [obs], contentVerified: true);
            snapshot.ManifestJson = v1Manifest.Serialize();
            snapshot.MemberIdsJson = v1Manifest.MemberIds();
            snapshot.ManifestDigest = SnapshotManifest.Digest(snapshot.ManifestJson);

            // Include a real historical assessment-level summary:coverage row with null SiteUrl/WebUrl (as emitted by 1.17.0).
            ClassicPageDiscovery assessmentCoverage = new()
            {
                ScanId = assessmentId,
                SiteUrl = null!,
                WebUrl = null!,
                RecordKey = "summary:coverage",
                RowType = "Summary",
                DiscoveryStatus = "Complete",
            };
            ClassicCompatibilityPayload legacyPayload = new([], [], [assessmentCoverage], [], [web], scope, [], []);
            AnalysisReportRow legacyRow = new("ClassicCompatibility", "assessment", 0, VersionedJson.From(legacyPayload));
            string reportDigest = AnalysisReportDigest.Compute([legacyRow]);

            db.Scans.Add(new Core.Storage.Scan { ScanId = assessmentId, CLIMode = "Classic", Status = ScanStatus.Finished });
            db.SourceSnapshots.Add(snapshot);
            db.SourceObservations.Add(obs);
            db.PhaseRuns.Add(new PhaseRunRow
            {
                RunId = analysisRunId,
                AssessmentId = assessmentId,
                SnapshotId = snapshotId,
                ModuleKey = ClassicPageModule.Key,
                InputVersion = ClassicContentContract.InputVersion,
                Kind = PhaseKind.Analysis,
                CurrentPhase = PhaseKind.Analysis,
                Status = ScanStatus.Finished,
                RuleVersion = ClassicPageModule.RuleVersion,
                ParametersJson = new PipelineRunSettings(4, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(),
                CompletedRecords = 1,
                TotalRecords = 1,
                CreatedAtUtc = DateTime.UtcNow,
            });
            db.AnalysisRuns.Add(new AnalysisRunRow
            {
                AnalysisRunId = analysisRunId,
                SnapshotId = snapshotId,
                ModuleKey = ClassicPageModule.Key,
                RuleVersion = ClassicPageModule.RuleVersion,
                ParametersJson = VersionedJson.Empty.Json,
                ManifestDigest = snapshot.ManifestDigest,
                ReportDigest = reportDigest,
                ReportPublishedAtUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow,
            });
            db.AnalysisReportRows.Add(new AnalysisReportRowEntry
            {
                AnalysisRunId = analysisRunId,
                Kind = legacyRow.Kind,
                RowKey = legacyRow.Key,
                Ordinal = legacyRow.Ordinal,
                PayloadJson = legacyRow.Payload.Json,
            });
            db.ClassicWebSummaries.Add(ClassicCompatibility.BuildWeb(assessmentId, web, [], [], null));
            await db.SaveChangesAsync();
        }

        // 1. Production EnsureClassicReportReadyAsync + CSV export of already-finished v1 assessment succeeds read-only.
        await data.Store.EnsureClassicReportReadyAsync(assessmentId, analysisRunId, default);
        string exportDir = Path.Combine(data.DirectoryPath, "v1-export");
        Directory.CreateDirectory(exportDir);
        using (ScanContext readDb = data.Store.CreateContext(assessmentId, readOnly: true))
        {
            await ReportManager.ExportClassicReportDataAsync(
                readDb,
                assessmentId,
                exportDir,
                new CsvConfiguration(CultureInfo.InvariantCulture));
        }

        Assert.True(File.Exists(Path.Combine(exportDir, "aspx.csv")));
        Assert.True(File.Exists(Path.Combine(exportDir, "classicpages.csv")));
        Assert.True(File.Exists(Path.Combine(exportDir, "classicwebsummaries.csv")));
        Assert.True(File.Exists(Path.Combine(exportDir, "classicsitesummaries.csv")));
        Assert.True(File.Exists(Path.Combine(exportDir, "classicpagessummary.json")));

        // 2. Opening or creating new analysis on the v1 snapshot still throws NotSupportedException.
        await Assert.ThrowsAsync<NotSupportedException>(() => data.Store.OpenSnapshotAsync(assessmentId, snapshotId));
        await Assert.ThrowsAsync<NotSupportedException>(() => data.Store.CreateAnalysisAsync(new PhaseRunRow
        {
            RunId = Guid.NewGuid(),
            AssessmentId = assessmentId,
            SnapshotId = snapshotId,
            ModuleKey = ClassicPageModule.Key,
            InputVersion = ClassicContentContract.InputVersion,
            Kind = PhaseKind.Analysis,
            CurrentPhase = PhaseKind.Analysis,
            Status = ScanStatus.Queued,
            RuleVersion = ClassicPageModule.RuleVersion,
            ParametersJson = new PipelineRunSettings(4, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(),
            CreatedAtUtc = DateTime.UtcNow,
        }));
    }

    [Fact]
    public async Task AnalysisExecutor_resume_streams_pending_observations_via_sqlite_antijoin_and_rejects_foreign_results()
    {
        const int totalObservations = 1100;
        const int preCommitted = 600;
        using StoreCase data = new("classic-antijoin-resume");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);
        for (int i = 0; i < totalObservations; i++)
            await CommitAsync(writer, assessmentId, "Synthetic", $"item:{i:D5}", new { index = i });
        SnapshotInfo sealedInfo = await writer.SealAsync(default);
        Assert.Equal(totalObservations, sealedInfo.MemberCount);

        Guid analysisRunId = await StartClassicAnalysisAsync(data.Store, assessmentId, snapshotId);
        IAnalysisResultWriter resultWriter = data.Store.ResultWriter(assessmentId, analysisRunId);
        IReadOnlyList<Guid> allIds = sealedInfo.ObservationIds;
        for (int i = 0; i < preCommitted; i++)
        {
            await resultWriter.WriteAsync(
                new AnalysisResult(allIds[i], AnalysisOutcome.Analyzed, "precommitted", VersionedJson.From(new { i })),
                default);
        }

        int newlyAnalyzed = 0;
        SyntheticCountingModule module = new(() => Interlocked.Increment(ref newlyAnalyzed));
        await new AnalysisExecutor().ExecuteAsync(
            module,
            data.Store.SnapshotReader(assessmentId, snapshotId),
            data.Store.ResultWriter(assessmentId, analysisRunId),
            VersionedJson.Empty,
            threads: 2,
            default);

        Assert.Equal(totalObservations - preCommitted, newlyAnalyzed);
        using (ScanContext check = data.Store.CreateContext(assessmentId, readOnly: true))
            Assert.Equal(totalObservations, await check.AnalysisResults.CountAsync(r => r.AnalysisRunId == analysisRunId));

        // Corrupting AnalysisResults with a foreign observation ID must be rejected by O(1) SQLite anti-join validation.
        using (ScanContext corrupt = data.Store.CreateContext(assessmentId))
        {
            await corrupt.Database.OpenConnectionAsync();
            await corrupt.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            corrupt.AnalysisResults.Add(new AnalysisResultRow
            {
                AnalysisRunId = analysisRunId,
                ObservationId = Guid.NewGuid(),
                SnapshotId = snapshotId,
                Outcome = AnalysisOutcome.Analyzed,
                Reason = "foreign",
                PayloadJson = VersionedJson.Empty.Json,
                CommittedAtUtc = DateTime.UtcNow,
            });
            await corrupt.SaveChangesAsync();
            await corrupt.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");
        }

        await Assert.ThrowsAsync<SnapshotIntegrityException>(() =>
            data.Store.ResultWriter(assessmentId, analysisRunId)
                .ValidateCommittedMembershipAsync(data.Store.SnapshotReader(assessmentId, snapshotId), default));
    }

    private sealed class SyntheticCountingModule(Action onAnalyze) : IAnalysisModule
    {
        public string ModuleKey => ClassicPageModule.Key;
        public string RuleVersion => ClassicPageModule.RuleVersion;

        public Task<AnalysisResult> AnalyzeAsync(
            SourceRecord source,
            VersionedJson parameters,
            CancellationToken cancellationToken)
        {
            onAnalyze();
            return Task.FromResult(new AnalysisResult(source.ObservationId, AnalysisOutcome.Analyzed, "ok", VersionedJson.Empty));
        }
    }

    [Fact]
    public async Task Cross_web_duplicate_file_identity_fails_fast_during_validation_before_materialization()
    {
        using StoreCase data = new("classic-cross-web-file-conflict");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);

        string siteUrl = "https://contoso.sharepoint.com/sites/conflict";
        Guid siteId = Guid.NewGuid();
        Guid rootWebId = Guid.NewGuid();
        Guid subWebId = Guid.NewGuid();
        Guid duplicateFileId = Guid.NewGuid();
        string rootKey = CollectionJson.WebKey(siteUrl, "/");
        string subKey = CollectionJson.WebKey(siteUrl, "/sub");

        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment",
            new ClassicCollectionScope(
                [siteUrl],
                [new SiteCollectionScope(siteUrl, [new WebScope(siteUrl, "/", "STS#0"), new WebScope(siteUrl, "/sub", "STS#0")], SourceReadState.Complete)],
                true,
                new ClassicCollectionOptions(false, true, true, true, 14, ""),
                DateTime.UnixEpoch,
                DateTime.UnixEpoch,
                []));
        await CommitAsync(writer, assessmentId, "WebFacts", rootKey,
            new WebFacts(siteUrl, "/", "STS#0", siteId, rootWebId, DateTime.UnixEpoch, [], [], "SitePages/Home.aspx",
                SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null, SourceReadState.NotAttempted,
                SourceReadState.Complete));
        await CommitAsync(writer, assessmentId, "WebFacts", subKey,
            new WebFacts(siteUrl, "/sub", "STS#0", siteId, subWebId, DateTime.UnixEpoch, [], [], "SitePages/Home.aspx",
                SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null, SourceReadState.NotAttempted,
                SourceReadState.Complete));

        PhysicalFileFacts MakeFile(string webUrl, Guid webId, Guid listId, int itemId) => new()
        {
            ScanId = assessmentId,
            SiteCollectionId = siteId,
            WebId = webId,
            FileUniqueId = duplicateFileId,
            ListId = listId,
            ListItemId = itemId,
            SiteUrl = siteUrl,
            WebUrl = webUrl,
            FileName = "Shared.aspx",
            ServerRelativeUrl = $"/sites/conflict{(webUrl == "/" ? "" : webUrl)}/SitePages/Shared.aspx",
            FileReadState = "Complete",
            ItemMetadataReadState = "NotRequested",
            NoExecuteReadState = "NotRequested",
            CoverageState = "Observed",
            FirstObservedAtUtc = DateTime.UnixEpoch,
            ObservedAtUtc = DateTime.UnixEpoch,
        };

        await CommitAsync(writer, assessmentId, "FileInventory", rootKey,
            new WebFileInventory(siteUrl, "/", [], [MakeFile("/", rootWebId, Guid.NewGuid(), 1)]));
        await CommitAsync(writer, assessmentId, "FileInventory", subKey,
            new WebFileInventory(siteUrl, "/sub", [], [MakeFile("/sub", subWebId, Guid.NewGuid(), 2)]));
        await CommitAsync(writer, assessmentId, "ListItemQueries", rootKey,
            new WebListItemQueries(siteUrl, "/", [], SourceReadState.Complete));
        await CommitAsync(writer, assessmentId, "ListItemQueries", subKey,
            new WebListItemQueries(siteUrl, "/sub", [], SourceReadState.Complete));
        await writer.SealAsync(default);

        ClassicWebStreaming.ObservationSource source =
            ClassicWebStreaming.ObservationSource.FromSnapshot(data.Store.SnapshotReader(assessmentId, snapshotId));
        await Assert.ThrowsAsync<SnapshotIntegrityException>(() =>
            ClassicWebStreaming.ValidateAsync(source, assessmentId, default));
    }

    [Fact]
    public void ResolveUniqueAuditAuthority_handles_thousands_of_sites_and_rejects_ambiguous_or_non_https()
    {
        string[] fiveThousandSites = Enumerable.Range(0, 5000)
            .Select(i => $"https://contoso.sharepoint.com/sites/site_{i:D5}")
            .ToArray();
        Assert.Equal("https://contoso.sharepoint.com", PipelineStore.ResolveUniqueAuditAuthority(fiveThousandSites));

        Assert.Throws<SnapshotIntegrityException>(() =>
            PipelineStore.ResolveUniqueAuditAuthority([
                "https://contoso.sharepoint.com/sites/a",
                "https://fabrikam.sharepoint.com/sites/b",
            ]));
        Assert.Throws<SnapshotIntegrityException>(() =>
            PipelineStore.ResolveUniqueAuditAuthority(["http://contoso.sharepoint.com/sites/a"]));
        Assert.Throws<SnapshotIntegrityException>(() =>
            PipelineStore.ResolveUniqueAuditAuthority(["https://contoso.sharepoint.com:8443/sites/a"]));
        Assert.Throws<SnapshotIntegrityException>(() =>
            PipelineStore.ResolveUniqueAuditAuthority(["https://user@contoso.sharepoint.com/sites/a"]));
        Assert.Throws<SnapshotIntegrityException>(() =>
            PipelineStore.ResolveUniqueAuditAuthority([]));
    }

    [Fact]
    public async Task Unicode_supplementary_plane_identities_seal_and_open_cleanly()
    {
        using StoreCase data = new("classic-unicode-utf8-seal");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);

        // In UTF-8 (SQLite index order) U+F900 < U+1F600, whereas in UTF-16 (String.CompareOrdinal) U+1F600 < U+F900.
        await CommitAsync(writer, assessmentId, "Synthetic", "path/\uF900", new { k = "bmp-high" });
        await CommitAsync(writer, assessmentId, "Synthetic", "path/\U0001F600", new { k = "supplementary" });

        SnapshotInfo sealedInfo = await writer.SealAsync(default);
        Assert.Equal(2, sealedInfo.MemberCount);
        SnapshotInfo reopened = await data.Store.OpenSnapshotAsync(assessmentId, snapshotId);
        Assert.Equal(sealedInfo.ManifestDigest, reopened.ManifestDigest);
    }

    [Fact]
    public async Task Missing_aspx_source_receipt_for_available_file_fails_validation()
    {
        using StoreCase data = new("classic-missing-aspx-source");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);

        string siteUrl = "https://contoso.sharepoint.com/sites/missingaspx";
        Guid siteId = Guid.NewGuid();
        Guid webId = Guid.NewGuid();
        Guid fileId = Guid.NewGuid();
        string webKey = CollectionJson.WebKey(siteUrl, "/");

        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment",
            new ClassicCollectionScope(
                [siteUrl],
                [new SiteCollectionScope(siteUrl, [new WebScope(siteUrl, "/", "STS#0")], SourceReadState.Complete)],
                true,
                new ClassicCollectionOptions(false, true, true, true, 14, ""),
                DateTime.UnixEpoch,
                DateTime.UnixEpoch,
                []));
        await CommitAsync(writer, assessmentId, "WebFacts", webKey,
            new WebFacts(siteUrl, "/", "STS#0", siteId, webId, DateTime.UnixEpoch, [], [], "SitePages/Home.aspx",
                SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null, SourceReadState.NotAttempted,
                SourceReadState.Complete));

        // File claims SourceReadState == "Available" with stripped OriginalBytes, but no AspxSource receipt is committed.
        PhysicalFileFacts orphanAspx = new()
        {
            ScanId = assessmentId,
            SiteCollectionId = siteId,
            WebId = webId,
            FileUniqueId = fileId,
            SiteUrl = siteUrl,
            WebUrl = "/",
            FileName = "Orphan.aspx",
            ServerRelativeUrl = "/sites/missingaspx/SitePages/Orphan.aspx",
            FileReadState = "Complete",
            ItemMetadataReadState = "NotRequested",
            NoExecuteReadState = "NotRequested",
            CoverageState = "Observed",
            FirstObservedAtUtc = DateTime.UnixEpoch,
            ObservedAtUtc = DateTime.UnixEpoch,
            AspxEvidenceJson = JsonSerializer.Serialize(new AspxPageEvidence(
                "Available",
                null,
                null,
                "PendingAnalysis",
                null,
                null,
                101,
                false,
                false,
                false,
                "Complete",
                DateTime.UnixEpoch,
                null)),
        };

        await CommitAsync(writer, assessmentId, "FileInventory", webKey,
            new WebFileInventory(siteUrl, "/", [], [orphanAspx]));
        await CommitAsync(writer, assessmentId, "ListItemQueries", webKey,
            new WebListItemQueries(siteUrl, "/", [], SourceReadState.Complete));
        await writer.SealAsync(default);

        ClassicWebStreaming.ObservationSource source =
            ClassicWebStreaming.ObservationSource.FromSnapshot(data.Store.SnapshotReader(assessmentId, snapshotId));
        await Assert.ThrowsAsync<SnapshotIntegrityException>(() =>
            ClassicWebStreaming.ValidateAsync(source, assessmentId, default));
    }

    [Fact]
    public async Task Two_denied_webs_materialize_without_query_scope_record_key_collision_and_reuse_materialized_tables()
    {
        using StoreCase data = new("classic-two-denied-webs");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);

        string siteUrl = "https://contoso.sharepoint.com/sites/deniedwebs";
        Guid siteId = Guid.NewGuid();
        string rootKey = CollectionJson.WebKey(siteUrl, "/");
        string subKey = CollectionJson.WebKey(siteUrl, "/sub");

        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment",
            new ClassicCollectionScope(
                [siteUrl],
                [new SiteCollectionScope(siteUrl, [new WebScope(siteUrl, "/", "STS#0"), new WebScope(siteUrl, "/sub", "STS#0")], SourceReadState.Complete)],
                true,
                new ClassicCollectionOptions(false, true, true, false, 14, ""),
                DateTime.UnixEpoch,
                DateTime.UnixEpoch,
                []));
        foreach ((string webUrl, string webKey) in new[] { ("/", rootKey), ("/sub", subKey) })
        {
            await CommitAsync(writer, assessmentId, "WebFacts", webKey,
                new WebFacts(siteUrl, webUrl, "STS#0", siteId, Guid.NewGuid(), DateTime.UnixEpoch, [], [], "SitePages/Home.aspx",
                    SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null, SourceReadState.NotAttempted,
                    SourceReadState.Complete));
            await CommitAsync(writer, assessmentId, "FileInventory", webKey,
                new WebFileInventory(siteUrl, webUrl, [], []));
            await CommitAsync(writer, assessmentId, "ListItemQueries", webKey,
                new WebListItemQueries(siteUrl, webUrl, [], new SourceReadState("Denied", "403 Forbidden")));
        }

        await writer.SealAsync(default);
        Guid analysisRunId = await StartClassicAnalysisAsync(data.Store, assessmentId, snapshotId);
        ClassicPageAnalysisModule module = new();
        await new AnalysisExecutor().ExecuteAsync(
            module,
            data.Store.SnapshotReader(assessmentId, snapshotId),
            data.Store.ResultWriter(assessmentId, analysisRunId),
            VersionedJson.Empty,
            threads: 2,
            default);
        await module.FinalizeAsync(
            data.Store.SnapshotReader(assessmentId, snapshotId),
            data.Store.ResultReader(assessmentId, analysisRunId),
            data.Store.ReportWriter(assessmentId, analysisRunId),
            VersionedJson.Empty,
            default);
        await data.Store.FinishAnalysisAsync(assessmentId, analysisRunId);

        // Both denied Webs must materialize cleanly without colliding on RecordKey.
        await data.Store.MaterializeClassicAsync(assessmentId, analysisRunId, default);
        using (ScanContext check = data.Store.CreateContext(assessmentId, readOnly: true))
        {
            ClassicPageDiscovery[] gaps = await check.ClassicPageDiscoveries.AsNoTracking()
                .Where(d => d.RecordKey.StartsWith("content:query-scope:"))
                .ToArrayAsync();
            Assert.Equal(2, gaps.Length);
        }

        // Calling EnsureClassicReportReadyAsync on an already-materialized v2 run stays read-only (no rewrite).
        string dbPath = data.Store.DatabasePath(assessmentId);
        DateTime writeTimeBefore = File.GetLastWriteTimeUtc(dbPath);
        await data.Store.EnsureClassicReportReadyAsync(assessmentId, analysisRunId, default);
        Assert.Equal(writeTimeBefore, File.GetLastWriteTimeUtc(dbPath));
    }

    [Fact]
    public async Task Cross_web_duplicate_posts_item_fails_fast_during_validation()
    {
        using StoreCase data = new("classic-cross-web-posts-conflict");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);

        string siteUrl = "https://contoso.sharepoint.com/sites/postsconflict";
        Guid siteId = Guid.NewGuid();
        Guid sharedListId = Guid.NewGuid();
        string rootKey = CollectionJson.WebKey(siteUrl, "/");
        string subKey = CollectionJson.WebKey(siteUrl, "/sub");

        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment",
            new ClassicCollectionScope(
                [siteUrl],
                [new SiteCollectionScope(siteUrl, [new WebScope(siteUrl, "/", "BLOG#0"), new WebScope(siteUrl, "/sub", "BLOG#0")], SourceReadState.Complete)],
                true,
                new ClassicCollectionOptions(false, true, true, true, 14, ""),
                DateTime.UnixEpoch,
                DateTime.UnixEpoch,
                []));

        foreach ((string webUrl, string webKey, string title) in new[] { ("/", rootKey, "Root Post"), ("/sub", subKey, "Sub Post") })
        {
            await CommitAsync(writer, assessmentId, "WebFacts", webKey,
                new WebFacts(siteUrl, webUrl, "BLOG#0", siteId, Guid.NewGuid(), DateTime.UnixEpoch, [], [], "default.aspx",
                    SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null, SourceReadState.NotAttempted,
                    SourceReadState.Complete));
            await CommitAsync(writer, assessmentId, "FileInventory", webKey,
                new WebFileInventory(siteUrl, webUrl, [], []));
            ListItemQueryScope query = new(sharedListId, "Posts", $"/sites/postsconflict{(webUrl == "/" ? "" : webUrl)}/Lists/Posts",
                ListItemQueryKind.Posts, 301, $"/sites/postsconflict{(webUrl == "/" ? "" : webUrl)}/Lists/Posts/Post.aspx");
            await CommitAsync(writer, assessmentId, "ListItemQueries", webKey,
                new WebListItemQueries(siteUrl, webUrl, [query], SourceReadState.Complete));
            ListItemBatch batch = new(siteUrl, webUrl, sharedListId, "Posts", query.ListUrl,
                [new ListItemFacts(42, new() { ["ID"] = SourceField.Of("Int32", 42), ["Title"] = SourceField.Of("String", title) })],
                null, SourceReadState.Complete, ListItemQueryKind.Posts, 301, query.DisplayFormUrl);
            await CommitAsync(writer, assessmentId, "ListItems", $"{webKey}|{sharedListId:D}|0", batch);
        }

        await writer.SealAsync(default);
        ClassicWebStreaming.ObservationSource source =
            ClassicWebStreaming.ObservationSource.FromSnapshot(data.Store.SnapshotReader(assessmentId, snapshotId));
        await Assert.ThrowsAsync<SnapshotIntegrityException>(() =>
            ClassicWebStreaming.ValidateAsync(source, assessmentId, default));
    }

    [Fact]
    public async Task TelemetryManager_native_two_arg_overload_runs_against_migrated_db_with_exact_metrics()
    {
        using StoreCase data = new("classic-telemetry-migrated-db");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);

        string siteUrl = "https://contoso.sharepoint.com/sites/telemetry";
        Guid siteId = Guid.NewGuid();
        Guid webId = Guid.NewGuid();
        Guid fileId = Guid.NewGuid();
        string webKey = CollectionJson.WebKey(siteUrl, "/");

        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment",
            new ClassicCollectionScope(
                [siteUrl],
                [new SiteCollectionScope(siteUrl, [new WebScope(siteUrl, "/", "STS#0")], SourceReadState.Complete)],
                true,
                new ClassicCollectionOptions(false, true, true, false, 14, ""),
                DateTime.UnixEpoch,
                DateTime.UnixEpoch,
                []));
        await CommitAsync(writer, assessmentId, "WebFacts", webKey,
            new WebFacts(siteUrl, "/", "STS#0", siteId, webId, DateTime.UnixEpoch, [], [], "SitePages/Home.aspx",
                SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null, SourceReadState.NotAttempted,
                SourceReadState.Complete));
        await CommitAsync(writer, assessmentId, "FileInventory", webKey, new WebFileInventory(siteUrl, "/", [], []));
        await CommitAsync(writer, assessmentId, "ListItemQueries", webKey,
            new WebListItemQueries(siteUrl, "/", [], SourceReadState.Complete));
        await writer.SealAsync(default);

        using (ScanContext seed = data.Store.CreateContext(assessmentId))
        {
            seed.SPFiles.Add(new SPFile
            {
                ScanId = assessmentId,
                SiteCollectionId = siteId,
                WebId = webId,
                FileUniqueId = fileId,
                SiteUrl = siteUrl,
                WebUrl = "/",
                FileName = "Wiki.aspx",
                ServerRelativeUrl = "/sites/telemetry/SitePages/Wiki.aspx",
                FileReadState = "Complete",
                ItemMetadataReadState = "Complete",
                NoExecuteReadState = "Complete",
                NoExecuteRaw = "false",
                CoverageState = "Observed",
                FirstObservedAtUtc = DateTime.UnixEpoch,
                ObservedAtUtc = DateTime.UnixEpoch,
                AspxEvidenceJson = JsonSerializer.Serialize(new AspxPageEvidence(
                    "Available",
                    "sha",
                    "Microsoft.SharePoint.WebPartPages.WikiEditPage",
                    "Parsed",
                    null,
                    null,
                    101,
                    false,
                    false,
                    false,
                    "Complete",
                    DateTime.UnixEpoch,
                    null)),
            });
            seed.ClassicPages.Add(new ClassicPage
            {
                ScanId = assessmentId,
                SiteCollectionId = siteId,
                WebId = webId,
                FileUniqueId = fileId,
                SiteUrl = siteUrl,
                WebUrl = "/",
                PageUrl = "/sites/telemetry/SitePages/Wiki.aspx",
                PageName = "Wiki.aspx",
                PageType = ClassicPageRules.WikiPage,
                WebPartCount = 1,
                MappingPercentage = 100,
            });
            seed.ClassicPageWebParts.Add(new ClassicPageWebPart
            {
                ScanId = assessmentId,
                SiteUrl = siteUrl,
                WebUrl = "/",
                PageUrl = "/sites/telemetry/SitePages/Wiki.aspx",
                WebPartIndex = 0,
                WebPartType = "Contoso.CustomPart",
            });
            seed.ClassicWebPartUniques.Add(new ClassicWebPartUnique
            {
                ScanId = assessmentId,
                WebPartType = "Contoso.CustomPart",
                InMappingFile = false,
                PageCount = 1,
            });
            await seed.SaveChangesAsync();
        }

        using ScanContext readDb = data.Store.CreateContext(assessmentId, readOnly: true);
        Dictionary<string, double> metrics = new(StringComparer.Ordinal);
        TelemetryManager.BuildClassicMetrics(readDb, metrics);

        Assert.Equal(1, metrics["ClassicPageCount"]);
        Assert.Equal(1, metrics["ClassicPageWikiCount"]);
        Assert.Equal(1, metrics["ClassicPageWebPartCount"]);
        Assert.Equal(1, metrics["ClassicPageUniqueWebPartTypeCount"]);
        Assert.Equal(1, metrics["ClassicAspxFileCount"]);
        Assert.Equal(1, metrics["ClassicAspxHandlerWikiEditPageCount"]);
    }

    [Fact]
    public async Task Byte_less_failed_aspx_source_receipt_fails_validation()
    {
        using StoreCase data = new("classic-byteless-aspx-source");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);

        string siteUrl = "https://contoso.sharepoint.com/sites/bytelessaspx";
        Guid siteId = Guid.NewGuid();
        Guid webId = Guid.NewGuid();
        Guid fileId = Guid.NewGuid();
        string webKey = CollectionJson.WebKey(siteUrl, "/");

        await CommitAsync(writer, assessmentId, "CollectionScope", "assessment",
            new ClassicCollectionScope(
                [siteUrl],
                [new SiteCollectionScope(siteUrl, [new WebScope(siteUrl, "/", "STS#0")], SourceReadState.Complete)],
                true,
                new ClassicCollectionOptions(false, true, true, true, 14, ""),
                DateTime.UnixEpoch,
                DateTime.UnixEpoch,
                []));
        await CommitAsync(writer, assessmentId, "WebFacts", webKey,
            new WebFacts(siteUrl, "/", "STS#0", siteId, webId, DateTime.UnixEpoch, [], [], "SitePages/Home.aspx",
                SourceReadState.Complete, false, SourceReadState.Complete, null, 1033, null, SourceReadState.NotAttempted,
                SourceReadState.Complete));

        PhysicalFileFacts claimedAvailable = new()
        {
            ScanId = assessmentId,
            SiteCollectionId = siteId,
            WebId = webId,
            FileUniqueId = fileId,
            SiteUrl = siteUrl,
            WebUrl = "/",
            FileName = "BadReceipt.aspx",
            ServerRelativeUrl = "/sites/bytelessaspx/SitePages/BadReceipt.aspx",
            FileReadState = "Complete",
            ItemMetadataReadState = "NotRequested",
            NoExecuteReadState = "NotRequested",
            CoverageState = "Observed",
            FirstObservedAtUtc = DateTime.UnixEpoch,
            ObservedAtUtc = DateTime.UnixEpoch,
            AspxEvidenceJson = JsonSerializer.Serialize(new AspxPageEvidence(
                "Available", null, null, "PendingAnalysis", null, null, 101, false, false, false, "Complete",
                DateTime.UnixEpoch, null)),
        };

        // Commit a receipt at the exact AspxSource identity, but with Failed / null OriginalBytes.
        string failedReceiptJson = JsonSerializer.Serialize(new AspxPageEvidence(
            "Failed", null, null, "Unresolved", null, "500", 101, false, false, false, "Complete",
            DateTime.UnixEpoch, null));
        await CommitAsync(writer, assessmentId, "AspxSource", $"{siteId:D}|{fileId:D}", failedReceiptJson);
        await CommitAsync(writer, assessmentId, "FileInventory", webKey,
            new WebFileInventory(siteUrl, "/", [], [claimedAvailable]));
        await CommitAsync(writer, assessmentId, "ListItemQueries", webKey,
            new WebListItemQueries(siteUrl, "/", [], SourceReadState.Complete));
        await writer.SealAsync(default);

        ClassicWebStreaming.ObservationSource source =
            ClassicWebStreaming.ObservationSource.FromSnapshot(data.Store.SnapshotReader(assessmentId, snapshotId));
        await Assert.ThrowsAsync<SnapshotIntegrityException>(() =>
            ClassicWebStreaming.ValidateAsync(source, assessmentId, default));
    }

    [Fact]
    public async Task Non_streaming_report_publish_and_readback_agree_on_unicode_supplementary_plane_keys()
    {
        using StoreCase data = new("classic-utf8-report-digest");
        (Guid assessmentId, Guid snapshotId, Guid collectionId) = await CreateClassicSnapshotAsync(data.Store);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);
        await CommitAsync(writer, assessmentId, "Synthetic", "item:0", new { v = 1 });
        SnapshotInfo sealedInfo = await writer.SealAsync(default);

        Guid runId = await StartClassicAnalysisAsync(data.Store, assessmentId, snapshotId);
        await data.Store.ResultWriter(assessmentId, runId).WriteAsync(
            new AnalysisResult(sealedInfo.ObservationIds[0], AnalysisOutcome.Analyzed, "ok", VersionedJson.Empty),
            default);

        AnalysisReportRow[] rows =
        [
            new("UnicodeKind", "site/\U0001F600", 0, VersionedJson.From(new { emoji = true })),
            new("UnicodeKind", "site/\uF900", 1, VersionedJson.From(new { bmp = true })),
        ];
        await data.Store.ReportWriter(assessmentId, runId).PublishAsync(rows, default);
        IReadOnlyList<AnalysisReportRow> readBack = await data.Store.ReportReader(assessmentId, runId).ReadAsync(default);
        Assert.Equal(2, readBack.Count);
    }

    [Fact]
    public async Task PublishStagedDirectory_preserves_backup_when_rollback_cannot_restore_or_delete_files()
    {
        using StoreCase data = new("classic-staging-rollback-preserve");
        string destDir = Path.Combine(data.DirectoryPath, "dest");
        string stageDir = Path.Combine(data.DirectoryPath, "stage");
        Directory.CreateDirectory(destDir);
        Directory.CreateDirectory(stageDir);

        string aDest = Path.Combine(destDir, "a.csv");
        string zDest = Path.Combine(destDir, "z.csv");
        await File.WriteAllTextAsync(aDest, "ORIGINAL_A");
        await File.WriteAllTextAsync(zDest, "ORIGINAL_Z");
        await File.WriteAllTextAsync(Path.Combine(stageDir, "a.csv"), "NEW_A");
        await File.WriteAllTextAsync(Path.Combine(stageDir, "z.csv"), "NEW_Z");

        // 1. Order-independent publish failure on 2nd staged file; clean rollback restores both & cleans backup.
        int stageMoves1 = 0;
        Assert.Throws<IOException>(() =>
            ReportManager.PublishStagedDirectory(
                stageDir,
                destDir,
                removeStaleUsageCsv: false,
                moveFile: (src, dst) =>
                {
                    if (src.StartsWith(stageDir, StringComparison.OrdinalIgnoreCase) && ++stageMoves1 == 2)
                        throw new IOException("Simulated publish failure on 2nd file");
                    File.Move(src, dst, overwrite: true);
                }));
        Assert.Equal("ORIGINAL_A", await File.ReadAllTextAsync(aDest));
        Assert.Equal("ORIGINAL_Z", await File.ReadAllTextAsync(zDest));
        Assert.Empty(Directory.GetDirectories(destDir, ".backup-*"));

        // 2. Order-independent publish failure on 2nd file + rollback failure on 1st backed-up file -> backup preserved!
        await File.WriteAllTextAsync(Path.Combine(stageDir, "a.csv"), "NEW_A_2");
        await File.WriteAllTextAsync(Path.Combine(stageDir, "z.csv"), "NEW_Z_2");
        int stageMoves2 = 0;
        string? firstBackedUpName = null;
        IOException rollbackError = Assert.Throws<IOException>(() =>
            ReportManager.PublishStagedDirectory(
                stageDir,
                destDir,
                removeStaleUsageCsv: false,
                moveFile: (src, dst) =>
                {
                    if (dst.Contains(".backup-", StringComparison.Ordinal) && firstBackedUpName == null)
                        firstBackedUpName = Path.GetFileName(dst);
                    if (src.StartsWith(stageDir, StringComparison.OrdinalIgnoreCase) && ++stageMoves2 == 2)
                        throw new IOException("Simulated publish failure on 2nd file");
                    if (src.Contains(".backup-", StringComparison.Ordinal) &&
                        Path.GetFileName(src) == firstBackedUpName)
                        throw new IOException("Simulated rollback failure on 1st backed-up file");
                    File.Move(src, dst, overwrite: true);
                }));
        Assert.NotNull(firstBackedUpName);
        Assert.Contains(".backup-", rollbackError.Message);
        Assert.Contains(firstBackedUpName!, rollbackError.Message);
        string backupDir = Assert.Single(Directory.GetDirectories(destDir, ".backup-*"));
        Assert.True(File.Exists(Path.Combine(backupDir, firstBackedUpName!)));
        Directory.Delete(backupDir, recursive: true);

        // 3. Deterministic new-file delete failure: stage one new file + pre-existing stale usage CSV, fail on the
        // subsequent stale-usage move (guaranteed after brandnew.csv is published), then fail rollback deletion of brandnew.csv.
        string newOnlyStage = Path.Combine(data.DirectoryPath, "stage-new");
        Directory.CreateDirectory(newOnlyStage);
        await File.WriteAllTextAsync(Path.Combine(newOnlyStage, "brandnew.csv"), "NEW_ONLY");
        string staleUsageFail = Path.Combine(destDir, "classicpageauditusage.csv");
        await File.WriteAllTextAsync(staleUsageFail, "STALE_USAGE");
        bool deleteAttempted = false;
        IOException deleteRollbackError = Assert.Throws<IOException>(() =>
            ReportManager.PublishStagedDirectory(
                newOnlyStage,
                destDir,
                removeStaleUsageCsv: true,
                moveFile: (src, dst) =>
                {
                    if (string.Equals(src, staleUsageFail, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Simulated failure removing stale usage CSV");
                    File.Move(src, dst, overwrite: true);
                },
                deleteFile: path =>
                {
                    if (Path.GetFileName(path) == "brandnew.csv")
                    {
                        deleteAttempted = true;
                        throw new IOException("Simulated locked newly created file");
                    }
                    File.Delete(path);
                }));
        Assert.True(deleteAttempted);
        Assert.Contains("brandnew.csv", deleteRollbackError.Message);
        Assert.Contains(".backup-", deleteRollbackError.Message);
        Assert.NotNull(deleteRollbackError.InnerException);
        string preservedBackup = Assert.Single(Directory.GetDirectories(destDir, ".backup-*"));
        Directory.Delete(preservedBackup, recursive: true);
        File.Delete(Path.Combine(destDir, "brandnew.csv"));

        // 4. Clean publish succeeds, removes stale usage CSV, and leaves no .backup-* or lock file behind.
        await File.WriteAllTextAsync(Path.Combine(stageDir, "a.csv"), "NEW_A_3");
        await File.WriteAllTextAsync(Path.Combine(stageDir, "z.csv"), "NEW_Z_3");
        string staleUsage = Path.Combine(destDir, "classicpageauditusage.csv");
        await File.WriteAllTextAsync(staleUsage, "STALE_USAGE");
        ReportManager.PublishStagedDirectory(stageDir, destDir, removeStaleUsageCsv: true);
        Assert.Equal("NEW_A_3", await File.ReadAllTextAsync(aDest));
        Assert.Equal("NEW_Z_3", await File.ReadAllTextAsync(zDest));
        Assert.False(File.Exists(staleUsage));
        Assert.Empty(Directory.GetDirectories(destDir, ".backup-*"));

        // 5. Concurrent publications targeting the same directory serialize cleanly without interleaving.
        string stageA = Path.Combine(data.DirectoryPath, "stage-a");
        string stageB = Path.Combine(data.DirectoryPath, "stage-b");
        Directory.CreateDirectory(stageA);
        Directory.CreateDirectory(stageB);
        await File.WriteAllTextAsync(Path.Combine(stageA, "a.csv"), "CONCURRENT_A");
        await File.WriteAllTextAsync(Path.Combine(stageB, "a.csv"), "CONCURRENT_B");
        int inCriticalSection = 0;
        int maxConcurrent = 0;
        void SerializedMove(string src, string dst)
        {
            int active = Interlocked.Increment(ref inCriticalSection);
            try
            {
                int prev;
                do { prev = maxConcurrent; } while (active > prev && Interlocked.CompareExchange(ref maxConcurrent, active, prev) != prev);
                Thread.Sleep(20);
                File.Move(src, dst, overwrite: true);
            }
            finally
            {
                Interlocked.Decrement(ref inCriticalSection);
            }
        }

        await Task.WhenAll(
            Task.Run(() => ReportManager.PublishStagedDirectory(stageA, destDir, false, moveFile: SerializedMove)),
            Task.Run(() => ReportManager.PublishStagedDirectory(stageB, destDir, false, moveFile: SerializedMove)));
        Assert.Equal(1, maxConcurrent);
    }

    [Fact]
    public void Utf8Ordinal_handles_unpaired_surrogates_and_telemetry_excludes_internal_properties()
    {
        // Unpaired surrogates normalize to U+FFFD (matching Encoding.UTF8) so "\uD800a" < "\uD800b" instead of 0.
        Assert.True(AnalysisReportDigest.Utf8Ordinal.Compare("\uD800a", "\uD800b") < 0);
        Assert.True(AnalysisReportDigest.Utf8Ordinal.Compare("\uF900", "\U0001F600") < 0);

        Dictionary<string, string> telemetryProps = new(StringComparer.Ordinal);
        TelemetryManager.AddStoredSetting(telemetryProps, "ClassicMaterializedRunId", "abc");
        TelemetryManager.AddStoredSetting(telemetryProps, "ClassicMaterializedReportDigest", "def");
        TelemetryManager.AddStoredSetting(telemetryProps, PipelineStore.MaterializedVersionProperty, PipelineStore.CurrentMaterializedVersion);
        TelemetryManager.AddStoredSetting(telemetryProps, "PipelineCollectionOptions:1234", "{\"Tenant\":\"secret\"}");
        TelemetryManager.AddStoredSetting(telemetryProps, "ClassicPages", "True");
        Assert.Single(telemetryProps);
        Assert.Equal("True", telemetryProps["ClassicPages"]);
    }

    private static async Task<(Guid AssessmentId, Guid SnapshotId, Guid CollectionId)> CreateClassicSnapshotAsync(
        PipelineStore store)
    {
        Guid assessmentId = Guid.NewGuid();
        Guid snapshotId = Guid.NewGuid();
        Guid collectionId = Guid.NewGuid();
        await store.CreateCollectionAsync(
            new Core.Storage.Scan { ScanId = assessmentId, CLIMode = "Classic", Status = ScanStatus.Queued },
            new SourceSnapshotRow
            {
                AssessmentId = assessmentId,
                SnapshotId = snapshotId,
                ModuleKey = ClassicPageModule.Key,
                InputVersion = ClassicContentContract.InputVersion,
                ScopeJson = VersionedJson.From(new { scope = "synthetic" }).Json,
                CreatedAtUtc = DateTime.UtcNow,
            },
            new PhaseRunRow
            {
                RunId = collectionId,
                AssessmentId = assessmentId,
                SnapshotId = snapshotId,
                ModuleKey = ClassicPageModule.Key,
                InputVersion = ClassicContentContract.InputVersion,
                Kind = PhaseKind.Collection,
                CurrentPhase = PhaseKind.Collection,
                Status = ScanStatus.Queued,
                ParametersJson = new PipelineRunSettings(4, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(),
                CreatedAtUtc = DateTime.UtcNow,
            });
        await store.SetRunningAsync(assessmentId, collectionId);
        return (assessmentId, snapshotId, collectionId);
    }

    private static async Task<Guid> StartClassicAnalysisAsync(PipelineStore store, Guid assessmentId, Guid snapshotId)
    {
        Guid analysisRunId = Guid.NewGuid();
        await store.CreateAnalysisAsync(new PhaseRunRow
        {
            RunId = analysisRunId,
            AssessmentId = assessmentId,
            SnapshotId = snapshotId,
            ModuleKey = ClassicPageModule.Key,
            InputVersion = ClassicContentContract.InputVersion,
            Kind = PhaseKind.Analysis,
            CurrentPhase = PhaseKind.Analysis,
            Status = ScanStatus.Queued,
            RuleVersion = ClassicPageModule.RuleVersion,
            ParametersJson = new PipelineRunSettings(4, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(),
            CreatedAtUtc = DateTime.UtcNow,
        });
        await store.SetRunningAsync(assessmentId, analysisRunId);
        return analysisRunId;
    }

    private static Task CommitAsync<T>(ISnapshotWriter writer, Guid assessmentId, string kind, string key, T value)
    {
        string identity = kind + ":" + key;
        byte[] bytes = CollectionJson.Bytes(value);
        Guid id = new(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(assessmentId.ToString("D") + "|" + identity)).AsSpan(0, 16));
        return writer.CommitAsync(
            new CollectionRecord(
                new CollectedObservation(
                    id,
                    identity,
                    null,
                    AcquisitionStatus.Complete,
                    VersionedJson.From(new { kind, key }),
                    bytes),
                VersionedJson.From(new { last = identity })),
            default);
    }
}
