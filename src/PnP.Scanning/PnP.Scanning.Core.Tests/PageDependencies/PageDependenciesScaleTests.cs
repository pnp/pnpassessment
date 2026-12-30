#nullable enable
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.Data.Sqlite;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.PageDependencies.Analysis;
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.PageDependencies.Export;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Orchestration;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;
using PnP.Scanning.Core.Tests.Pipeline;
using Xunit;
using static PnP.Scanning.Core.Tests.PageDependencies.PageDependencyFixture;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>
/// Tier 2 scalability and equivalence tests: differential InMemoryWalkStore vs SqliteWalkStore parity,
/// WebConnectionPool bounded LRU/concurrency/cancellation, chunked 5k+ PageList storage, batched JournalReadStore,
/// storage-fault propagation, new classic .aspx link patterns, and a 1,000-page multi-site end-to-end pipeline run.
/// </summary>
[Trait("Category", "Pipeline")]
public sealed class PageDependenciesScaleTests
{
    /// <summary>
    /// SqliteWalkStore and InMemoryWalkStore must produce byte-for-byte identical report rows regardless of page order,
    /// including FileFacts->FileText upgrades, PathNamed folder/name case improvements, ShownApart sibling collisions,
    /// new .aspx link containers (SPUrl, HyperLink, TitleUrl, DetailLink, SummaryLinkStore), and TooLarge truncation.
    /// </summary>
    [Fact]
    public async Task SqliteWalkStore_matches_InMemoryWalkStore_byte_for_byte_across_edge_cases()
    {
        const string sitePath = PageDependencyFixture.SitePath;
        const string pageA = sitePath + "/SitePages/Alpha.aspx";
        const string pageB = sitePath + "/SitePages/Beta.aspx";
        const string pageHuge = sitePath + "/SitePages/Huge.aspx";
        const string targetAspx = sitePath + "/SitePages/Target.aspx";
        const string detailAspx = sitePath + "/SitePages/Detail.aspx";
        const string summaryAspx = sitePath + "/SitePages/Summary.aspx";
        const string hyperAspx = sitePath + "/SitePages/Hyper.aspx";
        const string snippetUpper = sitePath + "/SiteAssets/Snippets/Box.html";
        const string snippetLower = sitePath + "/siteassets/snippets/box.html";
        const string subCss = sitePath + "/SiteAssets/Snippets/box.css";
        const string master = sitePath + "/_catalogs/masterpage/seattle.master";

        PageDependencyFixture fixture = new();
        // Page A links to snippetLower (FileFacts via iframe) and has two web parts sharing a title (Unicode case collision -> ShownApart)
        fixture
            .Page(
                pageA,
                $"<%@ Page MasterPageFile=\"~masterurl/default.master\" %>\n" +
                $"<a href=\"<% $SPUrl:~site/SitePages/Target.aspx?id=7#sec %>\">Target</a>\n" +
                $"<asp:HyperLink runat=\"server\" NavigateUrl=\"{hyperAspx}?mode=edit\" />\n" +
                $"<iframe src=\"{snippetLower}\"></iframe>\n" +
                $"<a href=\"{pageB}\">Go Beta</a>",
                webParts:
                [
                    WebPart(
                        new Guid("aaaaaaaa-0000-4000-8000-000000000001"),
                        "XsltListViewWebPart",
                        "Café News",
                        ("TitleUrl", targetAspx + "?from=title"),
                        ("DetailLink", detailAspx)),
                    WebPart(
                        new Guid("aaaaaaaa-0000-4000-8000-000000000002"),
                        "SummaryLinkWebPart",
                        "café news",
                        ("SummaryLinkStore", $"<div><a href=\"{summaryAspx}\">Summary</a></div>")),
                ])
            // Page B upgrades snippetUpper from FileFacts -> FileText via ContentEditorWebPart.ContentLink AND improves folder case
            .Page(
                pageB,
                "<%@ Page MasterPageFile=\"~masterurl/default.master\" %>",
                webParts:
                [
                    WebPart(
                        new Guid("bbbbbbbb-0000-4000-8000-000000000001"),
                        "ContentEditorWebPart",
                        "Promo Box",
                        ("ContentLink", snippetUpper)),
                ])
            // Huge page triggers TooLarge
            .Page(
                pageHuge,
                string.Concat(Enumerable.Repeat("<img src=\"/_layouts/15/images/logo.png\" />", 6_000)))
            .Text(master, "<%@ Master language=\"C#\" %>")
            .Facts(snippetLower, 120)
            .Text(snippetUpper, "<link rel=\"stylesheet\" href=\"box.css\" />")
            .Facts(subCss, 88)
            .Facts(targetAspx, 100)
            .Facts(detailAspx, 100)
            .Facts(summaryAspx, 100)
            .Facts(hyperAspx, 100);

        string[] forward = [Url(pageA), Url(pageB), Url(pageHuge)];
        string[] reversed = [Url(pageHuge), Url(pageB), Url(pageA)];
        Guid scanId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        DependencyRunFacts runFacts = new(
            Guid.Parse("66666666-7777-8888-9999-aaaaaaaaaaaa"),
            PageAnalysisModule.InputVersion,
            PageAnalysisModule.RuleVersion,
            "1.18.0-test",
            new DateTime(2026, 12, 28, 15, 0, 0, DateTimeKind.Utc));

        async Task<(string[] Rows, DependencyGraph Graph)> RunAsync(
            string[] urls,
            Func<ReferencePatterns, IWalkStore> factory)
        {
            DependencyWalk walk = new(fixture.Source, storeFactory: factory);
            using WalkSession session = await walk.RunToStoreAsync(ToAsync(urls), CancellationToken.None);
            string[] rows = DependencyReportRows.From(scanId, session, runFacts)
                .Select(r => $"{r.Kind}|{r.Key}|{r.Ordinal}|{r.Payload.Json}")
                .ToArray();
            return (rows, session.BuildGraph());
        }

        (string[] memForward, DependencyGraph memGraph) = await RunAsync(forward, p => new InMemoryWalkStore(p));
        (string[] sqlForward, _) = await RunAsync(forward, p => new SqliteWalkStore(p));
        (string[] sqlReversed, _) = await RunAsync(reversed, p => new SqliteWalkStore(p));

        Assert.Equal(memForward, sqlForward);
        Assert.Equal(memForward, sqlReversed);

        // Verify all new .aspx link patterns were captured cleanly
        Assert.Contains(memGraph.References, r => r.ToKey == Key(targetAspx) && r.FoundIn == FoundInValues.HtmlAttribute);
        Assert.Contains(memGraph.References, r => r.ToKey == Key(targetAspx) && r.Attribute == "TitleUrl");
        Assert.Contains(memGraph.References, r => r.ToKey == Key(detailAspx) && r.Attribute == "DetailLink");
        Assert.Contains(memGraph.References, r => r.ToKey == Key(hyperAspx) && r.Attribute == "NavigateUrl");
        Assert.Contains(memGraph.References, r => r.ToKey == Key(summaryAspx) && r.FoundIn == FoundInValues.HtmlAttribute);
        // Verify FileFacts -> FileText upgrade pulled in relative box.css on Page A as well
        Assert.Contains(memGraph.PageDependencies, pd => pd.PageKey == Key(pageA) && pd.DependencyKey == Key(subCss));
        // Verify cross-page inbound link from Page A -> Page B
        Assert.Contains(memGraph.PageDependencies, pd => pd.PageKey == Key(pageA) && pd.DependencyKey == Key(pageB));
        // Verify TooLarge page stayed bounded
        Assert.Equal(ReadState.TooLarge, memGraph.Pages.Single(p => p.PageKey == Key(pageHuge)).ReadState);
    }

    /// <summary>
    /// WebConnectionPool bounds live connections via LRU eviction, deduplicates concurrent opens for the same web,
    /// never disposes an in-use lease under eviction pressure, and handles cancelled waiters without leaks.
    /// </summary>
    [Fact]
    public async Task WebConnectionPool_bounds_connections_deduplicates_opens_and_protects_active_leases()
    {
        ConcurrentDictionary<string, int> opens = new(StringComparer.OrdinalIgnoreCase);
        ConcurrentBag<FakeConn> allCreated = [];
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using WebConnectionPool<FakeConn> pool = new(maxOpenConnections: 3);

        // 1. Single-flight deduplication: 8 concurrent callers for web-0 open it only ONCE
        Task<WebConnectionPool<FakeConn>.Lease>[] sameWeb = Enumerable.Range(0, 8)
            .Select(_ => pool.AcquireAsync("https://contoso.sharepoint.com/sites/w0", async () =>
            {
                opens.AddOrUpdate("w0", 1, (_, c) => c + 1);
                await gate.Task;
                FakeConn c = new("w0");
                allCreated.Add(c);
                return c;
            }, CancellationToken.None))
            .ToArray();

        // Also cancel one waiter mid-flight to verify PendingClaimers cleanup
        using CancellationTokenSource cancelOne = new();
        Task<WebConnectionPool<FakeConn>.Lease> cancelledWaiter = pool.AcquireAsync(
            "https://contoso.sharepoint.com/sites/w0",
            () => throw new InvalidOperationException("Should have joined in-flight open"),
            cancelOne.Token);
        cancelOne.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWaiter);

        gate.SetResult();
        WebConnectionPool<FakeConn>.Lease[] leases = await Task.WhenAll(sameWeb);
        Assert.Equal(1, opens["w0"]);
        Assert.All(leases, l => Assert.False(l.Connection.Disposed));

        // 2. Keep one lease on w0 active while opening 6 other webs: w0 MUST NOT be disposed while leased!
        WebConnectionPool<FakeConn>.Lease pinned = leases[0];
        for (int i = 1; i < leases.Length; i++)
            leases[i].Dispose();

        for (int i = 1; i <= 6; i++)
        {
            string url = $"https://contoso.sharepoint.com/sites/w{i}";
            using WebConnectionPool<FakeConn>.Lease lease = await pool.AcquireAsync(url, () =>
            {
                FakeConn c = new($"w{i}");
                allCreated.Add(c);
                return Task.FromResult(c);
            }, CancellationToken.None);
            Assert.False(pinned.Connection.Disposed);
            Assert.False(lease.Connection.Disposed);
        }

        Assert.False(pinned.Connection.Disposed);
        Assert.True(pool.OpenCount <= 3, $"Expected <= 3 open connections, got {pool.OpenCount}");
        pinned.Dispose();
        Assert.True(pool.OpenCount <= 3);

        pool.Dispose();
        Assert.All(allCreated, c => Assert.True(c.Disposed));
    }

    /// <summary>
    /// Lists exceeding PageList.InlineChunkThreshold (5,000) are stored in bounded chunk receipts plus an index receipt
    /// and stream back in exact order even after the original file is deleted.
    /// </summary>
    [Fact]
    public async Task PageList_chunks_and_streams_over_inline_threshold()
    {
        const int total = PageList.InlineChunkThreshold + 250;
        string file = Path.Combine(Path.GetTempPath(), "page-list-5k-" + Guid.NewGuid().ToString("N") + ".txt");
        MemoryReadStore store = new();
        try
        {
            string[] expected = Enumerable.Range(1, total)
                .Select(i => $"https://contoso.sharepoint.com/sites/s{i % 25}/SitePages/Page{i:D5}.aspx")
                .ToArray();
            await File.WriteAllLinesAsync(file, expected);

            PageList header = await PageList.KeepFromFileAsync(store, file, CancellationToken.None);
            Assert.Equal(2, header.ChunkCount);
            Assert.Equal(total, header.TotalEntries);
            Assert.Empty(header.Pages);
            Assert.True(store.Keys.Contains(PageList.Identity));
            Assert.True(store.Keys.Contains(PageList.ChunkIdentity(0)));
            Assert.True(store.Keys.Contains(PageList.ChunkIdentity(1)));

            // Delete original file to prove restart/analysis reads strictly from the snapshot chunks
            File.Delete(file);
            PageList reloaded = await PageList.ReadHeaderAsync(store, CancellationToken.None);
            List<string> streamed = [];
            await foreach (string url in PageList.StreamPagesAsync(store, reloaded, CancellationToken.None))
                streamed.Add(url);

            Assert.Equal(expected, streamed);
        }
        finally
        {
            if (File.Exists(file))
                File.Delete(file);
        }
    }

    /// <summary>
    /// JournalReadStore batches commits into far fewer SQLite transactions while guaranteeing immediate
    /// read-your-own-writes visibility before FlushAsync runs.
    /// </summary>
    [Fact]
    public async Task JournalReadStore_batches_commits_and_preserves_read_your_own_writes()
    {
        CountingJournal journal = new();
        JournalReadStore store = new(journal, Guid.NewGuid(), maxBatchCount: 32);

        for (int i = 0; i < 75; i++)
        {
            string id = $"FileFacts|file:contoso.sharepoint.com/sites/a/f{i}.js";
            byte[] payload = [(byte)(i & 0xFF), 42];
            await store.KeepAsync(id, "FileFacts", AcquisitionStatus.Complete, null, payload, CancellationToken.None);

            // Immediate visibility even while buffered in RAM before the 32-item batch flushes
            Assert.True(await store.ContainsAsync(id, CancellationToken.None));
            Assert.Equal(payload, await store.TryReadAsync(id, CancellationToken.None));
        }

        await store.FlushAsync(CancellationToken.None);
        Assert.Equal(75, journal.CommittedCount);
        Assert.True(journal.BatchCalls <= 4, $"Expected <= 4 batch commits for 75 items, got {journal.BatchCalls}");
        Assert.Equal(0, journal.SingleCalls);
    }

    /// <summary>
    /// If CommitBatchAsync cancels mid-flush (e.g. Pause requested during collection), buffered records must stay
    /// visible and be restored into pending so an unwinding FlushAsync(CancellationToken.None) persists all of them.
    /// </summary>
    [Fact]
    public async Task JournalReadStore_restores_uncommitted_batch_when_flush_cancels()
    {
        CountingJournal journal = new() { FailNextBatchWithCancel = true };
        JournalReadStore store = new(journal, Guid.NewGuid(), maxBatchCount: 32);

        for (int i = 0; i < 5; i++)
            await store.KeepAsync($"FileFacts|file:contoso.sharepoint.com/sites/a/p{i}.js", "FileFacts", AcquisitionStatus.Complete, null, [(byte)i], CancellationToken.None);

        await Assert.ThrowsAsync<OperationCanceledException>(() => store.FlushAsync(CancellationToken.None));
        Assert.Equal(0, journal.CommittedCount);

        for (int i = 0; i < 5; i++)
            Assert.True(await store.ContainsAsync($"FileFacts|file:contoso.sharepoint.com/sites/a/p{i}.js", CancellationToken.None));

        await store.FlushAsync(CancellationToken.None);
        Assert.Equal(5, journal.CommittedCount);
    }

    /// <summary>
    /// A throwing Dispose() on a redundant or duplicate connection must never deadlock AcquireAsync waiters or leak
    /// ActiveUsers on the pooled entry.
    /// </summary>
    [Fact]
    public async Task WebConnectionPool_survives_throwing_dispose_on_redundant_and_duplicate_connections()
    {
        using WebConnectionPool<FakeConn> pool = new(maxOpenConnections: 1);
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<WebConnectionPool<FakeConn>.Lease> pendingAcquire = pool.AcquireAsync(
            "https://contoso.sharepoint.com/sites/w0",
            async () =>
            {
                await gate.Task;
                return new FakeConn("redundant", throwOnDispose: true);
            },
            CancellationToken.None);

        FakeConn adoptedConn = new("adopted");
        WebConnectionPool<FakeConn>.Lease adoptedLease = pool.AdoptOrLease("https://contoso.sharepoint.com/sites/w0", adoptedConn, out bool adopted);
        Assert.True(adopted);

        // AdoptOrLease with a throwing duplicate must still return a valid lease without leaking ActiveUsers.
        using (WebConnectionPool<FakeConn>.Lease dupLease = pool.AdoptOrLease(
            "https://contoso.sharepoint.com/sites/w0",
            new FakeConn("dup", throwOnDispose: true),
            out bool dupAdopted))
        {
            Assert.False(dupAdopted);
            Assert.Same(adoptedConn, dupLease.Connection);
        }

        // Complete the racing AcquireAsync; redundant.Dispose() throws, yet the waiter must resolve to adoptedConn.
        gate.SetResult();
        using (WebConnectionPool<FakeConn>.Lease resolvedLease = await pendingAcquire.WaitAsync(TimeSpan.FromSeconds(5)))
            Assert.Same(adoptedConn, resolvedLease.Connection);

        adoptedLease.Dispose();

        // Opening another web must evict and dispose adoptedConn, proving zero ActiveUsers/PendingClaimers leaks.
        using (WebConnectionPool<FakeConn>.Lease other = await pool.AcquireAsync(
            "https://contoso.sharepoint.com/sites/w1",
            () => Task.FromResult(new FakeConn("w1")),
            CancellationToken.None))
        {
            Assert.Equal("w1", other.Connection.Name);
        }

        Assert.True(adoptedConn.Disposed);
        Assert.Equal(1, pool.OpenCount);
    }

    /// <summary>
    /// Parallel depth-1 prefetch must produce the exact same snapshot observation set as single-threaded traversal:
    /// never reading FileFacts for another listed page referenced via iframe, and never prefetching past WalkLimits.
    /// </summary>
    [Fact]
    public async Task Prefetch_matches_single_threaded_snapshot_observations_for_listed_pages_and_limits()
    {
        const string sitePath = SharePointFake.SitePath;
        const string pageA = sitePath + "/SitePages/A.aspx";
        const string pageB = sitePath + "/news/SitePages/B.aspx";
        const string pageHuge = sitePath + "/SitePages/Huge.aspx";
        const string asset1 = sitePath + "/SiteAssets/a.css";
        const string asset2 = sitePath + "/news/SiteAssets/b.css";
        const string master = SharePointFake.Gallery + "/seattle.master";

        SharePointFake BuildFake() =>
            new SharePointFake()
                .Page(
                    pageA,
                    $"<%@ Page MasterPageFile=\"~masterurl/default.master\" %><iframe src=\"{pageB}\"></iframe><link href=\"{asset1}\" />")
                .Page(
                    pageB,
                    $"<%@ Page MasterPageFile=\"~masterurl/default.master\" %><link href=\"{asset2}\" />")
                .Page(
                    pageHuge,
                    string.Concat(Enumerable.Repeat("<img src=\"/_layouts/15/images/logo.png\" />", 6_000)))
                .Text(master, "<%@ Master language=\"C#\" %>")
                .Facts(asset1, 16)
                .Facts(asset2, 16);

        string[] urls = [SharePointFake.Url(pageA), SharePointFake.Url(pageB), SharePointFake.Url(pageHuge)];
        MemoryReadStore singleStore = new();
        using (WalkSession s1 = await new DependencyWalk(new SnapshotSource(singleStore, BuildFake()), storeFactory: p => new SqliteWalkStore(p))
                   .RunToStoreAsync(ToAsync(urls), CancellationToken.None, prefetchThreads: 1))
        {
            Assert.Equal(3, s1.ListedPageCount);
        }

        MemoryReadStore parallelStore = new();
        using (WalkSession s8 = await new DependencyWalk(new SnapshotSource(parallelStore, BuildFake()), storeFactory: p => new SqliteWalkStore(p))
                   .RunToStoreAsync(ToAsync(urls), CancellationToken.None, prefetchThreads: 8))
        {
            Assert.Equal(3, s8.ListedPageCount);
        }

        string[] singleKeys = singleStore.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        string[] parallelKeys = parallelStore.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(singleKeys, parallelKeys);
        Assert.DoesNotContain(SnapshotSource.Identity(ReadAs.FileFacts, SharePointFake.Key(pageB)), parallelKeys);
    }

    /// <summary>
    /// Local SQLite storage exceptions must propagate out of SnapshotSource instead of being recorded as SharePoint Failed.
    /// </summary>
    [Fact]
    public async Task Storage_fault_propagates_out_of_SnapshotSource()
    {
        MemoryReadStore store = new();
        ThrowingSharePointReads fake = new(() => new SqliteException("disk I/O error", 10));
        SnapshotSource source = new(store, fake, StorageExceptionClassifier.IsAcquisitionFailure);

        await Assert.ThrowsAsync<SqliteException>(() =>
            source.AnswerAsync(Key("/sites/a/SitePages/Home.aspx"), ReadAs.Page, CancellationToken.None));
        Assert.Empty(store.Keys);
    }

    /// <summary>
    /// Full end-to-end Tier 2 pipeline run across 1,000 classic pages spanning 20 site collections / 40 webs:
    /// proves >100 pages work end-to-end, shared dependencies are read once, per-web concurrency stays 1 under
    /// multi-threaded prefetch, inbound .aspx links are recorded accurately, and temp walk DBs are cleaned up.
    /// </summary>
    [Fact]
    public async Task End_to_end_1000_page_multi_site_pipeline_collects_analyzes_and_exports_cleanly()
    {
        const int siteCount = 20;
        const int websPerSite = 2;
        const int pagesPerWeb = 25; // 20 * 2 * 25 = 1,000 distinct pages!
        const int totalPages = siteCount * websPerSite * pagesPerWeb;

        using StoreCase data = new("page-analysis-scale-1k");
        MultiSiteFake sharePoint = new(siteCount, websPerSite, pagesPerWeb);
        string pagesFile = Path.Combine(data.DirectoryPath, "pages-1000.txt");
        await File.WriteAllLinesAsync(pagesFile, sharePoint.AllPageUrls);

        ModuleRegistry registry = PageAnalysisModule.Registry(
            (_, _) => Task.FromResult<ISharePointReads>(sharePoint),
            DependencyRuleSet.None);
        PipelineCoordinator coordinator = new(data.Store, registry, new ForbiddenOnlineEnvironment());

        StartRequest options = new()
        {
            Mode = Mode.Classic.ToString(),
            Tenant = "contoso.sharepoint.com",
            ApplicationId = "11111111-1111-1111-1111-111111111111",
            AuthMode = PnP.Scanning.Core.Authentication.AuthenticationMode.Application.ToString(),
            Environment = global::PnP.Core.Services.Microsoft365Environment.Production.ToString(),
            Threads = 8
        };
        PageAnalysisModule.AddProperties(options, pagesFile);

        PhaseReply ticket = await coordinator.StartPipelineAsync(
            new StartPipelineRequest
            {
                Collection = new CollectRequest { Module = PageAnalysisModule.Key, CollectionOptions = options }
            });
        Guid assessmentId = Guid.Parse(ticket.AssessmentId);
        ScanStatus finalStatus = await coordinator.WaitForCompletionAsync(assessmentId);
        if (finalStatus != ScanStatus.Finished)
        {
            using ScanContext diagDb = data.Store.CreateContext(assessmentId, readOnly: true);
            string errors = string.Join("; ", diagDb.PhaseRuns.Select(r => $"{r.Kind}:{r.Status}:{r.LastError}"));
            Assert.Fail($"Expected Finished but got {finalStatus}. Phases: {errors}");
        }

        // 1. Every shared SiteCollection, Web, MasterPage, and ListSchema read at most once
        Assert.Equal(siteCount, sharePoint.SiteReads);
        Assert.Equal(siteCount * websPerSite, sharePoint.WebReads);
        Assert.Equal(siteCount, sharePoint.MasterReads);
        Assert.Equal(totalPages, sharePoint.PageReads);

        // 2. Strict per-web serialization preserved even under 8 threads + parallel frontier prefetch
        Assert.All(sharePoint.MaxConcurrentPerWeb.Values, max => Assert.Equal(1, max));

        // 3. Export via ReportManager and verify exact 1,000 pages + inbound .aspx link counts
        string exportDir = Path.Combine(data.DirectoryPath, "export-1k");
        ReportManager.PageAnalysisExportSummary summary = await ReportManager.ExportPageAnalysisReportAsync(
            assessmentId,
            data.Store,
            exportDir,
            ",",
            CancellationToken.None,
            includePowerBiReport: false);

        Assert.Equal(1, summary.IncludedRuns);
        Assert.Equal(totalPages, summary.ListedPages);

        // Verify hub page (/sites/s00/SitePages/Page00.aspx) has inbound links from every other page in s00 root web (24 inbound!)
        string hubKey = Key("/sites/s00/SitePages/Page00.aspx").Value;
        int inboundToHub = 0;
        using (StreamReader sr = new(Path.Combine(exportDir, DependencyTables.PageDependenciesFile)))
        using (CsvReader csv = new(sr, new CsvConfiguration(CultureInfo.InvariantCulture)))
        {
            await foreach (PageDependencyRow row in csv.GetRecordsAsync<PageDependencyRow>())
            {
                if (row.DependencyKey == hubKey && row.PageKey != hubKey)
                    inboundToHub++;
            }
        }

        Assert.Equal(pagesPerWeb - 1, inboundToHub);
    }

    /// <summary>
    /// Streams a 5,000-page / 100-web dependency walk through SqliteWalkStore and DependencyReportRows.From without
    /// materializing an in-memory DependencyGraph, proving bounded cache retention and full temp-file cleanup.
    /// </summary>
    [Fact]
    public async Task SqliteWalkStore_streams_5000_pages_across_100_webs_in_bounded_memory()
    {
        const int siteCount = 50;
        const int websPerSite = 2;
        const int pagesPerWeb = 50; // 50 * 2 * 50 = 5,000 listed pages!
        const int totalPages = siteCount * websPerSite * pagesPerWeb;

        MultiSiteFake sharePoint = new(siteCount, websPerSite, pagesPerWeb);
        MemoryReadStore store = new();
        SnapshotSource source = new(store, sharePoint, StorageExceptionClassifier.IsAcquisitionFailure);
        string? walkDbPath = null;

        DependencyWalk walk = new(source, storeFactory: p =>
        {
            SqliteWalkStore s = new(p);
            walkDbPath = s.DatabasePath;
            return s;
        });
        using (WalkSession session = await walk.RunToStoreAsync(
                   ToAsync(sharePoint.AllPageUrls),
                   CancellationToken.None,
                   prefetchThreads: 8))
        {
            Assert.NotNull(walkDbPath);
            Assert.True(File.Exists(walkDbPath));
            Assert.Equal(totalPages, session.ListedPageCount);
            Assert.Equal(siteCount, sharePoint.SiteReads);
            Assert.Equal(siteCount * websPerSite, sharePoint.WebReads);
            Assert.Equal(siteCount, sharePoint.MasterReads);
            Assert.All(sharePoint.MaxConcurrentPerWeb.Values, max => Assert.Equal(1, max));

            int pageRows = 0;
            int depRows = 0;
            int refRows = 0;
            int pageDepRows = 0;
            DependencyRunFacts facts = new(
                Guid.NewGuid(),
                PageAnalysisModule.InputVersion,
                PageAnalysisModule.RuleVersion,
                "1.18.0-test",
                DateTime.UtcNow);
            foreach (AnalysisReportRow row in DependencyReportRows.From(Guid.NewGuid(), session, facts))
            {
                if (row.Kind == "classicdependencypages") pageRows++;
                else if (row.Kind == "classicdependencies") depRows++;
                else if (row.Kind == "classicdependencyreferences") refRows++;
                else if (row.Kind == "classicpagedependencies") pageDepRows++;
            }

            Assert.Equal(totalPages, pageRows);
            Assert.True(depRows > totalPages);
            Assert.True(refRows >= totalPages);
            Assert.True(pageDepRows >= totalPages * 4);
            Assert.False(walk.HoldsText());
        }

        Assert.NotNull(walkDbPath);
        Assert.False(File.Exists(walkDbPath));
    }

    /// <summary>
    /// Regression for PR #198 review #1: evicting a page's scanned references from SqliteWalkStore's LRU scan cache
    /// and reloading them from JSON must not double-count Value == AsWritten in ReferenceChars or flip a Complete
    /// page to TooLarge.
    /// </summary>
    [Fact]
    public async Task SqliteWalkStore_scan_cache_eviction_preserves_reference_char_budget_and_links()
    {
        const int targetLinks = 1500;
        const int evictorPages = 49;
        const int imagesPerEvictor = 15;

        string targetUrl = "https://contoso.sharepoint.com/sites/evict/SitePages/zzz-target.aspx";
        // Plain .aspx hrefs (~203 chars each): 1,500 * ~217 chars ~= 325 KiB (< 512 KiB once; > 512 KiB if double-counted).
        string pad = new('a', 148);
        StringBuilder targetHtml = new();
        for (int i = 0; i < targetLinks; i++)
            targetHtml.Append($"<a href=\"https://contoso.sharepoint.com/sites/evict/SitePages/{pad}{i:D4}.aspx\">L</a>\n");

        EvictionBudgetFake reads = new(targetUrl, targetHtml.ToString(), evictorPages, imagesPerEvictor);

        async Task<(ReadState State, HashSet<string> Links)> RunAsync(IEnumerable<string> urls)
        {
            MemoryReadStore store = new();
            SnapshotSource source = new(store, reads);
            DependencyWalk walk = new(source, storeFactory: p => new SqliteWalkStore(p));
            DependencyGraph graph = await walk.RunAsync(urls, CancellationToken.None);
            ListedPage target = graph.Pages.Single(p => p.PageKey == DependencyKey.File("contoso.sharepoint.com", "/sites/evict/SitePages/zzz-target.aspx"));
            HashSet<string> links = graph.PageDependencies
                .Where(pd => pd.PageKey == target.PageKey)
                .Select(pd => pd.DependencyKey.Value)
                .Where(k => k.Contains(pad, StringComparison.Ordinal))
                .ToHashSet(StringComparer.Ordinal);
            return (target.ReadState, links);
        }

        (ReadState aloneState, HashSet<string> aloneLinks) = await RunAsync([targetUrl]);
        (ReadState evictedState, HashSet<string> evictedLinks) = await RunAsync(reads.EvictorUrls.Concat([targetUrl]));

        Assert.Equal(ReadState.Complete, aloneState);
        Assert.Equal(targetLinks, aloneLinks.Count);
        Assert.Equal(aloneState, evictedState);
        Assert.Equal(aloneLinks, evictedLinks);
    }

    /// <summary>
    /// Regression for PR #198 review #2: TryFindSiteUrl resolves the longest matching site ancestor in O(depth)
    /// without scanning all scopes, preserving root-site exclusions for /sites/ and /teams/ across 10,000 sites.
    /// </summary>
    [Fact]
    public void TryFindSiteUrl_matches_longest_ancestor_and_preserves_root_exclusions()
    {
        static PageScope MakeScope(string host, string sitePath)
        {
            string url = sitePath == "/" ? $"https://{host}" : $"https://{host}{sitePath}";
            return new PageScope(host, url, sitePath, Guid.NewGuid(), Guid.NewGuid(), sitePath, "/", null, null, null);
        }

        foreach (Func<IWalkStore> factory in new Func<IWalkStore>[]
                 {
                     () => new InMemoryWalkStore(ReferencePatterns.Embedded),
                     () => new SqliteWalkStore(ReferencePatterns.Embedded)
                 })
        {
            using IWalkStore store = factory();
            store.BeginBatch();
            void Register(string pagePath, string sitePath)
            {
                DependencyKey k = DependencyKey.File("contoso.sharepoint.com", pagePath);
                store.AddListedPage(k, "https://contoso.sharepoint.com" + pagePath, pagePath);
                store.UpdateListedPageRead(k, MakeScope("contoso.sharepoint.com", sitePath), SourceFacts.None, ReadState.Complete);
            }

            Register("/SitePages/Root.aspx", "/");
            Register("/sites/a/SitePages/Home.aspx", "/sites/a");
            Register("/sites/a/sub/SitePages/Home.aspx", "/sites/a/sub");
            store.CommitBatch();

            Assert.Equal("https://contoso.sharepoint.com", store.TryFindSiteUrl("contoso.sharepoint.com", "/SiteAssets/logo.png"));
            Assert.Equal("https://contoso.sharepoint.com", store.TryFindSiteUrl("CONTOSO.SHAREPOINT.COM", "/"));
            Assert.Equal("https://contoso.sharepoint.com", store.TryFindSiteUrl("contoso.sharepoint.com", "/sites"));
            Assert.Null(store.TryFindSiteUrl("contoso.sharepoint.com", "/sites/unlisted/a.js"));
            Assert.Null(store.TryFindSiteUrl("contoso.sharepoint.com", "/teams/unlisted/a.js"));
            Assert.Null(store.TryFindSiteUrl("contoso.sharepoint.com", "/sites/ab/a.js"));
            Assert.Equal("https://contoso.sharepoint.com/sites/a", store.TryFindSiteUrl("contoso.sharepoint.com", "/sites/a"));
            Assert.Equal("https://contoso.sharepoint.com/sites/a", store.TryFindSiteUrl("contoso.sharepoint.com", "/sites/a/SiteAssets/x.js"));
            Assert.Equal("https://contoso.sharepoint.com/sites/a/sub", store.TryFindSiteUrl("contoso.sharepoint.com", "/sites/a/sub/SiteAssets/y.js"));
            Assert.Null(store.TryFindSiteUrl("other.sharepoint.com", "/SiteAssets/logo.png"));
        }

        // Scale sanity: 10,000 site collections on one host + 10,000 lookups must finish quickly via indexed lookup.
        using SqliteWalkStore largeStore = new(ReferencePatterns.Embedded);
        largeStore.BeginBatch();
        for (int i = 0; i < 10_000; i++)
        {
            string sp = $"/sites/site{i:D5}";
            string pp = sp + "/SitePages/Home.aspx";
            DependencyKey k = DependencyKey.File("contoso.sharepoint.com", pp);
            largeStore.AddListedPage(k, "https://contoso.sharepoint.com" + pp, pp);
            largeStore.UpdateListedPageRead(k, MakeScope("contoso.sharepoint.com", sp), SourceFacts.None, ReadState.Complete);
        }

        largeStore.CommitBatch();

        Stopwatch sw = Stopwatch.StartNew();
        for (int i = 0; i < 10_000; i++)
        {
            string? resolved = largeStore.TryFindSiteUrl("contoso.sharepoint.com", $"/sites/site{i:D5}/SiteAssets/app.js");
            Assert.Equal($"https://contoso.sharepoint.com/sites/site{i:D5}", resolved);
        }

        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"10,000 indexed site lookups took {sw.Elapsed}");
    }

    /// <summary>
    /// Duplicate listed page URLs differing only in casing must yield identical ListedUrl, PageUrl/Path, and Folder
    /// regardless of input order in both InMemoryWalkStore and SqliteWalkStore.
    /// </summary>
    [Fact]
    public async Task Duplicate_listed_pages_with_different_casing_are_order_independent()
    {
        string upper = "https://contoso.sharepoint.com/sites/s00/SitePages/Page00.aspx";
        string lower = "https://contoso.sharepoint.com/sites/s00/sitepages/page00.aspx";
        MultiSiteFake reads = new(siteCount: 1, websPerSite: 1, pagesPerWeb: 1);

        foreach (Func<ReferencePatterns, IWalkStore> factory in new Func<ReferencePatterns, IWalkStore>[]
                 {
                     p => new InMemoryWalkStore(p),
                     p => new SqliteWalkStore(p)
                 })
        {
            DependencyGraph g1 = await new DependencyWalk(new SnapshotSource(new MemoryReadStore(), reads), storeFactory: factory)
                .RunAsync([upper, lower], CancellationToken.None);
            DependencyGraph g2 = await new DependencyWalk(new SnapshotSource(new MemoryReadStore(), reads), storeFactory: factory)
                .RunAsync([lower, upper], CancellationToken.None);

            ListedPage p1 = Assert.Single(g1.Pages);
            ListedPage p2 = Assert.Single(g2.Pages);
            Assert.Equal(p1.PageUrl, p2.PageUrl);
            Assert.Equal("/sites/s00/SitePages/Page00.aspx", p1.PageUrl);
            Dependency d1 = g1.Dependencies.Single(d => d.Key == p1.PageKey);
            Dependency d2 = g2.Dependencies.Single(d => d.Key == p2.PageKey);
            Assert.Equal(d1.Name, d2.Name);
            Assert.Equal(d1.Url, d2.Url);
            Assert.Equal(upper, d1.Url);
        }
    }

    /// <summary>
    /// SqliteWalkStore keeps its ephemeral database inside the caller-supplied working directory when present and
    /// removes it cleanly on Dispose.
    /// </summary>
    [Fact]
    public void SqliteWalkStore_uses_explicit_working_directory_and_cleans_up_on_dispose()
    {
        string customDir = Path.Combine(Path.GetTempPath(), "pnp-walkdir-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(customDir);
        try
        {
            string? dbPath;
            using (SqliteWalkStore store = new(ReferencePatterns.Embedded, customDir))
            {
                dbPath = store.DatabasePath;
                Assert.Equal(Path.GetFullPath(customDir), Path.GetFullPath(Path.GetDirectoryName(dbPath)!));
                Assert.True(File.Exists(dbPath));
            }

            Assert.False(File.Exists(dbPath));
        }
        finally
        {
            try { if (Directory.Exists(customDir)) Directory.Delete(customDir, recursive: true); }
            catch { }
        }
    }

    /// <summary>
    /// ResolveEphemeralDbPath handles missing/root/trailing-slash paths and, on Windows, falls back to the parent
    /// (when allowed) or system temp instead of pushing native sqlite3_open_v2 past MAX_PATH (SQLite Error 14).
    /// </summary>
    [Fact]
    public void ResolveEphemeralDbPath_avoids_windows_max_path_overflow_on_deep_directories()
    {
        static string PadToLength(string baseDir, int targetLength)
        {
            string current = baseDir;
            int index = 0;
            while (current.Length < targetLength)
            {
                int remaining = targetLength - current.Length - 1;
                if (remaining <= 0)
                    break;
                int segLen = Math.Min(remaining, 48);
                current = Path.Combine(current, new string((char)('a' + (index++ % 26)), segLen));
            }

            return current;
        }

        string tempDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "pnp-dp-" + Guid.NewGuid().ToString("N")[..8]));
        string missing = Path.Combine(root, "does-not-exist");

        // Null, whitespace, and non-existent preferred directories fall back to system temp.
        Assert.Equal(tempDir, Path.GetDirectoryName(SqliteWalkStore.ResolveEphemeralDbPath(null, "pw-")));
        Assert.Equal(tempDir, Path.GetDirectoryName(SqliteWalkStore.ResolveEphemeralDbPath("   ", "pw-")));
        Assert.Equal(tempDir, Path.GetDirectoryName(SqliteWalkStore.ResolveEphemeralDbPath(missing, "pw-")));

        // Drive/filesystem root keeps short paths on the root and handles null parent cleanly when oversized on Windows.
        string? pathRoot = Path.GetPathRoot(root);
        Assert.False(string.IsNullOrEmpty(pathRoot));
        Assert.Equal(pathRoot, Path.GetDirectoryName(SqliteWalkStore.ResolveEphemeralDbPath(pathRoot, ".m-", allowParentFallback: true)));
        if (OperatingSystem.IsWindows())
        {
            string rootOverflow = SqliteWalkStore.ResolveEphemeralDbPath(pathRoot, new string('p', 230), allowParentFallback: true);
            Assert.Equal(tempDir, Path.GetDirectoryName(rootOverflow));
        }

        // Size directories relative to root so Directory.CreateDirectory stays below Win32's 247-char limit even when
        // LongPathsEnabled=0 while deterministically crossing the 240-char SQLite path budget.
        string parentDir = PadToLength(root, 195);
        string stagingDir = Path.Combine(parentDir, ".staging-" + new string('s', 32));
        string deepParent = PadToLength(parentDir, 226);
        string deepLeaf = Path.Combine(deepParent, "leaf");
        Directory.CreateDirectory(stagingDir);
        Directory.CreateDirectory(deepLeaf);
        try
        {
            string fromStaging = SqliteWalkStore.ResolveEphemeralDbPath(stagingDir, ".m-", allowParentFallback: true);
            string fromStagingSlash = SqliteWalkStore.ResolveEphemeralDbPath(
                stagingDir + Path.DirectorySeparatorChar, ".m-", allowParentFallback: true);
            string noParentFallback = SqliteWalkStore.ResolveEphemeralDbPath(stagingDir, "pw-", allowParentFallback: false);
            string fromDeepLeaf = SqliteWalkStore.ResolveEphemeralDbPath(deepLeaf, ".m-", allowParentFallback: true);

            if (OperatingSystem.IsWindows())
            {
                Assert.True(fromStaging.Length <= 240, $"Expected <= 240 chars, got {fromStaging.Length}: {fromStaging}");
                Assert.Equal(parentDir, Path.GetDirectoryName(fromStaging));
                Assert.Equal(parentDir, Path.GetDirectoryName(fromStagingSlash));
                Assert.Equal(tempDir, Path.GetDirectoryName(noParentFallback));
                Assert.True(fromDeepLeaf.Length <= 240, $"Expected <= 240 chars, got {fromDeepLeaf.Length}: {fromDeepLeaf}");
                Assert.Equal(tempDir, Path.GetDirectoryName(fromDeepLeaf));
            }
            else
            {
                Assert.Equal(stagingDir, Path.GetDirectoryName(fromStaging));
                Assert.Equal(stagingDir, Path.GetDirectoryName(fromStagingSlash));
                Assert.Equal(stagingDir, Path.GetDirectoryName(noParentFallback));
                Assert.Equal(deepLeaf, Path.GetDirectoryName(fromDeepLeaf));
            }

            string walkDbPath;
            using (SqliteWalkStore walkStore = new(ReferencePatterns.Embedded, deepLeaf))
            {
                walkDbPath = walkStore.DatabasePath;
                Assert.True(File.Exists(walkDbPath));
            }

            Assert.False(File.Exists(walkDbPath));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch { }
        }
    }

    /// <summary>
    /// ReadNextPageWave paginates cleanly with zero skips or duplicates across both single-site (> maxPages) and
    /// many-site (> maxSitePrefixes) boundaries with identical wave splits in InMemoryWalkStore and SqliteWalkStore.
    /// </summary>
    [Fact]
    public void ReadNextPageWave_paginates_without_skips_or_duplicates_across_large_and_many_sites()
    {
        List<(string Key, string Url, string Path, string Prefix)> inputs = [];
        // One large site (> maxPages = 10)
        for (int i = 0; i < 25; i++)
        {
            string p = $"/sites/large/SitePages/P{i:D3}.aspx";
            inputs.Add((DependencyKey.File("contoso.sharepoint.com", p).Value, "https://contoso.sharepoint.com" + p, p, "contoso.sharepoint.com/sites/large"));
        }

        // Twelve 1-page sites (> maxSitePrefixes = 4)
        for (int s = 0; s < 12; s++)
        {
            string p = $"/sites/one{s:D2}/SitePages/Home.aspx";
            inputs.Add((DependencyKey.File("contoso.sharepoint.com", p).Value, "https://contoso.sharepoint.com" + p, p, $"contoso.sharepoint.com/sites/one{s:D2}"));
        }

        // One multi-page site straddling wave limits
        for (int i = 0; i < 7; i++)
        {
            string p = $"/sites/zzz/SitePages/S{i:D2}.aspx";
            inputs.Add((DependencyKey.File("contoso.sharepoint.com", p).Value, "https://contoso.sharepoint.com" + p, p, "contoso.sharepoint.com/sites/zzz"));
        }

        List<string[]> CollectWaves(IWalkStore store)
        {
            Assert.Empty(store.ReadNextPageWave(null, null, 0, 4));
            Assert.Empty(store.ReadNextPageWave(null, null, 10, 0));

            List<string[]> waves = [];
            string? afterPrefix = null;
            string? afterKey = null;
            while (true)
            {
                List<(string SitePrefix, ListedPageEntry Entry)> wave = store.ReadNextPageWave(afterPrefix, afterKey, maxPages: 10, maxSitePrefixes: 4);
                if (wave.Count == 0)
                    break;

                Assert.True(wave.Count <= 10);
                Assert.True(wave.Select(x => x.SitePrefix).Distinct(StringComparer.Ordinal).Count() <= 4);
                waves.Add(wave.Select(x => x.Entry.PageKey.Value).ToArray());
                (afterPrefix, ListedPageEntry last) = wave[^1];
                afterKey = last.PageKey.Value;
            }

            return waves;
        }

        List<string[]>? baseline = null;
        foreach (Func<IWalkStore> factory in new Func<IWalkStore>[]
                 {
                     () => new InMemoryWalkStore(ReferencePatterns.Embedded),
                     () => new SqliteWalkStore(ReferencePatterns.Embedded)
                 })
        {
            using IWalkStore store = factory();
            store.BeginBatch();
            foreach (var item in inputs)
                store.AddListedPage(new DependencyKey(item.Key), item.Url, item.Path, item.Prefix);
            store.CommitBatch();

            List<string[]> waves = CollectWaves(store);
            string[] flat = waves.SelectMany(w => w).ToArray();
            string[] expected = inputs
                .OrderBy(x => x.Prefix, StringComparer.Ordinal)
                .ThenBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => x.Key)
                .ToArray();
            Assert.Equal(expected, flat);

            if (baseline is null)
                baseline = waves;
            else
                Assert.Equal(baseline, waves);
        }
    }

    private sealed class EvictionBudgetFake : ISharePointReads
    {
        private readonly string targetPath;
        private readonly string targetMarkup;
        private readonly Dictionary<string, string> evictorMarkup = new(StringComparer.OrdinalIgnoreCase);
        internal readonly List<string> EvictorUrls = [];
        private readonly PageScope scope;

        internal EvictionBudgetFake(string targetUrl, string targetMarkup, int evictorPages, int imagesPerEvictor)
        {
            targetPath = new Uri(targetUrl).AbsolutePath;
            this.targetMarkup = targetMarkup;
            scope = new PageScope(
                "contoso.sharepoint.com",
                "https://contoso.sharepoint.com/sites/evict",
                "/sites/evict",
                Guid.Parse("11111111-1111-4111-8111-111111111111"),
                Guid.Parse("22222222-2222-4222-8222-222222222222"),
                "/sites/evict",
                "/",
                Guid.Parse("33333333-3333-4333-8333-333333333333"),
                null,
                null);

            for (int p = 0; p < evictorPages; p++)
            {
                string ep = $"/sites/evict/SitePages/evictor-{p:D3}.aspx";
                EvictorUrls.Add("https://contoso.sharepoint.com" + ep);
                StringBuilder sb = new();
                for (int img = 0; img < imagesPerEvictor; img++)
                    sb.Append($"<img src=\"/sites/evict/SiteAssets/img-{p:D3}-{img:D2}.png\" />\n");
                evictorMarkup[ep] = sb.ToString();
            }
        }

        public Task<string?> WebOfPageAsync(string host, string path, CancellationToken cancellationToken) =>
            Task.FromResult<string?>("https://" + host + "/sites/evict");

        public Task<ReadAnswer<PageRead>> ReadPageAsync(string host, string path, CancellationToken cancellationToken)
        {
            string markup = string.Equals(path, targetPath, StringComparison.OrdinalIgnoreCase)
                ? targetMarkup
                : evictorMarkup.GetValueOrDefault(path, "");
            return Task.FromResult(ReadAnswer<PageRead>.Complete(new PageRead(
                scope, "WikiPage", "Site Pages", markup, new Dictionary<string, string>(), [])
            {
                CustomizedPageStatus = "None",
                Length = markup.Length,
                Sha256 = "sha"
            }));
        }

        public Task<ReadAnswer<FileRead>> ReadFileAsync(string host, string path, bool text, CancellationToken cancellationToken) =>
            Task.FromResult(ReadAnswer<FileRead>.Complete(new FileRead(null, 64, null, "None")
            {
                SiteUrl = scope.SiteUrl,
                WebUrl = scope.WebUrl,
                Location = "Site Assets"
            }));

        public Task<ReadAnswer<WebRead>> ReadWebAsync(WebLocation web, CancellationToken cancellationToken) =>
            Task.FromResult(ReadAnswer<WebRead>.Complete(new WebRead(
                scope.SiteId, scope.WebId, scope.SiteUrl, scope.WebUrl, "Evict Web", "STS#0",
                new Dictionary<string, string>(), [], [],
                [new ListEntry(scope.LibraryId!.Value, "Site Pages", "/sites/evict/SitePages")])));

        public Task<ReadAnswer<SiteCollectionRead>> ReadSiteCollectionAsync(string siteUrl, CancellationToken cancellationToken) =>
            Task.FromResult(ReadAnswer<SiteCollectionRead>.Complete(new SiteCollectionRead(scope.SiteUrl, "Evict", [], [])));

        public Task<ReadAnswer<ListSchemaRead>> ReadListSchemaAsync(WebLocation web, Guid listId, CancellationToken cancellationToken) =>
            Task.FromResult(ReadAnswer<ListSchemaRead>.Complete(new ListSchemaRead(
                scope.SiteUrl, scope.WebUrl, "Site Pages", "/sites/evict/SitePages", "DocumentLibrary", [], [], [], [])));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async IAsyncEnumerable<string> ToAsync(IEnumerable<string> items)
    {
        foreach (string item in items)
            yield return item;
        await Task.CompletedTask;
    }

    private sealed class FakeConn(string name, bool throwOnDispose = false) : IDisposable
    {
        internal string Name { get; } = name;
        internal bool Disposed { get; private set; }
        public void Dispose()
        {
            Disposed = true;
            if (throwOnDispose)
                throw new InvalidOperationException("Simulated dispose error");
        }
    }

    private sealed class MemoryReadStore : IReadStore
    {
        private readonly ConcurrentDictionary<string, byte[]> data = new(StringComparer.Ordinal);
        internal ICollection<string> Keys => data.Keys;
        public Task<bool> ContainsAsync(string identity, CancellationToken cancellationToken) =>
            Task.FromResult(data.ContainsKey(identity));
        public Task<byte[]?> TryReadAsync(string identity, CancellationToken cancellationToken) =>
            Task.FromResult(data.TryGetValue(identity, out byte[]? b) ? b : null);
        public Task KeepAsync(string identity, string read, AcquisitionStatus status, string? error, byte[] bytes, CancellationToken cancellationToken)
        {
            data[identity] = bytes;
            return Task.CompletedTask;
        }
    }

    private sealed class CountingJournal : ICollectionJournal
    {
        private readonly ConcurrentDictionary<string, CollectedObservation> rows = new(StringComparer.Ordinal);
        internal int SingleCalls;
        internal int BatchCalls;
        internal bool FailNextBatchWithCancel;
        internal int CommittedCount => rows.Count;

        public Task CommitAsync(CollectionRecord record, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref SingleCalls);
            if (record.Observation is { } obs)
                rows[obs.SourceIdentity] = obs;
            return Task.CompletedTask;
        }

        public Task CommitBatchAsync(IReadOnlyList<CollectionRecord> records, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref BatchCalls);
            if (FailNextBatchWithCancel)
            {
                FailNextBatchWithCancel = false;
                throw new OperationCanceledException("Simulated pause during flush");
            }

            foreach (CollectionRecord record in records)
            {
                if (record.Observation is { } obs)
                    rows[obs.SourceIdentity] = obs;
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<CollectedObservation>> ReadCommittedAsync(CancellationToken cancellationToken, bool metadataOnly = false) =>
            Task.FromResult<IReadOnlyList<CollectedObservation>>(rows.Values.ToArray());

        public Task<CollectedObservation> ReadAsync(Guid observationId, CancellationToken cancellationToken) =>
            Task.FromResult(rows.Values.Single(o => o.ObservationId == observationId));

        public Task<bool> ContainsIdentityAsync(string sourceIdentity, CancellationToken cancellationToken) =>
            Task.FromResult(rows.ContainsKey(sourceIdentity));

        public Task<CollectedObservation?> TryReadByIdentityAsync(string sourceIdentity, CancellationToken cancellationToken) =>
            Task.FromResult(rows.TryGetValue(sourceIdentity, out CollectedObservation? obs) ? obs : null);

        public async IAsyncEnumerable<CollectedObservation> ReadByPrefixAsync(
            string identityPrefix,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (CollectedObservation obs in rows.Values.Where(o => o.SourceIdentity.StartsWith(identityPrefix, StringComparison.Ordinal)))
                yield return obs;
            await Task.CompletedTask;
        }

        public async IAsyncEnumerable<ObservationHeader> StreamHeadersAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (CollectedObservation obs in rows.Values)
                yield return new ObservationHeader(obs.ObservationId, obs.SourceIdentity, obs.AcquisitionStatus, "Read");
            await Task.CompletedTask;
        }
    }

    private sealed class ThrowingSharePointReads(Func<Exception> createError) : ISharePointReads
    {
        public Task<string?> WebOfPageAsync(string host, string path, CancellationToken cancellationToken) =>
            Task.FromResult<string?>("https://" + host + "/sites/a");
        public Task<ReadAnswer<PageRead>> ReadPageAsync(string host, string path, CancellationToken cancellationToken) =>
            throw createError();
        public Task<ReadAnswer<FileRead>> ReadFileAsync(string host, string path, bool text, CancellationToken cancellationToken) =>
            throw createError();
        public Task<ReadAnswer<WebRead>> ReadWebAsync(WebLocation web, CancellationToken cancellationToken) =>
            throw createError();
        public Task<ReadAnswer<SiteCollectionRead>> ReadSiteCollectionAsync(string siteUrl, CancellationToken cancellationToken) =>
            throw createError();
        public Task<ReadAnswer<ListSchemaRead>> ReadListSchemaAsync(WebLocation web, Guid listId, CancellationToken cancellationToken) =>
            throw createError();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MultiSiteFake : ISharePointReads
    {
        private readonly Dictionary<string, PageScope> webScopes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Guid, string> siteTitles = new();
        private readonly ConcurrentDictionary<string, int> activePerWeb = new(StringComparer.OrdinalIgnoreCase);
        internal readonly ConcurrentDictionary<string, int> MaxConcurrentPerWeb = new(StringComparer.OrdinalIgnoreCase);
        internal readonly List<string> AllPageUrls = [];
        internal int SiteReads;
        internal int WebReads;
        internal int MasterReads;
        internal int PageReads;

        internal MultiSiteFake(int siteCount, int websPerSite, int pagesPerWeb)
        {
            for (int s = 0; s < siteCount; s++)
            {
                Guid siteId = new($"10000000-0000-4000-8000-{s:000000000000}");
                string sitePath = $"/sites/s{s:D2}";
                string siteUrl = "https://contoso.sharepoint.com" + sitePath;
                string master = sitePath + "/_catalogs/masterpage/seattle.master";
                siteTitles[siteId] = $"Site {s:D2}";

                for (int w = 0; w < websPerSite; w++)
                {
                    Guid webId = new($"20000000-{s:0000}-4000-8000-{w:000000000000}");
                    Guid libId = new($"30000000-{s:0000}-4000-8000-{w:000000000000}");
                    string webRel = w == 0 ? "/" : $"/sub{w}";
                    string webPath = w == 0 ? sitePath : sitePath + webRel;
                    string fullWebUrl = "https://contoso.sharepoint.com" + webPath;
                    PageScope scope = new(
                        "contoso.sharepoint.com",
                        siteUrl,
                        sitePath,
                        siteId,
                        webId,
                        webPath,
                        webRel,
                        libId,
                        master,
                        master);
                    webScopes[fullWebUrl] = scope;

                    for (int p = 0; p < pagesPerWeb; p++)
                        AllPageUrls.Add($"{fullWebUrl}/SitePages/Page{p:D2}.aspx");
                }
            }
        }

        private async Task<T> TrackWebAsync<T>(string fullWebUrl, Func<Task<T>> work)
        {
            int active = activePerWeb.AddOrUpdate(fullWebUrl, 1, (_, c) => c + 1);
            MaxConcurrentPerWeb.AddOrUpdate(fullWebUrl, active, (_, prev) => Math.Max(prev, active));
            try
            {
                await Task.Yield();
                return await work();
            }
            finally
            {
                activePerWeb.AddOrUpdate(fullWebUrl, 0, (_, c) => c - 1);
            }
        }

        private PageScope ScopeForPath(string path)
        {
            string? match = webScopes.Keys
                .OrderByDescending(u => u.Length)
                .FirstOrDefault(u =>
                {
                    string wp = webScopes[u].WebPath;
                    return path.StartsWith(wp + "/", StringComparison.OrdinalIgnoreCase);
                });
            return match is not null ? webScopes[match] : throw new InvalidOperationException($"Unknown path {path}");
        }

        public Task<string?> WebOfPageAsync(string host, string path, CancellationToken cancellationToken)
        {
            PageScope s = ScopeForPath(path);
            return Task.FromResult<string?>("https://" + host + s.WebPath);
        }

        public Task<ReadAnswer<PageRead>> ReadPageAsync(string host, string path, CancellationToken cancellationToken)
        {
            PageScope s = ScopeForPath(path);
            string fullWeb = "https://" + host + s.WebPath;
            return TrackWebAsync(fullWeb, () =>
            {
                Interlocked.Increment(ref PageReads);
                string hubLink = path.EndsWith("Page00.aspx", StringComparison.OrdinalIgnoreCase)
                    ? ""
                    : "<a href=\"Page00.aspx\">Hub</a>";
                string markup = "<%@ Page MasterPageFile=\"~masterurl/default.master\" %>\n" + hubLink;
                PageRead read = new(
                    s,
                    "WikiPage",
                    "Site Pages",
                    markup,
                    new Dictionary<string, string>(),
                    [])
                {
                    CustomizedPageStatus = "None",
                    Length = markup.Length,
                    Sha256 = "sha"
                };
                return Task.FromResult(ReadAnswer<PageRead>.Complete(read));
            });
        }

        public Task<ReadAnswer<FileRead>> ReadFileAsync(string host, string path, bool text, CancellationToken cancellationToken)
        {
            PageScope s = ScopeForPath(path);
            string fullWeb = "https://" + host + s.WebPath;
            return TrackWebAsync(fullWeb, () =>
            {
                if (path.EndsWith(".master", StringComparison.OrdinalIgnoreCase))
                    Interlocked.Increment(ref MasterReads);
                FileRead read = new(
                    text ? "<%@ Master language=\"C#\" %>" : null,
                    128,
                    text ? "sha-m" : null,
                    "Uncustomized")
                {
                    SiteUrl = s.SiteUrl,
                    WebUrl = s.WebUrl,
                    Location = "Master Page Gallery"
                };
                return Task.FromResult(ReadAnswer<FileRead>.Complete(read));
            });
        }

        public Task<ReadAnswer<WebRead>> ReadWebAsync(WebLocation web, CancellationToken cancellationToken)
        {
            string fullWeb = SharePointAnswers.WebAddress(web);
            PageScope s = webScopes[fullWeb];
            return TrackWebAsync(fullWeb, () =>
            {
                Interlocked.Increment(ref WebReads);
                WebRead read = new(
                    s.SiteId,
                    s.WebId,
                    s.SiteUrl,
                    s.WebUrl,
                    "Web " + s.WebPath,
                    "STS#0",
                    new Dictionary<string, string> { ["MasterUrl"] = s.MasterUrl! },
                    [],
                    [],
                    [new ListEntry(s.LibraryId!.Value, "Site Pages", s.WebPath + "/SitePages")]);
                return Task.FromResult(ReadAnswer<WebRead>.Complete(read));
            });
        }

        public Task<ReadAnswer<SiteCollectionRead>> ReadSiteCollectionAsync(string siteUrl, CancellationToken cancellationToken)
        {
            string key = siteUrl.TrimEnd('/');
            PageScope s = webScopes[key];
            return TrackWebAsync(key, () =>
            {
                Interlocked.Increment(ref SiteReads);
                return Task.FromResult(ReadAnswer<SiteCollectionRead>.Complete(
                    new SiteCollectionRead(s.SiteUrl, siteTitles[s.SiteId], [], [])));
            });
        }

        public Task<ReadAnswer<ListSchemaRead>> ReadListSchemaAsync(WebLocation web, Guid listId, CancellationToken cancellationToken)
        {
            string fullWeb = SharePointAnswers.WebAddress(web);
            PageScope s = webScopes[fullWeb];
            return TrackWebAsync(fullWeb, () => Task.FromResult(ReadAnswer<ListSchemaRead>.Complete(
                new ListSchemaRead(s.SiteUrl, s.WebUrl, "Site Pages", s.WebPath + "/SitePages", "DocumentLibrary", [], [], [], []))));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
