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

    /// <summary>
    /// Streams the report rows directly from a <see cref="DependencyGraph"/> without materializing an intermediate
    /// <see cref="DependencyTableSet"/> copy of every reference and dependency row in memory.
    /// </summary>
    internal static IEnumerable<AnalysisReportRow> From(
        Guid scanId,
        DependencyGraph graph,
        DependencyRunFacts run,
        IReadOnlyList<DependencyFindingRow>? findings = null)
    {
        Dictionary<DependencyKey, string> displayByKey = graph.Dependencies.ToDictionary(
            dependency => dependency.Key,
            dependency => dependency.DisplayName);
        Dictionary<DependencyKey, int> counts = new();
        foreach (PageDependency row in graph.PageDependencies)
            counts[row.PageKey] = counts.GetValueOrDefault(row.PageKey) + 1;

        string pagesTable = TableOf(DependencyTables.PagesFile);
        for (int i = 0; i < graph.Pages.Count; i++)
        {
            ListedPage page = graph.Pages[i];
            DependencyPageRow row = new(
                scanId,
                page.PageKey.Value,
                string.IsNullOrWhiteSpace(page.SiteUrl) ? WhereItLives.NotApplicable : page.SiteUrl,
                string.IsNullOrWhiteSpace(page.WebUrl) ? WhereItLives.NotApplicable : page.WebUrl,
                page.PageUrl,
                page.PageType,
                page.ReadState,
                counts.GetValueOrDefault(page.PageKey));
            yield return new AnalysisReportRow(pagesTable, row.PageKey, i, VersionedJson.From(row));
        }

        string depsTable = TableOf(DependencyTables.DependenciesFile);
        for (int i = 0; i < graph.Dependencies.Count; i++)
        {
            DependencyRow row = ToDependencyRow(scanId, graph.Dependencies[i]);
            yield return new AnalysisReportRow(depsTable, row.DependencyKey, i, VersionedJson.From(row));
        }

        string refsTable = TableOf(DependencyTables.ReferencesFile);
        for (int i = 0; i < graph.References.Count; i++)
        {
            Reference reference = graph.References[i];
            DependencyReferenceRow row = new(
                scanId,
                DependencyTables.ReferenceKey(reference),
                reference.FromKey.Value,
                reference.ToKey.Value,
                reference.FoundIn,
                reference.Attribute,
                reference.ReferenceAsWritten,
                reference.Line > 0 ? reference.Line : null,
                displayByKey[reference.FromKey],
                displayByKey[reference.ToKey]);
            yield return new AnalysisReportRow(refsTable, row.ReferenceKey, i, VersionedJson.From(row));
        }

        IReadOnlyDictionary<(string PageKey, string DependencyKey), string> parentKeys =
            DependencyTables.ResolveParentKeys(graph);
        string pageDepsTable = TableOf(DependencyTables.PageDependenciesFile);
        for (int i = 0; i < graph.PageDependencies.Count; i++)
        {
            PageDependency item = graph.PageDependencies[i];
            PageDependencyRow row = new(
                scanId,
                item.PageKey.Value,
                item.DependencyKey.Value,
                item.Depth,
                item.AppliesThrough,
                parentKeys[(item.PageKey.Value, item.DependencyKey.Value)]);
            yield return new AnalysisReportRow(pageDepsTable, row.PageKey + "|" + row.DependencyKey, i, VersionedJson.From(row));
        }

        foreach (AnalysisReportRow row in TrailingRows(scanId, run, graph.PatternVersion, graph.Pages.Count, findings))
            yield return row;
    }

    /// <summary>
    /// Streams all report rows directly from a disk-backed <see cref="WalkSession"/> in O(1) RAM without ever
    /// materializing a whole-run <see cref="DependencyGraph"/> or <see cref="DependencyTableSet"/>.
    /// </summary>
    internal static IEnumerable<AnalysisReportRow> From(
        Guid scanId,
        WalkSession session,
        DependencyRunFacts run,
        IReadOnlyList<DependencyFindingRow>? findings = null)
    {
        string pagesTable = TableOf(DependencyTables.PagesFile);
        int i = 0;
        foreach (DependencyPageRow row in session.StreamPageRows(scanId))
            yield return new AnalysisReportRow(pagesTable, row.PageKey, i++, VersionedJson.From(row));

        string depsTable = TableOf(DependencyTables.DependenciesFile);
        i = 0;
        foreach (Dependency dependency in session.StreamDependencies())
        {
            DependencyRow row = ToDependencyRow(scanId, dependency);
            yield return new AnalysisReportRow(depsTable, row.DependencyKey, i++, VersionedJson.From(row));
        }

        string refsTable = TableOf(DependencyTables.ReferencesFile);
        i = 0;
        foreach (DependencyReferenceRow row in session.StreamReferenceRows(scanId))
            yield return new AnalysisReportRow(refsTable, row.ReferenceKey, i++, VersionedJson.From(row));

        string pageDepsTable = TableOf(DependencyTables.PageDependenciesFile);
        i = 0;
        foreach (PageDependency item in session.StreamPageDependencies())
        {
            PageDependencyRow row = new(
                scanId,
                item.PageKey.Value,
                item.DependencyKey.Value,
                item.Depth,
                item.AppliesThrough,
                item.ParentKey?.Value ?? item.PageKey.Value);
            yield return new AnalysisReportRow(pageDepsTable, row.PageKey + "|" + row.DependencyKey, i++, VersionedJson.From(row));
        }

        foreach (AnalysisReportRow row in TrailingRows(scanId, run, session.PatternVersion, session.ListedPageCount, findings))
            yield return row;
    }

    private static DependencyRow ToDependencyRow(Guid scanId, Dependency dependency) =>
        new(
            scanId,
            dependency.Key.Value,
            dependency.Group,
            dependency.Type,
            dependency.TypeDetail,
            dependency.Origin,
            dependency.ContainerKey?.Value ?? "",
            dependency.Name,
            dependency.DisplayName,
            dependency.ReadState,
            dependency.CustomizedPageStatus,
            dependency.Length,
            dependency.SourceSha256,
            dependency.WhereItLives.SiteUrl,
            dependency.WhereItLives.WebUrl,
            dependency.WhereItLives.Location,
            dependency.WhereItLives.Item,
            dependency.WhereItLives.Part,
            dependency.Url ?? "");

    private static IEnumerable<AnalysisReportRow> TrailingRows(
        Guid scanId,
        DependencyRunFacts run,
        int patternVersion,
        int listedPages,
        IReadOnlyList<DependencyFindingRow>? findings)
    {
        string groupsTable = TableOf(DependencyTables.GroupsFile);
        for (int i = 0; i < DependencyTables.Groups.Count; i++)
        {
            DependencyGroupRow row = DependencyTables.Groups[i];
            yield return new AnalysisReportRow(groupsTable, row.DependencyGroup, i, VersionedJson.From(row));
        }

        DependencyRunRow runRow = new(
            scanId,
            run.SnapshotId,
            run.InputVersion,
            run.AnalysisVersion,
            patternVersion,
            run.RulePackVersion,
            run.ToolVersion,
            run.CollectedAtUtc,
            listedPages);
        yield return new AnalysisReportRow(
            TableOf(DependencyTables.RunFile), runRow.SnapshotId.ToString("D"), 0, VersionedJson.From(runRow));

        if (findings is not null)
        {
            string findingsTable = TableOf(DependencyTables.FindingsFile);
            for (int i = 0; i < findings.Count; i++)
            {
                DependencyFindingRow row = findings[i];
                yield return new AnalysisReportRow(findingsTable, row.FindingKey, i, VersionedJson.From(row));
            }
        }
    }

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
