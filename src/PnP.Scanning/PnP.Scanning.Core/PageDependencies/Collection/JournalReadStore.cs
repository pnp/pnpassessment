#nullable enable
using System.Security.Cryptography;
using System.Text;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.PageDependencies.Collection;

/// <summary>
/// Keeps answers in the snapshot of a running collection and finds them again on restart. Buffers writes into bounded
/// batches committed inside a single SQLite transaction while guaranteeing immediate read-your-own-writes visibility
/// across concurrent workers.
/// </summary>
internal sealed class JournalReadStore(
    ICollectionJournal journal,
    Guid assessmentId,
    int maxBatchCount = JournalReadStore.DefaultBatchCount,
    long maxBatchBytes = JournalReadStore.DefaultBatchBytes) : IReadStore
{
    internal const int DefaultBatchCount = 32;
    internal const long DefaultBatchBytes = 2L * 1024 * 1024;

    private readonly object bufferGate = new();
    private readonly SemaphoreSlim flushGate = new(1, 1);
    private readonly List<(string Identity, CollectionRecord Record)> pending = [];
    private readonly Dictionary<string, byte[]> pendingByIdentity = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> flushingByIdentity = new(StringComparer.Ordinal);
    private long pendingBytes;

    /// <inheritdoc />
    public Task<bool> ContainsAsync(string identity, CancellationToken cancellationToken)
    {
        lock (bufferGate)
        {
            if (pendingByIdentity.ContainsKey(identity) || flushingByIdentity.ContainsKey(identity))
                return Task.FromResult(true);
        }

        return journal.ContainsIdentityAsync(identity, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<byte[]?> TryReadAsync(string identity, CancellationToken cancellationToken)
    {
        lock (bufferGate)
        {
            if (pendingByIdentity.TryGetValue(identity, out byte[]? pendingBytesHit))
                return pendingBytesHit;
            if (flushingByIdentity.TryGetValue(identity, out byte[]? flushingBytesHit))
                return flushingBytesHit;
        }

        return (await journal.TryReadByIdentityAsync(identity, cancellationToken))?.RawBytes;
    }

    /// <inheritdoc />
    public async Task KeepAsync(
        string identity,
        string read,
        AcquisitionStatus status,
        string? error,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        CollectionRecord record = new(
            new CollectedObservation(Id(identity), identity, null, status, VersionedJson.From(new { read }), bytes, error),
            VersionedJson.From(new { stage = "PageDependencyReads", lastRead = identity }));

        bool shouldFlush;
        lock (bufferGate)
        {
            if (!pendingByIdentity.ContainsKey(identity) && !flushingByIdentity.ContainsKey(identity))
            {
                pending.Add((identity, record));
                pendingByIdentity[identity] = bytes;
                pendingBytes += bytes.LongLength;
            }

            shouldFlush = pending.Count >= Math.Max(1, maxBatchCount) || pendingBytes >= Math.Max(1, maxBatchBytes);
        }

        if (shouldFlush)
            await FlushAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        await flushGate.WaitAsync(cancellationToken);
        try
        {
            while (true)
            {
                List<(string Identity, CollectionRecord Record)> batch;
                lock (bufferGate)
                {
                    if (pending.Count == 0)
                        return;
                    cancellationToken.ThrowIfCancellationRequested();

                    batch = new List<(string Identity, CollectionRecord Record)>(pending);
                    pending.Clear();
                    pendingBytes = 0;
                    foreach ((string identity, CollectionRecord record) in batch)
                    {
                        if (pendingByIdentity.Remove(identity, out byte[]? data))
                            flushingByIdentity[identity] = data;
                    }
                }

                bool committed = false;
                try
                {
                    await journal.CommitBatchAsync(batch.Select(item => item.Record).ToArray(), cancellationToken);
                    committed = true;
                }
                finally
                {
                    lock (bufferGate)
                    {
                        if (committed)
                        {
                            foreach ((string identity, _) in batch)
                                flushingByIdentity.Remove(identity);
                        }
                        else
                        {
                            // Restore uncommitted items at the front of pending so an unwinding flush (e.g. during
                            // Pause) persists them instead of silently dropping completed reads; identical replay is
                            // accepted if cancellation raced right after SQLite committed.
                            List<(string Identity, CollectionRecord Record)> restored = new(batch.Count + pending.Count);
                            foreach ((string identity, CollectionRecord record) in batch)
                            {
                                if (flushingByIdentity.Remove(identity, out byte[]? data) &&
                                    !pendingByIdentity.ContainsKey(identity))
                                {
                                    restored.Add((identity, record));
                                    pendingByIdentity[identity] = data;
                                    pendingBytes += data.LongLength;
                                }
                            }

                            restored.AddRange(pending);
                            pending.Clear();
                            pending.AddRange(restored);
                        }
                    }
                }
            }
        }
        finally
        {
            flushGate.Release();
        }
    }

    // The same answer gets the same id in every run of the assessment.
    private Guid Id(string identity) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(assessmentId.ToString("D") + "|" + identity)).AsSpan(0, 16));
}
