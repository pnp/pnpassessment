#nullable enable
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.Storage.Pipeline;

internal sealed partial class PipelineStore
{
    internal IAnalysisResultReader ResultReader(Guid assessmentId, Guid runId) =>
        new ResultReadCapability(this, assessmentId, runId);

    internal IAnalysisReportWriter ReportWriter(Guid assessmentId, Guid runId) =>
        new ReportWriteCapability(this, assessmentId, runId);

    internal IAnalysisReportReader ReportReader(Guid assessmentId, Guid runId) =>
        new ReportReadCapability(this, assessmentId, runId);

    private sealed class ResultReadCapability(PipelineStore store, Guid assessmentId, Guid runId) : IAnalysisResultReader
    {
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

        public async IAsyncEnumerable<AnalysisResult> StreamByIdentityPrefixAsync(
            string identityPrefix,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            string upper = NextPrefix(identityPrefix);
            using var db = store.CreateContext(assessmentId, readOnly: true);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var run = await db.AnalysisRuns.AsNoTracking().SingleAsync(x => x.AnalysisRunId == runId, cancellationToken);
            IQueryable<AnalysisResultRow> query =
                from result in db.AnalysisResults.AsNoTracking()
                join obs in db.SourceObservations.AsNoTracking()
                    on new { result.ObservationId, result.SnapshotId } equals new { obs.ObservationId, obs.SnapshotId }
                where result.AnalysisRunId == runId && result.SnapshotId == run.SnapshotId &&
                      string.Compare(obs.SourceIdentity, identityPrefix) >= 0 &&
                      string.Compare(obs.SourceIdentity, upper) < 0
                orderby obs.SourceIdentity
                select result;
            await foreach (AnalysisResultRow row in query.AsAsyncEnumerable().WithCancellation(cancellationToken))
                yield return new(row.ObservationId, row.Outcome, row.Reason, new VersionedJson(row.PayloadJson));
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

        public async IAsyncEnumerable<AnalysisReportRow> StreamByKindAsync(
            string kind,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            using var db = store.CreateContext(assessmentId, readOnly: true);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            _ = await AnalysisManifestAsync(db, runId, cancellationToken, collectFingerprints: false);
            await VerifyReportsDigestAsync(db, runId, cancellationToken);
            await foreach (AnalysisReportRowEntry row in db.AnalysisReportRows.AsNoTracking()
                               .Where(x => x.AnalysisRunId == runId && x.Kind == kind)
                               .OrderBy(x => x.Ordinal)
                               .ThenBy(x => x.RowKey)
                               .AsAsyncEnumerable()
                               .WithCancellation(cancellationToken))
                yield return new(row.Kind, row.RowKey, row.Ordinal, new VersionedJson(row.PayloadJson));
        }
    }

    /// <summary>Computes the canonical SHA-256 digest of stored report rows in O(1) memory.</summary>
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

        public Task PublishStreamingAsync(IAsyncEnumerable<AnalysisReportRow> rows, CancellationToken cancellationToken)
        {
            return store.WriteAsync(assessmentId, async db =>
            {
                var phase = await db.PhaseRuns.AsNoTracking().SingleAsync(x => x.RunId == runId, cancellationToken);
                if (phase.Status != ScanStatus.Running || phase.Kind != PhaseKind.Analysis)
                    throw new InvalidOperationException("Reports require a running analysis phase.");
                var manifest = await AnalysisManifestAsync(db, runId, cancellationToken, collectFingerprints: false);
                await VerifyAllResultsCommittedAsync(db, runId, manifest, cancellationToken);
                var existingRun = await db.AnalysisRuns.AsNoTracking().SingleAsync(x => x.AnalysisRunId == runId, cancellationToken);
                HashSet<MemberFingerprint> seenKeys = [];
                if (existingRun.ReportDigest != null)
                {
                    await VerifyReportsDigestAsync(db, runId, cancellationToken);
                    int publishedCount = await db.AnalysisReportRows.AsNoTracking()
                        .CountAsync(x => x.AnalysisRunId == runId, cancellationToken);
                    int replayed = 0;
                    await foreach (AnalysisReportRow row in rows.WithCancellation(cancellationToken))
                    {
                        ValidateReportRow(row, seenKeys);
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
                    return false;
                }

                if (await db.AnalysisReportRows.AnyAsync(x => x.AnalysisRunId == runId, cancellationToken))
                    throw new SnapshotIntegrityException("Unpublished report rows already exist.");

                int buffered = 0;
                await foreach (AnalysisReportRow row in rows.WithCancellation(cancellationToken))
                {
                    ValidateReportRow(row, seenKeys);
                    db.AnalysisReportRows.Add(new AnalysisReportRowEntry
                    {
                        AnalysisRunId = runId,
                        Kind = row.Kind,
                        RowKey = row.Key,
                        Ordinal = row.Ordinal,
                        PayloadJson = row.Payload.Json,
                    });
                    if (++buffered >= 50)
                    {
                        await db.SaveChangesAsync(cancellationToken);
                        db.ChangeTracker.Clear();
                        buffered = 0;
                    }
                }

                if (buffered > 0)
                {
                    await db.SaveChangesAsync(cancellationToken);
                    db.ChangeTracker.Clear();
                }

                string digest = await ComputeStoredReportsDigestAsync(db, runId, cancellationToken);
                var run = await db.AnalysisRuns.SingleAsync(x => x.AnalysisRunId == runId, cancellationToken);
                var trackedPhase = await db.PhaseRuns.SingleAsync(x => x.RunId == runId, cancellationToken);
                run.ReportDigest = digest;
                run.ReportPublishedAtUtc = DateTime.UtcNow;
                trackedPhase.CheckpointJson = VersionedJson.From(new { stage = "ReportPublished", reportDigest = digest }).Json;
                return true;
            }, cancellationToken);
        }

        private static void ValidateReportRow(AnalysisReportRow row, HashSet<MemberFingerprint> seenKeys)
        {
            if (string.IsNullOrWhiteSpace(row.Kind) || string.IsNullOrWhiteSpace(row.Key) ||
                row.Ordinal < 0 || row.Payload == null)
                throw new ArgumentException(
                    "Report rows require unique kind/key pairs, nonnegative ordinals and versioned payloads.");
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(Encoding.UTF8.GetBytes(row.Kind + "\0" + row.Key), hash);
            MemberFingerprint fp = new(
                BinaryPrimitives.ReadUInt64LittleEndian(hash[..8]),
                BinaryPrimitives.ReadUInt64LittleEndian(hash.Slice(8, 8)));
            if (!seenKeys.Add(fp))
                throw new ArgumentException(
                    "Report rows require unique kind/key pairs, nonnegative ordinals and versioned payloads.");
        }
    }
}
