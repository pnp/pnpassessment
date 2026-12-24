using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Contracts.Module;
#nullable enable
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PnP.Scanning.Core.ClassicPages.Analysis.Audit;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Audit;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;


namespace PnP.Scanning.Core.Storage.Pipeline;

/// <summary>
/// Stores assessment-scoped immutable evidence, phase state, and bound analysis results transactionally.
/// </summary>
internal sealed partial class PipelineStore
{
    private const string MaterializedRunIdProperty = "ClassicMaterializedRunId";
    private const string MaterializedReportDigestProperty = "ClassicMaterializedReportDigest";
    internal const string MaterializedVersionProperty = "ClassicMaterializedVersion";
    internal const string CurrentMaterializedVersion = "3";
    private int materializeExecutionsForTesting;
    internal int MaterializeExecutionsForTesting => Volatile.Read(ref materializeExecutionsForTesting);

    /// <summary>
    /// Ensures compatibility tables are ready for report export: avoids rebuilding already-materialized v2 projections
    /// matching the current materialization policy version, refreshes older projections once on upgrade (rechecking
    /// inside the serialized write transaction so concurrent exports never rebuild twice), and skips materialization
    /// for finished format v1 assessments.
    /// </summary>
    internal async Task EnsureClassicReportReadyAsync(Guid assessmentId, Guid runId, CancellationToken token)
    {
        using (await EnterReadAsync(assessmentId, token))
        using (ScanContext db = CreateContext(assessmentId, readOnly: true))
        {
            PhaseRunRow phase = await db.PhaseRuns.AsNoTracking()
                .SingleOrDefaultAsync(x => x.RunId == runId, token)
                ?? throw new InvalidOperationException("The selected assessment has no completed analysis run.");
            if (phase.Status != ScanStatus.Finished || phase.ModuleKey != "classicpage")
                throw new InvalidOperationException("Classic reporting requires a completed analysis.");
            AnalysisRunRow run = await db.AnalysisRuns.AsNoTracking()
                .SingleOrDefaultAsync(x => x.AnalysisRunId == runId, token)
                ?? throw new InvalidOperationException("The selected assessment has no completed analysis run.");
            SourceSnapshotRow snapshot = await db.SourceSnapshots.AsNoTracking()
                .SingleAsync(x => x.SnapshotId == run.SnapshotId, token);

            if (snapshot.FormatVersion == SnapshotManifest.LegacyFormatVersion)
            {
                if (!snapshot.IsSealed || run.ReportDigest == null)
                    throw new SnapshotIntegrityException("Legacy format v1 export requires a sealed snapshot and published report.");
                return;
            }

            if (await IsAlreadyMaterializedAsync(db, assessmentId, runId, run.ReportDigest, token))
                return;
        }

        await MaterializeClassicAsync(assessmentId, runId, token, skipIfCurrent: true);
    }

    private static async Task<bool> IsAlreadyMaterializedAsync(
        ScanContext db,
        Guid assessmentId,
        Guid runId,
        string? reportDigest,
        CancellationToken token)
    {
        if (reportDigest == null) return false;
        Dictionary<string, string> markers = await db.Properties.AsNoTracking()
            .Where(p => p.ScanId == assessmentId &&
                        (p.Name == MaterializedRunIdProperty ||
                         p.Name == MaterializedReportDigestProperty ||
                         p.Name == MaterializedVersionProperty))
            .ToDictionaryAsync(p => p.Name, p => p.Value, StringComparer.Ordinal, token);

        return markers.TryGetValue(MaterializedRunIdProperty, out string? savedRunId) &&
               string.Equals(savedRunId, runId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
               markers.TryGetValue(MaterializedReportDigestProperty, out string? savedDigest) &&
               string.Equals(savedDigest, reportDigest, StringComparison.Ordinal) &&
               markers.TryGetValue(MaterializedVersionProperty, out string? savedVersion) &&
               string.Equals(savedVersion, CurrentMaterializedVersion, StringComparison.Ordinal);
    }

    /// <summary>
    /// Atomically validates and materializes immutable per-Web compatibility output into existing assessment report
    /// tables in bounded O(1 Web) memory with batched EF Core change-tracker clears.
    /// </summary>
    internal Task<bool> MaterializeClassicAsync(
        Guid assessment,
        Guid runId,
        CancellationToken token,
        bool skipIfCurrent = false) =>
        WriteAsync(
            assessment,
            async db =>
            {
                PhaseRunRow phase = await db.PhaseRuns.AsNoTracking().SingleAsync(x => x.RunId == runId, token);
                if (phase.Status != ScanStatus.Finished || phase.ModuleKey != "classicpage")
                    throw new InvalidOperationException("Classic reporting requires a completed analysis.");
                AnalysisRunRow analysisRun = await db.AnalysisRuns.AsNoTracking()
                    .SingleAsync(x => x.AnalysisRunId == runId, token);
                if (skipIfCurrent &&
                    await IsAlreadyMaterializedAsync(db, assessment, runId, analysisRun.ReportDigest, token))
                    return false;

                Interlocked.Increment(ref materializeExecutionsForTesting);
                using PinnedManifest manifest = await AnalysisManifestAsync(db, runId, token);
                await VerifyReportsDigestAsync(db, runId, token);
                string reportDigest = analysisRun.ReportDigest!;

                AnalysisReportRowEntry scopeEntry = await db.AnalysisReportRows.AsNoTracking()
                    .SingleOrDefaultAsync(
                        x => x.AnalysisRunId == runId && x.Kind == ClassicCompatibility.ScopeKind,
                        token) ?? throw new SnapshotIntegrityException("Classic compatibility scope publication is missing.");
                ClassicCompatibilityScopePayload scopePayload =
                    new VersionedJson(scopeEntry.PayloadJson).DeserializeValue<ClassicCompatibilityScopePayload>() ??
                    throw new SnapshotIntegrityException("Classic compatibility scope publication is missing.");

                // Clear all compatibility tables upfront inside the single atomic transaction.
                await db.ClassicLists.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.ClassicInfoPath.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.Workflows.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.ClassicExtensibilities.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.ClassicUserCustomActions.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.ClassicPages.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.ClassicPageWebParts.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.ClassicPageDiscoveries.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.SPFiles.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.ClassicWebSummaries.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.SiteCollections.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.Webs.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.ClassicWebPartUniques.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.ClassicPublishingSiteSummaries.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.ClassicSiteSummaries.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);
                await db.ClassicPageAuditUsages.Where(x => x.ScanId == assessment).ExecuteDeleteAsync(token);

                // Write scope-level discovery and SiteCollections in bounded batches.
                await AddBatchedAsync(db, db.ClassicPageDiscoveries, scopePayload.ScopeDiscovery, token);
                await AddBatchedAsync(
                    db,
                    db.SiteCollections,
                    scopePayload.Scope.SiteCollections.Select(site => new SiteCollection
                    {
                        ScanId = assessment,
                        SiteUrl = site.SiteUrl,
                        Status = site.State.Succeeded ? SiteWebStatus.Finished : SiteWebStatus.Failed,
                        Error = site.State.Error,
                    }),
                    token);

                Dictionary<string, int> omittedCounts = new(StringComparer.Ordinal);

                // Keyset-stream per-Web publication rows one Web at a time (closing each reader before SaveChangesAsync).
                string? afterWebKey = null;
                while (true)
                {
                    IQueryable<AnalysisReportRowEntry> webQuery = db.AnalysisReportRows.AsNoTracking()
                        .Where(x => x.AnalysisRunId == runId && x.Kind == ClassicCompatibility.WebKind);
                    if (afterWebKey != null)
                        webQuery = webQuery.Where(x => string.Compare(EF.Functions.Collate(x.RowKey, "BINARY"), afterWebKey) > 0);
                    AnalysisReportRowEntry? entry = await webQuery
                        .OrderBy(x => EF.Functions.Collate(x.RowKey, "BINARY"))
                        .FirstOrDefaultAsync(token);
                    if (entry == null) break;
                    afterWebKey = entry.RowKey;

                    ClassicCompatibilityWebPayload webPayload =
                        new VersionedJson(entry.PayloadJson).DeserializeValue<ClassicCompatibilityWebPayload>() ??
                        throw new SnapshotIntegrityException("Classic compatibility Web publication is missing.");

                    ClassicPage[] legacyPages = ClassicCompatibility.LegacyPages(
                        webPayload.Pages,
                        out ClassicPageOmission[] omitted);
                    foreach (ClassicPageOmission item in omitted)
                        omittedCounts[item.Reason] = omittedCounts.GetValueOrDefault(item.Reason) + 1;

                    ClassicWebSummary? existingSummary = null;
                    string? componentFailure = null;
                    if (webPayload.Components is ClassicComponentSource component)
                    {
                        foreach (KeyValuePair<string, JsonElement[]> rows in component.Rows)
                            if (rows.Value.Any(value => value.GetProperty("ScanId").GetGuid() != assessment ||
                                                        value.GetProperty("SiteUrl").GetString() != component.SiteUrl ||
                                                        value.GetProperty("WebUrl").GetString() != component.WebUrl))
                                throw new SnapshotIntegrityException("Classic component rows have foreign ownership.");

                        if (!component.State.Succeeded && component.State.Status != "NotAttempted")
                            componentFailure = "Classic components " + component.State.Status + ": " +
                                               component.State.Error;

                        T[] Components<T>() =>
                            (component.Rows.GetValueOrDefault(typeof(T).Name) ?? [])
                            .Select(value => value.Deserialize<T>()!)
                            .ToArray();

                        await AddBatchedAsync(db, db.ClassicLists, Components<ClassicList>(), token);
                        await AddBatchedAsync(db, db.ClassicInfoPath, Components<ClassicInfoPath>(), token);
                        await AddBatchedAsync(db, db.Workflows, Components<Workflow>(), token);
                        await AddBatchedAsync(db, db.ClassicExtensibilities, Components<ClassicExtensibility>(), token);
                        await AddBatchedAsync(db, db.ClassicUserCustomActions, Components<ClassicUserCustomAction>(), token);
                        existingSummary = Components<ClassicWebSummary>().SingleOrDefault();
                    }

                    await AddBatchedAsync(db, db.ClassicPages, legacyPages, token);
                    await AddBatchedAsync(db, db.ClassicPageWebParts, webPayload.Parts, token);
                    await AddBatchedAsync(db, db.ClassicPageDiscoveries, webPayload.Discovery, token);
                    await AddBatchedAsync(db, db.SPFiles, webPayload.Files, token);

                    db.ClassicWebSummaries.Add(
                        ClassicCompatibility.BuildWeb(
                            assessment,
                            webPayload.Web,
                            legacyPages,
                            webPayload.Discovery,
                            existingSummary));
                    db.Webs.Add(
                        new Web
                        {
                            ScanId = assessment,
                            SiteUrl = webPayload.Web.SiteUrl,
                            WebUrl = webPayload.Web.WebUrl,
                            WebUrlAbsolute = webPayload.Web.SiteUrl.TrimEnd('/') +
                                             (webPayload.Web.WebUrl == "/" ? "" : webPayload.Web.WebUrl),
                            Template = webPayload.Web.WebTemplate,
                            Status = webPayload.Web.State.Succeeded && componentFailure == null
                                ? SiteWebStatus.Finished
                                : SiteWebStatus.Failed,
                            Error = webPayload.Web.State.Error ?? componentFailure,
                        });
                    await db.SaveChangesAsync(token);
                    db.ChangeTracker.Clear();
                }

                foreach (KeyValuePair<string, int> leftOut in omittedCounts)
                    Serilog.Log.Warning(
                        "{Count} classic page(s) were left out of the report tables of assessment {AssessmentId} ({Reason}); the report export lists each one in {File}",
                        leftOut.Value,
                        assessment,
                        leftOut.Key,
                        ClassicReportCsvProjection.OmittedCsv);

                // Keyset-stream chunked non-Page discovery rows (Scope/Pagination/Reference/Gap) into ClassicPageDiscoveries.
                string? afterDiscoveryKey = null;
                while (true)
                {
                    IQueryable<AnalysisReportRowEntry> discoveryQuery = db.AnalysisReportRows.AsNoTracking()
                        .Where(x => x.AnalysisRunId == runId && x.Kind == ClassicCompatibility.DiscoveryKind);
                    if (afterDiscoveryKey != null)
                        discoveryQuery = discoveryQuery.Where(x =>
                            string.Compare(EF.Functions.Collate(x.RowKey, "BINARY"), afterDiscoveryKey) > 0);
                    AnalysisReportRowEntry? discoveryEntry = await discoveryQuery
                        .OrderBy(x => EF.Functions.Collate(x.RowKey, "BINARY"))
                        .FirstOrDefaultAsync(token);
                    if (discoveryEntry == null) break;
                    afterDiscoveryKey = discoveryEntry.RowKey;

                    ClassicPageDiscovery[] chunk =
                        new VersionedJson(discoveryEntry.PayloadJson).DeserializeValue<ClassicPageDiscovery[]>() ?? [];
                    await AddBatchedAsync(db, db.ClassicPageDiscoveries, chunk, token);
                }

                if (!scopePayload.Scope.Options.SkipUsageInformation)
                {
                    List<ClassicPageAuditChunkSource> chunks = [];
                    SnapshotSeal seal = await ReadSealAsync(db, phase.SnapshotId, token);
                    foreach (Guid auditChunkId in scopePayload.AuditChunkObservationIds ?? [])
                    {
                        SourceRecord source = await ReadSelectedObservationAsync(
                            db,
                            seal,
                            auditChunkId,
                            manifest,
                            token);
                        if (CollectionJson.Kind(source) == "AuditChunk")
                            chunks.Add(CollectionJson.Read<ClassicPageAuditChunkSource>(source.Artifact.GetBytes()));
                    }

                    int succeeded = chunks.Count(x => x.Status == "succeeded");
                    string status = succeeded == chunks.Count && succeeded > 0
                        ? "succeeded"
                        : succeeded > 0
                            ? "partial"
                            : chunks.All(x => x.Status == "skipped")
                                ? "skipped"
                                : "failed";
                    string skipReason = string.Join("; ", chunks.Where(x => x.Error != null).Select(x => x.Error));

                    await MaterializeAuditUsageInSqliteAsync(
                        db,
                        assessment,
                        runId,
                        scopePayload.Scope,
                        status,
                        skipReason,
                        token);
                }

                await StorageManager.ComputeAndStoreWebPageRollupsAsync(db, assessment);
                await StorageManager.PopulateWebPartUniqueAsync(db, assessment, ClassicCompatibility.MappingManager);
                await StorageManager.PopulatePublishingSiteSummaryAsync(db, assessment);

                // Stream ClassicWebSummaries ordered by SiteUrl into a running scalar accumulator (O(1) RAM even for sites with thousands of subwebs).
                string? currentSiteUrl = null;
                ClassicCompatibility.SiteSummaryAccumulator siteAccumulator = new();
                int bufferedSites = 0;
                await foreach (ClassicWebSummary webSummary in db.ClassicWebSummaries.AsNoTracking()
                                   .Where(x => x.ScanId == assessment)
                                   .OrderBy(x => x.SiteUrl)
                                   .AsAsyncEnumerable()
                                   .WithCancellation(token))
                {
                    if (currentSiteUrl != null && currentSiteUrl != webSummary.SiteUrl)
                    {
                        db.ClassicSiteSummaries.Add(siteAccumulator.Build(assessment, currentSiteUrl));
                        siteAccumulator.Reset();
                        if (++bufferedSites >= 200)
                        {
                            await db.SaveChangesAsync(token);
                            db.ChangeTracker.Clear();
                            bufferedSites = 0;
                        }
                    }

                    currentSiteUrl = webSummary.SiteUrl;
                    siteAccumulator.Add(webSummary);
                }

                if (currentSiteUrl != null && siteAccumulator.WebCount > 0)
                {
                    db.ClassicSiteSummaries.Add(siteAccumulator.Build(assessment, currentSiteUrl));
                    bufferedSites++;
                }

                if (bufferedSites > 0)
                {
                    await db.SaveChangesAsync(token);
                    db.ChangeTracker.Clear();
                }

                Scan scan = await db.Scans.SingleAsync(x => x.ScanId == assessment, token);
                scan.CLIMode = Services.Mode.Classic.ToString();
                scan.PreScanStatus = scan.PostScanStatus = SiteWebStatus.Finished;

                // Record the exact materialized run + report digest + version so repeated exports reuse tables read-only.
                await db.Properties
                    .Where(p => p.ScanId == assessment &&
                                (p.Name == MaterializedRunIdProperty ||
                                 p.Name == MaterializedReportDigestProperty ||
                                 p.Name == MaterializedVersionProperty))
                    .ExecuteDeleteAsync(token);
                db.Properties.Add(new Property
                {
                    ScanId = assessment,
                    Name = MaterializedRunIdProperty,
                    Type = "System.String",
                    Value = runId.ToString("D"),
                });
                db.Properties.Add(new Property
                {
                    ScanId = assessment,
                    Name = MaterializedReportDigestProperty,
                    Type = "System.String",
                    Value = reportDigest,
                });
                db.Properties.Add(new Property
                {
                    ScanId = assessment,
                    Name = MaterializedVersionProperty,
                    Type = "System.String",
                    Value = CurrentMaterializedVersion,
                });
                return true;
            },
            token);

    /// <summary>
    /// Aggregates ClassicCompatibilityAudit chunks using SQLite TEMP tables and O(path-depth) site prefix lookup
    /// so audit materialization uses bounded O(1) memory even with hundreds of thousands of locators.
    /// </summary>
    private static async Task MaterializeAuditUsageInSqliteAsync(
        ScanContext db,
        Guid assessment,
        Guid runId,
        ClassicCollectionScope scope,
        string status,
        string skipReason,
        CancellationToken token)
    {
        Dictionary<string, string> siteLookup = BuildSitePrefixLookup(scope.SiteCollectionUrls);
        DbConnection connection = db.Database.GetDbConnection();
        DbTransaction? tx = db.Database.CurrentTransaction?.GetDbTransaction();

        static async Task ExecAsync(DbConnection conn, DbTransaction? txn, string sql, CancellationToken ct)
        {
            using DbCommand cmd = conn.CreateCommand();
            cmd.Transaction = txn;
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await ExecAsync(connection, tx, "PRAGMA temp_store = FILE;", token);
        await ExecAsync(connection, tx, "DROP TABLE IF EXISTS temp._audit_agg; DROP TABLE IF EXISTS temp._audit_users;", token);
        await ExecAsync(
            connection,
            tx,
            """
            CREATE TEMP TABLE _audit_agg (
                LocatorKey TEXT PRIMARY KEY,
                OwnerSite TEXT NOT NULL,
                DisplayLocator TEXT NOT NULL,
                Views INTEGER NOT NULL,
                Creates INTEGER NOT NULL,
                Edits INTEGER NOT NULL
            );
            CREATE TEMP TABLE _audit_users (
                LocatorKey TEXT NOT NULL,
                UserHash TEXT NOT NULL,
                PRIMARY KEY (LocatorKey, UserHash)
            );
            CREATE INDEX temp.idx_audit_agg_site ON _audit_agg (OwnerSite);
            """,
            token);

        try
        {
            using DbCommand upsertAgg = connection.CreateCommand();
            upsertAgg.Transaction = tx;
            upsertAgg.CommandText =
                """
                INSERT INTO temp._audit_agg (LocatorKey, OwnerSite, DisplayLocator, Views, Creates, Edits)
                VALUES ($k, $s, $d, $v, $c, $e)
                ON CONFLICT(LocatorKey) DO UPDATE SET
                    Views = Views + excluded.Views,
                    Creates = Creates + excluded.Creates,
                    Edits = Edits + excluded.Edits;
                """;
            DbParameter pKey = AddParam(upsertAgg, "$k");
            DbParameter pSite = AddParam(upsertAgg, "$s");
            DbParameter pDisp = AddParam(upsertAgg, "$d");
            DbParameter pViews = AddParam(upsertAgg, "$v");
            DbParameter pCreates = AddParam(upsertAgg, "$c");
            DbParameter pEdits = AddParam(upsertAgg, "$e");

            using DbCommand insertUser = connection.CreateCommand();
            insertUser.Transaction = tx;
            insertUser.CommandText =
                "INSERT OR IGNORE INTO temp._audit_users (LocatorKey, UserHash) VALUES ($k, $u);";
            DbParameter pUserKey = AddParam(insertUser, "$k");
            DbParameter pUserHash = AddParam(insertUser, "$u");

            Lazy<string?> uniqueAuthority = new(() => TryResolveUniqueAuditAuthority(scope.SiteCollectionUrls));
            HashSet<string>? declaredSitePaths = null;
            long skippedLocators = 0;
            Dictionary<string, long> skippedByReason = new(StringComparer.Ordinal);
            List<string> skippedFingerprints = new(3);

            void RecordSkippedLocator(string? raw, string reasonCode, long recordCount = 1)
            {
                skippedLocators += recordCount;
                skippedByReason[reasonCode] = skippedByReason.GetValueOrDefault(reasonCode) + recordCount;
                if (skippedFingerprints.Count < 3)
                {
                    string hash = string.IsNullOrEmpty(raw)
                        ? "empty"
                        : Convert.ToHexString(
                            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)))[..12];
                    skippedFingerprints.Add($"{reasonCode}:{hash}");
                }
            }

            await foreach (AnalysisReportRowEntry auditEntry in db.AnalysisReportRows.AsNoTracking()
                               .Where(x => x.AnalysisRunId == runId && x.Kind == ClassicCompatibility.AuditKind)
                               .OrderBy(x => x.RowKey)
                               .AsAsyncEnumerable()
                               .WithCancellation(token))
            {
                ClassicAuditPageStats[] chunkStats =
                    new VersionedJson(auditEntry.PayloadJson).DeserializeValue<ClassicAuditPageStats[]>() ?? [];
                foreach (ClassicAuditPageStats stat in chunkStats)
                {
                    long recordCount = (long)stat.Views + stat.Creates + stat.Edits;
                    if (recordCount <= 0) continue;
                    if (!TryNormalizeAuditLocator(stat.PageUrl, uniqueAuthority, out string? locator, out string? errorCode))
                    {
                        if (errorCode == "ambiguous_server_relative_authority")
                        {
                            declaredSitePaths ??= BuildSitePathPrefixSet(scope.SiteCollectionUrls);
                            if (!CouldMatchAnyDeclaredSitePath(stat.PageUrl, declaredSitePaths))
                                continue;
                        }

                        RecordSkippedLocator(stat.PageUrl, errorCode!, recordCount);
                        continue;
                    }

                    string? ownerSite = ResolveOwnerSite(locator!, siteLookup);
                    if (ownerSite == null) continue;
                    string locatorKey = ClassicPageAuditAnalysis.AuditUriKey(locator!);

                    pKey.Value = locatorKey;
                    pSite.Value = ownerSite;
                    pDisp.Value = locator!;
                    pViews.Value = stat.Views;
                    pCreates.Value = stat.Creates;
                    pEdits.Value = stat.Edits;
                    await upsertAgg.ExecuteNonQueryAsync(token);

                    foreach (string user in stat.UserHashes)
                    {
                        pUserKey.Value = locatorKey;
                        pUserHash.Value = user;
                        await insertUser.ExecuteNonQueryAsync(token);
                    }
                }
            }

            // Keyset-paginate temp._audit_agg in 500-row batches, closing each reader before SaveChangesAsync + Clear.
            HashSet<string> sitesWithStats = new(StringComparer.OrdinalIgnoreCase);
            string? afterKey = null;
            while (true)
            {
                List<ClassicPageAuditUsage> batch = new(500);
                string? lastKey = null;
                int readCount = 0;
                using (DbCommand readAgg = connection.CreateCommand())
                {
                    readAgg.Transaction = tx;
                    readAgg.CommandText = afterKey == null
                        ? """
                          SELECT a.LocatorKey, a.OwnerSite, a.DisplayLocator, a.Views, a.Creates, a.Edits,
                                 MIN((SELECT COUNT(*) FROM temp._audit_users u WHERE u.LocatorKey = a.LocatorKey), 10000)
                          FROM temp._audit_agg a
                          ORDER BY a.LocatorKey
                          LIMIT 500;
                          """
                        : """
                          SELECT a.LocatorKey, a.OwnerSite, a.DisplayLocator, a.Views, a.Creates, a.Edits,
                                 MIN((SELECT COUNT(*) FROM temp._audit_users u WHERE u.LocatorKey = a.LocatorKey), 10000)
                          FROM temp._audit_agg a
                          WHERE a.LocatorKey > $afterKey
                          ORDER BY a.LocatorKey
                          LIMIT 500;
                          """;
                    if (afterKey != null)
                        AddParam(readAgg, "$afterKey").Value = afterKey;
                    using DbDataReader reader = await readAgg.ExecuteReaderAsync(token);
                    while (await reader.ReadAsync(token))
                    {
                        readCount++;
                        lastKey = reader.GetString(0);
                        string ownerSite = reader.GetString(1);
                        string displayLocator = reader.GetString(2);
                        if (!TryAuditServerRelativeLocator(displayLocator, out string? pageRelativeUrl))
                        {
                            RecordSkippedLocator(displayLocator, "invalid_https_locator");
                            continue;
                        }

                        sitesWithStats.Add(ownerSite);
                        batch.Add(new ClassicPageAuditUsage
                        {
                            ScanId = assessment,
                            SiteUrl = ownerSite,
                            WebUrl = "/",
                            PageUrl = pageRelativeUrl!,
                            AuditWindowStart = scope.AuditWindowStart,
                            AuditWindowEnd = scope.AuditWindowEnd,
                            QueryStatus = status,
                            SkipReason = skipReason,
                            AuditViewsCount = reader.GetInt32(3),
                            AuditCreatesCount = reader.GetInt32(4),
                            AuditEditsCount = reader.GetInt32(5),
                            AuditUniqueUsers = reader.GetInt32(6),
                        });
                    }
                }

                if (batch.Count > 0)
                {
                    db.ClassicPageAuditUsages.AddRange(batch);
                    await db.SaveChangesAsync(token);
                    db.ChangeTracker.Clear();
                }

                if (readCount < 500 || lastKey == null) break;
                afterKey = lastKey;
            }

            int buffered = 0;
            foreach (string site in scope.SiteCollectionUrls)
            {
                if (!sitesWithStats.Contains(site) || status == "partial")
                {
                    if (!TryAuditServerRelativeLocator(site, out string? siteRelativeUrl))
                    {
                        RecordSkippedLocator(site, "invalid_site_url");
                        continue;
                    }

                    db.ClassicPageAuditUsages.Add(new ClassicPageAuditUsage
                    {
                        ScanId = assessment,
                        SiteUrl = site,
                        WebUrl = "/",
                        PageUrl = siteRelativeUrl!,
                        AuditWindowStart = scope.AuditWindowStart,
                        AuditWindowEnd = scope.AuditWindowEnd,
                        QueryStatus = status,
                        SkipReason = skipReason,
                    });
                    if (++buffered >= 500)
                    {
                        await db.SaveChangesAsync(token);
                        db.ChangeTracker.Clear();
                        buffered = 0;
                    }
                }
            }

            if (buffered > 0)
            {
                await db.SaveChangesAsync(token);
                db.ChangeTracker.Clear();
            }

            if (skippedLocators > 0)
            {
                string reasons = string.Join(
                    ", ",
                    skippedByReason.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
                Serilog.Log.Warning(
                    "[Audit] skipped {SkippedCount} malformed or unattributable audit locator(s) during usage materialization for assessment {ScanId} ({Reasons}; fingerprints={Fingerprints})",
                    skippedLocators,
                    assessment,
                    reasons,
                    string.Join(",", skippedFingerprints));
            }
        }
        finally
        {
            await ExecAsync(
                connection,
                tx,
                "DROP TABLE IF EXISTS temp._audit_agg; DROP TABLE IF EXISTS temp._audit_users;",
                CancellationToken.None);
        }
    }

    private static DbParameter AddParam(DbCommand cmd, string name)
    {
        DbParameter parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        cmd.Parameters.Add(parameter);
        return parameter;
    }

    /// <summary>
    /// Normalizes a site URL or URL prefix (authority + path before query/fragment) for consistent ownership matching
    /// across decoded and percent-encoded non-ASCII site paths (e.g. <c>/sites/café</c> vs <c>/sites/caf%C3%A9</c>)
    /// while preserving literal <c>/</c> segment boundaries (<c>%2F</c> is never turned into a separator).
    /// </summary>
    internal static string NormalizeOwnerSiteKey(string url)
    {
        if (TryCanonicalizeAuditLocator(url, out string? canonical))
            url = canonical!;
        int end = url.IndexOfAny(['?', '#']);
        string raw = (end < 0 ? url : url[..end]).TrimEnd('/');
        int schemeIdx = raw.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx < 0)
            return raw.ToLowerInvariant();
        int pathStart = raw.IndexOf('/', schemeIdx + 3);
        if (pathStart < 0)
            return raw.ToLowerInvariant();
        string authority = raw[..pathStart].ToLowerInvariant();
        string[] segments = raw[(pathStart + 1)..].Split('/');
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i].Contains('%'))
            {
                // Decode per segment except encoded slashes (%2F/%2f) so segment boundaries stay invariant.
                segments[i] = DecodeSegmentPreservingEncodedSlashes(segments[i]);
            }
        }

        return authority + "/" + string.Join('/', segments).ToLowerInvariant();
    }

    private static string DecodeSegmentPreservingEncodedSlashes(string segment)
    {
        // Replace %2f/%2F temporarily only when present so Uri.UnescapeDataString never turns an encoded slash
        // inside one path segment into a segment delimiter.
        if (!segment.Contains("%2f", StringComparison.OrdinalIgnoreCase))
        {
            try { return Uri.UnescapeDataString(segment); }
            catch { return segment; }
        }

        string[] parts = System.Text.RegularExpressions.Regex.Split(segment, "%2[fF]");
        for (int i = 0; i < parts.Length; i++)
        {
            try { parts[i] = Uri.UnescapeDataString(parts[i]); }
            catch { }
        }

        return string.Join("%2f", parts);
    }

    /// <summary>Builds a case-insensitive site-prefix lookup table for O(path-depth) owner-site resolution.</summary>
    internal static Dictionary<string, string> BuildSitePrefixLookup(IEnumerable<string> siteCollectionUrls)
    {
        Dictionary<string, string> lookup = new(StringComparer.OrdinalIgnoreCase);
        foreach (string site in siteCollectionUrls)
        {
            lookup[NormalizeOwnerSiteKey(site)] = site;
        }

        return lookup;
    }

    /// <summary>
    /// Builds a normalized path-prefix set across all declared sites so an ambiguous hostless locator can be checked
    /// in O(path-depth) to exclude definite out-of-scope paths without guessing an authority.
    /// </summary>
    internal static HashSet<string> BuildSitePathPrefixSet(IEnumerable<string> siteCollectionUrls)
    {
        HashSet<string> paths = new(StringComparer.Ordinal);
        foreach (string site in siteCollectionUrls)
        {
            if (!ClassicPageAuditAnalysis.TryParseStrictHttpsLocator(site, out _, out string? suffix, out _) ||
                suffix == null)
                continue;
            int delimiter = suffix.IndexOfAny(['?', '#']);
            string rawPath = (delimiter < 0 ? suffix : suffix[..delimiter]).TrimEnd('/');
            paths.Add(ClassicPageAuditAnalysis.NormalizePathForComparison(rawPath));
        }

        return paths;
    }

    /// <summary>
    /// Returns true if a server-relative locator's path sits under at least one declared site path prefix.
    /// </summary>
    internal static bool CouldMatchAnyDeclaredSitePath(string? serverRelativeLocator, HashSet<string> declaredSitePaths)
    {
        if (string.IsNullOrEmpty(serverRelativeLocator) ||
            !serverRelativeLocator.StartsWith('/') ||
            declaredSitePaths.Count == 0)
            return false;

        int delimiter = serverRelativeLocator.IndexOfAny(['?', '#']);
        string normalized = ClassicPageAuditAnalysis.NormalizePathForComparison(
            delimiter < 0 ? serverRelativeLocator : serverRelativeLocator[..delimiter]);
        int pos = normalized.LastIndexOf('/');
        while (pos >= 0)
        {
            if (declaredSitePaths.Contains(normalized[..pos]))
                return true;
            if (pos == 0) break;
            pos = normalized[..pos].LastIndexOf('/');
        }

        return false;
    }

    /// <summary>Resolves the longest matching site-collection prefix in O(path-depth) instead of scanning all sites.</summary>
    internal static string? ResolveOwnerSite(string locator, Dictionary<string, string> siteLookup)
    {
        string normalized = NormalizeOwnerSiteKey(locator);
        int authorityEnd = normalized.IndexOf("://", StringComparison.Ordinal);
        int minSlash = authorityEnd < 0 ? 0 : authorityEnd + 3;
        int pos = normalized.LastIndexOf('/');
        while (pos >= minSlash)
        {
            string candidate = normalized[..pos];
            if (siteLookup.TryGetValue(candidate, out string? owner))
                return owner;
            pos = normalized[..pos].LastIndexOf('/');
        }

        return null;
    }

    private static async Task AddBatchedAsync<T>(
        ScanContext db,
        DbSet<T> set,
        IEnumerable<T> rows,
        CancellationToken token,
        int batchSize = 500) where T : class
    {
        int count = 0;
        foreach (T row in rows)
        {
            set.Add(row);
            if (++count >= batchSize)
            {
                await db.SaveChangesAsync(token);
                db.ChangeTracker.Clear();
                count = 0;
            }
        }

        if (count > 0)
        {
            await db.SaveChangesAsync(token);
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Resolves the sole declared HTTPS authority across the assessment's site collection URLs once in O(S)
    /// so per-locator relative audit attribution stays O(1) instead of re-parsing every site URL per locator.
    /// </summary>
    internal static string ResolveUniqueAuditAuthority(string[] sites)
    {
        string? authority = null;
        foreach (string site in sites)
        {
            if (!ClassicPageAuditAnalysis.TryParseStrictHttpsLocator(site, out Uri? uri, out _, out _))
                throw new SnapshotIntegrityException("Audit attribution requires a declared HTTPS authority.");
            string current = uri!.GetLeftPart(UriPartial.Authority);
            if (authority == null)
                authority = current;
            else if (!string.Equals(authority, current, StringComparison.OrdinalIgnoreCase))
                throw new SnapshotIntegrityException("A server-relative audit locator has no unique declared authority.");
        }

        return authority ??
               throw new SnapshotIntegrityException("A server-relative audit locator has no unique declared authority.");
    }

    /// <summary>
    /// Attributes server-relative audit addresses only to the uniquely declared HTTPS authority.
    /// Raw publication keys remain unchanged; query-addressed items are never folded into their renderer path.
    /// </summary>
    internal static string AuditCompatibilityLocator(string locator, string[] sites) =>
        AuditCompatibilityLocator(locator, new Lazy<string>(() => ResolveUniqueAuditAuthority(sites)));

    private static string AuditCompatibilityLocator(string locator, Lazy<string> uniqueAuthority)
    {
        if (!locator.StartsWith('/')) return locator;
        if (locator.StartsWith("//", StringComparison.Ordinal))
            throw new SnapshotIntegrityException("A scheme-relative audit locator has no verified owner.");
        return uniqueAuthority.Value + locator;
    }

    /// <summary>
    /// Removes only the verified HTTPS origin for legacy presentation, retaining the original path and opaque query/fragment bytes.
    /// URI parsing validates the locator but never rewrites or drops its suffix.
    /// </summary>
    internal static string AuditServerRelativeLocator(string locator)
    {
        if (!TryAuditServerRelativeLocator(locator, out string? relative))
            throw new SnapshotIntegrityException("Legacy audit presentation requires a verified HTTPS locator.");
        return relative!;
    }

    internal static string? TryResolveUniqueAuditAuthority(string[] sites)
    {
        string? authority = null;
        foreach (string site in sites)
        {
            if (!ClassicPageAuditAnalysis.TryParseStrictHttpsLocator(site, out Uri? uri, out _, out _))
                return null;
            string current = uri!.GetLeftPart(UriPartial.Authority);
            if (authority == null)
                authority = current;
            else if (!string.Equals(authority, current, StringComparison.OrdinalIgnoreCase))
                return null;
        }

        return authority;
    }

    /// <summary>
    /// Resolves and canonicalizes an audit locator (attributing server-relative paths only when the assessment has a
    /// unique declared HTTPS authority, stripping explicit default :443 ports, rejecting dot-segment path traversal,
    /// and preserving original opaque query/fragment bytes). Shared by SQLite materialization and CSV export.
    /// </summary>
    internal static bool TryNormalizeAuditLocator(
        string? locator,
        string? uniqueAuthority,
        out string? canonical,
        out string? errorCode) =>
        TryNormalizeAuditLocator(locator, new Lazy<string?>(() => uniqueAuthority), out canonical, out errorCode);

    private static bool TryNormalizeAuditLocator(
        string? locator,
        Lazy<string?> uniqueAuthority,
        out string? canonical,
        out string? errorCode)
    {
        canonical = null;
        errorCode = null;
        if (string.IsNullOrWhiteSpace(locator))
        {
            errorCode = "empty_locator";
            return false;
        }

        string candidate;
        if (locator.StartsWith('/'))
        {
            if (locator.StartsWith("//", StringComparison.Ordinal))
            {
                errorCode = "scheme_relative_locator";
                return false;
            }

            string? authority = uniqueAuthority.Value;
            if (authority == null)
            {
                errorCode = "ambiguous_server_relative_authority";
                return false;
            }

            candidate = authority + locator;
        }
        else
        {
            candidate = locator;
        }

        if (!ClassicPageAuditAnalysis.TryParseStrictHttpsLocator(
                candidate,
                out Uri? uri,
                out string? relative,
                out bool hasExplicitPath) ||
            !hasExplicitPath ||
            !ClassicPageRules.IsAspxFile(null, uri!.AbsolutePath))
        {
            errorCode = "invalid_https_locator";
            return false;
        }

        canonical = uri.GetLeftPart(UriPartial.Authority) + relative;
        return true;
    }

    /// <summary>
    /// Validates an absolute HTTPS locator (default port, no userinfo, no dot-segment traversal) and returns its
    /// authority-canonicalized form (explicit :443 removed) while preserving exact path encoding, query and fragment.
    /// </summary>
    internal static bool TryCanonicalizeAuditLocator(string? locator, out string? canonical)
    {
        canonical = null;
        if (!TryAuditServerRelativeLocator(locator, out string? relative, out Uri? uri))
            return false;
        canonical = uri!.GetLeftPart(UriPartial.Authority) + relative;
        return true;
    }

    internal static bool TryAuditServerRelativeLocator(string? locator, out string? relative) =>
        TryAuditServerRelativeLocator(locator, out relative, out _);

    private static bool TryAuditServerRelativeLocator(string? locator, out string? relative, out Uri? uri) =>
        ClassicPageAuditAnalysis.TryParseStrictHttpsLocator(locator, out uri, out relative, out _);
}