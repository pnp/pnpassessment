#nullable enable
using System.Collections.ObjectModel;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.Pipeline.Contracts.Module;

internal enum AcquisitionStatus { Complete, Partial, Denied, NotAttempted, Failed, Unknown, NotReturned }
internal enum PhaseKind { Pipeline, Collection, Analysis }

/// <summary>
/// Names the step a running phase is in and, when countable, how far it is, in terms shown to the person waiting.
/// A total of zero means the step has no known size.
/// </summary>
internal sealed record PhaseProgress(string Stage, int Completed = 0, int Total = 0, string Unit = "");

/// <summary>Stage names shared by every module; a collector adds the names of its own collection steps.</summary>
internal static class PhaseStages
{
    internal const string Collecting = "Collecting data";
    internal const string Checking = "Checking collected data";
    internal const string Analyzing = "Analyzing";
    internal const string PreparingReport = "Preparing report data";
    internal const string Completed = "Completed";
}

internal sealed record CollectedObservation(
    Guid ObservationId, string SourceIdentity, string? SourceRevision,
    AcquisitionStatus AcquisitionStatus, VersionedJson Metadata, byte[]? RawBytes,
    string? AcquisitionError = null);

/// <summary>An observation and its collector checkpoint are committed in the same transaction.</summary>
internal sealed record CollectionRecord(
    CollectedObservation? Observation, VersionedJson Checkpoint, int? ExpectedRecords = null);

/// <summary>Detached content, retaining the distinction between absent and empty bytes.</summary>
internal sealed class SourceArtifact
{
    private readonly byte[]? bytes;

    internal SourceArtifact(long? length, string? sha256, byte[]? bytes)
    {
        Length = length;
        Sha256 = sha256;
        this.bytes = bytes?.ToArray();
    }

    public long? Length { get; }
    public string? Sha256 { get; }
    public byte[]? GetBytes() => bytes?.ToArray();
}

internal sealed record SourceRecord(
    Guid ObservationId, Guid SnapshotId, string SourceIdentity, string? SourceRevision,
    AcquisitionStatus AcquisitionStatus, VersionedJson Metadata, SourceArtifact Artifact,
    string? AcquisitionError);

internal sealed class SnapshotInfo
{
    private readonly Lazy<IReadOnlyList<Guid>> observationIds;

    internal SnapshotInfo(Guid assessmentId, Guid snapshotId, string moduleKey, string inputVersion,
        VersionedJson scope, string manifestDigest, IEnumerable<Guid> observationIds)
    {
        Guid[] ids = observationIds.ToArray();
        AssessmentId = assessmentId;
        SnapshotId = snapshotId;
        ModuleKey = moduleKey;
        InputVersion = inputVersion;
        Scope = scope;
        ManifestDigest = manifestDigest;
        MemberCount = ids.Length;
        IReadOnlyList<Guid> materialized = new ReadOnlyCollection<Guid>(ids);
        this.observationIds = new Lazy<IReadOnlyList<Guid>>(() => materialized);
    }

    internal SnapshotInfo(Guid assessmentId, Guid snapshotId, string moduleKey, string inputVersion,
        VersionedJson scope, string manifestDigest, int memberCount, Func<IReadOnlyList<Guid>> loadObservationIds)
    {
        AssessmentId = assessmentId;
        SnapshotId = snapshotId;
        ModuleKey = moduleKey;
        InputVersion = inputVersion;
        Scope = scope;
        ManifestDigest = manifestDigest;
        MemberCount = memberCount;
        observationIds = new Lazy<IReadOnlyList<Guid>>(loadObservationIds);
    }

    public Guid AssessmentId { get; }
    public Guid SnapshotId { get; }
    public string ModuleKey { get; }
    public string InputVersion { get; }
    public VersionedJson Scope { get; }
    public string ManifestDigest { get; }
    public int MemberCount { get; }
    public IReadOnlyList<Guid> ObservationIds => observationIds.Value;
}

/// <summary>Metadata-only observation locator for bounded streaming checks without loading BLOBs.</summary>
internal sealed record ObservationHeader(
    Guid ObservationId,
    string SourceIdentity,
    AcquisitionStatus AcquisitionStatus,
    string Kind);

internal interface ISnapshotWriter
{
    Task CommitAsync(CollectionRecord record, CancellationToken cancellationToken);
    Task<SnapshotInfo> SealAsync(CancellationToken cancellationToken);
}

/// <summary>Only one explicitly selected, sealed snapshot is visible to an offline consumer.</summary>
internal interface ISnapshotReader
{
    Task<SnapshotInfo> OpenAsync(CancellationToken cancellationToken);
    Task<SourceRecord> ReadAsync(Guid observationId, CancellationToken cancellationToken);

    /// <summary>Reads one pinned observation by exact source identity without scanning the snapshot.</summary>
    Task<SourceRecord?> TryReadByIdentityAsync(string sourceIdentity, CancellationToken cancellationToken);

    /// <summary>Streams pinned observations whose source identity starts with the ordinal prefix.</summary>
    IAsyncEnumerable<SourceRecord> ReadByPrefixAsync(string identityPrefix, CancellationToken cancellationToken);

    /// <summary>Streams metadata-only headers for every observation in the sealed snapshot without loading BLOBs.</summary>
    IAsyncEnumerable<ObservationHeader> StreamHeadersAsync(CancellationToken cancellationToken);

    /// <summary>Re-verifies full snapshot integrity against the pinned digest without allocating a second fingerprint store.</summary>
    Task VerifyIntegrityAsync(CancellationToken cancellationToken) => OpenAsync(cancellationToken);
}

internal sealed class SnapshotIntegrityException : IOException
{
    public SnapshotIntegrityException(string message) : base(message) { }
    public SnapshotIntegrityException(string message, Exception innerException) : base(message, innerException) { }
}
