using PnP.Scanning.Core.Scanners;
using PnP.Scanning.Core.Discovery;
#nullable enable
using PnP.Scanning.Core.Pipeline.Collection.Shared;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Services;

namespace PnP.Scanning.Core.Pipeline.Collection.Module;

/// <summary>
/// Defines a versioned collector producing source observations and recovery checkpoints.
/// </summary>
internal interface ICollectionModule
{
    string ModuleKey { get; }
    string InputVersion { get; }

    /// <summary>
    /// Produces versioned source observations and checkpoints while honoring cancellation.
    /// </summary>
    IAsyncEnumerable<CollectionRecord> CollectAsync(CollectionContext context, CancellationToken cancellationToken);
}

/// <summary>
/// Binds fixed collection options, checkpoint, online capabilities, assessment identity, and the live progress sink.
/// </summary>
internal sealed record CollectionContext(
    StartRequest Options,
    VersionedJson Parameters,
    VersionedJson? Checkpoint,
    ICollectionEnvironment Environment,
    Guid AssessmentId = default,
    ICollectionJournal? Journal = null,
    Action<PhaseProgress>? Progress = null);

/// <summary>
/// Provides bound receipt commits and replay reads for one collection snapshot.
/// </summary>
internal interface ICollectionJournal
{
    /// <summary>
    /// Atomically commits an observation and its collector checkpoint.
    /// </summary>
    Task CommitAsync(CollectionRecord record, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically commits a batch of observations and collector checkpoints in one transaction.
    /// </summary>
    async Task CommitBatchAsync(IReadOnlyList<CollectionRecord> records, CancellationToken cancellationToken)
    {
        foreach (CollectionRecord record in records)
            await CommitAsync(record, cancellationToken);
    }

    /// <summary>
    /// Returns committed receipts, optionally omitting BLOBs for bounded replay indexing.
    /// </summary>
    Task<IReadOnlyList<CollectedObservation>> ReadCommittedAsync(
        CancellationToken cancellationToken,
        bool metadataOnly = false);

    /// <summary>
    /// Returns one validated detached receipt from the bound collection snapshot.
    /// </summary>
    Task<CollectedObservation> ReadAsync(Guid observationId, CancellationToken cancellationToken);

    /// <summary>
    /// Checks whether a source identity already has a committed receipt using the snapshot identity index.
    /// </summary>
    Task<bool> ContainsIdentityAsync(string sourceIdentity, CancellationToken cancellationToken);

    /// <summary>
    /// Reads one committed receipt by exact source identity without caching all receipts in memory.
    /// </summary>
    Task<CollectedObservation?> TryReadByIdentityAsync(string sourceIdentity, CancellationToken cancellationToken);

    /// <summary>
    /// Streams committed receipts whose source identity starts with the ordinal prefix.
    /// </summary>
    IAsyncEnumerable<CollectedObservation> ReadByPrefixAsync(
        string identityPrefix,
        CancellationToken cancellationToken);

    /// <summary>
    /// Streams metadata-only observation headers without loading BLOBs.
    /// </summary>
    IAsyncEnumerable<ObservationHeader> StreamHeadersAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Validates module-specific source relationships before sealing collection.
/// </summary>
internal interface ICollectionSnapshotValidator
{
    /// <summary>
    /// Validates module-specific source integrity before the snapshot is sealed.
    /// </summary>
    Task ValidateAsync(ICollectionJournal journal, CancellationToken cancellationToken);
}

/// <summary>
/// Restricts protected configuration and authenticated service creation to collection.
/// </summary>
internal interface ICollectionEnvironment
{
    /// <summary>
    /// Clones collection options and protects secrets before persistence.
    /// </summary>
    StartRequest Protect(StartRequest options);

    /// <summary>
    /// Restores protected collection options only when online collection resumes.
    /// </summary>
    StartRequest Restore(StartRequest options);

    /// <summary>
    /// Initializes authentication and resolves online services only for collection execution.
    /// </summary>
    Task<CollectionServices> OpenAsync(StartRequest options, CancellationToken cancellationToken);
}