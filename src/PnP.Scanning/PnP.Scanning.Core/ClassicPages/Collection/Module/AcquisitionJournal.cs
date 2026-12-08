using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Collection.Module;
#nullable enable
using System.Security.Cryptography;
using System.Text;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.ClassicPages.Collection.Module;

/// <summary>
/// Replays committed acquisition receipts and checkpoints newly completed requests using bounded O(threads) memory.
/// </summary>
internal sealed class AcquisitionJournal(CollectionContext context)
{
    private sealed class GateEntry
    {
        internal SemaphoreSlim Semaphore { get; } = new(1, 1);
        internal int RefCount;
    }

    private readonly object gatesLock = new();
    private readonly Dictionary<string, GateEntry> gates = new(StringComparer.Ordinal);
    private bool hasPriorObservations = true;

    internal ICollectionJournal Writer =>
        context.Journal ?? throw new InvalidOperationException("Classic Pages requires a collection journal.");

    /// <summary>
    /// Checks whether a kind and request key already have a durable receipt in the backing SQLite index.
    /// </summary>
    internal Task<bool> ContainsAsync(string kind, string key, CancellationToken token) =>
        !hasPriorObservations && IsSingleShotPerRunKind(kind)
            ? Task.FromResult(false)
            : Writer.ContainsIdentityAsync(kind + ":" + key, token);

    /// <summary>
    /// Probes once whether this snapshot has prior committed receipts so fresh runs skip redundant miss lookups.
    /// </summary>
    internal async Task InitializeAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        hasPriorObservations = await Writer.HasCommittedObservationsAsync(token);
    }

    /// <summary>
    /// Serializes a request identity, replays its receipt, or commits the new response before returning it.
    /// </summary>
    internal async Task<T> ReadOrAcquireAsync<T>(
        string kind,
        string key,
        Func<Task<T>> acquire,
        CancellationToken token,
        Func<T, AcquisitionStatus>? status = null,
        Func<T, string?>? error = null)
    {
        string identity = kind + ":" + key;
        GateEntry entry = AcquireGate(identity);
        bool entered = false;
        try
        {
            await entry.Semaphore.WaitAsync(token);
            entered = true;
            if (hasPriorObservations || !IsSingleShotPerRunKind(kind))
            {
                CollectedObservation? existing = await Writer.TryReadByIdentityAsync(identity, token);
                if (existing != null)
                    return CollectionJson.Read<T>(existing.RawBytes);
            }

            T value = await acquire();
            token.ThrowIfCancellationRequested();
            byte[] bytes = CollectionJson.Bytes(value);
            CollectedObservation record = new(
                Id(identity),
                identity,
                null,
                status?.Invoke(value) ?? AcquisitionStatus.Complete,
                VersionedJson.From(new { kind, key }),
                bytes,
                error?.Invoke(value));
            await Writer.CommitAsync(
                new(record, VersionedJson.From(new { stage = "ClassicPageAcquisition", lastReceipt = identity })),
                token);
            return value;
        }
        finally
        {
            if (entered) entry.Semaphore.Release();
            ReleaseGate(identity, entry);
        }
    }

    /// <summary>Identities requested at most once per fresh collection run; resumed runs always check SQLite.</summary>
    private static bool IsSingleShotPerRunKind(string kind) =>
        kind is "CollectionPlan" or "SiteCollectionScope" or "CollectionScope" or "WebIdentity" or "WebFacts"
            or "FileInventory" or "FileEnrichment" or "ListItemQueries" or "ListItems" or "ClassicComponents";

    private GateEntry AcquireGate(string identity)
    {
        lock (gatesLock)
        {
            if (!gates.TryGetValue(identity, out GateEntry? entry))
            {
                entry = new();
                gates.Add(identity, entry);
            }

            entry.RefCount++;
            return entry;
        }
    }

    private void ReleaseGate(string identity, GateEntry entry)
    {
        bool dispose = false;
        lock (gatesLock)
        {
            entry.RefCount--;
            if (entry.RefCount == 0 && gates.TryGetValue(identity, out GateEntry? current) && ReferenceEquals(current, entry))
            {
                gates.Remove(identity);
                dispose = true;
            }
        }

        if (dispose) entry.Semaphore.Dispose();
    }

    /// <summary>
    /// Persists collection progress without fabricating a source observation.
    /// </summary>
    internal Task CheckpointAsync(object checkpoint, CancellationToken token) =>
        Writer.CommitAsync(new(null, VersionedJson.From(checkpoint)), token);

    /// <summary>
    /// Derives a stable observation ID from assessment and request identity.
    /// </summary>
    internal Guid Id(string key) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes(context.AssessmentId.ToString("D") + "|" + key)).AsSpan(0, 16));

    /// <summary>
    /// Converts a source read outcome while preserving unrecognized outcomes as Unknown.
    /// </summary>
    internal static AcquisitionStatus Status(SourceReadState state) =>
        Enum.TryParse<AcquisitionStatus>(state.Status, out AcquisitionStatus status)
            ? status
            : AcquisitionStatus.Unknown;
}