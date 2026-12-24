#nullable enable
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Storage.Pipeline;
using Xunit;
using Xunit.Abstractions;

namespace PnP.Scanning.Core.Tests.Pipeline;

/// <summary>
/// Reproduces and guards against SQLite WAL checkpoint starvation and permanent WAL file growth during collection (#196):
/// 1. When a reader temporarily overlaps commits (e.g. concurrent worker reads, status polling, or OneDrive/AV read handle),
///    SQLite's passive autocheckpoint cannot wrap or truncate assessment.db-wal.
/// 2. Without coordinated periodic PRAGMA wal_checkpoint(TRUNCATE) + journal_size_limit in PipelineStore, assessment.db-wal
///    remains bloated on disk for the rest of the multi-day scan even after the reader releases and commits continue.
/// </summary>
public sealed class PipelineStoreWalCheckpointTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Wal_is_checkpointed_and_truncated_into_main_database_after_reader_overlap()
    {
        using StoreCase data = new("wal-checkpoint-repro");
        (Guid assessment, Guid snapshot, Guid run, _) = await data.UnsealedAsync();
        ICollectionJournal journal = data.Store.CollectionJournal(assessment, snapshot, run);
        string dbPath = data.Store.DatabasePath(assessment);
        string walPath = dbPath + "-wal";

        long initialDbBytes = new FileInfo(dbPath).Length;
        byte[] payload = Encoding.UTF8.GetBytes(new string('A', 128 * 1024)); // 128 KB per observation

        // Phase 1: Simulate a concurrent reader holding a WAL snapshot while collection writes ~16 MB.
        // While the reader holds its snapshot, SQLite's passive autocheckpoint cannot advance past it, so
        // assessment.db stays frozen and assessment.db-wal absorbs the entire burst.
        using (SqliteConnection reader = new(
                   new SqliteConnectionStringBuilder
                   {
                       DataSource = dbPath,
                       Mode = SqliteOpenMode.ReadOnly,
                       Pooling = false,
                   }.ToString()))
        {
            await reader.OpenAsync();
            using SqliteCommand begin = reader.CreateCommand();
            begin.CommandText = "BEGIN DEFERRED; SELECT COUNT(*) FROM PhaseRuns;";
            _ = await begin.ExecuteScalarAsync();

            for (int i = 0; i < 128; i++)
            {
                string identity = $"FileEnrichment:phase1|page-{i}";
                CollectedObservation obs = new(
                    Guid.NewGuid(),
                    identity,
                    null,
                    AcquisitionStatus.Complete,
                    VersionedJson.From(new { kind = "FileEnrichment", phase = 1, index = i }),
                    payload,
                    null);
                await journal.CommitAsync(
                    new(obs, VersionedJson.From(new { stage = "ReadingSites", index = i })),
                    CancellationToken.None);
            }

            long frozenDbBytes = new FileInfo(dbPath).Length;
            long bloatedWalBytes = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
            output.WriteLine(
                $"[During overlap] InitialDB={initialDbBytes:N0} B | FrozenDB={frozenDbBytes:N0} B | BloatedWAL={bloatedWalBytes:N0} B");
            Assert.True(bloatedWalBytes > 12 * 1024 * 1024, "Expected WAL to grow during overlapping reader snapshot.");
        }

        // Phase 2: Overlapping reader has released. Keep another open SQLite handle (no open transaction) AND continuous
        // concurrent PipelineStore readers (TryReadByIdentityAsync + GetRunsAsync) running while 4 writers commit,
        // proving PipelineStore's coordinated TRUNCATE checkpoint embeds WAL pages and truncates assessment.db-wal
        // while the scan is still actively running.
        using CancellationTokenSource stopReaders = new();
        Task[] bgReaders = Enumerable.Range(0, 4)
            .Select(r => Task.Run(async () =>
            {
                int probe = 0;
                while (!stopReaders.IsCancellationRequested)
                {
                    try
                    {
                        if ((probe++ & 3) == 0)
                            _ = await data.Store.GetRunsAsync(assessment, stopReaders.Token);
                        else
                            _ = await journal.TryReadByIdentityAsync($"FileEnrichment:probe-{r}|{probe}", stopReaders.Token);
                    }
                    catch (OperationCanceledException) when (stopReaders.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }))
            .ToArray();

        using (SqliteConnection openConnection = new(
                   new SqliteConnectionStringBuilder
                   {
                       DataSource = dbPath,
                       Pooling = false,
                   }.ToString()))
        {
            await openConnection.OpenAsync();
            using SqliteCommand ping = openConnection.CreateCommand();
            ping.CommandText = "SELECT COUNT(*) FROM Scans;";
            _ = await ping.ExecuteScalarAsync();

            try
            {
                int nextIndex = -1;
                Task[] writers = Enumerable.Range(0, 4)
                    .Select(worker => Task.Run(async () =>
                    {
                        while (true)
                        {
                            int i = Interlocked.Increment(ref nextIndex);
                            if (i >= 40) break;
                            string identity = $"FileEnrichment:phase2|w{worker}|page-{i}";
                            _ = await journal.TryReadByIdentityAsync(identity, CancellationToken.None);
                            CollectedObservation obs = new(
                                Guid.NewGuid(),
                                identity,
                                null,
                                AcquisitionStatus.Complete,
                                VersionedJson.From(new { kind = "FileEnrichment", phase = 2, index = i }),
                                payload,
                                null);
                            await journal.CommitAsync(
                                new(obs, VersionedJson.From(new { stage = "ReadingSites", phase = 2, index = i })),
                                CancellationToken.None);
                        }
                    }))
                    .ToArray();
                await Task.WhenAll(writers);
            }
            finally
            {
                stopReaders.Cancel();
                await Task.WhenAll(bgReaders);
            }

            long finalDbBytes = new FileInfo(dbPath).Length;
            long finalWalBytes = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
            output.WriteLine(
                $"[After recovery while DB still open] FinalDB={finalDbBytes:N0} B | FinalWAL={finalWalBytes:N0} B");

            Assert.True(
                finalDbBytes > initialDbBytes + 14 * 1024 * 1024,
                $"Expected assessment.db to absorb checkpointed WAL pages (initial={initialDbBytes:N0}, final={finalDbBytes:N0}, wal={finalWalBytes:N0}).");
            Assert.True(
                finalWalBytes < 8 * 1024 * 1024,
                $"Expected assessment.db-wal to be truncated back below 8 MB while scan is still running (finalWal={finalWalBytes:N0}, finalDb={finalDbBytes:N0}).");
        }
    }

    [Fact]
    public async Task ScanContext_disposal_releases_sqlite_file_handle_without_pool_leak()
    {
        Guid scanId = Guid.NewGuid();
        string folder = PnP.Scanning.Core.Storage.StorageManager.GetScanDataFolder(scanId);
        try
        {
            using (PnP.Scanning.Core.Storage.ScanContext db = new(scanId))
            {
                await db.Database.EnsureCreatedAsync();
            }

            // If ScanContext left Pooling=true, deleting the SQLite file immediately on Windows throws IOException.
            Directory.Delete(folder, recursive: true);
            Assert.False(Directory.Exists(folder));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// Issue 3: While a persistent external reader keeps PASSIVE checkpoints incomplete (checkpointed &lt; logFrames),
    /// PipelineStore enforces the busy cooldown strictly instead of running a blocking TRUNCATE on every write interval.
    /// </summary>
    [Fact]
    public async Task Sustained_external_reader_contention_respects_truncate_cooldown_across_intervals()
    {
        string root = Path.Combine(StoreCase.TestRoot, "wal-cooldown", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            PipelineStore store = new(
                root,
                walCheckpointThresholdBytes: 256 * 1024,
                walCheckpointIntervalWrites: 4,
                walBusyBackoff: TimeSpan.FromMinutes(5));
            Guid assessment = Guid.NewGuid();
            Guid snapshot = Guid.NewGuid();
            Guid run = Guid.NewGuid();
            await store.CreateCollectionAsync(
                new PnP.Scanning.Core.Storage.Scan
                {
                    ScanId = assessment,
                    CLIMode = "Pipeline:" + FixedSource.ModuleKey,
                    Status = PnP.Scanning.Core.Storage.ScanStatus.Queued,
                    StartDate = DateTime.UtcNow,
                },
                new SourceSnapshotRow
                {
                    SnapshotId = snapshot,
                    AssessmentId = assessment,
                    ModuleKey = FixedSource.ModuleKey,
                    InputVersion = FixedSource.InputVersion,
                    ScopeJson = VersionedJson.From(new { scope = "cooldown" }).Json,
                    CreatedAtUtc = DateTime.UtcNow,
                },
                new PhaseRunRow
                {
                    RunId = run,
                    AssessmentId = assessment,
                    SnapshotId = snapshot,
                    ModuleKey = FixedSource.ModuleKey,
                    InputVersion = FixedSource.InputVersion,
                    Kind = PhaseKind.Collection,
                    CurrentPhase = PhaseKind.Collection,
                    Status = PnP.Scanning.Core.Storage.ScanStatus.Queued,
                    ParametersJson = new PnP.Scanning.Core.Pipeline.Orchestration.PipelineRunSettings(
                        1,
                        VersionedJson.Empty.Json,
                        VersionedJson.Empty.Json).Serialize(),
                    CreatedAtUtc = DateTime.UtcNow,
                },
                null,
                CancellationToken.None);
            await store.SetRunningAsync(assessment, run, run, CancellationToken.None);
            ICollectionJournal journal = store.CollectionJournal(assessment, snapshot, run);
            string dbPath = store.DatabasePath(assessment);
            byte[] payload = Encoding.UTF8.GetBytes(new string('B', 96 * 1024));

            using (SqliteConnection pinnedReader = new(
                       new SqliteConnectionStringBuilder
                       {
                           DataSource = dbPath,
                           Mode = SqliteOpenMode.ReadOnly,
                           Pooling = false,
                       }.ToString()))
            {
                await pinnedReader.OpenAsync();
                using SqliteCommand begin = pinnedReader.CreateCommand();
                begin.CommandText = "BEGIN DEFERRED; SELECT COUNT(*) FROM PhaseRuns;";
                _ = await begin.ExecuteScalarAsync();

                // 40 writes = 10 check intervals above threshold while reader stays pinned.
                for (int i = 0; i < 40; i++)
                {
                    CollectedObservation obs = new(
                        Guid.NewGuid(),
                        $"FileEnrichment:pin|item-{i}",
                        null,
                        AcquisitionStatus.Complete,
                        VersionedJson.From(new { kind = "FileEnrichment", i }),
                        payload,
                        null);
                    await journal.CommitAsync(
                        new(obs, VersionedJson.From(new { stage = "ReadingSites", i })),
                        CancellationToken.None);
                }

                // Cooldown must suppress repeated blocking TRUNCATE calls after the initial busy/incomplete attempt.
                Assert.Equal(1, store.TruncateCheckpointAttemptsForTesting);
            }

            // Once the external reader releases, PASSIVE + journal_size_limit (or TRUNCATE if still above threshold)
            // reclaims the WAL immediately without repeated blocking attempts.
            for (int i = 40; i < 48; i++)
            {
                CollectedObservation obs = new(
                    Guid.NewGuid(),
                    $"FileEnrichment:after|item-{i}",
                    null,
                    AcquisitionStatus.Complete,
                    VersionedJson.From(new { kind = "FileEnrichment", i }),
                    payload,
                    null);
                await journal.CommitAsync(
                    new(obs, VersionedJson.From(new { stage = "ReadingSites", i })),
                    CancellationToken.None);
            }

            string walPath = dbPath + "-wal";
            long finalDb = new FileInfo(dbPath).Length;
            long finalWal = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
            output.WriteLine(
                $"[Cooldown recovery] TruncateAttempts={store.TruncateCheckpointAttemptsForTesting} | FinalDB={finalDb:N0} B | FinalWAL={finalWal:N0} B");
            Assert.InRange(store.TruncateCheckpointAttemptsForTesting, 1, 2);
            Assert.True(finalDb > 3 * 1024 * 1024, $"Expected assessment.db to absorb WAL frames after reader released (finalDb={finalDb:N0}).");
            Assert.True(finalWal < 1024 * 1024, $"Expected WAL reclaimed below 1 MB after pinned reader released (finalWal={finalWal:N0}).");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Issue 4: Keyset-paginated ReadByPrefixAsync yields all matching observations across multiple batches without
    /// holding a SQLite read transaction or reader lease open while the consumer processes yielded records.
    /// </summary>
    [Fact]
    public async Task Keyset_paginated_ReadByPrefixAsync_yields_all_records_without_pinning_wal_checkpoint()
    {
        using StoreCase data = new("wal-prefix-pagination");
        (Guid assessment, Guid snapshot, Guid run, _) = await data.UnsealedAsync();
        ICollectionJournal journal = data.Store.CollectionJournal(assessment, snapshot, run);
        byte[] payload = Encoding.UTF8.GetBytes("{\"ok\":true}");

        const int total = 150; // > 2 batches (batchSize = 64)
        for (int i = 0; i < total; i++)
        {
            string identity = $"FileEnrichment:webA|item-{i:D4}";
            CollectedObservation obs = new(
                Guid.NewGuid(),
                identity,
                null,
                AcquisitionStatus.Complete,
                VersionedJson.From(new { kind = "FileEnrichment", i }),
                payload,
                null);
            await journal.CommitAsync(new(obs, VersionedJson.From(new { i })), CancellationToken.None);
        }

        List<string> seen = [];
        await foreach (CollectedObservation item in journal.ReadByPrefixAsync("FileEnrichment:webA|", CancellationToken.None))
        {
            seen.Add(item.SourceIdentity);
            // Interleave a write while consuming the prefix stream — would deadlock if consumer held the read lease.
            if (seen.Count == 10)
            {
                CollectedObservation extra = new(
                    Guid.NewGuid(),
                    "OtherKind:interleaved",
                    null,
                    AcquisitionStatus.Complete,
                    VersionedJson.From(new { kind = "OtherKind" }),
                    payload,
                    null);
                await journal.CommitAsync(new(extra, VersionedJson.From(new { interleaved = true })), CancellationToken.None);
            }
        }

        Assert.Equal(total, seen.Count);
        Assert.Equal("FileEnrichment:webA|item-0000", seen[0]);
        Assert.Equal("FileEnrichment:webA|item-0149", seen[^1]);
    }

    /// <summary>
    /// Issue 2: Post-commit WAL maintenance runs strictly best-effort with CancellationToken.None and guards missing
    /// WAL files so cancellation or a transient WAL-removal race after CommitAsync never reports a committed write as failed.
    /// </summary>
    [Fact]
    public async Task Post_commit_checkpoint_ignores_missing_wal_and_does_not_fail_committed_write()
    {
        using StoreCase data = new("wal-postcommit-safe");
        (Guid assessment, Guid snapshot, Guid run, ISnapshotWriter writer) = await data.UnsealedAsync();
        string walPath = data.Store.DatabasePath(assessment) + "-wal";

        // Force a checkpoint via SealAsync even when no WAL file is present on disk.
        if (File.Exists(walPath)) File.Delete(walPath);
        SnapshotInfo sealedInfo = await writer.SealAsync(CancellationToken.None);
        Assert.True(sealedInfo.MemberCount > 0);
    }

    /// <summary>
    /// Round 2 Issue 3 + Round 4 Issue 3: Byte-bounded prefix streaming selects exact batch boundaries from metadata
    /// lengths before materializing BLOBs so over-budget observations are never fetched twice, while still allowing a
    /// single >4 MiB observation to make progress and packing small observations into shared batches.
    /// </summary>
    [Fact]
    public async Task ReadByPrefixAsync_streams_multi_mib_observations_in_byte_bounded_batches()
    {
        using StoreCase data = new("wal-prefix-large-blobs");
        (Guid assessment, Guid snapshot, Guid run, ISnapshotWriter writer) = await data.UnsealedAsync(records: []);
        ICollectionJournal journal = data.Store.CollectionJournal(assessment, snapshot, run);
        int?[] blobSizes =
        [
            3 * 1024 * 1024, // 0: 3 MiB -> batch 1 (size 1)
            3 * 1024 * 1024, // 1: 3 MiB -> batch 2 (size 1)
            3 * 1024 * 1024, // 2: 3 MiB -> batch 3 (size 1)
            3 * 1024 * 1024, // 3: 3 MiB -> batch 4 (size 1)
            5 * 1024 * 1024, // 4: 5 MiB (> 4 MiB single oversized exception) -> batch 5 (size 1)
            1024,            // 5: 1 KiB -> batch 6 (size 3)
            null,            // 6: null RawBytes (Missing) -> batch 6 (size 3), tests SQLite length(NULL) -> null
            1024,            // 7: 1 KiB -> batch 6 (size 3)
        ];

        for (int i = 0; i < blobSizes.Length; i++)
        {
            byte[]? payload = null;
            if (blobSizes[i] is int size)
            {
                payload = new byte[size];
                Array.Fill(payload, (byte)'X');
                payload[0] = (byte)('0' + i);
            }

            CollectedObservation obs = new(
                Guid.NewGuid(),
                $"AuditPage:0|{i:D4}",
                null,
                payload == null ? AcquisitionStatus.NotReturned : AcquisitionStatus.Complete,
                VersionedJson.From(new { kind = "AuditPage", index = i }),
                payload,
                null);
            await journal.CommitAsync(new(obs, VersionedJson.From(new { i })), CancellationToken.None);
        }

        int[] expectedBatches = [1, 1, 1, 1, 1, 3];

        // Verify collection-side strict 4 MiB batch cap AND exact 1:1 BLOB fetch count (zero double-fetches).
        System.Collections.Concurrent.ConcurrentQueue<int> journalBatches = new();
        data.Store.PrefixBatchSizesForTesting = journalBatches;
        data.Store.ResetPrefixBlobRowsFetchedForTesting();
        List<(string Id, int? Length, byte? First)> journalRead = [];
        await foreach (CollectedObservation item in journal.ReadByPrefixAsync("AuditPage:0|", CancellationToken.None))
            journalRead.Add((item.SourceIdentity, item.RawBytes?.Length, item.RawBytes?[0]));
        Assert.Equal(blobSizes.Length, journalRead.Count);
        Assert.Equal(expectedBatches, journalBatches.ToArray());
        Assert.Equal(blobSizes.Length, data.Store.PrefixBlobRowsFetchedForTesting);
        for (int i = 0; i < blobSizes.Length; i++)
        {
            Assert.Equal($"AuditPage:0|{i:D4}", journalRead[i].Id);
            Assert.Equal(blobSizes[i], journalRead[i].Length);
            Assert.Equal(blobSizes[i] == null ? (byte?)null : (byte)('0' + i), journalRead[i].First);
        }

        // Seal snapshot and verify snapshot-side strict 4 MiB batch cap AND exact 1:1 BLOB fetch count.
        await writer.SealAsync(CancellationToken.None);
        System.Collections.Concurrent.ConcurrentQueue<int> snapshotBatches = new();
        data.Store.PrefixBatchSizesForTesting = snapshotBatches;
        data.Store.ResetPrefixBlobRowsFetchedForTesting();
        ISnapshotReader reader = data.Store.SnapshotReader(assessment, snapshot);
        try
        {
            List<(string Id, int? Length, byte? First)> snapshotRead = [];
            await foreach (SourceRecord item in reader.ReadByPrefixAsync("AuditPage:0|", CancellationToken.None))
            {
                byte[]? bytes = item.Artifact.GetBytes();
                snapshotRead.Add((item.SourceIdentity, bytes?.Length, bytes?[0]));
            }

            Assert.Equal(blobSizes.Length, snapshotRead.Count);
            Assert.Equal(expectedBatches, snapshotBatches.ToArray());
            Assert.Equal(blobSizes.Length, data.Store.PrefixBlobRowsFetchedForTesting);
            for (int i = 0; i < blobSizes.Length; i++)
            {
                Assert.Equal($"AuditPage:0|{i:D4}", snapshotRead[i].Id);
                Assert.Equal(blobSizes[i], snapshotRead[i].Length);
                Assert.Equal(blobSizes[i] == null ? (byte?)null : (byte)('0' + i), snapshotRead[i].First);
            }
        }
        finally
        {
            data.Store.PrefixBatchSizesForTesting = null;
            (reader as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Round 4 Issue 1: Continuation prefix queries drop the redundant identityPrefix lower bound so SQLite seeks
    /// directly via SeekGT on afterIdentity instead of scanning every preceding prefix entry quadratically.
    /// </summary>
    [Fact]
    public async Task Prefix_continuation_query_uses_SeekGT_index_seek_without_redundant_prefix_scan()
    {
        using StoreCase data = new("wal-prefix-seekgt");
        (Guid assessment, Guid snapshot, Guid _, ISnapshotWriter writer) = await data.UnsealedAsync();
        await writer.SealAsync(CancellationToken.None);

        using PnP.Scanning.Core.Storage.ScanContext db = data.Store.CreateContext(assessment, readOnly: true);
        string prefix = "AuditPage:0|";
        string upper = PipelineStore.NextPrefix(prefix);

        await db.Database.OpenConnectionAsync();
        using System.Data.Common.DbCommand template = PipelineStore.BuildPrefixLengthCommand(
            db.Database.GetDbConnection(),
            snapshot,
            prefix,
            upper,
            afterIdentity: "AuditPage:0|0010",
            maxBatchRows: 32);
        output.WriteLine($"[SQL] {template.CommandText}");
        // Verify SQLite >= 3.43 uses header-only octet_length(...) and SQLite < 3.43 fallback uses length("RawBytes")
        // + length(CAST(... AS BLOB)) (never length(TEXT) code-point walk, never Length, and never IS NOT NULL).
        Assert.True(PipelineStore.IsOctetLengthSupportedVersion("3.43.0"));
        Assert.True(PipelineStore.IsOctetLengthSupportedVersion("3.50.4"));
        Assert.False(PipelineStore.IsOctetLengthSupportedVersion("3.42.0"));

        using System.Data.Common.DbCommand modernTemplate = PipelineStore.BuildPrefixLengthCommand(
            db.Database.GetDbConnection(), snapshot, prefix, upper, afterIdentity: "AuditPage:0|0010", maxBatchRows: 32, useOctetLength: true);
        Assert.Contains("octet_length(\"RawBytes\")", modernTemplate.CommandText, StringComparison.Ordinal);
        Assert.Contains("octet_length(\"AcquisitionError\")", modernTemplate.CommandText, StringComparison.Ordinal);

        using System.Data.Common.DbCommand fallbackTemplate = PipelineStore.BuildPrefixLengthCommand(
            db.Database.GetDbConnection(), snapshot, prefix, upper, afterIdentity: "AuditPage:0|0010", maxBatchRows: 32, useOctetLength: false);
        Assert.Contains("length(\"RawBytes\")", fallbackTemplate.CommandText, StringComparison.Ordinal);
        Assert.Contains("length(CAST(\"AcquisitionError\" AS BLOB))", fallbackTemplate.CommandText, StringComparison.Ordinal);
        Assert.DoesNotContain("octet_length", fallbackTemplate.CommandText, StringComparison.OrdinalIgnoreCase);

        bool runtimeSupportsOctet = PipelineStore.SupportsOctetLength(db.Database.GetDbConnection());
        if (runtimeSupportsOctet)
            Assert.Contains("octet_length(\"RawBytes\")", template.CommandText, StringComparison.Ordinal);
        else
            Assert.Contains("length(CAST(\"AcquisitionError\" AS BLOB))", template.CommandText, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Length\"", template.CommandText, StringComparison.Ordinal);
        Assert.DoesNotContain("IS NOT NULL", template.CommandText, StringComparison.OrdinalIgnoreCase);

        List<string> queryPlan = [];
        using (System.Data.Common.DbCommand planCmd = db.Database.GetDbConnection().CreateCommand())
        {
            planCmd.CommandText = "EXPLAIN QUERY PLAN " + template.CommandText;
            foreach (System.Data.Common.DbParameter p in template.Parameters)
            {
                System.Data.Common.DbParameter clone = planCmd.CreateParameter();
                clone.ParameterName = p.ParameterName;
                clone.Value = p.Value;
                planCmd.Parameters.Add(clone);
            }

            using System.Data.Common.DbDataReader reader = await planCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) queryPlan.Add(reader.GetString(3));
        }

        string joinedPlan = string.Join(" | ", queryPlan);
        output.WriteLine($"[EXPLAIN QUERY PLAN] {joinedPlan}");
        Assert.Contains("IX_SourceObservations_SnapshotId_SourceIdentity", joinedPlan, StringComparison.Ordinal);
        Assert.Contains("SourceIdentity>?", joinedPlan, StringComparison.Ordinal);
        Assert.DoesNotContain("SourceIdentity>=?", joinedPlan, StringComparison.Ordinal);
        Assert.DoesNotContain("TEMP B-TREE", joinedPlan, StringComparison.OrdinalIgnoreCase);

        List<string> opcodes = [];
        using (System.Data.Common.DbCommand explainCmd = db.Database.GetDbConnection().CreateCommand())
        {
            explainCmd.CommandText = "EXPLAIN " + template.CommandText;
            foreach (System.Data.Common.DbParameter p in template.Parameters)
            {
                System.Data.Common.DbParameter clone = explainCmd.CreateParameter();
                clone.ParameterName = p.ParameterName;
                clone.Value = p.Value;
                explainCmd.Parameters.Add(clone);
            }

            using System.Data.Common.DbDataReader reader = await explainCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) opcodes.Add(reader.GetString(1));
        }

        Assert.Contains("SeekGT", opcodes);
        Assert.DoesNotContain("SeekGE", opcodes);

        // Verify the SQLite < 3.43 fallback executes cleanly against SQLite and honors maxBatchBytes early stop.
        (int fallbackSelected, bool fallbackHasMore) = await PipelineStore.SelectPrefixBatchFromDatabaseAsync(
            db, snapshot, prefix, upper, afterIdentity: null, maxBatchRows: 32, maxBatchBytes: 1024, CancellationToken.None, useOctetLength: false);
        Assert.Equal(0, fallbackSelected);
        Assert.False(fallbackHasMore);
    }

    /// <summary>
    /// Round 6 Issue 2: When Windows prevents physical WAL file truncation (e.g. a memory-mapped view causing SQLite
    /// os_win.c to ignore ERROR_USER_MAPPED_FILE and return busy=0 while -wal stays >= 2 * threshold), PipelineStore
    /// applies the physical-truncation cooldown instead of pausing readers and calling TRUNCATE on every commit.
    /// </summary>
    [Fact]
    public async Task Mapped_wal_preventing_physical_truncation_respects_cooldown_and_recovers_after_unmap()
    {
        if (!OperatingSystem.IsWindows()) return;

        string root = Path.Combine(StoreCase.TestRoot, "wal-mapped-truncate-cooldown", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            DateTime fakeNow = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            PipelineStore store = new(
                root,
                walCheckpointThresholdBytes: 256 * 1024,
                walCheckpointIntervalWrites: 4,
                walBusyBackoff: TimeSpan.FromSeconds(30))
            {
                UtcNowForTesting = () => fakeNow,
            };
            Guid assessment = Guid.NewGuid();
            Guid snapshot = Guid.NewGuid();
            Guid run = Guid.NewGuid();
            await store.CreateCollectionAsync(
                new PnP.Scanning.Core.Storage.Scan
                {
                    ScanId = assessment,
                    CLIMode = "Pipeline:" + FixedSource.ModuleKey,
                    Status = PnP.Scanning.Core.Storage.ScanStatus.Queued,
                    StartDate = DateTime.UtcNow,
                },
                new SourceSnapshotRow
                {
                    SnapshotId = snapshot,
                    AssessmentId = assessment,
                    ModuleKey = FixedSource.ModuleKey,
                    InputVersion = FixedSource.InputVersion,
                    ScopeJson = VersionedJson.From(new { scope = "mapped-wal" }).Json,
                    CreatedAtUtc = DateTime.UtcNow,
                },
                new PhaseRunRow
                {
                    RunId = run,
                    AssessmentId = assessment,
                    SnapshotId = snapshot,
                    ModuleKey = FixedSource.ModuleKey,
                    InputVersion = FixedSource.InputVersion,
                    Kind = PhaseKind.Collection,
                    CurrentPhase = PhaseKind.Collection,
                    Status = PnP.Scanning.Core.Storage.ScanStatus.Queued,
                    ParametersJson = new PnP.Scanning.Core.Pipeline.Orchestration.PipelineRunSettings(
                        1,
                        VersionedJson.Empty.Json,
                        VersionedJson.Empty.Json).Serialize(),
                    CreatedAtUtc = DateTime.UtcNow,
                },
                null,
                CancellationToken.None);
            await store.SetRunningAsync(assessment, run, run, CancellationToken.None);
            ICollectionJournal journal = store.CollectionJournal(assessment, snapshot, run);
            string dbPath = store.DatabasePath(assessment);
            string walPath = dbPath + "-wal";
            byte[] payload = Encoding.UTF8.GetBytes(new string('M', 128 * 1024));

            // Keep a non-transacting SQLite connection open so closing commit connections does not unlink -wal,
            // while PASSIVE and TRUNCATE still report busy=0 (no active read transaction).
            using SqliteConnection keepWalAlive = new(
                new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                }.ToString());
            await keepWalAlive.OpenAsync();
            using (SqliteCommand probe = keepWalAlive.CreateCommand())
            {
                probe.CommandText = "SELECT COUNT(*) FROM PhaseRuns;";
                _ = await probe.ExecuteScalarAsync();
            }

            // Grow WAL above 2 * threshold (512 KiB) while holding a brief pinned reader so we have a real >512 KiB
            // WAL file on disk to memory-map before releasing the reader.
            using (SqliteConnection growPin = new(
                       new SqliteConnectionStringBuilder
                       {
                           DataSource = dbPath,
                           Mode = SqliteOpenMode.ReadOnly,
                           Pooling = false,
                       }.ToString()))
            {
                await growPin.OpenAsync();
                using SqliteCommand begin = growPin.CreateCommand();
                begin.CommandText = "BEGIN DEFERRED; SELECT COUNT(*) FROM PhaseRuns;";
                _ = await begin.ExecuteScalarAsync();

                for (int i = 0; i < 6; i++)
                {
                    CollectedObservation obs = new(
                        Guid.NewGuid(),
                        $"FileEnrichment:grow|item-{i}",
                        null,
                        AcquisitionStatus.Complete,
                        VersionedJson.From(new { kind = "FileEnrichment", i }),
                        payload,
                        null);
                    await journal.CommitAsync(new(obs, VersionedJson.From(new { i })), CancellationToken.None);
                }
            }

            long mappedWalSize = new FileInfo(walPath).Length;
            Assert.True(mappedWalSize >= 512 * 1024, $"Expected WAL >= 512 KiB before mapping (was {mappedWalSize:N0} B).");

            // Advance deterministic clock past reader-contention backoff, then memory-map -wal so Windows returns
            // ERROR_USER_MAPPED_FILE on SetEndOfFile while SQLite reports busy=0 on PASSIVE and TRUNCATE.
            fakeNow = fakeNow.AddSeconds(31);
            int attemptsBeforeMap = store.TruncateCheckpointAttemptsForTesting;

            using (FileStream walStream = new(
                       walPath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.ReadWrite))
            using (System.IO.MemoryMappedFiles.MemoryMappedFile mmf =
                   System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(
                       walStream,
                       mapName: null,
                       capacity: 0,
                       System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read,
                       HandleInheritability.None,
                       leaveOpen: true))
            using (System.IO.MemoryMappedFiles.MemoryMappedViewAccessor view =
                   mmf.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read))
            {
                // Commit 8 observations (2 intervals) well within the 30s physical-truncation cooldown while WAL >= 2*threshold.
                for (int i = 0; i < 8; i++)
                {
                    CollectedObservation obs = new(
                        Guid.NewGuid(),
                        $"FileEnrichment:mapped|item-{i}",
                        null,
                        AcquisitionStatus.Complete,
                        VersionedJson.From(new { kind = "FileEnrichment", i }),
                        payload,
                        null);
                    await journal.CommitAsync(new(obs, VersionedJson.From(new { i })), CancellationToken.None);
                }

                int mappedAttempts = store.TruncateCheckpointAttemptsForTesting - attemptsBeforeMap;
                long walWhileMapped = new FileInfo(walPath).Length;
                output.WriteLine($"[Mapped WAL] AttemptsDuringCooldown={mappedAttempts} | WalWhileMapped={walWhileMapped:N0} B");
                // Must trigger at most 1 TRUNCATE during the cooldown window (NOT repeated per-interval retries!).
                Assert.Equal(1, mappedAttempts);
                Assert.True(walWhileMapped >= 512 * 1024);
            }

            // Once unmapped and cooldown elapses, the next interval reclaims the WAL cleanly.
            fakeNow = fakeNow.AddSeconds(31);
            for (int i = 0; i < 4; i++)
            {
                CollectedObservation obs = new(
                    Guid.NewGuid(),
                    $"FileEnrichment:unmapped|item-{i}",
                    null,
                    AcquisitionStatus.Complete,
                    VersionedJson.From(new { kind = "FileEnrichment", i }),
                    payload,
                    null);
                await journal.CommitAsync(new(obs, VersionedJson.From(new { i })), CancellationToken.None);
            }

            long finalWal = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
            output.WriteLine($"[After unmap] FinalWAL={finalWal:N0} B | TotalTruncateAttempts={store.TruncateCheckpointAttemptsForTesting}");
            Assert.True(finalWal < 512 * 1024, $"Expected WAL to shrink after unmap (finalWal={finalWal:N0} B).");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Round 7 Issue 1: When a PASSIVE checkpoint throws (e.g. transient I/O or lock error), PipelineStore suppresses
    /// further PASSIVE probes across subsequent write intervals until the backoff expires, then recovers cleanly.
    /// </summary>
    [Fact]
    public async Task Failing_passive_checkpoint_respects_cooldown_across_intervals_and_recovers()
    {
        string root = Path.Combine(StoreCase.TestRoot, "wal-passive-fail-cooldown", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            DateTime fakeNow = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            PipelineStore store = new(
                root,
                walCheckpointThresholdBytes: 256 * 1024,
                walCheckpointIntervalWrites: 4,
                walBusyBackoff: TimeSpan.FromSeconds(30))
            {
                UtcNowForTesting = () => fakeNow,
            };
            Guid assessment = Guid.NewGuid();
            Guid snapshot = Guid.NewGuid();
            Guid run = Guid.NewGuid();
            await store.CreateCollectionAsync(
                new PnP.Scanning.Core.Storage.Scan
                {
                    ScanId = assessment,
                    CLIMode = "Pipeline:" + FixedSource.ModuleKey,
                    Status = PnP.Scanning.Core.Storage.ScanStatus.Queued,
                    StartDate = DateTime.UtcNow,
                },
                new SourceSnapshotRow
                {
                    SnapshotId = snapshot,
                    AssessmentId = assessment,
                    ModuleKey = FixedSource.ModuleKey,
                    InputVersion = FixedSource.InputVersion,
                    ScopeJson = VersionedJson.From(new { scope = "passive-fail" }).Json,
                    CreatedAtUtc = DateTime.UtcNow,
                },
                new PhaseRunRow
                {
                    RunId = run,
                    AssessmentId = assessment,
                    SnapshotId = snapshot,
                    ModuleKey = FixedSource.ModuleKey,
                    InputVersion = FixedSource.InputVersion,
                    Kind = PhaseKind.Collection,
                    CurrentPhase = PhaseKind.Collection,
                    Status = PnP.Scanning.Core.Storage.ScanStatus.Queued,
                    ParametersJson = new PnP.Scanning.Core.Pipeline.Orchestration.PipelineRunSettings(
                        1,
                        VersionedJson.Empty.Json,
                        VersionedJson.Empty.Json).Serialize(),
                    CreatedAtUtc = DateTime.UtcNow,
                },
                null,
                CancellationToken.None);
            await store.SetRunningAsync(assessment, run, run, CancellationToken.None);
            ICollectionJournal journal = store.CollectionJournal(assessment, snapshot, run);
            string dbPath = store.DatabasePath(assessment);
            byte[] payload = Encoding.UTF8.GetBytes(new string('F', 128 * 1024));

            // Keep a non-transacting connection open so WAL persists across commits while PASSIVE throws.
            using SqliteConnection keepWalAlive = new(
                new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                }.ToString());
            await keepWalAlive.OpenAsync();
            using (SqliteCommand probe = keepWalAlive.CreateCommand())
            {
                probe.CommandText = "SELECT COUNT(*) FROM PhaseRuns;";
                _ = await probe.ExecuteScalarAsync();
            }

            store.BeforeWalCheckpointForTesting = mode =>
            {
                if (mode == "PASSIVE") throw new IOException("Simulated transient checkpoint failure.");
            };

            // Commit 8 observations (2 intervals, pushing WAL past 2 * threshold) well within the 4s cooldown.
            for (int i = 0; i < 8; i++)
            {
                CollectedObservation obs = new(
                    Guid.NewGuid(),
                    $"FileEnrichment:fail|item-{i}",
                    null,
                    AcquisitionStatus.Complete,
                    VersionedJson.From(new { kind = "FileEnrichment", i }),
                    payload,
                    null);
                await journal.CommitAsync(new(obs, VersionedJson.From(new { i })), CancellationToken.None);
            }

            output.WriteLine($"[PASSIVE failure] PassiveAttempts={store.PassiveCheckpointAttemptsForTesting} | TruncateAttempts={store.TruncateCheckpointAttemptsForTesting}");
            // Only the initial failing PASSIVE attempt should fire during the cooldown (NOT every 4 writes).
            Assert.Equal(1, store.PassiveCheckpointAttemptsForTesting);
            Assert.Equal(0, store.TruncateCheckpointAttemptsForTesting);

            // Clear the injected failure and advance deterministic clock past cooldown; the next interval must recover.
            store.BeforeWalCheckpointForTesting = null;
            fakeNow = fakeNow.AddSeconds(31);
            for (int i = 0; i < 4; i++)
            {
                CollectedObservation obs = new(
                    Guid.NewGuid(),
                    $"FileEnrichment:recover|item-{i}",
                    null,
                    AcquisitionStatus.Complete,
                    VersionedJson.From(new { kind = "FileEnrichment", i }),
                    payload,
                    null);
                await journal.CommitAsync(new(obs, VersionedJson.From(new { i })), CancellationToken.None);
            }

            long finalWal = File.Exists(dbPath + "-wal") ? new FileInfo(dbPath + "-wal").Length : 0;
            output.WriteLine($"[After PASSIVE recovery] PassiveAttempts={store.PassiveCheckpointAttemptsForTesting} | FinalWAL={finalWal:N0} B");
            Assert.True(store.PassiveCheckpointAttemptsForTesting >= 2);
            Assert.True(finalWal < 512 * 1024, $"Expected WAL reclaimed after PASSIVE recovery (finalWal={finalWal:N0} B).");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Round 8 Issue 1: When PASSIVE succeeds but TRUNCATE throws (e.g. SQLITE_IOERR_TRUNCATE), PipelineStore keeps
    /// periodic PASSIVE probes running across write intervals while suppressing repeated TRUNCATE retries during cooldown.
    /// </summary>
    [Fact]
    public async Task Failing_truncate_checkpoint_keeps_periodic_passive_probes_while_suppressing_truncate_retries()
    {
        string root = Path.Combine(StoreCase.TestRoot, "wal-truncate-fail-cooldown", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            PipelineStore store = new(
                root,
                walCheckpointThresholdBytes: 256 * 1024,
                walCheckpointIntervalWrites: 4,
                walBusyBackoff: TimeSpan.FromSeconds(5));
            Guid assessment = Guid.NewGuid();
            Guid snapshot = Guid.NewGuid();
            Guid run = Guid.NewGuid();
            await store.CreateCollectionAsync(
                new PnP.Scanning.Core.Storage.Scan
                {
                    ScanId = assessment,
                    CLIMode = "Pipeline:" + FixedSource.ModuleKey,
                    Status = PnP.Scanning.Core.Storage.ScanStatus.Queued,
                    StartDate = DateTime.UtcNow,
                },
                new SourceSnapshotRow
                {
                    SnapshotId = snapshot,
                    AssessmentId = assessment,
                    ModuleKey = FixedSource.ModuleKey,
                    InputVersion = FixedSource.InputVersion,
                    ScopeJson = VersionedJson.From(new { scope = "truncate-fail" }).Json,
                    CreatedAtUtc = DateTime.UtcNow,
                },
                new PhaseRunRow
                {
                    RunId = run,
                    AssessmentId = assessment,
                    SnapshotId = snapshot,
                    ModuleKey = FixedSource.ModuleKey,
                    InputVersion = FixedSource.InputVersion,
                    Kind = PhaseKind.Collection,
                    CurrentPhase = PhaseKind.Collection,
                    Status = PnP.Scanning.Core.Storage.ScanStatus.Queued,
                    ParametersJson = new PnP.Scanning.Core.Pipeline.Orchestration.PipelineRunSettings(
                        1,
                        VersionedJson.Empty.Json,
                        VersionedJson.Empty.Json).Serialize(),
                    CreatedAtUtc = DateTime.UtcNow,
                },
                null,
                CancellationToken.None);
            await store.SetRunningAsync(assessment, run, run, CancellationToken.None);
            ICollectionJournal journal = store.CollectionJournal(assessment, snapshot, run);
            string dbPath = store.DatabasePath(assessment);
            byte[] payload = Encoding.UTF8.GetBytes(new string('T', 128 * 1024));

            // Keep a non-transacting connection open so WAL persists while PASSIVE flushes and TRUNCATE throws.
            using SqliteConnection keepWalAlive = new(
                new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                }.ToString());
            await keepWalAlive.OpenAsync();
            using (SqliteCommand probe = keepWalAlive.CreateCommand())
            {
                probe.CommandText = "SELECT COUNT(*) FROM PhaseRuns;";
                _ = await probe.ExecuteScalarAsync();
            }

            store.BeforeWalCheckpointForTesting = mode =>
            {
                if (mode == "TRUNCATE") throw new IOException("Simulated SQLITE_IOERR_TRUNCATE.");
            };

            // Commit 20 observations (5 intervals, pushing WAL above threshold) well within the 5s cooldown.
            for (int i = 0; i < 20; i++)
            {
                CollectedObservation obs = new(
                    Guid.NewGuid(),
                    $"FileEnrichment:truncfail|item-{i}",
                    null,
                    AcquisitionStatus.Complete,
                    VersionedJson.From(new { kind = "FileEnrichment", i }),
                    payload,
                    null);
                await journal.CommitAsync(new(obs, VersionedJson.From(new { i })), CancellationToken.None);
            }

            output.WriteLine($"[TRUNCATE failure] PassiveAttempts={store.PassiveCheckpointAttemptsForTesting} | TruncateAttempts={store.TruncateCheckpointAttemptsForTesting}");
            // PASSIVE must keep running periodically across write intervals while TRUNCATE stays suppressed at 1.
            Assert.True(store.PassiveCheckpointAttemptsForTesting >= 3, $"Expected periodic PASSIVE probes to continue (was {store.PassiveCheckpointAttemptsForTesting}).");
            Assert.Equal(1, store.TruncateCheckpointAttemptsForTesting);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
