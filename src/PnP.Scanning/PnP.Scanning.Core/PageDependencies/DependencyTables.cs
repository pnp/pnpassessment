#nullable enable
using System.Security.Cryptography;
using System.Text;

namespace PnP.Scanning.Core.PageDependencies;

/// <summary>One row of classicdependencypages.csv: a listed page.</summary>
internal sealed record DependencyPageRow(
    Guid ScanId,
    string PageKey,
    string SiteUrl,
    string WebUrl,
    string PageUrl,
    string PageType,
    ReadState ReadState,
    int DependencyCount);

/// <summary>One row of classicdependencies.csv: a dependency, however many listed pages use it.</summary>
internal sealed record DependencyRow(
    Guid ScanId,
    string DependencyKey,
    string DependencyGroup,
    string DependencyType,
    string TypeDetail,
    Origin Origin,
    string ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    string SiteUrl,
    string WebUrl,
    string Location,
    string Item,
    string Part);

/// <summary>One row of classicdependencyreferences.csv: a reference as written.</summary>
internal sealed record DependencyReferenceRow(
    Guid ScanId,
    string ReferenceKey,
    string FromKey,
    string ToKey,
    string FoundIn,
    string Attribute,
    string ReferenceAsWritten,
    int? Line,
    string FromName,
    string ToName);

/// <summary>One row of classicpagedependencies.csv: a dependency one listed page reached.</summary>
internal sealed record PageDependencyRow(Guid ScanId, string PageKey, string DependencyKey, int Depth, string AppliesThrough);

/// <summary>One row of classicdependencygroups.csv: a group, its order in the tab, and what it holds.</summary>
internal sealed record DependencyGroupRow(string DependencyGroup, int SortOrder, string Description);

/// <summary>One row of classicdependencyrun.csv: the versions and time of the run that collected the dependencies.</summary>
internal sealed record DependencyRunRow(
    Guid ScanId,
    Guid SnapshotId,
    string InputVersion,
    string AnalysisVersion,
    int PatternVersion,
    string RulePackVersion,
    string ToolVersion,
    DateTime CollectedAtUtc,
    int ListedPages);

/// <summary>One row of classicdependencyrules.csv. Reserved: this delivery writes the header only.</summary>
internal sealed record DependencyRuleRow(
    string RuleId,
    string Concern,
    string Level,
    string Title,
    string Verdict,
    string Reason,
    string DoInstead,
    string RelatedChange,
    string HelpUri,
    string Status,
    string PackVersion);

/// <summary>
/// One row of classicdependencyfindings.csv: a finding of a rule. This delivery registers no rule, so it writes the
/// header only.
/// </summary>
internal sealed record DependencyFindingRow(
    Guid ScanId,
    string FindingKey,
    string RuleId,
    string DependencyKey,
    int? Line,
    string EvidenceJson,
    string ExistingCode);

/// <summary>The versions and time of a run, for its run row.</summary>
/// <param name="SnapshotId">The snapshot the analysis read.</param>
/// <param name="InputVersion">The version of what collection read.</param>
/// <param name="AnalysisVersion">The version of the analysis.</param>
/// <param name="ToolVersion">The version of the tool.</param>
/// <param name="CollectedAtUtc">When collection started, in UTC: when it read the page list.</param>
/// <param name="RulePackVersion">The version of the rule set; empty while no rule is shipped.</param>
internal sealed record DependencyRunFacts(
    Guid SnapshotId,
    string InputVersion,
    string AnalysisVersion,
    string ToolVersion,
    DateTime CollectedAtUtc,
    string RulePackVersion = "");

/// <summary>Every table of the Page dependencies tab, ready to be written as CSV files.</summary>
internal sealed record DependencyTableSet(
    IReadOnlyList<DependencyPageRow> Pages,
    IReadOnlyList<DependencyRow> Dependencies,
    IReadOnlyList<DependencyReferenceRow> References,
    IReadOnlyList<PageDependencyRow> PageDependencies,
    IReadOnlyList<DependencyGroupRow> Groups,
    IReadOnlyList<DependencyRunRow> Run,
    IReadOnlyList<DependencyRuleRow> Rules,
    IReadOnlyList<DependencyFindingRow> Findings);

/// <summary>
/// The tables of the Page dependencies tab: their file names, their row types, and the projection of a walk into
/// rows. Column names are the property names of the row records, in their order.
/// </summary>
internal static class DependencyTables
{
    internal const string PagesFile = "classicdependencypages.csv";
    internal const string DependenciesFile = "classicdependencies.csv";
    internal const string ReferencesFile = "classicdependencyreferences.csv";
    internal const string PageDependenciesFile = "classicpagedependencies.csv";
    internal const string GroupsFile = "classicdependencygroups.csv";
    internal const string RunFile = "classicdependencyrun.csv";
    internal const string RulesFile = "classicdependencyrules.csv";
    internal const string FindingsFile = "classicdependencyfindings.csv";

    /// <summary>Every file with the type of its rows, in the order the files are written.</summary>
    internal static readonly IReadOnlyList<(string File, Type Row)> Files =
    [
        (PagesFile, typeof(DependencyPageRow)),
        (DependenciesFile, typeof(DependencyRow)),
        (ReferencesFile, typeof(DependencyReferenceRow)),
        (PageDependenciesFile, typeof(PageDependencyRow)),
        (GroupsFile, typeof(DependencyGroupRow)),
        (RunFile, typeof(DependencyRunRow)),
        (RulesFile, typeof(DependencyRuleRow)),
        (FindingsFile, typeof(DependencyFindingRow))
    ];

    /// <summary>The groups, in the order the tab lists them, each with a one-line description.</summary>
    internal static readonly IReadOnlyList<DependencyGroupRow> Groups =
    [
        new(DependencyGroups.Page, 1, "The listed pages themselves."),
        new(DependencyGroups.WebParts, 2, "Web parts and web part zones of the pages, their page layouts and master pages."),
        new(DependencyGroups.ListsAndViews, 3, "Lists and libraries that the pages show or are stored in, with their views and content types."),
        new(DependencyGroups.Columns, 4, "Columns that a page, its page layout or a web part names."),
        new(DependencyGroups.WebSettingsAndNavigation, 5, "The webs and site collections that hold the pages, their settings and navigation menus."),
        new(DependencyGroups.ServerControls, 6, "Page handlers, assemblies and user controls that the markup names."),
        new(DependencyGroups.MasterPagesAndPageLayouts, 7, "Master pages and page layouts that the pages use."),
        new(DependencyGroups.PageContentAndFiles, 8, "HTML content of the pages, and the files and links that the pages and their parts name."),
        new(DependencyGroups.Features, 9, "Features activated on the webs and site collections that hold the pages."),
        new(DependencyGroups.CustomActions, 10, "User custom actions of the webs, site collections and lists that hold or show the pages.")
    ];

    /// <summary>
    /// The rows of every table for one walk, with the findings the rules gave. The rules table is empty in this delivery.
    /// </summary>
    internal static DependencyTableSet From(
        Guid scanId,
        DependencyGraph graph,
        DependencyRunFacts run,
        IReadOnlyList<DependencyFindingRow>? findings = null)
    {
        Dictionary<DependencyKey, Dependency> byKey = graph.Dependencies.ToDictionary(dependency => dependency.Key);
        Dictionary<DependencyKey, int> counts = graph.PageDependencies
            .GroupBy(row => row.PageKey)
            .ToDictionary(group => group.Key, group => group.Count());

        List<DependencyPageRow> pages = graph.Pages.Select(page => new DependencyPageRow(
                scanId,
                page.PageKey.Value,
                Level(page.SiteUrl),
                Level(page.WebUrl),
                page.PageUrl,
                page.PageType,
                page.ReadState,
                counts.GetValueOrDefault(page.PageKey)))
            .ToList();
        List<DependencyRow> dependencies = graph.Dependencies.Select(dependency => new DependencyRow(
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
                dependency.WhereItLives.Part))
            .ToList();
        List<DependencyReferenceRow> references = graph.References.Select(reference => new DependencyReferenceRow(
                scanId,
                ReferenceKey(reference),
                reference.FromKey.Value,
                reference.ToKey.Value,
                reference.FoundIn,
                reference.Attribute,
                reference.ReferenceAsWritten,
                reference.Line > 0 ? reference.Line : null,
                byKey[reference.FromKey].DisplayName,
                byKey[reference.ToKey].DisplayName))
            .ToList();
        List<PageDependencyRow> pageDependencies = graph.PageDependencies.Select(row => new PageDependencyRow(
                scanId, row.PageKey.Value, row.DependencyKey.Value, row.Depth, row.AppliesThrough))
            .ToList();
        DependencyRunRow runRow = new(
            scanId,
            run.SnapshotId,
            run.InputVersion,
            run.AnalysisVersion,
            graph.PatternVersion,
            run.RulePackVersion,
            run.ToolVersion,
            run.CollectedAtUtc,
            graph.Pages.Count);
        return new DependencyTableSet(
            pages,
            dependencies,
            references,
            pageDependencies,
            Groups,
            [runRow],
            Array.Empty<DependencyRuleRow>(),
            findings ?? Array.Empty<DependencyFindingRow>());
    }

    /// <summary>
    /// The key of a reference: the first 16 bytes of the SHA-256 of everything that makes it one reference, as
    /// lower-case hex. The same reference gets the same key in every run. A reference written alike a second time on
    /// the same line starts with which one it is, as "#2": no dependency key starts with #, so its key is never the key
    /// of a reference written once, whatever the text of either. The first keeps the key it has when it is written
    /// once.
    /// </summary>
    internal static string ReferenceKey(Reference reference)
    {
        string[] parts =
        [
            reference.FromKey.Value,
            reference.ToKey.Value,
            reference.FoundIn,
            reference.Attribute,
            reference.Line.ToString(System.Globalization.CultureInfo.InvariantCulture),
            reference.ReferenceAsWritten
        ];
        return reference.Occurrence <= 1
            ? Hash(parts)
            : Hash(["#" + reference.Occurrence.ToString(System.Globalization.CultureInfo.InvariantCulture), .. parts]);
    }

    /// <summary>
    /// The key of a finding: the first 16 bytes of the SHA-256 of the rule, the dependency, the line and the evidence,
    /// as lower-case hex. The same finding gets the same key in every analysis.
    /// </summary>
    internal static string FindingKey(string ruleId, DependencyKey dependency, int line, string evidenceJson) =>
        Hash(ruleId, dependency.Value, line.ToString(System.Globalization.CultureInfo.InvariantCulture), evidenceJson);

    private static string Hash(params string[] parts) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))), 0, 16).ToLowerInvariant();

    private static string Level(string value) => string.IsNullOrWhiteSpace(value) ? WhereItLives.NotApplicable : value;
}
