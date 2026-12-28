#nullable enable
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.PageDependencies;

/// <summary>
/// Walks the listed pages and everything they are built from. One loop handles every type of dependency: what
/// differs by type is a row of <see cref="DependencyTypeTable"/>, and where references are found is the reference
/// patterns. The walk reads only through <see cref="IDependencySource"/>, so collection and analysis run the same code.
/// </summary>
/// <remarks>
/// Walk state (listed pages, nodes, scanned references, graph edges, and per-page reachability) lives in an ephemeral
/// SQLite <see cref="IWalkStore"/> with small bounded LRU hot caches so runs spanning tens of thousands of
/// classic pages execute in O(1) RAM. Each dependency is read once and scanned immediately: raw text/properties are
/// dropped right after scanning. During online collection with <c>prefetchThreads &gt; 1</c>, uncached BFS frontier
/// targets are prefetched concurrently across webs while graph mutation remains single-threaded and deterministic.
/// </remarks>
internal sealed class DependencyWalk
{
    private const int CollectionPageWaveSize = 64;

    private readonly IDependencySource source;
    private readonly ReferencePatterns patterns;
    private readonly WalkLimits limits;
    private readonly Func<ReferencePatterns, IWalkStore> storeFactory;
    private IWalkStore? activeStore;
    private FoundReference[] lastHeldReferences = [];
    private List<ScopeEntry> scopes = [];
    private readonly HashSet<string> dirtyKeys = new(StringComparer.Ordinal);
    private bool folderChanged;

    /// <summary>Prepares a walk over a source.</summary>
    /// <param name="source">Where everything is read from.</param>
    /// <param name="patterns">The reference patterns; the embedded ones when null.</param>
    /// <param name="limits">The limits; the defaults when null.</param>
    /// <param name="storeFactory">Walk store factory; defaults to <see cref="InMemoryWalkStore"/> for small direct walks and tests.</param>
    internal DependencyWalk(
        IDependencySource source,
        ReferencePatterns? patterns = null,
        WalkLimits? limits = null,
        Func<ReferencePatterns, IWalkStore>? storeFactory = null)
    {
        this.source = source;
        this.patterns = patterns ?? ReferencePatterns.Embedded;
        this.limits = limits ?? WalkLimits.Default;
        this.storeFactory = storeFactory ?? (p => new InMemoryWalkStore(p));
    }

    /// <summary>Walks the listed pages, given as absolute URLs. A page listed twice is walked once.</summary>
    /// <exception cref="ArgumentException">A URL is not an absolute http or https URL.</exception>
    internal async Task<DependencyGraph> RunAsync(IEnumerable<string> pageUrls, CancellationToken cancellationToken)
    {
        using WalkSession session = await RunToStoreAsync(ToAsync(pageUrls), cancellationToken);
        return session.BuildGraph();
    }

    /// <summary>
    /// Walks the listed pages into a disposable <see cref="WalkSession"/> backed by an <see cref="IWalkStore"/> so large
    /// collection and analysis runs stream rows directly without holding a whole-run <see cref="DependencyGraph"/> in RAM.
    /// </summary>
    internal async Task<WalkSession> RunToStoreAsync(
        IAsyncEnumerable<string> pageUrls,
        CancellationToken cancellationToken,
        int prefetchThreads = 1,
        Action<PhaseProgress>? progress = null,
        string? progressStage = null)
    {
        IWalkStore store = storeFactory(patterns);
        try
        {
            store.BeginBatch();
            int batchCount = 0;
            await foreach (string url in pageUrls.WithCancellation(cancellationToken))
            {
                PageAddress page = PageAddress.Of(url) ??
                    throw new ArgumentException($"'{url}' is not an absolute page URL.", nameof(pageUrls));
                store.AddListedPage(page.Key, url.Trim(), page.Path, PageList.SitePrefixOf(page));
                if (++batchCount >= 1000)
                {
                    store.CommitBatch();
                    store.BeginBatch();
                    batchCount = 0;
                }
            }

            store.CommitBatch();
            return await ExecuteOnLoadedStoreAsync(store, cancellationToken, prefetchThreads, progress, progressStage);
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Executes the walk over an <see cref="IWalkStore"/> whose <c>ListedPages</c> table has already been
    /// populated (used by <see cref="Collection.PageAnalysisCollection"/> to avoid re-streaming huge page lists).
    /// Ownership of <paramref name="store"/> transfers to the returned <see cref="WalkSession"/> (or is disposed on error).
    /// </summary>
    internal async Task<WalkSession> ExecuteOnLoadedStoreAsync(
        IWalkStore store,
        CancellationToken cancellationToken,
        int prefetchThreads = 1,
        Action<PhaseProgress>? progress = null,
        string? progressStage = null)
    {
        activeStore = store;
        dirtyKeys.Clear();
        folderChanged = false;
        try
        {
            int totalPages = store.CountListedPages();

            // Every listed page is read first: a reference to a listed page then meets it, and the site collections of
            // the listed pages are known before any path is placed.
            store.BeginBatch();
            int pageBatch = 0;
            foreach (ListedPageEntry page in store.StreamListedPages())
            {
                await ReachPageAsync(store, page, cancellationToken);
                if (++pageBatch >= 256)
                {
                    store.CommitBatch();
                    store.BeginBatch();
                    pageBatch = 0;
                }
            }

            store.CommitBatch();

            scopes = store.LoadOrderedScopes();

            int walked = 0;
            void ReportPageWalked()
            {
                if (progress is not null && progressStage is not null)
                    progress(new(progressStage, ++walked, totalPages, "pages"));
            }

            if (progress is not null && progressStage is not null)
                progress(new(progressStage, 0, totalPages, "pages"));

            List<ListedPageEntry> wave = new(CollectionPageWaveSize);
            foreach (ListedPageEntry page in store.StreamListedPages())
            {
                wave.Add(page);
                if (wave.Count >= CollectionPageWaveSize)
                {
                    await TraverseWaveAsync(store, wave, prefetchThreads, cancellationToken, ReportPageWalked);
                    wave.Clear();
                }
            }

            if (wave.Count > 0)
            {
                await TraverseWaveAsync(store, wave, prefetchThreads, cancellationToken, ReportPageWalked);
                wave.Clear();
            }

            bool needsFullRefReconcile = false;
            while (dirtyKeys.Count > 0)
            {
                string[] roundDirty = dirtyKeys.ToArray();
                dirtyKeys.Clear();
                bool roundFolderChanged = folderChanged;
                folderChanged = false;
                if (roundFolderChanged)
                    needsFullRefReconcile = true;

                List<string> affected = store.FindPagesReaching(roundDirty);
                if (affected.Count == 0)
                    continue;

                store.BeginBatch();
                int batchOps = 0;
                foreach (string pageKey in affected)
                {
                    ListedPageEntry? entry = store.TryGetListedPage(pageKey);
                    if (entry is null)
                        continue;

                    bool wasStopped = entry.Stopped;
                    store.ClearPageTraversal(entry.PageKey);
                    await TraverseAsync(store, entry.PageKey, entry.Scope, prefetchThreads, cancellationToken);
                    bool nowStopped = store.TryGetListedPage(pageKey)!.Stopped;
                    if (wasStopped || nowStopped)
                        needsFullRefReconcile = true;

                    if (++batchOps >= 64)
                    {
                        store.CommitBatch();
                        store.BeginBatch();
                        batchOps = 0;
                    }
                }

                store.CommitBatch();
            }

            if (needsFullRefReconcile)
            {
                store.BeginBatch();
                store.ClearAllTraversal();
                int batchOps = 0;
                foreach (ListedPageEntry page in store.StreamListedPages())
                {
                    await TraverseAsync(store, page.PageKey, page.Scope, prefetchThreads: 1, cancellationToken);
                    if (++batchOps >= 64)
                    {
                        store.CommitBatch();
                        store.BeginBatch();
                        batchOps = 0;
                    }
                }

                store.CommitBatch();
            }

            store.FinalizeMaterialization(
                node => LevelOf(store, node),
                (node, shown) => ToDependency(store, node, shown));
            lastHeldReferences = store.SnapshotCachedReferences().ToArray();
            return new WalkSession(store, (node, shown) => ToDependency(store, node, shown));
        }
        catch
        {
            store.Dispose();
            throw;
        }
        finally
        {
            activeStore = null;
        }
    }

    /// <summary>
    /// Whether the walk holds the text, properties or structure of anything it read, what it read holds inside
    /// included. It lets them go as soon as it has scanned a read.
    /// </summary>
    internal bool HoldsText()
    {
        IEnumerable<FoundReference> refs = activeStore is not null
            ? activeStore.SnapshotCachedReferences()
            : lastHeldReferences;
        return refs.Any(found => found.InHand is { } inHand && Holds(inHand));
    }

    private static bool Holds(DependencyContent content) =>
        content.Markup is not null || content.Properties is not null || content.Structure.Count > 0 ||
        content.Found?.Any(found => found.InHand is { } inHand && Holds(inHand)) == true;

    /// <summary>Every reference currently held in the walk's bounded scan cache (always bounded by cache capacity and WalkLimits).</summary>
    internal IEnumerable<FoundReference> HeldReferences() =>
        activeStore is not null ? activeStore.SnapshotCachedReferences() : lastHeldReferences;

    private async Task ReachPageAsync(
        IWalkStore store,
        ListedPageEntry page,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DependencyContent content = Scanned(await source.ReadAsync(page.PageKey, ReadAs.Page, cancellationToken));
        PageScope? scope = content.Scope;
        store.UpdateListedPageRead(page.PageKey, scope, content.Facts, content.State);

        WalkNode node = new(
            page.PageKey,
            DependencyTypes.Page,
            Origin.Page,
            page.Path,
            PathLocator.Folder(page.Path),
            ReadAs.Page)
        {
            State = content.State,
            Where = new WhereItLives(scope?.SiteUrl ?? "", scope?.WebUrl ?? "", "", page.Path, ""),
            Facts = content.Facts,
            ContainerKey = scope?.LibraryKey,
            Listed = true,
            ListedUrl = page.ListedUrl,
            ReferencesTruncated = content.ReferencesTruncated
        };
        store.UpsertNode(node);
        StoreScan(store, page.PageKey, content, scannedWithParent: false);
    }

    private async Task TraverseWaveAsync(
        IWalkStore store,
        List<ListedPageEntry> wave,
        int prefetchThreads,
        CancellationToken cancellationToken,
        Action onPageDone)
    {
        if (prefetchThreads > 1 && source is SnapshotSource snapshotSource)
            await PrefetchWaveDepth1Async(store, snapshotSource, wave, prefetchThreads, cancellationToken);

        store.BeginBatch();
        foreach (ListedPageEntry page in wave)
        {
            await TraverseAsync(store, page.PageKey, page.Scope, prefetchThreads, cancellationToken);
            onPageDone();
        }

        store.CommitBatch();
    }

    private async Task PrefetchWaveDepth1Async(
        IWalkStore store,
        SnapshotSource snapshotSource,
        List<ListedPageEntry> wave,
        int prefetchThreads,
        CancellationToken cancellationToken)
    {
        List<(DependencyKey Key, ReadAs Read, string GroupKey)> candidates = [];
        HashSet<(string Key, ReadAs Read)> queued = [];
        List<(string Host, string WebPath, string FullWebUrl)> knownWebs = wave
            .Select(p => p.Scope)
            .OfType<PageScope>()
            .DistinctBy(s => (s.Host.ToLowerInvariant(), s.WebPath.ToLowerInvariant()))
            .Select(s => (s.Host, s.WebPath.TrimEnd('/'), FullWebUrl(s)))
            .OrderByDescending(w => w.Item2.Length)
            .ToList();
        int cap = Math.Max(16, prefetchThreads * 8);

        foreach (ListedPageEntry page in wave)
        {
            if (candidates.Count >= cap)
                break;

            WalkNode? pageNode = store.TryGetNode(page.PageKey);
            CachedScan? scan = store.TryGetScan(page.PageKey);
            if (pageNode is null || scan is null || page.Scope is null)
                continue;

            snapshotSource.RememberScope(page.Scope);

            // TraverseAsync skips dequeuing/reading depth-1 targets once the page's retained scan already exceeds limits.
            if (scan.RefCount > limits.ReferencesPerPage || scan.RefChars > limits.ReferenceCharsPerPage)
                continue;

            int pageRefs = 0;
            long pageChars = 0;
            HashSet<DependencyKey> pageReached = [page.PageKey];
            foreach (FoundReference found in scan.Found)
            {
                if (candidates.Count >= cap)
                    break;

                int refChars = ReferenceChars(found);
                if (pageRefs >= limits.ReferencesPerPage || pageChars + refChars > limits.ReferenceCharsPerPage)
                    break;
                pageRefs++;
                pageChars += refChars;

                if (found.Key is DependencyKey givenKey)
                {
                    if (!pageReached.Contains(givenKey) && pageReached.Count > limits.DependenciesPerPage)
                        break;
                    pageReached.Add(givenKey);

                    ReadAs read = DependencyTypeTable.Get(found.Type).Read;
                    if (ShouldPrefetch(store, givenKey, read))
                    {
                        string groupKey = read == ReadAs.SiteCollection
                            ? page.Scope.SiteUrl.TrimEnd('/')
                            : FullWebUrl(page.Scope);
                        AddPrefetchCandidate(givenKey, read, groupKey, candidates, queued);
                    }

                    continue;
                }

                DependencyTypeEntry typeEntry = DependencyTypeTable.Get(found.Type);
                if (typeEntry.Address != AddressForm.Path)
                    continue;

                Target? target = OnPath(found, pageNode, store, page.Scope);
                if (target is null)
                    continue;

                if (!pageReached.Contains(target.Key) && pageReached.Count > limits.DependenciesPerPage)
                    break;
                pageReached.Add(target.Key);

                if (ShouldPrefetch(store, target.Key, target.Read))
                    AddPrefetchCandidate(target.Key, target.Read, PrefetchGroupOf(target.Key, knownWebs), candidates, queued);
            }
        }

        await ExecutePrefetchBatchAsync(snapshotSource, candidates, prefetchThreads, cancellationToken);
    }

    private static bool ShouldPrefetch(IWalkStore store, DependencyKey key, ReadAs read)
    {
        if (read == ReadAs.None)
            return false;

        if (store.TryGetNode(key) is not WalkNode existing)
            return true;

        // Listed pages are already read as ReadAs.Page and are never re-read as FileFacts/FileText.
        if (existing.Listed)
            return false;

        return existing.PendingRead || (existing.Upgradable && Strength(read) > Strength(existing.Read));
    }

    private static string FullWebUrl(PageScope scope)
    {
        string site = scope.SiteUrl.TrimEnd('/');
        if (string.IsNullOrEmpty(scope.WebUrl) || scope.WebUrl == "/")
            return site;
        return site + (scope.WebUrl.StartsWith('/') ? scope.WebUrl : "/" + scope.WebUrl).TrimEnd('/');
    }

    private static void AddPrefetchCandidate(
        DependencyKey key,
        ReadAs read,
        string groupKey,
        List<(DependencyKey Key, ReadAs Read, string GroupKey)> candidates,
        HashSet<(string Key, ReadAs Read)> queued)
    {
        if (queued.Add((key.Value, read)))
            candidates.Add((key, read, groupKey));
    }

    private string PrefetchGroupOf(
        DependencyKey key,
        IReadOnlyList<(string Host, string WebPath, string FullWebUrl)> knownWebs)
    {
        if (key.AsFile() is { } file)
        {
            foreach ((string host, string webPath, string fullWebUrl) in knownWebs)
            {
                if (!string.Equals(host, file.Host, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (webPath.Length == 0)
                {
                    if (!file.Path.StartsWith("/sites/", StringComparison.OrdinalIgnoreCase) &&
                        !file.Path.StartsWith("/teams/", StringComparison.OrdinalIgnoreCase))
                        return fullWebUrl;
                }
                else if (file.Path.Equals(webPath, StringComparison.OrdinalIgnoreCase) ||
                         file.Path.StartsWith(webPath + "/", StringComparison.OrdinalIgnoreCase))
                {
                    return fullWebUrl;
                }
            }

            string site = SiteFor(file.Host, file.Path).TrimEnd('/');
            return site.Length > 0 ? site : file.Host;
        }

        return key.Value;
    }

    private static async Task ExecutePrefetchBatchAsync(
        SnapshotSource snapshotSource,
        List<(DependencyKey Key, ReadAs Read, string GroupKey)> candidates,
        int prefetchThreads,
        CancellationToken cancellationToken)
    {
        if (candidates.Count == 0)
            return;

        List<(DependencyKey Key, ReadAs Read, string GroupKey)> uncached = [];
        foreach (var item in candidates)
        {
            if (!await snapshotSource.ContainsAsync(item.Key, item.Read, cancellationToken))
                uncached.Add(item);
        }

        if (uncached.Count <= 1)
            return;

        await Parallel.ForEachAsync(
            uncached.GroupBy(item => item.GroupKey, StringComparer.OrdinalIgnoreCase),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, prefetchThreads), CancellationToken = cancellationToken },
            async (group, token) =>
            {
                foreach ((DependencyKey key, ReadAs read, _) in group)
                    await snapshotSource.AnswerAsync(key, read, token);
            });
    }

    // Breadth first from one listed page over the scans of the run.
    private async Task TraverseAsync(
        IWalkStore store,
        DependencyKey pageKey,
        PageScope? scope,
        int prefetchThreads,
        CancellationToken cancellationToken)
    {
        HashSet<DependencyKey> reached = [pageKey];
        Queue<(DependencyKey HolderKey, int Depth, string Through)> queue = new();
        queue.Enqueue((pageKey, 0, DependencyTypes.Page));
        int pageReferences = 0;
        long pageReferenceChars = 0;
        CachedScan? pageScan = store.TryGetScan(pageKey);
        int pageRetainedRefs = pageScan?.RefCount ?? 0;
        long pageRetainedChars = pageScan?.RefChars ?? 0;
        int currentPrefetchedDepth = 0;

        while (queue.Count > 0)
        {
            (DependencyKey holderKey, int depth, string through) = queue.Dequeue();

            if (prefetchThreads > 1 && depth > currentPrefetchedDepth && source is SnapshotSource snapshotSource &&
                pageRetainedRefs <= limits.ReferencesPerPage && pageRetainedChars <= limits.ReferenceCharsPerPage)
            {
                currentPrefetchedDepth = depth;
                await PrefetchQueueLevelAsync(store, snapshotSource, holderKey, queue, depth, scope, prefetchThreads, cancellationToken);
            }

            WalkNode holder = store.TryGetNode(holderKey)!;
            if (holderKey != pageKey && !holder.ScannedWithParent)
            {
                if (pageRetainedRefs > limits.ReferencesPerPage || pageRetainedChars > limits.ReferenceCharsPerPage)
                {
                    store.SetPageStopped(pageKey, true);
                    continue;
                }

                await EnsureReadAsync(store, holder, cancellationToken);
                CachedScan? holderScan = store.TryGetScan(holderKey);
                pageRetainedRefs += holderScan?.RefCount ?? 0;
                pageRetainedChars += holderScan?.RefChars ?? 0;
            }
            else
            {
                await EnsureReadAsync(store, holder, cancellationToken);
            }

            if (holder.ReferencesTruncated)
                store.SetPageStopped(pageKey, true);

            foreach (FoundReference found in Scan(store, holder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int refChars = ReferenceChars(found);
                if (pageReferences >= limits.ReferencesPerPage || pageReferenceChars + refChars > limits.ReferenceCharsPerPage)
                {
                    store.SetPageStopped(pageKey, true);
                    return;
                }

                pageReferences++;
                pageReferenceChars += refChars;

                Target? target = await LocateAsync(store, found, holder, scope, cancellationToken);
                if (target is null)
                    continue;

                bool seen = reached.Contains(target.Key);
                if (!seen && reached.Count > limits.DependenciesPerPage)
                {
                    store.SetPageStopped(pageKey, true);
                    return;
                }

                WalkNode entry = await ReachAsync(store, target, cancellationToken, eagerRead: false);
                store.InsertPageIncoming(pageKey, entry.Key.Value, holderKey.Value);
                store.InsertRef(new Reference(
                    holderKey, entry.Key, found.FoundIn, found.Attribute, found.AsWritten, found.Line, found.Occurrence));
                if (seen)
                    continue;

                reached.Add(entry.Key);
                string next = through == DependencyTypes.Page && DependencyTypeTable.Get(entry.Type).Shared
                    ? entry.Type
                    : through;
                store.InsertPageDep(pageKey, entry.Key, depth + 1, next);

                // Another listed page is recorded, not followed.
                if (!entry.Listed)
                    queue.Enqueue((entry.Key, depth + 1, next));
            }
        }
    }

    private async Task PrefetchQueueLevelAsync(
        IWalkStore store,
        SnapshotSource snapshotSource,
        DependencyKey firstKey,
        Queue<(DependencyKey HolderKey, int Depth, string Through)> queue,
        int targetDepth,
        PageScope? scope,
        int prefetchThreads,
        CancellationToken cancellationToken)
    {
        List<(DependencyKey Key, ReadAs Read, string GroupKey)> candidates = [];
        HashSet<(string Key, ReadAs Read)> queued = [];
        (string Host, string WebPath, string FullWebUrl)[] knownWebs = scope is null
            ? []
            : [(scope.Host, scope.WebPath.TrimEnd('/'), FullWebUrl(scope))];
        int cap = Math.Min(prefetchThreads * 4, Math.Max(1, limits.DependenciesPerPage));

        void Consider(DependencyKey key)
        {
            if (candidates.Count >= cap)
                return;
            WalkNode? node = store.TryGetNode(key);
            if (node is not null && node.PendingRead && node.PendingJsLink is null && node.Read != ReadAs.None)
            {
                string groupKey = node.Read == ReadAs.SiteCollection && scope is not null
                    ? scope.SiteUrl.TrimEnd('/')
                    : node.Read is ReadAs.Web or ReadAs.ListSchema && scope is not null
                        ? FullWebUrl(scope)
                        : PrefetchGroupOf(node.Key, knownWebs);
                AddPrefetchCandidate(node.Key, node.Read, groupKey, candidates, queued);
            }
        }

        Consider(firstKey);
        foreach ((DependencyKey key, int d, _) in queue)
        {
            if (d != targetDepth || candidates.Count >= cap)
                break;
            Consider(key);
        }

        await ExecutePrefetchBatchAsync(snapshotSource, candidates, prefetchThreads, cancellationToken);
    }

    private async Task EnsureReadAsync(
        IWalkStore store,
        WalkNode entry,
        CancellationToken cancellationToken)
    {
        if (!entry.PendingRead)
            return;

        entry.PendingRead = false;
        if (entry.PendingJsLink is string jsLink)
        {
            entry.PendingJsLink = null;
            DependencyContent scanned = Scanned(new DependencyContent
            {
                State = entry.State,
                Facts = entry.Facts,
                Properties = new PropertyBag(
                    FoundInValues.ListSchema,
                    "Column",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["JSLink"] = jsLink })
            });
            ApplyScannedContent(store, entry, scanned);
            return;
        }

        DependencyContent read = Scanned(await source.ReadAsync(entry.Key, entry.Read, cancellationToken));
        ApplyScannedContent(store, entry, read);
    }

    private void ApplyScannedContent(
        IWalkStore store,
        WalkNode entry,
        DependencyContent scanned)
    {
        entry.State = scanned.State;
        entry.Facts = scanned.Facts;
        entry.Lists = scanned.Lists;
        entry.Columns = scanned.Columns;
        entry.ReferencesTruncated = scanned.ReferencesTruncated;
        store.UpsertNode(entry);
        StoreScan(store, entry.Key, scanned, scannedWithParent: false);
    }

    private static void StoreScan(IWalkStore store, DependencyKey key, DependencyContent scanned, bool scannedWithParent)
    {
        IReadOnlyList<FoundReference> found = scanned.Found ?? [];
        (int refCount, long refChars) = CountScan(scanned);
        store.PutScan(key, found, refCount, refChars, scannedWithParent);
    }

    private static IReadOnlyList<FoundReference> Scan(IWalkStore store, WalkNode holder) =>
        store.TryGetScan(holder.Key)?.Found ?? [];

    // Scans what a read gave as soon as it is read, complete or not: a read that is not complete gives only what it
    // could read, such as a listed page whose file was read and whose web parts were not, and its state says that the
    // rest is not known. What it holds inside, such as the properties of its web parts and their HTML content, is
    // scanned with it under the same per-read reference budget. Its text, properties and structure are then let go, so
    // the walk keeps what it found (bounded by WalkLimits), not what it read, and holds the text of one read at a time.
    private DependencyContent Scanned(DependencyContent content) =>
        content.Found is not null
            ? content
            : Scanned(content, new ScanBudget(limits.ReferencesPerPage, limits.ReferenceCharsPerPage));

    private DependencyContent Scanned(DependencyContent content, ScanBudget budget)
    {
        if (content.Found is not null)
            return content;

        List<FoundReference> found = [];
        Dictionary<(string, string, string, string, int), int> written = new();
        bool truncated = false;

        void Collect(IEnumerable<FoundReference> items)
        {
            foreach (FoundReference one in items)
            {
                if (!budget.TryTake(ReferenceChars(one)))
                {
                    truncated = true;
                    break;
                }

                (string, string, string, string, int) alike = (one.FoundIn, one.Type, one.Attribute, one.AsWritten, one.Line);
                int occurrence = written.GetValueOrDefault(alike) + 1;
                written[alike] = occurrence;
                DependencyContent? inHand = one.InHand is null ? null : Scanned(one.InHand, budget);
                if (inHand?.ReferencesTruncated == true)
                    truncated = true;

                found.Add(one with { Occurrence = occurrence, InHand = inHand });
                if (budget.Exceeded)
                {
                    truncated = true;
                    break;
                }
            }
        }

        if (content.Structure.Count > 0 && !budget.Exceeded)
            Collect(content.Structure);
        if (!string.IsNullOrEmpty(content.Markup) && !budget.Exceeded)
            Collect(MarkupScanner.Scan(content.Markup, patterns));
        if (content.Properties is not null && !budget.Exceeded)
            Collect(PropertyScanner.Scan(content.Properties, patterns));

        ReadState state = truncated && content.State == ReadState.Complete ? ReadState.TooLarge : content.State;
        return content with
        {
            State = state,
            Markup = null,
            Properties = null,
            Structure = [],
            Found = found,
            ReferencesTruncated = truncated || content.ReferencesTruncated
        };
    }

    private static int ReferenceChars(FoundReference found) =>
        found.AsWritten.Length +
        (ReferenceEquals(found.Value, found.AsWritten) ? 0 : found.Value.Length) +
        found.Attribute.Length +
        found.FoundIn.Length;

    private static (int Count, long Chars) CountScan(DependencyContent content)
    {
        int count = 0;
        long chars = 0;
        if (content.Found is not { Count: > 0 } found)
            return (0, 0);

        foreach (FoundReference one in found)
        {
            count++;
            chars += ReferenceChars(one);
            if (one.InHand is DependencyContent inHand)
            {
                (int nestedCount, long nestedChars) = CountScan(inHand);
                count += nestedCount;
                chars += nestedChars;
            }
        }

        return (count, chars);
    }

    private sealed class ScanBudget(int maxReferences, int maxChars)
    {
        private int count;
        private long chars;

        internal bool Exceeded { get; private set; }

        internal bool TryTake(int referenceChars)
        {
            if (Exceeded || count >= maxReferences || chars + referenceChars > maxChars)
            {
                Exceeded = true;
                return false;
            }

            count++;
            chars += referenceChars;
            return true;
        }
    }

    // Finds the key of what a reference names. Null means the reference names nothing the walk can locate: an anchor,
    // a script, an expression, or a reference relative to a page that could not be read.
    private async Task<Target?> LocateAsync(
        IWalkStore store,
        FoundReference found,
        WalkNode holder,
        PageScope? scope,
        CancellationToken cancellationToken)
    {
        DependencyTypeEntry type = DependencyTypeTable.Get(found.Type);
        if (found.Key is DependencyKey given)
            return Given(found, type, given, scope);

        switch (type.Address)
        {
            case AddressForm.Inside:
                return Inside(store, found, type, holder);
            case AddressForm.HandlerType:
            case AddressForm.AssemblyName:
                return Code(found, type.Address == AddressForm.HandlerType);
        }

        if (scope is null)
            return null;

        return type.Address switch
        {
            AddressForm.Path => OnPath(found, holder, store, scope),
            AddressForm.ListReference => await ListAsync(store, found, scope, cancellationToken),
            AddressForm.PageLibraryColumn => await ColumnAsync(store, found, scope, cancellationToken),
            AddressForm.PageWebNavigation => await NavigationAsync(store, found, scope, cancellationToken),
            _ => null
        };
    }

    // The web, list or site collection a dependency is stored in, keyed by the source.
    private static Target Given(FoundReference found, DependencyTypeEntry type, DependencyKey key, PageScope? scope)
    {
        string siteUrl = scope?.SiteUrl ?? "";
        string webUrl = scope?.WebUrl ?? "";
        WhereItLives where = found.Type switch
        {
            DependencyTypes.SiteCollection => new WhereItLives(siteUrl, "", "", "", ""),
            DependencyTypes.Web => new WhereItLives(siteUrl, webUrl, "", "", ""),
            DependencyTypes.ListOrLibrary => new WhereItLives(siteUrl, webUrl, found.AsWritten, "", ""),
            _ => new WhereItLives("", "", "", found.AsWritten, "")
        };
        DependencyKey? container = found.Type switch
        {
            DependencyTypes.Web => scope?.SiteKey,
            DependencyTypes.ListOrLibrary => scope?.WebKey,
            _ => null
        };

        // What a site collection holds resolves against its own root, whichever listed page reached it first.
        string folder = found.Type == DependencyTypes.SiteCollection ? scope?.SitePath ?? "" : scope?.WebPath ?? "";
        return new Target(key, found.Type, Origin.Site, found.AsWritten, folder, type.Read, where)
        {
            ContainerKey = container,
            Content = found.InHand
        };
    }

    // Something held inside the dependency that names it.
    private static Target? Inside(
        IWalkStore store,
        FoundReference found,
        DependencyTypeEntry type,
        WalkNode holder)
    {
        string id = found.Value.Trim();
        if (id.Length == 0)
            return null;

        string? detail = found.Type == DependencyTypes.HtmlContent
            ? holder.Type == DependencyTypes.Page ? "Page body" : holder.Facts.TypeDetail ?? holder.TypeDetail
            : null;
        return new Target(
            holder.Key.Child(type.Segment, id),
            found.Type,
            holder.Type == DependencyTypes.Page ? Origin.Page : holder.Origin,
            id,
            FolderOf(store, holder),
            ReadAs.None,
            WhereItLives.Unknown)
        {
            ContainerKey = holder.Key,
            Content = found.InHand ?? new DependencyContent(),
            TypeDetail = detail,
            HolderKey = holder.Key,
            Display = found.InHand?.Facts.DisplayName ?? id
        };
    }

    // A page handler or assembly: code of SharePoint, recorded by name and never read.
    private static Target? Code(FoundReference found, bool handler)
    {
        string name = found.Value.Split(',')[0].Trim();
        if (name.Length == 0)
            return null;

        return new Target(
            handler ? DependencyKey.Handler(name) : DependencyKey.Assembly(name),
            found.Type,
            Origin.SharePoint,
            name,
            "",
            ReadAs.None,
            new WhereItLives("", "", WhereItLives.SharePoint, name, ""));
    }

    // A path or URL: a file of the tenant, a file of SharePoint, or an address on another host.
    private Target? OnPath(
        FoundReference found,
        WalkNode holder,
        IWalkStore store,
        PageScope scope)
    {
        PathTarget? path = PathLocator.Locate(
            found.Value, FolderOf(store, holder), found.Pattern?.Under, scope, found.Pattern?.Decoded == true);
        if (path is null)
            return null;

        if (path.Origin == Origin.External)
        {
            return new Target(
                DependencyKey.External(path.Path), found.Type, Origin.External, path.Path, "", ReadAs.None,
                new WhereItLives("", "", WhereItLives.OtherHosts, path.Path, "")) { PathNamed = true };
        }

        if (path.Origin == Origin.SharePoint)
        {
            return new Target(
                DependencyKey.SharePoint(path.Path), found.Type, Origin.SharePoint, path.Path, "", ReadAs.None,
                new WhereItLives("", "", WhereItLives.SharePoint, path.Path, "")) { PathNamed = true };
        }

        // A directive can name a master page or a user control without saying which: the file name says.
        string type = found.Type;
        if (type is DependencyTypes.MasterPage or DependencyTypes.UserControl)
        {
            if (path.Path.EndsWith(".master", StringComparison.OrdinalIgnoreCase))
                type = DependencyTypes.MasterPage;
            else if (path.Path.EndsWith(".ascx", StringComparison.OrdinalIgnoreCase))
                type = DependencyTypes.UserControl;
        }

        ReadAs read = DependencyTypeTable.Get(type).Read;
        if (found.Pattern?.ReadsText == true && read == ReadAs.FileFacts &&
            !path.Path.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase))
            read = ReadAs.FileText;

        return new Target(
            DependencyKey.File(scope.Host, path.Path), type, Origin.Site, path.Path, PathLocator.Folder(path.Path), read,
            new WhereItLives(SiteFor(scope.Host, path.Path), "", "", path.Path, ""))
        {
            Upgradable = true,
            PathNamed = true
        };
    }

    // A list named by id, title or URL in the listed page's web.
    private async Task<Target?> ListAsync(
        IWalkStore store,
        FoundReference found,
        PageScope scope,
        CancellationToken cancellationToken)
    {
        string value = found.Value.Trim().Trim('{', '}').Trim();
        if (value.Length == 0)
            return null;

        WhereItLives where = new(scope.SiteUrl, scope.WebUrl, "", "", "");
        if (Guid.TryParse(value, out Guid id))
        {
            return id == Guid.Empty
                ? null
                : new Target(
                    DependencyKey.List(scope.SiteId, scope.WebId, id), DependencyTypes.ListOrLibrary, Origin.Site, value,
                    scope.WebPath, ReadAs.ListSchema, where) { ContainerKey = scope.WebKey };
        }

        WalkNode web = await ReachAsync(store, WebOf(scope), cancellationToken);
        bool isServerRelative = value.StartsWith('/');
        string decoded = value.Contains('%') ? Uri.UnescapeDataString(value) : value;
        string decodedTarget = isServerRelative
            ? decoded.TrimEnd('/')
            : (scope.WebPath.TrimEnd('/') + "/" + decoded).TrimEnd('/');
        string rawTarget = isServerRelative
            ? value.TrimEnd('/')
            : (scope.WebPath.TrimEnd('/') + "/" + value).TrimEnd('/');

        // 1. Exact literal title match (never percent-decoded).
        ListEntry? match = web.Lists.FirstOrDefault(list =>
            string.Equals(list.Title, value, StringComparison.OrdinalIgnoreCase));
        // 2. Single-decoded URL match so "%20" resolves to " " and "%2520" resolves to literal "%20".
        match ??= web.Lists.FirstOrDefault(list =>
            string.Equals(list.Url.TrimEnd('/'), decodedTarget, StringComparison.OrdinalIgnoreCase));
        // 3. Raw URL fallback when markup wrote an unencoded literal '%' (only if no decoded library matched).
        if (match is null && !string.Equals(rawTarget, decodedTarget, StringComparison.Ordinal))
        {
            match = web.Lists.FirstOrDefault(list =>
                string.Equals(list.Url.TrimEnd('/'), rawTarget, StringComparison.OrdinalIgnoreCase));
        }

        if (match is not null)
        {
            return new Target(
                DependencyKey.List(scope.SiteId, scope.WebId, match.Id), DependencyTypes.ListOrLibrary, Origin.Site,
                match.Title, scope.WebPath, ReadAs.ListSchema, where) { ContainerKey = scope.WebKey };
        }

        // A list the web does not have is a dependency of its own, keyed by what was written.
        ReadState state = web.State == ReadState.Complete ? ReadState.Missing : web.State;
        return new Target(
            DependencyKey.NamedList(scope.SiteId, scope.WebId, value), DependencyTypes.ListOrLibrary, Origin.Site, value,
            scope.WebPath, ReadAs.None, where with { Location = value })
        {
            ContainerKey = scope.WebKey,
            Content = DependencyContent.Answer(state)
        };
    }

    // A column of the library that holds the listed page. SharePoint finds the column a control names by its internal
    // name or id, else by its title; among columns with that title, the ordinal-first internal name is taken.
    private async Task<Target?> ColumnAsync(
        IWalkStore store,
        FoundReference found,
        PageScope scope,
        CancellationToken cancellationToken)
    {
        string value = found.Value.Trim();
        if (value.Length == 0)
            return null;

        if (scope.LibraryKey is not DependencyKey libraryKey)
        {
            return new Target(
                scope.WebKey.Child("column", value), DependencyTypes.Column, Origin.Site, value, scope.WebPath,
                ReadAs.None, new WhereItLives(scope.SiteUrl, scope.WebUrl, "", value, ""))
            {
                ContainerKey = scope.WebKey,
                Content = DependencyContent.Answer(ReadState.Missing)
            };
        }

        WalkNode library = await ReachAsync(store, LibraryOf(scope, libraryKey), cancellationToken);
        string id = value.Trim('{', '}');
        ColumnEntry? column = library.Columns.FirstOrDefault(entry =>
                                  string.Equals(entry.InternalName, value, StringComparison.OrdinalIgnoreCase) ||
                                  Guid.TryParse(id, out Guid named) && entry.Id == named) ??
                              library.Columns
                                  .Where(entry => string.Equals(entry.Title, value, StringComparison.OrdinalIgnoreCase))
                                  .OrderBy(entry => entry.InternalName, StringComparer.Ordinal)
                                  .FirstOrDefault();
        string name = column?.InternalName ?? value;
        DependencyContent content = column is not null
            ? new DependencyContent
            {
                Facts = new SourceFacts { DisplayName = column.Title, TypeDetail = column.ColumnType, Id = column.Id.ToString("D") }
            }
            : DependencyContent.Answer(
                library.State == ReadState.Complete ? ReadState.Missing : library.State);
        return new Target(
            libraryKey.Child("column", name), DependencyTypes.Column, Origin.Site, name, scope.WebPath, ReadAs.None,
            WhereItLives.Unknown)
        {
            ContainerKey = libraryKey,
            Content = content,
            PendingJsLink = string.IsNullOrWhiteSpace(column?.JSLink) ? null : column.JSLink,
            HolderKey = library.Key,
            Display = column?.Title ?? name
        };
    }

    // A navigation menu of the listed page's web: it shows the navigation of the web it renders in.
    private async Task<Target?> NavigationAsync(
        IWalkStore store,
        FoundReference found,
        PageScope scope,
        CancellationToken cancellationToken)
    {
        string value = found.Value.Trim();
        if (value.Length == 0)
            return null;

        WalkNode web = await ReachAsync(store, WebOf(scope), cancellationToken);
        return new Target(
            scope.WebKey.Child("navigation", value), DependencyTypes.NavigationMenu, Origin.Site, value, scope.WebPath,
            ReadAs.None, new WhereItLives(scope.SiteUrl, scope.WebUrl, WhereItLives.Navigation, value, ""))
        {
            ContainerKey = scope.WebKey,
            Content = DependencyContent.Answer(web.State)
        };
    }

    private static Target WebOf(PageScope scope) =>
        new(scope.WebKey, DependencyTypes.Web, Origin.Site, scope.WebUrl, scope.WebPath, ReadAs.Web,
            new WhereItLives(scope.SiteUrl, scope.WebUrl, "", "", "")) { ContainerKey = scope.SiteKey };

    private static Target LibraryOf(PageScope scope, DependencyKey key) =>
        new(key, DependencyTypes.ListOrLibrary, Origin.Site, "", scope.WebPath, ReadAs.ListSchema,
            new WhereItLives(scope.SiteUrl, scope.WebUrl, "", "", "")) { ContainerKey = scope.WebKey };

    private async Task<WalkNode> ReachAsync(
        IWalkStore store,
        Target target,
        CancellationToken cancellationToken,
        bool eagerRead = true)
    {
        if (store.TryGetNode(target.Key) is WalkNode known)
        {
            bool mutated = false;
            if (!known.Listed && Better(target.Name, known.Name))
            {
                known.Name = target.Name;
                mutated = true;
                if (known.PathNamed && known.Origin == Origin.Site)
                {
                    string newFolder = PathLocator.Folder(target.Name);
                    if (!string.Equals(newFolder, known.Folder, StringComparison.Ordinal))
                    {
                        known.Folder = newFolder;
                        folderChanged = true;
                        dirtyKeys.Add(known.Key.Value);
                    }
                }
            }

            if (target.Display is not null && (known.Display is null || Better(target.Display, known.Display)))
            {
                known.Display = target.Display;
                mutated = true;
            }

            if (DependencyTypeTable.Rank(target.Type) < DependencyTypeTable.Rank(known.Type))
            {
                known.Type = target.Type;
                mutated = true;
                dirtyKeys.Add(known.Key.Value);
            }

            if (known.Upgradable && Strength(target.Read) > Strength(known.Read))
            {
                known.Read = target.Read;
                known.PendingRead = true;
                mutated = true;
                dirtyKeys.Add(known.Key.Value);
            }

            if (mutated)
                store.UpsertNode(known);

            if (eagerRead)
                await EnsureReadAsync(store, known, cancellationToken);

            return known;
        }

        bool defer = !eagerRead &&
            (target.PendingJsLink is not null || (target.Content is null && target.Read != ReadAs.None));
        DependencyContent content = target.PendingJsLink is not null
            ? target.Content!
            : defer
                ? DependencyContent.NotRequested
                : Scanned(target.Content ?? (target.Read == ReadAs.None
                    ? DependencyContent.NotRequested
                    : await source.ReadAsync(target.Key, target.Read, cancellationToken)));
        WalkNode entry = new(
            target.Key, target.Type, target.Origin, target.Name, target.Folder, target.Read)
        {
            State = content.State,
            Where = target.Where,
            Facts = content.Facts,
            Lists = content.Lists,
            Columns = content.Columns,
            ContainerKey = target.ContainerKey,
            HolderKey = target.HolderKey,
            TypeDetail = target.TypeDetail,
            Upgradable = target.Upgradable,
            PathNamed = target.PathNamed,
            Display = target.Display,
            PendingRead = target.PendingJsLink is not null || defer,
            PendingJsLink = target.PendingJsLink,
            ScannedWithParent = target.Content is not null && target.PendingJsLink is null,
            ReferencesTruncated = content.ReferencesTruncated
        };
        store.UpsertNode(entry);
        if (content.Found is not null)
            StoreScan(store, entry.Key, content, scannedWithParent: entry.ScannedWithParent);

        if (eagerRead)
            await EnsureReadAsync(store, entry, cancellationToken);
        return entry;
    }

    private static string FolderOf(IWalkStore store, WalkNode node) =>
        node.HolderKey is DependencyKey hk && store.TryGetNode(hk) is { } holder
            ? FolderOf(store, holder)
            : node.Folder;

    // Whether a name is a better choice than another: a name beats an id, an id beats nothing, and otherwise the
    // ordinal-first spelling wins.
    private static bool Better(string candidate, string current)
    {
        int rank = NameRank(candidate).CompareTo(NameRank(current));
        return rank < 0 || rank == 0 && string.CompareOrdinal(candidate, current) < 0;
    }

    private static int NameRank(string name) =>
        string.IsNullOrWhiteSpace(name) ? 2 : Guid.TryParse(name.Trim('{', '}'), out _) ? 1 : 0;

    private static int Strength(ReadAs read) => read switch
    {
        ReadAs.FileFacts => 1,
        ReadAs.FileText => 2,
        _ => 0
    };

    private static bool IsPart(string type) =>
        type is DependencyTypes.WebPartZone or DependencyTypes.WebPart or DependencyTypes.HtmlContent;

    private static WhereItLives WhereOf(IWalkStore store, WalkNode entry, string? shown)
    {
        WhereItLives placed;
        if (entry.HolderKey is DependencyKey hk && store.TryGetNode(hk) is { } holder)
        {
            WhereItLives at = WhereOf(store, holder, store.TryGetShownApart(holder.Key.Value));
            string display = shown ?? entry.Display ?? entry.Name;
            placed = entry.Type switch
            {
                DependencyTypes.WebPartZone or DependencyTypes.WebPart or DependencyTypes.HtmlContent =>
                    at with { Part = IsPart(holder.Type) ? at.Part : display },
                DependencyTypes.WebSetting => at with { Location = WhereItLives.WebSettings, Item = display, Part = "" },
                DependencyTypes.Feature => at with { Location = WhereItLives.Features, Item = display, Part = "" },
                DependencyTypes.CustomAction when holder.Type == DependencyTypes.ListOrLibrary =>
                    at with { Item = display, Part = "" },
                DependencyTypes.CustomAction => at with { Location = WhereItLives.CustomActions, Item = display, Part = "" },
                DependencyTypes.NavigationMenu => at with { Location = WhereItLives.Navigation, Item = display, Part = "" },
                _ => at with { Item = display, Part = "" }
            };
        }
        else if (entry.PathNamed)
        {
            placed = entry.Where with { Item = entry.Name };
        }
        else if (entry.Type == DependencyTypes.ListOrLibrary)
        {
            placed = entry.Where with { Location = NameRank(entry.Name) == 0 ? entry.Name : "" };
        }
        else
        {
            placed = entry.Where;
        }

        SourceFacts facts = entry.Facts;
        return new WhereItLives(
            facts.SiteUrl ?? placed.SiteUrl,
            facts.WebUrl ?? placed.WebUrl,
            facts.Location ?? placed.Location,
            facts.Item ?? placed.Item,
            facts.Part ?? placed.Part);
    }

    private static string? LevelOf(IWalkStore store, WalkNode entry)
    {
        if (entry.HolderKey is not DependencyKey hk || store.TryGetNode(hk) is not { } holder)
            return null;

        return entry.Type switch
        {
            DependencyTypes.WebPartZone or DependencyTypes.WebPart or DependencyTypes.HtmlContent =>
                IsPart(holder.Type) ? null : nameof(WhereItLives.Part),
            DependencyTypes.WebSetting => WhereItLives.WebSettings,
            DependencyTypes.Feature => WhereItLives.Features,
            DependencyTypes.CustomAction when holder.Type != DependencyTypes.ListOrLibrary => WhereItLives.CustomActions,
            DependencyTypes.NavigationMenu => WhereItLives.Navigation,
            _ => nameof(WhereItLives.Item)
        };
    }

    // The site collection URL of a path that was not read, from the listed pages' site collections. The root site
    // collection is not assumed for a path under /sites/ or /teams/.
    private string SiteFor(string host, string path)
    {
        foreach (ScopeEntry scope in scopes)
        {
            if (!string.Equals(scope.Host, host, StringComparison.OrdinalIgnoreCase))
                continue;

            string site = scope.SitePath.TrimEnd('/');
            if (site.Length == 0)
            {
                if (!path.StartsWith("/sites/", StringComparison.OrdinalIgnoreCase) &&
                    !path.StartsWith("/teams/", StringComparison.OrdinalIgnoreCase))
                    return scope.SiteUrl;
            }
            else if (path.Equals(site, StringComparison.OrdinalIgnoreCase) ||
                     path.StartsWith(site + "/", StringComparison.OrdinalIgnoreCase))
            {
                return scope.SiteUrl;
            }
        }

        return "";
    }

    private static Dependency ToDependency(
        IWalkStore store,
        WalkNode entry,
        string? shown)
    {
        SourceFacts facts = entry.Facts;
        string name = facts.Name ?? (entry.Name.Length > 0 ? entry.Name : entry.Key.Value);
        ReadState state = entry.PendingRead && entry.State == ReadState.Complete
            ? ReadState.NotRequested
            : entry.State;
        return Dependency.Create(
            entry.Key,
            entry.Type,
            facts.TypeDetail ?? Detail(entry.Type, name, entry.TypeDetail),
            entry.Origin,
            facts.ContainerKey ?? entry.ContainerKey,
            name,
            facts.DisplayName ?? Leaf(name),
            state,
            facts.CustomizedPageStatus,
            facts.Length,
            facts.Sha256,
            WhereOf(store, entry, shown).Filled(),
            viewUrl: facts.Url,
            listedUrl: entry.ListedUrl);
    }

    // The type detail the walk can tell by itself: the file type by its extension, the class name of a handler.
    private static string Detail(string type, string name, string? fallback)
    {
        if (type == DependencyTypes.PageHandler)
            return name[(name.LastIndexOf('.') + 1)..];
        if (type != DependencyTypes.File)
            return fallback ?? "";

        string leaf = Leaf(name);
        int dot = leaf.LastIndexOf('.');
        return (dot < 0 ? "" : leaf[dot..].ToLowerInvariant()) switch
        {
            ".js" => "Script",
            ".css" => "Style sheet",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".svg" or ".ico" or ".webp" => "Image",
            ".xsl" or ".xslt" => "XSL",
            _ => "Other"
        };
    }

    private static string Leaf(string name)
    {
        string trimmed = name.TrimEnd('/');
        string leaf = trimmed[(trimmed.LastIndexOf('/') + 1)..];
        return leaf.Length > 0 ? leaf : name;
    }

    private static async IAsyncEnumerable<string> ToAsync(IEnumerable<string> items)
    {
        foreach (string item in items)
            yield return item;
        await Task.CompletedTask;
    }

    // Where a reference leads, before the walk has an entry for it.
    private sealed record Target(
        DependencyKey Key,
        string Type,
        Origin Origin,
        string Name,
        string Folder,
        ReadAs Read,
        WhereItLives Where)
    {
        public DependencyKey? ContainerKey { get; init; }

        public DependencyContent? Content { get; init; }

        public string? TypeDetail { get; init; }

        public bool Upgradable { get; init; }

        public bool PathNamed { get; init; }

        public DependencyKey? HolderKey { get; init; }

        public string? Display { get; init; }

        public string? PendingJsLink { get; init; }
    }
}
