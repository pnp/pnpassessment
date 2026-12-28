#nullable enable
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.ClassicPages.Analysis.Audit;
using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Contracts.Audit;
using PnP.Scanning.Core.ClassicPages.Contracts.Module;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Site;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Orchestration;

namespace PnP.Scanning.Core.Storage.Pipeline;

/// <summary>
/// Binds a completed native publication and audit coverage to the exact immutable analysis and source snapshot used for export.
/// </summary>
internal sealed record ClassicReportSource(
    Guid AssessmentId,
    Guid AnalysisRunId,
    Guid SnapshotId,
    ClassicCompatibilityPayload Publication,
    ClassicPageAuditChunkSource[] AuditChunks)
{
    public IReadOnlyDictionary<PageIdentity, ClassicPageMeasurements> Measurements { get; init; } =
        new Dictionary<PageIdentity, ClassicPageMeasurements>();
}

/// <summary>Aggregated audit totals for one page locator pair computed in SQLite without materializing user hash arrays.</summary>
internal readonly record struct AggregatedAuditUsage(int Views, int Creates, int Edits, int UniqueUsers);

/// <summary>
/// File-backed ephemeral SQLite index for audit statistics during streaming CSV export so memory stays O(1)
/// even for highly accessed pages with tens of thousands of distinct user hashes.
/// </summary>
internal sealed class EphemeralAuditIndex : IAsyncDisposable
{
    private readonly string path;
    private readonly SqliteConnection connection;
    private readonly SqliteCommand lookupOneAgg;
    private readonly SqliteCommand lookupOneUsers;
    private readonly SqliteCommand lookupTwoAgg;
    private readonly SqliteCommand lookupTwoUsers;
    private readonly SqliteCommand claimListItemKey;

    private EphemeralAuditIndex(string path, SqliteConnection connection, long skippedRecordCount)
    {
        this.path = path;
        this.connection = connection;
        SkippedRecordCount = skippedRecordCount;

        lookupOneAgg = connection.CreateCommand();
        lookupOneAgg.CommandText = "SELECT Views, Creates, Edits, OwnerSite FROM AuditAgg WHERE LocatorKey = $k1;";
        lookupOneAgg.Parameters.Add("$k1", SqliteType.Text);

        lookupOneUsers = connection.CreateCommand();
        lookupOneUsers.CommandText =
            $"SELECT MIN(COUNT(*), {ClassicPageAuditAnalysis.MaxUniqueUsers}) FROM AuditUsers WHERE LocatorKey = $k1;";
        lookupOneUsers.Parameters.Add("$k1", SqliteType.Text);

        lookupTwoAgg = connection.CreateCommand();
        lookupTwoAgg.CommandText =
            "SELECT COUNT(*), COALESCE(SUM(Views), 0), COALESCE(SUM(Creates), 0), COALESCE(SUM(Edits), 0) " +
            "FROM AuditAgg WHERE LocatorKey IN ($k1, $k2) AND ($o IS NULL OR OwnerSite = $o);";
        lookupTwoAgg.Parameters.Add("$k1", SqliteType.Text);
        lookupTwoAgg.Parameters.Add("$k2", SqliteType.Text);
        lookupTwoAgg.Parameters.Add("$o", SqliteType.Text);

        lookupTwoUsers = connection.CreateCommand();
        lookupTwoUsers.CommandText =
            $"SELECT MIN(COUNT(DISTINCT u.UserHash), {ClassicPageAuditAnalysis.MaxUniqueUsers}) FROM AuditUsers u " +
            "INNER JOIN AuditAgg a ON a.LocatorKey = u.LocatorKey " +
            "WHERE u.LocatorKey IN ($k1, $k2) AND ($o IS NULL OR a.OwnerSite = $o);";
        lookupTwoUsers.Parameters.Add("$k1", SqliteType.Text);
        lookupTwoUsers.Parameters.Add("$k2", SqliteType.Text);
        lookupTwoUsers.Parameters.Add("$o", SqliteType.Text);

        claimListItemKey = connection.CreateCommand();
        claimListItemKey.CommandText =
            "INSERT OR IGNORE INTO ClaimedListItemKeys (OwnerSite, AuditKey) VALUES ($o, $k);";
        claimListItemKey.Parameters.Add("$o", SqliteType.Text);
        claimListItemKey.Parameters.Add("$k", SqliteType.Text);
    }

    internal long SkippedRecordCount { get; }

    internal static async Task<EphemeralAuditIndex> BuildFromStatsAsync(
        IEnumerable<ClassicAuditPageStats> stats,
        string[] siteCollectionUrls,
        CancellationToken token,
        Guid? scanId = null)
    {
        async IAsyncEnumerable<ClassicAuditPageStats[]> SingleBatch()
        {
            await Task.CompletedTask;
            yield return stats.ToArray();
        }

        return await BuildCoreAsync(SingleBatch(), siteCollectionUrls, scanId, token);
    }

    internal static Task<EphemeralAuditIndex> BuildAsync(
        ScanContext context,
        Guid analysisRunId,
        string[] siteCollectionUrls,
        CancellationToken token,
        Guid? scanId = null) =>
        BuildAsync(context, analysisRunId, siteCollectionUrls, reportFingerprints: null, expectedAuditRows: null, token, scanId);

    internal static Task<EphemeralAuditIndex> BuildAsync(
        ScanContext context,
        Guid analysisRunId,
        string[] siteCollectionUrls,
        EphemeralFingerprintStore? reportFingerprints,
        int? expectedAuditRows,
        CancellationToken token,
        Guid? scanId = null)
    {
        Dictionary<string, string> siteLookup = PipelineStore.BuildSitePrefixLookup(siteCollectionUrls);
        HashSet<string>? declaredSitePaths = null;
        return BuildWithAuthorityAsync(
            context,
            analysisRunId,
            PipelineStore.TryResolveUniqueAuditAuthority(siteCollectionUrls),
            locator => PipelineStore.ResolveOwnerSite(locator, siteLookup),
            locator =>
            {
                declaredSitePaths ??= PipelineStore.BuildSitePathPrefixSet(siteCollectionUrls);
                return PipelineStore.CouldMatchAnyDeclaredSitePath(locator, declaredSitePaths);
            },
            reportFingerprints,
            expectedAuditRows,
            token,
            scanId);
    }

    internal static Task<EphemeralAuditIndex> BuildWithAuthorityAsync(
        ScanContext context,
        Guid analysisRunId,
        string? uniqueAuthority,
        Func<string, string?> resolveOwnerSite,
        Func<string?, bool> couldMatchAnyDeclaredSitePath,
        EphemeralFingerprintStore? reportFingerprints,
        int? expectedAuditRows,
        CancellationToken token,
        Guid? scanId = null)
    {
        async IAsyncEnumerable<ClassicAuditPageStats[]> StreamChunks()
        {
            int consumed = 0;
            await foreach (AnalysisReportRowEntry auditEntry in context.AnalysisReportRows.AsNoTracking()
                               .Where(row => row.AnalysisRunId == analysisRunId &&
                                             row.Kind == ClassicCompatibility.AuditKind)
                               .OrderBy(row => row.RowKey)
                               .AsAsyncEnumerable()
                               .WithCancellation(token))
            {
                if (reportFingerprints != null)
                    PipelineStore.VerifyConsumedReportRow(reportFingerprints, auditEntry);
                consumed++;
                yield return new VersionedJson(auditEntry.PayloadJson).DeserializeValue<ClassicAuditPageStats[]>() ?? [];
            }

            if (expectedAuditRows is int expected && consumed != expected)
                throw new SnapshotIntegrityException(
                    $"Classic audit export consumed {consumed} audit report row(s), expected {expected}.");
        }

        return BuildCoreAsync(
            StreamChunks(),
            uniqueAuthority,
            resolveOwnerSite,
            couldMatchAnyDeclaredSitePath,
            scanId,
            token);
    }

    private static Task<EphemeralAuditIndex> BuildCoreAsync(
        IAsyncEnumerable<ClassicAuditPageStats[]> statChunks,
        string[] siteCollectionUrls,
        Guid? scanId,
        CancellationToken token)
    {
        Dictionary<string, string> siteLookup = PipelineStore.BuildSitePrefixLookup(siteCollectionUrls);
        HashSet<string>? declaredSitePaths = null;
        return BuildCoreAsync(
            statChunks,
            PipelineStore.TryResolveUniqueAuditAuthority(siteCollectionUrls),
            locator => PipelineStore.ResolveOwnerSite(locator, siteLookup),
            locator =>
            {
                declaredSitePaths ??= PipelineStore.BuildSitePathPrefixSet(siteCollectionUrls);
                return PipelineStore.CouldMatchAnyDeclaredSitePath(locator, declaredSitePaths);
            },
            scanId,
            token);
    }

    private static async Task<EphemeralAuditIndex> BuildCoreAsync(
        IAsyncEnumerable<ClassicAuditPageStats[]> statChunks,
        string? uniqueAuthority,
        Func<string, string?> resolveOwnerSite,
        Func<string?, bool> couldMatchAnyDeclaredSitePath,
        Guid? scanId,
        CancellationToken token)
    {
        string tempPath = "";
        SqliteConnection conn = new("Data Source=;Pooling=False;");
        await conn.OpenAsync(token);
        try
        {
            using (SqliteCommand setup = conn.CreateCommand())
            {
                setup.CommandText =
                    """
                    PRAGMA journal_mode = OFF;
                    PRAGMA synchronous = OFF;
                    PRAGMA temp_store = FILE;
                    PRAGMA cache_size = -2000;
                    CREATE TABLE AuditAgg (
                        LocatorKey TEXT PRIMARY KEY,
                        OwnerSite TEXT NOT NULL,
                        Views INTEGER NOT NULL,
                        Creates INTEGER NOT NULL,
                        Edits INTEGER NOT NULL
                    );
                    CREATE TABLE AuditUsers (
                        LocatorKey TEXT NOT NULL,
                        UserHash TEXT NOT NULL,
                        PRIMARY KEY (LocatorKey, UserHash)
                    ) WITHOUT ROWID;
                    CREATE TABLE ClaimedListItemKeys (
                        OwnerSite TEXT NOT NULL,
                        AuditKey TEXT NOT NULL,
                        PRIMARY KEY (OwnerSite, AuditKey)
                    ) WITHOUT ROWID;
                    """;
                await setup.ExecuteNonQueryAsync(token);
            }

            using SqliteTransaction tx = conn.BeginTransaction();
            using SqliteCommand upsertAgg = conn.CreateCommand();
            upsertAgg.Transaction = tx;
            upsertAgg.CommandText =
                """
                INSERT INTO AuditAgg (LocatorKey, OwnerSite, Views, Creates, Edits)
                VALUES ($k, $o, $v, $c, $e)
                ON CONFLICT(LocatorKey) DO UPDATE SET
                    Views = Views + excluded.Views,
                    Creates = Creates + excluded.Creates,
                    Edits = Edits + excluded.Edits;
                """;
            SqliteParameter pKey = upsertAgg.Parameters.Add("$k", SqliteType.Text);
            SqliteParameter pOwner = upsertAgg.Parameters.Add("$o", SqliteType.Text);
            SqliteParameter pViews = upsertAgg.Parameters.Add("$v", SqliteType.Integer);
            SqliteParameter pCreates = upsertAgg.Parameters.Add("$c", SqliteType.Integer);
            SqliteParameter pEdits = upsertAgg.Parameters.Add("$e", SqliteType.Integer);

            using SqliteCommand insertUser = conn.CreateCommand();
            insertUser.Transaction = tx;
            insertUser.CommandText = "INSERT OR IGNORE INTO AuditUsers (LocatorKey, UserHash) VALUES ($k, $u);";
            SqliteParameter pUserKey = insertUser.Parameters.Add("$k", SqliteType.Text);
            SqliteParameter pUserHash = insertUser.Parameters.Add("$u", SqliteType.Text);

            long skippedRecords = 0;
            Dictionary<string, long>? skippedByReason = null;
            List<string>? skippedFingerprints = null;

            await foreach (ClassicAuditPageStats[] stats in statChunks.WithCancellation(token))
            {
                foreach (ClassicAuditPageStats stat in stats)
                {
                    long recordCount = (long)stat.Views + stat.Creates + stat.Edits;
                    if (recordCount <= 0)
                        continue;
                    if (!PipelineStore.TryNormalizeAuditLocator(stat.PageUrl, uniqueAuthority, out string? canonical, out string? errorCode))
                    {
                        if (errorCode == "ambiguous_server_relative_authority" &&
                            !couldMatchAnyDeclaredSitePath(stat.PageUrl))
                            continue;

                        string reason = errorCode ?? "invalid_locator";
                        skippedRecords += recordCount;
                        skippedByReason ??= new Dictionary<string, long>(StringComparer.Ordinal);
                        skippedByReason[reason] = skippedByReason.GetValueOrDefault(reason) + recordCount;
                        skippedFingerprints ??= new List<string>(3);
                        if (skippedFingerprints.Count < 3)
                        {
                            string hash = string.IsNullOrEmpty(stat.PageUrl)
                                ? "empty"
                                : Convert.ToHexString(
                                    System.Security.Cryptography.SHA256.HashData(
                                        System.Text.Encoding.UTF8.GetBytes(stat.PageUrl)))[..12];
                            skippedFingerprints.Add($"{reason}:{hash}");
                        }

                        continue;
                    }
                    string? ownerSite = resolveOwnerSite(canonical!);
                    if (ownerSite == null)
                        continue;
                    string key = ClassicPageAuditAnalysis.AuditUriKey(canonical!);
                    pKey.Value = key;
                    pOwner.Value = PipelineStore.NormalizeOwnerSiteKey(ownerSite);
                    pViews.Value = stat.Views;
                    pCreates.Value = stat.Creates;
                    pEdits.Value = stat.Edits;
                    await upsertAgg.ExecuteNonQueryAsync(token);

                    foreach (string user in stat.UserHashes)
                    {
                        pUserKey.Value = key;
                        pUserHash.Value = user;
                        await insertUser.ExecuteNonQueryAsync(token);
                    }
                }
            }

            tx.Commit();
            if (skippedRecords > 0 && skippedByReason != null)
            {
                string reasons = string.Join(
                    ", ",
                    skippedByReason.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
                if (scanId.HasValue)
                {
                    Serilog.Log.ForContext("ScanId", scanId.Value).Warning(
                        "[Audit] skipped {SkippedCount} unrecognized/unattributable Purview audit record(s) during CSV export for assessment {ScanId} ({Reasons}; sample hashes: {Fingerprints})",
                        skippedRecords,
                        scanId.Value,
                        reasons,
                        string.Join(", ", skippedFingerprints ?? []));
                }
                else
                {
                    Serilog.Log.Warning(
                        "[Audit] skipped {SkippedCount} unrecognized/unattributable Purview audit record(s) during CSV export ({Reasons}; sample hashes: {Fingerprints})",
                        skippedRecords,
                        reasons,
                        string.Join(", ", skippedFingerprints ?? []));
                }
            }

            return new EphemeralAuditIndex(tempPath, conn, skippedRecords);
        }
        catch
        {
            await conn.DisposeAsync();
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>Computes aggregated audit totals directly in SQLite without materializing user hash strings in memory.</summary>
    internal AggregatedAuditUsage? LookupAggregated(string? firstKey, string? secondKey) =>
        LookupAggregatedCore(null, firstKey, secondKey);

    /// <summary>
    /// Computes aggregated audit totals only when the audit event's resolved owning site collection matches
    /// <paramref name="expectedOwnerSite"/>, preserving exact 1:1 ownership parity with SQLite materialization.
    /// </summary>
    internal AggregatedAuditUsage? LookupAggregatedForSite(string expectedOwnerSite, string? firstKey, string? secondKey) =>
        LookupAggregatedCore(PipelineStore.NormalizeOwnerSiteKey(expectedOwnerSite), firstKey, secondKey);

    private AggregatedAuditUsage? LookupAggregatedCore(string? normalizedOwnerSite, string? firstKey, string? secondKey)
    {
        if (firstKey == null && secondKey == null) return null;
        if (firstKey == null || secondKey == null || string.Equals(firstKey, secondKey, StringComparison.Ordinal))
        {
            string key = firstKey ?? secondKey!;
            lookupOneAgg.Parameters["$k1"].Value = key;
            using SqliteDataReader reader = lookupOneAgg.ExecuteReader();
            if (!reader.Read()) return null;
            if (normalizedOwnerSite != null &&
                !string.Equals(reader.GetString(3), normalizedOwnerSite, StringComparison.Ordinal))
                return null;
            int views = reader.GetInt32(0);
            int creates = reader.GetInt32(1);
            int edits = reader.GetInt32(2);
            reader.Close();

            lookupOneUsers.Parameters["$k1"].Value = key;
            int uniqueUsers = Convert.ToInt32(lookupOneUsers.ExecuteScalar());
            return new AggregatedAuditUsage(views, creates, edits, uniqueUsers);
        }

        lookupTwoAgg.Parameters["$k1"].Value = firstKey;
        lookupTwoAgg.Parameters["$k2"].Value = secondKey;
        lookupTwoAgg.Parameters["$o"].Value = (object?)normalizedOwnerSite ?? DBNull.Value;
        using (SqliteDataReader reader = lookupTwoAgg.ExecuteReader())
        {
            if (!reader.Read() || reader.GetInt32(0) == 0) return null;
            int views = reader.GetInt32(1);
            int creates = reader.GetInt32(2);
            int edits = reader.GetInt32(3);
            reader.Close();

            lookupTwoUsers.Parameters["$k1"].Value = firstKey;
            lookupTwoUsers.Parameters["$k2"].Value = secondKey;
            lookupTwoUsers.Parameters["$o"].Value = (object?)normalizedOwnerSite ?? DBNull.Value;
            int uniqueUsers = Convert.ToInt32(lookupTwoUsers.ExecuteScalar());
            return new AggregatedAuditUsage(views, creates, edits, uniqueUsers);
        }
    }

    /// <summary>
    /// Claims exclusive site-wide audit attribution ownership for a URI-addressed <c>ListItem</c> key in O(1) RAM
    /// (backed by the ephemeral SQLite database) so two Posts lists in different webs declaring encoding-equivalent
    /// site-relative renderers never double-count the same Purview audit events.
    /// </summary>
    internal bool TryClaimListItemAuditKey(string ownerSite, string auditKey)
    {
        claimListItemKey.Parameters["$o"].Value = PipelineStore.NormalizeOwnerSiteKey(ownerSite);
        claimListItemKey.Parameters["$k"].Value = auditKey;
        return claimListItemKey.ExecuteNonQuery() > 0;
    }

    public async ValueTask DisposeAsync()
    {
        lookupOneAgg.Dispose();
        lookupOneUsers.Dispose();
        lookupTwoAgg.Dispose();
        lookupTwoUsers.Dispose();
        claimListItemKey.Dispose();
        await connection.DisposeAsync();
        TryDelete(path);
    }

    private static void TryDelete(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch
        {
            // Best-effort cleanup of temp scratch file.
        }
    }
}

/// <summary>
/// Streaming handle over a verified Classic native analysis publication so CSV export processes one Web at a time
/// in O(1 Web) memory instead of materializing the whole tenant.
/// </summary>
internal sealed class ClassicReportStream : IAsyncDisposable
{
    private readonly ScanContext context;
    private readonly EphemeralAuditIndex? auditIndex;
    private readonly IDisposable? manifestOwner;
    private readonly EphemeralFingerprintStore reportFingerprints;
    private readonly int expectedWebRows;
    private readonly int expectedWebContinuationRows;
    private readonly ClassicCompatibilityPayload? legacyV1Payload;
    private readonly Func<string, ClassicCompatibilityWebPayload, CancellationToken,
        Task<IReadOnlyDictionary<PageIdentity, ClassicPageMeasurements>>> readWebMeasurements;

    internal ClassicReportStream(
        ScanContext context,
        Guid assessmentId,
        Guid analysisRunId,
        Guid snapshotId,
        ClassicCollectionScope scope,
        ClassicPageAuditChunkSource[] auditChunks,
        EphemeralAuditIndex? auditIndex,
        IDisposable? manifestOwner,
        EphemeralFingerprintStore reportFingerprints,
        int expectedWebRows,
        int expectedWebContinuationRows,
        Func<string, ClassicCompatibilityWebPayload, CancellationToken,
            Task<IReadOnlyDictionary<PageIdentity, ClassicPageMeasurements>>> readWebMeasurements,
        ClassicCompatibilityPayload? legacyV1Payload = null,
        long parseUnrecognizedAuditRecords = 0)
    {
        this.context = context;
        AssessmentId = assessmentId;
        AnalysisRunId = analysisRunId;
        SnapshotId = snapshotId;
        Scope = scope;
        AuditChunks = auditChunks;
        this.auditIndex = auditIndex;
        this.manifestOwner = manifestOwner;
        this.reportFingerprints = reportFingerprints;
        this.expectedWebRows = expectedWebRows;
        this.expectedWebContinuationRows = expectedWebContinuationRows;
        this.readWebMeasurements = readWebMeasurements;
        this.legacyV1Payload = legacyV1Payload;
        UnrecognizedAuditRecordCount = auditIndex == null
            ? 0
            : Math.Max(0L, parseUnrecognizedAuditRecords) + auditIndex.SkippedRecordCount;
    }

    internal Guid AssessmentId { get; }
    internal Guid AnalysisRunId { get; }
    internal Guid SnapshotId { get; }
    internal ClassicCollectionScope Scope { get; }
    internal ClassicPageAuditChunkSource[] AuditChunks { get; }
    internal ClassicCompatibilityPayload? LegacyV1Payload => legacyV1Payload;
    internal long UnrecognizedAuditRecordCount { get; }
    internal int ContinuationQueriesForTesting { get; private set; }
    internal Func<string, string?, string?, AggregatedAuditUsage?>? AuditLookup =>
        auditIndex == null ? null : auditIndex.LookupAggregatedForSite;
    internal Func<string, string, bool>? TryClaimListItemAuditKey =>
        auditIndex == null ? null : auditIndex.TryClaimListItemAuditKey;

    /// <summary>Streams verified per-Web publications ordered by SiteUrl and WebUrl using PK_AnalysisReportRows (zero temp sort).</summary>
    internal async IAsyncEnumerable<(string WebKey, ClassicCompatibilityWebPayload Payload)> StreamWebsAsync(
        [EnumeratorCancellation] CancellationToken token)
    {
        if (legacyV1Payload != null)
        {
            ILookup<string, ClassicPageRow> pagesByWeb =
                legacyV1Payload.Pages.ToLookup(p => CollectionJson.WebKey(p.SiteUrl, p.WebUrl), StringComparer.Ordinal);
            ILookup<string, ClassicPageWebPart> partsByWeb =
                legacyV1Payload.Parts.ToLookup(p => CollectionJson.WebKey(p.SiteUrl, p.WebUrl), StringComparer.Ordinal);
            ILookup<string, ClassicPageDiscovery> discByWeb =
                legacyV1Payload.Discovery
                    .Where(d => !string.IsNullOrEmpty(d.SiteUrl) && !string.IsNullOrEmpty(d.WebUrl))
                    .ToLookup(d => CollectionJson.WebKey(d.SiteUrl, d.WebUrl), StringComparer.Ordinal);
            ILookup<string, SPFile> filesByWeb =
                legacyV1Payload.Files.ToLookup(f => CollectionJson.WebKey(f.SiteUrl ?? "", f.WebUrl ?? ""), StringComparer.Ordinal);
            Dictionary<string, ClassicComponentSource> componentsByWeb = legacyV1Payload.Components
                .ToDictionary(c => CollectionJson.WebKey(c.SiteUrl, c.WebUrl), StringComparer.Ordinal);

            foreach (WebFacts web in legacyV1Payload.Webs
                         .OrderBy(w => w.SiteUrl, AnalysisReportDigest.Utf8Ordinal)
                         .ThenBy(w => w.WebUrl, AnalysisReportDigest.Utf8Ordinal))
            {
                token.ThrowIfCancellationRequested();
                string key = CollectionJson.WebKey(web.SiteUrl, web.WebUrl);
                yield return (key, new ClassicCompatibilityWebPayload(
                    web,
                    pagesByWeb[key].ToArray(),
                    partsByWeb[key].ToArray(),
                    discByWeb[key].ToArray(),
                    filesByWeb[key].ToArray(),
                    componentsByWeb.GetValueOrDefault(key)));
            }

            yield break;
        }

        int consumedWebRows = 0;
        int consumedWebContinuationRows = 0;

        await foreach (AnalysisReportRowEntry entry in context.AnalysisReportRows.AsNoTracking()
                           .Where(row => row.AnalysisRunId == AnalysisRunId &&
                                         row.Kind == ClassicCompatibility.WebKind)
                           .OrderBy(row => row.RowKey)
                           .AsAsyncEnumerable()
                           .WithCancellation(token))
        {
            PipelineStore.VerifyConsumedReportRow(reportFingerprints, entry);
            consumedWebRows++;
            ClassicCompatibilityWebPayload payload =
                new VersionedJson(entry.PayloadJson).DeserializeValue<ClassicCompatibilityWebPayload>() ??
                throw new SnapshotIntegrityException("Classic compatibility Web publication is missing.");
            int expectedForThisWeb = payload.ContinuationChunkCount > 0
                ? payload.ContinuationChunkCount
                : reportFingerprints.GetOwnerCount(
                    EphemeralFingerprintStore.OwnerCountKindWebContinuation,
                    entry.RowKey);
            if (expectedForThisWeb > 0)
            {
                ContinuationQueriesForTesting++;
                string contPrefix = entry.RowKey + "|";
                string contUpper = PipelineStore.NextPrefix(contPrefix);
                List<ClassicPageRow>? mergedPages = null;
                List<ClassicPageWebPart>? mergedParts = null;
                List<ClassicPageDiscovery>? mergedDiscovery = null;
                List<SPFile>? mergedFiles = null;
                ClassicComponentSource? mergedComponents = payload.Components;
                Dictionary<string, List<JsonElement>>? mergedComponentRows = null;
                ClassicCompatibility.WebFragmentAssembler fragmentAssembler = new();
                int consumedForWeb = 0;

                await foreach (AnalysisReportRowEntry contEntry in context.AnalysisReportRows.AsNoTracking()
                                   .Where(row => row.AnalysisRunId == AnalysisRunId &&
                                                 row.Kind == ClassicCompatibility.WebContinuationKind &&
                                                 string.Compare(EF.Functions.Collate(row.RowKey, "BINARY"), contPrefix) >= 0 &&
                                                 string.Compare(EF.Functions.Collate(row.RowKey, "BINARY"), contUpper) < 0)
                                   .OrderBy(row => EF.Functions.Collate(row.RowKey, "BINARY"))
                                   .AsAsyncEnumerable()
                                   .WithCancellation(token))
                {
                    PipelineStore.VerifyConsumedReportRow(reportFingerprints, contEntry);
                    consumedForWeb++;
                    consumedWebContinuationRows++;

                    ClassicCompatibilityWebContinuationPayload chunk =
                        new VersionedJson(contEntry.PayloadJson).DeserializeValue<ClassicCompatibilityWebContinuationPayload>() ??
                        throw new SnapshotIntegrityException("Classic compatibility Web continuation chunk is missing.");
                    if (chunk.SiteUrl != payload.Web.SiteUrl || chunk.WebUrl != payload.Web.WebUrl)
                        throw new SnapshotIntegrityException("Classic compatibility Web continuation chunk has foreign Web ownership.");

                    if (chunk.Fragment is FragmentedFieldChunk fragment &&
                        fragmentAssembler.Ingest(fragment) is (string tableName, JsonElement elem))
                    {
                        mergedComponentRows ??= payload.Components?.Rows.ToDictionary(
                            kv => kv.Key,
                            kv => new List<JsonElement>(kv.Value),
                            StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
                        if (!mergedComponentRows.TryGetValue(tableName, out List<JsonElement>? fragList))
                        {
                            fragList = [];
                            mergedComponentRows[tableName] = fragList;
                        }

                        fragList.Add(elem);
                    }

                    if (chunk.Pages.Length > 0)
                    {
                        mergedPages ??= [.. payload.Pages];
                        foreach (ClassicPageRow p in chunk.Pages)
                            mergedPages.Add(fragmentAssembler.ApplyToPage(p));
                    }

                    if (chunk.Parts.Length > 0)
                    {
                        mergedParts ??= [.. payload.Parts];
                        foreach (ClassicPageWebPart wp in chunk.Parts)
                            mergedParts.Add(fragmentAssembler.ApplyToPart(wp));
                    }

                    if (chunk.Discovery.Length > 0)
                    {
                        mergedDiscovery ??= [.. payload.Discovery];
                        foreach (ClassicPageDiscovery d in chunk.Discovery)
                            mergedDiscovery.Add(fragmentAssembler.ApplyToDiscovery(d));
                    }

                    if (chunk.Files.Length > 0)
                    {
                        mergedFiles ??= [.. payload.Files];
                        foreach (SPFile f in chunk.Files)
                            mergedFiles.Add(fragmentAssembler.ApplyToFile(f));
                    }

                    if (chunk.Components != null)
                    {
                        ClassicComponentSource resolvedCompChunk = fragmentAssembler.ApplyToComponentState(chunk.Components);
                        mergedComponents ??= resolvedCompChunk;
                        mergedComponentRows ??= payload.Components?.Rows.ToDictionary(
                            kv => kv.Key,
                            kv => new List<JsonElement>(kv.Value),
                            StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
                        foreach (KeyValuePair<string, JsonElement[]> pair in resolvedCompChunk.Rows)
                        {
                            if (!mergedComponentRows.TryGetValue(pair.Key, out List<JsonElement>? list))
                            {
                                list = [];
                                mergedComponentRows[pair.Key] = list;
                            }

                            list.AddRange(pair.Value);
                        }
                    }
                }

                if (consumedForWeb != expectedForThisWeb)
                    throw new SnapshotIntegrityException(
                        $"Classic report export consumed {consumedForWeb} continuation chunk(s) for Web '{entry.RowKey}', expected {expectedForThisWeb}.");
                WebFacts resolvedWeb = fragmentAssembler.ApplyToWebFacts(payload.Web);
                fragmentAssembler.EnsureComplete();

                if (!ReferenceEquals(resolvedWeb, payload.Web) ||
                    mergedPages != null || mergedParts != null || mergedDiscovery != null || mergedFiles != null || mergedComponentRows != null)
                {
                    ClassicComponentSource? finalComponents = mergedComponents == null
                        ? null
                        : mergedComponentRows == null
                            ? mergedComponents
                            : mergedComponents with
                            {
                                Rows = mergedComponentRows.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal),
                            };
                    payload = new ClassicCompatibilityWebPayload(
                        resolvedWeb,
                        mergedPages?.ToArray() ?? payload.Pages,
                        mergedParts?.ToArray() ?? payload.Parts,
                        mergedDiscovery?.ToArray() ?? payload.Discovery,
                        mergedFiles?.ToArray() ?? payload.Files,
                        finalComponents,
                        payload.ContinuationChunkCount);
                }
            }

            string webKey = CollectionJson.WebKey(payload.Web.SiteUrl, payload.Web.WebUrl);
            yield return (webKey, payload);
        }

        if (consumedWebRows != expectedWebRows)
            throw new SnapshotIntegrityException(
                $"Classic report export consumed {consumedWebRows} Web report row(s), expected {expectedWebRows}.");
        if (consumedWebContinuationRows != expectedWebContinuationRows)
            throw new SnapshotIntegrityException(
                $"Classic report export consumed {consumedWebContinuationRows} Web continuation row(s), expected {expectedWebContinuationRows}.");
    }

    /// <summary>Loads verified FileEnrichment measurements for a single Web using the snapshot identity prefix index.</summary>
    internal Task<IReadOnlyDictionary<PageIdentity, ClassicPageMeasurements>> ReadMeasurementsForWebAsync(
        string webKey,
        ClassicCompatibilityWebPayload webPayload,
        CancellationToken token) => readWebMeasurements(webKey, webPayload, token);

    public async ValueTask DisposeAsync()
    {
        if (auditIndex != null) await auditIndex.DisposeAsync();
        reportFingerprints.Dispose();
        manifestOwner?.Dispose();
    }
}

/// <summary>
/// Exposes verified Classic report inputs without changing the generic storage schema or acquiring live data.
/// </summary>
internal sealed partial class PipelineStore
{
    /// <summary>
    /// Validates the latest finished Classic analysis (supporting both streaming v2 and read-only finished v1 publications)
    /// and opens a per-Web streaming report handle in O(1 Web) memory with pinned report-row fingerprints.
    /// Returns null for historical assessments without a native pipeline.
    /// </summary>
    internal static async Task<ClassicReportStream?> OpenClassicReportStreamAsync(
        ScanContext context,
        Guid assessmentId,
        CancellationToken token,
        bool retainFullSiteErrors = false)
    {
        PhaseRunRow? phase = await ResolveFinishedClassicAnalysisAsync(context, assessmentId, token);
        if (phase == null) return null;

        AnalysisRunRow run = await context.AnalysisRuns.AsNoTracking()
            .SingleAsync(x => x.AnalysisRunId == phase.RunId, token);
        if (run.RuleVersion != phase.RuleVersion || run.ParametersJson != PipelineRunSettings.AnalysisParameters(phase))
            throw new SnapshotIntegrityException("The analysis run's pinned rule or parameters changed.");
        SourceSnapshotRow snapshot = await context.SourceSnapshots.AsNoTracking()
            .SingleAsync(x => x.SnapshotId == run.SnapshotId, token);

        StreamedManifest streamed = await ValidateSnapshotForExportAsync(context, snapshot, token);
        PinnedManifest manifest = new(streamed, snapshot.SealedAtUtc!.Value);
        EphemeralFingerprintStore? reportFingerprints = null;
        EphemeralAuditIndex? auditIndex = null;
        try
        {
            if (manifest.Digest != run.ManifestDigest || run.ModuleKey != snapshot.ModuleKey)
                throw new SnapshotIntegrityException("The analysis run's pinned input differs from its selected snapshot.");

            string publishedDigest = run.ReportDigest
                ?? throw new SnapshotIntegrityException("Analysis has no published report digest.");
            if (run.ReportPublishedAtUtc == null)
                throw new SnapshotIntegrityException("Analysis has no published report digest.");

            int expectedScopeSiteChunkRows = 0;
            int expectedWebRows = 0;
            int expectedWebContinuationRows = 0;
            int expectedDiscoveryFragmentRows = 0;
            int expectedAuditRows = 0;
            using (EphemeralFingerprintStore.Builder reportFpBuilder = EphemeralFingerprintStore.CreateBuilder())
            {
                async IAsyncEnumerable<(string Kind, string Key, int Ordinal, string PayloadJson)> FingerprintedRows()
                {
                    await foreach (AnalysisReportRowEntry row in context.AnalysisReportRows.AsNoTracking()
                                       .Where(x => x.AnalysisRunId == phase.RunId)
                                       .OrderBy(x => x.Kind)
                                       .ThenBy(x => x.RowKey)
                                       .AsAsyncEnumerable()
                                       .WithCancellation(token))
                    {
                        if (row.Kind == ClassicCompatibility.ScopeSiteChunkKind) expectedScopeSiteChunkRows++;
                        else if (row.Kind == ClassicCompatibility.WebKind) expectedWebRows++;
                        else if (row.Kind == ClassicCompatibility.WebContinuationKind)
                        {
                            expectedWebContinuationRows++;
                            int lastSep = row.RowKey.LastIndexOf('|');
                            if (lastSep > 0)
                            {
                                reportFpBuilder.IncrementOwnerCount(
                                    EphemeralFingerprintStore.OwnerCountKindWebContinuation,
                                    row.RowKey[..lastSep]);
                            }
                        }
                        else if (row.Kind == ClassicCompatibility.DiscoveryFragmentKind) expectedDiscoveryFragmentRows++;
                        else if (row.Kind == ClassicCompatibility.AuditKind) expectedAuditRows++;
                        reportFpBuilder.TryAdd(
                            ReportKeyId(row.Kind, row.RowKey),
                            ComputeReportRowFingerprint(row.Kind, row.RowKey, row.Ordinal, row.PayloadJson));
                        yield return (row.Kind, row.RowKey, row.Ordinal, row.PayloadJson);
                    }
                }

                string actualDigest = await AnalysisReportDigest.ComputeOrderedAsync(FingerprintedRows(), token);
                if (!string.Equals(actualDigest, publishedDigest, StringComparison.Ordinal))
                    throw new SnapshotIntegrityException("Stored report rows differ from their published digest.");
                reportFingerprints = reportFpBuilder.Complete();
            }

            SnapshotSeal seal = await ReadSealAsync(context, phase.SnapshotId, token);

            Task<IReadOnlyDictionary<PageIdentity, ClassicPageMeasurements>> ReadMeasurementsForWebAsync(
                string webKey,
                ClassicCompatibilityWebPayload webPayload,
                CancellationToken ct) =>
                ReadWebMeasurementsCoreAsync(context, phase.SnapshotId, seal, manifest, webKey, webPayload, ct);

            if (snapshot.FormatVersion == SnapshotManifest.LegacyFormatVersion)
            {
                AnalysisReportRowEntry legacyEntry = await context.AnalysisReportRows.AsNoTracking()
                    .SingleOrDefaultAsync(
                        row => row.AnalysisRunId == phase.RunId && row.Kind == "ClassicCompatibility",
                        token) ?? throw new SnapshotIntegrityException("Classic publication is missing.");
                VerifyConsumedReportRow(reportFingerprints, legacyEntry);
                ClassicCompatibilityPayload legacyPayload =
                    new VersionedJson(legacyEntry.PayloadJson).DeserializeValue<ClassicCompatibilityPayload>() ??
                    throw new SnapshotIntegrityException("Classic publication is missing.");

                List<ClassicPageAuditChunkSource> legacyChunks = [];
                string auditPrefix = "AuditChunk:";
                string auditUpper = NextPrefix(auditPrefix);
                await foreach (SourceObservationRow obs in context.SourceObservations.AsNoTracking()
                                   .Where(x => x.SnapshotId == phase.SnapshotId &&
                                               string.Compare(x.SourceIdentity, auditPrefix) >= 0 &&
                                               string.Compare(x.SourceIdentity, auditUpper) < 0)
                                   .OrderBy(x => x.SourceIdentity)
                                   .AsAsyncEnumerable()
                                   .WithCancellation(token))
                {
                    SourceRecord rec = ValidateAndDetachObservation(seal, obs, manifest);
                    if (CollectionJson.Kind(rec) == "AuditChunk")
                        legacyChunks.Add(CollectionJson.Read<ClassicPageAuditChunkSource>(rec.Artifact.GetBytes()));
                }

                auditIndex =
                    !legacyPayload.Scope.Options.SkipUsageInformation && legacyChunks.Any(c => c.Status == "succeeded")
                        ? await EphemeralAuditIndex.BuildFromStatsAsync(
                            legacyPayload.Audit,
                            legacyPayload.Scope.SiteCollectionUrls,
                            token,
                            assessmentId)
                        : null;

                return new(
                    context,
                    assessmentId,
                    phase.RunId,
                    phase.SnapshotId,
                    legacyPayload.Scope,
                    legacyChunks.ToArray(),
                    auditIndex,
                    manifest,
                    reportFingerprints,
                    expectedWebRows,
                    expectedWebContinuationRows,
                    ReadMeasurementsForWebAsync,
                    legacyPayload);
            }

            AnalysisReportRowEntry scopeEntry = await context.AnalysisReportRows.AsNoTracking()
                .SingleOrDefaultAsync(
                    row => row.AnalysisRunId == phase.RunId &&
                           (row.Kind == ClassicCompatibility.ScopeKind ||
                            row.Kind == ClassicCompatibility.ChunkedScopeKind),
                    token) ?? throw new SnapshotIntegrityException("Classic compatibility scope publication is missing.");
            if (scopeEntry.Kind == ClassicCompatibility.ScopeKind &&
                (expectedScopeSiteChunkRows > 0 || expectedWebContinuationRows > 0 || expectedDiscoveryFragmentRows > 0))
            {
                throw new SnapshotIntegrityException(
                    "Chunked Classic compatibility publication requires ClassicCompatibilityScopeV2 discriminator.");
            }

            VerifyConsumedReportRow(reportFingerprints, scopeEntry);
            ClassicCompatibilityScopePayload scopePayload =
                new VersionedJson(scopeEntry.PayloadJson).DeserializeValue<ClassicCompatibilityScopePayload>() ??
                throw new SnapshotIntegrityException("Classic compatibility scope publication is missing.");

            ClassicCollectionScope resolvedScope = scopePayload.Scope;
            using EphemeralAuditSiteCatalog siteCatalog = new();
            siteCatalog.AddSites(scopePayload.Scope.SiteCollectionUrls);

            int consumedScopeSiteChunks = 0;
            if (scopePayload.SiteChunkCount > 0)
            {
                ClassicCompatibility.WebFragmentAssembler siteFragmentAssembler = new();
                // Production streaming CSV export validates scope chunks and indexes declared site prefixes in an
                // auto-deleted SQLite catalog (O(1) RAM) without retaining 100k+ site URLs or SiteCollectionScope rows;
                // only the explicitly non-streaming ReadClassicReportSourceAsync API (retainFullSiteErrors: true)
                // hydrates the full tenant scope arrays.
                List<string>? allSiteUrls = retainFullSiteErrors ? [.. scopePayload.Scope.SiteCollectionUrls] : null;
                List<SiteCollectionScope>? allSites = retainFullSiteErrors ? [.. scopePayload.Scope.SiteCollections] : null;
                await foreach (AnalysisReportRowEntry siteChunkEntry in context.AnalysisReportRows.AsNoTracking()
                                   .Where(row => row.AnalysisRunId == phase.RunId &&
                                                 row.Kind == ClassicCompatibility.ScopeSiteChunkKind)
                                   .OrderBy(row => row.RowKey)
                                   .AsAsyncEnumerable()
                                   .WithCancellation(token))
                {
                    VerifyConsumedReportRow(reportFingerprints, siteChunkEntry);
                    consumedScopeSiteChunks++;
                    ClassicCompatibilityScopeSiteChunkPayload siteChunk =
                        new VersionedJson(siteChunkEntry.PayloadJson).DeserializeValue<ClassicCompatibilityScopeSiteChunkPayload>() ??
                        throw new SnapshotIntegrityException("Classic compatibility scope site chunk is missing.");
                    if (siteChunk.Fragment is FragmentedFieldChunk siteFrag)
                        siteFragmentAssembler.Ingest(siteFrag);
                    siteCatalog.AddSites(siteChunk.SiteCollectionUrls);
                    if (allSiteUrls != null)
                        allSiteUrls.AddRange(siteChunk.SiteCollectionUrls);

                    if (siteChunk.SiteCollections.Length > 0)
                    {
                        foreach (SiteCollectionScope rawSite in siteChunk.SiteCollections)
                        {
                            SiteCollectionScope resolvedSite = siteFragmentAssembler.ApplyToSiteScope(rawSite);
                            allSites?.Add(resolvedSite);
                        }
                    }
                }

                siteFragmentAssembler.EnsureComplete();
                if (retainFullSiteErrors)
                {
                    resolvedScope = scopePayload.Scope with
                    {
                        SiteCollectionUrls = allSiteUrls!.ToArray(),
                        SiteCollections = allSites!.ToArray(),
                    };
                }
            }

            if (consumedScopeSiteChunks != scopePayload.SiteChunkCount ||
                consumedScopeSiteChunks != expectedScopeSiteChunkRows)
                throw new SnapshotIntegrityException(
                    $"Classic report export consumed {consumedScopeSiteChunks} scope site chunk(s), expected {scopePayload.SiteChunkCount} (published {expectedScopeSiteChunkRows}).");

            List<ClassicPageAuditChunkSource> chunks = [];
            foreach (Guid auditChunkId in scopePayload.AuditChunkObservationIds ?? [])
            {
                SourceRecord record = await ReadSelectedObservationAsync(context, seal, auditChunkId, manifest, token);
                if (CollectionJson.Kind(record) == "AuditChunk")
                {
                    ClassicPageAuditChunkSource chunk =
                        CollectionJson.Read<ClassicPageAuditChunkSource>(record.Artifact.GetBytes());
                    chunks.Add(retainFullSiteErrors || string.IsNullOrEmpty(chunk.Error)
                        ? chunk
                        : chunk with { Error = ClassicReportCsvProjection.OneLine(chunk.Error) });
                }
            }

            auditIndex =
                !resolvedScope.Options.SkipUsageInformation && chunks.Any(c => c.Status == "succeeded")
                    ? await EphemeralAuditIndex.BuildWithAuthorityAsync(
                        context,
                        phase.RunId,
                        siteCatalog.UniqueAuthority,
                        siteCatalog.ResolveOwnerSite,
                        siteCatalog.CouldMatchAnyDeclaredSitePath,
                        reportFingerprints,
                        expectedAuditRows,
                        token,
                        assessmentId)
                    : null;

            return new(
                context,
                assessmentId,
                phase.RunId,
                phase.SnapshotId,
                resolvedScope,
                chunks.ToArray(),
                auditIndex,
                manifest,
                reportFingerprints,
                expectedWebRows,
                expectedWebContinuationRows,
                ReadMeasurementsForWebAsync,
                parseUnrecognizedAuditRecords: scopePayload.UnrecognizedAuditRecordCount);
        }
        catch
        {
            if (auditIndex != null) await auditIndex.DisposeAsync();
            reportFingerprints?.Dispose();
            manifest.Dispose();
            throw;
        }
    }

    private static async Task<IReadOnlyDictionary<PageIdentity, ClassicPageMeasurements>> ReadWebMeasurementsCoreAsync(
        ScanContext context,
        Guid snapshotId,
        SnapshotSeal seal,
        PinnedManifest manifest,
        string webKey,
        ClassicCompatibilityWebPayload webPayload,
        CancellationToken token)
    {
        Dictionary<PageIdentity, ClassicPageMeasurements> measurements = [];
        string prefix = "FileEnrichment:" + webKey + "|";
        string upper = NextPrefix(prefix);
        int expectedEnrichments = manifest.Fingerprints!.CountIdentityPrefix(prefix, upper);
        int observedEnrichments = 0;
        ILookup<(string RecordKey, string SiteUrl, string WebUrl), ClassicPageDiscovery>? dispositions = null;
        ILookup<PageIdentity?, ClassicPageRow>? pages = null;
        ILookup<(string SiteUrl, string WebUrl, string? PageUrl), ClassicPageWebPart>? parts = null;

        await foreach (SourceObservationRow observation in context.SourceObservations.AsNoTracking()
                           .Where(x => x.SnapshotId == snapshotId &&
                                       string.Compare(EF.Functions.Collate(x.SourceIdentity, "BINARY"), prefix) >= 0 &&
                                       string.Compare(EF.Functions.Collate(x.SourceIdentity, "BINARY"), upper) < 0)
                           .OrderBy(x => EF.Functions.Collate(x.SourceIdentity, "BINARY"))
                           .AsAsyncEnumerable()
                           .WithCancellation(token))
        {
            SourceRecord record = ValidateAndDetachObservation(seal, observation, manifest);
            observedEnrichments++;
            if (CollectionJson.Kind(record) != "FileEnrichment")
                throw new SnapshotIntegrityException("Report measurement receipt has a different acquisition kind.");
            FilePageEvidence input = CollectionJson.Read<FilePageEvidence>(record.Artifact.GetBytes());
            dispositions ??= webPayload.Discovery.Where(row => row.RowType == "Page")
                .ToLookup(row => (row.RecordKey, row.SiteUrl, row.WebUrl));
            ClassicPageDiscovery? disposition =
                dispositions[(input.DiscoveryKey, input.SiteUrl, input.WebUrl)].SingleOrDefault();
            if (disposition?.SiteCollectionId is not Guid siteId || disposition.FileUniqueId is not Guid fileId)
                continue;
            PageIdentity identity = PageIdentity.File(siteId, fileId);
            pages ??= webPayload.Pages.ToLookup(row => row.Identity);
            ClassicPageRow? page = pages[identity].SingleOrDefault();
            if (page == null) continue;
            parts ??= webPayload.Parts.ToLookup(row => (row.SiteUrl, row.WebUrl, (string?)row.PageUrl));
            int partCount = parts[(page.SiteUrl, page.WebUrl, page.PageUrl)].Count();
            measurements.Add(
                identity,
                ClassicPageMeasurements.FromCaptured(input, page, disposition, webPayload.Web, partCount));
        }

        if (observedEnrichments != expectedEnrichments)
            throw new SnapshotIntegrityException(
                $"FileEnrichment observations for Web '{webKey}' yielded {observedEnrichments} row(s), expected {expectedEnrichments}.");

        return measurements;
    }

    /// <summary>
    /// Selects the latest Classic analysis, verifies its immutable manifest/report digest, and rejects incomplete newer runs.
    /// Retained for bounded unit tests; production CSV export uses <see cref="OpenClassicReportStreamAsync"/>.
    /// </summary>
    internal static async Task<ClassicReportSource?> ReadClassicReportSourceAsync(
        ScanContext context,
        Guid assessmentId,
        CancellationToken token)
    {
        await using ClassicReportStream? stream = await OpenClassicReportStreamAsync(
            context,
            assessmentId,
            token,
            retainFullSiteErrors: true);
        if (stream == null) return null;

        if (stream.LegacyV1Payload is ClassicCompatibilityPayload legacyPayload)
        {
            Dictionary<PageIdentity, ClassicPageMeasurements> legacyMeasurements = [];
            await foreach ((string webKey, ClassicCompatibilityWebPayload web) in stream.StreamWebsAsync(token))
            {
                foreach (KeyValuePair<PageIdentity, ClassicPageMeasurements> item in
                         await stream.ReadMeasurementsForWebAsync(webKey, web, token))
                    legacyMeasurements[item.Key] = item.Value;
            }

            return new(assessmentId, stream.AnalysisRunId, stream.SnapshotId, legacyPayload, stream.AuditChunks)
            {
                Measurements = legacyMeasurements,
            };
        }

        AnalysisReportRowEntry scopeEntry = await context.AnalysisReportRows.AsNoTracking()
            .SingleAsync(
                row => row.AnalysisRunId == stream.AnalysisRunId &&
                       (row.Kind == ClassicCompatibility.ScopeKind ||
                        row.Kind == ClassicCompatibility.ChunkedScopeKind),
                token);
        ClassicCompatibilityScopePayload scopePayload =
            new VersionedJson(scopeEntry.PayloadJson).DeserializeValue<ClassicCompatibilityScopePayload>()!;

        List<ClassicPageRow> pages = [];
        List<ClassicPageWebPart> parts = [];
        List<ClassicPageDiscovery> discoveries = [.. scopePayload.ScopeDiscovery];
        List<SPFile> files = [];
        List<WebFacts> webs = [];
        List<ClassicComponentSource> components = [];
        Dictionary<PageIdentity, ClassicPageMeasurements> measurements = [];

        await foreach ((string webKey, ClassicCompatibilityWebPayload web) in stream.StreamWebsAsync(token))
        {
            pages.AddRange(web.Pages);
            parts.AddRange(web.Parts);
            discoveries.AddRange(web.Discovery);
            files.AddRange(web.Files);
            webs.Add(web.Web);
            if (web.Components != null) components.Add(web.Components);
            foreach (KeyValuePair<PageIdentity, ClassicPageMeasurements> item in
                     await stream.ReadMeasurementsForWebAsync(webKey, web, token))
                measurements[item.Key] = item.Value;
        }

        bool hasDiscoveryFragments = await context.AnalysisReportRows.AsNoTracking()
            .AnyAsync(
                row => row.AnalysisRunId == stream.AnalysisRunId &&
                       row.Kind == ClassicCompatibility.DiscoveryFragmentKind,
                token);

        await foreach (AnalysisReportRowEntry discoveryEntry in context.AnalysisReportRows.AsNoTracking()
                           .Where(row => row.AnalysisRunId == stream.AnalysisRunId &&
                                         row.Kind == ClassicCompatibility.DiscoveryKind)
                           .OrderBy(row => row.RowKey)
                           .AsAsyncEnumerable()
                           .WithCancellation(token))
        {
            ClassicPageDiscovery[] chunk =
                new VersionedJson(discoveryEntry.PayloadJson).DeserializeValue<ClassicPageDiscovery[]>() ?? [];
            if (hasDiscoveryFragments)
            {
                string fragPrefix = discoveryEntry.RowKey + "|";
                string fragUpper = NextPrefix(fragPrefix);
                ClassicCompatibility.WebFragmentAssembler? chunkAssembler = null;
                await foreach (AnalysisReportRowEntry fragEntry in context.AnalysisReportRows.AsNoTracking()
                                   .Where(row => row.AnalysisRunId == stream.AnalysisRunId &&
                                                 row.Kind == ClassicCompatibility.DiscoveryFragmentKind &&
                                                 string.Compare(EF.Functions.Collate(row.RowKey, "BINARY"), fragPrefix) >= 0 &&
                                                 string.Compare(EF.Functions.Collate(row.RowKey, "BINARY"), fragUpper) < 0)
                                   .OrderBy(row => EF.Functions.Collate(row.RowKey, "BINARY"))
                                   .AsAsyncEnumerable()
                                   .WithCancellation(token))
                {
                    chunkAssembler ??= new ClassicCompatibility.WebFragmentAssembler();
                    FragmentedFieldChunk frag =
                        new VersionedJson(fragEntry.PayloadJson).DeserializeValue<FragmentedFieldChunk>() ??
                        throw new SnapshotIntegrityException("Classic compatibility discovery fragment is missing.");
                    chunkAssembler.Ingest(frag);
                }

                if (chunkAssembler != null)
                {
                    for (int i = 0; i < chunk.Length; i++)
                        chunk[i] = chunkAssembler.ApplyToDiscovery(chunk[i]);
                    chunkAssembler.EnsureComplete();
                }
            }

            discoveries.AddRange(chunk);
        }

        List<ClassicAuditPageStats> audit = [];
        await foreach (AnalysisReportRowEntry auditEntry in context.AnalysisReportRows.AsNoTracking()
                           .Where(row => row.AnalysisRunId == stream.AnalysisRunId && row.Kind == ClassicCompatibility.AuditKind)
                           .OrderBy(row => row.RowKey)
                           .AsAsyncEnumerable()
                           .WithCancellation(token))
        {
            ClassicAuditPageStats[] chunkStats =
                new VersionedJson(auditEntry.PayloadJson).DeserializeValue<ClassicAuditPageStats[]>() ?? [];
            audit.AddRange(chunkStats);
        }

        ClassicCompatibilityPayload payload = new(
            pages.OrderBy(p => p.Identity!.Key, StringComparer.Ordinal).ToArray(),
            parts.OrderBy(x => x.SiteUrl, StringComparer.Ordinal)
                .ThenBy(x => x.WebUrl, StringComparer.Ordinal)
                .ThenBy(x => x.PageUrl, StringComparer.Ordinal)
                .ThenBy(x => x.WebPartIndex)
                .ToArray(),
            discoveries.OrderBy(x => x.SiteUrl, StringComparer.Ordinal)
                .ThenBy(x => x.WebUrl, StringComparer.Ordinal)
                .ThenBy(x => x.RecordKey, StringComparer.Ordinal)
                .ToArray(),
            files.OrderBy(x => x.SiteCollectionId).ThenBy(x => x.FileUniqueId).ToArray(),
            webs.OrderBy(x => x.SiteUrl, StringComparer.Ordinal).ThenBy(x => x.WebUrl, StringComparer.Ordinal).ToArray(),
            stream.Scope,
            components.OrderBy(x => x.SiteUrl, StringComparer.Ordinal).ThenBy(x => x.WebUrl, StringComparer.Ordinal).ToArray(),
            audit.OrderBy(x => x.PageUrl, StringComparer.Ordinal).ThenBy(x => x.Views).ThenBy(x => x.Edits).ToArray());

        return new(assessmentId, stream.AnalysisRunId, stream.SnapshotId, payload, stream.AuditChunks)
        {
            Measurements = measurements,
        };
    }

    private static async Task<PhaseRunRow?> ResolveFinishedClassicAnalysisAsync(
        ScanContext context,
        Guid assessmentId,
        CancellationToken token)
    {
        PhaseRunRow? phase = await context.PhaseRuns.AsNoTracking()
            .Where(run => run.AssessmentId == assessmentId && run.ModuleKey == "classicpage" &&
                          run.Kind == PhaseKind.Analysis)
            .OrderByDescending(run => run.CreatedAtUtc)
            .ThenByDescending(run => run.RunId)
            .FirstOrDefaultAsync(token);
        if (phase == null)
        {
            if (await context.PhaseRuns.AnyAsync(
                    run => run.AssessmentId == assessmentId && run.ModuleKey == "classicpage",
                    token))
                throw new InvalidOperationException(
                    "Classic CSV export requires a completed native analysis publication.");
            return null;
        }

        if (phase.Status != ScanStatus.Finished)
            throw new InvalidOperationException(
                "The latest Classic analysis is incomplete; older report rows cannot substitute for it.");
        if (phase.InputVersion != ClassicContentContract.InputVersion ||
            phase.RuleVersion is not (ClassicContentContract.RuleVersion or ClassicContentContract.PreviousExportableRuleVersion))
            throw new NotSupportedException(
                "Native CSV reporting requires the current Classic source/rule contract; older sealed evidence is not reinterpreted.");
        return phase;
    }
}