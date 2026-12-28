#nullable enable
namespace PnP.Scanning.Core.PageDependencies;

/// <summary>
/// Disposable handle over a completed disk-backed <see cref="IWalkStore"/>. Streams report rows, rule inputs,
/// and listed-page outcomes in O(1) RAM and deletes its temp SQLite store on <see cref="Dispose"/>.
/// </summary>
internal sealed class WalkSession(
    IWalkStore store,
    Func<WalkNode, string?, Dependency> toDependency) : IDisposable
{
    internal int ListedPageCount => store.CountListedPages();
    internal int DependencyCount => store.CountUsedDependencies();
    internal int PatternVersion => store.PatternVersion;

    internal (ReadState State, int DependencyCount)? TryGetListedPageOutcome(string pageKey) =>
        store.TryGetListedPageOutcome(pageKey);

    internal IEnumerable<Dependency> StreamDependencies()
    {
        foreach (WalkNode node in store.StreamUsedNodes())
            yield return toDependency(node, store.TryGetShownApart(node.Key.Value));
    }

    internal IEnumerable<DependencyPageRow> StreamPageRows(Guid scanId) => store.StreamPageRows(scanId);
    internal IEnumerable<DependencyReferenceRow> StreamReferenceRows(Guid scanId) => store.StreamReferenceRows(scanId);
    internal IEnumerable<PageDependency> StreamPageDependencies() => store.StreamPageDependencies();
    internal IReadOnlyList<Reference> GetReferencesTo(DependencyKey key) => store.GetReferencesTo(key);
    internal IReadOnlyList<Reference> GetReferencesFrom(DependencyKey key) => store.GetReferencesFrom(key);

    internal DependencyGraph BuildGraph() =>
        new(
            store.StreamListedPageModels().ToList(),
            StreamDependencies().ToList(),
            store.StreamReferences().ToList(),
            StreamPageDependencies().ToList(),
            store.PatternVersion);

    public void Dispose() => store.Dispose();
}
