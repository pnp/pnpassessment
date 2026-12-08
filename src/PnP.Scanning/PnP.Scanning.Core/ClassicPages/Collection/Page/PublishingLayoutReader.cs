using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using PnP.Scanning.Core.ClassicPages.Collection.Module;
using PnP.Scanning.Core.ClassicPages.Compatibility.Legacy;
using PnP.Scanning.Core.Discovery;
#nullable enable
using PnP.Scanning.Core.ClassicPages.Contracts.Page;

namespace PnP.Scanning.Core.ClassicPages.Collection.Page;

/// <summary>
/// Caches each site's distinct publishing-layout status with deterministic LRU eviction so active sites keep their
/// seeded entries while cross-tenant memory remains strictly O(1).
/// </summary>
internal sealed class PublishingLayoutReader(int maxEntries = 4096)
{
    private readonly int capacity = Math.Max(1, maxEntries);
    private readonly object observedLock = new();
    private readonly Dictionary<(Guid Site, string Path), LinkedListNode<((Guid Site, string Path) Key, string Status)>>
        observed = new();
    private readonly LinkedList<((Guid Site, string Path) Key, string Status)> observedOrder = new();

    private readonly object readsLock = new();
    private readonly Dictionary<(Guid Site, string Path), LinkedListNode<((Guid Site, string Path) Key, Lazy<Task<ClassicPublishingLayoutSource>> Task)>>
        reads = new();
    private readonly LinkedList<((Guid Site, string Path) Key, Lazy<Task<ClassicPublishingLayoutSource>> Task)> readsOrder = new();

    /// <summary>
    /// Seeds observed native layout status for masterpage/layout paths with LRU eviction (never wiping active sites).
    /// </summary>
    internal void Seed(Guid site, string? path, string? status)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(status) ||
            !path.Contains("/_catalogs/masterpage/", StringComparison.OrdinalIgnoreCase))
            return;
        (Guid Site, string Path) key = (site, path.ToUpperInvariant());
        lock (observedLock)
        {
            if (observed.TryGetValue(key, out LinkedListNode<((Guid Site, string Path) Key, string Status)>? existing))
            {
                observedOrder.Remove(existing);
                observedOrder.AddFirst(existing);
                return;
            }

            LinkedListNode<((Guid Site, string Path) Key, string Status)> node = new((key, status));
            observedOrder.AddFirst(node);
            observed.Add(key, node);
            while (observed.Count > capacity)
            {
                LinkedListNode<((Guid Site, string Path) Key, string Status)> oldest = observedOrder.Last!;
                observedOrder.RemoveLast();
                observed.Remove(oldest.Value.Key);
            }
        }
    }

    /// <summary>
    /// Resolves a layout within its site and shares one acquisition task per native site/path key using bounded LRU caching.
    /// </summary>
    internal Task<ClassicPublishingLayoutSource> ReadAsync(
        Guid site,
        Uri siteUrl,
        string url,
        Func<string, Task<string>> readStatus,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!PublishingLayoutStatusReader.TryResolveServerRelativeUrl(siteUrl, url, out string? path))
            return Task.FromResult(
                new ClassicPublishingLayoutSource(
                    url,
                    null,
                    null,
                    new SourceReadState("Failed", "Publishing layout URL is outside the selected site collection.")));
        (Guid Site, string Path) key = (site, path.ToUpperInvariant());
        Lazy<Task<ClassicPublishingLayoutSource>> entry;
        lock (readsLock)
        {
            if (reads.TryGetValue(key, out var existing))
            {
                readsOrder.Remove(existing);
                readsOrder.AddFirst(existing);
                entry = existing.Value.Task;
            }
            else
            {
                entry = new Lazy<Task<ClassicPublishingLayoutSource>>(async () =>
                {
                    string? raw = null;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        raw = TryGetObserved(key) ?? await readStatus(path).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        return new(path, raw, FileCustomizationStatus.Normalize(raw), SourceReadState.Complete);
                    }
                    catch (Exception error) when (error is not OperationCanceledException &&
                                                  !token.IsCancellationRequested)
                    {
                        return new(path, raw, null, ClassicContentReader.Failure(error));
                    }
                });
                LinkedListNode<((Guid Site, string Path) Key, Lazy<Task<ClassicPublishingLayoutSource>> Task)> node =
                    new((key, entry));
                readsOrder.AddFirst(node);
                reads.Add(key, node);
                while (reads.Count > capacity)
                {
                    var oldest = readsOrder.Last!;
                    readsOrder.RemoveLast();
                    reads.Remove(oldest.Value.Key);
                }
            }
        }

        return entry.Value;
    }

    private string? TryGetObserved((Guid Site, string Path) key)
    {
        lock (observedLock)
        {
            if (!observed.TryGetValue(key, out var node)) return null;
            observedOrder.Remove(node);
            observedOrder.AddFirst(node);
            return node.Value.Status;
        }
    }
}