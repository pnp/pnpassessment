#nullable enable
using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace PnP.Scanning.Core.Storage;

/// <summary>
/// Assessment-path-scoped SQLite single-writer coordination and best-effort WAL maintenance shared across
/// <see cref="Pipeline.PipelineStore"/>, <see cref="StorageManager"/>, <see cref="Services.LegacyAssessmentRecovery"/>,
/// and retained mixed-mode Classic component writers.
/// </summary>
internal static class SqliteDatabaseCoordinator
{
    internal const long DefaultWalCheckpointThresholdBytes = 16L * 1024 * 1024;
    internal const int DefaultWalCheckpointIntervalWrites = 32;
    internal static readonly TimeSpan DefaultWalBusyBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WalWarningCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReaderDrainTimeout = TimeSpan.FromSeconds(2);
    private static readonly ConcurrentDictionary<string, DatabaseGate> Gates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> ActiveLegacyDatabases = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static void MarkLegacyDatabaseActive(string dbPath) =>
        ActiveLegacyDatabases[Path.GetFullPath(dbPath)] = 1;

    internal static void MarkLegacyDatabaseInactive(string dbPath) =>
        ActiveLegacyDatabases.TryRemove(Path.GetFullPath(dbPath), out _);

    internal static bool IsLegacyDatabaseActive(string dbPath) =>
        ActiveLegacyDatabases.ContainsKey(Path.GetFullPath(dbPath));

    internal static DatabaseGate GetGate(string dbPath) =>
        Gates.GetOrAdd(Path.GetFullPath(dbPath), _ => new DatabaseGate());

    internal static Task<IDisposable> EnterReadAsync(string dbPath, CancellationToken token) =>
        GetGate(dbPath).EnterReadAsync(token);

    /// <summary>
    /// Acquires a shared read lease over materialized compatibility tables (e.g., CSV report export) so a concurrent
    /// <c>MaterializeClassicAsync</c> rebuild cannot delete or half-replace tables mid-export. Multiple exports run
    /// concurrently; must always be acquired OUTSIDE <see cref="EnterReadAsync"/> and <see cref="ExecuteWriteAsync"/>.
    /// </summary>
    internal static Task<IDisposable> EnterCompatibilityReadAsync(string dbPath, CancellationToken token) =>
        GetGate(dbPath).EnterCompatibilityReadAsync(token);

    /// <summary>
    /// Acquires an exclusive write lease over materialized compatibility tables for <c>MaterializeClassicAsync</c>,
    /// waiting for active exports to finish and blocking new exports until the rebuild settles.
    /// </summary>
    internal static Task<IDisposable> EnterCompatibilityWriteAsync(string dbPath, CancellationToken token) =>
        GetGate(dbPath).EnterCompatibilityWriteAsync(token);

    /// <summary>
    /// Serializes a database write against the shared assessment-path gate so mixed-mode <see cref="StorageManager"/>
    /// and <see cref="Pipeline.PipelineStore"/> writers never contend on the same SQLite file. Callers must never hold
    /// this lock across network/SharePoint requests or acquire it nested inside an already-locked transaction.
    /// </summary>
    internal static async Task ExecuteWriteAsync(
        string dbPath,
        Func<Task> action,
        CancellationToken token = default)
    {
        DatabaseGate gate = GetGate(dbPath);
        await gate.WriteLock.WaitAsync(token);
        try
        {
            await action();
        }
        finally
        {
            gate.WriteLock.Release();
        }
    }

    internal static async Task<T> ExecuteWriteAsync<T>(
        string dbPath,
        Func<Task<T>> action,
        CancellationToken token = default)
    {
        DatabaseGate gate = GetGate(dbPath);
        await gate.WriteLock.WaitAsync(token);
        try
        {
            return await action();
        }
        finally
        {
            gate.WriteLock.Release();
        }
    }

    private static long EffectivePassiveJournalSizeLimit(long walThresholdBytes) =>
        Math.Min(Math.Max(0L, walThresholdBytes / 4), 4L * 1024 * 1024);

    /// <summary>
    /// Runs best-effort post-commit WAL checkpoint maintenance using default thresholds, suitable for
    /// <see cref="StorageManager"/> and <see cref="Services.LegacyAssessmentRecovery"/>. Never throws after a commit.
    /// </summary>
    internal static Task TryCheckpointWalBestEffortAsync(
        ScanContext db,
        string dbPath,
        bool force) =>
        TryCheckpointWalAsync(
            db,
            GetGate(dbPath),
            dbPath,
            DefaultWalCheckpointThresholdBytes,
            DefaultWalCheckpointIntervalWrites,
            DefaultWalBusyBackoff,
            force);

    /// <summary>
    /// Runs strictly best-effort post-commit WAL maintenance (<see cref="CancellationToken.None"/>) with non-blocking
    /// <c>PASSIVE</c> first, reader-drained <c>TRUNCATE</c> + <c>PRAGMA journal_size_limit</c> when above threshold,
    /// and separate contention, physical-truncation (<c>ERROR_USER_MAPPED_FILE</c> / <c>TRUNCATE</c>-only error), and
    /// <c>PASSIVE</c>-failure backoff states.
    /// </summary>
    internal static async Task TryCheckpointWalAsync(
        ScanContext db,
        DatabaseGate gate,
        string dbPath,
        long walCheckpointThresholdBytes,
        int walCheckpointIntervalWrites,
        TimeSpan walBusyBackoff,
        bool force,
        Action<string>? beforeWalCheckpoint = null,
        Action? onPassiveAttempt = null,
        Action? onTruncateAttempt = null,
        Func<DateTime>? utcNow = null)
    {
        Func<DateTime> clock = utcNow ?? (() => DateTime.UtcNow);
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

            bool inCooldown = !force && clock() < gate.NextCheckpointAttemptAfterUtc;
            if (inCooldown && (gate.CheckpointFailed || gate.WritesSinceWalCheck < walCheckpointIntervalWrites))
                return;

            gate.WritesSinceWalCheck = 0;

            // Step 1: Non-blocking PASSIVE checkpoint first to flush frames without pausing readers.
            // SQLite permits PASSIVE to return busy == 0 even while frames remain uncheckpointed due to active readers,
            // so inspect both busy AND checkpointed < logFrames to distinguish actual completion from contention.
            onPassiveAttempt?.Invoke();
            (int passiveBusy, int passiveLogFrames, int passiveCheckpointed) = await ExecuteWalCheckpointAsync(
                db,
                "PASSIVE",
                walCheckpointThresholdBytes,
                busyTimeoutMs: null,
                beforeWalCheckpoint,
                CancellationToken.None);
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

            // Enforce cooldown for blocking TRUNCATE whenever PASSIVE shows reader contention remains OR a prior
            // TRUNCATE/error failed to shrink the physical WAL file on disk (e.g. Windows ERROR_USER_MAPPED_FILE).
            if (inCooldown && (passiveIncomplete || gate.PhysicalTruncateFailed))
                return;

            // Step 2: SQLite's PASSIVE autocheckpoint never truncates the WAL file on disk and can be starved by
            // continuous concurrent readers. Briefly drain in-process readers and run TRUNCATE.
            using (await gate.PauseReadersAsync(ReaderDrainTimeout, CancellationToken.None))
            {
                onTruncateAttempt?.Invoke();
                (int busy, int logFrames, int checkpointed) = await ExecuteWalCheckpointAsync(
                    db,
                    "TRUNCATE",
                    walCheckpointThresholdBytes,
                    busyTimeoutMs: 500,
                    beforeWalCheckpoint,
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
                    DateTime now = clock();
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
            DateTime now = clock();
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

    /// <summary>
    /// Applies the bounded <c>PRAGMA journal_size_limit</c> on a writer connection BEFORE its transaction begins so
    /// unpooled short-lived writers inherit the limit on WAL reset rather than relying only on post-commit checkpoints.
    /// </summary>
    internal static async Task ApplyWriterJournalSizeLimitAsync(
        ScanContext db,
        long walCheckpointThresholdBytes = DefaultWalCheckpointThresholdBytes,
        CancellationToken token = default)
    {
        await db.Database.OpenConnectionAsync(token);
        DbConnection connection = db.Database.GetDbConnection();
        long limitBytes = EffectivePassiveJournalSizeLimit(walCheckpointThresholdBytes);
        using DbCommand setLimit = connection.CreateCommand();
        setLimit.CommandText = $"PRAGMA journal_size_limit = {limitBytes};";
        await setLimit.ExecuteNonQueryAsync(token);
    }

    private static async Task<(int Busy, int LogFrames, int CheckpointedFrames)> ExecuteWalCheckpointAsync(
        ScanContext db,
        string mode,
        long walCheckpointThresholdBytes,
        int? busyTimeoutMs,
        Action<string>? beforeWalCheckpoint,
        CancellationToken token)
    {
        beforeWalCheckpoint?.Invoke(mode);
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
            long limitBytes = string.Equals(mode, "TRUNCATE", StringComparison.OrdinalIgnoreCase)
                ? 0L
                : EffectivePassiveJournalSizeLimit(walCheckpointThresholdBytes);
            using (DbCommand setLimit = connection.CreateCommand())
            {
                setLimit.CommandText = $"PRAGMA journal_size_limit = {limitBytes};";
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

    internal sealed class DatabaseGate
    {
        internal SemaphoreSlim WriteLock { get; } = new(1, 1);
        private readonly object sync = new();
        private readonly object compatSync = new();
        private int activeReaders;
        private TaskCompletionSource? readPause;
        private TaskCompletionSource? readersDrained;
        private int compatReaders;
        private bool compatWriterActive;
        private int compatWritersWaiting;
        private TaskCompletionSource compatSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int WritesSinceWalCheck;
        internal DateTime LastWalWarningUtc;
        internal DateTime NextCheckpointAttemptAfterUtc;
        internal bool CheckpointFailed;
        internal bool PhysicalTruncateFailed;

        internal async Task<IDisposable> EnterCompatibilityReadAsync(CancellationToken token)
        {
            while (true)
            {
                Task wait;
                lock (compatSync)
                {
                    if (!compatWriterActive && compatWritersWaiting == 0)
                    {
                        compatReaders++;
                        return new CompatibilityReadLease(this);
                    }

                    wait = compatSignal.Task;
                }

                await wait.WaitAsync(token);
            }
        }

        internal async Task<IDisposable> EnterCompatibilityWriteAsync(CancellationToken token)
        {
            lock (compatSync) compatWritersWaiting++;
            try
            {
                while (true)
                {
                    Task wait;
                    lock (compatSync)
                    {
                        if (!compatWriterActive && compatReaders == 0)
                        {
                            compatWritersWaiting--;
                            compatWriterActive = true;
                            return new CompatibilityWriteLease(this);
                        }

                        wait = compatSignal.Task;
                    }

                    await wait.WaitAsync(token);
                }
            }
            catch
            {
                TaskCompletionSource? toSignal = null;
                lock (compatSync)
                {
                    compatWritersWaiting--;
                    if (!compatWriterActive && compatWritersWaiting == 0)
                    {
                        toSignal = compatSignal;
                        compatSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                }

                toSignal?.TrySetResult();
                throw;
            }
        }

        private void ReleaseCompatibilityRead()
        {
            TaskCompletionSource? toSignal = null;
            lock (compatSync)
            {
                compatReaders--;
                if (compatReaders == 0 && compatWritersWaiting > 0)
                {
                    toSignal = compatSignal;
                    compatSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            toSignal?.TrySetResult();
        }

        private void ReleaseCompatibilityWrite()
        {
            TaskCompletionSource toSignal;
            lock (compatSync)
            {
                compatWriterActive = false;
                toSignal = compatSignal;
                compatSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            toSignal.TrySetResult();
        }

        private sealed class CompatibilityReadLease(DatabaseGate gate) : IDisposable
        {
            private int disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                    gate.ReleaseCompatibilityRead();
            }
        }

        private sealed class CompatibilityWriteLease(DatabaseGate gate) : IDisposable
        {
            private int disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                    gate.ReleaseCompatibilityWrite();
            }
        }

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
}
