using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Scanners;
using Serilog;
using System.Threading.Tasks.Dataflow;


namespace PnP.Scanning.Core.Queues
{
    internal sealed class SiteCollectionQueue : QueueBase<SiteCollectionQueue>
    {
        // Queue containting the tasks to process
        private ActionBlock<SiteCollectionQueueItem> siteCollectionsToScan;

        public SiteCollectionQueue(
            ScanManager scanManager,
            StorageManager storageManager,
            Guid scanId,
            CancellationToken cancellationToken,
            string adminCenterUrl,
            string mySiteHostUrl) : base(storageManager, cancellationToken, adminCenterUrl, mySiteHostUrl)
        {
            ScanManager = scanManager;
            ScanId = scanId;
        }

        internal int ParallelWebProcessingThreads { get; private set; } = 2;

        private ScanManager ScanManager { get; set; }

        private Guid ScanId { get; set; }

        /// <summary>Creates retained site-collection workers using the configured scan concurrency.</summary>
        internal void ConfigureParallelProcessing(int threads)
        {
            if (threads < 1)
            {
                Log.Information(
                    "Threads for assessment {ScanId} was {Threads}. Setting it to it's default again {Default}",
                    ScanId,
                    threads,
                    Environment.ProcessorCount);
                threads = Environment.ProcessorCount;
            }

            if (threads == 1)
            {
                Log.Information(
                    "Using {SiteThread} site collection assessment thread and {WebThread} web assessment thread",
                    1,
                    1);
                // Typically used for debugging work
                ParallelWebProcessingThreads = 1;
            }
            else
            {
                int siteThreads = threads / ParallelWebProcessingThreads;
                Log.Information(
                    "Using {SiteThread} site collection assessment threads and {WebThread} web assessment threads",
                    siteThreads,
                    ParallelWebProcessingThreads);
                ConfigureQueue(siteThreads);
            }
        }

        /// <summary>Queues one selected scope for the retained assessment workers.</summary>
        internal async Task EnqueueAsync(SiteCollectionQueueItem siteCollection)
        {
            if (siteCollectionsToScan == null)
            {
                var executionDataflowBlockOptions = new ExecutionDataflowBlockOptions()
                {
                    SingleProducerConstrained = true,
                    MaxDegreeOfParallelism = ParallelThreads,
                    CancellationToken = CancellationToken
                };

                Log.Information(
                    "Configuring site collection queue for assessment {ScanId} with {MaxDegreeOfParallelism} max degree of parallelism",
                    ScanId,
                    executionDataflowBlockOptions.MaxDegreeOfParallelism);

                // Configure the site collection scanning queue
                siteCollectionsToScan = new ActionBlock<SiteCollectionQueueItem>(
                    async (siteCollection) => await ProcessSiteCollectionAsync(siteCollection),
                    executionDataflowBlockOptions);

                Log.Information("Site collection queue for assessment {ScanId} setup", ScanId);
            }

            // Send the request into the queue
            await siteCollectionsToScan.SendAsync(siteCollection);
        }

        /// <summary>Enumerates and schedules a retained legacy site collection while recording scope failures.</summary>
        private async Task ProcessSiteCollectionAsync(SiteCollectionQueueItem siteCollection)
        {
            // Check the pausing bit, if so then we'll skip processing this site collection
            if (!ScanManager.IsPausing(ScanId) && !CancellationToken.IsCancellationRequested)
            {
                Services.Scan admittedScan = await ScanManager.TryEnterSiteWorkerAsync(ScanId, CancellationToken);
                if (admittedScan == null)
                {
                    return;
                }

                try
                {
                    // Mark the scan status as running (if not yet done) and abort admission if paused/evicted.
                    ScanStatus effectiveStatus = await ScanManager.UpdateScanStatusAsync(
                        ScanId,
                        ScanStatus.Running,
                        CancellationToken);
                    if (effectiveStatus != ScanStatus.Running ||
                        ScanManager.IsPausing(ScanId) ||
                        CancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    // Mark the site collection as starting with scanning (rejected atomically if the scan already paused/terminated).
                    if (!await StorageManager.StartSiteCollectionScanAsync(ScanId, siteCollection.SiteCollectionUrl))
                    {
                        return;
                    }

                    // Get the sub sites in the given site collection

                    // Enumerate the webs to scan
                    bool fullPageDiscovery = siteCollection.OptionsBase is ClassicOptions { Pages: true };
                    WebEnumerationResult webEnumeration;
                    Exception webAuthorityError = null;
                    try
                    {
                        webEnumeration = await ScanManager.SiteEnumerationManager.EnumerateWebsToScanAsync(
                            ScanId,
                            siteCollection.SiteCollectionUrl,
                            siteCollection.OptionsBase,
                            ScanManager.GetScanAuthenticationManager(ScanId),
                            siteCollection.Restart,
                            CancellationToken);
                    }
                    catch (Exception ex) when (fullPageDiscovery && !CancellationToken.IsCancellationRequested)
                    {
                        webAuthorityError = ex;
                        // A failed subweb enumeration does not erase the known site root.
                        webEnumeration = new(new() { new EnumeratedWeb { WebUrl = "/", WebTemplate = null } });
                    }

                    if (CancellationToken.IsCancellationRequested ||
                        !await ScanManager.IsActiveScanTokenAsync(ScanId, CancellationToken))
                    {
                        return;
                    }

                    if (fullPageDiscovery)
                        await LegacyScopeEvidence.RecordWebEnumerationScopeAsync(
                            ScanId,
                            siteCollection.SiteCollectionUrl,
                            webEnumeration,
                            webAuthorityError);

                    List<EnumeratedWeb> webUrlsToScan = webEnumeration.Webs;

                    // Build list of web queue items to be processed
                    List<WebQueueItem> webToScan = new();
                    foreach (EnumeratedWeb web in webUrlsToScan)
                    {
                        webToScan.Add(
                            new WebQueueItem(
                                siteCollection.OptionsBase,
                                siteCollection.PnPContextFactory,
                                siteCollection.SiteCollectionUrl,
                                web.WebUrl,
                                web.WebTemplate));
                    }

                    // Store the webs to be processed, for a restart the webs might already be there
                    if (!await StorageManager.StoreWebsToScanAsync(
                            ScanId,
                            siteCollection.SiteCollectionUrl,
                            webUrlsToScan,
                            siteCollection.Restart))
                    {
                        return;
                    }
                    if (fullPageDiscovery)
                    {
                        foreach (EnumeratedWeb web in webUrlsToScan)
                            await LegacyScopeEvidence.RecordScopeAsync(
                                ScanId,
                                siteCollection.SiteCollectionUrl,
                                web.WebUrl,
                                "Web",
                                "Pending",
                                stage: "WebScan");
                    }

                    // Start parallel execution per web in this site collection
                    WebQueue webQueue = new WebQueue(
                        ScanManager,
                        StorageManager,
                        ScanId,
                        CancellationToken,
                        AdminCenterUrl,
                        MySiteHostUrl);

                    // Use parallel threads per running site collection task for processing the webs
                    webQueue.ConfigureQueue(ParallelWebProcessingThreads);

                    foreach (WebQueueItem web in webToScan)
                    {
                        await webQueue.EnqueueAsync(web);
                    }

                    // Wait until the queue is completely drained
                    await webQueue.WaitForCompletionAsync();

                    // Commit terminal site status BEFORE advancing the in-memory completion counter so the completion
                    // monitor never runs post-scan or completion fences while the last site row is still Running.
                    if (!ScanManager.IsPausing(ScanId))
                    {
                        if (await StorageManager.EndSiteCollectionScanAsync(ScanId, siteCollection.SiteCollectionUrl))
                        {
                            ScanManager.SiteCollectionScanned(ScanId, CancellationToken);
                        }
                    }
                    else
                    {
                        // When pausing is ongoing doing "nothing" will leave the site collection in queued status, however if the pausing
                        // kicked in while the last webs of a given site collection were being already processed then in the end all the 
                        // webs are done and the site collection should be marked as "Finished"
                        if (await StorageManager.SiteCollectionWasCompletelyHandledAsync(
                                ScanId,
                                siteCollection.SiteCollectionUrl))
                        {
                            Log.Information(
                                "The assessment {ScanId} is being paused, but as all webs of site collection {SiteCollectionUrl} were done mark it as Finished",
                                ScanId,
                                siteCollection.SiteCollectionUrl);
                            if (await StorageManager.EndSiteCollectionScanAsync(ScanId, siteCollection.SiteCollectionUrl))
                            {
                                ScanManager.SiteCollectionScanned(ScanId, CancellationToken);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (CancellationToken.IsCancellationRequested ||
                        !await ScanManager.IsActiveScanTokenAsync(ScanId, CancellationToken))
                    {
                        Log.Information(
                            "Assessment {ScanId} site collection {SiteCollectionUrl} stopped because the assessment was paused or terminated.",
                            ScanId,
                            siteCollection.SiteCollectionUrl);
                        return;
                    }

                    if (siteCollection.OptionsBase is ClassicOptions { Pages: true })
                        await LegacyScopeEvidence.RecordScopeAsync(
                            ScanId,
                            siteCollection.SiteCollectionUrl,
                            "",
                            "SiteCollection",
                            "Failed",
                            ex,
                            stage: "SiteScan");

                    // Log the error that happened
                    Log.Error(
                        ex,
                        "Error happened during assessing of {SiteCollectionUrl} for assessment {ScanId}",
                        siteCollection.SiteCollectionUrl,
                        ScanId);
                    try
                    {
                        if (await StorageManager.EndSiteCollectionScanWithErrorAsync(
                                ScanId,
                                siteCollection.SiteCollectionUrl,
                                ex))
                        {
                            // Advance the in-memory completion counter only after the terminal site write commits.
                            ScanManager.SiteCollectionScanned(ScanId, CancellationToken);
                        }
                    }
                    catch (Exception settleEx)
                    {
                        Log.Error(
                            settleEx,
                            "Could not durably settle failed site collection {SiteCollectionUrl} for assessment {ScanId}; terminating assessment so it does not hang",
                            siteCollection.SiteCollectionUrl,
                            ScanId);
                        await ScanManager.TryTerminateOnSettlementFailureAsync(ScanId, CancellationToken);
                    }
                }
                finally
                {
                    admittedScan.ExitSiteWorker();
                }
            }
            else
            {
                if (CancellationToken.IsCancellationRequested)
                {
                    Log.Information(
                        "Assessment {ScanId} was cancelled, so skipping processing of site collection {SiteCollection}.",
                        ScanId,
                        siteCollection.SiteCollectionUrl);
                }
                else
                {
                    Log.Information(
                        "Assessment {ScanId} has pausing bit set, so skipping processing of site collection {SiteCollection}.",
                        ScanId,
                        siteCollection.SiteCollectionUrl);
                }
            }
        }
    }
}