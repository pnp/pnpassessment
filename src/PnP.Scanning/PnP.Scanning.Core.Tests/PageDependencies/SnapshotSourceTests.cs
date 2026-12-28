#nullable enable
using System.IO.Compression;
using System.Text;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using Xunit;
using static PnP.Scanning.Core.Tests.PageDependencies.SharePointFake;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>Pages and files of the synthetic site that page analysis tests share.</summary>
internal static class PageAnalysisSamples
{
    internal const string Home = SitePath + "/SitePages/Home.aspx";
    internal const string About = SitePath + "/SitePages/About.aspx";
    internal const string NewsHome = NewsPath + "/SitePages/Home.aspx";
    internal const string NewsAbout = NewsPath + "/SitePages/About.aspx";
    internal const string Master = Gallery + "/seattle.master";
    internal const string Css = SitePath + "/Style Library/brand.css";
    internal const string Logo = SitePath + "/SiteAssets/logo.png";
    internal const string Intro = SitePath + "/SiteAssets/intro.html";

    internal const string WikiPage =
        "<%@ Page Inherits=\"Microsoft.SharePoint.WebPartPages.WikiEditPage,Microsoft.SharePoint\" MasterPageFile=\"~masterurl/default.master\" %>\n" +
        "<SharePoint:EmbeddedFormField FieldName=\"WikiField\" runat=\"server\" />";

    internal const string MasterMarkup =
        "<%@ Master language=\"C#\" %>\n" +
        "<link rel=\"stylesheet\" href=\"/sites/marketing/Style Library/brand.css\" />\n" +
        "<img src=\"/sites/marketing/SiteAssets/logo.png\" alt=\"\" />";

    /// <summary>
    /// A home page in each web on the same master page. The root home page has a Content Editor web part whose content
    /// link is named in lower case, the way an export can write it.
    /// </summary>
    internal static SharePointFake Site() =>
        new SharePointFake()
            .Page(Home, WikiPage, webParts: [ContentEditor()])
            .Page(NewsHome, WikiPage)
            .Text(Master, MasterMarkup)
            .Text(Intro, "<div><img src=\"/sites/marketing/SiteAssets/logo.png\" alt=\"\" /></div>")
            .Facts(Css)
            .Facts(Logo);

    /// <summary>The Content Editor web part of the root home page.</summary>
    internal static WebPartRead ContentEditor() =>
        new(
            new Guid("aaaaaaaa-0000-4000-8000-000000000001"),
            "Microsoft.SharePoint.WebPartPages.ContentEditorWebPart",
            "Intro",
            Values(("contentlink", Intro)));

    /// <summary>Two walks gave the same graph.</summary>
    internal static void AssertSame(DependencyGraph expected, DependencyGraph actual)
    {
        Assert.Equal(expected.Pages, actual.Pages);
        Assert.Equal(expected.Dependencies, actual.Dependencies);
        Assert.Equal(expected.References, actual.References);
        Assert.Equal(expected.PageDependencies, actual.PageDependencies);
        Assert.Equal(expected.PatternVersion, actual.PatternVersion);
    }
}

/// <summary>Proves that the snapshot source keeps every answer once and that what it keeps replays the walk.</summary>
public sealed class SnapshotSourceTests
{
    private static readonly string[] Pages = [Url(PageAnalysisSamples.Home), Url(PageAnalysisSamples.NewsHome)];

    /// <summary>
    /// Each read is made once and kept. The walk over kept answers gives the graph a walk straight over SharePoint's
    /// answers gives, and the kept answers alone replay it without SharePoint.
    /// </summary>
    [Fact]
    public async Task Answers_are_kept_once_and_replay_the_walk()
    {
        SharePointFake sharePoint = PageAnalysisSamples.Site();
        MemoryReadStore store = new();

        DependencyGraph kept = await new DependencyWalk(new SnapshotSource(store, sharePoint)).RunAsync(Pages, default);
        DependencyGraph direct = await new DependencyWalk(sharePoint.Direct).RunAsync(Pages, default);
        DependencyGraph replayed = await new DependencyWalk(new SnapshotSource(store)).RunAsync(Pages, default);

        PageAnalysisSamples.AssertSame(direct, kept);
        PageAnalysisSamples.AssertSame(direct, replayed);
        Assert.All(sharePoint.Reads.Values, count => Assert.Equal(1, count));
        Assert.Equal(sharePoint.Reads.Count, store.Kept.Count);

        // The content link, named in lower case, still matched its pattern after the answer was kept.
        Dependency intro = Assert.Single(kept.Dependencies, dependency => dependency.Key == Key(PageAnalysisSamples.Intro));
        Assert.Equal(ReadState.Complete, intro.ReadState);
        Assert.Equal(1, sharePoint.Reads["FileText|" + PageAnalysisSamples.Intro]);
    }

    /// <summary>The identity of an answer is the read and the key, so a file's facts and its text are two answers.</summary>
    [Fact]
    public async Task Facts_and_text_of_one_file_are_two_answers()
    {
        SharePointFake sharePoint = PageAnalysisSamples.Site().Facts(PageAnalysisSamples.Intro, 52);
        MemoryReadStore store = new();
        SnapshotSource source = new(store, sharePoint);

        DependencyContent facts = await source.ReadAsync(Key(PageAnalysisSamples.Intro), ReadAs.FileFacts, default);
        DependencyContent text = await source.ReadAsync(Key(PageAnalysisSamples.Intro), ReadAs.FileText, default);

        Assert.Null(facts.Markup);
        Assert.NotNull(text.Markup);
        Assert.Equal(
            new[]
            {
                "FileFacts|file:contoso.sharepoint.com/sites/marketing/siteassets/intro.html",
                "FileText|file:contoso.sharepoint.com/sites/marketing/siteassets/intro.html"
            },
            store.Kept.Keys.Order(StringComparer.Ordinal));
        Assert.All(store.Kept.Values, kept => Assert.Equal(AcquisitionStatus.Complete, kept.Status));
    }

    /// <summary>
    /// A web, list or site collection is found through a listed page that was read in it. Before that page is read,
    /// its web cannot be read, and the answer says so.
    /// </summary>
    [Fact]
    public async Task Webs_lists_and_site_collections_are_found_through_the_pages_read()
    {
        SharePointFake sharePoint = PageAnalysisSamples.Site();
        SnapshotSource source = new(new MemoryReadStore(), sharePoint);

        StoredRead early = await source.AnswerAsync(NewsScope.WebKey, ReadAs.Web, default);
        Assert.Equal(ReadState.Failed, early.State);
        Assert.Contains("No listed page", early.Error);

        await source.ReadAsync(Key(PageAnalysisSamples.Home), ReadAs.Page, default);
        Assert.Equal("Marketing", (await source.AnswerAsync(RootScope.WebKey, ReadAs.Web, default)).Web?.Title);
        Assert.Equal("Site Pages", (await source.AnswerAsync(RootScope.LibraryKey!.Value, ReadAs.ListSchema, default)).ListSchema?.Title);
        Assert.Equal(SiteUrl, (await source.AnswerAsync(RootScope.SiteKey, ReadAs.SiteCollection, default)).SiteCollection?.SiteUrl);
        Assert.Equal(1, sharePoint.Reads[$"Web|{SiteUrl}/"]);
        Assert.False(sharePoint.Reads.TryGetValue($"Web|{SiteUrl}/news", out _));
    }

    /// <summary>
    /// Denied, missing, too large and failed reads are answers, kept with their state and reason; an exception from
    /// SharePoint is one too. A read state is kept by name.
    /// </summary>
    [Fact]
    public async Task Failures_are_kept_as_answers()
    {
        SharePointFake sharePoint = new SharePointFake()
            .FactsState(PageAnalysisSamples.Css, ReadState.Denied, "403 FORBIDDEN")
            .FactsState(PageAnalysisSamples.Intro, ReadState.TooLarge, "Larger than 4 MiB")
            .FactsThrow(PageAnalysisSamples.Logo, new UnauthorizedAccessException("Access denied."))
            .FactsThrow(PageAnalysisSamples.Master, new InvalidOperationException("The connection closed."));
        MemoryReadStore store = new();
        SnapshotSource source = new(store, sharePoint);

        async Task<(ReadState, AcquisitionStatus, string?)> AnswerAsync(string path)
        {
            StoredRead read = await source.AnswerAsync(Key(path), ReadAs.FileFacts, default);
            var kept = store.Kept[SnapshotSource.Identity(ReadAs.FileFacts, Key(path))];
            Assert.Equal(read.Error, kept.Error);
            return (read.State, kept.Status, read.Error);
        }

        Assert.Equal((ReadState.Denied, AcquisitionStatus.Denied, "403 FORBIDDEN"), await AnswerAsync(PageAnalysisSamples.Css));
        Assert.Equal(
            (ReadState.TooLarge, AcquisitionStatus.Partial, "Larger than 4 MiB"),
            await AnswerAsync(PageAnalysisSamples.Intro));
        Assert.Equal(
            (ReadState.Denied, AcquisitionStatus.Denied, "UnauthorizedAccessException: Access denied."),
            await AnswerAsync(PageAnalysisSamples.Logo));
        Assert.Equal(
            (ReadState.Failed, AcquisitionStatus.Failed, "InvalidOperationException: The connection closed."),
            await AnswerAsync(PageAnalysisSamples.Master));
        Assert.Equal(
            (ReadState.Missing, AcquisitionStatus.Complete, (string?)null),
            await AnswerAsync(SitePath + "/SiteAssets/gone.png"));

        byte[] bytes = store.Kept[SnapshotSource.Identity(ReadAs.FileFacts, Key(PageAnalysisSamples.Intro))].Bytes;
        using GZipStream unzip = new(new MemoryStream(bytes), CompressionMode.Decompress);
        using StreamReader text = new(unzip, Encoding.UTF8);
        Assert.Contains("\"State\":\"TooLarge\"", text.ReadToEnd());
    }

    /// <summary>A read cancelled before SharePoint answered is not kept, so a restart reads it again.</summary>
    [Fact]
    public async Task A_cancelled_read_is_not_kept()
    {
        SharePointFake sharePoint = PageAnalysisSamples.Site();
        sharePoint.HoldAt = "FileFacts|" + PageAnalysisSamples.Css;
        MemoryReadStore store = new();
        using CancellationTokenSource stop = new();

        Task<DependencyContent> read = new SnapshotSource(store, sharePoint)
            .ReadAsync(Key(PageAnalysisSamples.Css), ReadAs.FileFacts, stop.Token);
        await sharePoint.Held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.Empty(store.Kept);
    }

    /// <summary>
    /// A read that completes (Complete or Missing) right as cancellation arrives is kept before AnswerAsync unwinds so
    /// completed network work is never lost or orphaned behind an unwinding collection.
    /// </summary>
    [Theory]
    [InlineData("Complete")]
    [InlineData("Missing")]
    public async Task A_read_that_completes_as_cancellation_arrives_is_kept(string stateName)
    {
        ReadState state = Enum.Parse<ReadState>(stateName);
        MemoryReadStore store = new();
        using CancellationTokenSource stop = new();
        ReadAnswer<FileRead> answer = state == ReadState.Complete
            ? ReadAnswer<FileRead>.Complete(new FileRead(null, 42, null, "None"))
            : ReadAnswer<FileRead>.Without(ReadState.Missing);
        CancelMidReadFake sharePoint = new(stop, answer);
        SnapshotSource source = new(store, sharePoint);
        string identity = SnapshotSource.Identity(ReadAs.FileFacts, Key(PageAnalysisSamples.Css));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            source.AnswerAsync(Key(PageAnalysisSamples.Css), ReadAs.FileFacts, stop.Token));

        Assert.True(store.Kept.TryGetValue(identity, out var kept));
        Assert.Equal(AcquisitionStatus.Complete, kept.Status);
        Assert.Equal(state, CollectionJson.Read<StoredRead>(kept.Bytes).State);
    }

    /// <summary>
    /// A non-complete read (Failed, Denied, or TooLarge) returning after cancellation was requested is not kept, so
    /// cancellation-induced failures never permanently poison the snapshot.
    /// </summary>
    [Theory]
    [InlineData("Failed")]
    [InlineData("Denied")]
    [InlineData("TooLarge")]
    public async Task A_non_complete_read_as_cancellation_arrives_is_not_kept(string stateName)
    {
        ReadState state = Enum.Parse<ReadState>(stateName);
        MemoryReadStore store = new();
        using CancellationTokenSource stop = new();
        CancelMidReadFake sharePoint = new(stop, ReadAnswer<FileRead>.Without(state, "raced with cancel"));
        SnapshotSource source = new(store, sharePoint);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            source.AnswerAsync(Key(PageAnalysisSamples.Css), ReadAs.FileFacts, stop.Token));

        Assert.Empty(store.Kept);
    }

    /// <summary>
    /// When a read completes as cancellation arrives and reaches the journal batch threshold, KeepAsync buffers it
    /// without starting an uncancellable mid-worker commit; the unwinding FlushAsync(CancellationToken.None) persists it.
    /// </summary>
    [Fact]
    public async Task A_completed_read_on_cancellation_buffers_without_flushing_until_unwinding_flush()
    {
        RecordingJournal journal = new();
        JournalReadStore store = new(journal, Guid.NewGuid(), maxBatchCount: 1);
        using CancellationTokenSource stop = new();
        CancelMidReadFake sharePoint = new(stop, ReadAnswer<FileRead>.Complete(new FileRead(null, 42, null, "None")));
        SnapshotSource source = new(store, sharePoint);
        string identity = SnapshotSource.Identity(ReadAs.FileFacts, Key(PageAnalysisSamples.Css));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            source.AnswerAsync(Key(PageAnalysisSamples.Css), ReadAs.FileFacts, stop.Token));

        Assert.Equal(0, journal.BatchCalls);
        Assert.True(await store.ContainsAsync(identity, CancellationToken.None));

        await store.FlushAsync(CancellationToken.None);
        Assert.Equal(1, journal.BatchCalls);
        Assert.Equal(1, journal.CommittedCount);
    }

    /// <summary>Without SharePoint, a read the snapshot does not hold is Failed, and nothing is kept.</summary>
    [Fact]
    public async Task Without_SharePoint_a_read_the_snapshot_does_not_hold_is_failed()
    {
        MemoryReadStore store = new();

        DependencyContent content = await new SnapshotSource(store).ReadAsync(Key(PageAnalysisSamples.Css), ReadAs.FileFacts, default);

        Assert.Equal(ReadState.Failed, content.State);
        Assert.Empty(store.Kept);
    }

    /// <summary>How the pipeline counts each read state. A missing file was read completely.</summary>
    [Theory]
    [InlineData("Complete", "Complete")]
    [InlineData("Missing", "Complete")]
    [InlineData("Denied", "Denied")]
    [InlineData("TooLarge", "Partial")]
    [InlineData("Failed", "Failed")]
    [InlineData("NotRequested", "NotAttempted")]
    public void Read_states_count_as_acquisition_statuses(string state, string status)
    {
        Assert.Equal(Enum.Parse<AcquisitionStatus>(status), SnapshotSource.Status(Enum.Parse<ReadState>(state)));
    }

    /// <summary>A kept answer decodes to what was kept, every read record included.</summary>
    [Fact]
    public void A_kept_answer_decodes_to_what_was_kept()
    {
        StoredRead answer = new(ReadState.TooLarge, "Larger than 4 MiB")
        {
            File = new FileRead(null, 5_000_000, null, "Uncustomized") { WebUrl = "/", Location = "Site Assets" }
        };

        StoredRead decoded = CollectionJson.Read<StoredRead>(CollectionJson.Bytes(answer));

        Assert.Equal(answer, decoded);
        Assert.Equal(ReadState.TooLarge, decoded.ToContent().State);
        Assert.Equal(5_000_000L, decoded.ToContent().Facts.Length);
    }

    private sealed class CancelMidReadFake(CancellationTokenSource stop, ReadAnswer<FileRead> answer) : ISharePointReads
    {
        public Task<string?> WebOfPageAsync(string host, string path, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(SiteUrl);

        public Task<ReadAnswer<PageRead>> ReadPageAsync(string host, string path, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async Task<ReadAnswer<FileRead>> ReadFileAsync(
            string host,
            string path,
            bool text,
            CancellationToken cancellationToken)
        {
            stop.Cancel();
            await Task.Delay(20, CancellationToken.None);
            return answer;
        }

        public Task<ReadAnswer<WebRead>> ReadWebAsync(WebLocation web, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReadAnswer<SiteCollectionRead>> ReadSiteCollectionAsync(string siteUrl, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ReadAnswer<ListSchemaRead>> ReadListSchemaAsync(WebLocation web, Guid listId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingJournal : ICollectionJournal
    {
        private readonly Dictionary<string, CollectedObservation> rows = new(StringComparer.Ordinal);
        internal int BatchCalls { get; private set; }
        internal int CommittedCount => rows.Count;

        public Task CommitAsync(CollectionRecord record, CancellationToken cancellationToken)
        {
            if (record.Observation is { } obs)
                rows[obs.SourceIdentity] = obs;
            return Task.CompletedTask;
        }

        public Task CommitBatchAsync(IReadOnlyList<CollectionRecord> records, CancellationToken cancellationToken)
        {
            BatchCalls++;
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
}
