#nullable enable
using System.Text;
using Microsoft.Data.Sqlite;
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
}
