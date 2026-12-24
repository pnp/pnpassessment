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
    internal const long DefaultWalCheckpointThresholdBytes = 16L * 1024 * 1024;
    internal const int DefaultWalCheckpointIntervalWrites = 32;
    private static readonly TimeSpan DefaultWalBusyBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WalWarningCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReaderDrainTimeout = TimeSpan.FromSeconds(2);
    private static readonly ConcurrentDictionary<string, DatabaseGate> Gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, bool> migrated = new();
    private readonly Func<Guid, ScanContext>? writeContextFactory;
    private readonly long walCheckpointThresholdBytes;
    private readonly int walCheckpointIntervalWrites;
    private readonly TimeSpan walBusyBackoff;
    internal int TruncateCheckpointAttemptsForTesting => Volatile.Read(ref truncateCheckpointAttempts);
    private int truncateCheckpointAttempts;
    internal int PassiveCheckpointAttemptsForTesting => Volatile.Read(ref passiveCheckpointAttempts);
    private int passiveCheckpointAttempts;
    internal Action<string>? BeforeWalCheckpointForTesting { get; set; }
    internal ConcurrentQueue<int>? PrefixBatchSizesForTesting { get; set; }
    internal int PrefixBlobRowsFetchedForTesting => Volatile.Read(ref prefixBlobRowsFetched);
    private int prefixBlobRowsFetched;
    internal void ResetPrefixBlobRowsFetchedForTesting() => Interlocked.Exchange(ref prefixBlobRowsFetched, 0);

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

    /// <summary>
    /// Builds the scalar sizing projection using SQLite <c>length(RawBytes)</c> rather than the trailing <c>Length</c>
    /// column (which is physically stored after <c>RawBytes</c>) so SQLite reads payload byte counts from the record
    /// header without traversing multi-MiB BLOB overflow-page chains.
    /// </summary>
    internal static IQueryable<int?> BuildPrefixLengthQuery(
        ScanContext db,
        Guid snapshotId,
        string identityPrefix,
        string upper,
        string? afterIdentity,
        int maxBatchRows) =>
        BuildPrefixBatchQuery(db, snapshotId, identityPrefix, upper, afterIdentity)
            .OrderBy(x => EF.Functions.Collate(x.SourceIdentity, "BINARY"))
            .Take(maxBatchRows)
            .Select(x => (int?)x.RawBytes!.Length);

    /// <summary>
    /// Selects the exact prefix batch count from candidate payload byte lengths BEFORE materializing BLOBs, enforcing
    /// <paramref name="maxBatchBytes"/> strictly while still allowing a single oversized observation to make progress.
    /// </summary>
    private static (int SelectedCount, bool StoppedEarlyByBytes) SelectPrefixBatchCount(
        IReadOnlyList<int?> lengths,
        long maxBatchBytes)
    {
        int selectedCount = 0;
        long batchBytes = 0;
        for (int i = 0; i < lengths.Count; i++)
        {
            long rowBytes = Math.Max(0L, lengths[i] ?? 0);
            if (selectedCount > 0 && batchBytes + rowBytes > maxBatchBytes)
                return (selectedCount, true);

            selectedCount++;
            batchBytes += rowBytes;
            if (batchBytes >= maxBatchBytes)
                return (selectedCount, i + 1 < lengths.Count);
        }

        return (selectedCount, false);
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

    private Task<IDisposable> EnterReadAsync(Guid assessmentId, CancellationToken token)
    {
        string path = DatabasePath(assessmentId);
        DatabaseGate gate = Gates.GetOrAdd(path, _ => new());
        return gate.EnterReadAsync(token);
    }

    /// <summary>
    /// Serializes the caller's write and commits its atomic transaction after successful cancellation checks.
    /// Periodically checkpoints and truncates the SQLite WAL file once it crosses the configured threshold so
    /// concurrent reads or transient external locks cannot leave assessment.db-wal growing indefinitely.
    /// </summary>
    private async Task<T> WriteAsync<T>(
        Guid assessmentId,
        Func<ScanContext, Task<T>> action,
        CancellationToken token,
        bool create = false,
        bool checkpointWal = false)
    {
        string path = DatabasePath(assessmentId);
        DatabaseGate gate = Gates.GetOrAdd(path, _ => new());
        await gate.WriteLock.WaitAsync(token);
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
            // Point of no return: the transaction is durably committed. Post-commit WAL maintenance runs strictly
            // best-effort with CancellationToken.None so cancellation or a transient WAL-file race never reports a
            // committed write as failed.
            await MaybeCheckpointWalAsync(db, gate, path, checkpointWal);
            return result;
        }
        finally
        {
            gate.WriteLock.Release();
        }
    }

    private async Task MaybeCheckpointWalAsync(
        ScanContext db,
        DatabaseGate gate,
        string dbPath,
        bool force)
    {
        if (writeContextFactory != null) return;
        bool passiveSucceeded = false;
        try
        {
            gate.WritesSinceWalCheck++;
            string walPath = dbPath + "-wal";
            long walBytes = TryGetFileLength(walPath);
            if (walBytes <= 0)
            {
                if (gate.WritesSinceWalCheck >= walCheckpointIntervalWrites) gate.WritesSinceWalCheck = 0;
                return;
            }

            if (!force && walBytes < walCheckpointThresholdBytes)
            {
                if (gate.WritesSinceWalCheck >= walCheckpointIntervalWrites) gate.WritesSinceWalCheck = 0;
                return;
            }

            if (!force && gate.WritesSinceWalCheck < walCheckpointIntervalWrites && walBytes < walCheckpointThresholdBytes * 2)
                return;

            bool inCooldown = !force && DateTime.UtcNow < gate.NextCheckpointAttemptAfterUtc;
            if (inCooldown && (gate.CheckpointFailed || gate.WritesSinceWalCheck < walCheckpointIntervalWrites))
                return;

            gate.WritesSinceWalCheck = 0;

            // Step 1: Non-blocking PASSIVE checkpoint first to flush frames without pausing readers.
            // SQLite permits PASSIVE to return busy == 0 even while frames remain uncheckpointed due to active readers,
            // so inspect both busy AND checkpointed < logFrames to distinguish actual completion from contention.
            Interlocked.Increment(ref passiveCheckpointAttempts);
            (int passiveBusy, int passiveLogFrames, int passiveCheckpointed) =
                await ExecuteWalCheckpointAsync(db, "PASSIVE", busyTimeoutMs: null, CancellationToken.None);
            passiveSucceeded = true;
            gate.CheckpointFailed = false;
            bool passiveIncomplete = passiveBusy != 0 || (passiveLogFrames > 0 && passiveCheckpointed < passiveLogFrames);
            walBytes = TryGetFileLength(walPath);
            if (!force && !passiveIncomplete && walBytes < walCheckpointThresholdBytes)
            {
                gate.NextCheckpointAttemptAfterUtc = default;
                gate.PhysicalTruncateFailed = false;
                return;
            }

            // Enforce the cooldown for blocking TRUNCATE whenever PASSIVE shows reader contention remains OR a prior
            // TRUNCATE/error failed to shrink the physical WAL file on disk (e.g. Windows ERROR_USER_MAPPED_FILE).
            if (inCooldown && (passiveIncomplete || gate.PhysicalTruncateFailed))
                return;

            // Step 2: SQLite's PASSIVE autocheckpoint never truncates the WAL file on disk and can be starved by
            // continuous concurrent readers. Briefly drain in-process PipelineStore readers and run TRUNCATE.
            using (await gate.PauseReadersAsync(ReaderDrainTimeout, CancellationToken.None))
            {
                Interlocked.Increment(ref truncateCheckpointAttempts);
                (int busy, int logFrames, int checkpointed) = await ExecuteWalCheckpointAsync(
                    db,
                    "TRUNCATE",
                    busyTimeoutMs: 500,
                    CancellationToken.None);
                bool truncateIncomplete = busy != 0 || (logFrames > 0 && checkpointed < logFrames);
                long afterBytes = TryGetFileLength(walPath);
                bool physicalTruncateFailed = !truncateIncomplete && afterBytes >= walCheckpointThresholdBytes;
                if (!truncateIncomplete && !physicalTruncateFailed)
                {
                    gate.NextCheckpointAttemptAfterUtc = default;
                    gate.PhysicalTruncateFailed = false;
                }
                else
                {
                    // Back off so an external lock or file mapping (for example OneDrive sync, AV, or a DB viewer)
                    // cannot trigger blocking TRUNCATE attempts on every subsequent observation commit.
                    DateTime now = DateTime.UtcNow;
                    gate.NextCheckpointAttemptAfterUtc = now + walBusyBackoff;
                    gate.PhysicalTruncateFailed = physicalTruncateFailed;
                    if (now - gate.LastWalWarningUtc >= WalWarningCooldown)
                    {
                        gate.LastWalWarningUtc = now;
                        Serilog.Log.Warning(
                            "[Storage] SQLite WAL checkpoint for {DatabasePath} did not shrink WAL (busy={Busy}, " +
                            "checkpointed={Checkpointed}/{LogFrames} frames, walSize={WalBytes} bytes). Another reader, " +
                            "memory-mapped handle, or sync process (for example OneDrive) may be holding the WAL open.",
                            dbPath,
                            busy,
                            checkpointed,
                            logFrames,
                            afterBytes);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            DateTime now = DateTime.UtcNow;
            gate.NextCheckpointAttemptAfterUtc = now + walBusyBackoff;
            gate.CheckpointFailed = !passiveSucceeded;
            gate.PhysicalTruncateFailed = true;
            if (now - gate.LastWalWarningUtc >= WalWarningCooldown)
            {
                gate.LastWalWarningUtc = now;
                Serilog.Log.Warning(ex, "[Storage] Best-effort SQLite WAL checkpoint failed for {DatabasePath}", dbPath);
            }
        }
    }

    private static long TryGetFileLength(string path)
    {
        try
        {
            FileInfo info = new(path);
            return info.Exists ? info.Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private async Task<(int Busy, int LogFrames, int CheckpointedFrames)> ExecuteWalCheckpointAsync(
        ScanContext db,
        string mode,
        int? busyTimeoutMs,
        CancellationToken token)
    {
        BeforeWalCheckpointForTesting?.Invoke(mode);
        await db.Database.OpenConnectionAsync(token);
        DbConnection connection = db.Database.GetDbConnection();
        if (busyTimeoutMs is int timeoutMs)
        {
            using DbCommand setTimeout = connection.CreateCommand();
            setTimeout.CommandText = $"PRAGMA busy_timeout = {timeoutMs};";
            await setTimeout.ExecuteNonQueryAsync(token);
        }

        try
        {
            using (DbCommand setLimit = connection.CreateCommand())
            {
                setLimit.CommandText = $"PRAGMA journal_size_limit = {walCheckpointThresholdBytes};";
                await setLimit.ExecuteNonQueryAsync(token);
            }

            using DbCommand cmd = connection.CreateCommand();
            cmd.CommandText = $"PRAGMA wal_checkpoint({mode});";
            using DbDataReader reader = await cmd.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
                return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
            return (0, 0, 0);
        }
        finally
        {
            if (busyTimeoutMs != null)
            {
                using DbCommand resetTimeout = connection.CreateCommand();
                resetTimeout.CommandText = "PRAGMA busy_timeout = 30000;";
                await resetTimeout.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }
    }

    private sealed class DatabaseGate
    {
        internal SemaphoreSlim WriteLock { get; } = new(1, 1);
        private readonly object sync = new();
        private int activeReaders;
        private TaskCompletionSource? readPause;
        private TaskCompletionSource? readersDrained;
        internal int WritesSinceWalCheck;
        internal DateTime LastWalWarningUtc;
        internal DateTime NextCheckpointAttemptAfterUtc;
        internal bool CheckpointFailed;
        internal bool PhysicalTruncateFailed;

        internal async Task<IDisposable> EnterReadAsync(CancellationToken token)
        {
            while (true)
            {
                Task? wait;
                lock (sync)
                {
                    wait = readPause?.Task;
                    if (wait == null)
                    {
                        activeReaders++;
                        return new ReadLease(this);
                    }
                }

                await wait.WaitAsync(token);
            }
        }

        internal async Task<IDisposable> PauseReadersAsync(TimeSpan drainTimeout, CancellationToken token)
        {
            Task? drainTask;
            TaskCompletionSource pause;
            lock (sync)
            {
                pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
                readPause = pause;
                if (activeReaders > 0)
                {
                    readersDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    drainTask = readersDrained.Task;
                }
                else
                {
                    drainTask = null;
                }
            }

            try
            {
                if (drainTask != null)
                {
                    using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeoutCts.CancelAfter(drainTimeout);
                    try
                    {
                        await drainTask.WaitAsync(timeoutCts.Token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        // Drain timed out; proceed with best-effort checkpoint without deadlocking.
                    }
                }

                return new PauseLease(this, pause);
            }
            catch
            {
                ReleasePause(pause);
                throw;
            }
        }

        private void ExitRead()
        {
            TaskCompletionSource? drained = null;
            lock (sync)
            {
                if (--activeReaders == 0)
                {
                    drained = readersDrained;
                    readersDrained = null;
                }
            }

            drained?.TrySetResult();
        }

        private void ReleasePause(TaskCompletionSource pause)
        {
            lock (sync)
            {
                if (ReferenceEquals(readPause, pause))
                    readPause = null;
                readersDrained = null;
            }

            pause.TrySetResult();
        }

        private sealed class ReadLease(DatabaseGate gate) : IDisposable
        {
            private int disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                    gate.ExitRead();
            }
        }

        private sealed class PauseLease(DatabaseGate gate, TaskCompletionSource pause) : IDisposable
        {
            private int disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                    gate.ReleasePause(pause);
            }
        }
    }

    internal async Task<IReadOnlyList<PhaseRunRow>> GetRunsAsync(Guid assessmentId, CancellationToken token = default)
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
            using IDisposable readLease = await store.EnterReadAsync(assessmentId, cancellationToken);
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
            const int maxBatchRows = 32;
            const long maxBatchBytes = 4L * 1024 * 1024;
            string? afterIdentity = null;
            while (true)
            {
                List<SourceRecord> batch = new();
                int candidateCount;
                bool stoppedEarlyByBytes;
                using (await store.EnterReadAsync(assessmentId, cancellationToken))
                using (var db = store.CreateContext(assessmentId, readOnly: true))
                await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
                {
                    var seal = await ReadSealAsync(db, snapshotId, cancellationToken);
                    ValidateSeal(seal, pinned!);
                    IQueryable<SourceObservationRow> rangeQuery = BuildPrefixBatchQuery(
                        db, snapshotId, identityPrefix, upper, afterIdentity);
                    // Step 1: Project SQLite length(RawBytes) from the record header without traversing BLOB overflow
                    // pages or materializing over-budget BLOBs twice.
                    List<int?> lengths = await BuildPrefixLengthQuery(
                            db, snapshotId, identityPrefix, upper, afterIdentity, maxBatchRows)
                        .ToListAsync(cancellationToken);
                    candidateCount = lengths.Count;
                    (int selectedCount, stoppedEarlyByBytes) = SelectPrefixBatchCount(lengths, maxBatchBytes);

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
                foreach (SourceRecord item in batch) yield return item;
                if (batch.Count == 0 || (!stoppedEarlyByBytes && candidateCount < maxBatchRows)) break;
                afterIdentity = batch[^1].SourceIdentity;
            }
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