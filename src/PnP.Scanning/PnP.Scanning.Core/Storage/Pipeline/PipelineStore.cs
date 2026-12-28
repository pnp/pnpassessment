#nullable enable
using System.Collections.Concurrent;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Pipeline.Contracts.Module;

namespace PnP.Scanning.Core.Storage.Pipeline;

/// <summary>Assessment-scoped persistence; it does not schedule phases or select runtime modules.</summary>
internal sealed partial class PipelineStore
{
    internal const long DefaultWalCheckpointThresholdBytes = SqliteDatabaseCoordinator.DefaultWalCheckpointThresholdBytes;
    internal const int DefaultWalCheckpointIntervalWrites = SqliteDatabaseCoordinator.DefaultWalCheckpointIntervalWrites;
    private static readonly TimeSpan DefaultWalBusyBackoff = SqliteDatabaseCoordinator.DefaultWalBusyBackoff;
    private readonly ConcurrentDictionary<Guid, bool> migrated = new();
    private volatile bool startupRecoveryCompleted;
    private readonly ConcurrentDictionary<Guid, byte> reconciledAssessments = new();
    private readonly ConcurrentDictionary<Guid, byte> admittingAssessments = new();
    private readonly ConcurrentDictionary<Guid, Exception> pendingStartupRecoveries = new();
    private readonly ConcurrentDictionary<Guid, PendingSettlement> pendingLiveSettlements = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> startupRecoveryLocks = new();
    internal Func<Guid, bool>? IsAssessmentActive { get; set; }
    private readonly Func<Guid, ScanContext>? writeContextFactory;
    private readonly long walCheckpointThresholdBytes;
    private readonly int walCheckpointIntervalWrites;
    private readonly TimeSpan walBusyBackoff;
    internal int TruncateCheckpointAttemptsForTesting => Volatile.Read(ref truncateCheckpointAttempts);
    private int truncateCheckpointAttempts;
    internal int PassiveCheckpointAttemptsForTesting => Volatile.Read(ref passiveCheckpointAttempts);
    private int passiveCheckpointAttempts;
    internal Action<string>? BeforeWalCheckpointForTesting { get; set; }
    internal Func<DateTime>? UtcNowForTesting { get; set; }
    internal ConcurrentQueue<int>? PrefixBatchSizesForTesting { get; set; }
    internal int PrefixBlobRowsFetchedForTesting => Volatile.Read(ref prefixBlobRowsFetched);
    private int prefixBlobRowsFetched;
    internal void ResetPrefixBlobRowsFetchedForTesting() => Interlocked.Exchange(ref prefixBlobRowsFetched, 0);
    internal int JournalPointReadsForTesting => Volatile.Read(ref journalPointReadsForTesting);
    private int journalPointReadsForTesting;
    internal void ResetJournalPointReadsForTesting() => Interlocked.Exchange(ref journalPointReadsForTesting, 0);

    internal PipelineStore(
        string rootDirectory,
        Func<Guid, ScanContext>? writeContextFactory = null,
        long walCheckpointThresholdBytes = DefaultWalCheckpointThresholdBytes,
        int walCheckpointIntervalWrites = DefaultWalCheckpointIntervalWrites,
        TimeSpan? walBusyBackoff = null)
    {
        RootDirectory = Path.GetFullPath(rootDirectory);
        this.writeContextFactory = writeContextFactory;
        this.walCheckpointThresholdBytes = walCheckpointThresholdBytes > 0
            ? walCheckpointThresholdBytes
            : DefaultWalCheckpointThresholdBytes;
        this.walCheckpointIntervalWrites = walCheckpointIntervalWrites > 0
            ? walCheckpointIntervalWrites
            : DefaultWalCheckpointIntervalWrites;
        this.walBusyBackoff = walBusyBackoff is { TotalMilliseconds: > 0 } backoff
            ? backoff
            : DefaultWalBusyBackoff;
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

    /// <summary>
    /// Builds a single-lower-bound keyset range query over <c>(SnapshotId, SourceIdentity)</c> so the first batch uses
    /// <c>SeekGE</c> on <paramref name="identityPrefix"/> and continuation batches use <c>SeekGT</c> directly on
    /// <paramref name="afterIdentity"/> without retaining the redundant prefix lower bound as a residual scan filter.
    /// </summary>
    internal static IQueryable<SourceObservationRow> BuildPrefixBatchQuery(
        ScanContext db,
        Guid snapshotId,
        string identityPrefix,
        string upper,
        string? afterIdentity) =>
        afterIdentity == null
            ? db.SourceObservations.AsNoTracking()
                .Where(x => x.SnapshotId == snapshotId &&
                            string.Compare(EF.Functions.Collate(x.SourceIdentity, "BINARY"), identityPrefix) >= 0 &&
                            string.Compare(EF.Functions.Collate(x.SourceIdentity, "BINARY"), upper) < 0)
            : db.SourceObservations.AsNoTracking()
                .Where(x => x.SnapshotId == snapshotId &&
                            string.Compare(EF.Functions.Collate(x.SourceIdentity, "BINARY"), afterIdentity) > 0 &&
                            string.Compare(EF.Functions.Collate(x.SourceIdentity, "BINARY"), upper) < 0);

    internal readonly record struct PrefixRowSize(
        long RawBytesOctets,
        long MetadataOctets,
        long AcquisitionErrorOctets,
        long SourceIdentityOctets)
    {
        // For every valid UTF-8 sequence (1-byte ASCII -> 2 UTF-16 bytes, 2-byte -> 2, 3-byte -> 2, 4-byte
        // supplementary surrogate pair -> 4), UTF-16 bytes <= 2 * UTF-8 octets. Using SQLite octet_length() reads
        // ONLY record-header serial types (zero UTF-8 code-point scan / zero overflow-page reads) while strictly
        // upper-bounding managed UTF-16 memory even for supplementary Unicode.
        internal long EstimatedMemoryBytes =>
            Math.Max(0L, RawBytesOctets) +
            (Math.Max(0L, MetadataOctets) +
             Math.Max(0L, AcquisitionErrorOctets) +
             Math.Max(0L, SourceIdentityOctets)) * 2L;
    }

    /// <summary>
    /// Bounds progress/lifecycle diagnostics (<c>PhaseRuns.LastError</c>, analysis result <c>Reason</c>, <c>History</c>,
    /// and gRPC <c>ErrorSummary</c>) so multi-MiB HTTP response bodies stay inside immutable source observations
    /// without amplifying SQLite writes or tripping gRPC's 4 MiB message limit. Truncated values carry a 12-hex
    /// SHA-256 digest suffix so distinct long diagnostics remain distinguishable during idempotent replay checks.
    /// </summary>
    internal static string BoundDiagnosticText(string? text, int maxChars = 1024)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.Length <= maxChars) return text;
        string digest = ComputeStreamingUtf8Sha256Hex(text)[..12];
        string suffix = $"... [truncated:#{digest}]";
        int keep = Math.Max(0, maxChars - suffix.Length);
        if (keep > 0 && keep < text.Length && char.IsHighSurrogate(text[keep - 1]))
            keep--;
        return string.Concat(text.AsSpan(0, keep), suffix);
    }

    private static int sqliteSupportsOctetLength = -1; // -1 = unknown, 0 = < 3.43, 1 = >= 3.43

    internal static bool SupportsOctetLength(DbConnection connection, DbTransaction? transaction = null)
    {
        int cached = Volatile.Read(ref sqliteSupportsOctetLength);
        if (cached >= 0) return cached == 1;

        bool openedHere = connection.State != System.Data.ConnectionState.Open;
        if (openedHere) connection.Open();
        try
        {
            using DbCommand cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT sqlite_version();";
            string? raw = cmd.ExecuteScalar() as string;
            bool supported = IsOctetLengthSupportedVersion(raw);
            Volatile.Write(ref sqliteSupportsOctetLength, supported ? 1 : 0);
            return supported;
        }
        finally
        {
            if (openedHere) connection.Close();
        }
    }

    internal static bool IsOctetLengthSupportedVersion(string? sqliteVersion)
    {
        if (string.IsNullOrWhiteSpace(sqliteVersion)) return false;
        string[] parts = sqliteVersion.Split('.');
        return parts.Length >= 2 &&
               int.TryParse(parts[0], out int major) &&
               int.TryParse(parts[1], out int minor) &&
               (major > 3 || (major == 3 && minor >= 43));
    }

    /// <summary>
    /// Creates the SQLite sizing command: uses record-header-only <c>octet_length(...)</c> on SQLite &gt;= 3.43
    /// (zero overflow-page reads / zero UTF-8 code-point scans) and falls back to <c>length("RawBytes")</c> +
    /// <c>length(CAST(... AS BLOB))</c> on older SQLite builds (paired with early reader stop in
    /// <see cref="SelectPrefixBatchFromDatabaseAsync"/> so large text rows are never repeatedly materialized).
    /// </summary>
    internal static DbCommand BuildPrefixLengthCommand(
        DbConnection connection,
        Guid snapshotId,
        string identityPrefix,
        string upper,
        string? afterIdentity,
        int maxBatchRows,
        bool? useOctetLength = null,
        DbTransaction? transaction = null)
    {
        bool octetLength = useOctetLength ?? SupportsOctetLength(connection, transaction);
        string projections = octetLength
            ? """
                    octet_length("RawBytes"),
                    octet_length("MetadataJson"),
                    octet_length("AcquisitionError"),
                    octet_length("SourceIdentity")
              """
            : """
                    length("RawBytes"),
                    length(CAST("MetadataJson" AS BLOB)),
                    length(CAST("AcquisitionError" AS BLOB)),
                    length(CAST("SourceIdentity" AS BLOB))
              """;

        DbCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        if (afterIdentity == null)
        {
            cmd.CommandText =
                $"""
                SELECT
                {projections}
                FROM "SourceObservations"
                WHERE "SnapshotId" = $snapshotId
                  AND "SourceIdentity" COLLATE BINARY >= $prefix
                  AND "SourceIdentity" COLLATE BINARY < $upper
                ORDER BY "SourceIdentity" COLLATE BINARY
                LIMIT $limit;
                """;
            AddParam(cmd, "$prefix").Value = identityPrefix;
        }
        else
        {
            cmd.CommandText =
                $"""
                SELECT
                {projections}
                FROM "SourceObservations"
                WHERE "SnapshotId" = $snapshotId
                  AND "SourceIdentity" COLLATE BINARY > $after
                  AND "SourceIdentity" COLLATE BINARY < $upper
                ORDER BY "SourceIdentity" COLLATE BINARY
                LIMIT $limit;
                """;
            AddParam(cmd, "$after").Value = afterIdentity;
        }

        AddParam(cmd, "$snapshotId").Value = snapshotId.ToString("D").ToUpperInvariant();
        AddParam(cmd, "$upper").Value = upper;
        AddParam(cmd, "$limit").Value = maxBatchRows;
        return cmd;
    }

    /// <summary>
    /// Streams candidate row byte lengths from SQLite and stops reading immediately once <paramref name="maxBatchBytes"/>
    /// is reached (always admitting at least one row so single oversized observations still progress).
    /// </summary>
    internal static async Task<(int SelectedCount, bool HasMoreRows)> SelectPrefixBatchFromDatabaseAsync(
        ScanContext db,
        Guid snapshotId,
        string identityPrefix,
        string upper,
        string? afterIdentity,
        int maxBatchRows,
        long maxBatchBytes,
        CancellationToken token,
        bool? useOctetLength = null)
    {
        DbConnection conn = db.Database.GetDbConnection();
        DbTransaction? tx = db.Database.CurrentTransaction is { } currentTx
            ? Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions.GetDbTransaction(currentTx)
            : null;
        using DbCommand cmd = BuildPrefixLengthCommand(
            conn,
            snapshotId,
            identityPrefix,
            upper,
            afterIdentity,
            maxBatchRows,
            useOctetLength,
            tx);
        int selectedCount = 0;
        long batchBytes = 0;
        int readCount = 0;
        using DbDataReader reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            readCount++;
            PrefixRowSize size = new(
                reader.IsDBNull(0) ? 0L : reader.GetInt64(0),
                reader.IsDBNull(1) ? 0L : reader.GetInt64(1),
                reader.IsDBNull(2) ? 0L : reader.GetInt64(2),
                reader.IsDBNull(3) ? 0L : reader.GetInt64(3));
            long rowBytes = size.EstimatedMemoryBytes;
            if (selectedCount > 0 && batchBytes + rowBytes > maxBatchBytes)
                return (selectedCount, true);

            selectedCount++;
            batchBytes += rowBytes;
            if (batchBytes >= maxBatchBytes)
                return (selectedCount, true);
        }

        return (selectedCount, readCount >= maxBatchRows);
    }

    internal string DatabasePath(Guid assessmentId)
    {
        if (assessmentId == Guid.Empty)
            throw new ArgumentException("An assessment ID is required.", nameof(assessmentId));
        return Path.Combine(RootDirectory, assessmentId.ToString(), StorageManager.DbName);
    }

    internal Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? ReadContextInterceptorForTesting { get; set; }

    /// <summary>Creates an assessment-bound SQLite context, read-only on request.</summary>
    internal ScanContext CreateContext(Guid assessmentId, bool readOnly = false, int? commandTimeoutSeconds = null, bool mustExist = false)
    {
        if (!readOnly && writeContextFactory != null)
            return ConfigureContextTimeout(writeContextFactory(assessmentId), commandTimeoutSeconds);

        DbContextOptionsBuilder<ScanContext> builder = new DbContextOptionsBuilder<ScanContext>().UseSqlite(
            new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath(assessmentId),
                Mode = readOnly
                    ? SqliteOpenMode.ReadOnly
                    : mustExist
                        ? SqliteOpenMode.ReadWrite
                        : SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
                DefaultTimeout = commandTimeoutSeconds ?? 30,
            }.ToString());
        if (readOnly && ReadContextInterceptorForTesting != null)
            builder.AddInterceptors(ReadContextInterceptorForTesting);
        return ConfigureContextTimeout(new ScanContext(builder.Options), commandTimeoutSeconds);
    }

    private static ScanContext ConfigureContextTimeout(ScanContext db, int? commandTimeoutSeconds)
    {
        if (commandTimeoutSeconds is int timeoutSeconds)
        {
            db.Database.SetCommandTimeout(timeoutSeconds);
            if (db.Database.GetDbConnection() is SqliteConnection sqliteConnection)
                sqliteConnection.DefaultTimeout = timeoutSeconds;
        }

        return db;
    }

    private Task<IDisposable> EnterReadAsync(Guid assessmentId, CancellationToken token) =>
        SqliteDatabaseCoordinator.EnterReadAsync(DatabasePath(assessmentId), token);

    /// <summary>
    /// Serializes the caller's write against the shared assessment-path gate and commits its atomic transaction after
    /// successful cancellation checks. Periodically checkpoints and truncates the SQLite WAL file once it crosses the
    /// configured threshold so concurrent reads or transient external locks cannot leave assessment.db-wal growing
    /// indefinitely.
    /// </summary>
    private async Task<T> WriteAsync<T>(
        Guid assessmentId,
        Func<ScanContext, Task<T>> action,
        CancellationToken token,
        bool create = false,
        bool checkpointWal = false,
        int? commandTimeoutSeconds = null)
    {
        string path = DatabasePath(assessmentId);
        SqliteDatabaseCoordinator.DatabaseGate gate = SqliteDatabaseCoordinator.GetGate(path);
        await gate.WriteLock.WaitAsync(token);
        try
        {
            if (!create && !File.Exists(path))
                throw new AssessmentStorageUnavailableException($"Assessment '{assessmentId}' database '{path}' was not found.", path);
            if (create) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using ScanContext db = CreateContext(assessmentId, readOnly: false, commandTimeoutSeconds: commandTimeoutSeconds, mustExist: !create);
            if (!migrated.ContainsKey(assessmentId))
            {
                await db.Database.MigrateAsync(token);
                migrated.TryAdd(assessmentId, true);
            }

            await SqliteDatabaseCoordinator.ApplyWriterJournalSizeLimitAsync(db, walCheckpointThresholdBytes, token);
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction =
                await db.Database.BeginTransactionAsync(token);
            T result = await action(db);
            await db.SaveChangesAsync(token);
            token.ThrowIfCancellationRequested();
            await transaction.CommitAsync(token);
            // Point of no return: the transaction is durably committed. Post-commit WAL maintenance runs strictly
            // best-effort with CancellationToken.None so cancellation or a transient WAL-file race never reports a
            // committed write as failed.
            if (writeContextFactory == null)
            {
                await SqliteDatabaseCoordinator.TryCheckpointWalAsync(
                    db,
                    gate,
                    path,
                    walCheckpointThresholdBytes,
                    walCheckpointIntervalWrites,
                    walBusyBackoff,
                    checkpointWal,
                    BeforeWalCheckpointForTesting,
                    () => Interlocked.Increment(ref passiveCheckpointAttempts),
                    () => Interlocked.Increment(ref truncateCheckpointAttempts),
                    UtcNowForTesting);
            }

            return result;
        }
        finally
        {
            gate.WriteLock.Release();
        }
    }

    /// <summary>
    /// Runs a best-effort forced WAL checkpoint under the shared database gate before root settlement so heavy WAL
    /// frames are flushed before <see cref="ScanStatus.Finished"/> / <see cref="ScanStatus.Paused"/> /
    /// <see cref="ScanStatus.Terminated"/> becomes visible to external pollers.
    /// </summary>
    internal async Task CheckpointWalBestEffortAsync(Guid assessmentId)
    {
        if (writeContextFactory != null) return;
        string path = DatabasePath(assessmentId);
        if (!File.Exists(path)) return;
        SqliteDatabaseCoordinator.DatabaseGate gate = SqliteDatabaseCoordinator.GetGate(path);
        await gate.WriteLock.WaitAsync(CancellationToken.None);
        try
        {
            if (!File.Exists(path)) return;
            using ScanContext db = CreateContext(assessmentId, readOnly: false, mustExist: true);
            await SqliteDatabaseCoordinator.TryCheckpointWalAsync(
                db,
                gate,
                path,
                walCheckpointThresholdBytes,
                walCheckpointIntervalWrites,
                walBusyBackoff,
                force: true,
                BeforeWalCheckpointForTesting,
                () => Interlocked.Increment(ref passiveCheckpointAttempts),
                () => Interlocked.Increment(ref truncateCheckpointAttempts),
                UtcNowForTesting);
        }
        catch
        {
            // Strictly best-effort.
        }
        finally
        {
            gate.WriteLock.Release();
        }
    }

    internal async Task<IReadOnlyList<PhaseRunRow>> GetRunsAsync(Guid assessmentId, CancellationToken token = default)
    {
        await EnsureStartupRecoveredAsync(assessmentId, token);
        return await GetRunsCoreAsync(assessmentId, token);
    }

    private async Task<IReadOnlyList<PhaseRunRow>> GetRunsCoreAsync(Guid assessmentId, CancellationToken token = default)
    {
        using IDisposable readLease = await EnterReadAsync(assessmentId, token);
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
            using IDisposable readLease = await store.EnterReadAsync(assessmentId, cancellationToken);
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
            // Consult the pinned identity index first so genuinely absent optional observations return null while a
            // pinned observation moved or deleted after manifest verification throws SnapshotIntegrityException.
            if (pinned!.Fingerprints == null ||
                !pinned.Fingerprints.TryGetIdentity(sourceIdentity, out Guid expectedObservationId))
                return null;

            using IDisposable readLease = await store.EnterReadAsync(assessmentId, cancellationToken);
            using var db = store.CreateContext(assessmentId, readOnly: true);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var seal = await ReadSealAsync(db, snapshotId, cancellationToken);
            ValidateSeal(seal, pinned);
            SourceObservationRow? observation = await db.SourceObservations.AsNoTracking()
                .SingleOrDefaultAsync(
                    x => x.SnapshotId == snapshotId && x.SourceIdentity == sourceIdentity,
                    cancellationToken);
            if (observation == null || observation.ObservationId != expectedObservationId)
                throw new SnapshotIntegrityException(
                    $"Sealed source observation '{sourceIdentity}' is missing or moved after manifest validation.");
            return ValidateAndDetachObservation(seal, observation, pinned);
        }

        public async IAsyncEnumerable<SourceRecord> ReadByPrefixAsync(
            string identityPrefix,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (pinned == null) await OpenAsync(cancellationToken);
            string upper = NextPrefix(identityPrefix);
            int expectedPrefixCount = pinned!.Fingerprints!.CountIdentityPrefix(identityPrefix, upper);
            int yieldedCount = 0;
            const int maxBatchRows = 32;
            const long maxBatchBytes = 4L * 1024 * 1024;
            string? afterIdentity = null;
            while (true)
            {
                List<SourceRecord> batch = new();
                bool hasMoreRows;
                using (await store.EnterReadAsync(assessmentId, cancellationToken))
                using (var db = store.CreateContext(assessmentId, readOnly: true))
                await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
                {
                    var seal = await ReadSealAsync(db, snapshotId, cancellationToken);
                    ValidateSeal(seal, pinned!);
                    IQueryable<SourceObservationRow> rangeQuery = BuildPrefixBatchQuery(
                        db, snapshotId, identityPrefix, upper, afterIdentity);
                    // Step 1: Stream candidate byte sizes (header-only octet_length on SQLite >= 3.43, or early-stopping
                    // BLOB-cast length fallback on older SQLite builds) and stop reading once maxBatchBytes is reached.
                    (int selectedCount, hasMoreRows) = await SelectPrefixBatchFromDatabaseAsync(
                        db, snapshotId, identityPrefix, upper, afterIdentity, maxBatchRows, maxBatchBytes, cancellationToken);

                    if (selectedCount > 0)
                    {
                        // Step 2: Materialize only the selected observations inside the same snapshot transaction.
                        await foreach (SourceObservationRow row in rangeQuery
                                           .OrderBy(x => EF.Functions.Collate(x.SourceIdentity, "BINARY"))
                                           .Take(selectedCount)
                                           .AsAsyncEnumerable()
                                           .WithCancellation(cancellationToken))
                        {
                            Interlocked.Increment(ref store.prefixBlobRowsFetched);
                            SourceRecord detached = ValidateAndDetachObservation(seal, row, pinned!);
                            row.RawBytes = null;
                            batch.Add(detached);
                        }
                    }
                }

                if (batch.Count > 0) store.PrefixBatchSizesForTesting?.Enqueue(batch.Count);
                foreach (SourceRecord item in batch)
                {
                    yieldedCount++;
                    yield return item;
                }

                if (batch.Count == 0 || !hasMoreRows) break;
                afterIdentity = batch[^1].SourceIdentity;
            }

            if (yieldedCount != expectedPrefixCount)
                throw new SnapshotIntegrityException(
                    $"Sealed source stream for prefix '{identityPrefix}' yielded {yieldedCount} observation(s), expected {expectedPrefixCount}.");
        }

        public async IAsyncEnumerable<ObservationHeader> StreamHeadersAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (pinned == null) await OpenAsync(cancellationToken);
            const int batchSize = 512;
            string? afterIdentity = null;
            int yielded = 0;
            while (true)
            {
                ObservationHeader[] batch;
                using (await store.EnterReadAsync(assessmentId, cancellationToken))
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
                        string? kind = PnP.Scanning.Core.Pipeline.Contracts.Shared.CollectionJson.TryKind(row.MetadataJson);
                        if (pinned!.Fingerprints == null ||
                            !pinned.Fingerprints.VerifyPinnedHeader(
                                row.SourceIdentity,
                                row.ObservationId,
                                row.AcquisitionStatus,
                                kind))
                            throw new SnapshotIntegrityException(
                                $"Observation header '{row.SourceIdentity}' ({row.ObservationId}) differs from the sealed snapshot manifest.");
                        batch[i] = new(
                            row.ObservationId,
                            row.SourceIdentity,
                            row.AcquisitionStatus,
                            kind);
                    }
                }

                foreach (ObservationHeader header in batch)
                {
                    yielded++;
                    yield return header;
                }

                if (batch.Length < batchSize) break;
                afterIdentity = batch[^1].SourceIdentity;
            }

            if (yielded != pinned!.MemberCount)
                throw new SnapshotIntegrityException(
                    $"Sealed observation header stream yielded {yielded} row(s), expected {pinned.MemberCount}.");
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
            using IDisposable readLease = await store.EnterReadAsync(assessmentId, cancellationToken);
            using var db = store.CreateContext(assessmentId, readOnly: true);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await EnsurePinnedAsync(db, cancellationToken);
            return await CompletedResultsAsync(db, runId, cancellationToken);
        }

        public async Task ValidateCommittedMembershipAsync(
            ISnapshotReader snapshot,
            CancellationToken cancellationToken)
        {
            using IDisposable readLease = await store.EnterReadAsync(assessmentId, cancellationToken);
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
                using (await store.EnterReadAsync(assessmentId, cancellationToken))
                using (var initDb = store.CreateContext(assessmentId, readOnly: true))
                await using (var initTx = await initDb.Database.BeginTransactionAsync(cancellationToken))
                {
                    await EnsurePinnedAsync(initDb, cancellationToken);
                }
            }

            Guid snapshotId = pinned!.Manifest.SnapshotId;
            const int batchSize = 512;
            string? afterIdentity = null;
            while (true)
            {
                (Guid ObservationId, string SourceIdentity)[] batch;
                using (await store.EnterReadAsync(assessmentId, cancellationToken))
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