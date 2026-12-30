#nullable enable
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;

namespace PnP.Scanning.Core.PageDependencies.Collection;

/// <summary>
/// Collects what the listed pages are built from. It keeps the page list, reads the listed pages in site-collection
/// waves (resolving webs and reading across webs in parallel while serializing reads per web), then runs the disk-backed
/// walk with parallel frontier prefetch. Every answer is kept in the snapshot in bounded batches as it arrives, so a
/// restart reads only what was not kept yet, and a shared dependency is read once however many pages use it.
/// </summary>
/// <param name="sharePoint">Opens the SharePoint reads of one collection run.</param>
internal sealed class PageAnalysisCollection(
    Func<CollectionContext, CancellationToken, Task<ISharePointReads>> sharePoint) : ICollectionModule
{
    private const int SiteWaveMaxPages = 500;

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
        JournalReadStore store = new(
            context.Journal ?? throw new InvalidOperationException("Page analysis requires a collection journal."),
            context.AssessmentId);
        PageList list = await KeepPageListAsync(store, context.Options, cancellationToken);

        bool storageFaulted = false;
        int pages = 0;
        int dependencies = 0;
        SnapshotSource? source = null;
        try
        {
            await using ISharePointReads reads = await sharePoint(context, cancellationToken);
            source = new SnapshotSource(store, reads, StorageExceptionClassifier.IsAcquisitionFailure);

            IWalkStore walkStore = new Export.SqliteWalkStore(
                ReferencePatterns.Embedded,
                PageAnalysisModule.ResolveWalkDirectory(context.AssessmentId));
            bool ownershipTransferred = false;
            try
            {
                walkStore.BeginBatch();
                int loaded = 0;
                await foreach (string url in PageList.StreamPagesAsync(store, list, cancellationToken))
                {
                    PageAddress page = PageAddress.Of(url) ??
                        throw new FormatException($"'{url}' is not an absolute page URL.");
                    walkStore.AddListedPage(page.Key, url.Trim(), page.Path, PageList.SitePrefixOf(page));
                    if (++loaded >= 1000)
                    {
                        walkStore.CommitBatch();
                        walkStore.BeginBatch();
                        loaded = 0;
                    }
                }

                walkStore.CommitBatch();

                pages = await ReadPagesInWavesAsync(walkStore, store, source, reads, context.Options.Threads, report, cancellationToken);
                await store.FlushAsync(cancellationToken);

                report?.Invoke(new(ReadingDependencies));
                ownershipTransferred = true;
                using WalkSession session = await new DependencyWalk(source).ExecuteOnLoadedStoreAsync(
                    walkStore,
                    cancellationToken,
                    prefetchThreads: Math.Max(1, context.Options.Threads),
                    progress: report,
                    progressStage: ReadingDependencies);
                dependencies = session.DependencyCount;
                await store.FlushAsync(cancellationToken);
            }
            finally
            {
                if (!ownershipTransferred)
                    walkStore.Dispose();
            }
        }
        catch (Exception error) when (StorageExceptionClassifier.IsLocalStorageOrIntegrityFailure(error))
        {
            storageFaulted = true;
            throw;
        }
        finally
        {
            // Persist every completed read buffered before pause/cancellation so restart never re-reads kept work.
            if (!storageFaulted)
            {
                try
                {
                    await store.FlushAsync(CancellationToken.None);
                }
                catch (Exception flushError) when (!StorageExceptionClassifier.IsLocalStorageOrIntegrityFailure(flushError))
                {
                    // Ignore non-storage flush errors when unwinding an already-failed/cancelled run.
                }
            }
        }

        double seconds = time.Elapsed.TotalSeconds;
        Serilog.Log.Information(
            "Page analysis collected {Pages} listed pages and {Dependencies} dependencies in {Seconds:F1} s " +
            "({SecondsPerPage:F2} s per page): {Asked} reads of SharePoint kept, {Replayed} found already kept, " +
            "{Bytes} bytes kept",
            pages,
            dependencies,
            seconds,
            pages > 0 ? seconds / pages : 0,
            source?.Asked ?? 0,
            source?.Replayed ?? 0,
            source?.BytesKept ?? 0);
        yield return new(null, VersionedJson.From(new { stage = "PageDependenciesCollected" }));
    }

    // The page list is read from its file once and kept. A restart uses the kept list, whatever the file holds now.
    private static Task<PageList> KeepPageListAsync(
        IReadStore store,
        StartRequest options,
        CancellationToken cancellationToken)
    {
        string path = PageAnalysisModule.PagesFile(options) ??
                      throw new InvalidOperationException("The start request gives no page list file.");
        return PageList.KeepFromFileAsync(store, path, cancellationToken);
    }

    // Reads listed pages in site-collection waves so SharePointReader's bounded LRU connection pool stays hot,
    // folder->web discovery runs in parallel per wave, webs run concurrently, and pages within one web run in turn.
    private static async Task<int> ReadPagesInWavesAsync(
        IWalkStore walkStore,
        IReadStore store,
        SnapshotSource source,
        ISharePointReads reads,
        int threads,
        Action<PhaseProgress>? report,
        CancellationToken cancellationToken)
    {
        int totalPages = walkStore.CountListedPages();
        int done = 0;
        object gate = new();
        int parallelism = Math.Max(1, threads);
        int maxSitesPerWave = Math.Max(parallelism * 2, 16);
        report?.Invoke(new(ReadingPages, 0, totalPages, "pages"));

        string? afterSitePrefix = null;
        string? afterPageKey = null;
        while (true)
        {
            List<(string SitePrefix, ListedPageEntry Entry)> wave =
                walkStore.ReadNextPageWave(afterSitePrefix, afterPageKey, SiteWaveMaxPages, maxSitesPerWave);
            if (wave.Count == 0)
                break;

            (afterSitePrefix, ListedPageEntry lastEntry) = wave[^1];
            afterPageKey = lastEntry.PageKey.Value;

            List<PageAddress> uncached = [];
            foreach ((_, ListedPageEntry entry) in wave)
            {
                if (await store.ContainsAsync(SnapshotSource.Identity(ReadAs.Page, entry.PageKey), cancellationToken))
                {
                    lock (gate)
                        report?.Invoke(new(ReadingPages, ++done, totalPages, "pages"));
                }
                else if (PageAddress.Of(entry.ListedUrl) is PageAddress addr)
                {
                    uncached.Add(addr);
                }
            }

            if (uncached.Count == 0)
                continue;

            // Resolve distinct folders in this wave concurrently (SharePointReader single-flights identical folders).
            ConcurrentDictionary<string, string> folderToWeb = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, PageAddress> sampleByFolder = uncached
                .GroupBy(p => p.Host + PathLocator.Folder(p.Path), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            await Parallel.ForEachAsync(
                sampleByFolder,
                new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken },
                async (folder, token) =>
                {
                    folderToWeb[folder.Key] = await WebOfAsync(reads, folder.Value, token);
                });

            await Parallel.ForEachAsync(
                uncached.GroupBy(
                    page => folderToWeb.GetValueOrDefault(page.Host + PathLocator.Folder(page.Path), page.Host + PathLocator.Folder(page.Path)),
                    StringComparer.OrdinalIgnoreCase),
                new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken },
                async (webGroup, token) =>
                {
                    foreach (PageAddress page in webGroup)
                    {
                        await source.ReadAsync(page.Key, ReadAs.Page, token);
                        lock (gate)
                            report?.Invoke(new(ReadingPages, ++done, totalPages, "pages"));
                    }
                });

            await store.FlushAsync(cancellationToken);
        }

        return totalPages;
    }

    // The web of a page, for grouping only. A page whose web is not found is grouped with the pages of its folder.
    private static async Task<string> WebOfAsync(ISharePointReads reads, PageAddress page, CancellationToken cancellationToken)
    {
        string folder = page.Host + PathLocator.Folder(page.Path);
        try
        {
            return await reads.WebOfPageAsync(page.Host, page.Path, cancellationToken) ?? folder;
        }
        catch (Exception error) when (StorageExceptionClassifier.IsAcquisitionFailure(error, cancellationToken))
        {
            return folder;
        }
    }
}
