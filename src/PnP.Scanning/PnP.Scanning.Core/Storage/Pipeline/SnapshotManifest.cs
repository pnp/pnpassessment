#nullable enable
using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.Storage.Pipeline;

/// <summary>Compact 128-bit fingerprint of one observation's canonical manifest fields.</summary>
internal readonly record struct MemberFingerprint(ulong Hi, ulong Lo);

/// <summary>
/// File-backed ephemeral SQLite lookup of sealed observation fingerprints so verification memory stays O(1)
/// even for snapshots containing millions of observations.
/// </summary>
internal sealed class EphemeralFingerprintStore : IDisposable
{
    private readonly string path;
    private readonly SqliteConnection connection;
    private readonly SqliteCommand lookupCommand;
    private readonly SqliteParameter lookupIdParam;
    private readonly SqliteCommand lookupIdentityCommand;
    private readonly SqliteParameter lookupIdentityParam;
    private readonly SqliteCommand verifyHeaderCommand;
    private readonly SqliteParameter verifyHeaderSidParam;
    private readonly SqliteParameter verifyHeaderObsParam;
    private readonly SqliteParameter verifyHeaderStatusParam;
    private readonly SqliteParameter verifyHeaderKindParam;
    private readonly SqliteCommand countIdentityPrefixCommand;
    private readonly SqliteParameter countPrefixLoParam;
    private readonly SqliteParameter countPrefixHiParam;
    private readonly SqliteCommand lookupOwnerCountCommand;
    private readonly SqliteParameter lookupOwnerKindParam;
    private readonly SqliteParameter lookupOwnerKeyParam;
    private readonly object sync = new();
    private bool disposed;

    internal const int OwnerCountKindWebContinuation = 1;
    internal const int OwnerCountKindDiscoveryFragment = 2;

    private EphemeralFingerprintStore(string path, SqliteConnection connection)
    {
        this.path = path;
        this.connection = connection;
        lookupCommand = connection.CreateCommand();
        lookupCommand.CommandText = "SELECT Hi, Lo FROM Fingerprints WHERE ObservationId = $id;";
        lookupIdParam = lookupCommand.Parameters.Add("$id", SqliteType.Blob);

        lookupIdentityCommand = connection.CreateCommand();
        lookupIdentityCommand.CommandText = "SELECT ObservationId FROM Identities WHERE SourceIdentity = $sid;";
        lookupIdentityParam = lookupIdentityCommand.Parameters.Add("$sid", SqliteType.Text);

        verifyHeaderCommand = connection.CreateCommand();
        verifyHeaderCommand.CommandText =
            "SELECT 1 FROM Identities WHERE SourceIdentity = $sid AND ObservationId = $obs AND AcquisitionStatus = $status AND ((MetadataKind IS NULL AND $kind IS NULL) OR MetadataKind = $kind);";
        verifyHeaderSidParam = verifyHeaderCommand.Parameters.Add("$sid", SqliteType.Text);
        verifyHeaderObsParam = verifyHeaderCommand.Parameters.Add("$obs", SqliteType.Blob);
        verifyHeaderStatusParam = verifyHeaderCommand.Parameters.Add("$status", SqliteType.Integer);
        verifyHeaderKindParam = verifyHeaderCommand.Parameters.Add("$kind", SqliteType.Text);

        countIdentityPrefixCommand = connection.CreateCommand();
        countIdentityPrefixCommand.CommandText =
            "SELECT COUNT(*) FROM Identities WHERE SourceIdentity >= $lo AND SourceIdentity < $hi;";
        countPrefixLoParam = countIdentityPrefixCommand.Parameters.Add("$lo", SqliteType.Text);
        countPrefixHiParam = countIdentityPrefixCommand.Parameters.Add("$hi", SqliteType.Text);

        lookupOwnerCountCommand = connection.CreateCommand();
        lookupOwnerCountCommand.CommandText = "SELECT Cnt FROM OwnerCounts WHERE Kind = $kind AND OwnerKey = $key;";
        lookupOwnerKindParam = lookupOwnerCountCommand.Parameters.Add("$kind", SqliteType.Integer);
        lookupOwnerKeyParam = lookupOwnerCountCommand.Parameters.Add("$key", SqliteType.Text);
    }

    internal static Builder CreateBuilder()
    {
        SqliteConnection conn = new("Data Source=;Pooling=False;");
        conn.Open();
        try
        {
            using SqliteCommand setup = conn.CreateCommand();
            setup.CommandText =
                """
                PRAGMA journal_mode = OFF;
                PRAGMA synchronous = OFF;
                PRAGMA temp_store = FILE;
                PRAGMA cache_size = -2000;
                CREATE TABLE Fingerprints (
                    ObservationId BLOB PRIMARY KEY,
                    Hi INTEGER NOT NULL,
                    Lo INTEGER NOT NULL
                ) WITHOUT ROWID;
                CREATE TABLE Identities (
                    SourceIdentity TEXT PRIMARY KEY,
                    ObservationId BLOB NOT NULL,
                    AcquisitionStatus INTEGER NOT NULL,
                    MetadataKind TEXT
                ) WITHOUT ROWID;
                CREATE TABLE OwnerCounts (
                    Kind INTEGER NOT NULL,
                    OwnerKey TEXT NOT NULL,
                    Cnt INTEGER NOT NULL,
                    PRIMARY KEY (Kind, OwnerKey)
                ) WITHOUT ROWID;
                """;
            setup.ExecuteNonQuery();
            return new Builder("", conn);
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    internal bool Contains(Guid observationId) => TryGet(observationId, out _);

    internal bool TryGet(Guid observationId, out MemberFingerprint fingerprint)
    {
        lock (sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(EphemeralFingerprintStore));
            lookupIdParam.Value = observationId.ToByteArray();
            using SqliteDataReader reader = lookupCommand.ExecuteReader();
            if (!reader.Read())
            {
                fingerprint = default;
                return false;
            }

            fingerprint = new((ulong)reader.GetInt64(0), (ulong)reader.GetInt64(1));
            return true;
        }
    }

    internal bool TryGetIdentity(string sourceIdentity, out Guid observationId)
    {
        lock (sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(EphemeralFingerprintStore));
            lookupIdentityParam.Value = sourceIdentity;
            object? raw = lookupIdentityCommand.ExecuteScalar();
            if (raw is not byte[] bytes || bytes.Length != 16)
            {
                observationId = Guid.Empty;
                return false;
            }

            observationId = new Guid(bytes);
            return true;
        }
    }

    internal bool VerifyPinnedHeader(
        string sourceIdentity,
        Guid observationId,
        AcquisitionStatus acquisitionStatus,
        string? metadataKind)
    {
        lock (sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(EphemeralFingerprintStore));
            verifyHeaderSidParam.Value = sourceIdentity;
            verifyHeaderObsParam.Value = observationId.ToByteArray();
            verifyHeaderStatusParam.Value = (int)acquisitionStatus;
            verifyHeaderKindParam.Value = (object?)metadataKind ?? DBNull.Value;
            return verifyHeaderCommand.ExecuteScalar() != null;
        }
    }

    internal int CountIdentityPrefix(string prefix, string upper)
    {
        lock (sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(EphemeralFingerprintStore));
            countPrefixLoParam.Value = prefix;
            countPrefixHiParam.Value = upper;
            return Convert.ToInt32(countIdentityPrefixCommand.ExecuteScalar());
        }
    }

    internal int GetOwnerCount(int kind, string ownerKey)
    {
        lock (sync)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(EphemeralFingerprintStore));
            lookupOwnerKindParam.Value = kind;
            lookupOwnerKeyParam.Value = ownerKey;
            object? raw = lookupOwnerCountCommand.ExecuteScalar();
            return raw == null || raw is DBNull ? 0 : Convert.ToInt32(raw);
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            try { lookupCommand.Dispose(); } catch { }
            try { lookupIdentityCommand.Dispose(); } catch { }
            try { verifyHeaderCommand.Dispose(); } catch { }
            try { countIdentityPrefixCommand.Dispose(); } catch { }
            try { lookupOwnerCountCommand.Dispose(); } catch { }
            try { connection.Dispose(); } catch { }
            DeleteQuietly(path);
        }

        GC.SuppressFinalize(this);
    }

    ~EphemeralFingerprintStore()
    {
        try { lookupCommand.Dispose(); } catch { }
        try { lookupIdentityCommand.Dispose(); } catch { }
        try { verifyHeaderCommand.Dispose(); } catch { }
        try { countIdentityPrefixCommand.Dispose(); } catch { }
        try { lookupOwnerCountCommand.Dispose(); } catch { }
        try { connection.Dispose(); } catch { }
        DeleteQuietly(path);
    }

    private static void DeleteQuietly(string filePath)
    {
        try
        {
            if (File.Exists(filePath)) File.Delete(filePath);
        }
        catch
        {
            // Best-effort cleanup of temp scratch file.
        }
    }

    internal sealed class Builder : IDisposable
    {
        private const int CommitBatchSize = 5000;
        private readonly string path;
        private readonly SqliteConnection connection;
        private readonly SqliteCommand insertCommand;
        private readonly SqliteParameter pId;
        private readonly SqliteParameter pHi;
        private readonly SqliteParameter pLo;
        private readonly SqliteCommand insertIdentityCommand;
        private readonly SqliteParameter pSid;
        private readonly SqliteParameter pSidObs;
        private readonly SqliteParameter pSidStatus;
        private readonly SqliteParameter pSidKind;
        private readonly SqliteCommand incrementOwnerCountCommand;
        private readonly SqliteParameter pOwnerKind;
        private readonly SqliteParameter pOwnerKey;
        private SqliteTransaction? transaction;
        private int inBatch;
        private bool built;

        internal Builder(string path, SqliteConnection connection)
        {
            this.path = path;
            this.connection = connection;
            transaction = connection.BeginTransaction();
            insertCommand = connection.CreateCommand();
            insertCommand.Transaction = transaction;
            insertCommand.CommandText =
                "INSERT OR IGNORE INTO Fingerprints (ObservationId, Hi, Lo) VALUES ($id, $hi, $lo);";
            pId = insertCommand.Parameters.Add("$id", SqliteType.Blob);
            pHi = insertCommand.Parameters.Add("$hi", SqliteType.Integer);
            pLo = insertCommand.Parameters.Add("$lo", SqliteType.Integer);

            insertIdentityCommand = connection.CreateCommand();
            insertIdentityCommand.Transaction = transaction;
            insertIdentityCommand.CommandText =
                "INSERT OR IGNORE INTO Identities (SourceIdentity, ObservationId, AcquisitionStatus, MetadataKind) VALUES ($sid, $obs, $status, $kind);";
            pSid = insertIdentityCommand.Parameters.Add("$sid", SqliteType.Text);
            pSidObs = insertIdentityCommand.Parameters.Add("$obs", SqliteType.Blob);
            pSidStatus = insertIdentityCommand.Parameters.Add("$status", SqliteType.Integer);
            pSidKind = insertIdentityCommand.Parameters.Add("$kind", SqliteType.Text);

            incrementOwnerCountCommand = connection.CreateCommand();
            incrementOwnerCountCommand.Transaction = transaction;
            incrementOwnerCountCommand.CommandText =
                "INSERT INTO OwnerCounts (Kind, OwnerKey, Cnt) VALUES ($kind, $key, 1) ON CONFLICT(Kind, OwnerKey) DO UPDATE SET Cnt = Cnt + 1;";
            pOwnerKind = incrementOwnerCountCommand.Parameters.Add("$kind", SqliteType.Integer);
            pOwnerKey = incrementOwnerCountCommand.Parameters.Add("$key", SqliteType.Text);
        }

        internal void IncrementOwnerCount(int kind, string ownerKey)
        {
            pOwnerKind.Value = kind;
            pOwnerKey.Value = ownerKey;
            incrementOwnerCountCommand.ExecuteNonQuery();
        }

        internal bool TryAdd(
            Guid observationId,
            MemberFingerprint fp,
            string? sourceIdentity = null,
            AcquisitionStatus acquisitionStatus = default,
            string? metadataKind = null)
        {
            byte[] idBytes = observationId.ToByteArray();
            pId.Value = idBytes;
            pHi.Value = unchecked((long)fp.Hi);
            pLo.Value = unchecked((long)fp.Lo);
            bool inserted = insertCommand.ExecuteNonQuery() > 0;
            if (inserted && sourceIdentity != null)
            {
                pSid.Value = sourceIdentity;
                pSidObs.Value = idBytes;
                pSidStatus.Value = (int)acquisitionStatus;
                pSidKind.Value = (object?)metadataKind ?? DBNull.Value;
                if (insertIdentityCommand.ExecuteNonQuery() <= 0)
                    throw new SnapshotIntegrityException($"Duplicate source observation identity '{sourceIdentity}'.");
            }

            if (++inBatch >= CommitBatchSize)
            {
                transaction!.Commit();
                transaction.Dispose();
                transaction = connection.BeginTransaction();
                insertCommand.Transaction = transaction;
                insertIdentityCommand.Transaction = transaction;
                incrementOwnerCountCommand.Transaction = transaction;
                inBatch = 0;
            }

            return inserted;
        }

        internal EphemeralFingerprintStore Complete()
        {
            if (transaction != null)
            {
                transaction.Commit();
                transaction.Dispose();
                transaction = null;
            }

            insertCommand.Dispose();
            insertIdentityCommand.Dispose();
            incrementOwnerCountCommand.Dispose();
            built = true;
            return new EphemeralFingerprintStore(path, connection);
        }

        public void Dispose()
        {
            if (built) return;
            try { transaction?.Dispose(); } catch { }
            try { insertCommand.Dispose(); } catch { }
            try { insertIdentityCommand.Dispose(); } catch { }
            try { incrementOwnerCountCommand.Dispose(); } catch { }
            try { connection.Dispose(); } catch { }
            DeleteQuietly(path);
        }
    }
}

internal sealed record ManifestMember(Guid ObservationId, string SourceIdentity, string? SourceRevision,
    AcquisitionStatus AcquisitionStatus, string MetadataJson, string? AcquisitionError, long? Length, string? Sha256);

/// <summary>O(1)-RAM snapshot manifest summary computed by streaming observations in indexed SourceIdentity order.</summary>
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
    EphemeralFingerprintStore? Fingerprints) : IDisposable
{
    internal SnapshotInfo Info(Func<IReadOnlyList<Guid>> loadObservationIds) => new(
        AssessmentId,
        SnapshotId,
        ModuleKey,
        InputVersion,
        new VersionedJson(ScopeJson),
        ManifestDigest,
        MemberCount,
        loadObservationIds);

    public void Dispose() => Fingerprints?.Dispose();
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
        return ComputeMemberFingerprintFromMetadata(
            observation.ObservationId,
            observation.SourceIdentity,
            observation.SourceRevision,
            observation.AcquisitionStatus,
            observation.MetadataJson,
            observation.AcquisitionError,
            observation.Length,
            observation.Sha256);
    }

    internal static MemberFingerprint ComputeMemberFingerprintFromMetadata(
        Guid observationId,
        string sourceIdentity,
        string? sourceRevision,
        AcquisitionStatus acquisitionStatus,
        string metadataJson,
        string? acquisitionError,
        long? length,
        string? sha256)
    {
        byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(
            new ManifestMember(
                observationId,
                sourceIdentity,
                sourceRevision,
                acquisitionStatus,
                metadataJson,
                acquisitionError,
                length,
                sha256));
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(encoded, hash);
        return new(BinaryPrimitives.ReadUInt64LittleEndian(hash[..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(8, 8)));
    }

    /// <summary>
    /// Streams observations in indexed SourceIdentity order, validates every BLOB and metadata row in O(1) RAM
    /// without retaining BLOBs or tenant-wide ID lists, and optionally populates an ephemeral SQLite fingerprint store.
    /// </summary>
    internal static async Task<StreamedManifest> StreamAsync(
        SourceSnapshotRow snapshot,
        IAsyncEnumerable<SourceObservationRow> identityOrderedObservations,
        bool collectFingerprints,
        CancellationToken token)
    {
        ValidateHeader(snapshot);
        using IncrementalHash membersHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using IncrementalHash idsHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using EphemeralFingerprintStore.Builder? fpBuilder =
            collectFingerprints ? EphemeralFingerprintStore.CreateBuilder() : null;
        byte[] guidBytes = new byte[16];
        byte[] fpBytes = new byte[16];
        string? previousIdentity = null;
        int count = 0;

        await foreach (SourceObservationRow observation in identityOrderedObservations.WithCancellation(token))
        {
            if (observation.SnapshotId != snapshot.SnapshotId || observation.ObservationId == Guid.Empty)
                throw new SnapshotIntegrityException($"Invalid source identity for {observation.ObservationId}.");
            // SQLite orders IX_SourceObservations_SnapshotId_SourceIdentity by UTF-8 bytes (which differs from .NET
            // UTF-16 String.CompareOrdinal for supplementary planes like U+1F600 vs U+F900); check only exact equality.
            if (previousIdentity != null &&
                string.Equals(previousIdentity, observation.SourceIdentity, StringComparison.Ordinal))
                throw new SnapshotIntegrityException(
                    $"Duplicate source observation identity '{observation.SourceIdentity}'.");
            previousIdentity = observation.SourceIdentity;

            MemberFingerprint fp = ComputeMemberFingerprint(observation);
            // Release BLOB immediately after digest validation.
            observation.RawBytes = null;

            observation.ObservationId.TryWriteBytes(guidBytes);
            idsHash.AppendData(guidBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(fpBytes.AsSpan(0, 8), fp.Hi);
            BinaryPrimitives.WriteUInt64LittleEndian(fpBytes.AsSpan(8, 8), fp.Lo);
            membersHash.AppendData(fpBytes);

            if (fpBuilder != null &&
                !fpBuilder.TryAdd(
                    observation.ObservationId,
                    fp,
                    observation.SourceIdentity,
                    observation.AcquisitionStatus,
                    CollectionJson.TryKind(observation.MetadataJson)))
                throw new SnapshotIntegrityException($"Duplicate source observation ID {observation.ObservationId}.");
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
            fpBuilder?.Complete());
    }

    /// <summary>
    /// Validates a sealed legacy format version 1 snapshot for read-only report export by verifying its v1 manifest
    /// digest and streaming observations in indexed SourceIdentity order without sorting BLOBs in SQLite temp disk.
    /// </summary>
    internal static async Task<StreamedManifest> ValidateLegacyV1ForExportAsync(
        SourceSnapshotRow snapshot,
        IAsyncEnumerable<SourceObservationRow> identityOrderedObservations,
        CancellationToken token)
    {
        if (snapshot.FormatVersion != LegacyFormatVersion || !snapshot.IsSealed || snapshot.SealedAtUtc == null ||
            snapshot.ManifestJson == null || snapshot.MemberIdsJson == null || snapshot.ManifestDigest == null)
            throw new SnapshotIntegrityException("Legacy format v1 export requires a sealed v1 snapshot.");
        if (Digest(snapshot.ManifestJson) != snapshot.ManifestDigest)
            throw new SnapshotIntegrityException("Snapshot manifest SHA-256 mismatch.");

        SnapshotManifest legacy = JsonSerializer.Deserialize<SnapshotManifest>(snapshot.ManifestJson) ??
                                  throw new SnapshotIntegrityException("Legacy v1 snapshot manifest is invalid.");
        if (legacy.FormatVersion != LegacyFormatVersion || legacy.AssessmentId != snapshot.AssessmentId ||
            legacy.SnapshotId != snapshot.SnapshotId || legacy.ModuleKey != snapshot.ModuleKey ||
            legacy.InputVersion != snapshot.InputVersion || legacy.ScopeJson != snapshot.ScopeJson ||
            legacy.MemberIds() != snapshot.MemberIdsJson)
            throw new SnapshotIntegrityException("Snapshot membership or source evidence differs from its sealed manifest.");
        ValidatePayload(snapshot.ScopeJson);

        EphemeralFingerprintStore expectedStore;
        using (EphemeralFingerprintStore.Builder builder = EphemeralFingerprintStore.CreateBuilder())
        {
            foreach (ManifestMember member in legacy.Members)
            {
                MemberFingerprint fp = ComputeMemberFingerprintFromMetadata(
                    member.ObservationId,
                    member.SourceIdentity,
                    member.SourceRevision,
                    member.AcquisitionStatus,
                    member.MetadataJson,
                    member.AcquisitionError,
                    member.Length,
                    member.Sha256);
                if (!builder.TryAdd(
                        member.ObservationId,
                        fp,
                        member.SourceIdentity,
                        member.AcquisitionStatus,
                        CollectionJson.TryKind(member.MetadataJson)))
                    throw new SnapshotIntegrityException($"Duplicate source observation ID {member.ObservationId}.");
            }

            expectedStore = builder.Complete();
        }

        try
        {
            int observed = 0;
            await foreach (SourceObservationRow observation in identityOrderedObservations.WithCancellation(token))
            {
                if (observation.SnapshotId != snapshot.SnapshotId)
                    throw new SnapshotIntegrityException($"Invalid source identity for {observation.ObservationId}.");
                MemberFingerprint actual = ComputeMemberFingerprint(observation);
                observation.RawBytes = null;
                if (!expectedStore.TryGet(observation.ObservationId, out MemberFingerprint expected) || actual != expected)
                    throw new SnapshotIntegrityException(
                        "Snapshot membership or source evidence differs from its sealed manifest.");
                observed++;
            }

            if (observed != legacy.Members.Count)
                throw new SnapshotIntegrityException(
                    "Snapshot membership or source evidence differs from its sealed manifest.");

            return new(
                snapshot.FormatVersion,
                snapshot.AssessmentId,
                snapshot.SnapshotId,
                snapshot.ModuleKey,
                snapshot.InputVersion,
                snapshot.ScopeJson,
                observed,
                snapshot.ManifestJson,
                snapshot.MemberIdsJson,
                snapshot.ManifestDigest,
                expectedStore);
        }
        catch
        {
            expectedStore.Dispose();
            throw;
        }
    }

    internal static SnapshotManifest Build(SourceSnapshotRow snapshot,
        IEnumerable<SourceObservationRow> observations, bool contentVerified = false)
    {
        if (snapshot.FormatVersion != LegacyFormatVersion)
            ValidateHeader(snapshot);
        else
            ValidatePayload(snapshot.ScopeJson);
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
