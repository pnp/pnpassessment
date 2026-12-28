#nullable enable
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text;
using CsvHelper.Configuration;
using Grpc.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using PnP.Scanning.Core.ClassicPages;
using PnP.Scanning.Core.ClassicPages.Analysis.Audit;
using PnP.Scanning.Core.ClassicPages.Analysis.Module;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Collection.Audit;
using PnP.Scanning.Core.ClassicPages.Collection.Module;
using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Contracts.Audit;
using PnP.Scanning.Core.ClassicPages.Contracts.List;
using PnP.Scanning.Core.ClassicPages.Contracts.Module;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using PnP.Scanning.Core.ClassicPages.Contracts.Site;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;
using PnP.Scanning.Core.Discovery;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Orchestration;
using PnP.Scanning.Core.Scanners;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;
using Xunit;

namespace PnP.Scanning.Core.Tests.Pipeline;

public sealed class ClassicSqliteHardeningTests
{
    [Fact]
    public async Task PopulatePublishingSiteSummaryBoundedAsync_batches_105_sites_in_two_ReadOnly_passes()
    {
        Guid id = Guid.NewGuid();
        string folder = StorageManager.GetScanDataFolder(id);
        try
        {
            StorageManager storage = new(new EphemeralDataProtectionProvider());
            StartRequest start = ClassicContentFixture.MakeOptions();
            List<string> sites = Enumerable.Range(1, 105)
                .Select(i => $"https://contoso.sharepoint.com/sites/pub-{i:D3}")
                .ToList();
            await storage.LaunchNewScanAsync(id, start, sites);

            DateTime baseDate = new(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc);
            using (ScanContext seed = new(id))
            {
                for (int i = 1; i <= 105; i++)
                {
                    string s = sites[i - 1];
                    seed.ClassicWebSummaries.Add(new ClassicWebSummary
                    {
                        ScanId = id,
                        SiteUrl = s,
                        WebUrl = "/",
                        Template = "CMSPUBLISHING#0",
                        IsClassicPublishingSite = true,
                        ClassicPublishingPages = i,
                    });
                    seed.ClassicExtensibilities.Add(new ClassicExtensibility
                    {
                        ScanId = id,
                        SiteUrl = s,
                        WebUrl = "/",
                        CustomMasterPage = $"/_catalogs/masterpage/site-{i:D3}.master",
                        MasterPage = "/_catalogs/masterpage/seattle.master",
                    });
                    seed.ClassicPages.Add(new ClassicPage
                    {
                        ScanId = id,
                        SiteUrl = s,
                        WebUrl = "/",
                        PageUrl = $"/sites/pub-{i:D3}/Pages/default.aspx",
                        PageName = "default.aspx",
                        PageType = ClassicPageRules.PublishingPage,
                        Layout = $"Layout-{i:D3}.aspx",
                        ModifiedAt = baseDate.AddMinutes(i),
                    });
                }

                await seed.SaveChangesAsync();
            }

            CountPublishingSummarySelectsInterceptor counter = new();
            StorageManager.ReadOptionsInterceptorForTesting = builder => builder.AddInterceptors(counter);
            try
            {
                await StorageManager.PopulatePublishingSiteSummaryBoundedAsync(id);
            }
            finally
            {
                StorageManager.ReadOptionsInterceptorForTesting = null;
            }

            using (ScanContext verify = new(id))
            {
                List<ClassicPublishingSiteSummary> rows = await verify.ClassicPublishingSiteSummaries.AsNoTracking()
                    .Where(r => r.ScanId == id)
                    .OrderBy(r => r.SiteUrl)
                    .ToListAsync();
                Assert.Equal(105, rows.Count);
                Assert.Equal(1, rows[0].NumberOfPages);
                Assert.Equal("/_catalogs/masterpage/site-001.master", rows[0].UsedSiteMasterPages);
                Assert.Equal("Layout-001.aspx", rows[0].UsedPageLayouts);
                Assert.Equal(baseDate.AddMinutes(1), rows[0].LastPageUpdateDate);
                Assert.Equal(105, rows[104].NumberOfPages);
                Assert.Equal("/_catalogs/masterpage/site-105.master", rows[104].UsedSiteMasterPages);
                Assert.Equal("Layout-105.aspx", rows[104].UsedPageLayouts);
                Assert.Equal(baseDate.AddMinutes(105), rows[104].LastPageUpdateDate);
            }

            // 105 sites in 2 batches (100 + 5) * 5 batched SELECTs = 10 SELECTs (NOT 525 per-site SELECTs).
            Assert.InRange(counter.PublishingSelectCount, 8, 15);
        }
        finally
        {
            StorageManager.ReadOptionsInterceptorForTesting = null;
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ClassicScanner_PostScanningAsync_commits_large_summaries_in_bounded_batches_and_fences_incomplete_rebuild()
    {
        using StoreCase data = new("classic-postscan-bounded-fence");
        Guid id = Guid.NewGuid();
        string folder = StorageManager.GetScanDataFolder(id);
        string exportDir = Path.Combine(data.DirectoryPath, "export-classic");
        try
        {
            StorageManager storage = new(new EphemeralDataProtectionProvider());
            StartRequest start = ClassicContentFixture.MakeOptions();
            List<string> sites = Enumerable.Range(0, 520)
                .Select(i => $"https://contoso.sharepoint.com/sites/post-{i:D4}")
                .ToList();
            await storage.LaunchNewScanAsync(id, start, sites);
            using (ScanContext seed = new(id))
            {
                (await seed.Scans.SingleAsync(s => s.ScanId == id)).Status = ScanStatus.Paused;
                await seed.SiteCollections.Where(s => s.ScanId == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SiteWebStatus.Finished));
                seed.ClassicWebSummaries.AddRange(sites.Select((url, i) => new ClassicWebSummary
                {
                    ScanId = id,
                    SiteUrl = url,
                    WebUrl = "/",
                    Template = "STS#0",
                    ClassicLists = 1 + (i % 3),
                }));
                seed.Properties.Add(new Property
                {
                    ScanId = id,
                    Name = StorageManager.ClassicPostScanInProgressProperty,
                    Type = "System.Boolean",
                    Value = "true",
                });
                await seed.SaveChangesAsync();
            }

            // While ClassicPostScanInProgress is set, Paused export is rejected, while SetScanStatusAsync(Finished) and
            // EndScanAsync refuse Finished non-throwingly (so the completion loop never crashes) and persist Terminated.
            ReportManager reportMgr = new();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                reportMgr.ExportReportDataAsync(id, exportDir, ","));
            await storage.SetScanStatusAsync(id, ScanStatus.Finished);
            await storage.EndScanAsync(id);
            using (ScanContext checkTerm = new(id))
            {
                PnP.Scanning.Core.Storage.Scan row = await checkTerm.Scans.AsNoTracking().SingleAsync(s => s.ScanId == id);
                Assert.Equal(ScanStatus.Terminated, row.Status);
            }

            // Replaying ClassicScanner.PostScanningAsync rebuilds all 520 summaries in bounded batches and clears the marker.
            ClassicScanner scanner = new(
                null,
                storage,
                null,
                id,
                sites[0],
                "/",
                null,
                new ClassicOptions
                {
                    Mode = Mode.Classic.ToString(),
                    Lists = true,
                    Pages = false,
                    SkipUsageInformation = true,
                });
            await scanner.PostScanningAsync();
            await scanner.PostScanningAsync();

            using (ScanContext verify = new(id))
            {
                Assert.False(await verify.Properties.AsNoTracking().AnyAsync(
                    p => p.ScanId == id && p.Name == StorageManager.ClassicPostScanInProgressProperty));
                ClassicSiteSummary[] summaries = await verify.ClassicSiteSummaries.AsNoTracking()
                    .Where(s => s.ScanId == id)
                    .OrderBy(s => s.SiteUrl)
                    .ToArrayAsync();
                Assert.Equal(520, summaries.Length);
                Assert.Equal(1, summaries[0].ClassicLists);
                Assert.Equal(1 + (519 % 3), summaries[^1].ClassicLists);
            }

            await storage.EndScanAsync(id);
            string staleOmitted = Path.Combine(exportDir, "classicpagesomitted.csv");
            Directory.CreateDirectory(exportDir);
            await File.WriteAllTextAsync(staleOmitted, "ScanId,SiteUrl\n00000000-0000-0000-0000-000000000001,https://old");

            await reportMgr.ExportReportDataAsync(id, exportDir, ",");
            Assert.True(File.Exists(Path.Combine(exportDir, "classicsitesummaries.csv")));
            Assert.False(File.Exists(staleOmitted));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ClassicPageAuditCollector_preserves_restartability_after_partial_AuditPage_token_error_and_handles_malformed_JSON()
    {
        using StoreCase data = new("classic-audit-collector-hardening");
        DateTime startUtc = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime endUtc = startUtc.AddDays(2);
        string siteUrl = "https://contoso.sharepoint.com/sites/audit-hardening";

        // 1. Transient TokenError after partial AuditSubmit + AuditPage receipts leaves chunk uncommitted & restartable.
        {
            Guid scanId = Guid.NewGuid(), snapId = Guid.NewGuid(), collId = Guid.NewGuid();
            ClassicCollectionScope scope = new(
                [siteUrl],
                [new SiteCollectionScope(siteUrl, [], SourceReadState.Complete)],
                true,
                new ClassicCollectionOptions(false, false, false, false, 2),
                startUtc,
                endUtc,
                []);
            await data.Store.CreateCollectionAsync(
                new PnP.Scanning.Core.Storage.Scan { ScanId = scanId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = startUtc },
                new SourceSnapshotRow { SnapshotId = snapId, AssessmentId = scanId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.From(scope).Json, CreatedAtUtc = startUtc },
                new PhaseRunRow { RunId = collId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = startUtc },
                null,
                CancellationToken.None);
            await data.Store.SetRunningAsync(scanId, collId, collId, CancellationToken.None);
            AcquisitionJournal journal = new(new CollectionContext(
                ClassicContentFixture.MakeOptions(),
                VersionedJson.Empty,
                null,
                new ForbiddenOnlineEnvironment(),
                scanId,
                data.Store.CollectionJournal(scanId, snapId, collId)));
            await journal.InitializeAsync(CancellationToken.None);

            string nextUrl = "https://graph.microsoft.com/v1.0/security/auditLog/queries/q1/records?$top=5000&$skiptoken=p2";
            await journal.ReadOrAcquireAsync(
                "AuditSubmit", "0",
                () => Task.FromResult(new ClassicAuditHttpReceipt(200, "{\"id\":\"q1\"}", startUtc)),
                CancellationToken.None);
            await journal.ReadOrAcquireAsync(
                "AuditPoll", "0|0",
                () => Task.FromResult(new ClassicAuditHttpReceipt(200, "{\"status\":\"succeeded\"}", startUtc)),
                CancellationToken.None);
            await journal.ReadOrAcquireAsync(
                "AuditPage", "0|0",
                () => Task.FromResult(new ClassicPageAuditPageSource(
                    0, "q1", 0, $"{{\"value\":[],\"@odata.nextLink\":\"{nextUrl}\"}}", nextUrl, 200, null)),
                CancellationToken.None);

            ClassicPageAuditCollector failing = new(
                ClassicContentFixture.MakeOptions(),
                null!,
                client: new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
                tokenProvider: _ => Task.FromException<string>(new InvalidOperationException("Simulated MSAL outage")),
                pollInterval: TimeSpan.Zero);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                failing.CollectAsync(scope, journal, CancellationToken.None));
            Assert.False(await journal.ContainsAsync("AuditChunk", "0", CancellationToken.None));

            ClassicPageAuditCollector recovered = new(
                ClassicContentFixture.MakeOptions(),
                null!,
                client: new HttpClient(new StubHttpHandler(req =>
                {
                    Assert.Equal(nextUrl, req.RequestUri!.ToString());
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"value\":[]}", Encoding.UTF8, "application/json"),
                    };
                })),
                tokenProvider: _ => Task.FromResult("restored-token"),
                pollInterval: TimeSpan.Zero);
            await recovered.CollectAsync(scope, journal, CancellationToken.None);
            ClassicPageAuditChunkSource? chunk0 = await journal.TryReadAsync<ClassicPageAuditChunkSource>("AuditChunk", "0", CancellationToken.None);
            Assert.NotNull(chunk0);
            Assert.Equal("succeeded", chunk0!.Status);
            Assert.Equal("q1", chunk0.QueryId);
        }

        // 2. Malformed HTTP 200 JSON envelopes (missing/non-string fields & unpaired UTF-16 surrogates) settle as failed.
        foreach ((Func<HttpRequestMessage, HttpResponseMessage> responder, string? expectedQueryId) in new (Func<HttpRequestMessage, HttpResponseMessage>, string?)[]
        {
            (_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") }, null),
            (_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":12345}", Encoding.UTF8, "application/json") }, null),
            (_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"\\ud800\"}", Encoding.UTF8, "application/json") }, null),
            (req => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(req.Method == HttpMethod.Post ? "{\"id\":\"q-poll\"}" : "{\"status\":\"\\ud800\"}", Encoding.UTF8, "application/json") }, "q-poll"),
            (req => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    req.Method == HttpMethod.Post
                        ? "{\"id\":\"q-rec\"}"
                        : req.RequestUri!.AbsolutePath.EndsWith("/records", StringComparison.Ordinal)
                            ? "{\"value\":[],\"@odata.nextLink\":\"\\ud800\"}"
                            : "{\"status\":\"succeeded\"}",
                    Encoding.UTF8,
                    "application/json"),
            }, "q-rec"),
        })
        {
            Guid scanId = Guid.NewGuid(), snapId = Guid.NewGuid(), collId = Guid.NewGuid();
            ClassicCollectionScope scope = new(
                [siteUrl],
                [new SiteCollectionScope(siteUrl, [], SourceReadState.Complete)],
                true,
                new ClassicCollectionOptions(false, false, false, false, 2),
                startUtc,
                endUtc,
                []);
            await data.Store.CreateCollectionAsync(
                new PnP.Scanning.Core.Storage.Scan { ScanId = scanId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = startUtc },
                new SourceSnapshotRow { SnapshotId = snapId, AssessmentId = scanId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.From(scope).Json, CreatedAtUtc = startUtc },
                new PhaseRunRow { RunId = collId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = startUtc },
                null,
                CancellationToken.None);
            await data.Store.SetRunningAsync(scanId, collId, collId, CancellationToken.None);
            AcquisitionJournal journal = new(new CollectionContext(
                ClassicContentFixture.MakeOptions(),
                VersionedJson.Empty,
                null,
                new ForbiddenOnlineEnvironment(),
                scanId,
                data.Store.CollectionJournal(scanId, snapId, collId)));
            await journal.InitializeAsync(CancellationToken.None);

            ClassicPageAuditCollector collector = new(
                ClassicContentFixture.MakeOptions(),
                null!,
                client: new HttpClient(new StubHttpHandler(responder)),
                tokenProvider: _ => Task.FromResult("tok"),
                pollInterval: TimeSpan.Zero);

            await collector.CollectAsync(scope, journal, CancellationToken.None);
            await collector.CollectAsync(scope, journal, CancellationToken.None);
            ClassicPageAuditChunkSource? chunk0 = await journal.TryReadAsync<ClassicPageAuditChunkSource>("AuditChunk", "0", CancellationToken.None);
            Assert.NotNull(chunk0);
            Assert.Equal("failed", chunk0!.Status);
            Assert.Equal(expectedQueryId, chunk0.QueryId);
            Assert.Contains("ParseError", chunk0.Error ?? "", StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DeriveSiteRelativeWebUrl_strips_only_leading_prefix_and_handles_Unicode_without_double_encoding()
    {
        Assert.Equal("/archive", SiteEnumerationManager.DeriveSiteRelativeWebUrl("/sites/it", "/sites/it/archive"));
        Assert.Equal("/archive/sites/it", SiteEnumerationManager.DeriveSiteRelativeWebUrl("/sites/it", "/sites/it/archive/sites/it"));
        Assert.Equal("/", SiteEnumerationManager.DeriveSiteRelativeWebUrl("/sites/it", "/sites/it"));
        Assert.Equal("/reports", SiteEnumerationManager.DeriveSiteRelativeWebUrl("/sites/caf%C3%A9", "/sites/café/reports"));
        Assert.Equal("/my%20reports/caf%C3%A9", SiteEnumerationManager.DeriveSiteRelativeWebUrl("/sites/caf%C3%A9", "/sites/café/my reports/café"));
        Assert.Equal("/caf%C3%A9/Team%20A", SiteEnumerationManager.DeriveSiteRelativeWebUrl("/", "/caf%C3%A9/Team%20A"));
        Assert.Equal("/caf%C3%A9/Team%20A", SiteEnumerationManager.DeriveSiteRelativeWebUrl("/", "/café/Team A"));
        Assert.Equal("/caf%C3%A9/Team%20A", SiteEnumerationManager.DeriveSiteRelativeWebUrlForOptions("/", "/café/Team A", isClassic: true));
        Assert.Equal("/café/Team A", SiteEnumerationManager.DeriveSiteRelativeWebUrlForOptions("/", "/café/Team A", isClassic: false));
        Assert.Equal("/sub%20web", SiteEnumerationManager.DeriveSiteRelativeWebUrlForOptions("/sites/it", "/sites/it/sub web", isClassic: false));
    }

    [Fact]
    public async Task MaterializeClassicAsync_and_export_enforce_zero_chunk_notcollected_parity_and_materialization_fence()
    {
        using StoreCase data = new("classic-zero-chunk-and-fence");
        DateTime now = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        string siteUrl = "https://contoso.sharepoint.com/sites/parity-r201";
        Guid scanId = Guid.NewGuid();
        string scanFolder = StorageManager.GetScanDataFolder(scanId);
        string exportDir = Path.Combine(data.DirectoryPath, "exp-r201");
        try
        {
            PipelineStore localStore = new(Path.GetDirectoryName(scanFolder)!);
            Guid snapId = Guid.NewGuid(), collId = Guid.NewGuid(), runId = Guid.NewGuid();
            ClassicCollectionScope scope = new(
                [siteUrl],
                [new SiteCollectionScope(siteUrl, [], SourceReadState.Complete)],
                false,
                new ClassicCollectionOptions(false, false, false, false, 14),
                now.AddDays(-14),
                now,
                []);
            await localStore.CreateCollectionAsync(
                new PnP.Scanning.Core.Storage.Scan { ScanId = scanId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = now },
                new SourceSnapshotRow { SnapshotId = snapId, AssessmentId = scanId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.From(scope).Json, CreatedAtUtc = now },
                new PhaseRunRow { RunId = collId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = now },
                null,
                CancellationToken.None);
            await localStore.SetRunningAsync(scanId, collId, collId, CancellationToken.None);
            ISnapshotWriter sw = localStore.SnapshotWriter(scanId, snapId, collId);
            await sw.CommitAsync(new CollectionRecord(new CollectedObservation(Guid.NewGuid(), "CollectionScope:assessment", null, AcquisitionStatus.Complete, VersionedJson.From(new { kind = "CollectionScope" }), CollectionJson.Bytes(scope), null), VersionedJson.From(new { kind = "CollectionScope" })), CancellationToken.None);
            SnapshotInfo sealedInfo = await sw.SealAsync(CancellationToken.None);
            await localStore.SettleRootAsync(scanId, collId, ScanStatus.Finished, null, CancellationToken.None);
            await localStore.CreateAnalysisAsync(
                new PhaseRunRow { RunId = runId, AssessmentId = scanId, ParentRunId = collId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, RuleVersion = ClassicPageModule.RuleVersion, Kind = PhaseKind.Analysis, CurrentPhase = PhaseKind.Analysis, Status = ScanStatus.Queued, ParametersJson = (new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json) with { AnalysisRunId = runId }).Serialize(), CreatedAtUtc = now.AddMinutes(1) },
                CancellationToken.None);
            await localStore.SetRunningAsync(scanId, runId, runId, CancellationToken.None);
            IAnalysisResultWriter rw = localStore.ResultWriter(scanId, runId);
            foreach (Guid oid in sealedInfo.ObservationIds)
                await rw.WriteAsync(new AnalysisResult(oid, AnalysisOutcome.Analyzed, "ok", VersionedJson.From(new { ok = true })), CancellationToken.None);

            static async IAsyncEnumerable<AnalysisReportRow> StreamRows(IEnumerable<AnalysisReportRow> items)
            {
                foreach (AnalysisReportRow item in items) yield return item;
                await Task.CompletedTask;
            }

            await localStore.ReportWriter(scanId, runId).PublishStreamingAsync(
                StreamRows(ClassicCompatibility.CreateScopeReportRows(scope, [], [])),
                CancellationToken.None);
            await localStore.FinishAnalysisAsync(scanId, runId);
            await localStore.MaterializeClassicAsync(scanId, runId, CancellationToken.None);

            using (ScanContext db = localStore.CreateContext(scanId))
            {
                ClassicPageAuditUsage usageRow = await db.ClassicPageAuditUsages.AsNoTracking().SingleAsync(u => u.ScanId == scanId);
                Assert.Equal("notcollected", usageRow.QueryStatus);

                // Verify MaterializationInProgress blocks ReportManager export cleanly.
                (await db.Scans.SingleAsync(s => s.ScanId == scanId)).Status = ScanStatus.Finished;
                db.Properties.Add(new Property
                {
                    ScanId = scanId,
                    Name = PipelineStore.MaterializationInProgressProperty,
                    Type = "System.Boolean",
                    Value = "true",
                });
                await db.SaveChangesAsync();
            }

            ReportManager reportMgr = new();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                reportMgr.ExportReportDataAsync(scanId, exportDir, ","));
        }
        finally
        {
            if (Directory.Exists(scanFolder)) Directory.Delete(scanFolder, recursive: true);
        }
    }

    [Fact]
    public async Task PublishStagedDirectory_preserves_newly_written_optional_CSVs_updates_them_and_removes_stale_ones()
    {
        using StoreCase data = new("publish-staged-optional-csvs");
        string exportDir = Path.Combine(data.DirectoryPath, "export");
        Directory.CreateDirectory(exportDir);

        // 1. First-time publication MUST keep freshly staged classicpageauditusage.csv & classicpagesomitted.csv.
        string stage1 = Path.Combine(data.DirectoryPath, "stage1");
        Directory.CreateDirectory(stage1);
        await File.WriteAllTextAsync(Path.Combine(stage1, "classicpages.csv"), "h\nr1");
        await File.WriteAllTextAsync(Path.Combine(stage1, "classicpageauditusage.csv"), "h\nusage-v1");
        await File.WriteAllTextAsync(Path.Combine(stage1, "classicpagesomitted.csv"), "h\nomitted-v1");

        ReportManager.PublishStagedDirectory(stage1, exportDir, removeStaleUsageCsv: true);
        Assert.Equal("h\nusage-v1", await File.ReadAllTextAsync(Path.Combine(exportDir, "classicpageauditusage.csv")));
        Assert.Equal("h\nomitted-v1", await File.ReadAllTextAsync(Path.Combine(exportDir, "classicpagesomitted.csv")));

        // 2. Replacement publication updates both optional CSVs in place.
        string stage2 = Path.Combine(data.DirectoryPath, "stage2");
        Directory.CreateDirectory(stage2);
        await File.WriteAllTextAsync(Path.Combine(stage2, "classicpages.csv"), "h\nr2");
        await File.WriteAllTextAsync(Path.Combine(stage2, "classicpageauditusage.csv"), "h\nusage-v2");
        await File.WriteAllTextAsync(Path.Combine(stage2, "classicpagesomitted.csv"), "h\nomitted-v2");

        ReportManager.PublishStagedDirectory(stage2, exportDir, removeStaleUsageCsv: true);
        Assert.Equal("h\nusage-v2", await File.ReadAllTextAsync(Path.Combine(exportDir, "classicpageauditusage.csv")));
        Assert.Equal("h\nomitted-v2", await File.ReadAllTextAsync(Path.Combine(exportDir, "classicpagesomitted.csv")));

        // 3. Subsequent export omitting them removes the stale copies cleanly.
        string stage3 = Path.Combine(data.DirectoryPath, "stage3");
        Directory.CreateDirectory(stage3);
        await File.WriteAllTextAsync(Path.Combine(stage3, "classicpages.csv"), "h\nr3");

        ReportManager.PublishStagedDirectory(stage3, exportDir, removeStaleUsageCsv: true);
        Assert.True(File.Exists(Path.Combine(exportDir, "classicpages.csv")));
        Assert.False(File.Exists(Path.Combine(exportDir, "classicpageauditusage.csv")));
        Assert.False(File.Exists(Path.Combine(exportDir, "classicpagesomitted.csv")));
    }

    [Fact]
    public async Task PipelineCoordinator_reuses_verified_already_published_report_on_restart_and_disposes_result_reader()
    {
        using StoreCase data = new("already-published-and-dispose");
        DateTime now = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        Guid scanId = Guid.NewGuid(), snapId = Guid.NewGuid(), collId = Guid.NewGuid(), runId = Guid.NewGuid();
        string siteUrl = "https://contoso.sharepoint.com/sites/upgrade-reuse";
        ClassicCollectionScope scope = new(
            [siteUrl],
            [new SiteCollectionScope(siteUrl, [], SourceReadState.Complete)],
            true,
            new ClassicCollectionOptions(false, SkipUsageInformation: true, false, false, 14),
            now.AddDays(-14),
            now,
            []);

        await data.Store.CreateCollectionAsync(
            new PnP.Scanning.Core.Storage.Scan { ScanId = scanId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = now },
            new SourceSnapshotRow { SnapshotId = snapId, AssessmentId = scanId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.From(scope).Json, CreatedAtUtc = now },
            new PhaseRunRow { RunId = collId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = now },
            null,
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, collId, collId, CancellationToken.None);
        ISnapshotWriter sw = data.Store.SnapshotWriter(scanId, snapId, collId);
        await sw.CommitAsync(new CollectionRecord(new CollectedObservation(Guid.NewGuid(), "CollectionScope:assessment", null, AcquisitionStatus.Complete, VersionedJson.From(new { kind = "CollectionScope" }), CollectionJson.Bytes(scope), null), VersionedJson.From(new { kind = "CollectionScope" })), CancellationToken.None);
        SnapshotInfo sealedInfo = await sw.SealAsync(CancellationToken.None);
        await data.Store.SettleRootAsync(scanId, collId, ScanStatus.Finished, null, CancellationToken.None);

        // Simulate a pre-upgrade PR #200 analysis interrupted AFTER ReportDigest committed (with a different row shape
        // than PR #201 would emit on replay) but BEFORE FinishAnalysisAsync ran.
        string pinnedParams = ClassicPageRuleMetadata.Pin(VersionedJson.Empty).Json;
        await data.Store.CreateAnalysisAsync(
            new PhaseRunRow { RunId = runId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, RuleVersion = ClassicPageModule.RuleVersion, Kind = PhaseKind.Analysis, CurrentPhase = PhaseKind.Analysis, Status = ScanStatus.Queued, ParametersJson = (new PipelineRunSettings(1, VersionedJson.Empty.Json, pinnedParams) with { AnalysisRunId = runId }).Serialize(), CreatedAtUtc = now.AddMinutes(1) },
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, runId, runId, CancellationToken.None);
        IAnalysisResultWriter rw = data.Store.ResultWriter(scanId, runId);
        foreach (Guid oid in sealedInfo.ObservationIds)
            await rw.WriteAsync(new AnalysisResult(oid, AnalysisOutcome.Analyzed, "ok", VersionedJson.From(new { kind = "CollectionScope" })), CancellationToken.None);
        ((IDisposable)rw).Dispose();

        // Publish a valid single-row Scope report without chunk splitting (simulating pre-upgrade PR #200 shape),
        // then simulate crash BEFORE FinishAnalysisAsync (root Terminated).
        await data.Store.ReportWriter(scanId, runId).PublishAsync(
            [ClassicCompatibility.CreateScopeReportRow(scope, [], [])],
            CancellationToken.None);
        await data.Store.SettleRootAsync(scanId, runId, ScanStatus.Terminated, "Simulated interruption before FinishAnalysisAsync", CancellationToken.None);

        ModuleRegistry registry = ClassicPageModule.Registry();
        PipelineCoordinator coordinator = new(data.Store, registry, new ForbiddenOnlineEnvironment());

        await coordinator.RestartAsync(scanId);
        ScanStatus finalStatus = await coordinator.WaitForCompletionAsync(scanId).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(finalStatus == ScanStatus.Finished, $"Expected Finished, got {finalStatus}: {(await data.Store.LatestRootAsync(scanId))?.LastError}");
        Assert.Equal(0, data.Store.ActiveResultReaderCountForTesting);

        // Verify deterministic ResultReadCapability disposal even when FinalizeAsync throws.
        Guid failingRunId = Guid.NewGuid();
        await data.Store.CreateAnalysisAsync(
            new PhaseRunRow { RunId = failingRunId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, RuleVersion = "fail-finalizer-test", Kind = PhaseKind.Analysis, CurrentPhase = PhaseKind.Analysis, Status = ScanStatus.Queued, ParametersJson = (new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json) with { AnalysisRunId = failingRunId }).Serialize(), CreatedAtUtc = now.AddMinutes(2) },
            CancellationToken.None);
        await data.Store.SettleRootAsync(scanId, failingRunId, ScanStatus.Terminated, "ready", CancellationToken.None);

        ModuleRegistry failRegistry = new(
            [],
            [
                new AnalysisRegistration(
                    ClassicPageModule.Key,
                    "fail-finalizer-test",
                    [ClassicPageModule.InputVersion],
                    () => new ThrowingFinalizerModule())
            ]);
        PipelineCoordinator failCoord = new(data.Store, failRegistry, new ForbiddenOnlineEnvironment());
        await failCoord.RestartAsync(scanId, runId: failingRunId);
        ScanStatus failedStatus = await failCoord.WaitForCompletionAsync(scanId).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(ScanStatus.Terminated, failedStatus);
        Assert.Equal(0, data.Store.ActiveResultReaderCountForTesting);
    }

    [Fact]
    public async Task StartupRecovery_reconciles_locked_interrupted_assessment_on_demand_when_lock_clears()
    {
        using StoreCase data = new("startup-recovery-deferred-reconcile");
        DateTime now = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        Guid scanId = Guid.NewGuid(), snapId = Guid.NewGuid(), collId = Guid.NewGuid(), runId = Guid.NewGuid();
        string siteUrl = "https://contoso.sharepoint.com/sites/startup-lock";
        ClassicCollectionScope scope = new(
            [siteUrl],
            [new SiteCollectionScope(siteUrl, [], SourceReadState.Complete)],
            true,
            new ClassicCollectionOptions(false, SkipUsageInformation: true, false, false, 14),
            now.AddDays(-14),
            now,
            []);

        await data.Store.CreateCollectionAsync(
            new PnP.Scanning.Core.Storage.Scan { ScanId = scanId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = now },
            new SourceSnapshotRow { SnapshotId = snapId, AssessmentId = scanId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.From(scope).Json, CreatedAtUtc = now },
            new PhaseRunRow { RunId = collId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = now },
            null,
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, collId, collId, CancellationToken.None);
        ISnapshotWriter sw = data.Store.SnapshotWriter(scanId, snapId, collId);
        await sw.CommitAsync(new CollectionRecord(new CollectedObservation(Guid.NewGuid(), "CollectionScope:assessment", null, AcquisitionStatus.Complete, VersionedJson.From(new { kind = "CollectionScope" }), CollectionJson.Bytes(scope), null), VersionedJson.From(new { kind = "CollectionScope" })), CancellationToken.None);
        await sw.SealAsync(CancellationToken.None);
        await data.Store.SettleRootAsync(scanId, collId, ScanStatus.Finished, null, CancellationToken.None);

        string pinnedParams = ClassicPageRuleMetadata.Pin(VersionedJson.Empty).Json;
        await data.Store.CreateAnalysisAsync(
            new PhaseRunRow { RunId = runId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, RuleVersion = ClassicPageModule.RuleVersion, Kind = PhaseKind.Analysis, CurrentPhase = PhaseKind.Analysis, Status = ScanStatus.Queued, ParametersJson = (new PipelineRunSettings(1, VersionedJson.Empty.Json, pinnedParams) with { AnalysisRunId = runId }).Serialize(), CreatedAtUtc = now.AddMinutes(1) },
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, runId, runId, CancellationToken.None);

        ModuleRegistry registry = ClassicPageModule.Registry();
        bool failWrites = true;
        PipelineStore flakyStore = new(
            data.DirectoryPath,
            writeContextFactory: id => failWrites
                ? throw new SqliteException("database is locked", 5)
                : data.Store.CreateContext(id));
        PipelineCoordinator flakyCoordinator = new(flakyStore, registry, new ForbiddenOnlineEnvironment());
        await flakyCoordinator.StartAsync(CancellationToken.None);
        Assert.True(flakyStore.HasPendingStartupRecovery(scanId));

        // Once the transient storage fault clears, RestartAsync reconciles the stuck Running root on demand and runs to Finished.
        failWrites = false;
        await flakyCoordinator.RestartAsync(scanId);
        ScanStatus recoveredStatus = await flakyCoordinator.WaitForCompletionAsync(scanId).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(recoveredStatus == ScanStatus.Finished, $"Expected Finished, got {recoveredStatus}: {(await flakyStore.LatestRootAsync(scanId))?.LastError}");
        Assert.False(flakyStore.HasPendingStartupRecovery(scanId));
    }

    [Fact]
    public async Task EnsureClassicReportReadyAsync_rebuilds_version_2_materialization_once_to_version_3_then_reuses_readonly()
    {
        using StoreCase data = new("materialize-v2-to-v3-upgrade");
        DateTime now = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        Guid scanId = Guid.NewGuid(), snapId = Guid.NewGuid(), collId = Guid.NewGuid(), runId = Guid.NewGuid();
        string siteUrl = "https://contoso.sharepoint.com/sites/upgrade-v2";
        ClassicCollectionScope scope = new(
            [siteUrl],
            [new SiteCollectionScope(siteUrl, [], SourceReadState.Complete)],
            true,
            new ClassicCollectionOptions(false, false, false, false, 14),
            now.AddDays(-14),
            now,
            []);

        await data.Store.CreateCollectionAsync(
            new PnP.Scanning.Core.Storage.Scan { ScanId = scanId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = now },
            new SourceSnapshotRow { SnapshotId = snapId, AssessmentId = scanId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.From(scope).Json, CreatedAtUtc = now },
            new PhaseRunRow { RunId = collId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = now },
            null,
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, collId, collId, CancellationToken.None);
        ISnapshotWriter sw = data.Store.SnapshotWriter(scanId, snapId, collId);
        await sw.CommitAsync(new CollectionRecord(new CollectedObservation(Guid.NewGuid(), "CollectionScope:assessment", null, AcquisitionStatus.Complete, VersionedJson.From(new { kind = "CollectionScope" }), CollectionJson.Bytes(scope), null), VersionedJson.From(new { kind = "CollectionScope" })), CancellationToken.None);
        SnapshotInfo sealedInfo = await sw.SealAsync(CancellationToken.None);
        await data.Store.SettleRootAsync(scanId, collId, ScanStatus.Finished, null, CancellationToken.None);
        await data.Store.CreateAnalysisAsync(
            new PhaseRunRow { RunId = runId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, RuleVersion = ClassicPageModule.RuleVersion, Kind = PhaseKind.Analysis, CurrentPhase = PhaseKind.Analysis, Status = ScanStatus.Queued, ParametersJson = (new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json) with { AnalysisRunId = runId }).Serialize(), CreatedAtUtc = now.AddMinutes(1) },
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, runId, runId, CancellationToken.None);
        IAnalysisResultWriter rw = data.Store.ResultWriter(scanId, runId);
        foreach (Guid oid in sealedInfo.ObservationIds)
            await rw.WriteAsync(new AnalysisResult(oid, AnalysisOutcome.Analyzed, "ok", VersionedJson.From(new { ok = true })), CancellationToken.None);
        ((IDisposable)rw).Dispose();

        await data.Store.ReportWriter(scanId, runId).PublishAsync([ClassicCompatibility.CreateScopeReportRow(scope, [], [])], CancellationToken.None);
        await data.Store.FinishAnalysisAsync(scanId, runId);
        await data.Store.MaterializeClassicAsync(scanId, runId, CancellationToken.None);

        // Downgrade the persisted marker to PR #200 version "3" with PR #200's stale zero-chunk "skipped" audit row.
        using (ScanContext db = data.Store.CreateContext(scanId))
        {
            Property ver = await db.Properties.SingleAsync(p => p.ScanId == scanId && p.Name == PipelineStore.MaterializedVersionProperty);
            ver.Value = "3";
            ClassicPageAuditUsage usage = await db.ClassicPageAuditUsages.SingleAsync(u => u.ScanId == scanId);
            usage.QueryStatus = "skipped";
            await db.SaveChangesAsync();
        }

        PipelineStore freshStore = new(data.DirectoryPath);
        await freshStore.EnsureClassicReportReadyAsync(scanId, runId, CancellationToken.None);
        Assert.Equal(1, freshStore.MaterializeExecutionsForTesting);

        using (ScanContext verify = freshStore.CreateContext(scanId, readOnly: true))
        {
            Property ver = await verify.Properties.AsNoTracking().SingleAsync(p => p.ScanId == scanId && p.Name == PipelineStore.MaterializedVersionProperty);
            Assert.Equal("4", ver.Value);
            ClassicPageAuditUsage usage = await verify.ClassicPageAuditUsages.AsNoTracking().SingleAsync(u => u.ScanId == scanId);
            Assert.Equal("notcollected", usage.QueryStatus);
        }

        // Subsequent export calls reuse read-only without rebuilding again.
        await freshStore.EnsureClassicReportReadyAsync(scanId, runId, CancellationToken.None);
        Assert.Equal(1, freshStore.MaterializeExecutionsForTesting);

        // Also verify startup recovery on a standalone finished classic-pages-v5 Analysis root that crashed after
        // committing valid version-"3" materialization markers (before Scan.Status settled from Running to Finished):
        // MarkInterruptedRunsAsync MUST settle Scan.Status = Finished (not demote the finished v5 root to Terminated),
        // and EnsureReportReadyAsync MUST perform the one-time v3 -> v4 rebuild without requiring the retired v5 analyzer.
        using (ScanContext db = freshStore.CreateContext(scanId))
        {
            PhaseRunRow analysisRoot = await db.PhaseRuns.SingleAsync(r => r.RunId == runId);
            AnalysisRunRow analysisRun = await db.AnalysisRuns.SingleAsync(r => r.AnalysisRunId == runId);
            analysisRoot.RuleVersion = ClassicContentContract.PreviousExportableRuleVersion;
            analysisRun.RuleVersion = ClassicContentContract.PreviousExportableRuleVersion;
            (await db.Scans.SingleAsync(s => s.ScanId == scanId)).Status = ScanStatus.Running;
            Property ver = await db.Properties.SingleAsync(p => p.ScanId == scanId && p.Name == PipelineStore.MaterializedVersionProperty);
            ver.Value = "3";
            ClassicPageAuditUsage usage = await db.ClassicPageAuditUsages.SingleAsync(u => u.ScanId == scanId);
            usage.QueryStatus = "skipped";
            await db.SaveChangesAsync();
        }

        PipelineStore upgradeStore = new(data.DirectoryPath);
        await upgradeStore.MarkInterruptedRunsAsync(CancellationToken.None);
        using (ScanContext afterRecovery = upgradeStore.CreateContext(scanId, readOnly: true))
        {
            Assert.Equal(ScanStatus.Finished, (await afterRecovery.PhaseRuns.SingleAsync(r => r.RunId == runId)).Status);
            Assert.Equal(ScanStatus.Finished, (await afterRecovery.Scans.SingleAsync(s => s.ScanId == scanId)).Status);
        }

        PipelineCoordinator upgradeCoord = new(upgradeStore, ClassicPageModule.Registry(), new ForbiddenOnlineEnvironment());
        await upgradeCoord.EnsureReportReadyAsync(scanId, CancellationToken.None);
        Assert.Equal(1, upgradeStore.MaterializeExecutionsForTesting);
        await upgradeCoord.EnsureReportReadyAsync(scanId, CancellationToken.None);
        Assert.Equal(1, upgradeStore.MaterializeExecutionsForTesting);
        using (ScanContext afterRebuild = upgradeStore.CreateContext(scanId, readOnly: true))
        {
            Assert.Equal(
                "4",
                (await afterRebuild.Properties.AsNoTracking().SingleAsync(p => p.ScanId == scanId && p.Name == PipelineStore.MaterializedVersionProperty)).Value);
            Assert.Equal(
                "notcollected",
                (await afterRebuild.ClassicPageAuditUsages.AsNoTracking().SingleAsync(u => u.ScanId == scanId)).QueryStatus);
        }
    }

    [Fact]
    public async Task AuditOwnerResolution_matches_Greek_final_sigma_identically_across_SQLite_and_dictionary_paths()
    {
        using StoreCase data = new("greek-final-sigma-owner-parity");
        DateTime now = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        string rootSite = "https://contoso.sharepoint.com";
        string greekSite = "https://contoso.sharepoint.com/sites/ΟΣ";
        string auditLocator = "https://contoso.sharepoint.com/sites/ος/SitePages/Home.aspx";
        string[] declaredSites = [rootSite, greekSite];

        // 1. Dictionary lookup resolves /sites/ΟΣ (NOT tenant root).
        Dictionary<string, string> lookup = PipelineStore.BuildSitePrefixLookup(declaredSites);
        Assert.Equal(greekSite, PipelineStore.ResolveOwnerSite(auditLocator, lookup));

        // 2. Materialize end-to-end (SQLite EphemeralAuditSiteCatalog + EphemeralAuditIndex) with BOTH root & Greek site.
        Guid scanId = Guid.NewGuid(), snapId = Guid.NewGuid(), collId = Guid.NewGuid(), runId = Guid.NewGuid();
        ClassicCollectionScope scope = new(
            declaredSites,
            declaredSites.Select(s => new SiteCollectionScope(s, [], SourceReadState.Complete)).ToArray(),
            true,
            new ClassicCollectionOptions(false, false, false, false, 14),
            now.AddDays(-14),
            now,
            []);
        await data.Store.CreateCollectionAsync(
            new PnP.Scanning.Core.Storage.Scan { ScanId = scanId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = now },
            new SourceSnapshotRow { SnapshotId = snapId, AssessmentId = scanId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.From(scope).Json, CreatedAtUtc = now },
            new PhaseRunRow { RunId = collId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = now },
            null,
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, collId, collId, CancellationToken.None);
        ISnapshotWriter sw = data.Store.SnapshotWriter(scanId, snapId, collId);
        Guid chunkObsId = Guid.NewGuid();
        await sw.CommitAsync(new CollectionRecord(new CollectedObservation(Guid.NewGuid(), "CollectionScope:assessment", null, AcquisitionStatus.Complete, VersionedJson.From(new { kind = "CollectionScope" }), CollectionJson.Bytes(scope), null), VersionedJson.From(new { kind = "CollectionScope" })), CancellationToken.None);
        await sw.CommitAsync(new CollectionRecord(new CollectedObservation(chunkObsId, "AuditChunk:0", null, AcquisitionStatus.Complete, VersionedJson.From(new { kind = "AuditChunk" }), CollectionJson.Bytes(new ClassicPageAuditChunkSource(0, now.AddDays(-14), now, "q1", "succeeded", null)), null), VersionedJson.From(new { kind = "AuditChunk" })), CancellationToken.None);
        SnapshotInfo sealedInfo = await sw.SealAsync(CancellationToken.None);
        await data.Store.SettleRootAsync(scanId, collId, ScanStatus.Finished, null, CancellationToken.None);
        await data.Store.CreateAnalysisAsync(
            new PhaseRunRow { RunId = runId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, RuleVersion = ClassicPageModule.RuleVersion, Kind = PhaseKind.Analysis, CurrentPhase = PhaseKind.Analysis, Status = ScanStatus.Queued, ParametersJson = (new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json) with { AnalysisRunId = runId }).Serialize(), CreatedAtUtc = now.AddMinutes(1) },
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, runId, runId, CancellationToken.None);
        IAnalysisResultWriter rw = data.Store.ResultWriter(scanId, runId);
        foreach (Guid oid in sealedInfo.ObservationIds)
            await rw.WriteAsync(new AnalysisResult(oid, AnalysisOutcome.Analyzed, "ok", VersionedJson.From(new { ok = true })), CancellationToken.None);
        ((IDisposable)rw).Dispose();

        ClassicAuditPageStats stat = new(auditLocator, 7, 1, 2, ["u1", "u2"]);
        await data.Store.ReportWriter(scanId, runId).PublishAsync(
            [
                ClassicCompatibility.CreateScopeReportRow(scope, [], [chunkObsId]),
                ClassicCompatibility.CreateAuditReportRow(0, [stat]),
            ],
            CancellationToken.None);
        await data.Store.FinishAnalysisAsync(scanId, runId);
        await data.Store.MaterializeClassicAsync(scanId, runId, CancellationToken.None);

        // SQLite materialization attributed the event to /sites/ΟΣ (NOT tenant root).
        using (ScanContext db = data.Store.CreateContext(scanId, readOnly: true))
        {
            ClassicPageAuditUsage[] rows = await db.ClassicPageAuditUsages.AsNoTracking()
                .Where(u => u.ScanId == scanId)
                .OrderBy(u => u.SiteUrl)
                .ToArrayAsync();
            ClassicPageAuditUsage greekRow = Assert.Single(rows, r => r.SiteUrl == greekSite && r.AuditViewsCount > 0);
            Assert.Contains("Home.aspx", greekRow.PageUrl, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(7, greekRow.AuditViewsCount);
            Assert.Equal(2, greekRow.AuditUniqueUsers);
            Assert.DoesNotContain(rows, r => r.SiteUrl == rootSite && r.AuditViewsCount > 0);

            // EphemeralAuditIndex (streamed CSV path) ALSO attributes strictly to /sites/ΟΣ and NOT root!
            await using EphemeralAuditIndex idx = await EphemeralAuditIndex.BuildAsync(db, runId, declaredSites, CancellationToken.None);
            string locatorKey = ClassicPageAuditAnalysis.LocatorKey(auditLocator);
            AggregatedAuditUsage? greekHit = idx.LookupAggregatedForSite(greekSite, locatorKey, null);
            AggregatedAuditUsage? rootHit = idx.LookupAggregatedForSite(rootSite, locatorKey, null);
            Assert.NotNull(greekHit);
            Assert.Equal(7, greekHit!.Value.Views);
            Assert.Equal(2, greekHit.Value.UniqueUsers);
            Assert.Null(rootHit);
        }
    }

    [Fact]
    public async Task ResultReadCapability_bounds_metadata_recheck_queries_across_repeated_lookups()
    {
        using StoreCase data = new("bounded-metadata-rechecks");
        DateTime now = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        Guid scanId = Guid.NewGuid(), snapId = Guid.NewGuid(), collId = Guid.NewGuid(), runId = Guid.NewGuid();
        await data.Store.CreateCollectionAsync(
            new PnP.Scanning.Core.Storage.Scan { ScanId = scanId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = now },
            new SourceSnapshotRow { SnapshotId = snapId, AssessmentId = scanId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.Empty.Json, CreatedAtUtc = now },
            new PhaseRunRow { RunId = collId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = now },
            null,
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, collId, collId, CancellationToken.None);
        ISnapshotWriter sw = data.Store.SnapshotWriter(scanId, snapId, collId);
        await sw.CommitAsync(new CollectionRecord(new CollectedObservation(Guid.NewGuid(), "FileInventory:https://contoso.sharepoint.com/sites/a|/", null, AcquisitionStatus.Complete, VersionedJson.From(new { kind = "FileInventory" }), Encoding.UTF8.GetBytes("{}"), null), VersionedJson.From(new { kind = "FileInventory" })), CancellationToken.None);
        SnapshotInfo sealedInfo = await sw.SealAsync(CancellationToken.None);
        await data.Store.SettleRootAsync(scanId, collId, ScanStatus.Finished, null, CancellationToken.None);
        await data.Store.CreateAnalysisAsync(
            new PhaseRunRow { RunId = runId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, RuleVersion = ClassicPageModule.RuleVersion, Kind = PhaseKind.Analysis, CurrentPhase = PhaseKind.Analysis, Status = ScanStatus.Queued, ParametersJson = (new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json) with { AnalysisRunId = runId }).Serialize(), CreatedAtUtc = now.AddMinutes(1) },
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, runId, runId, CancellationToken.None);
        IAnalysisResultWriter rw = data.Store.ResultWriter(scanId, runId);
        foreach (Guid oid in sealedInfo.ObservationIds)
            await rw.WriteAsync(new AnalysisResult(oid, AnalysisOutcome.Analyzed, "ok", VersionedJson.From(new { kind = "FileInventory" })), CancellationToken.None);
        ((IDisposable)rw).Dispose();

        IAnalysisResultReader reader = data.Store.ResultReader(scanId, runId);
        try
        {
            for (int i = 0; i < 150; i++)
            {
                _ = await reader.TryReadByIdentityAsync($"FileInventory:https://contoso.sharepoint.com/sites/w{i:D3}|/", CancellationToken.None);
                await foreach (AnalysisResult _ in reader.StreamByIdentityPrefixAsync($"FileEnrichment:https://contoso.sharepoint.com/sites/w{i:D3}|/|", CancellationToken.None))
                {
                }
            }

            Assert.Equal(1, data.Store.ResultPrefixFullManifestValidationsForTesting);
            Assert.InRange(data.Store.ResultMetadataRechecksForTesting, 1, 6);
        }
        finally
        {
            ((IDisposable)reader).Dispose();
        }

        Assert.Equal(0, data.Store.ActiveResultReaderCountForTesting);
    }

    [Fact]
    public async Task AuditPagination_spills_continuation_cycle_set_beyond_256_pages_and_validates_with_SQLite_index()
    {
        using StoreCase data = new("audit-pagination-300-pages");
        DateTime startUtc = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime endUtc = startUtc.AddDays(2);
        string siteUrl = "https://contoso.sharepoint.com/sites/audit-300";
        Guid scanId = Guid.NewGuid(), snapId = Guid.NewGuid(), collId = Guid.NewGuid();
        ClassicCollectionScope scope = new(
            [siteUrl],
            [new SiteCollectionScope(siteUrl, [], SourceReadState.Complete)],
            true,
            new ClassicCollectionOptions(false, false, false, false, 2),
            startUtc,
            endUtc,
            []);
        await data.Store.CreateCollectionAsync(
            new PnP.Scanning.Core.Storage.Scan { ScanId = scanId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = startUtc },
            new SourceSnapshotRow { SnapshotId = snapId, AssessmentId = scanId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.From(scope).Json, CreatedAtUtc = startUtc },
            new PhaseRunRow { RunId = collId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = startUtc },
            null,
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, collId, collId, CancellationToken.None);
        AcquisitionJournal journal = new(new CollectionContext(
            ClassicContentFixture.MakeOptions(),
            VersionedJson.Empty,
            null,
            new ForbiddenOnlineEnvironment(),
            scanId,
            data.Store.CollectionJournal(scanId, snapId, collId)));
        await journal.InitializeAsync(CancellationToken.None);
        await journal.ReadOrAcquireAsync("CollectionScope", "assessment", () => Task.FromResult(scope), CancellationToken.None);

        const int totalPages = 300;
        int pageCalls = 0;
        ClassicPageAuditCollector collector = new(
            ClassicContentFixture.MakeOptions(),
            null!,
            client: new HttpClient(new StubHttpHandler(req =>
            {
                if (req.Method == HttpMethod.Post)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"q300\"}", Encoding.UTF8, "application/json") };
                if (!req.RequestUri!.AbsolutePath.EndsWith("/records", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"succeeded\"}", Encoding.UTF8, "application/json") };
                int idx = Interlocked.Increment(ref pageCalls);
                string body = idx < totalPages
                    ? $"{{\"value\":[],\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/security/auditLog/queries/q300/records?$top=5000&$skiptoken=p{idx}\"}}"
                    : "{\"value\":[]}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            })),
            tokenProvider: _ => Task.FromResult("tok"),
            pollInterval: TimeSpan.Zero);

        await collector.CollectAsync(scope, journal, CancellationToken.None);
        ClassicPageAuditChunkSource? chunk = await journal.TryReadAsync<ClassicPageAuditChunkSource>("AuditChunk", "0", CancellationToken.None);
        Assert.NotNull(chunk);
        Assert.Equal("succeeded", chunk!.Status);
        Assert.Equal(totalPages, pageCalls);

        // Validate through ClassicWebStreaming.ValidateAsync (uses disk-backed EphemeralAuditPageIndex).
        ISnapshotWriter sw = data.Store.SnapshotWriter(scanId, snapId, collId);
        await sw.SealAsync(CancellationToken.None);
        ISnapshotReader sr = data.Store.SnapshotReader(scanId, snapId);
        try
        {
            ClassicStreamingSummary summary = await ClassicWebStreaming.ValidateAsync(
                ClassicWebStreaming.ObservationSource.FromSnapshot(sr),
                scanId,
                CancellationToken.None);
            Assert.Single(summary.AuditChunks);
            Assert.Equal("succeeded", summary.AuditChunks[0].Status);
        }
        finally
        {
            (sr as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task ClassicCollection_defers_Web_catalog_to_receipts_and_runs_end_to_end_analysis_and_materialization()
    {
        using StoreCase data = new("deferred-web-catalog-e2e");
        DateTime now = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        string[] sites = Enumerable.Range(1, 15)
            .Select(i => $"https://contoso.sharepoint.com/sites/defer-{i:D2}")
            .ToArray();

        data.Store.ResetJournalPointReadsForTesting();
        data.Store.PrefixBatchSizesForTesting = new System.Collections.Concurrent.ConcurrentQueue<int>();
        int webDispatchPointReadsBefore = 0;
        bool capturedDispatchStart = false;
        StubDeferredCatalogReader stubReader = new(sites, now, onFirstWebIdentityRead: () =>
        {
            if (!capturedDispatchStart)
            {
                capturedDispatchStart = true;
                webDispatchPointReadsBefore = data.Store.JournalPointReadsForTesting;
            }
        });

        ModuleRegistry registry = new(
            [
                new CollectionRegistration(
                    ClassicPageModule.Key,
                    ClassicPageModule.InputVersion,
                    () => new ClassicContentCollectionModule(
                        (_, _) => Task.FromResult<IClassicContentReader>(stubReader),
                        aggregateInlineScopeByteLimit: 512),
                    ClassicPageModule.ValidateParameters,
                    ClassicPageModule.ValidateOptions)
            ],
            [
                new AnalysisRegistration(
                    ClassicPageModule.Key,
                    ClassicPageModule.RuleVersion,
                    [ClassicPageModule.InputVersion],
                    () => new ClassicPageAnalysisModule(),
                    ClassicPageRuleMetadata.Validate,
                    ClassicPageRuleMetadata.Pin)
            ],
            new Dictionary<string, string> { [ClassicPageModule.Key] = ClassicPageModule.RuleVersion });
        PipelineCoordinator coordinator = new(data.Store, registry, new ForbiddenOnlineEnvironment());

        StartRequest opts = ClassicContentFixture.MakeOptions();
        opts.SitesList = string.Join(",", sites);
        PhaseReply reply = await coordinator.StartPipelineAsync(new StartPipelineRequest
        {
            Collection = new CollectRequest { Module = ClassicPageModule.Key, CollectionOptions = opts },
            RuleVersion = ClassicPageModule.RuleVersion,
        });
        Guid assessmentId = Guid.Parse(reply.AssessmentId);
        ScanStatus status;
        try
        {
            status = await coordinator.WaitForCompletionAsync(assessmentId).WaitAsync(TimeSpan.FromSeconds(120));
        }
        catch (TimeoutException)
        {
            await coordinator.StopAsync(CancellationToken.None);
            throw;
        }

        Assert.Equal(ScanStatus.Finished, status);

        // Confirm CollectionScope:assessment deferred Webs to receipts, dispatch used batched prefix streaming
        // (0 per-site TryReadByIdentityAsync lookups during dispatch), and all 30 Webs materialized!
        Assert.True(capturedDispatchStart);
        Assert.InRange(webDispatchPointReadsBefore, 17, 23);
        Assert.Contains(data.Store.PrefixBatchSizesForTesting, batchSize => batchSize >= 10);

        using (ScanContext db = data.Store.CreateContext(assessmentId, readOnly: true))
        {
            // Deferred scope MUST emit CollectionScopeV2:assessment and NOT legacy CollectionScope:assessment so
            // downlevel analyzers fail closed instead of silently losing deferred receipts.
            Assert.False(await db.SourceObservations.AsNoTracking()
                .AnyAsync(o => o.SourceIdentity == "CollectionScope:assessment"));
            SourceObservationRow scopeObs = await db.SourceObservations.AsNoTracking()
                .SingleAsync(o => o.SourceIdentity == "CollectionScopeV2:assessment");
            ClassicCollectionScope persistedScope = CollectionJson.Read<ClassicCollectionScope>(scopeObs.RawBytes!);
            Assert.True(persistedScope.SiteWebsDeferredToReceipts);
            Assert.Contains(persistedScope.SiteCollections, s => s.Webs.Length == 0);

            // All 15 sites' Webs (30 total Webs) were collected, validated, analyzed, and materialized!
            int webCount = await db.ClassicWebSummaries.AsNoTracking().CountAsync(w => w.ScanId == assessmentId);
            Assert.Equal(30, webCount);
        }
    }

    [Fact]
    public async Task LateRestoredInterruptedAssessment_reconciles_automatically_without_host_restart()
    {
        using StoreCase data = new("late-restored-db-reconcile");
        DateTime now = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        Guid scanId = Guid.NewGuid(), snapId = Guid.NewGuid(), collId = Guid.NewGuid(), runId = Guid.NewGuid();
        string siteUrl = "https://contoso.sharepoint.com/sites/late-restore";
        ClassicCollectionScope scope = new(
            [siteUrl],
            [new SiteCollectionScope(siteUrl, [], SourceReadState.Complete)],
            true,
            new ClassicCollectionOptions(false, SkipUsageInformation: true, false, false, 14),
            now.AddDays(-14),
            now,
            []);

        await data.Store.CreateCollectionAsync(
            new PnP.Scanning.Core.Storage.Scan { ScanId = scanId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = now },
            new SourceSnapshotRow { SnapshotId = snapId, AssessmentId = scanId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.From(scope).Json, CreatedAtUtc = now },
            new PhaseRunRow { RunId = collId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = now },
            null,
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, collId, collId, CancellationToken.None);
        ISnapshotWriter sw = data.Store.SnapshotWriter(scanId, snapId, collId);
        await sw.CommitAsync(new CollectionRecord(new CollectedObservation(Guid.NewGuid(), "CollectionScope:assessment", null, AcquisitionStatus.Complete, VersionedJson.From(new { kind = "CollectionScope" }), CollectionJson.Bytes(scope), null), VersionedJson.From(new { kind = "CollectionScope" })), CancellationToken.None);
        await sw.SealAsync(CancellationToken.None);
        await data.Store.SettleRootAsync(scanId, collId, ScanStatus.Finished, null, CancellationToken.None);

        string pinnedParams = ClassicPageRuleMetadata.Pin(VersionedJson.Empty).Json;
        await data.Store.CreateAnalysisAsync(
            new PhaseRunRow { RunId = runId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, RuleVersion = ClassicPageModule.RuleVersion, Kind = PhaseKind.Analysis, CurrentPhase = PhaseKind.Analysis, Status = ScanStatus.Queued, ParametersJson = (new PipelineRunSettings(1, VersionedJson.Empty.Json, pinnedParams) with { AnalysisRunId = runId }).Serialize(), CreatedAtUtc = now.AddMinutes(1) },
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, runId, runId, CancellationToken.None);

        // Temporarily move assessment.db + sidecars aside while leaving an incidental report/ folder so startup
        // discovery skips the directory entirely.
        string dbPath = data.Store.DatabasePath(scanId);
        string scanDir = Path.GetDirectoryName(dbPath)!;
        string reportDir = Path.Combine(scanDir, "report");
        Directory.CreateDirectory(reportDir);
        await File.WriteAllTextAsync(Path.Combine(reportDir, "classicpages.csv"), "h\n");
        string stashDir = Path.Combine(data.DirectoryPath, "stashed-db");
        Directory.CreateDirectory(stashDir);
        foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            string src = dbPath + suffix;
            if (File.Exists(src))
                File.Move(src, Path.Combine(stashDir, Path.GetFileName(src)));
        }

        PipelineStore hostStore = new(data.DirectoryPath);
        PipelineCoordinator coordinator = new(hostStore, ClassicPageModule.Registry(), new ForbiddenOnlineEnvironment());
        await coordinator.StartAsync(CancellationToken.None);
        Assert.False(hostStore.HasPendingStartupRecovery(scanId));

        // Restore the interrupted Running DB after StartAsync WITHOUT restarting the host.
        foreach (string stashed in Directory.EnumerateFiles(stashDir))
            File.Move(stashed, Path.Combine(scanDir, Path.GetFileName(stashed)));

        // First access (RestartAsync) automatically reconciles the late-appearing Running root and runs to Finished!
        await coordinator.RestartAsync(scanId);
        ScanStatus finalStatus = await coordinator.WaitForCompletionAsync(scanId).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(finalStatus == ScanStatus.Finished, $"Expected Finished, got {finalStatus}: {(await hostStore.LatestRootAsync(scanId))?.LastError}");
    }

    [Fact]
    public async Task LiveSettlement_transient_failure_preserves_exact_Finished_status_for_deferred_reconciliation()
    {
        using StoreCase data = new("live-settlement-deferred-reconcile");
        DateTime now = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        Guid scanId = Guid.NewGuid(), snapId = Guid.NewGuid(), collId = Guid.NewGuid(), runId = Guid.NewGuid();
        string siteUrl = "https://contoso.sharepoint.com/sites/live-settle";
        ClassicCollectionScope scope = new(
            [siteUrl],
            [new SiteCollectionScope(siteUrl, [], SourceReadState.Complete)],
            true,
            new ClassicCollectionOptions(false, SkipUsageInformation: true, false, false, 14),
            now.AddDays(-14),
            now,
            []);

        await data.Store.CreateCollectionAsync(
            new PnP.Scanning.Core.Storage.Scan { ScanId = scanId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = now },
            new SourceSnapshotRow { SnapshotId = snapId, AssessmentId = scanId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.From(scope).Json, CreatedAtUtc = now },
            new PhaseRunRow { RunId = collId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = now },
            null,
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, collId, collId, CancellationToken.None);
        ISnapshotWriter sw = data.Store.SnapshotWriter(scanId, snapId, collId);
        await sw.CommitAsync(new CollectionRecord(new CollectedObservation(Guid.NewGuid(), "CollectionScope:assessment", null, AcquisitionStatus.Complete, VersionedJson.From(new { kind = "CollectionScope" }), CollectionJson.Bytes(scope), null), VersionedJson.From(new { kind = "CollectionScope" })), CancellationToken.None);
        await sw.SealAsync(CancellationToken.None);
        await data.Store.SettleRootAsync(scanId, collId, ScanStatus.Finished, null, CancellationToken.None);

        string pinnedParams = ClassicPageRuleMetadata.Pin(VersionedJson.Empty).Json;
        await data.Store.CreateAnalysisAsync(
            new PhaseRunRow { RunId = runId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, RuleVersion = ClassicPageModule.RuleVersion, Kind = PhaseKind.Analysis, CurrentPhase = PhaseKind.Analysis, Status = ScanStatus.Queued, ParametersJson = (new PipelineRunSettings(1, VersionedJson.Empty.Json, pinnedParams) with { AnalysisRunId = runId }).Serialize(), CreatedAtUtc = now.AddMinutes(1) },
            CancellationToken.None);
        await data.Store.SettleRootAsync(scanId, runId, ScanStatus.Terminated, "ready-for-live-settlement-test", CancellationToken.None);

        // Fail ONLY the final live SettleRootAsync write (after MaterializeClassicAsync has written CurrentMaterializedVersion),
        // keeping the failure active through all bounded retries so ExecuteAsync registers deferred settlement.
        bool injectLiveSettlementFault = true;
        PipelineStore flakyStore = new(
            data.DirectoryPath,
            writeContextFactory: id =>
            {
                if (injectLiveSettlementFault)
                {
                    using ScanContext probe = data.Store.CreateContext(id, readOnly: true);
                    bool materialized = probe.Properties.AsNoTracking().Any(
                        p => p.ScanId == id && p.Name == PipelineStore.MaterializedVersionProperty && p.Value == PipelineStore.CurrentMaterializedVersion);
                    if (materialized)
                        throw new SqliteException("database is locked during final settlement", 5);
                }

                return data.Store.CreateContext(id);
            });

        PipelineCoordinator coordinator = new(flakyStore, ClassicPageModule.Registry(), new ForbiddenOnlineEnvironment());
        await coordinator.RestartAsync(scanId, runId: runId);
        await Assert.ThrowsAsync<SqliteException>(() =>
            coordinator.WaitForCompletionAsync(scanId).WaitAsync(TimeSpan.FromSeconds(90)));

        Assert.False(coordinator.IsActive(scanId));
        Assert.True(flakyStore.HasPendingStartupRecovery(scanId));

        // Clear the transient storage fault: deferred reconciliation settles the exact Finished status WITHOUT rerunning!
        injectLiveSettlementFault = false;
        PhaseRunRow? settledRoot = await flakyStore.LatestRootAsync(scanId);
        Assert.NotNull(settledRoot);
        Assert.Equal(ScanStatus.Finished, settledRoot!.Status);
        Assert.False(flakyStore.HasPendingStartupRecovery(scanId));
        await coordinator.EnsureReportReadyAsync(scanId, CancellationToken.None);
    }

    [Fact]
    public async Task PipelineCoordinator_activates_via_DI_protects_live_legacy_Classic_and_admitting_pipelines_and_replays_timeout_settlement()
    {
        using StoreCase data = new("di-live-legacy-and-timeout-replay");

        // 1. Production DI activation (Program.cs:239 AddSingleton<PipelineCoordinator> requires public constructor).
        ServiceCollection services = new();
        services.AddSingleton(data.Store);
        services.AddSingleton(ClassicPageModule.Registry());
        services.AddSingleton<ICollectionEnvironment>(new ForbiddenOnlineEnvironment());
        services.AddSingleton<PipelineCoordinator>();
        await using ServiceProvider sp = services.BuildServiceProvider();
        PipelineCoordinator diCoordinator = sp.GetRequiredService<PipelineCoordinator>();
        Assert.NotNull(diCoordinator);
        await diCoordinator.StartAsync(CancellationToken.None);

        // 2. Live retained Classic Lists-only scan admitted after StartAsync MUST NOT be killed by concurrent ListAsync.
        Guid liveLegacyId = Guid.NewGuid();
        string liveLegacyFolder = StorageManager.GetScanDataFolder(liveLegacyId);
        try
        {
            StorageManager storage = new(new EphemeralDataProtectionProvider());
            await storage.LaunchNewScanAsync(liveLegacyId, ClassicContentFixture.MakeOptions(), ["https://contoso.sharepoint.com/sites/lists-only"]);
            PipelineStore sharedRootStore = new(Path.GetDirectoryName(liveLegacyFolder)!);
            PipelineCoordinator sharedRootCoord = new(sharedRootStore, ClassicPageModule.Registry(), new ForbiddenOnlineEnvironment());
            await sharedRootCoord.StartAsync(CancellationToken.None);
            Assert.Equal(ScanStatus.Queued, await sharedRootStore.ReadAssessmentStatusAsync(liveLegacyId, CancellationToken.None));

            // Launch a second brand-new retained Classic scan AFTER StartAsync, then list concurrently.
            Guid postStartLegacyId = Guid.NewGuid();
            string postStartFolder = StorageManager.GetScanDataFolder(postStartLegacyId);
            try
            {
                await storage.LaunchNewScanAsync(postStartLegacyId, ClassicContentFixture.MakeOptions(), ["https://contoso.sharepoint.com/sites/lists-only-2"]);
                _ = await sharedRootCoord.ListAsync(new ListRequest());
                ScanStatus? statusAfterList = await sharedRootStore.ReadAssessmentStatusAsync(postStartLegacyId, CancellationToken.None);
                Assert.Equal(ScanStatus.Queued, statusAfterList);
            }
            finally
            {
                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(Path.Join(postStartFolder, StorageManager.DbName));
                if (Directory.Exists(postStartFolder)) Directory.Delete(postStartFolder, recursive: true);
            }
        }
        finally
        {
            SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(Path.Join(liveLegacyFolder, StorageManager.DbName));
            if (Directory.Exists(liveLegacyFolder)) Directory.Delete(liveLegacyFolder, recursive: true);
        }

        // 3. Concurrent ListAsync during CreateCollectionAsync MUST NOT terminate a newly admitted Classic Pages pipeline.
        Guid admittingId = Guid.NewGuid(), admittingSnap = Guid.NewGuid(), admittingRun = Guid.NewGuid();
        DateTime now = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        Task createTask = data.Store.CreateCollectionAsync(
            new PnP.Scanning.Core.Storage.Scan { ScanId = admittingId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = now },
            new SourceSnapshotRow { SnapshotId = admittingSnap, AssessmentId = admittingId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.Empty.Json, CreatedAtUtc = now },
            new PhaseRunRow { RunId = admittingRun, AssessmentId = admittingId, SnapshotId = admittingSnap, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = now },
            null,
            CancellationToken.None);
        Task listTask = Task.Run(async () =>
        {
            for (int i = 0; i < 10; i++)
                _ = await diCoordinator.ListAsync(new ListRequest());
        });
        await Task.WhenAll(createTask, listTask);
        PhaseRunRow? admittedRoot = await data.Store.LatestRootAsync(admittingId);
        Assert.NotNull(admittedRoot);
        Assert.Equal(ScanStatus.Queued, admittedRoot!.Status);

        // 4a. Overlapping concurrent PauseAsync calls hitting SettlementTimeout (NO storage fault) BOTH complete
        //     SetPausingAsync and enter the timeout wait, yet commit exactly ONE termination & ONE ErrorCount increment!
        {
            TaskCompletionSource enteredOverlap = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource releaseOverlap = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ModuleRegistry overlapRegistry = new(
                [
                    new CollectionRegistration(
                        ClassicPageModule.Key,
                        ClassicPageModule.InputVersion,
                        () => new HungCollectionModule(enteredOverlap, releaseOverlap))
                ],
                []);
            int waitersEntered = 0;
            TaskCompletionSource bothWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource triggerTimeouts = new(TaskCreationOptions.RunContinuationsAsynchronously);
            PipelineCoordinator overlapCoord = new(data.Store, overlapRegistry, new ForbiddenOnlineEnvironment())
            {
                SettlementTimeout = TimeSpan.FromSeconds(10),
                WaitForSettlementForTesting = async (_, _, _) =>
                {
                    if (Interlocked.Increment(ref waitersEntered) == 2)
                        bothWaiting.TrySetResult();
                    await triggerTimeouts.Task;
                    throw new TimeoutException("Deterministic overlapping timeout");
                },
            };
            PhaseReply overlapStarted = await overlapCoord.CollectAsync(ClassicContentFixture.Request());
            Guid overlapId = Guid.Parse(overlapStarted.AssessmentId);
            await enteredOverlap.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Task p1 = overlapCoord.PauseAsync(overlapId, all: false);
            Task p2 = overlapCoord.PauseAsync(overlapId, all: false);
            // Deterministically prove BOTH PauseAsync calls completed SetPausingAsync and are simultaneously pending
            // inside their settlement waits BEFORE triggering both timeouts together!
            await bothWaiting.Task.WaitAsync(TimeSpan.FromSeconds(15));
            triggerTimeouts.TrySetResult();
            List<Exception> overlapExceptions = [];
            try { await p1; } catch (Exception ex) { overlapExceptions.Add(ex); }
            try { await p2; } catch (Exception ex) { overlapExceptions.Add(ex); }
            Assert.Equal(2, Volatile.Read(ref waitersEntered));
            Assert.IsType<TimeoutException>(Assert.Single(overlapExceptions));

            PhaseRunRow? overlapRoot = await data.Store.LatestRootAsync(overlapId);
            Assert.NotNull(overlapRoot);
            Assert.Equal(ScanStatus.Terminated, overlapRoot!.Status);
            Assert.Equal(1, overlapRoot.ErrorCount);
            using (ScanContext hdb = data.Store.CreateContext(overlapId, readOnly: true))
            {
                int timeoutHistory = await hdb.History.AsNoTracking()
                    .CountAsync(h => h.ScanId == overlapId && h.Message.Contains("did not settle cancellation"));
                Assert.Equal(1, timeoutHistory);
            }

            releaseOverlap.TrySetResult();
            Assert.Equal(ScanStatus.Terminated, await overlapCoord.WaitForCompletionAsync(overlapId).WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(1, (await data.Store.LatestRootAsync(overlapId))!.ErrorCount);
        }

        // 4b. Deferred cancellation-timeout settlement replays WHILE an unresponsive collector remains active,
        //     retains the active fence against RestartAsync, and never duplicates settlement when the collector exits.
        TaskCompletionSource enteredCollector = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseCollector = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool failTimeoutSettle = false;
        Guid hungId = Guid.Empty;
        PipelineStore timeoutStore = new(
            data.DirectoryPath,
            writeContextFactory: id =>
            {
                if (failTimeoutSettle && id == hungId)
                {
                    using ScanContext probe = data.Store.CreateContext(id, readOnly: true);
                    bool isPausing = probe.PhaseRuns.AsNoTracking().Any(r => r.AssessmentId == id && r.ParentRunId == null && r.Status == ScanStatus.Pausing);
                    if (isPausing)
                        throw new SqliteException("database is locked during timeout settlement", 5);
                }

                return data.Store.CreateContext(id);
            });
        ModuleRegistry hungRegistry = new(
            [
                new CollectionRegistration(
                    ClassicPageModule.Key,
                    ClassicPageModule.InputVersion,
                    () => new HungCollectionModule(enteredCollector, releaseCollector))
            ],
            [
                new AnalysisRegistration(
                    ClassicPageModule.Key,
                    ClassicPageModule.RuleVersion,
                    [ClassicPageModule.InputVersion],
                    () => new ClassicPageAnalysisModule())
            ]);
        PipelineCoordinator timeoutCoord = new(timeoutStore, hungRegistry, new ForbiddenOnlineEnvironment())
        {
            SettlementTimeout = TimeSpan.FromMilliseconds(200),
        };
        await timeoutCoord.StartAsync(CancellationToken.None);

        PhaseReply started = await timeoutCoord.CollectAsync(ClassicContentFixture.Request());
        hungId = Guid.Parse(started.AssessmentId);
        await enteredCollector.Task.WaitAsync(TimeSpan.FromSeconds(15));

        // Arm the transient fault: SetPausingAsync sees Running (succeeds), then timeout SettleRootAsync sees Pausing (throws).
        failTimeoutSettle = true;
        await Assert.ThrowsAsync<SqliteException>(() => timeoutCoord.PauseAsync(hungId, all: false));
        Assert.True(timeoutCoord.IsActive(hungId));
        Assert.True(timeoutStore.HasPendingStartupRecovery(hungId));

        // Clear the storage fault WHILE the collector is STILL blocked: next read replays Terminated ONCE (ErrorCount == 1)!
        failTimeoutSettle = false;
        PhaseRunRow? replayed = await timeoutStore.LatestRootAsync(hungId);
        Assert.NotNull(replayed);
        Assert.Equal(ScanStatus.Terminated, replayed!.Status);
        Assert.Equal(1, replayed.ErrorCount);
        Assert.False(timeoutStore.HasPendingStartupRecovery(hungId));

        // Active fence STILL blocks concurrent RestartAsync until the hung worker actually exits.
        await Assert.ThrowsAsync<InvalidOperationException>(() => timeoutCoord.RestartAsync(hungId));

        // Release the blocked collector: exits cleanly without duplicating ErrorCount or overwriting Terminated.
        releaseCollector.TrySetResult();
        ScanStatus completed = await timeoutCoord.WaitForCompletionAsync(hungId).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(ScanStatus.Terminated, completed);
        PhaseRunRow? finalRoot = await timeoutStore.LatestRootAsync(hungId);
        Assert.Equal(ScanStatus.Terminated, finalRoot!.Status);
        Assert.Equal(1, finalRoot.ErrorCount);

        // 5. Late PauseAsync arriving AFTER standalone collection SealAsync commits (during post-seal WAL checkpoint)
        //    preserves Finished for BOTH WaitForCompletionAsync and persisted rows.
        using StoreCase sealCase = new("post-seal-late-pause");
        TaskCompletionSource enteredPostSealCheckpoint = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resumePostSealCheckpoint = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PipelineStore sealRaceStore = new(sealCase.DirectoryPath, walCheckpointThresholdBytes: 1, walCheckpointIntervalWrites: 1);
        sealRaceStore.BeforeWalCheckpointForTesting = mode =>
        {
            if (mode != "PASSIVE") return;
            foreach (Guid id in sealRaceStore.AssessmentsOnDisk())
            {
                using ScanContext probe = sealRaceStore.CreateContext(id, readOnly: true);
                if (probe.SourceSnapshots.AsNoTracking().Any(s => s.AssessmentId == id && s.IsSealed))
                {
                    enteredPostSealCheckpoint.TrySetResult();
                    resumePostSealCheckpoint.Task.GetAwaiter().GetResult();
                    return;
                }
            }
        };
        ModuleRegistry quickCollectRegistry = new(
            [
                new CollectionRegistration(
                    ClassicPageModule.Key,
                    ClassicPageModule.InputVersion,
                    () => new EmptyQuickCollectionModule())
            ],
            []);
        PipelineCoordinator sealRaceCoord = new(sealRaceStore, quickCollectRegistry, new ForbiddenOnlineEnvironment());
        await sealRaceCoord.StartAsync(CancellationToken.None);
        PhaseReply sealStarted = await sealRaceCoord.CollectAsync(ClassicContentFixture.Request());
        Guid sealedId = Guid.Parse(sealStarted.AssessmentId);
        Task<ScanStatus> waiter = sealRaceCoord.WaitForCompletionAsync(sealedId);
        await enteredPostSealCheckpoint.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Task latePause = sealRaceCoord.PauseAsync(sealedId, all: false);
        await Task.Delay(50);
        resumePostSealCheckpoint.TrySetResult();
        await latePause;
        ScanStatus waiterResult = await waiter.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(ScanStatus.Finished, waiterResult);
        Assert.Equal(ScanStatus.Finished, (await sealRaceStore.LatestRootAsync(sealedId))!.Status);
        Assert.Equal(ScanStatus.Finished, await sealRaceStore.ReadAssessmentStatusAsync(sealedId, CancellationToken.None));

        // 6. A pre-upgrade standalone Classic collection whose snapshot is already sealed (IsSealed = true) while its
        //    collection root was persisted Paused/Terminated MUST resume & finish offline via ForbiddenOnlineEnvironment.
        Guid preSealedId = Guid.NewGuid(), preSealedSnap = Guid.NewGuid(), preSealedColl = Guid.NewGuid();
        DateTime ts = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        await data.Store.CreateCollectionAsync(
            new PnP.Scanning.Core.Storage.Scan { ScanId = preSealedId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = ts },
            new SourceSnapshotRow { SnapshotId = preSealedSnap, AssessmentId = preSealedId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.Empty.Json, CreatedAtUtc = ts },
            new PhaseRunRow { RunId = preSealedColl, AssessmentId = preSealedId, SnapshotId = preSealedSnap, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = ts },
            null,
            CancellationToken.None);
        await data.Store.SetRunningAsync(preSealedId, preSealedColl, preSealedColl, CancellationToken.None);
        ISnapshotWriter preSw = data.Store.SnapshotWriter(preSealedId, preSealedSnap, preSealedColl);
        await preSw.CommitAsync(new CollectionRecord(new CollectedObservation(Guid.NewGuid(), "CollectionScope:assessment", null, AcquisitionStatus.Complete, VersionedJson.From(new { kind = "CollectionScope" }), Encoding.UTF8.GetBytes("{}"), null), VersionedJson.From(new { kind = "CollectionScope" })), CancellationToken.None);
        await preSw.SealAsync(CancellationToken.None);
        // Simulate a pre-upgrade DB where late pause overwrote the already-sealed standalone collection root to Paused.
        using (ScanContext legacyPauseDb = data.Store.CreateContext(preSealedId))
        {
            (await legacyPauseDb.PhaseRuns.SingleAsync(r => r.RunId == preSealedColl)).Status = ScanStatus.Paused;
            (await legacyPauseDb.Scans.SingleAsync(s => s.ScanId == preSealedId)).Status = ScanStatus.Paused;
            await legacyPauseDb.SaveChangesAsync();
        }

        await diCoordinator.RestartAsync(preSealedId);
        ScanStatus preSealedStatus = await diCoordinator.WaitForCompletionAsync(preSealedId).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(ScanStatus.Finished, preSealedStatus);
        Assert.Equal(ScanStatus.Finished, (await data.Store.LatestRootAsync(preSealedId))!.Status);
        Assert.Equal(ScanStatus.Finished, await data.Store.ReadAssessmentStatusAsync(preSealedId, CancellationToken.None));
    }

    [Fact]
    public async Task RestartScanAsync_replays_interrupted_Classic_postscan_when_all_sites_finished_and_export_rejects_missing_DB()
    {
        using StoreCase data = new("restart-classic-postscan-and-missing-db");

        // 1. Restarting an interrupted retained Classic Lists-only scan whose sites all Finished:
        //    (a) Failed post-scan WITHOUT ClassicPostScanInProgress marker still rejects Finished (persisting Terminated),
        //    (b) Crash AFTER clearing marker (PostScanStatus = Running, no marker) and with a DIFFERENT DataProtection key
        //        still replays offline and settles Finished without decrypting credentials or leaving Status == Queued!
        Guid id = Guid.NewGuid();
        string folder = StorageManager.GetScanDataFolder(id);
        string exportDir = Path.Combine(data.DirectoryPath, "export-restarted");
        try
        {
            StorageManager originalStorage = new(new EphemeralDataProtectionProvider());
            StartRequest start = new()
            {
                Mode = Mode.Classic.ToString(),
                AuthMode = "Application",
                Environment = "Production",
                Tenant = "contoso.sharepoint.com",
                TenantId = Guid.NewGuid().ToString("D"),
                ApplicationId = Guid.NewGuid().ToString("D"),
                CertFile = "cert.pfx",
                CertPassword = "secret-password-encrypted-under-original-key",
                Threads = 2,
            };
            start.Properties.Add(new PropertyRequest { Property = Constants.StartClassicInclude, Type = "System.String", Value = "Lists" });
            start.Properties.Add(new PropertyRequest { Property = Constants.StartClassicSkipUsageInformation, Type = "System.Boolean", Value = "true" });
            string siteUrl = "https://contoso.sharepoint.com/sites/lists-restart";
            await originalStorage.LaunchNewScanAsync(id, start, [siteUrl]);

            using (ScanContext seed = new(id))
            {
                PnP.Scanning.Core.Storage.Scan scanRow = await seed.Scans.SingleAsync(s => s.ScanId == id);
                scanRow.Status = ScanStatus.Running;
                scanRow.PostScanStatus = SiteWebStatus.Failed;
                (await seed.SiteCollections.SingleAsync(s => s.ScanId == id)).Status = SiteWebStatus.Finished;
                seed.ClassicWebSummaries.Add(new ClassicWebSummary
                {
                    ScanId = id,
                    SiteUrl = siteUrl,
                    WebUrl = "/",
                    Template = "STS#0",
                    ClassicLists = 4,
                });
                await seed.SaveChangesAsync();
            }

            // (a) Even WITHOUT ClassicPostScanInProgress, PostScanStatus == Failed MUST refuse Finished non-throwingly
            //     (persisting restartable Terminated and returning Terminated to callers) AND a subsequent Classic
            //     assessment still settles Finished cleanly!
            Assert.Equal(ScanStatus.Terminated, await originalStorage.SetScanStatusAsync(id, ScanStatus.Finished));
            Assert.Equal(ScanStatus.Terminated, await originalStorage.EndScanAsync(id));
            using (ScanContext checkFailed = new(id))
                Assert.Equal(ScanStatus.Terminated, (await checkFailed.Scans.AsNoTracking().SingleAsync(s => s.ScanId == id)).Status);

            Guid secondId = Guid.NewGuid();
            string secondFolder = StorageManager.GetScanDataFolder(secondId);
            try
            {
                await originalStorage.LaunchNewScanAsync(secondId, start, [siteUrl]);
                using (ScanContext finishSecondSites = StorageManager.OpenExistingScanContext(secondId))
                {
                    (await finishSecondSites.SiteCollections.SingleAsync(s => s.ScanId == secondId)).Status = SiteWebStatus.Finished;
                    await finishSecondSites.SaveChangesAsync();
                }

                Assert.Equal(ScanStatus.Finished, await originalStorage.SetScanStatusAsync(secondId, ScanStatus.Finished));
                Assert.Equal(ScanStatus.Finished, await originalStorage.EndScanAsync(secondId));
                using ScanContext verifySecond = new(secondId);
                Assert.Equal(ScanStatus.Finished, (await verifySecond.Scans.AsNoTracking().SingleAsync(s => s.ScanId == secondId)).Status);
            }
            finally
            {
                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(Path.Join(secondFolder, StorageManager.DbName));
                if (Directory.Exists(secondFolder)) Directory.Delete(secondFolder, recursive: true);
            }

            // (a2) A historical partially-initialized zero-site DB (PreScanStatus == Queued, 0 SiteCollections rows)
            //      MUST reject restart explicitly, preserve Terminated status, and leave ActiveLegacyDatabases clean!
            Guid partialInitId = Guid.NewGuid();
            string partialInitFolder = StorageManager.GetScanDataFolder(partialInitId);
            string partialInitDbPath = Path.Join(partialInitFolder, StorageManager.DbName);
            try
            {
                await originalStorage.LaunchNewScanAsync(partialInitId, start, []);
                using (ScanContext partialSeed = new(partialInitId))
                {
                    (await partialSeed.Scans.SingleAsync(s => s.ScanId == partialInitId)).Status = ScanStatus.Terminated;
                    await partialSeed.SaveChangesAsync();
                }

                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(partialInitDbPath);
                await Assert.ThrowsAsync<InvalidOperationException>(() => originalStorage.RestartScanAsync(partialInitId));
                using ScanContext verifyPartial = new(partialInitId);
                Assert.Equal(ScanStatus.Terminated, (await verifyPartial.Scans.AsNoTracking().SingleAsync(s => s.ScanId == partialInitId)).Status);
                Assert.False(SqliteDatabaseCoordinator.IsLegacyDatabaseActive(partialInitDbPath));
            }
            finally
            {
                if (Directory.Exists(partialInitFolder)) Directory.Delete(partialInitFolder, recursive: true);
            }

            // (a3) A retained Classic scan with mixed Finished + terminal Failed (access-denied) sites interrupted
            //      mid-post-scan (ClassicPostScanInProgress set) MUST replay offline and settle Finished cleanly!
            Guid mixedTerminalId = Guid.NewGuid();
            string mixedTerminalFolder = StorageManager.GetScanDataFolder(mixedTerminalId);
            try
            {
                string okSite = "https://contoso.sharepoint.com/sites/lists-ok";
                string deniedSite = "https://contoso.sharepoint.com/sites/lists-denied";
                await originalStorage.LaunchNewScanAsync(mixedTerminalId, start, [okSite, deniedSite]);
                using (ScanContext mixedSeed = new(mixedTerminalId))
                {
                    PnP.Scanning.Core.Storage.Scan row = await mixedSeed.Scans.SingleAsync(s => s.ScanId == mixedTerminalId);
                    row.Status = ScanStatus.Terminated;
                    row.PostScanStatus = SiteWebStatus.Running;
                    List<SiteCollection> scs = await mixedSeed.SiteCollections.Where(s => s.ScanId == mixedTerminalId).ToListAsync();
                    scs.Single(s => s.SiteUrl == okSite).Status = SiteWebStatus.Finished;
                    scs.Single(s => s.SiteUrl == deniedSite).Status = SiteWebStatus.Failed;
                    mixedSeed.ClassicWebSummaries.Add(new ClassicWebSummary
                    {
                        ScanId = mixedTerminalId,
                        SiteUrl = okSite,
                        WebUrl = "/",
                        Template = "STS#0",
                        ClassicLists = 7,
                    });
                    mixedSeed.Properties.Add(new Property
                    {
                        ScanId = mixedTerminalId,
                        Name = StorageManager.ClassicPostScanInProgressProperty,
                        Type = "System.Boolean",
                        Value = "true",
                    });
                    await mixedSeed.SaveChangesAsync();
                }

                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(Path.Join(mixedTerminalFolder, StorageManager.DbName));
                _ = await originalStorage.RestartScanAsync(mixedTerminalId);
                using (ScanContext verifyMixed = new(mixedTerminalId))
                {
                    Assert.Equal(ScanStatus.Finished, (await verifyMixed.Scans.AsNoTracking().SingleAsync(s => s.ScanId == mixedTerminalId)).Status);
                    Assert.False(await verifyMixed.Properties.AsNoTracking().AnyAsync(
                        p => p.ScanId == mixedTerminalId && p.Name == StorageManager.ClassicPostScanInProgressProperty));
                    Assert.Equal(SiteWebStatus.Failed, (await verifyMixed.SiteCollections.AsNoTracking().SingleAsync(s => s.ScanId == mixedTerminalId && s.SiteUrl == deniedSite)).Status);
                    Assert.Equal(7, (await verifyMixed.ClassicSiteSummaries.AsNoTracking().SingleAsync(s => s.ScanId == mixedTerminalId)).ClassicLists);
                }

                // Also verify mixed Finished/Failed sites interrupted AFTER PreScanStatus == Finished but BEFORE
                // PostScanStatus leaves Queued (no marker yet) still replay post-scan and settle Finished!
                using (ScanContext beforePostScan = new(mixedTerminalId))
                {
                    PnP.Scanning.Core.Storage.Scan row = await beforePostScan.Scans.SingleAsync(s => s.ScanId == mixedTerminalId);
                    row.Status = ScanStatus.Terminated;
                    row.PreScanStatus = SiteWebStatus.Finished;
                    row.PostScanStatus = SiteWebStatus.Queued;
                    beforePostScan.ClassicSiteSummaries.RemoveRange(beforePostScan.ClassicSiteSummaries.Where(s => s.ScanId == mixedTerminalId));
                    await beforePostScan.SaveChangesAsync();
                }

                _ = await originalStorage.RestartScanAsync(mixedTerminalId);
                using (ScanContext verifyPrePost = new(mixedTerminalId))
                {
                    Assert.Equal(ScanStatus.Finished, (await verifyPrePost.Scans.AsNoTracking().SingleAsync(s => s.ScanId == mixedTerminalId)).Status);
                    Assert.Equal(SiteWebStatus.Finished, (await verifyPrePost.Scans.AsNoTracking().SingleAsync(s => s.ScanId == mixedTerminalId)).PostScanStatus);
                    Assert.Equal(7, (await verifyPrePost.ClassicSiteSummaries.AsNoTracking().SingleAsync(s => s.ScanId == mixedTerminalId)).ClassicLists);
                }

                // A Failed parent site that still has a Queued child Web MUST NOT be settled offline as Finished!
                using (ScanContext pendingWebSeed = new(mixedTerminalId))
                {
                    PnP.Scanning.Core.Storage.Scan row = await pendingWebSeed.Scans.SingleAsync(s => s.ScanId == mixedTerminalId);
                    row.Status = ScanStatus.Terminated;
                    row.PreScanStatus = SiteWebStatus.Finished;
                    row.PostScanStatus = SiteWebStatus.Queued;
                    pendingWebSeed.Webs.Add(new Web
                    {
                        ScanId = mixedTerminalId,
                        SiteUrl = deniedSite,
                        WebUrl = "/pending-subweb",
                        Template = "STS#0",
                        Status = SiteWebStatus.Queued,
                    });
                    await pendingWebSeed.SaveChangesAsync();
                }

                string mixedDbPath = Path.Join(mixedTerminalFolder, StorageManager.DbName);
                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(mixedDbPath);
                await Assert.ThrowsAsync<InvalidOperationException>(() => originalStorage.RestartScanAsync(mixedTerminalId));
                using (ScanContext verifyRefused = new(mixedTerminalId))
                    Assert.Equal(ScanStatus.Terminated, (await verifyRefused.Scans.AsNoTracking().SingleAsync(s => s.ScanId == mixedTerminalId)).Status);
                Assert.False(SqliteDatabaseCoordinator.IsLegacyDatabaseActive(mixedDbPath));

                // Even when an UNRELATED site (Site B) IS Queued, a Failed parent site (deniedSite) with a Queued
                // child Web MUST still reject online restart so the child Web cannot be stranded while marking Finished!
                using (ScanContext mixedOnlineSeed = new(mixedTerminalId))
                {
                    mixedOnlineSeed.SiteCollections.Add(new SiteCollection
                    {
                        ScanId = mixedTerminalId,
                        SiteUrl = "https://contoso.sharepoint.com/sites/lists-queued-b",
                        Status = SiteWebStatus.Queued,
                    });
                    await mixedOnlineSeed.SaveChangesAsync();
                }

                await Assert.ThrowsAsync<InvalidOperationException>(() => originalStorage.RestartScanAsync(mixedTerminalId));
                using (ScanContext verifyOnlineRefused = new(mixedTerminalId))
                    Assert.Equal(ScanStatus.Terminated, (await verifyOnlineRefused.Scans.AsNoTracking().SingleAsync(s => s.ScanId == mixedTerminalId)).Status);
                Assert.False(SqliteDatabaseCoordinator.IsLegacyDatabaseActive(mixedDbPath));

                // A residual Running Web even under a Queued parent site (alongside a Queued sibling) MUST also be
                // rejected since WebsToRestartScanningAsync dispatches only Queued Webs!
                using (ScanContext runningUnderQueued = new(mixedTerminalId))
                {
                    Web orphan = await runningUnderQueued.Webs.SingleAsync(w => w.ScanId == mixedTerminalId && w.SiteUrl == deniedSite);
                    runningUnderQueued.Webs.Remove(orphan);
                    runningUnderQueued.Webs.Add(new Web
                    {
                        ScanId = mixedTerminalId,
                        SiteUrl = "https://contoso.sharepoint.com/sites/lists-queued-b",
                        WebUrl = "/running-child",
                        Template = "STS#0",
                        Status = SiteWebStatus.Running,
                    });
                    runningUnderQueued.Webs.Add(new Web
                    {
                        ScanId = mixedTerminalId,
                        SiteUrl = "https://contoso.sharepoint.com/sites/lists-queued-b",
                        WebUrl = "/queued-sibling",
                        Template = "STS#0",
                        Status = SiteWebStatus.Queued,
                    });
                    await runningUnderQueued.SaveChangesAsync();
                }

                await Assert.ThrowsAsync<InvalidOperationException>(() => originalStorage.RestartScanAsync(mixedTerminalId));
                using (ScanContext verifyRunningRefused = new(mixedTerminalId))
                    Assert.Equal(ScanStatus.Terminated, (await verifyRunningRefused.Scans.AsNoTracking().SingleAsync(s => s.ScanId == mixedTerminalId)).Status);
                Assert.False(SqliteDatabaseCoordinator.IsLegacyDatabaseActive(mixedDbPath));

                // Online Classic restart MUST also invalidate a stale PostScanStatus == Finished checkpoint atomically
                // so a subsequent interruption after retried sites finish forces summary reconstruction!
                using (ScanContext stalePostSeed = new(mixedTerminalId))
                {
                    Web runningChild = await stalePostSeed.Webs.SingleAsync(w => w.ScanId == mixedTerminalId && w.WebUrl == "/running-child");
                    runningChild.Status = SiteWebStatus.Queued;
                    (await stalePostSeed.Scans.SingleAsync(s => s.ScanId == mixedTerminalId)).PostScanStatus = SiteWebStatus.Finished;
                    await stalePostSeed.SaveChangesAsync();
                }

                _ = await originalStorage.RestartScanAsync(mixedTerminalId);
                using (ScanContext verifyInvalidatedPost = new(mixedTerminalId))
                {
                    PnP.Scanning.Core.Storage.Scan row = await verifyInvalidatedPost.Scans.AsNoTracking().SingleAsync(s => s.ScanId == mixedTerminalId);
                    Assert.Equal(ScanStatus.Queued, row.Status);
                    Assert.Equal(SiteWebStatus.Queued, row.PostScanStatus);
                }

                // A Web-less residual Running site alongside a Queued sibling MUST reject online restart (never skipped)!
                using (ScanContext runningSiteSeed = new(mixedTerminalId))
                {
                    (await runningSiteSeed.Scans.SingleAsync(s => s.ScanId == mixedTerminalId)).Status = ScanStatus.Paused;
                    runningSiteSeed.SiteCollections.Add(new SiteCollection
                    {
                        ScanId = mixedTerminalId,
                        SiteUrl = "https://contoso.sharepoint.com/sites/lists-running-no-webs",
                        Status = SiteWebStatus.Running,
                    });
                    await runningSiteSeed.SaveChangesAsync();
                }

                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(mixedDbPath);
                await Assert.ThrowsAsync<InvalidOperationException>(() => originalStorage.RestartScanAsync(mixedTerminalId));
                using (ScanContext verifyRunningSiteRefused = new(mixedTerminalId))
                    Assert.Equal(ScanStatus.Paused, (await verifyRunningSiteRefused.Scans.AsNoTracking().SingleAsync(s => s.ScanId == mixedTerminalId)).Status);
                Assert.False(SqliteDatabaseCoordinator.IsLegacyDatabaseActive(mixedDbPath));

                // Mixed-terminal recovery MUST also work when PreScanStatus == Queued (interrupted pre-scan -> online
                // restart -> sites reach terminal Finished/Failed -> interrupted before post-scan) AND a Queued parent
                // whose nonempty Web catalog is already 100% Finished MUST settle Finished without re-enumerating!
                using (ScanContext terminalWebSiteSeed = new(mixedTerminalId))
                {
                    SiteCollection runningNoWeb = await terminalWebSiteSeed.SiteCollections.SingleAsync(
                        s => s.ScanId == mixedTerminalId && s.SiteUrl == "https://contoso.sharepoint.com/sites/lists-running-no-webs");
                    terminalWebSiteSeed.SiteCollections.Remove(runningNoWeb);

                    // Leave lists-queued-b as Queued, mark ALL its child Webs Finished (simulating crash after final Web
                    // committed and consolidation reset parent to Queued), and set PreScanStatus/PostScanStatus = Queued!
                    foreach (Web w in await terminalWebSiteSeed.Webs.Where(w => w.ScanId == mixedTerminalId).ToListAsync())
                        w.Status = SiteWebStatus.Finished;
                    PnP.Scanning.Core.Storage.Scan row = await terminalWebSiteSeed.Scans.SingleAsync(s => s.ScanId == mixedTerminalId);
                    row.Status = ScanStatus.Terminated;
                    row.PreScanStatus = SiteWebStatus.Queued;
                    row.PostScanStatus = SiteWebStatus.Queued;
                    await terminalWebSiteSeed.SaveChangesAsync();
                }

                _ = await originalStorage.RestartScanAsync(mixedTerminalId);
                Assert.Empty(await originalStorage.SiteCollectionsToRestartScanningAsync(mixedTerminalId));
                using (ScanContext verifySettled = new(mixedTerminalId))
                {
                    Assert.Equal(ScanStatus.Finished, (await verifySettled.Scans.AsNoTracking().SingleAsync(s => s.ScanId == mixedTerminalId)).Status);
                    Assert.Equal(SiteWebStatus.Finished, (await verifySettled.SiteCollections.AsNoTracking().SingleAsync(
                        s => s.ScanId == mixedTerminalId && s.SiteUrl == "https://contoso.sharepoint.com/sites/lists-queued-b")).Status);
                }
            }
            finally
            {
                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(Path.Join(mixedTerminalFolder, StorageManager.DbName));
                if (Directory.Exists(mixedTerminalFolder)) Directory.Delete(mixedTerminalFolder, recursive: true);
            }

            // (b) Restart using a DIFFERENT EphemeralDataProtectionProvider (original key unavailable) while marker is absent
            //     and PostScanStatus == Running (crash after marker cleared before PostScanStatus=Finished/EndScanAsync).
            using (ScanContext postMarkerCrash = new(id))
            {
                PnP.Scanning.Core.Storage.Scan scanRow = await postMarkerCrash.Scans.SingleAsync(s => s.ScanId == id);
                scanRow.PostScanStatus = SiteWebStatus.Running;
                await postMarkerCrash.SaveChangesAsync();
            }

            StorageManager differentKeyStorage = new(new EphemeralDataProtectionProvider());
            SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(Path.Join(folder, StorageManager.DbName));
            _ = await differentKeyStorage.RestartScanAsync(id);
            Assert.Empty(await differentKeyStorage.SiteCollectionsToRestartScanningAsync(id));

            using (ScanContext verify = new(id))
            {
                PnP.Scanning.Core.Storage.Scan scanRow = await verify.Scans.AsNoTracking().SingleAsync(s => s.ScanId == id);
                Assert.Equal(ScanStatus.Finished, scanRow.Status);
                Assert.Equal(SiteWebStatus.Finished, scanRow.PostScanStatus);
                Assert.False(await verify.Properties.AsNoTracking().AnyAsync(
                    p => p.ScanId == id && p.Name == StorageManager.ClassicPostScanInProgressProperty));
                ClassicSiteSummary summary = await verify.ClassicSiteSummaries.AsNoTracking().SingleAsync(s => s.ScanId == id);
                Assert.Equal(4, summary.ClassicLists);
            }

            Assert.False(SqliteDatabaseCoordinator.IsLegacyDatabaseActive(Path.Join(folder, StorageManager.DbName)));
            await new ReportManager().ExportReportDataAsync(id, exportDir, ",");
            Assert.True(File.Exists(Path.Combine(exportDir, "classicsitesummaries.csv")));
        }
        finally
        {
            SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(Path.Join(folder, StorageManager.DbName));
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }

        // 2. GetScanContextForDataExportAsync MUST throw AssessmentStorageUnavailableException without fabricating an
        //    empty placeholder DB, and an empty migrated placeholder DB must NEVER poison migration or late recovery
        //    when replaced by a restored pre-pipeline historical Classic DB (lacking PhaseRuns).
        Guid missingId = Guid.NewGuid();
        string missingFolder = StorageManager.GetScanDataFolder(missingId);
        string missingDbPath = Path.Join(missingFolder, StorageManager.DbName);
        try
        {
            await Assert.ThrowsAsync<AssessmentStorageUnavailableException>(() =>
                StorageManager.GetScanContextForDataExportAsync(missingId));
            Assert.False(File.Exists(missingDbPath));
        }
        finally
        {
            if (Directory.Exists(missingFolder)) Directory.Delete(missingFolder, recursive: true);
        }

        using StoreCase placeholderCase = new("empty-placeholder-does-not-defeat-prepipeline-recovery");
        Guid realId = Guid.NewGuid();
        string realDb = placeholderCase.Store.DatabasePath(realId);
        Directory.CreateDirectory(Path.GetDirectoryName(realDb)!);

        // Build an authentic interrupted pre-pipeline historical Classic DB (migrated only to 20261030031028_SPFileFacts,
        // before PipelineFoundations, so it has NO PhaseRuns table at all).
        DbContextOptions<ScanContext> realOpts = new DbContextOptionsBuilder<ScanContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = realDb, Pooling = false }.ToString())
            .Options;
        using (ScanContext prePipelineDb = new(realOpts))
        {
            await prePipelineDb.GetService<IMigrator>().MigrateAsync("20261030031028_SPFileFacts");
            prePipelineDb.Scans.Add(new PnP.Scanning.Core.Storage.Scan
            {
                ScanId = realId,
                CLIMode = Mode.Classic.ToString(),
                Status = ScanStatus.Running,
                StartDate = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            await prePipelineDb.SaveChangesAsync();
        }

        string stash = Path.Combine(placeholderCase.DirectoryPath, "real-stash");
        Directory.CreateDirectory(stash);
        foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            if (File.Exists(realDb + suffix))
                File.Move(realDb + suffix, Path.Combine(stash, Path.GetFileName(realDb + suffix)));
        }

        // Put an empty migrated DB (zero Scans rows) in place during StartAsync & ListAsync.
        DbContextOptions<ScanContext> emptyOpts = new DbContextOptionsBuilder<ScanContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = realDb, Pooling = false }.ToString())
            .Options;
        using (ScanContext emptyDb = new(emptyOpts))
            await emptyDb.Database.MigrateAsync();

        PipelineStore freshHostStore = new(placeholderCase.DirectoryPath);
        PipelineCoordinator freshHostCoord = new(freshHostStore, ClassicPageModule.Registry(), new ForbiddenOnlineEnvironment());
        await freshHostCoord.StartAsync(CancellationToken.None);
        _ = await freshHostCoord.ListAsync(new ListRequest());

        // Restore the pre-pipeline interrupted Classic DB: host MUST re-migrate it and reconcile Running -> Terminated!
        foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
            if (File.Exists(realDb + suffix)) File.Delete(realDb + suffix);
        foreach (string stashed in Directory.EnumerateFiles(stash))
            File.Move(stashed, Path.Combine(Path.GetDirectoryName(realDb)!, Path.GetFileName(stashed)));

        ScanStatus? reconciledStatus = await freshHostStore.ReadAssessmentStatusAsync(realId, CancellationToken.None);
        Assert.Equal(ScanStatus.Terminated, reconciledStatus);
    }

    [Fact]
    public async Task Chunked_Classic_publication_emits_V2_scope_discriminator_so_older_readers_fail_closed()
    {
        using StoreCase data = new("chunked-scope-v2-discriminator");
        DateTime now = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        Guid scanId = Guid.NewGuid(), snapId = Guid.NewGuid(), collId = Guid.NewGuid(), runId = Guid.NewGuid();
        string siteUrl = "https://contoso.sharepoint.com/sites/chunked-v2";
        ClassicCollectionScope scope = new(
            [siteUrl],
            [new SiteCollectionScope(siteUrl, [], SourceReadState.Complete)],
            true,
            new ClassicCollectionOptions(false, SkipUsageInformation: true, false, false, 14),
            now.AddDays(-14),
            now,
            [],
            SiteWebsDeferredToReceipts: true);

        await data.Store.CreateCollectionAsync(
            new PnP.Scanning.Core.Storage.Scan { ScanId = scanId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = now },
            new SourceSnapshotRow { SnapshotId = snapId, AssessmentId = scanId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.From(scope).Json, CreatedAtUtc = now },
            new PhaseRunRow { RunId = collId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = now },
            null,
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, collId, collId, CancellationToken.None);
        ISnapshotWriter sw = data.Store.SnapshotWriter(scanId, snapId, collId);
        await sw.CommitAsync(new CollectionRecord(new CollectedObservation(Guid.NewGuid(), "CollectionScope:assessment", null, AcquisitionStatus.Complete, VersionedJson.From(new { kind = "CollectionScope" }), CollectionJson.Bytes(scope), null), VersionedJson.From(new { kind = "CollectionScope" })), CancellationToken.None);
        SnapshotInfo sealedInfo = await sw.SealAsync(CancellationToken.None);
        await data.Store.SettleRootAsync(scanId, collId, ScanStatus.Finished, null, CancellationToken.None);

        await data.Store.CreateAnalysisAsync(
            new PhaseRunRow { RunId = runId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, RuleVersion = ClassicPageModule.RuleVersion, Kind = PhaseKind.Analysis, CurrentPhase = PhaseKind.Analysis, Status = ScanStatus.Queued, ParametersJson = (new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json) with { AnalysisRunId = runId }).Serialize(), CreatedAtUtc = now.AddMinutes(1) },
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, runId, runId, CancellationToken.None);
        IAnalysisResultWriter rw = data.Store.ResultWriter(scanId, runId);
        foreach (Guid oid in sealedInfo.ObservationIds)
            await rw.WriteAsync(new AnalysisResult(oid, AnalysisOutcome.Analyzed, "ok", VersionedJson.From(new { ok = true })), CancellationToken.None);
        ((IDisposable)rw).Dispose();

        // Publish chunked scope rows: MUST emit ChunkedScopeKind ("ClassicCompatibilityScopeV2") and NO legacy "ClassicCompatibilityScope".
        await data.Store.ReportWriter(scanId, runId).PublishStreamingAsync(
            ClassicCompatibility.StreamScopeReportRowsAsync(scope, [], [], requiresChunkedFormat: true),
            CancellationToken.None);
        await data.Store.FinishAnalysisAsync(scanId, runId);

        using (ScanContext db = data.Store.CreateContext(scanId, readOnly: true))
        {
            // Simulate an older PR #200 reader that queries ONLY Kind == ClassicCompatibility.ScopeKind: MUST return null (fail closed)!
            AnalysisReportRowEntry? legacyScope = await db.AnalysisReportRows.AsNoTracking()
                .SingleOrDefaultAsync(r => r.AnalysisRunId == runId && r.Kind == ClassicCompatibility.ScopeKind);
            Assert.Null(legacyScope);

            AnalysisReportRowEntry? v2Scope = await db.AnalysisReportRows.AsNoTracking()
                .SingleOrDefaultAsync(r => r.AnalysisRunId == runId && r.Kind == ClassicCompatibility.ChunkedScopeKind);
            Assert.NotNull(v2Scope);
        }

        // PR #201 materialization and report streaming read ClassicCompatibilityScopeV2 seamlessly.
        await data.Store.MaterializeClassicAsync(scanId, runId, CancellationToken.None);
        using (ScanContext readDb = data.Store.CreateContext(scanId, readOnly: true))
        {
            await using ClassicReportStream? stream = await PipelineStore.OpenClassicReportStreamAsync(readDb, scanId, CancellationToken.None);
            Assert.NotNull(stream);
        }

        // Evidence-only deferred snapshot (>16 KiB PolicyExcluded subweb evidence with inline admitted Web):
        // sealed before analysis MUST use CollectionScopeV2:assessment (failing closed on downlevel analyzers)
        // and preserve every PolicyExcluded discovery row when analyzed offline by PR #201.
        using StoreCase evCase = new("evidence-only-deferred-scope-v2");
        string evSite = "https://contoso.sharepoint.com/sites/ev-defer";
        DiscoveryEvidence[] excludedSubwebs = Enumerable.Range(0, 80)
            .Select(i => new DiscoveryEvidence
            {
                ScanId = Guid.Empty,
                SiteUrl = evSite,
                WebUrl = $"/excluded-{i:D3}",
                RecordKey = $"policy-excluded:{i:D3}",
                RowType = DiscoveryRowType.Scope,
                ScopeType = "Web",
                Url = $"{evSite}/excluded-{i:D3}",
                ObservationMethod = "EnumerateWebs",
                DiscoveryStatus = "PolicyExcluded",
                ErrorDetail = new string('e', 240),
                ObservedAtUtc = now,
            })
            .ToArray();

        ModuleRegistry evRegistry = ClassicPageModule.Registry(
            (ctx, _) => Task.FromResult<IClassicContentReader>(new StubEvidenceDeferredReader(evSite, ctx.AssessmentId, excludedSubwebs, now)));
        PipelineCoordinator evCoord = new(evCase.Store, evRegistry, new ForbiddenOnlineEnvironment());
        StartRequest evOpts = ClassicContentFixture.MakeOptions();
        evOpts.SitesList = evSite;
        PhaseReply evColl = await evCoord.CollectAsync(new CollectRequest { Module = ClassicPageModule.Key, CollectionOptions = evOpts });
        Guid evScanId = Guid.Parse(evColl.AssessmentId);
        Guid evSnapId = Guid.Parse(evColl.SnapshotId);
        Assert.Equal(ScanStatus.Finished, await evCoord.WaitForCompletionAsync(evScanId).WaitAsync(TimeSpan.FromSeconds(30)));

        // Sealed snapshot MUST NOT contain legacy CollectionScope:assessment (downlevel analyzers fail closed!).
        using (ScanContext evDb = evCase.Store.CreateContext(evScanId, readOnly: true))
        {
            Assert.False(await evDb.SourceObservations.AsNoTracking().AnyAsync(o => o.SourceIdentity == "CollectionScope:assessment"));
            SourceObservationRow v2Obs = await evDb.SourceObservations.AsNoTracking()
                .SingleAsync(o => o.SourceIdentity == "CollectionScopeV2:assessment");
            ClassicCollectionScope persisted = CollectionJson.Read<ClassicCollectionScope>(v2Obs.RawBytes!);
            Assert.True(persisted.SiteDetailsDeferredToReceipts);
            Assert.False(persisted.SiteWebsDeferredToReceipts);
            Assert.Single(persisted.SiteCollections[0].Webs);
            Assert.Empty(persisted.SiteCollections[0].Evidence ?? []);
        }

        // Detached PR #201 offline analysis restores all 80 PolicyExcluded discovery rows!
        PhaseReply evAnalyze = await evCoord.AnalyzeAsync(new AnalyzeRequest
        {
            Id = evScanId.ToString("D"),
            SnapshotId = evSnapId.ToString("D"),
            RuleVersion = ClassicPageModule.RuleVersion,
            Threads = 1,
        });
        Assert.Equal(ScanStatus.Finished, await evCoord.WaitForCompletionAsync(evScanId).WaitAsync(TimeSpan.FromSeconds(30)));
        using (ScanContext verifyEv = evCase.Store.CreateContext(evScanId, readOnly: true))
        {
            int excludedCount = await verifyEv.ClassicPageDiscoveries.AsNoTracking()
                .CountAsync(d => d.ScanId == evScanId && d.DiscoveryStatus == "PolicyExcluded");
            Assert.Equal(80, excludedCount);
        }
    }

    [Fact]
    public async Task Discovery_journal_SQLite_failures_propagate_missing_Classic_DB_stays_absent_and_concurrent_launch_list_never_races()
    {
        // 1. Local SQLite failures during journal-backed discovery reads (welcome page AND REST folder pages)
        //    MUST propagate instead of being swallowed into synthetic welcome_page_failed/transport_failure gaps.
        Uri webUri = new("https://contoso.sharepoint.com/sites/disc-sql-fail");
        AspxWebAcquisitionContext webCtx = new(Guid.NewGuid(), webUri, Guid.NewGuid(), webUri, "/sites/disc-sql-fail", "STS#0");
        SharePointLiveAspxDiscoveryOptions discOpts = new("test", "declared", "revision", new string('a', 64));

        // 1a. ReadWelcomePageAsync throws SqliteException -> propagates directly (never swallowed into welcome_page_failed)!
        using (SharePointLiveAspxDiscoveryProvider welcomeProvider = new(
                   discOpts,
                   new StubSqliteFaultDiscoveryFactory(webUri, failWelcome: true, failPage: false),
                   webCtx))
        {
            await Assert.ThrowsAsync<SqliteException>(() =>
                welcomeProvider.EnumerateChildrenAsync(welcomeProvider.RootScope, CancellationToken.None));
        }

        // 1b. GetPageAsync throws SqliteException -> propagates directly (never turned into transport_failure)!
        using (SharePointLiveAspxDiscoveryProvider pageProvider = new(
                   discOpts,
                   new StubSqliteFaultDiscoveryFactory(webUri, failWelcome: false, failPage: true),
                   webCtx))
        {
            await Assert.ThrowsAsync<SqliteException>(() =>
                pageProvider.EnumerateChildrenAsync(pageProvider.RootScope, CancellationToken.None));
        }

        // 2. Existing-assessment Classic post-scan & component writes MUST fail with AssessmentStorageUnavailableException
        //    when assessment.db is missing (both before entry AND if DB vanishes mid-offline-replay) and NEVER
        //    fabricate an empty replacement DB file.
        Guid missingId = Guid.NewGuid();
        string missingFolder = StorageManager.GetScanDataFolder(missingId);
        string missingDbPath = Path.Join(missingFolder, StorageManager.DbName);
        try
        {
            StorageManager storage = new(new EphemeralDataProtectionProvider());
            ClassicScanner missingScanner = new(
                null, storage, null, missingId, "https://contoso.sharepoint.com/sites/missing", "/", null,
                new ClassicOptions { Mode = Mode.Classic.ToString(), Lists = true, Pages = false, SkipUsageInformation = true });
            await Assert.ThrowsAsync<AssessmentStorageUnavailableException>(() => missingScanner.PostScanningAsync());
            await Assert.ThrowsAsync<AssessmentStorageUnavailableException>(() => StorageManager.PopulatePublishingSiteSummaryBoundedAsync(missingId));
            await Assert.ThrowsAsync<AssessmentStorageUnavailableException>(() => storage.StoreClassicListInformationAsync(missingId, []));
            await Assert.ThrowsAsync<AssessmentStorageUnavailableException>(() => storage.StoreClassicExtensibilityInformationAsync(missingId, []));
            await Assert.ThrowsAsync<AssessmentStorageUnavailableException>(() => storage.StoreClassicUserCustomActionInformationAsync(missingId, []));
            await Assert.ThrowsAsync<AssessmentStorageUnavailableException>(() => storage.StoreSiteSummaryAsync(missingId, "https://contoso.sharepoint.com/sites/missing", "/", "STS#0", null));
            Assert.False(File.Exists(missingDbPath));
        }
        finally
        {
            if (Directory.Exists(missingFolder)) Directory.Delete(missingFolder, recursive: true);
        }

        // 2b. Database disappearing mid-offline-restart (after SetPostScanStatusAsync(Running) while compatibility
        //     read lease holds PostScanningAsync) MUST propagate AssessmentStorageUnavailableException and NEVER
        //     fabricate a replacement DB in the catch block!
        Guid vanishId = Guid.NewGuid();
        string vanishFolder = StorageManager.GetScanDataFolder(vanishId);
        string vanishDbPath = Path.Join(vanishFolder, StorageManager.DbName);
        try
        {
            StorageManager vanishStorage = new(new EphemeralDataProtectionProvider());
            StartRequest vanishStart = new()
            {
                Mode = Mode.Classic.ToString(),
                AuthMode = "Application",
                Environment = "Production",
                Tenant = "contoso.sharepoint.com",
                TenantId = Guid.NewGuid().ToString("D"),
                ApplicationId = Guid.NewGuid().ToString("D"),
                Threads = 2,
            };
            vanishStart.Properties.Add(new PropertyRequest { Property = Constants.StartClassicInclude, Type = "System.String", Value = "Lists" });
            vanishStart.Properties.Add(new PropertyRequest { Property = Constants.StartClassicSkipUsageInformation, Type = "System.Boolean", Value = "true" });
            string siteUrl = "https://contoso.sharepoint.com/sites/vanish-replay";
            await vanishStorage.LaunchNewScanAsync(vanishId, vanishStart, [siteUrl]);
            using (ScanContext seed = new(vanishId))
            {
                PnP.Scanning.Core.Storage.Scan row = await seed.Scans.SingleAsync(s => s.ScanId == vanishId);
                row.Status = ScanStatus.Terminated;
                row.PreScanStatus = SiteWebStatus.Finished;
                (await seed.SiteCollections.SingleAsync(s => s.ScanId == vanishId)).Status = SiteWebStatus.Finished;
                await seed.SaveChangesAsync();
            }

            SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(vanishDbPath);
            bool hitPostScanBoundary = false;
            vanishStorage.BeforeOfflineClassicPostScanForTesting = () =>
            {
                // Deterministically verify PostScanStatus == Running was durably committed before deleting assessment.db
                // right ahead of PostScanningAsync so the offline replay catch block's cleanup path is truly exercised!
                using (ScanContext probe = StorageManager.OpenExistingScanContext(vanishId, readOnly: true))
                    Assert.Equal(SiteWebStatus.Running, probe.Scans.Single(s => s.ScanId == vanishId).PostScanStatus);
                hitPostScanBoundary = true;
                foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
                    if (File.Exists(vanishDbPath + suffix)) File.Delete(vanishDbPath + suffix);
            };

            await Assert.ThrowsAsync<AssessmentStorageUnavailableException>(() => vanishStorage.RestartScanAsync(vanishId));
            Assert.True(hitPostScanBoundary);
            Assert.False(File.Exists(vanishDbPath));
            Assert.False(SqliteDatabaseCoordinator.IsLegacyDatabaseActive(vanishDbPath));
        }
        finally
        {
            SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(vanishDbPath);
            if (Directory.Exists(vanishFolder)) Directory.Delete(vanishFolder, recursive: true);
        }

        // 3. Synchronized concurrent LaunchNewScanAsync + ListRootsWithErrorsAsync + ReadScanResultFromDiskAsync:
        //    deterministically hold the writer gate inside LaunchNewScanAsync after MigrateAsync(), verify competing
        //    reads block until launch commits, then assert BOTH competing reads succeed with zero FailedDiscoveries!
        Guid raceId = Guid.NewGuid();
        string raceFolder = StorageManager.GetScanDataFolder(raceId);
        string raceDbPath = Path.Join(raceFolder, StorageManager.DbName);
        try
        {
            TaskCompletionSource launchHoldingGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource releaseLaunch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            StorageManager storage = new(new EphemeralDataProtectionProvider())
            {
                AfterLaunchMigrateForTesting = () =>
                {
                    launchHoldingGate.TrySetResult();
                    releaseLaunch.Task.GetAwaiter().GetResult();
                },
            };
            PipelineStore sharedRootStore = new(Path.GetDirectoryName(raceFolder)!);
            StartRequest start = ClassicContentFixture.MakeOptions();
            List<string> sites = Enumerable.Range(0, 500)
                .Select(i => $"https://contoso.sharepoint.com/sites/race-{i:D3}")
                .ToList();

            Task launchTask = Task.Run(() => storage.LaunchNewScanAsync(raceId, start, sites));
            try
            {
                await launchHoldingGate.Task.WaitAsync(TimeSpan.FromSeconds(15));

                // Launch now holds the shared assessment writer gate right after MigrateAsync() and before tx.CommitAsync().
                Task<ScanResultFromDatabase> competingReadTask = StorageManager.ReadScanResultFromDiskAsync(raceId);
                Task<(IReadOnlyList<PhaseRunRow> Roots, IReadOnlyList<Guid> LegacyAssessments, IReadOnlyList<PipelineStore.StartupDiscoveryFailure> FailedDiscoveries)> competingListTask =
                    sharedRootStore.ListRootsWithErrorsAsync(CancellationToken.None);

                await Task.Delay(75);
                Assert.False(competingReadTask.IsCompleted);

                releaseLaunch.TrySetResult();
                await launchTask.WaitAsync(TimeSpan.FromSeconds(15));
                ScanResultFromDatabase? diskResult = await competingReadTask.WaitAsync(TimeSpan.FromSeconds(15));
                var listResult = await competingListTask.WaitAsync(TimeSpan.FromSeconds(15));

                Assert.DoesNotContain(listResult.FailedDiscoveries, f => f.AssessmentId == raceId);
                Assert.NotNull(diskResult);
                Assert.Equal(ScanStatus.Queued, diskResult!.Status);
                Assert.Equal(500, diskResult.SiteCollectionsToScan);

                // Also verify RestartScanAsync on a Paused 500-site Classic assessment (100 with terminal Web catalogs
                // + 400 genuinely queued sites) waits for an active compatibility read lease AND settles all 100
                // terminal-Web sites in O(1) total ReadOnly + ReadWrite SQL commands (NEVER 500+ N+1 per-site queries)!
                using (ScanContext pauseDb = StorageManager.OpenExistingScanContext(raceId))
                {
                    (await pauseDb.Scans.SingleAsync(s => s.ScanId == raceId)).Status = ScanStatus.Paused;
                    for (int i = 0; i < 100; i++)
                    {
                        pauseDb.Webs.Add(new Web
                        {
                            ScanId = raceId,
                            SiteUrl = sites[i],
                            WebUrl = "/",
                            Template = "STS#0",
                            Status = i % 10 == 0 ? SiteWebStatus.Failed : SiteWebStatus.Finished,
                        });
                    }

                    await pauseDb.SaveChangesAsync();
                }

                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(raceDbPath);
                CountAllSqlCommandsInterceptor sqlCounter = new();
                StorageManager.ScanOptionsInterceptorForTesting = (targetId, b) =>
                {
                    if (targetId == raceId) b.AddInterceptors(sqlCounter);
                };
                try
                {
                    IDisposable exportLease = await SqliteDatabaseCoordinator.EnterCompatibilityReadAsync(raceDbPath, CancellationToken.None);
                    Task<StartRequest> onlineRestartTask;
                    try
                    {
                        onlineRestartTask = storage.RestartScanAsync(raceId);
                        await Task.Delay(75);
                        Assert.False(onlineRestartTask.IsCompleted);
                        using ScanContext stillPaused = StorageManager.OpenExistingScanContext(raceId, readOnly: true);
                        Assert.Equal(ScanStatus.Paused, (await stillPaused.Scans.SingleAsync(s => s.ScanId == raceId)).Status);
                    }
                    finally
                    {
                        exportLease.Dispose();
                    }

                    _ = await onlineRestartTask.WaitAsync(TimeSpan.FromSeconds(15));
                    // 500 sites (including 100 settled via correlated set-based UPDATE) MUST execute O(1) total
                    // ReadOnly + ReadWrite SQL commands (<= 25 total, never 500+ N+1 per-site SELECTs!).
                    Assert.InRange(sqlCounter.CommandCount, 1, 25);
                }
                finally
                {
                    StorageManager.ScanOptionsInterceptorForTesting = null;
                }

                using (ScanContext verifySettledBatch = StorageManager.OpenExistingScanContext(raceId, readOnly: true))
                {
                    Assert.Equal(ScanStatus.Queued, (await verifySettledBatch.Scans.SingleAsync(s => s.ScanId == raceId)).Status);
                    Assert.Equal(90, await verifySettledBatch.SiteCollections.CountAsync(s => s.ScanId == raceId && s.Status == SiteWebStatus.Finished));
                    Assert.Equal(10, await verifySettledBatch.SiteCollections.CountAsync(s => s.ScanId == raceId && s.Status == SiteWebStatus.Failed));
                    Assert.Equal(400, await verifySettledBatch.SiteCollections.CountAsync(s => s.ScanId == raceId && s.Status == SiteWebStatus.Queued));
                }

                // Also verify historical Classic Pages adoption (CreateCollectionAsync with adoptLegacy: true) waits for
                // an active compatibility read lease before transitioning Paused -> Queued!
                using (ScanContext pauseForAdopt = StorageManager.OpenExistingScanContext(raceId))
                {
                    (await pauseForAdopt.Scans.SingleAsync(s => s.ScanId == raceId)).Status = ScanStatus.Paused;
                    await pauseForAdopt.SaveChangesAsync();
                }

                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(raceDbPath);
                IDisposable adoptExportLease = await SqliteDatabaseCoordinator.EnterCompatibilityReadAsync(raceDbPath, CancellationToken.None);
                Task<bool> adoptTask;
                DateTime adoptNow = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
                Guid adoptSnap = Guid.NewGuid(), adoptRoot = Guid.NewGuid();
                try
                {
                    adoptTask = sharedRootStore.CreateCollectionAsync(
                        new PnP.Scanning.Core.Storage.Scan { ScanId = raceId, CLIMode = Mode.Classic.ToString(), Status = ScanStatus.Queued, StartDate = adoptNow },
                        new SourceSnapshotRow { SnapshotId = adoptSnap, AssessmentId = raceId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.Empty.Json, CreatedAtUtc = adoptNow },
                        new PhaseRunRow { RunId = adoptRoot, AssessmentId = raceId, SnapshotId = adoptSnap, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = adoptNow },
                        null,
                        CancellationToken.None,
                        adoptLegacy: true);
                    await Task.Delay(75);
                    Assert.False(adoptTask.IsCompleted);
                    using ScanContext stillPausedAdopt = StorageManager.OpenExistingScanContext(raceId, readOnly: true);
                    Assert.Equal(ScanStatus.Paused, (await stillPausedAdopt.Scans.SingleAsync(s => s.ScanId == raceId)).Status);
                }
                finally
                {
                    adoptExportLease.Dispose();
                }

                Assert.True(await adoptTask.WaitAsync(TimeSpan.FromSeconds(15)));
                using (ScanContext adoptedQueued = StorageManager.OpenExistingScanContext(raceId, readOnly: true))
                    Assert.Equal(ScanStatus.Queued, (await adoptedQueued.Scans.SingleAsync(s => s.ScanId == raceId)).Status);
            }
            finally
            {
                releaseLaunch.TrySetResult();
                try { await launchTask.WaitAsync(TimeSpan.FromSeconds(15)); }
                catch { /* Ensure gate is always released before directory cleanup. */ }
            }
        }
        finally
        {
            SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(raceDbPath);
            if (Directory.Exists(raceFolder)) Directory.Delete(raceFolder, recursive: true);
        }
    }

    private sealed class StubSqliteFaultDiscoveryFactory(Uri webUrl, bool failWelcome, bool failPage) : ISharePointAspxRestClientFactory
    {
        public Task<ISharePointAspxRestClient> GetAsync(Uri url, CancellationToken cancellationToken = default) =>
            Task.FromResult<ISharePointAspxRestClient>(new StubSqliteFaultDiscoveryClient(webUrl, failWelcome, failPage));

        public void Dispose() { }
    }

    private sealed class StubSqliteFaultDiscoveryClient(Uri webUrl, bool failWelcome, bool failPage) : ISharePointAspxRestClient
    {
        public Uri WebUrl => webUrl;

        public Task<SharePointModeledValue> ReadWelcomePageAsync(CancellationToken cancellationToken = default)
        {
            if (failWelcome) throw new SqliteException("simulated SQLite journal failure on welcome page", 5);
            return Task.FromResult(new SharePointModeledValue(
                DiscoveryTerminalOutcome.Complete, "SitePages/Home.aspx", "stub", "welcome", null, "stub:welcome", DateTimeOffset.UtcNow));
        }

        public Task<SharePointRestPage> GetPageAsync(Uri requestUri, CancellationToken cancellationToken = default)
        {
            if (failPage) throw new SqliteException("simulated SQLite journal failure on REST page", 5);
            return Task.FromResult(new SharePointRestPage(
                requestUri, System.Net.HttpStatusCode.OK, [], null, "ok", "stub",
                DiscoveryTerminalOutcome.Complete, null, SharePointSemanticDetectorResults.None,
                DateTimeOffset.UtcNow, 1, 1));
        }

        public Task<SharePointResolvedFile> ResolveFileAsync(string serverRelativeUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SharePointResolvedFile(
                DiscoveryTerminalOutcome.Failed, null, null, serverRelativeUrl, null, "stub:resolve", "not_found"));

        public Task<SharePointModeledFolderResult> ReadFolderAsync(string serverRelativeUrl, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Dispose() { }
    }

    private sealed class StubEvidenceDeferredReader(string siteUrl, Guid assessmentId, DiscoveryEvidence[] excludedSubwebs, DateTime now) : IClassicContentReader
    {
        public Task<ClassicCollectionScope> ReadSiteSelectionAsync(ClassicCollectionOptions options, CancellationToken token) =>
            Task.FromResult(new ClassicCollectionScope(
                [siteUrl],
                [],
                true,
                options with { SkipUsageInformation = true },
                now.AddDays(-14),
                now,
                []));

        public Task<SiteCollectionScope> ReadWebScopesAsync(string site, CancellationToken token)
        {
            foreach (DiscoveryEvidence ev in excludedSubwebs)
                ev.ScanId = assessmentId;
            return Task.FromResult(new SiteCollectionScope(
                siteUrl,
                [new WebScope(siteUrl, "/", "STS#0")],
                SourceReadState.Complete,
                excludedSubwebs));
        }

        public Task<WebFacts> ReadIdentityAsync(WebScope web, CancellationToken token) =>
            Task.FromResult(new WebFacts(
                web.SiteCollectionUrl, web.WebUrl, web.WebTemplate, Guid.NewGuid(), Guid.NewGuid(), now,
                [], [], "SitePages/Home.aspx", SourceReadState.Complete, true, SourceReadState.Complete,
                null, 1033, null, SourceReadState.NotAttempted, SourceReadState.Complete));

        public Task<WebFileInventory> ReadFileInventoryAsync(WebFacts web, AcquisitionJournal journal, CancellationToken token) =>
            Task.FromResult(new WebFileInventory(web.SiteUrl, web.WebUrl, [], []));

        public Task<WebFacts> ReadWebFactsAsync(WebScope web, CancellationToken token) => ReadIdentityAsync(web, token);
        public Task<FilePageEvidence> ReadFileEnrichmentAsync(WebFacts web, DiscoveryEvidence candidate, bool includeText, CancellationToken token) => throw new NotSupportedException();
        public Task<WebListItemQueries> ReadListItemQueriesAsync(WebFacts web, CancellationToken token) => Task.FromResult(new WebListItemQueries(web.SiteUrl, web.WebUrl, [], SourceReadState.Complete));
        public Task<ListItemBatch> ReadListItemBatchAsync(WebFacts web, ListItemQueryScope query, string? pagingToken, bool includeText, CancellationToken token) => throw new NotSupportedException();
        public Task<ClassicComponentSource> ReadClassicComponentsAsync(WebFacts web, CancellationToken token) => throw new NotSupportedException();
        public Task CollectAuditAsync(ClassicCollectionScope scope, AcquisitionJournal journal, CancellationToken token) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EmptyQuickCollectionModule : ICollectionModule
    {
        public string ModuleKey => ClassicPageModule.Key;
        public string InputVersion => ClassicPageModule.InputVersion;

        public async IAsyncEnumerable<CollectionRecord> CollectAsync(
            CollectionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return new CollectionRecord(
                new CollectedObservation(
                    Guid.NewGuid(),
                    "CollectionScope:assessment",
                    null,
                    AcquisitionStatus.Complete,
                    VersionedJson.From(new { kind = "CollectionScope" }),
                    Encoding.UTF8.GetBytes("{}"),
                    null),
                VersionedJson.From(new { stage = "done" }));
        }
    }

    private sealed class HungCollectionModule(
        TaskCompletionSource entered,
        TaskCompletionSource release) : ICollectionModule
    {
        public string ModuleKey => ClassicPageModule.Key;
        public string InputVersion => ClassicPageModule.InputVersion;

        public async IAsyncEnumerable<CollectionRecord> CollectAsync(
            CollectionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            // Intentionally ignore cancellationToken to simulate an unresponsive collector hitting SettlementTimeout.
            await release.Task;
            yield break;
        }
    }

    private sealed class ThrowingFinalizerModule : IAnalysisModule, IAnalysisFinalizer
    {
        public string ModuleKey => ClassicPageModule.Key;
        public string RuleVersion => "fail-finalizer-test";

        public Task<AnalysisResult> AnalyzeAsync(SourceRecord source, VersionedJson parameters, CancellationToken cancellationToken) =>
            Task.FromResult(new AnalysisResult(source.ObservationId, AnalysisOutcome.Analyzed, "ok", VersionedJson.Empty));

        public async Task FinalizeAsync(
            ISnapshotReader snapshot,
            IAnalysisResultReader results,
            IAnalysisReportWriter reports,
            VersionedJson parameters,
            CancellationToken cancellationToken)
        {
            // Trigger EphemeralPrefixMembershipIndex creation before throwing so deterministic disposal is exercised.
            _ = await results.TryReadByIdentityAsync("CollectionScope:assessment", cancellationToken);
            throw new InvalidOperationException("Simulated finalizer failure");
        }
    }

    private sealed class StubDeferredCatalogReader(string[] sites, DateTime now, Action? onFirstWebIdentityRead = null) : IClassicContentReader
    {
        public Task<ClassicCollectionScope> ReadSiteSelectionAsync(ClassicCollectionOptions options, CancellationToken token) =>
            Task.FromResult(new ClassicCollectionScope(
                sites,
                [],
                true,
                options with { SkipUsageInformation = true },
                now.AddDays(-14),
                now,
                []));

        public Task<SiteCollectionScope> ReadWebScopesAsync(string siteUrl, CancellationToken token) =>
            Task.FromResult(new SiteCollectionScope(
                siteUrl,
                [new WebScope(siteUrl, "/", "STS#0"), new WebScope(siteUrl, "/sub", "STS#0")],
                SourceReadState.Complete));

        public Task<WebFacts> ReadIdentityAsync(WebScope web, CancellationToken token)
        {
            onFirstWebIdentityRead?.Invoke();
            return Task.FromResult(new WebFacts(
                web.SiteCollectionUrl,
                web.WebUrl,
                web.WebTemplate,
                Guid.NewGuid(),
                Guid.NewGuid(),
                now,
                [],
                [],
                "SitePages/Home.aspx",
                SourceReadState.Complete,
                true,
                SourceReadState.Complete,
                null,
                1033,
                null,
                SourceReadState.NotAttempted,
                SourceReadState.Complete));
        }

        public Task<WebFileInventory> ReadFileInventoryAsync(WebFacts web, AcquisitionJournal journal, CancellationToken token) =>
            Task.FromResult(new WebFileInventory(web.SiteUrl, web.WebUrl, [], []));

        public Task<WebFacts> ReadWebFactsAsync(WebScope web, CancellationToken token) =>
            ReadIdentityAsync(web, token);

        public Task<FilePageEvidence> ReadFileEnrichmentAsync(WebFacts web, DiscoveryEvidence candidate, bool includeText, CancellationToken token) =>
            throw new NotSupportedException();

        public Task<WebListItemQueries> ReadListItemQueriesAsync(WebFacts web, CancellationToken token) =>
            Task.FromResult(new WebListItemQueries(web.SiteUrl, web.WebUrl, [], SourceReadState.Complete));

        public Task<ListItemBatch> ReadListItemBatchAsync(WebFacts web, ListItemQueryScope query, string? pagingToken, bool includeText, CancellationToken token) =>
            throw new NotSupportedException();

        public Task<ClassicComponentSource> ReadClassicComponentsAsync(WebFacts web, CancellationToken token) =>
            throw new NotSupportedException();

        public Task CollectAuditAsync(ClassicCollectionScope scope, AcquisitionJournal journal, CancellationToken token) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class CountAllSqlCommandsInterceptor : DbCommandInterceptor
    {
        private int count;
        internal int CommandCount => Volatile.Read(ref count);

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Interlocked.Increment(ref count);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Interlocked.Increment(ref count);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref count);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task ScanManager_keeps_in_memory_status_in_sync_with_persisted_Terminated_when_Classic_postscan_fails()
    {
        IDataProtectionProvider provider = new EphemeralDataProtectionProvider();
        StorageManager storage = new(provider);
        ScanManager scanManager = ScanManager.CreateForTesting(storage);

        Guid failedPostScanId = Guid.NewGuid();
        Guid directFenceId = Guid.NewGuid();
        Guid healthyId = Guid.NewGuid();
        Guid vanishedId = Guid.NewGuid();
        string[] folders =
        [
            StorageManager.GetScanDataFolder(failedPostScanId),
            StorageManager.GetScanDataFolder(directFenceId),
            StorageManager.GetScanDataFolder(healthyId),
        ];

        string siteUrl = "https://contoso.sharepoint.com/sites/lists-only";
        StartRequest start = new()
        {
            Mode = Mode.Classic.ToString(),
            Threads = 1,
            Environment = "Production",
            AuthMode = "Application",
            ApplicationId = "22222222-2222-2222-2222-222222222222",
            TenantId = "11111111-1111-1111-1111-111111111111",
            Tenant = "contoso.sharepoint.com",
            SitesList = siteUrl,
        };
        ClassicOptions classicListsOnly = new()
        {
            Mode = Mode.Classic.ToString(),
            Lists = true,
            Pages = false,
            InfoPath = false,
            Workflow = false,
            Extensibility = false,
        };

        try
        {
            // 1. Classic Lists-only scan whose PostScanningAsync() fails during summary rebuild:
            //    BOTH SQLite AND ScanManager.GetScanStatusAsync() MUST show Terminated (never green Finished!).
            await storage.LaunchNewScanAsync(failedPostScanId, start, [siteUrl]);
            using (ScanContext db = StorageManager.OpenExistingScanContext(failedPostScanId))
            {
                (await db.Scans.SingleAsync(s => s.ScanId == failedPostScanId)).Status = ScanStatus.Running;
                (await db.SiteCollections.SingleAsync(s => s.ScanId == failedPostScanId)).Status = SiteWebStatus.Finished;
                await db.SaveChangesAsync();
            }

            PnP.Scanning.Core.Services.Scan failedLive = new(failedPostScanId, null, classicListsOnly, null, new CancellationTokenSource())
            {
                Status = ScanStatus.Running,
                SiteCollectionsToScan = 1,
                FirstSiteCollection = siteUrl,
            };
            failedLive.SiteCollectionWasScanned();
            scanManager.RegisterScanForTesting(failedLive);

            // Inject a targeted failure on ClassicWebSummaries reads during PostScanningAsync for failedPostScanId only.
            StorageManager.ScanOptionsInterceptorForTesting = (targetId, builder) =>
            {
                if (targetId == failedPostScanId)
                    builder.AddInterceptors(new FailClassicWebSummariesSelectInterceptor());
            };
            try
            {
                ScanStatus completed = await scanManager.CompleteDoneScanAsync(failedPostScanId);
                Assert.Equal(ScanStatus.Terminated, completed);
            }
            finally
            {
                StorageManager.ScanOptionsInterceptorForTesting = null;
            }

            Assert.Equal(ScanStatus.Terminated, failedLive.Status);
            StatusReply statusReply = await scanManager.GetScanStatusAsync();
            ScanStatusReply liveEntry = Assert.Single(statusReply.Status, s => s.Id == failedPostScanId.ToString());
            Assert.Equal(ScanStatus.Terminated.ToString(), liveEntry.Status);
            using (ScanContext verifyFailed = StorageManager.OpenExistingScanContext(failedPostScanId, readOnly: true))
            {
                PnP.Scanning.Core.Storage.Scan row = await verifyFailed.Scans.SingleAsync(s => s.ScanId == failedPostScanId);
                Assert.Equal(ScanStatus.Terminated, row.Status);
                Assert.Equal(SiteWebStatus.Failed, row.PostScanStatus);
            }

            // 2. Direct UpdateScanStatusAsync(Finished) when PostScanStatus is already Running or Failed MUST
            //    update live Scan.Status to the persisted Terminated status (never Finished).
            await storage.LaunchNewScanAsync(directFenceId, start, [siteUrl]);
            using (ScanContext db = StorageManager.OpenExistingScanContext(directFenceId))
            {
                PnP.Scanning.Core.Storage.Scan row = await db.Scans.SingleAsync(s => s.ScanId == directFenceId);
                row.Status = ScanStatus.Running;
                row.PostScanStatus = SiteWebStatus.Running;
                (await db.SiteCollections.SingleAsync(s => s.ScanId == directFenceId)).Status = SiteWebStatus.Finished;
                await db.SaveChangesAsync();
            }

            PnP.Scanning.Core.Services.Scan directLive = new(directFenceId, null, classicListsOnly, null, new CancellationTokenSource())
            {
                Status = ScanStatus.Running,
                SiteCollectionsToScan = 1,
                FirstSiteCollection = siteUrl,
            };
            scanManager.RegisterScanForTesting(directLive);
            Assert.Equal(ScanStatus.Terminated, await scanManager.UpdateScanStatusAsync(directFenceId, ScanStatus.Finished));
            Assert.Equal(ScanStatus.Terminated, directLive.Status);

            // 3. When SQLite write throws (vanished DB), UpdateScanStatusAsync MUST NOT flip in-memory Status to Finished.
            PnP.Scanning.Core.Services.Scan vanishedLive = new(vanishedId, null, classicListsOnly, null, new CancellationTokenSource())
            {
                Status = ScanStatus.Running,
                SiteCollectionsToScan = 1,
                FirstSiteCollection = siteUrl,
            };
            scanManager.RegisterScanForTesting(vanishedLive);
            await Assert.ThrowsAsync<AssessmentStorageUnavailableException>(() =>
                scanManager.UpdateScanStatusAsync(vanishedId, ScanStatus.Finished));
            Assert.Equal(ScanStatus.Running, vanishedLive.Status);

            // 4. Pausing live scan MUST NOT regress back to Running via UpdateScanStatusAsync(Running).
            vanishedLive.Status = ScanStatus.Pausing;
            Assert.Equal(ScanStatus.Pausing, await scanManager.UpdateScanStatusAsync(vanishedId, ScanStatus.Running));
            Assert.Equal(ScanStatus.Pausing, vanishedLive.Status);

            // 5. Healthy Classic Lists-only scan completes Finished in BOTH SQLite and live StatusReply.
            await storage.LaunchNewScanAsync(healthyId, start, [siteUrl]);
            using (ScanContext db = StorageManager.OpenExistingScanContext(healthyId))
            {
                (await db.Scans.SingleAsync(s => s.ScanId == healthyId)).Status = ScanStatus.Running;
                (await db.SiteCollections.SingleAsync(s => s.ScanId == healthyId)).Status = SiteWebStatus.Finished;
                db.ClassicWebSummaries.Add(new ClassicWebSummary
                {
                    ScanId = healthyId,
                    SiteUrl = siteUrl,
                    WebUrl = "/",
                    Template = "STS#0",
                    ClassicLists = 2,
                });
                await db.SaveChangesAsync();
            }

            PnP.Scanning.Core.Services.Scan healthyLive = new(healthyId, null, classicListsOnly, null, new CancellationTokenSource())
            {
                Status = ScanStatus.Running,
                SiteCollectionsToScan = 1,
                FirstSiteCollection = siteUrl,
            };
            healthyLive.SiteCollectionWasScanned();
            scanManager.RegisterScanForTesting(healthyLive);
            Assert.Equal(ScanStatus.Finished, await scanManager.CompleteDoneScanAsync(healthyId));
            Assert.Equal(ScanStatus.Finished, healthyLive.Status);
            StatusReply healthyReply = await scanManager.GetScanStatusAsync();
            Assert.Equal(ScanStatus.Finished.ToString(), Assert.Single(healthyReply.Status, s => s.Id == healthyId.ToString()).Status);
            using (ScanContext verifyHealthy = StorageManager.OpenExistingScanContext(healthyId, readOnly: true))
            {
                PnP.Scanning.Core.Storage.Scan row = await verifyHealthy.Scans.SingleAsync(s => s.ScanId == healthyId);
                Assert.Equal(ScanStatus.Finished, row.Status);
                Assert.Equal(SiteWebStatus.Finished, row.PostScanStatus);
            }

            // 6. Stale Running transition MUST NOT overwrite persisted Paused/Terminated/Finished in SQLite or re-mark active,
            //    and evicted / stale-token workers MUST be rejected before StartSiteCollectionScanAsync can flip a site Running!
            Guid pausedWorkerId = Guid.NewGuid();
            string pausedWorkerFolder = StorageManager.GetScanDataFolder(pausedWorkerId);
            string pausedWorkerDbPath = Path.Join(pausedWorkerFolder, StorageManager.DbName);
            try
            {
                await storage.LaunchNewScanAsync(pausedWorkerId, start, [siteUrl]);
                CancellationTokenSource oldCts = new();
                PnP.Scanning.Core.Services.Scan pausedLive = new(pausedWorkerId, null, classicListsOnly, null, oldCts)
                {
                    Status = ScanStatus.Queued,
                    SiteCollectionsToScan = 1,
                    FirstSiteCollection = siteUrl,
                };
                scanManager.RegisterScanForTesting(pausedLive);
                await scanManager.SetPausingStatusAsync(pausedWorkerId, all: false, ScanStatus.Pausing);
                await scanManager.SetPausingStatusAsync(pausedWorkerId, all: false, ScanStatus.Paused);
                Assert.True(oldCts.IsCancellationRequested);
                Assert.False(SqliteDatabaseCoordinator.IsLegacyDatabaseActive(pausedWorkerDbPath));

                // Direct stale SetScanStatusAsync(Running) against Paused DB returns Paused, leaves DB Paused, and keeps DB inactive.
                Assert.Equal(ScanStatus.Paused, await storage.SetScanStatusAsync(pausedWorkerId, ScanStatus.Running));
                Assert.False(SqliteDatabaseCoordinator.IsLegacyDatabaseActive(pausedWorkerDbPath));
                // Evicted scan returns Terminated (never Running) from UpdateScanStatusAsync.
                Assert.Equal(ScanStatus.Terminated, await scanManager.UpdateScanStatusAsync(pausedWorkerId, ScanStatus.Running, oldCts.Token));
                // StartSiteCollectionScanAsync rejects starting a site while Scan.Status == Paused (leaving site Queued, restartable!).
                Assert.False(await storage.StartSiteCollectionScanAsync(pausedWorkerId, siteUrl));
                using (ScanContext verifyPaused = StorageManager.OpenExistingScanContext(pausedWorkerId, readOnly: true))
                {
                    Assert.Equal(ScanStatus.Paused, (await verifyPaused.Scans.SingleAsync(s => s.ScanId == pausedWorkerId)).Status);
                    Assert.Equal(SiteWebStatus.Queued, (await verifyPaused.SiteCollections.SingleAsync(s => s.ScanId == pausedWorkerId)).Status);
                }

                // Simulate immediate restart registering a replacement Scan instance: stale worker holding oldCts.Token
                // MUST NOT transition or increment counters on the replacement Scan!
                CancellationTokenSource replacementCts = new();
                PnP.Scanning.Core.Services.Scan replacementLive = new(pausedWorkerId, null, classicListsOnly, null, replacementCts)
                {
                    Status = ScanStatus.Queued,
                    SiteCollectionsToScan = 1,
                    FirstSiteCollection = siteUrl,
                };
                scanManager.RegisterScanForTesting(replacementLive);
                Assert.Equal(ScanStatus.Terminated, await scanManager.UpdateScanStatusAsync(pausedWorkerId, ScanStatus.Running, oldCts.Token));
                scanManager.SiteCollectionScanned(pausedWorkerId, oldCts.Token);
                Assert.Equal(ScanStatus.Queued, replacementLive.Status);
                Assert.Equal(0, replacementLive.SiteCollectionsScanned);
            }
            finally
            {
                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(pausedWorkerDbPath);
                if (Directory.Exists(pausedWorkerFolder)) Directory.Delete(pausedWorkerFolder, recursive: true);
            }

            // 7. Pause racing during CompleteDoneScanAsync's PostScanningAsync:
            //    - WaitForPendingWebScansAsync observes PostScanRunning == true (returns false on maxChecks: 0 while blocked),
            //    - CompleteDoneScanAsync detects Pausing/eviction inside LifecycleGate and does NOT overwrite Paused with Finished
            //      or mutate a replacement restarted Scan instance!
            Guid racePauseId = Guid.NewGuid();
            string racePauseFolder = StorageManager.GetScanDataFolder(racePauseId);
            string racePauseDbPath = Path.Join(racePauseFolder, StorageManager.DbName);
            try
            {
                await storage.LaunchNewScanAsync(racePauseId, start, [siteUrl]);
                using (ScanContext db = StorageManager.OpenExistingScanContext(racePauseId))
                {
                    (await db.Scans.SingleAsync(s => s.ScanId == racePauseId)).Status = ScanStatus.Running;
                    (await db.SiteCollections.SingleAsync(s => s.ScanId == racePauseId)).Status = SiteWebStatus.Finished;
                    await db.SaveChangesAsync();
                }

                PnP.Scanning.Core.Services.Scan raceLive = new(racePauseId, null, classicListsOnly, null, new CancellationTokenSource())
                {
                    Status = ScanStatus.Running,
                    SiteCollectionsToScan = 1,
                    FirstSiteCollection = siteUrl,
                };
                raceLive.SiteCollectionWasScanned();
                scanManager.RegisterScanForTesting(raceLive);

                TaskCompletionSource enteredPostScan = new(TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource releasePostScan = new(TaskCreationOptions.RunContinuationsAsynchronously);
                StorageManager.ScanOptionsInterceptorForTesting = (targetId, builder) =>
                {
                    if (targetId == racePauseId)
                        builder.AddInterceptors(new BlockClassicWebSummariesSelectInterceptor(enteredPostScan, releasePostScan));
                };
                Task<ScanStatus> completeTask;
                try
                {
                    completeTask = scanManager.CompleteDoneScanAsync(racePauseId);
                    await enteredPostScan.Task.WaitAsync(TimeSpan.FromSeconds(10));

                    // Pause sets Pausing and WaitForPendingWebScansAsync sees PostScanRunning == true!
                    await scanManager.SetPausingStatusAsync(racePauseId, all: false, ScanStatus.Pausing);
                    Assert.False(await scanManager.WaitForPendingWebScansAsync(racePauseId, all: false, maxChecks: 0, delay: 0));

                    // Release post-scan: CompleteDoneScanAsync MUST honor Pausing (never overwrite with Finished)!
                    releasePostScan.TrySetResult();
                    Assert.Equal(ScanStatus.Pausing, await completeTask.WaitAsync(TimeSpan.FromSeconds(10)));
                }
                finally
                {
                    releasePostScan.TrySetResult();
                    StorageManager.ScanOptionsInterceptorForTesting = null;
                }

                Assert.False(raceLive.PostScanRunning);
                Assert.True(await scanManager.WaitForPendingWebScansAsync(racePauseId, all: false, maxChecks: 0, delay: 0));
                await scanManager.SetPausingStatusAsync(racePauseId, all: false, ScanStatus.Paused);
                using (ScanContext verifyRacePaused = StorageManager.OpenExistingScanContext(racePauseId, readOnly: true))
                    Assert.Equal(ScanStatus.Paused, (await verifyRacePaused.Scans.SingleAsync(s => s.ScanId == racePauseId)).Status);

                // Verify StoreWebsToScanAsync and EndSiteCollectionScanWithErrorAsync refuse stale worker writes on Paused DB!
                Assert.False(await storage.StoreWebsToScanAsync(
                    racePauseId, siteUrl, [new EnumeratedWeb { WebUrl = "/", WebTemplate = "STS#0" }], isRestart: false));
                Assert.False(await storage.EndSiteCollectionScanWithErrorAsync(
                    racePauseId, siteUrl, new InvalidOperationException("stale worker error")));
            }
            finally
            {
                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(racePauseDbPath);
                if (Directory.Exists(racePauseFolder)) Directory.Delete(racePauseFolder, recursive: true);
            }

            // 8. Concurrent Pause during FAILING Classic post-scan MUST still settle Terminated (never exportable Paused),
            //    failed SetPausingStatusAsync(Pausing) MUST roll back PausePending without leaving Status == Pausing,
            //    active site workers MUST block WaitForPendingWebScansAsync, and shutdown MUST NOT overwrite Finished!
            Guid failedPauseRaceId = Guid.NewGuid();
            string failedPauseRaceFolder = StorageManager.GetScanDataFolder(failedPauseRaceId);
            string failedPauseRaceDbPath = Path.Join(failedPauseRaceFolder, StorageManager.DbName);
            try
            {
                await storage.LaunchNewScanAsync(failedPauseRaceId, start, [siteUrl]);
                using (ScanContext db = StorageManager.OpenExistingScanContext(failedPauseRaceId))
                {
                    (await db.Scans.SingleAsync(s => s.ScanId == failedPauseRaceId)).Status = ScanStatus.Running;
                    (await db.SiteCollections.SingleAsync(s => s.ScanId == failedPauseRaceId)).Status = SiteWebStatus.Finished;
                    await db.SaveChangesAsync();
                }

                CancellationTokenSource workerCts = new();
                PnP.Scanning.Core.Services.Scan failedPauseLive = new(failedPauseRaceId, null, classicListsOnly, null, workerCts)
                {
                    Status = ScanStatus.Running,
                    SiteCollectionsToScan = 1,
                    FirstSiteCollection = siteUrl,
                };
                failedPauseLive.SiteCollectionWasScanned();
                scanManager.RegisterScanForTesting(failedPauseLive);

                // Active site worker blocks WaitForPendingWebScansAsync until drained.
                PnP.Scanning.Core.Services.Scan admitted = await scanManager.TryEnterSiteWorkerAsync(failedPauseRaceId, workerCts.Token);
                Assert.NotNull(admitted);
                Assert.False(await scanManager.WaitForPendingWebScansAsync(failedPauseRaceId, all: false, maxChecks: 0, delay: 0));
                admitted.ExitSiteWorker();
                Assert.True(await scanManager.WaitForPendingWebScansAsync(failedPauseRaceId, all: false, maxChecks: 0, delay: 0));

                TaskCompletionSource enteredFailingPostScan = new(TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource releaseFailingPostScan = new(TaskCreationOptions.RunContinuationsAsynchronously);
                StorageManager.ScanOptionsInterceptorForTesting = (targetId, builder) =>
                {
                    if (targetId == failedPauseRaceId)
                        builder.AddInterceptors(new BlockThenFailClassicWebSummariesSelectInterceptor(
                            enteredFailingPostScan, releaseFailingPostScan));
                };
                Task<ScanStatus> failingCompleteTask;
                try
                {
                    failingCompleteTask = scanManager.CompleteDoneScanAsync(failedPauseRaceId);
                    await enteredFailingPostScan.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await scanManager.SetPausingStatusAsync(failedPauseRaceId, all: false, ScanStatus.Pausing);
                    releaseFailingPostScan.TrySetResult();
                    Assert.Equal(ScanStatus.Terminated, await failingCompleteTask.WaitAsync(TimeSpan.FromSeconds(10)));
                }
                finally
                {
                    releaseFailingPostScan.TrySetResult();
                    StorageManager.ScanOptionsInterceptorForTesting = null;
                }

                // Subsequent Pause settlement MUST NOT overwrite Terminated with exportable Paused!
                await scanManager.SetPausingStatusAsync(failedPauseRaceId, all: false, ScanStatus.Paused);
                using (ScanContext verifyTerm = StorageManager.OpenExistingScanContext(failedPauseRaceId, readOnly: true))
                    Assert.Equal(ScanStatus.Terminated, (await verifyTerm.Scans.SingleAsync(s => s.ScanId == failedPauseRaceId)).Status);

                // Even if a DB somehow had Paused + PostScanStatus == Failed, ReportManager MUST refuse export!
                using (ScanContext forcePausedFailed = StorageManager.OpenExistingScanContext(failedPauseRaceId))
                {
                    (await forcePausedFailed.Scans.SingleAsync(s => s.ScanId == failedPauseRaceId)).Status = ScanStatus.Paused;
                    await forcePausedFailed.SaveChangesAsync();
                }

                ReportManager reportMgr = new();
                string failedExportDir = Path.Combine(failedPauseRaceFolder, "export-blocked");
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    reportMgr.ExportReportDataAsync(failedPauseRaceId, failedExportDir, ","));

                // Non-Classic export compatibility: Paused + PostScanStatus == Failed (e.g. failed offline restart) is blocked,
                // whereas an already-Finished non-Classic assessment with PostScanStatus == Failed remains exportable.
                using (ScanContext nonClassicExportSeed = StorageManager.OpenExistingScanContext(failedPauseRaceId))
                {
                    var row = await nonClassicExportSeed.Scans.SingleAsync(s => s.ScanId == failedPauseRaceId);
                    row.CLIMode = Mode.Alerts.ToString();
                    row.Status = ScanStatus.Paused;
                    row.PostScanStatus = SiteWebStatus.Failed;
                    nonClassicExportSeed.Properties.RemoveRange(nonClassicExportSeed.Properties.Where(
                        p => p.ScanId == failedPauseRaceId && p.Name == StorageManager.ClassicPostScanInProgressProperty));
                    await nonClassicExportSeed.SaveChangesAsync();
                }

                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    reportMgr.ExportReportDataAsync(failedPauseRaceId, failedExportDir, ","));

                using (ScanContext nonClassicFinishedSeed = StorageManager.OpenExistingScanContext(failedPauseRaceId))
                {
                    (await nonClassicFinishedSeed.Scans.SingleAsync(s => s.ScanId == failedPauseRaceId)).Status = ScanStatus.Finished;
                    await nonClassicFinishedSeed.SaveChangesAsync();
                }

                string nonClassicExportDir = Path.Combine(failedPauseRaceFolder, "export-nonclassic-ok");
                await reportMgr.ExportReportDataAsync(failedPauseRaceId, nonClassicExportDir, ",");
                Assert.True(File.Exists(Path.Join(nonClassicExportDir, "scans.csv")));

                // Failed SetPausingStatusAsync(Pausing) on a vanished DB MUST NOT leave Status == Pausing AND MUST NOT
                // discard workers awaiting TryEnterSiteWorkerAsync!
                Guid vanishedPauseId = Guid.NewGuid();
                CancellationTokenSource vanishedCts = new();
                PnP.Scanning.Core.Services.Scan vanishedPauseLive = new(vanishedPauseId, null, classicListsOnly, null, vanishedCts)
                {
                    Status = ScanStatus.Running,
                    SiteCollectionsToScan = 1,
                    FirstSiteCollection = siteUrl,
                };
                scanManager.RegisterScanForTesting(vanishedPauseLive);
                await Assert.ThrowsAsync<AssessmentStorageUnavailableException>(() =>
                    scanManager.SetPausingStatusAsync(vanishedPauseId, all: false, ScanStatus.Pausing));
                Assert.Equal(ScanStatus.Running, vanishedPauseLive.Status);
                Assert.False(scanManager.IsPausing(vanishedPauseId));
                PnP.Scanning.Core.Services.Scan resumedWorker = await scanManager.TryEnterSiteWorkerAsync(vanishedPauseId, vanishedCts.Token);
                Assert.NotNull(resumedWorker);
                resumedWorker.ExitSiteWorker();

                // Pre-start site failure (site still Queued on an active scan) MUST settle Failed instead of stranding!
                Guid preStartFailId = Guid.NewGuid();
                string preStartFailFolder = StorageManager.GetScanDataFolder(preStartFailId);
                try
                {
                    await storage.LaunchNewScanAsync(preStartFailId, start, [siteUrl]);
                    Assert.True(await storage.EndSiteCollectionScanWithErrorAsync(
                        preStartFailId, siteUrl, new InvalidOperationException("Pre-start transient failure")));
                    using ScanContext verifyPreStart = StorageManager.OpenExistingScanContext(preStartFailId, readOnly: true);
                    Assert.Equal(SiteWebStatus.Failed, (await verifyPreStart.SiteCollections.SingleAsync(s => s.ScanId == preStartFailId)).Status);
                }
                finally
                {
                    SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(Path.Join(preStartFailFolder, StorageManager.DbName));
                    if (Directory.Exists(preStartFailFolder)) Directory.Delete(preStartFailFolder, recursive: true);
                }

                // pause --all pinned snapshot MUST NOT consolidate or pause a brand-new scan started mid-pause!
                Guid pauseAllTargetId = Guid.NewGuid();
                Guid startedMidPauseId = Guid.NewGuid();
                string pauseAllTargetFolder = StorageManager.GetScanDataFolder(pauseAllTargetId);
                string startedMidPauseFolder = StorageManager.GetScanDataFolder(startedMidPauseId);
                try
                {
                    await storage.LaunchNewScanAsync(pauseAllTargetId, start, [siteUrl]);
                    await storage.LaunchNewScanAsync(startedMidPauseId, start, [siteUrl]);
                    ScanManager isolatedMgr = ScanManager.CreateForTesting(storage);
                    PnP.Scanning.Core.Services.Scan targetScan = new(pauseAllTargetId, null, classicListsOnly, null, new CancellationTokenSource())
                    {
                        Status = ScanStatus.Running,
                        SiteCollectionsToScan = 1,
                        FirstSiteCollection = siteUrl,
                    };
                    isolatedMgr.RegisterScanForTesting(targetScan);
                    var pinnedTargets = await isolatedMgr.SetPausingStatusAsync(Guid.Empty, all: true, ScanStatus.Pausing);
                    Assert.Single(pinnedTargets);

                    // New assessment starts AFTER pause --all marked existing scans Pausing:
                    PnP.Scanning.Core.Services.Scan midPauseScan = new(startedMidPauseId, null, classicListsOnly, null, new CancellationTokenSource())
                    {
                        Status = ScanStatus.Running,
                        SiteCollectionsToScan = 1,
                        FirstSiteCollection = siteUrl,
                    };
                    isolatedMgr.RegisterScanForTesting(midPauseScan);
                    Assert.True(await isolatedMgr.WaitForPendingWebScansAsync(Guid.Empty, all: true, maxChecks: 0, delay: 0, targets: pinnedTargets));
                    await isolatedMgr.PrepareDatabaseForPauseAsync(Guid.Empty, all: true, targets: pinnedTargets);
                    await isolatedMgr.SetPausingStatusAsync(Guid.Empty, all: true, ScanStatus.Paused, targets: pinnedTargets);

                    // Target scan is Paused & evicted; newly started scan remained untouched and Running!
                    Assert.Equal(ScanStatus.Paused, targetScan.Status);
                    Assert.Equal(ScanStatus.Running, midPauseScan.Status);
                    using ScanContext verifyMid = StorageManager.OpenExistingScanContext(startedMidPauseId, readOnly: true);
                    Assert.Equal(ScanStatus.Queued, (await verifyMid.Scans.SingleAsync(s => s.ScanId == startedMidPauseId)).Status);

                    // Interrupted pause --all (startedMidPauseId succeeds into Pausing, missingScanId throws):
                    // retry MUST idempotently recover startedMidPauseId (while a concurrent pause cannot double-settle)!
                    Guid missingAllId = Guid.NewGuid();
                    PnP.Scanning.Core.Services.Scan missingAllScan = new(missingAllId, null, classicListsOnly, null, new CancellationTokenSource())
                    {
                        Status = ScanStatus.Running,
                        SiteCollectionsToScan = 1,
                        FirstSiteCollection = siteUrl,
                    };
                    isolatedMgr.RegisterScanForTesting(missingAllScan);
                    await Assert.ThrowsAsync<AssessmentStorageUnavailableException>(() =>
                        isolatedMgr.SetPausingStatusAsync(Guid.Empty, all: true, ScanStatus.Pausing));
                    // Retry individual pause on startedMidPauseId recovers it cleanly!
                    var recoveredTargets = await isolatedMgr.SetPausingStatusAsync(startedMidPauseId, all: false, ScanStatus.Pausing);
                    Assert.Single(recoveredTargets);
                    // Concurrent second pause attempt on the same scan is skipped while PauseOperationActive is held,
                    // reporting AlreadyPausingCount == 1 so Scanner.Pause warns instead of emitting "Pausing done"!
                    Assert.True(isolatedMgr.HasActivePauseOperation(startedMidPauseId, all: false));
                    var dupOutcome = await isolatedMgr.SetPausingStatusWithOutcomeAsync(startedMidPauseId, all: false, ScanStatus.Pausing);
                    Assert.Empty(dupOutcome.Targets);
                    Assert.Equal(1, dupOutcome.AlreadyPausingCount);
                    await isolatedMgr.SetPausingStatusAsync(startedMidPauseId, all: false, ScanStatus.Paused, targets: recoveredTargets);
                    isolatedMgr.ReleasePauseOwnership(recoveredTargets);
                    Assert.False(isolatedMgr.HasActivePauseOperation(startedMidPauseId, all: false));
                    Assert.Equal(ScanStatus.Paused, midPauseScan.Status);

                    // Failed termination persistence records PendingTermination; even if Pause arrives once DB recovers,
                    // PendingTermination takes precedence and reports TerminatedCount == 1 (never Paused)!
                    Guid pendingTermId = Guid.NewGuid();
                    string pendingTermFolder = StorageManager.GetScanDataFolder(pendingTermId);
                    try
                    {
                        CancellationTokenSource termCts = new();
                        PnP.Scanning.Core.Services.Scan pendingTermScan = new(pendingTermId, null, classicListsOnly, null, termCts)
                        {
                            Status = ScanStatus.Running,
                            SiteCollectionsToScan = 1,
                            FirstSiteCollection = siteUrl,
                        };
                        isolatedMgr.RegisterScanForTesting(pendingTermScan);
                        // DB does not exist yet -> persistence fails, PendingTermination stays true, admission is rejected.
                        await isolatedMgr.TryTerminateOnSettlementFailureAsync(pendingTermId, termCts.Token);
                        Assert.True(pendingTermScan.PendingTermination);
                        Assert.Equal(ScanStatus.Running, pendingTermScan.Status);
                        Assert.Null(await isolatedMgr.TryEnterSiteWorkerAsync(pendingTermId, termCts.Token));

                        // Once storage recovers, Pause arriving before the monitor resolves PendingTermination as Terminated!
                        await storage.LaunchNewScanAsync(pendingTermId, start, [siteUrl]);
                        var termOutcome = await isolatedMgr.SetPausingStatusWithOutcomeAsync(pendingTermId, all: false, ScanStatus.Pausing);
                        Assert.Empty(termOutcome.Targets);
                        Assert.Equal(1, termOutcome.TerminatedCount);
                        Assert.False(pendingTermScan.PendingTermination);
                        Assert.Equal(ScanStatus.Terminated, pendingTermScan.Status);
                        using ScanContext verifyRetriedTerm = StorageManager.OpenExistingScanContext(pendingTermId, readOnly: true);
                        Assert.Equal(ScanStatus.Terminated, (await verifyRetriedTerm.Scans.SingleAsync(s => s.ScanId == pendingTermId)).Status);

                        // pause --all MUST ignore previously-Terminated retained scans (TerminatedCount == 0) AND
                        // Scanner.Pause MUST release newly claimed PauseOperationActive ownership if an admission warning write throws!
                        Guid mixedActiveId = Guid.NewGuid();
                        Guid mixedBusyId = Guid.NewGuid();
                        string mixedActiveFolder = StorageManager.GetScanDataFolder(mixedActiveId);
                        string emptyPipeFolder = Path.Combine(pendingTermFolder, "empty-pipe");
                        try
                        {
                            ScanManager mixedMgr = ScanManager.CreateForTesting(storage);
                            mixedMgr.RegisterScanForTesting(pendingTermScan);
                            await storage.LaunchNewScanAsync(mixedActiveId, start, [siteUrl]);
                            PnP.Scanning.Core.Services.Scan mixedActiveScan = new(mixedActiveId, null, classicListsOnly, null, new CancellationTokenSource())
                            {
                                Status = ScanStatus.Running,
                                SiteCollectionsToScan = 1,
                                FirstSiteCollection = siteUrl,
                            };
                            mixedMgr.RegisterScanForTesting(mixedActiveScan);

                            // First verify pause --all alongside retained Terminated pendingTermScan does NOT report TerminatedCount > 0.
                            var cleanAllOutcome = await mixedMgr.SetPausingStatusWithOutcomeAsync(Guid.Empty, all: true, ScanStatus.Pausing);
                            Assert.Single(cleanAllOutcome.Targets);
                            Assert.Equal(mixedActiveId, cleanAllOutcome.Targets[0].Id);
                            Assert.Equal(0, cleanAllOutcome.TerminatedCount);
                            Assert.Equal(0, cleanAllOutcome.AlreadyPausingCount);
                            Assert.Equal(0, cleanAllOutcome.AlreadySettledCount);
                            mixedMgr.ReleasePauseOwnership(cleanAllOutcome.Targets);

                            // Now add a concurrently pausing scan and invoke Scanner.Pause with a stream that throws on the admission warning!
                            PnP.Scanning.Core.Services.Scan mixedBusyScan = new(mixedBusyId, null, classicListsOnly, null, new CancellationTokenSource())
                            {
                                Status = ScanStatus.Pausing,
                                PauseOperationActive = true,
                                SiteCollectionsToScan = 1,
                                FirstSiteCollection = siteUrl,
                            };
                            mixedMgr.RegisterScanForTesting(mixedBusyScan);

                            ServiceCollection sc = new();
                            sc.AddSingleton(mixedMgr);
                            using ServiceProvider sp = sc.BuildServiceProvider();
                            PipelineCoordinator emptyCoordinator = new(
                                new PipelineStore(emptyPipeFolder),
                                new ModuleRegistry(),
                                new ForbiddenOnlineEnvironment());
                            Scanner pauseScanner = new(emptyCoordinator, null!, sp);
                            StubServerCallContext stubContext = new();
                            // Prime lazy legacyScanManager on pauseScanner via a non-matching single-scan check.
                            await pauseScanner.Pause(
                                new PauseRequest { Id = Guid.NewGuid().ToString(), All = false },
                                new ThrowingPauseStreamWriter(null),
                                stubContext);

                            ThrowingPauseStreamWriter disconnectOnWarning = new(msg =>
                                msg.Status.Contains("already have a pause operation in progress", StringComparison.Ordinal));
                            await Assert.ThrowsAsync<IOException>(() => pauseScanner.Pause(
                                new PauseRequest { Id = Guid.Empty.ToString(), All = true },
                                disconnectOnWarning,
                                stubContext));

                            Assert.DoesNotContain(disconnectOnWarning.Messages,
                                m => m.Status.Contains("settled as Terminated", StringComparison.Ordinal));
                            Assert.Equal(ScanStatus.Pausing, mixedActiveScan.Status);
                            Assert.False(mixedActiveScan.PauseOperationActive);
                            Assert.True(mixedBusyScan.PauseOperationActive);

                            // Retry pause immediately recovers mixedActiveScan cleanly because ownership was released!
                            var recoveredAfterDisconnect = await mixedMgr.SetPausingStatusWithOutcomeAsync(mixedActiveId, all: false, ScanStatus.Pausing);
                            Assert.Single(recoveredAfterDisconnect.Targets);
                            mixedMgr.ReleasePauseOwnership(recoveredAfterDisconnect.Targets);
                        }
                        finally
                        {
                            SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(Path.Join(mixedActiveFolder, StorageManager.DbName));
                            if (Directory.Exists(mixedActiveFolder)) Directory.Delete(mixedActiveFolder, recursive: true);
                        }
                    }
                    finally
                    {
                        SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(Path.Join(pendingTermFolder, StorageManager.DbName));
                        if (Directory.Exists(pendingTermFolder)) Directory.Delete(pendingTermFolder, recursive: true);
                    }
                }
                finally
                {
                    SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(Path.Join(pauseAllTargetFolder, StorageManager.DbName));
                    SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(Path.Join(startedMidPauseFolder, StorageManager.DbName));
                    if (Directory.Exists(pauseAllTargetFolder)) Directory.Delete(pauseAllTargetFolder, recursive: true);
                    if (Directory.Exists(startedMidPauseFolder)) Directory.Delete(startedMidPauseFolder, recursive: true);
                }

                // Shutdown termination (SetScanStatusAsync(Terminated)) MUST NOT overwrite an already-Finished assessment!
                Assert.Equal(ScanStatus.Finished, await storage.SetScanStatusAsync(healthyId, ScanStatus.Terminated));
                using (ScanContext verifyStillFinished = StorageManager.OpenExistingScanContext(healthyId, readOnly: true))
                    Assert.Equal(ScanStatus.Finished, (await verifyStillFinished.Scans.SingleAsync(s => s.ScanId == healthyId)).Status);
            }
            finally
            {
                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(failedPauseRaceDbPath);
                if (Directory.Exists(failedPauseRaceFolder)) Directory.Delete(failedPauseRaceFolder, recursive: true);
            }
        }
        finally
        {
            foreach (string folder in folders)
            {
                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(Path.Join(folder, StorageManager.DbName));
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            }
        }
    }

    private sealed class ThrowingPauseStreamWriter(Func<PauseStatus, bool>? shouldThrow) : IServerStreamWriter<PauseStatus>
    {
        public List<PauseStatus> Messages { get; } = [];
        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(PauseStatus message)
        {
            Messages.Add(message);
            if (shouldThrow != null && shouldThrow(message))
            {
                throw new IOException("Simulated gRPC client disconnect during pause warning.");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class StubServerCallContext : ServerCallContext
    {
        private readonly Metadata responseTrailers = [];
        protected override string MethodCore => nameof(Scanner.Pause);
        protected override string HostCore => "localhost";
        protected override string PeerCore => "localhost";
        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(5);
        protected override Metadata RequestHeadersCore => [];
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore => responseTrailers;
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new(string.Empty, new Dictionary<string, List<AuthProperty>>());
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
            throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }

    private sealed class BlockThenFailClassicWebSummariesSelectInterceptor(
        TaskCompletionSource entered,
        TaskCompletionSource release) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("ClassicWebSummaries", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
                throw new InvalidOperationException("Simulated Classic post-scan failure during concurrent pause.");
            }

            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class BlockClassicWebSummariesSelectInterceptor(
        TaskCompletionSource entered,
        TaskCompletionSource release) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("ClassicWebSummaries", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }

            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class FailClassicWebSummariesSelectInterceptor : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("ClassicWebSummaries", StringComparison.Ordinal))
                throw new InvalidOperationException("Simulated Classic post-scan summary rebuild failure.");
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class CountPublishingSummarySelectsInterceptor : DbCommandInterceptor
    {
        private int count;
        internal int PublishingSelectCount => Volatile.Read(ref count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
                (command.CommandText.Contains("ClassicWebSummaries", StringComparison.Ordinal) ||
                 command.CommandText.Contains("ClassicExtensibilities", StringComparison.Ordinal) ||
                 command.CommandText.Contains("ClassicPages", StringComparison.Ordinal)))
            {
                Interlocked.Increment(ref count);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
