using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.EntityFrameworkCore;
using PnP.Core.Admin.Model.SharePoint;
using PnP.Core.Model.SharePoint;
using PnP.Scanning.Core.Scanners;
using PnP.Scanning.Core.Storage;
using Serilog;

namespace PnP.Scanning.Core.Services
{
    internal sealed class TelemetryManager
    {
        private bool skipTelemetry;
        private readonly TelemetryClient telemetryClient;
        private readonly TelemetryConfiguration telemetryConfiguration;

        private const string EngineVersion = "Version";
        private const string AADTenantId = "AADTenantId";
        private const string ScanMode = "Mode";
        private const string TenantEnvironment = "Environment";
        private const string AuthMode = "AuthMode";
        private const string UsesTenant = "UsesTenant";
        private const string UsesSitesList = "UsesSitesList";
        private const string UsesSitesFile = "UsesSitesFile";
        private const string Threads = "Threads";
        private const string UsesCertPath = "UsesCertPath";
        private const string UsesCertFile = "UsesCertFile";

        public TelemetryManager(StorageManager storageManager)
        {
            StorageManager = storageManager;

            // A session that starts opted out creates no telemetry client at all.
            if (IsDisabled(Environment.GetEnvironmentVariable(DisableTelemetryVariable)))
            {
                skipTelemetry = true;
                return;
            }

            try
            {
                telemetryConfiguration = TelemetryConfiguration.CreateDefault();
#if DEBUG
                telemetryConfiguration.ConnectionString =
 "InstrumentationKey=e9f3c71a-c861-44b1-8e35-b513e101f743;IngestionEndpoint=https://westus2-2.in.applicationinsights.azure.com/;LiveEndpoint=https://westus2.livediagnostics.monitor.azure.com/;ApplicationId=367148dd-e9be-4dd5-a93c-4343906f39fa";
#else
                telemetryConfiguration.ConnectionString =
                    "InstrumentationKey=2563091f-0bef-4ac7-8bb7-532268d52601;IngestionEndpoint=https://westus2-2.in.applicationinsights.azure.com/;LiveEndpoint=https://westus2.livediagnostics.monitor.azure.com/;ApplicationId=27abf4b2-b1e0-4788-a027-3c77fe94b63b";
#endif
                telemetryClient = new TelemetryClient(telemetryConfiguration);

                telemetryClient.Context.Session.Id = Guid.NewGuid().ToString();
                telemetryClient.Context.Cloud.RoleInstance = "PnPMicrosoft365Scanner";
                telemetryClient.Context.Device.OperatingSystem = Environment.OSVersion.ToString();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not initialize telemetry client");
                telemetryClient = null;
            }
        }

        internal StorageManager StorageManager { get; private set; }

        internal Storage.Scan Scan { get; private set; }

        internal Guid TenantId { get; set; }

        internal string Version { get; set; }

        /// <summary>
        /// Names the environment variable that turns telemetry off for the session when it holds any value.
        /// </summary>
        internal const string DisableTelemetryVariable = "PNP_DISABLETELEMETRY";

        /// <summary>
        /// Reads the opt-out setting; the environment variable <see cref="DisableTelemetryVariable"/> by default.
        /// </summary>
        internal Func<string> DisableTelemetrySetting { get; init; } =
            () => Environment.GetEnvironmentVariable(DisableTelemetryVariable);

        /// <summary>Checks whether a value of the opt-out setting turns telemetry off: any value does.</summary>
        internal static bool IsDisabled(string setting) => !string.IsNullOrEmpty(setting);

        /// <summary>
        /// Checks whether this session sends no telemetry: the opt-out setting holds a value, or the telemetry
        /// client could not be created. An opted-out session sends no event at all and stays opted out.
        /// </summary>
        internal bool TelemetryIsOff()
        {
            if (!skipTelemetry && IsDisabled(DisableTelemetrySetting()))
            {
                skipTelemetry = true;
            }

            return skipTelemetry || telemetryClient == null;
        }

        /// <summary>Sends the existing assessment telemetry event without altering its metric contract.</summary>
        internal Task LogEventAsync(Guid scanId, TelemetryEvent telemetryEvent)
        {
            if (TelemetryIsOff())
            {
                return Task.CompletedTask;
            }

            try
            {
                // Prepare event data
                Dictionary<string, string> properties = new() { { EngineVersion, Version } };

                // Send the event
                telemetryClient.TrackEvent($"{telemetryEvent}", properties);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not send telemetry event");
            }

            return Task.CompletedTask;
        }


        internal async Task LogScanEventAsync(Guid scanId, TelemetryEvent telemetryEvent)
        {
            if (TelemetryIsOff())
            {
                return;
            }

            // The event describes this assessment only, also while another assessment sends its own event.
            Storage.Scan scan = await InitializeTelemetryDataAsync(scanId);
            if (scan == null)
            {
                return;
            }

            try
            {
                // Prepare event data
                Dictionary<string, string> properties = new();
                Dictionary<string, double> metrics = new();

                // Populate the default properties
                PopulateDefaultProperties(properties, scan, Version);

                // Populate event properties (if any)
                PopulateScanProperties(properties, scanId, scan);

                // Send the event
                telemetryClient.TrackEvent($"{scan.CLIMode}{telemetryEvent}", properties, metrics);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not send telemetry event");
            }
        }

        internal async Task LogScanEndAsync(Guid scanId)
        {
            if (TelemetryIsOff())
            {
                return;
            }

            // The event describes this assessment only, also while another assessment sends its own event.
            Storage.Scan scan = await InitializeTelemetryDataAsync(scanId);
            if (scan == null)
            {
                return;
            }

            try
            {
                // Prepare event data
                Dictionary<string, string> properties = new();
                Dictionary<string, double> metrics = new();

                // Populate the default properties
                PopulateDefaultProperties(properties, scan, Version);

                // Populate event properties (if any)
                PopulateScanProperties(properties, scanId, scan);

                // Populate generic scan properties (if any)
                await PopulatePropertiesAsync(scanId, properties);

                // Populate generic metrics
                await PopulateMetricsAsync(scanId, metrics);

                // PER SCAN COMPONENT: Update telemetry data per scan component

                // Populate event specific metrics
                //if (Scan.CLIMode.Equals(Mode.Syntex.ToString()))
                //{
                //    await PopulateSyntexMetricsAsync(scanId, metrics);
                //}
                //else 
                if (scan.CLIMode.Equals(Mode.Workflow.ToString()))
                {
                    await PopulateWorkflowMetricsAsync(scanId, metrics);
                }
                else if (scan.CLIMode.Equals(Mode.InfoPath.ToString()))
                {
                    await PopulateInfoPathMetricsAsync(scanId, metrics);
                }
                else if (scan.CLIMode.Equals(Mode.AddInsACS.ToString()))
                {
                    await PopulateAddInsACSMetricsAsync(scanId, metrics);
                }
                else if (scan.CLIMode.Equals(Mode.Alerts.ToString()))
                {
                    await PopulateAlertsMetricsAsync(scanId, metrics);
                }
                else if (scan.CLIMode.Equals(Mode.Classic.ToString()))
                {
                    await PopulateClassicMetricsAsync(scanId, metrics);
                }

                // Send the event
                telemetryClient.TrackEvent($"{scan.CLIMode}{TelemetryEvent.Done}", properties, metrics);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not send telemetry event");
            }
            finally
            {
                // Ensure scan done event is sent immediately 
                telemetryClient.Flush();
            }
        }

        /// <summary>Loads stored assessment facts and populates the existing mode-specific telemetry metrics.</summary>
        private async Task PopulateMetricsAsync(Guid scanId, Dictionary<string, double> metric)
        {
            using (ScanContext dbContext = await StorageManager.GetScanContextForDataExportAsync(scanId))
            {
                int siteCollectionCount = await dbContext.SiteCollections.CountAsync();
                int webCount = await dbContext.Webs.CountAsync();
                int failedWebCount = await dbContext.Webs.CountAsync(p => p.Status == SiteWebStatus.Failed);
                int failedSiteCollectionCount =
                    await dbContext.SiteCollections.CountAsync(p => p.Status == SiteWebStatus.Failed);

                int scanDurationInMinutes = 0;
                // Use current value as otherwise end date is not yet set
                Storage.Scan scan = await StorageManager.GetTelemetryScanInformationAsync(scanId);
                if (scan.EndDate != DateTime.MinValue && scan.EndDate != DateTime.MaxValue &&
                    scan.StartDate != DateTime.MinValue && scan.StartDate != DateTime.MaxValue)
                {
                    scanDurationInMinutes = (int)(scan.EndDate - scan.StartDate).TotalMinutes;
                }

                metric.Add("SiteCollectionCount", siteCollectionCount);
                metric.Add("WebCount", webCount);
                metric.Add("FailedSiteCollectionCount", failedSiteCollectionCount);
                metric.Add("FailedWebCount", failedWebCount);
                metric.Add("ScanDurationInMinutes", scanDurationInMinutes);
            }
        }

        /// <summary>
        /// Populates the Classic counts, and the counts of the assessment's page analysis when it has one
        /// (<see cref="PageDependencies.Export.PageDependencyTelemetry"/>).
        /// </summary>
        private async Task PopulateClassicMetricsAsync(Guid scanId, Dictionary<string, double> metric)
        {
            using (var dbContext = await StorageManager.GetScanContextForDataExportAsync(scanId))
            {
                BuildClassicMetrics(dbContext, metric);
                try
                {
                    await PageDependencies.Export.PageDependencyTelemetry.AddMetricsAsync(
                        dbContext,
                        scanId,
                        metric,
                        CancellationToken.None);
                }
                catch (Exception ex)
                {
                    // The event is sent with the Classic counts; only the page analysis counts are left out.
                    Log.Warning(ex, "Could not count the page analysis for telemetry");
                }
            }
        }

        /// <summary>
        /// T14 — builds the classic page-scan telemetry payload (page type distribution + page
        /// transformation readiness) from the scan's stored page inventory. Pure over the
        /// <see cref="ScanContext"/> (no network, no scan-status gating) so it can be unit-tested
        /// against the in-memory SQLite fixture — same testability split as the storage/export cores.
        /// For an assessment with a native analysis the stored inventory holds every analyzed classic page, so the
        /// payload counts the pages the report selects, under the page type the report gives them, and the web
        /// parts on those pages. The metric names and their meaning stay the same. Such an assessment also reports
        /// how its .aspx files divide over their page handlers, see <see cref="AddHandlerMetrics"/>.
        /// </summary>
        internal static void BuildClassicMetrics(ScanContext dbContext, Dictionary<string, double> metric)
        {
            bool hasNative = dbContext.PhaseRuns.AsNoTracking()
                .Any(run => run.ModuleKey == PnP.Scanning.Core.ClassicPages.ClassicPageModule.Key);
            if (!hasNative)
            {
                BuildClassicMetrics(dbContext, metric, reportedFiles: null);
                return;
            }

            // Single sequential scan per table (O(F + P + WP + T) time) backed by a 2 MB-capped ephemeral SQLite
            // scratch index (strict O(1) RAM — zero tenant-wide dictionaries, sets, or unbounded handler maps).
            int[] countedHandlers = new int[CountedHandlers.Length];
            int handlerTotal = 0;
            int handlerOtherMicrosoft = 0;
            int handlerCustom = 0;
            int handlerUnknown = 0;

            int pageCount = 0;
            int wikiPageCount = 0;
            int webPartPageCount = 0;
            int aspxPageCount = 0;
            int publishingPageCount = 0;
            int blogPageCount = 0;
            int delveBlogPageCount = 0;
            int homePageCount = 0;
            int uncustomizedHomePageCount = 0;
            int pagesWithWebParts = 0;
            int mappableWebPartPages = 0;
            int unmappedWebPartPages = 0;
            double mappingPercentageSum = 0;
            int webPartCount = 0;
            int uniqueWebPartTypeCount = 0;
            int mappableWebPartTypeCount = 0;
            int unmappedWebPartTypeCount = 0;

            using (EphemeralTelemetryIndex scratch = new())
            {
                // 1. Single scan of SPFile: bucket handlers directly into fixed scalars + index selected file types.
                using (Microsoft.Data.Sqlite.SqliteTransaction tx = scratch.BeginTransaction())
                {
                    foreach (SPFile facts in dbContext.SPFiles.AsNoTracking())
                    {
                        if (!PnP.Scanning.Core.ClassicPages.Compatibility.ClassicReportCsvProjection.IsAspx(
                                facts.FileName,
                                facts.ServerRelativeUrl))
                            continue;

                        PnP.Scanning.Core.ClassicPages.Compatibility.AspxCsvRow row = new(facts);
                        string handler = row.PageHandler ?? "";
                        handlerTotal++;
                        if (string.IsNullOrEmpty(handler))
                        {
                            handlerUnknown++;
                        }
                        else
                        {
                            int matched = -1;
                            for (int i = 0; i < CountedHandlers.Length; i++)
                            {
                                if (string.Equals(CountedHandlers[i].Handler, handler, StringComparison.Ordinal))
                                {
                                    matched = i;
                                    break;
                                }
                            }

                            if (matched >= 0)
                                countedHandlers[matched]++;
                            else if (handler.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
                                     handler.StartsWith("System.", StringComparison.OrdinalIgnoreCase))
                                handlerOtherMicrosoft++;
                            else
                                handlerCustom++;
                        }

                        string type = PnP.Scanning.Core.ClassicPages.Compatibility.ClassicReportCsvProjection
                            .SelectedPageType(row);
                        if (type != null)
                            scratch.UpsertFile(facts.SiteCollectionId, facts.FileUniqueId, type, tx);
                    }

                    tx.Commit();
                }

                // 2. Single scan of ClassicPages: resolve selected page type via PK lookup and record reported pages.
                using (Microsoft.Data.Sqlite.SqliteTransaction tx = scratch.BeginTransaction())
                {
                    foreach (ClassicPage page in dbContext.ClassicPages.AsNoTracking())
                    {
                        string pageType;
                        if (page.FileUniqueId is not Guid fileId)
                        {
                            pageType = ClassicPageRules.BlogPage;
                        }
                        else if (page.SiteCollectionId is Guid siteId)
                        {
                            pageType = scratch.LookupFilePageType(siteId, fileId, tx);
                            if (pageType == null) continue;
                        }
                        else
                        {
                            continue;
                        }

                        scratch.AddReportedPage(page.SiteUrl ?? "", page.WebUrl ?? "", page.PageUrl ?? "", tx);
                        pageCount++;

                        switch (pageType)
                        {
                            case ClassicPageRules.WikiPage:
                                wikiPageCount++;
                                break;
                            case ClassicPageRules.WebPartPage:
                                webPartPageCount++;
                                break;
                            case ClassicPageRules.ASPXPage:
                                aspxPageCount++;
                                break;
                            case ClassicPageRules.PublishingPage:
                                publishingPageCount++;
                                break;
                            case ClassicPageRules.BlogPage:
                                blogPageCount++;
                                break;
                            case ClassicPageRules.DelveBlogPage:
                                delveBlogPageCount++;
                                break;
                        }

                        if (page.HomePage == true) homePageCount++;
                        if (page.UncustomizedHomePage) uncustomizedHomePageCount++;
                        if (page.WebPartCount > 0)
                        {
                            pagesWithWebParts++;
                            mappingPercentageSum += page.MappingPercentage;
                            if (page.MappingPercentage >= 100) mappableWebPartPages++;
                            else unmappedWebPartPages++;
                        }
                    }

                    tx.Commit();
                }

                // 3. Single scan of ClassicPageWebParts: count parts on reported pages and record distinct types.
                using (Microsoft.Data.Sqlite.SqliteTransaction tx = scratch.BeginTransaction())
                {
                    foreach (var wp in dbContext.ClassicPageWebParts.AsNoTracking()
                                 .Select(w => new { w.SiteUrl, w.WebUrl, w.PageUrl, w.WebPartType }))
                    {
                        if (!scratch.IsReportedPage(wp.SiteUrl ?? "", wp.WebUrl ?? "", wp.PageUrl ?? "", tx))
                            continue;
                        scratch.AddReportedWebPartType(wp.WebPartType ?? "", tx);
                        webPartCount++;
                    }

                    tx.Commit();
                }

                // 4. Single scan of ClassicWebPartUniques: count reported unique types.
                foreach (ClassicWebPartUnique unique in dbContext.ClassicWebPartUniques.AsNoTracking())
                {
                    if (!scratch.IsReportedWebPartType(unique.WebPartType ?? ""))
                        continue;
                    uniqueWebPartTypeCount++;
                    if (unique.InMappingFile) mappableWebPartTypeCount++;
                    else unmappedWebPartTypeCount++;
                }
            }

            metric.Add("ClassicPageCount", pageCount);
            metric.Add("ClassicPageWikiCount", wikiPageCount);
            metric.Add("ClassicPageWebPartPageCount", webPartPageCount);
            metric.Add("ClassicPageASPXCount", aspxPageCount);
            metric.Add("ClassicPagePublishingCount", publishingPageCount);
            metric.Add("ClassicPageBlogCount", blogPageCount);
            metric.Add("ClassicPageDelveBlogCount", delveBlogPageCount);
            metric.Add("ClassicPageHomePageCount", homePageCount);
            metric.Add("ClassicPageUncustomizedHomePageCount", uncustomizedHomePageCount);
            metric.Add("ClassicPagePagesWithWebPartsCount", pagesWithWebParts);
            metric.Add("ClassicPageMappableWebPartPagesCount", mappableWebPartPages);
            metric.Add("ClassicPageUnmappedWebPartPagesCount", unmappedWebPartPages);
            metric.Add(
                "ClassicPageAvgMappingPercentage",
                pagesWithWebParts > 0 ? mappingPercentageSum / pagesWithWebParts : 0);
            metric.Add("ClassicPageWebPartCount", webPartCount);
            metric.Add("ClassicPageUniqueWebPartTypeCount", uniqueWebPartTypeCount);
            metric.Add("ClassicPageMappableWebPartTypeCount", mappableWebPartTypeCount);
            metric.Add("ClassicPageUnmappedWebPartTypeCount", unmappedWebPartTypeCount);

            metric.Add("ClassicAspxFileCount", handlerTotal);
            for (int i = 0; i < CountedHandlers.Length; i++)
                metric.Add($"ClassicAspxHandler{CountedHandlers[i].Name}Count", countedHandlers[i]);
            metric.Add("ClassicAspxHandlerOtherMicrosoftCount", handlerOtherMicrosoft);
            metric.Add("ClassicAspxHandlerCustomCount", handlerCustom);
            metric.Add("ClassicAspxHandlerUnknownCount", handlerUnknown);
        }

        /// <summary>
        /// Ephemeral file-backed SQLite scratch store bounding completion-telemetry memory to O(1) RAM
        /// while scanning SPFile, ClassicPages, ClassicPageWebParts, and ClassicWebPartUniques once each.
        /// </summary>
        private sealed class EphemeralTelemetryIndex : IDisposable
        {
            private readonly string path;
            private readonly Microsoft.Data.Sqlite.SqliteConnection connection;
            private readonly Microsoft.Data.Sqlite.SqliteCommand upsertFile;
            private readonly Microsoft.Data.Sqlite.SqliteCommand lookupFile;
            private readonly Microsoft.Data.Sqlite.SqliteCommand addPage;
            private readonly Microsoft.Data.Sqlite.SqliteCommand hasPage;
            private readonly Microsoft.Data.Sqlite.SqliteCommand addWpType;
            private readonly Microsoft.Data.Sqlite.SqliteCommand hasWpType;

            internal EphemeralTelemetryIndex()
            {
                path = Path.Combine(Path.GetTempPath(), $"pnp-telemetry-{Guid.NewGuid():N}.db");
                connection = new Microsoft.Data.Sqlite.SqliteConnection(
                    new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    {
                        DataSource = path,
                        Pooling = false,
                    }.ToString());
                connection.Open();
                try
                {
                    using (var setup = connection.CreateCommand())
                    {
                        setup.CommandText =
                            """
                            PRAGMA journal_mode = OFF;
                            PRAGMA synchronous = OFF;
                            PRAGMA cache_size = -2000;
                            CREATE TABLE SelectedFiles (
                                SiteId BLOB NOT NULL,
                                FileId BLOB NOT NULL,
                                PageType TEXT NOT NULL,
                                PRIMARY KEY (SiteId, FileId)
                            ) WITHOUT ROWID;
                            CREATE TABLE ReportedPages (
                                SiteUrl TEXT NOT NULL,
                                WebUrl TEXT NOT NULL,
                                PageUrl TEXT NOT NULL,
                                PRIMARY KEY (SiteUrl, WebUrl, PageUrl)
                            ) WITHOUT ROWID;
                            CREATE TABLE ReportedWpTypes (
                                WebPartType TEXT PRIMARY KEY
                            ) WITHOUT ROWID;
                            """;
                        setup.ExecuteNonQuery();
                    }

                    upsertFile = connection.CreateCommand();
                    upsertFile.CommandText = "INSERT OR REPLACE INTO SelectedFiles (SiteId, FileId, PageType) VALUES ($s, $f, $t);";
                    upsertFile.Parameters.Add("$s", Microsoft.Data.Sqlite.SqliteType.Blob);
                    upsertFile.Parameters.Add("$f", Microsoft.Data.Sqlite.SqliteType.Blob);
                    upsertFile.Parameters.Add("$t", Microsoft.Data.Sqlite.SqliteType.Text);

                    lookupFile = connection.CreateCommand();
                    lookupFile.CommandText = "SELECT PageType FROM SelectedFiles WHERE SiteId = $s AND FileId = $f;";
                    lookupFile.Parameters.Add("$s", Microsoft.Data.Sqlite.SqliteType.Blob);
                    lookupFile.Parameters.Add("$f", Microsoft.Data.Sqlite.SqliteType.Blob);

                    addPage = connection.CreateCommand();
                    addPage.CommandText = "INSERT OR IGNORE INTO ReportedPages (SiteUrl, WebUrl, PageUrl) VALUES ($s, $w, $p);";
                    addPage.Parameters.Add("$s", Microsoft.Data.Sqlite.SqliteType.Text);
                    addPage.Parameters.Add("$w", Microsoft.Data.Sqlite.SqliteType.Text);
                    addPage.Parameters.Add("$p", Microsoft.Data.Sqlite.SqliteType.Text);

                    hasPage = connection.CreateCommand();
                    hasPage.CommandText = "SELECT 1 FROM ReportedPages WHERE SiteUrl = $s AND WebUrl = $w AND PageUrl = $p;";
                    hasPage.Parameters.Add("$s", Microsoft.Data.Sqlite.SqliteType.Text);
                    hasPage.Parameters.Add("$w", Microsoft.Data.Sqlite.SqliteType.Text);
                    hasPage.Parameters.Add("$p", Microsoft.Data.Sqlite.SqliteType.Text);

                    addWpType = connection.CreateCommand();
                    addWpType.CommandText = "INSERT OR IGNORE INTO ReportedWpTypes (WebPartType) VALUES ($t);";
                    addWpType.Parameters.Add("$t", Microsoft.Data.Sqlite.SqliteType.Text);

                    hasWpType = connection.CreateCommand();
                    hasWpType.CommandText = "SELECT 1 FROM ReportedWpTypes WHERE WebPartType = $t;";
                    hasWpType.Parameters.Add("$t", Microsoft.Data.Sqlite.SqliteType.Text);
                }
                catch
                {
                    connection.Dispose();
                    TryDelete(path);
                    throw;
                }
            }

            internal Microsoft.Data.Sqlite.SqliteTransaction BeginTransaction() => connection.BeginTransaction();

            internal void UpsertFile(Guid siteId, Guid fileId, string pageType, Microsoft.Data.Sqlite.SqliteTransaction tx)
            {
                upsertFile.Transaction = tx;
                upsertFile.Parameters["$s"].Value = siteId.ToByteArray();
                upsertFile.Parameters["$f"].Value = fileId.ToByteArray();
                upsertFile.Parameters["$t"].Value = pageType;
                upsertFile.ExecuteNonQuery();
            }

            internal string LookupFilePageType(Guid siteId, Guid fileId, Microsoft.Data.Sqlite.SqliteTransaction tx)
            {
                lookupFile.Transaction = tx;
                lookupFile.Parameters["$s"].Value = siteId.ToByteArray();
                lookupFile.Parameters["$f"].Value = fileId.ToByteArray();
                return lookupFile.ExecuteScalar() as string;
            }

            internal void AddReportedPage(string siteUrl, string webUrl, string pageUrl, Microsoft.Data.Sqlite.SqliteTransaction tx)
            {
                addPage.Transaction = tx;
                addPage.Parameters["$s"].Value = siteUrl;
                addPage.Parameters["$w"].Value = webUrl;
                addPage.Parameters["$p"].Value = pageUrl;
                addPage.ExecuteNonQuery();
            }

            internal bool IsReportedPage(string siteUrl, string webUrl, string pageUrl, Microsoft.Data.Sqlite.SqliteTransaction tx)
            {
                hasPage.Transaction = tx;
                hasPage.Parameters["$s"].Value = siteUrl;
                hasPage.Parameters["$w"].Value = webUrl;
                hasPage.Parameters["$p"].Value = pageUrl;
                return hasPage.ExecuteScalar() != null;
            }

            internal void AddReportedWebPartType(string type, Microsoft.Data.Sqlite.SqliteTransaction tx)
            {
                addWpType.Transaction = tx;
                addWpType.Parameters["$t"].Value = type;
                addWpType.ExecuteNonQuery();
            }

            internal bool IsReportedWebPartType(string type)
            {
                hasWpType.Parameters["$t"].Value = type;
                return hasWpType.ExecuteScalar() != null;
            }

            public void Dispose()
            {
                try { upsertFile.Dispose(); } catch { }
                try { lookupFile.Dispose(); } catch { }
                try { addPage.Dispose(); } catch { }
                try { hasPage.Dispose(); } catch { }
                try { addWpType.Dispose(); } catch { }
                try { hasWpType.Dispose(); } catch { }
                try { connection.Dispose(); } catch { }
                TryDelete(path);
            }

            private static void TryDelete(string file)
            {
                try { if (File.Exists(file)) File.Delete(file); } catch { }
            }
        }

        /// <summary>
        /// Names the page handlers that are counted one by one, with the name each has in its metric. All of them
        /// ship with SharePoint or ASP.NET.
        /// </summary>
        private static readonly (string Handler, string Name)[] CountedHandlers =
        {
            ("Microsoft.SharePoint.WebPartPages.WikiEditPage", "WikiEditPage"),
            ("Microsoft.SharePoint.WebPartPages.WebPartPage", "WebPartPage"),
            ("Microsoft.SharePoint.Publishing.TemplateRedirectionPage", "TemplateRedirectionPage"),
            ("Microsoft.SharePoint.Publishing.PublishingLayoutPage", "PublishingLayoutPage"),
            ("Microsoft.SharePoint.WebControls.ClientSidePage", "ClientSidePage"),
            ("Microsoft.SharePoint.Publishing.Internal.WebControls.MappingsFileBasePage", "MappingsFileBasePage"),
            ("Microsoft.SharePoint.MobileControls.SPMobilePage", "SPMobilePage"),
            ("System.Web.UI.Page", "SystemWebUIPage"),
        };

        /// <summary>
        /// Adds how the .aspx files of an assessment with a native analysis divide over their page handlers, the
        /// PageHandler column of <c>aspx.csv</c>. <paramref name="handlers"/> holds the number of files per handler
        /// name, with the empty name for a file whose handler is unknown. Only counts leave: a handler in
        /// <see cref="CountedHandlers"/> has its own metric, any other handler in a Microsoft or System namespace is
        /// counted as other Microsoft, and every remaining handler as custom, so a handler name an organization
        /// chose is never sent.
        /// </summary>
        internal static void AddHandlerMetrics(
            Dictionary<string, double> metric,
            IReadOnlyDictionary<string, int> handlers)
        {
            Dictionary<string, int> counted = CountedHandlers.ToDictionary(
                handler => handler.Handler,
                _ => 0,
                StringComparer.Ordinal);
            int total = 0;
            int otherMicrosoft = 0;
            int custom = 0;
            int unknown = 0;
            foreach (KeyValuePair<string, int> handler in handlers)
            {
                total += handler.Value;
                if (string.IsNullOrEmpty(handler.Key))
                {
                    unknown += handler.Value;
                }
                else if (counted.ContainsKey(handler.Key))
                {
                    counted[handler.Key] += handler.Value;
                }
                else if (handler.Key.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
                         handler.Key.StartsWith("System.", StringComparison.OrdinalIgnoreCase))
                {
                    otherMicrosoft += handler.Value;
                }
                else
                {
                    custom += handler.Value;
                }
            }

            metric.Add("ClassicAspxFileCount", total);
            foreach ((string Handler, string Name) handler in CountedHandlers)
            {
                metric.Add($"ClassicAspxHandler{handler.Name}Count", counted[handler.Handler]);
            }

            metric.Add("ClassicAspxHandlerOtherMicrosoftCount", otherMicrosoft);
            metric.Add("ClassicAspxHandlerCustomCount", custom);
            metric.Add("ClassicAspxHandlerUnknownCount", unknown);
        }

        /// <summary>
        /// Builds the classic page-scan telemetry payload from the stored page inventory. With
        /// <paramref name="reportedFiles"/>, only the pages the report selects are counted; without it (null), every
        /// stored page row is a reported page.
        /// </summary>
        internal static void BuildClassicMetrics(
            ScanContext dbContext,
            Dictionary<string, double> metric,
            Dictionary<(Guid SiteCollectionId, Guid FileUniqueId), string> reportedFiles)
        {
            HashSet<(string SiteUrl, string WebUrl, string PageUrl)> reportedPages = new();
            HashSet<string> reportedWebPartTypes = new(StringComparer.Ordinal);

            // Page type distribution (the DB only holds classic pages — modern pages are not persisted).
            int pageCount = 0;
            int wikiPageCount = 0;
            int webPartPageCount = 0;
            int aspxPageCount = 0;
            int publishingPageCount = 0;
            int blogPageCount = 0;
            int delveBlogPageCount = 0;

            int homePageCount = 0;
            int uncustomizedHomePageCount = 0;

            // Page transformation readiness — only pages that actually carry web parts contribute to
            // the mapping metrics (empty pages are 100% by the T6 convention and would mask real readiness).
            int pagesWithWebParts = 0;
            int mappableWebPartPages = 0; // fully mappable (MappingPercentage >= 100)
            int unmappedWebPartPages = 0; // partially/not mappable (< 100)
            double mappingPercentageSum = 0;

            foreach (ClassicPage page in dbContext.ClassicPages)
            {
                string pageType = page.PageType;
                if (reportedFiles != null)
                {
                    pageType = ReportedPageType(page, reportedFiles);
                    if (pageType == null)
                    {
                        continue;
                    }

                    reportedPages.Add((page.SiteUrl, page.WebUrl, page.PageUrl));
                }

                pageCount++;

                switch (pageType)
                {
                    case ClassicPageRules.WikiPage:
                        wikiPageCount++;
                        break;
                    case ClassicPageRules.WebPartPage:
                        webPartPageCount++;
                        break;
                    case ClassicPageRules.ASPXPage:
                        aspxPageCount++;
                        break;
                    case ClassicPageRules.PublishingPage:
                        publishingPageCount++;
                        break;
                    case ClassicPageRules.BlogPage:
                        blogPageCount++;
                        break;
                    case ClassicPageRules.DelveBlogPage:
                        delveBlogPageCount++;
                        break;
                }

                if (page.HomePage == true)
                {
                    homePageCount++;
                }

                if (page.UncustomizedHomePage)
                {
                    uncustomizedHomePageCount++;
                }

                if (page.WebPartCount > 0)
                {
                    pagesWithWebParts++;
                    mappingPercentageSum += page.MappingPercentage;

                    if (page.MappingPercentage >= 100)
                    {
                        mappableWebPartPages++;
                    }
                    else
                    {
                        unmappedWebPartPages++;
                    }
                }
            }

            int webPartCount = 0;
            foreach (ClassicPageWebPart webPart in dbContext.ClassicPageWebParts)
            {
                if (reportedFiles != null)
                {
                    if (!reportedPages.Contains((webPart.SiteUrl, webPart.WebUrl, webPart.PageUrl)))
                    {
                        continue;
                    }

                    reportedWebPartTypes.Add(webPart.WebPartType);
                }

                webPartCount++;
            }

            // Scan-wide unique web part inventory (one row per distinct type, see T9).
            int uniqueWebPartTypeCount = 0;
            int mappableWebPartTypeCount = 0;
            int unmappedWebPartTypeCount = 0;
            foreach (ClassicWebPartUnique unique in dbContext.ClassicWebPartUniques)
            {
                if (reportedFiles != null && !reportedWebPartTypes.Contains(unique.WebPartType))
                {
                    continue;
                }

                uniqueWebPartTypeCount++;
                if (unique.InMappingFile)
                {
                    mappableWebPartTypeCount++;
                }
                else
                {
                    unmappedWebPartTypeCount++;
                }
            }

            metric.Add("ClassicPageCount", pageCount);
            metric.Add("ClassicPageWikiCount", wikiPageCount);
            metric.Add("ClassicPageWebPartPageCount", webPartPageCount);
            metric.Add("ClassicPageASPXCount", aspxPageCount);
            metric.Add("ClassicPagePublishingCount", publishingPageCount);
            metric.Add("ClassicPageBlogCount", blogPageCount);
            metric.Add("ClassicPageDelveBlogCount", delveBlogPageCount);

            metric.Add("ClassicPageHomePageCount", homePageCount);
            metric.Add("ClassicPageUncustomizedHomePageCount", uncustomizedHomePageCount);

            metric.Add("ClassicPagePagesWithWebPartsCount", pagesWithWebParts);
            metric.Add("ClassicPageMappableWebPartPagesCount", mappableWebPartPages);
            metric.Add("ClassicPageUnmappedWebPartPagesCount", unmappedWebPartPages);
            metric.Add(
                "ClassicPageAvgMappingPercentage",
                pagesWithWebParts > 0 ? mappingPercentageSum / pagesWithWebParts : 0);

            metric.Add("ClassicPageWebPartCount", webPartCount);
            metric.Add("ClassicPageUniqueWebPartTypeCount", uniqueWebPartTypeCount);
            metric.Add("ClassicPageMappableWebPartTypeCount", mappableWebPartTypeCount);
            metric.Add("ClassicPageUnmappedWebPartTypeCount", unmappedWebPartTypeCount);
        }

        /// <summary>
        /// Names the page type the report gives a stored page row of an assessment with a native analysis, or null
        /// for a row the report leaves out. A file page takes the type of its selected file; a row without a file is
        /// a post and is always reported as a blog page.
        /// </summary>
        internal static string ReportedPageType(
            ClassicPage page,
            Dictionary<(Guid SiteCollectionId, Guid FileUniqueId), string> reportedFiles)
        {
            if (page.FileUniqueId is not Guid file)
            {
                return ClassicPageRules.BlogPage;
            }

            return page.SiteCollectionId is Guid site && reportedFiles.TryGetValue((site, file), out string type)
                ? type
                : null;
        }

        /// <summary>Populates the existing Add-ins and ACS telemetry counts from stored assessment facts.</summary>
        private async Task PopulateAddInsACSMetricsAsync(Guid scanId, Dictionary<string, double> metric)
        {
            using (ScanContext dbContext = await StorageManager.GetScanContextForDataExportAsync(scanId))
            {
                int addInCount = 0;
                int sharePointHostedAddins = 0;
                int providerHostedAddins = 0;

                int sourceCorporateCatalog = 0;
                int sourceMarketplace = 0;
                int sourceDeveloperSite = 0;
                int sourceObjectModel = 0;
                int sourceRemoteObjectModel = 0;
                int sourceSiteCollectionCorporateCatalog = 0;
                int sourceInvalidSource = 0;

                int statusInstalled = 0;
                int statusInstalling = 0;
                int statusUninstalling = 0;
                int statusUpgrading = 0;
                int statusRecycling = 0;
                int statusInvalidStatus = 0;
                int statusCanceling = 0;
                int statusInitialized = 0;
                int statusUpgradeCanceling = 0;
                int statusDisabling = 0;
                int statusDisabled = 0;
                int statusSecretRolling = 0;
                int statusRestoring = 0;
                int statusRestoreCanceling = 0;

                int expiredTrue = 0;
                int expiredFalse = 0;

                foreach (ClassicAddIn addIn in dbContext.ClassicAddIns)
                {
                    addInCount++;

                    // Add-In type
                    if (addIn.Type.Equals("SharePoint hosted", StringComparison.InvariantCultureIgnoreCase))
                    {
                        sharePointHostedAddins++;
                    }
                    else if (addIn.Type.Equals("Provider hosted", StringComparison.InvariantCultureIgnoreCase))
                    {
                        providerHostedAddins++;
                    }
                    else if (addIn.Type.Equals("Hybrid", StringComparison.InvariantCultureIgnoreCase))
                    {
                        sharePointHostedAddins++;
                        providerHostedAddins++;
                    }

                    //Add-In source
                    if (addIn.AppSource == SharePointAddInSource.CorporateCatalog.ToString())
                    {
                        sourceCorporateCatalog++;
                    }
                    else if (addIn.AppSource == SharePointAddInSource.Marketplace.ToString())
                    {
                        sourceMarketplace++;
                    }
                    else if (addIn.AppSource == SharePointAddInSource.DeveloperSite.ToString())
                    {
                        sourceDeveloperSite++;
                    }
                    else if (addIn.AppSource == SharePointAddInSource.ObjectModel.ToString())
                    {
                        sourceObjectModel++;
                    }
                    else if (addIn.AppSource == SharePointAddInSource.RemoteObjectModel.ToString())
                    {
                        sourceRemoteObjectModel++;
                    }
                    else if (addIn.AppSource == SharePointAddInSource.SiteCollectionCorporateCatalog.ToString())
                    {
                        sourceSiteCollectionCorporateCatalog++;
                    }
                    else if (addIn.AppSource == SharePointAddInSource.InvalidSource.ToString())
                    {
                        sourceInvalidSource++;
                    }

                    //Add-In status
                    if (addIn.Status == SharePointAddInStatus.Installed.ToString())
                    {
                        statusInstalled++;
                    }
                    else if (addIn.Status == SharePointAddInStatus.Installing.ToString())
                    {
                        statusInstalling++;
                    }
                    else if (addIn.Status == SharePointAddInStatus.Uninstalling.ToString())
                    {
                        statusUninstalling++;
                    }
                    else if (addIn.Status == SharePointAddInStatus.Upgrading.ToString())
                    {
                        statusUpgrading++;
                    }
                    else if (addIn.Status == SharePointAddInStatus.Recycling.ToString())
                    {
                        statusRecycling++;
                    }
                    else if (addIn.Status == SharePointAddInStatus.InvalidStatus.ToString())
                    {
                        statusInvalidStatus++;
                    }
                    else if (addIn.Status == SharePointAddInStatus.Canceling.ToString())
                    {
                        statusCanceling++;
                    }
                    else if (addIn.Status == SharePointAddInStatus.Initialized.ToString())
                    {
                        statusInitialized++;
                    }
                    else if (addIn.Status == SharePointAddInStatus.UpgradeCanceling.ToString())
                    {
                        statusUpgradeCanceling++;
                    }
                    else if (addIn.Status == SharePointAddInStatus.Disabling.ToString())
                    {
                        statusDisabling++;
                    }
                    else if (addIn.Status == SharePointAddInStatus.Disabled.ToString())
                    {
                        statusDisabled++;
                    }
                    else if (addIn.Status == SharePointAddInStatus.SecretRolling.ToString())
                    {
                        statusSecretRolling++;
                    }
                    else if (addIn.Status == SharePointAddInStatus.Restoring.ToString())
                    {
                        statusRestoring++;
                    }
                    else if (addIn.Status == SharePointAddInStatus.RestoreCanceling.ToString())
                    {
                        statusRestoreCanceling++;
                    }

                    if (addIn.HasExpired)
                    {
                        expiredTrue++;
                    }
                    else
                    {
                        expiredFalse++;
                    }
                }

                metric.Add("AddInACSAddInCount", addInCount);
                metric.Add("AddInACSSharePointHostedAddInsCount", sharePointHostedAddins);
                metric.Add("AddInACSProviderHostedAddInsCount", providerHostedAddins);

                metric.Add("AddInACSSourceCorporateCatalogCount", sourceCorporateCatalog);
                metric.Add("AddInACSSourceMarketplaceCount", sourceMarketplace);
                metric.Add("AddInACSSourceDeveloperSiteCount", sourceDeveloperSite);
                metric.Add("AddInACSSourceObjectModelCount", sourceObjectModel);
                metric.Add("AddInACSSourceRemoteObjectModelCount", sourceRemoteObjectModel);
                metric.Add("AddInACSSourceSiteCollectionCorporateCatalogCount", sourceSiteCollectionCorporateCatalog);
                metric.Add("AddInACSSourceInvalidSourceCount", sourceInvalidSource);

                metric.Add("AddInACSStatusInstalledCount", statusInstalled);
                metric.Add("AddInACSStatusInstallingCount", statusInstalling);
                metric.Add("AddInACSStatusUninstallingCount", statusUninstalling);
                metric.Add("AddInACSStatusUpgradingCount", statusUpgrading);
                metric.Add("AddInACSStatusRecyclingCount", statusRecycling);
                metric.Add("AddInACSStatusInvalidStatusCount", statusInvalidStatus);
                metric.Add("AddInACSStatusCancelingCount", statusCanceling);
                metric.Add("AddInACSStatusInitializedCount", statusInitialized);
                metric.Add("AddInACSStatusUpgradeCancelingCount", statusUpgradeCanceling);
                metric.Add("AddInACSStatusDisablingCount", statusDisabling);
                metric.Add("AddInACSStatusDisabledCount", statusDisabled);
                metric.Add("AddInACSStatusSecretRollingCount", statusSecretRolling);
                metric.Add("AddInACSStatusRestoringCount", statusRestoring);
                metric.Add("AddInACSStatusRestoreCancelingCount", statusRestoreCanceling);

                metric.Add("AddInACSAddInExpiredTrueCount", expiredTrue);
                metric.Add("AddInACSAddInExpiredFalseCount", expiredFalse);


                int principalCount = 0;
                int canUseAppOnly = 0;
                int hasExpired = 0;
                int hasTenantPermissions = 0;
                int hasSitePermissions = 0;
                Dictionary<string, int> permissionScopeCounts = new();

                foreach (ClassicACSPrincipal acsPrincipal in dbContext.ClassicACSPrincipals)
                {
                    principalCount++;

                    if (acsPrincipal.AllowAppOnly)
                    {
                        canUseAppOnly++;
                    }

                    if (acsPrincipal.HasExpired)
                    {
                        hasExpired++;
                    }

                    if (acsPrincipal.HasTenantScopedPermissions)
                    {
                        hasTenantPermissions++;
                    }

                    if (acsPrincipal.HasSiteCollectionScopedPermissions)
                    {
                        hasSitePermissions++;
                    }

                    foreach (ClassicACSPrincipalSiteScopedPermissions acsPrincipalPermission in dbContext
                                 .ClassicACSPrincipalSiteScopedPermissions.Where(p =>
                                     p.ScanId == acsPrincipal.ScanId && p.AppIdentifier == acsPrincipal.AppIdentifier))
                    {
                        string permissionScopeString = "";

                        if (acsPrincipalPermission.ListId != Guid.Empty)
                        {
                            permissionScopeString = $"content/list{acsPrincipalPermission.Right}";
                        }
                        else if (acsPrincipalPermission.WebId != Guid.Empty)
                        {
                            permissionScopeString = $"content/web{acsPrincipalPermission.Right}";
                        }
                        else
                        {
                            permissionScopeString = $"content/site{acsPrincipalPermission.Right}";
                        }

                        if (permissionScopeCounts.ContainsKey(permissionScopeString))
                        {
                            permissionScopeCounts[permissionScopeString]++;
                        }
                        else
                        {
                            permissionScopeCounts.Add(permissionScopeString, 1);
                        }
                    }

                    foreach (ClassicACSPrincipalTenantScopedPermissions acsPrincipalPermission in dbContext
                                 .ClassicACSPrincipalTenantScopedPermissions.Where(p =>
                                     p.ScanId == acsPrincipal.ScanId && p.AppIdentifier == acsPrincipal.AppIdentifier))
                    {
                        string permissionScopeString = $"{acsPrincipalPermission.Scope}{acsPrincipalPermission.Right}";

                        if (permissionScopeCounts.ContainsKey(permissionScopeString))
                        {
                            permissionScopeCounts[permissionScopeString]++;
                        }
                        else
                        {
                            permissionScopeCounts.Add(permissionScopeString, 1);
                        }
                    }
                }

                metric.Add("AddInACSPrincipalCount", principalCount);
                metric.Add("AddInACSCanUseAppOnlyCount", canUseAppOnly);
                metric.Add("AddInACSPrincipalHasExpiredCount", hasExpired);
                metric.Add("AddInACSPrincipalHasTenantPermissionsCount", hasTenantPermissions);
                metric.Add("AddInACSPrincipalHasSitePermissionsCount", hasSitePermissions);

                /* Possible permission scope values:

                AddInACSPrincipalPermissioncontentlistguest
                AddInACSPrincipalPermissioncontentlistread
                AddInACSPrincipalPermissioncontentlistwrite
                AddInACSPrincipalPermissioncontentlistmanage
                AddInACSPrincipalPermissioncontentlistfullcontrol
                AddInACSPrincipalPermissioncontentwebguest
                AddInACSPrincipalPermissioncontentwebread
                AddInACSPrincipalPermissioncontentwebwrite
                AddInACSPrincipalPermissioncontentwebmanage
                AddInACSPrincipalPermissioncontentwebfullcontrol
                AddInACSPrincipalPermissioncontentsiteguest
                AddInACSPrincipalPermissioncontentsiteread
                AddInACSPrincipalPermissioncontentsitewrite
                AddInACSPrincipalPermissioncontentsitemanage
                AddInACSPrincipalPermissioncontentsitefullcontrol
                AddInACSPrincipalPermissioncontenttenantguest
                AddInACSPrincipalPermissioncontenttenantread
                AddInACSPrincipalPermissioncontenttenantwrite
                AddInACSPrincipalPermissioncontenttenantmanage
                AddInACSPrincipalPermissioncontenttenantfullcontrol
                AddInACSPrincipalPermissionsearchqueryasuserignoreappprincipal
                AddInACSPrincipalPermissiontaxonomyread
                AddInACSPrincipalPermissiontaxonomywrite
                AddInACSPrincipalPermissionsocialtenantread
                AddInACSPrincipalPermissionsocialtenantwrite
                AddInACSPrincipalPermissionsocialtenantmanage
                AddInACSPrincipalPermissionsocialtenantfullcontrol
                AddInACSPrincipalPermissionsocialtrimmingread
                AddInACSPrincipalPermissionsocialtrimmingwrite
                AddInACSPrincipalPermissionsocialtrimmingmanage
                AddInACSPrincipalPermissionsocialtrimmingfullcontrol
                AddInACSPrincipalPermissionprojectservermanage
                AddInACSPrincipalPermissionprojectserverprojectsread
                AddInACSPrincipalPermissionprojectserverprojectswrite
                AddInACSPrincipalPermissionprojectserverprojectsprojectread
                AddInACSPrincipalPermissionprojectserverprojectsprojectwrite
                AddInACSPrincipalPermissionprojectserverenterpriseresourcesread
                AddInACSPrincipalPermissionprojectserverenterpriseresourceswrite
                AddInACSPrincipalPermissionprojectserverstatusingsubmitstatus
                AddInACSPrincipalPermissionprojectserverreportingread
                AddInACSPrincipalPermissionprojectserverworkflowelevate

                 */

                foreach (KeyValuePair<string, int> permissionScope in permissionScopeCounts)
                {
                    metric.Add(
                        $"AddInACSPrincipalPermission{permissionScope.Key.Replace("/", "").ToLowerInvariant()}",
                        permissionScope.Value);
                }
            }
        }

        /// <summary>Populates the existing Alerts telemetry counts from stored assessment facts.</summary>
        private async Task PopulateAlertsMetricsAsync(Guid scanId, Dictionary<string, double> metric)
        {
            using (var dbContext = await StorageManager.GetScanContextForDataExportAsync(scanId))
            {
                int alertCount = 0;

                // Alert frequency breakdown
                int immediateAlerts = 0;
                int dailyAlerts = 0;
                int weeklyAlerts = 0;

                // Alert type breakdown
                int listAlerts = 0;
                int listItemAlerts = 0;

                foreach (var alert in dbContext.Alerts)
                {
                    alertCount++;

                    // Categorize alerts based on their frequency
                    if (Enum.TryParse(alert.AlertFrequency, out AlertFrequency frequency))
                    {
                        switch (frequency)
                        {
                            case AlertFrequency.Immediately:
                                immediateAlerts++;
                                break;
                            case AlertFrequency.Daily:
                                dailyAlerts++;
                                break;
                            case AlertFrequency.Weekly:
                                weeklyAlerts++;
                                break;
                        }
                    }

                    if (Enum.TryParse(alert.AlertType, out AlertType type))
                    {
                        switch (type)
                        {
                            case AlertType.List:
                                listAlerts++;
                                break;
                            case AlertType.ListItem:
                                listItemAlerts++;
                                break;
                        }
                    }
                }

                // Add metrics to the dictionary
                metric.Add("AlertsCount", alertCount);

                // Add frequency breakdown to the dictionary
                metric.Add("AlertsImmediate", immediateAlerts);
                metric.Add("AlertsDaily", dailyAlerts);
                metric.Add("AlertsWeekly", weeklyAlerts);

                // Add type breakdown to the dictionary
                metric.Add("AlertsList", listAlerts);
                metric.Add("AlertsListItem", listItemAlerts);
            }
        }

        /// <summary>Populates the existing InfoPath telemetry counts from stored assessment facts.</summary>
        private async Task PopulateInfoPathMetricsAsync(Guid scanId, Dictionary<string, double> metric)
        {
            using (var dbContext = await StorageManager.GetScanContextForDataExportAsync(scanId))
            {
                int count = 0;
                int formLibraryCount = 0;
                int contentTypeCount = 0;
                int customFormCount = 0;

                foreach (var infoPath in dbContext.ClassicInfoPath)
                {
                    count++;
                    if (infoPath.InfoPathUsage.Equals("FormLibrary", StringComparison.InvariantCultureIgnoreCase))
                    {
                        formLibraryCount++;
                    }
                    else if (infoPath.InfoPathUsage.Equals("ContentType", StringComparison.InvariantCultureIgnoreCase))
                    {
                        contentTypeCount++;
                    }
                    else if (infoPath.InfoPathUsage.Equals("CustomForm", StringComparison.InvariantCultureIgnoreCase))
                    {
                        customFormCount++;
                    }
                }

                metric.Add("InfoPathCount", count);
                metric.Add("InfoPathFormLibraryCount", formLibraryCount);
                metric.Add("InfoPathContentTypeCount", contentTypeCount);
                metric.Add("InfoPathCustomFormCount", customFormCount);
            }
        }

        /// <summary>Populates the existing Workflow telemetry counts from stored assessment facts.</summary>
        private async Task PopulateWorkflowMetricsAsync(Guid scanId, Dictionary<string, double> metric)
        {
            using (ScanContext dbContext = await StorageManager.GetScanContextForDataExportAsync(scanId))
            {
                int count = 0;
                List<Guid> uniqueDefinitions = new();
                List<Guid> uniqueSubscriptions = new();
                Dictionary<string, int> actionCounts = new();
                int instanceCount = 0;
                int actionCount = 0;
                int unsupportedActionCount = 0;
                int siteScopedCount = 0;
                int listScopedCount = 0;
                int contentTypeScopedCount = 0;
                int considerUpgradingToFlowCount = 0;

                // Add a line for each possible action
                foreach (WorkflowAction defaultWorkflow in WorkflowManager.Instance.DefaultActions)
                {
                    actionCounts.Add(defaultWorkflow.ActionNameShort, 0);
                }

                foreach (Workflow workflow in dbContext.Workflows)
                {
                    count++;
                    instanceCount += workflow.TotalInstances;
                    actionCount += workflow.ActionCount;
                    unsupportedActionCount += workflow.UnsupportedActionCount;

                    if (workflow.Scope.Equals("Site", StringComparison.OrdinalIgnoreCase))
                    {
                        siteScopedCount++;
                    }
                    else if (!string.IsNullOrEmpty(workflow.ContentTypeId))
                    {
                        contentTypeScopedCount++;
                    }
                    else
                    {
                        listScopedCount++;
                    }

                    if (!uniqueDefinitions.Contains(workflow.DefinitionId))
                    {
                        uniqueDefinitions.Add(workflow.DefinitionId);
                    }

                    if (workflow.SubscriptionId != Guid.Empty && !uniqueSubscriptions.Contains(workflow.SubscriptionId))
                    {
                        uniqueSubscriptions.Add(workflow.SubscriptionId);
                    }

                    if (workflow.ConsiderUpgradingToFlow)
                    {
                        considerUpgradingToFlowCount++;
                    }

                    if (!string.IsNullOrEmpty(workflow.UsedActions))
                    {
                        string[] actionList = workflow.UsedActions.Split(
                            new char[] { ',' },
                            StringSplitOptions.RemoveEmptyEntries);
                        foreach (string action in actionList)
                        {
                            if (actionCounts.ContainsKey(action))
                            {
                                actionCounts[action]++;
                            }
                        }
                    }
                }

                metric.Add("WorkflowCount", count);
                metric.Add("WorkflowDefinitionCount", uniqueDefinitions.Count);
                metric.Add("WorkflowSubscriptionCount", uniqueSubscriptions.Count);
                metric.Add("InstancesInLast30DaysCount", instanceCount);
                metric.Add("ConsiderUpgradingToFlowCount", considerUpgradingToFlowCount);
                metric.Add(
                    "ToFlowMappingPercentage",
                    (int)((actionCount - unsupportedActionCount) / (double)actionCount * 100));
                metric.Add("SiteScopedCount", siteScopedCount);
                metric.Add("ListScopedCount", listScopedCount);
                metric.Add("ContentTypeScopedCount", contentTypeScopedCount);

                foreach (KeyValuePair<string, int> workflowAction in actionCounts)
                {
                    metric.Add($"Activity{workflowAction.Key}", workflowAction.Value);
                }
            }
        }

        private async Task PopulatePropertiesAsync(Guid scanId, Dictionary<string, string> properties)
        {
            using (var dbContext = await StorageManager.GetScanContextForDataExportAsync(scanId))
            {
                // Scan properties
                foreach (var scanProperty in dbContext.Properties)
                {
                    AddStoredSetting(properties, scanProperty.Name, scanProperty.Value);
                }
            }
        }

        /// <summary>
        /// Names the stored settings that stay on the machine: the two inventory declarations the tool writes
        /// itself, the site template patterns the operator typed and the path of the page list file.
        /// </summary>
        private static readonly HashSet<string> SettingsNotSent = new(StringComparer.OrdinalIgnoreCase)
        {
            ClassicAspxProjectionContract.PropertyName,
            ClassicAspxProjectionContract.ScopeModePropertyName,
            Constants.StartExcludeSiteTemplates,
            "ClassicMaterializedRunId",
            "ClassicMaterializedReportDigest",
            Storage.Pipeline.PipelineStore.MaterializedVersionProperty,
            Storage.Pipeline.PipelineStore.MaterializationInProgressProperty,
            Storage.Pipeline.PipelineStore.AuditDiagnosticProperty,
            StorageManager.ClassicPostScanInProgressProperty,
            PageDependencies.Collection.PageAnalysisModule.PagesFileProperty,
        };

        /// <summary>
        /// Adds one stored assessment setting to the properties of the done event, under its existing name. The
        /// settings in <see cref="SettingsNotSent"/> and internal pipeline keys are left out.
        /// </summary>
        internal static void AddStoredSetting(Dictionary<string, string> properties, string name, string value)
        {
            if (SettingsNotSent.Contains(name) ||
                name.StartsWith("PipelineCollectionOptions:", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(Storage.Pipeline.PipelineStore.PublishInProgressPropertyPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Telemetry processing picks up "syntexdeepscan", so ensure we always send this property using that name
            if (name.Equals(Constants.StartSyntexFull, StringComparison.OrdinalIgnoreCase))
            {
                properties.Add("syntexdeepscan", value);
            }
            else
            {
                properties.Add(name, value);
            }
        }

        /// <summary>Populates the existing Syntex telemetry counts from stored assessment facts.</summary>
        private async Task PopulateSyntexMetricsAsync(Guid scanId, Dictionary<string, double> metric)
        {
            using (ScanContext dbContext = await StorageManager.GetScanContextForDataExportAsync(scanId))
            {
                int listCount = 0;
                int listsWithContentTypeCount = 0;
                long listFileCount = 0;
                int listsWithWorkflowCount = 0;
                int listsWithRetentionLabelCount = 0;
                int listsWithFlowCount = 0;
                int listsWithLessThen100Files = 0;
                int listsWith100To499Files = 0;
                int listsWith500to4999Files = 0;
                int listsWith5000to49999Files = 0;
                int listsWith50000PlusFiles = 0;
                int listsWithLessThen50Folders = 0;
                int listsWith50To259Folders = 0;
                int listsWith250to2499Folders = 0;
                int listsWith2500to24999Folders = 0;
                int listsWith25000PlusFolders = 0;
                int listsWithLessThen5Fields = 0;
                int listssWith5To9Fields = 0;
                int listsWith10to14Fields = 0;
                int listsWith15PlusFields = 0;
                int smallLibraryCount = 0;
                int mediumLibraryCount = 0;
                int largeLibraryCount = 0;

                // Was deep scan used?
                bool deepScanUsed = false;
                Property deepScanProperty =
                    await dbContext.Properties.FirstOrDefaultAsync(p => p.Name == Constants.StartSyntexFull);
                if (deepScanProperty != null)
                {
                    if (deepScanProperty.Value.Equals("True", StringComparison.InvariantCultureIgnoreCase))
                    {
                        deepScanUsed = true;
                    }
                    else
                    {
                        deepScanUsed = false;
                    }
                }

                // Syntex lists metrics
                foreach (SyntexList syntexList in dbContext.SyntexLists)
                {
                    int valueToUse = syntexList.DocumentCount;

                    if (!deepScanUsed)
                    {
                        valueToUse = syntexList.ItemCount;
                    }

                    listCount++;
                    listFileCount += valueToUse;

                    if (valueToUse < 100)
                    {
                        listsWithLessThen100Files++;
                    }
                    else if (valueToUse < 500)
                    {
                        listsWith100To499Files++;
                    }
                    else if (valueToUse < 5000)
                    {
                        listsWith500to4999Files++;
                    }
                    else if (valueToUse < 50000)
                    {
                        listsWith5000to49999Files++;
                    }
                    else
                    {
                        listsWith50000PlusFiles++;
                    }

                    if (syntexList.FolderCount < 50)
                    {
                        listsWithLessThen50Folders++;
                    }
                    else if (syntexList.FolderCount < 250)
                    {
                        listsWith50To259Folders++;
                    }
                    else if (syntexList.FolderCount < 2500)
                    {
                        listsWith250to2499Folders++;
                    }
                    else if (syntexList.FolderCount < 25000)
                    {
                        listsWith2500to24999Folders++;
                    }
                    else
                    {
                        listsWith25000PlusFolders++;
                    }

                    if (syntexList.FieldCount < 5)
                    {
                        listsWithLessThen5Fields++;
                    }
                    else if (syntexList.FieldCount < 10)
                    {
                        listssWith5To9Fields++;
                    }
                    else if (syntexList.FieldCount < 15)
                    {
                        listsWith10to14Fields++;
                    }
                    else
                    {
                        listsWith15PlusFields++;
                    }

                    if (syntexList.AllowContentTypes)
                    {
                        listsWithContentTypeCount++;
                    }

                    if (syntexList.WorkflowInstanceCount > 0)
                    {
                        listsWithWorkflowCount++;
                    }

                    if (syntexList.RetentionLabelCount > 0)
                    {
                        listsWithRetentionLabelCount++;
                    }

                    if (syntexList.FlowInstanceCount > 0)
                    {
                        listsWithFlowCount++;
                    }

                    if (syntexList.LibrarySize == "Small")
                    {
                        smallLibraryCount++;
                    }
                    else if (syntexList.LibrarySize == "Medium")
                    {
                        mediumLibraryCount++;
                    }
                    else if (syntexList.LibrarySize == "Large")
                    {
                        largeLibraryCount++;
                    }
                }

                metric.Add("ListCount", listCount);
                metric.Add("ListFileCount", listFileCount);
                metric.Add("listsWithLessThan100Files", listsWithLessThen100Files);
                metric.Add("ListsWith100To499Files", listsWith100To499Files);
                metric.Add("ListsWith500to4999Files", listsWith500to4999Files);
                metric.Add("ListsWith5000to49999Files", listsWith5000to49999Files);
                metric.Add("ListsWith50000PlusFiles", listsWith50000PlusFiles);
                metric.Add("ListsWithLessThen50Folders", listsWithLessThen50Folders);
                metric.Add("ListsWith50To259Folders", listsWith50To259Folders);
                metric.Add("ListsWith250to2499Folders", listsWith250to2499Folders);
                metric.Add("ListsWith2500to24999Folders", listsWith2500to24999Folders);
                metric.Add("ListsWith25000PlusFolders", listsWith25000PlusFolders);
                metric.Add("ListsWithLessThen5Fields", listsWithLessThen5Fields);
                metric.Add("ListssWith5To9Fields", listssWith5To9Fields);
                metric.Add("ListsWith10to14Fields", listsWith10to14Fields);
                metric.Add("ListsWith15PlusFields", listsWith15PlusFields);
                metric.Add("ListsWithContentTypeCount", listsWithContentTypeCount);
                metric.Add("ListsWithWorkflowCount", listsWithWorkflowCount);
                metric.Add("ListsWithRetentionLabelCount", listsWithRetentionLabelCount);
                metric.Add("ListsWithFlowCount", listsWithFlowCount);
                metric.Add("ListsLargeCount", largeLibraryCount);
                metric.Add("ListsMediumCount", mediumLibraryCount);
                metric.Add("ListsSmallCount", smallLibraryCount);

                // Syntex content type metrics
                int contentTypeCount = 0;
                int contentTypesWithLessThen5Fields = 0;
                int contentTypesWith5To9Fields = 0;
                int contentTypesWith10to14Fields = 0;
                int contentTypesWith15PlusFields = 0;
                int contentTypesWithLessThan100Items = 0;
                int contentTypesWith100To499Items = 0;
                int contentTypesWith500to4999Items = 0;
                int contentTypesWith5000to49999Items = 0;
                int contentTypesWith50000PlusItems = 0;

                foreach (SyntexContentType syntexContentType in dbContext.SyntexContentTypes)
                {
                    contentTypeCount++;

                    if (syntexContentType.FieldCount < 5)
                    {
                        contentTypesWithLessThen5Fields++;
                    }
                    else if (syntexContentType.FieldCount < 10)
                    {
                        contentTypesWith5To9Fields++;
                    }
                    else if (syntexContentType.FieldCount < 15)
                    {
                        contentTypesWith10to14Fields++;
                    }
                    else
                    {
                        contentTypesWith15PlusFields++;
                    }

                    if (syntexContentType.ItemCount < 100)
                    {
                        contentTypesWithLessThan100Items++;
                    }
                    else if (syntexContentType.ItemCount < 500)
                    {
                        contentTypesWith100To499Items++;
                    }
                    else if (syntexContentType.ItemCount < 5000)
                    {
                        contentTypesWith500to4999Items++;
                    }
                    else if (syntexContentType.ItemCount < 5000)
                    {
                        contentTypesWith5000to49999Items++;
                    }
                    else
                    {
                        contentTypesWith50000PlusItems++;
                    }
                }

                metric.Add("ContentTypeCount", contentTypeCount);
                metric.Add("ContentTypesWithLessThen5Fields", contentTypesWithLessThen5Fields);
                metric.Add("ContentTypesWith5To9Fields", contentTypesWith5To9Fields);
                metric.Add("ContentTypesWith10to14Fields", contentTypesWith10to14Fields);
                metric.Add("ContentTypesWith15PlusFields", contentTypesWith15PlusFields);
                metric.Add("ContentTypesWithLessThan100Items", contentTypesWithLessThan100Items);
                metric.Add("ContentTypesWith100To499Items", contentTypesWith100To499Items);
                metric.Add("ContentTypesWith500to4999Items", contentTypesWith500to4999Items);
                metric.Add("ContentTypesWith5000to49999Items", contentTypesWith5000to49999Items);
                metric.Add("ContentTypesWith50000PlusItems", contentTypesWith50000PlusItems);

                // Syntex usage metrics
                List<string> uniqueContentCenters = new();
                List<string> uniqueClassifiers = new();
                List<Guid> uniqueTargetLists = new();
                long classifiedFileCount = 0;

                foreach (SyntexModelUsage syntexModelUsage in dbContext.SyntexModelUsage)
                {
                    if (!uniqueContentCenters.Contains($"{syntexModelUsage.SiteUrl}{syntexModelUsage.WebUrl}"))
                    {
                        uniqueContentCenters.Add($"{syntexModelUsage.SiteUrl}{syntexModelUsage.WebUrl}");
                    }

                    if (!uniqueTargetLists.Contains(syntexModelUsage.TargetListId))
                    {
                        uniqueTargetLists.Add(syntexModelUsage.TargetListId);
                    }

                    if (!uniqueClassifiers.Contains(
                            $"{syntexModelUsage.SiteUrl}{syntexModelUsage.WebUrl}{syntexModelUsage.Classifier}"))
                    {
                        uniqueClassifiers.Add(
                            $"{syntexModelUsage.SiteUrl}{syntexModelUsage.WebUrl}{syntexModelUsage.Classifier}");
                    }

                    classifiedFileCount += syntexModelUsage.ClassifiedItemCount;
                }

                metric.Add("ModelUsageContentCenterCount", uniqueContentCenters.Count);
                metric.Add("ModelUsageTargetedListsCount", uniqueTargetLists.Count);
                metric.Add("ModelUsageClassifierCount", uniqueClassifiers.Count);
                metric.Add("ModelUsageClassifiedFileCount", classifiedFileCount);
            }
        }

        /// <summary>
        /// Adds the existing per-assessment event properties for <paramref name="scan"/>. The tenant name, the site
        /// list, the site file and the certificate location are sent as whether they were used, never as their value.
        /// </summary>
        internal static void PopulateScanProperties(
            Dictionary<string, string> properties,
            Guid scanId,
            Storage.Scan scan)
        {
            properties.Add("ScanId", scanId.ToString());
            properties.Add(UsesTenant, (!string.IsNullOrEmpty(scan.CLITenant)).ToString());
            properties.Add(TenantEnvironment, scan.CLIEnvironment);
            properties.Add(AuthMode, scan.CLIAuthMode);
            properties.Add(UsesSitesList, (!string.IsNullOrEmpty(scan.CLISiteList)).ToString());
            properties.Add(UsesSitesFile, (!string.IsNullOrEmpty(scan.CLISiteFile)).ToString());
            properties.Add(Threads, scan.CLIThreads.ToString());
            properties.Add(UsesCertPath, (!string.IsNullOrEmpty(scan.CLICertPath)).ToString());
            properties.Add(UsesCertFile, (!string.IsNullOrEmpty(scan.CLICertFile)).ToString());
        }

        /// <summary>
        /// Adds the existing properties every assessment event carries: tool version, tenant id and assessment mode
        /// of <paramref name="scan"/>.
        /// </summary>
        internal static void PopulateDefaultProperties(
            Dictionary<string, string> properties,
            Storage.Scan scan,
            string version)
        {
            properties.Add(EngineVersion, version);
            properties.Add(AADTenantId, Guid.Parse(scan.CLITenantId).ToString());
            properties.Add(ScanMode, scan.CLIMode);
        }

        /// <summary>
        /// Initializes scan-scoped telemetry dimensions from persisted assessment metadata and returns the assessment
        /// an event describes. An assessment without a tenant id returns null and sends no event.
        /// </summary>
        private async Task<Storage.Scan> InitializeTelemetryDataAsync(Guid scanId)
        {
            if (string.IsNullOrEmpty(Version))
            {
                Version = VersionManager.GetCurrentVersion();
            }

            var scan = await StorageManager.GetTelemetryScanInformationAsync(scanId);
            if (!string.IsNullOrEmpty(scan.CLITenantId) && Guid.TryParse(scan.CLITenantId, out Guid tenantId))
            {
                Scan = scan;
                TenantId = tenantId;
                Log.Information(
                    "Tenant id for this assessment session {ScanId} is {TenantId}. Assessment mode = {Mode}",
                    scanId,
                    tenantId,
                    scan.CLIMode);
                return scan;
            }

            Log.Warning("Tenant id was not retrieved for this assessment session");
            return null;
        }
    }
}