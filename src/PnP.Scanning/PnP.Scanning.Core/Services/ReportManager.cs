using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Storage;
using Serilog;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using CoverageGapRules = PnP.Scanning.Core.ClassicPages.Analysis.Page.CoverageGapRules;
using UnclassifiedPages = PnP.Scanning.Core.ClassicPages.Analysis.Page.UnclassifiedPages;

namespace PnP.Scanning.Core.Services
{
    /// <summary>Exports assessment data and prepares the embedded report template without acquiring additional tenant evidence.</summary>
    internal sealed class ReportManager
    {
        private const string ReportFolder = "report";
        private const string PageAnalysisReportFolder = "page-analysis-report";
        private const string PageDependenciesPbit = "PageDependenciesReport.pbit";
        private const string PageDependenciesResource = "PnP.Scanning.Core.Scanners.Classic.PageDependenciesReport.pbit";
        private const string ClassicAuthoringLocation = "q:\\\\github\\\\pnpassessment\\\\src\\\\PnP.Scanning\\\\Reports\\\\Classic\\\\";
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
        private const string ClassicPagesOmittedCsv = "classicpagesomitted.csv";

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
                    if (await IsPageAnalysisAssessmentAsync(dbContext, scanId))
                    {
                        return CreatePageDependenciesPowerBiReport(exportPath, delimiter);
                    }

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
                        ClassicAuthoringLocation,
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

        /// <summary>
        /// The stored settings of an assessment that properties.csv holds: every setting but the tool's own pipeline
        /// keys and the path of the page list file, which stays on the machine that ran the assessment. The path is
        /// still stored, for a restart.
        /// </summary>
        internal static IQueryable<Property> ExportedProperties(ScanContext dbContext, Guid scanId) =>
            dbContext.Properties.AsNoTracking()
                .Where(p => p.ScanId == scanId &&
                            p.Name != "ClassicMaterializedRunId" &&
                            p.Name != "ClassicMaterializedReportDigest" &&
                            p.Name != Storage.Pipeline.PipelineStore.MaterializedVersionProperty &&
                            p.Name != Storage.Pipeline.PipelineStore.MaterializationInProgressProperty &&
                            p.Name != Storage.Pipeline.PipelineStore.AuditDiagnosticProperty &&
                            p.Name != StorageManager.ClassicPostScanInProgressProperty &&
                            p.Name != PageDependencies.Collection.PageAnalysisModule.PagesFileProperty &&
                            !p.Name.StartsWith(Storage.Pipeline.PipelineStore.PublishInProgressPropertyPrefix) &&
                            !p.Name.StartsWith("PipelineCollectionOptions:"));

        internal async Task<string> ExportReportDataAsync(
            Guid scanId,
            string exportPath = null,
            string delimiter = null)
        {
            exportPath = EnsureReportPath(scanId, exportPath);
            string effectiveDelimiter = NormalizeDelimiter(delimiter);
            string dbPath = Path.Join(StorageManager.GetScanDataFolder(scanId), StorageManager.DbName);
            using IDisposable compatibilityReadLease = await SqliteDatabaseCoordinator.EnterCompatibilityReadAsync(
                dbPath,
                CancellationToken.None);

            using (var dbContext = await StorageManager.GetScanContextForDataExportAsync(scanId))
            {
                var config = new CsvConfiguration(CultureInfo.InvariantCulture) { Delimiter = effectiveDelimiter, };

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

                if (scan.CLIMode == Mode.Classic.ToString() && await IsPageAnalysisAssessmentAsync(dbContext, scanId))
                {
                    string pageStaging = Path.Combine(exportPath, ".staging-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(pageStaging);
                    try
                    {
                        await PnP.Scanning.Core.PageDependencies.Export.PageDependencyExport.WriteAsync(
                            dbContext,
                            scanId,
                            pageStaging,
                            config,
                            default);
                        PublishStagedDirectory(pageStaging, exportPath, removeStaleUsageCsv: false);
                    }
                    finally
                    {
                        try { if (Directory.Exists(pageStaging)) Directory.Delete(pageStaging, recursive: true); }
                        catch { }
                    }

                    return exportPath;
                }

                if (await dbContext.Properties.AsNoTracking().AnyAsync(
                        p => p.ScanId == scanId && p.Name == Storage.Pipeline.PipelineStore.MaterializationInProgressProperty))
                {
                    throw new InvalidOperationException(
                        $"Classic report materialization for assessment {scanId} is incomplete (interrupted rebuild); " +
                        "re-run report generation to rebuild the compatibility tables.");
                }

                bool isClassicMode = string.Equals(
                    scan.CLIMode,
                    Mode.Classic.ToString(),
                    StringComparison.OrdinalIgnoreCase);
                bool hasIncompletePostScan =
                    (isClassicMode && scan.PostScanStatus is SiteWebStatus.Failed or SiteWebStatus.Running) ||
                    (!isClassicMode && scan.Status == ScanStatus.Paused &&
                     scan.PostScanStatus is SiteWebStatus.Failed or SiteWebStatus.Running);
                if (hasIncompletePostScan ||
                    await dbContext.Properties.AsNoTracking().AnyAsync(
                        p => p.ScanId == scanId && p.Name == StorageManager.ClassicPostScanInProgressProperty))
                {
                    throw new InvalidOperationException(
                        $"Post-scan summary rebuild for assessment {scanId} is incomplete (interrupted post-scan); " +
                        "restart the assessment to finish consolidation before exporting.");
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
                            await csv.WriteRecordsAsync(ExportedProperties(dbContext, scanId).AsAsyncEnumerable());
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

        private static string ResolveCanonicalDirectoryPath(string path)
        {
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            // Walk up to resolve any symlink or Windows junction along the path so aliases share the same lock name.
            Stack<string> tail = new();
            string current = full;
            while (!string.IsNullOrEmpty(current))
            {
                try
                {
                    FileSystemInfo target = Directory.ResolveLinkTarget(current, returnFinalTarget: true);
                    if (target != null)
                    {
                        string resolved = Path.GetFullPath(target.FullName)
                            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        while (tail.Count > 0)
                            resolved = Path.Combine(resolved, tail.Pop());
                        return resolved;
                    }
                }
                catch
                {
                    // Fall through to parent resolution.
                }

                string parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                    break;
                tail.Push(Path.GetFileName(current));
                current = parent;
            }

            return full;
        }

        private static Mutex AcquireDirectoryPublishMutex(string exportPath)
        {
            string canonical = ResolveCanonicalDirectoryPath(exportPath);
            string normalized = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? canonical.ToUpperInvariant()
                : canonical;
            string hash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
            string name = OperatingSystem.IsWindows()
                ? @"Local\PnPAssessmentPublish_" + hash
                : "PnPAssessmentPublish_" + hash;

            Mutex mutex = new(false, name);
            try
            {
                bool acquired;
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(30));
                }
                catch (AbandonedMutexException)
                {
                    // Previous holder crashed/terminated without releasing; OS automatically transferred ownership to us.
                    acquired = true;
                }

                if (!acquired)
                    throw new IOException($"Timed out waiting to publish report files into '{exportPath}'.");
                return mutex;
            }
            catch
            {
                mutex.Dispose();
                throw;
            }
        }

        internal static void PublishStagedDirectory(
            string stagingPath,
            string exportPath,
            bool removeStaleUsageCsv,
            Action<string, string> moveFile = null,
            Action<string> deleteFile = null,
            Action<string, string, string> replaceFile = null)
        {
            Action<string, string> move = moveFile ?? ((src, dst) => File.Move(src, dst, overwrite: true));
            Action<string> remove = deleteFile ?? File.Delete;
            Action<string, string, string> replace = replaceFile ??
                (moveFile == null
                    ? ((src, dst, bak) => File.Replace(src, dst, bak, ignoreMetadataErrors: true))
                    : null);
            using Mutex publishMutex = AcquireDirectoryPublishMutex(exportPath);
            try
            {
                string backupPath = Path.Combine(exportPath, ".backup-" + Guid.NewGuid().ToString("N"));
                List<(string DestFile, string BackupFile)> replacedFiles = [];
                List<string> newlyCreatedFiles = [];
                HashSet<string> stagedFileNames = new(StringComparer.OrdinalIgnoreCase);
                bool publicationSucceeded = false;
                bool rollbackSucceeded = false;
                try
                {
                    Directory.CreateDirectory(backupPath);
                    foreach (string stagedFile in Directory.EnumerateFiles(stagingPath))
                    {
                        string fileName = Path.GetFileName(stagedFile);
                        stagedFileNames.Add(fileName);
                        string destFile = Path.Join(exportPath, fileName);
                        bool existed = File.Exists(destFile);
                        if (existed)
                        {
                            string backupFile = Path.Join(backupPath, fileName);
                            if (replace != null)
                            {
                                try
                                {
                                    // Replace atomically in one OS operation so existing CSVs/PBIT never disappear during publish.
                                    replace(stagedFile, destFile, backupFile);
                                    replacedFiles.Add((destFile, backupFile));
                                }
                                catch
                                {
                                    // ReplaceFileW can fail after moving destFile to backupFile (ERROR_UNABLE_TO_MOVE_REPLACEMENT_2);
                                    // record the backup so rollback restores destFile rather than deleting it.
                                    if (File.Exists(backupFile))
                                        replacedFiles.Add((destFile, backupFile));
                                    throw;
                                }

                                continue;
                            }

                            move(destFile, backupFile);
                            replacedFiles.Add((destFile, backupFile));
                        }

                        move(stagedFile, destFile);
                        if (!existed)
                            newlyCreatedFiles.Add(destFile);
                    }

                    if (removeStaleUsageCsv)
                    {
                        foreach (string optionalStale in new[] { ClassicPageAuditUsageCsv, ClassicPagesOmittedCsv })
                        {
                            if (stagedFileNames.Contains(optionalStale)) continue;
                            string staleFile = Path.Join(exportPath, optionalStale);
                            if (File.Exists(staleFile))
                            {
                                string backupStale = Path.Join(backupPath, optionalStale);
                                move(staleFile, backupStale);
                                replacedFiles.Add((staleFile, backupStale));
                            }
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
            finally
            {
                publishMutex.ReleaseMutex();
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
        /// Counts, by cause, the .aspx files of an assessment that the classifier cannot place: the web that holds
        /// one counts as an item not assessed.
        /// </summary>
        internal async Task<UnclassifiedPages.Counts> CountUnclassifiedPagesAsync(Guid scanId)
        {
            using (var dbContext = await StorageManager.GetScanContextForDataExportAsync(scanId))
            {
                return await PnP.Scanning.Core.ClassicPages.Compatibility.ClassicReportCsvProjection
                    .CountUnclassifiedPagesAsync(dbContext, scanId);
            }
        }

        /// <summary>
        /// Counts the locations whose content could not be listed completely, the lists and site collections they
        /// belong to, and the listing requests that throttling stopped. The locations are those the shared rule
        /// (<see cref="CoverageGapRules"/>) keeps among the coverage rows of <c>discovery.csv</c> with a status
        /// other than Complete, Empty, PolicyExcluded or Recovered; the Summary row counts the same ones.
        /// </summary>
        internal static async Task<IncompleteListings> CountIncompleteListingsAsync(ScanContext dbContext, Guid scanId)
        {
            // Stream incomplete discovery rows ordered by (SiteUrl, WebUrl) using IX_ClassicPageDiscoveries_ScanId_SiteUrl_WebUrl
            // so memory stays O(1 Web) instead of buffering all EvidenceJson across the entire tenant.
            CoverageGapRules.LocationTally tally = new();
            string currentSite = null;
            string currentWeb = null;
            List<CoverageGapRules.OpenRow> webOpen = [];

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

                tally.Add(webOpen, secondListingCompleted);
                webOpen.Clear();
            }

            await foreach (CoverageGapRules.OpenRow row in dbContext.ClassicPageDiscoveries.AsNoTracking()
                               .Where(row => row.ScanId == scanId)
                               .Where(IncompleteListingRules.NotSucceededCoverageRow)
                               .OrderBy(row => row.SiteUrl)
                               .ThenBy(row => row.WebUrl)
                               .Select(row => new CoverageGapRules.OpenRow(
                                   row.SiteUrl,
                                   row.WebUrl,
                                   row.RecordKey,
                                   row.ParentScopeKey,
                                   row.ScopeType,
                                   row.ObservationMethod,
                                   row.EvidenceJson,
                                   row.DiscoveryStatus,
                                   row.Url,
                                   row.ListId,
                                   row.ErrorCodes,
                                   row.RowType,
                                   row.FolderUniqueId))
                               .AsAsyncEnumerable())
            {
                // A lookup of metadata only (the identity of a web's root folder) leaves no file out.
                if (CoverageGapRules.MetadataOnly(row.RowType, row.ObservationMethod, row.ErrorCodes)) continue;
                if (webOpen.Count > 0 && (row.SiteUrl != currentSite || row.WebUrl != currentWeb))
                    await FlushWebAsync();
                currentSite = row.SiteUrl;
                currentWeb = row.WebUrl;
                webOpen.Add(row);
            }

            await FlushWebAsync();

            int throttled = await dbContext.ClassicPageDiscoveries.AsNoTracking()
                .Where(row => row.ScanId == scanId && row.RowType == "Pagination" &&
                              row.DiscoveryStatus != "Recovered" &&
                              row.ErrorCodes != null && row.ErrorCodes.Contains("json_throttle_"))
                .Select(row => row.Url ?? row.RecordKey)
                .Distinct()
                .CountAsync();
            return new IncompleteListings(tally.Locations, throttled, tally.Lists, tally.SiteCollections);
        }

        /// <summary>
        /// States how many locations stayed incompletely listed, in how many lists and site collections, and how many
        /// listing requests throttling stopped.
        /// </summary>
        internal sealed record IncompleteListings(int Locations, int ThrottledRequests, int Lists = 0, int SiteCollections = 0)
        {
            /// <summary>
            /// Words the counts for the person reading the report. There is a message only while a location is
            /// counted: a listing request that throttling stopped and a second listing completed leaves none.
            /// </summary>
            internal string Message =>
                Locations == 0
                    ? null
                    : $"{Locations} location(s) could not be listed completely in {SiteCollections} site collection(s)" +
                      (Lists > 0 ? $" and {Lists} list(s)" : "") +
                      ", so files in them may be missing from the report. " +
                      $"Throttling stopped {ThrottledRequests} listing request(s). " +
                      "discovery.csv holds these locations among its rows with a DiscoveryStatus other than " +
                      "Complete, Empty, PolicyExcluded or Recovered";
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
            // Note: for an already-materialized database collected by an earlier version (such as 1.17.1), this
            // read-only export writes the stored Summary row verbatim while CountIncompleteListingsAsync recomputes
            // the post-export report warning under CoverageGapRules.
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

        internal sealed record PageAnalysisExportSummary(
            string ExportPath,
            string ReportFilePath,
            int IncludedRuns,
            int ListedPages,
            int SupersededPages,
            int Dependencies,
            int References,
            IReadOnlyList<PnP.Scanning.Core.Storage.Pipeline.PageDependencyRunCandidate> Skipped);

        internal static string NormalizeDelimiter(string delimiter) =>
            string.IsNullOrEmpty(delimiter) ? "," : delimiter;

        internal static async Task<bool> IsPageAnalysisAssessmentAsync(ScanContext dbContext, Guid scanId)
        {
            try
            {
                return await dbContext.PhaseRuns.AsNoTracking()
                    .AnyAsync(run => run.AssessmentId == scanId &&
                                     run.ParentRunId == null &&
                                     run.ModuleKey == PnP.Scanning.Core.PageDependencies.Collection.PageAnalysisModule.Key);
            }
            catch
            {
                return false;
            }
        }

        internal static string CreatePageDependenciesPowerBiReport(string exportPath, string delimiter)
        {
            string normalizedExport = Path.GetFullPath(exportPath);
            string effectiveDelimiter = NormalizeDelimiter(delimiter);
            Directory.CreateDirectory(normalizedExport);
            string stagingDir = Path.Combine(normalizedExport, ".staging-pbit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingDir);
            try
            {
                string stagedPbit = Path.Combine(stagingDir, PageDependenciesPbit);
                PersistPBitFromResource(PageDependenciesResource, stagedPbit);
                RewriteDataLocationsInPbit(stagedPbit, effectiveDelimiter, ClassicAuthoringLocation, ",", normalizedExport);
                PublishStagedDirectory(stagingDir, normalizedExport, removeStaleUsageCsv: false);
                return Path.Combine(normalizedExport, PageDependenciesPbit);
            }
            finally
            {
                try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); }
                catch { }
            }
        }

        /// <summary>
        /// Exports PageAnalysis tables (and optionally the dedicated PageDependenciesReport.pbit) into
        /// <paramref name="exportPath"/>: either one specific assessment when <paramref name="scanId"/> is given, or
        /// compounded across every compatible finished PageAnalysis assessment under <paramref name="store"/> (latest
        /// compatible run wins per listed page). All CSVs and the PBIT are staged together and published under one
        /// directory publish mutex with per-file atomic replacement and rollback on failure (refresh Power BI after the
        /// export command completes).
        /// </summary>
        internal static async Task<PageAnalysisExportSummary> ExportPageAnalysisReportAsync(
            Guid? scanId,
            PnP.Scanning.Core.Storage.Pipeline.PipelineStore store,
            string exportPath,
            string delimiter,
            CancellationToken token,
            bool includePowerBiReport = false)
        {
            if (scanId.HasValue && scanId.Value == Guid.Empty)
                throw new ArgumentException("Assessment id cannot be empty.", nameof(scanId));

            Guid? targetId = scanId;
            string effectiveDelimiter = NormalizeDelimiter(delimiter);
            string resolvedPath = Path.GetFullPath(
                string.IsNullOrEmpty(exportPath)
                    ? targetId.HasValue
                        ? Path.Join(store.RootDirectory, targetId.Value.ToString(), ReportFolder)
                        : Path.Join(store.RootDirectory, PageAnalysisReportFolder)
                    : exportPath);

            List<PnP.Scanning.Core.PageDependencies.Export.CompoundedPageAnalysisSource> ready = [];
            List<PnP.Scanning.Core.Storage.Pipeline.PageDependencyRunCandidate> skipped = [];

            IEnumerable<Guid> candidates = targetId.HasValue ? [targetId.Value] : store.AssessmentsOnDisk();
            foreach (Guid id in candidates)
            {
                token.ThrowIfCancellationRequested();
                string dbPath = store.DatabasePath(id);
                if (!File.Exists(dbPath))
                {
                    if (targetId.HasValue)
                        throw new Exception($"There was no assessment result found for assessment {id}");
                    continue;
                }

                try
                {
                    await using ScanContext db = store.CreateContext(id, readOnly: true, mustExist: true);
                    PnP.Scanning.Core.Storage.Pipeline.PageDependencyRunCandidate inspected =
                        await PnP.Scanning.Core.Storage.Pipeline.PipelineStore
                            .InspectPageDependencyRunAsync(db, id, token);

                    if (inspected.Readiness == PnP.Scanning.Core.Storage.Pipeline.PageDependencyReadiness.NotPageAnalysis)
                    {
                        if (targetId.HasValue)
                            throw new InvalidOperationException(
                                $"Assessment {id} is not a PageAnalysis assessment.");
                        continue;
                    }

                    if (inspected.Readiness == PnP.Scanning.Core.Storage.Pipeline.PageDependencyReadiness.Ready &&
                        inspected.AnalysisRunId is Guid runId &&
                        inspected.RunRow is not null)
                    {
                        Guid capturedId = id;
                        ready.Add(new PnP.Scanning.Core.PageDependencies.Export.CompoundedPageAnalysisSource(
                            capturedId,
                            runId,
                            inspected.RunRow,
                            _ => Task.FromResult(store.CreateContext(capturedId, readOnly: true, mustExist: true))));
                    }
                    else
                    {
                        if (targetId.HasValue)
                        {
                            if (inspected.Readiness == PnP.Scanning.Core.Storage.Pipeline.PageDependencyReadiness.UnsupportedVersion)
                                throw new NotSupportedException(inspected.Reason);
                            if (inspected.Readiness == PnP.Scanning.Core.Storage.Pipeline.PageDependencyReadiness.IntegrityError)
                                throw new PnP.Scanning.Core.Pipeline.Contracts.Module.SnapshotIntegrityException(inspected.Reason);
                            throw new InvalidOperationException(inspected.Reason);
                        }

                        skipped.Add(inspected);
                        Log.Warning("Skipping PageAnalysis assessment {ScanId}: {Reason}", id, inspected.Reason);
                    }
                }
                catch (Exception ex) when (!targetId.HasValue && ex is not OperationCanceledException)
                {
                    skipped.Add(new PnP.Scanning.Core.Storage.Pipeline.PageDependencyRunCandidate(
                        id,
                        null,
                        PnP.Scanning.Core.Storage.Pipeline.PageDependencyReadiness.Unreadable,
                        $"Assessment {id} could not be read: {ex.Message}",
                        null));
                    Log.Warning(ex, "Skipping unreadable assessment {ScanId} during PageAnalysis report export", id);
                }
            }

            if (ready.Count == 0)
            {
                string detail = skipped.Count == 0
                    ? "No finished PageAnalysis assessments were found."
                    : $"No compatible finished PageAnalysis assessments were found ({skipped.Count} skipped: " +
                      $"{string.Join("; ", skipped.Select(s => s.Reason ?? $"{s.AssessmentId} ({s.Readiness})"))}).";
                throw new InvalidOperationException(detail);
            }

            Directory.CreateDirectory(resolvedPath);
            CsvConfiguration config = new(CultureInfo.InvariantCulture) { Delimiter = effectiveDelimiter };
            string stagingPath = Path.Combine(resolvedPath, ".staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingPath);
            try
            {
                PnP.Scanning.Core.PageDependencies.Export.CompoundedExportResult result =
                    await PnP.Scanning.Core.PageDependencies.Export.PageDependencyExport.WriteCompoundedAsync(
                        ready,
                        stagingPath,
                        config,
                        token);

                string reportFilePath = null;
                if (includePowerBiReport)
                {
                    string stagedPbit = Path.Combine(stagingPath, PageDependenciesPbit);
                    PersistPBitFromResource(PageDependenciesResource, stagedPbit);
                    RewriteDataLocationsInPbit(stagedPbit, effectiveDelimiter, ClassicAuthoringLocation, ",", resolvedPath);
                    reportFilePath = Path.Combine(resolvedPath, PageDependenciesPbit);
                }

                PublishStagedDirectory(stagingPath, resolvedPath, removeStaleUsageCsv: false);
                return new PageAnalysisExportSummary(
                    resolvedPath,
                    reportFilePath,
                    result.IncludedRuns,
                    result.ListedPages,
                    result.SupersededPages,
                    result.Dependencies,
                    result.References,
                    skipped);
            }
            finally
            {
                try { if (Directory.Exists(stagingPath)) Directory.Delete(stagingPath, recursive: true); }
                catch { }
            }
        }

        private static string EnsureReportPath(Guid scanId, string exportPath)
        {
            // Export the data from the SQLite store
            if (string.IsNullOrEmpty(exportPath))
            {
                exportPath = Path.Join(StorageManager.GetScanDataFolder(scanId), ReportFolder);
            }

            exportPath = Path.GetFullPath(exportPath);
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

        /// <summary>
        /// Formats a directory path for embedding inside a JSON-encoded Power Query M string literal: appends a
        /// trailing directory separator, escapes Power Query M string sequences (<c>"</c> -> <c>""</c>,
        /// <c>#(</c> -> <c>#(#)(</c>), and JSON-escapes the result for <c>DataModelSchema</c>.
        /// </summary>
        internal static string EncodePowerQueryDirectoryForJson(string directoryPath)
        {
            string fullPath = Path.GetFullPath(directoryPath);
            if (!fullPath.EndsWith(@"\"))
                fullPath += @"\";

            string mEscaped = fullPath
                .Replace("\"", "\"\"", StringComparison.Ordinal)
                .Replace("#(", "#(#)(", StringComparison.Ordinal);

            return System.Text.Json.JsonEncodedText
                .Encode(mEscaped, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)
                .ToString();
        }

        internal static void RewriteDataLocationsInPbit(
            string pbitFile,
            string newDelimiter,
            string oldLocation,
            string oldDelimiter,
            string targetCsvDirectory = null)
        {
            if (string.IsNullOrEmpty(pbitFile))
            {
                throw new ArgumentNullException(nameof(pbitFile));
            }

            string fullPbitFile = Path.GetFullPath(pbitFile);
            if (!File.Exists(fullPbitFile))
            {
                throw new Exception($"Pbit file {pbitFile} does not exist");
            }

            string effectiveDelimiter = NormalizeDelimiter(newDelimiter);
            string newLocation = EncodePowerQueryDirectoryForJson(
                string.IsNullOrWhiteSpace(targetCsvDirectory)
                    ? Path.GetDirectoryName(fullPbitFile)
                    : targetCsvDirectory);

            string workDir = Path.Combine(Path.GetTempPath(), "pnp-pbit-rewrite-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);
            try
            {
                string destinationPath = Path.Combine(workDir, "DataModelSchema");
                string copiedFile = destinationPath + ".bak";

                using (ZipArchive archive = ZipFile.Open(fullPbitFile, ZipArchiveMode.Update))
                {
                    bool found = false;
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        if (entry.FullName.Equals("DataModelSchema", StringComparison.OrdinalIgnoreCase))
                        {
                            entry.ExtractToFile(destinationPath, overwrite: true);
                            entry.Delete();
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                        throw new InvalidDataException($"Pbit file {pbitFile} does not contain DataModelSchema.");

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

                            if (effectiveDelimiter != oldDelimiter)
                            {
                                newLine = newLine.Replace(
                                    $"Delimiter=\\\"{oldDelimiter}\\\"",
                                    $"Delimiter=\\\"{effectiveDelimiter}\\\"");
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
            }
            finally
            {
                try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); }
                catch { }
            }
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