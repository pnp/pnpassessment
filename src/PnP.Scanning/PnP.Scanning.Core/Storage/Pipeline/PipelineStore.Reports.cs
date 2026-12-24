#nullable enable
using System.Buffers.Binary;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Orchestration;

namespace PnP.Scanning.Core.Storage.Pipeline;

internal sealed partial class PipelineStore
{
    internal const string PublishInProgressPropertyPrefix = "AnalysisPublishInProgress:";
    private int streamingPublishTransactionsForTesting;
    internal int StreamingPublishTransactionsForTesting => Volatile.Read(ref streamingPublishTransactionsForTesting);
    private int resultPrefixFullManifestValidationsForTesting;
    internal int ResultPrefixFullManifestValidationsForTesting => Volatile.Read(ref resultPrefixFullManifestValidationsForTesting);
    private int resultMetadataRechecksForTesting;
    internal int ResultMetadataRechecksForTesting => Volatile.Read(ref resultMetadataRechecksForTesting);
    private int activeResultReadersForTesting;
    internal int ActiveResultReaderCountForTesting => Volatile.Read(ref activeResultReadersForTesting);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> PublishLocks =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal IAnalysisResultReader ResultReader(Guid assessmentId, Guid runId) =>
        new ResultReadCapability(this, assessmentId, runId);

    internal IAnalysisReportWriter ReportWriter(Guid assessmentId, Guid runId) =>
        new ReportWriteCapability(this, assessmentId, runId);

    internal IAnalysisReportReader ReportReader(Guid assessmentId, Guid runId) =>
        new ReportReadCapability(this, assessmentId, runId);

    private sealed class ResultReadCapability(PipelineStore store, Guid assessmentId, Guid runId)
        : IAnalysisResultReader, IDisposable
    {
        private const int MetadataRecheckInterval = 64;
        private Guid? verifiedSnapshotId;
        private string? verifiedManifestDigest;
        private string? verifiedRuleVersion;
        private string? verifiedParametersJson;
        private int lookupsSinceMetadataCheck;
        private EphemeralPrefixMembershipIndex? pinnedMembership;

        public void Dispose()
        {
            EphemeralPrefixMembershipIndex? toDispose = Interlocked.Exchange(ref pinnedMembership, null);
            if (toDispose != null)
            {
                toDispose.Dispose();
                Interlocked.Decrement(ref store.activeResultReadersForTesting);
            }

            GC.SuppressFinalize(this);
        }

        ~ResultReadCapability()
        {
            EphemeralPrefixMembershipIndex? toDispose = Interlocked.Exchange(ref pinnedMembership, null);
            if (toDispose != null)
            {
                toDispose.Dispose();
                Interlocked.Decrement(ref store.activeResultReadersForTesting);
            }
        }

        public async Task<IReadOnlyList<AnalysisResult>> ReadAsync(CancellationToken cancellationToken)
        {
            using var db = store.CreateContext(assessmentId, readOnly: true);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            _ = await AnalysisManifestAsync(db, runId, cancellationToken, collectFingerprints: false);
            _ = await CompletedResultsAsync(db, runId, cancellationToken);
            var rows = await db.AnalysisResults.AsNoTracking().Where(x => x.AnalysisRunId == runId)
                .OrderBy(x => x.ObservationId).ToListAsync(cancellationToken);
            return rows.Select(x => new AnalysisResult(x.ObservationId, x.Outcome, x.Reason, new VersionedJson(x.PayloadJson))).ToArray();
        }

        private async Task<Guid> VerifyPinnedManifestOnceAsync(ScanContext db, CancellationToken cancellationToken)
        {
            if (verifiedSnapshotId is Guid cachedSnapshotId && pinnedMembership != null)
            {
                if (++lookupsSinceMetadataCheck < MetadataRecheckInterval)
                    return cachedSnapshotId;

                lookupsSinceMetadataCheck = 0;
                Interlocked.Increment(ref store.resultMetadataRechecksForTesting);
                // Combined single-query metadata check every MetadataRecheckInterval lookups (and always enforced
                // authoritatively again inside PublishStreamingAsync / FinishAnalysisAsync) eliminates O(Webs) query bloat.
                var meta = await (
                    from run in db.AnalysisRuns.AsNoTracking()
                    join phase in db.PhaseRuns.AsNoTracking() on run.AnalysisRunId equals phase.RunId
                    join snapshot in db.SourceSnapshots.AsNoTracking() on run.SnapshotId equals snapshot.SnapshotId
                    where run.AnalysisRunId == runId
                    select new
                    {
                        run.SnapshotId,
                        snapshot.IsSealed,
                        SnapshotDigest = snapshot.ManifestDigest,
                        RunDigest = run.ManifestDigest,
                        RunRuleVersion = run.RuleVersion,
                        PhaseRuleVersion = phase.RuleVersion,
                        RunParametersJson = run.ParametersJson,
                        PhaseParametersJson = phase.ParametersJson,
                    }).SingleAsync(cancellationToken);

                if (meta.SnapshotId != cachedSnapshotId ||
                    !meta.IsSealed ||
                    meta.SnapshotDigest != verifiedManifestDigest ||
                    meta.RunDigest != verifiedManifestDigest ||
                    meta.RunRuleVersion != verifiedRuleVersion ||
                    meta.PhaseRuleVersion != verifiedRuleVersion ||
                    meta.RunParametersJson != verifiedParametersJson ||
                    PipelineRunSettings.AnalysisParameters(new PhaseRunRow { ParametersJson = meta.PhaseParametersJson }) != verifiedParametersJson)
                {
                    throw new SnapshotIntegrityException(
                        "The analysis run's pinned snapshot seal, rule, or parameters changed during streaming.");
                }

                return cachedSnapshotId;
            }

            // Validate the entire sealed snapshot ONCE per ResultReadCapability lifetime and build a disk-backed
            // identity-indexed membership + committed-result-fingerprint baseline (O(1) RAM) inside the same read
            // transaction so later prefix calls reject BOTH cross-prefix SourceIdentity moves AND payload mutations.
            using PinnedManifest pinned = await AnalysisManifestAsync(db, runId, cancellationToken, collectFingerprints: false);
            Interlocked.Increment(ref store.resultPrefixFullManifestValidationsForTesting);
            AnalysisRunRow initialRun = await db.AnalysisRuns.AsNoTracking()
                .SingleAsync(x => x.AnalysisRunId == runId, cancellationToken);
            EphemeralPrefixMembershipIndex membership = await EphemeralPrefixMembershipIndex.BuildAsync(
                db,
                initialRun.SnapshotId,
                runId,
                cancellationToken);
            EphemeralPrefixMembershipIndex? previous = Interlocked.Exchange(ref pinnedMembership, membership);
            if (previous != null)
                previous.Dispose();
            else
                Interlocked.Increment(ref store.activeResultReadersForTesting);
            verifiedSnapshotId = initialRun.SnapshotId;
            verifiedManifestDigest = pinned.Digest;
            verifiedRuleVersion = initialRun.RuleVersion;
            verifiedParametersJson = initialRun.ParametersJson;
            lookupsSinceMetadataCheck = 0;
            return initialRun.SnapshotId;
        }

        public async Task<AnalysisResult?> TryReadByIdentityAsync(
            string sourceIdentity,
            CancellationToken cancellationToken)
        {
            // Fast path once pinned: skip opening assessment.db when the identity is absent from the immutable baseline
            // and no periodic metadata recheck is due.
            if (verifiedSnapshotId is Guid && pinnedMembership != null &&
                lookupsSinceMetadataCheck + 1 < MetadataRecheckInterval)
            {
                (bool fastFound, _, bool fastHasResult, _) =
                    await pinnedMembership.TryGetExactAsync(sourceIdentity, cancellationToken);
                if (!fastFound)
                {
                    lookupsSinceMetadataCheck++;
                    return null;
                }

                if (!fastHasResult)
                    throw new SnapshotIntegrityException(
                        $"Source observation '{sourceIdentity}' has no committed analysis result.");
            }

            using (await store.EnterReadAsync(assessmentId, cancellationToken))
            using (var db = store.CreateContext(assessmentId, readOnly: true))
            await using (var tx = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                Guid snapshotId = await VerifyPinnedManifestOnceAsync(db, cancellationToken);
                EphemeralPrefixMembershipIndex membership = pinnedMembership!;
                (bool found, Guid expectedObsId, bool hasResult, MemberFingerprint expectedFp) =
                    await membership.TryGetExactAsync(sourceIdentity, cancellationToken);
                if (!found)
                    return null;
                if (!hasResult)
                    throw new SnapshotIntegrityException(
                        $"Source observation '{sourceIdentity}' has no committed analysis result.");

                var row = await (
                    from obs in db.SourceObservations.AsNoTracking()
                    join result in db.AnalysisResults.AsNoTracking()
                        on new { obs.ObservationId, obs.SnapshotId } equals new { result.ObservationId, result.SnapshotId }
                    where obs.SnapshotId == snapshotId &&
                          obs.SourceIdentity == sourceIdentity &&
                          result.AnalysisRunId == runId
                    select new
                    {
                        obs.SourceIdentity,
                        result.ObservationId,
                        result.Outcome,
                        result.Reason,
                        result.PayloadJson,
                    }).SingleOrDefaultAsync(cancellationToken);

                if (row == null ||
                    row.ObservationId != expectedObsId ||
                    ComputeResultFingerprint(row.SourceIdentity, row.ObservationId, row.Outcome, row.Reason, row.PayloadJson) != expectedFp)
                {
                    throw new SnapshotIntegrityException(
                        $"Committed analysis result or observation identity for '{sourceIdentity}' changed after manifest pinning.");
                }

                return new AnalysisResult(row.ObservationId, row.Outcome, row.Reason, new VersionedJson(row.PayloadJson));
            }
        }

        public async IAsyncEnumerable<AnalysisResult> StreamByIdentityPrefixAsync(
            string identityPrefix,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            string upper = NextPrefix(identityPrefix);
            Guid snapshotId;
            int expectedCount = 0;

            if (verifiedSnapshotId is Guid pinnedSnapId && pinnedMembership != null &&
                lookupsSinceMetadataCheck + 1 < MetadataRecheckInterval)
            {
                snapshotId = pinnedSnapId;
                expectedCount = await pinnedMembership.CountPrefixAsync(identityPrefix, upper, cancellationToken);
                lookupsSinceMetadataCheck++;
                if (expectedCount == 0)
                    yield break;
            }
            else
            {
                // Validate the full manifest ONCE per ResultReadCapability lifetime (O(N)) into a disk-backed
                // SourceIdentity -> (ObservationId, ResultFingerprint) index, then stream keyset batches in short read
                // transactions (closing before yields so WAL can truncate), verifying EVERY yielded row against the
                // IMMUTABLE lifetime baseline and asserting exact pinned prefix count on completion.
                using (await store.EnterReadAsync(assessmentId, cancellationToken))
                using (var db = store.CreateContext(assessmentId, readOnly: true))
                await using (var initTx = await db.Database.BeginTransactionAsync(cancellationToken))
                {
                    snapshotId = await VerifyPinnedManifestOnceAsync(db, cancellationToken);
                    expectedCount = await pinnedMembership!.CountPrefixAsync(identityPrefix, upper, cancellationToken);
                }

                if (expectedCount == 0)
                    yield break;
            }

            EphemeralPrefixMembershipIndex membership = pinnedMembership!;
            const int maxBatchRows = 64;
            const long maxBatchBytes = 4L * 1024 * 1024;
            string? afterIdentity = null;
            int yieldedCount = 0;
            while (true)
            {
                List<(string Identity, AnalysisResult Result)> batch = new();
                long batchBytes = 0;
                int rawRowsRead = 0;
                bool stoppedEarlyByBytes = false;
                // Close each short read lease/transaction BEFORE yielding so concurrent PublishStreamingAsync writes
                // can checkpoint and truncate assessment.db-wal instead of staying pinned across the whole stream.
                using (await store.EnterReadAsync(assessmentId, cancellationToken))
                using (var db = store.CreateContext(assessmentId, readOnly: true))
                await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
                {
                    IQueryable<SourceObservationRow> obsQuery = afterIdentity == null
                        ? db.SourceObservations.AsNoTracking()
                            .Where(obs => obs.SnapshotId == snapshotId &&
                                          string.Compare(EF.Functions.Collate(obs.SourceIdentity, "BINARY"), identityPrefix) >= 0 &&
                                          string.Compare(EF.Functions.Collate(obs.SourceIdentity, "BINARY"), upper) < 0)
                        : db.SourceObservations.AsNoTracking()
                            .Where(obs => obs.SnapshotId == snapshotId &&
                                          string.Compare(EF.Functions.Collate(obs.SourceIdentity, "BINARY"), afterIdentity) > 0 &&
                                          string.Compare(EF.Functions.Collate(obs.SourceIdentity, "BINARY"), upper) < 0);

                    var joined =
                        from obs in obsQuery
                        join result in db.AnalysisResults.AsNoTracking()
                            on new { obs.ObservationId, obs.SnapshotId } equals new { result.ObservationId, result.SnapshotId }
                        where result.AnalysisRunId == runId
                        orderby EF.Functions.Collate(obs.SourceIdentity, "BINARY")
                        select new
                        {
                            obs.SourceIdentity,
                            result.ObservationId,
                            result.Outcome,
                            result.Reason,
                            result.PayloadJson,
                        };

                    await foreach (var row in joined.Take(maxBatchRows).AsAsyncEnumerable().WithCancellation(cancellationToken))
                    {
                        rawRowsRead++;
                        MemberFingerprint actualFp = ComputeResultFingerprint(
                            row.SourceIdentity, row.ObservationId, row.Outcome, row.Reason, row.PayloadJson);
                        if (!await membership.ContainsExactResultAsync(row.SourceIdentity, row.ObservationId, actualFp, cancellationToken))
                            throw new SnapshotIntegrityException(
                                "Committed analysis result or observation identity changed during prefix streaming.");

                        // Bound retained Reason after verifying the original persisted fingerprint so pre-upgrade
                        // shipped results with multi-MiB error reasons never defeat the 4 MiB streaming RAM budget.
                        string retainedReason = BoundDiagnosticText(row.Reason);
                        long rowBytes =
                            ((long)row.PayloadJson.Length + retainedReason.Length + row.SourceIdentity.Length) * 2L;
                        if (batch.Count > 0 && batchBytes + rowBytes > maxBatchBytes)
                        {
                            stoppedEarlyByBytes = true;
                            break;
                        }

                        batch.Add((
                            row.SourceIdentity,
                            new AnalysisResult(row.ObservationId, row.Outcome, retainedReason, new VersionedJson(row.PayloadJson))));
                        batchBytes += rowBytes;
                        if (batchBytes >= maxBatchBytes)
                        {
                            stoppedEarlyByBytes = true;
                            break;
                        }
                    }
                }

                foreach (var entry in batch)
                {
                    yieldedCount++;
                    yield return entry.Result;
                }

                if (batch.Count == 0 || (!stoppedEarlyByBytes && rawRowsRead < maxBatchRows)) break;
                afterIdentity = batch[^1].Identity;
            }

            if (yieldedCount != expectedCount)
                throw new SnapshotIntegrityException(
                    $"Analysis result stream for prefix '{identityPrefix}' yielded {yieldedCount} row(s), expected {expectedCount}.");
        }
    }

    private sealed class ReportReadCapability(PipelineStore store, Guid assessmentId, Guid runId) : IAnalysisReportReader
    {
        public async Task<IReadOnlyList<AnalysisReportRow>> ReadAsync(CancellationToken cancellationToken)
        {
            using var db = store.CreateContext(assessmentId, readOnly: true);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            _ = await AnalysisManifestAsync(db, runId, cancellationToken, collectFingerprints: false);
            return await ReadReportsAsync(db, runId, cancellationToken);
        }
    }

    /// <summary>Computes the canonical SHA-256 digest of stored report rows using PK_AnalysisReportRows in O(1) memory and zero temp sort.</summary>
    private static Task<string> ComputeStoredReportsDigestAsync(ScanContext db, Guid runId, CancellationToken token)
    {
        async IAsyncEnumerable<(string Kind, string Key, int Ordinal, string PayloadJson)> OrderedRows()
        {
            await foreach (AnalysisReportRowEntry row in db.AnalysisReportRows.AsNoTracking()
                               .Where(x => x.AnalysisRunId == runId)
                               .OrderBy(x => x.Kind)
                               .ThenBy(x => x.RowKey)
                               .AsAsyncEnumerable()
                               .WithCancellation(token))
                yield return (row.Kind, row.RowKey, row.Ordinal, row.PayloadJson);
        }

        return AnalysisReportDigest.ComputeOrderedAsync(OrderedRows(), token);
    }

    /// <summary>Verifies published report rows against their committed SHA-256 digest in O(1) memory.</summary>
    private static async Task VerifyReportsDigestAsync(ScanContext db, Guid runId, CancellationToken token)
    {
        var run = await db.AnalysisRuns.AsNoTracking().SingleAsync(x => x.AnalysisRunId == runId, token);
        if (run.ReportDigest == null || run.ReportPublishedAtUtc == null)
            throw new SnapshotIntegrityException("The analysis has not published report rows.");
        string actual = await ComputeStoredReportsDigestAsync(db, runId, token);
        if (actual != run.ReportDigest)
            throw new SnapshotIntegrityException("Published report rows differ from their committed digest.");
    }

    private static async Task<IReadOnlyList<AnalysisReportRow>> ReadReportsAsync(ScanContext db, Guid runId, CancellationToken token)
    {
        await VerifyReportsDigestAsync(db, runId, token);
        return (await db.AnalysisReportRows.AsNoTracking().Where(x => x.AnalysisRunId == runId).ToListAsync(token))
            .Select(x => new AnalysisReportRow(x.Kind, x.RowKey, x.Ordinal, new VersionedJson(x.PayloadJson)))
            .OrderBy(x => x.Kind, StringComparer.Ordinal).ThenBy(x => x.Ordinal).ThenBy(x => x.Key, StringComparer.Ordinal).ToArray();
    }

    private sealed class ReportWriteCapability(PipelineStore store, Guid assessmentId, Guid runId) : IAnalysisReportWriter
    {
        public Task PublishAsync(IReadOnlyList<AnalysisReportRow> rows, CancellationToken cancellationToken)
        {
            var publication = rows.ToArray();
            if (publication.Any(x => string.IsNullOrWhiteSpace(x.Kind) || string.IsNullOrWhiteSpace(x.Key) ||
                    x.Ordinal < 0 || x.Payload == null) ||
                publication.Select(x => (x.Kind, x.Key)).Distinct().Count() != publication.Length)
                throw new ArgumentException("Report rows require unique kind/key pairs, nonnegative ordinals and versioned payloads.", nameof(rows));
            var digest = AnalysisReportDigest.Compute(publication);
            return store.WriteAsync(assessmentId, async db =>
            {
                var phase = await db.PhaseRuns.SingleAsync(x => x.RunId == runId, cancellationToken);
                if (phase.Status != ScanStatus.Running || phase.Kind != PhaseKind.Analysis)
                    throw new InvalidOperationException("Reports require a running analysis phase.");
                var manifest = await AnalysisManifestAsync(db, runId, cancellationToken, collectFingerprints: false);
                await VerifyAllResultsCommittedAsync(db, runId, manifest, cancellationToken);
                var run = await db.AnalysisRuns.SingleAsync(x => x.AnalysisRunId == runId, cancellationToken);
                if (run.ReportDigest != null)
                {
                    await VerifyReportsDigestAsync(db, runId, cancellationToken);
                    if (run.ReportDigest != digest)
                        throw new SnapshotIntegrityException("Report replay attempted to change published rows.");
                    return false;
                }
                if (await db.AnalysisReportRows.AnyAsync(x => x.AnalysisRunId == runId, cancellationToken))
                    throw new SnapshotIntegrityException("Unpublished report rows already exist.");
                db.AnalysisReportRows.AddRange(publication.Select(x => new AnalysisReportRowEntry
                {
                    AnalysisRunId = runId, Kind = x.Kind, RowKey = x.Key, Ordinal = x.Ordinal, PayloadJson = x.Payload.Json,
                }));
                run.ReportDigest = digest;
                run.ReportPublishedAtUtc = DateTime.UtcNow;
                phase.CheckpointJson = VersionedJson.From(new { stage = "ReportPublished", reportDigest = digest }).Json;
                return true;
            }, cancellationToken);
        }

        public async Task PublishStreamingAsync(IAsyncEnumerable<AnalysisReportRow> rows, CancellationToken cancellationToken)
        {
            const int maxBatchRows = 16;
            const long maxBatchBytes = 4L * 1024 * 1024;
            string inProgressProp = PublishInProgressPropertyPrefix + runId.ToString("D");
            string lockKey = Path.GetFullPath(store.DatabasePath(assessmentId)) + "|" + runId.ToString("D");
            SemaphoreSlim publishLock = PublishLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
            await publishLock.WaitAsync(cancellationToken);
            try
            {
                // Phase 1: Validate running analysis, check idempotent replay vs. tamper vs. interrupted streaming publish.
                (bool alreadyPublished, bool needsCleanup) = await store.WriteAsync(assessmentId, async db =>
                {
                    var phase = await db.PhaseRuns.AsNoTracking().SingleAsync(x => x.RunId == runId, cancellationToken);
                    if (phase.Status != ScanStatus.Running || phase.Kind != PhaseKind.Analysis)
                        throw new InvalidOperationException("Reports require a running analysis phase.");
                    using var manifest = await AnalysisManifestAsync(db, runId, cancellationToken, collectFingerprints: false);
                    await VerifyAllResultsCommittedAsync(db, runId, manifest, cancellationToken);
                    var existingRun = await db.AnalysisRuns.AsNoTracking().SingleAsync(x => x.AnalysisRunId == runId, cancellationToken);
                    if (existingRun.ReportDigest != null)
                    {
                        await VerifyReportsDigestAsync(db, runId, cancellationToken);
                        return (true, false);
                    }

                    bool hasInProgressMarker = await db.Properties.AsNoTracking()
                        .AnyAsync(p => p.ScanId == assessmentId && p.Name == inProgressProp, cancellationToken);
                    bool hasExistingRows = await db.AnalysisReportRows.AsNoTracking()
                        .AnyAsync(x => x.AnalysisRunId == runId, cancellationToken);
                    if (hasExistingRows && !hasInProgressMarker)
                        throw new SnapshotIntegrityException("Unpublished report rows already exist.");

                    if (!hasInProgressMarker)
                    {
                        db.Properties.Add(new Property
                        {
                            ScanId = assessmentId,
                            Name = inProgressProp,
                            Type = "System.String",
                            Value = "1",
                        });
                    }

                    return (false, hasExistingRows);
                }, cancellationToken);

                if (alreadyPublished)
                {
                    // Idempotent replay verification runs read-only without holding the writer lock across stream enumeration.
                    using (await store.EnterReadAsync(assessmentId, cancellationToken))
                    using (ScanContext db = store.CreateContext(assessmentId, readOnly: true))
                    {
                        int publishedCount = await db.AnalysisReportRows.AsNoTracking()
                            .CountAsync(x => x.AnalysisRunId == runId, cancellationToken);
                        using EphemeralFingerprintStore.Builder seenReplayKeys = EphemeralFingerprintStore.CreateBuilder();
                        int replayed = 0;
                        await foreach (AnalysisReportRow row in rows.WithCancellation(cancellationToken))
                        {
                            ValidateReportRowShape(row);
                            Guid keyHash = ReportKeyId(row.Kind, row.Key);
                            if (!seenReplayKeys.TryAdd(keyHash, default))
                                throw new ArgumentException(
                                    "Report rows require unique kind/key pairs, nonnegative ordinals and versioned payloads.");
                            AnalysisReportRowEntry? published = await db.AnalysisReportRows.AsNoTracking()
                                .SingleOrDefaultAsync(
                                    x => x.AnalysisRunId == runId && x.Kind == row.Kind && x.RowKey == row.Key,
                                    cancellationToken);
                            if (published == null || published.Ordinal != row.Ordinal ||
                                published.PayloadJson != row.Payload.Json)
                                throw new SnapshotIntegrityException("Report replay attempted to change published rows.");
                            replayed++;
                        }

                        if (replayed != publishedCount)
                            throw new SnapshotIntegrityException("Report replay attempted to change published rows.");
                    }

                    return;
                }

                // Clean up partial rows left by an earlier hard-interrupted streaming publish in bounded transactions.
                if (needsCleanup)
                    await DeleteUnpublishedReportRowsBoundedAsync(store, assessmentId, runId, cancellationToken);

                try
                {
                    // Phase 2: Record independent disk-backed fingerprints of every emitted row while committing in
                    // bounded transactions (row AND byte capped). If the entire stream fits in one single batch
                    // (<= 16 rows and <= 4 MiB), insert and finalize atomically in one transaction to avoid extra fsyncs.
                    using EphemeralFingerprintStore.Builder emittedRows = EphemeralFingerprintStore.CreateBuilder();
                    long emittedCount = 0;
                    int committedBatches = 0;
                    List<AnalysisReportRow> batch = new(maxBatchRows);
                    long batchBytes = 0;

                    async Task FlushBatchAsync()
                    {
                        if (batch.Count == 0) return;
                        AnalysisReportRow[] toWrite = batch.ToArray();
                        batch.Clear();
                        batchBytes = 0;
                        await store.WriteAsync(assessmentId, async db =>
                        {
                            var phase = await db.PhaseRuns.AsNoTracking().SingleAsync(x => x.RunId == runId, cancellationToken);
                            if (phase.Status != ScanStatus.Running || phase.Kind != PhaseKind.Analysis)
                                throw new InvalidOperationException("Reports require a running analysis phase.");
                            var run = await db.AnalysisRuns.AsNoTracking().SingleAsync(x => x.AnalysisRunId == runId, cancellationToken);
                            if (run.ReportDigest != null)
                                throw new SnapshotIntegrityException("Report publication completed concurrently.");
                            if (!await db.Properties.AsNoTracking()
                                    .AnyAsync(p => p.ScanId == assessmentId && p.Name == inProgressProp, cancellationToken))
                                throw new SnapshotIntegrityException("Report publication marker disappeared during streaming.");

                            foreach (AnalysisReportRow item in toWrite)
                            {
                                if (await db.AnalysisReportRows.AsNoTracking().AnyAsync(
                                        x => x.AnalysisRunId == runId && x.Kind == item.Kind && x.RowKey == item.Key,
                                        cancellationToken))
                                    throw new ArgumentException(
                                        "Report rows require unique kind/key pairs, nonnegative ordinals and versioned payloads.");
                                db.AnalysisReportRows.Add(new AnalysisReportRowEntry
                                {
                                    AnalysisRunId = runId,
                                    Kind = item.Kind,
                                    RowKey = item.Key,
                                    Ordinal = item.Ordinal,
                                    PayloadJson = item.Payload.Json,
                                });
                            }

                            Interlocked.Increment(ref store.streamingPublishTransactionsForTesting);
                            return true;
                        }, cancellationToken);
                        committedBatches++;
                    }

                    await foreach (AnalysisReportRow row in rows.WithCancellation(cancellationToken))
                    {
                        ValidateReportRowShape(row, enforceByteLimit: true);
                        Guid keyId = ReportKeyId(row.Kind, row.Key);
                        MemberFingerprint rowFingerprint = ComputeReportRowFingerprint(
                            row.Kind, row.Key, row.Ordinal, row.Payload.Json);
                        if (!emittedRows.TryAdd(keyId, rowFingerprint))
                            throw new ArgumentException(
                                "Report rows require unique kind/key pairs, nonnegative ordinals and versioned payloads.");
                        emittedCount++;

                        long rowBytes = Encoding.UTF8.GetByteCount(row.Payload.Json);
                        if (batch.Count > 0 && (batch.Count >= maxBatchRows || batchBytes + rowBytes > maxBatchBytes))
                            await FlushBatchAsync();
                        batch.Add(row);
                        batchBytes += rowBytes;
                    }

                    // Single-batch fast path: insert remaining rows and finalize atomically in ONE commit when no prior
                    // batch was flushed yet (<= 16 rows and <= 4 MiB).
                    if (committedBatches == 0)
                    {
                        AnalysisReportRow[] singleBatch = batch.ToArray();
                        batch.Clear();
                        string digest = AnalysisReportDigest.Compute(singleBatch);
                        await store.WriteAsync(assessmentId, async db =>
                        {
                            var phase = await db.PhaseRuns.SingleAsync(x => x.RunId == runId, cancellationToken);
                            if (phase.Status != ScanStatus.Running || phase.Kind != PhaseKind.Analysis)
                                throw new InvalidOperationException("Reports require a running analysis phase.");
                            var run = await db.AnalysisRuns.SingleAsync(x => x.AnalysisRunId == runId, cancellationToken);
                            if (run.ReportDigest != null)
                                throw new SnapshotIntegrityException("Report publication completed concurrently.");
                            if (!await db.Properties.AsNoTracking()
                                    .AnyAsync(p => p.ScanId == assessmentId && p.Name == inProgressProp, cancellationToken))
                                throw new SnapshotIntegrityException("Report publication marker disappeared during streaming.");

                            if (await db.AnalysisReportRows.AsNoTracking()
                                    .AnyAsync(x => x.AnalysisRunId == runId, cancellationToken))
                                throw new SnapshotIntegrityException(
                                    "Unpublished report rows were modified during streaming publication.");

                            foreach (AnalysisReportRow item in singleBatch)
                            {
                                db.AnalysisReportRows.Add(new AnalysisReportRowEntry
                                {
                                    AnalysisRunId = runId,
                                    Kind = item.Kind,
                                    RowKey = item.Key,
                                    Ordinal = item.Ordinal,
                                    PayloadJson = item.Payload.Json,
                                });
                            }

                            run.ReportDigest = digest;
                            run.ReportPublishedAtUtc = DateTime.UtcNow;
                            phase.CheckpointJson = VersionedJson.From(new { stage = "ReportPublished", reportDigest = digest }).Json;
                            await db.Properties
                                .Where(p => p.ScanId == assessmentId && p.Name == inProgressProp)
                                .ExecuteDeleteAsync(cancellationToken);
                            Interlocked.Increment(ref store.streamingPublishTransactionsForTesting);
                            return true;
                        }, cancellationToken, checkpointWal: true);
                        return;
                    }

                    await FlushBatchAsync();

                    // Phase 3: Verify every stored row against the independent emitted fingerprints and count while
                    // streaming the canonical digest, then atomically publish ReportDigest + remove marker.
                    using EphemeralFingerprintStore expectedRows = emittedRows.Complete();
                    await store.WriteAsync(assessmentId, async db =>
                    {
                        var phase = await db.PhaseRuns.SingleAsync(x => x.RunId == runId, cancellationToken);
                        if (phase.Status != ScanStatus.Running || phase.Kind != PhaseKind.Analysis)
                            throw new InvalidOperationException("Reports require a running analysis phase.");
                        var run = await db.AnalysisRuns.SingleAsync(x => x.AnalysisRunId == runId, cancellationToken);
                        if (run.ReportDigest != null)
                            throw new SnapshotIntegrityException("Report publication completed concurrently.");
                        if (!await db.Properties.AsNoTracking()
                                .AnyAsync(p => p.ScanId == assessmentId && p.Name == inProgressProp, cancellationToken))
                            throw new SnapshotIntegrityException("Report publication marker disappeared during streaming.");

                        long verifiedCount = 0;
                        async IAsyncEnumerable<(string Kind, string Key, int Ordinal, string PayloadJson)> VerifiedOrderedRows()
                        {
                            await foreach (AnalysisReportRowEntry entry in db.AnalysisReportRows.AsNoTracking()
                                               .Where(x => x.AnalysisRunId == runId)
                                               .OrderBy(x => x.Kind)
                                               .ThenBy(x => x.RowKey)
                                               .AsAsyncEnumerable()
                                               .WithCancellation(cancellationToken))
                            {
                                Guid keyId = ReportKeyId(entry.Kind, entry.RowKey);
                                if (!expectedRows.TryGet(keyId, out MemberFingerprint expectedFp) ||
                                    ComputeReportRowFingerprint(entry.Kind, entry.RowKey, entry.Ordinal, entry.PayloadJson) != expectedFp)
                                    throw new SnapshotIntegrityException(
                                        "Unpublished report rows were modified during streaming publication.");
                                verifiedCount++;
                                yield return (entry.Kind, entry.RowKey, entry.Ordinal, entry.PayloadJson);
                            }

                            if (verifiedCount != emittedCount)
                                throw new SnapshotIntegrityException(
                                    "Unpublished report rows were modified during streaming publication.");
                        }

                        string digest = await AnalysisReportDigest.ComputeOrderedAsync(
                            VerifiedOrderedRows(),
                            cancellationToken);
                        run.ReportDigest = digest;
                        run.ReportPublishedAtUtc = DateTime.UtcNow;
                        phase.CheckpointJson = VersionedJson.From(new { stage = "ReportPublished", reportDigest = digest }).Json;
                        await db.Properties
                            .Where(p => p.ScanId == assessmentId && p.Name == inProgressProp)
                            .ExecuteDeleteAsync(cancellationToken);
                        Interlocked.Increment(ref store.streamingPublishTransactionsForTesting);
                        return true;
                    }, cancellationToken, checkpointWal: true);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Retain the durable AnalysisPublishInProgress marker and defer cleanup of unpublished rows to
                    // restart so pause/stop cancellation settles immediately within PipelineCoordinator.SettlementTimeout.
                    throw;
                }
                catch
                {
                    // Best-effort bounded cleanup of unpublished partial rows on non-cancellation failures; bound BOTH
                    // cancellation and SQLite's synchronous busy_timeout so contended databases bail out quickly while
                    // leaving the durable AnalysisPublishInProgress marker for restart recovery.
                    try
                    {
                        DateTime cleanupDeadlineUtc = DateTime.UtcNow.AddSeconds(5);
                        using CancellationTokenSource cleanupBudget = new(TimeSpan.FromSeconds(5));
                        await DeleteUnpublishedReportRowsBoundedAsync(
                            store,
                            assessmentId,
                            runId,
                            cleanupBudget.Token,
                            cleanupDeadlineUtc);
                        int remainingSeconds = RemainingCleanupTimeoutSeconds(cleanupDeadlineUtc);
                        if (remainingSeconds > 0)
                        {
                            await store.WriteAsync(assessmentId, async db =>
                            {
                                var run = await db.AnalysisRuns.AsNoTracking()
                                    .SingleOrDefaultAsync(x => x.AnalysisRunId == runId, cleanupBudget.Token);
                                if (run?.ReportDigest == null)
                                {
                                    await db.Properties
                                        .Where(p => p.ScanId == assessmentId && p.Name == inProgressProp)
                                        .ExecuteDeleteAsync(cleanupBudget.Token);
                                }

                                return true;
                            }, cleanupBudget.Token, commandTimeoutSeconds: remainingSeconds);
                        }
                    }
                    catch
                    {
                        // Leave in-progress marker so restart recovers cleanly.
                    }

                    throw;
                }
            }
            finally
            {
                publishLock.Release();
            }
        }

        private static async Task DeleteUnpublishedReportRowsBoundedAsync(
            PipelineStore store,
            Guid assessmentId,
            Guid runId,
            CancellationToken cancellationToken,
            DateTime? cleanupDeadlineUtc = null)
        {
            const int batchRows = 64;
            while (true)
            {
                int? batchTimeoutSeconds = null;
                if (cleanupDeadlineUtc is DateTime deadline)
                {
                    int remaining = RemainingCleanupTimeoutSeconds(deadline);
                    if (remaining <= 0) break;
                    batchTimeoutSeconds = remaining;
                }

                // Delete strictly by SQLite rowid subquery so multi-MiB PayloadJson values are never loaded into RAM.
                int deleted = await store.WriteAsync(assessmentId, async db =>
                {
                    var run = await db.AnalysisRuns.AsNoTracking()
                        .SingleOrDefaultAsync(x => x.AnalysisRunId == runId, cancellationToken);
                    if (run?.ReportDigest != null) return 0;
                    return await db.Database.ExecuteSqlInterpolatedAsync(
                        $"DELETE FROM AnalysisReportRows WHERE rowid IN (SELECT rowid FROM AnalysisReportRows WHERE AnalysisRunId = {runId} LIMIT {batchRows});",
                        cancellationToken);
                }, cancellationToken, commandTimeoutSeconds: batchTimeoutSeconds);
                if (deleted < batchRows) break;
            }
        }

        private static MemberFingerprint ComputeReportRowFingerprint(
            string kind,
            string key,
            int ordinal,
            string payloadJson) =>
            PipelineStore.ComputeReportRowFingerprint(kind, key, ordinal, payloadJson);

        private const long MaxStreamingReportRowBytes = 2L * 1024 * 1024;

        private static void ValidateReportRowShape(AnalysisReportRow row, bool enforceByteLimit = false)
        {
            if (string.IsNullOrWhiteSpace(row.Kind) || string.IsNullOrWhiteSpace(row.Key) ||
                row.Ordinal < 0 || row.Payload == null)
                throw new ArgumentException(
                    "Report rows require unique kind/key pairs, nonnegative ordinals and versioned payloads.");
            if (enforceByteLimit)
            {
                int bytes = Encoding.UTF8.GetByteCount(row.Payload.Json);
                if (bytes > MaxStreamingReportRowBytes)
                    throw new InvalidOperationException(
                        $"Streaming report row {row.Kind}:{row.Key} exceeded {MaxStreamingReportRowBytes} bytes ({bytes} bytes).");
            }
        }

        private static Guid ReportKeyId(string kind, string key) =>
            PipelineStore.ReportKeyId(kind, key);
    }

    private sealed class EphemeralPrefixMembershipIndex : IDisposable
    {
        private readonly string path;
        private readonly SqliteConnection connection;
        private readonly SqliteCommand countPrefixCmd;
        private readonly SqliteCommand containsExactResultCmd;
        private readonly SqliteCommand getExactCmd;
        private int disposed;

        private EphemeralPrefixMembershipIndex(string path, SqliteConnection connection)
        {
            this.path = path;
            this.connection = connection;

            countPrefixCmd = connection.CreateCommand();
            countPrefixCmd.CommandText =
                "SELECT COUNT(*) FROM Pinned WHERE SourceIdentity >= $lo AND SourceIdentity < $hi;";
            countPrefixCmd.Parameters.Add("$lo", SqliteType.Text);
            countPrefixCmd.Parameters.Add("$hi", SqliteType.Text);

            containsExactResultCmd = connection.CreateCommand();
            containsExactResultCmd.CommandText =
                "SELECT 1 FROM Pinned WHERE SourceIdentity = $id AND ObservationId = $obs AND HasResult = 1 AND ResultHi = $hi AND ResultLo = $lo;";
            containsExactResultCmd.Parameters.Add("$id", SqliteType.Text);
            containsExactResultCmd.Parameters.Add("$obs", SqliteType.Text);
            containsExactResultCmd.Parameters.Add("$hi", SqliteType.Integer);
            containsExactResultCmd.Parameters.Add("$lo", SqliteType.Integer);

            getExactCmd = connection.CreateCommand();
            getExactCmd.CommandText =
                "SELECT ObservationId, HasResult, ResultHi, ResultLo FROM Pinned WHERE SourceIdentity = $id;";
            getExactCmd.Parameters.Add("$id", SqliteType.Text);
        }

        internal static async Task<EphemeralPrefixMembershipIndex> BuildAsync(
            ScanContext db,
            Guid snapshotId,
            Guid analysisRunId,
            CancellationToken cancellationToken)
        {
            SqliteConnection conn = new("Data Source=;Pooling=False;");
            try
            {
                await conn.OpenAsync(cancellationToken);
                using (SqliteCommand setup = conn.CreateCommand())
                {
                    setup.CommandText =
                        """
                        PRAGMA journal_mode = OFF;
                        PRAGMA synchronous = OFF;
                        PRAGMA temp_store = FILE;
                        PRAGMA cache_size = -2000;
                        CREATE TABLE Pinned (
                            SourceIdentity TEXT PRIMARY KEY,
                            ObservationId TEXT NOT NULL,
                            HasResult INTEGER NOT NULL,
                            ResultHi INTEGER NOT NULL,
                            ResultLo INTEGER NOT NULL
                        ) WITHOUT ROWID;
                        """;
                    await setup.ExecuteNonQueryAsync(cancellationToken);
                }

                using (SqliteTransaction tx = conn.BeginTransaction())
                using (SqliteCommand ins = conn.CreateCommand())
                {
                    ins.Transaction = tx;
                    ins.CommandText =
                        "INSERT INTO Pinned (SourceIdentity, ObservationId, HasResult, ResultHi, ResultLo) VALUES ($id, $obs, $has, $hi, $lo);";
                    SqliteParameter pId = ins.Parameters.Add("$id", SqliteType.Text);
                    SqliteParameter pObs = ins.Parameters.Add("$obs", SqliteType.Text);
                    SqliteParameter pHas = ins.Parameters.Add("$has", SqliteType.Integer);
                    SqliteParameter pHi = ins.Parameters.Add("$hi", SqliteType.Integer);
                    SqliteParameter pLo = ins.Parameters.Add("$lo", SqliteType.Integer);

                    var query =
                        from obs in db.SourceObservations.AsNoTracking().Where(x => x.SnapshotId == snapshotId)
                        join res in db.AnalysisResults.AsNoTracking().Where(r => r.AnalysisRunId == analysisRunId)
                            on new { obs.ObservationId, obs.SnapshotId } equals new { res.ObservationId, res.SnapshotId }
                            into resGroup
                        from res in resGroup.DefaultIfEmpty()
                        orderby EF.Functions.Collate(obs.SourceIdentity, "BINARY")
                        select new
                        {
                            obs.SourceIdentity,
                            obs.ObservationId,
                            HasResult = res != null,
                            Outcome = res != null ? res.Outcome : default,
                            Reason = res != null ? res.Reason : null,
                            PayloadJson = res != null ? res.PayloadJson : null,
                        };

                    await foreach (var row in query.AsAsyncEnumerable().WithCancellation(cancellationToken))
                    {
                        pId.Value = row.SourceIdentity;
                        pObs.Value = row.ObservationId.ToString("D").ToUpperInvariant();
                        if (row.HasResult)
                        {
                            MemberFingerprint fp = ComputeResultFingerprint(
                                row.SourceIdentity,
                                row.ObservationId,
                                row.Outcome,
                                row.Reason!,
                                row.PayloadJson!);
                            pHas.Value = 1;
                            pHi.Value = unchecked((long)fp.Hi);
                            pLo.Value = unchecked((long)fp.Lo);
                        }
                        else
                        {
                            pHas.Value = 0;
                            pHi.Value = 0L;
                            pLo.Value = 0L;
                        }

                        await ins.ExecuteNonQueryAsync(cancellationToken);
                    }

                    tx.Commit();
                }

                return new EphemeralPrefixMembershipIndex("", conn);
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }

        internal async Task<int> CountPrefixAsync(string prefix, string upper, CancellationToken token)
        {
            countPrefixCmd.Parameters["$lo"].Value = prefix;
            countPrefixCmd.Parameters["$hi"].Value = upper;
            return Convert.ToInt32(await countPrefixCmd.ExecuteScalarAsync(token));
        }

        internal async Task<bool> ContainsExactResultAsync(
            string sourceIdentity,
            Guid observationId,
            MemberFingerprint fingerprint,
            CancellationToken token)
        {
            containsExactResultCmd.Parameters["$id"].Value = sourceIdentity;
            containsExactResultCmd.Parameters["$obs"].Value = observationId.ToString("D").ToUpperInvariant();
            containsExactResultCmd.Parameters["$hi"].Value = unchecked((long)fingerprint.Hi);
            containsExactResultCmd.Parameters["$lo"].Value = unchecked((long)fingerprint.Lo);
            return await containsExactResultCmd.ExecuteScalarAsync(token) != null;
        }

        internal async Task<(bool Found, Guid ObservationId, bool HasResult, MemberFingerprint Fingerprint)> TryGetExactAsync(
            string sourceIdentity,
            CancellationToken token)
        {
            getExactCmd.Parameters["$id"].Value = sourceIdentity;
            using SqliteDataReader reader = await getExactCmd.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
                return (false, Guid.Empty, false, default);
            Guid obsId = Guid.Parse(reader.GetString(0));
            bool hasResult = reader.GetInt32(1) != 0;
            MemberFingerprint fp = new((ulong)reader.GetInt64(2), (ulong)reader.GetInt64(3));
            return (true, obsId, hasResult, fp);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            countPrefixCmd.Dispose();
            containsExactResultCmd.Dispose();
            getExactCmd.Dispose();
            connection.Dispose();
            TryDelete(path);
        }

        private static void TryDelete(string file)
        {
            try { if (File.Exists(file)) File.Delete(file); } catch { }
        }
    }

    internal static int RemainingCleanupTimeoutSeconds(DateTime deadlineUtc)
    {
        double remaining = (deadlineUtc - DateTime.UtcNow).TotalSeconds;
        if (remaining <= 0) return 0;
        return Math.Clamp((int)Math.Ceiling(remaining), 1, 2);
    }

    internal static MemberFingerprint ComputeResultFingerprint(
        string sourceIdentity,
        Guid observationId,
        AnalysisOutcome outcome,
        string reason,
        string payloadJson)
    {
        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        static void AppendText(IncrementalHash hash, string text)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(len, utf8.Length);
            hash.AppendData(len);
            hash.AppendData(utf8);
        }

        AppendText(sha, sourceIdentity);
        AppendText(sha, observationId.ToString("D"));
        Span<byte> outcomeBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(outcomeBytes, (int)outcome);
        sha.AppendData(outcomeBytes);
        AppendText(sha, reason);
        AppendText(sha, payloadJson);
        Span<byte> digest = stackalloc byte[32];
        sha.GetHashAndReset(digest);
        return new(
            BinaryPrimitives.ReadUInt64LittleEndian(digest[..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]));
    }

    internal static MemberFingerprint ComputeReportRowFingerprint(
        string kind,
        string key,
        int ordinal,
        string payloadJson)
    {
        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        static void AppendText(IncrementalHash hash, string text)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(len, utf8.Length);
            hash.AppendData(len);
            hash.AppendData(utf8);
        }

        AppendText(sha, kind);
        AppendText(sha, key);
        Span<byte> ord = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(ord, ordinal);
        sha.AppendData(ord);
        AppendText(sha, payloadJson);
        Span<byte> digest = stackalloc byte[32];
        sha.GetHashAndReset(digest);
        return new(
            BinaryPrimitives.ReadUInt64LittleEndian(digest[..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]));
    }

    internal static Guid ReportKeyId(string kind, string key)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(kind + "\0" + key), hash);
        return new Guid(hash[..16]);
    }
}
