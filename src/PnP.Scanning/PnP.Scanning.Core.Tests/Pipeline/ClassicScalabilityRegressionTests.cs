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
    public void CollectionJson_compresses_payloads_and_reads_both_gzip_and_uncompressed_json()
    {
        string body = "<%@ Page Language=\"C#\" Inherits=\"Microsoft.SharePoint.WebPartPages.WikiEditPage\" %>\n" +
                      new string('A', 256 * 1024);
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
            Encoding.UTF8.GetBytes(body));

        byte[] compressed = CollectionJson.Bytes(evidence);
        byte[] plain = Encoding.UTF8.GetBytes(VersionedJson.From(evidence).Json);

        Assert.True(CollectionJson.IsGzip(compressed));
        Assert.True(compressed.Length < plain.Length / 10, $"Expected >10x compression, got {compressed.Length} vs {plain.Length}");

        AspxPageEvidence fromGzip = CollectionJson.Read<AspxPageEvidence>(compressed);
        AspxPageEvidence fromPlain = CollectionJson.Read<AspxPageEvidence>(plain);
        Assert.Equal(evidence.OriginalBytes, fromGzip.OriginalBytes);
        Assert.Equal(evidence.OriginalBytes, fromPlain.OriginalBytes);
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
