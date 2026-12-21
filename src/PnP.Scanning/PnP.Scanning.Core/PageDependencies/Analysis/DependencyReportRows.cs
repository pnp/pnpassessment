#nullable enable
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.PageDependencies.Analysis;

/// <summary>
/// The tables of the Page dependencies tab as the analysis publishes them: one report row per table row, named by its
/// file without the extension, keyed by the row's key, numbered in the order of the table, with the row as JSON. A
/// report writes each file from these rows in key order.
/// </summary>
internal static class DependencyReportRows
{
    /// <summary>The name of the report rows of one file, such as classicdependencies for classicdependencies.csv.</summary>
    internal static string TableOf(string file) => Path.GetFileNameWithoutExtension(file);

    /// <summary>The report rows of every table, the tables in the order of <see cref="DependencyTables.Files"/>.</summary>
    internal static IEnumerable<AnalysisReportRow> From(DependencyTableSet tables) =>
        Rows(DependencyTables.PagesFile, tables.Pages, row => row.PageKey)
            .Concat(Rows(DependencyTables.DependenciesFile, tables.Dependencies, row => row.DependencyKey))
            .Concat(Rows(DependencyTables.ReferencesFile, tables.References, row => row.ReferenceKey))
            .Concat(Rows(
                DependencyTables.PageDependenciesFile,
                tables.PageDependencies,
                // A page key is a SharePoint path, which cannot hold '|', so the pair is unambiguous.
                row => row.PageKey + "|" + row.DependencyKey))
            .Concat(Rows(DependencyTables.GroupsFile, tables.Groups, row => row.DependencyGroup))
            .Concat(Rows(DependencyTables.RunFile, tables.Run, row => row.SnapshotId.ToString("D")))
            .Concat(Rows(DependencyTables.RulesFile, tables.Rules, row => row.RuleId))
            .Concat(Rows(DependencyTables.FindingsFile, tables.Findings, row => row.FindingKey));

    /// <summary>The report rows of one file, in the order of the table.</summary>
    internal static IReadOnlyList<AnalysisReportRow> Of(IEnumerable<AnalysisReportRow> rows, string file)
    {
        string table = TableOf(file);
        return rows.Where(row => TableOf(row) == table).OrderBy(row => row.Ordinal).ToList();
    }

    /// <summary>The rows of one file, read back from their report rows, in the order of the table.</summary>
    /// <exception cref="InvalidDataException">A report row holds no row.</exception>
    internal static IReadOnlyList<T> Read<T>(IEnumerable<AnalysisReportRow> rows, string file)
        where T : class =>
        Of(rows, file)
            .Select(row => row.Payload.DeserializeValue<T>() ??
                           throw new InvalidDataException($"A report row of {file} holds no row."))
            .ToList();

    private static IEnumerable<AnalysisReportRow> Rows<T>(string file, IReadOnlyList<T> rows, Func<T, string> key)
    {
        string table = TableOf(file);
        return rows.Select((row, ordinal) => new AnalysisReportRow(table, key(row), ordinal, VersionedJson.From(row)));
    }

    private static string TableOf(AnalysisReportRow row)
    {
        row.Deconstruct(out string table, out _, out _, out _);
        return table;
    }
}
