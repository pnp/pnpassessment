#nullable enable
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.PageDependencies.Analysis;
using PnP.Scanning.Core.PageDependencies.Export;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;
using PnP.Scanning.Core.Tests.Fixtures;
using PnP.Scanning.Core.Tests.Pipeline;
using Xunit;
using static PnP.Scanning.Core.Tests.PageDependencies.PageAnalysisSamples;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>
/// Proves the counts the done event sends about a page analysis: they are the counts of the rows the report writes,
/// under a fixed set of names, so no URL, path, title, key or page text is sent; and an assessment without page
/// analysis, or with rows a report refuses, sends none.
/// </summary>
[Trait("Category", "Pipeline")]
public sealed class PageDependencyTelemetryTests(ScanContextFixture fixture) : IClassFixture<ScanContextFixture>
{
    private static readonly string[] States = ["Complete", "Missing", "Denied", "TooLarge", "Failed", "NotRequested"];

    private static readonly string[] Names =
    [
        "ListedPages", "PagesMostDependencies", "Dependencies", "SharedDependencies", "PageDependencies", "References",
        .. States.Select(state => "Pages" + state),
        "PageTypeWikiPage", "PageTypeWebPartPage", "PageTypePublishingPage", "PageTypeASPXPage", "PageTypeModernPage",
        "PageTypeOther",
        .. States.Select(state => "Dependencies" + state),
        "OriginPage", "OriginSite", "OriginSharePoint", "OriginExternal",
        "GroupPage", "GroupWebParts", "GroupListsAndViews", "GroupColumns", "GroupWebSettingsAndNavigation",
        "GroupServerControls", "GroupMasterPagesAndPageLayouts", "GroupPageContentAndFiles", "GroupFeatures",
        "GroupCustomActions",
    ];

    /// <summary>
    /// A page analysis sends the counts of its published rows: listed pages by read state and page type, dependencies
    /// by read state, origin and group, the dependencies two or more listed pages use, and the page dependency and
    /// reference rows. The names are the fixed set and nothing else.
    /// </summary>
    [Fact]
    public async Task A_page_analysis_sends_the_counts_of_its_rows()
    {
        using StoreCase data = new("page-telemetry-counts");
        (Guid id, PhaseReply ticket) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home, NewsHome, About);
        IReadOnlyList<AnalysisReportRow> rows =
            await PageDependencyAnalysisTests.RowsAsync(data, id, ticket.AnalysisRunId);
        IReadOnlyList<DependencyPageRow> pages = DependencyReportRows.Read<DependencyPageRow>(rows, DependencyTables.PagesFile);
        IReadOnlyList<DependencyRow> dependencies =
            DependencyReportRows.Read<DependencyRow>(rows, DependencyTables.DependenciesFile);
        IReadOnlyList<PageDependencyRow> pageDependencies =
            DependencyReportRows.Read<PageDependencyRow>(rows, DependencyTables.PageDependenciesFile);

        Dictionary<string, double> metric = await MetricsAsync(data, id);

        Assert.Equal(
            Names.Select(name => PageDependencyTelemetry.Prefix + name).Order(StringComparer.Ordinal),
            metric.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(3, metric["PageAnalysisListedPages"]);
        Assert.Equal(2, metric["PageAnalysisPagesComplete"]);
        Assert.Equal(1, metric["PageAnalysisPagesMissing"]);
        Assert.Equal(2, metric["PageAnalysisPageTypeWikiPage"]);
        Assert.Equal(pages.Max(page => page.DependencyCount), metric["PageAnalysisPagesMostDependencies"]);
        Assert.Equal(dependencies.Count, metric["PageAnalysisDependencies"]);
        foreach (ReadState state in Enum.GetValues<ReadState>())
            Assert.Equal(dependencies.Count(row => row.ReadState == state), metric["PageAnalysisDependencies" + state]);
        foreach (Origin origin in Enum.GetValues<Origin>())
            Assert.Equal(dependencies.Count(row => row.Origin == origin), metric["PageAnalysisOrigin" + origin]);
        Assert.Equal(
            dependencies.Count(row => row.DependencyGroup == DependencyGroups.PageContentAndFiles),
            metric["PageAnalysisGroupPageContentAndFiles"]);
        Assert.Equal(dependencies.Count, Names.Where(name => name.StartsWith("Group", StringComparison.Ordinal))
            .Sum(name => metric[PageDependencyTelemetry.Prefix + name]));
        Assert.Equal(
            pageDependencies.GroupBy(row => row.DependencyKey).Count(group => group.Count() >= 2),
            metric["PageAnalysisSharedDependencies"]);
        Assert.True(metric["PageAnalysisSharedDependencies"] > 0, "Both read pages use the same master page.");
        Assert.Equal(pageDependencies.Count, metric["PageAnalysisPageDependencies"]);
        Assert.Equal(
            DependencyReportRows.Of(rows, DependencyTables.ReferencesFile).Count(),
            metric["PageAnalysisReferences"]);
    }

    /// <summary>An assessment without page analysis sends no page analysis counts.</summary>
    [Fact]
    public async Task An_assessment_without_page_analysis_sends_none()
    {
        Dictionary<string, double> metric = new() { ["ClassicPageCount"] = 4 };
        using (ScanContext context = fixture.CreateContext())
            await PageDependencyTelemetry.AddMetricsAsync(context, Guid.NewGuid(), metric, default);

        Assert.Equal(new[] { "ClassicPageCount" }, metric.Keys);
    }

    /// <summary>
    /// Rows a report refuses, here rows that differ from their digest, are not counted, and the done event is sent
    /// without them.
    /// </summary>
    [Fact]
    public async Task Rows_a_report_refuses_send_none()
    {
        using StoreCase data = new("page-telemetry-refused");
        (Guid id, PhaseReply ticket) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home);
        Guid analysisRunId = Guid.Parse(ticket.AnalysisRunId);
        using (ScanContext db = data.Store.CreateContext(id))
        {
            AnalysisReportRowEntry published = await db.AnalysisReportRows
                .OrderBy(entry => entry.RowKey)
                .FirstAsync(entry => entry.AnalysisRunId == analysisRunId);
            published.PayloadJson = VersionedJson.From(new { changed = true }).Json;
            await db.SaveChangesAsync();
        }

        Assert.Empty(await MetricsAsync(data, id));
    }

    private static async Task<Dictionary<string, double>> MetricsAsync(StoreCase data, Guid id)
    {
        Dictionary<string, double> metric = new();
        using ScanContext context = data.Store.CreateContext(id, readOnly: true);
        await PageDependencyTelemetry.AddMetricsAsync(context, id, metric, default);
        return metric;
    }
}
