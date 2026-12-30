#nullable enable
using System.Text;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.PageDependencies.Analysis;
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;

namespace PnP.Scanning.Core.PageDependencies.Export;

/// <summary>One compatible finished PageAnalysis run supplied to <see cref="PageDependencyExport.WriteCompoundedAsync"/>.</summary>
internal sealed record CompoundedPageAnalysisSource(
    Guid AssessmentId,
    Guid AnalysisRunId,
    DependencyRunRow RunRow,
    Func<CancellationToken, Task<ScanContext>> OpenContextAsync);

/// <summary>Counts produced by <see cref="PageDependencyExport.WriteCompoundedAsync"/>.</summary>
internal sealed record CompoundedExportResult(
    int IncludedRuns,
    int ListedPages,
    int SupersededPages,
    int Dependencies,
    int References);

/// <summary>
/// Writes the tables of the Page dependencies report as CSV files, either for one assessment or compounded across all
/// compatible PageAnalysis assessments on disk (latest compatible run wins per listed page).
/// </summary>
internal static class PageDependencyExport
{
    /// <summary>
    /// Writes every file of <see cref="DependencyTables.Files"/> into a folder for one assessment, as UTF-8 in the
    /// dialect the configuration gives. A file holds one row per published row of its table, in key order, read and
    /// written one row at a time.
    /// </summary>
    /// <exception cref="InvalidOperationException">The latest page analysis run of the assessment has not finished.</exception>
    /// <exception cref="NotSupportedException">Another version of the tool collected or analyzed the pages.</exception>
    /// <exception cref="SnapshotIntegrityException">The published rows differ from their committed digest.</exception>
    internal static async Task WriteAsync(
        ScanContext context,
        Guid assessmentId,
        string folder,
        CsvConfiguration config,
        CancellationToken token)
    {
        // Checked before any file is written.
        Guid? analysisRunId = await PipelineStore.FindPageDependencyRowsAsync(context, assessmentId, token);

        Table table = new(context, analysisRunId, folder, config);
        await table.WriteAsync<DependencyPageRow>(DependencyTables.PagesFile, token);
        await table.WriteAsync<DependencyRow>(DependencyTables.DependenciesFile, token);
        await table.WriteAsync<DependencyReferenceRow>(DependencyTables.ReferencesFile, token);
        await table.WriteAsync<PageDependencyRow>(DependencyTables.PageDependenciesFile, token);
        await table.WriteAsync<DependencyGroupRow>(DependencyTables.GroupsFile, token);
        await table.WriteAsync<DependencyRunRow>(DependencyTables.RunFile, token);
        await table.WriteAsync<DependencyRuleRow>(DependencyTables.RulesFile, token);
        await table.WriteAsync<DependencyFindingRow>(DependencyTables.FindingsFile, token);
    }

    /// <summary>
    /// Compounds one or more compatible finished PageAnalysis runs into one consistent set of the eight CSV tables
    /// in <paramref name="folder"/> using an ephemeral indexed SQLite merge store so memory stays O(1) regardless of
    /// total accumulated pages across runs. Keys are matched with exact ordinal (<c>BINARY</c>) semantics matching the
    /// graph producer. When the same page was analyzed in multiple runs, the latest compatible run wins for that page
    /// and its page-owned components; shared non-page dependencies retain outgoing references supported by every
    /// surviving winning page in its originating run so cross-web resolved edges are never lost.
    /// </summary>
    internal static async Task<CompoundedExportResult> WriteCompoundedAsync(
        IReadOnlyList<CompoundedPageAnalysisSource> sources,
        string folder,
        CsvConfiguration config,
        CancellationToken token)
    {
        CompoundedPageAnalysisSource[] ordered = sources
            .OrderBy(source => source.RunRow.CollectedAtUtc)
            .ThenBy(source => source.AssessmentId)
            .ToArray();

        // Single-run exports (such as report --id <id>) have no cross-run deduplication or supersession. Stream
        // verified published rows directly into the target staging folder with zero ephemeral SQLite merge DB unless
        // a legacy pre-ParentKey v1 run requires parent backfill.
        if (ordered.Length == 1 &&
            await TryWriteSingleRunDirectAsync(ordered[0], folder, config, token) is { } directResult)
        {
            return directResult;
        }

        // Keep the ephemeral merge database on the export volume (inside the staging/output folder and deleted before
        // returning) so --path on a large drive is never bounded by the system temp drive.
        Directory.CreateDirectory(folder);
        string mergeDbPath = Path.Combine(
            folder,
            ".pnp-pageanalysis-merge-" + Guid.NewGuid().ToString("N") + ".sqlite");

        try
        {
            string cs = new SqliteConnectionStringBuilder
            {
                DataSource = mergeDbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            }.ToString();

            await using SqliteConnection merge = new(cs);
            await merge.OpenAsync(token);
            await ExecuteNonQueryAsync(merge, @"
                PRAGMA journal_mode = OFF;
                PRAGMA synchronous = OFF;
                PRAGMA temp_store = FILE;
                CREATE TABLE Pages (
                    PageKey TEXT PRIMARY KEY COLLATE BINARY,
                    RunIdx INTEGER NOT NULL,
                    SiteUrl TEXT NOT NULL,
                    WebUrl TEXT NOT NULL,
                    PayloadJson TEXT NOT NULL
                );
                CREATE INDEX IX_Pages_RunIdx ON Pages (RunIdx, PageKey);
                CREATE TABLE RunPages (
                    RunIdx INTEGER NOT NULL,
                    PageKey TEXT NOT NULL COLLATE BINARY,
                    PRIMARY KEY (RunIdx, PageKey)
                );
                CREATE TABLE PageDeps (
                    PageKey TEXT NOT NULL COLLATE BINARY,
                    DependencyKey TEXT NOT NULL COLLATE BINARY,
                    RunIdx INTEGER NOT NULL,
                    Depth INTEGER NOT NULL,
                    AppliesThrough TEXT NOT NULL,
                    NeedsParent INTEGER NOT NULL,
                    PayloadJson TEXT NOT NULL,
                    PRIMARY KEY (PageKey, DependencyKey)
                );
                CREATE INDEX IX_PageDeps_NeedsParent ON PageDeps (RunIdx, PageKey) WHERE NeedsParent = 1;
                CREATE TABLE PageReach (
                    RunIdx INTEGER NOT NULL,
                    PageKey TEXT NOT NULL COLLATE BINARY,
                    DependencyKey TEXT NOT NULL COLLATE BINARY,
                    PRIMARY KEY (RunIdx, DependencyKey, PageKey)
                );
                CREATE TABLE DepReachCount (
                    RunIdx INTEGER NOT NULL,
                    DependencyKey TEXT NOT NULL COLLATE BINARY,
                    ReachCount INTEGER NOT NULL,
                    PRIMARY KEY (RunIdx, DependencyKey)
                );
                CREATE TABLE ActiveDeps (
                    DependencyKey TEXT PRIMARY KEY COLLATE BINARY,
                    Rank INTEGER NOT NULL,
                    WinRunIdx INTEGER NOT NULL
                );
                CREATE TABLE DepContainers (
                    RunIdx INTEGER NOT NULL,
                    DependencyKey TEXT NOT NULL COLLATE BINARY,
                    ContainerKey TEXT NOT NULL COLLATE BINARY,
                    PRIMARY KEY (RunIdx, ContainerKey, DependencyKey)
                );
                CREATE TABLE RunDepMeta (
                    RunIdx INTEGER NOT NULL,
                    DependencyKey TEXT NOT NULL COLLATE BINARY,
                    DependencyType TEXT NOT NULL,
                    CleanName TEXT NOT NULL,
                    SiteUrl TEXT NOT NULL,
                    WebUrl TEXT NOT NULL,
                    ContainerKey TEXT NOT NULL COLLATE BINARY,
                    PRIMARY KEY (RunIdx, DependencyKey)
                );
                CREATE TABLE Deps (
                    DependencyKey TEXT PRIMARY KEY COLLATE BINARY,
                    Rank INTEGER NOT NULL,
                    WinRunIdx INTEGER NOT NULL,
                    PayloadJson TEXT NOT NULL
                );
                CREATE TABLE Refs (
                    ReferenceKey TEXT PRIMARY KEY COLLATE BINARY,
                    PayloadJson TEXT NOT NULL
                );
                CREATE TABLE Rules (
                    RuleId TEXT PRIMARY KEY COLLATE BINARY,
                    PayloadJson TEXT NOT NULL
                );
                CREATE TABLE Findings (
                    FindingKey TEXT PRIMARY KEY COLLATE BINARY,
                    PayloadJson TEXT NOT NULL
                );
                CREATE TABLE SupersededRunDeps (
                    RunIdx INTEGER NOT NULL,
                    DependencyKey TEXT NOT NULL COLLATE BINARY,
                    PRIMARY KEY (RunIdx, DependencyKey)
                );
                CREATE TABLE RunRefsBackfill (
                    ToKey TEXT NOT NULL COLLATE BINARY,
                    FromKey TEXT NOT NULL COLLATE BINARY,
                    FoundIn TEXT NOT NULL,
                    ReferenceAsWritten TEXT NOT NULL,
                    PRIMARY KEY (ToKey, FromKey, FoundIn, ReferenceAsWritten)
                );
            ", token);

            // Pass 1: resolve the latest winning run per listed PageKey (exact BINARY ordinal key) and record which
            // pages were actually listed in each run (RunPages) so supersession suppresses ONLY superseded listed pages
            // and their descendants in their own originating run, never an independently traversed shared layout.
            int supersededPages = 0;
            await using (SqliteTransaction tx = (SqliteTransaction)await merge.BeginTransactionAsync(token))
            {
                await using SqliteCommand existsCmd = merge.CreateCommand();
                existsCmd.Transaction = tx;
                existsCmd.CommandText = "SELECT 1 FROM Pages WHERE PageKey = $k;";
                SqliteParameter pExistsKey = existsCmd.Parameters.Add("$k", SqliteType.Text);

                await using SqliteCommand insRunPage = merge.CreateCommand();
                insRunPage.Transaction = tx;
                insRunPage.CommandText = "INSERT OR IGNORE INTO RunPages (RunIdx, PageKey) VALUES ($r, $k);";
                SqliteParameter pRpRun = insRunPage.Parameters.Add("$r", SqliteType.Integer);
                SqliteParameter pRpKey = insRunPage.Parameters.Add("$k", SqliteType.Text);

                await using SqliteCommand upsertPage = merge.CreateCommand();
                upsertPage.Transaction = tx;
                upsertPage.CommandText = "INSERT OR REPLACE INTO Pages (PageKey, RunIdx, SiteUrl, WebUrl, PayloadJson) VALUES ($k, $r, $su, $wu, $p);";
                SqliteParameter pKey = upsertPage.Parameters.Add("$k", SqliteType.Text);
                SqliteParameter pRun = upsertPage.Parameters.Add("$r", SqliteType.Integer);
                SqliteParameter pSiteUrl = upsertPage.Parameters.Add("$su", SqliteType.Text);
                SqliteParameter pWebUrl = upsertPage.Parameters.Add("$wu", SqliteType.Text);
                SqliteParameter pJson = upsertPage.Parameters.Add("$p", SqliteType.Text);

                for (int runIdx = 0; runIdx < ordered.Length; runIdx++)
                {
                    await using ScanContext context = await ordered[runIdx].OpenContextAsync(token);
                    await foreach (string json in PipelineStore.StreamPublishedRowsAsync(
                                       context, ordered[runIdx].AnalysisRunId, DependencyReportRows.TableOf(DependencyTables.PagesFile), token))
                    {
                        DependencyPageRow page = Deserialize<DependencyPageRow>(json, DependencyTables.PagesFile);
                        pRpRun.Value = runIdx;
                        pRpKey.Value = page.PageKey;
                        await insRunPage.ExecuteNonQueryAsync(token);

                        pExistsKey.Value = page.PageKey;
                        if (await existsCmd.ExecuteScalarAsync(token) != null)
                            supersededPages++;
                        pKey.Value = page.PageKey;
                        pRun.Value = runIdx;
                        pSiteUrl.Value = page.SiteUrl ?? "";
                        pWebUrl.Value = page.WebUrl ?? "";
                        pJson.Value = json;
                        await upsertPage.ExecuteNonQueryAsync(token);
                    }
                }

                await tx.CommitAsync(token);
            }

            // Determine which runs actually own at least one winning page.
            HashSet<int> runsWithWinningPages = [];
            await using (SqliteCommand cmd = merge.CreateCommand())
            {
                cmd.CommandText = "SELECT DISTINCT RunIdx FROM Pages;";
                await using SqliteDataReader rdr = await cmd.ExecuteReaderAsync(token);
                while (await rdr.ReadAsync(token))
                    runsWithWinningPages.Add(rdr.GetInt32(0));
            }

            // Pass 2: ingest surviving PageDependencies per winning page and populate PageReach.
            await using (SqliteTransaction tx = (SqliteTransaction)await merge.BeginTransactionAsync(token))
            {
                // Seed listed pages into PageReach (every winning page reaches itself) and ActiveDeps with top rank.
                await ExecuteNonQueryAsync(merge, @"
                    INSERT OR IGNORE INTO PageReach (RunIdx, PageKey, DependencyKey)
                    SELECT RunIdx, PageKey, PageKey FROM Pages;
                    INSERT OR REPLACE INTO ActiveDeps (DependencyKey, Rank, WinRunIdx)
                    SELECT PageKey, 100, RunIdx FROM Pages;
                ", token, tx);

                await using SqliteCommand checkPageWin = merge.CreateCommand();
                checkPageWin.Transaction = tx;
                checkPageWin.CommandText = "SELECT RunIdx FROM Pages WHERE PageKey = $pk;";
                SqliteParameter pCheckPk = checkPageWin.Parameters.Add("$pk", SqliteType.Text);

                await using SqliteCommand insPageDep = merge.CreateCommand();
                insPageDep.Transaction = tx;
                insPageDep.CommandText = "INSERT OR REPLACE INTO PageDeps (PageKey, DependencyKey, RunIdx, Depth, AppliesThrough, NeedsParent, PayloadJson) VALUES ($pk, $dk, $r, $d, $at, $np, $p);";
                SqliteParameter pPdPk = insPageDep.Parameters.Add("$pk", SqliteType.Text);
                SqliteParameter pPdDk = insPageDep.Parameters.Add("$dk", SqliteType.Text);
                SqliteParameter pPdRun = insPageDep.Parameters.Add("$r", SqliteType.Integer);
                SqliteParameter pPdDepth = insPageDep.Parameters.Add("$d", SqliteType.Integer);
                SqliteParameter pPdThrough = insPageDep.Parameters.Add("$at", SqliteType.Text);
                SqliteParameter pPdNeedsParent = insPageDep.Parameters.Add("$np", SqliteType.Integer);
                SqliteParameter pPdJson = insPageDep.Parameters.Add("$p", SqliteType.Text);

                await using SqliteCommand insPageReach = merge.CreateCommand();
                insPageReach.Transaction = tx;
                insPageReach.CommandText = "INSERT OR IGNORE INTO PageReach (RunIdx, PageKey, DependencyKey) VALUES ($r, $pk, $dk);";
                SqliteParameter pPrRun = insPageReach.Parameters.Add("$r", SqliteType.Integer);
                SqliteParameter pPrPk = insPageReach.Parameters.Add("$pk", SqliteType.Text);
                SqliteParameter pPrDk = insPageReach.Parameters.Add("$dk", SqliteType.Text);

                for (int runIdx = 0; runIdx < ordered.Length; runIdx++)
                {
                    if (!runsWithWinningPages.Contains(runIdx))
                        continue;

                    await using ScanContext context = await ordered[runIdx].OpenContextAsync(token);
                    await foreach (string json in PipelineStore.StreamPublishedRowsAsync(
                                       context, ordered[runIdx].AnalysisRunId, DependencyReportRows.TableOf(DependencyTables.PageDependenciesFile), token))
                    {
                        PageDependencyRow link = Deserialize<PageDependencyRow>(json, DependencyTables.PageDependenciesFile);
                        pCheckPk.Value = link.PageKey;
                        object? winObj = await checkPageWin.ExecuteScalarAsync(token);
                        if (winObj is not long winRun || winRun != runIdx)
                            continue;

                        pPdPk.Value = link.PageKey;
                        pPdDk.Value = link.DependencyKey;
                        pPdRun.Value = runIdx;
                        pPdDepth.Value = link.Depth;
                        pPdThrough.Value = link.AppliesThrough ?? "";
                        pPdNeedsParent.Value = string.IsNullOrWhiteSpace(link.ParentKey) ? 1 : 0;
                        pPdJson.Value = json;
                        await insPageDep.ExecuteNonQueryAsync(token);

                        pPrRun.Value = runIdx;
                        pPrPk.Value = link.PageKey;
                        pPrDk.Value = link.DependencyKey;
                        await insPageReach.ExecuteNonQueryAsync(token);
                    }
                }

                await tx.CommitAsync(token);
            }

            // Pass 3A: ingest winning Dependencies (preserving analyzed/read metadata over later link-only observations),
            // ContainerKey edges, RunDepMeta, and Rules across all winning runs BEFORE References and Findings so
            // both per-run supersession and winning dependency rank are finalized first.
            for (int runIdx = 0; runIdx < ordered.Length; runIdx++)
            {
                if (!runsWithWinningPages.Contains(runIdx))
                    continue;

                await using ScanContext context = await ordered[runIdx].OpenContextAsync(token);
                Guid analysisRunId = ordered[runIdx].AnalysisRunId;

                await using SqliteTransaction tx = (SqliteTransaction)await merge.BeginTransactionAsync(token);

                await using SqliteCommand insContainer = merge.CreateCommand();
                insContainer.Transaction = tx;
                insContainer.CommandText = "INSERT OR IGNORE INTO DepContainers (RunIdx, DependencyKey, ContainerKey) VALUES ($r, $dk, $ck);";
                SqliteParameter pRcRun = insContainer.Parameters.Add("$r", SqliteType.Integer);
                SqliteParameter pRcDk = insContainer.Parameters.Add("$dk", SqliteType.Text);
                SqliteParameter pRcCk = insContainer.Parameters.Add("$ck", SqliteType.Text);
                pRcRun.Value = runIdx;

                await using SqliteCommand insMeta = merge.CreateCommand();
                insMeta.Transaction = tx;
                insMeta.CommandText = "INSERT OR REPLACE INTO RunDepMeta (RunIdx, DependencyKey, DependencyType, CleanName, SiteUrl, WebUrl, ContainerKey) VALUES ($r, $dk, $dt, $cn, $su, $wu, $ck);";
                SqliteParameter pRmRun = insMeta.Parameters.Add("$r", SqliteType.Integer);
                SqliteParameter pRmDk = insMeta.Parameters.Add("$dk", SqliteType.Text);
                SqliteParameter pRmDt = insMeta.Parameters.Add("$dt", SqliteType.Text);
                SqliteParameter pRmCn = insMeta.Parameters.Add("$cn", SqliteType.Text);
                SqliteParameter pRmSu = insMeta.Parameters.Add("$su", SqliteType.Text);
                SqliteParameter pRmWu = insMeta.Parameters.Add("$wu", SqliteType.Text);
                SqliteParameter pRmCk = insMeta.Parameters.Add("$ck", SqliteType.Text);
                pRmRun.Value = runIdx;

                await using SqliteCommand checkListedPage = merge.CreateCommand();
                checkListedPage.Transaction = tx;
                checkListedPage.CommandText = "SELECT RunIdx FROM Pages WHERE PageKey = $dk;";
                SqliteParameter pLpDk = checkListedPage.Parameters.Add("$dk", SqliteType.Text);

                await using SqliteCommand upsertDep = merge.CreateCommand();
                upsertDep.Transaction = tx;
                upsertDep.CommandText = @"
                    INSERT INTO Deps (DependencyKey, Rank, WinRunIdx, PayloadJson) VALUES ($dk, $rk, $r, $p)
                    ON CONFLICT(DependencyKey) DO UPDATE SET
                        Rank = excluded.Rank,
                        WinRunIdx = excluded.WinRunIdx,
                        PayloadJson = excluded.PayloadJson
                    WHERE excluded.Rank > Deps.Rank OR (excluded.Rank = Deps.Rank AND excluded.WinRunIdx >= Deps.WinRunIdx);";
                SqliteParameter pDepDk = upsertDep.Parameters.Add("$dk", SqliteType.Text);
                SqliteParameter pDepRank = upsertDep.Parameters.Add("$rk", SqliteType.Integer);
                SqliteParameter pDepRun = upsertDep.Parameters.Add("$r", SqliteType.Integer);
                SqliteParameter pDepJson = upsertDep.Parameters.Add("$p", SqliteType.Text);
                pDepRun.Value = runIdx;

                await using SqliteCommand upsertActive = merge.CreateCommand();
                upsertActive.Transaction = tx;
                upsertActive.CommandText = @"
                    INSERT INTO ActiveDeps (DependencyKey, Rank, WinRunIdx) VALUES ($dk, $rk, $r)
                    ON CONFLICT(DependencyKey) DO UPDATE SET
                        Rank = excluded.Rank,
                        WinRunIdx = excluded.WinRunIdx
                    WHERE excluded.Rank > ActiveDeps.Rank OR (excluded.Rank = ActiveDeps.Rank AND excluded.WinRunIdx >= ActiveDeps.WinRunIdx);";
                SqliteParameter pAdDk = upsertActive.Parameters.Add("$dk", SqliteType.Text);
                SqliteParameter pAdRank = upsertActive.Parameters.Add("$rk", SqliteType.Integer);
                SqliteParameter pAdRun = upsertActive.Parameters.Add("$r", SqliteType.Integer);
                pAdRun.Value = runIdx;

                await using SqliteCommand checkRunDep = merge.CreateCommand();
                checkRunDep.Transaction = tx;
                checkRunDep.CommandText = "SELECT 1 FROM PageReach WHERE RunIdx = $r AND DependencyKey = $dk LIMIT 1;";
                SqliteParameter pCrRun = checkRunDep.Parameters.Add("$r", SqliteType.Integer);
                SqliteParameter pCrDk = checkRunDep.Parameters.Add("$dk", SqliteType.Text);
                pCrRun.Value = runIdx;

                await foreach (string json in PipelineStore.StreamPublishedRowsAsync(
                                   context, analysisRunId, DependencyReportRows.TableOf(DependencyTables.DependenciesFile), token))
                {
                    DependencyRow dep = Deserialize<DependencyRow>(json, DependencyTables.DependenciesFile);
                    pCrDk.Value = dep.DependencyKey;
                    if (await checkRunDep.ExecuteScalarAsync(token) == null)
                        continue;

                    string containerKey = dep.ContainerKey ?? "";
                    if (!string.IsNullOrEmpty(containerKey))
                    {
                        pRcDk.Value = dep.DependencyKey;
                        pRcCk.Value = containerKey;
                        await insContainer.ExecuteNonQueryAsync(token);
                    }

                    pRmDk.Value = dep.DependencyKey;
                    pRmDt.Value = dep.DependencyType ?? "";
                    pRmCn.Value = DependencyTables.CleanTreeLabel(dep.DisplayName, dep.Name, dep.DependencyType);
                    pRmSu.Value = dep.SiteUrl ?? "";
                    pRmWu.Value = dep.WebUrl ?? "";
                    pRmCk.Value = containerKey;
                    await insMeta.ExecuteNonQueryAsync(token);

                    pLpDk.Value = dep.DependencyKey;
                    object? listedOwnerObj = await checkListedPage.ExecuteScalarAsync(token);
                    if (listedOwnerObj is long listedOwnerRun)
                    {
                        if (listedOwnerRun == runIdx)
                        {
                            pDepDk.Value = dep.DependencyKey;
                            pDepRank.Value = 100;
                            pDepJson.Value = json;
                            await upsertDep.ExecuteNonQueryAsync(token);
                        }
                    }
                    else
                    {
                        // Prefer non-Link typed observations and actual reads over link-only (NotRequested) records;
                        // latest run wins ties.
                        int rank = (string.Equals(dep.DependencyType, DependencyTypes.Link, StringComparison.Ordinal) ? 0 : 2) +
                                   (dep.ReadState == ReadState.NotRequested ? 0 : 1);
                        pDepDk.Value = dep.DependencyKey;
                        pDepRank.Value = rank;
                        pDepJson.Value = json;
                        await upsertDep.ExecuteNonQueryAsync(token);

                        pAdDk.Value = dep.DependencyKey;
                        pAdRank.Value = rank;
                        await upsertActive.ExecuteNonQueryAsync(token);
                    }
                }

                await using SqliteCommand upsertRule = merge.CreateCommand();
                upsertRule.Transaction = tx;
                upsertRule.CommandText = "INSERT OR REPLACE INTO Rules (RuleId, PayloadJson) VALUES ($id, $p);";
                SqliteParameter pRuleId = upsertRule.Parameters.Add("$id", SqliteType.Text);
                SqliteParameter pRuleJson = upsertRule.Parameters.Add("$p", SqliteType.Text);

                await foreach (string json in PipelineStore.StreamPublishedRowsAsync(
                                   context, analysisRunId, DependencyReportRows.TableOf(DependencyTables.RulesFile), token))
                {
                    DependencyRuleRow rule = Deserialize<DependencyRuleRow>(json, DependencyTables.RulesFile);
                    pRuleId.Value = rule.RuleId;
                    pRuleJson.Value = json;
                    await upsertRule.ExecuteNonQueryAsync(token);
                }

                await tx.CommitAsync(token);
            }

            // Compute per-run superseded dependencies ONCE across all runs BEFORE ingesting any references:
            // a dependency is superseded in runIdx iff it was listed as a page in runIdx (or is an arbitrary-depth
            // ContainerKey descendant of such a page in runIdx) AND a different run won that listed page.
            // A file that was NOT listed as a page in runIdx (e.g. a shared publishing layout traversed by an active
            // page in runIdx) is never suppressed in runIdx even if another run listed it as a page.
            await using (SqliteTransaction tx = (SqliteTransaction)await merge.BeginTransactionAsync(token))
            {
                await ExecuteNonQueryAsync(merge, @"
                    WITH RECURSIVE Superseded(RunIdx, DependencyKey) AS (
                        SELECT rp.RunIdx, rp.PageKey
                        FROM RunPages rp
                        JOIN Pages p ON p.PageKey = rp.PageKey
                        WHERE p.RunIdx <> rp.RunIdx
                        UNION
                        SELECT dc.RunIdx, dc.DependencyKey
                        FROM DepContainers dc
                        JOIN Superseded s ON s.RunIdx = dc.RunIdx AND s.DependencyKey = dc.ContainerKey
                        WHERE dc.ContainerKey <> '' AND dc.DependencyKey <> dc.ContainerKey
                    )
                    INSERT OR IGNORE INTO SupersededRunDeps (RunIdx, DependencyKey)
                    SELECT RunIdx, DependencyKey FROM Superseded;

                    INSERT INTO DepReachCount (RunIdx, DependencyKey, ReachCount)
                    SELECT pr.RunIdx, pr.DependencyKey, COUNT(*)
                    FROM PageReach pr
                    WHERE EXISTS (SELECT 1 FROM SupersededRunDeps s WHERE s.RunIdx = pr.RunIdx)
                    GROUP BY pr.RunIdx, pr.DependencyKey;
                ", token, tx);
                await tx.CommitAsync(token);
            }

            // Pass 3B: ingest surviving References and winning Findings (now that ActiveDeps rank winners are finalized
            // across all runs). When a run has ZERO superseded pages (including all single-assessment exports), every
            // published reference in that run is already exact by construction of DependencyWalk and is copied directly.
            // When a run DOES have superseded pages, filter references with per-run supersession checks, same-page
            // co-reachability, and scope validation (web/library scope for NavigationMenu/ListOrLibrary/Column, and
            // leading path-token validation only for AddressForm.Path targets).
            for (int runIdx = 0; runIdx < ordered.Length; runIdx++)
            {
                if (!runsWithWinningPages.Contains(runIdx))
                    continue;

                await using ScanContext context = await ordered[runIdx].OpenContextAsync(token);
                Guid analysisRunId = ordered[runIdx].AnalysisRunId;

                await using SqliteTransaction tx = (SqliteTransaction)await merge.BeginTransactionAsync(token);

                await using SqliteCommand checkRunHasSuperseded = merge.CreateCommand();
                checkRunHasSuperseded.Transaction = tx;
                checkRunHasSuperseded.CommandText = "SELECT 1 FROM SupersededRunDeps WHERE RunIdx = $r LIMIT 1;";
                checkRunHasSuperseded.Parameters.AddWithValue("$r", runIdx);
                bool runHasSupersededPages = await checkRunHasSuperseded.ExecuteScalarAsync(token) != null;

                await using SqliteCommand checkNeedsParent = merge.CreateCommand();
                checkNeedsParent.Transaction = tx;
                checkNeedsParent.CommandText = "SELECT 1 FROM PageDeps WHERE RunIdx = $r AND NeedsParent = 1 LIMIT 1;";
                checkNeedsParent.Parameters.AddWithValue("$r", runIdx);
                bool runNeedsParentBackfill = await checkNeedsParent.ExecuteScalarAsync(token) != null;

                // For legacy v1 runs whose stored PageDependencyRow JSON predates ParentKey, backfill ParentKey
                // strictly from THIS run's own references validated against each page's scope before deduplication.
                if (runNeedsParentBackfill)
                {
                    await BackfillRunParentKeysAsync(
                        merge, tx, context, ordered[runIdx].RunRow.SnapshotId, analysisRunId, runIdx, token);
                }

                await using SqliteCommand upsertRef = merge.CreateCommand();
                upsertRef.Transaction = tx;
                upsertRef.CommandText = "INSERT OR REPLACE INTO Refs (ReferenceKey, PayloadJson) VALUES ($rk, $p);";
                SqliteParameter pRefKey = upsertRef.Parameters.Add("$rk", SqliteType.Text);
                SqliteParameter pRefJson = upsertRef.Parameters.Add("$p", SqliteType.Text);

                if (!runHasSupersededPages)
                {
                    await foreach (string json in PipelineStore.StreamPublishedRowsAsync(
                                       context, analysisRunId, DependencyReportRows.TableOf(DependencyTables.ReferencesFile), token))
                    {
                        DependencyReferenceRow reference = Deserialize<DependencyReferenceRow>(json, DependencyTables.ReferencesFile);
                        pRefKey.Value = reference.ReferenceKey;
                        pRefJson.Value = json;
                        await upsertRef.ExecuteNonQueryAsync(token);
                    }
                }
                else
                {
                    Guid snapshotId = ordered[runIdx].RunRow.SnapshotId;
                    BoundedCache<string, PageScope?> capturedScopes = new(2048, StringComparer.Ordinal);

                    await using SqliteCommand readDepMeta = merge.CreateCommand();
                    readDepMeta.Transaction = tx;
                    readDepMeta.CommandText = "SELECT DependencyType, SiteUrl, WebUrl, ContainerKey FROM RunDepMeta WHERE RunIdx = $r AND DependencyKey = $dk;";
                    SqliteParameter pTmRun = readDepMeta.Parameters.Add("$r", SqliteType.Integer);
                    SqliteParameter pTmDk = readDepMeta.Parameters.Add("$dk", SqliteType.Text);
                    pTmRun.Value = runIdx;

                    // Fallback per-web master map used only when a snapshot does not contain the page's SourceObservation.
                    Dictionary<(string SiteUrl, string WebUrl, string SettingName), string> webMasters = new(WebMasterKeyComparer.Instance);
                    HashSet<(string SiteUrl, string WebUrl)> websWithSettings = new(WebLocationKeyComparer.Instance);
                    await foreach (string json in PipelineStore.StreamPublishedRowsAsync(
                                       context, analysisRunId, DependencyReportRows.TableOf(DependencyTables.ReferencesFile), token))
                    {
                        DependencyReferenceRow r = Deserialize<DependencyReferenceRow>(json, DependencyTables.ReferencesFile);
                        string? settingName = r.FromKey.EndsWith("/setting:masterurl", StringComparison.Ordinal)
                            ? "masterurl"
                            : r.FromKey.EndsWith("/setting:custommasterurl", StringComparison.Ordinal)
                                ? "custommasterurl"
                                : null;
                        if (settingName is null)
                            continue;

                        pTmDk.Value = r.FromKey;
                        await using SqliteDataReader mr = await readDepMeta.ExecuteReaderAsync(token);
                        if (await mr.ReadAsync(token))
                        {
                            string sUrl = mr.GetString(1);
                            string wUrl = mr.GetString(2);
                            webMasters[(sUrl, wUrl, settingName)] = r.ToKey;
                            websWithSettings.Add((sUrl, wUrl));
                        }
                    }

                    await using SqliteCommand checkSuperseded = merge.CreateCommand();
                    checkSuperseded.Transaction = tx;
                    checkSuperseded.CommandText = "SELECT 1 FROM SupersededRunDeps WHERE RunIdx = $r AND DependencyKey = $dk LIMIT 1;";
                    SqliteParameter pSupRun = checkSuperseded.Parameters.Add("$r", SqliteType.Integer);
                    SqliteParameter pSupDk = checkSuperseded.Parameters.Add("$dk", SqliteType.Text);
                    pSupRun.Value = runIdx;

                    await using SqliteCommand readReachCount = merge.CreateCommand();
                    readReachCount.Transaction = tx;
                    readReachCount.CommandText = "SELECT ReachCount FROM DepReachCount WHERE RunIdx = $r AND DependencyKey = $dk;";
                    readReachCount.Parameters.AddWithValue("$r", runIdx);
                    SqliteParameter pRcDk = readReachCount.Parameters.Add("$dk", SqliteType.Text);

                    // Drive the co-reachability self-join from the lower-cardinality endpoint via CROSS JOIN so shared
                    // roots (e.g. seattle.master reached by 10k pages) never scan all pages against narrow targets.
                    await using SqliteCommand queryCoPages = merge.CreateCommand();
                    queryCoPages.Transaction = tx;
                    queryCoPages.CommandText = @"
                        SELECT p.PageKey, p.SiteUrl, p.WebUrl, COALESCE(pm.ContainerKey, '')
                        FROM PageReach a
                        CROSS JOIN PageReach b ON b.RunIdx = a.RunIdx AND b.PageKey = a.PageKey
                        JOIN Pages p ON p.PageKey = a.PageKey
                        LEFT JOIN RunDepMeta pm ON pm.RunIdx = a.RunIdx AND pm.DependencyKey = a.PageKey
                        WHERE a.RunIdx = $r AND a.DependencyKey = $outer AND b.DependencyKey = $inner;";
                    queryCoPages.Parameters.AddWithValue("$r", runIdx);
                    SqliteParameter pCpOuter = queryCoPages.Parameters.Add("$outer", SqliteType.Text);
                    SqliteParameter pCpInner = queryCoPages.Parameters.Add("$inner", SqliteType.Text);

                    await foreach (string json in PipelineStore.StreamPublishedRowsAsync(
                                       context, analysisRunId, DependencyReportRows.TableOf(DependencyTables.ReferencesFile), token))
                    {
                        DependencyReferenceRow reference = Deserialize<DependencyReferenceRow>(json, DependencyTables.ReferencesFile);

                        pSupDk.Value = reference.FromKey;
                        if (await checkSuperseded.ExecuteScalarAsync(token) != null)
                            continue;

                        pRcDk.Value = reference.FromKey;
                        object? fromCntObj = await readReachCount.ExecuteScalarAsync(token);
                        if (fromCntObj is not long fromCount || fromCount <= 0)
                            continue;

                        pRcDk.Value = reference.ToKey;
                        object? toCntObj = await readReachCount.ExecuteScalarAsync(token);
                        if (toCntObj is not long toCount || toCount <= 0)
                            continue;

                        string toType = "";
                        string toSiteUrl = "";
                        string toWebUrl = "";
                        string toContainerKey = "";
                        pTmDk.Value = reference.ToKey;
                        await using (SqliteDataReader metaReader = await readDepMeta.ExecuteReaderAsync(token))
                        {
                            if (!await metaReader.ReadAsync(token))
                                continue;
                            toType = metaReader.GetString(0);
                            toSiteUrl = metaReader.GetString(1);
                            toWebUrl = metaReader.GetString(2);
                            toContainerKey = metaReader.GetString(3);
                        }

                        ScopeTokenKind tokenKind = IsPathAddressed(toType)
                            ? GetReferenceScopeTokenKind(reference)
                            : ScopeTokenKind.None;
                        bool needsScopeValidation = NeedsPageScopeValidation(toType, tokenKind);
                        bool supported = false;
                        if (fromCount <= toCount)
                        {
                            pCpOuter.Value = reference.FromKey;
                            pCpInner.Value = reference.ToKey;
                        }
                        else
                        {
                            pCpOuter.Value = reference.ToKey;
                            pCpInner.Value = reference.FromKey;
                        }

                        await using (SqliteDataReader pageReader = await queryCoPages.ExecuteReaderAsync(token))
                        {
                            while (await pageReader.ReadAsync(token))
                            {
                                string pKey = pageReader.GetString(0);
                                // A surviving winning listed page's own emitted reference is already in pKey's scope.
                                if (!needsScopeValidation || string.Equals(reference.FromKey, pKey, StringComparison.Ordinal))
                                {
                                    supported = true;
                                    break;
                                }

                                PageScope? capturedScope = tokenKind != ScopeTokenKind.None
                                    ? await GetCapturedPageScopeAsync(context, snapshotId, pKey, capturedScopes, token)
                                    : null;

                                if (MatchesPageScope(
                                        reference,
                                        tokenKind,
                                        toType,
                                        toSiteUrl,
                                        toWebUrl,
                                        toContainerKey,
                                        pKey,
                                        pageReader.GetString(1),
                                        pageReader.GetString(2),
                                        pageReader.GetString(3),
                                        capturedScope,
                                        webMasters,
                                        websWithSettings))
                                {
                                    supported = true;
                                    break;
                                }
                            }
                        }

                        if (!supported)
                            continue;

                        pRefKey.Value = reference.ReferenceKey;
                        pRefJson.Value = json;
                        await upsertRef.ExecuteNonQueryAsync(token);
                    }
                }

                await using SqliteCommand checkActiveWin = merge.CreateCommand();
                checkActiveWin.Transaction = tx;
                checkActiveWin.CommandText = "SELECT WinRunIdx FROM ActiveDeps WHERE DependencyKey = $dk;";
                SqliteParameter pAwDk = checkActiveWin.Parameters.Add("$dk", SqliteType.Text);

                await using SqliteCommand upsertFinding = merge.CreateCommand();
                upsertFinding.Transaction = tx;
                upsertFinding.CommandText = "INSERT OR REPLACE INTO Findings (FindingKey, PayloadJson) VALUES ($fk, $p);";
                SqliteParameter pFKey = upsertFinding.Parameters.Add("$fk", SqliteType.Text);
                SqliteParameter pFJson = upsertFinding.Parameters.Add("$p", SqliteType.Text);

                await foreach (string json in PipelineStore.StreamPublishedRowsAsync(
                                   context, analysisRunId, DependencyReportRows.TableOf(DependencyTables.FindingsFile), token))
                {
                    DependencyFindingRow finding = Deserialize<DependencyFindingRow>(json, DependencyTables.FindingsFile);
                    pAwDk.Value = finding.DependencyKey;
                    object? winObj = await checkActiveWin.ExecuteScalarAsync(token);
                    if (winObj is long winRun && winRun == runIdx)
                    {
                        pFKey.Value = finding.FindingKey;
                        pFJson.Value = json;
                        await upsertFinding.ExecuteNonQueryAsync(token);
                    }
                }

                await tx.CommitAsync(token);
            }

            // Pass 4: stream ordered rows out of SQLite directly into the eight CSV files (O(1) RAM).
            int listedPages = await StreamSqliteToCsvAsync<DependencyPageRow>(
                merge, "SELECT PayloadJson FROM Pages ORDER BY PageKey ASC;",
                Path.Join(folder, DependencyTables.PagesFile), config, token);
            int depCount = await StreamSqliteToCsvAsync<DependencyRow>(
                merge, "SELECT PayloadJson FROM Deps ORDER BY DependencyKey ASC;",
                Path.Join(folder, DependencyTables.DependenciesFile), config, token,
                transform: BackfillDependencyRowUrl);
            int refCount = await StreamSqliteToCsvAsync<DependencyReferenceRow>(
                merge, "SELECT PayloadJson FROM Refs ORDER BY ReferenceKey ASC;",
                Path.Join(folder, DependencyTables.ReferencesFile), config, token);
            await StreamSqliteToCsvAsync<PageDependencyRow>(
                merge, "SELECT PayloadJson FROM PageDeps ORDER BY PageKey ASC, DependencyKey ASC;",
                Path.Join(folder, DependencyTables.PageDependenciesFile), config, token);
            await WriteRecordsAsync(
                Path.Join(folder, DependencyTables.GroupsFile),
                DependencyTables.Groups.OrderBy(group => group.SortOrder),
                config);
            await WriteRecordsAsync(
                Path.Join(folder, DependencyTables.RunFile),
                ordered
                    .Select(source => source.RunRow)
                    .OrderByDescending(run => run.CollectedAtUtc)
                    .ThenBy(run => run.ScanId),
                config);
            await StreamSqliteToCsvAsync<DependencyRuleRow>(
                merge, "SELECT PayloadJson FROM Rules ORDER BY RuleId ASC;",
                Path.Join(folder, DependencyTables.RulesFile), config, token);
            await StreamSqliteToCsvAsync<DependencyFindingRow>(
                merge, "SELECT PayloadJson FROM Findings ORDER BY FindingKey ASC;",
                Path.Join(folder, DependencyTables.FindingsFile), config, token);

            return new CompoundedExportResult(
                ordered.Length,
                listedPages,
                supersededPages,
                depCount,
                refCount);
        }
        finally
        {
            SqliteWalkStore.DeleteSqliteFile(mergeDbPath);
        }
    }

    // Streams legacy v1 run references into an indexed SQLite staging table (RunRefsBackfill) and resolves ParentKey
    // one surviving page at a time using PK lookups on ToKey, keeping memory bounded to a single page.
    private static async Task BackfillRunParentKeysAsync(
        SqliteConnection merge,
        SqliteTransaction tx,
        ScanContext context,
        Guid snapshotId,
        Guid analysisRunId,
        int runIdx,
        CancellationToken token)
    {
        await ExecuteNonQueryAsync(merge, "DELETE FROM RunRefsBackfill;", token, tx);

        await using SqliteCommand readMeta = merge.CreateCommand();
        readMeta.Transaction = tx;
        readMeta.CommandText = "SELECT DependencyType, CleanName, SiteUrl, WebUrl, ContainerKey FROM RunDepMeta WHERE RunIdx = $r AND DependencyKey = $dk;";
        SqliteParameter pRmRun = readMeta.Parameters.Add("$r", SqliteType.Integer);
        SqliteParameter pRmDk = readMeta.Parameters.Add("$dk", SqliteType.Text);
        pRmRun.Value = runIdx;

        // 1. Stream this run's references into indexed RunRefsBackfill while capturing tiny per-web master fallbacks.
        Dictionary<(string SiteUrl, string WebUrl, string SettingName), string> webMasters = new(WebMasterKeyComparer.Instance);
        HashSet<(string SiteUrl, string WebUrl)> websWithSettings = new(WebLocationKeyComparer.Instance);
        await using (SqliteCommand insRef = merge.CreateCommand())
        {
            insRef.Transaction = tx;
            insRef.CommandText = "INSERT OR IGNORE INTO RunRefsBackfill (ToKey, FromKey, FoundIn, ReferenceAsWritten) VALUES ($to, $from, $fi, $raw);";
            SqliteParameter pTo = insRef.Parameters.Add("$to", SqliteType.Text);
            SqliteParameter pFrom = insRef.Parameters.Add("$from", SqliteType.Text);
            SqliteParameter pFi = insRef.Parameters.Add("$fi", SqliteType.Text);
            SqliteParameter pRaw = insRef.Parameters.Add("$raw", SqliteType.Text);

            await foreach (string json in PipelineStore.StreamPublishedRowsAsync(
                               context, analysisRunId, DependencyReportRows.TableOf(DependencyTables.ReferencesFile), token))
            {
                DependencyReferenceRow r = Deserialize<DependencyReferenceRow>(json, DependencyTables.ReferencesFile);
                pTo.Value = r.ToKey;
                pFrom.Value = r.FromKey;
                pFi.Value = r.FoundIn ?? "";
                pRaw.Value = r.ReferenceAsWritten ?? "";
                await insRef.ExecuteNonQueryAsync(token);

                string? settingName = r.FromKey.EndsWith("/setting:masterurl", StringComparison.Ordinal)
                    ? "masterurl"
                    : r.FromKey.EndsWith("/setting:custommasterurl", StringComparison.Ordinal)
                        ? "custommasterurl"
                        : null;
                if (settingName is not null)
                {
                    pRmDk.Value = r.FromKey;
                    await using SqliteDataReader mr = await readMeta.ExecuteReaderAsync(token);
                    if (await mr.ReadAsync(token))
                    {
                        string sUrl = mr.GetString(2);
                        string wUrl = mr.GetString(3);
                        webMasters[(sUrl, wUrl, settingName)] = r.ToKey;
                        websWithSettings.Add((sUrl, wUrl));
                    }
                }
            }
        }

        await using SqliteCommand upd = merge.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE PageDeps SET NeedsParent = 0, PayloadJson = $p WHERE PageKey = $pk AND DependencyKey = $dk;";
        SqliteParameter pUpdJson = upd.Parameters.Add("$p", SqliteType.Text);
        SqliteParameter pUpdPk = upd.Parameters.Add("$pk", SqliteType.Text);
        SqliteParameter pUpdDk = upd.Parameters.Add("$dk", SqliteType.Text);

        // 2. Collect the distinct winning pages of this run that need ParentKey backfill (one key per page).
        List<(string PageKey, string SiteUrl, string WebUrl, string LibraryKey)> pagesToBackfill = [];
        await using (SqliteCommand pagesCmd = merge.CreateCommand())
        {
            pagesCmd.Transaction = tx;
            pagesCmd.CommandText = @"
                SELECT p.PageKey, p.SiteUrl, p.WebUrl, COALESCE(pm.ContainerKey, '')
                FROM Pages p
                LEFT JOIN RunDepMeta pm ON pm.RunIdx = p.RunIdx AND pm.DependencyKey = p.PageKey
                WHERE p.RunIdx = $r
                  AND EXISTS (SELECT 1 FROM PageDeps pd WHERE pd.PageKey = p.PageKey AND pd.RunIdx = $r AND pd.NeedsParent = 1);";
            pagesCmd.Parameters.AddWithValue("$r", runIdx);
            await using SqliteDataReader rdr = await pagesCmd.ExecuteReaderAsync(token);
            while (await rdr.ReadAsync(token))
                pagesToBackfill.Add((rdr.GetString(0), rdr.GetString(1), rdr.GetString(2), rdr.GetString(3)));
        }

        await using SqliteCommand pageRowsCmd = merge.CreateCommand();
        pageRowsCmd.Transaction = tx;
        pageRowsCmd.CommandText = "SELECT DependencyKey, Depth, AppliesThrough, NeedsParent, PayloadJson FROM PageDeps WHERE PageKey = $pk AND RunIdx = $r;";
        SqliteParameter pPrPk = pageRowsCmd.Parameters.Add("$pk", SqliteType.Text);
        pageRowsCmd.Parameters.AddWithValue("$r", runIdx);

        await using SqliteCommand queryRefsForTo = merge.CreateCommand();
        queryRefsForTo.Transaction = tx;
        queryRefsForTo.CommandText = "SELECT FromKey, FoundIn, ReferenceAsWritten FROM RunRefsBackfill WHERE ToKey = $to;";
        SqliteParameter pQrTo = queryRefsForTo.Parameters.Add("$to", SqliteType.Text);

        // 3. Process ONE page at a time (bounded to one page's dependencies in RAM).
        foreach ((string pk, string pSiteUrl, string pWebUrl, string pLibKey) in pagesToBackfill)
        {
            Dictionary<string, (int Depth, string AppliesThrough)> pDepths = new(StringComparer.Ordinal);
            List<(string DepKey, int Depth, string AppliesThrough, string PayloadJson)> needsBackfill = [];

            pPrPk.Value = pk;
            await using (SqliteDataReader rdr = await pageRowsCmd.ExecuteReaderAsync(token))
            {
                while (await rdr.ReadAsync(token))
                {
                    string dk = rdr.GetString(0);
                    int depth = rdr.GetInt32(1);
                    string appliesThrough = rdr.GetString(2);
                    pDepths[dk] = (depth, appliesThrough);
                    if (rdr.GetInt32(3) == 1)
                        needsBackfill.Add((dk, depth, appliesThrough, rdr.GetString(4)));
                }
            }

            BoundedCache<string, PageScope?> pageScopeCache = new(16, StringComparer.Ordinal);
            Dictionary<string, (string Type, string CleanName, string SiteUrl, string WebUrl, string ContainerKey)> pageMetaCache =
                new(StringComparer.Ordinal);
            Dictionary<string, (string Type, string CleanName, string ContainerKey)> depMetaForResolve =
                new(StringComparer.Ordinal);

            async Task<(string Type, string CleanName, string SiteUrl, string WebUrl, string ContainerKey)?> GetMetaAsync(string key)
            {
                if (pageMetaCache.TryGetValue(key, out var cached))
                    return cached;

                pRmDk.Value = key;
                await using SqliteDataReader mr = await readMeta.ExecuteReaderAsync(token);
                if (!await mr.ReadAsync(token))
                    return null;

                var info = (mr.GetString(0), mr.GetString(1), mr.GetString(2), mr.GetString(3), mr.GetString(4));
                pageMetaCache[key] = info;
                depMetaForResolve[key] = (info.Item1, info.Item2, info.Item5);
                return info;
            }

            foreach ((string dk, int depth, string appliesThrough, string json) in needsBackfill)
            {
                PageDependencyRow row = Deserialize<PageDependencyRow>(json, DependencyTables.PageDependenciesFile);
                string parentKey;
                if (depth <= 1)
                {
                    parentKey = pk;
                }
                else
                {
                    var toMeta = await GetMetaAsync(dk);
                    List<string> validFroms = [];
                    pQrTo.Value = dk;
                    await using (SqliteDataReader refReader = await queryRefsForTo.ExecuteReaderAsync(token))
                    {
                        while (await refReader.ReadAsync(token))
                        {
                            string fromKey = refReader.GetString(0);
                            if (fromKey == dk ||
                                !pDepths.TryGetValue(fromKey, out var fromInfo) ||
                                fromInfo.Depth != depth - 1)
                            {
                                continue;
                            }

                            if (toMeta is { } tm)
                            {
                                DependencyReferenceRow syntheticRef = new(
                                    Guid.Empty, "", fromKey, dk, refReader.GetString(1), "", refReader.GetString(2), null, "", "");
                                ScopeTokenKind tokenKind = IsPathAddressed(tm.Type)
                                    ? GetReferenceScopeTokenKind(syntheticRef)
                                    : ScopeTokenKind.None;
                                if (NeedsPageScopeValidation(tm.Type, tokenKind))
                                {
                                    PageScope? capturedScope = tokenKind != ScopeTokenKind.None
                                        ? await GetCapturedPageScopeAsync(context, snapshotId, pk, pageScopeCache, token)
                                        : null;
                                    if (!MatchesPageScope(
                                            syntheticRef,
                                            tokenKind,
                                            tm.Type,
                                            tm.SiteUrl,
                                            tm.WebUrl,
                                            tm.ContainerKey,
                                            pk,
                                            pSiteUrl,
                                            pWebUrl,
                                            pLibKey,
                                            capturedScope,
                                            webMasters,
                                            websWithSettings))
                                    {
                                        continue;
                                    }
                                }
                            }

                            validFroms.Add(fromKey);
                        }
                    }

                    foreach (string cand in validFroms)
                        await GetMetaAsync(cand);

                    Dictionary<string, List<string>> singleIncoming = new(StringComparer.Ordinal) { [dk] = validFroms };
                    parentKey = DependencyTables.ResolveParentKey(
                        pk, dk, depth, appliesThrough, pDepths, singleIncoming, depMetaForResolve);
                }

                PageDependencyRow updated = row with { ParentKey = parentKey };
                pUpdJson.Value = VersionedJson.From(updated).Json;
                pUpdPk.Value = pk;
                pUpdDk.Value = dk;
                await upd.ExecuteNonQueryAsync(token);
            }
        }

        await ExecuteNonQueryAsync(merge, "DELETE FROM RunRefsBackfill;", token, tx);
    }

    private static async Task<PageScope?> GetCapturedPageScopeAsync(
        ScanContext context,
        Guid snapshotId,
        string pageKey,
        BoundedCache<string, PageScope?> cache,
        CancellationToken token)
    {
        if (cache.TryGet(pageKey, out PageScope? cached))
            return cached;

        string identity = SnapshotSource.Identity(ReadAs.Page, new DependencyKey(pageKey));
        SourceObservationRow? observation = await context.SourceObservations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.SnapshotId == snapshotId && x.SourceIdentity == identity, token);
        if (observation is null)
        {
            cache.Set(pageKey, null);
            return null;
        }

        // Validate stored artifact length/SHA-256 and let corruption, DB, or cancellation errors propagate
        // rather than silently substituting synthetic scope.
        SnapshotManifest.ValidateContent(observation);
        PageScope? scope = observation.RawBytes is { Length: > 0 } raw
            ? CollectionJson.Read<StoredRead>(raw)?.Page?.Scope
            : null;
        cache.Set(pageKey, scope);
        return scope;
    }

    private static bool IsPathAddressed(string toType) =>
        DependencyTypeTable.Contains(toType) &&
        DependencyTypeTable.Get(toType).Address == AddressForm.Path;

    // Mirror MarkupScanner vs PropertyScanner exactly: HTML-decode markup-originated attributes/directives only,
    // keeping property-originated values (WebPartProperty, PageField, ListSchema, WebSetting, CustomAction) literal.
    private static string DecodeReferenceValue(DependencyReferenceRow reference) =>
        reference.FoundIn is FoundInValues.PageDirective or FoundInValues.ControlAttribute or FoundInValues.HtmlAttribute
            ? System.Net.WebUtility.HtmlDecode(reference.ReferenceAsWritten)
            : reference.ReferenceAsWritten;

    private static ScopeTokenKind GetReferenceScopeTokenKind(DependencyReferenceRow reference)
    {
        if (string.IsNullOrEmpty(reference.ReferenceAsWritten))
            return ScopeTokenKind.None;

        return PathLocator.GetScopeTokenKind(DecodeReferenceValue(reference));
    }

    private static bool NeedsPageScopeValidation(string toType, ScopeTokenKind tokenKind) =>
        toType is DependencyTypes.NavigationMenu or DependencyTypes.ListOrLibrary or DependencyTypes.Column ||
        tokenKind != ScopeTokenKind.None;

    private static bool MatchesPageScope(
        DependencyReferenceRow reference,
        ScopeTokenKind tokenKind,
        string toType,
        string toSiteUrl,
        string toWebUrl,
        string toContainerKey,
        string pageKey,
        string pageSiteUrl,
        string pageWebUrl,
        string pageLibraryKey,
        PageScope? capturedScope,
        Dictionary<(string SiteUrl, string WebUrl, string SettingName), string> webMasters,
        HashSet<(string SiteUrl, string WebUrl)> websWithSettings)
    {
        if (toType is DependencyTypes.NavigationMenu or DependencyTypes.ListOrLibrary)
        {
            if (!SameWeb(pageSiteUrl, pageWebUrl, toSiteUrl, toWebUrl))
                return false;
        }
        else if (toType == DependencyTypes.Column)
        {
            if (!string.IsNullOrEmpty(pageLibraryKey) && !string.IsNullOrEmpty(toContainerKey) &&
                toContainerKey.StartsWith("list:", StringComparison.Ordinal))
            {
                if (!string.Equals(pageLibraryKey, toContainerKey, StringComparison.Ordinal))
                    return false;
            }
            else if (!SameWeb(pageSiteUrl, pageWebUrl, toSiteUrl, toWebUrl))
            {
                return false;
            }
        }

        if (tokenKind != ScopeTokenKind.None)
        {
            string decoded = DecodeReferenceValue(reference);
            if (capturedScope is not null)
            {
                PathTarget? located = PathLocator.Locate(decoded, "", null, capturedScope);
                if (located is null)
                    return false;

                string expectedKey = located.Origin switch
                {
                    Origin.External => DependencyKey.External(located.Path).Value,
                    Origin.SharePoint => DependencyKey.SharePoint(located.Path).Value,
                    _ => DependencyKey.File(capturedScope.Host, located.Path).Value
                };
                return string.Equals(expectedKey, reference.ToKey, StringComparison.Ordinal);
            }

            if (tokenKind is ScopeTokenKind.MasterDefault or ScopeTokenKind.MasterCustom)
            {
                if (string.Equals(pageKey, reference.FromKey, StringComparison.Ordinal))
                    return true;

                string settingName = tokenKind == ScopeTokenKind.MasterDefault ? "masterurl" : "custommasterurl";
                if (webMasters.TryGetValue((pageSiteUrl, pageWebUrl, settingName), out string? expectedMasterKey))
                {
                    if (!string.Equals(expectedMasterKey, reference.ToKey, StringComparison.Ordinal))
                        return false;
                }
                else if (websWithSettings.Contains((pageSiteUrl, pageWebUrl)))
                {
                    return false;
                }
            }
            else if (tokenKind is ScopeTokenKind.Site or ScopeTokenKind.SiteCollection &&
                     Uri.TryCreate(pageSiteUrl, UriKind.Absolute, out Uri? siteUri))
            {
                string sitePath = Uri.UnescapeDataString(siteUri.AbsolutePath);
                string normalizedWebRel = string.IsNullOrEmpty(pageWebUrl) ||
                                          pageWebUrl == "/" ||
                                          pageWebUrl == WhereItLives.NotApplicable
                    ? ""
                    : pageWebUrl.StartsWith('/') ? pageWebUrl : "/" + pageWebUrl;
                string webPath = sitePath.TrimEnd('/') + normalizedWebRel;
                PageScope syntheticScope = new(
                    siteUri.Host,
                    pageSiteUrl,
                    sitePath,
                    Guid.Empty,
                    Guid.Empty,
                    webPath,
                    string.IsNullOrEmpty(normalizedWebRel) ? "/" : normalizedWebRel,
                    Guid.Empty,
                    null,
                    null);
                PathTarget? located = PathLocator.Locate(decoded, "", null, syntheticScope);
                if (located is null)
                    return false;

                string expectedKey = located.Origin switch
                {
                    Origin.External => DependencyKey.External(located.Path).Value,
                    Origin.SharePoint => DependencyKey.SharePoint(located.Path).Value,
                    _ => DependencyKey.File(siteUri.Host, located.Path).Value
                };
                if (!string.Equals(expectedKey, reference.ToKey, StringComparison.Ordinal))
                    return false;
            }
        }

        return true;
    }

    private sealed class WebMasterKeyComparer : IEqualityComparer<(string SiteUrl, string WebUrl, string SettingName)>
    {
        internal static readonly WebMasterKeyComparer Instance = new();

        public bool Equals((string SiteUrl, string WebUrl, string SettingName) x, (string SiteUrl, string WebUrl, string SettingName) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.SiteUrl, y.SiteUrl) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.WebUrl, y.WebUrl) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.SettingName, y.SettingName);

        public int GetHashCode((string SiteUrl, string WebUrl, string SettingName) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.SiteUrl ?? ""),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.WebUrl ?? ""),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.SettingName ?? ""));
    }

    private sealed class WebLocationKeyComparer : IEqualityComparer<(string SiteUrl, string WebUrl)>
    {
        internal static readonly WebLocationKeyComparer Instance = new();

        public bool Equals((string SiteUrl, string WebUrl) x, (string SiteUrl, string WebUrl) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.SiteUrl, y.SiteUrl) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.WebUrl, y.WebUrl);

        public int GetHashCode((string SiteUrl, string WebUrl) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.SiteUrl ?? ""),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.WebUrl ?? ""));
    }

    private static bool SameWeb(string pageSiteUrl, string pageWebUrl, string toSiteUrl, string toWebUrl)
    {
        if (!string.IsNullOrEmpty(pageSiteUrl) && !string.IsNullOrEmpty(toSiteUrl) &&
            pageSiteUrl != WhereItLives.NotApplicable && toSiteUrl != WhereItLives.NotApplicable &&
            !string.Equals(pageSiteUrl, toSiteUrl, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(pageWebUrl) && !string.IsNullOrEmpty(toWebUrl) &&
            pageWebUrl != WhereItLives.NotApplicable && toWebUrl != WhereItLives.NotApplicable &&
            !string.Equals(pageWebUrl, toWebUrl, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static T Deserialize<T>(string json, string file)
        where T : class =>
        new VersionedJson(json).DeserializeValue<T>() ??
        throw new SnapshotIntegrityException($"A published row of {file} holds no row.");

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken token,
        SqliteTransaction? transaction = null)
    {
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static async Task<CompoundedExportResult?> TryWriteSingleRunDirectAsync(
        CompoundedPageAnalysisSource source,
        string folder,
        CsvConfiguration config,
        CancellationToken token)
    {
        Directory.CreateDirectory(folder);
        await using ScanContext context = await source.OpenContextAsync(token);
        Guid runId = source.AnalysisRunId;

        // Stream classicpagedependencies.csv first; Depth <= 1 rows with a legacy empty ParentKey resolve directly to
        // PageKey, while any Depth > 1 row lacking ParentKey (legacy pre-ParentKey v1 snapshot) bails out cleanly so
        // the caller runs the full merge/backfill store.
        string pageDepsPath = Path.Join(folder, DependencyTables.PageDependenciesFile);
        bool bailOut = false;
        using (StreamWriter writer = new(pageDepsPath, false, new UTF8Encoding(false)))
        using (CsvWriter csv = new(writer, config))
        {
            csv.WriteHeader<PageDependencyRow>();
            await csv.NextRecordAsync();
            await foreach (string json in PipelineStore.StreamPublishedRowsAsync(
                               context, runId, DependencyReportRows.TableOf(DependencyTables.PageDependenciesFile), token))
            {
                PageDependencyRow row = Deserialize<PageDependencyRow>(json, DependencyTables.PageDependenciesFile);
                if (string.IsNullOrWhiteSpace(row.ParentKey))
                {
                    if (row.Depth > 1)
                    {
                        bailOut = true;
                        break;
                    }

                    row = row with { ParentKey = row.PageKey };
                }

                csv.WriteRecord(row);
                await csv.NextRecordAsync();
            }
        }

        if (bailOut)
        {
            try { if (File.Exists(pageDepsPath)) File.Delete(pageDepsPath); }
            catch { }
            return null;
        }

        int listedPages = await StreamPublishedTableToCsvAsync<DependencyPageRow>(
            context, runId, DependencyTables.PagesFile, folder, config, token);
        int depCount = await StreamPublishedTableToCsvAsync<DependencyRow>(
            context, runId, DependencyTables.DependenciesFile, folder, config, token, BackfillDependencyRowUrl);
        int refCount = await StreamPublishedTableToCsvAsync<DependencyReferenceRow>(
            context, runId, DependencyTables.ReferencesFile, folder, config, token);
        await WriteRecordsAsync(
            Path.Join(folder, DependencyTables.GroupsFile),
            DependencyTables.Groups.OrderBy(group => group.SortOrder),
            config);
        await WriteRecordsAsync(
            Path.Join(folder, DependencyTables.RunFile),
            [source.RunRow],
            config);
        await StreamPublishedTableToCsvAsync<DependencyRuleRow>(
            context, runId, DependencyTables.RulesFile, folder, config, token);
        await StreamPublishedTableToCsvAsync<DependencyFindingRow>(
            context, runId, DependencyTables.FindingsFile, folder, config, token);

        return new CompoundedExportResult(1, listedPages, 0, depCount, refCount);
    }

    private static async Task<int> StreamPublishedTableToCsvAsync<T>(
        ScanContext context,
        Guid analysisRunId,
        string file,
        string folder,
        CsvConfiguration config,
        CancellationToken token,
        Func<T, T>? transform = null)
        where T : class
    {
        int count = 0;
        using StreamWriter writer = new(Path.Join(folder, file), false, new UTF8Encoding(false));
        using CsvWriter csv = new(writer, config);
        csv.WriteHeader<T>();
        await csv.NextRecordAsync();
        await foreach (string json in PipelineStore.StreamPublishedRowsAsync(
                           context, analysisRunId, DependencyReportRows.TableOf(file), token))
        {
            T row = Deserialize<T>(json, file);
            if (transform is not null)
                row = transform(row);
            csv.WriteRecord(row);
            await csv.NextRecordAsync();
            count++;
        }

        return count;
    }

    private static DependencyRow BackfillDependencyRowUrl(DependencyRow dep)
    {
        if (!string.IsNullOrEmpty(dep.Url))
            return dep;

        string resolved = Dependency.ResolveUrlForRow(dep);
        return resolved.Length > 0 ? dep with { Url = resolved } : dep;
    }

    private static async Task<int> StreamSqliteToCsvAsync<T>(
        SqliteConnection connection,
        string query,
        string path,
        CsvConfiguration config,
        CancellationToken token,
        Func<T, T>? transform = null)
        where T : class
    {
        string file = Path.GetFileName(path);
        int count = 0;
        using StreamWriter writer = new(path, false, new UTF8Encoding(false));
        using CsvWriter csv = new(writer, config);
        csv.WriteHeader<T>();
        await csv.NextRecordAsync();
        await using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = query;
        await using SqliteDataReader reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            T row = Deserialize<T>(reader.GetString(0), file);
            if (transform is not null)
                row = transform(row);
            csv.WriteRecord(row);
            await csv.NextRecordAsync();
            count++;
        }

        return count;
    }

    private static async Task WriteRecordsAsync<T>(string path, IEnumerable<T> rows, CsvConfiguration config)
        where T : class
    {
        using StreamWriter writer = new(path, false, new UTF8Encoding(false));
        using CsvWriter csv = new(writer, config);
        csv.WriteHeader<T>();
        await csv.NextRecordAsync();
        foreach (T row in rows)
        {
            csv.WriteRecord(row);
            await csv.NextRecordAsync();
        }
    }

    // Writes one file: its header, then the published rows of its table, if an analysis published any.
    private sealed class Table(ScanContext context, Guid? analysisRunId, string folder, CsvConfiguration config)
    {
        internal async Task WriteAsync<T>(string file, CancellationToken token)
            where T : class
        {
            using StreamWriter writer = new(Path.Join(folder, file), false, new UTF8Encoding(false));
            using CsvWriter csv = new(writer, config);
            csv.WriteHeader<T>();
            await csv.NextRecordAsync();
            if (analysisRunId is not Guid runId) return;

            await foreach (string json in PipelineStore.StreamPublishedRowsAsync(
                               context,
                               runId,
                               DependencyReportRows.TableOf(file),
                               token))
            {
                T row = Deserialize<T>(json, file);
                if (row is DependencyRow dep)
                    row = (T)(object)BackfillDependencyRowUrl(dep);
                csv.WriteRecord(row);
                await csv.NextRecordAsync();
            }
        }
    }
}
