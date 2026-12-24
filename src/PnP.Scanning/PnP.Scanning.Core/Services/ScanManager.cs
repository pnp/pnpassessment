using PnP.Scanning.Core.ClassicPages.Compatibility;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using PnP.Core.Services;
using PnP.Scanning.Core.Authentication;
using PnP.Scanning.Core.Queues;
using PnP.Scanning.Core.Scanners;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Pipeline.Orchestration;
using Serilog;
using System.Collections.Concurrent;

namespace PnP.Scanning.Core.Services
{
    /// <summary>
    /// Class for in memory tracking the running scans.
    /// 
    /// This class is loaded as singleton, don't use instance variables unless they're thread-safe
    /// </summary>
    internal sealed class ScanManager : IHostedService
    {
        private readonly IHostApplicationLifetime hostApplicationLifetime;
        private readonly IDataProtectionProvider dataProtectionProvider;
        private readonly IPnPContextFactory contextFactory;
        private readonly RateLimiter rateLimiter;
        private readonly TelemetryManager telemetryManager;
        private readonly PipelineCoordinator pipelineCoordinator;
        private readonly StorageManager instanceStorageManager;
        private static ScanManager current;
        internal static int LegacyScansRunning => Volatile.Read(ref current)?.NumberOfScansRunning() ?? 0;
        private object scanListLock = new();
        private readonly ConcurrentDictionary<Guid, Scan> scans = new();
        private readonly ConcurrentDictionary<Guid, SemaphoreSlim> lifecycleGates = new();

        private ScanManager(StorageManager storageManager)
        {
            instanceStorageManager = storageManager;
        }

        internal static ScanManager CreateForTesting(StorageManager storageManager) => new(storageManager);

        internal void RegisterScanForTesting(Scan scan) => scans[scan.Id] = scan;

        private StorageManager ActiveStorageManager => instanceStorageManager ?? StorageManager;

        private SemaphoreSlim LifecycleGate(Guid scanId) =>
            lifecycleGates.GetOrAdd(scanId, _ => new SemaphoreSlim(1, 1));

        /// <summary>
        /// Initializes Scan Manager with the supplied dependencies and fixed scope.
        /// </summary>
        public ScanManager(
            IHostApplicationLifetime hostApplicationLifetime,
            StorageManager storageManager,
            SiteEnumerationManager siteEnumerationManager,
            TelemetryManager telemetry,
            IDataProtectionProvider provider,
            IPnPContextFactory pnpContextFactory,
            RateLimiter limiter,
            PipelineCoordinator pipeline = null)
        {
            this.hostApplicationLifetime = hostApplicationLifetime;
            dataProtectionProvider = provider;
            contextFactory = pnpContextFactory;
            rateLimiter = limiter;
            telemetryManager = telemetry;
            pipelineCoordinator = pipeline;
            Volatile.Write(ref current, this);

            // Get notified whenever the scan engine is getting throttled
            contextFactory.EventHub.RequestRetry = (retryEvent) => { HandleRetryEvent(retryEvent); };

            contextFactory.EventHub.RequestRateLimitUpdate = (rateLimitEvent) =>
            {
                HandleRateLimitUpdateEvent(rateLimitEvent);
            };

            contextFactory.EventHub.RequestRateLimitWaitAsync = async (cancellationToken) =>
            {
                await HandleRateLimitUpdateEventAsync(cancellationToken);
            };

            // Hook the application stopping as that allows for cleanup 
            this.hostApplicationLifetime.ApplicationStopping.Register(OnStopping);
            this.hostApplicationLifetime.ApplicationStopped.Register(OnStopped);

            StorageManager = storageManager;
            instanceStorageManager = storageManager;

            SiteEnumerationManager = siteEnumerationManager;

            // Startup recovery runs before RPC admission through LegacyAssessmentRecovery.

            // Launch a thread that will monitor and update the list of scans
            Task.Run(async () => await AutoUpdateRunningScansAsync());

            // Launch a thread that once a minute will clean up finished scans from the in-memory list
            Task.Run(async () => await ClearFinishedOrPausedOrTerminatedScansFromMemoryAsync());
        }

        internal static StorageManager StorageManager { get; private set; }

        internal SiteEnumerationManager SiteEnumerationManager { get; private set; }

        internal ConcurrentDictionary<string, string> Cache { get; } = new();

        internal static int MaxParallelScans { get; private set; } = 3;

        internal static int ParallelSiteCollectionProcessingThreads { get; private set; } = 4;

        /// <summary>Creates the scan with frozen options and catalog evidence, handles an authoritative empty selection, then preserves existing prescan and queue startup ordering.</summary>
        internal Task<Guid> StartScanAsync(
            StartRequest start,
            AuthenticationManager authenticationManager,
            List<string> siteCollectionList,
            IReadOnlyList<ClassicPageDiscovery> discoveryEvidence = null) =>
            pipelineCoordinator == null
                ? StartScanCoreAsync(start, authenticationManager, siteCollectionList, discoveryEvidence)
                : pipelineCoordinator.AdmitLegacyAsync(() => StartScanCoreAsync(
                    start,
                    authenticationManager,
                    siteCollectionList,
                    discoveryEvidence));

        /// <summary>
        /// Starts retained assessment queues and persists their original scope and lifecycle ordering.
        /// </summary>
        private async Task<Guid> StartScanCoreAsync(
            StartRequest start,
            AuthenticationManager authenticationManager,
            List<string> siteCollectionList,
            IReadOnlyList<ClassicPageDiscovery> discoveryEvidence = null)
        {
            Log.Information("Starting the assessment job");

            // Aren't we trying to start too many parallel scans?
            EnforeMaximumParallelRunningScans();

            Guid scanId = Guid.NewGuid();

            Log.Information("Assessment id is {ScanId}", scanId);

            OptionsBase options = OptionsBase.FromScannerInput(start);
            await StorageManager.LaunchNewScanAsync(scanId, start, siteCollectionList);
            if (discoveryEvidence != null)
            {
                foreach (ClassicPageDiscovery row in discoveryEvidence) row.ScanId = scanId;
                await new PnP.Scanning.Core.ClassicPages.Compatibility.AssessmentDiscoveryWriter(scanId).WriteAsync(
                    discoveryEvidence);
            }

            if (siteCollectionList.Count == 0)
            {
                // An authoritative empty selection is reportable without a synthetic first site.
                await StorageManager.SetPreScanStatusAsync(scanId, SiteWebStatus.Finished);
                await StorageManager.SetPostScanStatusAsync(scanId, SiteWebStatus.Finished);
                await StorageManager.SetScanStatusAsync(scanId, ScanStatus.Finished);
                await StorageManager.EndScanAsync(scanId);
                return scanId;
            }

            // Setup cancellation token
            CancellationTokenSource cancellationTokenSource = new();

            // Launch a queue to handle this scan
            SiteCollectionQueue siteCollectionQueue = new SiteCollectionQueue(
                this,
                StorageManager,
                scanId,
                cancellationTokenSource.Token,
                start.AdminCenterUrl,
                start.MySiteHostUrl);

            // Configure threading for the site collection and web queues
            siteCollectionQueue.ConfigureParallelProcessing(start.Threads);

            // The start options/catalog were frozen before LaunchNewScanAsync.
            Log.Information("Add assessment request {ScanId} to in-memory list", scanId);
            Scan scan = new Scan(scanId, siteCollectionQueue, options, authenticationManager, cancellationTokenSource)
            {
                SiteCollectionsToScan = siteCollectionList.Count,
                Status = ScanStatus.Queued,
                FirstSiteCollection = siteCollectionList[0],
            };

            // Ensure scan is added to the in-memory list as once a site collection is enqueud it
            // starts executing and will check the in-memory list
            if (!scans.TryAdd(scanId, scan))
            {
                Log.Error("Assessment request was not added to the list of running assessments");
                throw new Exception("Assessment request was not added to the list of running assessments");
            }

            // Run possible prescanning task, use the root web of the first web in the site collection list
            ScannerBase scanner = ScannerBase.NewScanner(
                this,
                StorageManager,
                contextFactory,
                scanId,
                siteCollectionList[0],
                "/",
                null,
                options,
                start.AdminCenterUrl,
                start.MySiteHostUrl);
            if (scanner != null)
            {
                try
                {
                    await StorageManager.SetPreScanStatusAsync(scanId, SiteWebStatus.Running);
                    await scanner.PreScanningAsync();

                    // Persist the possibly cached data, needed to restore this data during a restart
                    await PersistCacheDataAsync(scanId);

                    await StorageManager.SetPreScanStatusAsync(scanId, SiteWebStatus.Finished);
                }
                catch (Exception ex)
                {
                    // The web scan failed, log accordingly
                    Log.Error(ex, "Preassessment for assessment {ScanId} failed. Error: {Error}", scanId, ex.Message);
                    await StorageManager.SetPreScanStatusAsync(scanId, SiteWebStatus.Failed);
                    if (options is ClassicOptions { Pages: true })
                        await LegacyScopeEvidence.RecordScopeAsync(
                            scanId,
                            siteCollectionList[0],
                            "/",
                            "Web",
                            "Failed",
                            ex,
                            stage: "PreScan");

                    // Prescanning has become too important to continue scanning. When it fails then also fail the scan
                    throw;
                }
            }

            Log.Information(
                "Start enqueuing {SiteCollectionCount} site collections for assessment {ScanId}",
                siteCollectionList.Count,
                scanId);
            // Enqueue the received site collections
            foreach (string site in siteCollectionList)
            {
                await siteCollectionQueue.EnqueueAsync(new SiteCollectionQueueItem(options, contextFactory, site));
            }

            Log.Information(
                "Enqueued {SiteCollectionCount} site collections for assessment {ScanId}",
                siteCollectionList.Count,
                scanId);

            // We're done
            Log.Information("Assessment started for {ScanId}!", scanId);

            return scanId;
        }

        /// <summary>
        /// Rejects retained assessment admission when shared legacy and pipeline capacity is exhausted.
        /// </summary>
        private void EnforeMaximumParallelRunningScans()
        {
            if (NumberOfScansRunning() + (pipelineCoordinator?.ActiveCount ?? 0) >= MaxParallelScans)
            {
                Log.Error("Max number of parallel assessments reached");
                throw new Exception("Max number of parallel assessments reached");
            }
        }

        /// <summary>
        /// Resumes retained assessments through shared admission control.
        /// </summary>
        internal Task RestartScanAsync(Guid scanId, RestartRequest request, Action<string> feedback) =>
            pipelineCoordinator == null
                ? RestartScanCoreAsync(scanId, request, feedback)
                : pipelineCoordinator.AdmitLegacyAsync(async () =>
                {
                    await RestartScanCoreAsync(scanId, request, feedback);
                    return true;
                });

        /// <summary>
        /// Restores retained paused or terminated assessments using their existing restart semantics.
        /// </summary>
        private async Task RestartScanCoreAsync(Guid scanId, RestartRequest request, Action<string> feedback)
        {
            Log.Information("Restarting assessment {ScanId}", scanId);

            ListReply listedScans = await GetScanListAsync(new ListRequest());
            ListScanResponse scanToRestart = listedScans.Status.FirstOrDefault(p => p.Id.Equals(
                scanId.ToString(),
                StringComparison.OrdinalIgnoreCase));
            if (scanToRestart == null)
            {
                feedback.Invoke($"Cannot restart assessment {scanId} as it's unknown");
                Log.Warning("Cannot restart assessment {ScanId} as it's unknown", scanId);
                return;
            }

            ScanStatus scanStatus = (ScanStatus)System.Enum.Parse(typeof(ScanStatus), scanToRestart.Status);

            if (scanStatus == ScanStatus.Paused)
            {
                // Handle the scan restart
                await ProcessScanRestartAsync(scanId, request, (status) => { feedback.Invoke(status); });
            }
            else if (scanStatus == ScanStatus.Terminated)
            {
                // When a scan is terminated only the scan table status is set to Terminated, everything else 
                // just is what it was when the process terminated. First ensure the database is "consolidated"
                // before restarting the terminated scan
                feedback.Invoke($"Consolidating previously terminated assessment {scanId} first");
                await StorageManager.ConsolidatedScanToEnableRestartAsync(scanId);

                // Handle the scan restart
                await ProcessScanRestartAsync(scanId, request, (status) => { feedback.Invoke(status); });
            }
            else
            {
                feedback.Invoke($"Cannot restart assessment {scanId} as it's status is {scanStatus}");
                Log.Warning("Cannot restart assessment {ScanId} as it's status is {Status}", scanId, scanStatus);
                return;
            }
        }

        internal async Task ProcessScanRestartAsync(Guid scanId, RestartRequest request, Action<string> feedback)
        {
            // Aren't we trying to start too many parallel scans?
            EnforeMaximumParallelRunningScans();

            List<string> siteCollectionList;
            SiteCollectionQueue siteCollectionQueue = null;
            OptionsBase options = null;
            SemaphoreSlim gate = LifecycleGate(scanId);
            await gate.WaitAsync();
            try
            {
                if (scans.TryGetValue(scanId, out Scan staleScan) &&
                    !staleScan.PostScanRunning &&
                    staleScan.ActiveSiteWorkers == 0 &&
                    staleScan.Status is ScanStatus.Finished or ScanStatus.Paused or ScanStatus.Terminated)
                {
                    scans.TryRemove(new KeyValuePair<Guid, Scan>(scanId, staleScan));
                }

                // For non-Classic assessments paused after all sites completed (zero pending sites), finalize offline
                // BEFORE mutating Scans.Status to Queued so any storage/post-scan outage leaves the assessment in its
                // original restartable Paused/Terminated status instead of stranding it in Queued.
                if (await TryCompleteNonClassicZeroSiteRestartOfflineAsync(scanId))
                {
                    return;
                }

                // Update scan status in database
                var start = await ActiveStorageManager.RestartScanAsync(scanId);

                // Get site collections to enqueue (as they were not previously finished
                siteCollectionList = await ActiveStorageManager.SiteCollectionsToRestartScanningAsync(scanId);

                if (siteCollectionList.Count > 0)
                {
                    feedback.Invoke($"{siteCollectionList.Count} site collections will be in scope of this restart");

                    // Configure auth
                    var authenticationManager = AuthenticationManager.Create(start, dataProtectionProvider);

                    // Populate in-memory cache again from persisted cache data
                    await LoadCachedDataAsync(scanId);

                    // Setup cancellation token
                    CancellationTokenSource cancellationTokenSource = new();

                    // Launch a queue to handle this scan
                    siteCollectionQueue = new SiteCollectionQueue(
                        this,
                        ActiveStorageManager,
                        scanId,
                        cancellationTokenSource.Token,
                        request.AdminCenterUrl,
                        request.MySiteHostUrl);

                    // Configure threading for the site collection and web queues
                    int threadsToUse = start.Threads;
                    if (request.Threads > 0)
                    {
                        Log.Information(
                            "Assessment {ScanId} was originally started with {Threads} but overriden to use {NewThreads} during this restart",
                            scanId,
                            threadsToUse,
                            request.Threads);
                        threadsToUse = request.Threads;
                    }
                    else
                    {
                        Log.Information(
                            "Assessments {ScanId} was originally started with {Threads}, restart will use the same setting",
                            scanId,
                            threadsToUse);
                    }

                    siteCollectionQueue.ConfigureParallelProcessing(threadsToUse);

                    // Get the scan configuration options to use
                    options = OptionsBase.FromScannerInput(start);

                    var scan =
                        new Scan(scanId, siteCollectionQueue, options, authenticationManager, cancellationTokenSource)
                        {
                            SiteCollectionsToScan = siteCollectionList.Count,
                            Status = ScanStatus.Queued,
                            FirstSiteCollection = siteCollectionList[0]
                        };

                    // Important to add the scan to the in-memory list as after queueing a site collection
                    // can start processing immediately and that requires the in-memory list entry
                    if (!scans.TryAdd(scanId, scan))
                    {
                        Log.Error("Assessment restart request was not added to the list of running assessments");
                        throw new Exception("Assessment restart request was not added to the list of running assessments");
                    }
                }
            }
            finally
            {
                gate.Release();
            }

            if (siteCollectionList.Count > 0 && siteCollectionQueue != null)
            {
                Log.Information(
                    "Start enqueuing {SiteCollectionCount} site collections for restarting assessment {ScanId}",
                    siteCollectionList.Count,
                    scanId);
                // Enqueue the received site collections
                foreach (var site in siteCollectionList)
                {
                    await siteCollectionQueue.EnqueueAsync(
                        new SiteCollectionQueueItem(options, contextFactory, site) { Restart = true });
                }

                feedback.Invoke($"{siteCollectionList.Count} site collections queued for assessing again");

                // We're done
                Log.Information(
                    "Enqueued {SiteCollectionCount} site collections for restarting assessment {ScanId}",
                    siteCollectionList.Count,
                    scanId);
            }
            else
            {
                Log.Information(
                    "No pending site collections to be assessed when restarting assessment {ScanId}",
                    scanId);
            }
        }

        private async Task<bool> TryCompleteNonClassicZeroSiteRestartOfflineAsync(Guid scanId)
        {
            string dbPath = Path.Join(StorageManager.GetScanDataFolder(scanId), StorageManager.DbName);
            StartRequest startRequest;
            SiteWebStatus persistedPostScan;
            string firstSiteUrl;
            using (ScanContext check = StorageManager.OpenExistingScanContext(scanId, readOnly: true))
            {
                Storage.Scan row = await check.Scans.AsNoTracking().SingleOrDefaultAsync(s => s.ScanId == scanId);
                if (row == null ||
                    string.Equals(row.CLIMode, Mode.Classic.ToString(), StringComparison.OrdinalIgnoreCase) ||
                    row.Status is not (ScanStatus.Paused or ScanStatus.Terminated))
                {
                    return false;
                }

                bool hasPendingSites = await check.SiteCollections.AsNoTracking()
                    .AnyAsync(s => s.ScanId == scanId && s.Status == SiteWebStatus.Queued);
                if (hasPendingSites)
                {
                    return false;
                }

                persistedPostScan = row.PostScanStatus;
                firstSiteUrl = await check.SiteCollections.AsNoTracking()
                    .Where(s => s.ScanId == scanId)
                    .OrderBy(s => s.SiteUrl)
                    .Select(s => s.SiteUrl)
                    .FirstOrDefaultAsync();
                startRequest = new StartRequest
                {
                    Mode = row.CLIMode,
                    Threads = row.CLIThreads,
                    Tenant = row.CLITenant ?? "",
                    TenantId = row.CLITenantId ?? "",
                    Environment = row.CLIEnvironment ?? "",
                    AuthMode = row.CLIAuthMode ?? "",
                    ApplicationId = row.CLIApplicationId ?? "",
                    SitesList = row.CLISiteList ?? "",
                    SitesFile = row.CLISiteFile ?? "",
                };
                foreach (Property prop in await check.Properties.AsNoTracking().Where(p => p.ScanId == scanId).ToListAsync())
                {
                    startRequest.Properties.Add(new PropertyRequest
                    {
                        Property = prop.Name,
                        Type = prop.Type,
                        Value = prop.Value,
                    });
                }
            }

            OptionsBase restartOptions = OptionsBase.FromScannerInput(startRequest);
            if (restartOptions is ClassicOptions)
            {
                return false;
            }

            // Acquire the compatibility write lease OUTSIDE SQLite write gates so concurrent report exports
            // wait instead of reading partially rebuilt non-Classic post-scan tables while status remains Paused.
            using IDisposable compatibilityWriteLease = await SqliteDatabaseCoordinator.EnterCompatibilityWriteAsync(
                dbPath,
                CancellationToken.None);
            SqliteDatabaseCoordinator.MarkLegacyDatabaseActive(dbPath);
            try
            {
                if (persistedPostScan != SiteWebStatus.Finished && !string.IsNullOrEmpty(firstSiteUrl))
                {
                    var recoveryScanner = ScannerBase.NewScanner(
                        this,
                        ActiveStorageManager,
                        contextFactory,
                        scanId,
                        firstSiteUrl,
                        "/",
                        null,
                        restartOptions,
                        null,
                        null);
                    if (recoveryScanner != null)
                    {
                        try
                        {
                            await ActiveStorageManager.SetPostScanStatusAsync(scanId, SiteWebStatus.Running);
                            await recoveryScanner.PostScanningAsync();
                            await ActiveStorageManager.SetPostScanStatusAsync(scanId, SiteWebStatus.Finished);
                        }
                        catch (Exception ex)
                        {
                            Log.Error(
                                ex,
                                "Post assessment task for restarted assessment {ScanId} failed. Error: {Error}",
                                scanId,
                                ex.Message);
                            try
                            {
                                await ActiveStorageManager.SetPostScanStatusAsync(scanId, SiteWebStatus.Failed);
                            }
                            catch (Exception statusEx)
                            {
                                Log.Warning(
                                    statusEx,
                                    "Could not persist failed post-scan status during offline restart recovery for assessment {ScanId}",
                                    scanId);
                            }

                            // Propagate recovery failure without calling EndScanAsync so incomplete assessments remain restartable.
                            throw;
                        }
                    }
                }

                await ActiveStorageManager.EndScanAsync(scanId);
            }
            finally
            {
                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(dbPath);
            }

            if (telemetryManager != null)
            {
                await telemetryManager.LogScanEndAsync(scanId);
            }

            return true;
        }

#pragma warning disable CS1998 // Async method lacks 'await' operators and will run synchronously
        /// <summary>
        /// Returns active retained assessment status and existing site counters.
        /// </summary>
        internal async Task<StatusReply> GetScanStatusAsync()
#pragma warning restore CS1998 // Async method lacks 'await' operators and will run synchronously
        {
            StatusReply statusReply = new StatusReply();

            foreach (KeyValuePair<Guid, Scan> runningScan in scans.ToList())
            {
                statusReply.Status.Add(
                    new ScanStatusReply
                    {
                        Id = runningScan.Value.Id.ToString(),
                        Mode = runningScan.Value.Options.Mode,
                        ExecutionPath = "legacy",
                        Status =
                            runningScan.Value.PostScanRunning ? "Finalizing" : runningScan.Value.Status.ToString(),
                        SiteCollectionsToScan = runningScan.Value.SiteCollectionsToScan,
                        SiteCollectionsScanned = runningScan.Value.SiteCollectionsScanned,
                        Duration =
                            Duration.FromTimeSpan(
                                TimeSpan.FromSeconds(
                                    (DateTime.Now - runningScan.Value.StartedScanSessionAt).TotalSeconds)),
                        Started = Timestamp.FromDateTime(runningScan.Value.StartedScanSessionAt.ToUniversalTime()),
                        RequestsThrottled = runningScan.Value.RequestsThrottled,
                        RequestsRetriedDueToNetworkError = runningScan.Value.RequestsRetriedDueToNetworkIssues,
                        RetryingRequestAt =
                            Timestamp.FromDateTime(runningScan.Value.RetryingRequestAt.ToUniversalTime()),
                    });
            }

            return statusReply;
        }

        internal async Task<ListReply> GetScanListAsync(ListRequest request)
        {
            // When nothing was requested we default to returning all
            if (!request.Running && !request.Paused && !request.Finished && !request.Terminated)
            {
                request.Running = true;
                request.Paused = true;
                request.Finished = true;
                request.Terminated = true;
            }

            return await ScanEnumerationManager.EnumerateScansFromDiskAsync(
                StorageManager,
                request.Running,
                request.Paused,
                request.Finished,
                request.Terminated);
        }

        internal AuthenticationManager GetScanAuthenticationManager(Guid scanId)
        {
            if (scans.ContainsKey(scanId))
            {
                return scans[scanId].AuthenticationManager;
            }
            else
            {
                Log.Error("No authentication manager available for {ScanId}", scanId);
                throw new Exception($"No authentication manager available for {scanId}");
            }
        }

        internal CancellationTokenSource GetCancellationTokenSource(Guid scanId)
        {
            if (scans.ContainsKey(scanId))
            {
                return scans[scanId].CancellationTokenSource;
            }
            else
            {
                Log.Error("No cancellation token available for {ScanId}", scanId);
                throw new Exception($"No cancellation token available for {scanId}");
            }
        }

        internal void CancelScan(Guid scanId, bool all, IReadOnlyList<(Guid Id, Scan Instance)> targets = null)
        {
            if (targets != null)
            {
                foreach (var (id, expectedScan) in targets)
                {
                    Log.Information("Cancelling requests for assessment {ScanId}", id);
                    lock (scanListLock)
                    {
                        if (scans.TryGetValue(id, out Scan current) && ReferenceEquals(current, expectedScan))
                        {
                            current.CancellationTokenSource?.Cancel();
                        }
                    }
                }

                return;
            }

            if (all)
            {
                Log.Information("Cancelling requests for all pausing assessments");
                lock (scanListLock)
                {
                    foreach (var scan in scans)
                    {
                        if (scan.Value.Status == ScanStatus.Pausing)
                        {
                            scan.Value.CancellationTokenSource?.Cancel();
                        }
                    }
                }
            }
            else
            {
                Log.Information("Cancelling requests for assessment {ScanId}", scanId);
                lock (scanListLock)
                {
                    if (scans.TryGetValue(scanId, out Scan current))
                    {
                        current.CancellationTokenSource?.Cancel();
                    }
                }
            }
        }

        internal sealed record PauseTransitionOutcome(
            IReadOnlyList<(Guid Id, Scan Instance)> Targets,
            int AlreadyPausingCount,
            int TerminatedCount,
            int AlreadySettledCount);

        internal async Task<IReadOnlyList<(Guid Id, Scan Instance)>> SetPausingStatusAsync(
            Guid scanId,
            bool all,
            ScanStatus pauseMode,
            IReadOnlyList<(Guid Id, Scan Instance)> targets = null) =>
            (await SetPausingStatusWithOutcomeAsync(scanId, all, pauseMode, targets)).Targets;

        internal async Task<PauseTransitionOutcome> SetPausingStatusWithOutcomeAsync(
            Guid scanId,
            bool all,
            ScanStatus pauseMode,
            IReadOnlyList<(Guid Id, Scan Instance)> targets = null)
        {
            List<(Guid Id, Scan Instance)> scansToPause = new();
            if (targets != null)
            {
                scansToPause.AddRange(targets);
            }
            else if (all)
            {
                Log.Information("Setting {PauseMode} bit for all running assessments", pauseMode);
                lock (scanListLock)
                {
                    foreach (var scan in scans)
                    {
                        bool isCandidate = pauseMode == ScanStatus.Pausing
                            ? scan.Value.Status is ScanStatus.Queued or ScanStatus.Running or ScanStatus.Pausing
                            : scan.Value.Status == ScanStatus.Pausing;
                        if (isCandidate)
                        {
                            scansToPause.Add((scan.Key, scan.Value));
                        }
                    }
                }
            }
            else
            {
                Log.Information("Setting {PauseMode} bit for assessment {ScanId}", pauseMode, scanId);
                lock (scanListLock)
                {
                    if (scans.TryGetValue(scanId, out Scan target))
                    {
                        scansToPause.Add((scanId, target));
                    }
                }
            }

            List<(Guid Id, Scan Instance)> transitioned = new();
            int alreadyPausingCount = 0;
            int terminatedCount = 0;
            int alreadySettledCount = 0;
            try
            {
                foreach (var (id, expectedScan) in scansToPause)
                {
                    SemaphoreSlim gate = LifecycleGate(id);
                    await gate.WaitAsync();
                    try
                    {
                        Scan currentScan;
                        bool alreadyPausing = false;
                        bool resolvePendingTermination = false;
                        lock (scanListLock)
                        {
                            if (!scans.TryGetValue(id, out currentScan) || !ReferenceEquals(currentScan, expectedScan))
                            {
                                alreadySettledCount++;
                                continue;
                            }

                            // Pending durable termination takes precedence over Pause admission/settlement so a cancelled
                            // settlement-failed scan is never transitioned to Paused and evicted with lost termination intent.
                            if (currentScan.PendingTermination)
                            {
                                if (currentScan.Status is ScanStatus.Finished or ScanStatus.Paused or ScanStatus.Terminated)
                                {
                                    currentScan.PendingTermination = false;
                                    if (currentScan.Status == ScanStatus.Terminated) terminatedCount++;
                                    else alreadySettledCount++;
                                    continue;
                                }

                                resolvePendingTermination = true;
                            }
                            else if (pauseMode == ScanStatus.Pausing)
                            {
                                // Pausing transitions Queued/Running scans AND idempotently recovers an interrupted
                                // Pausing scan whose prior pause operation is no longer active (per-instance ownership
                                // prevents two concurrent pause RPCs from settling the same scan twice).
                                if (currentScan.PauseOperationActive)
                                {
                                    alreadyPausingCount++;
                                    continue;
                                }

                                if (currentScan.Status is not (ScanStatus.Queued or ScanStatus.Running or ScanStatus.Pausing))
                                {
                                    if (currentScan.Status == ScanStatus.Terminated) terminatedCount++;
                                    else alreadySettledCount++;
                                    continue;
                                }

                                alreadyPausing = currentScan.Status == ScanStatus.Pausing;
                                currentScan.PauseOperationActive = true;
                            }
                            else if (pauseMode == ScanStatus.Paused)
                            {
                                if (currentScan.Status != ScanStatus.Pausing ||
                                    (targets != null && !currentScan.PauseOperationActive))
                                {
                                    if (currentScan.Status == ScanStatus.Terminated) terminatedCount++;
                                    else alreadySettledCount++;
                                    continue;
                                }
                            }
                            else if (pauseMode == ScanStatus.Terminated)
                            {
                                if (currentScan.Status == ScanStatus.Finished ||
                                    ((all || targets != null) && currentScan.Status != ScanStatus.Pausing) ||
                                    (targets != null && !currentScan.PauseOperationActive))
                                {
                                    if (currentScan.Status == ScanStatus.Terminated) terminatedCount++;
                                    else alreadySettledCount++;
                                    continue;
                                }
                            }
                        }

                        if (resolvePendingTermination)
                        {
                            ScanStatus terminated = await ActiveStorageManager.SetScanStatusAsync(id, ScanStatus.Terminated);
                            lock (scanListLock)
                            {
                                if (scans.TryGetValue(id, out Scan latest) && ReferenceEquals(latest, currentScan))
                                {
                                    latest.Status = terminated;
                                    latest.PendingTermination = false;
                                    latest.PauseOperationActive = false;
                                }
                            }

                            if (terminated == ScanStatus.Terminated) terminatedCount++;
                            else alreadySettledCount++;

                            if (terminated is ScanStatus.Terminated or ScanStatus.Finished &&
                                !currentScan.PostScanRunning &&
                                currentScan.ActiveSiteWorkers == 0)
                            {
                                scans.TryRemove(new KeyValuePair<Guid, Scan>(id, currentScan));
                            }

                            continue;
                        }

                        // LifecycleGate(id) blocks worker admission until SetScanStatusAsync commits or throws,
                        // so failed pause persistence never discards queued work or leaves Status == Pausing.
                        ScanStatus persisted;
                        try
                        {
                            persisted = alreadyPausing
                                ? ScanStatus.Pausing
                                : await ActiveStorageManager.SetScanStatusAsync(id, pauseMode);
                        }
                        catch
                        {
                            if (pauseMode == ScanStatus.Pausing)
                            {
                                lock (scanListLock)
                                {
                                    currentScan.PauseOperationActive = false;
                                }
                            }

                            throw;
                        }

                        lock (scanListLock)
                        {
                            if (scans.TryGetValue(id, out Scan latest) && ReferenceEquals(latest, currentScan))
                            {
                                latest.Status = persisted;
                                if (pauseMode is ScanStatus.Paused or ScanStatus.Terminated)
                                {
                                    latest.PauseOperationActive = false;
                                }
                            }
                        }

                        if (persisted == pauseMode)
                        {
                            transitioned.Add((id, currentScan));
                        }
                        else if (persisted == ScanStatus.Terminated)
                        {
                            terminatedCount++;
                        }
                        else
                        {
                            alreadySettledCount++;
                        }

                        if (persisted is ScanStatus.Paused or ScanStatus.Terminated)
                        {
                            try
                            {
                                currentScan.CancellationTokenSource?.Cancel();
                            }
                            catch (ObjectDisposedException)
                            {
                            }

                            if (!currentScan.PostScanRunning && currentScan.ActiveSiteWorkers == 0)
                            {
                                scans.TryRemove(new KeyValuePair<Guid, Scan>(id, currentScan));
                            }
                        }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
            }
            catch
            {
                if (pauseMode == ScanStatus.Pausing)
                {
                    ReleasePauseOwnership(transitioned);
                }

                throw;
            }

            if (pauseMode == ScanStatus.Paused || pauseMode == ScanStatus.Terminated)
            {
                ClearFinishedOrPausedOrTerminatedScansFromMemory();
            }

            return new PauseTransitionOutcome(transitioned, alreadyPausingCount, terminatedCount, alreadySettledCount);
        }

        internal void ReleasePauseOwnership(IReadOnlyList<(Guid Id, Scan Instance)> targets)
        {
            if (targets == null || targets.Count == 0)
                return;
            lock (scanListLock)
            {
                foreach (var (_, instance) in targets)
                {
                    instance.PauseOperationActive = false;
                }
            }
        }

        internal bool HasActivePauseOperation(Guid scanId, bool all)
        {
            lock (scanListLock)
            {
                if (all)
                {
                    return scans.Values.Any(s => s.PauseOperationActive);
                }

                return scans.TryGetValue(scanId, out Scan scan) && scan.PauseOperationActive;
            }
        }

        internal bool IsPausing(Guid scanId)
        {
            // Import to also protect this operation via the scan list lock as otherwise it can result in deadlocks
            lock (scanListLock)
            {
                if (scans.TryGetValue(scanId, out Scan scan))
                {
                    return scan.Status == ScanStatus.Pausing ||
                           scan.Status == ScanStatus.Paused ||
                           scan.Status == ScanStatus.Terminated;
                }
            }

            Log.Warning(
                "Error while running IsPausing for assessment {ScanId}. Error = assessment if not listed yet",
                scanId);
            return false;
        }

        internal async Task<bool> IsActiveScanTokenAsync(Guid scanId, CancellationToken expectedToken)
        {
            if (expectedToken.IsCancellationRequested)
                return false;
            SemaphoreSlim gate = LifecycleGate(scanId);
            await gate.WaitAsync();
            try
            {
                lock (scanListLock)
                {
                    return scans.TryGetValue(scanId, out Scan scan) &&
                           !scan.PendingTermination &&
                           scan.Status is ScanStatus.Queued or ScanStatus.Running &&
                           scan.CancellationTokenSource != null &&
                           scan.CancellationTokenSource.Token == expectedToken;
                }
            }
            finally
            {
                gate.Release();
            }
        }

        internal async Task<Scan> TryEnterSiteWorkerAsync(Guid scanId, CancellationToken expectedToken)
        {
            if (expectedToken.IsCancellationRequested)
                return null;
            SemaphoreSlim gate = LifecycleGate(scanId);
            await gate.WaitAsync();
            try
            {
                lock (scanListLock)
                {
                    if (!scans.TryGetValue(scanId, out Scan scan) ||
                        scan.PendingTermination ||
                        scan.Status is not (ScanStatus.Queued or ScanStatus.Running) ||
                        scan.CancellationTokenSource == null ||
                        scan.CancellationTokenSource.Token != expectedToken)
                    {
                        return null;
                    }

                    scan.EnterSiteWorker();
                    return scan;
                }
            }
            finally
            {
                gate.Release();
            }
        }

        internal async Task TryTerminateOnSettlementFailureAsync(Guid scanId, CancellationToken expectedToken)
        {
            try
            {
                SemaphoreSlim gate = LifecycleGate(scanId);
                await gate.WaitAsync();
                try
                {
                    Scan liveScan;
                    lock (scanListLock)
                    {
                        if (!scans.TryGetValue(scanId, out liveScan) ||
                            liveScan.CancellationTokenSource == null ||
                            liveScan.CancellationTokenSource.Token != expectedToken ||
                            liveScan.Status is ScanStatus.Finished or ScanStatus.Paused or ScanStatus.Terminated)
                        {
                            return;
                        }

                        // Record durable termination intent independently of the worker token so AutoUpdateRunningScansAsync
                        // keeps retrying SetScanStatusAsync(Terminated) if storage is currently unavailable.
                        liveScan.PendingTermination = true;
                    }

                    try
                    {
                        liveScan.CancellationTokenSource.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    ScanStatus persisted = await ActiveStorageManager.SetScanStatusAsync(scanId, ScanStatus.Terminated);
                    lock (scanListLock)
                    {
                        if (scans.TryGetValue(scanId, out Scan current) && ReferenceEquals(current, liveScan))
                        {
                            current.Status = persisted;
                            current.PendingTermination = false;
                        }
                    }
                }
                finally
                {
                    gate.Release();
                }
            }
            catch (Exception ex)
            {
                Log.Error(
                    ex,
                    "Failed to terminate assessment {ScanId} after durable site-settlement failure; completion monitor will retry",
                    scanId);
            }
        }

        internal async Task<bool> RetryPendingTerminationAsync(Guid scanId)
        {
            SemaphoreSlim gate = LifecycleGate(scanId);
            await gate.WaitAsync();
            try
            {
                Scan liveScan;
                lock (scanListLock)
                {
                    if (!scans.TryGetValue(scanId, out liveScan) || !liveScan.PendingTermination)
                    {
                        return false;
                    }

                    if (liveScan.Status is ScanStatus.Finished or ScanStatus.Paused or ScanStatus.Terminated)
                    {
                        liveScan.PendingTermination = false;
                        return true;
                    }
                }

                ScanStatus persisted = await ActiveStorageManager.SetScanStatusAsync(scanId, ScanStatus.Terminated);
                lock (scanListLock)
                {
                    if (scans.TryGetValue(scanId, out Scan current) && ReferenceEquals(current, liveScan))
                    {
                        current.Status = persisted;
                        current.PendingTermination = false;
                    }
                }

                return true;
            }
            finally
            {
                gate.Release();
            }
        }

        internal bool ScanExists(Guid scanId)
        {
            // Ensure the in-memory table is updated to avoid adding duplicate entries
            ClearFinishedOrPausedOrTerminatedScansFromMemory();

            return scans.ContainsKey(scanId);
        }

        internal async Task PrepareDatabaseForPauseAsync(
            Guid scanId,
            bool all,
            IReadOnlyList<(Guid Id, Scan Instance)> targets = null)
        {
            List<(Guid Id, Scan Instance)> scansToPause = new();
            if (targets != null)
            {
                scansToPause.AddRange(targets);
            }
            else if (all)
            {
                lock (scanListLock)
                {
                    foreach (var scan in scans)
                    {
                        if (scan.Value.Status == ScanStatus.Pausing)
                        {
                            scansToPause.Add((scan.Key, scan.Value));
                        }
                    }
                }
            }
            else
            {
                lock (scanListLock)
                {
                    if (scans.TryGetValue(scanId, out Scan target) && target.Status == ScanStatus.Pausing)
                    {
                        scansToPause.Add((scanId, target));
                    }
                }
            }

            foreach (var (id, expectedScan) in scansToPause)
            {
                SemaphoreSlim gate = LifecycleGate(id);
                await gate.WaitAsync();
                try
                {
                    lock (scanListLock)
                    {
                        if (!scans.TryGetValue(id, out Scan current) ||
                            !ReferenceEquals(current, expectedScan) ||
                            current.Status != ScanStatus.Pausing ||
                            (targets != null && !current.PauseOperationActive) ||
                            current.PostScanRunning ||
                            current.ActiveSiteWorkers > 0)
                        {
                            continue;
                        }
                    }

                    await ActiveStorageManager.ConsolidatedScanToEnableRestartAsync(id);
                }
                finally
                {
                    gate.Release();
                }
            }
        }

        internal async Task<bool> WaitForPendingWebScansAsync(
            Guid scanId,
            bool all,
            int maxChecks = 30,
            int delay = 10,
            IReadOnlyList<(Guid Id, Scan Instance)> targets = null)
        {
            bool pendingWebScans = true;
            int checksDone = 0;

            List<(Guid Id, Scan Instance)> scansToPause = new();
            if (targets != null)
            {
                scansToPause.AddRange(targets);
            }
            else if (all)
            {
                lock (scanListLock)
                {
                    foreach (var scan in scans)
                    {
                        if (scan.Value.Status == ScanStatus.Pausing)
                        {
                            scansToPause.Add((scan.Key, scan.Value));
                        }
                    }
                }
            }
            else
            {
                lock (scanListLock)
                {
                    if (scans.TryGetValue(scanId, out Scan target))
                    {
                        scansToPause.Add((scanId, target));
                    }
                }
            }

            // No point in waiting if there are no scans to inspect
            if (scansToPause.Count == 0)
            {
                return true;
            }

            do
            {
                Log.Information("Check for running web assessments for assessment {ScanId}", all ? "*ALL*" : scanId);

                foreach (var (id, expectedScan) in scansToPause)
                {
                    // Check for pending web scans, active admitted site workers, or active post-scan finalization
                    bool owned = false;
                    bool inFlightWork = false;
                    lock (scanListLock)
                    {
                        if (scans.TryGetValue(id, out Scan live) && ReferenceEquals(live, expectedScan))
                        {
                            owned = true;
                            inFlightWork = live.PostScanRunning || live.ActiveSiteWorkers > 0;
                        }
                    }

                    if (!owned)
                    {
                        pendingWebScans = false;
                        continue;
                    }

                    pendingWebScans = inFlightWork || await ActiveStorageManager.HasRunningWebScansAsync(id);

                    // One of the scans being paused has pending web scans, no need to check the others 
                    if (pendingWebScans)
                    {
                        break;
                    }
                }

                if (pendingWebScans)
                {
                    Log.Information(
                        "Running web assessments for assessment {ScanId}, waiting {Delay} seconds",
                        all ? "*ALL*" : scanId,
                        delay);
                    checksDone++;
                    await Task.Delay(TimeSpan.FromSeconds(delay));
                }
            } while (pendingWebScans && checksDone <= maxChecks);

            // return false if there are still pending web scans
            return !pendingWebScans;
        }

        internal async Task<ScanStatus> UpdateScanStatusAsync(
            Guid scanId,
            ScanStatus scanStatus,
            CancellationToken? expectedToken = null)
        {
            Log.Information("Updating assessment status for assessment {ScanId} to {ScanStatus}", scanId, scanStatus);

            ScanStatus persistedStatus;
            bool databaseUpdated;
            SemaphoreSlim gate = LifecycleGate(scanId);
            await gate.WaitAsync();
            try
            {
                (persistedStatus, databaseUpdated) = await PersistAndApplyStatusLockedAsync(
                    scanId,
                    expectedScan: null,
                    expectedToken,
                    scanStatus);
            }
            finally
            {
                gate.Release();
            }

            if (databaseUpdated)
            {
                // Add a short delay outside the per-scan lifecycle gate
                await Task.Delay(TimeSpan.FromMilliseconds(500));
            }

            return persistedStatus;
        }

        private async Task<(ScanStatus EffectiveStatus, bool DatabaseUpdated)> PersistAndApplyStatusLockedAsync(
            Guid scanId,
            Scan expectedScan,
            CancellationToken? expectedToken,
            ScanStatus requestedStatus)
        {
            Scan liveScan;
            ScanStatus currentStatus;
            bool databaseUpdateNeeded = false;
            lock (scanListLock)
            {
                if (!scans.TryGetValue(scanId, out liveScan))
                {
                    // Evicted scans never admit Running transitions or overwrite persisted status.
                    return (ScanStatus.Terminated, false);
                }

                if (expectedScan != null && !ReferenceEquals(liveScan, expectedScan))
                {
                    return (ScanStatus.Terminated, false);
                }

                if (expectedToken.HasValue &&
                    (expectedToken.Value.IsCancellationRequested ||
                     liveScan.CancellationTokenSource == null ||
                     liveScan.CancellationTokenSource.Token != expectedToken.Value))
                {
                    return (ScanStatus.Terminated, false);
                }

                currentStatus = liveScan.Status;
                if (requestedStatus == ScanStatus.Running &&
                    liveScan.Status is ScanStatus.Pausing or ScanStatus.Paused or ScanStatus.Terminated or ScanStatus.Finished)
                {
                    return (liveScan.Status, false);
                }

                if (liveScan.Status != requestedStatus)
                {
                    databaseUpdateNeeded = true;
                }
            }

            if (!databaseUpdateNeeded)
            {
                return (currentStatus, false);
            }

            Log.Information(
                "Updating assessment status for assessment {ScanId} to {ScanStatus} in database",
                scanId,
                requestedStatus);
            ScanStatus persistedStatus = await ActiveStorageManager.SetScanStatusAsync(scanId, requestedStatus);
            lock (scanListLock)
            {
                if (scans.TryGetValue(scanId, out Scan current) && ReferenceEquals(current, liveScan))
                {
                    if (persistedStatus != ScanStatus.Running ||
                        current.Status is not (ScanStatus.Pausing or ScanStatus.Paused or ScanStatus.Terminated or ScanStatus.Finished))
                    {
                        current.Status = persistedStatus;
                    }

                    currentStatus = current.Status;
                }
                else
                {
                    currentStatus = persistedStatus;
                }
            }

            return (currentStatus, true);
        }

        internal void SiteCollectionScanned(Guid scanId, CancellationToken? expectedToken = null)
        {
            lock (scanListLock)
            {
                if (scans.TryGetValue(scanId, out Scan scan) &&
                    (!expectedToken.HasValue ||
                     (scan.CancellationTokenSource != null && scan.CancellationTokenSource.Token == expectedToken.Value)))
                {
                    scan.SiteCollectionWasScanned();
                }
            }

            Log.Information("A site collection was fully assessed for assessment {ScanId}", scanId);
        }

        private void RequestWasThrottled(Guid scanId, int waitTimeInSeconds)
        {
            lock (scanListLock)
            {
                scans[scanId].RequestWasThrottled(waitTimeInSeconds);
            }
        }

        private void RequestsWasRetriedDueToNetworkIssues(Guid scanId, int waitTimeInSeconds)
        {
            lock (scanListLock)
            {
                scans[scanId].RequestsWasRetriedDueToNetworkIssues(waitTimeInSeconds);
            }
        }

        private void HandleRetryEvent(IRetryEvent eventName)
        {
            // Skip the retries due to network issues (socket exceptions)
            if (eventName != null)
            {
                // Folder listing sends its requests on its own transport. It leaves a throttled host alone for
                // the time the server directed, the same as the request that was throttled here.
                PnP.Scanning.Core.Discovery.SharePointRestThrottlePolicy.HoldCollectionFor(eventName);

                if (eventName.Properties.TryGetValue(Constants.PnPContextPropertyScanId, out object scanIdObject) &&
                    Guid.TryParse(scanIdObject?.ToString(), out Guid scanId))
                {
                    if (eventName.HttpStatusCode == 429 || eventName.HttpStatusCode == 503 ||
                        eventName.HttpStatusCode == 504)
                    {
                        RequestWasThrottled(scanId, eventName.WaitTime);
                        Log.Warning(
                            "[Throttling] request {Request} for assessment {ScanId}",
                            eventName.Request,
                            scanId);
                        return;
                    }
                    else if (eventName.Exception != null)
                    {
                        RequestsWasRetriedDueToNetworkIssues(scanId, eventName.WaitTime);
                        Log.Warning("[Retry] request {Request} for assessment {ScanId}", eventName.Request, scanId);
                        return;
                    }
                    else
                    {
                        Log.Warning(
                            "[Retry] request {Request} for assessment {ScanId}, http status code is {StatusCode} and no exception set",
                            eventName.Request,
                            scanId,
                            eventName.HttpStatusCode);
                        return;
                    }
                }

                Log.Warning("[Retry] request, no assessment id information found!");
            }
        }

        private void HandleRateLimitUpdateEvent(IRateLimitEvent rateLimitEvent)
        {
            rateLimiter.UpdateWindow(rateLimitEvent);
        }

        private async Task HandleRateLimitUpdateEventAsync(CancellationToken cancellationToken)
        {
            await rateLimiter.WaitAsync(cancellationToken);
        }

        internal int NumberOfScansRunning()
        {
            int running = 0;
            foreach (var scan in scans.ToList())
            {
                if (scan.Value.Status == ScanStatus.Queued || scan.Value.Status == ScanStatus.Running)
                {
                    running++;
                }
            }

            return running;
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private void OnStopping()
        {
            Log.Information("Kestrel is stopping");

            // Mark what's running as terminated since we're killing the server process
            MarkRunningScansAsTerminatedAsync().GetAwaiter().GetResult();

            Log.Warning("Running assessments marked as terminated, Kestrel can shutdown now");
        }

        /// <summary>
        /// Clears the current retained manager reference after its host stops.
        /// </summary>
        private void OnStopped()
        {
            Interlocked.CompareExchange(ref current, null, this);
            Log.Information("Kestrel stopped");
        }

        private async Task AutoUpdateRunningScansAsync()
        {
            bool busy = true;
            while (busy)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(2000));

                List<Guid> scansToMarkAsDone = new();
                List<Guid> scansPendingTermination = new();

                foreach (var scan in scans.ToList())
                {
                    if (scan.Value.PendingTermination &&
                        scan.Value.ActiveSiteWorkers == 0 &&
                        scan.Value.Status is ScanStatus.Queued or ScanStatus.Running or ScanStatus.Pausing)
                    {
                        scansPendingTermination.Add(scan.Value.Id);
                    }
                    else if (!scan.Value.PendingTermination &&
                             (scan.Value.Status == ScanStatus.Queued || scan.Value.Status == ScanStatus.Running) &&
                             scan.Value.SiteCollectionsScanned == scan.Value.SiteCollectionsToScan)
                    {
                        scansToMarkAsDone.Add(scan.Value.Id);
                    }
                }

                foreach (var scanId in scansPendingTermination)
                {
                    try
                    {
                        await RetryPendingTerminationAsync(scanId);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(
                            ex,
                            "Deferred termination retry failed for assessment {ScanId}. Error: {Error}",
                            scanId,
                            ex.Message);
                    }
                }

                foreach (var scanId in scansToMarkAsDone)
                {
                    try
                    {
                        await CompleteDoneScanAsync(scanId);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(
                            ex,
                            "Completion monitor failed for assessment {ScanId}. Error: {Error}",
                            scanId,
                            ex.Message);
                    }
                }
            }
        }

        internal async Task<ScanStatus> CompleteDoneScanAsync(Guid scanId)
        {
            SemaphoreSlim gate = LifecycleGate(scanId);
            Scan liveScan;
            await gate.WaitAsync();
            try
            {
                lock (scanListLock)
                {
                    if (!scans.TryGetValue(scanId, out liveScan))
                    {
                        return ScanStatus.Terminated;
                    }

                    if (liveScan.Status is not (ScanStatus.Queued or ScanStatus.Running))
                    {
                        return liveScan.Status;
                    }

                    liveScan.PostScanRunning = true;
                }
            }
            finally
            {
                gate.Release();
            }

            bool ownedSettlement = false;
            ScanStatus finalStatus = ScanStatus.Terminated;
            bool postScanFailed = false;
            try
            {
                // Run post scanning step outside the per-scan lifecycle gate so Pause can set Pausing and wait on PostScanRunning.
                var scanner = ScannerBase.NewScanner(
                    this,
                    ActiveStorageManager,
                    contextFactory,
                    scanId,
                    liveScan.FirstSiteCollection,
                    "/",
                    null,
                    liveScan.Options,
                    null,
                    null);
                if (scanner != null)
                {
                    try
                    {
                        await ActiveStorageManager.SetPostScanStatusAsync(scanId, SiteWebStatus.Running);
                        await scanner.PostScanningAsync();
                        await ActiveStorageManager.SetPostScanStatusAsync(scanId, SiteWebStatus.Finished);
                    }
                    catch (Exception ex)
                    {
                        // The post scan failed, log accordingly
                        postScanFailed = true;
                        Log.Error(
                            ex,
                            "Post assessment task for assessment {ScanId} failed. Error: {Error}",
                            scanId,
                            ex.Message);
                        if (liveScan.Options is ClassicOptions)
                        {
                            try
                            {
                                await ActiveStorageManager.SetPostScanStatusAsync(scanId, SiteWebStatus.Failed);
                            }
                            catch (Exception statusEx)
                            {
                                Log.Error(
                                    statusEx,
                                    "Could not persist failed post-scan status for assessment {ScanId}",
                                    scanId);
                            }
                        }
                        else
                        {
                            await ActiveStorageManager.SetPostScanStatusAsync(scanId, SiteWebStatus.Failed);
                        }
                    }
                }

                await gate.WaitAsync();
                try
                {
                    bool isClassic = liveScan.Options is ClassicOptions;
                    lock (scanListLock)
                    {
                        if (!scans.TryGetValue(scanId, out Scan currentScan) ||
                            !ReferenceEquals(currentScan, liveScan))
                        {
                            // Evicted or replaced by a restarted scan while post-scanning ran; do not touch SQLite or the new scan.
                            return ScanStatus.Terminated;
                        }

                        // Already-terminated or already-paused assessments never get overwritten by late completion.
                        if (currentScan.Status is ScanStatus.Paused or ScanStatus.Terminated or ScanStatus.Finished)
                        {
                            return currentScan.Status;
                        }

                        // Failed Classic post-scan takes precedence over a concurrent Pause (Pausing) so an
                        // incomplete summary rebuild always settles Terminated instead of exportable Paused.
                        // Successful non-Classic post-scan completes Finished even during Pausing so zero-pending-site
                        // non-Classic assessments are never stranded in an unrestartable Paused -> Queued state.
                        if (isClassic && !postScanFailed && currentScan.Status == ScanStatus.Pausing)
                        {
                            return currentScan.Status;
                        }
                    }

                    ownedSettlement = true;
                    if (postScanFailed && isClassic)
                    {
                        (finalStatus, _) = await PersistAndApplyStatusLockedAsync(
                            scanId,
                            liveScan,
                            expectedToken: null,
                            ScanStatus.Terminated);
                    }
                    else
                    {
                        await PersistAndApplyStatusLockedAsync(
                            scanId,
                            liveScan,
                            expectedToken: null,
                            ScanStatus.Finished);

                        finalStatus = await ActiveStorageManager.EndScanAsync(scanId);
                        lock (scanListLock)
                        {
                            if (scans.TryGetValue(scanId, out Scan endedScan) &&
                                ReferenceEquals(endedScan, liveScan))
                            {
                                endedScan.Status = finalStatus;
                            }
                        }
                    }
                }
                finally
                {
                    gate.Release();
                }
            }
            finally
            {
                lock (scanListLock)
                {
                    liveScan.PostScanRunning = false;
                }
            }

            if (ownedSettlement && telemetryManager != null)
            {
                await telemetryManager.LogScanEndAsync(scanId);
            }

            return finalStatus;
        }

        internal async Task MarkRunningScansAsTerminatedAsync()
        {
            var listedScans = await ScanEnumerationManager.EnumerateScansFromDiskAsync(
                ActiveStorageManager,
                true,
                false,
                false,
                false);

            int count = 0;
            foreach (var scan in listedScans.Status)
            {
                Guid scanId = Guid.Parse(scan.Id);
                SemaphoreSlim gate = LifecycleGate(scanId);
                await gate.WaitAsync();
                try
                {
                    Scan liveScan;
                    lock (scanListLock)
                    {
                        if (scans.TryGetValue(scanId, out liveScan) && liveScan.Status == ScanStatus.Finished)
                        {
                            continue;
                        }
                    }

                    Log.Information("Marking assessment {ScanId} as Terminated", scan.Id);
                    ScanStatus persisted = await ActiveStorageManager.SetScanStatusAsync(scanId, ScanStatus.Terminated);
                    lock (scanListLock)
                    {
                        if (scans.TryGetValue(scanId, out Scan current) &&
                            (liveScan == null || ReferenceEquals(current, liveScan)))
                        {
                            current.Status = persisted;
                            if (persisted == ScanStatus.Terminated)
                            {
                                try
                                {
                                    current.CancellationTokenSource?.Cancel();
                                }
                                catch (ObjectDisposedException)
                                {
                                }
                            }
                        }
                    }

                    if (persisted == ScanStatus.Terminated)
                    {
                        count++;
                    }
                }
                finally
                {
                    gate.Release();
                }
            }

            Log.Information("{Count} assessments are marked as terminated", count);
        }

        private async Task ClearFinishedOrPausedOrTerminatedScansFromMemoryAsync()
        {
            bool busy = true;
            while (busy)
            {
                // Check runs once per minute
                await Task.Delay(TimeSpan.FromMinutes(1));

                ClearFinishedOrPausedOrTerminatedScansFromMemory();
            }
        }

        private void ClearFinishedOrPausedOrTerminatedScansFromMemory()
        {
            // Clear scan list
            foreach (var scan in scans.ToList())
            {
                if (!scan.Value.PostScanRunning &&
                    scan.Value.ActiveSiteWorkers == 0 &&
                    (scan.Value.Status == ScanStatus.Finished || scan.Value.Status == ScanStatus.Paused ||
                     scan.Value.Status == ScanStatus.Terminated))
                {
                    if (scans.TryRemove(scan))
                    {
                        Log.Information(
                            "Removing finished/paused/terminated assessment {ScanId} from the memory list",
                            scan.Key);

                        // Clear cached data for removed scan
                        foreach (var cacheEntry in Cache)
                        {
                            if (cacheEntry.Key.StartsWith($"{scan.Key}-"))
                            {
                                if (Cache.TryRemove(cacheEntry))
                                {
                                    Log.Information(
                                        "Removing cache key {Key} for finished assessment {ScanId} from the memory list",
                                        cacheEntry.Key,
                                        scan.Key);
                                }
                                else
                                {
                                    Log.Warning(
                                        "Failed removing cache key {Key} for finished assessment {ScanId} from the memory list",
                                        cacheEntry.Key,
                                        scan.Key);
                                }
                            }
                        }
                    }
                    else
                    {
                        Log.Warning("Failed removing finished assessment {ScanId} from the memory list", scan.Key);
                    }
                }
            }
        }

        private async Task PersistCacheDataAsync(Guid scanId)
        {
            Dictionary<string, string> cacheData = new();

            // Get the cache data relavent for the scan to work with
            foreach (var cacheEntry in Cache.ToList())
            {
                if (cacheEntry.Key.StartsWith($"{scanId}-"))
                {
                    cacheData[cacheEntry.Key] = cacheEntry.Value;
                }
            }

            if (cacheData.Count > 0)
            {
                Log.Information(
                    "For assessment {ScanId} {Count} cache items will be persisted",
                    scanId,
                    cacheData.Count);
                await StorageManager.StoreCacheResultsAsync(scanId, cacheData);
            }
        }

        private async Task LoadCachedDataAsync(Guid scanId)
        {
            var cacheData = await StorageManager.LoadCacheResultsAsync(scanId);
            if (cacheData != null && cacheData.Count > 0)
            {
                foreach (var cacheEntry in cacheData)
                {
                    if (Cache.TryAdd(cacheEntry.Key, cacheEntry.Value))
                    {
                        Log.Information(
                            "For assessment {ScanId} cache key {Key} was restored with value {Value}",
                            scanId,
                            cacheEntry.Key,
                            cacheEntry.Value);
                    }
                    else
                    {
                        Log.Warning(
                            "For assessment {ScanId} cache key {Key} was not restored with value {Value}",
                            scanId,
                            cacheEntry.Key,
                            cacheEntry.Value);
                    }
                }
            }
        }
    }
}