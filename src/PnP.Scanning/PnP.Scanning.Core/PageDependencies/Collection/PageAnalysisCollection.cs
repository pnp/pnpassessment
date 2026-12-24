#nullable enable
using System.Diagnostics;
using System.Runtime.CompilerServices;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Services;

namespace PnP.Scanning.Core.PageDependencies.Collection;

/// <summary>
/// Collects what the listed pages are built from. It keeps the page list, reads the listed pages, then runs the walk,
/// which reads everything else. Every answer is kept in the snapshot as it arrives, so a restart reads only what was
/// not kept yet, and a shared dependency is read once however many pages use it.
/// </summary>
/// <param name="sharePoint">Opens the SharePoint reads of one collection run.</param>
internal sealed class PageAnalysisCollection(
    Func<CollectionContext, CancellationToken, Task<ISharePointReads>> sharePoint) : ICollectionModule
{
    /// <summary>The step that reads and keeps the page list.</summary>
    internal const string ReadingPageList = "Reading the page list";

    /// <summary>The step that reads the listed pages.</summary>
    internal const string ReadingPages = "Reading pages";

    /// <summary>The step that reads what the pages are built from.</summary>
    internal const string ReadingDependencies = "Reading page dependencies";

    /// <inheritdoc />
    public string ModuleKey => PageAnalysisModule.Key;

    /// <inheritdoc />
    public string InputVersion => PageAnalysisModule.InputVersion;

    /// <inheritdoc />
    public async IAsyncEnumerable<CollectionRecord> CollectAsync(
        CollectionContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Stopwatch time = Stopwatch.StartNew();
        Action<PhaseProgress>? report = context.Progress;
        report?.Invoke(new(ReadingPageList));
        IReadStore store = new JournalReadStore(
            context.Journal ?? throw new InvalidOperationException("Page analysis requires a collection journal."),
            context.AssessmentId);
        PageList list = await KeepPageListAsync(store, context.Options, cancellationToken);

        await using ISharePointReads reads = await sharePoint(context, cancellationToken);
        SnapshotSource source = new(store, reads);
        int pages = await ReadPagesAsync(list, store, source, reads, context.Options.Threads, report, cancellationToken);
        report?.Invoke(new(ReadingDependencies));
        DependencyGraph graph = await new DependencyWalk(source).RunAsync(list.Pages, cancellationToken);

        double seconds = time.Elapsed.TotalSeconds;
        Serilog.Log.Information(
            "Page analysis collected {Pages} listed pages and {Dependencies} dependencies in {Seconds:F1} s " +
            "({SecondsPerPage:F2} s per page): {Asked} reads of SharePoint kept, {Replayed} found already kept, " +
            "{Bytes} bytes kept",
            pages,
            graph.Dependencies.Count,
            seconds,
            seconds / pages,
            source.Asked,
            source.Replayed,
            source.BytesKept);
        yield return new(null, VersionedJson.From(new { stage = "PageDependenciesCollected" }));
    }

    // The page list is read from its file once and kept. A restart uses the kept list, whatever the file holds now.
    private static async Task<PageList> KeepPageListAsync(
        IReadStore store,
        StartRequest options,
        CancellationToken cancellationToken)
    {
        byte[]? bytes = await store.TryReadAsync(PageList.Identity, cancellationToken);
        if (bytes is null)
        {
            string path = PageAnalysisModule.PagesFile(options) ??
                          throw new InvalidOperationException("The start request gives no page list file.");
            bytes = CollectionJson.Bytes(PageList.Read(path) with { ReadAtUtc = DateTime.UtcNow });
            await store.KeepAsync(PageList.Identity, "PageList", AcquisitionStatus.Complete, null, bytes, cancellationToken);
        }

        return CollectionJson.Read<PageList>(bytes);
    }

    // The listed pages are read before the walk: the pages of one web in turn, so they share the web's connection, and
    // several webs at once. A page already kept is not read again. Returns the number of distinct listed pages.
    private static async Task<int> ReadPagesAsync(
        PageList list,
        IReadStore store,
        SnapshotSource source,
        ISharePointReads reads,
        int threads,
        Action<PhaseProgress>? report,
        CancellationToken cancellationToken)
    {
        List<PageAddress> pages = list.Pages.Select(PageAddress.Of).OfType<PageAddress>()
            .DistinctBy(page => page.Key)
            .OrderBy(page => page.Key)
            .ToList();
        List<(string Web, PageAddress Page)> waiting = [];
        int done = 0;
        foreach (PageAddress page in pages)
        {
            if (await store.ContainsAsync(SnapshotSource.Identity(ReadAs.Page, page.Key), cancellationToken))
                done++;
            else
                waiting.Add((await WebOfAsync(reads, page, cancellationToken), page));
        }

        object gate = new();
        report?.Invoke(new(ReadingPages, done, pages.Count, "pages"));
        await Parallel.ForEachAsync(
            waiting.GroupBy(entry => entry.Web, StringComparer.OrdinalIgnoreCase),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads), CancellationToken = cancellationToken },
            async (web, token) =>
            {
                foreach ((string Web, PageAddress Page) entry in web)
                {
                    await source.ReadAsync(entry.Page.Key, ReadAs.Page, token);
                    lock (gate)
                        report?.Invoke(new(ReadingPages, ++done, pages.Count, "pages"));
                }
            });
        return pages.Count;
    }

    // The web of a page, for grouping only. A page whose web is not found is grouped with the pages of its folder.
    private static async Task<string> WebOfAsync(ISharePointReads reads, PageAddress page, CancellationToken cancellationToken)
    {
        string folder = page.Host + PathLocator.Folder(page.Path);
        try
        {
            return await reads.WebOfPageAsync(page.Host, page.Path, cancellationToken) ?? folder;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return folder;
        }
    }
}
