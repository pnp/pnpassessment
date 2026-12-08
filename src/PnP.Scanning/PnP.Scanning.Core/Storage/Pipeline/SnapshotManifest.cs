#nullable enable
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.Storage.Pipeline;

/// <summary>Compact 128-bit fingerprint of one observation's canonical manifest fields.</summary>
internal readonly record struct MemberFingerprint(ulong Hi, ulong Lo);

internal sealed record ManifestMember(Guid ObservationId, string SourceIdentity, string? SourceRevision,
    AcquisitionStatus AcquisitionStatus, string MetadataJson, string? AcquisitionError, long? Length, string? Sha256);

/// <summary>O(1)-serialized snapshot manifest summary computed by streaming observations in ObservationId order.</summary>
internal sealed record StreamedManifest(
    int FormatVersion,
    Guid AssessmentId,
    Guid SnapshotId,
    string ModuleKey,
    string InputVersion,
    string ScopeJson,
    int MemberCount,
    string ManifestJson,
    string MemberIdsJson,
    string ManifestDigest,
    IReadOnlyList<Guid> ObservationIds,
    Dictionary<Guid, MemberFingerprint> Fingerprints)
{
    internal SnapshotInfo Info() => new(
        AssessmentId,
        SnapshotId,
        ModuleKey,
        InputVersion,
        new VersionedJson(ScopeJson),
        ManifestDigest,
        ObservationIds);
}

internal sealed record SnapshotManifest(int FormatVersion, Guid AssessmentId, Guid SnapshotId,
    string ModuleKey, string InputVersion, string ScopeJson, IReadOnlyList<ManifestMember> Members)
{
    internal const int LegacyFormatVersion = 1;
    internal const int CurrentFormatVersion = 2;

    internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal static string Digest(string text) => Digest(Encoding.UTF8.GetBytes(text));

    /// <summary>Validates snapshot identity columns and scope JSON before any observations exist.</summary>
    internal static void ValidateHeader(SourceSnapshotRow snapshot)
    {
        if (snapshot.FormatVersion == LegacyFormatVersion)
            throw new NotSupportedException(
                "Snapshot format version 1 is from an earlier tool version and is incompatible with streaming format version 2; re-collect the assessment to create a format v2 snapshot.");
        if (snapshot.FormatVersion != CurrentFormatVersion || snapshot.AssessmentId == Guid.Empty ||
            snapshot.SnapshotId == Guid.Empty || string.IsNullOrWhiteSpace(snapshot.ModuleKey) ||
            string.IsNullOrWhiteSpace(snapshot.InputVersion))
            throw new SnapshotIntegrityException("Invalid snapshot identity or unsupported format version.");
        ValidatePayload(snapshot.ScopeJson);
    }

    /// <summary>Computes a deterministic 128-bit fingerprint of one observation's manifest-relevant fields.</summary>
    internal static MemberFingerprint ComputeMemberFingerprint(SourceObservationRow observation)
    {
        if (observation.ObservationId == Guid.Empty || string.IsNullOrWhiteSpace(observation.SourceIdentity) ||
            !Enum.IsDefined(observation.AcquisitionStatus))
            throw new SnapshotIntegrityException($"Invalid source identity for {observation.ObservationId}.");
        ValidatePayload(observation.MetadataJson);
        ValidateContent(observation);
        byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(
            new ManifestMember(
                observation.ObservationId,
                observation.SourceIdentity,
                observation.SourceRevision,
                observation.AcquisitionStatus,
                observation.MetadataJson,
                observation.AcquisitionError,
                observation.Length,
                observation.Sha256));
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(encoded, hash);
        return new(BinaryPrimitives.ReadUInt64LittleEndian(hash[..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(8, 8)));
    }

    /// <summary>
    /// Streams observations ordered by ObservationId, validates every BLOB and metadata row without retaining BLOBs
    /// or building monolithic JSON strings, and returns compact O(1) manifest summaries.
    /// </summary>
    internal static async Task<StreamedManifest> StreamAsync(
        SourceSnapshotRow snapshot,
        IAsyncEnumerable<SourceObservationRow> orderedObservations,
        bool collectFingerprints,
        CancellationToken token)
    {
        ValidateHeader(snapshot);
        using IncrementalHash membersHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using IncrementalHash idsHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        List<Guid> ids = [];
        Dictionary<Guid, MemberFingerprint> fingerprints = [];
        byte[] guidBytes = new byte[16];
        byte[] fpBytes = new byte[16];
        Guid? previousId = null;
        int count = 0;

        await foreach (SourceObservationRow observation in orderedObservations.WithCancellation(token))
        {
            if (observation.SnapshotId != snapshot.SnapshotId || observation.ObservationId == Guid.Empty)
                throw new SnapshotIntegrityException($"Invalid source identity for {observation.ObservationId}.");
            if (previousId.HasValue && observation.ObservationId == previousId.Value)
                throw new SnapshotIntegrityException($"Duplicate source observation ID {observation.ObservationId}.");
            previousId = observation.ObservationId;

            MemberFingerprint fp = ComputeMemberFingerprint(observation);
            // Release BLOB immediately after digest validation.
            observation.RawBytes = null;

            observation.ObservationId.TryWriteBytes(guidBytes);
            idsHash.AppendData(guidBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(fpBytes.AsSpan(0, 8), fp.Hi);
            BinaryPrimitives.WriteUInt64LittleEndian(fpBytes.AsSpan(8, 8), fp.Lo);
            membersHash.AppendData(fpBytes);

            ids.Add(observation.ObservationId);
            if (collectFingerprints) fingerprints.Add(observation.ObservationId, fp);
            count++;
        }

        string membersDigest = Convert.ToHexString(membersHash.GetHashAndReset()).ToLowerInvariant();
        string idsDigest = Convert.ToHexString(idsHash.GetHashAndReset()).ToLowerInvariant();
        string manifestJson = JsonSerializer.Serialize(
            new
            {
                formatVersion = snapshot.FormatVersion,
                assessmentId = snapshot.AssessmentId,
                snapshotId = snapshot.SnapshotId,
                moduleKey = snapshot.ModuleKey,
                inputVersion = snapshot.InputVersion,
                scopeSha256 = Digest(snapshot.ScopeJson),
                memberCount = count,
                membersDigest,
            });
        string memberIdsJson = JsonSerializer.Serialize(new { memberCount = count, idsDigest });
        string manifestDigest = Digest(manifestJson + "|" + memberIdsJson);
        return new(
            snapshot.FormatVersion,
            snapshot.AssessmentId,
            snapshot.SnapshotId,
            snapshot.ModuleKey,
            snapshot.InputVersion,
            snapshot.ScopeJson,
            count,
            manifestJson,
            memberIdsJson,
            manifestDigest,
            ids,
            fingerprints);
    }

    internal static SnapshotManifest Build(SourceSnapshotRow snapshot,
        IEnumerable<SourceObservationRow> observations, bool contentVerified = false)
    {
        ValidateHeader(snapshot);
        var members = new List<ManifestMember>();
        var ids = new HashSet<Guid>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var observation in observations.OrderBy(x => x.ObservationId))
        {
            if (observation.SnapshotId != snapshot.SnapshotId || observation.ObservationId == Guid.Empty ||
                string.IsNullOrWhiteSpace(observation.SourceIdentity) || !Enum.IsDefined(observation.AcquisitionStatus) ||
                !ids.Add(observation.ObservationId) || !identities.Add(observation.SourceIdentity))
                throw new SnapshotIntegrityException($"Invalid source identity for {observation.ObservationId}.");
            ValidatePayload(observation.MetadataJson);
            if (!contentVerified) ValidateContent(observation);
            members.Add(new(observation.ObservationId, observation.SourceIdentity, observation.SourceRevision,
                observation.AcquisitionStatus, observation.MetadataJson, observation.AcquisitionError,
                observation.Length, observation.Sha256));
        }
        return new(snapshot.FormatVersion, snapshot.AssessmentId, snapshot.SnapshotId,
            snapshot.ModuleKey, snapshot.InputVersion, snapshot.ScopeJson, members);
    }

    internal static void ValidateContent(SourceObservationRow observation)
    {
        if (observation.RawBytes == null)
        {
            if (observation.Length != null || observation.Sha256 != null || observation.AcquisitionStatus == AcquisitionStatus.Complete)
                throw new SnapshotIntegrityException($"NULL source content has inconsistent acquisition, length or digest: {observation.ObservationId}.");
        }
        else if (observation.Length != observation.RawBytes.LongLength || observation.Sha256 != Digest(observation.RawBytes))
            throw new SnapshotIntegrityException($"Source content length or SHA-256 mismatch: {observation.ObservationId}.");
    }

    private static void ValidatePayload(string json)
    {
        try { _ = new VersionedJson(json); }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new SnapshotIntegrityException($"Invalid versioned snapshot payload: {ex.Message}");
        }
    }

    internal string Serialize() => JsonSerializer.Serialize(this);
    internal string MemberIds() => JsonSerializer.Serialize(Members.Select(x => x.ObservationId));
    internal SnapshotInfo Info() => new(AssessmentId, SnapshotId, ModuleKey, InputVersion,
        new VersionedJson(ScopeJson), Digest(Serialize()), Members.Select(x => x.ObservationId));
}
