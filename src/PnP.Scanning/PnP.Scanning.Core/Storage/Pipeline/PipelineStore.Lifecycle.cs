#nullable enable
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Orchestration;

namespace PnP.Scanning.Core.Storage.Pipeline;

/// <summary>
/// Stores assessment-scoped immutable evidence, phase state, and bound analysis results transactionally.
/// </summary>
internal sealed partial class PipelineStore
{
    /// <summary>
    /// Validates the selected sealed source and returns its fixed manifest information.
    /// </summary>
    internal async Task<SnapshotInfo> OpenSnapshotAsync(
        Guid assessmentId,
        Guid snapshotId,
        CancellationToken token = default)
    {
        using StreamedManifest manifest = await OpenManifestAsync(assessmentId, snapshotId, token, collectFingerprints: false);
        return manifest.Info(() => LoadObservationIds(assessmentId, snapshotId));
    }

    /// <summary>
    /// Applies existing migrations once per store before accessing assessment data.
    /// </summary>
    internal async Task EnsureDatabaseAsync(Guid assessmentId, CancellationToken token)
    {
        if (migrated.ContainsKey(assessmentId)) return;
        await WriteAsync(assessmentId, _ => Task.FromResult(true), token);
    }

    /// <summary>
    /// Returns the latest persisted root phase without exposing child phases as separate assessments.
    /// </summary>
    internal async Task<PhaseRunRow?> LatestRootAsync(Guid assessmentId, CancellationToken token = default) =>
        (await GetRunsAsync(assessmentId, token)).LastOrDefault(x => x.ParentRunId == null);

    /// <summary>
    /// Finishes analysis only after every pinned source member has a committed result.
    /// </summary>
    internal Task<bool> FinishResultsAsync(Guid assessmentId, Guid runId, CancellationToken token) =>
        WriteAsync(
            assessmentId,
            async db =>
            {
                PhaseRunRow? phase = await db.PhaseRuns.SingleAsync(x => x.RunId == runId, token);
                if (phase.Kind != PhaseKind.Analysis || phase.Status != ScanStatus.Running)
                    throw new InvalidOperationException("Only a running analysis can finish.");
                PinnedManifest? manifest = await AnalysisManifestAsync(db, runId, token, collectFingerprints: false);
                await VerifyAllResultsCommittedAsync(db, runId, manifest, token);
                phase.Status = ScanStatus.Finished;
                phase.EndedAtUtc = DateTime.UtcNow;
                await UpdateParentAsync(db, phase, token);
                return true;
            },
            token);

    /// <summary>
    /// Enumerates existing assessment database paths under the configured store root.
    /// </summary>
    internal IEnumerable<Guid> AssessmentsOnDisk() =>
        !Directory.Exists(RootDirectory)
            ? []
            : Directory.EnumerateDirectories(RootDirectory)
                .Select(Path.GetFileName)
                .Where(name => Guid.TryParse(name, out _))
                .Select(name => Guid.Parse(name!))
                .Where(id => File.Exists(DatabasePath(id)));

    /// <summary>
    /// Reads persisted root phases in creation order across local assessment databases. An assessment whose
    /// database cannot be opened or upgraded is logged and left out, and its folder is kept as it is, so the
    /// assessments that can be read stay available.
    /// </summary>
    internal async Task<IReadOnlyList<PhaseRunRow>> ListRootsAsync(CancellationToken token = default)
    {
        List<PhaseRunRow>? result = new List<PhaseRunRow>();
        foreach (Guid id in AssessmentsOnDisk())
        {
            try
            {
                await EnsureDatabaseAsync(id, token);
                result.AddRange((await GetRunsAsync(id, token)).Where(x => x.ParentRunId == null));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Serilog.Log.Warning(ex, "Assessment {ScanId} could not be read and is left out", id);
            }
        }

        return result.OrderBy(x => x.CreatedAtUtc).ToArray();
    }

    /// <summary>
    /// Atomically creates queued source and phase rows, optionally adopting an eligible historical assessment.
    /// </summary>
    internal Task<bool> CreateCollectionAsync(
        Scan assessment,
        SourceSnapshotRow snapshot,
        PhaseRunRow root,
        PhaseRunRow? collectionChild,
        CancellationToken token,
        bool adoptLegacy = false,
        string? collectionOptionsJson = null) =>
        WriteAsync(
            snapshot.AssessmentId,
            async db =>
            {
                if (collectionChild == null)
                {
                    if (root.Kind != PhaseKind.Collection) throw new ArgumentException("Collection root is required.");
                    ValidatePhase(root, snapshot);
                }
                else
                {
                    ValidatePhase(collectionChild, snapshot);
                    if (root.Kind != PhaseKind.Pipeline || root.CurrentPhase != PhaseKind.Collection ||
                        root.RunId == Guid.Empty || root.AssessmentId != assessment.ScanId ||
                        root.AssessmentId != snapshot.AssessmentId || root.SnapshotId != snapshot.SnapshotId ||
                        root.ModuleKey != snapshot.ModuleKey || root.InputVersion != snapshot.InputVersion ||
                        collectionChild.ParentRunId != root.RunId || collectionChild.Kind != PhaseKind.Collection)
                        throw new ArgumentException("Pipeline phases must share the selected assessment and snapshot.");
                }

                if (assessment.ScanId != snapshot.AssessmentId || snapshot.IsSealed || snapshot.SealedAtUtc != null ||
                    snapshot.ManifestJson != null || snapshot.ManifestDigest != null ||
                    snapshot.MemberIdsJson != null || root.Status != ScanStatus.Queued || root.ParentRunId != null ||
                    root.CompletedRecords != 0 || collectionChild is { Status: not ScanStatus.Queued })
                    throw new ArgumentException("New collection requires an unsealed input and queued phases.");
                SnapshotManifest.ValidateHeader(snapshot);
                _ = PipelineRunSettings.Read(root);
                if (adoptLegacy)
                {
                    Scan? previous = await db.Scans.SingleAsync(x => x.ScanId == assessment.ScanId, token);
                    if (previous.Status is not (ScanStatus.Paused or ScanStatus.Terminated) ||
                        await db.PhaseRuns.AnyAsync(x => x.AssessmentId == assessment.ScanId, token))
                        throw new InvalidOperationException(
                            "Historical Classic assessment cannot be adopted in its current state.");
                    previous.Status = ScanStatus.Queued;
                    previous.EndDate = default;
                    await db.Properties.Where(x => x.ScanId == assessment.ScanId).ExecuteDeleteAsync(token);
                    db.History.Add(
                        new History
                        {
                            ScanId = assessment.ScanId,
                            EventDate = DateTime.UtcNow,
                            Event = Constants.EventAssessmentStatusChange,
                            Message =
                                "Restart is acquiring a versioned source snapshot using the current Classic implementation.",
                        });
                }
                else
                    db.Scans.Add(assessment);

                System.Text.Json.JsonElement scope = new VersionedJson(snapshot.ScopeJson).Value;
                if (scope.ValueKind == System.Text.Json.JsonValueKind.Object && scope.TryGetProperty(
                        "properties",
                        out System.Text.Json.JsonElement properties))
                    foreach (System.Text.Json.JsonElement property in properties.EnumerateArray())
                        db.Properties.Add(
                            new Property
                            {
                                ScanId = assessment.ScanId,
                                Name = property.GetProperty("Property").GetString(),
                                Type = property.GetProperty("Type").GetString(),
                                Value = property.GetProperty("Value").GetString(),
                            });
                if (collectionOptionsJson != null)
                {
                    db.Properties.Add(
                        new Property
                        {
                            ScanId = assessment.ScanId,
                            Name = CollectionOptionsProperty(root.RunId),
                            Type = "System.String",
                            Value = collectionOptionsJson,
                        });
                }

                db.SourceSnapshots.Add(snapshot);
                db.PhaseRuns.Add(root);
                if (collectionChild != null) db.PhaseRuns.Add(collectionChild);
                return true;
            },
            token,
            create: true);

    private static string CollectionOptionsProperty(Guid rootRunId) => $"PipelineCollectionOptions:{rootRunId:D}";

    /// <summary>Reads saved collection options stored transactionally off PhaseRuns (excluded from telemetry and properties.csv).</summary>
    internal async Task<string?> ReadCollectionOptionsAsync(Guid assessmentId, Guid rootRunId, CancellationToken token)
    {
        string propName = CollectionOptionsProperty(rootRunId);
        using ScanContext db = CreateContext(assessmentId, readOnly: true);
        return await db.Properties.AsNoTracking()
            .Where(x => x.ScanId == assessmentId && x.Name == propName)
            .Select(x => x.Value)
            .SingleOrDefaultAsync(token);
    }

    /// <summary>
    /// Starts only the queued phase belonging to the selected root and updates assessment status.
    /// </summary>
    internal Task<bool> SetRunningAsync(Guid assessmentId, Guid rootId, Guid phaseId, CancellationToken token) =>
        WriteAsync(
            assessmentId,
            async db =>
            {
                PhaseRunRow? root = await db.PhaseRuns.SingleAsync(x => x.RunId == rootId, token);
                PhaseRunRow? phase = rootId == phaseId
                    ? root
                    : await db.PhaseRuns.SingleAsync(x => x.RunId == phaseId, token);
                if (phaseId != rootId && phase.ParentRunId != rootId ||
                    root.Status is not (ScanStatus.Queued or ScanStatus.Running) || phase.Status != ScanStatus.Queued)
                    throw new InvalidOperationException("Only a queued phase of the selected root can start.");
                root.Status = phase.Status = ScanStatus.Running;
                root.CurrentPhase = phase.Kind;
                root.StartedAtUtc ??= DateTime.UtcNow;
                phase.StartedAtUtc ??= DateTime.UtcNow;
                root.EndedAtUtc = phase.EndedAtUtc = null;
                await UpdateAssessmentAsync(db, assessmentId, ScanStatus.Running, token);
                return true;
            },
            token);

    /// <summary>
    /// Validates the sealed checkpoint and creates or reuses the reserved analysis child.
    /// </summary>
    internal Task<PhaseRunRow> PrepareAnalysisChildAsync(PhaseRunRow root, CancellationToken token) =>
        WriteAsync(
            root.AssessmentId,
            async db =>
            {
                if (root.Kind == PhaseKind.Analysis)
                    return await db.PhaseRuns.SingleAsync(x => x.RunId == root.RunId, token);
                PipelineRunSettings? settings = PipelineRunSettings.Read(root);
                Guid id = settings.AnalysisRunId ??
                          throw new InvalidOperationException("Pipeline analysis identity is absent.");
                PhaseRunRow? existing = await db.PhaseRuns.SingleOrDefaultAsync(x => x.RunId == id, token);
                if (existing != null) return existing;
                SourceSnapshotRow? snapshot = await db.SourceSnapshots.SingleAsync(
                    x => x.SnapshotId == root.SnapshotId,
                    token);
                StreamedManifest manifest = await ValidateSnapshotAsync(db, snapshot, token, collectFingerprints: false);
                PhaseRunRow? savedRoot = await db.PhaseRuns.SingleAsync(x => x.RunId == root.RunId, token);
                if (savedRoot.CurrentPhase != PhaseKind.Analysis || savedRoot.CheckpointJson == null ||
                    new VersionedJson(savedRoot.CheckpointJson).Value.GetProperty("manifestDigest").GetString() !=
                    snapshot.ManifestDigest)
                    throw new SnapshotIntegrityException("Sealed collection differs from the pipeline checkpoint.");
                DateTime maxExisting = await db.PhaseRuns.AsNoTracking()
                    .Where(x => x.AssessmentId == root.AssessmentId)
                    .Select(x => (DateTime?)x.CreatedAtUtc)
                    .MaxAsync(token) ?? DateTime.MinValue;
                DateTime createdAt = DateTime.UtcNow;
                if (createdAt <= maxExisting)
                    createdAt = maxExisting.AddTicks(1);
                PhaseRunRow? child = new PhaseRunRow
                {
                    RunId = id,
                    ParentRunId = root.RunId,
                    AssessmentId = root.AssessmentId,
                    Kind = PhaseKind.Analysis,
                    CurrentPhase = PhaseKind.Analysis,
                    Status = ScanStatus.Queued,
                    ModuleKey = root.ModuleKey,
                    InputVersion = root.InputVersion,
                    SnapshotId = root.SnapshotId,
                    RuleVersion = root.RuleVersion,
                    ParametersJson = (settings with { CollectionOptionsJson = null }).Serialize(),
                    TotalRecords = manifest.MemberCount,
                    CreatedAtUtc = createdAt,
                };
                db.PhaseRuns.Add(child);
                db.AnalysisRuns.Add(
                    new()
                    {
                        AnalysisRunId = id,
                        SnapshotId = root.SnapshotId,
                        ModuleKey = root.ModuleKey,
                        RuleVersion =
                            root.RuleVersion ?? throw new InvalidOperationException("Analysis rule is not pinned."),
                        ParametersJson = settings.AnalysisParametersJson,
                        ManifestDigest = snapshot.ManifestDigest!,
                        CreatedAtUtc = child.CreatedAtUtc,
                    });
                return child;
            },
            token);

    /// <summary>
    /// Returns true if the given snapshot has already been durably sealed.
    /// </summary>
    internal async Task<bool> IsSnapshotSealedAsync(Guid assessmentId, Guid snapshotId, CancellationToken token = default)
    {
        using (await EnterReadAsync(assessmentId, token))
        using (ScanContext db = CreateContext(assessmentId, readOnly: true))
        {
            SourceSnapshotRow? snapshot = await db.SourceSnapshots.AsNoTracking()
                .SingleOrDefaultAsync(x => x.SnapshotId == snapshotId && x.AssessmentId == assessmentId, token);
            return snapshot?.IsSealed == true;
        }
    }

    /// <summary>
    /// Queues only paused or terminated roots while preserving fixed input and committed phase progress, returning the
    /// committed root row so the caller can launch it without a second cancellable database read.
    /// </summary>
    internal Task<PhaseRunRow> QueueRestartAsync(
        Guid assessmentId,
        Guid rootId,
        int threads,
        CancellationToken token,
        string? upgradeRuleVersion = null) =>
        WriteAsync(
            assessmentId,
            async db =>
            {
                PhaseRunRow? root = await db.PhaseRuns.SingleAsync(x => x.RunId == rootId, token);
                if (root.ParentRunId != null || root.Status is not (ScanStatus.Paused or ScanStatus.Terminated))
                    throw new InvalidOperationException("Only a paused or terminated root can resume.");
                SourceSnapshotRow snapshot = await db.SourceSnapshots.AsNoTracking()
                    .SingleAsync(x => x.SnapshotId == root.SnapshotId, token);
                SnapshotManifest.ValidateHeader(snapshot);
                List<PhaseRunRow>? runs = await db.PhaseRuns.Where(x => x.RunId == rootId || x.ParentRunId == rootId)
                    .ToListAsync(token);
                // Migrate any legacy inline CollectionOptionsJson from prior builds transactionally into Properties
                // (excluded from telemetry and properties.csv) so resumed PhaseRuns progress updates stay O(1) bytes.
                string propName = CollectionOptionsProperty(rootId);
                bool hasProperty = await db.Properties.AsNoTracking()
                    .AnyAsync(p => p.ScanId == assessmentId && p.Name == propName, token);
                foreach (PhaseRunRow run in runs)
                {
                    PipelineRunSettings settings = PipelineRunSettings.Read(run);
                    if (settings.CollectionOptionsJson != null)
                    {
                        if (!hasProperty)
                        {
                            db.Properties.Add(new Property
                            {
                                ScanId = assessmentId,
                                Name = propName,
                                Type = "System.String",
                                Value = settings.CollectionOptionsJson,
                            });
                            hasProperty = true;
                        }

                        run.ParametersJson = (settings with { CollectionOptionsJson = null }).Serialize();
                    }
                }

                if (upgradeRuleVersion != null)
                {
                    if (root.Kind != PhaseKind.Pipeline)
                        throw new InvalidOperationException(
                            "In-place rule version upgrade on restart is only valid for combined pipeline roots.");
                    if (snapshot.IsSealed)
                    {
                        // Validate the original sealed collection-to-analysis checkpoint binding BEFORE mutating
                        // root or retiring prior analysis state so tampered/inconsistent DBs fail closed unchanged.
                        if (root.CurrentPhase != PhaseKind.Analysis ||
                            root.CheckpointJson == null ||
                            !new VersionedJson(root.CheckpointJson).Value.TryGetProperty("manifestDigest", out System.Text.Json.JsonElement digestEl) ||
                            digestEl.ValueKind != System.Text.Json.JsonValueKind.String ||
                            digestEl.GetString() != snapshot.ManifestDigest)
                            throw new SnapshotIntegrityException(
                                "Sealed collection differs from the pipeline checkpoint.");

                        // Leave any prior pre-upgrade analysis child terminated (never resumed or mixed) and reserve a
                        // fresh AnalysisRunId on the exact same Pipeline root so PrepareAnalysisChildAsync executes a
                        // clean new-rule pass while preserving the single root listing, collection issue counts, durable
                        // completion notification, and crash-safe post-analysis materialization recovery.
                        foreach (PhaseRunRow priorAnalysis in runs.Where(
                                     x => x.ParentRunId == rootId && x.Kind == PhaseKind.Analysis))
                        {
                            if (priorAnalysis.Status is ScanStatus.Queued or ScanStatus.Running or ScanStatus.Pausing or ScanStatus.Paused)
                            {
                                priorAnalysis.Status = ScanStatus.Terminated;
                                priorAnalysis.EndedAtUtc ??= DateTime.UtcNow;
                            }
                        }

                        PipelineRunSettings current = PipelineRunSettings.Read(root);
                        int effectiveThreads = threads > 0 ? threads : current.Threads;
                        root.RuleVersion = upgradeRuleVersion;
                        root.ParametersJson = (current with
                        {
                            AnalysisRunId = Guid.NewGuid(),
                            Threads = effectiveThreads,
                            CollectionOptionsJson = null,
                        }).Serialize();
                        root.CompletedRecords = 0;
                        root.TotalRecords = 0;
                        root.ErrorCount = 0;
                        root.LastError = null;
                        root.Status = ScanStatus.Queued;
                        root.EndedAtUtc = null;
                        await UpdateAssessmentAsync(db, assessmentId, ScanStatus.Queued, token);
                        return root;
                    }

                    if (root.CurrentPhase != PhaseKind.Collection ||
                        await db.AnalysisRuns.AsNoTracking().AnyAsync(x => x.SnapshotId == root.SnapshotId, token))
                        throw new InvalidOperationException(
                            "Rule version upgrade before snapshot sealing requires collection phase with no analysis runs.");
                    root.RuleVersion = upgradeRuleVersion;
                }

                Guid? activeAnalysisId = PipelineRunSettings.Read(root).AnalysisRunId;
                foreach (PhaseRunRow? run in runs.Where(x =>
                             x.Status != ScanStatus.Finished &&
                             (x.ParentRunId == null ||
                              x.Kind != PhaseKind.Analysis ||
                              !activeAnalysisId.HasValue ||
                              x.RunId == activeAnalysisId.Value)))
                {
                    run.Status = ScanStatus.Queued;
                    run.EndedAtUtc = null;
                    if (threads > 0)
                        run.ParametersJson = (PipelineRunSettings.Read(run) with { Threads = threads, CollectionOptionsJson = null }).Serialize();
                }

                await UpdateAssessmentAsync(db, assessmentId, ScanStatus.Queued, token);
                return root;
            },
            token);

    /// <summary>
    /// Marks active root and child phases pausing without altering finished children.
    /// </summary>
    internal Task<bool> SetPausingAsync(Guid assessmentId, Guid rootId, CancellationToken token) =>
        WriteAsync(
            assessmentId,
            async db =>
            {
                List<PhaseRunRow>? runs = await db.PhaseRuns.Where(x => x.RunId == rootId || x.ParentRunId == rootId)
                    .ToListAsync(token);
                foreach (PhaseRunRow? run in runs.Where(x => x.Status is ScanStatus.Queued or ScanStatus.Running))
                    run.Status = ScanStatus.Pausing;
                await UpdateAssessmentAsync(db, assessmentId, ScanStatus.Pausing, token);
                return true;
            },
            token);

    /// <summary>
    /// Persists root settlement, diagnostics, and unfinished child outcomes without claiming incomplete work finished.
    /// </summary>
    internal Task<bool> SettleRootAsync(
        Guid assessmentId,
        Guid rootId,
        ScanStatus status,
        string? error = null,
        CancellationToken token = default) =>
        WriteAsync(
            assessmentId,
            async db =>
            {
                PhaseRunRow? root = await db.PhaseRuns.SingleAsync(x => x.RunId == rootId, token);
                List<PhaseRunRow>? children = await db.PhaseRuns.Where(x => x.ParentRunId == rootId).ToListAsync(token);
                if (root.ParentRunId != null ||
                    status is not (ScanStatus.Finished or ScanStatus.Paused or ScanStatus.Terminated))
                    throw new InvalidOperationException("Invalid pipeline settlement.");
                Guid? activeAnalysisId = PipelineRunSettings.Read(root).AnalysisRunId;
                List<PhaseRunRow> activeChildren = children
                    .Where(x => x.Kind != PhaseKind.Analysis || !activeAnalysisId.HasValue || x.RunId == activeAnalysisId.Value)
                    .ToList();
                if (status == ScanStatus.Finished && (activeChildren.Any(x => x.Status != ScanStatus.Finished) ||
                                                      root.Kind != PhaseKind.Pipeline &&
                                                      root.Status != ScanStatus.Finished))
                    throw new InvalidOperationException("Cannot finish an incomplete phase.");
                foreach (PhaseRunRow? run in activeChildren.Append(root)
                             .Where(x => x == root || x.Status != ScanStatus.Finished))
                {
                    run.Status = status;
                    run.EndedAtUtc = DateTime.UtcNow;
                    if (error != null)
                    {
                        // The settlement is counted once, on the root; a child keeps the count of its own records.
                        if (run == root) run.ErrorCount++;
                        run.LastError = error;
                    }
                }

                db.History.Add(
                    new History
                    {
                        ScanId = assessmentId,
                        Event = Constants.EventAssessmentStatusChange,
                        EventDate = DateTime.UtcNow,
                        Message = $"Pipeline run {rootId}: {status}" +
                                  (error == null ? "" : Environment.NewLine + error),
                    });
                await UpdateAssessmentAsync(db, assessmentId, status, token);
                return true;
            },
            token);

    /// <summary>
    /// Terminates persisted active roots after an engine interruption while retaining restart checkpoints.
    /// </summary>
    internal async Task MarkInterruptedRunsAsync(CancellationToken token)
    {
        foreach (PhaseRunRow? root in await ListRootsAsync(token))
            if (root.Status is ScanStatus.Queued or ScanStatus.Running or ScanStatus.Pausing)
                await SettleRootAsync(
                    root.AssessmentId,
                    root.RunId,
                    ScanStatus.Terminated,
                    "Engine stopped before settlement; resume the original run and checkpoint.",
                    token);
    }

    /// <summary>
    /// Mirrors phase lifecycle status and settlement time into the existing assessment row.
    /// </summary>
    private static async Task UpdateAssessmentAsync(ScanContext db, Guid id, ScanStatus status, CancellationToken token)
    {
        Scan? scan = await db.Scans.SingleAsync(x => x.ScanId == id, token);
        scan.Status = status;
        scan.EndDate = status is ScanStatus.Finished or ScanStatus.Paused or ScanStatus.Terminated
            ? DateTime.UtcNow
            : default;
    }

    /// <summary>
    /// Copies active child progress and diagnostics onto its combined root via a direct SQL UPDATE without loading
    /// the parent row's ParametersJson (which may contain a large inline SitesList).
    /// </summary>
    private static async Task UpdateParentAsync(ScanContext db, PhaseRunRow phase, CancellationToken token)
    {
        if (phase.ParentRunId is not Guid id) return;
        int updated = await db.PhaseRuns
            .Where(x => x.RunId == id)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.CompletedRecords, phase.CompletedRecords)
                    .SetProperty(x => x.TotalRecords, phase.TotalRecords)
                    .SetProperty(x => x.ErrorCount, phase.ErrorCount)
                    .SetProperty(x => x.LastError, phase.LastError),
                token);
        if (updated != 1)
            throw new InvalidOperationException($"Missing parent phase run {id}.");
    }

    /// <summary>
    /// Returns a receipt capability bound to one assessment, snapshot, and collection run.
    /// </summary>
    internal ICollectionJournal CollectionJournal(Guid assessmentId, Guid snapshotId, Guid runId) =>
        new CollectionJournalCapability(this, assessmentId, snapshotId, runId);

    /// <summary>
    /// Restricts receipt writes and replay reads to one assessment, snapshot, and collection run.
    /// </summary>
    private sealed class CollectionJournalCapability(
        PipelineStore store,
        Guid assessmentId,
        Guid snapshotId,
        Guid runId) : ICollectionJournal
    {
        /// <summary>
        /// Commits a receipt and checkpoint through the bound collection transaction.
        /// </summary>
        public Task CommitAsync(CollectionRecord record, CancellationToken cancellationToken) =>
            store.CommitObservationAsync(assessmentId, snapshotId, runId, record, cancellationToken);

        /// <summary>
        /// Returns bound committed receipts with optional BLOB omission for restart indexing.
        /// </summary>
        public async Task<IReadOnlyList<CollectedObservation>> ReadCommittedAsync(
            CancellationToken cancellationToken,
            bool metadataOnly = false)
        {
            using IDisposable readLease = await store.EnterReadAsync(assessmentId, cancellationToken);
            using ScanContext? db = store.CreateContext(assessmentId, readOnly: true);
            IQueryable<SourceObservationRow>? query = db.SourceObservations.AsNoTracking()
                .Where(x => x.SnapshotId == snapshotId);
            if (metadataOnly)
                query = query.Select(x => new SourceObservationRow
                {
                    ObservationId = x.ObservationId,
                    SourceIdentity = x.SourceIdentity,
                    SourceRevision = x.SourceRevision,
                    AcquisitionStatus = x.AcquisitionStatus,
                    AcquisitionError = x.AcquisitionError,
                    MetadataJson = x.MetadataJson,
                });
            List<SourceObservationRow>?
                rows = await query.OrderBy(x => x.SourceIdentity).ToListAsync(cancellationToken);
            return rows.Select(row =>
                {
                    if (!metadataOnly) SnapshotManifest.ValidateContent(row);
                    return Observation(row);
                })
                .ToArray();
        }

        /// <summary>
        /// Validates and returns one detached receipt belonging to the bound snapshot.
        /// </summary>
        public async Task<CollectedObservation> ReadAsync(Guid observationId, CancellationToken cancellationToken)
        {
            using IDisposable readLease = await store.EnterReadAsync(assessmentId, cancellationToken);
            using ScanContext? db = store.CreateContext(assessmentId, readOnly: true);
            SourceObservationRow? row = await db.SourceObservations.AsNoTracking()
                .SingleAsync(x => x.SnapshotId == snapshotId && x.ObservationId == observationId, cancellationToken);
            SnapshotManifest.ValidateContent(row);
            return Observation(row);
        }

        public async Task<bool> ContainsIdentityAsync(string sourceIdentity, CancellationToken cancellationToken)
        {
            using IDisposable readLease = await store.EnterReadAsync(assessmentId, cancellationToken);
            using ScanContext db = store.CreateContext(assessmentId, readOnly: true);
            return await db.SourceObservations.AsNoTracking()
                .AnyAsync(x => x.SnapshotId == snapshotId && x.SourceIdentity == sourceIdentity, cancellationToken);
        }

        public async Task<CollectedObservation?> TryReadByIdentityAsync(
            string sourceIdentity,
            CancellationToken cancellationToken)
        {
            using IDisposable readLease = await store.EnterReadAsync(assessmentId, cancellationToken);
            using ScanContext db = store.CreateContext(assessmentId, readOnly: true);
            SourceObservationRow? row = await db.SourceObservations.AsNoTracking()
                .SingleOrDefaultAsync(
                    x => x.SnapshotId == snapshotId && x.SourceIdentity == sourceIdentity,
                    cancellationToken);
            if (row == null) return null;
            SnapshotManifest.ValidateContent(row);
            return Observation(row);
        }

        public async IAsyncEnumerable<CollectedObservation> ReadByPrefixAsync(
            string identityPrefix,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            string upper = NextPrefix(identityPrefix);
            const int maxBatchRows = 32;
            const long maxBatchBytes = 4L * 1024 * 1024;
            string? afterIdentity = null;
            while (true)
            {
                List<CollectedObservation> batch = new();
                int candidateCount;
                bool stoppedEarlyByBytes;
                using (await store.EnterReadAsync(assessmentId, cancellationToken))
                using (ScanContext db = store.CreateContext(assessmentId, readOnly: true))
                await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
                {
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
                            SnapshotManifest.ValidateContent(row);
                            CollectedObservation detached = Observation(row);
                            row.RawBytes = null;
                            batch.Add(detached);
                        }
                    }
                }

                if (batch.Count > 0) store.PrefixBatchSizesForTesting?.Enqueue(batch.Count);
                foreach (CollectedObservation item in batch) yield return item;
                if (batch.Count == 0 || (!stoppedEarlyByBytes && candidateCount < maxBatchRows)) break;
                afterIdentity = batch[^1].SourceIdentity;
            }
        }

        public async IAsyncEnumerable<ObservationHeader> StreamHeadersAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            const int batchSize = 512;
            string? afterIdentity = null;
            while (true)
            {
                ObservationHeader[] batch;
                using (await store.EnterReadAsync(assessmentId, cancellationToken))
                using (ScanContext db = store.CreateContext(assessmentId, readOnly: true))
                {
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
                        batch[i] = new(
                            row.ObservationId,
                            row.SourceIdentity,
                            row.AcquisitionStatus,
                            CollectionJson.TryKind(row.MetadataJson));
                    }
                }

                foreach (ObservationHeader header in batch) yield return header;
                if (batch.Length < batchSize) break;
                afterIdentity = batch[^1].SourceIdentity;
            }
        }

        /// <summary>
        /// Copies stored metadata and original bytes into a detached collection observation.
        /// </summary>
        private static CollectedObservation Observation(SourceObservationRow row) =>
            new(
                row.ObservationId,
                row.SourceIdentity,
                row.SourceRevision,
                row.AcquisitionStatus,
                new VersionedJson(row.MetadataJson),
                row.RawBytes?.ToArray(),
                row.AcquisitionError);
    }
}