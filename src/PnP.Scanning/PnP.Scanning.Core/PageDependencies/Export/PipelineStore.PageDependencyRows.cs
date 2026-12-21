#nullable enable
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Pipeline.Orchestration;

namespace PnP.Scanning.Core.Storage.Pipeline;

/// <summary>
/// Reads what a report needs to write the Page dependencies tables: which analysis published them, and their rows.
/// </summary>
internal sealed partial class PipelineStore
{
    /// <summary>
    /// Finds the analysis whose rows a report writes as the Page dependencies tables: the analysis of the latest page
    /// analysis run of the assessment. It must have finished with the current input and analysis versions, and its
    /// rows must match their committed digest.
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
        PhaseRunRow? root = await context.PhaseRuns.AsNoTracking()
            .Where(run => run.AssessmentId == assessmentId && run.ParentRunId == null &&
                          run.ModuleKey == PageAnalysisModule.Key)
            .OrderByDescending(run => run.CreatedAtUtc)
            .ThenByDescending(run => run.RunId)
            .FirstOrDefaultAsync(token);
        if (root == null) return null;

        if (root.Status != ScanStatus.Finished)
            throw new InvalidOperationException(
                "The latest page analysis run of the assessment has not finished, so its Page dependencies tables " +
                "cannot be written.");
        Guid analysisRunId = PipelineRunSettings.Read(root).AnalysisRunId ??
                             throw new InvalidOperationException(
                                 "The latest page analysis run of the assessment analyzed nothing.");
        PhaseRunRow analysis = await context.PhaseRuns.AsNoTracking()
                                   .SingleOrDefaultAsync(run => run.RunId == analysisRunId, token) ??
                               throw new InvalidOperationException(
                                   "The latest page analysis run of the assessment has no analysis.");
        if (analysis.Status != ScanStatus.Finished)
            throw new InvalidOperationException(
                "The latest page analysis of the assessment has not finished, so its Page dependencies tables cannot " +
                "be written.");
        if (analysis.InputVersion != PageAnalysisModule.InputVersion ||
            analysis.RuleVersion != PageAnalysisModule.RuleVersion)
            throw new NotSupportedException(
                "Another version of the tool collected or analyzed the listed pages of this assessment. Run the " +
                "assessment again with this version to report its Page dependencies.");

        await VerifyReportsDigestAsync(context, analysisRunId, token);
        return analysisRunId;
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

    // The published rows of one table of an analysis, from the primary key (analysis, table, key).
    private static IQueryable<AnalysisReportRowEntry> PublishedRows(ScanContext context, Guid analysisRunId, string table) =>
        context.AnalysisReportRows.AsNoTracking().Where(row => row.AnalysisRunId == analysisRunId && row.Kind == table);
}
