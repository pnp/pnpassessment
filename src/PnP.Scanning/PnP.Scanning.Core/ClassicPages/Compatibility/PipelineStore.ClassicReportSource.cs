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
using PnP.Scanning.Core.ClassicPages.Contracts.Web;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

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

    private EphemeralAuditIndex(string path, SqliteConnection connection)
    {
        this.path = path;
        this.connection = connection;

        lookupOneAgg = connection.CreateCommand();
        lookupOneAgg.CommandText = "SELECT Views, Creates, Edits FROM AuditAgg WHERE LocatorKey = $k1;";
        lookupOneAgg.Parameters.Add("$k1", SqliteType.Text);

        lookupOneUsers = connection.CreateCommand();
        lookupOneUsers.CommandText = "SELECT COUNT(*) FROM AuditUsers WHERE LocatorKey = $k1;";
        lookupOneUsers.Parameters.Add("$k1", SqliteType.Text);

        lookupTwoAgg = connection.CreateCommand();
        lookupTwoAgg.CommandText =
            "SELECT COUNT(*), COALESCE(SUM(Views), 0), COALESCE(SUM(Creates), 0), COALESCE(SUM(Edits), 0) " +
            "FROM AuditAgg WHERE LocatorKey IN ($k1, $k2);";
        lookupTwoAgg.Parameters.Add("$k1", SqliteType.Text);
        lookupTwoAgg.Parameters.Add("$k2", SqliteType.Text);

        lookupTwoUsers = connection.CreateCommand();
        lookupTwoUsers.CommandText = "SELECT COUNT(DISTINCT UserHash) FROM AuditUsers WHERE LocatorKey IN ($k1, $k2);";
        lookupTwoUsers.Parameters.Add("$k1", SqliteType.Text);
        lookupTwoUsers.Parameters.Add("$k2", SqliteType.Text);
    }

    internal static async Task<EphemeralAuditIndex> BuildAsync(
        ScanContext context,
        Guid analysisRunId,
        CancellationToken token)
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"pnp-audit-export-{Guid.NewGuid():N}.db");
        SqliteConnection conn = new(new SqliteConnectionStringBuilder { DataSource = tempPath, Pooling = false }.ToString());
        await conn.OpenAsync(token);
        try
        {
            using (SqliteCommand setup = conn.CreateCommand())
            {
                setup.CommandText =
                    """
                    PRAGMA journal_mode = OFF;
                    PRAGMA synchronous = OFF;
                    CREATE TABLE AuditAgg (
                        LocatorKey TEXT PRIMARY KEY,
                        Views INTEGER NOT NULL,
                        Creates INTEGER NOT NULL,
                        Edits INTEGER NOT NULL
                    );
                    CREATE TABLE AuditUsers (
                        LocatorKey TEXT NOT NULL,
                        UserHash TEXT NOT NULL,
                        PRIMARY KEY (LocatorKey, UserHash)
                    );
                    """;
                await setup.ExecuteNonQueryAsync(token);
            }

            using SqliteTransaction tx = conn.BeginTransaction();
            using SqliteCommand upsertAgg = conn.CreateCommand();
            upsertAgg.Transaction = tx;
            upsertAgg.CommandText =
                """
                INSERT INTO AuditAgg (LocatorKey, Views, Creates, Edits)
                VALUES ($k, $v, $c, $e)
                ON CONFLICT(LocatorKey) DO UPDATE SET
                    Views = Views + excluded.Views,
                    Creates = Creates + excluded.Creates,
                    Edits = Edits + excluded.Edits;
                """;
            SqliteParameter pKey = upsertAgg.Parameters.Add("$k", SqliteType.Text);
            SqliteParameter pViews = upsertAgg.Parameters.Add("$v", SqliteType.Integer);
            SqliteParameter pCreates = upsertAgg.Parameters.Add("$c", SqliteType.Integer);
            SqliteParameter pEdits = upsertAgg.Parameters.Add("$e", SqliteType.Integer);

            using SqliteCommand insertUser = conn.CreateCommand();
            insertUser.Transaction = tx;
            insertUser.CommandText = "INSERT OR IGNORE INTO AuditUsers (LocatorKey, UserHash) VALUES ($k, $u);";
            SqliteParameter pUserKey = insertUser.Parameters.Add("$k", SqliteType.Text);
            SqliteParameter pUserHash = insertUser.Parameters.Add("$u", SqliteType.Text);

            await foreach (AnalysisReportRowEntry auditEntry in context.AnalysisReportRows.AsNoTracking()
                               .Where(row => row.AnalysisRunId == analysisRunId &&
                                             row.Kind == ClassicCompatibility.AuditKind)
                               .OrderBy(row => row.Ordinal)
                               .ThenBy(row => row.RowKey)
                               .AsAsyncEnumerable()
                               .WithCancellation(token))
            {
                ClassicAuditPageStats[] stats =
                    new VersionedJson(auditEntry.PayloadJson).DeserializeValue<ClassicAuditPageStats[]>() ?? [];
                foreach (ClassicAuditPageStats stat in stats)
                {
                    if (stat.PageUrl == null) continue;
                    string key = ClassicPageAuditAnalysis.LocatorKey(stat.PageUrl);
                    pKey.Value = key;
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
            return new EphemeralAuditIndex(tempPath, conn);
        }
        catch
        {
            await conn.DisposeAsync();
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>Computes aggregated audit totals directly in SQLite without materializing user hash strings in memory.</summary>
    internal AggregatedAuditUsage? LookupAggregated(string? firstKey, string? secondKey)
    {
        if (firstKey == null && secondKey == null) return null;
        if (firstKey == null || secondKey == null || string.Equals(firstKey, secondKey, StringComparison.Ordinal))
        {
            string key = firstKey ?? secondKey!;
            lookupOneAgg.Parameters["$k1"].Value = key;
            using SqliteDataReader reader = lookupOneAgg.ExecuteReader();
            if (!reader.Read()) return null;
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
        using (SqliteDataReader reader = lookupTwoAgg.ExecuteReader())
        {
            if (!reader.Read() || reader.GetInt32(0) == 0) return null;
            int views = reader.GetInt32(1);
            int creates = reader.GetInt32(2);
            int edits = reader.GetInt32(3);
            reader.Close();

            lookupTwoUsers.Parameters["$k1"].Value = firstKey;
            lookupTwoUsers.Parameters["$k2"].Value = secondKey;
            int uniqueUsers = Convert.ToInt32(lookupTwoUsers.ExecuteScalar());
            return new AggregatedAuditUsage(views, creates, edits, uniqueUsers);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lookupOneAgg.Dispose();
        lookupOneUsers.Dispose();
        lookupTwoAgg.Dispose();
        lookupTwoUsers.Dispose();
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
        Func<string, ClassicCompatibilityWebPayload, CancellationToken,
            Task<IReadOnlyDictionary<PageIdentity, ClassicPageMeasurements>>> readWebMeasurements)
    {
        this.context = context;
        AssessmentId = assessmentId;
        AnalysisRunId = analysisRunId;
        SnapshotId = snapshotId;
        Scope = scope;
        AuditChunks = auditChunks;
        this.auditIndex = auditIndex;
        this.readWebMeasurements = readWebMeasurements;
    }

    internal Guid AssessmentId { get; }
    internal Guid AnalysisRunId { get; }
    internal Guid SnapshotId { get; }
    internal ClassicCollectionScope Scope { get; }
    internal ClassicPageAuditChunkSource[] AuditChunks { get; }
    internal Func<string?, string?, AggregatedAuditUsage?>? AuditLookup =>
        auditIndex == null ? null : auditIndex.LookupAggregated;

    /// <summary>Streams verified per-Web publications ordered by SiteUrl and WebUrl.</summary>
    internal async IAsyncEnumerable<(string WebKey, ClassicCompatibilityWebPayload Payload)> StreamWebsAsync(
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (AnalysisReportRowEntry entry in context.AnalysisReportRows.AsNoTracking()
                           .Where(row => row.AnalysisRunId == AnalysisRunId &&
                                         row.Kind == ClassicCompatibility.WebKind)
                           .OrderBy(row => row.Ordinal)
                           .ThenBy(row => row.RowKey)
                           .AsAsyncEnumerable()
                           .WithCancellation(token))
        {
            ClassicCompatibilityWebPayload payload =
                new VersionedJson(entry.PayloadJson).DeserializeValue<ClassicCompatibilityWebPayload>() ??
                throw new SnapshotIntegrityException("Classic compatibility Web publication is missing.");
            yield return (entry.RowKey, payload);
        }
    }

    /// <summary>Loads verified FileEnrichment measurements for a single Web using the snapshot identity prefix index.</summary>
    internal Task<IReadOnlyDictionary<PageIdentity, ClassicPageMeasurements>> ReadMeasurementsForWebAsync(
        string webKey,
        ClassicCompatibilityWebPayload webPayload,
        CancellationToken token) => readWebMeasurements(webKey, webPayload, token);

    public ValueTask DisposeAsync() => auditIndex?.DisposeAsync() ?? ValueTask.CompletedTask;
}

/// <summary>
/// Exposes verified Classic report inputs without changing the generic storage schema or acquiring live data.
/// </summary>
internal sealed partial class PipelineStore
{
    /// <summary>
    /// Validates the latest Classic analysis and opens a per-Web streaming report handle in O(1 Web) memory.
    /// Returns null for historical assessments without a native pipeline.
    /// </summary>
    internal static async Task<ClassicReportStream?> OpenClassicReportStreamAsync(
        ScanContext context,
        Guid assessmentId,
        CancellationToken token)
    {
        PhaseRunRow? phase = await ResolveFinishedClassicAnalysisAsync(context, assessmentId, token);
        if (phase == null) return null;

        PinnedManifest manifest = await AnalysisManifestAsync(context, phase.RunId, token);
        await VerifyReportsDigestAsync(context, phase.RunId, token);

        AnalysisReportRowEntry scopeEntry = await context.AnalysisReportRows.AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.AnalysisRunId == phase.RunId && row.Kind == ClassicCompatibility.ScopeKind,
                token) ?? throw new SnapshotIntegrityException("Classic compatibility scope publication is missing.");
        ClassicCompatibilityScopePayload scopePayload =
            new VersionedJson(scopeEntry.PayloadJson).DeserializeValue<ClassicCompatibilityScopePayload>() ??
            throw new SnapshotIntegrityException("Classic compatibility scope publication is missing.");

        SnapshotSeal seal = await ReadSealAsync(context, phase.SnapshotId, token);
        List<ClassicPageAuditChunkSource> chunks = [];
        foreach (Guid auditChunkId in scopePayload.AuditChunkObservationIds ?? [])
        {
            SourceRecord record = await ReadSelectedObservationAsync(context, seal, auditChunkId, manifest, token);
            if (CollectionJson.Kind(record) == "AuditChunk")
                chunks.Add(CollectionJson.Read<ClassicPageAuditChunkSource>(record.Artifact.GetBytes()));
        }

        EphemeralAuditIndex? auditIndex =
            !scopePayload.Scope.Options.SkipUsageInformation && chunks.Any(c => c.Status == "succeeded")
                ? await EphemeralAuditIndex.BuildAsync(context, phase.RunId, token)
                : null;

        Task<IReadOnlyDictionary<PageIdentity, ClassicPageMeasurements>> ReadMeasurementsForWebAsync(
            string webKey,
            ClassicCompatibilityWebPayload webPayload,
            CancellationToken ct) =>
            ReadWebMeasurementsCoreAsync(context, phase.SnapshotId, seal, manifest, webKey, webPayload, ct);

        return new(
            context,
            assessmentId,
            phase.RunId,
            phase.SnapshotId,
            scopePayload.Scope,
            chunks.ToArray(),
            auditIndex,
            ReadMeasurementsForWebAsync);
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
        ILookup<(string RecordKey, string SiteUrl, string WebUrl), ClassicPageDiscovery>? dispositions = null;
        ILookup<PageIdentity?, ClassicPageRow>? pages = null;
        ILookup<(string SiteUrl, string WebUrl, string? PageUrl), ClassicPageWebPart>? parts = null;

        await foreach (SourceObservationRow observation in context.SourceObservations.AsNoTracking()
                           .Where(x => x.SnapshotId == snapshotId &&
                                       string.Compare(x.SourceIdentity, prefix) >= 0 &&
                                       string.Compare(x.SourceIdentity, upper) < 0)
                           .OrderBy(x => x.SourceIdentity)
                           .AsAsyncEnumerable()
                           .WithCancellation(token))
        {
            SourceRecord record = ValidateAndDetachObservation(seal, observation, manifest);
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
        await using ClassicReportStream? stream = await OpenClassicReportStreamAsync(context, assessmentId, token);
        if (stream == null) return null;

        AnalysisReportRowEntry scopeEntry = await context.AnalysisReportRows.AsNoTracking()
            .SingleAsync(row => row.AnalysisRunId == stream.AnalysisRunId && row.Kind == ClassicCompatibility.ScopeKind, token);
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

        await foreach (AnalysisReportRowEntry discoveryEntry in context.AnalysisReportRows.AsNoTracking()
                           .Where(row => row.AnalysisRunId == stream.AnalysisRunId &&
                                         row.Kind == ClassicCompatibility.DiscoveryKind)
                           .OrderBy(row => row.Ordinal)
                           .ThenBy(row => row.RowKey)
                           .AsAsyncEnumerable()
                           .WithCancellation(token))
        {
            ClassicPageDiscovery[] chunk =
                new VersionedJson(discoveryEntry.PayloadJson).DeserializeValue<ClassicPageDiscovery[]>() ?? [];
            discoveries.AddRange(chunk);
        }

        List<ClassicAuditPageStats> audit = [];
        await foreach (AnalysisReportRowEntry auditEntry in context.AnalysisReportRows.AsNoTracking()
                           .Where(row => row.AnalysisRunId == stream.AnalysisRunId && row.Kind == ClassicCompatibility.AuditKind)
                           .OrderBy(row => row.Ordinal)
                           .ThenBy(row => row.RowKey)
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
            phase.RuleVersion != ClassicContentContract.RuleVersion)
            throw new NotSupportedException(
                "Native CSV reporting requires the current Classic source/rule contract; older sealed evidence is not reinterpreted.");
        return phase;
    }
}