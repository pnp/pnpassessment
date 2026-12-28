using PnP.Scanning.Core.ClassicPages.Compatibility.Legacy;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using EFCore.BulkExtensions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using PnP.Core;
using PnP.Core.Services;
using PnP.Scanning.Core.Scanners;
using PnP.Scanning.Core.Scanners.WebPartMapping;
using PnP.Scanning.Core.Services;
using Serilog;

namespace PnP.Scanning.Core.Storage
{
    /// <summary>
    /// Class handling storage of data. This class is loaded as singleton, don't use instance variables unless they're thread-safe
    ///
    /// Note: For each new scan component work is needed here. Check the PER SCAN COMPONENT: strings to find the right places to add code
    /// </summary>
    internal sealed class StorageManager
    {
        private readonly IDataProtectionProvider dataProtectionProvider;
        private readonly IDataProtector passwordProtector;

        public StorageManager(IDataProtectionProvider provider)
        {
            dataProtectionProvider = provider;
            passwordProtector = dataProtectionProvider.CreateProtector(Constants.DataProtectorMsalCachePurpose);
        }

        internal static string DbName => "assessment.db";
        internal const string ClassicPostScanInProgressProperty = "ClassicPostScanInProgress";
        internal static Action<DbContextOptionsBuilder<ScanContext>> ReadOptionsInterceptorForTesting { get; set; }
        internal static Action<Guid, DbContextOptionsBuilder<ScanContext>> ScanOptionsInterceptorForTesting { get; set; }
        internal Action AfterLaunchMigrateForTesting { get; set; }
        internal Action BeforeOfflineClassicPostScanForTesting { get; set; }

        /// <summary>
        /// Opens an existing assessment database using explicit non-creating SQLite modes (<c>ReadWrite</c> or
        /// <c>ReadOnly</c>) so an existing-assessment read/write can never fabricate a phantom empty database file.
        /// </summary>
        internal static ScanContext OpenExistingScanContext(Guid scanId, bool readOnly = false)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            if (!File.Exists(dbPath))
                throw new AssessmentStorageUnavailableException(
                    $"Assessment database '{dbPath}' was not found.",
                    dbPath);

            DbContextOptionsBuilder<ScanContext> builder = new DbContextOptionsBuilder<ScanContext>()
                .UseSqlite(
                    new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    {
                        DataSource = dbPath,
                        Mode = readOnly
                            ? Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly
                            : Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite,
                        Pooling = false,
                        DefaultTimeout = 30,
                    }.ToString(),
                    o => o.MigrationsAssembly(typeof(ScanContext).Assembly.FullName));
            if (readOnly)
                ReadOptionsInterceptorForTesting?.Invoke(builder);
            ScanOptionsInterceptorForTesting?.Invoke(scanId, builder);

            ScanContext db = new(builder.Options);
            if (readOnly)
            {
                db.ChangeTracker.AutoDetectChangesEnabled = false;
                db.ChangeTracker.LazyLoadingEnabled = false;
                db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            }

            return db;
        }

        /// <summary>Persists the queued assessment, fixed options and site scope before native scanner execution.</summary>
        internal async Task LaunchNewScanAsync(Guid scanId, StartRequest start, List<string> siteCollectionList)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            SqliteDatabaseCoordinator.MarkLegacyDatabaseActive(dbPath);
            try
            {
                // Serialize initial schema migration + atomic launch transaction on the shared assessment-path writer
                // gate so concurrent ListAsync/EnsureDatabaseAsync cannot race EF Core MigrateAsync() on creation.
                await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                    dbPath,
                    async () =>
                    {
                        using ScanContext dbContext = new(scanId);
                        await dbContext.Database.MigrateAsync();
                        await SqliteDatabaseCoordinator.ApplyWriterJournalSizeLimitAsync(dbContext);
                        AfterLaunchMigrateForTesting?.Invoke();

                        await using var tx = await dbContext.Database.BeginTransactionAsync();

                        dbContext.Scans.Add(
                            new Scan
                            {
                                ScanId = scanId,
                                StartDate = DateTime.Now,
                                Version = VersionManager.GetCurrentVersion(),
                                Status = ScanStatus.Queued,
                                PreScanStatus = SiteWebStatus.Queued,
                                PostScanStatus = SiteWebStatus.Queued,
                                CLIMode = start.Mode,
                                CLIEnvironment = start.Environment,
                                CLITenant = start.Tenant,
                                CLISiteList = start.SitesList,
                                CLISiteFile = start.SitesFile,
                                CLIAuthMode = start.AuthMode,
                                CLIApplicationId = start.ApplicationId,
                                CLITenantId = start.TenantId,
                                CLICertPath = start.CertPath,
                                CLICertFile = start.CertFile,
                                CLICertFilePassword =
                                    !string.IsNullOrEmpty(start.CertPassword)
                                        ? passwordProtector.Protect(start.CertPassword)
                                        : start.CertPassword,
                                CLIThreads = start.Threads,
                            });

                        await AddHistoryRecordAsync(
                            dbContext,
                            scanId,
                            Constants.EventAssessmentStatusChange,
                            DateTime.Now,
                            $"Set to {ScanStatus.Queued}");
                        await AddHistoryRecordAsync(
                            dbContext,
                            scanId,
                            Constants.EventPreAssessmentStatusChange,
                            DateTime.Now,
                            $"Set to {SiteWebStatus.Queued}");

                        if (start.Properties.Count > 0)
                        {
                            foreach (PropertyRequest property in start.Properties)
                            {
                                dbContext.Properties.Add(
                                    new Property
                                    {
                                        ScanId = scanId,
                                        Name = property.Property,
                                        Type = property.Type,
                                        Value = property.Value
                                    });
                            }
                        }

                        await dbContext.SaveChangesAsync();

                        const int siteBatchSize = 500;
                        for (int i = 0; i < siteCollectionList.Count; i += siteBatchSize)
                        {
                            int count = Math.Min(siteBatchSize, siteCollectionList.Count - i);
                            List<SiteCollection> batch = new(count);
                            for (int j = 0; j < count; j++)
                            {
                                batch.Add(new SiteCollection
                                {
                                    ScanId = scanId,
                                    SiteUrl = siteCollectionList[i + j],
                                    Status = SiteWebStatus.Queued,
                                });
                            }

                            dbContext.SiteCollections.AddRange(batch);
                            await dbContext.SaveChangesAsync();
                            dbContext.ChangeTracker.Clear();
                        }

                        await tx.CommitAsync();
                    });
            }
            catch
            {
                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(dbPath);
                throw;
            }
        }

        internal async Task<ScanStatus> EndScanAsync(Guid scanId)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            bool incompleteMarkerDetected = false;
            await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    var scan = await dbContext.Scans.FirstOrDefaultAsync(p => p.ScanId == scanId);
                    if (scan != null)
                    {
                        bool hasIncompleteMarker = await dbContext.Properties.AsNoTracking()
                            .AnyAsync(p => p.ScanId == scanId && p.Name == ClassicPostScanInProgressProperty);
                        bool hasFailedClassicPostScan =
                            string.Equals(scan.CLIMode, Mode.Classic.ToString(), StringComparison.OrdinalIgnoreCase) &&
                            (scan.PostScanStatus is SiteWebStatus.Failed or SiteWebStatus.Running ||
                             await dbContext.SiteCollections.AsNoTracking().AnyAsync(
                                 s => s.ScanId == scanId &&
                                      (s.Status == SiteWebStatus.Queued || s.Status == SiteWebStatus.Running)) ||
                             await dbContext.Webs.AsNoTracking().AnyAsync(
                                 w => w.ScanId == scanId &&
                                      (w.Status == SiteWebStatus.Queued || w.Status == SiteWebStatus.Running)));
                        if (hasIncompleteMarker || hasFailedClassicPostScan)
                        {
                            incompleteMarkerDetected = true;
                            if (scan.Status != ScanStatus.Terminated)
                            {
                                await AddHistoryRecordAsync(
                                    dbContext,
                                    scanId,
                                    Constants.EventAssessmentStatusChange,
                                    DateTime.Now,
                                    $"From {scan.Status} to {ScanStatus.Terminated} (incomplete Classic post-scan summary rebuild)");
                                scan.Status = ScanStatus.Terminated;
                            }

                            scan.EndDate = DateTime.Now;
                            await dbContext.SaveChangesAsync();
                            await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(dbContext, dbPath, force: true);
                            return;
                        }

                        if (scan.Status != ScanStatus.Finished)
                        {
                            await AddHistoryRecordAsync(
                                dbContext,
                                scanId,
                                Constants.EventAssessmentStatusChange,
                                DateTime.Now,
                                $"From {scan.Status} to {ScanStatus.Finished}");
                            scan.Status = ScanStatus.Finished;
                        }

                        scan.EndDate = DateTime.Now;

                        await dbContext.SaveChangesAsync();
                        Log.Information("Database updates pushed in EndScanAsync for assessment {ScanId}", scanId);

                        await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(dbContext, dbPath, force: true);
                    }
                    else
                    {
                        Log.Error("No assessment row for assessment {ScanId} found to update", scanId);
                        throw new Exception($"No assessment row for assessment {scanId} found to update");
                    }
                });
            SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(dbPath);
            if (incompleteMarkerDetected)
            {
                Log.Error(
                    "Refused to mark assessment {ScanId} Finished in EndScanAsync because Classic post-scan summary rebuild is incomplete or failed; persisted Terminated so it remains restartable without stalling subsequent assessments",
                    scanId);
                return ScanStatus.Terminated;
            }

            return ScanStatus.Finished;
        }

        internal async Task<ScanStatus> SetScanStatusAsync(Guid scanId, ScanStatus scanStatus)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            bool incompleteMarkerDetected = false;
            ScanStatus persistedStatus = scanStatus;
            await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    var scan = await dbContext.Scans.FirstOrDefaultAsync(p => p.ScanId == scanId);
                    if (scan != null)
                    {
                        if (scanStatus == ScanStatus.Running &&
                            scan.Status is ScanStatus.Pausing or ScanStatus.Paused or ScanStatus.Terminated or ScanStatus.Finished)
                        {
                            persistedStatus = scan.Status;
                            return;
                        }

                        if (scanStatus == ScanStatus.Terminated && scan.Status == ScanStatus.Finished)
                        {
                            persistedStatus = scan.Status;
                            return;
                        }

                        bool hasFailedClassicPostScan =
                            string.Equals(scan.CLIMode, Mode.Classic.ToString(), StringComparison.OrdinalIgnoreCase) &&
                            (scan.PostScanStatus is SiteWebStatus.Failed or SiteWebStatus.Running ||
                             (scanStatus == ScanStatus.Finished &&
                              (await dbContext.SiteCollections.AsNoTracking().AnyAsync(
                                   s => s.ScanId == scanId &&
                                        (s.Status == SiteWebStatus.Queued || s.Status == SiteWebStatus.Running)) ||
                               await dbContext.Webs.AsNoTracking().AnyAsync(
                                   w => w.ScanId == scanId &&
                                        (w.Status == SiteWebStatus.Queued || w.Status == SiteWebStatus.Running)))));
                        if (scanStatus == ScanStatus.Finished &&
                            (hasFailedClassicPostScan ||
                             await dbContext.Properties.AsNoTracking()
                                .AnyAsync(p => p.ScanId == scanId && p.Name == ClassicPostScanInProgressProperty)))
                        {
                            incompleteMarkerDetected = true;
                            persistedStatus = ScanStatus.Terminated;
                            if (scan.Status != ScanStatus.Terminated)
                            {
                                await AddHistoryRecordAsync(
                                    dbContext,
                                    scanId,
                                    Constants.EventAssessmentStatusChange,
                                    DateTime.Now,
                                    $"From {scan.Status} to {ScanStatus.Terminated} (incomplete Classic post-scan summary rebuild)");
                                scan.Status = ScanStatus.Terminated;
                            }

                            scan.EndDate = DateTime.Now;
                            await dbContext.SaveChangesAsync();
                            await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(dbContext, dbPath, force: true);
                            return;
                        }

                        if (scanStatus is ScanStatus.Queued or ScanStatus.Running or ScanStatus.Pausing)
                            SqliteDatabaseCoordinator.MarkLegacyDatabaseActive(dbPath);

                        Log.Information(
                            "Setting Scan table to status {Status} for assessment {ScanId}",
                            scanStatus,
                            scanId);
                        if (scan.Status != scanStatus)
                        {
                            await AddHistoryRecordAsync(
                                dbContext,
                                scanId,
                                Constants.EventAssessmentStatusChange,
                                DateTime.Now,
                                $"From {scan.Status} to {scanStatus}");
                            scan.Status = scanStatus;
                        }

                        // Consider a scan marked as Finished, Paused or Terminate to have an end date set
                        if (scanStatus != ScanStatus.Running && scanStatus != ScanStatus.Queued &&
                            scanStatus != ScanStatus.Pausing)
                        {
                            scan.EndDate = DateTime.Now;
                        }

                        await dbContext.SaveChangesAsync();
                        persistedStatus = scan.Status;
                        Log.Information("Database updates pushed in SetScanStatusAsync for assessment {ScanId}", scanId);

                        // Best-effort WAL checkpoint so maintenance faults after durable status commit never kill
                        // the completion monitor or skip active-database cleanup.
                        await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(dbContext, dbPath, force: true);
                    }
                    else
                    {
                        Log.Error("No assessment row for assessment {ScanId} found to update", scanId);
                        throw new Exception($"No assessment row for assessment {scanId} found to update");
                    }
                });
            if (persistedStatus is ScanStatus.Finished or ScanStatus.Paused or ScanStatus.Terminated)
                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(dbPath);
            if (incompleteMarkerDetected)
            {
                Log.Error(
                    "Refused to set assessment {ScanId} status to Finished because Classic post-scan summary rebuild is incomplete or failed; persisted Terminated so it remains restartable without stalling subsequent assessments",
                    scanId);
            }

            return persistedStatus;
        }

        internal async Task SetPreScanStatusAsync(Guid scanId, SiteWebStatus preScanStatus)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    var scan = await dbContext.Scans.FirstOrDefaultAsync(p => p.ScanId == scanId);
                    if (scan != null)
                    {
                        Log.Information(
                            "Setting Scan table to preassessmentstatus {Status} for assessment {ScanId}",
                            preScanStatus,
                            scanId);
                        if (scan.PreScanStatus != preScanStatus)
                        {
                            await AddHistoryRecordAsync(
                                dbContext,
                                scanId,
                                Constants.EventPreAssessmentStatusChange,
                                DateTime.Now,
                                $"From {scan.PreScanStatus} to {preScanStatus}");
                            scan.PreScanStatus = preScanStatus;
                        }

                        await dbContext.SaveChangesAsync();
                        Log.Information("Database updates pushed in SetPreScanStatusAsync for assessment {ScanId}", scanId);
                    }
                    else
                    {
                        Log.Error("No assessment row for assessment {ScanId} found to update", scanId);
                        throw new Exception($"No assessment row for assessment {scanId} found to update");
                    }
                });
        }

        internal async Task SetPostScanStatusAsync(Guid scanId, SiteWebStatus postScanStatus)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    var scan = await dbContext.Scans.FirstOrDefaultAsync(p => p.ScanId == scanId);
                    if (scan != null)
                    {
                        Log.Information(
                            "Setting Scan table to postassessmentstatus {Status} for assessment {ScanId}",
                            postScanStatus,
                            scanId);
                        if (scan.PostScanStatus != postScanStatus)
                        {
                            await AddHistoryRecordAsync(
                                dbContext,
                                scanId,
                                Constants.EventPostAssessmentStatusChange,
                                DateTime.Now,
                                $"From {scan.PostScanStatus} to {postScanStatus}");
                            scan.PostScanStatus = postScanStatus;
                        }

                        await dbContext.SaveChangesAsync();
                        Log.Information(
                            "Database updates pushed in SetPostScanStatusAsync for assessment {ScanId}",
                            scanId);
                    }
                    else
                    {
                        Log.Error("No assessment row for assessment {ScanId} found to update", scanId);
                        throw new Exception($"No assessment row for assessment {scanId} found to update");
                    }
                });
        }

        internal async Task<Scan> GetTelemetryScanInformationAsync(Guid scanId)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                dbContext.ChangeTracker.AutoDetectChangesEnabled = false;
                dbContext.ChangeTracker.LazyLoadingEnabled = false;

                var scan = await dbContext.Scans.FirstOrDefaultAsync(p => p.ScanId == scanId);
                if (scan != null)
                {
                    return scan;
                }
                else
                {
                    Log.Error("No assessment row for assessment {ScanId} found ", scanId);
                    throw new Exception($"No assessment row for assessment {scanId} found");
                }
            }
        }

        internal async Task<bool> StartSiteCollectionScanAsync(Guid scanId, string siteCollectionUrl)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            return await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    var scan = await dbContext.Scans.AsNoTracking().FirstOrDefaultAsync(p => p.ScanId == scanId);
                    if (scan == null || scan.Status is not (ScanStatus.Queued or ScanStatus.Running))
                    {
                        Log.Information(
                            "Skipped starting site collection {SiteCollectionUrl} for assessment {ScanId} because persisted status is {Status}",
                            siteCollectionUrl,
                            scanId,
                            scan?.Status.ToString() ?? "Missing");
                        return false;
                    }

                    var siteToUpdate =
                        await dbContext.SiteCollections.FirstOrDefaultAsync(p =>
                            p.ScanId == scanId && p.SiteUrl == siteCollectionUrl);
                    if (siteToUpdate != null)
                    {
                        Log.Information(
                            "Setting SiteCollection table to status Running for assessment {ScanId}, site collection {SiteCollectionUrl}",
                            scanId,
                            siteCollectionUrl);
                        siteToUpdate.Status = SiteWebStatus.Running;
                        siteToUpdate.StartDate = DateTime.Now;

                        await dbContext.SaveChangesAsync();
                        Log.Information(
                            "Database updates pushed in StartSiteCollectionScanAsync for assessment {ScanId}",
                            scanId);
                        return true;
                    }
                    else
                    {
                        Log.Error("No site collection row for {SiteCollectionUrl} found to update", siteCollectionUrl);
                        throw new Exception($"No site collection row for {siteCollectionUrl} found to update");
                    }
                });
        }

        internal async Task<bool> StoreWebsToScanAsync(
            Guid scanId,
            string siteCollectionUrl,
            List<EnumeratedWeb> webs,
            bool isRestart)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            return await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    var scan = await dbContext.Scans.AsNoTracking().FirstOrDefaultAsync(p => p.ScanId == scanId);
                    var site = await dbContext.SiteCollections.AsNoTracking()
                        .FirstOrDefaultAsync(p => p.ScanId == scanId && p.SiteUrl == siteCollectionUrl);
                    if (scan == null ||
                        scan.Status is not (ScanStatus.Queued or ScanStatus.Running) ||
                        site == null ||
                        site.Status != SiteWebStatus.Running)
                    {
                        Log.Information(
                            "Skipped storing webs for site collection {SiteCollectionUrl} in assessment {ScanId} because scan status is {ScanStatus} and site status is {SiteStatus}",
                            siteCollectionUrl,
                            scanId,
                            scan?.Status.ToString() ?? "Missing",
                            site?.Status.ToString() ?? "Missing");
                        return false;
                    }

                    // Not using BulkInsert here as it resulted in a dead lock, the amount of webs typically will
                    // be one or just a few, so there's not much added benefit

                    if (isRestart)
                    {
                        // When restarting a scan the needed webs might already be present, so only store them when needed

                        bool added = false;
                        foreach (var web in webs)
                        {
                            var webRecord = await dbContext.Webs.FirstOrDefaultAsync(p =>
                                p.ScanId == scanId && p.SiteUrl == siteCollectionUrl && p.WebUrl == web.WebUrl);
                            if (webRecord == null)
                            {
                                added = true;
                                dbContext.Webs.Add(
                                    new Web
                                    {
                                        ScanId = scanId,
                                        SiteUrl = siteCollectionUrl,
                                        WebUrl = web.WebUrl,
                                        WebUrlAbsolute =
                                            web.WebUrl != "/" ? $"{siteCollectionUrl}{web.WebUrl}" : siteCollectionUrl,
                                        Template = web.WebTemplate,
                                        Status = SiteWebStatus.Queued
                                    });
                            }
                        }

                        if (added)
                        {
                            await dbContext.SaveChangesAsync();
                            Log.Information(
                                "Database updates pushed in StoreWebsToScanAsync for assessment {ScanId}",
                                scanId);
                        }
                    }
                    else
                    {
                        foreach (var web in webs)
                        {
                            dbContext.Webs.Add(
                                new Web
                                {
                                    ScanId = scanId,
                                    SiteUrl = siteCollectionUrl,
                                    WebUrlAbsolute =
                                        web.WebUrl != "/" ? $"{siteCollectionUrl}{web.WebUrl}" : siteCollectionUrl,
                                    WebUrl = web.WebUrl,
                                    Template = web.WebTemplate,
                                    Status = SiteWebStatus.Queued
                                });
                        }

                        await dbContext.SaveChangesAsync();
                        Log.Information("Database updates pushed in StoreWebsToScanAsync for assessment {ScanId}", scanId);
                    }

                    return true;
                });
        }

        internal async Task StartWebScanAsync(Guid scanId, string siteCollectionUrl, string webUrl)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                var webToUpdate = await dbContext.Webs.FirstOrDefaultAsync(p =>
                    p.ScanId == scanId && p.SiteUrl == siteCollectionUrl && p.WebUrl == webUrl);
                if (webToUpdate != null)
                {
                    Log.Information(
                        "Setting Web table to status Running for assessment {ScanId}, web {SiteCollectionUrl}{WebUrl}",
                        scanId,
                        siteCollectionUrl,
                        webUrl);
                    webToUpdate.Status = SiteWebStatus.Running;
                    webToUpdate.StartDate = DateTime.Now;

                    await dbContext.SaveChangesAsync();
                    Log.Information("Database updates pushed in StartWebScanAsync for assessment {ScanId}", scanId);
                }
                else
                {
                    Log.Error("No web row for {SiteCollectionUrl}{WebUrl} found to update", siteCollectionUrl, webUrl);
                    throw new Exception($"No web row for {siteCollectionUrl}{webUrl} found to update");
                }
            }
        }

        internal async Task<bool> EndSiteCollectionScanAsync(Guid scanId, string siteCollectionUrl)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            return await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    var scan = await dbContext.Scans.AsNoTracking().FirstOrDefaultAsync(p => p.ScanId == scanId);
                    if (scan == null || scan.Status is not (ScanStatus.Queued or ScanStatus.Running or ScanStatus.Pausing))
                    {
                        Log.Information(
                            "Skipped ending site collection {SiteCollectionUrl} for assessment {ScanId} because persisted scan status is {Status}",
                            siteCollectionUrl,
                            scanId,
                            scan?.Status.ToString() ?? "Missing");
                        return false;
                    }

                    var siteToUpdate =
                        await dbContext.SiteCollections.FirstOrDefaultAsync(p =>
                            p.ScanId == scanId && p.SiteUrl == siteCollectionUrl);
                    if (siteToUpdate != null)
                    {
                        if (siteToUpdate.Status != SiteWebStatus.Running)
                        {
                            return false;
                        }

                        var failedWeb = await dbContext.Webs.FirstOrDefaultAsync(p =>
                            p.ScanId == scanId && p.SiteUrl == siteCollectionUrl && p.Status == SiteWebStatus.Failed);

                        Log.Information(
                            "Setting SiteCollection table to status {Status} for assessment {ScanId}, site collection {SiteCollectionUrl}",
                            failedWeb != null ? SiteWebStatus.Failed : SiteWebStatus.Finished,
                            scanId,
                            siteCollectionUrl);

                        siteToUpdate.Status = failedWeb != null ? SiteWebStatus.Failed : SiteWebStatus.Finished;
                        siteToUpdate.EndDate = DateTime.Now;
                        siteToUpdate.ScanDuration = (siteToUpdate.EndDate - siteToUpdate.StartDate).Seconds;

                        await dbContext.SaveChangesAsync();
                        Log.Information(
                            "Database updates pushed in EndSiteCollectionScanAsync for assessment {ScanId}",
                            scanId);
                        return true;
                    }
                    else
                    {
                        Log.Error(
                            "No site collection row for {SiteCollectionUrl} found to update in assessment {ScanId}",
                            siteCollectionUrl,
                            scanId);
                        throw new Exception($"No site collection row for {siteCollectionUrl} found to update");
                    }
                });
        }

        internal async Task<bool> EndSiteCollectionScanWithErrorAsync(Guid scanId, string siteCollectionUrl, Exception ex)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            return await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    var scan = await dbContext.Scans.AsNoTracking().FirstOrDefaultAsync(p => p.ScanId == scanId);
                    if (scan == null || scan.Status is not (ScanStatus.Queued or ScanStatus.Running or ScanStatus.Pausing))
                    {
                        Log.Information(
                            "Skipped marking site collection {SiteCollectionUrl} Failed for assessment {ScanId} because persisted scan status is {Status}",
                            siteCollectionUrl,
                            scanId,
                            scan?.Status.ToString() ?? "Missing");
                        return false;
                    }

                    var siteToUpdate =
                        await dbContext.SiteCollections.FirstOrDefaultAsync(p =>
                            p.ScanId == scanId && p.SiteUrl == siteCollectionUrl);
                    if (siteToUpdate != null)
                    {
                        if (siteToUpdate.Status is not (SiteWebStatus.Running or SiteWebStatus.Queued))
                        {
                            return false;
                        }

                        siteToUpdate.Status = SiteWebStatus.Failed;
                        siteToUpdate.EndDate = DateTime.Now;
                        siteToUpdate.ScanDuration = (siteToUpdate.EndDate - siteToUpdate.StartDate).Seconds;
                        siteToUpdate.Error = GetMessageFromException(ex);
                        siteToUpdate.StackTrace = (ex != null && ex.StackTrace != null) ? ex.StackTrace : null;

                        Log.Information(
                            "Setting SiteCollections table to status Failed for assessment {ScanId}, web {SiteCollectionUrl}",
                            scanId,
                            siteCollectionUrl);

                        await dbContext.SaveChangesAsync();
                        Log.Information(
                            "Database updates pushed in EndSiteCollectionScanWithErrorAsync for assessment {ScanId}",
                            scanId);
                        return true;
                    }
                    else
                    {
                        Log.Error(
                            "No site collection row for {SiteCollectionUrl} found to update in assessment {ScanId}",
                            siteCollectionUrl,
                            scanId);
                        throw new Exception($"No site collection row for {siteCollectionUrl} found to update");
                    }
                });
        }

        internal async Task EndWebScanAsync(Guid scanId, string siteCollectionUrl, string webUrl)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                var webToUpdate = await dbContext.Webs.FirstOrDefaultAsync(p =>
                    p.ScanId == scanId && p.SiteUrl == siteCollectionUrl && p.WebUrl == webUrl);
                if (webToUpdate != null)
                {
                    webToUpdate.Status = SiteWebStatus.Finished;
                    webToUpdate.EndDate = DateTime.Now;
                    webToUpdate.ScanDuration = (webToUpdate.EndDate - webToUpdate.StartDate).Seconds;

                    Log.Information(
                        "Setting Web table to status Finished for assessment {ScanId}, web {SiteCollectionUrl}{WebUrl}",
                        scanId,
                        siteCollectionUrl,
                        webUrl);

                    await dbContext.SaveChangesAsync();
                    Log.Information("Database updates pushed in EndWebScanAsync for assessment {ScanId}", scanId);
                }
                else
                {
                    Log.Error("No web row for {SiteCollectionUrl}{WebUrl} found to update", siteCollectionUrl, webUrl);
                    throw new Exception($"No web row for {siteCollectionUrl}{webUrl} found to update");
                }
            }
        }

        internal async Task EndWebScanWithErrorAsync(Guid scanId, string siteCollectionUrl, string webUrl, Exception ex)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                var webToUpdate = await dbContext.Webs.FirstOrDefaultAsync(p =>
                    p.ScanId == scanId && p.SiteUrl == siteCollectionUrl && p.WebUrl == webUrl);
                if (webToUpdate != null)
                {
                    webToUpdate.Status = SiteWebStatus.Failed;
                    webToUpdate.EndDate = DateTime.Now;
                    webToUpdate.ScanDuration = (webToUpdate.EndDate - webToUpdate.StartDate).Seconds;
                    webToUpdate.Error = GetMessageFromException(ex);
                    webToUpdate.StackTrace = (ex != null && ex.StackTrace != null) ? ex.StackTrace : null;

                    Log.Information(
                        "Setting Web table to status Failed for assessment {ScanId}, web {SiteCollectionUrl}{WebUrl}",
                        scanId,
                        siteCollectionUrl,
                        webUrl);

                    await dbContext.SaveChangesAsync();
                    Log.Information(
                        "Database updates pushed in EndWebScanWithErrorAsync for assessment {ScanId}",
                        scanId);
                }
                else
                {
                    Log.Error("No web row for {SiteCollectionUrl}{WebUrl} found to update", siteCollectionUrl, webUrl);
                    throw new Exception($"No web row for {siteCollectionUrl}{webUrl} found to update");
                }
            }
        }

        internal async Task<bool> HasRunningWebScansAsync(Guid scanId)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                dbContext.ChangeTracker.AutoDetectChangesEnabled = false;

                foreach (var site in await dbContext.SiteCollections.Where(p => p.Status == SiteWebStatus.Running)
                             .ToListAsync())
                {
                    var runningWeb = await dbContext.Webs.FirstOrDefaultAsync(p =>
                        p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.Status == SiteWebStatus.Running);
                    if (runningWeb != null)
                    {
                        Log.Information(
                            "Running web found {SiteCollectionUrl}{WebUrl} for assessment {ScanId}",
                            site.SiteUrl,
                            runningWeb.WebUrl,
                            scanId);
                        return true;
                    }
                }

                return false;
            }
        }

        internal async Task<bool> SiteCollectionWasCompletelyHandledAsync(Guid scanId, string siteCollectionUrl)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                dbContext.ChangeTracker.AutoDetectChangesEnabled = false;

                var pendingWeb = await dbContext.Webs.FirstOrDefaultAsync(p =>
                    p.ScanId == scanId && p.SiteUrl == siteCollectionUrl && p.Status == SiteWebStatus.Queued);
                if (pendingWeb == null)
                {
                    Log.Information(
                        "Site collection {SiteCollectionUrl} was completely done in assessment {ScanId}",
                        siteCollectionUrl,
                        scanId);
                    return true;
                }

                return false;
            }
        }

        internal async Task ConsolidatedScanToEnableRestartAsync(Guid scanId)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                Log.Information("Starting to consolidate assessment {ScanId} at database level", scanId);

                // Sites and webs in "running" state are reset to "queued"
                foreach (var site in await dbContext.SiteCollections.Where(p => p.Status == SiteWebStatus.Running)
                             .ToListAsync())
                {
                    site.Status = SiteWebStatus.Queued;
                    site.StartDate = DateTime.MinValue;

                    Log.Information(
                        "Consolidating assessment {ScanId}, site collection {SiteCollection}",
                        scanId,
                        site.SiteUrl);

                    foreach (var web in await dbContext.Webs.Where(p =>
                                     p.ScanId == scanId && p.SiteUrl == site.SiteUrl &&
                                     p.Status == SiteWebStatus.Running)
                                 .ToListAsync())
                    {
                        web.Status = SiteWebStatus.Queued;
                        web.StartDate = DateTime.MinValue;

                        Log.Information(
                            "Consolidating assessment {ScanId}, web {SiteCollection}{Web}",
                            scanId,
                            site.SiteUrl,
                            web.WebUrl);

                        // All data collected as part of a running web scan is dropped as the web scan will run again when restarted
                        await DropIncompleteWebScanDataAsync(scanId, dbContext, site, web);
                    }
                }

                // Sites and webs having an error due to "task cancellation" should be retried on a restart. This typically happens
                // when a scan was paused and pausing took to long so the cancellationtoken was "cancelled" resulting in exceptions
                // being thrown
                foreach (var site in await dbContext.SiteCollections.Where(p => p.Status == SiteWebStatus.Failed)
                             .ToListAsync())
                {
                    if (!string.IsNullOrEmpty(site.Error) && site.Error.Contains(
                            "A task was canceled",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        site.Status = SiteWebStatus.Queued;
                        site.StartDate = DateTime.MinValue;

                        Log.Information(
                            "Consolidating assessment {ScanId}, site collection {SiteCollection} which was errored due to 'A task was cancelled'",
                            scanId,
                            site.SiteUrl);

                        // Reset the running/failed webs so we can retry them
                        foreach (var web in await dbContext.Webs.Where(p =>
                                         p.ScanId == scanId && p.SiteUrl == site.SiteUrl &&
                                         (p.Status == SiteWebStatus.Running || p.Status == SiteWebStatus.Failed))
                                     .ToListAsync())
                        {
                            web.Status = SiteWebStatus.Queued;
                            web.StartDate = DateTime.MinValue;

                            Log.Information(
                                "Consolidating assessment {ScanId}, web {SiteCollection}{Web} which was errored due to 'A task was cancelled'",
                                scanId,
                                site.SiteUrl,
                                web.WebUrl);

                            // All data collected as part of a running web scan is dropped as the web scan will run again when restarted
                            await DropIncompleteWebScanDataAsync(scanId, dbContext, site, web);
                        }
                    }
                }

                // Persist all the changes
                await dbContext.SaveChangesAsync();
                Log.Information(
                    "Database updates pushed in ConsolidatedScanToEnableRestartAsync for assessment {ScanId}",
                    scanId);


                Log.Information("Consolidating assessment {ScanId} at database level is done", scanId);
            }
        }

        private async Task DropIncompleteWebScanDataAsync(
            Guid scanId,
            ScanContext dbContext,
            SiteCollection site,
            Web web)
        {
            // PER SCAN COMPONENT: For each scan component implement here the method to drop incomplete web scan results
            await DropSyntexIncompleteWebScanDataAsync(scanId, dbContext, site, web);
            await DropWorkflowIncompleteWebScanDataAsync(scanId, dbContext, site, web);
            await DropClassicIncompleteWebScanDataAsync(scanId, dbContext, site, web);
            await DropInfoPathIncompleteWebScanDataAsync(scanId, dbContext, site, web);
            await DropAddInIncompleteWebScanDataAsync(scanId, dbContext, site, web);
            await DropAlertsIncompleteWebScanDataAsync(scanId, dbContext, site, web);
#if DEBUG
            await DropTestIncompleteWebScanDataAsync(scanId, dbContext, site, web);
#endif
        }

        internal async Task<StartRequest> RestartScanAsync(Guid scanId)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            if (!File.Exists(dbPath))
                throw new AssessmentStorageUnavailableException($"Assessment database '{dbPath}' was not found for restart.", dbPath);
            SqliteDatabaseCoordinator.MarkLegacyDatabaseActive(dbPath);
            try
            {
                StartRequest start;
                string encryptedPassword;
                bool isClassicZeroQueuedSites = false;
                bool hasClassicQueuedSites = true;
                bool hasClassicRunningSites = false;
                bool hasOrphanedClassicPendingWebs = false;
                bool needsClassicPostScanReplay = false;
                string firstSiteUrl = "";

                // Settle any Queued/Running Classic site whose persisted Web catalog is already nonempty and 100%
                // terminal (Finished/Failed) BEFORE determining queued work so restart never re-enumerates completed
                // Webs into duplicate ClassicLists/component rows.
                bool isClassicMode;
                using (var probeDb = OpenExistingScanContext(scanId, readOnly: true))
                {
                    var probeScan = await probeDb.Scans.AsNoTracking().FirstOrDefaultAsync(p => p.ScanId == scanId);
                    if (probeScan == null)
                    {
                        Log.Error("No assessment row for assessment {ScanId} found to update", scanId);
                        throw new Exception($"No assessment row for assessment {scanId} found to update");
                    }

                    isClassicMode = string.Equals(probeScan.CLIMode, Mode.Classic.ToString(), StringComparison.OrdinalIgnoreCase);
                }

                if (isClassicMode)
                {
                    // Settle any Queued/Running Classic site whose persisted Web catalog is nonempty and 100% terminal
                    // (Finished/Failed) using ONE set-based SQL probe/UPDATE (O(1) RAM, O(1) SQL statements instead of
                    // N+1 per-site queries across 10,000+ queued sites).
                    int queuedCode = (int)SiteWebStatus.Queued;
                    int runningCode = (int)SiteWebStatus.Running;
                    int finishedCode = (int)SiteWebStatus.Finished;
                    int failedCode = (int)SiteWebStatus.Failed;
                    bool hasReconcilableSites;
                    using (var checkDb = OpenExistingScanContext(scanId, readOnly: true))
                    {
                        hasReconcilableSites = await (
                            from s in checkDb.SiteCollections.AsNoTracking()
                            where s.ScanId == scanId &&
                                  (s.Status == SiteWebStatus.Queued || s.Status == SiteWebStatus.Running) &&
                                  checkDb.Webs.Any(w => w.ScanId == s.ScanId && w.SiteUrl == s.SiteUrl) &&
                                  !checkDb.Webs.Any(w => w.ScanId == s.ScanId && w.SiteUrl == s.SiteUrl &&
                                                         w.Status != SiteWebStatus.Finished && w.Status != SiteWebStatus.Failed)
                            select s.SiteUrl).AnyAsync();
                    }

                    if (hasReconcilableSites)
                    {
                        using (await SqliteDatabaseCoordinator.EnterCompatibilityWriteAsync(dbPath, CancellationToken.None))
                        {
                            await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                                dbPath,
                                async () =>
                                {
                                    using var reconcileDb = OpenExistingScanContext(scanId);
                                    await reconcileDb.Database.ExecuteSqlRawAsync(
                                        """
                                        UPDATE "SiteCollections"
                                        SET "Status" = CASE
                                            WHEN EXISTS (
                                                SELECT 1 FROM "Webs" w
                                                WHERE w."ScanId" = "SiteCollections"."ScanId"
                                                  AND w."SiteUrl" = "SiteCollections"."SiteUrl"
                                                  AND w."Status" = {3}
                                            ) THEN {3}
                                            ELSE {2}
                                        END
                                        WHERE "ScanId" = {0}
                                          AND "Status" IN ({1}, {4})
                                          AND EXISTS (
                                              SELECT 1 FROM "Webs" w
                                              WHERE w."ScanId" = "SiteCollections"."ScanId"
                                                AND w."SiteUrl" = "SiteCollections"."SiteUrl"
                                          )
                                          AND NOT EXISTS (
                                              SELECT 1 FROM "Webs" w
                                              WHERE w."ScanId" = "SiteCollections"."ScanId"
                                                AND w."SiteUrl" = "SiteCollections"."SiteUrl"
                                                AND w."Status" NOT IN ({2}, {3})
                                          );
                                        """,
                                        scanId,
                                        queuedCode,
                                        finishedCode,
                                        failedCode,
                                        runningCode);
                                });
                        }
                    }
                }

                using (var dbContext = OpenExistingScanContext(scanId, readOnly: true))
                {
                    var scan = await dbContext.Scans.AsNoTracking().FirstOrDefaultAsync(p => p.ScanId == scanId);
                    if (scan == null)
                    {
                        Log.Error("No assessment row for assessment {ScanId} found to update", scanId);
                        throw new Exception($"No assessment row for assessment {scanId} found to update");
                    }

                    // Inspect restart requirements BEFORE decrypting saved credentials or mutating status to Queued so
                    // offline post-scan recovery never requires original DataProtection keys and credential decryption
                    // failures never leave a Terminated/Paused assessment stranded in Queued.
                    encryptedPassword = scan.CLICertFilePassword;
                    start = new()
                    {
                        Mode = scan.CLIMode.ToString(),
                        AuthMode = scan.CLIAuthMode.ToString(),
                        Tenant = scan.CLITenant,
                        ApplicationId = scan.CLIApplicationId,
                        TenantId = scan.CLITenantId,
                        Environment = scan.CLIEnvironment,
                        CertPath = scan.CLICertPath,
                        CertFile = scan.CLICertFile,
                        Threads = scan.CLIThreads
                    };

                    List<Property> properties = await dbContext.Properties.AsNoTracking()
                        .Where(p => p.ScanId == scanId)
                        .ToListAsync();
                    bool hasIncompletePostScan = false;
                    foreach (var property in properties)
                    {
                        if (property.Name == ClassicPostScanInProgressProperty)
                            hasIncompletePostScan = true;
                        start.Properties.Add(
                            new PropertyRequest
                            {
                                Property = property.Name, Type = property.Type, Value = property.Value
                            });
                    }

                    if (isClassicMode)
                    {
                        bool hasAnySites = await dbContext.SiteCollections.AsNoTracking()
                            .AnyAsync(p => p.ScanId == scanId);
                        hasClassicQueuedSites = hasAnySites && await dbContext.SiteCollections.AsNoTracking()
                            .AnyAsync(p => p.ScanId == scanId && p.Status == SiteWebStatus.Queued);
                        hasClassicRunningSites = hasAnySites && await dbContext.SiteCollections.AsNoTracking()
                            .AnyAsync(p => p.ScanId == scanId && p.Status == SiteWebStatus.Running);
                        bool hasActiveSites = hasAnySites && await dbContext.SiteCollections.AsNoTracking()
                            .AnyAsync(p => p.ScanId == scanId &&
                                           p.Status != SiteWebStatus.Finished &&
                                           p.Status != SiteWebStatus.Failed);
                        bool hasPendingWebs = await dbContext.Webs.AsNoTracking()
                            .AnyAsync(w => w.ScanId == scanId &&
                                           (w.Status == SiteWebStatus.Queued || w.Status == SiteWebStatus.Running));
                        hasOrphanedClassicPendingWebs = hasPendingWebs && await (
                            from w in dbContext.Webs.AsNoTracking()
                            join s in dbContext.SiteCollections.AsNoTracking()
                                on new { w.ScanId, w.SiteUrl } equals new { s.ScanId, s.SiteUrl } into sg
                            from s in sg.DefaultIfEmpty()
                            where w.ScanId == scanId &&
                                  (w.Status == SiteWebStatus.Running ||
                                   (w.Status == SiteWebStatus.Queued && (s == null || s.Status != SiteWebStatus.Queued)))
                            select w.WebUrl).AnyAsync();
                        // Allow offline post-scan replay ONLY when zero persisted child Webs remain Queued/Running AND:
                        // (1) the persisted site set is nonempty and 100% terminal (Finished or Failed — LaunchNewScanAsync
                        //     creates all sites Queued, so 100% terminal proves site scanning completed even if an earlier
                        //     pre-scan interruption left PreScanStatus == Queued), OR
                        // (2) PreScanStatus == Finished for an authoritative empty selection (0 sites).
                        bool hasAuthoritativeCompletedSites =
                            !hasPendingWebs &&
                            ((hasAnySites && !hasActiveSites) ||
                             (!hasAnySites && scan.PreScanStatus == SiteWebStatus.Finished));
                        if (hasAuthoritativeCompletedSites)
                        {
                            isClassicZeroQueuedSites = true;
                            needsClassicPostScanReplay = hasIncompletePostScan || scan.PostScanStatus != SiteWebStatus.Finished;
                            firstSiteUrl = await dbContext.SiteCollections.AsNoTracking()
                                .Where(p => p.ScanId == scanId)
                                .OrderBy(p => p.SiteUrl)
                                .Select(p => p.SiteUrl)
                                .FirstOrDefaultAsync() ?? "";
                        }
                    }
                }

                // When an interrupted retained Classic scan finished all sites before crashing mid-post-scan (with or
                // without ClassicPostScanInProgress still present), replay local bounded summary rebuild offline and
                // settle Finished without decrypting credentials or leaving the scan stuck in Queued.
                if (isClassicZeroQueuedSites &&
                    OptionsBase.FromScannerInput(start) is ClassicOptions classicOptions &&
                    !classicOptions.CollectsUsageInformation)
                {
                    try
                    {
                        if (needsClassicPostScanReplay)
                        {
                            await SetPostScanStatusAsync(scanId, SiteWebStatus.Running);
                            BeforeOfflineClassicPostScanForTesting?.Invoke();
                            ClassicScanner recoveryScanner = new(
                                null,
                                this,
                                null,
                                scanId,
                                firstSiteUrl,
                                "/",
                                null,
                                classicOptions);
                            await recoveryScanner.PostScanningAsync();
                            await SetPostScanStatusAsync(scanId, SiteWebStatus.Finished);
                        }

                        await EndScanAsync(scanId);
                        return start;
                    }
                    catch
                    {
                        try
                        {
                            if (needsClassicPostScanReplay)
                                await SetPostScanStatusAsync(scanId, SiteWebStatus.Failed);
                            await SetScanStatusAsync(scanId, ScanStatus.Terminated);
                        }
                        catch (Exception cleanupEx)
                        {
                            // Preserve the primary failure (e.g. AssessmentStorageUnavailableException if DB vanished).
                            Log.Warning(
                                cleanupEx,
                                "Could not persist failed/terminated status after offline Classic restart failure for assessment {ScanId}",
                                scanId);
                        }

                        throw;
                    }
                }

                // Never transition a retained Classic assessment to Queued (or leave it marked active) when neither
                // offline post-scan settlement nor any queued site collection work can run, or when residual Running
                // site collections or orphaned pending Web rows exist that restart will not dispatch.
                if (hasClassicRunningSites)
                {
                    throw new InvalidOperationException(
                        $"Cannot restart Classic assessment {scanId}: residual Running site collections exist without completed Web catalogs.");
                }

                if (hasOrphanedClassicPendingWebs)
                {
                    throw new InvalidOperationException(
                        $"Cannot restart Classic assessment {scanId}: pending Web rows belong to site collections that are not queued for restart.");
                }

                if (!hasClassicQueuedSites)
                {
                    throw new InvalidOperationException(
                        $"Cannot restart Classic assessment {scanId}: no queued site collections remain and site scanning did not complete authoritatively.");
                }

                // Online restart path: decrypt saved credentials BEFORE committing Queued so decryption failures keep
                // the original restartable status intact. Acquire the compatibility write lease outside the SQLite
                // writer gate so any in-flight Paused export finishes before Classic scanning resumes writing tables.
                start.CertPassword = !string.IsNullOrEmpty(encryptedPassword)
                    ? passwordProtector.Unprotect(encryptedPassword)
                    : encryptedPassword;

                using (await SqliteDatabaseCoordinator.EnterCompatibilityWriteAsync(dbPath, CancellationToken.None))
                {
                    await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                        dbPath,
                        async () =>
                        {
                            using var dbContext = OpenExistingScanContext(scanId);
                            var scan = await dbContext.Scans.FirstOrDefaultAsync(p => p.ScanId == scanId);
                            if (scan == null)
                            {
                                Log.Error("No assessment row for assessment {ScanId} found to update", scanId);
                                throw new Exception($"No assessment row for assessment {scanId} found to update");
                            }

                            await AddHistoryRecordAsync(
                                dbContext,
                                scanId,
                                Constants.EventAssessmentStatusChange,
                                DateTime.Now,
                                $"From {scan.Status} to {ScanStatus.Queued}");
                            scan.EndDate = DateTime.MinValue;
                            scan.Status = ScanStatus.Queued;
                            if (string.Equals(scan.CLIMode, Mode.Classic.ToString(), StringComparison.OrdinalIgnoreCase) &&
                                scan.PostScanStatus == SiteWebStatus.Finished)
                            {
                                scan.PostScanStatus = SiteWebStatus.Queued;
                            }

                            await dbContext.SaveChangesAsync();
                            await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(dbContext, dbPath, force: false);
                            Log.Information("Database updates pushed in RestartScanAsync for assessment {ScanId}", scanId);
                        });
                }

                return start;
            }
            catch
            {
                SqliteDatabaseCoordinator.MarkLegacyDatabaseInactive(dbPath);
                throw;
            }
        }

        internal async Task<List<string>> SiteCollectionsToRestartScanningAsync(Guid scanId)
        {
            using (var dbContext = OpenExistingScanContext(scanId, readOnly: true))
            {
                dbContext.ChangeTracker.AutoDetectChangesEnabled = false;

                List<string> siteCollections = new();

                foreach (var site in await dbContext.SiteCollections
                             .Where(p => p.ScanId == scanId && p.Status == SiteWebStatus.Queued)
                             .ToListAsync())
                {
                    siteCollections.Add(site.SiteUrl);
                }

                return siteCollections;
            }
        }

        internal async Task<List<EnumeratedWeb>> WebsToRestartScanningAsync(Guid scanId, string siteUrl)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                return await WebsToRestartScanningAsync(dbContext, scanId, siteUrl);
            }
        }

        internal static Task<List<EnumeratedWeb>> WebsToRestartScanningAsync(
            ScanContext dbContext,
            Guid scanId,
            string siteUrl)
        {
            // Preserve the original enumeration's template when rebuilding the existing Web queue.
            // Dropping it makes resumed Classic Web/site summaries differ from an uninterrupted scan.
            return dbContext.Webs.AsNoTracking()
                .Where(web => web.ScanId == scanId && web.SiteUrl == siteUrl && web.Status == SiteWebStatus.Queued)
                .Select(web => new EnumeratedWeb { WebUrl = web.WebUrl, WebTemplate = web.Template })
                .ToListAsync();
        }

        internal async Task StoreCacheResultsAsync(Guid scanId, Dictionary<string, string> cacheData)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                foreach (var data in cacheData)
                {
                    dbContext.Cache.Add(new Cache { ScanId = scanId, Key = data.Key, Value = data.Value, });
                }

                // Persist all the changes
                await dbContext.SaveChangesAsync();
                Log.Information("Database updates pushed in StoreCacheResultsAsync for assessment {ScanId}", scanId);
            }
        }

        internal async Task<Dictionary<string, string>> LoadCacheResultsAsync(Guid scanId)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                dbContext.ChangeTracker.AutoDetectChangesEnabled = false;

                Dictionary<string, string> cacheData = new();

                int count = 0;
                foreach (var cacheEntry in await dbContext.Cache.Where(p => p.ScanId == scanId).ToListAsync())
                {
                    cacheData[cacheEntry.Key] = cacheEntry.Value;
                    count++;
                }

                Log.Information("For assessment {ScanId} {Count} items were loaded from cache", scanId, count);

                return cacheData;
            }
        }

        /// <summary>
        /// Reads the persisted local assessment summary through the shared disk reader.
        /// </summary>
        internal async Task<ScanResultFromDatabase> GetScanResultAsync(Guid scanId) =>
            await ReadScanResultFromDiskAsync(scanId);

        /// <summary>
        /// Reads status, site counters, and pipeline ownership without constructing the online scan engine.
        /// </summary>
        internal static async Task<ScanResultFromDatabase> ReadScanResultFromDiskAsync(Guid scanId)
        {
            try
            {
                string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
                if (!File.Exists(dbPath)) return null;

                await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                    dbPath,
                    async () =>
                    {
                        using ScanContext migDb = OpenExistingScanContext(scanId);
                        await migDb.Database.MigrateAsync();
                        await SqliteDatabaseCoordinator.ApplyWriterJournalSizeLimitAsync(migDb);
                    });

                using (await SqliteDatabaseCoordinator.EnterReadAsync(dbPath, CancellationToken.None))
                using (ScanContext dbContext = OpenExistingScanContext(scanId, readOnly: true))
                {
                    Scan scan = await dbContext.Scans.FirstOrDefaultAsync(p => p.ScanId == scanId);

                    if (scan != null)
                    {
                        int total = 0;
                        int queued = 0;
                        int running = 0;
                        int finished = 0;
                        int failed = 0;

                        foreach (SiteCollection site in await dbContext.SiteCollections.Where(p => p.ScanId == scanId)
                                     .ToListAsync())
                        {
                            switch (site.Status)
                            {
                                case SiteWebStatus.Queued:
                                    total++;
                                    queued++;
                                    break;
                                case SiteWebStatus.Running:
                                    total++;
                                    running++;
                                    break;
                                case SiteWebStatus.Finished:
                                    total++;
                                    finished++;
                                    break;
                                case SiteWebStatus.Failed:
                                    total++;
                                    failed++;
                                    break;
                            }
                        }

                        ScanResultFromDatabase result = new ScanResultFromDatabase(scan.ScanId, scan.Status, total)
                        {
                            Mode = scan.CLIMode,
                            UsesPipeline = await dbContext.PhaseRuns.AnyAsync(x => x.AssessmentId == scanId),
                            SiteCollectionsQueued = queued,
                            SiteCollectionsRunning = running,
                            SiteCollectionsFinished = finished,
                            SiteCollectionsFailed = failed,
                        };

                        result.StartDate = scan.StartDate.ToUniversalTime();
                        result.EndDate = scan.EndDate.ToUniversalTime();

                        return result;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("Could not get results for assessment {ScanId}. Error: {Error}", scanId, ex.Message);
            }

            return null;
        }

        internal async Task CheckPointDatabaseAsync(ScanContext dbContext)
        {
            if (dbContext != null)
            {
                Log.Information("Checkpointing database");
                // Force a SQLite checkpoint to ensure all transactions are checkpointed from the wal file into the
                // the main DB file https://www.sqlite.org/pragma.html#pragma_wal_checkpoint
                await dbContext.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(RESTART);");
            }
        }

        internal async Task AddHistoryRecordAsync(
            ScanContext dbContext,
            Guid scanId,
            string eventName,
            DateTime eventDate,
            string eventMessage)
        {
            await dbContext.History.AddAsync(
                new History { ScanId = scanId, Event = eventName, EventDate = eventDate, Message = eventMessage });
        }

        internal async static Task<ScanContext> GetScanContextForDataExportAsync(Guid scanId)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            if (!File.Exists(dbPath))
                throw new AssessmentStorageUnavailableException(
                    $"Assessment database '{dbPath}' was not found for data export.",
                    dbPath);

            // Serialize first-use export schema upgrade under the assessment writer gate using ReadWrite (never
            // ReadWriteCreate) so a missing/temporarily unavailable DB can never be fabricated as an empty placeholder.
            await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    if (!File.Exists(dbPath))
                        throw new AssessmentStorageUnavailableException(
                            $"Assessment database '{dbPath}' was not found for data export.",
                            dbPath);
                    DbContextOptions<ScanContext> migOptions = new DbContextOptionsBuilder<ScanContext>()
                        .UseSqlite(
                            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                            {
                                DataSource = dbPath,
                                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite,
                                Pooling = false,
                            }.ToString(),
                            o => o.MigrationsAssembly(typeof(ScanContext).Assembly.FullName))
                        .Options;
                    using ScanContext migDb = new(migOptions);
                    await migDb.Database.MigrateAsync();
                    await SqliteDatabaseCoordinator.ApplyWriterJournalSizeLimitAsync(migDb);
                });

            DbContextOptions<ScanContext> exportOptions = new DbContextOptionsBuilder<ScanContext>()
                .UseSqlite(
                    new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    {
                        DataSource = dbPath,
                        Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                        Pooling = false,
                    }.ToString())
                .Options;
            var dbContext = new ScanContext(exportOptions);
            dbContext.ChangeTracker.AutoDetectChangesEnabled = false;
            dbContext.ChangeTracker.LazyLoadingEnabled = false;
            dbContext.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            return dbContext;
        }

        internal static string GetScanDataFolder(Guid scanId)
        {
            return Path.Join(GetScannerFolder(), scanId.ToString());
        }

        internal static string GetScannerFolder()
        {
            return AppDomain.CurrentDomain.BaseDirectory;
        }

        private static string GetMessageFromException(Exception ex)
        {
            string message = ex.Message;

            if (ex is PnPException pnPException)
            {
                message += $": {pnPException.Error}";
            }

            if (ex.InnerException != null)
            {
                message += ex.InnerException.Message;
            }

            return message;
        }

        #region Scanner specific operations

        // PER SCAN COMPONENT: storage methods per scanner

        #region Syntex

        internal async Task StoreSyntexInformationAsync(
            Guid scanId,
            List<SyntexList> syntexLists,
            List<SyntexContentType> syntexContentTypes,
            List<SyntexContentTypeField> syntexContentTypeFields,
            List<SyntexField> syntexFields,
            List<SyntexModelUsage> syntexModelUsage,
            List<SyntexFileType> syntexFileTypes,
            List<SyntexTermSet> syntexTermSets)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                await dbContext.SyntexLists.AddRangeAsync(syntexLists.ToArray());
                await dbContext.SyntexContentTypes.AddRangeAsync(syntexContentTypes.ToArray());
                await dbContext.SyntexContentTypeFields.AddRangeAsync(syntexContentTypeFields.ToArray());
                await dbContext.SyntexFields.AddRangeAsync(syntexFields.ToArray());
                await dbContext.SyntexModelUsage.AddRangeAsync(syntexModelUsage.ToArray());
                await dbContext.SyntexFileTypes.AddRangeAsync(syntexFileTypes.ToArray());
                await dbContext.SyntexTermSets.AddRangeAsync(syntexTermSets.ToArray());

                await dbContext.SaveChangesAsync();
                Log.Information("StoreSyntexInformationAsync succeeded");
            }
        }

        internal async Task<bool> IsContentTypeStoredAsync(Guid scanId, string contentTypeId)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                dbContext.ChangeTracker.AutoDetectChangesEnabled = false;

                var contentType =
                    await dbContext.SyntexContentTypeOverview.FirstOrDefaultAsync(p =>
                        p.ScanId == scanId && p.ContentTypeId == contentTypeId);

                if (contentType != null)
                {
                    return true;
                }
                else
                {
                    return false;
                }
            }
        }

        internal async Task AddToContentTypeSummaryAsync(Guid scanId, SyntexContentTypeSummary syntexContentTypeSummary)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                var contentType = await dbContext.SyntexContentTypeOverview.FirstOrDefaultAsync(p =>
                    p.ScanId == scanId && p.ContentTypeId == syntexContentTypeSummary.ContentTypeId);
                if (contentType == null)
                {
                    await dbContext.SyntexContentTypeOverview.AddAsync(syntexContentTypeSummary);
                    await dbContext.SaveChangesAsync();
                }
            }
        }

        #endregion

        #region Workflow

        internal async Task StoreWorkflowInformationAsync(Guid scanId, List<Workflow> workflowLists)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                await dbContext.Workflows.AddRangeAsync(workflowLists.ToArray());

                await dbContext.SaveChangesAsync();
                Log.Information("StoreWorkflowInformationAsync succeeded");
            }
        }

        #endregion

        #region InfoPath

        internal async Task StoreInfoPathInformationAsync(Guid scanId, List<ClassicInfoPath> infoPathLists)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                await dbContext.ClassicInfoPath.AddRangeAsync(infoPathLists.ToArray());

                await dbContext.SaveChangesAsync();
                Log.Information("StoreInfoPathInformationAsync succeeded");
            }
        }

        #endregion

        #region Classic

        internal async Task StorePageInformationAsync(Guid scanId, List<ClassicPage> pagesLists)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                await StorePageInformationAsync(dbContext, pagesLists);
            }
        }

        // Testable core (in-memory SQLite friendly): bulk insert the (enriched) page rows on the
        // supplied context. Split out from the scanId overload so the persistence of the page-scan
        // enrichment columns can be unit-tested against the shared in-memory ScanContext fixture.
        internal static async Task StorePageInformationAsync(ScanContext dbContext, List<ClassicPage> pagesLists)
        {
            await dbContext.ClassicPages.AddRangeAsync(pagesLists.ToArray());

            await dbContext.SaveChangesAsync();
            Log.Information("StorePageInformationAsync succeeded");
        }

        internal async Task StorePageWebPartsAsync(Guid scanId, List<ClassicPageWebPart> pageWebPartsList)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                await StorePageWebPartsAsync(dbContext, pageWebPartsList);
            }
        }

        // Testable core (in-memory SQLite friendly): bulk insert the per-page web part inventory rows
        // on the supplied context, following the StorePageInformationAsync pattern. A null/empty list
        // is a no-op (no database round-trip), so a page with no web parts does not trigger an empty
        // SaveChanges.
        internal static async Task StorePageWebPartsAsync(
            ScanContext dbContext,
            List<ClassicPageWebPart> pageWebPartsList)
        {
            if (pageWebPartsList == null || pageWebPartsList.Count == 0)
            {
                return;
            }

            await dbContext.ClassicPageWebParts.AddRangeAsync(pageWebPartsList.ToArray());

            await dbContext.SaveChangesAsync();
            Log.Information("StorePageWebPartsAsync succeeded");
        }

        // T9: roll each web's per-page transformation readiness (computed + persisted earlier by
        // T6/T8) up into its ClassicWebSummary row. Runs once per scan in PostScanningAsync.
        //   PagesWithWebParts     = classic pages on the web carrying at least one web part (WebPartCount > 0).
        //   MappableWebPartPages  = those pages that are fully mappable (MappingPercentage == 100).
        //   UnmappedWebPartPages  = those pages with at least one unmapped web part.
        //     (Mappable + Unmapped == PagesWithWebParts — they partition the pages-with-web-parts set.)
        //   AvgMappingPercentage  = mean MappingPercentage over the pages-with-web-parts (0 when there are
        //     none). Stored UNROUNDED so the site-level weighted mean (web avg x web count, accumulated in
        //     ClassicScanner.PostScanningAsync) reconstructs the exact page-percentage sum.
        //   UncustomizedHomePages = classic pages flagged as an uncustomized home page (T10).
        // Pages with no web parts (WebPartCount == 0) are deliberately excluded from the mapping metrics:
        // they are 100% by the T6 empty-page convention and including them would mask the real readiness
        // of the pages that actually carry web parts.
        internal static async Task ComputeAndStoreWebPageRollupsAsync(ScanContext dbContext, Guid scanId)
        {
            // Reset rollups once in SQL, then stream pages ordered by (SiteUrl, WebUrl) so RAM stays O(1).
            await dbContext.ClassicWebSummaries
                .Where(w => w.ScanId == scanId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(w => w.PagesWithWebParts, 0)
                    .SetProperty(w => w.MappableWebPartPages, 0)
                    .SetProperty(w => w.UnmappedWebPartPages, 0)
                    .SetProperty(w => w.UncustomizedHomePages, 0)
                    .SetProperty(w => w.AvgMappingPercentage, 0d));

            string currentSite = null;
            string currentWeb = null;
            int pagesWithWebParts = 0;
            int mappable = 0;
            int unmapped = 0;
            int uncustomizedHome = 0;
            double mappingSum = 0;

            async Task FlushWebAsync()
            {
                if (currentSite == null) return;
                if (pagesWithWebParts == 0 && uncustomizedHome == 0) return;
                double avg = pagesWithWebParts > 0 ? mappingSum / pagesWithWebParts : 0;
                string site = currentSite;
                string web = currentWeb;
                int pww = pagesWithWebParts;
                int map = mappable;
                int unmap = unmapped;
                int uncust = uncustomizedHome;
                await dbContext.ClassicWebSummaries
                    .Where(w => w.ScanId == scanId && w.SiteUrl == site && w.WebUrl == web)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(w => w.PagesWithWebParts, pww)
                        .SetProperty(w => w.MappableWebPartPages, map)
                        .SetProperty(w => w.UnmappedWebPartPages, unmap)
                        .SetProperty(w => w.UncustomizedHomePages, uncust)
                        .SetProperty(w => w.AvgMappingPercentage, avg));
            }

            await foreach (var page in dbContext.ClassicPages.AsNoTracking()
                               .Where(p => p.ScanId == scanId)
                               .OrderBy(p => p.SiteUrl)
                               .ThenBy(p => p.WebUrl)
                               .Select(p => new
                               {
                                   p.SiteUrl,
                                   p.WebUrl,
                                   p.WebPartCount,
                                   p.MappingPercentage,
                                   p.UncustomizedHomePage
                               })
                               .AsAsyncEnumerable())
            {
                if (currentSite != page.SiteUrl || currentWeb != page.WebUrl)
                {
                    await FlushWebAsync();
                    currentSite = page.SiteUrl;
                    currentWeb = page.WebUrl;
                    pagesWithWebParts = 0;
                    mappable = 0;
                    unmapped = 0;
                    uncustomizedHome = 0;
                    mappingSum = 0;
                }

                if (page.UncustomizedHomePage) uncustomizedHome++;
                if (page.WebPartCount > 0)
                {
                    pagesWithWebParts++;
                    mappingSum += page.MappingPercentage;
                    if (page.MappingPercentage >= 100) mappable++;
                    else unmapped++;
                }
            }

            await FlushWebAsync();
            Log.Information("ComputeAndStoreWebPageRollupsAsync succeeded");
        }

        // T9: build the scan-wide unique web part inventory in a single O(P) scan of ClassicPageWebParts
        // backed by a 2 MB-capped ephemeral file-backed SQLite deduplication table (O(1) RAM, zero O(P x T) rescan).
        internal static async Task PopulateWebPartUniqueAsync(
            ScanContext dbContext,
            Guid scanId,
            WebPartMappingManager mappingManager)
        {
            string tempPath = Path.Combine(Path.GetTempPath(), $"pnp-wp-uniq-{Guid.NewGuid():N}.db");
            try
            {
                using Microsoft.Data.Sqlite.SqliteConnection scratch = new(
                    new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    {
                        DataSource = tempPath,
                        Pooling = false,
                    }.ToString());
                await scratch.OpenAsync();
                using (var setup = scratch.CreateCommand())
                {
                    setup.CommandText =
                        """
                        PRAGMA journal_mode = OFF;
                        PRAGMA synchronous = OFF;
                        PRAGMA cache_size = -2000;
                        CREATE TABLE Seen (
                            WebPartType TEXT NOT NULL,
                            SiteUrl TEXT NOT NULL,
                            WebUrl TEXT NOT NULL,
                            PageUrl TEXT NOT NULL,
                            PRIMARY KEY (WebPartType, SiteUrl, WebUrl, PageUrl)
                        ) WITHOUT ROWID;
                        """;
                    await setup.ExecuteNonQueryAsync();
                }

                using (var tx = scratch.BeginTransaction())
                using (var insert = scratch.CreateCommand())
                {
                    insert.Transaction = tx;
                    insert.CommandText =
                        "INSERT OR IGNORE INTO Seen (WebPartType, SiteUrl, WebUrl, PageUrl) VALUES ($t, $s, $w, $p);";
                    var pType = insert.Parameters.Add("$t", Microsoft.Data.Sqlite.SqliteType.Text);
                    var pSite = insert.Parameters.Add("$s", Microsoft.Data.Sqlite.SqliteType.Text);
                    var pWeb = insert.Parameters.Add("$w", Microsoft.Data.Sqlite.SqliteType.Text);
                    var pPage = insert.Parameters.Add("$p", Microsoft.Data.Sqlite.SqliteType.Text);

                    await foreach (var wp in dbContext.ClassicPageWebParts.AsNoTracking()
                                       .Where(wp => wp.ScanId == scanId)
                                       .Select(wp => new { wp.WebPartType, wp.SiteUrl, wp.WebUrl, wp.PageUrl })
                                       .AsAsyncEnumerable())
                    {
                        pType.Value = wp.WebPartType ?? "";
                        pSite.Value = wp.SiteUrl ?? "";
                        pWeb.Value = wp.WebUrl ?? "";
                        pPage.Value = wp.PageUrl ?? "";
                        insert.ExecuteNonQuery();
                    }

                    tx.Commit();
                }

                // Stream aggregated counts from the scratch DB (separate connection from dbContext, so SaveChangesAsync is safe).
                using (var query = scratch.CreateCommand())
                {
                    query.CommandText =
                        "SELECT WebPartType, COUNT(*) FROM Seen GROUP BY WebPartType ORDER BY WebPartType;";
                    using var reader = await query.ExecuteReaderAsync();
                    int buffered = 0;
                    while (await reader.ReadAsync())
                    {
                        string type = reader.GetString(0);
                        int pageCount = reader.GetInt32(1);
                        dbContext.ClassicWebPartUniques.Add(new ClassicWebPartUnique
                        {
                            ScanId = scanId,
                            WebPartType = type,
                            InMappingFile = mappingManager.InMappingFile(type),
                            PageCount = pageCount,
                        });
                        if (++buffered >= 200)
                        {
                            await dbContext.SaveChangesAsync();
                            dbContext.ChangeTracker.Clear();
                            buffered = 0;
                        }
                    }

                    if (buffered > 0)
                    {
                        await dbContext.SaveChangesAsync();
                        dbContext.ChangeTracker.Clear();
                    }
                }
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }

            Log.Information("PopulateWebPartUniqueAsync succeeded");
        }

        /// <summary>
        /// Aggregates stored publishing page, layout and master-page facts in bounded 100-site batches using 4 batched
        /// <c>IN (...)</c> queries on ONE open ReadOnly connection per batch and releasing the assessment writer gate
        /// between committed 100-site write transactions (avoiding 50,000 per-site SELECTs under one held writer lock).
        /// </summary>
        internal static async Task PopulatePublishingSiteSummaryBoundedAsync(
            Guid scanId,
            CancellationToken cancellationToken = default)
        {
            const int siteBatchSize = 100;
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            string lastSiteUrl = null;
            bool any = false;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                List<ClassicPublishingSiteSummary> batchSummaries;
                int siteCount;

                using (await SqliteDatabaseCoordinator.EnterReadAsync(dbPath, cancellationToken))
                using (ScanContext readDb = OpenExistingScanContext(scanId, readOnly: true))
                {
                    await readDb.Database.OpenConnectionAsync(cancellationToken);
                    (batchSummaries, siteCount, lastSiteUrl) = await ReadPublishingSiteSummaryBatchAsync(
                        readDb, scanId, lastSiteUrl, siteBatchSize, cancellationToken);
                }

                if (siteCount == 0) break;
                any = true;

                ClassicPublishingSiteSummary[] toWrite = batchSummaries.ToArray();
                await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                    dbPath,
                    async () =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        using ScanContext writeDb = OpenExistingScanContext(scanId);
                        await SqliteDatabaseCoordinator.ApplyWriterJournalSizeLimitAsync(writeDb, token: cancellationToken);
                        await writeDb.ClassicPublishingSiteSummaries.AddRangeAsync(toWrite, cancellationToken);
                        await writeDb.SaveChangesAsync(cancellationToken);
                        await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(writeDb, dbPath, force: false);
                    },
                    cancellationToken);

                if (siteCount < siteBatchSize) break;
            }

            if (!any)
            {
                Log.Information("PopulatePublishingSiteSummaryAsync: no publishing webs, nothing to do");
                return;
            }

            Log.Information("PopulatePublishingSiteSummaryAsync succeeded");
        }

        /// <summary>Aggregates stored publishing page, layout and remediation facts in bounded 100-site batched queries.</summary>
        internal static async Task PopulatePublishingSiteSummaryAsync(ScanContext dbContext, Guid scanId)
        {
            const int siteBatchSize = 100;
            string lastSiteUrl = null;
            bool any = false;
            await dbContext.Database.OpenConnectionAsync();

            while (true)
            {
                (List<ClassicPublishingSiteSummary> summaries, int siteCount, string nextCursor) =
                    await ReadPublishingSiteSummaryBatchAsync(dbContext, scanId, lastSiteUrl, siteBatchSize, CancellationToken.None);
                if (siteCount == 0) break;
                any = true;
                lastSiteUrl = nextCursor;

                await dbContext.ClassicPublishingSiteSummaries.AddRangeAsync(summaries);
                await dbContext.SaveChangesAsync();
                dbContext.ChangeTracker.Clear();

                if (siteCount < siteBatchSize) break;
            }

            if (!any)
            {
                Log.Information("PopulatePublishingSiteSummaryAsync: no publishing webs, nothing to do");
                return;
            }

            Log.Information("PopulatePublishingSiteSummaryAsync succeeded");
        }

        private static async Task<(List<ClassicPublishingSiteSummary> Summaries, int SiteCount, string LastSiteUrl)>
            ReadPublishingSiteSummaryBatchAsync(
                ScanContext readDb,
                Guid scanId,
                string lastSiteUrl,
                int siteBatchSize,
                CancellationToken cancellationToken)
        {
            IQueryable<string> siteQuery = readDb.ClassicWebSummaries.AsNoTracking()
                .Where(w => w.ScanId == scanId && (w.IsClassicPublishingSite || w.ClassicPublishingPages > 0))
                .Select(w => w.SiteUrl);
            if (lastSiteUrl != null)
            {
                string cursor = lastSiteUrl;
                siteQuery = siteQuery.Where(url => string.Compare(EF.Functions.Collate(url, "BINARY"), cursor) > 0);
            }

            List<string> siteUrls = await siteQuery
                .Distinct()
                .OrderBy(url => EF.Functions.Collate(url, "BINARY"))
                .Take(siteBatchSize)
                .ToListAsync(cancellationToken);

            if (siteUrls.Count == 0)
                return ([], 0, lastSiteUrl);

            // Query 1: Web and publishing-page totals for the entire 100-site batch.
            Dictionary<string, (int WebCount, int PageCount)> totalsBySite =
                (await readDb.ClassicWebSummaries.AsNoTracking()
                    .Where(w => w.ScanId == scanId && siteUrls.Contains(w.SiteUrl) &&
                                (w.IsClassicPublishingSite || w.ClassicPublishingPages > 0))
                    .GroupBy(w => w.SiteUrl)
                    .Select(g => new
                    {
                        SiteUrl = g.Key,
                        WebCount = g.Count(),
                        PageCount = g.Sum(w => w.ClassicPublishingPages),
                    })
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => x.SiteUrl, x => (x.WebCount, x.PageCount), StringComparer.Ordinal);

            // Query 2: Distinct custom & system master pages across all publishing Webs in this 100-site batch.
            Dictionary<string, SortedSet<string>> siteMastersBySite = new(StringComparer.Ordinal);
            Dictionary<string, SortedSet<string>> systemMastersBySite = new(StringComparer.Ordinal);
            var masterRows = await (
                from ext in readDb.ClassicExtensibilities.AsNoTracking()
                join w in readDb.ClassicWebSummaries.AsNoTracking()
                    on new { ext.ScanId, ext.SiteUrl, ext.WebUrl } equals new { w.ScanId, w.SiteUrl, w.WebUrl }
                where ext.ScanId == scanId && siteUrls.Contains(ext.SiteUrl) &&
                      (w.IsClassicPublishingSite || w.ClassicPublishingPages > 0) &&
                      (!string.IsNullOrEmpty(ext.CustomMasterPage) || !string.IsNullOrEmpty(ext.MasterPage))
                select new { ext.SiteUrl, ext.CustomMasterPage, ext.MasterPage })
                .Distinct()
                .ToListAsync(cancellationToken);
            foreach (var mr in masterRows)
            {
                if (!string.IsNullOrEmpty(mr.CustomMasterPage))
                {
                    if (!siteMastersBySite.TryGetValue(mr.SiteUrl, out SortedSet<string> set))
                    {
                        set = new(StringComparer.OrdinalIgnoreCase);
                        siteMastersBySite[mr.SiteUrl] = set;
                    }

                    set.Add(mr.CustomMasterPage);
                }

                if (!string.IsNullOrEmpty(mr.MasterPage))
                {
                    if (!systemMastersBySite.TryGetValue(mr.SiteUrl, out SortedSet<string> set))
                    {
                        set = new(StringComparer.OrdinalIgnoreCase);
                        systemMastersBySite[mr.SiteUrl] = set;
                    }

                    set.Add(mr.MasterPage);
                }
            }

            // Query 3: Distinct publishing page layouts across the entire 100-site batch.
            Dictionary<string, SortedSet<string>> layoutsBySite = new(StringComparer.Ordinal);
            var layoutRows = await readDb.ClassicPages.AsNoTracking()
                .Where(p => p.ScanId == scanId && siteUrls.Contains(p.SiteUrl) &&
                            p.PageType == ClassicPageRules.PublishingPage &&
                            !string.IsNullOrEmpty(p.Layout))
                .Select(p => new { p.SiteUrl, p.Layout })
                .Distinct()
                .ToListAsync(cancellationToken);
            foreach (var lr in layoutRows)
            {
                if (!layoutsBySite.TryGetValue(lr.SiteUrl, out SortedSet<string> set))
                {
                    set = new(StringComparer.OrdinalIgnoreCase);
                    layoutsBySite[lr.SiteUrl] = set;
                }

                set.Add(lr.Layout);
            }

            // Query 4: Most recent publishing-page modification date per site across the entire 100-site batch.
            Dictionary<string, DateTime?> lastUpdateBySite =
                (await readDb.ClassicPages.AsNoTracking()
                    .Where(p => p.ScanId == scanId && siteUrls.Contains(p.SiteUrl) &&
                                p.PageType == ClassicPageRules.PublishingPage &&
                                p.ModifiedAt != DateTime.MinValue && p.ModifiedAt != DateTime.MaxValue)
                    .GroupBy(p => p.SiteUrl)
                    .Select(g => new
                    {
                        SiteUrl = g.Key,
                        LastUpdate = g.Max(p => (DateTime?)p.ModifiedAt),
                    })
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => x.SiteUrl, x => x.LastUpdate, StringComparer.Ordinal);

            List<ClassicPublishingSiteSummary> summaries = new(siteUrls.Count);
            foreach (string siteUrl in siteUrls)
            {
                (int webCount, int pageCount) = totalsBySite.GetValueOrDefault(siteUrl);
                siteMastersBySite.TryGetValue(siteUrl, out SortedSet<string> siteMasters);
                systemMastersBySite.TryGetValue(siteUrl, out SortedSet<string> systemMasters);
                layoutsBySite.TryGetValue(siteUrl, out SortedSet<string> layouts);
                lastUpdateBySite.TryGetValue(siteUrl, out DateTime? lastUpdate);

                summaries.Add(new ClassicPublishingSiteSummary
                {
                    ScanId = scanId,
                    SiteUrl = siteUrl,
                    NumberOfWebs = webCount,
                    NumberOfPages = pageCount,
                    UsedSiteMasterPages = siteMasters is { Count: > 0 } ? string.Join(",", siteMasters) : null,
                    UsedSystemMasterPages = systemMasters is { Count: > 0 } ? string.Join(",", systemMasters) : null,
                    UsedPageLayouts = layouts is { Count: > 0 } ? string.Join(",", layouts) : null,
                    LastPageUpdateDate = lastUpdate,
                });
            }

            return (summaries, siteUrls.Count, siteUrls[^1]);
        }

        /// <summary>Queries the legacy audit source and persists per-page usage together with query coverage.</summary>
        internal async Task CollectAndStoreAuditLogUsageAsync(
            ScanContext dbContext,
            Guid scanId,
            Authentication.AuthenticationManager authManager,
            string environment,
            DateTime windowStart,
            DateTime windowEnd,
            CancellationToken cancellationToken)
        {
            // Sovereign cloud check
            PnP.Core.Services.Microsoft365Environment m365env = PnP.Core.Services.Microsoft365Environment.Production;
            Enum.TryParse(environment, out m365env);
            if (m365env != PnP.Core.Services.Microsoft365Environment.Production &&
                m365env != PnP.Core.Services.Microsoft365Environment.PreProduction)
            {
                List<string> sites = dbContext.ClassicSiteSummaries.Where(p => p.ScanId == scanId)
                    .Select(p => p.SiteUrl)
                    .ToList();
                List<ClassicPageAuditUsage> skipRecords = new List<ClassicPageAuditUsage>();
                foreach (string siteUrl in sites)
                    BuildAuditLogRecords(
                        skipRecords,
                        scanId,
                        siteUrl,
                        null,
                        windowStart,
                        windowEnd,
                        "skipped",
                        "SovereignCloud");
                await dbContext.BulkInsertAsync(skipRecords);
                return;
            }

            // Microsoft Graph security/auditLog/queries — supports 90-day retention (vs 7-day blob limit
            // of Management Activity API). Requires AuditLogsQuery-SharePoint.Read.All app permission.
            string graphBaseUrl = Authentication.CloudManager.GetMicrosoftGraphAuthority(m365env);
            string[] auditScopes = new[] { $"https://{graphBaseUrl}/.default" };

            // Fetch a token up front purely to validate auth/permission early — a token failure here
            // (missing consent, bad cert, etc.) short-circuits into the "skipped/TokenError" path before
            // we start submitting queries.
            try
            {
                await authManager.GetAccessTokenAsync(auditScopes);
            }
            catch (Exception ex)
            {
                Log.Warning("Failed to acquire audit log token for scan {ScanId}: {Error}", scanId, ex.Message);
                List<string> sites = dbContext.ClassicSiteSummaries.Where(p => p.ScanId == scanId)
                    .Select(p => p.SiteUrl)
                    .ToList();
                List<ClassicPageAuditUsage> skipRecords = new List<ClassicPageAuditUsage>();
                foreach (string siteUrl in sites)
                    BuildAuditLogRecords(
                        skipRecords,
                        scanId,
                        siteUrl,
                        null,
                        windowStart,
                        windowEnd,
                        "skipped",
                        $"TokenError: {ex.Message}");
                await dbContext.BulkInsertAsync(skipRecords);
                return;
            }

            // Provide a token *factory* (not a captured string) to the analyzer: a long audit scan can
            // outlive the initial token's ~1h lifetime while Graph queues/processes queries, so records
            // fetched at the end would 401 on a stale token. GetAccessTokenAsync is cache-backed, so calling
            // it per request is cheap while the token is valid and transparently refreshes it near expiry.
            Func<CancellationToken, Task<string>> tokenProvider = _ => authManager.GetAccessTokenAsync(auditScopes);

            // Pass site URLs as objectIdFilters only when --siteslist / --sitesfile was explicitly
            // used. For full-tenant scans, pass null so the query covers the whole tenant.
            Scan scanRecord = dbContext.Scans.FirstOrDefault(p => p.ScanId == scanId);
            bool hasExplicitSiteList = !string.IsNullOrEmpty(scanRecord?.CLISiteList) ||
                                       !string.IsNullOrEmpty(scanRecord?.CLISiteFile);

            List<string> siteUrls = dbContext.ClassicSiteSummaries.Where(p => p.ScanId == scanId)
                .Select(p => p.SiteUrl)
                .ToList();
            IReadOnlyList<string> siteUrlsForFilter = hasExplicitSiteList ? siteUrls : null;

            Action<string> auditProgress = msg => Log.Information("[AuditLog] {ScanId} {AuditMsg}", scanId, msg);
            (IReadOnlyDictionary<string, AuditLogUsageAnalyzer.AuditPageStats> allStats, string skipReason) =
                await AuditLogUsageAnalyzer.QueryAllSitesAuditUsageAsync(
                    Authentication.AuthenticationManager.HttpClient,
                    graphBaseUrl,
                    tokenProvider,
                    siteUrlsForFilter,
                    windowStart,
                    windowEnd,
                    cancellationToken,
                    auditProgress);

            // allStats != null + skipReason == null → full success
            // allStats != null + skipReason != null → partial success (some chunks failed, data incomplete)
            // allStats == null                      → complete failure (any skipReason here is a real error:
            //                                         NoPermission / SubmitError / PollError / RecordsError /
            //                                         ParseError / QueryFailed / QueryTimeout / Error / ChunkError).
            // Benign skips (e.g. SovereignCloud, token-acquisition failure) never reach this branch — they call
            // BuildAuditLogRecords directly with status "skipped". So any failure that DOES reach here is a real
            // error → "failed" (this is the fix for the original bug where missing-permission was mislabeled
            // "skipped"). The skipReason string is written to the CSV SkipReason column so an operator sees why.
            string globalStatus = allStats != null
                ? (skipReason == null ? "succeeded" : "partial")
                : (skipReason != null ? "failed" : "skipped");

            // Collect all records across all sites into one list, then bulk-insert in one shot.
            // This avoids EF tracking 100k+ entities individually before SaveChanges.
            //
            // Longest-prefix assignment: sort sites by descending URL length so that a sub-site
            // (/sites/foo/sub) wins over its parent (/sites/foo), and the root SC
            // (https://tenant.sharepoint.com) never swallows every page in the tenant.
            // Each page URL is assigned to exactly one site (the most-specific prefix match).
            //
            // Bucket in a SINGLE pass over the pages, directly into per-site stats dictionaries, so the
            // total cost is O(pages × sites) for the prefix match but only O(pages) dictionary inserts —
            // avoiding a second O(sites × pages) scan (one full Where/ToDictionary over every page, per
            // site) that would dominate a full-tenant scan (100k pages × 10k sites).
            List<string> sortedSiteUrls = siteUrls.OrderByDescending(s => s.Length).ToList();
            // Pre-compute the "<site>/" prefixes once instead of re-allocating (s + "/") per page × site.
            List<string> sitePrefixes = sortedSiteUrls.Select(s => s + "/").ToList();

            Dictionary<string, Dictionary<string, AuditLogUsageAnalyzer.AuditPageStats>> statsBySite = null;
            if (allStats != null)
            {
                statsBySite =
                    new Dictionary<string, Dictionary<string, AuditLogUsageAnalyzer.AuditPageStats>>(
                        StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, AuditLogUsageAnalyzer.AuditPageStats> kvp in allStats)
                {
                    string owningSite = null;
                    for (int i = 0; i < sitePrefixes.Count; i++)
                    {
                        if (kvp.Key.StartsWith(sitePrefixes[i], StringComparison.OrdinalIgnoreCase))
                        {
                            owningSite = sortedSiteUrls[i];
                            break;
                        }
                    }

                    if (owningSite == null) continue; // page under no scanned site — same exclusion as before

                    if (!statsBySite.TryGetValue(
                            owningSite,
                            out Dictionary<string, AuditLogUsageAnalyzer.AuditPageStats> siteDict))
                        statsBySite[owningSite] = siteDict =
                            new Dictionary<string, AuditLogUsageAnalyzer.AuditPageStats>(
                                StringComparer.OrdinalIgnoreCase);
                    siteDict[kvp.Key] = kvp.Value;
                }
            }

            List<ClassicPageAuditUsage> allRecords = new List<ClassicPageAuditUsage>();
            foreach (string siteUrl in siteUrls)
            {
                IReadOnlyDictionary<string, AuditLogUsageAnalyzer.AuditPageStats> siteStats = null;
                if (statsBySite != null && statsBySite.TryGetValue(
                        siteUrl,
                        out Dictionary<string, AuditLogUsageAnalyzer.AuditPageStats> assigned) && assigned.Count > 0)
                    siteStats = assigned;
                BuildAuditLogRecords(
                    allRecords,
                    scanId,
                    siteUrl,
                    siteStats,
                    windowStart,
                    windowEnd,
                    globalStatus,
                    skipReason);
            }

            await dbContext.BulkInsertAsync(allRecords);
        }

        /// <summary>Projects retained audit counts and query coverage into existing report rows.</summary>
        private static void BuildAuditLogRecords(
            List<ClassicPageAuditUsage> target,
            Guid scanId,
            string siteUrl,
            IReadOnlyDictionary<string, AuditLogUsageAnalyzer.AuditPageStats> stats,
            DateTime windowStart,
            DateTime windowEnd,
            string queryStatus,
            string skipReason)
        {
            // Strip scheme+host so stored PageUrl is server-relative (matches classicpages.csv Url column).
            // ApplyAuditUsage looks up record.PageUrl in the stats dict (absolute keys), so we convert after.
            string tenantOrigin = null;
            try
            {
                tenantOrigin = new Uri(siteUrl).GetLeftPart(UriPartial.Authority);
            }
            catch
            {
            }

            string Rel(string abs)
            {
                if (tenantOrigin == null || !abs.StartsWith(tenantOrigin, StringComparison.OrdinalIgnoreCase))
                    return abs;
                string rel = abs.Substring(tenantOrigin.Length);
                // Root site collection (host only, no path) strips to ""; normalize to "/".
                return rel.Length == 0 ? "/" : rel;
            }

            if (stats == null || stats.Count == 0)
            {
                target.Add(
                    new ClassicPageAuditUsage
                    {
                        ScanId = scanId,
                        SiteUrl = siteUrl,
                        WebUrl = "/",
                        PageUrl = Rel(siteUrl),
                        AuditViewsCount = 0,
                        AuditCreatesCount = 0,
                        AuditEditsCount = 0,
                        AuditUniqueUsers = 0,
                        AuditWindowStart = windowStart,
                        AuditWindowEnd = windowEnd,
                        QueryStatus = queryStatus,
                        SkipReason = skipReason,
                    });
            }
            else
            {
                foreach (KeyValuePair<string, AuditLogUsageAnalyzer.AuditPageStats> kvp in stats)
                {
                    ClassicPageAuditUsage record = new ClassicPageAuditUsage
                    {
                        ScanId = scanId,
                        SiteUrl = siteUrl,
                        WebUrl = "/",
                        PageUrl = kvp.Key,
                        AuditWindowStart = windowStart,
                        AuditWindowEnd = windowEnd,
                        // Reflect the real coverage on every page row. On "partial", one or more chunk
                        // sub-windows failed, so THIS page's counts are a floor (some days are missing) and
                        // a page whose activity fell entirely in a failed chunk may be absent altogether.
                        // Stamping "succeeded" here would misrepresent incomplete counts as authoritative;
                        // propagate queryStatus/skipReason so a consumer can tell complete from partial data.
                        QueryStatus = queryStatus,
                        SkipReason = queryStatus == "partial" ? skipReason : null,
                    };
                    AuditLogUsageAnalyzer.ApplyAuditUsage(record, stats);
                    record.PageUrl = Rel(kvp.Key);
                    target.Add(record);
                }

                // When the overall query was partial, also emit a site-level summary row so the
                // coverage gap is visible in the CSV without polluting per-page rows.
                if (queryStatus == "partial" && !string.IsNullOrEmpty(skipReason))
                {
                    target.Add(
                        new ClassicPageAuditUsage
                        {
                            ScanId = scanId,
                            SiteUrl = siteUrl,
                            WebUrl = "/",
                            PageUrl = Rel(siteUrl),
                            AuditWindowStart = windowStart,
                            AuditWindowEnd = windowEnd,
                            QueryStatus = queryStatus,
                            SkipReason = skipReason,
                        });
                }
            }
        }

        internal async Task StoreClassicListInformationAsync(Guid scanId, List<ClassicList> classicLists)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    await dbContext.ClassicLists.AddRangeAsync(classicLists.ToArray());

                    await dbContext.SaveChangesAsync();
                    await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(dbContext, dbPath, force: false);
                    Log.Information("StoreClassicListInformationAsync succeeded");
                });
        }

        internal async Task StoreClassicUserCustomActionInformationAsync(
            Guid scanId,
            List<ClassicUserCustomAction> userCustomActionLists)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    await dbContext.ClassicUserCustomActions.AddRangeAsync(userCustomActionLists.ToArray());

                    await dbContext.SaveChangesAsync();
                    await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(dbContext, dbPath, force: false);
                    Log.Information("StoreClassicUserCustomActionInformationAsync succeeded");
                });
        }

        internal async Task StoreClassicExtensibilityInformationAsync(
            Guid scanId,
            List<ClassicExtensibility> classicExtensibilities)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    await dbContext.ClassicExtensibilities.AddRangeAsync(classicExtensibilities.ToArray());

                    await dbContext.SaveChangesAsync();
                    await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(dbContext, dbPath, force: false);
                    Log.Information("StoreClassicExtensibilityInformationAsync succeeded");
                });
        }

        /// <summary>
        /// Stores the assessed page counters in the scan-owned database using the shared summary writer.
        /// </summary>
        internal async Task StorePageSummaryAsync(
            Guid scanId,
            string siteUrl,
            string webUrl,
            string template,
            PnPContext context,
            HashSet<string> remediationCodes,
            int modernPageCounter,
            int wikiPageCounter,
            int blogPageCounter,
            int webPartPageCounter,
            int aspxPageCounter,
            int publishingPageCounter)
        {
            using var dbContext = new ScanContext(scanId);
            await StorePageSummaryAsync(
                    dbContext,
                    scanId,
                    siteUrl,
                    webUrl,
                    template,
                    context,
                    remediationCodes,
                    modernPageCounter,
                    wikiPageCounter,
                    blogPageCounter,
                    webPartPageCounter,
                    aspxPageCounter,
                    publishingPageCounter)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Persists the same per-web page summary on a supplied context so offline assessment regressions
        /// exercise the production rollup and preserve remediation codes from other Classic components.
        /// </summary>
        internal static async Task StorePageSummaryAsync(
            ScanContext dbContext,
            Guid scanId,
            string siteUrl,
            string webUrl,
            string template,
            PnPContext context,
            HashSet<string> remediationCodes,
            int modernPageCounter,
            int wikiPageCounter,
            int blogPageCounter,
            int webPartPageCounter,
            int aspxPageCounter,
            int publishingPageCounter)
        {
            var webSummary = await dbContext.ClassicWebSummaries.FirstOrDefaultAsync(p => p.ScanId == scanId &&
                    p.SiteUrl == siteUrl && p.WebUrl == webUrl)
                .ConfigureAwait(false);
            if (webSummary == null)
            {
                webSummary = new ClassicWebSummary
                {
                    ScanId = scanId,
                    SiteUrl = siteUrl,
                    WebUrl = webUrl,
                    Template = template,
                    LastItemUserModifiedDate = context.Web.LastItemUserModifiedDate,
                };
                await dbContext.ClassicWebSummaries.AddAsync(webSummary).ConfigureAwait(false);
            }

            webSummary.ClassicASPXPages = aspxPageCounter;
            webSummary.ClassicBlogPages = blogPageCounter;
            webSummary.ClassicWikiPages = wikiPageCounter;
            webSummary.ClassicWebPartPages = webPartPageCounter;
            webSummary.ClassicPublishingPages = publishingPageCounter;
            webSummary.ModernPages = modernPageCounter;
            webSummary.ClassicPages = aspxPageCounter + blogPageCounter + wikiPageCounter + webPartPageCounter +
                                      publishingPageCounter;
            webSummary.AggregatedRemediationCodes = AggregateRemediationCodes(remediationCodes, webSummary);

            await dbContext.SaveChangesAsync().ConfigureAwait(false);
            Log.Information("StorePageSummaryAsync succeeded");
        }

        private static string AggregateRemediationCodes(HashSet<string> remediationCodes, ClassicWebSummary webSummary)
        {
            var split = webSummary.AggregatedRemediationCodes?.Split(
                new[] { ',' },
                StringSplitOptions.RemoveEmptyEntries);
            if (split != null)
            {
                foreach (var code in split)
                {
                    remediationCodes.Add(code);
                }
            }

            return string.Join(",", remediationCodes);
        }

        internal async Task StoreListSummaryAsync(
            Guid scanId,
            string siteUrl,
            string webUrl,
            string template,
            PnPContext context,
            HashSet<string> remediationCodes,
            int modernListCounter,
            int classicListCounter)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            DateTime lastModified = context.Web.LastItemUserModifiedDate;
            await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    var webSummary = await dbContext.ClassicWebSummaries.FirstOrDefaultAsync(p =>
                        p.ScanId == scanId && p.SiteUrl == siteUrl && p.WebUrl == webUrl);

                    if (webSummary == null)
                    {
                        webSummary = new ClassicWebSummary
                        {
                            ScanId = scanId,
                            SiteUrl = siteUrl,
                            WebUrl = webUrl,
                            Template = template,
                            LastItemUserModifiedDate = lastModified
                        };

                        await dbContext.ClassicWebSummaries.AddAsync(webSummary);
                    }

                    webSummary.ClassicLists = classicListCounter;
                    webSummary.ModernLists = modernListCounter;
                    webSummary.AggregatedRemediationCodes = AggregateRemediationCodes(remediationCodes, webSummary);

                    await dbContext.SaveChangesAsync();
                    await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(dbContext, dbPath, force: false);
                    Log.Information("StoreListSummaryAsync succeeded");
                });
        }

        internal async Task StoreWorkflowSummaryAsync(
            Guid scanId,
            string siteUrl,
            string webUrl,
            string template,
            PnPContext context,
            HashSet<string> remediationCodes)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                // Check if there are workflows for this web
                var workflows = await dbContext.Workflows
                    .Where(p => p.ScanId == scanId && p.SiteUrl == siteUrl && p.WebUrl == webUrl)
                    .ToListAsync();

                var webSummary = await dbContext.ClassicWebSummaries.FirstOrDefaultAsync(p =>
                    p.ScanId == scanId && p.SiteUrl == siteUrl && p.WebUrl == webUrl);

                if (webSummary == null)
                {
                    webSummary = new ClassicWebSummary
                    {
                        ScanId = scanId,
                        SiteUrl = siteUrl,
                        WebUrl = webUrl,
                        Template = template,
                        LastItemUserModifiedDate = context.Web.LastItemUserModifiedDate,
                    };

                    await dbContext.ClassicWebSummaries.AddAsync(webSummary);
                }

                if (workflows.Count > 0)
                {
                    webSummary.ClassicWorkflows = workflows.Count;
                    webSummary.HasClassicWorkflow = true;
                    webSummary.AggregatedRemediationCodes = AggregateRemediationCodes(remediationCodes, webSummary);
                }
                else
                {
                    webSummary.HasClassicWorkflow = false;
                }

                await dbContext.SaveChangesAsync();
                Log.Information("StoreWorkflowSummaryAsync succeeded");
            }
        }

        internal async Task StoreInfoPathSummaryAsync(
            Guid scanId,
            string siteUrl,
            string webUrl,
            string template,
            PnPContext context,
            HashSet<string> remediationCodes,
            int infoPathForms)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                var webSummary = await dbContext.ClassicWebSummaries.FirstOrDefaultAsync(p =>
                    p.ScanId == scanId && p.SiteUrl == siteUrl && p.WebUrl == webUrl);

                if (webSummary == null)
                {
                    webSummary = new ClassicWebSummary
                    {
                        ScanId = scanId,
                        SiteUrl = siteUrl,
                        WebUrl = webUrl,
                        Template = template,
                        LastItemUserModifiedDate = context.Web.LastItemUserModifiedDate,
                    };

                    await dbContext.ClassicWebSummaries.AddAsync(webSummary);
                }

                if (infoPathForms > 0)
                {
                    webSummary.ClassicInfoPathForms = infoPathForms;
                    webSummary.HasClassicInfoPathForms = true;
                    webSummary.AggregatedRemediationCodes = AggregateRemediationCodes(remediationCodes, webSummary);
                }
                else
                {
                    webSummary.HasClassicInfoPathForms = false;
                }

                await dbContext.SaveChangesAsync();
                Log.Information("StoreWorkflowSummaryAsync succeeded");
            }
        }

        internal async Task StoreSiteSummaryAsync(
            Guid scanId,
            string siteUrl,
            string webUrl,
            string template,
            PnPContext context)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            DateTime lastModified = context?.Web?.LastItemUserModifiedDate ?? default;
            await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    // Check if there are workflows for this web
                    var web = await dbContext.Webs.FirstOrDefaultAsync(p =>
                        p.ScanId == scanId && p.SiteUrl == siteUrl && p.WebUrl == webUrl);

                    var webSummary = await dbContext.ClassicWebSummaries.FirstOrDefaultAsync(p =>
                        p.ScanId == scanId && p.SiteUrl == siteUrl && p.WebUrl == webUrl);

                    if (webSummary == null)
                    {
                        webSummary = new ClassicWebSummary
                        {
                            ScanId = scanId,
                            SiteUrl = siteUrl,
                            WebUrl = webUrl,
                            Template = template,
                            LastItemUserModifiedDate = lastModified,
                        };

                        await dbContext.ClassicWebSummaries.AddAsync(webSummary);
                    }

                    var remediationCode = UpdateSiteSummaryData(web, webSummary);

                    if (!string.IsNullOrEmpty(remediationCode))
                    {
                        HashSet<string> remediationCodes = new() { remediationCode };
                        webSummary.AggregatedRemediationCodes = AggregateRemediationCodes(remediationCodes, webSummary);
                    }

                    await dbContext.SaveChangesAsync();
                    await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(dbContext, dbPath, force: false);
                    Log.Information("StoreSiteSummaryAsync succeeded");
                });
        }

        private static string UpdateSiteSummaryData(Web web, ClassicWebSummary webSummary)
        {
            var siteType = ClassicScanner.GetSiteType(web.Template);

            if (siteType == SiteType.Modern)
            {
                webSummary.IsModernSite = true;
            }
            else if (siteType == SiteType.Publishing)
            {
                webSummary.IsClassicPublishingSite = true;
                webSummary.RemediationCode = RemediationCodes.CS2.ToString();
            }
            else if (siteType == SiteType.Communication)
            {
                webSummary.IsModernCommunicationSite = true;
            }
            else if (siteType == SiteType.Blog)
            {
                webSummary.RemediationCode = RemediationCodes.CS1.ToString();
            }

            return webSummary.RemediationCode;
        }

        internal async Task StoreExtensibilitySummaryAsync(
            Guid scanId,
            string siteUrl,
            string webUrl,
            string template,
            PnPContext context,
            HashSet<string> remediationCodes,
            int extensibilityCount)
        {
            string dbPath = Path.Join(GetScanDataFolder(scanId), DbName);
            DateTime lastModified = context.Web.LastItemUserModifiedDate;
            await SqliteDatabaseCoordinator.ExecuteWriteAsync(
                dbPath,
                async () =>
                {
                    using var dbContext = OpenExistingScanContext(scanId);
                    var webSummary = await dbContext.ClassicWebSummaries.FirstOrDefaultAsync(p =>
                        p.ScanId == scanId && p.SiteUrl == siteUrl && p.WebUrl == webUrl);

                    if (webSummary == null)
                    {
                        webSummary = new ClassicWebSummary
                        {
                            ScanId = scanId,
                            SiteUrl = siteUrl,
                            WebUrl = webUrl,
                            Template = template,
                            LastItemUserModifiedDate = lastModified,
                        };

                        await dbContext.ClassicWebSummaries.AddAsync(webSummary);
                    }

                    if (extensibilityCount > 0)
                    {
                        webSummary.ClassicExtensibilities = extensibilityCount;
                        webSummary.HasClassicExtensibility = true;
                        webSummary.AggregatedRemediationCodes = AggregateRemediationCodes(remediationCodes, webSummary);
                    }
                    else
                    {
                        webSummary.HasClassicExtensibility = false;
                    }

                    await dbContext.SaveChangesAsync();
                    await SqliteDatabaseCoordinator.TryCheckpointWalBestEffortAsync(dbContext, dbPath, force: false);
                    Log.Information("StoreExtensibilitySummaryAsync succeeded");
                });
        }

        #endregion

        #region Azure ACS and SharePoint Add-Ins

        internal async Task StoreAzureACSInformationAsync(
            Guid scanId,
            List<TempClassicACSPrincipalValidUntil> classicACSPrincipalValidUntils,
            List<TempClassicACSPrincipal> classicACSPrincipals,
            List<ClassicACSPrincipalSiteScopedPermissions> siteScopedPermissions,
            List<ClassicACSPrincipalTenantScopedPermissions> tenantScopedPermissions)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                await dbContext.TempClassicACSPrincipals.AddRangeAsync(classicACSPrincipals.ToArray());

                if (classicACSPrincipalValidUntils != null)
                {
                    await dbContext.TempClassicACSPrincipalValidUntils.AddRangeAsync(
                        classicACSPrincipalValidUntils.ToArray());
                }

                await dbContext.ClassicACSPrincipalSiteScopedPermissions.AddRangeAsync(siteScopedPermissions.ToArray());

                // Tenant scoped permissions can be retrieved multiple times, ensure we're not trying to create duplicates
                foreach (var tenantScopedPermission in tenantScopedPermissions)
                {
                    if (await dbContext.ClassicACSPrincipalTenantScopedPermissions.FirstOrDefaultAsync(p =>
                            p.ScanId == tenantScopedPermission.ScanId &&
                            p.AppIdentifier == tenantScopedPermission.AppIdentifier &&
                            p.ProductFeature == tenantScopedPermission.ProductFeature &&
                            p.Scope == tenantScopedPermission.Scope && p.Right == tenantScopedPermission.Right &&
                            p.ResourceId == tenantScopedPermission.ResourceId) == null)
                    {
                        await dbContext.ClassicACSPrincipalTenantScopedPermissions.AddAsync(tenantScopedPermission);
                    }
                }

                await dbContext.SaveChangesAsync();
                Log.Information("StoreAzureACSInformationAsync succeeded");
            }
        }

        internal async Task StoreSharePointAddInInformationAsync(Guid scanId, List<ClassicAddIn> classicAddIns)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                await dbContext.ClassicAddIns.AddRangeAsync(classicAddIns.ToArray());

                await dbContext.SaveChangesAsync();
                Log.Information("StoreSharePointAddInInformationAsync succeeded");
            }
        }

        internal async Task UpdateACSPrincipalInformationAsync(Guid scanId)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                // Copy over data from TempClassicACSPrincipals into ClassicACSPrincipals and ClassicACSPrincipalSites
                foreach (var tempACSPrincipal in await dbContext.TempClassicACSPrincipals.Where(p => p.ScanId == scanId)
                             .ToListAsync())
                {
                    if (await dbContext.ClassicACSPrincipals.FirstOrDefaultAsync(p =>
                            p.ScanId == scanId && p.AppIdentifier == tempACSPrincipal.AppIdentifier) == null)
                    {
                        await dbContext.ClassicACSPrincipals.AddAsync(
                            new ClassicACSPrincipal
                            {
                                ScanId = tempACSPrincipal.ScanId,
                                AppIdentifier = tempACSPrincipal.AppIdentifier,
                                AllowAppOnly = tempACSPrincipal.AllowAppOnly,
                                AppDomains = tempACSPrincipal.AppDomains,
                                AppId = tempACSPrincipal.AppId,
                                RedirectUri = tempACSPrincipal.RedirectUri,
                                Title = tempACSPrincipal.Title,
                                ValidUntil = tempACSPrincipal.ValidUntil,
                                RemediationCode = tempACSPrincipal.RemediationCode,
                                // Will be updated later on
                                HasExpired = false,
                                HasSiteCollectionScopedPermissions = false,
                                HasTenantScopedPermissions = false,
                            });
                    }

                    // Add the site if needed
                    if (await dbContext.ClassicACSPrincipalSites.FirstOrDefaultAsync(p => p.ScanId == scanId &&
                            p.AppIdentifier == tempACSPrincipal.AppIdentifier &&
                            p.ServerRelativeUrl == tempACSPrincipal.ServerRelativeUrl) == null)
                    {
                        await dbContext.ClassicACSPrincipalSites.AddAsync(
                            new ClassicACSPrincipalSite
                            {
                                ScanId = tempACSPrincipal.ScanId,
                                AppIdentifier = tempACSPrincipal.AppIdentifier,
                                ServerRelativeUrl = tempACSPrincipal.ServerRelativeUrl,
                            });
                    }

                    await dbContext.SaveChangesAsync();
                }


                // Copy over principal validity information from TempClassicACSPrincipalValidUntils into ClassicACSPrincipals
                foreach (var classicACSPrincipalValidUntil in await dbContext.TempClassicACSPrincipalValidUntils
                             .Where(p => p.ScanId == scanId)
                             .OrderByDescending(p => p.ValidUntil)
                             .ToListAsync())
                {
                    foreach (var classicACSPrincipal in await dbContext.ClassicACSPrincipals.Where(p =>
                                     p.ScanId == scanId &&
                                     p.AppIdentifier == classicACSPrincipalValidUntil.AppIdentifier)
                                 .ToListAsync())
                    {
                        if (classicACSPrincipal.ValidUntil == DateTime.MinValue &&
                            classicACSPrincipalValidUntil.ValidUntil != DateTime.MinValue)
                        {
                            classicACSPrincipal.ValidUntil = classicACSPrincipalValidUntil.ValidUntil;
                        }
                    }
                }

                // Set the calculated fields
                foreach (var classicACSPrincipal in await dbContext.ClassicACSPrincipals.Where(p => p.ScanId == scanId)
                             .ToListAsync())
                {
                    if (string.IsNullOrEmpty(classicACSPrincipal.AppDomains) &&
                        string.IsNullOrEmpty(classicACSPrincipal.RedirectUri))
                    {
                        // Support the case where the app was created using Entra registration and then later granted permissions using appinv.aspx.
                        // This only applies to ACS principals scoped to the full tenant created by calling appinv.asxp from tenant admin center.
                        // In this case the appdomains and redirecturi are empty and we don't have an validUntil date, but we should not mark these
                        // as expired as they possibly are not yet expired.
                        if (classicACSPrincipal.ValidUntil != DateTime.MinValue)
                        {
                            classicACSPrincipal.HasExpired = classicACSPrincipal.ValidUntil < DateTime.Now;
                        }
                        else
                        {
                            classicACSPrincipal.HasExpired = false;
                        }
                    }
                    else
                    {
                        classicACSPrincipal.HasExpired = classicACSPrincipal.ValidUntil < DateTime.Now;
                    }

                    if (await dbContext.ClassicACSPrincipalTenantScopedPermissions.FirstOrDefaultAsync(p =>
                            p.ScanId == scanId && p.AppIdentifier == classicACSPrincipal.AppIdentifier) != null)
                    {
                        classicACSPrincipal.HasTenantScopedPermissions = true;
                    }

                    if (await dbContext.ClassicACSPrincipalSiteScopedPermissions.FirstOrDefaultAsync(p =>
                            p.ScanId == scanId && p.AppIdentifier == classicACSPrincipal.AppIdentifier) != null)
                    {
                        classicACSPrincipal.HasSiteCollectionScopedPermissions = true;
                    }
                }

                foreach (var classicAddIn in await dbContext.ClassicAddIns.Where(p => p.ScanId == scanId).ToListAsync())
                {
                    var usedACSPrincipal = await dbContext.ClassicACSPrincipals.FirstOrDefaultAsync(p =>
                        p.ScanId == scanId && p.AppIdentifier == classicAddIn.AppIdentifier);
                    if (usedACSPrincipal != null && usedACSPrincipal.HasExpired)
                    {
                        classicAddIn.HasExpired = usedACSPrincipal.HasExpired;
                    }
                }

                await dbContext.SaveChangesAsync();
                Log.Information("UpdateACSPrincipalValidUntilInformationAsync succeeded");
            }
        }

        #endregion

        #region Alerts

        internal async Task StoreAlertsInformationAsync(Guid scanId, List<Alerts> alertsList)
        {
            using (var dbContext = new ScanContext(scanId))
            {
                await dbContext.Alerts.AddRangeAsync(alertsList.ToArray());

                await dbContext.SaveChangesAsync();
                Log.Information("StoreAlertsInformationAsync succeeded");
            }
        }

        #endregion

        // PER SCAN COMPONENT: implement DropXXXIncompleteWebScanDataAsync methods
        private async Task DropSyntexIncompleteWebScanDataAsync(
            Guid scanId,
            ScanContext dbContext,
            SiteCollection site,
            Web web)
        {
            foreach (var syntexListResult in await dbContext.SyntexLists
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.SyntexLists.Remove(syntexListResult);
            }

            foreach (var syntexContentTypeFieldResult in await dbContext.SyntexContentTypeFields
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.SyntexContentTypeFields.Remove(syntexContentTypeFieldResult);
            }

            foreach (var syntexContentTypeResult in await dbContext.SyntexContentTypes
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.SyntexContentTypes.Remove(syntexContentTypeResult);
            }

            foreach (var syntexFieldResult in await dbContext.SyntexFields
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.SyntexFields.Remove(syntexFieldResult);
            }

            foreach (var syntexModelUsage in await dbContext.SyntexModelUsage
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.SyntexModelUsage.Remove(syntexModelUsage);
            }

            foreach (var syntexFileType in await dbContext.SyntexFileTypes
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.SyntexFileTypes.Remove(syntexFileType);
            }

            foreach (var syntexTermSet in await dbContext.SyntexTermSets.Where(p => p.ScanId == scanId).ToListAsync())
            {
                dbContext.SyntexTermSets.Remove(syntexTermSet);
            }

            Log.Information(
                "Consolidating assessment {ScanId}: dropping Syntex results for web {SiteCollection}{Web}",
                scanId,
                site.SiteUrl,
                web.WebUrl);
        }

        private async Task DropWorkflowIncompleteWebScanDataAsync(
            Guid scanId,
            ScanContext dbContext,
            SiteCollection site,
            Web web)
        {
            foreach (var workflow in await dbContext.Workflows
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.Workflows.Remove(workflow);
            }

            Log.Information(
                "Consolidating assessment {ScanId}: dropping Workflow results for web {SiteCollection}{Web}",
                scanId,
                site.SiteUrl,
                web.WebUrl);
        }

        private async Task DropInfoPathIncompleteWebScanDataAsync(
            Guid scanId,
            ScanContext dbContext,
            SiteCollection site,
            Web web)
        {
            foreach (var infoPath in await dbContext.ClassicInfoPath
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.ClassicInfoPath.Remove(infoPath);
            }

            Log.Information(
                "Consolidating assessment {ScanId}: dropping InfoPath results for web {SiteCollection}{Web}",
                scanId,
                site.SiteUrl,
                web.WebUrl);
        }

        private async Task DropClassicIncompleteWebScanDataAsync(
            Guid scanId,
            ScanContext dbContext,
            SiteCollection site,
            Web web)
        {
            foreach (var workflow in await dbContext.Workflows
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.Workflows.Remove(workflow);
            }

            foreach (var infoPath in await dbContext.ClassicInfoPath
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.ClassicInfoPath.Remove(infoPath);
            }

            foreach (var page in await dbContext.ClassicPages
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.ClassicPages.Remove(page);
            }

            foreach (var pageWebPart in await dbContext.ClassicPageWebParts
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.ClassicPageWebParts.Remove(pageWebPart);
            }

            foreach (var list in await dbContext.ClassicLists
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.ClassicLists.Remove(list);
            }

            foreach (var list in await dbContext.ClassicUserCustomActions
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.ClassicUserCustomActions.Remove(list);
            }

            foreach (var list in await dbContext.ClassicExtensibilities
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.ClassicExtensibilities.Remove(list);
            }

            foreach (var list in await dbContext.ClassicWebSummaries
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.ClassicWebSummaries.Remove(list);
            }

            foreach (var list in await dbContext.ClassicSiteSummaries
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl)
                         .ToListAsync())
            {
                dbContext.ClassicSiteSummaries.Remove(list);
            }

            Log.Information(
                "Consolidating assessment {ScanId}: dropping Classic results for web {SiteCollection}{Web}",
                scanId,
                site.SiteUrl,
                web.WebUrl);
        }

        private async Task DropAddInIncompleteWebScanDataAsync(
            Guid scanId,
            ScanContext dbContext,
            SiteCollection site,
            Web web)
        {
            foreach (var addIns in await dbContext.ClassicAddIns
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.ClassicAddIns.Remove(addIns);
            }

            Log.Information(
                "Consolidating assessment {ScanId}: dropping Add-In results for web {SiteCollection}{Web}",
                scanId,
                site.SiteUrl,
                web.WebUrl);
        }

        private async Task DropAlertsIncompleteWebScanDataAsync(
            Guid scanId,
            ScanContext dbContext,
            SiteCollection site,
            Web web)
        {
            foreach (var alert in await dbContext.Alerts
                         .Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl)
                         .ToListAsync())
            {
                dbContext.Alerts.Remove(alert);
            }

            Log.Information(
                "Consolidating assessment {ScanId}: dropping Alerts results for web {SiteCollection}{Web}",
                scanId,
                site.SiteUrl,
                web.WebUrl);
        }

#if DEBUG
        private async Task DropTestIncompleteWebScanDataAsync(Guid scanId, ScanContext dbContext, SiteCollection site, Web web)
        {
            foreach (var testResult in await dbContext.TestDelays.Where(p => p.ScanId == scanId && p.SiteUrl == site.SiteUrl && p.WebUrl == web.WebUrl).ToListAsync())
            {
                dbContext.TestDelays.Remove(testResult);
                Log.Information("Consolidating assessment {ScanId}: dropping test results for web {SiteCollection}{Web}", scanId, site.SiteUrl, web.WebUrl);
            }
        }
#endif

        #endregion
    }
}