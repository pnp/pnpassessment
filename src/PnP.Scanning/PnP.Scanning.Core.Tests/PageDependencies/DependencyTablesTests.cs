#nullable enable
using System.Globalization;
using System.Reflection;
using CsvHelper;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.PageDependencies.Collection;
using Xunit;
using static PnP.Scanning.Core.Tests.PageDependencies.PageDependencyFixture;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>
/// Proves the tables of the Page dependencies tab: their columns, the projection of a walk into rows, and the
/// synthetic sample files the Power BI tab is built from.
/// </summary>
public sealed class DependencyTablesTests
{
    private static readonly Guid ScanId = new("3f2b8c1e-5a4d-4e8f-9b7a-2c6d1e0f9a31");

    private static readonly DependencyRunFacts Run = new(
        new Guid("7d4e2a90-1b3c-4f5d-8e6a-0b9c8d7e6f51"),
        PageAnalysisModule.InputVersion,
        PageAnalysisModule.RuleVersion,
        "1.17.1",
        new DateTime(2026, 12, 17, 4, 30, 0, DateTimeKind.Utc));

    private static readonly string[] Through =
    [
        DependencyTypes.Page, DependencyTypes.PageLayout, DependencyTypes.MasterPage, DependencyTypes.ListOrLibrary,
        DependencyTypes.Web, DependencyTypes.SiteCollection
    ];

    /// <summary>Every file has the columns of plan section 5.7, in that order.</summary>
    [Fact]
    public void Columns_follow_the_plan()
    {
        Dictionary<string, string[]> expected = new()
        {
            [DependencyTables.PagesFile] =
                ["ScanId", "PageKey", "SiteUrl", "WebUrl", "PageUrl", "PageType", "ReadState", "DependencyCount"],
            [DependencyTables.DependenciesFile] =
            [
                "ScanId", "DependencyKey", "DependencyGroup", "DependencyType", "TypeDetail", "Origin", "ContainerKey",
                "Name", "DisplayName", "ReadState", "CustomizedPageStatus", "Length", "SourceSha256", "SiteUrl", "WebUrl",
                "Location", "Item", "Part", "Url"
            ],
            [DependencyTables.ReferencesFile] =
            [
                "ScanId", "ReferenceKey", "FromKey", "ToKey", "FoundIn", "Attribute", "ReferenceAsWritten", "Line",
                "FromName", "ToName"
            ],
            [DependencyTables.PageDependenciesFile] = ["ScanId", "PageKey", "DependencyKey", "Depth", "AppliesThrough", "ParentKey"],
            [DependencyTables.GroupsFile] = ["DependencyGroup", "SortOrder", "Description"],
            [DependencyTables.RunFile] =
            [
                "ScanId", "SnapshotId", "InputVersion", "AnalysisVersion", "PatternVersion", "RulePackVersion",
                "ToolVersion", "CollectedAtUtc", "ListedPages"
            ],
            [DependencyTables.RulesFile] =
            [
                "RuleId", "Concern", "Level", "Title", "Verdict", "Reason", "DoInstead", "RelatedChange", "HelpUri",
                "Status", "PackVersion"
            ],
            [DependencyTables.FindingsFile] =
                ["ScanId", "FindingKey", "RuleId", "DependencyKey", "Line", "EvidenceJson", "ExistingCode"]
        };

        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), DependencyTables.Files.Select(file => file.File).Order(StringComparer.Ordinal));
        Assert.All(DependencyTables.Files, file => Assert.Equal(expected[file.File], Columns(file.Row)));
    }

    /// <summary>The rows repeat the walk: one row per page, dependency, reference and page dependency, and the counts agree.</summary>
    [Fact]
    public async Task Rows_follow_the_walk()
    {
        DependencyGraph graph = await SiteDependencyTests.Site().WalkAsync(SiteDependencyTests.HomePage, SiteDependencyTests.DashboardPage);

        DependencyTableSet tables = DependencyTables.From(ScanId, graph, Run);

        Assert.Equal(
            (graph.Pages.Count, graph.Dependencies.Count, graph.References.Count, graph.PageDependencies.Count),
            (tables.Pages.Count, tables.Dependencies.Count, tables.References.Count, tables.PageDependencies.Count));
        Assert.All(tables.Pages, page =>
        {
            Assert.Equal(tables.PageDependencies.Count(row => row.PageKey == page.PageKey), page.DependencyCount);
            Assert.Equal((Scope.SiteUrl, "/"), (page.SiteUrl, page.WebUrl));
        });
        Assert.All(tables.Pages, page => Assert.True(page.DependencyCount > 0));
        Assert.All(tables.Dependencies, row => Assert.Equal(ScanId, row.ScanId));
        Assert.Equal(tables.References.Count, tables.References.Select(row => row.ReferenceKey).Distinct().Count());
        Assert.DoesNotContain(tables.References, row => row.Line == 0);
        Assert.Contains(tables.References, row => row.Line is null);

        DependencyReferenceRow master = Assert.Single(
            tables.References,
            row => row.FromKey == Key(SiteDependencyTests.HomePage).Value && row.FoundIn == FoundInValues.PageDirective &&
                   row.Attribute == "MasterPageFile");
        Assert.Equal(("Home.aspx", "seattle.master", (int?)1), (master.FromName, master.ToName, master.Line));

        Assert.Equal(DependencyTables.Groups, tables.Groups);
        Assert.Equal(DependencyGroups.All, tables.Groups.OrderBy(group => group.SortOrder).Select(group => group.DependencyGroup));
        DependencyRunRow run = Assert.Single(tables.Run);
        Assert.Equal(
            (ScanId, Run.SnapshotId, 2, ReferencePatterns.Embedded.Version, ""),
            (run.ScanId, run.SnapshotId, run.ListedPages, run.PatternVersion, run.RulePackVersion));
        Assert.Empty(tables.Rules);
        Assert.Empty(tables.Findings);
    }

    /// <summary>The key of a reference depends only on the reference.</summary>
    [Fact]
    public void Reference_key_is_stable()
    {
        Reference reference = new(
            Key(SiteDependencyTests.HomePage),
            Key(Gallery + "/seattle.master"),
            FoundInValues.PageDirective,
            "MasterPageFile",
            "~masterurl/default.master",
            1);

        Assert.Equal("636970d132722dec871a4b005d2f9082", DependencyTables.ReferenceKey(reference));
        Assert.Equal("63fcb74690c818ecd25193f331d832d7", DependencyTables.ReferenceKey(reference with { Occurrence = 2 }));
    }

    /// <summary>
    /// A reference written alike again on one line never has the key of a reference written once, whatever the text of
    /// either: a value that runs over two lines and ends in a line break and the number of the repeat is a reference of
    /// its own.
    /// </summary>
    [Fact]
    public void A_reference_written_alike_again_has_a_key_no_single_reference_has()
    {
        DependencyKey page = Key(SiteDependencyTests.HomePage);
        DependencyKey logo = Key(SitePath + "/SiteAssets/logo.png");
        Reference second = new(page, logo, FoundInValues.HtmlAttribute, "src", "logo.png?v=1", 1, 2);
        Reference written = new(page, logo, FoundInValues.HtmlAttribute, "src", "logo.png?v=1\n2", 1);
        Reference third = second with { Occurrence = 3 };

        Assert.Equal(
            3,
            new[] { second, written, third }.Select(DependencyTables.ReferenceKey).Distinct(StringComparer.Ordinal).Count());
        Assert.NotEqual(DependencyTables.ReferenceKey(second with { Occurrence = 1 }), DependencyTables.ReferenceKey(second));
    }

    /// <summary>
    /// The sample files under Reports/Classic have the columns of the tables, only values the tab knows, and keys
    /// that join.
    /// </summary>
    [Fact]
    public void Sample_files_match_the_tables()
    {
        Dictionary<string, (string[] Header, List<Dictionary<string, string>> Rows)> files =
            DependencyTables.Files.ToDictionary(file => file.File, file => Read(file.File));
        Assert.All(DependencyTables.Files, file => Assert.Equal(Columns(file.Row), files[file.File].Header));

        List<Dictionary<string, string>> dependencies = files[DependencyTables.DependenciesFile].Rows;
        HashSet<string> keys = dependencies.Select(row => row["DependencyKey"]).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(dependencies.Count, keys.Count);
        Assert.All(dependencies, row =>
        {
            Assert.Contains(row["DependencyGroup"], DependencyGroups.All);
            Assert.Equal(DependencyTypeTable.Get(row["DependencyType"]).Group, row["DependencyGroup"]);
            Assert.True(Enum.TryParse(row["Origin"], out Origin _), row["Origin"]);
            Assert.True(Enum.TryParse(row["ReadState"], out ReadState _), row["ReadState"]);
            Assert.All(
                new[] { row["SiteUrl"], row["WebUrl"], row["Location"], row["Item"], row["Part"] },
                level => Assert.False(string.IsNullOrWhiteSpace(level), row["DependencyKey"]));
            Assert.True(row["ContainerKey"].Length == 0 || keys.Contains(row["ContainerKey"]), row["ContainerKey"]);
            DependencyRow parsed = new(
                Guid.Parse(row["ScanId"]),
                row["DependencyKey"],
                row["DependencyGroup"],
                row["DependencyType"],
                row["TypeDetail"],
                Enum.Parse<Origin>(row["Origin"]),
                row["ContainerKey"],
                row["Name"],
                row["DisplayName"],
                Enum.Parse<ReadState>(row["ReadState"]),
                string.IsNullOrEmpty(row["CustomizedPageStatus"]) ? null : row["CustomizedPageStatus"],
                string.IsNullOrEmpty(row["Length"]) ? null : long.Parse(row["Length"], CultureInfo.InvariantCulture),
                string.IsNullOrEmpty(row["SourceSha256"]) ? null : row["SourceSha256"],
                row["SiteUrl"],
                row["WebUrl"],
                row["Location"],
                row["Item"],
                row["Part"],
                row["Url"]);
            Assert.Equal(Dependency.ResolveUrlForRow(parsed), row["Url"]);
        });
        Assert.Equal(
            DependencyGroups.All.Order(StringComparer.Ordinal),
            dependencies.Select(row => row["DependencyGroup"]).Distinct().Order(StringComparer.Ordinal));

        List<Dictionary<string, string>> pageDependencies = files[DependencyTables.PageDependenciesFile].Rows;
        List<Dictionary<string, string>> pages = files[DependencyTables.PagesFile].Rows;
        Assert.All(pages, row =>
        {
            Assert.Contains(row["PageKey"], keys);
            Assert.True(Enum.TryParse(row["ReadState"], out ReadState _), row["ReadState"]);
            Assert.Equal(
                pageDependencies.Count(dependency => dependency["PageKey"] == row["PageKey"]).ToString(CultureInfo.InvariantCulture),
                row["DependencyCount"]);
        });
        HashSet<string> pageKeys = pages.Select(row => row["PageKey"]).ToHashSet(StringComparer.Ordinal);
        Assert.All(pageDependencies, row =>
        {
            Assert.Contains(row["PageKey"], pageKeys);
            Assert.Contains(row["DependencyKey"], keys);
            Assert.Contains(row["AppliesThrough"], Through);
            Assert.True(int.Parse(row["Depth"], CultureInfo.InvariantCulture) >= 1);
        });

        List<Dictionary<string, string>> references = files[DependencyTables.ReferencesFile].Rows;
        Assert.All(references, row =>
        {
            Assert.Contains(row["FromKey"], keys);
            Assert.Contains(row["ToKey"], keys);
            Assert.Contains(row["FoundIn"], FoundInValues.All);
        });
        Assert.Equal(references.Count, references.Select(row => row["ReferenceKey"]).Distinct().Count());

        Assert.Equal(
            DependencyTables.Groups.Select(group => (group.DependencyGroup, group.SortOrder.ToString(CultureInfo.InvariantCulture), group.Description)),
            files[DependencyTables.GroupsFile].Rows.Select(row => (row["DependencyGroup"], row["SortOrder"], row["Description"])));
        Dictionary<string, string> run = Assert.Single(files[DependencyTables.RunFile].Rows);
        Assert.Equal(
            (pages.Count.ToString(CultureInfo.InvariantCulture), ReferencePatterns.Embedded.Version.ToString(CultureInfo.InvariantCulture)),
            (run["ListedPages"], run["PatternVersion"]));
        Assert.Equal(
            (PageAnalysisModule.InputVersion, PageAnalysisModule.RuleVersion),
            (run["InputVersion"], run["AnalysisVersion"]));
        Assert.Empty(files[DependencyTables.RulesFile].Rows);
        Assert.Empty(files[DependencyTables.FindingsFile].Rows);

        string[] scanIds = files.Values.SelectMany(file => file.Rows)
            .Where(row => row.ContainsKey("ScanId"))
            .Select(row => row["ScanId"])
            .Distinct()
            .ToArray();
        Assert.Single(scanIds);
    }

    // The column names of a row record: its properties in declaration order.
    private static string[] Columns(Type row) =>
        row.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .OrderBy(property => property.MetadataToken)
            .Select(property => property.Name)
            .ToArray();

    // Reads a sample file copied beside the tests: its header and its rows by column name.
    private static (string[] Header, List<Dictionary<string, string>> Rows) Read(string file)
    {
        using StreamReader reader = new(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PageDependencies", file));
        using CsvReader csv = new(reader, CultureInfo.InvariantCulture);
        Assert.True(csv.Read(), file);
        csv.ReadHeader();
        string[] header = csv.HeaderRecord ?? [];
        List<Dictionary<string, string>> rows = [];
        while (csv.Read())
            rows.Add(header.ToDictionary(name => name, name => csv.GetField(name) ?? "", StringComparer.Ordinal));

        return (header, rows);
    }
}
