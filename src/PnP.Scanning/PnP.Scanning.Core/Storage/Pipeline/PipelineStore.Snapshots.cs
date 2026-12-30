#nullable enable
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.Storage.Pipeline;

/// <summary>
/// Stores assessment-scoped immutable evidence, phase state, and bound analysis results transactionally.
/// </summary>
internal sealed partial class PipelineStore
{
    /// <summary>
    /// Commits original source evidence and the collector checkpoint together, accepting only identical replay.
    /// </summary>
    private Task<bool> CommitObservationAsync(
        Guid assessmentId,
        Guid snapshotId,
        Guid runId,
        CollectionRecord record,
        CancellationToken token) =>
        CommitObservationsBatchAsync(assessmentId, snapshotId, runId, [record], token);

    /// <summary>
    /// Commits a batch of original source observations and checkpoints inside one SQLite transaction, accepting only
    /// identical replay for any already-committed observation ID.
    /// </summary>
    private Task<bool> CommitObservationsBatchAsync(
        Guid assessmentId,
        Guid snapshotId,
        Guid runId,
        IReadOnlyList<CollectionRecord> records,
        CancellationToken token)
    {
        if (records.Count == 0)
            return Task.FromResult(true);

        return WriteAsync(
            assessmentId,
            async db =>
            {
                var snapshot = await db.SourceSnapshots.AsNoTracking()
                    .Where(x => x.SnapshotId == snapshotId)
                    .Select(x => new
                    {
                        x.SnapshotId,
                        x.AssessmentId,
                        x.ModuleKey,
                        x.InputVersion,
                        x.FormatVersion,
                        x.IsSealed,
                    })
                    .SingleAsync(token);
                if (snapshot.FormatVersion == SnapshotManifest.LegacyFormatVersion)
                    throw new NotSupportedException(
                        "Snapshot format version 1 is from an earlier tool version and is incompatible with streaming format version 2; re-collect the assessment to create a format v2 snapshot.");
                if (snapshot.FormatVersion != SnapshotManifest.CurrentFormatVersion ||
                    snapshot.AssessmentId == Guid.Empty || snapshot.SnapshotId == Guid.Empty ||
                    string.IsNullOrWhiteSpace(snapshot.ModuleKey) || string.IsNullOrWhiteSpace(snapshot.InputVersion))
                    throw new SnapshotIntegrityException("Invalid snapshot identity or unsupported format version.");
                PhaseRunRow? run = await db.PhaseRuns.SingleAsync(x => x.RunId == runId, token);
                if (snapshot.IsSealed || run.SnapshotId != snapshotId || run.Kind != PhaseKind.Collection ||
                    run.Status is not (ScanStatus.Running or ScanStatus.Pausing))
                    throw new InvalidOperationException(
                        "The writer requires its bound, running collection and an unsealed snapshot.");

                List<Guid> candidateIds = records
                    .Select(r => r.Observation?.ObservationId)
                    .OfType<Guid>()
                    .Where(id => id != Guid.Empty)
                    .Distinct()
                    .ToList();
                Dictionary<Guid, SourceObservationRow> existingById = new(candidateIds.Count);
                const int lookupChunkSize = 500;
                for (int offset = 0; offset < candidateIds.Count; offset += lookupChunkSize)
                {
                    List<Guid> slice = candidateIds.GetRange(offset, Math.Min(lookupChunkSize, candidateIds.Count - offset));
                    List<SourceObservationRow> existingRows = await db.SourceObservations.AsNoTracking()
                        .Where(x => slice.Contains(x.ObservationId))
                        .ToListAsync(token);
                    foreach (SourceObservationRow existingRow in existingRows)
                        existingById[existingRow.ObservationId] = existingRow;
                }

                foreach (CollectionRecord record in records)
                {
                    CollectedObservation? item = record.Observation;
                    if (item != null)
                    {
                        if (item.ObservationId == Guid.Empty || string.IsNullOrWhiteSpace(item.SourceIdentity) ||
                            !Enum.IsDefined(item.AcquisitionStatus))
                            throw new ArgumentException(
                                "A source observation requires an ID, identity and acquisition status.");
                        byte[]? bytes = item.RawBytes?.ToArray();
                        SourceObservationRow row = new()
                        {
                            ObservationId = item.ObservationId,
                            SnapshotId = snapshotId,
                            SourceIdentity = item.SourceIdentity,
                            SourceRevision = item.SourceRevision,
                            AcquisitionStatus = item.AcquisitionStatus,
                            MetadataJson = item.Metadata.Json,
                            AcquisitionError = item.AcquisitionError,
                            RawBytes = bytes,
                            Length = bytes?.LongLength,
                            Sha256 = bytes == null ? null : SnapshotManifest.Digest(bytes),
                        };
                        SnapshotManifest.ValidateContent(row);
                        if (existingById.TryGetValue(item.ObservationId, out SourceObservationRow? previous))
                        {
                            SnapshotManifest.ValidateContent(previous);
                            if (previous.SnapshotId != row.SnapshotId || previous.SourceIdentity != row.SourceIdentity ||
                                previous.SourceRevision != row.SourceRevision ||
                                previous.AcquisitionStatus != row.AcquisitionStatus ||
                                previous.MetadataJson != row.MetadataJson ||
                                previous.AcquisitionError != row.AcquisitionError || previous.Length != row.Length ||
                                previous.Sha256 != row.Sha256)
                                throw new SnapshotIntegrityException(
                                    "Replay attempted to replace an existing source observation.");
                        }
                        else
                        {
                            db.SourceObservations.Add(row);
                            existingById[item.ObservationId] = row;
                            run.CompletedRecords++;
                            if (item.AcquisitionStatus != AcquisitionStatus.Complete)
                            {
                                run.ErrorCount++;
                                run.LastError = BoundDiagnosticText(
                                    $"{item.AcquisitionStatus}: {item.AcquisitionError ?? "Content acquisition was not complete."}");
                            }
                        }
                    }

                    if (record.ExpectedRecords is int expected)
                    {
                        if (expected < run.CompletedRecords)
                            throw new ArgumentException("Expected records are less than committed records.");
                        run.TotalRecords = expected;
                    }

                    run.CheckpointJson = record.Checkpoint.Json;
                }

                await UpdateParentAsync(db, run, token);
                return true;
            },
            token);
    }

    /// <summary>
    /// Validates source membership and content before atomically sealing collection and advancing its parent.
    /// </summary>
    private Task<SnapshotInfo> SealAsync(Guid assessmentId, Guid snapshotId, Guid runId, CancellationToken token) =>
        WriteAsync(
            assessmentId,
            async db =>
            {
                SourceSnapshotRow? snapshot = await db.SourceSnapshots.SingleAsync(
                    x => x.SnapshotId == snapshotId,
                    token);
                PhaseRunRow? run = await db.PhaseRuns.SingleAsync(x => x.RunId == runId, token);
                if (run.Kind != PhaseKind.Collection || run.SnapshotId != snapshotId)
                    throw new InvalidOperationException("Only the bound collection can seal this snapshot.");
                if (snapshot.IsSealed)
                {
                    using StreamedManifest sealedManifest = await ValidateSnapshotAsync(db, snapshot, token, collectFingerprints: false);
                    return sealedManifest.Info(() => LoadObservationIds(assessmentId, snapshotId));
                }
                if (run.Status != ScanStatus.Running)
                    throw new InvalidOperationException("Only a running collection can seal its snapshot.");
                using StreamedManifest manifest = await StreamManifestAsync(db, snapshot, collectFingerprints: false, token);
                if (run.CompletedRecords != manifest.MemberCount ||
                    (run.TotalRecords > 0 && run.TotalRecords != manifest.MemberCount))
                    throw new SnapshotIntegrityException(
                        "Collection progress does not match committed snapshot membership.");
                snapshot.ManifestJson = manifest.ManifestJson;
                snapshot.MemberIdsJson = manifest.MemberIdsJson;
                snapshot.ManifestDigest = manifest.ManifestDigest;
                snapshot.SealedAtUtc = DateTime.UtcNow;
                snapshot.IsSealed = true;
                run.TotalRecords = manifest.MemberCount;
                run.Status = ScanStatus.Finished;
                run.EndedAtUtc = snapshot.SealedAtUtc;
                run.CheckpointJson = VersionedJson.From(
                        new { stage = "Sealed", snapshotId, manifestDigest = snapshot.ManifestDigest })
                    .Json;
                if (run.ParentRunId is Guid parentId)
                {
                    PhaseRunRow? parent = await db.PhaseRuns.SingleAsync(x => x.RunId == parentId, token);
                    parent.CurrentPhase = PhaseKind.Analysis;
                    parent.CompletedRecords = 0;
                    parent.TotalRecords = manifest.MemberCount;
                    parent.CheckpointJson = run.CheckpointJson;
                }

                return manifest.Info(() => LoadObservationIds(assessmentId, snapshotId));
            },
            token,
            checkpointWal: true);

    private IReadOnlyList<Guid> LoadObservationIds(Guid assessmentId, Guid snapshotId)
    {
        using ScanContext db = CreateContext(assessmentId, readOnly: true);
        return db.SourceObservations.AsNoTracking()
            .Where(x => x.SnapshotId == snapshotId)
            .OrderBy(x => x.SourceIdentity)
            .Select(x => x.ObservationId)
            .ToArray();
    }

    private async Task<StreamedManifest> OpenManifestAsync(
        Guid assessmentId,
        Guid snapshotId,
        CancellationToken token,
        bool collectFingerprints = false) =>
        (await OpenSealedAsync(assessmentId, snapshotId, token, collectFingerprints)).Manifest;

    /// <summary>
    /// Validates the whole sealed snapshot and returns its manifest together with the time it was sealed.
    /// </summary>
    private async Task<(StreamedManifest Manifest, DateTime SealedAtUtc)> OpenSealedAsync(
        Guid assessmentId,
        Guid snapshotId,
        CancellationToken token,
        bool collectFingerprints = true)
    {
        using var db = CreateContext(assessmentId, readOnly: true);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var snapshot =
            await db.SourceSnapshots.AsNoTracking()
                .SingleOrDefaultAsync(x => x.SnapshotId == snapshotId && x.AssessmentId == assessmentId, token) ??
            throw new KeyNotFoundException("The selected source snapshot does not exist.");
        var manifest = await ValidateSnapshotAsync(db, snapshot, token, collectFingerprints);
        return (manifest, snapshot.SealedAtUtc!.Value);
    }

    /// <summary>
    /// Reads the seal state and identity columns of a snapshot (all stored ahead of ManifestJson, with bounded ScopeJson)
    /// so per-observation verification stays O(1) bytes regardless of observation or site count.
    /// </summary>
    private static async Task<SnapshotSeal> ReadSealAsync(ScanContext db, Guid snapshotId, CancellationToken token)
    {
        var row = await db.SourceSnapshots.AsNoTracking()
            .Where(x => x.SnapshotId == snapshotId)
            .Select(x => new
            {
                x.SnapshotId,
                x.AssessmentId,
                x.ModuleKey,
                x.InputVersion,
                x.FormatVersion,
                x.ScopeJson,
                x.IsSealed,
                x.SealedAtUtc,
            })
            .SingleAsync(token);
        return new(
            row.SnapshotId,
            row.AssessmentId,
            row.ModuleKey,
            row.InputVersion,
            row.FormatVersion,
            row.ScopeJson,
            row.IsSealed,
            row.SealedAtUtc);
    }

    private static async Task<StreamedManifest> ValidateSnapshotAsync(
        ScanContext db,
        SourceSnapshotRow snapshot,
        CancellationToken token,
        bool collectFingerprints = true)
    {
        if (snapshot.FormatVersion == SnapshotManifest.LegacyFormatVersion)
            throw new NotSupportedException(
                "Snapshot format version 1 is from an earlier tool version and is incompatible with streaming format version 2; re-collect the assessment to create a format v2 snapshot.");
        if (!snapshot.IsSealed || snapshot.SealedAtUtc == null || snapshot.ManifestJson == null ||
            snapshot.MemberIdsJson == null || snapshot.ManifestDigest == null)
            throw new SnapshotIntegrityException("Analysis requires an explicitly selected, sealed snapshot.");
        if (SnapshotManifest.Digest(snapshot.ManifestJson + "|" + snapshot.MemberIdsJson) != snapshot.ManifestDigest)
            throw new SnapshotIntegrityException("Snapshot manifest SHA-256 mismatch.");
        StreamedManifest actual = await StreamManifestAsync(db, snapshot, collectFingerprints, token);
        if (actual.ManifestJson != snapshot.ManifestJson || actual.MemberIdsJson != snapshot.MemberIdsJson ||
            actual.ManifestDigest != snapshot.ManifestDigest)
        {
            actual.Dispose();
            throw new SnapshotIntegrityException(
                "Snapshot membership or source evidence differs from its sealed manifest.");
        }

        return actual;
    }

    private static void ValidateSeal(SnapshotSeal seal, PinnedManifest pinned)
    {
        StreamedManifest manifest = pinned.Manifest;
        if (!seal.IsSealed || seal.SealedAtUtc != pinned.SealedAtUtc || seal.SnapshotId != manifest.SnapshotId ||
            seal.AssessmentId != manifest.AssessmentId || seal.FormatVersion != manifest.FormatVersion ||
            seal.ModuleKey != manifest.ModuleKey || seal.InputVersion != manifest.InputVersion ||
            seal.ScopeJson != manifest.ScopeJson)
            throw new SnapshotIntegrityException("The pinned snapshot seal or manifest changed.");
    }

    private static void VerifyObservationMatchesManifest(
        SnapshotSeal seal,
        SourceObservationRow observation,
        PinnedManifest pinned)
    {
        EphemeralFingerprintStore fingerprints = pinned.Fingerprints ??
            throw new SnapshotIntegrityException("Pinned snapshot fingerprints are unavailable.");
        if (!fingerprints.TryGet(observation.ObservationId, out MemberFingerprint expected))
            throw new SnapshotIntegrityException("The requested observation is not a member of the selected snapshot.");
        if (observation.SnapshotId != seal.SnapshotId ||
            SnapshotManifest.ComputeMemberFingerprint(observation) != expected)
            throw new SnapshotIntegrityException(
                $"Source observation differs from sealed input: {observation.ObservationId}.");
    }

    private static SourceRecord ValidateAndDetachObservation(
        SnapshotSeal seal,
        SourceObservationRow observation,
        PinnedManifest pinned)
    {
        VerifyObservationMatchesManifest(seal, observation, pinned);
        return new(
            observation.ObservationId,
            seal.SnapshotId,
            observation.SourceIdentity,
            observation.SourceRevision,
            observation.AcquisitionStatus,
            new VersionedJson(observation.MetadataJson),
            new SourceArtifact(observation.Length, observation.Sha256, observation.RawBytes),
            observation.AcquisitionError);
    }

    /// <summary>
    /// Verifies one stored observation against the pinned snapshot seal and fingerprint without constructing a detached
    /// <see cref="SourceRecord"/> or copying its <see cref="SourceObservationRow.RawBytes"/> buffer.
    /// </summary>
    private static async Task VerifySelectedObservationAsync(
        ScanContext db,
        SnapshotSeal seal,
        Guid observationId,
        PinnedManifest pinned,
        CancellationToken token)
    {
        ValidateSeal(seal, pinned);
        EphemeralFingerprintStore fingerprints = pinned.Fingerprints ??
            throw new SnapshotIntegrityException("Pinned snapshot fingerprints are unavailable.");
        if (!fingerprints.Contains(observationId))
            throw new SnapshotIntegrityException("The requested observation is not a member of the selected snapshot.");
        SourceObservationRow observation =
            await db.SourceObservations.AsNoTracking()
                .SingleOrDefaultAsync(x => x.ObservationId == observationId, token) ??
            throw new SnapshotIntegrityException($"Missing source observation {observationId}.");
        VerifyObservationMatchesManifest(seal, observation, pinned);
        observation.RawBytes = null;
    }

    /// <summary>
    /// Returns one observation after comparing the snapshot seal and the stored observation with the pinned manifest.
    /// The stored manifest text is validated in full when the manifest is pinned and again before a phase finishes.
    /// </summary>
    private static async Task<SourceRecord> ReadSelectedObservationAsync(
        ScanContext db,
        SnapshotSeal seal,
        Guid observationId,
        PinnedManifest pinned,
        CancellationToken token)
    {
        ValidateSeal(seal, pinned);
        EphemeralFingerprintStore fingerprints = pinned.Fingerprints ??
            throw new SnapshotIntegrityException("Pinned snapshot fingerprints are unavailable.");
        if (!fingerprints.Contains(observationId))
            throw new SnapshotIntegrityException("The requested observation is not a member of the selected snapshot.");
        var observation =
            await db.SourceObservations.AsNoTracking()
                .SingleOrDefaultAsync(x => x.ObservationId == observationId, token) ??
            throw new SnapshotIntegrityException($"Missing source observation {observationId}.");
        return ValidateAndDetachObservation(seal, observation, pinned);
    }

    private static Task<StreamedManifest> StreamManifestAsync(
        ScanContext db,
        SourceSnapshotRow snapshot,
        bool collectFingerprints,
        CancellationToken token) =>
        SnapshotManifest.StreamAsync(
            snapshot,
            db.SourceObservations.AsNoTracking()
                .Where(x => x.SnapshotId == snapshot.SnapshotId)
                .OrderBy(x => x.SourceIdentity)
                .AsAsyncEnumerable(),
            collectFingerprints,
            token);

    /// <summary>Validates a sealed v1 or v2 snapshot for read-only report export without sorting BLOBs in SQLite temp disk.</summary>
    private static Task<StreamedManifest> ValidateSnapshotForExportAsync(
        ScanContext db,
        SourceSnapshotRow snapshot,
        CancellationToken token) =>
        snapshot.FormatVersion == SnapshotManifest.LegacyFormatVersion
            ? SnapshotManifest.ValidateLegacyV1ForExportAsync(
                snapshot,
                db.SourceObservations.AsNoTracking()
                    .Where(x => x.SnapshotId == snapshot.SnapshotId)
                    .OrderBy(x => x.SourceIdentity)
                    .AsAsyncEnumerable(),
                token)
            : ValidateSnapshotAsync(db, snapshot, token, collectFingerprints: true);
}