#nullable enable
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.ClassicPages;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Orchestration;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;
using PnP.Scanning.Core.Tests.Pipeline;
using Xunit;
using static PnP.Scanning.Core.Tests.PageDependencies.PageAnalysisSamples;
using static PnP.Scanning.Core.Tests.PageDependencies.SharePointFake;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>
/// Proves page analysis collection through the real coordinator and store, with a synthetic SharePoint: the run seals
/// a snapshot that replays the walk, a shared file is read once, denied and missing reads are kept with their state, a
/// paused run resumes from what it kept, and the pages of one web are read in turn.
/// </summary>
[Trait("Category", "Pipeline")]
public sealed class PageAnalysisCollectionTests
{
    /// <summary>
    /// A run keeps the page list and one answer per read, and seals the snapshot. The sealed snapshot alone replays the
    /// walk, which gives the graph a walk straight over SharePoint's answers gives. The run is a Classic assessment.
    /// </summary>
    [Fact]
    public async Task A_run_seals_a_snapshot_that_replays_the_walk()
    {
        using StoreCase data = new("page-analysis-run");
        SharePointFake sharePoint = Site();
        string pagesFile = PagesFile(data, Home, NewsHome, About);
        PipelineCoordinator coordinator = Coordinator(data.Store, sharePoint);

        PhaseReply ticket = await coordinator.CollectAsync(Collect(pagesFile));
        Guid id = Guid.Parse(ticket.AssessmentId);
        Assert.Equal(ScanStatus.Finished, await coordinator.WaitForCompletionAsync(id));

        using (ScanContext db = data.Store.CreateContext(id, readOnly: true))
        {
            Assert.True((await db.SourceSnapshots.SingleAsync()).IsSealed);
            List<string> identities = await db.SourceObservations.Select(row => row.SourceIdentity).ToListAsync();
            Assert.Contains(PageList.Identity, identities);
            Assert.Equal(sharePoint.Reads.Count + 1, identities.Count);
            Assert.Equal(Mode.Classic.ToString(), (await db.Scans.SingleAsync()).CLIMode);
        }

        Assert.All(sharePoint.Reads.Values, count => Assert.Equal(1, count));
        Assert.Equal(1, sharePoint.Disposed);
        Assert.Equal(Mode.Classic.ToString(), (await coordinator.ListAsync(new ListRequest())).Status.Single().Mode);

        ISnapshotReader snapshot = data.Store.SnapshotReader(id, Guid.Parse(ticket.SnapshotId));
        try
        {
            await snapshot.OpenAsync(default);
            SealedReadStore store = new(snapshot);
            PageList list = CollectionJson.Read<PageList>(await store.TryReadAsync(PageList.Identity, default));
            Assert.Equal(new[] { Url(Home), Url(NewsHome), Url(About) }, list.Pages);

            DependencyGraph replayed = await new DependencyWalk(new SnapshotSource(store)).RunAsync(list.Pages, default);
            DependencyGraph direct = await new DependencyWalk(sharePoint.Direct).RunAsync(list.Pages, default);
            AssertSame(direct, replayed);
            Assert.Equal(ReadState.Missing, replayed.Pages.Single(page => page.PageKey == Key(About)).ReadState);
        }
        finally
        {
            (snapshot as IDisposable)?.Dispose();
        }
    }

    /// <summary>The master page both webs' pages use is read once and kept once; so is the site collection.</summary>
    [Fact]
    public async Task A_file_shared_by_pages_of_two_webs_is_read_and_kept_once()
    {
        using StoreCase data = new("page-analysis-shared");
        SharePointFake sharePoint = Site();
        Guid id = await CollectAsync(data, sharePoint, Home, NewsHome);

        Assert.Equal(1, sharePoint.Reads["FileText|" + Master]);
        Assert.Equal(1, sharePoint.Reads["SiteCollection|" + SiteUrl]);
        using ScanContext db = data.Store.CreateContext(id, readOnly: true);
        string master = SnapshotSource.Identity(ReadAs.FileText, Key(Master));
        Assert.Equal(1, await db.SourceObservations.CountAsync(row => row.SourceIdentity == master));
        Assert.Equal(1, await db.SourceObservations.CountAsync(row => row.SourceIdentity.StartsWith("SiteCollection|")));
    }

    /// <summary>
    /// A denied file is kept as Denied with its reason, and counts as a read issue; a missing file and a missing page are
    /// kept as Missing, and count as complete reads.
    /// </summary>
    [Fact]
    public async Task Denied_and_missing_reads_are_kept_with_their_state()
    {
        using StoreCase data = new("page-analysis-states");
        SharePointFake sharePoint = new SharePointFake()
            .Page(Home, WikiPage)
            .Text(Master, MasterMarkup)
            .FactsState(Css, ReadState.Denied, "403 FORBIDDEN");
        Guid id = await CollectAsync(data, sharePoint, Home, About);

        using ScanContext db = data.Store.CreateContext(id, readOnly: true);
        async Task<(ReadState, AcquisitionStatus, string?)> KeptAsync(ReadAs read, string path)
        {
            string identity = SnapshotSource.Identity(read, Key(path));
            SourceObservationRow kept = await db.SourceObservations.SingleAsync(row => row.SourceIdentity == identity);
            return (CollectionJson.Read<StoredRead>(kept.RawBytes).State, kept.AcquisitionStatus, kept.AcquisitionError);
        }

        Assert.Equal((ReadState.Denied, AcquisitionStatus.Denied, "403 FORBIDDEN"), await KeptAsync(ReadAs.FileFacts, Css));
        Assert.Equal((ReadState.Missing, AcquisitionStatus.Complete, (string?)null), await KeptAsync(ReadAs.FileFacts, Logo));
        Assert.Equal((ReadState.Missing, AcquisitionStatus.Complete, (string?)null), await KeptAsync(ReadAs.Page, About));
        PhaseRunRow run = await db.PhaseRuns.SingleAsync();
        Assert.Equal(1, run.ErrorCount);
    }

    /// <summary>
    /// A run paused while it waits for SharePoint resumes from what it kept: nothing kept is read again, the read that
    /// was waiting is read once more, the page list is the one kept at the start although the file changed, and the
    /// snapshot ends with one answer per read.
    /// </summary>
    [Fact]
    public async Task A_paused_run_resumes_from_what_it_kept()
    {
        using StoreCase data = new("page-analysis-restart");
        SharePointFake sharePoint = Site();
        string held = "FileText|" + Master;
        sharePoint.HoldAt = held;
        string pagesFile = PagesFile(data, Home, NewsHome);
        PipelineCoordinator coordinator = Coordinator(data.Store, sharePoint);

        PhaseReply ticket = await coordinator.CollectAsync(Collect(pagesFile));
        Guid id = Guid.Parse(ticket.AssessmentId);
        await sharePoint.Held.Task.WaitAsync(TimeSpan.FromSeconds(20));
        File.AppendAllLines(pagesFile, new[] { Url(About) });
        await coordinator.PauseAsync(id, false);
        Assert.Equal(ScanStatus.Paused, await coordinator.WaitForCompletionAsync(id));
        Dictionary<string, int> before = new(sharePoint.Reads, StringComparer.OrdinalIgnoreCase);
        using (ScanContext db = data.Store.CreateContext(id, readOnly: true))
        {
            Assert.False((await db.SourceSnapshots.SingleAsync()).IsSealed);
            Assert.Equal(before.Count, await db.SourceObservations.CountAsync());
        }

        sharePoint.Release();
        PipelineCoordinator resumed = Coordinator(new PipelineStore(data.DirectoryPath), sharePoint);
        await resumed.RestartAsync(id);
        Assert.Equal(ScanStatus.Finished, await resumed.WaitForCompletionAsync(id));

        foreach ((string read, int count) in before)
            Assert.Equal(string.Equals(read, held, StringComparison.OrdinalIgnoreCase) ? count + 1 : count, sharePoint.Reads[read]);
        Assert.False(sharePoint.Reads.TryGetValue("Page|" + About, out _));
        using (ScanContext db = data.Store.CreateContext(id, readOnly: true))
        {
            Assert.True((await db.SourceSnapshots.SingleAsync()).IsSealed);
            Assert.Equal(sharePoint.Reads.Count + 1, await db.SourceObservations.CountAsync());
        }
    }

    /// <summary>
    /// The pages of one web are read in turn and the webs at once: the first page of each web is answered only while
    /// the other is being read, and no web ever has two reads at a time.
    /// </summary>
    [Fact]
    public async Task Pages_of_one_web_are_read_in_turn_and_webs_at_once()
    {
        using StoreCase data = new("page-analysis-webs");
        SharePointFake sharePoint = Site().Page(About, WikiPage).Page(NewsAbout, WikiPage);
        sharePoint.MeetAt.Add("Page|" + About);
        sharePoint.MeetAt.Add("Page|" + NewsAbout);
        Guid id = await CollectAsync(data, sharePoint, Home, About, NewsHome, NewsAbout);

        Assert.Equal(1, sharePoint.MostAtOnce["/"]);
        Assert.Equal(1, sharePoint.MostAtOnce["/news"]);
        using ScanContext db = data.Store.CreateContext(id, readOnly: true);
        List<SourceObservationRow> pages = await db.SourceObservations
            .Where(row => row.SourceIdentity.StartsWith("Page|"))
            .ToListAsync();
        Assert.Equal(4, pages.Count);
        Assert.All(pages, row => Assert.Equal(ReadState.Complete, CollectionJson.Read<StoredRead>(row.RawBytes).State));
    }

    /// <summary>
    /// A start request is checked before anything is created or read: page analysis alone, with a page list file that
    /// exists and without a sites list.
    /// </summary>
    [Fact]
    public async Task Options_are_checked_before_anything_is_read()
    {
        using StoreCase data = new("page-analysis-options");
        string pagesFile = PagesFile(data, Home);
        StartRequest valid = Options(pagesFile);
        PageAnalysisModule.ValidateOptions(valid);
        Assert.True(PageAnalysisModule.Handles(valid));

        StartRequest With(Action<StartRequest> change)
        {
            StartRequest request = valid.Clone();
            change(request);
            return request;
        }

        Assert.Throws<ArgumentException>(() => PageAnalysisModule.ValidateOptions(With(request =>
            request.Properties.Add(new PropertyRequest { Property = "Pages", Type = "bool", Value = "True" }))));
        Assert.Throws<ArgumentException>(() => PageAnalysisModule.ValidateOptions(With(request =>
            request.SitesList = SiteUrl)));
        Assert.Throws<ArgumentException>(() => PageAnalysisModule.ValidateOptions(With(request =>
            request.Properties.Single(property => property.Property == PageAnalysisModule.PagesFileProperty).Value =
                pagesFile + ".missing")));
        Assert.Throws<ArgumentException>(() => PageAnalysisModule.ValidateOptions(With(request =>
            request.Mode = Mode.Workflow.ToString())));
        Assert.False(PageAnalysisModule.Handles(With(request => request.Properties.RemoveAt(0))));

        PipelineCoordinator coordinator = Coordinator(data.Store, new SharePointFake());
        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.CollectAsync(Collect(pagesFile + ".missing")));
        Assert.Empty(data.Store.AssessmentsOnDisk());
    }

    /// <summary>The page analysis registry joins the Classic Pages one without touching it; a module key is registered once.</summary>
    [Fact]
    public void Registries_join_and_keep_module_keys_apart()
    {
        ModuleRegistry joined = ClassicPageModule.Registry().Including(Registry(new SharePointFake()));

        Assert.Equal(ClassicPageModule.InputVersion, joined.GetCollector(ClassicPageModule.Key).InputVersion);
        Assert.Equal(ClassicPageModule.RuleVersion, joined.GetAnalyzer(ClassicPageModule.Key).RuleVersion);
        Assert.Equal(PageAnalysisModule.InputVersion, joined.GetCollector(PageAnalysisModule.Key).InputVersion);
        Assert.Throws<ArgumentException>(() => joined.Including(Registry(new SharePointFake())));
    }

    /// <summary>The input version carries the version of the reference patterns, which decide what is read.</summary>
    [Fact]
    public void The_input_version_carries_the_pattern_version()
    {
        Assert.Equal(PageAnalysisModule.InputVersion, $"page-dependencies-v{ReferencePatterns.Embedded.Version}");
    }

    private static ModuleRegistry Registry(SharePointFake sharePoint) =>
        PageAnalysisModule.Registry((_, _) => Task.FromResult<ISharePointReads>(sharePoint));

    private static PipelineCoordinator Coordinator(PipelineStore store, SharePointFake sharePoint) =>
        new(store, Registry(sharePoint), new ForbiddenOnlineEnvironment());

    private static StartRequest Options(string pagesFile) =>
        new()
        {
            Mode = Mode.Classic.ToString(),
            Threads = 4,
            Environment = "Production",
            AuthMode = "Device",
            Tenant = Host,
            TenantId = "11111111-1111-1111-1111-111111111111",
            ApplicationId = "22222222-2222-2222-2222-222222222222",
            Properties =
            {
                new PropertyRequest { Property = PageAnalysisModule.Component, Type = "bool", Value = "True" },
                new PropertyRequest { Property = PageAnalysisModule.PagesFileProperty, Type = "string", Value = pagesFile },
            },
        };

    internal static CollectRequest Collect(string pagesFile) =>
        new() { Module = PageAnalysisModule.Key, ParametersJson = VersionedJson.Empty.Json, CollectionOptions = Options(pagesFile) };

    internal static string PagesFile(StoreCase data, params string[] paths)
    {
        string file = Path.Combine(data.DirectoryPath, "pages.txt");
        File.WriteAllLines(file, new[] { "# listed pages" }.Concat(paths.Select(Url)));
        return file;
    }

    private static async Task<Guid> CollectAsync(StoreCase data, SharePointFake sharePoint, params string[] paths)
    {
        PipelineCoordinator coordinator = Coordinator(data.Store, sharePoint);
        PhaseReply ticket = await coordinator.CollectAsync(Collect(PagesFile(data, paths)));
        Guid id = Guid.Parse(ticket.AssessmentId);
        Assert.Equal(ScanStatus.Finished, await coordinator.WaitForCompletionAsync(id));
        return id;
    }
}
