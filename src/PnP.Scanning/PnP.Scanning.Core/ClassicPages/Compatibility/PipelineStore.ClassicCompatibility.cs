using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Contracts.Module;
#nullable enable
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.ClassicPages.Analysis.Audit;
using PnP.Scanning.Core.ClassicPages.Contracts.Audit;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;


namespace PnP.Scanning.Core.Storage.Pipeline;

/// <summary>
/// Stores assessment-scoped immutable evidence, phase state, and bound analysis results transactionally.
/// </summary>
internal sealed partial class PipelineStore
{
    /// <summary>
    /// Atomically validates and materializes immutable per-Web compatibility output into existing assessment report
    /// tables in bounded O(1 Web) memory with batched EF Core change-tracker clears.
    /// </summary>
    internal Task<bool> MaterializeClassicAsync(Guid assessment, Guid runId, CancellationToken token) =>
        WriteAsync(
            assessment,
            async db =>
            {
                PinnedManifest manifest = await AnalysisManifestAsync(db, runId, token);
                PhaseRunRow phase = await db.PhaseRuns.AsNoTracking().SingleAsync(x => x.RunId == runId, token);
                if (phase.Status != ScanStatus.Finished || phase.ModuleKey != "classicpage")
                    throw new InvalidOperationException("Classic reporting requires a completed analysis.");
                await VerifyReportsDigestAsync(db, runId, token);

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

                // Stream per-Web publication rows one Web at a time so RAM stays O(1 Web).
                await foreach (AnalysisReportRowEntry entry in db.AnalysisReportRows.AsNoTracking()
                                   .Where(x => x.AnalysisRunId == runId && x.Kind == ClassicCompatibility.WebKind)
                                   .OrderBy(x => x.Ordinal)
                                   .ThenBy(x => x.RowKey)
                                   .AsAsyncEnumerable()
                                   .WithCancellation(token))
                {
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

                if (!scopePayload.Scope.Options.SkipUsageInformation)
                {
                    List<ClassicPageAuditChunkSource> chunks = [];
                    SnapshotSeal seal = await ReadSealAsync(db, phase.SnapshotId, token);
                    foreach (Guid auditChunkId in manifest.Manifest.AuditChunkObservationIds)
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

                    Dictionary<string, AuditUsageTotals> byLocator = new(ClassicPageAuditAnalysis.LocatorComparer);
                    await foreach (AnalysisReportRowEntry auditEntry in db.AnalysisReportRows.AsNoTracking()
                                       .Where(x => x.AnalysisRunId == runId && x.Kind == ClassicCompatibility.AuditKind)
                                       .OrderBy(x => x.Ordinal)
                                       .ThenBy(x => x.RowKey)
                                       .AsAsyncEnumerable()
                                       .WithCancellation(token))
                    {
                        ClassicAuditPageStats[] chunkStats =
                            new VersionedJson(auditEntry.PayloadJson).DeserializeValue<ClassicAuditPageStats[]>() ?? [];
                        foreach (ClassicAuditPageStats stat in chunkStats)
                        {
                            string locator = AuditCompatibilityLocator(stat.PageUrl, scopePayload.Scope.SiteCollectionUrls);
                            if (!byLocator.TryGetValue(locator, out AuditUsageTotals? totals))
                            {
                                totals = new();
                                byLocator.Add(locator, totals);
                            }

                            totals.Views += stat.Views;
                            totals.Creates += stat.Creates;
                            totals.Edits += stat.Edits;
                            foreach (string user in stat.UserHashes)
                                if (totals.Users.Count < 10000)
                                    totals.Users.Add(user);
                        }
                    }

                    string[] orderedSites = scopePayload.Scope.SiteCollectionUrls
                        .OrderByDescending(x => x.Length)
                        .ToArray();
                    Dictionary<string, List<(string Locator, AuditUsageTotals Totals)>> bySite =
                        new(StringComparer.OrdinalIgnoreCase);
                    foreach (KeyValuePair<string, AuditUsageTotals> pair in byLocator)
                    {
                        string? ownerSite = orderedSites.FirstOrDefault(candidate =>
                            pair.Key.StartsWith(candidate.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase));
                        if (ownerSite == null) continue;
                        if (!bySite.TryGetValue(ownerSite, out List<(string, AuditUsageTotals)>? list))
                        {
                            list = [];
                            bySite.Add(ownerSite, list);
                        }

                        list.Add((pair.Key, pair.Value));
                    }

                    int bufferedAudit = 0;
                    foreach (string site in scopePayload.Scope.SiteCollectionUrls)
                    {
                        ClassicPageAuditUsage Row(string url) =>
                            new()
                            {
                                ScanId = assessment,
                                SiteUrl = site,
                                WebUrl = "/",
                                PageUrl = AuditServerRelativeLocator(url),
                                AuditWindowStart = scopePayload.Scope.AuditWindowStart,
                                AuditWindowEnd = scopePayload.Scope.AuditWindowEnd,
                                QueryStatus = status,
                                SkipReason = skipReason,
                            };

                        List<(string Locator, AuditUsageTotals Totals)>? stats = bySite.GetValueOrDefault(site);
                        if (stats != null)
                        {
                            foreach ((string locator, AuditUsageTotals totals) in stats)
                            {
                                ClassicPageAuditUsage row = Row(locator);
                                row.AuditViewsCount = totals.Views;
                                row.AuditCreatesCount = totals.Creates;
                                row.AuditEditsCount = totals.Edits;
                                row.AuditUniqueUsers = totals.Users.Count;
                                db.ClassicPageAuditUsages.Add(row);
                                if (++bufferedAudit >= 500)
                                {
                                    await db.SaveChangesAsync(token);
                                    db.ChangeTracker.Clear();
                                    bufferedAudit = 0;
                                }
                            }
                        }

                        if (stats == null || stats.Count == 0 || status == "partial")
                        {
                            db.ClassicPageAuditUsages.Add(Row(site));
                            if (++bufferedAudit >= 500)
                            {
                                await db.SaveChangesAsync(token);
                                db.ChangeTracker.Clear();
                                bufferedAudit = 0;
                            }
                        }
                    }

                    if (bufferedAudit > 0)
                    {
                        await db.SaveChangesAsync(token);
                        db.ChangeTracker.Clear();
                    }
                }

                await StorageManager.ComputeAndStoreWebPageRollupsAsync(db, assessment);
                await StorageManager.PopulateWebPartUniqueAsync(db, assessment, ClassicCompatibility.MappingManager);
                await StorageManager.PopulatePublishingSiteSummaryAsync(db, assessment);

                // Stream ClassicWebSummaries ordered by SiteUrl to build ClassicSiteSummaries in O(1 site) RAM.
                string? currentSiteUrl = null;
                List<ClassicWebSummary> siteWebs = [];
                int bufferedSites = 0;
                await foreach (ClassicWebSummary webSummary in db.ClassicWebSummaries.AsNoTracking()
                                   .Where(x => x.ScanId == assessment)
                                   .OrderBy(x => x.SiteUrl)
                                   .AsAsyncEnumerable()
                                   .WithCancellation(token))
                {
                    if (currentSiteUrl != null && currentSiteUrl != webSummary.SiteUrl)
                    {
                        db.ClassicSiteSummaries.Add(ClassicCompatibility.BuildSite(
                            assessment,
                            currentSiteUrl,
                            siteWebs));
                        siteWebs.Clear();
                        if (++bufferedSites >= 200)
                        {
                            await db.SaveChangesAsync(token);
                            db.ChangeTracker.Clear();
                            bufferedSites = 0;
                        }
                    }

                    currentSiteUrl = webSummary.SiteUrl;
                    siteWebs.Add(webSummary);
                }

                if (currentSiteUrl != null && siteWebs.Count > 0)
                {
                    db.ClassicSiteSummaries.Add(ClassicCompatibility.BuildSite(
                        assessment,
                        currentSiteUrl,
                        siteWebs));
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
                return true;
            },
            token);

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

    private sealed class AuditUsageTotals
    {
        internal int Views;
        internal int Creates;
        internal int Edits;
        internal HashSet<string> Users { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Attributes server-relative audit addresses only to the uniquely declared HTTPS authority.
    /// Raw publication keys remain unchanged; query-addressed items are never folded into their renderer path.
    /// </summary>
    internal static string AuditCompatibilityLocator(string locator, string[] sites)
    {
        if (!locator.StartsWith('/')) return locator;
        if (locator.StartsWith("//", StringComparison.Ordinal))
            throw new SnapshotIntegrityException("A scheme-relative audit locator has no verified owner.");
        string[] authorities = sites.Select(site =>
            {
                Uri uri = new(site);
                if (uri.Scheme != "https" || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
                    throw new SnapshotIntegrityException("Audit attribution requires a declared HTTPS authority.");
                return uri.GetLeftPart(UriPartial.Authority);
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (authorities.Length != 1)
            throw new SnapshotIntegrityException("A server-relative audit locator has no unique declared authority.");
        return authorities[0] + locator;
    }

    /// <summary>
    /// Removes only the verified HTTPS origin for legacy presentation, retaining the original path and opaque query/fragment bytes.
    /// URI parsing validates the locator but never rewrites or drops its suffix.
    /// </summary>
    internal static string AuditServerRelativeLocator(string locator)
    {
        if (!Uri.TryCreate(locator, UriKind.Absolute, out Uri? uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
            throw new SnapshotIntegrityException("Legacy audit presentation requires a verified HTTPS locator.");
        int authorityStart = locator.IndexOf("://", StringComparison.Ordinal) + 3;
        int suffix = locator.IndexOfAny(['/', '?', '#'], authorityStart);
        if (suffix < 0) return "/";
        return locator[suffix] == '/' ? locator[suffix..] : "/" + locator[suffix..];
    }
}