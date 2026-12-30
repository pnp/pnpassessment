#nullable enable
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.PageDependencies.Analysis;
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Orchestration;

namespace PnP.Scanning.Core.Storage.Pipeline;

/// <summary>Compatibility classification of one local assessment for PageAnalysis reporting.</summary>
internal enum PageDependencyReadiness
{
    NotPageAnalysis,
    Ready,
    NotFinished,
    UnsupportedVersion,
    IntegrityError,
    Unreadable,
}

/// <summary>Inspection result for one local assessment considered by compounded PageAnalysis export.</summary>
internal sealed record PageDependencyRunCandidate(
    Guid AssessmentId,
    Guid? AnalysisRunId,
    PageDependencyReadiness Readiness,
    string? Reason,
    DependencyRunRow? RunRow);

/// <summary>
/// Reads what a report needs to write the Page dependencies tables: which analysis published them, and their rows.
/// </summary>
internal sealed partial class PipelineStore
{
    /// <summary>
    /// Inspects one assessment for PageAnalysis report compatibility without throwing on non-PageAnalysis,
    /// unfinished, or version-mismatched runs so compounded export can include compatible runs and report skipped ones.
    /// </summary>
    internal static async Task<PageDependencyRunCandidate> InspectPageDependencyRunAsync(
        ScanContext context,
        Guid assessmentId,
        CancellationToken token)
    {
        if (!await HasTableAsync(context, "PhaseRuns", token))
            return new PageDependencyRunCandidate(assessmentId, null, PageDependencyReadiness.NotPageAnalysis, null, null);

        PhaseRunRow? root = await context.PhaseRuns.AsNoTracking()
            .Where(run => run.AssessmentId == assessmentId && run.ParentRunId == null &&
                          run.ModuleKey == PageAnalysisModule.Key)
            .OrderByDescending(run => run.CreatedAtUtc)
            .ThenByDescending(run => run.RunId)
            .FirstOrDefaultAsync(token);
        if (root == null)
            return new PageDependencyRunCandidate(assessmentId, null, PageDependencyReadiness.NotPageAnalysis, null, null);

        if (root.Status != ScanStatus.Finished)
            return new PageDependencyRunCandidate(
                assessmentId,
                null,
                PageDependencyReadiness.NotFinished,
                $"The latest page analysis run of assessment {assessmentId} has not finished (status: {root.Status}).",
                null);

        Guid? analysisRunId = PipelineRunSettings.Read(root).AnalysisRunId;
        if (analysisRunId is not Guid runId)
            return new PageDependencyRunCandidate(
                assessmentId,
                null,
                PageDependencyReadiness.NotFinished,
                $"The latest page analysis run of assessment {assessmentId} analyzed nothing.",
                null);

        PhaseRunRow? analysis = await context.PhaseRuns.AsNoTracking()
            .SingleOrDefaultAsync(run => run.RunId == runId, token);
        if (analysis == null || analysis.Status != ScanStatus.Finished)
            return new PageDependencyRunCandidate(
                assessmentId,
                null,
                PageDependencyReadiness.NotFinished,
                $"The latest page analysis of assessment {assessmentId} has not finished.",
                null);

        if (analysis.InputVersion != PageAnalysisModule.InputVersion ||
            analysis.RuleVersion != PageAnalysisModule.RuleVersion)
            return new PageDependencyRunCandidate(
                assessmentId,
                null,
                PageDependencyReadiness.UnsupportedVersion,
                $"Assessment {assessmentId} uses unsupported versions (input '{analysis.InputVersion}', analysis '{analysis.RuleVersion}').",
                null);

        try
        {
            await VerifyReportsDigestAsync(context, runId, token);
        }
        catch (SnapshotIntegrityException ex)
        {
            return new PageDependencyRunCandidate(
                assessmentId,
                null,
                PageDependencyReadiness.IntegrityError,
                ex.Message,
                null);
        }

        DependencyRunRow? runRow = null;
        await foreach (string json in StreamPublishedRowsAsync(
                           context,
                           runId,
                           DependencyReportRows.TableOf(DependencyTables.RunFile),
                           token))
        {
            runRow = new VersionedJson(json).DeserializeValue<DependencyRunRow>();
            break;
        }

        if (runRow == null)
            return new PageDependencyRunCandidate(
                assessmentId,
                null,
                PageDependencyReadiness.IntegrityError,
                $"Assessment {assessmentId} has no published run metadata row.",
                null);

        if (runRow.PatternVersion != ReferencePatterns.Embedded.Version)
            return new PageDependencyRunCandidate(
                assessmentId,
                null,
                PageDependencyReadiness.UnsupportedVersion,
                $"Assessment {assessmentId} uses pattern version {runRow.PatternVersion}; this tool supports pattern version {ReferencePatterns.Embedded.Version}.",
                null);

        return new PageDependencyRunCandidate(assessmentId, runId, PageDependencyReadiness.Ready, null, runRow);
    }

    /// <summary>
    /// Finds the analysis whose rows a report writes as the Page dependencies tables: the analysis of the latest page
    /// analysis run of the assessment. It must have finished with the current input, analysis, and pattern versions,
    /// and its rows must match their committed digest.
    /// </summary>
    /// <returns>The analysis run, or null when the assessment has no page analysis.</returns>
    /// <exception cref="InvalidOperationException">The latest page analysis run has not finished.</exception>
    /// <exception cref="NotSupportedException">Another version of the tool collected or analyzed the pages.</exception>
    /// <exception cref="SnapshotIntegrityException">The rows differ from their committed digest.</exception>
    internal static async Task<Guid?> FindPageDependencyRowsAsync(
        ScanContext context,
        Guid assessmentId,
        CancellationToken token)
    {
        PageDependencyRunCandidate inspected = await InspectPageDependencyRunAsync(context, assessmentId, token);
        return inspected.Readiness switch
        {
            PageDependencyReadiness.NotPageAnalysis => null,
            PageDependencyReadiness.Ready => inspected.AnalysisRunId,
            PageDependencyReadiness.UnsupportedVersion => throw new NotSupportedException(inspected.Reason),
            PageDependencyReadiness.IntegrityError => throw new SnapshotIntegrityException(inspected.Reason ?? "Published rows failed integrity validation."),
            _ => throw new InvalidOperationException(inspected.Reason ?? "The latest page analysis run has not finished.")
        };
    }

    private static async Task<bool> HasTableAsync(ScanContext context, string tableName, CancellationToken token)
    {
        System.Data.Common.DbConnection connection = context.Database.GetDbConnection();
        bool shouldClose = connection.State != System.Data.ConnectionState.Open;
        if (shouldClose)
            await connection.OpenAsync(token);
        try
        {
            await using System.Data.Common.DbCommand cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
            System.Data.Common.DbParameter param = cmd.CreateParameter();
            param.ParameterName = "$name";
            param.Value = tableName;
            cmd.Parameters.Add(param);
            object? scalar = await cmd.ExecuteScalarAsync(token);
            return scalar != null && scalar != DBNull.Value;
        }
        finally
        {
            if (shouldClose)
                await connection.CloseAsync();
        }
    }

    /// <summary>
    /// Streams the published rows of one table of an analysis, as their JSON, in key order. The rows are read straight
    /// from the primary key (analysis, table, key), one at a time, with no sort.
    /// </summary>
    internal static async IAsyncEnumerable<string> StreamPublishedRowsAsync(
        ScanContext context,
        Guid analysisRunId,
        string table,
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (AnalysisReportRowEntry entry in PublishedRows(context, analysisRunId, table)
                           .OrderBy(row => row.RowKey)
                           .AsAsyncEnumerable()
                           .WithCancellation(token))
            yield return entry.PayloadJson;
    }

    /// <summary>The number of published rows of one table of an analysis, counted without reading them.</summary>
    internal static Task<int> CountPublishedRowsAsync(
        ScanContext context,
        Guid analysisRunId,
        string table,
        CancellationToken token) =>
        PublishedRows(context, analysisRunId, table).CountAsync(token);

    /// <summary>
    /// Counts distinct dependencies reached by two or more listed pages in SQLite so telemetry executes in O(1) RAM
    /// regardless of page count.
    /// </summary>
    internal static Task<int> CountSharedPageDependenciesAsync(
        ScanContext context,
        Guid analysisRunId,
        CancellationToken token) =>
        PublishedRows(context, analysisRunId, DependencyReportRows.TableOf(DependencyTables.PageDependenciesFile))
            .Select(row => row.RowKey.Substring(row.RowKey.IndexOf("|") + 1))
            .GroupBy(depKey => depKey)
            .Where(group => group.Count() >= 2)
            .CountAsync(token);

    internal static async Task ResealReportsDigestForTestAsync(
        ScanContext context,
        Guid analysisRunId,
        CancellationToken token)
    {
        var run = await context.AnalysisRuns.SingleAsync(r => r.AnalysisRunId == analysisRunId, token);
        run.ReportDigest = await ComputeStoredReportsDigestAsync(context, analysisRunId, token);
        await context.SaveChangesAsync(token);
    }

    // The published rows of one table of an analysis, from the primary key (analysis, table, key).
    private static IQueryable<AnalysisReportRowEntry> PublishedRows(ScanContext context, Guid analysisRunId, string table) =>
        context.AnalysisReportRows.AsNoTracking().Where(row => row.AnalysisRunId == analysisRunId && row.Kind == table);
}
