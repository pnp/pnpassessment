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
        await EnsureStartupRecoveredAsync(assessmentId, token);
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
    /// Enumerates all GUID-named assessment directories under the configured store root (including directories whose
    /// database file is currently unavailable so startup recovery can fence them).
    /// </summary>
    internal IEnumerable<Guid> AssessmentDirectoriesOnDisk() =>
        !Directory.Exists(RootDirectory)
            ? []
            : Directory.EnumerateDirectories(RootDirectory)
                .Select(Path.GetFileName)
                .Select(name => Guid.TryParse(name, out Guid id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty);

    /// <summary>
    /// Enumerates existing assessment database paths under the configured store root.
    /// </summary>
    internal IEnumerable<Guid> AssessmentsOnDisk() =>
        AssessmentDirectoriesOnDisk().Where(id => File.Exists(DatabasePath(id)));

    internal enum StartupSettlementOperation
    {
        SettleRoot = 0,
        ReconcileFinishedRoot = 1,
    }

    internal sealed record StartupRecoveryFailure(
        PhaseRunRow Root,
        StartupSettlementOperation Operation,
        ScanStatus DesiredStatus,
        string? DesiredError,
        Exception Failure);

    internal sealed record StartupDiscoveryFailure(Guid AssessmentId, Exception Failure);

    internal sealed record StartupRecoveryResult(
        IReadOnlyList<StartupRecoveryFailure> FailedSettlements,
        IReadOnlyList<StartupDiscoveryFailure> FailedDiscoveries);

    /// <summary>
    /// Reads persisted root phases in creation order across local assessment databases. An assessment whose
    /// database cannot be opened or upgraded is logged and left out, and its folder is kept as it is, so the
    /// assessments that can be read stay available.
    /// </summary>
    internal async Task<IReadOnlyList<PhaseRunRow>> ListRootsAsync(CancellationToken token = default) =>
        (await ListRootsWithErrorsAsync(token, recoverPending: true)).Roots;

    internal async Task<(IReadOnlyList<PhaseRunRow> Roots, IReadOnlyList<Guid> LegacyAssessments, IReadOnlyList<StartupDiscoveryFailure> FailedDiscoveries)> ListRootsWithErrorsAsync(
        CancellationToken token = default,
        bool recoverPending = false)
    {
        List<PhaseRunRow> result = [];
        List<Guid> legacyIds = [];
        List<StartupDiscoveryFailure> failed = [];
        foreach (Guid id in AssessmentsOnDisk())
        {
            try
            {
                if (recoverPending)
                    await EnsureStartupRecoveredAsync(id, token);
                await EnsureDatabaseAsync(id, token);
                PhaseRunRow[] roots = (await GetRunsCoreAsync(id, token)).Where(x => x.ParentRunId == null).ToArray();
                if (roots.Length == 0)
                    legacyIds.Add(id);
                else
                    result.AddRange(roots);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed.Add(new StartupDiscoveryFailure(id, ex));
                Serilog.Log.Warning(ex, "Assessment {ScanId} could not be read and is left out", id);
            }
        }

        return (result.OrderBy(x => x.CreatedAtUtc).ToArray(), legacyIds, failed);
    }

    /// <summary>
    /// Atomically creates queued source and phase rows, optionally adopting an eligible historical assessment.
    /// </summary>
    internal async Task<bool> CreateCollectionAsync(
        Scan assessment,
        SourceSnapshotRow snapshot,
        PhaseRunRow root,
        PhaseRunRow? collectionChild,
        CancellationToken token,
        bool adoptLegacy = false,
        string? collectionOptionsJson = null)
    {
        // Reserve assessment ownership BEFORE WriteAsync creates assessment.db on disk so concurrent ListAsync/StatusAsync
        // late-arrival discovery can never race database creation and terminate a newly admitted pipeline.
        bool wasReconciled = reconciledAssessments.ContainsKey(snapshot.AssessmentId);
        admittingAssessments[snapshot.AssessmentId] = 1;
        reconciledAssessments[snapshot.AssessmentId] = 1;
        try
        {
            // When adopting a paused historical Classic assessment, acquire the compatibility write lease outside
            // WriteAsync so any in-flight Paused report export finishes before status transitions to Queued and
            // collection resets/overwrites compatibility tables.
            using IDisposable? compatibilityWriteLease = adoptLegacy
                ? await SqliteDatabaseCoordinator.EnterCompatibilityWriteAsync(DatabasePath(snapshot.AssessmentId), token)
                : null;
            return await WriteAsync(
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
                reconciledAssessments[snapshot.AssessmentId] = 1;
                return true;
            },
            token,
            create: !adoptLegacy);
        }
        catch
        {
            if (!wasReconciled) reconciledAssessments.TryRemove(snapshot.AssessmentId, out _);
            throw;
        }
        finally
        {
            admittingAssessments.TryRemove(snapshot.AssessmentId, out _);
        }
    }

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
                    if (run.LastError != null && run.LastError.Length > 1024)
                        run.LastError = BoundDiagnosticText(run.LastError);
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
                reconciledAssessments[assessmentId] = 1;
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
    /// Reconciles an already-sealed collection phase (e.g., resuming a pre-existing DB interrupted after sealing)
    /// without invoking the online collector against the sealed snapshot.
    /// </summary>
    internal Task<bool> CompleteSealedCollectionPhaseAsync(
        Guid assessmentId,
        Guid snapshotId,
        Guid runId,
        CancellationToken token) =>
        WriteAsync(
            assessmentId,
            async db =>
            {
                SourceSnapshotRow snapshot = await db.SourceSnapshots.SingleAsync(x => x.SnapshotId == snapshotId, token);
                PhaseRunRow run = await db.PhaseRuns.SingleAsync(x => x.RunId == runId, token);
                if (!snapshot.IsSealed || run.Kind != PhaseKind.Collection || run.SnapshotId != snapshotId)
                    throw new InvalidOperationException("Only an already-sealed collection phase can be reconciled.");
                using StreamedManifest manifest = await ValidateSnapshotAsync(db, snapshot, token, collectFingerprints: false);
                run.TotalRecords = manifest.MemberCount;
                run.CompletedRecords = manifest.MemberCount;
                run.Status = ScanStatus.Finished;
                run.EndedAtUtc ??= snapshot.SealedAtUtc ?? DateTime.UtcNow;
                run.CheckpointJson = VersionedJson.From(
                    new { stage = "Sealed", snapshotId, manifestDigest = snapshot.ManifestDigest }).Json;
                if (run.ParentRunId is Guid parentId)
                {
                    PhaseRunRow parent = await db.PhaseRuns.SingleAsync(x => x.RunId == parentId, token);
                    parent.CurrentPhase = PhaseKind.Analysis;
                    parent.CompletedRecords = 0;
                    parent.TotalRecords = manifest.MemberCount;
                    parent.CheckpointJson = run.CheckpointJson;
                }

                return true;
            },
            token);

    /// <summary>
    /// Persists root settlement, diagnostics, and unfinished child outcomes without claiming incomplete work finished.
    /// Returns the effective settled status (preserving <see cref="ScanStatus.Finished"/> when a standalone collection
    /// already durably sealed its snapshot before late cancellation arrived).
    /// </summary>
    internal async Task<ScanStatus> SettleRootAsync(
        Guid assessmentId,
        Guid rootId,
        ScanStatus status,
        string? error = null,
        CancellationToken token = default)
    {
        ScanStatus settled = await WriteAsync(
            assessmentId,
            async db =>
            {
                PhaseRunRow? root = await db.PhaseRuns.SingleAsync(x => x.RunId == rootId, token);
                List<PhaseRunRow>? children = await db.PhaseRuns.Where(x => x.ParentRunId == rootId).ToListAsync(token);
                if (root.ParentRunId != null ||
                    status is not (ScanStatus.Finished or ScanStatus.Paused or ScanStatus.Terminated))
                    throw new InvalidOperationException("Invalid pipeline settlement.");
                // Once SealAsync durably committed IsSealed = true and Finished for a standalone collection root,
                // sealing wins over late cancellation so Pause/Stop never leaves a sealed collection unrestartable.
                if (root.Kind == PhaseKind.Collection && root.Status == ScanStatus.Finished && status != ScanStatus.Finished)
                {
                    SourceSnapshotRow snapshot = await db.SourceSnapshots.AsNoTracking()
                        .SingleAsync(x => x.SnapshotId == root.SnapshotId, token);
                    if (snapshot.IsSealed)
                    {
                        db.History.Add(
                            new History
                            {
                                ScanId = assessmentId,
                                Event = Constants.EventAssessmentStatusChange,
                                EventDate = DateTime.UtcNow,
                                Message = $"Pipeline run {rootId}: {ScanStatus.Finished}",
                            });
                        await UpdateAssessmentAsync(db, assessmentId, ScanStatus.Finished, token);
                        return ScanStatus.Finished;
                    }
                }

                Guid? activeAnalysisId = PipelineRunSettings.Read(root).AnalysisRunId;
                List<PhaseRunRow> activeChildren = children
                    .Where(x => x.Kind != PhaseKind.Analysis || !activeAnalysisId.HasValue || x.RunId == activeAnalysisId.Value)
                    .ToList();
                if (status == ScanStatus.Finished && (activeChildren.Any(x => x.Status != ScanStatus.Finished) ||
                                                      root.Kind != PhaseKind.Pipeline &&
                                                      root.Status != ScanStatus.Finished))
                    throw new InvalidOperationException("Cannot finish an incomplete phase.");
                string? boundedError = error == null ? null : BoundDiagnosticText(error);
                foreach (PhaseRunRow? run in activeChildren.Append(root)
                             .Where(x => x == root || x.Status != ScanStatus.Finished))
                {
                    run.Status = status;
                    run.EndedAtUtc = DateTime.UtcNow;
                    if (boundedError != null)
                    {
                        // The settlement is counted once, on the root; a child keeps the count of its own records.
                        if (run == root) run.ErrorCount++;
                        run.LastError = boundedError;
                    }
                }

                db.History.Add(
                    new History
                    {
                        ScanId = assessmentId,
                        Event = Constants.EventAssessmentStatusChange,
                        EventDate = DateTime.UtcNow,
                        Message = $"Pipeline run {rootId}: {status}" +
                                  (boundedError == null ? "" : Environment.NewLine + boundedError),
                    });
                await UpdateAssessmentAsync(db, assessmentId, status, token);
                return status;
            },
            token);
        if (pendingLiveSettlements.TryGetValue(assessmentId, out PendingSettlement? pending) && pending.RunId == rootId)
            pendingLiveSettlements.TryRemove(assessmentId, out _);
        if (!pendingLiveSettlements.ContainsKey(assessmentId))
        {
            pendingStartupRecoveries.TryRemove(assessmentId, out _);
            reconciledAssessments[assessmentId] = 1;
        }

        return settled;
    }

    internal sealed record PendingSettlement(
        Guid RunId,
        ScanStatus DesiredStatus,
        string? DesiredError,
        bool AllowReplayWhileActive = false);

    internal static Task RetryTransientStartupAsync(Func<Task> action, CancellationToken token) =>
        RetryTransientStartupAsync(
            async () =>
            {
                await action();
                return true;
            },
            token);

    internal static async Task<T> RetryTransientStartupAsync<T>(Func<Task<T>> action, CancellationToken token)
    {
        int[] delaysMs = [50, 100, 200, 400];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await action();
            }
            catch (Exception ex) when (attempt < delaysMs.Length &&
                                       ex is not OperationCanceledException &&
                                       StorageExceptionClassifier.IsTransientSettlementFailure(ex))
            {
                await Task.Delay(delaysMs[attempt], token);
            }
        }
    }

    internal bool HasPendingStartupRecovery(Guid assessmentId) =>
        pendingStartupRecoveries.ContainsKey(assessmentId) ||
        pendingLiveSettlements.ContainsKey(assessmentId);

    /// <summary>
    /// Records an exact live execution settlement whose final commit failed transiently before removing the execution
    /// from active tracking (or after a cancellation timeout), so the next operation retries that exact status/error
    /// without stranding or rerunning work.
    /// </summary>
    internal void RegisterPendingSettlement(
        Guid assessmentId,
        Guid runId,
        ScanStatus desiredStatus,
        string? desiredError,
        bool allowReplayWhileActive = false)
    {
        pendingLiveSettlements[assessmentId] = new PendingSettlement(runId, desiredStatus, desiredError, allowReplayWhileActive);
        pendingStartupRecoveries[assessmentId] =
            new IOException($"Deferred live settlement pending for run {runId} ({desiredStatus}).");
        reconciledAssessments.TryRemove(assessmentId, out _);
    }

    private bool IsLiveOrAdmitting(Guid assessmentId, string dbPath) =>
        IsAssessmentActive?.Invoke(assessmentId) == true ||
        admittingAssessments.ContainsKey(assessmentId) ||
        SqliteDatabaseCoordinator.IsLegacyDatabaseActive(dbPath);

    /// <summary>
    /// Reconciles any assessment whose startup recovery or live settlement failed transiently—or whose database first
    /// became available after host startup—before callers read or restart it, never touching genuinely active pipeline,
    /// newly admitting, or live retained Classic executions (except explicit replayable cancellation-timeout settlements).
    /// </summary>
    internal async Task EnsureStartupRecoveredAsync(Guid assessmentId, CancellationToken token)
    {
        string dbPath = DatabasePath(assessmentId);
        bool hasReplayableTimeout = pendingLiveSettlements.TryGetValue(assessmentId, out PendingSettlement? fastLive) &&
                                    fastLive.AllowReplayWhileActive;
        if (!hasReplayableTimeout && IsLiveOrAdmitting(assessmentId, dbPath)) return;

        bool hasPending = pendingStartupRecoveries.ContainsKey(assessmentId) ||
                          pendingLiveSettlements.ContainsKey(assessmentId);
        bool isUnseenLateArrival = startupRecoveryCompleted &&
                                   !reconciledAssessments.ContainsKey(assessmentId) &&
                                   File.Exists(dbPath);
        if (!hasPending && !isUnseenLateArrival) return;

        SemaphoreSlim gate = startupRecoveryLocks.GetOrAdd(assessmentId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        try
        {
            if (pendingLiveSettlements.TryGetValue(assessmentId, out PendingSettlement? live))
            {
                if (!live.AllowReplayWhileActive && IsLiveOrAdmitting(assessmentId, dbPath))
                    return;
                await RetryTransientStartupAsync(
                    () => SettleRootAsync(assessmentId, live.RunId, live.DesiredStatus, live.DesiredError, token),
                    token);
                pendingLiveSettlements.TryRemove(assessmentId, out _);
                pendingStartupRecoveries.TryRemove(assessmentId, out _);
                reconciledAssessments[assessmentId] = 1;
                return;
            }

            if (IsLiveOrAdmitting(assessmentId, dbPath)) return;

            bool stillPending = pendingStartupRecoveries.ContainsKey(assessmentId);
            bool stillUnseen = startupRecoveryCompleted &&
                               !reconciledAssessments.ContainsKey(assessmentId) &&
                               File.Exists(dbPath);
            if (!stillPending && !stillUnseen) return;

            // Force schema migration verification for unseen/replacement databases so an earlier empty placeholder
            // can never leave a stale migrated cache entry blocking a restored pre-pipeline Classic DB.
            if (stillUnseen)
                migrated.TryRemove(assessmentId, out _);

            DiscoveryRecoveryResult recovered = await RecoverDiscoveredAssessmentStartupAsync(assessmentId, token);
            if (recovered.SettlementFailures.Count > 0)
            {
                Exception failure = recovered.SettlementFailures[0].Failure;
                pendingStartupRecoveries[assessmentId] = failure;
                throw new IOException(
                    $"Assessment {assessmentId} startup recovery has not settled yet: {failure.Message}",
                    failure);
            }

            pendingStartupRecoveries.TryRemove(assessmentId, out _);
            if (recovered.ScanFound)
                reconciledAssessments[assessmentId] = 1;
            else
                migrated.TryRemove(assessmentId, out _);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Terminates persisted active roots after an engine interruption while retaining restart checkpoints, reconciles
    /// any finished latest root whose assessment row remained non-terminal across a hard crash, retries transient
    /// storage contention with bounded backoff, and tracks reconciled vs. deferred assessments so both transient
    /// failures and late-appearing databases reconcile automatically on first access without restarting the host.
    /// </summary>
    internal async Task<StartupRecoveryResult> MarkInterruptedRunsAsync(CancellationToken token)
    {
        (IReadOnlyList<PhaseRunRow> roots, IReadOnlyList<Guid> legacyIds, IReadOnlyList<StartupDiscoveryFailure> initialFailedDiscoveries) =
            await ListRootsWithErrorsAsync(token, recoverPending: false);
        List<StartupDiscoveryFailure> failedDiscoveries = [.. initialFailedDiscoveries];

        // Also fence any GUID-named assessment directory whose database file was temporarily missing/unavailable
        // during startup, skipping incidental report-only/log-only folders that contain no SQLite sidecars.
        // Any database that reappears later in an incidental or newly mounted folder still reconciles on first access.
        foreach (Guid candidateId in AssessmentDirectoriesOnDisk())
        {
            string dbPath = DatabasePath(candidateId);
            if (!File.Exists(dbPath) && !IsIncidentalNonDatabaseDirectory(Path.GetDirectoryName(dbPath)!))
            {
                failedDiscoveries.Add(new StartupDiscoveryFailure(
                    candidateId,
                    new AssessmentStorageUnavailableException(
                        $"Assessment database '{dbPath}' was unavailable during startup recovery.",
                        dbPath)));
            }
        }

        HashSet<Guid> failedIds = [];
        // Also settle any zero-root legacy assessment whose earlier LegacyAssessmentRecovery write failed transiently
        // while PhaseRuns remained readable, registering persistent failures into failedDiscoveries for retry without restart.
        foreach (Guid legacyId in legacyIds)
        {
            if (SqliteDatabaseCoordinator.IsLegacyDatabaseActive(DatabasePath(legacyId)))
            {
                reconciledAssessments[legacyId] = 1;
                continue;
            }

            try
            {
                bool legacyScanFound = false;
                await RetryTransientStartupAsync(
                    async () =>
                    {
                        (_, _, bool found) = await Services.LegacyAssessmentRecovery.TerminateInterruptedAsync(this, legacyId, token);
                        legacyScanFound = found;
                    },
                    token);
                pendingStartupRecoveries.TryRemove(legacyId, out _);
                if (legacyScanFound)
                    reconciledAssessments[legacyId] = 1;
                else
                    migrated.TryRemove(legacyId, out _);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failedIds.Add(legacyId);
                failedDiscoveries.Add(new StartupDiscoveryFailure(legacyId, ex));
                Serilog.Log.Warning(
                    ex,
                    "Legacy assessment {ScanId} could not be settled during startup recovery and is registered for controlled recovery",
                    legacyId);
            }
        }

        List<StartupRecoveryFailure> failedStartupSettlements = await SettleInterruptedRootsCoreAsync(roots, token);
        foreach (StartupDiscoveryFailure discovery in failedDiscoveries)
        {
            failedIds.Add(discovery.AssessmentId);
            pendingStartupRecoveries[discovery.AssessmentId] = discovery.Failure;
            reconciledAssessments.TryRemove(discovery.AssessmentId, out _);
        }

        foreach (StartupRecoveryFailure settlement in failedStartupSettlements)
        {
            failedIds.Add(settlement.Root.AssessmentId);
            pendingStartupRecoveries[settlement.Root.AssessmentId] = settlement.Failure;
            reconciledAssessments.TryRemove(settlement.Root.AssessmentId, out _);
        }

        foreach (Guid seenId in roots.Select(r => r.AssessmentId).Distinct())
        {
            if (!failedIds.Contains(seenId))
            {
                pendingStartupRecoveries.TryRemove(seenId, out _);
                reconciledAssessments[seenId] = 1;
            }
        }

        startupRecoveryCompleted = true;
        return new StartupRecoveryResult(failedStartupSettlements, failedDiscoveries);
    }

    private static bool IsIncidentalNonDatabaseDirectory(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath)) return true;
            // If SQLite WAL/SHM/journal sidecars exist, an assessment DB definitely lived here and is unavailable.
            if (File.Exists(Path.Combine(directoryPath, StorageManager.DbName + "-wal")) ||
                File.Exists(Path.Combine(directoryPath, StorageManager.DbName + "-shm")) ||
                File.Exists(Path.Combine(directoryPath, StorageManager.DbName + "-journal")))
            {
                return false;
            }

            // Skip report-only/log-only GUID folders that hold only exported reports or logs and no DB artifacts,
            // while still fencing empty directories where assessment.db was moved away during startup.
            bool hasAnyEntry = false;
            foreach (string entry in Directory.EnumerateFileSystemEntries(directoryPath))
            {
                hasAnyEntry = true;
                string name = Path.GetFileName(entry);
                if (Directory.Exists(entry))
                {
                    if (!string.Equals(name, "report", StringComparison.OrdinalIgnoreCase))
                        return false;
                    continue;
                }

                string ext = Path.GetExtension(name);
                if (!ext.Equals(".csv", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".pbit", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".log", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".txt", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return hasAnyEntry;
        }
        catch
        {
            return false;
        }
    }

    internal async Task<string?> ReadSealDigestAsync(Guid assessmentId, Guid snapshotId, CancellationToken token)
    {
        if (!File.Exists(DatabasePath(assessmentId))) return null;
        using (await EnterReadAsync(assessmentId, token))
        using (ScanContext db = CreateContext(assessmentId, readOnly: true))
        {
            return await db.SourceSnapshots.AsNoTracking()
                .Where(s => s.SnapshotId == snapshotId && s.IsSealed)
                .Select(s => s.ManifestDigest)
                .SingleOrDefaultAsync(token);
        }
    }

    internal async Task<ScanStatus?> ReadAssessmentStatusAsync(Guid assessmentId, CancellationToken token)
    {
        if (!File.Exists(DatabasePath(assessmentId))) return null;
        await EnsureStartupRecoveredAsync(assessmentId, token);
        using (await EnterReadAsync(assessmentId, token))
        using (ScanContext db = CreateContext(assessmentId, readOnly: true))
        {
            return await db.Scans.AsNoTracking()
                .Where(s => s.ScanId == assessmentId)
                .Select(s => (ScanStatus?)s.Status)
                .SingleOrDefaultAsync(token);
        }
    }

    internal sealed record DiscoveryRecoveryResult(
        IReadOnlyList<StartupRecoveryFailure> SettlementFailures,
        bool IsLegacy,
        ScanStatus? EffectiveLegacyStatus,
        bool LegacyStatusChanged,
        bool ScanFound = true);

    internal async Task<DiscoveryRecoveryResult> RecoverDiscoveredAssessmentStartupAsync(
        Guid assessmentId,
        CancellationToken token)
    {
        string dbPath = DatabasePath(assessmentId);
        if (!File.Exists(dbPath))
            throw new AssessmentStorageUnavailableException($"Assessment database '{dbPath}' not found.", dbPath);
        await EnsureDatabaseAsync(assessmentId, token);
        // Revalidate eligibility AFTER any database-initialization wait so concurrent new pipeline admission or a live
        // retained Classic assessment can never be terminated after waiting behind MigrateAsync().
        if (IsLiveOrAdmitting(assessmentId, dbPath) ||
            (!pendingStartupRecoveries.ContainsKey(assessmentId) && reconciledAssessments.ContainsKey(assessmentId)))
            return new DiscoveryRecoveryResult([], IsLegacy: false, EffectiveLegacyStatus: null, LegacyStatusChanged: false, ScanFound: true);
        PhaseRunRow[] roots = (await GetRunsCoreAsync(assessmentId, token))
            .Where(x => x.ParentRunId == null)
            .OrderBy(x => x.CreatedAtUtc)
            .ToArray();
        if (roots.Length == 0)
        {
            // Legacy (non-pipeline) assessment whose startup discovery/settlement failed: perform interrupted-legacy
            // settlement under the shared SQLite gate and return its exact persisted status & mutation flag.
            (ScanStatus effectiveStatus, bool changed, bool scanFound) =
                await Services.LegacyAssessmentRecovery.TerminateInterruptedAsync(this, assessmentId, token);
            return new DiscoveryRecoveryResult([], IsLegacy: true, EffectiveLegacyStatus: effectiveStatus, LegacyStatusChanged: changed, ScanFound: scanFound);
        }

        List<StartupRecoveryFailure> failures = await SettleInterruptedRootsCoreAsync(roots, token);
        return new DiscoveryRecoveryResult(failures, IsLegacy: false, EffectiveLegacyStatus: null, LegacyStatusChanged: false, ScanFound: true);
    }

    private async Task<List<StartupRecoveryFailure>> SettleInterruptedRootsCoreAsync(
        IEnumerable<PhaseRunRow> roots,
        CancellationToken token)
    {
        Dictionary<Guid, PhaseRunRow> latestRootByAssessment = [];
        List<StartupRecoveryFailure> failedStartupSettlements = [];
        foreach (PhaseRunRow root in roots)
        {
            latestRootByAssessment[root.AssessmentId] = root;
            if (root.Status is ScanStatus.Queued or ScanStatus.Running or ScanStatus.Pausing)
            {
                const string interruptedError = "Engine stopped before settlement; resume the original run and checkpoint.";
                try
                {
                    await RetryTransientStartupAsync(
                        () => SettleRootAsync(
                            root.AssessmentId,
                            root.RunId,
                            ScanStatus.Terminated,
                            interruptedError,
                            token),
                        token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failedStartupSettlements.Add(new StartupRecoveryFailure(
                        root,
                        StartupSettlementOperation.SettleRoot,
                        ScanStatus.Terminated,
                        interruptedError,
                        ex));
                    Serilog.Log.Warning(
                        ex,
                        "Assessment {ScanId} could not be settled during startup recovery and is registered for controlled recovery",
                        root.AssessmentId);
                }
            }
        }

        foreach ((Guid assessmentId, PhaseRunRow latestRoot) in latestRootByAssessment)
        {
            if (latestRoot.Status != ScanStatus.Finished) continue;
            try
            {
                await RetryTransientStartupAsync(
                    () => ReconcileUnsettledFinishedRootAsync(assessmentId, latestRoot.RunId, token),
                    token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failedStartupSettlements.Add(new StartupRecoveryFailure(
                    latestRoot,
                    StartupSettlementOperation.ReconcileFinishedRoot,
                    ScanStatus.Terminated,
                    "Engine stopped before compatibility materialization settled; resume the original run and checkpoint.",
                    ex));
                Serilog.Log.Warning(
                    ex,
                    "Assessment {ScanId} finished-root reconciliation failed during startup recovery and is registered for controlled recovery",
                    assessmentId);
            }
        }

        return failedStartupSettlements;
    }

    internal async Task<ScanStatus> ReconcileUnsettledFinishedRootAsync(
        Guid assessmentId,
        Guid rootId,
        CancellationToken token)
    {
        using (await EnterReadAsync(assessmentId, token))
        using (ScanContext readDb = CreateContext(assessmentId, readOnly: true))
        {
            ScanStatus? scanStatus = await readDb.Scans.AsNoTracking()
                .Where(x => x.ScanId == assessmentId)
                .Select(x => (ScanStatus?)x.Status)
                .SingleOrDefaultAsync(token);
            if (scanStatus is not (ScanStatus.Queued or ScanStatus.Running or ScanStatus.Pausing))
                return scanStatus ?? ScanStatus.Finished;
        }

        return await WriteAsync(
            assessmentId,
            async db =>
            {
                Scan? scan = await db.Scans.SingleOrDefaultAsync(x => x.ScanId == assessmentId, token);
                if (scan == null || scan.Status is not (ScanStatus.Queued or ScanStatus.Running or ScanStatus.Pausing))
                    return scan?.Status ?? ScanStatus.Finished;
                PhaseRunRow? root = await db.PhaseRuns.SingleOrDefaultAsync(x => x.RunId == rootId, token);
                if (root == null || root.Status != ScanStatus.Finished)
                    return root?.Status ?? scan.Status;

                bool needsClassicMaterialization = false;
                if (root.Kind == PhaseKind.Analysis && root.ModuleKey == "classicpage")
                {
                    AnalysisRunRow? analysisRun = await db.AnalysisRuns.AsNoTracking()
                        .SingleOrDefaultAsync(x => x.AnalysisRunId == root.RunId, token);
                    needsClassicMaterialization =
                        analysisRun == null ||
                        !await HasCompletedMaterializationForRunAsync(db, assessmentId, root.RunId, analysisRun.ReportDigest, token);
                }

                if (needsClassicMaterialization)
                {
                    const string error =
                        "Engine stopped before compatibility materialization settled; resume the original run and checkpoint.";
                    root.Status = ScanStatus.Terminated;
                    root.EndedAtUtc = DateTime.UtcNow;
                    root.ErrorCount++;
                    root.LastError = error;
                    db.History.Add(
                        new History
                        {
                            ScanId = assessmentId,
                            Event = Constants.EventAssessmentStatusChange,
                            EventDate = DateTime.UtcNow,
                            Message = $"Pipeline run {root.RunId}: {ScanStatus.Terminated}{Environment.NewLine}{error}",
                        });
                    await UpdateAssessmentAsync(db, assessmentId, ScanStatus.Terminated, token);
                    return ScanStatus.Terminated;
                }
                else
                {
                    db.History.Add(
                        new History
                        {
                            ScanId = assessmentId,
                            Event = Constants.EventAssessmentStatusChange,
                            EventDate = DateTime.UtcNow,
                            Message = $"Pipeline run {root.RunId}: {ScanStatus.Finished}",
                        });
                    await UpdateAssessmentAsync(db, assessmentId, ScanStatus.Finished, token);
                    return ScanStatus.Finished;
                }
            },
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
        string? boundedLastError = phase.LastError == null ? null : BoundDiagnosticText(phase.LastError);
        int updated = await db.PhaseRuns
            .Where(x => x.RunId == id)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.CompletedRecords, phase.CompletedRecords)
                    .SetProperty(x => x.TotalRecords, phase.TotalRecords)
                    .SetProperty(x => x.ErrorCount, phase.ErrorCount)
                    .SetProperty(x => x.LastError, boundedLastError),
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
        /// Commits a batch of receipts and checkpoints in a single bound collection transaction.
        /// </summary>
        public Task CommitBatchAsync(IReadOnlyList<CollectionRecord> records, CancellationToken cancellationToken) =>
            store.CommitObservationsBatchAsync(assessmentId, snapshotId, runId, records, cancellationToken);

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
            Interlocked.Increment(ref store.journalPointReadsForTesting);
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
                bool hasMoreRows;
                using (await store.EnterReadAsync(assessmentId, cancellationToken))
                using (ScanContext db = store.CreateContext(assessmentId, readOnly: true))
                await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
                {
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
                            SnapshotManifest.ValidateContent(row);
                            CollectedObservation detached = Observation(row);
                            row.RawBytes = null;
                            batch.Add(detached);
                        }
                    }
                }

                if (batch.Count > 0) store.PrefixBatchSizesForTesting?.Enqueue(batch.Count);
                foreach (CollectedObservation item in batch) yield return item;
                if (batch.Count == 0 || !hasMoreRows) break;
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