#nullable enable
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Pipeline.Contracts.Module;

namespace PnP.Scanning.Core.Storage.Pipeline;

/// <summary>Assessment-scoped persistence; it does not schedule phases or select runtime modules.</summary>
internal sealed partial class PipelineStore
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, bool> migrated = new();
    private readonly Func<Guid, ScanContext>? writeContextFactory;

    internal PipelineStore(string rootDirectory, Func<Guid, ScanContext>? writeContextFactory = null)
    {
        RootDirectory = Path.GetFullPath(rootDirectory);
        this.writeContextFactory = writeContextFactory;
    }

    internal string RootDirectory { get; }

    /// <summary>Computes the exclusive ordinal upper bound for an indexed SQLite prefix range scan.</summary>
    internal static string NextPrefix(string prefix)
    {
        if (string.IsNullOrEmpty(prefix))
            throw new ArgumentException("A nonempty prefix is required.", nameof(prefix));
        for (int i = prefix.Length - 1; i >= 0; i--)
        {
            if (prefix[i] == char.MaxValue) continue;
            char[] chars = prefix[..(i + 1)].ToCharArray();
            chars[i] = (char)(chars[i] + 1);
            return new string(chars);
        }

        throw new ArgumentException("Prefix cannot compute an exclusive ordinal upper bound.", nameof(prefix));
    }

    internal string DatabasePath(Guid assessmentId)
    {
        if (assessmentId == Guid.Empty)
            throw new ArgumentException("An assessment ID is required.", nameof(assessmentId));
        return Path.Combine(RootDirectory, assessmentId.ToString(), StorageManager.DbName);
    }

    /// <summary>Creates an assessment-bound SQLite context, read-only on request.</summary>
    internal ScanContext CreateContext(Guid assessmentId, bool readOnly = false) =>
        !readOnly && writeContextFactory != null
            ? writeContextFactory(assessmentId)
            : new ScanContext(
                new DbContextOptionsBuilder<ScanContext>().UseSqlite(
                        new SqliteConnectionStringBuilder
                        {
                            DataSource = DatabasePath(assessmentId),
                            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
                            Pooling = false,
                        }.ToString())
                    .Options);

    /// <summary>
    /// Serializes the caller's write and commits its atomic transaction after successful cancellation checks.
    /// </summary>
    private async Task<T> WriteAsync<T>(
        Guid assessmentId,
        Func<ScanContext, Task<T>> action,
        CancellationToken token,
        bool create = false)
    {
        string path = DatabasePath(assessmentId);
        SemaphoreSlim gate = Gates.GetOrAdd(path, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            if (!create && !File.Exists(path))
                throw new KeyNotFoundException($"Assessment '{assessmentId}' is unknown.");
            if (create) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using ScanContext db = CreateContext(assessmentId);
            if (!migrated.ContainsKey(assessmentId))
            {
                await db.Database.MigrateAsync(token);
                migrated.TryAdd(assessmentId, true);
            }

            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction =
                await db.Database.BeginTransactionAsync(token);
            T result = await action(db);
            await db.SaveChangesAsync(token);
            token.ThrowIfCancellationRequested();
            await transaction.CommitAsync(token);
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task<IReadOnlyList<PhaseRunRow>> GetRunsAsync(Guid assessmentId, CancellationToken token = default)
    {
        using var db = CreateContext(assessmentId, readOnly: true);
        return await db.PhaseRuns.AsNoTracking()
            .Where(x => x.AssessmentId == assessmentId)
            .OrderBy(x => x.CreatedAtUtc)
            .ToListAsync(token);
    }

    internal ISnapshotWriter SnapshotWriter(Guid assessmentId, Guid snapshotId, Guid collectionRunId) =>
        new SnapshotWriteCapability(this, assessmentId, snapshotId, collectionRunId);

    internal ISnapshotReader SnapshotReader(Guid assessmentId, Guid snapshotId) =>
        new SnapshotReadCapability(this, assessmentId, snapshotId);

    internal IAnalysisResultWriter ResultWriter(Guid assessmentId, Guid analysisRunId) =>
        new AnalysisWriteCapability(this, assessmentId, analysisRunId);

    private sealed class SnapshotWriteCapability(PipelineStore store, Guid assessmentId, Guid snapshotId, Guid runId)
        : ISnapshotWriter
    {
        public Task CommitAsync(CollectionRecord record, CancellationToken cancellationToken) =>
            store.CommitObservationAsync(assessmentId, snapshotId, runId, record, cancellationToken);

        public Task<SnapshotInfo> SealAsync(CancellationToken cancellationToken) =>
            store.SealAsync(assessmentId, snapshotId, runId, cancellationToken);
    }

    private sealed class SnapshotReadCapability(PipelineStore store, Guid assessmentId, Guid snapshotId)
        : ISnapshotReader, IDisposable
    {
        private PinnedManifest? pinned;

        public async Task<SnapshotInfo> OpenAsync(CancellationToken cancellationToken)
        {
            if (pinned != null)
            {
                await VerifyIntegrityAsync(cancellationToken);
                return pinned.Manifest.Info(() => store.LoadObservationIds(assessmentId, snapshotId));
            }

            var (manifest, sealedAtUtc) = await store.OpenSealedAsync(assessmentId, snapshotId, cancellationToken, collectFingerprints: true);
            pinned = new PinnedManifest(manifest, sealedAtUtc);
            return pinned.Manifest.Info(() => store.LoadObservationIds(assessmentId, snapshotId));
        }

        public async Task VerifyIntegrityAsync(CancellationToken cancellationToken)
        {
            var (manifest, _) = await store.OpenSealedAsync(assessmentId, snapshotId, cancellationToken, collectFingerprints: false);
            using (manifest)
            {
                if (pinned != null && pinned.Digest != manifest.ManifestDigest)
                    throw new SnapshotIntegrityException("The selected manifest changed during analysis.");
            }
        }

        public void Dispose()
        {
            pinned?.Dispose();
            pinned = null;
        }

        public async Task<SourceRecord> ReadAsync(Guid observationId, CancellationToken cancellationToken)
        {
            if (pinned == null) await OpenAsync(cancellationToken);
            using var db = store.CreateContext(assessmentId, readOnly: true);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var seal = await ReadSealAsync(db, snapshotId, cancellationToken);
            return await ReadSelectedObservationAsync(db, seal, observationId, pinned!, cancellationToken);
        }

        public async Task<SourceRecord?> TryReadByIdentityAsync(
            string sourceIdentity,
            CancellationToken cancellationToken)
        {
            if (pinned == null) await OpenAsync(cancellationToken);
            using var db = store.CreateContext(assessmentId, readOnly: true);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var seal = await ReadSealAsync(db, snapshotId, cancellationToken);
            ValidateSeal(seal, pinned!);
            SourceObservationRow? observation = await db.SourceObservations.AsNoTracking()
                .SingleOrDefaultAsync(
                    x => x.SnapshotId == snapshotId && x.SourceIdentity == sourceIdentity,
                    cancellationToken);
            return observation == null ? null : ValidateAndDetachObservation(seal, observation, pinned!);
        }

        public async IAsyncEnumerable<SourceRecord> ReadByPrefixAsync(
            string identityPrefix,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (pinned == null) await OpenAsync(cancellationToken);
            string upper = NextPrefix(identityPrefix);
            using var db = store.CreateContext(assessmentId, readOnly: true);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var seal = await ReadSealAsync(db, snapshotId, cancellationToken);
            ValidateSeal(seal, pinned!);
            await foreach (SourceObservationRow observation in db.SourceObservations.AsNoTracking()
                               .Where(x => x.SnapshotId == snapshotId &&
                                           string.Compare(x.SourceIdentity, identityPrefix) >= 0 &&
                                           string.Compare(x.SourceIdentity, upper) < 0)
                               .OrderBy(x => x.SourceIdentity)
                               .AsAsyncEnumerable()
                               .WithCancellation(cancellationToken))
                yield return ValidateAndDetachObservation(seal, observation, pinned!);
        }

        public async IAsyncEnumerable<ObservationHeader> StreamHeadersAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (pinned == null) await OpenAsync(cancellationToken);
            const int batchSize = 512;
            string? afterIdentity = null;
            while (true)
            {
                ObservationHeader[] batch;
                using (var db = store.CreateContext(assessmentId, readOnly: true))
                await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
                {
                    var seal = await ReadSealAsync(db, snapshotId, cancellationToken);
                    ValidateSeal(seal, pinned!);
                    IQueryable<SourceObservationRow> query = db.SourceObservations.AsNoTracking()
                        .Where(x => x.SnapshotId == snapshotId);
                    if (afterIdentity != null)
                        query = query.Where(x => string.Compare(EF.Functions.Collate(x.SourceIdentity, "BINARY"), afterIdentity) > 0);
                    var rows = await query
                        .OrderBy(x => EF.Functions.Collate(x.SourceIdentity, "BINARY"))
                        .Take(batchSize)
                        .Select(x => new
                        {
                            x.ObservationId,
                            x.SourceIdentity,
                            x.AcquisitionStatus,
                            x.MetadataJson,
                        })
                        .ToListAsync(cancellationToken);
                    batch = new ObservationHeader[rows.Count];
                    for (int i = 0; i < rows.Count; i++)
                    {
                        var row = rows[i];
                        if (pinned!.Fingerprints == null || !pinned.Fingerprints.Contains(row.ObservationId))
                            throw new SnapshotIntegrityException(
                                $"Observation {row.ObservationId} is not a member of the sealed snapshot.");
                        batch[i] = new(
                            row.ObservationId,
                            row.SourceIdentity,
                            row.AcquisitionStatus,
                            PnP.Scanning.Core.Pipeline.Contracts.Shared.CollectionJson.TryKind(row.MetadataJson));
                    }
                }

                foreach (ObservationHeader header in batch) yield return header;
                if (batch.Length < batchSize) break;
                afterIdentity = batch[^1].SourceIdentity;
            }
        }
    }

    private sealed class AnalysisWriteCapability(PipelineStore store, Guid assessmentId, Guid runId)
        : IAnalysisResultWriter, IDisposable
    {
        private PinnedManifest? pinned;

        public void Dispose()
        {
            pinned?.Dispose();
            pinned = null;
        }

        private async Task<PinnedManifest> EnsurePinnedAsync(ScanContext db, CancellationToken cancellationToken)
        {
            PinnedManifest next = await AnalysisManifestAsync(db, runId, cancellationToken, collectFingerprints: true);
            if (pinned != null && pinned.Digest != next.Digest)
            {
                next.Dispose();
                throw new SnapshotIntegrityException("The analysis input changed.");
            }

            pinned?.Dispose();
            pinned = next;
            return next;
        }

        public async Task<IReadOnlySet<Guid>> GetCompletedObservationIdsAsync(CancellationToken cancellationToken)
        {
            using var db = store.CreateContext(assessmentId, readOnly: true);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await EnsurePinnedAsync(db, cancellationToken);
            return await CompletedResultsAsync(db, runId, cancellationToken);
        }

        public async Task ValidateCommittedMembershipAsync(
            ISnapshotReader snapshot,
            CancellationToken cancellationToken)
        {
            using var db = store.CreateContext(assessmentId, readOnly: true);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            PinnedManifest active = await EnsurePinnedAsync(db, cancellationToken);
            await VerifyCommittedMembershipAsync(db, runId, active.Manifest.SnapshotId, cancellationToken);
        }

        public async IAsyncEnumerable<Guid> StreamPendingObservationIdsAsync(
            ISnapshotReader snapshot,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (pinned == null)
            {
                using var initDb = store.CreateContext(assessmentId, readOnly: true);
                await using var initTx = await initDb.Database.BeginTransactionAsync(cancellationToken);
                await EnsurePinnedAsync(initDb, cancellationToken);
            }

            Guid snapshotId = pinned!.Manifest.SnapshotId;
            const int batchSize = 512;
            string? afterIdentity = null;
            while (true)
            {
                (Guid ObservationId, string SourceIdentity)[] batch;
                using (var db = store.CreateContext(assessmentId, readOnly: true))
                await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
                {
                    var seal = await ReadSealAsync(db, snapshotId, cancellationToken);
                    ValidateSeal(seal, pinned!);
                    IQueryable<SourceObservationRow> query = db.SourceObservations.AsNoTracking()
                        .Where(o => o.SnapshotId == snapshotId);
                    if (afterIdentity != null)
                        query = query.Where(o => string.Compare(EF.Functions.Collate(o.SourceIdentity, "BINARY"), afterIdentity) > 0);
                    // Keyset-stream only observations missing an AnalysisResult row via SQLite anti-join in O(1) RAM.
                    var rows = await query
                        .Where(o => !db.AnalysisResults.Any(r => r.AnalysisRunId == runId && r.ObservationId == o.ObservationId))
                        .OrderBy(o => EF.Functions.Collate(o.SourceIdentity, "BINARY"))
                        .Take(batchSize)
                        .Select(o => new { o.ObservationId, o.SourceIdentity })
                        .ToListAsync(cancellationToken);
                    batch = new (Guid, string)[rows.Count];
                    for (int i = 0; i < rows.Count; i++)
                    {
                        var row = rows[i];
                        if (pinned!.Fingerprints == null || !pinned.Fingerprints.Contains(row.ObservationId))
                            throw new SnapshotIntegrityException(
                                $"Observation {row.ObservationId} is not a member of the sealed snapshot.");
                        batch[i] = (row.ObservationId, row.SourceIdentity);
                    }
                }

                foreach ((Guid id, _) in batch) yield return id;
                if (batch.Length < batchSize) break;
                afterIdentity = batch[^1].SourceIdentity;
            }
        }

        public async Task WriteAsync(AnalysisResult result, CancellationToken cancellationToken)
        {
            if (pinned == null)
            {
                using var db = store.CreateContext(assessmentId, readOnly: true);
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                await EnsurePinnedAsync(db, cancellationToken);
            }

            await store.WriteAsync(
                assessmentId,
                db => CommitResultAsync(db, runId, result, pinned!, cancellationToken),
                cancellationToken);
        }
    }

    private sealed class PinnedManifest : IDisposable
    {
        internal PinnedManifest(StreamedManifest manifest, DateTime sealedAtUtc)
        {
            Manifest = manifest;
            SealedAtUtc = sealedAtUtc;
        }

        internal StreamedManifest Manifest { get; }
        internal DateTime SealedAtUtc { get; }
        internal string Digest => Manifest.ManifestDigest;
        internal int MemberCount => Manifest.MemberCount;
        internal EphemeralFingerprintStore? Fingerprints => Manifest.Fingerprints;

        public void Dispose() => Manifest.Dispose();
    }

    /// <summary>
    /// Scalar seal state and identity of a snapshot, read without its scope or manifest text so per-observation
    /// verification stays O(1) bytes regardless of tenant/site-list size.
    /// </summary>
    private sealed record SnapshotSeal(
        Guid SnapshotId,
        Guid AssessmentId,
        string ModuleKey,
        string InputVersion,
        int FormatVersion,
        string ScopeJson,
        bool IsSealed,
        DateTime? SealedAtUtc);
}