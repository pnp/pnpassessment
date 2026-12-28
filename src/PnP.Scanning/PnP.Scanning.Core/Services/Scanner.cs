using PnP.Scanning.Core.ClassicPages;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using PnP.Scanning.Core.Authentication;
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Pipeline.Orchestration;
using Serilog;
using System.Runtime.InteropServices;

namespace PnP.Scanning.Core.Services
{
    /// <summary>
    /// Scanner GRPC server
    /// </summary>
    internal sealed class Scanner : PnPScanner.PnPScannerBase
    {
        private readonly Lazy<ScanManager> legacyScanManager;
        private readonly IServiceProvider services;
        private readonly PipelineCoordinator pipeline;
        private ScanManager scanManager => legacyScanManager.Value;
        private SiteEnumerationManager siteEnumerationManager => services.GetRequiredService<SiteEnumerationManager>();
        private ReportManager reportManager => services.GetRequiredService<ReportManager>();
        private TelemetryManager telemetryManager => services.GetRequiredService<TelemetryManager>();
        private readonly IHost kestrelWebServer;

        private IDataProtectionProvider dataProtectionProvider =>
            services.GetRequiredService<IDataProtectionProvider>();

        /// <summary>
        /// Binds the pipeline coordinator and host and defers legacy scan manager construction until a legacy request needs it.
        /// </summary>
        public Scanner(PipelineCoordinator coordinator, IHost host, IServiceProvider serviceProvider)
        {
            // Kestrel
            kestrelWebServer = host;
            services = serviceProvider;
            pipeline = coordinator;
            legacyScanManager = new Lazy<ScanManager>(() => services.GetRequiredService<ScanManager>());
            // A finished pipeline assessment sends the same done event a finished retained assessment sends.
            pipeline.AssessmentFinished = assessmentId =>
                SendTelemetryAsync(telemetry => telemetry.LogScanEndAsync(assessmentId));
        }

        /// <summary>
        /// Sends one event through the existing telemetry service. A host without that service sends nothing, and a
        /// failure to send is logged and leaves the calling command unaffected.
        /// </summary>
        private async Task SendTelemetryAsync(Func<TelemetryManager, Task> send)
        {
            try
            {
                TelemetryManager telemetry = services.GetService<TelemetryManager>();
                if (telemetry != null)
                {
                    await send(telemetry);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not send telemetry event");
            }
        }

        /// <summary>
        /// Combines pipeline record progress with already initialized retained assessment status.
        /// </summary>
        public override async Task<StatusReply> Status(StatusRequest request, ServerCallContext context)
        {
            Log.Information("Status {Message} received", request.Message);
            // Don't send telemetry event here as status is called automatically in a loop from the CLI
            StatusReply reply = await pipeline.StatusAsync(context.CancellationToken);
            if (legacyScanManager.IsValueCreated)
                reply.Status.AddRange((await scanManager.GetScanStatusAsync()).Status);
            return reply;
        }

        /// <summary>
        /// Combines persisted pipeline and historical assessment listings without constructing online scan services.
        /// </summary>
        public override async Task<ListReply> List(ListRequest request, ServerCallContext context)
        {
            Log.Information("List request received");
            ListReply reply = await pipeline.ListAsync(request, context.CancellationToken);
            bool all = !request.Running && !request.Paused && !request.Finished && !request.Terminated;
            ListReply legacy = await ScanEnumerationManager.EnumerateScansFromDiskAsync(
                null,
                all || request.Running,
                all || request.Paused,
                all || request.Finished,
                all || request.Terminated);
            reply.Status.AddRange(legacy.Status);
            await SendTelemetryAsync(telemetry => telemetry.LogEventAsync(Guid.Empty, TelemetryEvent.List));
            return reply;
        }

        /// <summary>
        /// Routes pause requests to pipeline phase control or the existing legacy cancellation and persistence path.
        /// </summary>
        public override async Task Pause(
            PauseRequest request,
            IServerStreamWriter<PauseStatus> responseStream,
            ServerCallContext context)
        {
            if (!Guid.TryParse(request.Id, out Guid scanId))
            {
                await responseStream.WriteAsync(
                    new PauseStatus
                    {
                        Status = $"Passed assessment id {request.Id} is invalid", Type = Constants.MessageError
                    });
            }
            else
            {
                if (request.All || await pipeline.OwnsAssessmentAsync(scanId, context.CancellationToken))
                {
                    try
                    {
                        await pipeline.PauseAsync(scanId, request.All, context.CancellationToken);
                        await responseStream.WriteAsync(
                            new PauseStatus { Status = "Pipeline phases paused at committed checkpoints" });
                        if (!request.All)
                        {
                            await SendTelemetryAsync(telemetry =>
                                telemetry.LogScanEventAsync(scanId, TelemetryEvent.Pause));
                        }
                    }
                    catch (Exception ex)
                    {
                        await responseStream.WriteAsync(
                            new PauseStatus { Status = ex.Message, Type = Constants.MessageError });
                    }

                    if (!request.All || !legacyScanManager.IsValueCreated) return;
                }

                // check if the passed scan id is valid one
                if (!request.All && !scanManager.ScanExists(scanId))
                {
                    await responseStream.WriteAsync(
                        new PauseStatus
                        {
                            Status = $"Provided assessment id {scanId} is invalid", Type = Constants.MessageError
                        });

                    Log.Warning("Provided assessment id {ScanId} is not known as running assessment", scanId);
                    return;
                }

                await responseStream.WriteAsync(new PauseStatus { Status = "Start pausing" });

                // Start the pausing and pin the exact scan instances being drained/consolidated/settled
                var admit = await scanManager.SetPausingStatusWithOutcomeAsync(scanId, request.All, Storage.ScanStatus.Pausing);
                var pausedTargets = admit.Targets;
                try
                {
                    if (admit.TerminatedCount > 0)
                    {
                        await responseStream.WriteAsync(
                            new PauseStatus
                            {
                                Status = $"{admit.TerminatedCount} assessment(s) settled as Terminated instead of Paused",
                                Type = Constants.MessageWarning,
                            });
                    }

                    if (admit.AlreadyPausingCount > 0)
                    {
                        await responseStream.WriteAsync(
                            new PauseStatus
                            {
                                Status = $"{admit.AlreadyPausingCount} assessment(s) already have a pause operation in progress",
                                Type = Constants.MessageWarning,
                            });
                    }

                    if (pausedTargets.Count == 0)
                    {
                        if (admit.TerminatedCount == 0 && admit.AlreadyPausingCount == 0)
                        {
                            await responseStream.WriteAsync(
                                new PauseStatus
                                {
                                    Status = "No active assessments were eligible to pause",
                                    Type = Constants.MessageWarning,
                                });
                        }

                        return;
                    }

                    await responseStream.WriteAsync(
                        new PauseStatus { Status = "Waiting for running web assessments to complete..." });

                    // Wait for running web scans to complete
                    bool waitSucceeded = await scanManager.WaitForPendingWebScansAsync(
                        scanId,
                        request.All
#if DEBUG
                        // Don't retry that long in debug mode
                        , maxChecks: 3
#endif
                        , targets: pausedTargets
                    );

                    if (waitSucceeded)
                    {
                        // All waiting web scans finished in time, continue with the pasuing
                        await responseStream.WriteAsync(
                            new PauseStatus { Status = "Running web assessments have completed" });

                        await responseStream.WriteAsync(
                            new PauseStatus { Status = "Implement pausing in assessment database(s)" });

                        // Update scan database(s)
                        await scanManager.PrepareDatabaseForPauseAsync(scanId, request.All, pausedTargets);

                        await responseStream.WriteAsync(new PauseStatus { Status = "Assessment database(s) are paused" });

                        // Finalized the pausing
                        var settled = await scanManager.SetPausingStatusWithOutcomeAsync(
                            scanId,
                            request.All,
                            Storage.ScanStatus.Paused,
                            pausedTargets);

                        if (settled.TerminatedCount > 0)
                        {
                            await responseStream.WriteAsync(
                                new PauseStatus
                                {
                                    Status = $"{settled.TerminatedCount} assessment(s) settled as Terminated instead of Paused",
                                    Type = Constants.MessageWarning,
                                });
                        }

                        if (settled.Targets.Count == pausedTargets.Count &&
                            admit.AlreadyPausingCount == 0 &&
                            admit.TerminatedCount == 0 &&
                            settled.TerminatedCount == 0 &&
                            settled.AlreadySettledCount == 0)
                        {
                            await responseStream.WriteAsync(new PauseStatus { Status = "Pausing done" });
                        }
                        else
                        {
                            await responseStream.WriteAsync(
                                new PauseStatus
                                {
                                    Status = $"Pausing completed partially ({settled.Targets.Count} paused, {admit.TerminatedCount + settled.TerminatedCount} terminated, {admit.AlreadyPausingCount} still pausing)",
                                    Type = Constants.MessageWarning,
                                });
                        }
                    }
                    else
                    {
                        await responseStream.WriteAsync(
                            new PauseStatus { Status = "Pausing did not happen timely, marking assessment as terminated" });

                        // Start request cancellation to break out of the possible throttling retry loops
                        scanManager.CancelScan(scanId, request.All, pausedTargets);

                        // Finalized the pausing
                        await scanManager.SetPausingStatusWithOutcomeAsync(
                            scanId,
                            request.All,
                            Storage.ScanStatus.Terminated,
                            pausedTargets);

                        await responseStream.WriteAsync(new PauseStatus { Status = "Assessments was terminated" });
                    }
                }
                finally
                {
                    scanManager.ReleasePauseOwnership(pausedTargets);
                }

                await telemetryManager.LogScanEventAsync(scanId, TelemetryEvent.Pause);
            }
        }

        /// <summary>
        /// Resumes existing phase checkpoints or adopts historical Classic Pages behind the original restart RPC.
        /// </summary>
        public override async Task Restart(
            RestartRequest request,
            IServerStreamWriter<RestartStatus> responseStream,
            ServerCallContext context)
        {
            await responseStream.WriteAsync(new RestartStatus { Status = "Restarting assessment" });

            if (!Guid.TryParse(request.Id, out Guid scanId))
            {
                await responseStream.WriteAsync(
                    new RestartStatus
                    {
                        Status = $"Passed assessment id {request.Id} is invalid", Type = Constants.MessageError
                    });

                return;
            }

            if (await pipeline.OwnsAssessmentAsync(scanId, context.CancellationToken))
            {
                try
                {
                    PhaseReply ticket = await pipeline.RestartAsync(
                        scanId,
                        request.Threads,
                        token: context.CancellationToken);
                    await responseStream.WriteAsync(
                        new RestartStatus
                        {
                            Status =
                                $"Pipeline run {ticket.RunId} resumed with snapshot {ticket.SnapshotId} and rule {ticket.RuleVersion}"
                        });
                    await SendTelemetryAsync(telemetry =>
                        telemetry.LogScanEventAsync(scanId, TelemetryEvent.Restart));
                }
                catch (Exception ex)
                {
                    await responseStream.WriteAsync(
                        new RestartStatus { Status = ex.Message, Type = Constants.MessageError });
                }

                return;
            }

            try
            {
                PhaseReply adopted = await pipeline.RestartLegacyClassicAsync(
                    scanId,
                    request.Threads,
                    password => dataProtectionProvider.CreateProtector(Constants.DataProtectorMsalCachePurpose)
                        .Unprotect(password),
                    context.CancellationToken);
                if (adopted != null)
                {
                    await responseStream.WriteAsync(
                        new RestartStatus
                        {
                            Status = $"Assessment restarted. Source snapshot = {adopted.SnapshotId}",
                        });
                    await SendTelemetryAsync(telemetry =>
                        telemetry.LogScanEventAsync(scanId, TelemetryEvent.Restart));
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Classic assessment {ScanId} could not restart", scanId);
                await responseStream.WriteAsync(
                    new RestartStatus { Status = ex.Message, Type = Constants.MessageError });
                return;
            }

            if (scanManager.ScanExists(scanId))
            {
                await responseStream.WriteAsync(
                    new RestartStatus
                    {
                        Status = $"Provided assessment id {scanId} is already running or finished",
                        Type = Constants.MessageError
                    });

                Log.Warning("Provided assessment id {ScanId} is already running or finished", scanId);

                return;
            }

            try
            {
                // Restart the scan
                await scanManager.RestartScanAsync(
                    scanId,
                    request,
                    async (message) => { await responseStream.WriteAsync(new RestartStatus { Status = message }); });

                await responseStream.WriteAsync(new RestartStatus { Status = "Assessment restarted" });

                await telemetryManager.LogScanEventAsync(scanId, TelemetryEvent.Restart);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error restarting assessment job: {Message}", ex.Message);

                await responseStream.WriteAsync(
                    new RestartStatus
                    {
                        Status = $"Assessment job not restarted due to error: {ex.Message}",
                        Type = Constants.MessageError
                    });
            }
        }

        /// <summary>
        /// Terminates the requested assessment or schedules engine shutdown after settling active pipeline work.
        /// The engine shuts down also when the active work could not be settled.
        /// </summary>
        public override async Task<Empty> Stop(StopRequest request, ServerCallContext context)
        {
            // Run the stop in a separate thread so that the GRPc client still gets a response
            _ = Task.Run(async () =>
            {
                try
                {
                    await pipeline.StopAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Active assessments could not be settled before the engine stops");
                }

                await SendTelemetryAsync(telemetry => telemetry.LogEventAsync(Guid.Empty, TelemetryEvent.Stop));
                await kestrelWebServer.StopAsync();
            });
            return new Empty();
        }

#pragma warning disable CS1998 // Async method lacks 'await' operators and will run synchronously
        public async override Task<PingReply> Ping(Empty request, ServerCallContext context)
#pragma warning restore CS1998 // Async method lacks 'await' operators and will run synchronously
        {
            return new PingReply() { UpAndRunning = true, ProcessId = Environment.ProcessId };
        }

        /// <summary>
        /// Routes existing Classic Pages selection to internal collection and analysis while retaining other assessment modes.
        /// </summary>
        public override async Task Start(
            StartRequest request,
            IServerStreamWriter<StartStatus> responseStream,
            ServerCallContext context)
        {
            try
            {
                Log.Information("Starting Microsoft 365 Assessment");
                await responseStream.WriteAsync(new StartStatus { Status = "Starting the Microsoft 365 Assessment" });

                if (PageAnalysisModule.Handles(request))
                {
                    // Page analysis is its own run over the listed pages: collection, then analysis of the sealed snapshot.
                    PhaseReply ticket = await pipeline.StartPipelineAsync(
                        new StartPipelineRequest
                        {
                            Collection = new CollectRequest
                            {
                                Module = PageAnalysisModule.Key, CollectionOptions = request
                            },
                        },
                        context.CancellationToken);
                    await responseStream.WriteAsync(
                        new StartStatus
                        {
                            Status = $"The listed pages are queued up for page analysis. Assessment id = {ticket.AssessmentId}. " +
                                     $"Source snapshot = {ticket.SnapshotId}. Analysis run = {ticket.AnalysisRunId}",
                        });
                    if (Guid.TryParse(ticket.AssessmentId, out Guid pageAnalysisId))
                    {
                        await SendTelemetryAsync(telemetry =>
                            telemetry.LogScanEventAsync(pageAnalysisId, TelemetryEvent.Start));
                    }

                    return;
                }

                if (ClassicPageModule.Handles(request))
                {
                    PhaseReply ticket = await pipeline.StartPipelineAsync(
                        new StartPipelineRequest
                        {
                            Collection = new CollectRequest
                            {
                                Module = ClassicPageModule.Key, CollectionOptions = request
                            },
                        },
                        context.CancellationToken);
                    await responseStream.WriteAsync(
                        new StartStatus
                        {
                            Status = $"Sites to assess are queued up. Assessment id = {ticket.AssessmentId}. " +
                                     $"Source snapshot = {ticket.SnapshotId}. Analysis run = {ticket.AnalysisRunId}",
                        });
                    if (Guid.TryParse(ticket.AssessmentId, out Guid assessmentId))
                    {
                        await SendTelemetryAsync(telemetry =>
                            telemetry.LogScanEventAsync(assessmentId, TelemetryEvent.Start));
                    }

                    return;
                }

                // 1. Handle auth
                AuthenticationManager authenticationManager =
                    AuthenticationManager.Create(request, dataProtectionProvider);

                await responseStream.WriteAsync(
                    new StartStatus { Status = "Microsoft 365 Assessment authentication initialized" });

                // 2. Build list of sites to scan
                List<Storage.ClassicPageDiscovery> discoveryEvidence =
                    new List<PnP.Scanning.Core.Storage.ClassicPageDiscovery>();
                List<string> sitesToScan = await siteEnumerationManager.EnumerateSiteCollectionsToScanAsync(
                    request,
                    authenticationManager,
                    async (message) => { await responseStream.WriteAsync(new StartStatus { Status = message }); },
                    discoveryEvidence);

                if (sitesToScan.Count == 0 && discoveryEvidence.Count == 0)
                {
                    await responseStream.WriteAsync(
                        new StartStatus { Status = "No sites to assess defined", Type = Constants.MessageWarning });

                    Log.Information("No sites to assess defined");
                }
                else
                {
                    await responseStream.WriteAsync(new StartStatus { Status = "Sites to assess are defined" });

                    // 3. Start the scan
                    Guid scanId = await scanManager.StartScanAsync(
                        request,
                        authenticationManager,
                        sitesToScan,
                        discoveryEvidence);

                    await responseStream.WriteAsync(
                        new StartStatus { Status = $"Sites to assess are queued up. Assessment id = {scanId}" });

                    await telemetryManager.LogScanEventAsync(scanId, TelemetryEvent.Start);

                    Log.Information("Assessment job started");
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error starting assessment job: {Message}", ex.Message);

                await responseStream.WriteAsync(
                    new StartStatus
                    {
                        Status = $"Assessment job not started due to error: {ex.Message}",
                        Type = Constants.MessageError
                    });
            }
        }

        /// <summary>
        /// Validates and exports existing report contracts from completed assessment results, or compounds compatible
        /// PageAnalysis assessments into the dedicated PageDependenciesReport template when Mode is PageAnalysis.
        /// </summary>
        public async override Task Report(
            ReportRequest request,
            IServerStreamWriter<ReportStatus> responseStream,
            ServerCallContext context)
        {
            try
            {
                if (string.Equals(request.Mode, ReportMode.PageAnalysis.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    Guid? targetId = null;
                    if (!string.IsNullOrEmpty(request.Id))
                    {
                        if (!Guid.TryParse(request.Id, out Guid parsed) || parsed == Guid.Empty)
                        {
                            await responseStream.WriteAsync(
                                new ReportStatus
                                {
                                    Status = $"Passed assessment id {request.Id} is invalid",
                                    Type = Constants.MessageError
                                });
                            return;
                        }

                        targetId = parsed;
                    }

                    await ExportPageAnalysisReportStreamAsync(
                        targetId,
                        request,
                        includePowerBi: true,
                        responseStream,
                        context.CancellationToken);
                    return;
                }

                if (!Guid.TryParse(request.Id, out Guid scanId) || scanId == Guid.Empty)
                {
                    await responseStream.WriteAsync(
                        new ReportStatus
                        {
                            Status = $"Passed assessment id {request.Id} is invalid", Type = Constants.MessageError
                        });

                    return;
                }

                if (await pipeline.OwnsAssessmentAsync(scanId, context.CancellationToken))
                    await pipeline.EnsureReportReadyAsync(scanId, context.CancellationToken);

                bool isPageAnalysis;
                await using (Storage.ScanContext checkDb = await Storage.StorageManager.GetScanContextForDataExportAsync(scanId))
                {
                    isPageAnalysis = await ReportManager.IsPageAnalysisAssessmentAsync(checkDb, scanId);
                }

                if (isPageAnalysis)
                {
                    bool includePowerBi = string.Equals(request.Mode, ReportMode.PowerBI.ToString(), StringComparison.OrdinalIgnoreCase);
                    await ExportPageAnalysisReportStreamAsync(
                        scanId,
                        request,
                        includePowerBi,
                        responseStream,
                        context.CancellationToken);
                    return;
                }

                await responseStream.WriteAsync(new ReportStatus { Status = $"Exporting report data started" });

                Log.Information("Report data export started for assessment {ScanId}", scanId);

                string dataExportPath =
                    await reportManager.ExportReportDataAsync(scanId, request.Path, request.Delimiter);

                await responseStream.WriteAsync(
                    new ReportStatus { Status = $"Exporting report data done", ReportPath = dataExportPath });
                Log.Information("Report data exported for assessment {ScanId}", scanId);

                long omittedPages = PnP.Scanning.Core.ClassicPages.Compatibility.ClassicReportCsvProjection
                    .ReadOmittedPageCount(dataExportPath, scanId);
                if (omittedPages > 0)
                {
                    await responseStream.WriteAsync(
                        new ReportStatus
                        {
                            Status =
                                $"{omittedPages} classic page(s) were left out of the report. " +
                                PnP.Scanning.Core.ClassicPages.Compatibility.ClassicReportCsvProjection.OmittedCsv +
                                " lists each one with the reason",
                            Type = Constants.MessageWarning
                        });
                    Log.Warning(
                        "{Count} classic page(s) were left out of the report for assessment {ScanId}",
                        omittedPages,
                        scanId);
                }

                (string usageStatus, string usageReason) = PnP.Scanning.Core.ClassicPages.Compatibility
                    .ClassicReportCsvProjection.ReadUsageState(dataExportPath, scanId);
                string usageWarning = PnP.Scanning.Core.ClassicPages.Compatibility.ClassicReportCsvProjection
                    .UsageWarning(usageStatus, usageReason);
                if (usageWarning != null)
                {
                    await responseStream.WriteAsync(
                        new ReportStatus { Status = usageWarning, Type = Constants.MessageWarning });
                    Log.Warning("Usage data is missing or incomplete in the report for assessment {ScanId}", scanId);
                }

                long unrecognizedAuditRecords = PnP.Scanning.Core.ClassicPages.Compatibility
                    .ClassicReportCsvProjection.ReadUnrecognizedAuditRecordCount(dataExportPath, scanId);
                string unrecognizedAuditWarning = PnP.Scanning.Core.ClassicPages.Compatibility
                    .ClassicReportCsvProjection.UnrecognizedAuditWarning(unrecognizedAuditRecords);
                if (unrecognizedAuditWarning != null)
                {
                    await responseStream.WriteAsync(
                        new ReportStatus { Status = unrecognizedAuditWarning, Type = Constants.MessageWarning });
                    Log.Warning(
                        "{Count} Purview audit log record(s) could not be recognized or attributed to a page for assessment {ScanId}",
                        unrecognizedAuditRecords,
                        scanId);
                }

                ReportManager.IncompleteListings incomplete = await reportManager.CountIncompleteListingsAsync(scanId);
                if (incomplete.Message != null)
                {
                    await responseStream.WriteAsync(
                        new ReportStatus { Status = incomplete.Message, Type = Constants.MessageWarning });
                    Log.Warning(
                        "{Locations} location(s) stayed incompletely listed and throttling stopped {Requests} " +
                        "listing request(s) for assessment {ScanId}",
                        incomplete.Locations,
                        incomplete.ThrottledRequests,
                        scanId);
                }

                // A page the classifier cannot place leaves its web not assessed: say how many, why, and where they
                // are listed. The export is done by now, so a count that fails only logs.
                PnP.Scanning.Core.ClassicPages.Analysis.Page.UnclassifiedPages.Counts unclassified = null;
                try
                {
                    unclassified = await reportManager.CountUnclassifiedPagesAsync(scanId);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    Log.Warning(
                        error,
                        "The pages that could not be classified were not counted for assessment {ScanId}",
                        scanId);
                }

                if (unclassified?.Warning != null)
                {
                    await responseStream.WriteAsync(
                        new ReportStatus { Status = unclassified.Warning, Type = Constants.MessageWarning });
                    Log.Warning(
                        "{Count} page(s) could not be classified for assessment {ScanId}: {NoSource} without a page " +
                        "source read, {UnparseableSource} with unparseable page source, {NoRole} without a list role " +
                        "read",
                        unclassified.Total,
                        scanId,
                        unclassified.NoSource,
                        unclassified.UnparseableSource,
                        unclassified.NoRole);
                }

                if (request.Mode == ReportMode.PowerBI.ToString())
                {
                    await responseStream.WriteAsync(new ReportStatus { Status = $"Start Building Power BI report" });
                    Log.Information("Start Building Power BI report for assessment {ScanId}", scanId);

                    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    {
                        string exportPath = await reportManager.CreatePowerBiReportAsync(
                            scanId,
                            request.Path,
                            request.Delimiter);

                        await responseStream.WriteAsync(
                            new ReportStatus { Status = $"Building Power BI report done", ReportPath = exportPath });
                        Log.Information("Power BI report for assessment {ScanId} is ready", scanId);
                    }
                    else
                    {
                        await responseStream.WriteAsync(
                            new ReportStatus
                            {
                                Status = $"Building Power BI report skipped, this requires a Microsoft Windows OS"
                            });
                        Log.Information(
                            "Power BI report for assessment {ScanId} is skipped due to a non Windows OS",
                            scanId);
                    }
                }

                await SendTelemetryAsync(telemetry => telemetry.LogScanEventAsync(scanId, TelemetryEvent.Report));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error creating report for this Microsoft 365 Assessment. Error : {Message}", ex.Message);

                await responseStream.WriteAsync(
                    new ReportStatus
                    {
                        Status =
                            $"Error creating report for this Microsoft 365 Assessment due to error: {ex.Message}",
                        Type = Constants.MessageError
                    });
            }
        }

        private async Task ExportPageAnalysisReportStreamAsync(
            Guid? targetId,
            ReportRequest request,
            bool includePowerBi,
            IServerStreamWriter<ReportStatus> responseStream,
            CancellationToken cancellationToken)
        {
            await responseStream.WriteAsync(new ReportStatus
            {
                Status = targetId.HasValue
                    ? $"Exporting PageAnalysis report data for assessment {targetId.Value} started"
                    : "Exporting compounded PageAnalysis report data started"
            });

            if (targetId.HasValue && await pipeline.OwnsAssessmentAsync(targetId.Value, cancellationToken))
                await pipeline.EnsureReportReadyAsync(targetId.Value, cancellationToken);

            bool buildPbit = includePowerBi && RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            ReportManager.PageAnalysisExportSummary summary =
                await ReportManager.ExportPageAnalysisReportAsync(
                    targetId,
                    pipeline.Store,
                    request.Path,
                    request.Delimiter,
                    cancellationToken,
                    includePowerBiReport: buildPbit);

            string supersededNote = summary.SupersededPages > 0
                ? $" ({summary.SupersededPages} earlier page re-scan(s) superseded by newer runs)"
                : "";
            await responseStream.WriteAsync(new ReportStatus
            {
                Status =
                    $"Exported {summary.ListedPages} page(s) and {summary.Dependencies} dependency item(s) " +
                    $"from {summary.IncludedRuns} compatible PageAnalysis run(s){supersededNote}",
                ReportPath = summary.ExportPath
            });

            foreach (var skip in summary.Skipped)
            {
                await responseStream.WriteAsync(new ReportStatus
                {
                    Status = skip.Reason ?? $"Skipped assessment {skip.AssessmentId} ({skip.Readiness})",
                    Type = Constants.MessageWarning
                });
            }

            if (includePowerBi)
            {
                if (buildPbit && !string.IsNullOrEmpty(summary.ReportFilePath))
                {
                    await responseStream.WriteAsync(new ReportStatus
                    {
                        Status = "Building Power BI report done",
                        ReportPath = summary.ReportFilePath
                    });
                }
                else
                {
                    await responseStream.WriteAsync(new ReportStatus
                    {
                        Status = "Building Power BI report skipped, this requires a Microsoft Windows OS"
                    });
                }
            }

            if (targetId.HasValue)
                await SendTelemetryAsync(telemetry => telemetry.LogScanEventAsync(targetId.Value, TelemetryEvent.Report));
        }
    }
}