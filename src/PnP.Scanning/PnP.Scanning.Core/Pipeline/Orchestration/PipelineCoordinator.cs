using PnP.Scanning.Core.ClassicPages;
using PnP.Scanning.Core.ClassicPages.Contracts.Module;
#nullable enable
using System.Collections.Concurrent;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Pipeline.Analysis.Module;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;

namespace PnP.Scanning.Core.Pipeline.Orchestration;

/// <summary>
/// Schedules internal collection and offline-analysis phases behind the existing public lifecycle.
/// </summary>
internal sealed class PipelineCoordinator : IHostedService
{
    private readonly PipelineStore store;
    private readonly ModuleRegistry registry;
    private readonly ICollectionEnvironment collectionEnvironment;
    private readonly SemaphoreSlim scheduling = new(1, 1);
    private readonly ConcurrentDictionary<Guid, ActiveExecution> active = new();
    private readonly object lifecycle = new();
    private volatile bool stopping;

    public PipelineCoordinator(
        PipelineStore store,
        ModuleRegistry registry,
        ICollectionEnvironment collectionEnvironment)
    {
        this.store = store;
        this.registry = registry;
        this.collectionEnvironment = collectionEnvironment;
        store.IsAssessmentActive = IsActive;
    }

    internal int ActiveCount => active.Count;

    /// <summary>
    /// The time a stop or pause request waits for the active module to settle before the run is terminated.
    /// </summary>
    internal TimeSpan SettlementTimeout { get; init; } = TimeSpan.FromSeconds(30);

    internal Func<Task, TimeSpan, CancellationToken, Task>? WaitForSettlementForTesting { get; set; }

    /// <summary>
    /// Called with the assessment id once a run that collected and analyzed has settled as finished. The run is
    /// complete before the call, and a failure of the call is logged and leaves the run finished.
    /// </summary>
    internal Func<Guid, Task>? AssessmentFinished { get; set; }

    /// <summary>
    /// Checks whether the assessment currently owns an in-memory phase execution.
    /// </summary>
    internal bool IsActive(Guid assessmentId) => active.ContainsKey(assessmentId);

    /// <summary>
    /// Serializes retained assessment admission with pipeline capacity checks.
    /// </summary>
    internal async Task<T> AdmitLegacyAsync<T>(Func<Task<T>> action)
    {
        await scheduling.WaitAsync();
        try
        {
            CheckCapacity();
            return await action();
        }
        finally
        {
            scheduling.Release();
        }
    }

    /// <summary>
    /// Marks persisted unfinished pipeline runs interrupted before accepting work, retaining any transient failures for
    /// deferred reconciliation on first access so assessments never stay permanently stuck.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        PipelineStore.StartupRecoveryResult recovery = await store.MarkInterruptedRunsAsync(cancellationToken);
        if (recovery.FailedSettlements.Count > 0 || recovery.FailedDiscoveries.Count > 0)
        {
            Serilog.Log.Warning(
                "Startup recovery deferred {SettlementFailures} interrupted root settlement(s) and {DiscoveryFailures} discovery failure(s) for on-demand reconciliation",
                recovery.FailedSettlements.Count,
                recovery.FailedDiscoveries.Count);
        }
    }

    /// <summary>
    /// Stops admission, cancels active phases, and waits for durable settlement. A run whose module does not settle
    /// in time is stored as terminated and logged, and the stop continues with the next active run.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        ActiveExecution[] executions;
        lock (lifecycle)
        {
            stopping = true;
            executions = active.Values.ToArray();
        }

        foreach (ActiveExecution? execution in executions)
        {
            try
            {
                await RequestStopAsync(execution, ScanStatus.Terminated, cancellationToken);
            }
            catch (TimeoutException ex)
            {
                Serilog.Log.Warning(
                    ex,
                    "Pipeline run {RunId} did not settle in time and is stored as terminated",
                    execution.Root.RunId);
            }
        }
    }

    /// <summary>
    /// Queues internal collection without selecting or constructing an analyzer.
    /// </summary>
    internal Task<PhaseReply> CollectAsync(CollectRequest request, CancellationToken token = default) =>
        QueueCollectionAsync(request, null, null, token);

    /// <summary>
    /// Queues internal collection followed by the pinned offline-analysis rule.
    /// </summary>
    internal Task<PhaseReply> StartPipelineAsync(StartPipelineRequest request, CancellationToken token = default) =>
        QueueCollectionAsync(
            request.Collection ?? throw new ArgumentException("A collection request is required."),
            request.RuleVersion,
            ParseParameters(request.AnalysisParametersJson),
            token);

    /// <summary>
    /// Validates registrations before acquisition, persists fixed scope and run identities, and launches collection.
    /// </summary>
    private async Task<PhaseReply> QueueCollectionAsync(
        CollectRequest request,
        string? ruleVersion,
        VersionedJson? analysisParameters,
        CancellationToken token,
        Guid? existingAssessment = null)
    {
        // Metadata validation occurs before database creation, factories, credentials or online services.
        CollectionRegistration? collector = registry.GetCollector(request.Module);
        VersionedJson? parameters = ParseParameters(request.ParametersJson);
        collector.ValidateParameters?.Invoke(parameters);
        AnalysisRegistration? analyzer = analysisParameters == null
            ? null
            : registry.GetAnalyzer(request.Module, ruleVersion, collector.InputVersion);
        if (analyzer?.PinParameters != null) analysisParameters = analyzer.PinParameters(analysisParameters!);
        analyzer?.ValidateParameters?.Invoke(analysisParameters!);
        StartRequest? options = request.CollectionOptions?.Clone() ??
                                throw new ArgumentException("Collection options are required.");
        collector.ValidateOptions?.Invoke(options);
        ValidateThreads(options.Threads);

        await scheduling.WaitAsync(token);
        try
        {
            CheckCapacity(existingAssessment);
            Guid assessmentId = existingAssessment ?? Guid.NewGuid();
            Guid snapshotId = Guid.NewGuid();
            Guid rootId = Guid.NewGuid();
            Guid? analysisId = analyzer == null ? (Guid?)null : Guid.NewGuid();
            StartRequest? protectedOptions = collectionEnvironment.Protect(options);
            PhaseRunRow? root = NewRun(
                assessmentId,
                rootId,
                snapshotId,
                collector.ModuleKey,
                collector.InputVersion,
                analyzer == null ? PhaseKind.Collection : PhaseKind.Pipeline,
                options.Threads,
                parameters,
                analysisParameters);
            root.CurrentPhase = PhaseKind.Collection;
            root.RuleVersion = analyzer?.RuleVersion;
            // Store CollectionOptionsJson in Properties (never updated by per-observation progress writes) so
            // PhaseRuns.ParametersJson stays O(1) bytes even when --siteslist contains thousands of URLs.
            string collectionOptionsJson = JsonFormatter.Default.Format(protectedOptions);
            root.ParametersJson = (PipelineRunSettings.Read(root) with
            {
                AnalysisRunId = analysisId, CollectionOptionsJson = null,
            }).Serialize();
            PhaseRunRow? child = null;
            if (analyzer != null)
            {
                child = NewRun(
                    assessmentId,
                    Guid.NewGuid(),
                    snapshotId,
                    collector.ModuleKey,
                    collector.InputVersion,
                    PhaseKind.Collection,
                    options.Threads,
                    parameters,
                    analysisParameters);
                child.ParentRunId = rootId;
            }

            // Bound large inline --siteslist values to a SHA-256 digest in ScopeJson so per-observation seal reads stay O(1) bytes.
            string? scopeSitesList = options.SitesList is { Length: > 256 } inlineSites
                ? "sha256:" + SnapshotManifest.Digest(inlineSites)
                : options.SitesList;
            VersionedJson? scope = VersionedJson.From(
                new
                {
                    options.Tenant,
                    options.Environment,
                    SitesList = scopeSitesList,
                    options.SitesFile,
                    options.AdminCenterUrl,
                    options.MySiteHostUrl,
                    properties =
                        options.Properties.OrderBy(x => x.Property)
                            .Select(x => new { x.Property, x.Type, x.Value })
                            .ToArray(),
                    moduleParameters = parameters.Value,
                });
            await store.CreateCollectionAsync(
                new Storage.Scan
                {
                    ScanId = assessmentId,
                    CLIMode =
                        IsClassic(collector.ModuleKey)
                            ? Mode.Classic.ToString()
                            : $"Pipeline:{collector.ModuleKey}",
                    StartDate = DateTime.UtcNow,
                    Status = ScanStatus.Queued,
                    CLIThreads = options.Threads,
                    Version = VersionManager.GetCurrentVersion(),
                    CLITenant = options.Tenant,
                    CLITenantId = options.TenantId,
                    CLIEnvironment = options.Environment,
                    CLIAuthMode = options.AuthMode,
                    CLIApplicationId = options.ApplicationId,
                    CLISiteList = options.SitesList,
                    CLISiteFile = options.SitesFile,
                    CLICertPath = options.CertPath,
                    CLICertFile = options.CertFile,
                    PreScanStatus = SiteWebStatus.Queued,
                    PostScanStatus = SiteWebStatus.Queued,
                },
                new SourceSnapshotRow
                {
                    AssessmentId = assessmentId,
                    SnapshotId = snapshotId,
                    ModuleKey = collector.ModuleKey,
                    InputVersion = collector.InputVersion,
                    ScopeJson = scope.Json,
                    CreatedAtUtc = DateTime.UtcNow,
                },
                root,
                child,
                token,
                adoptLegacy: existingAssessment.HasValue,
                collectionOptionsJson: collectionOptionsJson);
            await LaunchAsync(root);
            return Ticket(root);
        }
        finally
        {
            scheduling.Release();
        }
    }

    /// <summary>
    /// Adopts a paused historical Classic assessment by explicitly acquiring a new raw snapshot under its existing ID.
    /// </summary>
    internal async Task<PhaseReply?> RestartLegacyClassicAsync(
        Guid assessment,
        int threads,
        Func<string, string> unprotectPassword,
        CancellationToken token)
    {
        if (!File.Exists(store.DatabasePath(assessment))) return null;
        await store.EnsureStartupRecoveredAsync(assessment, token);
        await store.EnsureDatabaseAsync(assessment, token);
        using ScanContext? db = store.CreateContext(assessment, readOnly: true);
        Storage.Scan? saved = await db.Scans.AsNoTracking().SingleOrDefaultAsync(x => x.ScanId == assessment, token);
        if (saved?.CLIMode != Mode.Classic.ToString()) return null;
        StartRequest? options = new StartRequest
        {
            Mode = saved.CLIMode,
            Tenant = saved.CLITenant ?? "",
            TenantId = saved.CLITenantId ?? "",
            Environment = saved.CLIEnvironment ?? "",
            AuthMode = saved.CLIAuthMode ?? "",
            ApplicationId = saved.CLIApplicationId ?? "",
            CertPath = saved.CLICertPath ?? "",
            CertFile = saved.CLICertFile ?? "",
            Threads = threads > 0 ? threads : saved.CLIThreads,
            SitesList = saved.CLISiteList ?? "",
            SitesFile = saved.CLISiteFile ?? "",
        };
        foreach (Property? property in
                 await db.Properties.AsNoTracking().Where(x => x.ScanId == assessment).ToListAsync(token))
            options.Properties.Add(
                new PropertyRequest { Property = property.Name, Type = property.Type, Value = property.Value });
        if (!ClassicPageModule.Handles(options)) return null;
        if (saved.Status is not (ScanStatus.Paused or ScanStatus.Terminated))
            throw new InvalidOperationException("Only a paused or terminated Classic assessment can restart.");
        if (!string.IsNullOrEmpty(saved.CLICertFilePassword))
            options.CertPassword = unprotectPassword(saved.CLICertFilePassword);
        // Historical assessments have no sealed raw source. Reacquire into a new snapshot, never pretend legacy rows are raw evidence.
        return await QueueCollectionAsync(
            new CollectRequest { Module = ClassicPageModule.Key, CollectionOptions = options },
            ClassicPageModule.RuleVersion,
            VersionedJson.Empty,
            token,
            assessment);
    }

    /// <summary>
    /// Queues detached analysis of an explicitly selected sealed snapshot without resolving online services.
    /// </summary>
    internal async Task<PhaseReply> AnalyzeAsync(AnalyzeRequest request, CancellationToken token = default)
    {
        Guid assessmentId = ParseId(request.Id, "assessment");
        Guid snapshotId = ParseId(request.SnapshotId, "snapshot");
        SnapshotInfo? snapshot = await store.OpenSnapshotAsync(assessmentId, snapshotId, token);
        AnalysisRegistration? analyzer = registry.GetAnalyzer(
            snapshot.ModuleKey,
            request.RuleVersion,
            snapshot.InputVersion);
        VersionedJson? parameters = ParseParameters(request.ParametersJson);
        if (analyzer.PinParameters != null) parameters = analyzer.PinParameters(parameters);
        analyzer.ValidateParameters?.Invoke(parameters);
        PhaseRunRow? previous = await store.LatestRootAsync(assessmentId, token);
        int threads = request.Threads == 0
            ? previous == null ? 1 : PipelineRunSettings.Read(previous).Threads
            : request.Threads;
        ValidateThreads(threads);

        await scheduling.WaitAsync(token);
        try
        {
            CheckCapacity(assessmentId);
            await store.EnsureStartupRecoveredAsync(assessmentId, token);
            Guid id = Guid.NewGuid();
            PhaseRunRow? root = NewRun(
                assessmentId,
                id,
                snapshotId,
                snapshot.ModuleKey,
                snapshot.InputVersion,
                PhaseKind.Analysis,
                threads,
                parameters,
                parameters);
            root.ParametersJson = (PipelineRunSettings.Read(root) with { AnalysisRunId = id }).Serialize();
            root.RuleVersion = analyzer.RuleVersion;
            root.TotalRecords = snapshot.MemberCount;
            await store.CreateAnalysisAsync(root, token);
            await LaunchAsync(root);
            return Ticket(root);
        }
        finally
        {
            scheduling.Release();
        }
    }

    /// <summary>
    /// Resumes a paused or terminated root with its original versions, input, and checkpoints.
    /// </summary>
    internal async Task<PhaseReply> RestartAsync(
        Guid assessmentId,
        int threads = 0,
        Guid? runId = null,
        CancellationToken token = default)
    {
        if (threads != 0) ValidateThreads(threads);
        await scheduling.WaitAsync(token);
        try
        {
            CheckCapacity(assessmentId);
            IReadOnlyList<PhaseRunRow>? runs = await store.GetRunsAsync(assessmentId, token);
            PhaseRunRow? root = runId == null
                ? runs.LastOrDefault(x => x.ParentRunId == null)
                : runs.SingleOrDefault(x => x.RunId == runId && x.ParentRunId == null);
            if (root == null)
                throw new NotSupportedException(
                    "This assessment has no such pipeline run; use the legacy restart for legacy assessments.");
            if (root.Status is not (ScanStatus.Paused or ScanStatus.Terminated))
                throw new InvalidOperationException($"Cannot restart a run whose status is {root.Status}.");

            bool isUpgradeableClassicV5Pipeline =
                root.Kind == PhaseKind.Pipeline &&
                string.Equals(root.ModuleKey, ClassicPageModule.Key, StringComparison.OrdinalIgnoreCase) &&
                root.InputVersion == ClassicContentContract.InputVersion &&
                root.RuleVersion == ClassicContentContract.PreviousExportableRuleVersion;

            if (isUpgradeableClassicV5Pipeline)
            {
                AnalysisRegistration v6Analyzer = registry.GetAnalyzer(
                    root.ModuleKey,
                    ClassicContentContract.RuleVersion,
                    root.InputVersion);
                VersionedJson analysisParameters = new(PipelineRunSettings.Read(root).AnalysisParametersJson);
                if (v6Analyzer.PinParameters != null)
                    analysisParameters = v6Analyzer.PinParameters(analysisParameters);
                v6Analyzer.ValidateParameters?.Invoke(analysisParameters);

                bool snapshotSealed = await store.IsSnapshotSealedAsync(assessmentId, root.SnapshotId, token);
                if (snapshotSealed)
                {
                    // Verify sealed snapshot integrity before queueing the in-place v6 analysis child on the same Pipeline root.
                    await store.OpenSnapshotAsync(assessmentId, root.SnapshotId, token);
                }
                else
                {
                    if (root.CurrentPhase != PhaseKind.Collection)
                        await store.OpenSnapshotAsync(assessmentId, root.SnapshotId, token);
                    CollectionRegistration v5Collector = registry.GetCollector(root.ModuleKey, root.InputVersion);
                    v5Collector.ValidateParameters?.Invoke(
                        new VersionedJson(PipelineRunSettings.Read(root).CollectionParametersJson));
                }

                root = await store.QueueRestartAsync(
                    assessmentId,
                    root.RunId,
                    threads,
                    token,
                    upgradeRuleVersion: v6Analyzer.RuleVersion);
                await LaunchAsync(root);
                return Ticket(root);
            }

            // Never substitute the current rule for the one recorded on the original run.
            if (root.Kind != PhaseKind.Collection)
            {
                AnalysisRegistration? analyzer = registry.GetAnalyzer(
                    root.ModuleKey,
                    root.RuleVersion,
                    root.InputVersion);
                analyzer.ValidateParameters?.Invoke(
                    new VersionedJson(PipelineRunSettings.Read(root).AnalysisParametersJson));
            }

            if (root.CurrentPhase == PhaseKind.Collection)
            {
                CollectionRegistration? collector = registry.GetCollector(root.ModuleKey, root.InputVersion);
                collector.ValidateParameters?.Invoke(
                    new VersionedJson(PipelineRunSettings.Read(root).CollectionParametersJson));
            }
            else
                await store.OpenSnapshotAsync(assessmentId, root.SnapshotId, token);

            root = await store.QueueRestartAsync(assessmentId, root.RunId, threads, token);
            await LaunchAsync(root);
            return Ticket(root);
        }
        finally
        {
            scheduling.Release();
        }
    }

    /// <summary>
    /// Cancels selected active phases and waits for paused checkpoint settlement.
    /// </summary>
    internal async Task PauseAsync(Guid assessmentId, bool all, CancellationToken token = default)
    {
        ActiveExecution[]? selected = all
            ? active.Values.ToArray()
            : active.TryGetValue(assessmentId, out ActiveExecution? execution)
                ? [execution]
                : throw new InvalidOperationException("The selected pipeline assessment is not running.");
        foreach (ActiveExecution? item in selected) await RequestStopAsync(item, ScanStatus.Paused, token);
    }

    /// <summary>
    /// Cancels one active assessment while keeping the engine available.
    /// </summary>
    internal async Task TerminateAsync(Guid assessmentId, CancellationToken token = default)
    {
        if (!active.TryGetValue(assessmentId, out ActiveExecution? execution))
            throw new InvalidOperationException("The selected pipeline assessment is not running.");
        await RequestStopAsync(execution, ScanStatus.Terminated, token);
    }

    /// <summary>
    /// Serializes cancellation and persists the requested settlement, reporting a module that fails to settle.
    /// </summary>
    private async Task RequestStopAsync(ActiveExecution execution, ScanStatus desired, CancellationToken token)
    {
        await execution.Control.WaitAsync(token);
        try
        {
            // A run already stored as terminated after a timeout keeps that outcome; a later request returns at once.
            if (execution.Settled || execution.SettlementTimedOut) return;
            execution.RequestedStatus = desired;
            execution.Cancellation.Cancel();
            await store.SetPausingAsync(execution.Root.AssessmentId, execution.Root.RunId, token);
        }
        finally
        {
            execution.Control.Release();
        }

        try
        {
            await (WaitForSettlementForTesting != null
                ? WaitForSettlementForTesting(execution.Completion.Task, SettlementTimeout, token)
                : execution.Completion.Task.WaitAsync(SettlementTimeout, token));
        }
        catch (TimeoutException)
        {
            await execution.Control.WaitAsync(token);
            try
            {
                if (execution.Settled || execution.SettlementTimedOut) return;
                execution.RequestedStatus = ScanStatus.Terminated;
                execution.SettlementTimedOut = true;
                string timeoutError = $"A module did not settle cancellation within {SettlementTimeout.TotalSeconds:0} seconds.";
                try
                {
                    await PipelineStore.RetryTransientStartupAsync(
                        () => store.SettleRootAsync(
                            execution.Root.AssessmentId,
                            execution.Root.RunId,
                            ScanStatus.Terminated,
                            timeoutError),
                        token);
                }
                catch
                {
                    store.RegisterPendingSettlement(
                        execution.Root.AssessmentId,
                        execution.Root.RunId,
                        ScanStatus.Terminated,
                        timeoutError,
                        allowReplayWhileActive: true);
                    throw;
                }
            }
            finally
            {
                execution.Control.Release();
            }

            throw;
        }
    }

    /// <summary>
    /// Rejects stopping hosts, concurrent assessment execution, and exhausted shared capacity.
    /// </summary>
    private void CheckCapacity(Guid? assessmentId = null)
    {
        if (stopping) throw new InvalidOperationException("Assessment engine is stopping.");
        if (assessmentId != null && active.ContainsKey(assessmentId.Value))
            throw new InvalidOperationException(
                "An assessment already has an active phase; pause or finish it before starting another run.");
        if (active.Count + ScanManager.LegacyScansRunning >= ScanManager.MaxParallelScans)
            throw new InvalidOperationException("Max number of parallel assessments reached.");
    }

    /// <summary>
    /// Registers one execution or durably terminates it when engine shutdown wins admission.
    /// </summary>
    private async Task LaunchAsync(PhaseRunRow root)
    {
        ActiveExecution? execution = new ActiveExecution(root);
        lock (lifecycle)
        {
            if (!stopping)
            {
                if (!active.TryAdd(root.AssessmentId, execution))
                    throw new InvalidOperationException("Assessment already has an active phase.");
                _ = Task.Run(() => ExecuteAsync(execution));
                return;
            }
        }

        execution.Cancellation.Dispose();
        await store.SettleRootAsync(
            root.AssessmentId,
            root.RunId,
            ScanStatus.Terminated,
            "Engine stopped before execution was admitted.");
        throw new InvalidOperationException("Assessment engine is stopping.");
    }

    /// <summary>
    /// Collects and seals source before detached analysis, compatibility publication, and durable lifecycle settlement.
    /// </summary>
    private async Task ExecuteAsync(ActiveExecution execution)
    {
        PhaseRunRow? root = execution.Root;
        CancellationToken token = execution.Cancellation.Token;
        Exception? failure = null;
        try
        {
            IReadOnlyList<PhaseRunRow>? runs = await store.GetRunsAsync(root.AssessmentId, token);
            root = runs.Single(x => x.RunId == root.RunId);
            if (root.CurrentPhase == PhaseKind.Collection)
            {
                PhaseRunRow? phase = root.Kind == PhaseKind.Collection
                    ? root
                    : runs.Single(x => x.ParentRunId == root.RunId && x.Kind == PhaseKind.Collection);
                if (await store.IsSnapshotSealedAsync(root.AssessmentId, root.SnapshotId, token))
                {
                    // Reconcile an already-sealed collection offline (for example, resuming a pre-upgrade standalone
                    // collection that was paused/terminated after sealing) without restoring credentials or re-running
                    // the online collector against the immutable sealed snapshot.
                    await store.CompleteSealedCollectionPhaseAsync(root.AssessmentId, root.SnapshotId, phase.RunId, token);
                    execution.Progress = null;
                }
                else
                {
                    CollectionRegistration? registration = registry.GetCollector(root.ModuleKey, root.InputVersion);
                    ICollectionModule? module = registration.Create();
                    if (!module.ModuleKey.Equals(registration.ModuleKey, StringComparison.OrdinalIgnoreCase) ||
                        module.InputVersion != registration.InputVersion)
                        throw new InvalidOperationException(
                            "Collection implementation differs from its registered contract.");
                    await store.SetRunningAsync(root.AssessmentId, root.RunId, phase.RunId, token);
                    PipelineRunSettings? settings = PipelineRunSettings.Read(root);
                    string? savedOptions = settings.CollectionOptionsJson ??
                                           await store.ReadCollectionOptionsAsync(root.AssessmentId, root.RunId, token) ??
                                           throw new InvalidDataException("Saved collection options are absent.");
                    StartRequest? options =
                        collectionEnvironment.Restore(JsonParser.Default.Parse<StartRequest>(savedOptions));
                    options.Threads = settings.Threads;
                    ISnapshotWriter? writer = store.SnapshotWriter(root.AssessmentId, root.SnapshotId, phase.RunId);
                    ICollectionJournal? journal = store.CollectionJournal(root.AssessmentId, root.SnapshotId, phase.RunId);
                    CollectionContext? context = new CollectionContext(
                        options,
                        new VersionedJson(settings.CollectionParametersJson),
                        phase.CheckpointJson == null ? null : new VersionedJson(phase.CheckpointJson),
                        collectionEnvironment,
                        root.AssessmentId,
                        journal,
                        progress => execution.Progress = progress);
                    await foreach (CollectionRecord? record in module.CollectAsync(context, token).WithCancellation(token))
                        await writer.CommitAsync(record, token);
                    token.ThrowIfCancellationRequested();
                    execution.Progress = new(PhaseStages.Checking);
                    if (module is ICollectionSnapshotValidator validator) await validator.ValidateAsync(journal, token);
                    await writer.SealAsync(token);
                    // Analysis progress is the persisted record count, so the live collection step ends here.
                    execution.Progress = null;
                }
            }

            if (root.Kind != PhaseKind.Collection)
            {
                token.ThrowIfCancellationRequested();
                // After a sealed checkpoint this path never resolves a collector or restores credentials.
                AnalysisRegistration? registration = registry.GetAnalyzer(
                    root.ModuleKey,
                    root.RuleVersion,
                    root.InputVersion);
                IAnalysisModule? module = registration.Create();
                if (!module.ModuleKey.Equals(registration.ModuleKey, StringComparison.OrdinalIgnoreCase) ||
                    module.RuleVersion != registration.RuleVersion)
                    throw new InvalidOperationException(
                        "Analysis implementation differs from its registered contract.");
                PhaseRunRow? phase = await store.PrepareAnalysisChildAsync(root, token);
                if (phase.Status != ScanStatus.Finished)
                {
                    await store.SetRunningAsync(root.AssessmentId, root.RunId, phase.RunId, token);
                    ISnapshotReader snapshotReader = store.SnapshotReader(root.AssessmentId, root.SnapshotId);
                    IAnalysisResultWriter resultWriter = store.ResultWriter(root.AssessmentId, phase.RunId);
                    IAnalysisResultReader? resultReader = null;
                    try
                    {
                        await new AnalysisExecutor().ExecuteAsync(
                            module,
                            snapshotReader,
                            resultWriter,
                            new VersionedJson(PipelineRunSettings.Read(root).AnalysisParametersJson),
                            PipelineRunSettings.Read(root).Threads,
                            token);
                        execution.Progress = new(PhaseStages.PreparingReport);
                        if (module is IAnalysisFinalizer finalizer)
                        {
                            // Reuse an already-verified immutable publication (for example, resuming an interrupted
                            // pre-upgrade run after ReportDigest committed but before FinishAnalysisAsync settled).
                            if (!await store.IsAnalysisPublishedAsync(root.AssessmentId, phase.RunId, token))
                            {
                                resultReader = store.ResultReader(root.AssessmentId, phase.RunId);
                                await finalizer.FinalizeAsync(
                                    snapshotReader,
                                    resultReader,
                                    store.ReportWriter(root.AssessmentId, phase.RunId),
                                    new VersionedJson(PipelineRunSettings.Read(root).AnalysisParametersJson),
                                    token);
                            }

                            await store.FinishAnalysisAsync(root.AssessmentId, phase.RunId, token);
                        }
                        else
                            await store.FinishResultsAsync(root.AssessmentId, phase.RunId, token);
                    }
                    finally
                    {
                        (module as IDisposable)?.Dispose();
                        (resultReader as IDisposable)?.Dispose();
                        (resultWriter as IDisposable)?.Dispose();
                        (snapshotReader as IDisposable)?.Dispose();
                    }
                }
                else
                    await store.OpenSnapshotAsync(root.AssessmentId, root.SnapshotId, token);

                execution.Progress = new(PhaseStages.PreparingReport);
                if (root.ModuleKey == ClassicPageModule.Key)
                    await store.MaterializeClassicAsync(root.AssessmentId, phase.RunId, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            failure = ex;
            Serilog.Log.Error(ex, "Pipeline run {RunId} failed", root.RunId);
        }

        bool finished = false;
        await execution.Control.WaitAsync();
        ScanStatus status = execution.RequestedStatus ??
                            (failure == null ? ScanStatus.Finished : ScanStatus.Terminated);
        string? error = failure?.ToString() ??
                        (status == ScanStatus.Terminated ? "Execution was canceled by stop." : null);
        try
        {
            if (execution.SettlementTimedOut)
            {
                // Timeout settlement already committed or was registered for deferred replay; never overwrite or duplicate it.
                if (store.HasPendingStartupRecovery(root.AssessmentId))
                {
                    try { await store.EnsureStartupRecoveredAsync(root.AssessmentId, CancellationToken.None); }
                    catch { /* Pending timeout settlement remains registered for replay once storage recovers. */ }
                }

                execution.Settled = true;
                active.TryRemove(root.AssessmentId, out _);
                execution.Completion.TrySetResult(ScanStatus.Terminated);
            }
            else
            {
                ScanStatus effectiveStatus = await PipelineStore.RetryTransientStartupAsync(
                    () => store.SettleRootAsync(root.AssessmentId, root.RunId, status, error),
                    CancellationToken.None);
                execution.Settled = true;
                active.TryRemove(root.AssessmentId, out _);
                execution.Completion.TrySetResult(effectiveStatus);
                finished = effectiveStatus == ScanStatus.Finished && root.Kind == PhaseKind.Pipeline;
            }
        }
        catch (Exception ex)
        {
            // Register exact deferred settlement BEFORE removing from active so there is zero race window where
            // readers see an inactive Running root without deferred reconciliation.
            store.RegisterPendingSettlement(root.AssessmentId, root.RunId, status, error);
            execution.Settled = true;
            active.TryRemove(root.AssessmentId, out _);
            execution.Completion.TrySetException(ex);
            Serilog.Log.Error(ex, "Pipeline run {RunId} could not persist settlement; registered for deferred reconciliation", root.RunId);
        }
        finally
        {
            execution.Control.Release();
            execution.Cancellation.Dispose();
        }

        if (finished && AssessmentFinished is { } notify)
        {
            try
            {
                await notify(root.AssessmentId);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(
                    ex,
                    "The finished notification of assessment {AssessmentId} failed",
                    root.AssessmentId);
            }
        }
    }

    /// <summary>
    /// Waits for active settlement or returns the latest persisted root status.
    /// </summary>
    internal async Task<ScanStatus> WaitForCompletionAsync(Guid assessmentId, CancellationToken token = default)
    {
        if (active.TryGetValue(assessmentId, out ActiveExecution? execution))
            return await execution.Completion.Task.WaitAsync(token);
        return (await store.LatestRootAsync(assessmentId, token))?.Status ??
               throw new KeyNotFoundException("Assessment is unknown.");
    }

    /// <summary>
    /// Determines whether persisted phase rows own the assessment lifecycle.
    /// </summary>
    internal PipelineStore Store => store;

    internal async Task<bool> OwnsAssessmentAsync(Guid assessmentId, CancellationToken token = default)
    {
        if (!File.Exists(store.DatabasePath(assessmentId))) return false;
        return (await store.GetRunsAsync(assessmentId, token)).Count > 0;
    }

    /// <summary>
    /// Validates completed Classic analysis and materializes its compatibility projection only when not yet materialized
    /// (preserving read-only export for finished format v1 assessments and avoiding O(tenant) rewrites on repeated exports).
    /// A finished page analysis needs no projection: the report writes its tables from the rows it published.
    /// </summary>
    internal async Task EnsureReportReadyAsync(Guid assessmentId, CancellationToken token)
    {
        PhaseRunRow? root = await store.LatestRootAsync(assessmentId, token);
        if (root == null || !IsClassic(root.ModuleKey) || root.Status != ScanStatus.Finished)
            throw new InvalidOperationException(
                "The selected assessment has not completed Classic collection and analysis.");
        Guid runId = PipelineRunSettings.Read(root).AnalysisRunId ??
                     throw new InvalidOperationException("The selected assessment has no completed analysis run.");
        if (root.ModuleKey == PageDependencies.Collection.PageAnalysisModule.Key) return;
        await store.EnsureClassicReportReadyAsync(assessmentId, runId, token);
    }

    /// <summary>
    /// Projects persisted root phases into existing assessment list responses, with the stage, countable progress
    /// and per-phase issue counts shown to the person waiting.
    /// </summary>
    internal async Task<ListReply> ListAsync(ListRequest request, CancellationToken token = default)
    {
        bool all = !request.Running && !request.Paused && !request.Finished && !request.Terminated;
        ListReply? reply = new ListReply();
        foreach (PhaseRunRow? run in await store.ListRootsAsync(token))
        {
            if (!(all || request.Running && run.Status is ScanStatus.Running or ScanStatus.Queued ||
                  request.Paused && run.Status is ScanStatus.Paused or ScanStatus.Pausing ||
                  request.Finished && run.Status == ScanStatus.Finished ||
                  request.Terminated && run.Status == ScanStatus.Terminated))
                continue;
            PhaseProgress progress = DescribeProgress(run);
            IReadOnlyList<PhaseRunRow> runs = await store.GetRunsAsync(run.AssessmentId, token);
            reply.Status.Add(
                new ListScanResponse
                {
                    Id = run.AssessmentId.ToString(),
                    Mode = IsClassic(run.ModuleKey) ? Mode.Classic.ToString() : run.ModuleKey,
                    Status = run.Status.ToString(),
                    ExecutionPath = "pipeline",
                    Phase = run.CurrentPhase.ToString(),
                    SnapshotId = run.SnapshotId.ToString(),
                    RunId = run.RunId.ToString(),
                    AnalysisRunId = PipelineRunSettings.Read(run).AnalysisRunId?.ToString() ?? "",
                    RecordsCompleted = run.CompletedRecords,
                    RecordsTotal = run.TotalRecords,
                    ErrorCount = run.ErrorCount,
                    ErrorSummary = run.LastError ?? "",
                    Stage = progress.Stage,
                    ProgressCompleted = progress.Completed,
                    ProgressTotal = progress.Total,
                    ProgressUnit = progress.Unit,
                    ReadIssues = IssueCount(runs, run, PhaseKind.Collection),
                    AnalysisIssues = IssueCount(runs, run, PhaseKind.Analysis),
                    // SQLite stores the UTC value but does not preserve DateTime.Kind on materialization.
                    ScanStarted = Timestamp.FromDateTime(DateTime.SpecifyKind(run.CreatedAtUtc, DateTimeKind.Utc)),
                    ScanEnded = Timestamp.FromDateTime(
                        DateTime.SpecifyKind(run.EndedAtUtc ?? DateTime.MinValue, DateTimeKind.Utc)),
                });
        }

        return reply;
    }

    /// <summary>
    /// Tells whether a module's runs are Classic assessments, stored and listed as Classic.
    /// </summary>
    private static bool IsClassic(string moduleKey) =>
        moduleKey == ClassicPageModule.Key || moduleKey == PageDependencies.Collection.PageAnalysisModule.Key;

    /// <summary>
    /// Names a root run's stage and countable progress: the live step while it executes, otherwise its persisted phase.
    /// </summary>
    private PhaseProgress DescribeProgress(PhaseRunRow run)
    {
        if (run.Status == ScanStatus.Finished) return new(PhaseStages.Completed);
        if (active.TryGetValue(run.AssessmentId, out ActiveExecution? execution) &&
            execution.Root.RunId == run.RunId && execution.Progress is { } live)
            return live;
        return run.CurrentPhase == PhaseKind.Analysis
            ? new(PhaseStages.Analyzing, run.CompletedRecords, run.TotalRecords, "items")
            : new(PhaseStages.Collecting);
    }

    /// <summary>
    /// Counts the records one phase could not complete, from the active child phase's own row rather than the root's mirror.
    /// </summary>
    private static int IssueCount(IReadOnlyList<PhaseRunRow> runs, PhaseRunRow root, PhaseKind kind)
    {
        if (root.Kind == kind)
            return root.ErrorCount;
        if (kind == PhaseKind.Analysis && PipelineRunSettings.Read(root).AnalysisRunId is Guid activeAnalysisId)
            return runs.Where(x => x.ParentRunId == root.RunId && x.Kind == PhaseKind.Analysis && x.RunId == activeAnalysisId)
                .Sum(x => x.ErrorCount);
        return runs.Where(x => x.ParentRunId == root.RunId && x.Kind == kind).Sum(x => x.ErrorCount);
    }

    /// <summary>
    /// Projects active phase progress without misrepresenting record counts as legacy site counts.
    /// </summary>
    internal async Task<StatusReply> StatusAsync(CancellationToken token = default)
    {
        StatusReply? reply = new StatusReply();
        ListReply? listed = await ListAsync(new ListRequest { Running = true }, token);
        foreach (ListScanResponse? row in listed.Status)
        {
            DateTime started = row.ScanStarted.ToDateTime();
            reply.Status.Add(
                new ScanStatusReply
                {
                    Id = row.Id,
                    Mode = row.Mode,
                    Status = row.Status,
                    ExecutionPath = row.ExecutionPath,
                    Phase = row.Phase,
                    SnapshotId = row.SnapshotId,
                    RunId = row.RunId,
                    AnalysisRunId = row.AnalysisRunId,
                    RecordsCompleted = row.RecordsCompleted,
                    RecordsTotal = row.RecordsTotal,
                    ErrorCount = row.ErrorCount,
                    ErrorSummary = row.ErrorSummary,
                    Stage = row.Stage,
                    ProgressCompleted = row.ProgressCompleted,
                    ProgressTotal = row.ProgressTotal,
                    ProgressUnit = row.ProgressUnit,
                    ReadIssues = row.ReadIssues,
                    AnalysisIssues = row.AnalysisIssues,
                    Started = row.ScanStarted,
                    Duration = Duration.FromTimeSpan(DateTime.UtcNow - started),
                });
        }

        return reply;
    }

    /// <summary>
    /// Creates queued phase metadata with fixed identities and versioned runtime settings.
    /// </summary>
    private static PhaseRunRow NewRun(
        Guid assessmentId,
        Guid id,
        Guid snapshotId,
        string key,
        string inputVersion,
        PhaseKind kind,
        int threads,
        VersionedJson parameters,
        VersionedJson? analysisParameters) =>
        new()
        {
            AssessmentId = assessmentId,
            RunId = id,
            SnapshotId = snapshotId,
            Kind = kind,
            CurrentPhase = kind,
            ModuleKey = key,
            InputVersion = inputVersion,
            Status = ScanStatus.Queued,
            ParametersJson =
                new PipelineRunSettings(threads, parameters.Json, (analysisParameters ?? VersionedJson.Empty).Json)
                    .Serialize(),
            CreatedAtUtc = DateTime.UtcNow,
        };

    /// <summary>
    /// Returns the immutable identities and rule selection acknowledged when a root is queued.
    /// </summary>
    private static PhaseReply Ticket(PhaseRunRow root) =>
        new()
        {
            AssessmentId = root.AssessmentId.ToString(),
            SnapshotId = root.SnapshotId.ToString(),
            RunId = root.RunId.ToString(),
            AnalysisRunId = PipelineRunSettings.Read(root).AnalysisRunId?.ToString() ?? "",
            Status = ScanStatus.Queued.ToString(),
            RuleVersion = root.RuleVersion ?? "",
        };

    /// <summary>
    /// Parses supplied versioned parameters or the explicit empty version-one envelope.
    /// </summary>
    private static VersionedJson ParseParameters(string? json) =>
        string.IsNullOrWhiteSpace(json) ? VersionedJson.Empty : new(json);

    /// <summary>
    /// Requires a nonempty native GUID for the selected pipeline identity.
    /// </summary>
    private static Guid ParseId(string value, string name) =>
        Guid.TryParse(value, out Guid id) && id != Guid.Empty
            ? id
            : throw new ArgumentException($"A valid {name} ID is required.");

    /// <summary>
    /// Rejects concurrency outside the supported bounded range.
    /// </summary>
    private static void ValidateThreads(int threads)
    {
        if (threads is < 1 or > 512) throw new ArgumentException("Threads must be between 1 and 512.");
    }

    /// <summary>
    /// Tracks one root run's cancellation, lifecycle serialization, settlement, and completion.
    /// </summary>
    private sealed class ActiveExecution(PhaseRunRow root)
    {
        internal PhaseRunRow Root { get; } = root;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal SemaphoreSlim Control { get; } = new(1, 1);

        internal TaskCompletionSource<ScanStatus> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ScanStatus? RequestedStatus { get; set; }
        internal bool Settled { get; set; }

        /// <summary>
        /// Set once a stop or pause request stored the run as terminated because its module did not settle in time.
        /// </summary>
        internal bool SettlementTimedOut { get; set; }

        /// <summary>The live step reported by the executing phase; absent while persisted counters describe it.</summary>
        internal volatile PhaseProgress? Progress;
    }
}