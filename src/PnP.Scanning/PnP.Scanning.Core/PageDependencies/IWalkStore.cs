#nullable enable
namespace PnP.Scanning.Core.PageDependencies;

/// <summary>
/// Persistence abstraction for <see cref="DependencyWalk"/> state. Pure unit tests use <see cref="InMemoryWalkStore"/>
/// while production collection and analysis inject a disk-backed SQLite implementation so tens of thousands of classic
/// pages run in O(1) RAM without pulling storage dependencies into the pure walk library.
/// </summary>
internal interface IWalkStore : IDisposable
{
    int PatternVersion { get; }

    void BeginBatch();
    void CommitBatch();

    void AddListedPage(DependencyKey key, string url, string path, string sitePrefix = "");
    int CountListedPages();
    int CountUsedDependencies();

    IEnumerable<string> StreamDistinctSitePrefixes();
    List<ListedPageEntry> ReadSiteWave(string sitePrefix, string? afterPageKey, int maxCount);
    IEnumerable<ListedPageEntry> StreamListedPages();
    ListedPageEntry? TryGetListedPage(string pageKey);
    void UpdateListedPageRead(DependencyKey key, PageScope? scope, SourceFacts facts, ReadState state);
    void SetPageStopped(DependencyKey key, bool stopped);
    List<ScopeEntry> LoadOrderedScopes();

    WalkNode? TryGetNode(DependencyKey key);
    WalkNode? TryGetNode(string key);
    void UpsertNode(WalkNode node);

    CachedScan? TryGetScan(DependencyKey key);
    void PutScan(DependencyKey key, IReadOnlyList<FoundReference> found, int refCount, long refChars, bool scannedWithParent);
    IEnumerable<FoundReference> SnapshotCachedReferences();

    void InsertRef(Reference reference);
    void InsertPageDep(DependencyKey pageKey, DependencyKey depKey, int depth, string appliesThrough);
    void InsertPageIncoming(DependencyKey pageKey, string toKey, string fromKey);
    void ClearPageTraversal(DependencyKey pageKey);
    void ClearAllTraversal();
    List<string> FindPagesReaching(IReadOnlyCollection<string> dirtyKeys);

    void FinalizeMaterialization(
        Func<WalkNode, string?> levelOf,
        Func<WalkNode, string?, Dependency> materializeDependency);

    string? TryGetShownApart(string key);
    (ReadState State, int DependencyCount)? TryGetListedPageOutcome(string pageKey);

    IEnumerable<WalkNode> StreamUsedNodes();
    IEnumerable<ListedPage> StreamListedPageModels();
    IEnumerable<DependencyPageRow> StreamPageRows(Guid scanId);
    IEnumerable<Reference> StreamReferences();
    IEnumerable<DependencyReferenceRow> StreamReferenceRows(Guid scanId);
    IEnumerable<PageDependency> StreamPageDependencies();
    IReadOnlyList<Reference> GetReferencesTo(DependencyKey key);
    IReadOnlyList<Reference> GetReferencesFrom(DependencyKey key);
}

internal sealed record ListedPageEntry(
    DependencyKey PageKey,
    string ListedUrl,
    string Path,
    PageScope? Scope,
    string SiteUrl,
    string WebUrl,
    string PageType,
    ReadState ReadState,
    bool Stopped);

internal sealed record ScopeEntry(string Host, string SitePath, string SiteUrl);

internal sealed record CachedScan(IReadOnlyList<FoundReference> Found, int RefCount, long RefChars, bool ScannedWithParent);

internal sealed class WalkNode(
    DependencyKey key,
    string type,
    Origin origin,
    string name,
    string folder,
    ReadAs read)
{
    internal DependencyKey Key { get; } = key;
    internal string Type { get; set; } = type;
    internal Origin Origin { get; } = origin;
    internal string Name { get; set; } = name;
    internal string? Display { get; set; }
    internal string Folder { get; set; } = folder;
    internal ReadAs Read { get; set; } = read;
    internal ReadState State { get; set; } = ReadState.Complete;
    internal DependencyKey? ContainerKey { get; set; }
    internal DependencyKey? HolderKey { get; set; }
    internal string? TypeDetail { get; set; }
    internal bool Upgradable { get; set; }
    internal bool PathNamed { get; set; }
    internal bool Listed { get; set; }
    internal string? ListedUrl { get; set; }
    internal bool PendingRead { get; set; }
    internal string? PendingJsLink { get; set; }
    internal bool ScannedWithParent { get; set; }
    internal bool ReferencesTruncated { get; set; }
    internal WhereItLives Where { get; set; } = WhereItLives.Unknown;
    internal SourceFacts Facts { get; set; } = SourceFacts.None;
    internal IReadOnlyList<ListEntry> Lists { get; set; } = [];
    internal IReadOnlyList<ColumnEntry> Columns { get; set; } = [];
}

/// <summary>
/// Pure in-memory <see cref="IWalkStore"/> used by unit tests and small direct walks without any storage dependency.
/// </summary>
internal sealed class InMemoryWalkStore(ReferencePatterns patterns) : IWalkStore
{
    private readonly Dictionary<string, (ListedPageEntry Entry, string SitePrefix)> listed = new(StringComparer.Ordinal);
    private readonly Dictionary<(string HostLower, string SitePathLower), ScopeEntry> scopes = new();
    private readonly Dictionary<string, WalkNode> nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachedScan> scans = new(StringComparer.Ordinal);
    private readonly HashSet<Reference> refs = [];
    private readonly Dictionary<(string PageKey, string DepKey), (int Depth, string AppliesThrough)> pageDeps = new();
    private readonly Dictionary<string, Dictionary<string, HashSet<string>>> pageIncoming = new(StringComparer.Ordinal);
    private readonly SortedSet<string> usedKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> shownApart = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Type, string DisplayName, string CleanName, string ContainerKey)> depMeta = new(StringComparer.Ordinal);

    public int PatternVersion => patterns.Version;
    public void BeginBatch() { }
    public void CommitBatch() { }

    public void AddListedPage(DependencyKey key, string url, string path, string sitePrefix = "")
    {
        if (listed.TryGetValue(key.Value, out var existing))
        {
            if (string.CompareOrdinal(url, existing.Entry.ListedUrl) < 0)
                listed[key.Value] = (existing.Entry with { ListedUrl = url }, existing.SitePrefix);
        }
        else
        {
            listed[key.Value] = (new ListedPageEntry(key, url, path, null, "", "", "", ReadState.Complete, false), sitePrefix);
        }
    }

    public int CountListedPages() => listed.Count;
    public int CountUsedDependencies() => usedKeys.Count;

    public IEnumerable<string> StreamDistinctSitePrefixes() =>
        listed.Values.Select(v => v.SitePrefix).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();

    public List<ListedPageEntry> ReadSiteWave(string sitePrefix, string? afterPageKey, int maxCount) =>
        listed.Values
            .Where(v => v.SitePrefix == sitePrefix && (afterPageKey is null || string.CompareOrdinal(v.Entry.PageKey.Value, afterPageKey) > 0))
            .OrderBy(v => v.Entry.PageKey.Value, StringComparer.Ordinal)
            .Take(maxCount)
            .Select(v => v.Entry)
            .ToList();

    public IEnumerable<ListedPageEntry> StreamListedPages() =>
        listed.Values.OrderBy(v => v.Entry.PageKey.Value, StringComparer.Ordinal).Select(v => v.Entry).ToArray();

    public ListedPageEntry? TryGetListedPage(string pageKey) =>
        listed.TryGetValue(pageKey, out var item) ? item.Entry : null;

    public void UpdateListedPageRead(DependencyKey key, PageScope? scope, SourceFacts facts, ReadState state)
    {
        if (listed.TryGetValue(key.Value, out var existing))
        {
            listed[key.Value] = (existing.Entry with
            {
                Scope = scope,
                SiteUrl = scope?.SiteUrl ?? facts.SiteUrl ?? "",
                WebUrl = scope?.WebUrl ?? facts.WebUrl ?? "",
                PageType = facts.TypeDetail ?? "",
                ReadState = state
            }, existing.SitePrefix);
        }

        if (scope is not null)
        {
            scopes.TryAdd(
                (scope.Host.ToLowerInvariant(), scope.SitePath.ToLowerInvariant()),
                new ScopeEntry(scope.Host, scope.SitePath, scope.SiteUrl));
        }
    }

    public void SetPageStopped(DependencyKey key, bool stopped)
    {
        if (listed.TryGetValue(key.Value, out var existing))
            listed[key.Value] = (existing.Entry with { Stopped = stopped }, existing.SitePrefix);
    }

    public List<ScopeEntry> LoadOrderedScopes() =>
        scopes.Values
            .OrderBy(s => s.Host, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(s => s.SitePath.Length)
            .ThenBy(s => s.SitePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public WalkNode? TryGetNode(DependencyKey key) => TryGetNode(key.Value);
    public WalkNode? TryGetNode(string key) => nodes.TryGetValue(key, out WalkNode? node) ? node : null;
    public void UpsertNode(WalkNode node) => nodes[node.Key.Value] = node;

    public CachedScan? TryGetScan(DependencyKey key) => scans.TryGetValue(key.Value, out CachedScan? scan) ? scan : null;

    public void PutScan(DependencyKey key, IReadOnlyList<FoundReference> found, int refCount, long refChars, bool scannedWithParent) =>
        scans[key.Value] = new CachedScan(found, refCount, refChars, scannedWithParent);

    public IEnumerable<FoundReference> SnapshotCachedReferences()
    {
        foreach (CachedScan scan in scans.Values)
        {
            if (scan.ScannedWithParent)
                continue;
            foreach (FoundReference found in WalkNestedFound(scan.Found))
                yield return found;
        }
    }

    private static IEnumerable<FoundReference> WalkNestedFound(IReadOnlyList<FoundReference> list)
    {
        foreach (FoundReference found in list)
        {
            yield return found;
            if (found.InHand?.Found is { Count: > 0 } nested)
            {
                foreach (FoundReference inner in WalkNestedFound(nested))
                    yield return inner;
            }
        }
    }

    public void InsertRef(Reference reference) => refs.Add(reference);

    public void InsertPageDep(DependencyKey pageKey, DependencyKey depKey, int depth, string appliesThrough) =>
        pageDeps[(pageKey.Value, depKey.Value)] = (depth, appliesThrough);

    public void InsertPageIncoming(DependencyKey pageKey, string toKey, string fromKey)
    {
        if (!pageIncoming.TryGetValue(pageKey.Value, out var byTo))
        {
            byTo = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            pageIncoming[pageKey.Value] = byTo;
        }

        if (!byTo.TryGetValue(toKey, out var froms))
        {
            froms = new HashSet<string>(StringComparer.Ordinal);
            byTo[toKey] = froms;
        }

        froms.Add(fromKey);
    }

    public void ClearPageTraversal(DependencyKey pageKey)
    {
        foreach (var pair in pageDeps.Keys.Where(k => k.PageKey == pageKey.Value).ToArray())
            pageDeps.Remove(pair);
        pageIncoming.Remove(pageKey.Value);
        SetPageStopped(pageKey, false);
    }

    public void ClearAllTraversal()
    {
        refs.Clear();
        pageDeps.Clear();
        pageIncoming.Clear();
        foreach (string key in listed.Keys.ToArray())
            listed[key] = (listed[key].Entry with { Stopped = false }, listed[key].SitePrefix);
    }

    public List<string> FindPagesReaching(IReadOnlyCollection<string> dirtyKeys)
    {
        HashSet<string> dirty = new(dirtyKeys, StringComparer.Ordinal);
        HashSet<string> affected = new(StringComparer.Ordinal);
        foreach ((string pk, string dk) in pageDeps.Keys)
        {
            if (dirty.Contains(dk))
                affected.Add(pk);
        }

        foreach (string pk in listed.Keys)
        {
            if (dirty.Contains(pk))
                affected.Add(pk);
        }

        List<string> ordered = affected.ToList();
        ordered.Sort(StringComparer.Ordinal);
        return ordered;
    }

    public void FinalizeMaterialization(
        Func<WalkNode, string?> levelOf,
        Func<WalkNode, string?, Dependency> materializeDependency)
    {
        usedKeys.Clear();
        shownApart.Clear();
        depMeta.Clear();

        foreach (string pk in listed.Keys)
            usedKeys.Add(pk);
        foreach (Reference r in refs)
            usedKeys.Add(r.ToKey.Value);

        var groups = usedKeys
            .Select(k => nodes[k])
            .Where(n => n.HolderKey is not null && levelOf(n) is not null)
            .GroupBy(n => (n.HolderKey!.Value.Value, levelOf(n)!, (n.Display ?? n.Name).ToUpperInvariant()));
        foreach (var g in groups)
        {
            if (g.Count() < 2)
                continue;
            foreach (WalkNode n in g)
            {
                string display = n.Display ?? n.Name;
                if (!string.Equals(display, n.Name, StringComparison.OrdinalIgnoreCase))
                    shownApart[n.Key.Value] = $"{display} ({n.Name})";
            }
        }

        foreach (string k in usedKeys)
        {
            WalkNode n = nodes[k];
            Dependency dep = materializeDependency(n, TryGetShownApart(k));
            depMeta[k] = (
                dep.Type,
                dep.DisplayName,
                DependencyTables.CleanTreeLabel(dep.DisplayName, dep.Name, dep.Type),
                dep.ContainerKey?.Value ?? "");
        }
    }

    public string? TryGetShownApart(string key) => shownApart.TryGetValue(key, out string? v) ? v : null;

    public (ReadState State, int DependencyCount)? TryGetListedPageOutcome(string pageKey)
    {
        if (!listed.TryGetValue(pageKey, out var item))
            return null;
        int count = pageDeps.Keys.Count(k => k.PageKey == pageKey);
        return (item.Entry.Stopped ? ReadState.TooLarge : item.Entry.ReadState, count);
    }

    public IEnumerable<WalkNode> StreamUsedNodes() => usedKeys.Select(k => nodes[k]);

    public IEnumerable<ListedPage> StreamListedPageModels() =>
        listed.Values
            .OrderBy(v => v.Entry.PageKey.Value, StringComparer.Ordinal)
            .Select(v => new ListedPage(
                v.Entry.PageKey,
                v.Entry.ListedUrl,
                v.Entry.Path,
                v.Entry.SiteUrl,
                v.Entry.WebUrl,
                v.Entry.PageType,
                v.Entry.Stopped ? ReadState.TooLarge : v.Entry.ReadState));

    public IEnumerable<DependencyPageRow> StreamPageRows(Guid scanId) =>
        listed.Values
            .OrderBy(v => v.Entry.PageKey.Value, StringComparer.Ordinal)
            .Select(v => new DependencyPageRow(
                scanId,
                v.Entry.PageKey.Value,
                string.IsNullOrWhiteSpace(v.Entry.SiteUrl) ? WhereItLives.NotApplicable : v.Entry.SiteUrl,
                string.IsNullOrWhiteSpace(v.Entry.WebUrl) ? WhereItLives.NotApplicable : v.Entry.WebUrl,
                v.Entry.Path,
                v.Entry.PageType,
                v.Entry.Stopped ? ReadState.TooLarge : v.Entry.ReadState,
                pageDeps.Keys.Count(k => k.PageKey == v.Entry.PageKey.Value)));

    public IEnumerable<Reference> StreamReferences() =>
        refs.OrderBy(r => r.FromKey)
            .ThenBy(r => r.ToKey)
            .ThenBy(r => r.FoundIn, StringComparer.Ordinal)
            .ThenBy(r => r.Attribute, StringComparer.Ordinal)
            .ThenBy(r => r.Line)
            .ThenBy(r => r.ReferenceAsWritten, StringComparer.Ordinal)
            .ThenBy(r => r.Occurrence);

    public IEnumerable<DependencyReferenceRow> StreamReferenceRows(Guid scanId) =>
        StreamReferences().Select(r => new DependencyReferenceRow(
            scanId,
            DependencyTables.ReferenceKey(r),
            r.FromKey.Value,
            r.ToKey.Value,
            r.FoundIn,
            r.Attribute,
            r.ReferenceAsWritten,
            r.Line > 0 ? r.Line : null,
            depMeta[r.FromKey.Value].DisplayName,
            depMeta[r.ToKey.Value].DisplayName));

    public IEnumerable<PageDependency> StreamPageDependencies()
    {
        Dictionary<string, (string Type, string CleanName, string ContainerKey)> meta = depMeta.ToDictionary(
            kv => kv.Key,
            kv => (kv.Value.Type, kv.Value.CleanName, kv.Value.ContainerKey),
            StringComparer.Ordinal);
        foreach (string pk in listed.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var rows = pageDeps
                .Where(kv => kv.Key.PageKey == pk)
                .OrderBy(kv => kv.Key.DepKey, StringComparer.Ordinal)
                .ToList();
            if (rows.Count == 0)
                continue;

            Dictionary<string, (int Depth, string AppliesThrough)> depths =
                rows.ToDictionary(kv => kv.Key.DepKey, kv => kv.Value, StringComparer.Ordinal);
            Dictionary<string, List<string>> incoming = pageIncoming.TryGetValue(pk, out var byTo)
                ? byTo.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.Ordinal)
                : new Dictionary<string, List<string>>(StringComparer.Ordinal);

            DependencyKey pageKey = new(pk);
            foreach (var kv in rows)
            {
                string parent = DependencyTables.ResolveParentKey(
                    pk, kv.Key.DepKey, kv.Value.Depth, kv.Value.AppliesThrough, depths, incoming, meta);
                yield return new PageDependency(
                    pageKey, new DependencyKey(kv.Key.DepKey), kv.Value.Depth, kv.Value.AppliesThrough, new DependencyKey(parent));
            }
        }
    }

    public IReadOnlyList<Reference> GetReferencesTo(DependencyKey key) =>
        StreamReferences().Where(r => r.ToKey == key).ToList();

    public IReadOnlyList<Reference> GetReferencesFrom(DependencyKey key) =>
        StreamReferences().Where(r => r.FromKey == key).ToList();

    public void Dispose() { }
}
