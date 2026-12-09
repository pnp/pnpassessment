using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Storage;
using Serilog;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace PnP.Scanning.Core.Services
{
    /// <summary>Exports assessment data and prepares the embedded report template without acquiring additional tenant evidence.</summary>
    internal sealed class ReportManager
    {
        private const string ReportFolder = "report";
        private const string ScansCsv = "scans.csv";
        private const string PropertiesCsv = "properties.csv";
        private const string HistoryCsv = "history.csv";
        private const string SitecollectionsCsv = "sitecollections.csv";
        private const string WebsCsv = "webs.csv";

        //PER SCAN COMPONENT: define tables to export to csv
        private const string SyntexListsCsv = "syntexlists.csv";
        private const string SyntexContentTypesCsv = "syntexcontenttypes.csv";
        private const string SyntexContentTypeFieldsCsv = "syntexcontentfields.csv";
        private const string SyntexContentTypeOverviewCsv = "syntexcontenttypeoverview.csv";
        private const string SyntexFieldsCsv = "syntexfields.csv";
        private const string SyntexModelUsageCsv = "syntexmodelusage.csv";
        private const string SyntexFileTypesCsv = "syntexfiletypes.csv";
        private const string SyntexTermSetsCsv = "syntextermsets.csv";

        private const string WorkflowsCsv = "workflows.csv";

        private const string ClassicInfoPathCsv = "classicinfopath.csv";
        private const string ClassicPageWebPartsCsv = "classicpagewebparts.csv";
        private const string ClassicWebPartUniqueCsv = "classicwebpartunique.csv";
        private const string ClassicListsCsv = "classiclists.csv";
        private const string ClassicUserCustomActionsCsv = "classicusercustomactions.csv";
        private const string ClassicExtensibilitiesCsv = "classicextensibilities.csv";
        private const string ClassicWebSummariesCsv = "classicwebsummaries.csv";
        private const string ClassicSiteSummariesCsv = "classicsitesummaries.csv";
        private const string ClassicPublishingSiteSummariesCsv = "classicpublishingsitesummaries.csv";
        private const string ClassicPageAuditUsageCsv = "classicpageauditusage.csv";

        private const string ClassicAddInsCsv = "classicaddins.csv";
        private const string ClassicACSPrincipalsCsv = "classicacsprincipals.csv";
        private const string ClassicACSPrincipalSitesCsv = "classicacsprincipalsites.csv";

        private const string ClassicACSPrincipalSiteScopedPermissionsCsv =
            "classicacsprincipalsitescopedpermissions.csv";

        private const string ClassicACSPrincipalTenantScopedPermissionsCsv =
            "classicacsprincipaltenantcopedpermissions.csv";

        private const string AlertsCsv = "alerts.csv";

#if DEBUG
        private const string TestDelaysCsv = "testdelays.csv";
#endif

        public ReportManager()
        {
        }

        internal async Task<string> CreatePowerBiReportAsync(
            Guid scanId,
            string exportPath = null,
            string delimiter = null)
        {
            string reportFile = "";
            exportPath = EnsureReportPath(scanId, exportPath);

            using (var dbContext = await StorageManager.GetScanContextForDataExportAsync(scanId))
            {
                var scan = await dbContext.Scans.Where(p => p.ScanId == scanId).FirstOrDefaultAsync();

                // PER SCAN COMPONENT: Update report data per scan component
                //if (scan.CLIMode == Mode.Syntex.ToString())
                //{
                //    reportFile = "SyntexAssessmentReport.pbit";
                //    // Put the report file in the report folder
                //    string pbitFile = Path.Combine(exportPath, reportFile);
                //    PersistPBitFromResource("PnP.Scanning.Core.Scanners.Syntex.SyntexAssessmentReport.pbit", pbitFile);

                //    // Update the report file to pick up the exported CSV files in the report folder
                //    // Below are the hardcoded values used for path and delimiter when the template PowerBi was created
                //    RewriteDataLocationsInPbit(pbitFile, delimiter, "q:\\\\github\\\\pnpassessment\\\\src\\\\PnP.Scanning\\\\Reports\\\\Syntex\\\\", ",");
                //}
                //else 
                if (scan.CLIMode == Mode.Workflow.ToString())
                {
                    reportFile = "WorkflowReport.pbit";
                    // Put the report file in the report folder
                    string pbitFile = Path.Combine(exportPath, reportFile);
                    PersistPBitFromResource("PnP.Scanning.Core.Scanners.Workflow.WorkflowReport.pbit", pbitFile);

                    // Update the report file to pick up the exported CSV files in the report folder
                    // Below are the hardcoded values used for path and delimiter when the template PowerBi was created
                    RewriteDataLocationsInPbit(
                        pbitFile,
                        delimiter,
                        "q:\\\\github\\\\pnpassessment\\\\src\\\\PnP.Scanning\\\\Reports\\\\Workflow\\\\",
                        ",");
                }
                else if (scan.CLIMode == Mode.Classic.ToString())
                {
                    reportFile = "ClassicAssessmentReport.pbit";
                    // Put the report file in the report folder
                    string pbitFile = Path.Combine(exportPath, reportFile);
                    PersistPBitFromResource(
                        "PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit",
                        pbitFile);

                    // Update the report file to pick up the exported CSV files in the report folder
                    // Below are the hardcoded values used for path and delimiter when the template PowerBi was created
                    RewriteDataLocationsInPbit(
                        pbitFile,
                        delimiter,
                        "q:\\\\github\\\\pnpassessment\\\\src\\\\PnP.Scanning\\\\Reports\\\\Classic\\\\",
                        ",");
                }
                else if (scan.CLIMode == Mode.InfoPath.ToString())
                {
                    reportFile = "InfoPathAssessmentReport.pbit";
                    // Put the report file in the report folder
                    string pbitFile = Path.Combine(exportPath, reportFile);
                    PersistPBitFromResource(
                        "PnP.Scanning.Core.Scanners.InfoPath.InfoPathAssessmentReport.pbit",
                        pbitFile);

                    // Update the report file to pick up the exported CSV files in the report folder
                    // Below are the hardcoded values used for path and delimiter when the template PowerBi was created
                    RewriteDataLocationsInPbit(
                        pbitFile,
                        delimiter,
                        "q:\\\\github\\\\pnpassessment\\\\src\\\\PnP.Scanning\\\\Reports\\\\InfoPath\\\\",
                        ",");
                }
                else if (scan.CLIMode == Mode.AddInsACS.ToString())
                {
                    reportFile = "AddInsACSAssessmentReport.pbit";
                    // Put the report file in the report folder
                    string pbitFile = Path.Combine(exportPath, reportFile);
                    PersistPBitFromResource(
                        "PnP.Scanning.Core.Scanners.AddInsACS.AddInsACSAssessmentReport.pbit",
                        pbitFile);

                    // Update the report file to pick up the exported CSV files in the report folder
                    // Below are the hardcoded values used for path and delimiter when the template PowerBi was created
                    RewriteDataLocationsInPbit(
                        pbitFile,
                        delimiter,
                        "q:\\\\github\\\\pnpassessment\\\\src\\\\PnP.Scanning\\\\Reports\\\\AddInsACS\\\\",
                        ",");
                }
                else if (scan.CLIMode == Mode.Alerts.ToString())
                {
                    reportFile = "AlertsAssessmentReport.pbit";
                    // Put the report file in the report folder
                    string pbitFile = Path.Combine(exportPath, reportFile);
                    PersistPBitFromResource("PnP.Scanning.Core.Scanners.Alerts.AlertsAssessmentReport.pbit", pbitFile);

                    // Update the report file to pick up the exported CSV files in the report folder
                    // Below are the hardcoded values used for path and delimiter when the template PowerBi was created
                    RewriteDataLocationsInPbit(
                        pbitFile,
                        delimiter,
                        "q:\\\\github\\\\pnpassessment\\\\src\\\\PnP.Scanning\\\\Reports\\\\Alerts\\\\",
                        ",");
                }
#if DEBUG
                else if (scan.CLIMode == Mode.Test.ToString())
                {
                    reportFile = "TestReport.pbit";
                    // Put the report file in the report folder
                    string pbitFile = Path.Combine(exportPath, reportFile);
                    PersistPBitFromResource("PnP.Scanning.Core.Scanners.Test.TestReport.pbit", pbitFile);

                    // Update the report file to pick up the exported CSV files in the report folder
                    // Below are the hardcoded values used for path and delimiter when the template PowerBi was created
                    RewriteDataLocationsInPbit(pbitFile, delimiter, "q:\\\\github\\\\pnpassessment\\\\src\\\\PnP.Scanning\\\\Reports\\\\Test\\\\", ";");
                }
#endif

                return Path.Combine(exportPath, reportFile);
            }
        }

        internal async Task<string> ExportReportDataAsync(
            Guid scanId,
            string exportPath = null,
            string delimiter = null)
        {
            exportPath = EnsureReportPath(scanId, exportPath);

            using (var dbContext = await StorageManager.GetScanContextForDataExportAsync(scanId))
            {
                var config = new CsvConfiguration(CultureInfo.InvariantCulture) { Delimiter = delimiter, };

                var scan = await dbContext.Scans.Where(p => p.ScanId == scanId).FirstOrDefaultAsync();
                if (scan == null)
                {
                    Log.Error("There was no assessment result found for assessment {ScanId}", scanId);
                    throw new Exception($"There was no assessment result found for assessment {scanId}");
                }

                if (scan.Status != ScanStatus.Finished && scan.Status != ScanStatus.Paused)
                {
                    Log.Error("Assessment {ScanId} was not Finished or Paused, can't export the data", scanId);
                    throw new Exception($"Assessment {scanId} was not Finished or Paused, can't export the data");
                }

                // Write the entire export set to a staging directory and publish only after all files succeed,
                // preventing half-overwritten destination folders or stale optional CSVs (e.g. classicpageauditusage.csv).
                string stagingPath = Path.Combine(exportPath, ".staging-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stagingPath);
                try
                {
                    using (var writer = new StreamWriter(Path.Join(stagingPath, ScansCsv)))
                    {
                        using (var csv = new CsvWriter(writer, config))
                        {
                            await csv.WriteRecordsAsync(dbContext.Scans.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                        }
                    }

                    using (var writer = new StreamWriter(Path.Join(stagingPath, PropertiesCsv)))
                    {
                        using (var csv = new CsvWriter(writer, config))
                        {
                            await csv.WriteRecordsAsync(
                                dbContext.Properties.AsNoTracking()
                                    .Where(p => p.ScanId == scanId &&
                                                p.Name != "ClassicMaterializedRunId" &&
                                                p.Name != "ClassicMaterializedReportDigest" &&
                                                !p.Name.StartsWith("PipelineCollectionOptions:"))
                                    .AsAsyncEnumerable());
                        }
                    }

                    using (var writer = new StreamWriter(Path.Join(stagingPath, HistoryCsv)))
                    {
                        using (var csv = new CsvWriter(writer, config))
                        {
                            await csv.WriteRecordsAsync(
                                dbContext.History.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                        }
                    }

                    using (var writer = new StreamWriter(Path.Join(stagingPath, SitecollectionsCsv)))
                    {
                        using (var csv = new CsvWriter(writer, config))
                        {
                            await csv.WriteRecordsAsync(
                                dbContext.SiteCollections.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                        }
                    }

                    using (var writer = new StreamWriter(Path.Join(stagingPath, WebsCsv)))
                    {
                        using (var csv = new CsvWriter(writer, config))
                        {
                            await csv.WriteRecordsAsync(dbContext.Webs.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                        }
                    }

                    #region Scanner specific export

                    if (scan.CLIMode == Mode.Workflow.ToString())
                    {
                        using (var writer = new StreamWriter(Path.Join(stagingPath, WorkflowsCsv)))
                        {
                            using (var csv = new CsvWriter(writer, config))
                            {
                                await csv.WriteRecordsAsync(
                                    dbContext.Workflows.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                            }
                        }
                    }

                    if (scan.CLIMode == Mode.Classic.ToString())
                    {
                        await ExportClassicReportDataAsync(dbContext, scanId, stagingPath, config);
                    }

                    if (scan.CLIMode == Mode.InfoPath.ToString())
                    {
                        using (var writer = new StreamWriter(Path.Join(stagingPath, ClassicInfoPathCsv)))
                        {
                            using (var csv = new CsvWriter(writer, config))
                            {
                                await csv.WriteRecordsAsync(
                                    dbContext.ClassicInfoPath.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                            }
                        }
                    }

                    if (scan.CLIMode == Mode.AddInsACS.ToString())
                    {
                        using (var writer = new StreamWriter(Path.Join(stagingPath, ClassicAddInsCsv)))
                        {
                            using (var csv = new CsvWriter(writer, config))
                            {
                                await csv.WriteRecordsAsync(
                                    dbContext.ClassicAddIns.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                            }
                        }

                        using (var writer = new StreamWriter(Path.Join(stagingPath, ClassicACSPrincipalsCsv)))
                        {
                            using (var csv = new CsvWriter(writer, config))
                            {
                                await csv.WriteRecordsAsync(
                                    dbContext.ClassicACSPrincipals.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                            }
                        }

                        using (var writer = new StreamWriter(Path.Join(stagingPath, ClassicACSPrincipalSitesCsv)))
                        {
                            using (var csv = new CsvWriter(writer, config))
                            {
                                await csv.WriteRecordsAsync(
                                    dbContext.ClassicACSPrincipalSites.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                            }
                        }

                        using (var writer = new StreamWriter(
                                   Path.Join(stagingPath, ClassicACSPrincipalSiteScopedPermissionsCsv)))
                        {
                            using (var csv = new CsvWriter(writer, config))
                            {
                                await csv.WriteRecordsAsync(
                                    dbContext.ClassicACSPrincipalSiteScopedPermissions.AsNoTracking()
                                        .Where(p => p.ScanId == scanId)
                                        .AsAsyncEnumerable());
                            }
                        }

                        using (var writer = new StreamWriter(
                                   Path.Join(stagingPath, ClassicACSPrincipalTenantScopedPermissionsCsv)))
                        {
                            using (var csv = new CsvWriter(writer, config))
                            {
                                await csv.WriteRecordsAsync(
                                    dbContext.ClassicACSPrincipalTenantScopedPermissions.AsNoTracking()
                                        .Where(p => p.ScanId == scanId)
                                        .AsAsyncEnumerable());
                            }
                        }
                    }

                    if (scan.CLIMode == Mode.Alerts.ToString())
                    {
                        using (var writer = new StreamWriter(Path.Join(stagingPath, AlertsCsv)))
                        {
                            using (var csv = new CsvWriter(writer, config))
                            {
                                await csv.WriteRecordsAsync(
                                    dbContext.Alerts.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                            }
                        }
                    }

#if DEBUG
                    if (scan.CLIMode == Mode.Test.ToString())
                    {
                        using (var writer = new StreamWriter(Path.Join(stagingPath, TestDelaysCsv)))
                        {
                            using (var csv = new CsvWriter(writer, config))
                            {
                                await csv.WriteRecordsAsync(dbContext.TestDelays.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                            }
                        }
                    }
#endif

                    #endregion

                    // Failure-safe staging before publication: serialize per destination directory, back up overwritten
                    // files before replacement, and preserve backups if rollback cannot restore every file.
                    PublishStagedDirectory(
                        stagingPath,
                        exportPath,
                        removeStaleUsageCsv: scan.CLIMode == Mode.Classic.ToString());
                }
                finally
                {
                    try
                    {
                        if (Directory.Exists(stagingPath))
                            Directory.Delete(stagingPath, recursive: true);
                    }
                    catch
                    {
                        // Best-effort cleanup of staging directory.
                    }
                }
            }

            return exportPath;
        }

        private static FileStream AcquireDirectoryPublishLock(string exportPath)
        {
            // Exclusive O_CREAT|O_EXCL file creation held open with DeleteOnClose works across Windows, Linux, NFS,
            // junctions, and processes; records owner PID + start ticks + machine name so stale locks left by
            // hard crashes (e.g. SIGKILL on Unix) are safely recovered only after verifying the owner process exited.
            string lockFile = Path.Combine(exportPath, ".pnp-assessment-publish.lock");
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (true)
            {
                try
                {
                    FileStream stream = new(
                        lockFile,
                        FileMode.CreateNew,
                        FileAccess.ReadWrite,
                        FileShare.Read,
                        bufferSize: 256,
                        FileOptions.DeleteOnClose);
                    try
                    {
                        using System.Diagnostics.Process current = System.Diagnostics.Process.GetCurrentProcess();
                        byte[] stamp = Encoding.UTF8.GetBytes(
                            $"{current.Id}|{current.StartTime.ToUniversalTime().Ticks}|{Environment.MachineName}");
                        stream.Write(stamp, 0, stamp.Length);
                        stream.Flush(flushToDisk: false);
                        return stream;
                    }
                    catch
                    {
                        stream.Dispose();
                        throw;
                    }
                }
                catch (IOException) when (DateTime.UtcNow < deadline)
                {
                    if (TryRecoverStalePublishLock(lockFile))
                        continue;
                    Thread.Sleep(25);
                }
            }
        }

        private static bool TryRecoverStalePublishLock(string lockFile)
        {
            try
            {
                string stamp;
                using (FileStream probe = new(lockFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new(probe, Encoding.UTF8))
                    stamp = reader.ReadToEnd();
                if (string.IsNullOrWhiteSpace(stamp))
                    return false;
                string[] parts = stamp.Split('|');
                if (parts.Length != 3 ||
                    !int.TryParse(parts[0], CultureInfo.InvariantCulture, out int pid) ||
                    !long.TryParse(parts[1], CultureInfo.InvariantCulture, out long startTicks) ||
                    !string.Equals(parts[2], Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                    return false;

                bool ownerAlive;
                try
                {
                    using System.Diagnostics.Process owner = System.Diagnostics.Process.GetProcessById(pid);
                    ownerAlive = !owner.HasExited &&
                                 Math.Abs(owner.StartTime.ToUniversalTime().Ticks - startTicks) <= TimeSpan.TicksPerSecond;
                }
                catch (ArgumentException)
                {
                    ownerAlive = false;
                }
                catch (InvalidOperationException)
                {
                    ownerAlive = false;
                }

                if (ownerAlive)
                    return false;

                // Atomically rename the confirmed stale lock before deleting so two recoverers cannot delete a new owner's lock.
                string staleTarget = lockFile + ".stale-" + Guid.NewGuid().ToString("N");
                File.Move(lockFile, staleTarget, overwrite: false);
                try { File.Delete(staleTarget); } catch { }
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static void PublishStagedDirectory(
            string stagingPath,
            string exportPath,
            bool removeStaleUsageCsv,
            Action<string, string> moveFile = null,
            Action<string> deleteFile = null)
        {
            Action<string, string> move = moveFile ?? ((src, dst) => File.Move(src, dst, overwrite: true));
            Action<string> remove = deleteFile ?? File.Delete;
            using FileStream publishLock = AcquireDirectoryPublishLock(exportPath);
            bool wroteUsageCsv = File.Exists(Path.Join(stagingPath, ClassicPageAuditUsageCsv));
            string backupPath = Path.Combine(exportPath, ".backup-" + Guid.NewGuid().ToString("N"));
            List<(string DestFile, string BackupFile)> replacedFiles = [];
            List<string> newlyCreatedFiles = [];
            bool publicationSucceeded = false;
            bool rollbackSucceeded = false;
            try
            {
                Directory.CreateDirectory(backupPath);
                foreach (string stagedFile in Directory.EnumerateFiles(stagingPath))
                {
                    string fileName = Path.GetFileName(stagedFile);
                    string destFile = Path.Join(exportPath, fileName);
                    bool existed = File.Exists(destFile);
                    if (existed)
                    {
                        string backupFile = Path.Join(backupPath, fileName);
                        move(destFile, backupFile);
                        replacedFiles.Add((destFile, backupFile));
                    }

                    move(stagedFile, destFile);
                    if (!existed)
                        newlyCreatedFiles.Add(destFile);
                }

                if (removeStaleUsageCsv && !wroteUsageCsv)
                {
                    string staleUsage = Path.Join(exportPath, ClassicPageAuditUsageCsv);
                    if (File.Exists(staleUsage))
                    {
                        string backupUsage = Path.Join(backupPath, ClassicPageAuditUsageCsv);
                        move(staleUsage, backupUsage);
                        replacedFiles.Add((staleUsage, backupUsage));
                    }
                }

                publicationSucceeded = true;
            }
            catch (Exception publishError)
            {
                List<string> unrestored = [];
                foreach (string created in newlyCreatedFiles)
                {
                    try
                    {
                        remove(created);
                    }
                    catch (FileNotFoundException)
                    {
                        // Already absent.
                    }
                    catch
                    {
                        unrestored.Add(Path.GetFileName(created));
                    }
                }

                foreach ((string destFile, string backupFile) in replacedFiles)
                {
                    try
                    {
                        if (!File.Exists(backupFile))
                            unrestored.Add(Path.GetFileName(destFile));
                        else
                            move(backupFile, destFile);
                    }
                    catch
                    {
                        unrestored.Add(Path.GetFileName(destFile));
                    }
                }

                rollbackSucceeded = unrestored.Count == 0;
                if (!rollbackSucceeded)
                {
                    throw new IOException(
                        $"Report export failed during publication and could not restore [{string.Join(", ", unrestored)}]. " +
                        $"Unrestored backup files were preserved at '{backupPath}'.",
                        publishError);
                }

                throw;
            }
            finally
            {
                if (publicationSucceeded || rollbackSucceeded)
                {
                    try { if (Directory.Exists(backupPath)) Directory.Delete(backupPath, recursive: true); }
                    catch { }
                }
            }
        }
        internal async Task<IncompleteListings> CountIncompleteListingsAsync(Guid scanId)
        {
            using (var dbContext = await StorageManager.GetScanContextForDataExportAsync(scanId))
            {
                return await CountIncompleteListingsAsync(dbContext, scanId);
            }
        }

        /// <summary>
        /// Counts the locations whose content could not be listed completely and the listing requests that
        /// throttling stopped. A location is a coverage row of <c>discovery.csv</c> with a status other than
        /// Complete, Empty or PolicyExcluded that <see cref="IncompleteListingRules"/> keeps.
        /// </summary>
        internal static async Task<IncompleteListings> CountIncompleteListingsAsync(ScanContext dbContext, Guid scanId)
        {
            // Stream incomplete discovery rows ordered by (SiteUrl, WebUrl) using IX_ClassicPageDiscoveries_ScanId_SiteUrl_WebUrl
            // so memory stays O(1 Web) instead of buffering all EvidenceJson across the entire tenant.
            int locations = 0;
            string currentSite = null;
            string currentWeb = null;
            List<IncompleteListingRules.OpenRow> webOpen = [];

            async Task FlushWebAsync()
            {
                if (webOpen.Count == 0) return;
                HashSet<(string SiteUrl, string WebUrl, string ParentScopeKey)> secondListingCompleted = new();
                string site = currentSite;
                string web = currentWeb;
                await foreach (string parentKey in dbContext.ClassicPageDiscoveries.AsNoTracking()
                                   .Where(row => row.ScanId == scanId &&
                                                 row.SiteUrl == site &&
                                                 row.WebUrl == web &&
                                                 row.RowType == "Scope" &&
                                                 row.ObservationMethod == IncompleteListingRules.SecondFileListing &&
                                                 row.ParentScopeKey != null &&
                                                 (row.DiscoveryStatus == "Complete" || row.DiscoveryStatus == "Empty"))
                                   .Select(row => row.ParentScopeKey)
                                   .AsAsyncEnumerable())
                {
                    secondListingCompleted.Add((site, web, parentKey));
                }

                locations += IncompleteListingRules.CountLocations(webOpen, secondListingCompleted);
                webOpen.Clear();
            }

            await foreach (IncompleteListingRules.OpenRow row in dbContext.ClassicPageDiscoveries.AsNoTracking()
                               .Where(row => row.ScanId == scanId && (row.RowType == "Scope" || row.RowType == "Gap") &&
                                             row.DiscoveryStatus != "Complete" && row.DiscoveryStatus != "Empty" &&
                                             row.DiscoveryStatus != "PolicyExcluded")
                               .OrderBy(row => row.SiteUrl)
                               .ThenBy(row => row.WebUrl)
                               .Select(row => new IncompleteListingRules.OpenRow(
                                   row.SiteUrl,
                                   row.WebUrl,
                                   row.RecordKey,
                                   row.ParentScopeKey,
                                   row.ScopeType,
                                   row.ObservationMethod,
                                   row.EvidenceJson))
                               .AsAsyncEnumerable())
            {
                if (webOpen.Count > 0 && (row.SiteUrl != currentSite || row.WebUrl != currentWeb))
                    await FlushWebAsync();
                currentSite = row.SiteUrl;
                currentWeb = row.WebUrl;
                webOpen.Add(row);
            }

            await FlushWebAsync();

            int throttled = await dbContext.ClassicPageDiscoveries.AsNoTracking()
                .CountAsync(row => row.ScanId == scanId && row.RowType == "Pagination" &&
                                   row.ErrorCodes != null && row.ErrorCodes.Contains("json_throttle_"));
            return new IncompleteListings(locations, throttled);
        }

        /// <summary>
        /// States how many locations stayed incompletely listed and how many listing requests throttling stopped.
        /// </summary>
        internal sealed record IncompleteListings(int Locations, int ThrottledRequests)
        {
            /// <summary>
            /// Words the counts for the person reading the report. There is a message only while a location is
            /// counted: a listing request that throttling stopped and a second listing completed leaves none.
            /// </summary>
            internal string Message =>
                Locations == 0
                    ? null
                    : $"{Locations} location(s) could not be listed completely, so files in them may be missing " +
                      $"from the report. Throttling stopped {ThrottledRequests} listing request(s). " +
                      "discovery.csv holds these locations among its rows with a DiscoveryStatus other than " +
                      "Complete or Empty";
        }

        /// <summary>
        /// Exports the Classic scan-mode tables to CSV. Split out from <see cref="ExportReportDataAsync"/>
        /// as a testable static core (same pattern as the StorageManager rollup cores) so the page-scan
        /// exports — including the T11 <c>classicpagewebparts.csv</c> / <c>classicwebpartunique.csv</c> and
        /// the enriched <c>classicpages.csv</c> — can be exercised against a seeded in-memory SQLite
        /// <see cref="ScanContext"/> without opening an on-disk scan database.
        /// </summary>
        internal static async Task ExportClassicReportDataAsync(
            ScanContext dbContext,
            Guid scanId,
            string exportPath,
            CsvConfiguration config)
        {
            // Validate any native publication BEFORE opening or overwriting output CSV files so a failing export
            // never leaves a half-overwritten export directory, and avoid tracking/pre-writing tables the native
            // streaming projection replaces.
            await using PnP.Scanning.Core.Storage.Pipeline.ClassicReportStream nativeStream =
                await PnP.Scanning.Core.Storage.Pipeline.PipelineStore.OpenClassicReportStreamAsync(
                    dbContext,
                    scanId,
                    default);

            // Physical inventory, scope coverage, references, pagination, gaps and the final verdict
            // share the assessment-owned discovery.csv report. Stream per distinct RowType in PK_ClassicPageDiscoveries
            // (ScanId, RecordKey) order so SQLite never spills EvidenceJson payloads into a temp B-tree sort.
            using (StreamWriter writer = new StreamWriter(Path.Join(exportPath, "discovery.csv")))
            using (CsvWriter csv = new CsvWriter(writer, config))
            {
                csv.WriteHeader<ClassicPageDiscovery>();
                await csv.NextRecordAsync();
                List<string> rowTypes = await dbContext.ClassicPageDiscoveries.AsNoTracking()
                    .Where(row => row.ScanId == scanId)
                    .Select(row => row.RowType)
                    .Distinct()
                    .ToListAsync();
                rowTypes.Sort(StringComparer.Ordinal);
                foreach (string rowType in rowTypes)
                {
                    await foreach (ClassicPageDiscovery row in dbContext.ClassicPageDiscoveries.AsNoTracking()
                                       .Where(r => r.ScanId == scanId && r.RowType == rowType)
                                       .OrderBy(r => r.RecordKey)
                                       .AsAsyncEnumerable())
                    {
                        csv.WriteRecord(row);
                        await csv.NextRecordAsync();
                    }
                }
            }

            using (StreamWriter writer = new StreamWriter(Path.Join(exportPath, WorkflowsCsv)))
            {
                using (CsvWriter csv = new CsvWriter(writer, config))
                {
                    await csv.WriteRecordsAsync(dbContext.Workflows.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                }
            }

            using (StreamWriter writer = new StreamWriter(Path.Join(exportPath, ClassicExtensibilitiesCsv)))
            {
                using (CsvWriter csv = new CsvWriter(writer, config))
                {
                    await csv.WriteRecordsAsync(
                        dbContext.ClassicExtensibilities.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                }
            }

            using (StreamWriter writer = new StreamWriter(Path.Join(exportPath, ClassicInfoPathCsv)))
            {
                using (CsvWriter csv = new CsvWriter(writer, config))
                {
                    await csv.WriteRecordsAsync(
                        dbContext.ClassicInfoPath.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                }
            }

            using (StreamWriter writer = new StreamWriter(Path.Join(exportPath, ClassicListsCsv)))
            {
                using (CsvWriter csv = new CsvWriter(writer, config))
                {
                    await csv.WriteRecordsAsync(
                        dbContext.ClassicLists.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                }
            }

            using (StreamWriter writer = new StreamWriter(Path.Join(exportPath, ClassicUserCustomActionsCsv)))
            {
                using (CsvWriter csv = new CsvWriter(writer, config))
                {
                    await csv.WriteRecordsAsync(
                        dbContext.ClassicUserCustomActions.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                }
            }

            if (nativeStream == null)
            {
                using (StreamWriter writer = new StreamWriter(Path.Join(exportPath, ClassicPageWebPartsCsv)))
                {
                    using (CsvWriter csv = new CsvWriter(writer, config))
                    {
                        await csv.WriteRecordsAsync(
                            dbContext.ClassicPageWebParts.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                    }
                }

                using (StreamWriter writer = new StreamWriter(Path.Join(exportPath, ClassicWebPartUniqueCsv)))
                {
                    using (CsvWriter csv = new CsvWriter(writer, config))
                    {
                        await csv.WriteRecordsAsync(
                            dbContext.ClassicWebPartUniques.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                    }
                }

                using (StreamWriter writer = new StreamWriter(Path.Join(exportPath, ClassicSiteSummariesCsv)))
                {
                    using (CsvWriter csv = new CsvWriter(writer, config))
                    {
                        await csv.WriteRecordsAsync(
                            dbContext.ClassicSiteSummaries.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                    }
                }

                using (StreamWriter writer = new StreamWriter(Path.Join(exportPath, ClassicWebSummariesCsv)))
                {
                    using (CsvWriter csv = new CsvWriter(writer, config))
                    {
                        await csv.WriteRecordsAsync(
                            dbContext.ClassicWebSummaries.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                    }
                }

                using (StreamWriter writer = new StreamWriter(Path.Join(exportPath, ClassicPublishingSiteSummariesCsv)))
                {
                    using (CsvWriter csv = new CsvWriter(writer, config))
                    {
                        await csv.WriteRecordsAsync(
                            dbContext.ClassicPublishingSiteSummaries.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                    }
                }

                // Only generate the file when audit log collection actually ran (--skipusageinformation
                // produces zero rows; in that case no file is created).
                if (await dbContext.ClassicPageAuditUsages.AsNoTracking().AnyAsync(p => p.ScanId == scanId))
                {
                    using (StreamWriter writer = new StreamWriter(Path.Join(exportPath, ClassicPageAuditUsageCsv)))
                    {
                        using (CsvWriter csv = new CsvWriter(writer, config))
                        {
                            csv.Context.RegisterClassMap<ClassicPageAuditUsageMap>();
                            await csv.WriteRecordsAsync(
                                dbContext.ClassicPageAuditUsages.AsNoTracking().Where(p => p.ScanId == scanId).AsAsyncEnumerable());
                        }
                    }
                }
            }

            await PnP.Scanning.Core.ClassicPages.Compatibility.ClassicReportCsvProjection.ExportWithOpenedStreamAsync(
                dbContext,
                scanId,
                nativeStream,
                exportPath,
                config);
        }

        private static string EnsureReportPath(Guid scanId, string exportPath)
        {
            // Export the data from the SQLite store
            if (string.IsNullOrEmpty(exportPath))
            {
                exportPath = Path.Join(StorageManager.GetScanDataFolder(scanId), ReportFolder);
            }

            // Ensure path exists
            Directory.CreateDirectory(exportPath);
            return exportPath;
        }

        private static void PersistPBitFromResource(string pbitIdentifier, string pbitFile)
        {
            File.WriteAllBytes(pbitFile, LoadResourceBytes(pbitIdentifier));
        }

        private static byte[] LoadResourceBytes(string resource)
        {
            using (Stream stream = typeof(ReportManager).Assembly.GetManifestResourceStream(resource))
            {
                using (MemoryStream ms = new MemoryStream())
                {
                    stream.CopyTo(ms);
                    return ms.ToArray();
                }
            }
        }

        internal static void RewriteDataLocationsInPbit(
            string pbitFile,
            string newDelimiter,
            string oldLocation,
            string oldDelimiter)
        {
            string destinationPath = "";
            string copiedFile = "";

            if (string.IsNullOrEmpty(pbitFile))
            {
                throw new ArgumentNullException(nameof(pbitFile));
            }

            if (!File.Exists(pbitFile))
            {
                throw new Exception($"Pbit file {pbitFile} does not exist");
            }

            string newLocation = Path.GetDirectoryName(pbitFile);
            string extractPath = newLocation;

            if (!newLocation.EndsWith(@"\"))
            {
                newLocation = newLocation + @"\";
            }

            newLocation = newLocation.Replace(@"\", @"\\");

            using (ZipArchive archive = ZipFile.Open(pbitFile, ZipArchiveMode.Update))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    // Extract the current DataModelSchema file
                    if (entry.FullName.Equals("DataModelSchema", StringComparison.OrdinalIgnoreCase))
                    {
                        // Gets the full path to ensure that relative segments are removed.
                        destinationPath = Path.GetFullPath(Path.Combine(extractPath, entry.FullName));

                        // Ordinal match is safest, case-sensitive volumes can be mounted within volumes that
                        // are case-insensitive.
                        if (destinationPath.StartsWith(extractPath, StringComparison.Ordinal))
                        {
                            entry.ExtractToFile(destinationPath);

                            // Delete file from archive
                            entry.Delete();

                            break;
                        }
                    }
                }

                copiedFile = destinationPath + ".bak";
                File.Copy(destinationPath, copiedFile, true);
                File.Delete(destinationPath);

                using (var sw = new StreamWriter(destinationPath, false, Encoding.Unicode))
                using (var fs = File.OpenRead(copiedFile))
                using (var sr = new StreamReader(fs, Encoding.Unicode))
                {
                    string line, newLine;

                    while ((line = sr.ReadLine()) != null)
                    {
                        newLine = line.Replace(oldLocation, newLocation, StringComparison.InvariantCultureIgnoreCase);

                        if (newDelimiter != null && newDelimiter != oldDelimiter)
                        {
                            newLine = newLine.Replace(
                                $"Delimiter=\\\"{oldDelimiter}\\\"",
                                $"Delimiter=\\\"{newDelimiter}\\\"");
                        }

                        sw.WriteLine(newLine);
                    }
                }

                // Drop first 2 bytes to get rid of the BOM (\uFEFF)
                var bytes = File.ReadAllBytes(destinationPath);
                File.WriteAllBytes(destinationPath, bytes.Skip(2).ToArray());

                // Add the modified DataModelSchema file back to the archive
                archive.CreateEntryFromFile(destinationPath, "DataModelSchema");
            }

            // Delete the exported DataModelSchema file
            File.Delete(destinationPath);
            File.Delete(copiedFile);
        }

        // WebUrl is always "/" for audit usage rows (the web is not resolved during post-scan collection)
        // and adds no information — suppress it from the CSV output.
        private sealed class ClassicPageAuditUsageMap : ClassMap<ClassicPageAuditUsage>
        {
            public ClassicPageAuditUsageMap()
            {
                AutoMap(CultureInfo.InvariantCulture);
                Map(m => m.WebUrl).Ignore();
            }
        }
    }
}