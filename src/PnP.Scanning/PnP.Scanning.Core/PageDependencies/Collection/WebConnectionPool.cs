#nullable enable
namespace PnP.Scanning.Core.PageDependencies.Collection;

/// <summary>
/// Ref-counted bounded LRU pool for live SharePoint web connections. Distinct web URLs open concurrently without a
/// global lock, concurrent callers for the same web share one open attempt, idle connections are evicted and disposed
/// when capacity is exceeded, and an in-use connection is never disposed until its last active lease releases.
/// </summary>
internal sealed class WebConnectionPool<TConnection> : IDisposable
    where TConnection : class, IDisposable
{
    private readonly int maxOpenConnections;
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Entry> lru = new();
    private readonly Dictionary<string, PendingOpen> inflight = new(StringComparer.OrdinalIgnoreCase);
    private bool disposed;

    internal WebConnectionPool(int maxOpenConnections)
    {
        if (maxOpenConnections < 1)
            throw new ArgumentOutOfRangeException(nameof(maxOpenConnections));
        this.maxOpenConnections = maxOpenConnections;
    }

    /// <summary>Current number of live connections held in the pool (for diagnostics and tests).</summary>
    internal int OpenCount
    {
        get
        {
            lock (gate)
                return entries.Count;
        }
    }

    /// <summary>
    /// Acquires a lease on the connection for <paramref name="key"/>, opening it via <paramref name="openAsync"/> if
    /// not currently pooled. Calling <see cref="Lease.Dispose"/> returns the connection to the pool and triggers LRU
    /// eviction when over capacity.
    /// </summary>
    internal async Task<Lease> AcquireAsync(
        string key,
        Func<Task<TConnection>> openAsync,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        PendingOpen? pendingToJoin = null;
        PendingOpen? pendingToRun = null;

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);

            if (entries.TryGetValue(key, out Entry? existing))
            {
                existing.ActiveUsers++;
                TouchLocked(existing);
                return new Lease(this, existing);
            }

            if (inflight.TryGetValue(key, out PendingOpen? active))
            {
                active.Waiters++;
                pendingToJoin = active;
            }
            else
            {
                pendingToRun = new PendingOpen();
                inflight[key] = pendingToRun;
            }
        }

        if (pendingToRun is not null)
        {
            _ = CompleteOpenAsync(key, pendingToRun, openAsync);
            pendingToJoin = pendingToRun;
        }

        Entry opened;
        try
        {
            opened = await pendingToJoin!.Completion.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AbandonWaiter(pendingToJoin!);
            throw;
        }

        List<TConnection>? toDispose = null;
        lock (gate)
        {
            opened.PendingClaimers--;
            if (disposed)
            {
                if (opened.IsIdle && entries.Remove(opened.Key))
                {
                    lru.Remove(opened.Node);
                    (toDispose ??= []).Add(opened.Connection);
                }
            }
            else
            {
                opened.ActiveUsers++;
                TouchLocked(opened);
                return new Lease(this, opened);
            }
        }

        DisposeAll(toDispose);
        throw new ObjectDisposedException(nameof(WebConnectionPool<TConnection>));
    }

    /// <summary>
    /// Registers an already-opened connection (for example from a folder web probe) under <paramref name="key"/> and
    /// returns a lease on either the pooled instance or the newly registered one, disposing any redundant instance.
    /// </summary>
    internal Lease AdoptOrLease(string key, TConnection connection, out bool adopted)
    {
        TConnection? duplicate = null;
        List<TConnection>? evicted = null;
        Entry? entry = null;
        bool isDisposed = false;
        lock (gate)
        {
            if (disposed)
            {
                isDisposed = true;
                adopted = false;
            }
            else if (entries.TryGetValue(key, out Entry? existing))
            {
                existing.ActiveUsers++;
                TouchLocked(existing);
                duplicate = connection;
                adopted = false;
                entry = existing;
            }
            else
            {
                entry = new Entry(key, connection) { ActiveUsers = 1 };
                entry.Node = lru.AddLast(entry);
                entries[key] = entry;
                adopted = true;
                evicted = EvictOverflowLocked();
            }
        }

        if (isDisposed)
        {
            DisposeSafe(connection);
            throw new ObjectDisposedException(nameof(WebConnectionPool<TConnection>));
        }

        DisposeSafe(duplicate);
        DisposeAll(evicted);
        return new Lease(this, entry!);
    }

    private async Task CompleteOpenAsync(string key, PendingOpen pending, Func<Task<TConnection>> openAsync)
    {
        TConnection? created = null;
        try
        {
            created = await openAsync();
        }
        catch (Exception error)
        {
            lock (gate)
            {
                inflight.Remove(key);
                pending.Finished = true;
            }

            pending.Completion.TrySetException(error);
            _ = pending.Completion.Task.Exception;
            return;
        }

        TConnection? redundant = null;
        List<TConnection>? evicted = null;
        Entry? resolved = null;
        lock (gate)
        {
            inflight.Remove(key);
            pending.Finished = true;

            if (disposed)
            {
                redundant = created;
            }
            else if (entries.TryGetValue(key, out Entry? existing))
            {
                existing.PendingClaimers += pending.Waiters;
                TouchLocked(existing);
                redundant = created;
                resolved = existing;
            }
            else
            {
                Entry entry = new(key, created) { PendingClaimers = pending.Waiters };
                entry.Node = lru.AddLast(entry);
                entries[key] = entry;
                resolved = entry;
                evicted = EvictOverflowLocked();
            }

            pending.ResolvedEntry = resolved;
        }

        DisposeSafe(redundant);
        DisposeAll(evicted);

        if (resolved is not null)
        {
            pending.Completion.TrySetResult(resolved);
        }
        else
        {
            pending.Completion.TrySetException(new ObjectDisposedException(nameof(WebConnectionPool<TConnection>)));
            _ = pending.Completion.Task.Exception;
        }
    }

    private void AbandonWaiter(PendingOpen pending)
    {
        List<TConnection>? evicted = null;
        lock (gate)
        {
            if (!pending.Finished)
            {
                pending.Waiters--;
            }
            else if (pending.ResolvedEntry is Entry resolved)
            {
                resolved.PendingClaimers--;
                if (disposed && resolved.IsIdle && entries.Remove(resolved.Key))
                {
                    lru.Remove(resolved.Node);
                    (evicted ??= []).Add(resolved.Connection);
                }
                else
                {
                    evicted = EvictOverflowLocked();
                }
            }
        }

        DisposeAll(evicted);
    }

    private void Release(Entry entry)
    {
        List<TConnection>? evicted = null;
        lock (gate)
        {
            entry.ActiveUsers--;
            if (disposed)
            {
                if (entry.IsIdle && entries.Remove(entry.Key))
                {
                    lru.Remove(entry.Node);
                    (evicted ??= []).Add(entry.Connection);
                }
            }
            else
            {
                TouchLocked(entry);
                evicted = EvictOverflowLocked();
            }
        }

        DisposeAll(evicted);
    }

    private void TouchLocked(Entry entry)
    {
        if (entry.Node.List == lru)
            lru.Remove(entry.Node);
        lru.AddLast(entry.Node);
    }

    private List<TConnection>? EvictOverflowLocked()
    {
        List<TConnection>? evicted = null;
        if (entries.Count <= maxOpenConnections)
            return null;

        LinkedListNode<Entry>? cursor = lru.First;
        while (entries.Count > maxOpenConnections && cursor is not null)
        {
            LinkedListNode<Entry>? next = cursor.Next;
            Entry candidate = cursor.Value;
            if (candidate.IsIdle)
            {
                lru.Remove(cursor);
                entries.Remove(candidate.Key);
                (evicted ??= []).Add(candidate.Connection);
            }

            cursor = next;
        }

        return evicted;
    }

    private static void DisposeSafe(TConnection? item)
    {
        if (item is null)
            return;

        try
        {
            item.Dispose();
        }
        catch
        {
            // Best-effort cleanup of evicted or redundant connections.
        }
    }

    private static void DisposeAll(List<TConnection>? list)
    {
        if (list is null)
            return;

        foreach (TConnection item in list)
            DisposeSafe(item);
    }

    public void Dispose()
    {
        List<TConnection> idle = [];
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            LinkedListNode<Entry>? cursor = lru.First;
            while (cursor is not null)
            {
                LinkedListNode<Entry>? next = cursor.Next;
                if (cursor.Value.IsIdle)
                {
                    lru.Remove(cursor);
                    entries.Remove(cursor.Value.Key);
                    idle.Add(cursor.Value.Connection);
                }

                cursor = next;
            }
        }

        DisposeAll(idle);
    }

    internal sealed class Lease(WebConnectionPool<TConnection> pool, Entry entry) : IDisposable
    {
        private int released;

        internal TConnection Connection => entry.Connection;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                pool.Release(entry);
        }
    }

    internal sealed class Entry(string key, TConnection connection)
    {
        internal string Key { get; } = key;
        internal TConnection Connection { get; } = connection;
        internal LinkedListNode<Entry> Node { get; set; } = null!;
        internal int ActiveUsers { get; set; }
        internal int PendingClaimers { get; set; }
        internal bool IsIdle => ActiveUsers <= 0 && PendingClaimers <= 0;
    }

    private sealed class PendingOpen
    {
        internal TaskCompletionSource<Entry> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Waiters { get; set; } = 1;
        internal bool Finished { get; set; }
        internal Entry? ResolvedEntry { get; set; }
    }
}

/// <summary>
/// Simple bounded LRU cache for small metadata records (such as folder-to-web URL mappings and <c>WebFacts</c>) so
/// multi-thousand-site assessments stay in bounded O(1) RAM.
/// </summary>
internal sealed class BoundedCache<TKey, TValue>
    where TKey : notnull
{
    private readonly int capacity;
    private readonly object gate = new();
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> map;
    private readonly LinkedList<(TKey Key, TValue Value)> lru = new();

    internal BoundedCache(int capacity, IEqualityComparer<TKey>? comparer = null)
    {
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity = capacity;
        map = new Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>>(comparer);
    }

    internal bool TryGet(TKey key, out TValue value)
    {
        lock (gate)
        {
            if (map.TryGetValue(key, out LinkedListNode<(TKey Key, TValue Value)>? node))
            {
                lru.Remove(node);
                lru.AddLast(node);
                value = node.Value.Value;
                return true;
            }
        }

        value = default!;
        return false;
    }

    internal void Set(TKey key, TValue value)
    {
        lock (gate)
        {
            if (map.TryGetValue(key, out LinkedListNode<(TKey Key, TValue Value)>? existing))
            {
                existing.Value = (key, value);
                lru.Remove(existing);
                lru.AddLast(existing);
                return;
            }

            LinkedListNode<(TKey Key, TValue Value)> node = lru.AddLast((key, value));
            map[key] = node;
            while (map.Count > capacity && lru.First is not null)
            {
                LinkedListNode<(TKey Key, TValue Value)> oldest = lru.First;
                lru.RemoveFirst();
                map.Remove(oldest.Value.Key);
            }
        }
    }

    internal TValue[] SnapshotValues()
    {
        lock (gate)
            return lru.Select(item => item.Value).ToArray();
    }

    internal void Clear()
    {
        lock (gate)
        {
            map.Clear();
            lru.Clear();
        }
    }
}
