#nullable enable
using System.Text;
using CsvHelper;
using CsvHelper.Configuration;
using PnP.Scanning.Core.PageDependencies.Analysis;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;

namespace PnP.Scanning.Core.PageDependencies.Export;

/// <summary>
/// Writes the tables of the Page dependencies tab as CSV files. Every Classic report writes all of them, so the shared
/// report template always finds them: with the rows the latest page analysis published, or with their headers only
/// when the assessment has no page analysis.
/// </summary>
internal static class PageDependencyExport
{
    /// <summary>
    /// Writes every file of <see cref="DependencyTables.Files"/> into a folder, as UTF-8 in the dialect of the Classic
    /// export the configuration gives. A file holds one row per published row of its table, in key order, read and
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
                T row = new VersionedJson(json).DeserializeValue<T>() ??
                        throw new SnapshotIntegrityException($"A published row of {file} holds no row.");
                csv.WriteRecord(row);
                await csv.NextRecordAsync();
            }
        }
    }
}
