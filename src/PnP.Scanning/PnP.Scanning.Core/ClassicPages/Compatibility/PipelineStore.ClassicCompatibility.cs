using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Contracts.Module;
#nullable enable
using System.Collections.Concurrent;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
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
    internal const string MaterializationInProgressProperty = "ClassicMaterializationInProgress";
    internal const string AuditDiagnosticProperty = "ClassicAuditDiagnostic";
    internal const string CurrentMaterializedVersion = "4";
    private int materializeExecutionsForTesting;
    internal int MaterializeExecutionsForTesting => Volatile.Read(ref materializeExecutionsForTesting);
    private int materializeTransactionsForTesting;
    internal int MaterializeTransactionsForTesting => Volatile.Read(ref materializeTransactionsForTesting);
    private int continuationQueriesForTesting;
    internal int ContinuationQueriesForTesting => Volatile.Read(ref continuationQueriesForTesting);

    /// <summary>
    /// Ensures compatibility tables are ready for report export: avoids rebuilding already-materialized v2 projections
    /// matching the current materialization policy version, refreshes older or interrupted projections once on upgrade
    /// (serialized per assessment so concurrent exports never rebuild twice), and skips materialization for finished
    /// format v1 assessments.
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

    /// <summary>
    /// Returns true when the exact analysis run and report digest already completed compatibility materialization
    /// (with no in-progress marker), regardless of whether a newer materialization policy version will subsequently
    /// refresh it on report export.
    /// </summary>
    private static async Task<bool> HasCompletedMaterializationForRunAsync(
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
                         p.Name == MaterializationInProgressProperty))
            .ToDictionaryAsync(p => p.Name, p => p.Value, StringComparer.Ordinal, token);

        if (markers.ContainsKey(MaterializationInProgressProperty))
            return false;

        return markers.TryGetValue(MaterializedRunIdProperty, out string? savedRunId) &&
               string.Equals(savedRunId, runId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
               markers.TryGetValue(MaterializedReportDigestProperty, out string? savedDigest) &&
               string.Equals(savedDigest, reportDigest, StringComparison.Ordinal);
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
                         p.Name == MaterializedVersionProperty ||
                         p.Name == MaterializationInProgressProperty))
            .ToDictionaryAsync(p => p.Name, p => p.Value, StringComparer.Ordinal, token);

        if (markers.ContainsKey(MaterializationInProgressProperty))
            return false;

        return markers.TryGetValue(MaterializedRunIdProperty, out string? savedRunId) &&
               string.Equals(savedRunId, runId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
               markers.TryGetValue(MaterializedReportDigestProperty, out string? savedDigest) &&
               string.Equals(savedDigest, reportDigest, StringComparison.Ordinal) &&
               markers.TryGetValue(MaterializedVersionProperty, out string? savedVersion) &&
               string.Equals(savedVersion, CurrentMaterializedVersion, StringComparison.Ordinal);
    }

    /// <summary>
    /// Validates and materializes immutable per-Web compatibility output into existing assessment report tables in
    /// bounded transactions (row- and byte-capped) with explicit in-progress/completion markers so WAL stays bounded on
    /// large tenants while partial rebuilds are never exposed as complete.
    /// </summary>
    internal async Task<bool> MaterializeClassicAsync(
        Guid assessment,
        Guid runId,
        CancellationToken token,
        bool skipIfCurrent = false)
    {
        const int maxWebsPerTransaction = 8;
        const long maxWebBatchBytes = 4L * 1024 * 1024;
        const int maxRowsPerTransaction = 500;
        using IDisposable compatibilityWriteLease = await SqliteDatabaseCoordinator.EnterCompatibilityWriteAsync(
            DatabasePath(assessment),
            token);
        {
            // Establish ownership of the scratch EphemeralFingerprintStore OUTSIDE WriteAsync so even a SaveChangesAsync,
            // CommitAsync, or cancellation failure after the setup callback returns deterministically disposes it.
            EphemeralFingerprintStore? verifiedReportRows = null;
            try
            {
            // Step 1: Validate completed analysis, verify manifest/report digest while recording per-row fingerprints
            // and expected per-kind counts, and atomically invalidate completion markers while recording
            // ClassicMaterializationInProgress.
            (bool shouldProceed, bool needsClear, bool wroteScopeInSetup, string reportDigest,
                ClassicCompatibilityScopePayload? scopePayload, string auditStatus, string auditSkipReason,
                int expectedScopeSiteChunkRows, int expectedWebRows, int expectedWebContinuationRows,
                int expectedDiscoveryRows, int expectedDiscoveryFragmentRows, int expectedAuditRows) = await WriteAsync(
                assessment,
                async db =>
                {
                    PhaseRunRow phase = await db.PhaseRuns.AsNoTracking().SingleAsync(x => x.RunId == runId, token);
                    AnalysisRunRow analysisRun = await db.AnalysisRuns.AsNoTracking()
                        .SingleAsync(x => x.AnalysisRunId == runId, token);
                    bool finishedOrPublishedAnalysisRoot =
                        phase.Status == ScanStatus.Finished ||
                        (phase.ParentRunId == null &&
                         phase.Kind == PhaseKind.Analysis &&
                         phase.Status == ScanStatus.Running &&
                         analysisRun.ReportDigest != null &&
                         analysisRun.ReportPublishedAtUtc != null);
                    if (!finishedOrPublishedAnalysisRoot || phase.ModuleKey != "classicpage")
                        throw new InvalidOperationException("Classic reporting requires a completed analysis.");
                    if (skipIfCurrent &&
                        await IsAlreadyMaterializedAsync(db, assessment, runId, analysisRun.ReportDigest, token))
                    {
                        // Verify published report integrity even on cache hit so crash-recovery restart can never
                        // settle a root as Finished when AnalysisReportRows are missing or altered.
                        await VerifyReportsDigestAsync(db, runId, token);
                        return (false, false, false, "", (ClassicCompatibilityScopePayload?)null, "", "",
                            0, 0, 0, 0, 0, 0);
                    }

                    Interlocked.Increment(ref materializeExecutionsForTesting);
                    using PinnedManifest manifest = await AnalysisManifestAsync(db, runId, token);
                    if (phase.Status != ScanStatus.Finished)
                        await VerifyAllResultsCommittedAsync(db, runId, manifest, token);
                    string digest = analysisRun.ReportDigest
                        ?? throw new SnapshotIntegrityException("Analysis has no published report digest.");
                    if (analysisRun.ReportPublishedAtUtc == null)
                        throw new SnapshotIntegrityException("Analysis has no published report digest.");

                    int scopeSiteChunkCount = 0;
                    int webCount = 0;
                    int webContinuationCount = 0;
                    int discoveryCount = 0;
                    int discoveryFragmentCount = 0;
                    int auditCount = 0;
                    EphemeralFingerprintStore pinnedReportRows;
                    using (EphemeralFingerprintStore.Builder reportFpBuilder = EphemeralFingerprintStore.CreateBuilder())
                    {
                        async IAsyncEnumerable<(string Kind, string Key, int Ordinal, string PayloadJson)> FingerprintedRows()
                        {
                            await foreach (AnalysisReportRowEntry row in db.AnalysisReportRows.AsNoTracking()
                                               .Where(x => x.AnalysisRunId == runId)
                                               .OrderBy(x => x.Kind)
                                               .ThenBy(x => x.RowKey)
                                               .AsAsyncEnumerable()
                                               .WithCancellation(token))
                            {
                                if (row.Kind == ClassicCompatibility.ScopeSiteChunkKind) scopeSiteChunkCount++;
                                else if (row.Kind == ClassicCompatibility.WebKind) webCount++;
                                else if (row.Kind == ClassicCompatibility.WebContinuationKind)
                                {
                                    webContinuationCount++;
                                    int lastSep = row.RowKey.LastIndexOf('|');
                                    if (lastSep > 0)
                                    {
                                        reportFpBuilder.IncrementOwnerCount(
                                            EphemeralFingerprintStore.OwnerCountKindWebContinuation,
                                            row.RowKey[..lastSep]);
                                    }
                                }
                                else if (row.Kind == ClassicCompatibility.DiscoveryKind) discoveryCount++;
                                else if (row.Kind == ClassicCompatibility.DiscoveryFragmentKind)
                                {
                                    discoveryFragmentCount++;
                                    // RowKey format: "{discoveryRowKey}|{fieldName}|{fragIdx:D6}"
                                    int sep2 = row.RowKey.LastIndexOf('|');
                                    int sep1 = sep2 > 0 ? row.RowKey.LastIndexOf('|', sep2 - 1) : -1;
                                    if (sep1 > 0)
                                    {
                                        reportFpBuilder.IncrementOwnerCount(
                                            EphemeralFingerprintStore.OwnerCountKindDiscoveryFragment,
                                            row.RowKey[..sep1]);
                                    }
                                }
                                else if (row.Kind == ClassicCompatibility.AuditKind) auditCount++;
                                reportFpBuilder.TryAdd(
                                    ReportKeyId(row.Kind, row.RowKey),
                                    ComputeReportRowFingerprint(row.Kind, row.RowKey, row.Ordinal, row.PayloadJson));
                                yield return (row.Kind, row.RowKey, row.Ordinal, row.PayloadJson);
                            }
                        }

                        string actualDigest = await AnalysisReportDigest.ComputeOrderedAsync(FingerprintedRows(), token);
                        if (!string.Equals(actualDigest, digest, StringComparison.Ordinal))
                            throw new SnapshotIntegrityException("Stored report rows differ from their published digest.");
                        pinnedReportRows = reportFpBuilder.Complete();
                        verifiedReportRows?.Dispose();
                        verifiedReportRows = pinnedReportRows;
                    }

                    try
                    {
                        AnalysisReportRowEntry scopeEntry = await db.AnalysisReportRows.AsNoTracking()
                            .SingleOrDefaultAsync(
                                x => x.AnalysisRunId == runId &&
                                     (x.Kind == ClassicCompatibility.ScopeKind ||
                                      x.Kind == ClassicCompatibility.ChunkedScopeKind),
                                token) ?? throw new SnapshotIntegrityException("Classic compatibility scope publication is missing.");
                        if (scopeEntry.Kind == ClassicCompatibility.ScopeKind &&
                            (scopeSiteChunkCount > 0 || webContinuationCount > 0 || discoveryFragmentCount > 0))
                        {
                            throw new SnapshotIntegrityException(
                                "Chunked Classic compatibility publication requires ClassicCompatibilityScopeV2 discriminator.");
                        }

                        VerifyConsumedReportRow(pinnedReportRows, scopeEntry);
                        ClassicCompatibilityScopePayload scope =
                            new VersionedJson(scopeEntry.PayloadJson).DeserializeValue<ClassicCompatibilityScopePayload>() ??
                            throw new SnapshotIntegrityException("Classic compatibility scope publication is missing.");

                        string resolvedAuditStatus = "";
                        string resolvedAuditSkipReason = "";
                        string? pendingAuditDiagnostic = null;
                        if (!scope.Scope.Options.SkipUsageInformation)
                        {
                            // Stream audit chunk observations ONE at a time so even 90 x 16 MiB failed HTTP error
                            // bodies stay O(1 chunk) RAM: summarize compact UsageSkipReason rows incrementally and
                            // cap the single assessment-level ClassicAuditDiagnostic at 64 KiB as chunks arrive.
                            const int maxAuditDiagnosticChars = 64 * 1024;
                            SnapshotSeal seal = await ReadSealAsync(db, phase.SnapshotId, token);
                            int totalChunks = 0;
                            int succeeded = 0;
                            bool allSkipped = true;
                            List<ClassicPageAuditChunkSource> compactChunks = [];
                            StringBuilder diagnosticBuilder = new();
                            HashSet<string> seenErrorHashes = new(StringComparer.Ordinal);
                            bool diagnosticTruncated = false;

                            foreach (Guid auditChunkId in scope.AuditChunkObservationIds ?? [])
                            {
                                SourceRecord source = await ReadSelectedObservationAsync(
                                    db,
                                    seal,
                                    auditChunkId,
                                    manifest,
                                    token);
                                if (CollectionJson.Kind(source) != "AuditChunk") continue;
                                ClassicPageAuditChunkSource chunk =
                                    CollectionJson.Read<ClassicPageAuditChunkSource>(source.Artifact.GetBytes());
                                totalChunks++;
                                if (chunk.Status == "succeeded") succeeded++;
                                if (chunk.Status != "skipped") allSkipped = false;

                                if (!string.IsNullOrEmpty(chunk.Error))
                                {
                                    string oneLineError = ClassicReportCsvProjection.OneLine(chunk.Error);
                                    compactChunks.Add(chunk with { Error = oneLineError });

                                    if (!diagnosticTruncated)
                                    {
                                        string hash = ComputeStreamingUtf8Sha256Hex(chunk.Error);
                                        if (seenErrorHashes.Add(hash))
                                        {
                                            int separatorLen = diagnosticBuilder.Length > 0 ? 2 : 0;
                                            int remaining = maxAuditDiagnosticChars - diagnosticBuilder.Length - separatorLen;
                                            if (remaining <= 0)
                                            {
                                                diagnosticTruncated = true;
                                            }
                                            else
                                            {
                                                if (separatorLen > 0) diagnosticBuilder.Append("; ");
                                                if (chunk.Error.Length <= remaining)
                                                {
                                                    diagnosticBuilder.Append(chunk.Error);
                                                }
                                                else
                                                {
                                                    diagnosticBuilder.Append(chunk.Error, 0, remaining);
                                                    diagnosticTruncated = true;
                                                }
                                            }
                                        }
                                    }
                                }
                                else
                                {
                                    compactChunks.Add(chunk);
                                }
                            }

                            resolvedAuditStatus = totalChunks == 0
                                ? "notcollected"
                                : succeeded == totalChunks
                                    ? "succeeded"
                                    : succeeded > 0
                                        ? "partial"
                                        : allSkipped
                                            ? "skipped"
                                            : "failed";
                            resolvedAuditSkipReason =
                                ClassicReportCsvProjection.UsageSkipReason(compactChunks.ToArray(), resolvedAuditStatus) ?? "";
                            if (diagnosticBuilder.Length > 0)
                            {
                                if (diagnosticTruncated) diagnosticBuilder.Append("... [truncated]");
                                pendingAuditDiagnostic = diagnosticBuilder.ToString();
                            }
                        }

                        bool hasExistingData =
                            await db.Properties.AsNoTracking().AnyAsync(
                                p => p.ScanId == assessment &&
                                     (p.Name == MaterializedRunIdProperty ||
                                      p.Name == MaterializationInProgressProperty),
                                token) ||
                            await db.SiteCollections.AsNoTracking().AnyAsync(x => x.ScanId == assessment, token) ||
                            await db.Webs.AsNoTracking().AnyAsync(x => x.ScanId == assessment, token) ||
                            await db.ClassicPages.AsNoTracking().AnyAsync(x => x.ScanId == assessment, token) ||
                            await db.ClassicPageDiscoveries.AsNoTracking().AnyAsync(x => x.ScanId == assessment, token) ||
                            await db.ClassicWebSummaries.AsNoTracking().AnyAsync(x => x.ScanId == assessment, token) ||
                            await db.ClassicLists.AsNoTracking().AnyAsync(x => x.ScanId == assessment, token) ||
                            await db.ClassicInfoPath.AsNoTracking().AnyAsync(x => x.ScanId == assessment, token) ||
                            await db.Workflows.AsNoTracking().AnyAsync(x => x.ScanId == assessment, token) ||
                            await db.ClassicExtensibilities.AsNoTracking().AnyAsync(x => x.ScanId == assessment, token) ||
                            await db.ClassicUserCustomActions.AsNoTracking().AnyAsync(x => x.ScanId == assessment, token) ||
                            await db.ClassicPageAuditUsages.AsNoTracking().AnyAsync(x => x.ScanId == assessment, token);

                        await db.Properties
                            .Where(p => p.ScanId == assessment &&
                                        (p.Name == MaterializedRunIdProperty ||
                                         p.Name == MaterializedReportDigestProperty ||
                                         p.Name == MaterializedVersionProperty ||
                                         p.Name == MaterializationInProgressProperty ||
                                         p.Name == AuditDiagnosticProperty))
                            .ExecuteDeleteAsync(token);
                        db.Properties.Add(new Property
                        {
                            ScanId = assessment,
                            Name = MaterializationInProgressProperty,
                            Type = "System.String",
                            Value = runId.ToString("D"),
                        });
                        if (!string.IsNullOrEmpty(pendingAuditDiagnostic))
                        {
                            db.Properties.Add(
                                new Property
                                {
                                    ScanId = assessment,
                                    Name = AuditDiagnosticProperty,
                                    Type = "System.String",
                                    Value = pendingAuditDiagnostic,
                                });
                        }
                        // When the DB is fresh (no existing compatibility rows) and scope rows fit within one bounded
                        // transaction (<= 500 rows, <= 4 MiB, and no chunked site rows), insert them in Step 1.
                        bool wroteScopeInSetup = false;
                        long scopeBytes = scope.ScopeDiscovery.Sum(EstimateRowBytes) +
                                          scope.Scope.SiteCollections.Sum(s => EstimateTextBytes(s.SiteUrl) + EstimateTextBytes(s.State.Error) + 64);
                        if (!hasExistingData &&
                            scope.SiteChunkCount == 0 &&
                            scope.ScopeDiscovery.Length + scope.Scope.SiteCollections.Length <= maxRowsPerTransaction &&
                            scopeBytes <= maxWebBatchBytes)
                        {
                            if (scope.ScopeDiscovery.Length > 0)
                                db.ClassicPageDiscoveries.AddRange(scope.ScopeDiscovery);
                            if (scope.Scope.SiteCollections.Length > 0)
                                db.SiteCollections.AddRange(scope.Scope.SiteCollections.Select(site => new SiteCollection
                                {
                                    ScanId = assessment,
                                    SiteUrl = site.SiteUrl,
                                    Status = site.State.Succeeded ? SiteWebStatus.Finished : SiteWebStatus.Failed,
                                    Error = site.State.Error,
                                }));
                            wroteScopeInSetup = true;
                        }

                        Interlocked.Increment(ref materializeTransactionsForTesting);
                        return (true, hasExistingData, wroteScopeInSetup, digest, (ClassicCompatibilityScopePayload?)scope,
                            resolvedAuditStatus, resolvedAuditSkipReason,
                            scopeSiteChunkCount, webCount,
                            webContinuationCount, discoveryCount, discoveryFragmentCount, auditCount);
                    }
                    catch
                    {
                        verifiedReportRows?.Dispose();
                        verifiedReportRows = null;
                        throw;
                    }
                },
                token);

            if (!shouldProceed) return false;
            ClassicCompatibilityScopePayload scopeData = scopePayload!;
            EphemeralFingerprintStore reportFingerprints = verifiedReportRows!;

            using (EphemeralAuditSiteCatalog? auditSiteCatalog = scopeData.Scope.Options.SkipUsageInformation
                       ? null
                       : new EphemeralAuditSiteCatalog())
            try
            {
                // Step 2: Clear compatibility tables in small grouped transactions ONLY when prior rows exist
                // (avoids wasted fsync transactions on fresh assessments while bounding delete WAL on rebuilds).
                if (needsClear)
                    await ClearCompatibilityTablesBoundedAsync(assessment, token);

                // Step 3: Write scope-level discovery and SiteCollections (inline or streamed ScopeSiteChunkKind rows)
                // in bounded transactions when not folded into Step 1. When usage is enabled, stream declared site URLs
                // into the disk-backed EphemeralAuditSiteCatalog instead of accumulating tenant-wide URL lists in RAM.
                auditSiteCatalog?.AddSites(scopeData.Scope.SiteCollectionUrls);
                if (!wroteScopeInSetup)
                {
                    await WriteRowsInBoundedTransactionsAsync(
                        assessment,
                        scopeData.ScopeDiscovery,
                        maxRowsPerTransaction,
                        maxWebBatchBytes,
                        EstimateRowBytes,
                        (db, chunk) => db.ClassicPageDiscoveries.AddRange(chunk),
                        token);
                    await WriteRowsInBoundedTransactionsAsync(
                        assessment,
                        scopeData.Scope.SiteCollections.Select(site => new SiteCollection
                        {
                            ScanId = assessment,
                            SiteUrl = site.SiteUrl,
                            Status = site.State.Succeeded ? SiteWebStatus.Finished : SiteWebStatus.Failed,
                            Error = site.State.Error,
                        }),
                        maxRowsPerTransaction,
                        maxWebBatchBytes,
                        s => EstimateTextBytes(s.SiteUrl) + EstimateTextBytes(s.Error) + 64,
                        (db, chunk) => db.SiteCollections.AddRange(chunk),
                        token);
                }

                int consumedScopeSiteChunkRows = 0;
                if (scopeData.SiteChunkCount > 0)
                {
                    ClassicCompatibility.WebFragmentAssembler siteFragmentAssembler = new();
                    string? afterSiteChunkKey = null;
                    while (true)
                    {
                        AnalysisReportRowEntry? siteChunkEntry;
                        using (await EnterReadAsync(assessment, token))
                        using (ScanContext readDb = CreateContext(assessment, readOnly: true))
                        {
                            IQueryable<AnalysisReportRowEntry> siteChunkQuery = readDb.AnalysisReportRows.AsNoTracking()
                                .Where(x => x.AnalysisRunId == runId && x.Kind == ClassicCompatibility.ScopeSiteChunkKind);
                            if (afterSiteChunkKey != null)
                                siteChunkQuery = siteChunkQuery.Where(x =>
                                    string.Compare(EF.Functions.Collate(x.RowKey, "BINARY"), afterSiteChunkKey) > 0);
                            siteChunkEntry = await siteChunkQuery
                                .OrderBy(x => EF.Functions.Collate(x.RowKey, "BINARY"))
                                .FirstOrDefaultAsync(token);
                        }

                        if (siteChunkEntry == null) break;
                        VerifyConsumedReportRow(reportFingerprints, siteChunkEntry);
                        consumedScopeSiteChunkRows++;
                        afterSiteChunkKey = siteChunkEntry.RowKey;

                        ClassicCompatibilityScopeSiteChunkPayload siteChunk =
                            new VersionedJson(siteChunkEntry.PayloadJson).DeserializeValue<ClassicCompatibilityScopeSiteChunkPayload>() ??
                            throw new SnapshotIntegrityException("Classic compatibility scope site chunk is missing.");
                        if (siteChunk.Fragment is FragmentedFieldChunk siteFrag)
                            siteFragmentAssembler.Ingest(siteFrag);
                        if (siteChunk.SiteCollectionUrls.Length > 0)
                            auditSiteCatalog?.AddSites(siteChunk.SiteCollectionUrls);
                        if (siteChunk.SiteCollections.Length > 0)
                        {
                            await WriteRowsInBoundedTransactionsAsync(
                                assessment,
                                siteChunk.SiteCollections.Select(rawSite =>
                                {
                                    var site = siteFragmentAssembler.ApplyToSiteScope(rawSite);
                                    return new SiteCollection
                                    {
                                        ScanId = assessment,
                                        SiteUrl = site.SiteUrl,
                                        Status = site.State.Succeeded ? SiteWebStatus.Finished : SiteWebStatus.Failed,
                                        Error = site.State.Error,
                                    };
                                }),
                                maxRowsPerTransaction,
                                maxWebBatchBytes,
                                s => EstimateTextBytes(s.SiteUrl) + EstimateTextBytes(s.Error) + 64,
                                (db, chunk) => db.SiteCollections.AddRange(chunk),
                                token);
                        }
                    }

                    siteFragmentAssembler.EnsureComplete();
                }

                if (consumedScopeSiteChunkRows != scopeData.SiteChunkCount ||
                    consumedScopeSiteChunkRows != expectedScopeSiteChunkRows)
                    throw new SnapshotIntegrityException(
                        $"Classic materialization consumed {consumedScopeSiteChunkRows} scope site chunk(s), expected {scopeData.SiteChunkCount} (published {expectedScopeSiteChunkRows}).");

                // Step 4: Keyset-stream per-Web publication rows (and any <= 2 MiB Web continuation chunks for
                // oversized Webs) in bounded transactions (<= 8 Webs, <= 500 rows, <= 4 MiB estimated bytes per commit).
                int consumedWebRows = 0;
                int consumedWebContinuationRows = 0;
                Dictionary<string, int> omittedCounts = new(StringComparer.Ordinal);
                string? afterWebKey = null;
                while (true)
                {
                    List<AnalysisReportRowEntry> webEntries = new(maxWebsPerTransaction);
                    long batchBytes = 0;
                    using (await EnterReadAsync(assessment, token))
                    using (ScanContext readDb = CreateContext(assessment, readOnly: true))
                    {
                        IQueryable<AnalysisReportRowEntry> webQuery = readDb.AnalysisReportRows.AsNoTracking()
                            .Where(x => x.AnalysisRunId == runId && x.Kind == ClassicCompatibility.WebKind);
                        if (afterWebKey != null)
                            webQuery = webQuery.Where(x => string.Compare(EF.Functions.Collate(x.RowKey, "BINARY"), afterWebKey) > 0);
                        await foreach (AnalysisReportRowEntry entry in webQuery
                                           .OrderBy(x => EF.Functions.Collate(x.RowKey, "BINARY"))
                                           .Take(maxWebsPerTransaction)
                                           .AsAsyncEnumerable()
                                           .WithCancellation(token))
                        {
                            VerifyConsumedReportRow(reportFingerprints, entry);
                            long entryBytes = Encoding.UTF8.GetByteCount(entry.PayloadJson);
                            if (webEntries.Count > 0 && batchBytes + entryBytes > maxWebBatchBytes)
                                break;
                            webEntries.Add(entry);
                            batchBytes += entryBytes;
                            if (batchBytes >= maxWebBatchBytes)
                                break;
                        }
                    }

                    if (webEntries.Count == 0) break;
                    afterWebKey = webEntries[^1].RowKey;

                    List<PreparedWebMaterialization> smallBatch = new(webEntries.Count);
                    int smallBatchRows = 0;
                    long smallBatchBytes = 0;

                    async Task FlushSmallWebBatchAsync()
                    {
                        if (smallBatch.Count == 0) return;
                        PreparedWebMaterialization[] toCommit = smallBatch.ToArray();
                        smallBatch.Clear();
                        smallBatchRows = 0;
                        smallBatchBytes = 0;
                        await WriteAsync(
                            assessment,
                            db =>
                            {
                                foreach (PreparedWebMaterialization w in toCommit)
                                {
                                    if (w.Lists.Length > 0) db.ClassicLists.AddRange(w.Lists);
                                    if (w.InfoPaths.Length > 0) db.ClassicInfoPath.AddRange(w.InfoPaths);
                                    if (w.Workflows.Length > 0) db.Workflows.AddRange(w.Workflows);
                                    if (w.Extensibilities.Length > 0) db.ClassicExtensibilities.AddRange(w.Extensibilities);
                                    if (w.UserCustomActions.Length > 0) db.ClassicUserCustomActions.AddRange(w.UserCustomActions);
                                    if (w.Pages.Length > 0) db.ClassicPages.AddRange(w.Pages);
                                    if (w.Parts.Length > 0) db.ClassicPageWebParts.AddRange(w.Parts);
                                    if (w.Discovery.Length > 0) db.ClassicPageDiscoveries.AddRange(w.Discovery);
                                    if (w.Files.Length > 0) db.SPFiles.AddRange(w.Files);
                                    db.ClassicWebSummaries.Add(w.Summary);
                                    db.Webs.Add(w.WebRow);
                                }

                                Interlocked.Increment(ref materializeTransactionsForTesting);
                                return Task.FromResult(true);
                            },
                            token);
                    }

                    foreach (AnalysisReportRowEntry entry in webEntries)
                    {
                        consumedWebRows++;
                        ClassicCompatibilityWebPayload primaryPayload =
                            new VersionedJson(entry.PayloadJson).DeserializeValue<ClassicCompatibilityWebPayload>() ??
                            throw new SnapshotIntegrityException("Classic compatibility Web publication is missing.");
                        // Preserve zero-query fast path for ordinary Webs while remaining backward-compatible with
                        // pre-ContinuationChunkCount oversized publications via the digest-scan index.
                        int expectedForThisWeb = primaryPayload.ContinuationChunkCount > 0
                            ? primaryPayload.ContinuationChunkCount
                            : reportFingerprints.GetOwnerCount(
                                EphemeralFingerprintStore.OwnerCountKindWebContinuation,
                                entry.RowKey);
                        if (expectedForThisWeb > 0)
                        {
                            await FlushSmallWebBatchAsync();
                            consumedWebContinuationRows += await MaterializeContinuationWebBoundedAsync(
                                assessment,
                                runId,
                                entry,
                                primaryPayload,
                                expectedForThisWeb,
                                reportFingerprints,
                                omittedCounts,
                                maxRowsPerTransaction,
                                maxWebBatchBytes,
                                token);
                            continue;
                        }

                        PreparedWebMaterialization prepared = PrepareWebMaterialization(
                            assessment, primaryPayload, omittedCounts);
                        if (prepared.TotalRows > maxRowsPerTransaction || prepared.EstimatedBytes > maxWebBatchBytes)
                        {
                            await FlushSmallWebBatchAsync();
                            await WriteOversizedWebBoundedAsync(
                                assessment, prepared, maxRowsPerTransaction, maxWebBatchBytes, token);
                        }
                        else
                        {
                            if (smallBatch.Count > 0 &&
                                (smallBatchRows + prepared.TotalRows > maxRowsPerTransaction ||
                                 smallBatchBytes + prepared.EstimatedBytes > maxWebBatchBytes))
                                await FlushSmallWebBatchAsync();
                            smallBatch.Add(prepared);
                            smallBatchRows += prepared.TotalRows;
                            smallBatchBytes += prepared.EstimatedBytes;
                        }
                    }

                    await FlushSmallWebBatchAsync();
                }

                if (consumedWebRows != expectedWebRows)
                    throw new SnapshotIntegrityException(
                        $"Classic materialization consumed {consumedWebRows} Web report row(s), expected {expectedWebRows}.");
                if (consumedWebContinuationRows != expectedWebContinuationRows)
                    throw new SnapshotIntegrityException(
                        $"Classic materialization consumed {consumedWebContinuationRows} Web continuation row(s), expected {expectedWebContinuationRows}.");

                foreach (KeyValuePair<string, int> leftOut in omittedCounts)
                    Serilog.Log.Warning(
                        "{Count} classic page(s) were left out of the report tables of assessment {AssessmentId} ({Reason}); the report export lists each one in {File}",
                        leftOut.Value,
                        assessment,
                        leftOut.Key,
                        ClassicReportCsvProjection.OmittedCsv);

                // Step 5: Keyset-stream chunked non-Page/scope discovery rows in read batches of up to 32 chunks
                // (bounded by maxWebBatchBytes), merging each chunk's DiscoveryFragmentKind slices immediately on
                // demand and accumulating resolved rows across consecutive small chunks into ONE shared row- and
                // byte-bounded write buffer (avoiding 1 write transaction per small Web discovery chunk!).
                int consumedDiscoveryRows = 0;
                int consumedDiscoveryFragmentRows = 0;
                const int discoveryReadBatchSize = 32;
                List<ClassicPageDiscovery> pendingDiscoveryRows = new(maxRowsPerTransaction);
                long pendingDiscoveryBytes = 0;

                async Task FlushPendingDiscoveriesAsync()
                {
                    if (pendingDiscoveryRows.Count == 0) return;
                    ClassicPageDiscovery[] batch = pendingDiscoveryRows.ToArray();
                    pendingDiscoveryRows.Clear();
                    pendingDiscoveryBytes = 0;
                    await WriteAsync(
                        assessment,
                        db =>
                        {
                            db.ClassicPageDiscoveries.AddRange(batch);
                            Interlocked.Increment(ref materializeTransactionsForTesting);
                            return Task.FromResult(true);
                        },
                        token);
                }

                string? afterDiscoveryKey = null;
                while (true)
                {
                    List<AnalysisReportRowEntry> discoveryBatch = new(discoveryReadBatchSize);
                    long readBatchBytes = 0;
                    using (await EnterReadAsync(assessment, token))
                    using (ScanContext readDb = CreateContext(assessment, readOnly: true))
                    {
                        IQueryable<AnalysisReportRowEntry> discoveryQuery = readDb.AnalysisReportRows.AsNoTracking()
                            .Where(x => x.AnalysisRunId == runId && x.Kind == ClassicCompatibility.DiscoveryKind);
                        if (afterDiscoveryKey != null)
                            discoveryQuery = discoveryQuery.Where(x =>
                                string.Compare(EF.Functions.Collate(x.RowKey, "BINARY"), afterDiscoveryKey) > 0);
                        await foreach (AnalysisReportRowEntry entry in discoveryQuery
                                           .OrderBy(x => EF.Functions.Collate(x.RowKey, "BINARY"))
                                           .Take(discoveryReadBatchSize)
                                           .AsAsyncEnumerable()
                                           .WithCancellation(token))
                        {
                            long entryBytes = Encoding.UTF8.GetByteCount(entry.PayloadJson);
                            if (discoveryBatch.Count > 0 && readBatchBytes + entryBytes > maxWebBatchBytes)
                                break;
                            discoveryBatch.Add(entry);
                            readBatchBytes += entryBytes;
                            if (readBatchBytes >= maxWebBatchBytes)
                                break;
                        }
                    }

                    if (discoveryBatch.Count == 0) break;
                    afterDiscoveryKey = discoveryBatch[^1].RowKey;

                    foreach (AnalysisReportRowEntry discoveryEntry in discoveryBatch)
                    {
                        VerifyConsumedReportRow(reportFingerprints, discoveryEntry);
                        consumedDiscoveryRows++;

                        ClassicPageDiscovery[] chunk =
                            new VersionedJson(discoveryEntry.PayloadJson).DeserializeValue<ClassicPageDiscovery[]>() ?? [];

                        int expectedFragsForChunk = reportFingerprints.GetOwnerCount(
                            EphemeralFingerprintStore.OwnerCountKindDiscoveryFragment,
                            discoveryEntry.RowKey);
                        if (expectedFragsForChunk > 0)
                        {
                            ClassicCompatibility.WebFragmentAssembler chunkFragAssembler = new();
                            string fragPrefix = discoveryEntry.RowKey + "|";
                            string fragUpper = NextPrefix(fragPrefix);
                            string? afterFragKey = null;
                            int consumedForChunk = 0;
                            while (true)
                            {
                                AnalysisReportRowEntry? fragEntry;
                                using (await EnterReadAsync(assessment, token))
                                using (ScanContext readDb = CreateContext(assessment, readOnly: true))
                                {
                                    IQueryable<AnalysisReportRowEntry> fragQuery = BuildReportRowPrefixQuery(
                                        readDb,
                                        runId,
                                        ClassicCompatibility.DiscoveryFragmentKind,
                                        fragPrefix,
                                        fragUpper,
                                        afterFragKey);
                                    fragEntry = await fragQuery
                                        .OrderBy(x => EF.Functions.Collate(x.RowKey, "BINARY"))
                                        .FirstOrDefaultAsync(token);
                                }

                                if (fragEntry == null) break;
                                VerifyConsumedReportRow(reportFingerprints, fragEntry);
                                consumedForChunk++;
                                consumedDiscoveryFragmentRows++;
                                afterFragKey = fragEntry.RowKey;

                                FragmentedFieldChunk frag =
                                    new VersionedJson(fragEntry.PayloadJson).DeserializeValue<FragmentedFieldChunk>() ??
                                    throw new SnapshotIntegrityException("Classic compatibility discovery fragment is missing.");
                                chunkFragAssembler.Ingest(frag);
                            }

                            if (consumedForChunk != expectedFragsForChunk)
                                throw new SnapshotIntegrityException(
                                    $"Discovery chunk '{discoveryEntry.RowKey}' consumed {consumedForChunk} fragment(s), expected {expectedFragsForChunk}.");

                            for (int i = 0; i < chunk.Length; i++)
                                chunk[i] = chunkFragAssembler.ApplyToDiscovery(chunk[i]);
                            chunkFragAssembler.EnsureComplete();
                        }

                        foreach (ClassicPageDiscovery row in chunk)
                        {
                            long rowBytes = EstimateRowBytes(row);
                            if (pendingDiscoveryRows.Count > 0 &&
                                (pendingDiscoveryRows.Count >= maxRowsPerTransaction ||
                                 pendingDiscoveryBytes + rowBytes > maxWebBatchBytes))
                            {
                                await FlushPendingDiscoveriesAsync();
                            }

                            pendingDiscoveryRows.Add(row);
                            pendingDiscoveryBytes += rowBytes;
                        }
                    }
                }

                await FlushPendingDiscoveriesAsync();

                if (consumedDiscoveryRows != expectedDiscoveryRows)
                    throw new SnapshotIntegrityException(
                        $"Classic materialization consumed {consumedDiscoveryRows} discovery report row(s), expected {expectedDiscoveryRows}.");
                if (consumedDiscoveryFragmentRows != expectedDiscoveryFragmentRows)
                    throw new SnapshotIntegrityException(
                        $"Classic materialization consumed {consumedDiscoveryFragmentRows} discovery fragment row(s), expected {expectedDiscoveryFragmentRows}.");

                // Step 6: Aggregate and materialize Purview audit usage using a WITHOUT ROWID scratch index and
                // bounded row- and byte-capped transactions into assessment.db.
                if (auditSiteCatalog != null)
                {
                    int consumedAuditRows = await MaterializeAuditUsageInSqliteAsync(
                        assessment,
                        runId,
                        scopeData.Scope,
                        auditSiteCatalog,
                        auditStatus,
                        auditSkipReason,
                        maxRowsPerTransaction,
                        maxWebBatchBytes,
                        reportFingerprints,
                        token);
                    if (consumedAuditRows != expectedAuditRows)
                        throw new SnapshotIntegrityException(
                            $"Classic materialization consumed {consumedAuditRows} audit report row(s), expected {expectedAuditRows}.");
                }

                // Step 7: Aggregate Web Part uniques, publishing summaries, and site summaries directly from the
                // finalized Step 4 ClassicWebSummaries (which already carry measurement-aware readiness rollups).
                var tailWebPartUniques = await MaterializeWebPartUniquesBoundedAsync(assessment, token);
                var tailPublishingSummaries = await MaterializePublishingSiteSummariesBoundedAsync(assessment, token);
                var tailSiteSummaries = await MaterializeSiteSummariesBoundedAsync(assessment, token);

                int tailRowCount = tailWebPartUniques.Count + tailPublishingSummaries.Count + tailSiteSummaries.Count;
                if (tailRowCount > maxRowsPerTransaction)
                {
                    if (tailWebPartUniques.Count > 0)
                    {
                        await WriteAsync(assessment, db =>
                        {
                            db.ClassicWebPartUniques.AddRange(tailWebPartUniques);
                            Interlocked.Increment(ref materializeTransactionsForTesting);
                            return Task.FromResult(true);
                        }, token);
                        tailWebPartUniques.Clear();
                    }

                    if (tailPublishingSummaries.Count > 0)
                    {
                        await WriteAsync(assessment, db =>
                        {
                            db.ClassicPublishingSiteSummaries.AddRange(tailPublishingSummaries);
                            Interlocked.Increment(ref materializeTransactionsForTesting);
                            return Task.FromResult(true);
                        }, token);
                        tailPublishingSummaries.Clear();
                    }

                    if (tailSiteSummaries.Count > 0)
                    {
                        await WriteAsync(assessment, db =>
                        {
                            db.ClassicSiteSummaries.AddRange(tailSiteSummaries);
                            Interlocked.Increment(ref materializeTransactionsForTesting);
                            return Task.FromResult(true);
                        }, token);
                        tailSiteSummaries.Clear();
                    }
                }

                // Step 8: Re-verify published report digest inside the final atomic transaction so no altered or
                // deleted report rows between Steps 1 and 8 can ever be certified with completion markers.
                await WriteAsync(
                    assessment,
                    async db =>
                    {
                        if (!await db.Properties.AsNoTracking().AnyAsync(
                                p => p.ScanId == assessment &&
                                     p.Name == MaterializationInProgressProperty &&
                                     p.Value == runId.ToString("D"),
                                token))
                            throw new SnapshotIntegrityException("Classic materialization marker changed concurrently.");

                        AnalysisRunRow currentRun = await db.AnalysisRuns.AsNoTracking()
                            .SingleAsync(x => x.AnalysisRunId == runId, token);
                        if (!string.Equals(currentRun.ReportDigest, reportDigest, StringComparison.Ordinal))
                            throw new SnapshotIntegrityException("Published report digest changed during Classic materialization.");
                        await VerifyReportsDigestAsync(db, runId, token);

                        if (tailWebPartUniques.Count > 0) db.ClassicWebPartUniques.AddRange(tailWebPartUniques);
                        if (tailPublishingSummaries.Count > 0) db.ClassicPublishingSiteSummaries.AddRange(tailPublishingSummaries);
                        if (tailSiteSummaries.Count > 0) db.ClassicSiteSummaries.AddRange(tailSiteSummaries);

                        Scan scan = await db.Scans.SingleAsync(x => x.ScanId == assessment, token);
                        scan.CLIMode = Services.Mode.Classic.ToString();
                        scan.PreScanStatus = scan.PostScanStatus = SiteWebStatus.Finished;

                        await db.Properties
                            .Where(p => p.ScanId == assessment &&
                                        (p.Name == MaterializedRunIdProperty ||
                                         p.Name == MaterializedReportDigestProperty ||
                                         p.Name == MaterializedVersionProperty ||
                                         p.Name == MaterializationInProgressProperty))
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
                        Interlocked.Increment(ref materializeTransactionsForTesting);
                        return true;
                    },
                    token,
                    checkpointWal: true);

                return true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Retain ClassicMaterializationInProgress durably and defer partial-table cleanup to the next
                // run/restart so pause/stop cancellation settles immediately within PipelineCoordinator.SettlementTimeout.
                throw;
            }
            catch
            {
                // Best-effort bounded cleanup of partial compatibility rows on non-cancellation failures while
                // RETAINING ClassicMaterializationInProgress durably; bound BOTH cancellation and SQLite's synchronous
                // busy_timeout so contended databases bail out within ~5 seconds instead of waiting 30s per batch.
                try
                {
                    DateTime cleanupDeadlineUtc = DateTime.UtcNow.AddSeconds(5);
                    using CancellationTokenSource cleanupBudget = new(TimeSpan.FromSeconds(5));
                    await ClearCompatibilityTablesBoundedAsync(assessment, cleanupBudget.Token, cleanupDeadlineUtc);
                }
                catch
                {
                    // ClassicMaterializationInProgress remains set so the next run cleanly rebuilds.
                }

                throw;
            }
            }
            finally
            {
                verifiedReportRows?.Dispose();
            }
        }
    }

    /// <summary>
    /// Builds a mutually exclusive first-page (<c>&gt;= prefix</c>) or continuation (<c>&gt; afterKey</c>) prefix query
    /// over <c>AnalysisReportRows</c> so SQLite uses <c>SeekGT(afterKey)</c> instead of rescanning from <c>SeekGE(prefix)</c>.
    /// </summary>
    internal static IQueryable<AnalysisReportRowEntry> BuildReportRowPrefixQuery(
        ScanContext db,
        Guid runId,
        string kind,
        string prefix,
        string upper,
        string? afterKey) =>
        afterKey == null
            ? db.AnalysisReportRows.AsNoTracking()
                .Where(x => x.AnalysisRunId == runId &&
                            x.Kind == kind &&
                            string.Compare(EF.Functions.Collate(x.RowKey, "BINARY"), prefix) >= 0 &&
                            string.Compare(EF.Functions.Collate(x.RowKey, "BINARY"), upper) < 0)
            : db.AnalysisReportRows.AsNoTracking()
                .Where(x => x.AnalysisRunId == runId &&
                            x.Kind == kind &&
                            string.Compare(EF.Functions.Collate(x.RowKey, "BINARY"), afterKey) > 0 &&
                            string.Compare(EF.Functions.Collate(x.RowKey, "BINARY"), upper) < 0);

    internal static void VerifyConsumedReportRow(
        EphemeralFingerprintStore reportFingerprints,
        AnalysisReportRowEntry entry)
    {
        Guid keyId = ReportKeyId(entry.Kind, entry.RowKey);
        if (!reportFingerprints.TryGet(keyId, out MemberFingerprint expected) ||
            ComputeReportRowFingerprint(entry.Kind, entry.RowKey, entry.Ordinal, entry.PayloadJson) != expected)
            throw new SnapshotIntegrityException("Published report row changed during Classic materialization.");
    }

    private sealed record PreparedWebMaterialization(
        ClassicList[] Lists,
        ClassicInfoPath[] InfoPaths,
        Workflow[] Workflows,
        ClassicExtensibility[] Extensibilities,
        ClassicUserCustomAction[] UserCustomActions,
        ClassicPage[] Pages,
        ClassicPageWebPart[] Parts,
        ClassicPageDiscovery[] Discovery,
        SPFile[] Files,
        ClassicWebSummary Summary,
        Web WebRow,
        long EstimatedBytes)
    {
        internal int TotalRows =>
            Lists.Length + InfoPaths.Length + Workflows.Length + Extensibilities.Length +
            UserCustomActions.Length + Pages.Length + Parts.Length + Discovery.Length + Files.Length + 2;
    }

    private static long EstimateTextBytes(string? value) =>
        string.IsNullOrEmpty(value) ? 0L : Encoding.UTF8.GetByteCount(value);

    private static long EstimateRowBytes(ClassicPageDiscovery row) =>
        EstimateTextBytes(row.SiteUrl) + EstimateTextBytes(row.WebUrl) + EstimateTextBytes(row.RecordKey) +
        EstimateTextBytes(row.RowType) + EstimateTextBytes(row.ScopeType) + EstimateTextBytes(row.ParentScopeKey) +
        EstimateTextBytes(row.Url) + EstimateTextBytes(row.FileName) + EstimateTextBytes(row.CustomizedPageStatus) +
        EstimateTextBytes(row.PageType) + EstimateTextBytes(row.ContentTypeId) + EstimateTextBytes(row.SetupPath) +
        EstimateTextBytes(row.ObservationMethod) + EstimateTextBytes(row.DiscoveryStatus) +
        EstimateTextBytes(row.AssessmentStatus) + EstimateTextBytes(row.ErrorStage) +
        EstimateTextBytes(row.ErrorCodes) + EstimateTextBytes(row.ErrorDetail) +
        EstimateTextBytes(row.EvidenceJson) + 160;

    private static long EstimateRowBytes(ClassicPageWebPart row) =>
        EstimateTextBytes(row.SiteUrl) + EstimateTextBytes(row.WebUrl) + EstimateTextBytes(row.PageUrl) +
        EstimateTextBytes(row.WebPartType) + EstimateTextBytes(row.WebPartTypeShort) +
        EstimateTextBytes(row.WebPartTitle) + EstimateTextBytes(row.WebPartProperties) +
        EstimateTextBytes(row.ZoneId) + 160;

    private static long EstimateRowBytes(SPFile row) =>
        EstimateTextBytes(row.SiteUrl) + EstimateTextBytes(row.WebUrl) + EstimateTextBytes(row.ServerRelativeUrl) +
        EstimateTextBytes(row.FileName) + EstimateTextBytes(row.ContentTypeId) +
        EstimateTextBytes(row.CustomizedPageStatus) + EstimateTextBytes(row.SetupPath) +
        EstimateTextBytes(row.FileReadState) + EstimateTextBytes(row.FileErrorCodes) +
        EstimateTextBytes(row.FileErrorDetail) + EstimateTextBytes(row.ProvenanceJson) +
        EstimateTextBytes(row.CoverageState) + EstimateTextBytes(row.ClientSideApplicationId) +
        EstimateTextBytes(row.HtmlFileType) + EstimateTextBytes(row.FileType) + EstimateTextBytes(row.BSN) +
        EstimateTextBytes(row.ItemMetadataReadState) + EstimateTextBytes(row.ItemMetadataFieldStatesJson) +
        EstimateTextBytes(row.NoExecuteRaw) + EstimateTextBytes(row.NoExecuteSource) +
        EstimateTextBytes(row.NoExecuteReadState) + EstimateTextBytes(row.AspxEvidenceJson) + 224;

    private static long EstimateRowBytes(ClassicPage row) =>
        EstimateTextBytes(row.SiteUrl) + EstimateTextBytes(row.WebUrl) + EstimateTextBytes(row.PageUrl) +
        EstimateTextBytes(row.PageName) + EstimateTextBytes(row.PageType) + EstimateTextBytes(row.ListUrl) +
        EstimateTextBytes(row.ListTitle) + EstimateTextBytes(row.DiscoveryStatus) +
        EstimateTextBytes(row.AssessmentStatus) + EstimateTextBytes(row.Layout) +
        EstimateTextBytes(row.CustomizedPageStatus) + EstimateTextBytes(row.LayoutUrl) +
        EstimateTextBytes(row.LayoutCustomizedPageStatus) + EstimateTextBytes(row.ModifiedBy) +
        EstimateTextBytes(row.UnmappedWebParts) + EstimateTextBytes(row.RemediationCode) + 224;

    private static long EstimateRowBytes(ClassicList row) =>
        EstimateTextBytes(row.SiteUrl) + EstimateTextBytes(row.WebUrl) + EstimateTextBytes(row.ListUrl) +
        EstimateTextBytes(row.ListTitle) + EstimateTextBytes(row.ListTemplateType) +
        EstimateTextBytes(row.ListTemplate) + EstimateTextBytes(row.ListExperience) +
        EstimateTextBytes(row.DefaultViewRenderType) + EstimateTextBytes(row.RemediationCode) + 192;

    private static long EstimateRowBytes(ClassicInfoPath row) =>
        EstimateTextBytes(row.SiteUrl) + EstimateTextBytes(row.WebUrl) + EstimateTextBytes(row.ListUrl) +
        EstimateTextBytes(row.ListTitle) + EstimateTextBytes(row.InfoPathUsage) +
        EstimateTextBytes(row.InfoPathTemplate) + EstimateTextBytes(row.RemediationCode) + 160;

    private static long EstimateRowBytes(Workflow row) =>
        EstimateTextBytes(row.SiteUrl) + EstimateTextBytes(row.WebUrl) + EstimateTextBytes(row.ListUrl) +
        EstimateTextBytes(row.ListTitle) + EstimateTextBytes(row.ContentTypeId) +
        EstimateTextBytes(row.ContentTypeName) + EstimateTextBytes(row.Scope) +
        EstimateTextBytes(row.RestrictToType) + EstimateTextBytes(row.DefinitionName) +
        EstimateTextBytes(row.DefinitionDescription) + EstimateTextBytes(row.SubscriptionName) +
        EstimateTextBytes(row.UsedActions) + EstimateTextBytes(row.UnsupportedActionsInFlow) +
        EstimateTextBytes(row.UsedTriggers) + 224;

    private static long EstimateRowBytes(ClassicExtensibility row) =>
        EstimateTextBytes(row.SiteUrl) + EstimateTextBytes(row.WebUrl) + EstimateTextBytes(row.MasterPage) +
        EstimateTextBytes(row.CustomMasterPage) + EstimateTextBytes(row.AlternateCSS) +
        EstimateTextBytes(row.RemediationCode) + 160;

    private static long EstimateRowBytes(ClassicUserCustomAction row) =>
        EstimateTextBytes(row.SiteUrl) + EstimateTextBytes(row.WebUrl) + EstimateTextBytes(row.Title) +
        EstimateTextBytes(row.Name) + EstimateTextBytes(row.Location) + EstimateTextBytes(row.RegistrationType) +
        EstimateTextBytes(row.RegistrationId) + EstimateTextBytes(row.CommandAction) +
        EstimateTextBytes(row.CommandUIExtension) + EstimateTextBytes(row.Description) +
        EstimateTextBytes(row.ScriptBlock) + EstimateTextBytes(row.ScriptSrc) + EstimateTextBytes(row.Url) +
        EstimateTextBytes(row.Problem) + EstimateTextBytes(row.ListUrl) + EstimateTextBytes(row.ListTitle) +
        EstimateTextBytes(row.RemediationCode) + 224;

    private static long EstimateRowBytes(ClassicPageAuditUsage row) =>
        EstimateTextBytes(row.SiteUrl) + EstimateTextBytes(row.WebUrl) + EstimateTextBytes(row.PageUrl) +
        EstimateTextBytes(row.QueryStatus) + EstimateTextBytes(row.SkipReason) + 128;

    private static PreparedWebMaterialization PrepareWebMaterialization(
        Guid assessment,
        ClassicCompatibilityWebPayload webPayload,
        Dictionary<string, int> omittedCounts)
    {
        ClassicPage[] legacyPages = ClassicCompatibility.LegacyPages(
            webPayload.Pages,
            out ClassicPageOmission[] omitted);
        foreach (ClassicPageOmission item in omitted)
            omittedCounts[item.Reason] = omittedCounts.GetValueOrDefault(item.Reason) + 1;

        ClassicList[] lists = [];
        ClassicInfoPath[] infoPaths = [];
        Workflow[] workflows = [];
        ClassicExtensibility[] extensibilities = [];
        ClassicUserCustomAction[] userCustomActions = [];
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
                componentFailure = "Classic components " + component.State.Status + ": " + component.State.Error;

            T[] Components<T>() =>
                (component.Rows.GetValueOrDefault(typeof(T).Name) ?? [])
                .Select(value => value.Deserialize<T>()!)
                .ToArray();

            lists = Components<ClassicList>();
            infoPaths = Components<ClassicInfoPath>();
            workflows = Components<Workflow>();
            extensibilities = Components<ClassicExtensibility>();
            userCustomActions = Components<ClassicUserCustomAction>();
            existingSummary = Components<ClassicWebSummary>().SingleOrDefault();
        }

        ClassicWebSummary summary = ClassicCompatibility.BuildWeb(
            assessment,
            webPayload.Web,
            legacyPages,
            webPayload.Discovery,
            existingSummary);
        Web webRow = new()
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
        };

        long estimatedBytes =
            lists.Sum(EstimateRowBytes) +
            infoPaths.Sum(EstimateRowBytes) +
            workflows.Sum(EstimateRowBytes) +
            extensibilities.Sum(EstimateRowBytes) +
            userCustomActions.Sum(EstimateRowBytes) +
            legacyPages.Sum(EstimateRowBytes) +
            webPayload.Parts.Sum(EstimateRowBytes) +
            webPayload.Discovery.Sum(EstimateRowBytes) +
            webPayload.Files.Sum(EstimateRowBytes) +
            EstimateTextBytes(webRow.SiteUrl) + EstimateTextBytes(webRow.WebUrl) +
            EstimateTextBytes(webRow.WebUrlAbsolute) + EstimateTextBytes(webRow.Template) +
            EstimateTextBytes(webRow.Error) + EstimateTextBytes(summary.AggregatedRemediationCodes) +
            512;

        return new(
            lists,
            infoPaths,
            workflows,
            extensibilities,
            userCustomActions,
            legacyPages,
            webPayload.Parts,
            webPayload.Discovery,
            webPayload.Files,
            summary,
            webRow,
            estimatedBytes);
    }

    private async Task<int> MaterializeContinuationWebBoundedAsync(
        Guid assessment,
        Guid runId,
        AnalysisReportRowEntry primaryEntry,
        ClassicCompatibilityWebPayload primary,
        int expectedContinuationCount,
        EphemeralFingerprintStore reportFingerprints,
        Dictionary<string, int> omittedCounts,
        int maxRowsPerTransaction,
        long maxBatchBytes,
        CancellationToken token)
    {
        Interlocked.Increment(ref continuationQueriesForTesting);
        List<PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow> allPages = [.. primary.Pages];
        List<ClassicPageDiscovery> allDiscovery = [.. primary.Discovery];
        ClassicWebSummary? existingSummary = null;
        string? componentFailure = null;
        ClassicComponentSource? componentTemplate = primary.Components;
        ClassicCompatibility.WebFragmentAssembler fragmentAssembler = new();

        async Task WriteComponentChunkAsync(ClassicComponentSource rawComponent)
        {
            ClassicComponentSource component = fragmentAssembler.ApplyToComponentState(rawComponent);
            componentTemplate ??= component;
            foreach (KeyValuePair<string, JsonElement[]> rows in component.Rows)
                if (rows.Value.Any(value => value.GetProperty("ScanId").GetGuid() != assessment ||
                                            value.GetProperty("SiteUrl").GetString() != component.SiteUrl ||
                                            value.GetProperty("WebUrl").GetString() != component.WebUrl))
                    throw new SnapshotIntegrityException("Classic component rows have foreign ownership.");

            if (!component.State.Succeeded && component.State.Status != "NotAttempted")
                componentFailure ??= "Classic components " + component.State.Status + ": " + component.State.Error;

            T[] Extract<T>() =>
                (component.Rows.GetValueOrDefault(typeof(T).Name) ?? [])
                .Select(value => value.Deserialize<T>()!)
                .ToArray();

            await WriteRowsInBoundedTransactionsAsync(assessment, Extract<ClassicList>(), maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicLists.AddRange(c), token);
            await WriteRowsInBoundedTransactionsAsync(assessment, Extract<ClassicInfoPath>(), maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicInfoPath.AddRange(c), token);
            await WriteRowsInBoundedTransactionsAsync(assessment, Extract<Workflow>(), maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.Workflows.AddRange(c), token);
            await WriteRowsInBoundedTransactionsAsync(assessment, Extract<ClassicExtensibility>(), maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicExtensibilities.AddRange(c), token);
            await WriteRowsInBoundedTransactionsAsync(assessment, Extract<ClassicUserCustomAction>(), maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicUserCustomActions.AddRange(c), token);
            ClassicWebSummary? compSummary = Extract<ClassicWebSummary>().SingleOrDefault();
            if (compSummary != null) existingSummary = compSummary;
        }

        if (primary.Parts.Length > 0)
            await WriteRowsInBoundedTransactionsAsync(assessment, primary.Parts, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicPageWebParts.AddRange(c), token);
        if (primary.Files.Length > 0)
            await WriteRowsInBoundedTransactionsAsync(assessment, primary.Files, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.SPFiles.AddRange(c), token);
        if (primary.Components != null)
            await WriteComponentChunkAsync(primary.Components);

        string prefix = primaryEntry.RowKey + "|";
        string upper = NextPrefix(prefix);
        string? afterContKey = null;
        int consumed = 0;
        while (true)
        {
            AnalysisReportRowEntry? contEntry;
            using (await EnterReadAsync(assessment, token))
            using (ScanContext readDb = CreateContext(assessment, readOnly: true))
            {
                IQueryable<AnalysisReportRowEntry> q = BuildReportRowPrefixQuery(
                    readDb,
                    runId,
                    ClassicCompatibility.WebContinuationKind,
                    prefix,
                    upper,
                    afterContKey);
                contEntry = await q
                    .OrderBy(x => EF.Functions.Collate(x.RowKey, "BINARY"))
                    .FirstOrDefaultAsync(token);
            }

            if (contEntry == null) break;
            VerifyConsumedReportRow(reportFingerprints, contEntry);
            consumed++;
            afterContKey = contEntry.RowKey;

            ClassicCompatibilityWebContinuationPayload chunk =
                new VersionedJson(contEntry.PayloadJson).DeserializeValue<ClassicCompatibilityWebContinuationPayload>() ??
                throw new SnapshotIntegrityException("Classic compatibility Web continuation chunk is missing.");
            if (chunk.SiteUrl != primary.Web.SiteUrl || chunk.WebUrl != primary.Web.WebUrl)
                throw new SnapshotIntegrityException("Classic compatibility Web continuation chunk has foreign Web ownership.");

            if (chunk.Fragment is FragmentedFieldChunk fragment)
            {
                if (fragmentAssembler.Ingest(fragment) is (string tableName, JsonElement elem))
                {
                    ClassicComponentSource meta = componentTemplate ??
                        throw new SnapshotIntegrityException("Fragmented component row arrived without component metadata.");
                    ClassicComponentSource singleRowComp = meta with
                    {
                        Rows = new Dictionary<string, JsonElement[]>(StringComparer.Ordinal) { [tableName] = [elem] },
                    };
                    await WriteComponentChunkAsync(singleRowComp);
                }
            }

            if (chunk.Pages.Length > 0)
            {
                foreach (PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow page in chunk.Pages)
                    allPages.Add(fragmentAssembler.ApplyToPage(page));
            }

            if (chunk.Discovery.Length > 0)
            {
                foreach (ClassicPageDiscovery disc in chunk.Discovery)
                    allDiscovery.Add(fragmentAssembler.ApplyToDiscovery(disc));
            }

            if (chunk.Parts.Length > 0)
            {
                ClassicPageWebPart[] resolvedParts = fragmentAssembler.HasPending
                    ? chunk.Parts.Select(fragmentAssembler.ApplyToPart).ToArray()
                    : chunk.Parts;
                await WriteRowsInBoundedTransactionsAsync(assessment, resolvedParts, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicPageWebParts.AddRange(c), token);
            }

            if (chunk.Files.Length > 0)
            {
                SPFile[] resolvedFiles = fragmentAssembler.HasPending
                    ? chunk.Files.Select(fragmentAssembler.ApplyToFile).ToArray()
                    : chunk.Files;
                await WriteRowsInBoundedTransactionsAsync(assessment, resolvedFiles, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.SPFiles.AddRange(c), token);
            }

            if (chunk.Components != null)
                await WriteComponentChunkAsync(chunk.Components);
        }

        if (consumed != expectedContinuationCount)
            throw new SnapshotIntegrityException(
                $"Web '{primaryEntry.RowKey}' consumed {consumed} continuation chunk(s), expected {expectedContinuationCount}.");
        PnP.Scanning.Core.ClassicPages.Contracts.Web.WebFacts resolvedWeb = fragmentAssembler.ApplyToWebFacts(primary.Web);
        fragmentAssembler.EnsureComplete();

        ClassicPage[] legacyPages = ClassicCompatibility.LegacyPages(
            allPages.ToArray(),
            out ClassicPageOmission[] omitted);
        foreach (ClassicPageOmission item in omitted)
            omittedCounts[item.Reason] = omittedCounts.GetValueOrDefault(item.Reason) + 1;

        ClassicPageDiscovery[] discoveryArray = allDiscovery.ToArray();
        ClassicWebSummary summary = ClassicCompatibility.BuildWeb(
            assessment,
            resolvedWeb,
            legacyPages,
            discoveryArray,
            existingSummary);
        Web webRow = new()
        {
            ScanId = assessment,
            SiteUrl = resolvedWeb.SiteUrl,
            WebUrl = resolvedWeb.WebUrl,
            WebUrlAbsolute = resolvedWeb.SiteUrl.TrimEnd('/') +
                             (resolvedWeb.WebUrl == "/" ? "" : resolvedWeb.WebUrl),
            Template = resolvedWeb.WebTemplate,
            Status = resolvedWeb.State.Succeeded && componentFailure == null
                ? SiteWebStatus.Finished
                : SiteWebStatus.Failed,
            Error = resolvedWeb.State.Error ?? componentFailure,
        };

        await WriteRowsInBoundedTransactionsAsync(assessment, legacyPages, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicPages.AddRange(c), token);
        await WriteRowsInBoundedTransactionsAsync(assessment, discoveryArray, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicPageDiscoveries.AddRange(c), token);
        await WriteAsync(
            assessment,
            db =>
            {
                db.ClassicWebSummaries.Add(summary);
                db.Webs.Add(webRow);
                Interlocked.Increment(ref materializeTransactionsForTesting);
                return Task.FromResult(true);
            },
            token);
        return consumed;
    }

    private async Task WriteOversizedWebBoundedAsync(
        Guid assessment,
        PreparedWebMaterialization web,
        int maxRowsPerTransaction,
        long maxBatchBytes,
        CancellationToken token)
    {
        await WriteRowsInBoundedTransactionsAsync(assessment, web.Lists, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicLists.AddRange(c), token);
        await WriteRowsInBoundedTransactionsAsync(assessment, web.InfoPaths, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicInfoPath.AddRange(c), token);
        await WriteRowsInBoundedTransactionsAsync(assessment, web.Workflows, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.Workflows.AddRange(c), token);
        await WriteRowsInBoundedTransactionsAsync(assessment, web.Extensibilities, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicExtensibilities.AddRange(c), token);
        await WriteRowsInBoundedTransactionsAsync(assessment, web.UserCustomActions, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicUserCustomActions.AddRange(c), token);
        await WriteRowsInBoundedTransactionsAsync(assessment, web.Pages, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicPages.AddRange(c), token);
        await WriteRowsInBoundedTransactionsAsync(assessment, web.Parts, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicPageWebParts.AddRange(c), token);
        await WriteRowsInBoundedTransactionsAsync(assessment, web.Discovery, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.ClassicPageDiscoveries.AddRange(c), token);
        await WriteRowsInBoundedTransactionsAsync(assessment, web.Files, maxRowsPerTransaction, maxBatchBytes, EstimateRowBytes, (db, c) => db.SPFiles.AddRange(c), token);
        await WriteAsync(
            assessment,
            db =>
            {
                db.ClassicWebSummaries.Add(web.Summary);
                db.Webs.Add(web.WebRow);
                Interlocked.Increment(ref materializeTransactionsForTesting);
                return Task.FromResult(true);
            },
            token);
    }

    private static readonly string[] CompatibilityTableNames =
    [
        "ClassicLists",
        "ClassicInfoPath",
        "Workflows",
        "ClassicExtensibilities",
        "ClassicUserCustomActions",
        "ClassicPages",
        "ClassicPageWebParts",
        "ClassicPageDiscoveries",
        "SPFile",
        "ClassicWebSummaries",
        "SiteCollections",
        "Webs",
        "ClassicWebPartUniques",
        "ClassicPublishingSiteSummaries",
        "ClassicSiteSummaries",
        "ClassicPageAuditUsages",
    ];

    private async Task ClearCompatibilityTablesBoundedAsync(
        Guid assessment,
        CancellationToken token,
        DateTime? cleanupDeadlineUtc = null)
    {
        const int deleteBatchRows = 500;
        int? readTimeoutSeconds = null;
        if (cleanupDeadlineUtc is DateTime initialDeadline)
        {
            int remaining = RemainingCleanupTimeoutSeconds(initialDeadline);
            if (remaining <= 0) return;
            readTimeoutSeconds = remaining;
        }

        List<string> nonEmptyTables = [];
        using (await EnterReadAsync(assessment, token))
        using (ScanContext readDb = CreateContext(assessment, readOnly: true, commandTimeoutSeconds: readTimeoutSeconds))
        {
            await readDb.Database.OpenConnectionAsync(token);
            DbConnection conn = readDb.Database.GetDbConnection();
            string scanIdText = assessment.ToString("D").ToUpperInvariant();
            foreach (string table in CompatibilityTableNames)
            {
                if (cleanupDeadlineUtc is DateTime scanDeadline && RemainingCleanupTimeoutSeconds(scanDeadline) <= 0)
                    return;
                using DbCommand check = conn.CreateCommand();
                check.CommandText = $"SELECT 1 FROM \"{table}\" WHERE \"ScanId\" = $id LIMIT 1;";
                AddParam(check, "$id").Value = scanIdText;
                if (await check.ExecuteScalarAsync(token) != null)
                    nonEmptyTables.Add(table);
            }
        }

        foreach (string table in nonEmptyTables)
        {
            string sql =
                $"DELETE FROM \"{table}\" WHERE rowid IN (SELECT rowid FROM \"{table}\" WHERE \"ScanId\" = {{0}} LIMIT {deleteBatchRows});";
            while (true)
            {
                int? batchTimeoutSeconds = null;
                if (cleanupDeadlineUtc is DateTime deadline)
                {
                    int remaining = RemainingCleanupTimeoutSeconds(deadline);
                    if (remaining <= 0) return;
                    batchTimeoutSeconds = remaining;
                }

                int deleted = await WriteAsync(
                    assessment,
                    async db =>
                    {
                        int rows = await db.Database.ExecuteSqlRawAsync(sql, [assessment], token);
                        Interlocked.Increment(ref materializeTransactionsForTesting);
                        return rows;
                    },
                    token,
                    commandTimeoutSeconds: batchTimeoutSeconds);
                if (deleted < deleteBatchRows) break;
            }
        }
    }

    internal const string ClassicWebPartsContinuationSql =
        "SELECT \"SiteUrl\", \"WebUrl\", \"PageUrl\", \"WebPartIndex\", \"WebPartType\" " +
        "FROM \"ClassicPageWebParts\" " +
        "WHERE \"ScanId\" = $scanId AND (\"SiteUrl\", \"WebUrl\", \"PageUrl\", \"WebPartIndex\") > ($site, $web, $page, $idx) " +
        "ORDER BY \"SiteUrl\", \"WebUrl\", \"PageUrl\", \"WebPartIndex\" " +
        "LIMIT $take;";

    internal const string ClassicWebSummariesContinuationSql =
        "SELECT * FROM \"ClassicWebSummaries\" " +
        "WHERE \"ScanId\" = {0} AND (\"SiteUrl\", \"WebUrl\") > ({1}, {2}) " +
        "ORDER BY \"SiteUrl\", \"WebUrl\" " +
        "LIMIT {3}";

    private async Task<List<ClassicWebPartUnique>> MaterializeWebPartUniquesBoundedAsync(Guid assessment, CancellationToken token)
    {
        const int readPageSize = 1000;
        const int writeBatchSize = 200;
        // Short-circuit when no WebPart rows exist so we avoid creating an unused scratch database.
        using (await EnterReadAsync(assessment, token))
        using (ScanContext probeDb = CreateContext(assessment, readOnly: true))
        {
            if (!await probeDb.ClassicPageWebParts.AsNoTracking().AnyAsync(wp => wp.ScanId == assessment, token))
                return [];
        }

        using SqliteConnection scratch = new("Data Source=;Pooling=False;");
        await scratch.OpenAsync(token);
        using (SqliteCommand setup = scratch.CreateCommand())
        {
            setup.CommandText =
                """
                PRAGMA journal_mode = OFF;
                PRAGMA synchronous = OFF;
                PRAGMA temp_store = FILE;
                PRAGMA cache_size = -2000;
                CREATE TABLE Seen (
                    WebPartType TEXT NOT NULL,
                    SiteUrl TEXT NOT NULL,
                    WebUrl TEXT NOT NULL,
                    PageUrl TEXT NOT NULL,
                    PRIMARY KEY (WebPartType, SiteUrl, WebUrl, PageUrl)
                ) WITHOUT ROWID;
                """;
            await setup.ExecuteNonQueryAsync(token);
        }

            bool anyParts = false;
            using (SqliteTransaction tx = scratch.BeginTransaction())
            using (SqliteCommand insert = scratch.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText =
                    "INSERT OR IGNORE INTO Seen (WebPartType, SiteUrl, WebUrl, PageUrl) VALUES ($t, $s, $w, $p);";
                DbParameter pType = AddParam(insert, "$t");
                DbParameter pSite = AddParam(insert, "$s");
                DbParameter pWeb = AddParam(insert, "$w");
                DbParameter pPage = AddParam(insert, "$p");

                string? afterSite = null;
                string? afterWeb = null;
                string? afterPage = null;
                int afterIndex = -1;
                while (true)
                {
                    List<(string SiteUrl, string WebUrl, string PageUrl, int WebPartIndex, string? WebPartType)> chunk =
                        new(readPageSize);
                    using (await EnterReadAsync(assessment, token))
                    using (ScanContext readDb = CreateContext(assessment, readOnly: true))
                    {
                        await readDb.Database.OpenConnectionAsync(token);
                        DbConnection conn = readDb.Database.GetDbConnection();
                        using DbCommand cmd = conn.CreateCommand();
                        if (afterSite == null)
                        {
                            cmd.CommandText =
                                "SELECT \"SiteUrl\", \"WebUrl\", \"PageUrl\", \"WebPartIndex\", \"WebPartType\" " +
                                "FROM \"ClassicPageWebParts\" " +
                                "WHERE \"ScanId\" = $scanId " +
                                "ORDER BY \"SiteUrl\", \"WebUrl\", \"PageUrl\", \"WebPartIndex\" " +
                                "LIMIT $take;";
                        }
                        else
                        {
                            cmd.CommandText = ClassicWebPartsContinuationSql;
                            AddParam(cmd, "$site").Value = afterSite;
                            AddParam(cmd, "$web").Value = afterWeb!;
                            AddParam(cmd, "$page").Value = afterPage!;
                            AddParam(cmd, "$idx").Value = afterIndex;
                        }

                        AddParam(cmd, "$scanId").Value = assessment.ToString("D").ToUpperInvariant();
                        AddParam(cmd, "$take").Value = readPageSize;
                        using DbDataReader reader = await cmd.ExecuteReaderAsync(token);
                        while (await reader.ReadAsync(token))
                        {
                            chunk.Add((
                                reader.GetString(0),
                                reader.GetString(1),
                                reader.GetString(2),
                                reader.GetInt32(3),
                                reader.IsDBNull(4) ? null : reader.GetString(4)));
                        }
                    }

                    if (chunk.Count == 0) break;
                    anyParts = true;
                    foreach (var wp in chunk)
                    {
                        pType.Value = wp.WebPartType ?? "";
                        pSite.Value = wp.SiteUrl;
                        pWeb.Value = wp.WebUrl;
                        pPage.Value = wp.PageUrl;
                        insert.ExecuteNonQuery();
                    }

                    var last = chunk[^1];
                    afterSite = last.SiteUrl;
                    afterWeb = last.WebUrl;
                    afterPage = last.PageUrl;
                    afterIndex = last.WebPartIndex;
                    if (chunk.Count < readPageSize) break;
                }

                tx.Commit();
            }

            if (!anyParts) return [];

            List<ClassicWebPartUnique> batch = new(writeBatchSize);
            using (SqliteCommand query = scratch.CreateCommand())
            {
                query.CommandText = "SELECT WebPartType, COUNT(*) FROM Seen GROUP BY WebPartType ORDER BY WebPartType;";
                using DbDataReader reader = await query.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    string type = reader.GetString(0);
                    int pageCount = reader.GetInt32(1);
                    batch.Add(new ClassicWebPartUnique
                    {
                        ScanId = assessment,
                        WebPartType = type,
                        InMappingFile = ClassicCompatibility.MappingManager.InMappingFile(type),
                        PageCount = pageCount,
                    });
                    if (batch.Count >= writeBatchSize)
                    {
                        List<ClassicWebPartUnique> toWrite = batch;
                        batch = new(writeBatchSize);
                        await WriteAsync(
                            assessment,
                            db =>
                            {
                                db.ClassicWebPartUniques.AddRange(toWrite);
                                Interlocked.Increment(ref materializeTransactionsForTesting);
                                return Task.FromResult(true);
                            },
                            token);
                    }
                }
            }

            return batch;
        }

    private async Task<List<ClassicPublishingSiteSummary>> MaterializePublishingSiteSummariesBoundedAsync(Guid assessment, CancellationToken token)
    {
        const int siteBatchSize = 100;
        string? lastSiteUrl = null;
        List<ClassicPublishingSiteSummary> pending = [];
        while (true)
        {
            List<ClassicPublishingSiteSummary> summaries = new(siteBatchSize);
            int siteCount;
            using (await EnterReadAsync(assessment, token))
            using (ScanContext readDb = CreateContext(assessment, readOnly: true))
            {
                // Keep ONE single non-pooled connection open for the entire 100-site batch and issue 4 batched
                // IN(...) aggregate/distinct queries across all sites in the batch instead of 500 per-site SELECTs!
                await readDb.Database.OpenConnectionAsync(token);
                IQueryable<string> siteQuery = readDb.ClassicWebSummaries.AsNoTracking()
                    .Where(w => w.ScanId == assessment && (w.IsClassicPublishingSite || w.ClassicPublishingPages > 0))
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
                    .ToListAsync(token);
                siteCount = siteUrls.Count;
                if (siteCount == 0) break;

                // Query 1: Web and publishing-page totals for the entire 100-site batch.
                Dictionary<string, (int WebCount, int PageCount)> totalsBySite =
                    (await readDb.ClassicWebSummaries.AsNoTracking()
                        .Where(w => w.ScanId == assessment && siteUrls.Contains(w.SiteUrl) &&
                                    (w.IsClassicPublishingSite || w.ClassicPublishingPages > 0))
                        .GroupBy(w => w.SiteUrl)
                        .Select(g => new
                        {
                            SiteUrl = g.Key,
                            WebCount = g.Count(),
                            PageCount = g.Sum(w => w.ClassicPublishingPages),
                        })
                        .ToListAsync(token))
                    .ToDictionary(x => x.SiteUrl, x => (x.WebCount, x.PageCount), StringComparer.Ordinal);

                // Query 2: Distinct custom & system master pages across all publishing Webs in this 100-site batch.
                Dictionary<string, SortedSet<string>> siteMastersBySite = new(StringComparer.Ordinal);
                Dictionary<string, SortedSet<string>> systemMastersBySite = new(StringComparer.Ordinal);
                var masterRows = await (
                    from ext in readDb.ClassicExtensibilities.AsNoTracking()
                    join w in readDb.ClassicWebSummaries.AsNoTracking()
                        on new { ext.ScanId, ext.SiteUrl, ext.WebUrl } equals new { w.ScanId, w.SiteUrl, w.WebUrl }
                    where ext.ScanId == assessment && siteUrls.Contains(ext.SiteUrl) &&
                          (w.IsClassicPublishingSite || w.ClassicPublishingPages > 0) &&
                          (!string.IsNullOrEmpty(ext.CustomMasterPage) || !string.IsNullOrEmpty(ext.MasterPage))
                    select new { ext.SiteUrl, ext.CustomMasterPage, ext.MasterPage })
                    .Distinct()
                    .ToListAsync(token);
                foreach (var mr in masterRows)
                {
                    if (!string.IsNullOrEmpty(mr.CustomMasterPage))
                    {
                        if (!siteMastersBySite.TryGetValue(mr.SiteUrl, out SortedSet<string>? set))
                        {
                            set = new(StringComparer.OrdinalIgnoreCase);
                            siteMastersBySite[mr.SiteUrl] = set;
                        }

                        set.Add(mr.CustomMasterPage);
                    }

                    if (!string.IsNullOrEmpty(mr.MasterPage))
                    {
                        if (!systemMastersBySite.TryGetValue(mr.SiteUrl, out SortedSet<string>? set))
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
                    .Where(p => p.ScanId == assessment && siteUrls.Contains(p.SiteUrl) &&
                                p.PageType == ClassicPageRules.PublishingPage &&
                                !string.IsNullOrEmpty(p.Layout))
                    .Select(p => new { p.SiteUrl, p.Layout })
                    .Distinct()
                    .ToListAsync(token);
                foreach (var lr in layoutRows)
                {
                    if (!layoutsBySite.TryGetValue(lr.SiteUrl, out SortedSet<string>? set))
                    {
                        set = new(StringComparer.OrdinalIgnoreCase);
                        layoutsBySite[lr.SiteUrl] = set;
                    }

                    set.Add(lr.Layout);
                }

                // Query 4: Most recent publishing-page modification date per site across the entire 100-site batch.
                Dictionary<string, DateTime?> lastUpdateBySite =
                    (await readDb.ClassicPages.AsNoTracking()
                        .Where(p => p.ScanId == assessment && siteUrls.Contains(p.SiteUrl) &&
                                    p.PageType == ClassicPageRules.PublishingPage &&
                                    p.ModifiedAt != DateTime.MinValue && p.ModifiedAt != DateTime.MaxValue)
                        .GroupBy(p => p.SiteUrl)
                        .Select(g => new
                        {
                            SiteUrl = g.Key,
                            LastUpdate = g.Max(p => (DateTime?)p.ModifiedAt),
                        })
                        .ToListAsync(token))
                    .ToDictionary(x => x.SiteUrl, x => x.LastUpdate, StringComparer.Ordinal);

                foreach (string siteUrl in siteUrls)
                {
                    (int webCount, int pageCount) = totalsBySite.GetValueOrDefault(siteUrl);
                    siteMastersBySite.TryGetValue(siteUrl, out SortedSet<string>? siteMasters);
                    systemMastersBySite.TryGetValue(siteUrl, out SortedSet<string>? systemMasters);
                    layoutsBySite.TryGetValue(siteUrl, out SortedSet<string>? layouts);
                    lastUpdateBySite.TryGetValue(siteUrl, out DateTime? lastUpdate);

                    summaries.Add(new ClassicPublishingSiteSummary
                    {
                        ScanId = assessment,
                        SiteUrl = siteUrl,
                        NumberOfWebs = webCount,
                        NumberOfPages = pageCount,
                        UsedSiteMasterPages = siteMasters is { Count: > 0 } ? string.Join(",", siteMasters) : null,
                        UsedSystemMasterPages = systemMasters is { Count: > 0 } ? string.Join(",", systemMasters) : null,
                        UsedPageLayouts = layouts is { Count: > 0 } ? string.Join(",", layouts) : null,
                        LastPageUpdateDate = lastUpdate,
                    });
                }

                lastSiteUrl = siteUrls[^1];
            }

            if (siteCount < siteBatchSize)
            {
                pending = summaries;
                break;
            }

            if (summaries.Count > 0)
            {
                await WriteAsync(
                    assessment,
                    db =>
                    {
                        db.ClassicPublishingSiteSummaries.AddRange(summaries);
                        Interlocked.Increment(ref materializeTransactionsForTesting);
                        return Task.FromResult(true);
                    },
                    token);
            }
        }

        return pending;
    }

    private async Task WriteRowsInBoundedTransactionsAsync<T>(
        Guid assessment,
        IEnumerable<T> rows,
        int batchSize,
        long maxBatchBytes,
        Func<T, long> estimateBytes,
        Action<ScanContext, List<T>> addBatch,
        CancellationToken token)
    {
        List<T> buffer = new(batchSize);
        long bufferBytes = 0;

        async Task FlushAsync()
        {
            if (buffer.Count == 0) return;
            List<T> chunk = buffer;
            buffer = new(batchSize);
            bufferBytes = 0;
            await WriteAsync(
                assessment,
                db =>
                {
                    addBatch(db, chunk);
                    Interlocked.Increment(ref materializeTransactionsForTesting);
                    return Task.FromResult(true);
                },
                token);
        }

        foreach (T row in rows)
        {
            long rowBytes = Math.Max(0L, estimateBytes(row));
            if (buffer.Count > 0 && (buffer.Count >= batchSize || bufferBytes + rowBytes > maxBatchBytes))
                await FlushAsync();
            buffer.Add(row);
            bufferBytes += rowBytes;
            if (buffer.Count >= batchSize || bufferBytes >= maxBatchBytes)
                await FlushAsync();
        }

        await FlushAsync();
    }

    private async Task<List<ClassicSiteSummary>> MaterializeSiteSummariesBoundedAsync(Guid assessment, CancellationToken token)
    {
        // Stream ClassicWebSummaries using SQLite composite row-value keyset SeekGT on PK (ScanId, SiteUrl, WebUrl)
        // and commit ClassicSiteSummaries in 200-site bounded transactions (returning any small tail for Step 8).
        const int readPageSize = 500;
        const int writeSiteBatch = 200;
        string? afterSite = null;
        string? afterWeb = null;
        string? currentSiteUrl = null;
        ClassicCompatibility.SiteSummaryAccumulator siteAccumulator = new();
        List<ClassicSiteSummary> pendingSummaries = new(writeSiteBatch);

        async Task FlushSummariesAsync()
        {
            if (pendingSummaries.Count == 0) return;
            List<ClassicSiteSummary> chunk = pendingSummaries;
            pendingSummaries = new(writeSiteBatch);
            await WriteAsync(
                assessment,
                db =>
                {
                    db.ClassicSiteSummaries.AddRange(chunk);
                    Interlocked.Increment(ref materializeTransactionsForTesting);
                    return Task.FromResult(true);
                },
                token);
        }

        while (true)
        {
            List<ClassicWebSummary> page;
            using (await EnterReadAsync(assessment, token))
            using (ScanContext readDb = CreateContext(assessment, readOnly: true))
            {
                IQueryable<ClassicWebSummary> query = afterSite == null
                    ? readDb.ClassicWebSummaries.FromSqlRaw(
                            "SELECT * FROM \"ClassicWebSummaries\" WHERE \"ScanId\" = {0} ORDER BY \"SiteUrl\", \"WebUrl\" LIMIT {1}",
                            assessment, readPageSize)
                        .AsNoTracking()
                    : readDb.ClassicWebSummaries.FromSqlRaw(
                            ClassicWebSummariesContinuationSql,
                            assessment, afterSite, afterWeb!, readPageSize)
                        .AsNoTracking();
                page = await query.ToListAsync(token);
            }

            if (page.Count == 0) break;
            foreach (ClassicWebSummary webSummary in page)
            {
                if (currentSiteUrl != null && currentSiteUrl != webSummary.SiteUrl)
                {
                    pendingSummaries.Add(siteAccumulator.Build(assessment, currentSiteUrl));
                    siteAccumulator.Reset();
                    if (pendingSummaries.Count >= writeSiteBatch)
                        await FlushSummariesAsync();
                }

                currentSiteUrl = webSummary.SiteUrl;
                siteAccumulator.Add(webSummary);
            }

            afterSite = page[^1].SiteUrl;
            afterWeb = page[^1].WebUrl;
            if (page.Count < readPageSize) break;
        }

        if (currentSiteUrl != null && siteAccumulator.WebCount > 0)
            pendingSummaries.Add(siteAccumulator.Build(assessment, currentSiteUrl));

        return pendingSummaries;
    }

    /// <summary>
    /// Aggregates ClassicCompatibilityAudit chunks into a disposable scratch SQLite database (<c>WITHOUT ROWID</c>
    /// user-dedup table, no redundant owner-site index) and streams row- and byte-bounded batches into
    /// <c>ClassicPageAuditUsages</c> so WAL growth stays small even with large skip reasons or hundreds of thousands
    /// of audit locators.
    /// </summary>
    private async Task<int> MaterializeAuditUsageInSqliteAsync(
        Guid assessment,
        Guid runId,
        ClassicCollectionScope scope,
        EphemeralAuditSiteCatalog siteCatalog,
        string status,
        string skipReason,
        int maxRowsPerTransaction,
        long maxBatchBytes,
        EphemeralFingerprintStore reportFingerprints,
        CancellationToken token)
    {
        int consumedAuditRows = 0;

        using SqliteConnection scratch = new("Data Source=;Pooling=False;");
        await scratch.OpenAsync(token);
        using (SqliteCommand setup = scratch.CreateCommand())
        {
            setup.CommandText =
                """
                PRAGMA journal_mode = OFF;
                PRAGMA synchronous = OFF;
                PRAGMA temp_store = FILE;
                PRAGMA cache_size = -2000;
                CREATE TABLE _audit_agg (
                    LocatorKey TEXT PRIMARY KEY,
                    OwnerSite TEXT NOT NULL,
                    DisplayLocator TEXT NOT NULL,
                    Views INTEGER NOT NULL,
                    Creates INTEGER NOT NULL,
                    Edits INTEGER NOT NULL
                );
                CREATE TABLE _audit_users (
                    LocatorKey TEXT NOT NULL,
                    UserHash TEXT NOT NULL,
                    PRIMARY KEY (LocatorKey, UserHash)
                ) WITHOUT ROWID;
                """;
            await setup.ExecuteNonQueryAsync(token);
        }

            Lazy<string?> uniqueAuthority = new(() => siteCatalog.UniqueAuthority);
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
                            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..12];
                    skippedFingerprints.Add($"{reasonCode}:{hash}");
                }
            }

            using (SqliteTransaction scratchTx = scratch.BeginTransaction())
            {
                using SqliteCommand upsertAgg = scratch.CreateCommand();
                upsertAgg.Transaction = scratchTx;
                upsertAgg.CommandText =
                    """
                    INSERT INTO _audit_agg (LocatorKey, OwnerSite, DisplayLocator, Views, Creates, Edits)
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

                using SqliteCommand insertUser = scratch.CreateCommand();
                insertUser.Transaction = scratchTx;
                insertUser.CommandText =
                    "INSERT OR IGNORE INTO _audit_users (LocatorKey, UserHash) VALUES ($k, $u);";
                DbParameter pUserKey = AddParam(insertUser, "$k");
                DbParameter pUserHash = AddParam(insertUser, "$u");

                string? afterAuditKey = null;
                while (true)
                {
                    // Stream one audit publication row at a time so large user-hash arrays never stack multiple
                    // multi-MiB JSON payloads in memory simultaneously.
                    AnalysisReportRowEntry? auditEntry;
                    using (await EnterReadAsync(assessment, token))
                    using (ScanContext readDb = CreateContext(assessment, readOnly: true))
                    {
                        IQueryable<AnalysisReportRowEntry> query = readDb.AnalysisReportRows.AsNoTracking()
                            .Where(x => x.AnalysisRunId == runId && x.Kind == ClassicCompatibility.AuditKind);
                        if (afterAuditKey != null)
                            query = query.Where(x => string.Compare(EF.Functions.Collate(x.RowKey, "BINARY"), afterAuditKey) > 0);
                        auditEntry = await query
                            .OrderBy(x => EF.Functions.Collate(x.RowKey, "BINARY"))
                            .FirstOrDefaultAsync(token);
                    }

                    if (auditEntry == null) break;
                    afterAuditKey = auditEntry.RowKey;

                    VerifyConsumedReportRow(reportFingerprints, auditEntry);
                    consumedAuditRows++;
                    ClassicAuditPageStats[] chunkStats =
                        new VersionedJson(auditEntry.PayloadJson).DeserializeValue<ClassicAuditPageStats[]>() ?? [];
                    foreach (ClassicAuditPageStats stat in chunkStats)
                    {
                        long recordCount = (long)stat.Views + stat.Creates + stat.Edits;
                        if (recordCount <= 0) continue;
                        if (!TryNormalizeAuditLocator(stat.PageUrl, uniqueAuthority, out string? locator, out string? errorCode))
                        {
                            if (errorCode == "ambiguous_server_relative_authority" &&
                                !siteCatalog.CouldMatchAnyDeclaredSitePath(stat.PageUrl))
                                continue;
                            RecordSkippedLocator(stat.PageUrl, errorCode!, recordCount);
                            continue;
                        }

                        string? ownerSite = siteCatalog.ResolveOwnerSite(locator!);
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

                scratchTx.Commit();
            }

            // Keyset-paginate _audit_agg in 500-row batches and mark matched sites in the disk-backed site catalog
            // (zero tenant-wide sitesWithStats HashSet in managed RAM).
            string? afterKey = null;
            while (true)
            {
                List<ClassicPageAuditUsage> batch = new(500);
                string? lastKey = null;
                int readCount = 0;
                using (SqliteCommand readAgg = scratch.CreateCommand())
                {
                    readAgg.CommandText = afterKey == null
                        ? $"""
                           SELECT a.LocatorKey, a.OwnerSite, a.DisplayLocator, a.Views, a.Creates, a.Edits,
                                  MIN((SELECT COUNT(*) FROM _audit_users u WHERE u.LocatorKey = a.LocatorKey), {ClassicPageAuditAnalysis.MaxUniqueUsers})
                           FROM _audit_agg a
                           ORDER BY a.LocatorKey
                           LIMIT 500;
                           """
                        : $"""
                           SELECT a.LocatorKey, a.OwnerSite, a.DisplayLocator, a.Views, a.Creates, a.Edits,
                                  MIN((SELECT COUNT(*) FROM _audit_users u WHERE u.LocatorKey = a.LocatorKey), {ClassicPageAuditAnalysis.MaxUniqueUsers})
                           FROM _audit_agg a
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

                        siteCatalog.MarkSiteHasStats(ownerSite);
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
                    await WriteRowsInBoundedTransactionsAsync(
                        assessment,
                        batch,
                        maxRowsPerTransaction,
                        maxBatchBytes,
                        EstimateRowBytes,
                        (db, chunk) => db.ClassicPageAuditUsages.AddRange(chunk),
                        token);
                }

                if (readCount < 500 || lastKey == null) break;
                afterKey = lastKey;
            }

            List<ClassicPageAuditUsage> siteSummaryBatch = new(maxRowsPerTransaction);
            long siteSummaryBatchBytes = 0;
            async Task FlushSiteSummaryBatchAsync()
            {
                if (siteSummaryBatch.Count == 0) return;
                List<ClassicPageAuditUsage> toWrite = siteSummaryBatch;
                siteSummaryBatch = new(maxRowsPerTransaction);
                siteSummaryBatchBytes = 0;
                await WriteAsync(assessment, db =>
                {
                    db.ClassicPageAuditUsages.AddRange(toWrite);
                    Interlocked.Increment(ref materializeTransactionsForTesting);
                    return Task.FromResult(true);
                }, token);
            }

            bool includeAllSites = status == "partial";
            string? afterSummarySite = null;
            while (true)
            {
                List<string> summarySiteBatch = siteCatalog.ReadSummarySitesBatch(afterSummarySite, includeAllSites, maxRowsPerTransaction);
                if (summarySiteBatch.Count == 0) break;
                afterSummarySite = summarySiteBatch[^1];

                foreach (string site in summarySiteBatch)
                {
                    if (!TryAuditServerRelativeLocator(site, out string? siteRelativeUrl))
                    {
                        RecordSkippedLocator(site, "invalid_site_url");
                        continue;
                    }

                    ClassicPageAuditUsage summaryRow = new()
                    {
                        ScanId = assessment,
                        SiteUrl = site,
                        WebUrl = "/",
                        PageUrl = siteRelativeUrl!,
                        AuditWindowStart = scope.AuditWindowStart,
                        AuditWindowEnd = scope.AuditWindowEnd,
                        QueryStatus = status,
                        SkipReason = skipReason,
                    };
                    long rowBytes = EstimateRowBytes(summaryRow);
                    if (siteSummaryBatch.Count > 0 &&
                        (siteSummaryBatch.Count >= maxRowsPerTransaction || siteSummaryBatchBytes + rowBytes > maxBatchBytes))
                    {
                        await FlushSiteSummaryBatchAsync();
                    }

                    siteSummaryBatch.Add(summaryRow);
                    siteSummaryBatchBytes += rowBytes;
                }

                if (summarySiteBatch.Count < maxRowsPerTransaction) break;
            }

            await FlushSiteSummaryBatchAsync();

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

            return consumedAuditRows;
        }

    private static string ComputeStreamingUtf8Sha256Hex(string text)
    {
        using System.Security.Cryptography.IncrementalHash hasher =
            System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        byte[] buffer = new byte[4096];
        ReadOnlySpan<char> remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            int chars = Math.Min(remaining.Length, 1024);
            if (chars < remaining.Length && char.IsHighSurrogate(remaining[chars - 1]))
                chars--;
            int bytes = Encoding.UTF8.GetBytes(remaining[..chars], buffer);
            hasher.AppendData(buffer, 0, bytes);
            remaining = remaining[chars..];
        }

        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    /// <summary>
    /// OS-auto-deleted disk-backed SQLite catalog holding declared site collection URLs, canonical prefix keys, and
    /// matched-audit-stats markers so Classic compatibility materialization stays O(1) RAM even for 100k+ sites.
    /// </summary>
    private sealed class EphemeralAuditSiteCatalog : IDisposable
    {
        private readonly SqliteConnection connection;
        private readonly SqliteCommand insertDeclared;
        private readonly SqliteParameter pDeclaredSite;
        private readonly SqliteCommand insertPrefix;
        private readonly SqliteParameter pPrefixKey;
        private readonly SqliteParameter pPrefixSite;
        private readonly SqliteCommand lookupPrefix;
        private readonly SqliteParameter pLookupKey;
        private readonly SqliteCommand insertSitePath;
        private readonly SqliteParameter pSitePath;
        private readonly SqliteCommand lookupSitePath;
        private readonly SqliteParameter pLookupSitePath;
        private readonly SqliteCommand markStats;
        private readonly SqliteParameter pMarkSite;
        private string? uniqueAuthority;
        private bool authorityAmbiguous;

        internal string? UniqueAuthority => authorityAmbiguous ? null : uniqueAuthority;

        internal EphemeralAuditSiteCatalog()
        {
            connection = new SqliteConnection("Data Source=;Pooling=False;");
            connection.Open();
            try
            {
                using SqliteCommand setup = connection.CreateCommand();
                setup.CommandText =
                    """
                    PRAGMA journal_mode = OFF;
                    PRAGMA synchronous = OFF;
                    PRAGMA temp_store = FILE;
                    PRAGMA cache_size = -2000;
                    CREATE TABLE _declared_sites (
                        SiteUrl TEXT PRIMARY KEY,
                        HasStats INTEGER NOT NULL DEFAULT 0
                    ) WITHOUT ROWID;
                    CREATE TABLE _site_prefixes (
                        PrefixKey TEXT PRIMARY KEY,
                        SiteUrl TEXT NOT NULL
                    ) WITHOUT ROWID;
                    CREATE TABLE _site_paths (
                        PathKey TEXT PRIMARY KEY
                    ) WITHOUT ROWID;
                    """;
                setup.ExecuteNonQuery();

                insertDeclared = connection.CreateCommand();
                insertDeclared.CommandText = "INSERT OR IGNORE INTO _declared_sites (SiteUrl, HasStats) VALUES ($s, 0);";
                pDeclaredSite = insertDeclared.Parameters.Add("$s", SqliteType.Text);

                insertPrefix = connection.CreateCommand();
                insertPrefix.CommandText = "INSERT OR REPLACE INTO _site_prefixes (PrefixKey, SiteUrl) VALUES ($k, $s);";
                pPrefixKey = insertPrefix.Parameters.Add("$k", SqliteType.Text);
                pPrefixSite = insertPrefix.Parameters.Add("$s", SqliteType.Text);

                lookupPrefix = connection.CreateCommand();
                lookupPrefix.CommandText = "SELECT SiteUrl FROM _site_prefixes WHERE PrefixKey = $k;";
                pLookupKey = lookupPrefix.Parameters.Add("$k", SqliteType.Text);

                insertSitePath = connection.CreateCommand();
                insertSitePath.CommandText = "INSERT OR IGNORE INTO _site_paths (PathKey) VALUES ($p);";
                pSitePath = insertSitePath.Parameters.Add("$p", SqliteType.Text);

                lookupSitePath = connection.CreateCommand();
                lookupSitePath.CommandText = "SELECT 1 FROM _site_paths WHERE PathKey = $p;";
                pLookupSitePath = lookupSitePath.Parameters.Add("$p", SqliteType.Text);

                markStats = connection.CreateCommand();
                markStats.CommandText = "UPDATE _declared_sites SET HasStats = 1 WHERE SiteUrl = $s;";
                pMarkSite = markStats.Parameters.Add("$s", SqliteType.Text);
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        internal void AddSites(IEnumerable<string> sites)
        {
            using SqliteTransaction tx = connection.BeginTransaction();
            insertDeclared.Transaction = tx;
            insertPrefix.Transaction = tx;
            insertSitePath.Transaction = tx;
            try
            {
                foreach (string site in sites)
                {
                    ObserveAuthority(site);
                    pDeclaredSite.Value = site;
                    insertDeclared.ExecuteNonQuery();

                    pPrefixKey.Value = NormalizeOwnerSiteKey(site);
                    pPrefixSite.Value = site;
                    insertPrefix.ExecuteNonQuery();

                    if (ClassicPageAuditAnalysis.TryParseStrictHttpsLocator(site, out _, out string? suffix, out _) &&
                        suffix != null)
                    {
                        int delimiter = suffix.IndexOfAny(['?', '#']);
                        string rawPath = (delimiter < 0 ? suffix : suffix[..delimiter]).TrimEnd('/');
                        pSitePath.Value = ClassicPageAuditAnalysis.NormalizePathForComparison(rawPath);
                        insertSitePath.ExecuteNonQuery();
                    }
                }

                tx.Commit();
            }
            finally
            {
                insertDeclared.Transaction = null;
                insertPrefix.Transaction = null;
                insertSitePath.Transaction = null;
            }
        }

        internal bool CouldMatchAnyDeclaredSitePath(string? serverRelativeLocator)
        {
            if (string.IsNullOrEmpty(serverRelativeLocator) || !serverRelativeLocator.StartsWith('/'))
                return false;
            int delimiter = serverRelativeLocator.IndexOfAny(['?', '#']);
            string normalized = ClassicPageAuditAnalysis.NormalizePathForComparison(
                delimiter < 0 ? serverRelativeLocator : serverRelativeLocator[..delimiter]);
            int pos = normalized.LastIndexOf('/');
            while (pos >= 0)
            {
                pLookupSitePath.Value = normalized[..pos];
                if (lookupSitePath.ExecuteScalar() != null)
                    return true;
                if (pos == 0) break;
                pos = normalized[..pos].LastIndexOf('/');
            }

            return false;
        }

        internal string? ResolveOwnerSite(string locator)
        {
            string normalized = NormalizeOwnerSiteKey(locator);
            int authorityEnd = normalized.IndexOf("://", StringComparison.Ordinal);
            int minSlash = authorityEnd < 0 ? 0 : authorityEnd + 3;
            int pos = normalized.LastIndexOf('/');
            while (pos >= minSlash)
            {
                pLookupKey.Value = normalized[..pos];
                object? found = lookupPrefix.ExecuteScalar();
                if (found is string owner)
                    return owner;
                pos = normalized[..pos].LastIndexOf('/');
            }

            return null;
        }

        internal void MarkSiteHasStats(string ownerSite)
        {
            pMarkSite.Value = ownerSite;
            markStats.ExecuteNonQuery();
        }

        internal List<string> ReadSummarySitesBatch(string? afterSiteUrl, bool includeAll, int limit)
        {
            List<string> results = new(limit);
            using SqliteCommand cmd = connection.CreateCommand();
            if (afterSiteUrl == null)
            {
                cmd.CommandText = includeAll
                    ? "SELECT SiteUrl FROM _declared_sites ORDER BY SiteUrl LIMIT $limit;"
                    : "SELECT SiteUrl FROM _declared_sites WHERE HasStats = 0 ORDER BY SiteUrl LIMIT $limit;";
            }
            else
            {
                cmd.CommandText = includeAll
                    ? "SELECT SiteUrl FROM _declared_sites WHERE SiteUrl > $after ORDER BY SiteUrl LIMIT $limit;"
                    : "SELECT SiteUrl FROM _declared_sites WHERE HasStats = 0 AND SiteUrl > $after ORDER BY SiteUrl LIMIT $limit;";
                cmd.Parameters.AddWithValue("$after", afterSiteUrl);
            }

            cmd.Parameters.AddWithValue("$limit", limit);
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
                results.Add(reader.GetString(0));
            return results;
        }

        private void ObserveAuthority(string site)
        {
            if (authorityAmbiguous) return;
            if (!ClassicPageAuditAnalysis.TryParseStrictHttpsLocator(site, out Uri? uri, out _, out _))
            {
                authorityAmbiguous = true;
                uniqueAuthority = null;
                return;
            }

            string current = uri!.GetLeftPart(UriPartial.Authority);
            if (uniqueAuthority == null)
                uniqueAuthority = current;
            else if (!string.Equals(uniqueAuthority, current, StringComparison.OrdinalIgnoreCase))
            {
                authorityAmbiguous = true;
                uniqueAuthority = null;
            }
        }

        public void Dispose()
        {
            insertDeclared.Dispose();
            insertPrefix.Dispose();
            lookupPrefix.Dispose();
            insertSitePath.Dispose();
            lookupSitePath.Dispose();
            markStats.Dispose();
            connection.Dispose();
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
            return raw.ToUpperInvariant();
        int pathStart = raw.IndexOf('/', schemeIdx + 3);
        if (pathStart < 0)
            return raw.ToUpperInvariant();
        string authority = raw[..pathStart].ToUpperInvariant();
        string[] segments = raw[(pathStart + 1)..].Split('/');
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i].Contains('%'))
                segments[i] = DecodeSegmentPreservingEncodedSlashes(segments[i]);
        }

        // Canonical invariant uppercase folding aligns SQLite binary equality with StringComparer.Ordinal across all
        // Unicode code points (including Greek final sigma ς/σ -> Σ).
        return authority + "/" + string.Join('/', segments).ToUpperInvariant();
    }

    private static string DecodeSegmentPreservingEncodedSlashes(string segment)
    {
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

        return string.Join("%2F", parts);
    }

    /// <summary>Builds an ordinal site-prefix lookup table over canonical owner keys for O(path-depth) resolution.</summary>
    internal static Dictionary<string, string> BuildSitePrefixLookup(IEnumerable<string> siteCollectionUrls)
    {
        Dictionary<string, string> lookup = new(StringComparer.Ordinal);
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

    internal static string? TryResolveUniqueAuditAuthority(IEnumerable<string> sites)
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