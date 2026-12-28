using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Compatibility.Legacy;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using EFCore.BulkExtensions;
using EFQuery = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.SharePoint.Client;
using PnP.Core.Model;
using PnP.Core.Model.SharePoint;
using PnP.Core.QueryModel;
using PnP.Core.Services;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Discovery;
using System.Linq.Expressions;

namespace PnP.Scanning.Core.Scanners
{
    /// <summary>
    /// Runs retained non-page Classic components using the shared assessment metadata contract.
    /// </summary>
    internal class ClassicScanner : ScannerBase
    {
        public ClassicScanner(
            ScanManager scanManager,
            StorageManager storageManager,
            IPnPContextFactory pnpContextFactory,
            Guid scanId,
            string siteUrl,
            string webUrl,
            string webTemplate,
            ClassicOptions options) : base(
            scanManager,
            storageManager,
            pnpContextFactory,
            scanId,
            siteUrl,
            webUrl,
            webTemplate)
        {
            Options = options;
        }

        internal ClassicOptions Options { get; set; }

        /// <summary>Runs selected Classic components against one shared web context.</summary>
        internal async override Task ExecuteAsync()
        {
            if (Options.Pages)
                throw new InvalidOperationException("Classic Pages must use the collection and analysis coordinator.");
            Logger.Information("Starting Classic assessment of web {SiteUrl}{WebUrl}", SiteUrl, WebUrl);

            PnPContextOptions options = AssessmentContextOptions(Options);

            using (PnPContext context = await CreateWebContextAsync())
            using (ClientContext csomContext = GetClientContext(context))
            {
                await RetryLoadSharedMetadataAsync(
                        context,
                        options,
                        ScanManager.GetCancellationTokenSource(ScanId).Token)
                    .ConfigureAwait(false);

                await ExecuteOtherComponentsAsync(
                        this,
                        context,
                        csomContext,
                        ScanManager.GetCancellationTokenSource(ScanId).Token)
                    .ConfigureAwait(false);

                // Store site summary
                await StorageManager.StoreSiteSummaryAsync(ScanId, SiteUrl, WebUrl, WebTemplate, context)
                    .ConfigureAwait(false);
            }

            Logger.Information("Classic assessment of web {SiteUrl}{WebUrl} done", SiteUrl, WebUrl);
        }

        /// <summary>
        /// Builds the shared rich metadata requests required by selected existing Classic components.
        /// </summary>
        internal static PnPContextOptions AssessmentContextOptions(ClassicOptions selected)
        {
            // Define extra Web/Site data that we want to load when the context is inialized
            // This will not require extra server roundtrips
            PnPContextOptions options = new()
            {
                AdditionalSitePropertiesOnCreate =
                    new Expression<Func<ISite, object>>[]
                    {
                        w => w.RootWeb.QueryProperties(p =>
                            p.ContentTypes.QueryProperties(p => p.StringId, p => p.Name))
                    },
                AdditionalWebPropertiesOnCreate = new Expression<Func<IWeb, object>>[]
                {
                    w => w.LastItemUserModifiedDate, w => w.Lists.QueryProperties(
                        r => r.Title,
                        r => r.Hidden,
                        r => r.IsCatalog,
                        r => r.DefaultViewUrl,
                        r => r.TemplateType,
                        r => r.TemplateFeatureId,
                        r => r.ListExperience,
                        r => r.ItemCount,
                        r => r.LastItemUserModifiedDate,
                        r => r.DocumentTemplate,
                        // Capture list and registered content-type display-form declarations
                        // with the shared metadata load, without reading list items.
                        r => r.BaseType,
                        r => r.DefaultDisplayFormUrl,
                        r => r.RootFolder.QueryProperties(p => p.ServerRelativeUrl, p => p.UniqueId),
                        r => r.ContentTypes.QueryProperties(
                            p => p.Id,
                            p => p.StringId,
                            p => p.DocumentTemplateUrl,
                            p => p.DisplayFormUrl),
                        r => r.Fields.QueryProperties(
                            p => p.InternalName,
                            p => p.FieldTypeKind,
                            p => p.TypeAsString,
                            p => p.Title),
                        r => r.UserCustomActions)
                }
            };

            if (selected.Pages)
            {
                // Also load site/web feature collections
                options.AdditionalSitePropertiesOnCreate = options.AdditionalSitePropertiesOnCreate.Union(
                    new Expression<Func<ISite, object>>[] { w => w.Features.QueryProperties(p => p.DefinitionId) });
                options.AdditionalWebPropertiesOnCreate = options.AdditionalWebPropertiesOnCreate.Union(
                    new Expression<Func<IWeb, object>>[] { w => w.Features.QueryProperties(p => p.DefinitionId) });
            }

            if (selected.Extensibility)
            {
                options.AdditionalSitePropertiesOnCreate = options.AdditionalSitePropertiesOnCreate.Union(
                    new Expression<Func<ISite, object>>[] { w => w.UserCustomActions });
                options.AdditionalWebPropertiesOnCreate = options.AdditionalWebPropertiesOnCreate.Union(
                    new Expression<Func<IWeb, object>>[]
                    {
                        w => w.UserCustomActions, w => w.AlternateCssUrl, w => w.CustomMasterUrl, w => w.MasterUrl
                    });
            }

            return options;
        }

        /// <summary>
        /// Runs selected retained non-page Classic components using the supplied shared contexts and cancellation.
        /// </summary>
        internal static async Task ExecuteOtherComponentsAsync(
            ClassicScanner scanner,
            PnPContext context,
            ClientContext csomContext,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (scanner.Options.Workflow)
            {
                scanner.Logger.Information(
                    "Starting classic Workflow assessment of web {SiteUrl}{WebUrl}",
                    scanner.SiteUrl,
                    scanner.WebUrl);

                // Call the workflow scan component
                await WorkflowScanComponent.ExecuteAsync(
                        new WorkflowOptions { Mode = Mode.Workflow.ToString(), Analyze = true },
                        scanner,
                        context,
                        csomContext)
                    .ConfigureAwait(false);

                // Store workflow summary data
                HashSet<string> remediationCodes = new() { RemediationCodes.WF1.ToString() };
                await scanner.StorageManager.StoreWorkflowSummaryAsync(
                        scanner.ScanId,
                        scanner.SiteUrl,
                        scanner.WebUrl,
                        scanner.WebTemplate,
                        context,
                        remediationCodes)
                    .ConfigureAwait(false);

                scanner.Logger.Information(
                    "Classic Workflow assessment of web {SiteUrl}{WebUrl} done",
                    scanner.SiteUrl,
                    scanner.WebUrl);
            }

            if (scanner.Options.InfoPath)
            {
                scanner.Logger.Information(
                    "Starting classic InfoPath assessment of web {SiteUrl}{WebUrl}",
                    scanner.SiteUrl,
                    scanner.WebUrl);

                // Call the InfoPath scan component
                await InfoPathScanComponent.ExecuteAsync(scanner, context, csomContext).ConfigureAwait(false);

                scanner.Logger.Information(
                    "Classic InfoPath assessment of web {SiteUrl}{WebUrl} done",
                    scanner.SiteUrl,
                    scanner.WebUrl);
            }

            if (scanner.Options.Lists)
            {
                scanner.Logger.Information(
                    "Starting classic Lists assessment of web {SiteUrl}{WebUrl}",
                    scanner.SiteUrl,
                    scanner.WebUrl);

                // Call the List scan component
                await ListScanComponent.ExecuteAsync(scanner, context, csomContext).ConfigureAwait(false);

                scanner.Logger.Information(
                    "Classic Lists assessment of web {SiteUrl}{WebUrl} done",
                    scanner.SiteUrl,
                    scanner.WebUrl);
            }

            if (scanner.Options.Extensibility)
            {
                scanner.Logger.Information(
                    "Starting Extensibility assessment of web {SiteUrl}{WebUrl}",
                    scanner.SiteUrl,
                    scanner.WebUrl);

                // Call the UserCustomAction scan component
                scanner.Logger.Information(
                    "Starting Extensibility:UserCustomAction assessment of web {SiteUrl}{WebUrl}",
                    scanner.SiteUrl,
                    scanner.WebUrl);
                await UserCustomActionScanComponent.ExecuteAsync(scanner, context, csomContext).ConfigureAwait(false);
                scanner.Logger.Information(
                    "Classic Extensibility:UserCustomAction assessment of web {SiteUrl}{WebUrl} done",
                    scanner.SiteUrl,
                    scanner.WebUrl);

                // Call the Extensibility scan component
                scanner.Logger.Information(
                    "Starting Extensibility:Core assessment of web {SiteUrl}{WebUrl}",
                    scanner.SiteUrl,
                    scanner.WebUrl);
                await ExtensibilityScanComponent.ExecuteAsync(scanner, context, csomContext).ConfigureAwait(false);
                scanner.Logger.Information(
                    "Classic Extensibility:Core assessment of web {SiteUrl}{WebUrl} done",
                    scanner.SiteUrl,
                    scanner.WebUrl);

                scanner.Logger.Information(
                    "Classic Extensibility assessment of web {SiteUrl}{WebUrl} done",
                    scanner.SiteUrl,
                    scanner.WebUrl);
            }

            if (scanner.Options.AzureACS)
            {
                //scanner.Logger.Information("Starting Azure ACS assessment of web {SiteUrl}{WebUrl}", scanner.SiteUrl, scanner.WebUrl);

                // TODO

                //scanner.Logger.Information("Classic Azure ACS assessment of web {SiteUrl}{WebUrl} done", scanner.SiteUrl, scanner.WebUrl);
            }

            if (scanner.Options.SharePointAddIns)
            {
                //scanner.Logger.Information("Starting SharePoint AddIns assessment of web {SiteUrl}{WebUrl}", scanner.SiteUrl, scanner.WebUrl);

                // TODO

                //scanner.Logger.Information("Classic SharePoint AddIns assessment of web {SiteUrl}{WebUrl} done", scanner.SiteUrl, scanner.WebUrl);
            }

            token.ThrowIfCancellationRequested();
        }

        /// <summary>Creates one identity context; the separate shared-metadata step controls when list metadata loads.</summary>
        private Task<PnPContext> CreateWebContextAsync()
        {
            // Create one identity context. Shared assessment metadata is loaded into it once
            // before the selected components run, except HOME's targeted discovery runs first.
            return GetPnPContextAsync(
                new PnPContextOptions
                {
                    AdditionalWebPropertiesOnCreate = new Expression<Func<IWeb, object>>[]
                    {
                        web => web.ServerRelativeUrl,
                    },
                });
        }

        /// <summary>Loads the Web metadata once through the existing bounded response-body retry policy.</summary>
        private Task<SharePointListMetadataSnapshot> RetryLoadSharedMetadataAsync(
            PnPContext context,
            PnPContextOptions assessmentOptions,
            CancellationToken token)
        {
            return ClassicAssessmentInitialization.RetryAsync(
                () => ClassicAssessmentMetadata.LoadAsync(context, assessmentOptions, token),
                token,
                LogMetadataRetry);
        }

        /// <summary>Logs the eligible initialization retry without changing retry classification, attempt limits or exception ownership.</summary>
        private void LogMetadataRetry(int attempt, Exception error) =>
            Logger.Warning(
                error,
                "Response ended while initializing classic assessment for {SiteUrl}{WebUrl}; retry {Attempt} of {MaxAttempts}",
                SiteUrl,
                WebUrl,
                attempt,
                ClassicAssessmentInitialization.MaxAttempts - 1);

        /// <summary>Initializes retained Classic pre-scan work and records initialization failures.</summary>
        internal async override Task PreScanningAsync()
        {
            Logger.Information("Pre assessment work is starting");

            try
            {
                await SendRequestWithClientTagAsync();
            }
            catch (Exception ex) when (Options.Pages &&
                                       !ScanManager.GetCancellationTokenSource(ScanId).IsCancellationRequested)
            {
                // Client-tag telemetry against the first site is not an admission gate for
                // other authorized sites. Each scheduled Web worker records its own result.
                await LegacyScopeEvidence.RecordScopeAsync(
                    ScanId,
                    SiteUrl,
                    WebUrl,
                    "Web",
                    "Failed",
                    ex,
                    stage: "PreScanClientTag");
                Logger.Warning(ex, "Client tag preflight failed; continuing full ASPX discovery");
            }

            if (Options.Workflow)
            {
                WorkflowManager.Instance.LoadWorkflowDefaultActions();
            }

            Logger.Information("Pre assessment work done");
        }

        /// <summary>Enriches stored legacy publishing layouts for existing report compatibility.</summary>
        private async Task EnrichPublishingLayoutsAsync()
        {
            CancellationToken token = ScanManager.GetCancellationTokenSource(ScanId).Token;
            List<string> sites;
            using (ScanContext db = new ScanContext(ScanId))
            {
                sites = await EFQuery.ToListAsync(
                        db.ClassicPages
                            .Where(page => page.ScanId == ScanId && page.PageType == ClassicPageRules.PublishingPage)
                            .Select(page => page.SiteUrl)
                            .Distinct(),
                        token)
                    .ConfigureAwait(false);
            }

            int failedPages = 0;
            int failedSites = await EnrichSitesAsync(
                    sites,
                    async siteUrl =>
                    {
                        using ScanContext db = new ScanContext(ScanId);
                        ClassicScanner siteScanner = new ClassicScanner(
                            ScanManager,
                            StorageManager,
                            PnPContextFactory,
                            ScanId,
                            siteUrl,
                            "/",
                            null,
                            Options);
                        PnPContext context = null;
                        ClientContext csomContext = null;
                        try
                        {
                            await PublishingLayoutStatusReader.EnrichSiteAsync(
                                    db,
                                    ScanId,
                                    siteUrl,
                                    async url =>
                                    {
                                        // Create network contexts only when discovery cannot supply the status.
                                        context ??= await siteScanner.GetPnPContextAsync().ConfigureAwait(false);
                                        csomContext ??= siteScanner.GetClientContext(context);
                                        Microsoft.SharePoint.Client.File file =
                                            csomContext.Site.RootWeb.GetFileByServerRelativeUrl(url);
                                        csomContext.Load(file, value => value.CustomizedPageStatus);
                                        await csomContext.ExecuteQueryAsync().ConfigureAwait(false);
                                        return file.CustomizedPageStatus.ToString();
                                    },
                                    (error, page) =>
                                    {
                                        failedPages++;
                                        Logger.Warning(
                                            error,
                                            "Failed to read publishing layout status for {PageUrl} using {LayoutUrl}",
                                            page.PageUrl,
                                            page.LayoutUrl);
                                    },
                                    token)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            csomContext?.Dispose();
                            context?.Dispose();
                        }
                    },
                    (error, siteUrl) => Logger.Warning(
                        error,
                        "Publishing layout enrichment failed for site collection {SiteUrl}",
                        siteUrl),
                    token)
                .ConfigureAwait(false);

            if (failedSites > 0 || failedPages > 0)
            {
                Logger.Warning(
                    "Publishing layout enrichment completed with {FailedPages} page failures; " +
                    "{FailedSites} of {SiteCount} site collections failed outright",
                    failedPages,
                    failedSites,
                    sites.Count);
            }
        }

        /// <summary>
        /// Runs the per-site layout enrichment, keeping one site collection's failure from ending the
        /// loop. Layout status is an enrichment, so an unreachable site must not cost the remaining
        /// sites their status nor the assessment its coverage verdict. Cancellation still propagates.
        /// </summary>
        /// <returns>The number of site collections that failed outright.</returns>
        internal static async Task<int> EnrichSitesAsync(
            IReadOnlyList<string> sites,
            Func<string, Task> enrichSite,
            Action<Exception, string> onSiteFailure,
            CancellationToken cancellationToken = default)
        {
            var failedSites = 0;
            foreach (var siteUrl in sites)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await enrichSite(siteUrl).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException &&
                                           !cancellationToken.IsCancellationRequested)
                {
                    failedSites++;
                    onSiteFailure(ex, siteUrl);
                }
            }

            return failedSites;
        }

        /// <summary>
        /// After web workers finish, projects observed ASPX, finalizes coverage, and persists page, web-part, and site rollups plus optional usage.
        /// Retains optional enrichment and usage diagnostics, then surfaces accumulated acquisition failures after consolidation.
        /// </summary>
        internal async override Task PostScanningAsync()
        {
            Logger.Information("Post assessment work is starting");
            if (Options.Pages)
            {
                try
                {
                    await EnrichPublishingLayoutsAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Layout status is optional enrichment; the coverage verdict below is the
                    // assessment's contract and must still be computed and recorded.
                    Logger.Warning(ex, "Publishing layout enrichment did not complete for assessment {ScanId}", ScanId);
                }

                DiscoveryVerdict verdict = await new AssessmentDiscoveryWriter(ScanId).FinalizeScanAsync(ScanId)
                    .ConfigureAwait(false);
                Logger.Information(
                    "ASPX discovery for assessment {ScanId} finished with coverage verdict {Verdict}",
                    ScanId,
                    verdict);
            }

            // Make post-scan summary rebuild bounded, fenced, and restart-safe across pause/crash restarts: acquire the
            // assessment compatibility write lease OUTSIDE the SQLite writer gate, persist ClassicPostScanInProgress
            // BEFORE deleting any derived rows, rebuild in bounded batches, and clear the marker ONLY after completion.
            string dbPath = Path.Join(StorageManager.GetScanDataFolder(ScanId), StorageManager.DbName);
            using IDisposable compatibilityWriteLease = await SqliteDatabaseCoordinator.EnterCompatibilityWriteAsync(
                dbPath,
                CancellationToken.None);
            await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using ScanContext markerDb = StorageManager.OpenExistingScanContext(ScanId);
                    await SqliteDatabaseCoordinator.ApplyWriterJournalSizeLimitAsync(markerDb);
                    Property existing = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
                        markerDb.Properties,
                        p => p.ScanId == ScanId && p.Name == StorageManager.ClassicPostScanInProgressProperty);
                    if (existing != null)
                        existing.Value = "true";
                    else
                        markerDb.Properties.Add(new Property
                        {
                            ScanId = ScanId,
                            Name = StorageManager.ClassicPostScanInProgressProperty,
                            Type = "System.Boolean",
                            Value = "true",
                        });
                    await markerDb.SaveChangesAsync();
                });

            try
            {
                const int deleteBatchRows = 500;
                foreach (string table in new[] { "ClassicWebPartUniques", "ClassicPublishingSiteSummaries", "ClassicSiteSummaries" })
                {
                    string deleteSql =
                        $"DELETE FROM \"{table}\" WHERE rowid IN (SELECT rowid FROM \"{table}\" WHERE \"ScanId\" = {{0}} LIMIT {deleteBatchRows});";
                    while (true)
                    {
                        int deleted = await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                            dbPath,
                            async () =>
                            {
                                using ScanContext deleteDb = StorageManager.OpenExistingScanContext(ScanId);
                                int rows = await deleteDb.Database.ExecuteSqlRawAsync(deleteSql, ScanId);
                                await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(deleteDb, dbPath, force: false);
                                return rows;
                            });
                        if (deleted < deleteBatchRows) break;
                    }
                }

                await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                    dbPath,
                    async () =>
                    {
                        using ScanContext rollupDb = StorageManager.OpenExistingScanContext(ScanId);
                        await StorageManager.ComputeAndStoreWebPageRollupsAsync(rollupDb, ScanId);
                        await StorageManager.PopulateWebPartUniqueAsync(rollupDb, ScanId, ClassicCompatibility.MappingManager);
                        await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(rollupDb, dbPath, force: false);
                    });

                // Aggregate publishing site summaries in 100-site batched ReadOnly queries (releasing the writer gate
                // between committed batches so large tenants never hold the assessment writer lock across 50,000 SELECTs).
                await StorageManager.PopulatePublishingSiteSummaryBoundedAsync(ScanId);

                // Stream ClassicWebSummaries in keyset-paginated ReadOnly batches (O(1) RAM, zero EF tracking) and
                // persist ClassicSiteSummaries in bounded 200-site transactions so WAL stays small on large tenants.
                const int webReadBatchSize = 500;
                const int siteWriteBatchSize = 200;
                string afterSiteUrl = null;
                string afterWebUrl = null;
                string lastSiteUrl = null;
                HashSet<string> webTemplates = null;
                HashSet<string> remediationCodes = null;
                ClassicSiteSummary classicSiteCollection = null;
                List<ClassicSiteSummary> pendingSites = new(siteWriteBatchSize);

                async Task FlushPendingSiteSummariesAsync()
                {
                    if (pendingSites.Count == 0) return;
                    ClassicSiteSummary[] chunk = pendingSites.ToArray();
                    pendingSites.Clear();
                    await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                        dbPath,
                        async () =>
                        {
                            using ScanContext siteDb = StorageManager.OpenExistingScanContext(ScanId);
                            siteDb.ClassicSiteSummaries.AddRange(chunk);
                            await siteDb.SaveChangesAsync();
                            await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(siteDb, dbPath, force: false);
                        });
                }

                while (true)
                {
                    List<ClassicWebSummary> webBatch;
                    using (await SqliteDatabaseCoordinator.EnterReadAsync(dbPath, CancellationToken.None))
                    using (ScanContext readDb = StorageManager.OpenExistingScanContext(ScanId, readOnly: true))
                    {
                        IQueryable<ClassicWebSummary> query = afterSiteUrl == null
                            ? readDb.ClassicWebSummaries.AsNoTracking()
                                .Where(p => p.ScanId == ScanId)
                            : readDb.ClassicWebSummaries.AsNoTracking()
                                .Where(p => p.ScanId == ScanId &&
                                            (string.Compare(p.SiteUrl, afterSiteUrl) > 0 ||
                                             (p.SiteUrl == afterSiteUrl && string.Compare(p.WebUrl, afterWebUrl) > 0)));
                        webBatch = await EFQuery.ToListAsync(
                            query
                                .OrderBy(p => p.SiteUrl)
                                .ThenBy(p => p.WebUrl)
                                .Take(webReadBatchSize));
                    }

                    if (webBatch.Count == 0) break;

                    foreach (ClassicWebSummary web in webBatch)
                    {
                        if (lastSiteUrl == null || lastSiteUrl != web.SiteUrl)
                        {
                            if (lastSiteUrl != null)
                            {
                                FinalizeClassicSiteCollection(webTemplates, remediationCodes, classicSiteCollection, pendingSites);
                                if (pendingSites.Count >= siteWriteBatchSize)
                                    await FlushPendingSiteSummariesAsync();
                            }

                            classicSiteCollection = new ClassicSiteSummary { ScanId = ScanId, SiteUrl = web.SiteUrl, };
                            lastSiteUrl = web.SiteUrl;
                            webTemplates = new HashSet<string>();
                            remediationCodes = new HashSet<string>();
                        }

                        if (web.WebUrl != "/")
                        {
                            classicSiteCollection.SubWebCount++;
                            int depth = CountCharsUsingForeachSpan(web.WebUrl, '/');
                            if (depth > classicSiteCollection.SubWebDepth)
                                classicSiteCollection.SubWebDepth = depth;
                            webTemplates.Add(web.Template);
                            if (web.LastItemUserModifiedDate > classicSiteCollection.LastItemUserModifiedDate)
                                classicSiteCollection.LastItemUserModifiedDate = web.LastItemUserModifiedDate;
                        }
                        else
                        {
                            classicSiteCollection.RootWebTemplate = web.Template;
                            classicSiteCollection.LastItemUserModifiedDate = web.LastItemUserModifiedDate;
                        }

                        classicSiteCollection.ClassicLists += web.ClassicLists;
                        classicSiteCollection.ModernLists += web.ModernLists;

                        classicSiteCollection.ClassicPages += web.ClassicPages;
                        classicSiteCollection.ModernPages += web.ModernPages;
                        classicSiteCollection.ClassicWikiPages += web.ClassicWikiPages;
                        classicSiteCollection.ClassicASPXPages += web.ClassicASPXPages;
                        classicSiteCollection.ClassicBlogPages += web.ClassicBlogPages;
                        classicSiteCollection.ClassicWebPartPages += web.ClassicWebPartPages;
                        classicSiteCollection.ClassicPublishingPages += web.ClassicPublishingPages;

                        classicSiteCollection.PagesWithWebParts += web.PagesWithWebParts;
                        classicSiteCollection.MappableWebPartPages += web.MappableWebPartPages;
                        classicSiteCollection.UnmappedWebPartPages += web.UnmappedWebPartPages;
                        classicSiteCollection.UncustomizedHomePages += web.UncustomizedHomePages;
                        classicSiteCollection.AvgMappingPercentage +=
                            web.AvgMappingPercentage * (web.MappableWebPartPages + web.UnmappedWebPartPages);

                        classicSiteCollection.ClassicWorkflows += web.ClassicWorkflows;
                        classicSiteCollection.ClassicInfoPathForms += web.ClassicInfoPathForms;
                        classicSiteCollection.ClassicExtensibilities += web.ClassicExtensibilities;
                        classicSiteCollection.SharePointAddIns += web.SharePointAddIns;
                        classicSiteCollection.AzureACSPrincipals += web.AzureACSPrincipals;

                        AggregateRemediationCodes(remediationCodes, web.AggregatedRemediationCodes);
                    }

                    ClassicWebSummary tail = webBatch[^1];
                    afterSiteUrl = tail.SiteUrl;
                    afterWebUrl = tail.WebUrl;
                    if (webBatch.Count < webReadBatchSize) break;
                }

                FinalizeClassicSiteCollection(webTemplates, remediationCodes, classicSiteCollection, pendingSites);
                await FlushPendingSiteSummariesAsync();

                if (Options.CollectsUsageInformation)
                {
                    using ScanContext dbContext = StorageManager.OpenExistingScanContext(ScanId);
                    while (true)
                    {
                        int deleted = await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                            dbPath,
                            async () =>
                            {
                                using ScanContext delDb = StorageManager.OpenExistingScanContext(ScanId);
                                return await delDb.Database.ExecuteSqlRawAsync(
                                    $"DELETE FROM \"ClassicPageAuditUsages\" WHERE rowid IN (SELECT rowid FROM \"ClassicPageAuditUsages\" WHERE \"ScanId\" = {{0}} LIMIT {deleteBatchRows});",
                                    ScanId);
                            });
                        if (deleted < deleteBatchRows) break;
                    }

                    Authentication.AuthenticationManager authManager = ScanManager.GetScanAuthenticationManager(ScanId);
                    Storage.Scan scan = dbContext.Scans.FirstOrDefault(p => p.ScanId == ScanId);
                    string environment = scan?.CLIEnvironment ??
                                         PnP.Core.Services.Microsoft365Environment.Production.ToString();
                    int windowDays = Options.AuditLogWindowDays;
                    DateTime windowEnd = DateTime.UtcNow;
                    DateTime windowStart = windowEnd.AddDays(-windowDays);
                    CancellationToken ct = ScanManager.GetCancellationTokenSource(ScanId).Token;
                    try
                    {
                        await StorageManager.CollectAndStoreAuditLogUsageAsync(
                            dbContext,
                            ScanId,
                            authManager,
                            environment,
                            windowStart,
                            windowEnd,
                            ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        Logger.Warning("Audit log collection was cancelled for scan {ScanId}", ScanId);
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        Logger.Warning("Audit log collection was cancelled for scan {ScanId}", ScanId);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning(
                            ex,
                            "Audit log collection failed for scan {ScanId}: {Error}",
                            ScanId,
                            ex.Message);

                        try
                        {
                            List<string> siteUrls = dbContext.ClassicSiteSummaries.Where(p => p.ScanId == ScanId)
                                .Select(p => p.SiteUrl)
                                .ToList();
                            List<ClassicPageAuditUsage> errorRecords = siteUrls.Select(siteUrl =>
                                    new PnP.Scanning.Core.Storage.ClassicPageAuditUsage
                                    {
                                        ScanId = ScanId,
                                        SiteUrl = siteUrl,
                                        WebUrl = "/",
                                        PageUrl = siteUrl,
                                        AuditWindowStart = windowStart,
                                        AuditWindowEnd = windowEnd,
                                        QueryStatus = "error",
                                        SkipReason =
                                            $"{ex.GetType().Name}: {ex.Message[..Math.Min(200, ex.Message.Length)]}",
                                    })
                                .ToList();
                            if (errorRecords.Count > 0)
                                await dbContext.BulkInsertAsync(errorRecords);
                        }
                        catch (Exception writeEx)
                        {
                            Logger.Warning(writeEx, "Could not write error rows for scan {ScanId}", ScanId);
                        }
                    }
                }

                // Clear ClassicPostScanInProgress ONLY after all derived summary batches (and audit collection) finished!
                await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                    dbPath,
                    async () =>
                    {
                        using ScanContext clearDb = StorageManager.OpenExistingScanContext(ScanId);
                        Property marker = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
                            clearDb.Properties,
                            p => p.ScanId == ScanId && p.Name == StorageManager.ClassicPostScanInProgressProperty);
                        if (marker != null)
                        {
                            clearDb.Properties.Remove(marker);
                            await clearDb.SaveChangesAsync();
                        }

                        await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(clearDb, dbPath, force: true);
                    });
            }
            catch (Exception ex) when (ex is not OperationCanceledException &&
                                       !StorageExceptionClassifier.IsLocalStorageOrIntegrityFailure(ex))
            {
                throw new global::PnP.Scanning.Core.Pipeline.Contracts.Module.SnapshotIntegrityException(
                    $"Legacy Classic post-scan summary rebuild failed for assessment {ScanId} while incomplete: {ex.Message}");
            }

            Logger.Information("Post assessment work done");
        }

        private static void FinalizeClassicSiteCollection(
            HashSet<string> webTemplates,
            HashSet<string> remediationCodes,
            ClassicSiteSummary classicSiteCollection,
            List<ClassicSiteSummary> output)
        {
            // All Webs can fail before producing summaries. Keep their discovery/error rows
            // reportable without a secondary NullReferenceException during post-scan rollup.
            if (classicSiteCollection == null) return;
            // Get the unique list of sub web templates
            if (webTemplates.Count > 0)
            {
                classicSiteCollection.SubWebTemplates = string.Join(",", webTemplates);
            }

            if (remediationCodes.Count > 0)
            {
                classicSiteCollection.AggregatedRemediationCodes = string.Join(",", remediationCodes);
            }

            // T9: normalize the accumulated page-percentage sum into the site-wide weighted mean over measurable pages.
            int measuredSitePages = classicSiteCollection.MappableWebPartPages + classicSiteCollection.UnmappedWebPartPages;
            if (measuredSitePages > 0)
            {
                classicSiteCollection.AvgMappingPercentage /= measuredSitePages;
            }

            output.Add(classicSiteCollection);
        }

        internal static SiteType GetSiteType(string webTemplate)
        {
            return webTemplate.ToUpper() switch
            {
                // Modern Communication site or Topic Center
                "SITEPAGEPUBLISHING#0" => SiteType.Communication,
                // Modern team site without group
                "STS#3" => SiteType.Modern,
                // Modern team site with group
                "GROUP#0" => SiteType.Modern,
                // Microsoft Syntex Content Center
                "CONTENTCTR#0" => SiteType.Modern,
                // Site linked to Team channel, version 1
                "TEAMCHANNEL#0" => SiteType.Modern,
                // Site linked to Team channel, version 2
                "TEAMCHANNEL#1" => SiteType.Modern,
                // Tenant Admin Center site
                "TENANTADMIN#0" => SiteType.Modern,
                // Publishing portal
                "BLANKINTERNETCONTAINER#0" => SiteType.Publishing,
                // Publishing site
                "CMSPUBLISHING#0" => SiteType.Publishing,
                // Publishing site
                "BLANKINTERNET#0" => SiteType.Publishing,
                // Publishing site with workflow
                "BLANKINTERNET#2" => SiteType.Publishing,
                // Blog
                "BLOG#0" => SiteType.Blog,
                // Everything else
                _ => SiteType.Classic,
            };
        }

        private static void AggregateRemediationCodes(HashSet<string> remediationCodes, string input)
        {
            var split = input?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (split != null)
            {
                foreach (var code in split)
                {
                    remediationCodes.Add(code);
                }
            }
        }

        private static int CountCharsUsingForeachSpan(string source, char toFind)
        {
            int count = 0;
            foreach (var c in source.AsSpan())
            {
                if (c == toFind)
                {
                    count++;
                }
            }

            return count;
        }
    }
}