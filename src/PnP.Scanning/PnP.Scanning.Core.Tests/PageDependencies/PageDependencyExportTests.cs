#nullable enable
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.PageDependencies.Analysis;
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Orchestration;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;
using PnP.Scanning.Core.Tests.Fixtures;
using PnP.Scanning.Core.Tests.Pipeline;
using Xunit;
using static PnP.Scanning.Core.Tests.PageDependencies.PageAnalysisSamples;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>
/// Proves the CSV files of the Page dependencies tab: a Classic report writes every table from the rows the latest page
/// analysis published, in the dialect of the Classic export and in key order; a Classic report without page analysis
/// writes every file with its header only; a second analysis of the same snapshot reports the same bytes; and a report
/// refuses rows that another version published or that differ from their digest.
/// </summary>
[Trait("Category", "Pipeline")]
public sealed class PageDependencyExportTests(ScanContextFixture fixture) : IClassFixture<ScanContextFixture>
{
    private static readonly CsvConfiguration Config = new(CultureInfo.InvariantCulture) { Delimiter = "," };

    /// <summary>
    /// After a page analysis run, the report check accepts the assessment, and the Classic report writes each file with
    /// the columns of its row record and one line per published row, in key order, as the Classic export writes values.
    /// </summary>
    [Fact]
    public async Task A_report_writes_every_table_from_the_published_rows()
    {
        using StoreCase data = new("page-export-rows");
        (Guid id, PhaseReply ticket) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home, NewsHome, About);
        PipelineCoordinator coordinator = new(
            data.Store,
            PageAnalysisModule.Registry(PageDependencyAnalysisTests.Offline),
            new ForbiddenOnlineEnvironment { ForbidRestore = true });
        await coordinator.EnsureReportReadyAsync(id, default);

        string folder = await ExportAsync(data, id, "report");
        IReadOnlyList<AnalysisReportRow> rows =
            await PageDependencyAnalysisTests.RowsAsync(data, id, ticket.AnalysisRunId);

        foreach ((string file, Type row) in DependencyTables.Files)
        {
            (string[] header, List<string> lines) = Read(folder, file);
            Assert.Equal(Columns(row), header);
            Assert.Equal(Expected(rows, file, row), lines);
        }

        Assert.Equal(3, Read(folder, DependencyTables.PagesFile).Lines.Count);
        Assert.NotEmpty(Read(folder, DependencyTables.ReferencesFile).Lines);
        Assert.Equal(DependencyTables.Groups.Count, Read(folder, DependencyTables.GroupsFile).Lines.Count);
        Assert.Empty(Read(folder, DependencyTables.RulesFile).Lines);
        Assert.Empty(Read(folder, DependencyTables.FindingsFile).Lines);
        Assert.Contains(nameof(ReadState.Missing), Values(folder, DependencyTables.PagesFile, "ReadState"));
        Assert.Contains(WhereItLives.NotApplicable, Values(folder, DependencyTables.DependenciesFile, "Part"));
        Assert.Matches(
            @"^\d{2}/\d{2}/\d{4} \d{2}:\d{2}:\d{2}$",
            Assert.Single(Values(folder, DependencyTables.RunFile, "CollectedAtUtc")));
        Assert.Equal(
            new[] { PageAnalysisModule.InputVersion, PageAnalysisModule.RuleVersion },
            new[]
            {
                Assert.Single(Values(folder, DependencyTables.RunFile, "InputVersion")),
                Assert.Single(Values(folder, DependencyTables.RunFile, "AnalysisVersion"))
            });
    }

    /// <summary>
    /// A normal Classic scan report without page analysis does not write PageDependencies CSV files, keeping Classic
    /// reports untouched and dedicated to ClassicAssessmentReport.pbit.
    /// </summary>
    [Fact]
    public async Task A_Classic_report_without_page_analysis_does_not_write_page_dependency_files()
    {
        using StoreCase data = new("page-export-classic-isolated");
        string folder = Path.Combine(data.DirectoryPath, "report");
        Directory.CreateDirectory(folder);
        using (ScanContext context = fixture.CreateContext())
            await ReportManager.ExportClassicReportDataAsync(context, Guid.NewGuid(), folder, Config);

        foreach ((string file, _) in DependencyTables.Files)
        {
            Assert.False(System.IO.File.Exists(Path.Combine(folder, file)));
        }
    }

    /// <summary>
    /// Compounded PageAnalysis export merges all compatible finished runs into one folder, lets the latest run win
    /// per listed page (pruning stale links and orphaned dependencies), keeps full FK integrity across all 8 tables,
    /// and updates atomically when new runs arrive.
    /// </summary>
    [Fact]
    public async Task Compounded_report_merges_compatible_runs_with_latest_wins_and_updates_on_new_runs()
    {
        using StoreCase data = new("page-export-compounded");
        (Guid run1Id, _) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home, About);
        await Task.Delay(50);
        (Guid run2Id, _) = await PageDependencyAnalysisTests.StartAsync(data, Site(), About, NewsHome);

        string exportDir = Path.Combine(data.DirectoryPath, "compounded");
        ReportManager.PageAnalysisExportSummary summary =
            await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, exportDir, ",", default);

        Assert.Equal(exportDir, summary.ExportPath);
        Assert.Equal(2, summary.IncludedRuns);
        Assert.Equal(3, summary.ListedPages);
        Assert.Equal(1, summary.SupersededPages);
        Assert.Empty(summary.Skipped);
        Assert.Empty(Directory.GetFiles(exportDir, "*.db"));

        // About was analyzed in both Run 1 and Run 2 -> Run 2 wins for About, Run 1 remains for Home.
        List<string> pageLines = Read(exportDir, DependencyTables.PagesFile).Lines;
        Assert.Equal(3, pageLines.Count);
        Assert.Contains(pageLines, line => line.Contains("PageUrl=/sites/marketing/SitePages/Home.aspx") && line.Contains($"ScanId={run1Id}"));
        Assert.Contains(pageLines, line => line.Contains("PageUrl=/sites/marketing/SitePages/About.aspx") && line.Contains($"ScanId={run2Id}"));
        Assert.Contains(pageLines, line => line.Contains("PageUrl=/sites/marketing/news/SitePages/Home.aspx") && line.Contains($"ScanId={run2Id}"));

        // classicdependencyrun.csv preserves provenance for both compatible runs.
        Assert.Equal(2, Read(exportDir, DependencyTables.RunFile).Lines.Count);

        // Verify exact ordinal referential integrity: every PageDependency and Reference points to an active key.
        HashSet<string> pageKeys = Values(exportDir, DependencyTables.PagesFile, "PageKey").ToHashSet(StringComparer.Ordinal);
        HashSet<string> depKeys = Values(exportDir, DependencyTables.DependenciesFile, "DependencyKey").ToHashSet(StringComparer.Ordinal);
        Assert.Equal(3, pageKeys.Count);
        Assert.All(Values(exportDir, DependencyTables.PageDependenciesFile, "PageKey"), key => Assert.Contains(key, pageKeys));
        Assert.All(Values(exportDir, DependencyTables.PageDependenciesFile, "DependencyKey"), key => Assert.Contains(key, depKeys));
        Assert.All(Values(exportDir, DependencyTables.ReferencesFile, "FromKey"), key => Assert.Contains(key, depKeys));
        Assert.All(Values(exportDir, DependencyTables.ReferencesFile, "ToKey"), key => Assert.Contains(key, depKeys));

        // Atomic CSV + PageDependenciesReport.pbit publication with empty delimiter (normalized to ",") & relative path!
        string relPath = Path.GetRelativePath(Environment.CurrentDirectory, exportDir);
        ReportManager.PageAnalysisExportSummary atomicSummary =
            await ReportManager.ExportPageAnalysisReportAsync(
                null, data.Store, relPath, "", default, includePowerBiReport: true);
        Assert.Equal(Path.GetFullPath(exportDir), atomicSummary.ExportPath);
        Assert.Equal(Path.Combine(Path.GetFullPath(exportDir), "PageDependenciesReport.pbit"), atomicSummary.ReportFilePath);
        Assert.True(System.IO.File.Exists(atomicSummary.ReportFilePath!));

        // Feed a 3rd run into the same folder (refreshable workflow): counts update atomically without losing prior pages.
        await Task.Delay(50);
        (Guid run3Id, _) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home);
        ReportManager.PageAnalysisExportSummary refreshed =
            await ReportManager.ExportPageAnalysisReportAsync(
                null, data.Store, exportDir, ",", default, includePowerBiReport: true);
        Assert.Equal(3, refreshed.IncludedRuns);
        Assert.Equal(3, refreshed.ListedPages);
        Assert.Equal(2, refreshed.SupersededPages);
        Assert.Contains(
            Read(exportDir, DependencyTables.PagesFile).Lines,
            line => line.Contains("PageUrl=/sites/marketing/SitePages/Home.aspx") && line.Contains($"ScanId={run3Id}"));
    }

    /// <summary>
    /// When Run 1 analyzes a root-web page and Run 2 analyzes a subweb page sharing the same master page, both webs'
    /// resolved navigation targets keep their outgoing references from the shared master page.
    /// </summary>
    [Fact]
    public async Task Compounded_report_preserves_cross_web_references_from_shared_master_page()
    {
        using StoreCase data = new("page-export-shared-master-webs");
        static SharePointFake TwoWebSite() =>
            Site().Text(
                PageAnalysisSamples.Master,
                PageAnalysisSamples.MasterMarkup + "\n<SharePoint:AspMenu ID=\"TopNavigationMenu\" runat=\"server\" />");

        // Home is in root web (/); NewsHome is in subweb (/news). Both inherit seattle.master which hosts AspMenu.
        (Guid rootRunId, _) = await PageDependencyAnalysisTests.StartAsync(data, TwoWebSite(), Home);
        await Task.Delay(50);
        (Guid subRunId, _) = await PageDependencyAnalysisTests.StartAsync(data, TwoWebSite(), NewsHome);
        Assert.NotEqual(rootRunId, subRunId);

        string exportDir = Path.Combine(data.DirectoryPath, "two-webs");
        ReportManager.PageAnalysisExportSummary summary =
            await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, exportDir, ",", default);
        Assert.Equal(2, summary.ListedPages);

        // Both webs' navigation menus must appear in classicdependencies AND retain incoming references from seattle.master!
        string[] navDeps = Values(exportDir, DependencyTables.DependenciesFile, "DependencyKey")
            .Where(key => key.Contains("navigation:topnavigationmenu", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, navDeps.Length);

        string masterKey = PageDependencyFixture.Key(PageAnalysisSamples.Master).Value;
        HashSet<(string From, string To)> refPairs = Values(exportDir, DependencyTables.ReferencesFile, "FromKey")
            .Zip(Values(exportDir, DependencyTables.ReferencesFile, "ToKey"), (from, to) => (from, to))
            .ToHashSet();

        foreach (string navKey in navDeps)
        {
            Assert.Contains((masterKey, navKey), refPairs);
        }
    }

    /// <summary>
    /// When Run 1 contains a surviving page (Home) that links to another listed page (About), and Run 2 supersedes
    /// About with different outgoing references, About's obsolete Run 1 outgoing references must be dropped while
    /// Home -> About and About's new Run 2 outgoing references survive.
    /// </summary>
    [Fact]
    public async Task Compounded_report_drops_stale_outgoing_references_from_superseded_linked_page()
    {
        using StoreCase data = new("page-export-linked-supersede");
        const string oldScript = SharePointFake.SitePath + "/SiteAssets/old-about.js";
        const string newScript = SharePointFake.SitePath + "/SiteAssets/new-about.js";

        string homeLinkingAbout =
            PageAnalysisSamples.WikiPage +
            $"\n<a href=\"{About}\">About</a>";
        string aboutV1 =
            PageAnalysisSamples.WikiPage +
            $"\n<script src=\"{oldScript}\"></script>";
        string aboutV2 =
            PageAnalysisSamples.WikiPage +
            $"\n<script src=\"{newScript}\"></script>";

        SharePointFake run1Site = Site()
            .Page(Home, homeLinkingAbout)
            .Page(About, aboutV1)
            .Facts(oldScript);
        SharePointFake run2Site = Site()
            .Page(About, aboutV2)
            .Facts(newScript);

        await PageDependencyAnalysisTests.StartAsync(data, run1Site, Home, About);
        await Task.Delay(50);
        await PageDependencyAnalysisTests.StartAsync(data, run2Site, About);

        string exportDir = Path.Combine(data.DirectoryPath, "linked-supersede");
        ReportManager.PageAnalysisExportSummary summary =
            await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, exportDir, ",", default);
        Assert.Equal(2, summary.ListedPages);
        Assert.Equal(1, summary.SupersededPages);

        string aboutKey = PageDependencyFixture.Key(About).Value;
        string oldScriptKey = PageDependencyFixture.Key(oldScript).Value;
        string newScriptKey = PageDependencyFixture.Key(newScript).Value;
        HashSet<(string From, string To)> refPairs = Values(exportDir, DependencyTables.ReferencesFile, "FromKey")
            .Zip(Values(exportDir, DependencyTables.ReferencesFile, "ToKey"), (from, to) => (from, to))
            .ToHashSet();

        Assert.DoesNotContain((aboutKey, oldScriptKey), refPairs);
        Assert.Contains((aboutKey, newScriptKey), refPairs);
    }

    /// <summary>
    /// Shared-dependency references require at least ONE surviving winning page in the originating run to reach BOTH
    /// endpoints. If Run 1 had root-web Home using shared.master, subweb NewsHome using shared.master -> subweb
    /// TopNavigationMenu, and subweb NewsAbout using alt.master -> subweb TopNavigationMenu, then superseding NewsHome
    /// in Run 2 (moving it off shared.master) must drop the stale shared.master -> subweb TopNavigationMenu edge even
    /// though shared.master and subweb TopNavigationMenu both remain independently reachable in Run 1.
    /// </summary>
    [Fact]
    public async Task Compounded_report_drops_shared_reference_without_same_page_coreachability()
    {
        using StoreCase data = new("page-export-coreachability");
        const string sharedMaster = SharePointFake.SitePath + "/_catalogs/masterpage/shared.master";
        const string altMaster = SharePointFake.SitePath + "/_catalogs/masterpage/alt.master";
        const string newsAbout = SharePointFake.NewsPath + "/SitePages/About.aspx";
        string masterWithNav =
            PageAnalysisSamples.MasterMarkup +
            "\n<SharePoint:AspMenu ID=\"TopNavigationMenu\" runat=\"server\" />";
        string pageUsingSharedMaster =
            $"<%@ Page Inherits=\"Microsoft.SharePoint.WebPartPages.WikiEditPage,Microsoft.SharePoint\" MasterPageFile=\"{sharedMaster}\" %>\n" +
            "<SharePoint:EmbeddedFormField FieldName=\"WikiField\" runat=\"server\" />";
        string pageUsingAltMaster =
            $"<%@ Page Inherits=\"Microsoft.SharePoint.WebPartPages.WikiEditPage,Microsoft.SharePoint\" MasterPageFile=\"{altMaster}\" %>\n" +
            "<SharePoint:EmbeddedFormField FieldName=\"WikiField\" runat=\"server\" />";

        SharePointFake run1Site = Site()
            .Page(Home, pageUsingSharedMaster)
            .Page(NewsHome, pageUsingSharedMaster)
            .Page(newsAbout, pageUsingAltMaster)
            .Text(sharedMaster, masterWithNav)
            .Text(altMaster, masterWithNav);

        SharePointFake run2Site = Site()
            .Page(NewsHome, pageUsingAltMaster)
            .Text(altMaster, masterWithNav);

        await PageDependencyAnalysisTests.StartAsync(data, run1Site, Home, NewsHome, newsAbout);
        await Task.Delay(50);
        await PageDependencyAnalysisTests.StartAsync(data, run2Site, NewsHome);

        string exportDir = Path.Combine(data.DirectoryPath, "coreachability");
        ReportManager.PageAnalysisExportSummary summary =
            await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, exportDir, ",", default);
        Assert.Equal(3, summary.ListedPages);

        string sharedKey = PageDependencyFixture.Key(sharedMaster).Value;
        string altKey = PageDependencyFixture.Key(altMaster).Value;
        string subWebNavKey = DependencyKey.Web(SharePointFake.SiteId, SharePointFake.NewsWebId)
            .Child("navigation", "TopNavigationMenu").Value;
        string rootWebNavKey = DependencyKey.Web(SharePointFake.SiteId, SharePointFake.RootWebId)
            .Child("navigation", "TopNavigationMenu").Value;

        HashSet<(string From, string To)> refPairs = Values(exportDir, DependencyTables.ReferencesFile, "FromKey")
            .Zip(Values(exportDir, DependencyTables.ReferencesFile, "ToKey"), (from, to) => (from, to))
            .ToHashSet();

        // shared.master still serves root-web Home, and alt.master serves both subweb pages —
        // but NO surviving page reaches both shared.master and subweb TopNavigationMenu!
        Assert.Contains((sharedKey, rootWebNavKey), refPairs);
        Assert.Contains((altKey, subWebNavKey), refPairs);
        Assert.DoesNotContain((sharedKey, subWebNavKey), refPairs);
    }

    /// <summary>
    /// If Run 1 lists a file (Layout.aspx) as a listed page, and Run 2 analyzes another page (Article.aspx) that
    /// traverses Layout.aspx as a shared publishing page layout referencing new.js, Run 2's Layout.aspx -> new.js
    /// reference must NOT be suppressed by Run 1's listed-page ownership.
    /// </summary>
    [Fact]
    public async Task Compounded_report_keeps_references_from_independently_traversed_layout_listed_in_earlier_run()
    {
        using StoreCase data = new("page-export-listed-layout");
        const string layoutPath = SharePointFake.SitePath + "/_catalogs/masterpage/ArticleLayout.aspx";
        const string articlePath = SharePointFake.SitePath + "/SitePages/Article.aspx";
        const string newScript = SharePointFake.SitePath + "/SiteAssets/layout-new.js";

        string layoutV1 = PageAnalysisSamples.WikiPage;
        string layoutV2 = PageAnalysisSamples.WikiPage + $"\n<script src=\"{newScript}\"></script>";

        SharePointFake run1Site = Site()
            .Page(layoutPath, layoutV1);

        SharePointFake run2Site = Site()
            .Page(
                articlePath,
                PageAnalysisSamples.WikiPage,
                fields: PageDependencyFixture.Fields(("PublishingPageLayout", layoutPath)))
            .Text(layoutPath, layoutV2)
            .Facts(newScript);

        await PageDependencyAnalysisTests.StartAsync(data, run1Site, layoutPath);
        await Task.Delay(50);
        await PageDependencyAnalysisTests.StartAsync(data, run2Site, articlePath);

        string exportDir = Path.Combine(data.DirectoryPath, "listed-layout");
        ReportManager.PageAnalysisExportSummary summary =
            await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, exportDir, ",", default);
        Assert.Equal(2, summary.ListedPages);

        string layoutKey = PageDependencyFixture.Key(layoutPath).Value;
        string newScriptKey = PageDependencyFixture.Key(newScript).Value;
        HashSet<(string From, string To)> refPairs = Values(exportDir, DependencyTables.ReferencesFile, "FromKey")
            .Zip(Values(exportDir, DependencyTables.ReferencesFile, "ToKey"), (from, to) => (from, to))
            .ToHashSet();

        Assert.Contains((layoutKey, newScriptKey), refPairs);
    }

    /// <summary>
    /// A scope-dependent ~site/ token reference from a shared master page must validate against the surviving page's
    /// web scope: even if a surviving root-web page also directly references the subweb's script (so both endpoints
    /// are co-reachable on that root-web page), superseding the subweb page must drop the stale
    /// master -> subweb-script reference while retaining master -> root-script.
    /// </summary>
    [Fact]
    public async Task Compounded_report_drops_stale_site_token_reference_when_subweb_page_superseded()
    {
        using StoreCase data = new("page-export-site-token-scope");
        const string sharedMaster = SharePointFake.SitePath + "/_catalogs/masterpage/token.master";
        const string altMaster = SharePointFake.SitePath + "/_catalogs/masterpage/alt.master";
        const string rootScript = SharePointFake.SitePath + "/SiteAssets/a.js";
        const string subScript = SharePointFake.NewsPath + "/SiteAssets/a.js";

        string tokenMasterMarkup =
            PageAnalysisSamples.MasterMarkup +
            "\n<script src=\"~site/SiteAssets/a.js\"></script>";
        string rootPageMarkup =
            $"<%@ Page Inherits=\"Microsoft.SharePoint.WebPartPages.WikiEditPage,Microsoft.SharePoint\" MasterPageFile=\"{sharedMaster}\" %>\n" +
            $"<script src=\"{subScript}\"></script>\n" +
            "<SharePoint:EmbeddedFormField FieldName=\"WikiField\" runat=\"server\" />";
        string subPageUsingTokenMaster =
            $"<%@ Page Inherits=\"Microsoft.SharePoint.WebPartPages.WikiEditPage,Microsoft.SharePoint\" MasterPageFile=\"{sharedMaster}\" %>\n" +
            "<SharePoint:EmbeddedFormField FieldName=\"WikiField\" runat=\"server\" />";
        string subPageUsingAltMaster =
            $"<%@ Page Inherits=\"Microsoft.SharePoint.WebPartPages.WikiEditPage,Microsoft.SharePoint\" MasterPageFile=\"{altMaster}\" %>\n" +
            "<SharePoint:EmbeddedFormField FieldName=\"WikiField\" runat=\"server\" />";

        SharePointFake run1Site = Site()
            .Page(Home, rootPageMarkup)
            .Page(NewsHome, subPageUsingTokenMaster)
            .Text(sharedMaster, tokenMasterMarkup)
            .Facts(rootScript)
            .Facts(subScript);

        SharePointFake run2Site = Site()
            .Page(NewsHome, subPageUsingAltMaster)
            .Text(altMaster, PageAnalysisSamples.MasterMarkup);

        await PageDependencyAnalysisTests.StartAsync(data, run1Site, Home, NewsHome);
        await Task.Delay(50);
        await PageDependencyAnalysisTests.StartAsync(data, run2Site, NewsHome);

        string exportDir = Path.Combine(data.DirectoryPath, "site-token-scope");
        ReportManager.PageAnalysisExportSummary summary =
            await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, exportDir, ",", default);
        Assert.Equal(2, summary.ListedPages);

        string sharedMasterKey = PageDependencyFixture.Key(sharedMaster).Value;
        string rootScriptKey = PageDependencyFixture.Key(rootScript).Value;
        string subScriptKey = PageDependencyFixture.Key(subScript).Value;
        string homeKey = PageDependencyFixture.Key(Home).Value;
        HashSet<(string From, string To)> refPairs = Values(exportDir, DependencyTables.ReferencesFile, "FromKey")
            .Zip(Values(exportDir, DependencyTables.ReferencesFile, "ToKey"), (from, to) => (from, to))
            .ToHashSet();

        Assert.Contains((sharedMasterKey, rootScriptKey), refPairs);
        Assert.Contains((homeKey, subScriptKey), refPairs);
        Assert.DoesNotContain((sharedMasterKey, subScriptKey), refPairs);
    }

    /// <summary>
    /// A relative URL whose query string contains a scope token (e.g. images/logo.png?return=~site/home) is resolved
    /// relative to the file that wrote it, not as a leading ~site/ token; compounding must preserve the reference.
    /// </summary>
    [Fact]
    public async Task Compounded_report_keeps_relative_reference_with_scope_token_in_query_string()
    {
        using StoreCase data = new("page-export-query-token");
        const string relativeImage = SharePointFake.SitePath + "/SitePages/images/logo.png";
        string pageWithQueryToken =
            PageAnalysisSamples.WikiPage +
            "\n<img src=\"images/logo.png?return=~site/home\" alt=\"logo\" />";

        SharePointFake site = Site()
            .Page(Home, pageWithQueryToken)
            .Facts(relativeImage);

        (Guid id, _) = await PageDependencyAnalysisTests.StartAsync(data, site, Home);
        string exportDir = Path.Combine(data.DirectoryPath, "query-token");
        await ReportManager.ExportPageAnalysisReportAsync(id, data.Store, exportDir, ",", default);

        string homeKey = PageDependencyFixture.Key(Home).Value;
        string imgKey = PageDependencyFixture.Key(relativeImage).Value;
        HashSet<(string From, string To)> refPairs = Values(exportDir, DependencyTables.ReferencesFile, "FromKey")
            .Zip(Values(exportDir, DependencyTables.ReferencesFile, "ToKey"), (from, to) => (from, to))
            .ToHashSet();

        Assert.Contains((homeKey, imgKey), refPairs);
    }

    /// <summary>
    /// When Run 1 analyzes a file as a publishing PageLayout (Complete) and Run 2 merely hyperlinks to it as a Link
    /// (NotRequested), compounding must keep Run 1's analyzed PageLayout metadata rather than downgrading it to Link.
    /// </summary>
    [Fact]
    public async Task Compounded_report_preserves_analyzed_layout_metadata_over_later_link_only_observation()
    {
        using StoreCase data = new("page-export-layout-rank");
        const string layoutPath = SharePointFake.SitePath + "/_catalogs/masterpage/BrandLayout.aspx";
        const string articlePath = SharePointFake.SitePath + "/SitePages/Article.aspx";

        SharePointFake run1Site = Site()
            .Page(
                articlePath,
                PageAnalysisSamples.WikiPage,
                fields: PageDependencyFixture.Fields(("PublishingPageLayout", layoutPath)))
            .Text(layoutPath, PageAnalysisSamples.WikiPage);

        SharePointFake run2Site = Site()
            .Page(About, PageAnalysisSamples.WikiPage + $"\n<a href=\"{layoutPath}\">Layout</a>");

        await PageDependencyAnalysisTests.StartAsync(data, run1Site, articlePath);
        await Task.Delay(50);
        await PageDependencyAnalysisTests.StartAsync(data, run2Site, About);

        string exportDir = Path.Combine(data.DirectoryPath, "layout-rank");
        await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, exportDir, ",", default);

        string layoutKey = PageDependencyFixture.Key(layoutPath).Value;
        string depLine = Assert.Single(
            Read(exportDir, DependencyTables.DependenciesFile).Lines,
            line => line.Contains($"DependencyKey={layoutKey}"));
        Assert.Contains($"DependencyType={DependencyTypes.PageLayout}", depLine);
        Assert.Contains($"ReadState={ReadState.Complete}", depLine);
    }

    /// <summary>
    /// A list reference whose written value begins with ~site/ (e.g. ListName="~site/Lists/Tasks") resolves to a list:
    /// dependency via ListAsync rather than a file: dependency; compounding across superseded runs must preserve it.
    /// </summary>
    [Fact]
    public async Task Compounded_report_keeps_list_reference_written_with_site_token_when_sibling_page_superseded()
    {
        using StoreCase data = new("page-export-list-site-token");
        WebPartRead xlv = PageDependencyFixture.WebPart(
            new Guid("bbbbbbbb-0000-4000-8000-000000000001"),
            "XsltListViewWebPart",
            "Tasks",
            ("ListName", "~site/Lists/Tasks"));

        SharePointFake run1Site = Site()
            .Page(Home, PageAnalysisSamples.WikiPage, webParts: [xlv])
            .Page(About, PageAnalysisSamples.WikiPage);
        SharePointFake run2Site = Site()
            .Page(About, PageAnalysisSamples.WikiPage);

        await PageDependencyAnalysisTests.StartAsync(data, run1Site, Home, About);
        await Task.Delay(50);
        await PageDependencyAnalysisTests.StartAsync(data, run2Site, About);

        string exportDir = Path.Combine(data.DirectoryPath, "list-site-token");
        await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, exportDir, ",", default);

        string listKey = DependencyKey.NamedList(SharePointFake.SiteId, SharePointFake.RootWebId, "~site/Lists/Tasks").Value;
        Assert.Contains(listKey, Values(exportDir, DependencyTables.DependenciesFile, "DependencyKey"));
        Assert.Contains(listKey, Values(exportDir, DependencyTables.ReferencesFile, "ToKey"));
    }

    /// <summary>
    /// When Run 1 has Page1 registering A.ascx and B.ascx where ONLY A.ascx references script.js, and Run 2 has Page2
    /// registering A.ascx and B.ascx where ONLY B.ascx references script.js, classicpagedependencies.csv must preserve
    /// per-run ParentKey provenance (A.ascx for Page1 and B.ascx for Page2) both for fresh runs and legacy v1 rows.
    /// </summary>
    [Fact]
    public async Task Compounded_report_preserves_per_run_parent_provenance_when_shared_controls_change_across_runs()
    {
        using StoreCase data = new("page-export-parent-provenance");
        const string ctrlA = SharePointFake.SitePath + "/SiteAssets/A.ascx";
        const string ctrlB = SharePointFake.SitePath + "/SiteAssets/B.ascx";
        const string script = SharePointFake.SitePath + "/SiteAssets/shared.js";

        string pageUsingBoth =
            PageAnalysisSamples.WikiPage +
            $"\n<%@ Register TagPrefix=\"uc\" TagName=\"A\" Src=\"{ctrlA}\" %>" +
            $"\n<%@ Register TagPrefix=\"uc\" TagName=\"B\" Src=\"{ctrlB}\" %>";

        SharePointFake run1Site = Site()
            .Page(Home, pageUsingBoth)
            .Text(ctrlA, $"<script src=\"{script}\"></script>")
            .Text(ctrlB, "<div>No script</div>")
            .Facts(script);

        SharePointFake run2Site = Site()
            .Page(About, pageUsingBoth)
            .Text(ctrlA, "<div>No script</div>")
            .Text(ctrlB, $"<script src=\"{script}\"></script>")
            .Facts(script);

        (Guid run1Id, PhaseReply ticket1) = await PageDependencyAnalysisTests.StartAsync(data, run1Site, Home);
        await Task.Delay(50);
        (Guid run2Id, PhaseReply ticket2) = await PageDependencyAnalysisTests.StartAsync(data, run2Site, About);

        string homeKey = PageDependencyFixture.Key(Home).Value;
        string aboutKey = PageDependencyFixture.Key(About).Value;
        string ctrlAKey = PageDependencyFixture.Key(ctrlA).Value;
        string ctrlBKey = PageDependencyFixture.Key(ctrlB).Value;
        string scriptKey = PageDependencyFixture.Key(script).Value;

        string exportDir = Path.Combine(data.DirectoryPath, "parent-provenance");
        await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, exportDir, ",", default);

        Dictionary<(string Page, string Dep), string> parents = ReadParentMap(exportDir);
        Assert.Equal(ctrlAKey, parents[(homeKey, scriptKey)]);
        Assert.Equal(ctrlBKey, parents[(aboutKey, scriptKey)]);

        // Also simulate legacy v1 DBs whose PageDependencyRow JSON predates ParentKey and verify backfill.
        foreach ((Guid assessmentId, PhaseReply ticket) in new[] { (run1Id, ticket1), (run2Id, ticket2) })
        {
            using ScanContext db = data.Store.CreateContext(assessmentId);
            Guid runId = Guid.Parse(ticket.AnalysisRunId);
            List<AnalysisReportRowEntry> rows = await db.AnalysisReportRows
                .Where(r => r.AnalysisRunId == runId && r.Kind == DependencyReportRows.TableOf(DependencyTables.PageDependenciesFile))
                .ToListAsync();
            foreach (AnalysisReportRowEntry entry in rows)
            {
                PageDependencyRow? orig = new VersionedJson(entry.PayloadJson).DeserializeValue<PageDependencyRow>();
                entry.PayloadJson = VersionedJson.From(orig! with { ParentKey = "" }).Json;
            }

            await db.SaveChangesAsync();
            await PipelineStore.ResealReportsDigestForTestAsync(db, runId, default);
        }

        string backfillDir = Path.Combine(data.DirectoryPath, "parent-provenance-legacy");
        await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, backfillDir, ",", default);
        Dictionary<(string Page, string Dep), string> backfilled = ReadParentMap(backfillDir);
        Assert.Equal(ctrlAKey, backfilled[(homeKey, scriptKey)]);
        Assert.Equal(ctrlBKey, backfilled[(aboutKey, scriptKey)]);
    }

    /// <summary>
    /// When a publishing layout resolves ~masterurl/custom.master using the page's captured PageScope (CustomMasterUrl = A),
    /// and a resumed web read later sees CustomMasterUrl = B while a sibling page is superseded, compounding must validate
    /// against the captured PageScope and preserve layout -> A.
    /// </summary>
    [Fact]
    public async Task Compounded_report_validates_layout_master_reference_using_captured_page_scope_after_web_setting_changes()
    {
        using StoreCase data = new("page-export-captured-scope-master");
        const string customA = SharePointFake.SitePath + "/_catalogs/masterpage/customA.master";
        const string customB = SharePointFake.SitePath + "/_catalogs/masterpage/customB.master";
        const string layoutPath = SharePointFake.SitePath + "/_catalogs/masterpage/NewsLayout.aspx";

        string layoutMarkup =
            "<%@ Page Inherits=\"Microsoft.SharePoint.Publishing.PublishingLayoutPage,Microsoft.SharePoint.Publishing\" MasterPageFile=\"~masterurl/custom.master\" %>";

        // Configure root web PageScope with CustomMasterUrl = customA, while WebRead settings report CustomMasterUrl = customB
        // (matching a paused/resumed assessment where the web's CustomMasterUrl changed between page read and web read).
        PageScope capturedScopeWithA = SharePointFake.RootScope with { CustomMasterUrl = customA };
        SharePointFake run1Site = Site()
            .Page(
                Home,
                PageAnalysisSamples.WikiPage,
                scope: capturedScopeWithA,
                fields: PageDependencyFixture.Fields(("PublishingPageLayout", layoutPath)))
            .Page(About, PageAnalysisSamples.WikiPage)
            .Text(layoutPath, layoutMarkup)
            .Text(customA, PageAnalysisSamples.MasterMarkup)
            .Text(customB, PageAnalysisSamples.MasterMarkup)
            .WebSettings(SharePointFake.RootWebId, ("MasterUrl", PageAnalysisSamples.Master), ("CustomMasterUrl", customB));

        SharePointFake run2Site = Site()
            .Page(About, PageAnalysisSamples.WikiPage);

        await PageDependencyAnalysisTests.StartAsync(data, run1Site, Home, About);
        await Task.Delay(50);
        await PageDependencyAnalysisTests.StartAsync(data, run2Site, About);

        string exportDir = Path.Combine(data.DirectoryPath, "captured-scope-master");
        await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, exportDir, ",", default);

        string layoutKey = PageDependencyFixture.Key(layoutPath).Value;
        string customAKey = PageDependencyFixture.Key(customA).Value;
        HashSet<(string From, string To)> refPairs = Values(exportDir, DependencyTables.ReferencesFile, "FromKey")
            .Zip(Values(exportDir, DependencyTables.ReferencesFile, "ToKey"), (from, to) => (from, to))
            .ToHashSet();

        Assert.Contains((layoutKey, customAKey), refPairs);
    }

    /// <summary>
    /// Property-originated paths (such as a ContentEditorWebPart ContentLink) are preserved literally by PropertyScanner
    /// rather than HTML-decoded; compounding with a superseded sibling page must not HTML-decode "&amp;copy;" into "©".
    /// </summary>
    [Fact]
    public async Task Compounded_report_preserves_property_path_with_html_entity_like_text_when_sibling_page_superseded()
    {
        using StoreCase data = new("page-export-property-literal-entity");
        const string literalHtml = SharePointFake.SitePath + "/SiteAssets/terms&copy;.html";
        WebPartRead cewp = PageDependencyFixture.WebPart(
            new Guid("cccccccc-0000-4000-8000-000000000001"),
            "ContentEditorWebPart",
            "Terms",
            ("ContentLink", "~site/SiteAssets/terms&copy;.html"));

        SharePointFake run1Site = Site()
            .Page(Home, PageAnalysisSamples.WikiPage, webParts: [cewp])
            .Page(About, PageAnalysisSamples.WikiPage)
            .Text(literalHtml, "<div>Terms</div>");

        SharePointFake run2Site = Site()
            .Page(About, PageAnalysisSamples.WikiPage);

        await PageDependencyAnalysisTests.StartAsync(data, run1Site, Home, About);
        await Task.Delay(50);
        await PageDependencyAnalysisTests.StartAsync(data, run2Site, About);

        string exportDir = Path.Combine(data.DirectoryPath, "property-literal-entity");
        await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, exportDir, ",", default);

        string htmlKey = PageDependencyFixture.Key(literalHtml).Value;
        Assert.Contains(htmlKey, Values(exportDir, DependencyTables.DependenciesFile, "DependencyKey"));
        Assert.Contains(htmlKey, Values(exportDir, DependencyTables.ReferencesFile, "ToKey"));
    }

    /// <summary>
    /// Within a single run containing a root-web page and a subweb page that both register A.ascx (~site/SiteAssets/a.js)
    /// and B.ascx (/sites/marketing/news/SiteAssets/a.js), only B.ascx reaches the subweb script on the root page.
    /// Both fresh traversal AND legacy v1 ParentKey backfill must attribute the root page's subweb script to B.ascx.
    /// </summary>
    [Fact]
    public async Task Single_run_and_legacy_backfill_pick_page_scoped_parent_when_controls_share_target_across_webs()
    {
        using StoreCase data = new("page-export-single-run-scoped-parent");
        const string ctrlA = SharePointFake.SitePath + "/SiteAssets/A.ascx";
        const string ctrlB = SharePointFake.SitePath + "/SiteAssets/B.ascx";
        const string rootScript = SharePointFake.SitePath + "/SiteAssets/a.js";
        const string subScript = SharePointFake.NewsPath + "/SiteAssets/a.js";

        string pageUsingBoth =
            PageAnalysisSamples.WikiPage +
            $"\n<%@ Register TagPrefix=\"uc\" TagName=\"A\" Src=\"{ctrlA}\" %>" +
            $"\n<%@ Register TagPrefix=\"uc\" TagName=\"B\" Src=\"{ctrlB}\" %>";

        SharePointFake site = Site()
            .Page(Home, pageUsingBoth)
            .Page(NewsHome, pageUsingBoth)
            .Text(ctrlA, "<script src=\"~site/SiteAssets/a.js\"></script>")
            .Text(ctrlB, $"<script src=\"{subScript}\"></script>")
            .Facts(rootScript)
            .Facts(subScript);

        (Guid run1Id, PhaseReply ticket1) = await PageDependencyAnalysisTests.StartAsync(data, site, Home, NewsHome);

        string homeKey = PageDependencyFixture.Key(Home).Value;
        string ctrlBKey = PageDependencyFixture.Key(ctrlB).Value;
        string subScriptKey = PageDependencyFixture.Key(subScript).Value;

        string freshDir = Path.Combine(data.DirectoryPath, "fresh-scoped-parent");
        await ReportManager.ExportPageAnalysisReportAsync(run1Id, data.Store, freshDir, ",", default);
        Assert.Equal(ctrlBKey, ReadParentMap(freshDir)[(homeKey, subScriptKey)]);

        // Also clear ParentKey to simulate a legacy v1 DB and verify scope-aware backfill matches.
        using (ScanContext db = data.Store.CreateContext(run1Id))
        {
            Guid runId = Guid.Parse(ticket1.AnalysisRunId);
            List<AnalysisReportRowEntry> rows = await db.AnalysisReportRows
                .Where(r => r.AnalysisRunId == runId && r.Kind == DependencyReportRows.TableOf(DependencyTables.PageDependenciesFile))
                .ToListAsync();
            foreach (AnalysisReportRowEntry entry in rows)
            {
                PageDependencyRow? orig = new VersionedJson(entry.PayloadJson).DeserializeValue<PageDependencyRow>();
                entry.PayloadJson = VersionedJson.From(orig! with { ParentKey = "" }).Json;
            }

            await db.SaveChangesAsync();
            await PipelineStore.ResealReportsDigestForTestAsync(db, runId, default);
        }

        string legacyDir = Path.Combine(data.DirectoryPath, "legacy-scoped-parent");
        await ReportManager.ExportPageAnalysisReportAsync(run1Id, data.Store, legacyDir, ",", default);
        Assert.Equal(ctrlBKey, ReadParentMap(legacyDir)[(homeKey, subScriptKey)]);
    }

    /// <summary>
    /// A legacy v1 analysis interrupted after committing and sealing its report rows (without ParentKey) but before
    /// FinishAnalysisAsync must resume cleanly via IsAnalysisPublishedAsync without failing replay integrity.
    /// </summary>
    [Fact]
    public async Task Interrupted_legacy_v1_analysis_resumes_cleanly_after_report_publication()
    {
        using StoreCase data = new("page-export-resume-legacy-v1");
        (Guid assessmentId, PhaseReply ticket) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home);
        Guid analysisRunId = Guid.Parse(ticket.AnalysisRunId);

        // Rewrite published classicpagedependencies rows to legacy 5-column JSON (no ParentKey), reseal digest,
        // and revert analysis phase + scan status to Running/Paused to simulate crash right before FinishAnalysisAsync.
        using (ScanContext db = data.Store.CreateContext(assessmentId))
        {
            List<AnalysisReportRowEntry> pdRows = await db.AnalysisReportRows
                .Where(r => r.AnalysisRunId == analysisRunId && r.Kind == DependencyReportRows.TableOf(DependencyTables.PageDependenciesFile))
                .ToListAsync();
            foreach (AnalysisReportRowEntry entry in pdRows)
            {
                PageDependencyRow? orig = new VersionedJson(entry.PayloadJson).DeserializeValue<PageDependencyRow>();
                var legacyObj = new
                {
                    orig!.ScanId,
                    orig.PageKey,
                    orig.DependencyKey,
                    orig.Depth,
                    orig.AppliesThrough
                };
                entry.PayloadJson = VersionedJson.From(legacyObj).Json;
            }

            await db.SaveChangesAsync();
            await PipelineStore.ResealReportsDigestForTestAsync(db, analysisRunId, default);

            PhaseRunRow analysisPhase = await db.PhaseRuns.SingleAsync(r => r.RunId == analysisRunId);
            analysisPhase.Status = ScanStatus.Paused;
            PhaseRunRow rootPhase = await db.PhaseRuns.SingleAsync(r => r.AssessmentId == assessmentId && r.ParentRunId == null);
            rootPhase.Status = ScanStatus.Paused;
            PnP.Scanning.Core.Storage.Scan scan = await db.Scans.SingleAsync(s => s.ScanId == assessmentId);
            scan.Status = ScanStatus.Paused;
            await db.SaveChangesAsync();
        }

        Assert.True(await data.Store.IsAnalysisPublishedAsync(assessmentId, analysisRunId, default));

        PipelineCoordinator coordinator = new(
            new PipelineStore(data.DirectoryPath),
            PageAnalysisModule.Registry((_, _) => Task.FromResult<ISharePointReads>(Site()), DependencyRuleSet.None),
            new ForbiddenOnlineEnvironment { ForbidRestore = true });
        await coordinator.RestartAsync(assessmentId);
        ScanStatus finalStatus = await coordinator.WaitForCompletionAsync(assessmentId);
        Assert.Equal(ScanStatus.Finished, finalStatus);

        using (ScanContext db = data.Store.CreateContext(assessmentId, readOnly: true))
        {
            PhaseRunRow finished = await db.PhaseRuns.SingleAsync(r => r.RunId == analysisRunId);
            Assert.Equal(ScanStatus.Finished, finished.Status);
        }

        string exportDir = Path.Combine(data.DirectoryPath, "resumed-legacy-export");
        ReportManager.PageAnalysisExportSummary summary =
            await ReportManager.ExportPageAnalysisReportAsync(assessmentId, data.Store, exportDir, ",", default);
        Assert.Equal(1, summary.ListedPages);
        Assert.All(Values(exportDir, DependencyTables.PageDependenciesFile, "ParentKey"), pk => Assert.False(string.IsNullOrEmpty(pk)));
    }

    /// <summary>
    /// Legacy v1 databases whose stored classicdependencies JSON has only 18 columns (no Url property) deserialize
    /// cleanly and backfill exact C#-computed URLs in both single-assessment and compounded CSV exports.
    /// </summary>
    [Fact]
    public async Task Legacy_v1_dependency_rows_without_url_are_backfilled_during_single_and_compounded_export()
    {
        using StoreCase data = new("page-export-legacy-url-backfill");
        (Guid assessmentId, PhaseReply ticket) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home, NewsHome);
        Guid analysisRunId = Guid.Parse(ticket.AnalysisRunId);

        Dictionary<string, string> expectedUrls = new(StringComparer.Ordinal);
        using (ScanContext db = data.Store.CreateContext(assessmentId))
        {
            List<AnalysisReportRowEntry> depRows = await db.AnalysisReportRows
                .Where(r => r.AnalysisRunId == analysisRunId && r.Kind == DependencyReportRows.TableOf(DependencyTables.DependenciesFile))
                .ToListAsync();
            Assert.NotEmpty(depRows);
            foreach (AnalysisReportRowEntry entry in depRows)
            {
                DependencyRow orig = new VersionedJson(entry.PayloadJson).DeserializeValue<DependencyRow>()!;
                expectedUrls[orig.DependencyKey] = Dependency.ResolveUrlForRow(orig);
                var legacy18Col = new
                {
                    orig.ScanId,
                    orig.DependencyKey,
                    orig.DependencyGroup,
                    orig.DependencyType,
                    orig.TypeDetail,
                    orig.Origin,
                    orig.ContainerKey,
                    orig.Name,
                    orig.DisplayName,
                    orig.ReadState,
                    orig.CustomizedPageStatus,
                    orig.Length,
                    orig.SourceSha256,
                    orig.SiteUrl,
                    orig.WebUrl,
                    orig.Location,
                    orig.Item,
                    orig.Part
                };
                entry.PayloadJson = VersionedJson.From(legacy18Col).Json;
            }

            await db.SaveChangesAsync();
            await PipelineStore.ResealReportsDigestForTestAsync(db, analysisRunId, default);
        }

        string singleDir = await ExportAsync(data, assessmentId, "legacy-single");
        string compoundedDir = Path.Combine(data.DirectoryPath, "legacy-compounded");
        await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, compoundedDir, ",", default);

        foreach (string dir in new[] { singleDir, compoundedDir })
        {
            List<string> keys = Values(dir, DependencyTables.DependenciesFile, "DependencyKey");
            List<string> urls = Values(dir, DependencyTables.DependenciesFile, "Url");
            Assert.Equal(expectedUrls.Count, keys.Count);
            int nonEmptyCount = 0;
            for (int i = 0; i < keys.Count; i++)
            {
                Assert.Equal(expectedUrls[keys[i]], urls[i]);
                if (urls[i].Length > 0)
                    nonEmptyCount++;
            }

            Assert.True(nonEmptyCount > 0);
        }
    }

    /// <summary>
    /// Corrupting a captured page SourceObservation must propagate SnapshotIntegrityException during scope validation
    /// rather than silently falling back to synthetic/web settings.
    /// </summary>
    [Fact]
    public async Task Corrupt_captured_observation_propagates_integrity_error_instead_of_falling_back()
    {
        using StoreCase data = new("page-export-corrupt-obs");
        const string customA = SharePointFake.SitePath + "/_catalogs/masterpage/customA.master";
        const string customB = SharePointFake.SitePath + "/_catalogs/masterpage/customB.master";
        const string layoutPath = SharePointFake.SitePath + "/_catalogs/masterpage/NewsLayout.aspx";

        string layoutMarkup =
            "<%@ Page Inherits=\"Microsoft.SharePoint.Publishing.PublishingLayoutPage,Microsoft.SharePoint.Publishing\" MasterPageFile=\"~masterurl/custom.master\" %>";

        PageScope capturedScopeWithA = SharePointFake.RootScope with { CustomMasterUrl = customA };
        SharePointFake run1Site = Site()
            .Page(
                Home,
                PageAnalysisSamples.WikiPage,
                scope: capturedScopeWithA,
                fields: PageDependencyFixture.Fields(("PublishingPageLayout", layoutPath)))
            .Page(About, PageAnalysisSamples.WikiPage)
            .Text(layoutPath, layoutMarkup)
            .Text(customA, PageAnalysisSamples.MasterMarkup)
            .Text(customB, PageAnalysisSamples.MasterMarkup)
            .WebSettings(SharePointFake.RootWebId, ("MasterUrl", PageAnalysisSamples.Master), ("CustomMasterUrl", customB));

        SharePointFake run2Site = Site()
            .Page(About, PageAnalysisSamples.WikiPage);

        (Guid run1Id, _) = await PageDependencyAnalysisTests.StartAsync(data, run1Site, Home, About);
        await Task.Delay(50);
        await PageDependencyAnalysisTests.StartAsync(data, run2Site, About);

        // Corrupt Home's captured SourceObservation bytes in Run 1 while leaving ReportDigest intact.
        using (ScanContext db = data.Store.CreateContext(run1Id))
        {
            string identity = SnapshotSource.Identity(ReadAs.Page, PageDependencyFixture.Key(Home));
            SourceObservationRow obs = await db.SourceObservations.SingleAsync(x => x.SourceIdentity == identity);
            obs.RawBytes = [0x1f, 0x8b, 0x00, 0xff];
            await db.SaveChangesAsync();
        }

        string exportDir = Path.Combine(data.DirectoryPath, "corrupt-obs-export");
        await Assert.ThrowsAsync<SnapshotIntegrityException>(() =>
            ReportManager.ExportPageAnalysisReportAsync(null, data.Store, exportDir, ",", default));
    }

    private static Dictionary<(string Page, string Dep), string> ReadParentMap(string folder)
    {
        List<string> pages = Values(folder, DependencyTables.PageDependenciesFile, "PageKey");
        List<string> deps = Values(folder, DependencyTables.PageDependenciesFile, "DependencyKey");
        List<string> parents = Values(folder, DependencyTables.PageDependenciesFile, "ParentKey");
        Dictionary<(string, string), string> map = new();
        for (int i = 0; i < pages.Count; i++)
            map[(pages[i], deps[i])] = parents[i];
        return map;
    }

    /// <summary>
    /// PublishStagedDirectory must restore the original destination file if File.Replace fails after moving the
    /// original file to its backup (Windows ERROR_UNABLE_TO_MOVE_REPLACEMENT_2).
    /// </summary>
    [Fact]
    public void PublishStagedDirectory_restores_original_when_replace_fails_after_creating_backup()
    {
        string root = Path.Combine(Path.GetTempPath(), "pnp-publish-replace-fail-" + Guid.NewGuid().ToString("N"));
        string stage = Path.Combine(root, "stage");
        string dest = Path.Combine(root, "dest");
        Directory.CreateDirectory(stage);
        Directory.CreateDirectory(dest);
        try
        {
            string destFile = Path.Combine(dest, "classicdependencies.csv");
            string stagedFile = Path.Combine(stage, "classicdependencies.csv");
            System.IO.File.WriteAllText(destFile, "original-content");
            System.IO.File.WriteAllText(stagedFile, "new-content");

            Assert.Throws<IOException>(() =>
                ReportManager.PublishStagedDirectory(
                    stage,
                    dest,
                    removeStaleUsageCsv: false,
                    replaceFile: (src, dst, bak) =>
                    {
                        // Simulate ERROR_UNABLE_TO_MOVE_REPLACEMENT_2: original moved to backup, replacement failed.
                        System.IO.File.Move(dst, bak);
                        throw new IOException("Simulated ReplaceFileW ERROR_UNABLE_TO_MOVE_REPLACEMENT_2");
                    }));

            Assert.True(System.IO.File.Exists(destFile));
            Assert.Equal("original-content", System.IO.File.ReadAllText(destFile));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch { }
        }
    }

    /// <summary>
    /// PathLocator.GetScopeTokenKind recognizes leading scope tokens only (after $SPUrl unwrapping and query/fragment
    /// stripping), including ~masterurl/default.master and ~masterurl/custom.master.
    /// </summary>
    [Fact]
    public void PathLocator_scope_token_detection_ignores_query_parameters_and_detects_master_tokens()
    {
        Assert.Equal(ScopeTokenKind.None, PathLocator.GetScopeTokenKind("images/logo.png?return=~site/home"));
        Assert.Equal(ScopeTokenKind.None, PathLocator.GetScopeTokenKind("/sites/a/page.aspx#~sitecollection/x"));
        Assert.Equal(ScopeTokenKind.Site, PathLocator.GetScopeTokenKind("~site/SiteAssets/a.js"));
        Assert.Equal(ScopeTokenKind.Site, PathLocator.GetScopeTokenKind("<% $SPUrl:~site/SiteAssets/a.js?v=1 %>"));
        Assert.Equal(ScopeTokenKind.SiteCollection, PathLocator.GetScopeTokenKind("~sitecollection/Style Library/b.css"));
        Assert.Equal(ScopeTokenKind.MasterDefault, PathLocator.GetScopeTokenKind("~masterurl/default.master"));
        Assert.Equal(ScopeTokenKind.MasterCustom, PathLocator.GetScopeTokenKind("~masterurl/custom.master"));
    }

    /// <summary>
    /// Explicitly passing Guid.Empty must be rejected rather than silently expanding to all compatible assessments.
    /// </summary>
    [Fact]
    public async Task Explicit_empty_guid_is_rejected_and_does_not_compound()
    {
        using StoreCase data = new("page-export-empty-guid");
        await PageDependencyAnalysisTests.StartAsync(data, Site(), Home);

        string exportDir = Path.Combine(data.DirectoryPath, "should-not-write");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            ReportManager.ExportPageAnalysisReportAsync(Guid.Empty, data.Store, exportDir, ",", default));
        Assert.False(Directory.Exists(exportDir));
    }

    /// <summary>
    /// Compounded export skips incompatible data versions, unfinished runs, and damaged PageAnalysis databases with
    /// explicit diagnostics while still exporting all compatible finished PageAnalysis runs; single-scan lookup also
    /// enforces PatternVersion.
    /// </summary>
    [Fact]
    public async Task Compounded_report_skips_unfinished_and_unsupported_version_runs()
    {
        using StoreCase data = new("page-export-skip");
        (Guid goodId, _) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home);
        (Guid badRuleId, PhaseReply badRuleTicket) = await PageDependencyAnalysisTests.StartAsync(data, Site(), About);
        (Guid badPatternId, PhaseReply badPatternTicket) = await PageDependencyAnalysisTests.StartAsync(data, Site(), NewsHome);
        (Guid unfinishedId, _) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home);
        (Guid damagedId, _) = await PageDependencyAnalysisTests.StartAsync(data, Site(), About);

        using (ScanContext db = data.Store.CreateContext(badRuleId))
        {
            PhaseRunRow analysis = await db.PhaseRuns.SingleAsync(r => r.RunId == Guid.Parse(badRuleTicket.AnalysisRunId));
            analysis.RuleVersion = "page-dependencies-analysis-v0";
            await db.SaveChangesAsync();
        }

        using (ScanContext db = data.Store.CreateContext(badPatternId))
        {
            Guid runId = Guid.Parse(badPatternTicket.AnalysisRunId);
            AnalysisReportRowEntry runEntry = await db.AnalysisReportRows.SingleAsync(r =>
                r.AnalysisRunId == runId && r.Kind == DependencyReportRows.TableOf(DependencyTables.RunFile));
            DependencyRunRow? orig = new VersionedJson(runEntry.PayloadJson).DeserializeValue<DependencyRunRow>();
            DependencyRunRow future = orig! with { PatternVersion = ReferencePatterns.Embedded.Version + 99 };
            runEntry.PayloadJson = VersionedJson.From(future).Json;
            await db.SaveChangesAsync();
            await PipelineStore.ResealReportsDigestForTestAsync(db, runId, default);
        }

        // Single-scan FindPageDependencyRowsAsync must also reject incompatible PatternVersion consistently.
        await Assert.ThrowsAsync<NotSupportedException>(() => ExportAsync(data, badPatternId, "single-bad-pattern"));

        using (ScanContext db = data.Store.CreateContext(unfinishedId))
        {
            PhaseRunRow root = await db.PhaseRuns.SingleAsync(r => r.AssessmentId == unfinishedId && r.ParentRunId == null);
            root.Status = ScanStatus.Paused;
            await db.SaveChangesAsync();
        }

        // Damaged PageAnalysis DB: PhaseRuns exists and identifies PageAnalysis, but AnalysisReportRows table is missing!
        using (ScanContext db = data.Store.CreateContext(damagedId))
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE AnalysisReportRows;");
        }

        string exportDir = Path.Combine(data.DirectoryPath, "compounded-filtered");
        ReportManager.PageAnalysisExportSummary summary =
            await ReportManager.ExportPageAnalysisReportAsync(null, data.Store, exportDir, ",", default);

        Assert.Equal(1, summary.IncludedRuns);
        Assert.Equal(1, summary.ListedPages);
        Assert.Equal(4, summary.Skipped.Count);
        Assert.Contains(summary.Skipped, s => s.AssessmentId == badRuleId && s.Readiness == PageDependencyReadiness.UnsupportedVersion);
        Assert.Contains(summary.Skipped, s => s.AssessmentId == badPatternId && s.Readiness == PageDependencyReadiness.UnsupportedVersion);
        Assert.Contains(summary.Skipped, s => s.AssessmentId == unfinishedId && s.Readiness == PageDependencyReadiness.NotFinished);
        Assert.Contains(summary.Skipped, s => s.AssessmentId == damagedId && s.Readiness == PageDependencyReadiness.Unreadable);
        Assert.Single(Values(exportDir, DependencyTables.RunFile, "ScanId"), goodId.ToString());
    }

    /// <summary>
    /// The sealed snapshot is analyzed again without SharePoint. The report reads the latest analysis and writes every
    /// file with the same bytes as before.
    /// </summary>
    [Fact]
    public async Task A_second_analysis_reports_the_same_bytes()
    {
        using StoreCase data = new("page-export-again");
        (Guid id, PhaseReply first) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home, NewsHome, About);
        string before = await ExportAsync(data, id, "first");

        ForbiddenOnlineEnvironment offline = new() { ForbidRestore = true };
        PipelineCoordinator again = new(
            new PipelineStore(data.DirectoryPath),
            PageAnalysisModule.Registry(PageDependencyAnalysisTests.Offline),
            offline);
        PhaseReply second = await again.AnalyzeAsync(
            new AnalyzeRequest { Id = id.ToString(), SnapshotId = first.SnapshotId });
        await PageDependencyAnalysisTests.AssertFinishedAsync(data, again, id);
        await again.EnsureReportReadyAsync(id, default);
        string after = await ExportAsync(data, id, "second");

        using (ScanContext context = data.Store.CreateContext(id, readOnly: true))
        {
            Assert.Equal(
                Guid.Parse(second.AnalysisRunId),
                await PipelineStore.FindPageDependencyRowsAsync(context, id, default));
        }

        Assert.NotEqual(first.AnalysisRunId, second.AnalysisRunId);
        foreach ((string file, _) in DependencyTables.Files)
        {
            Assert.Equal(
                await System.IO.File.ReadAllBytesAsync(Path.Combine(before, file)),
                await System.IO.File.ReadAllBytesAsync(Path.Combine(after, file)));
        }

        Assert.Equal(0, offline.OnlineRequests + offline.RestoreRequests + offline.ProtectionRequests);
    }

    /// <summary>
    /// A report does not write rows that another version of the analysis published, nor rows that differ from the digest
    /// committed with them.
    /// </summary>
    [Fact]
    public async Task A_report_refuses_rows_of_another_version_or_that_differ_from_their_digest()
    {
        using StoreCase data = new("page-export-refused");
        (Guid id, PhaseReply ticket) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home);
        Guid analysisRunId = Guid.Parse(ticket.AnalysisRunId);

        using (ScanContext db = data.Store.CreateContext(id))
        {
            PhaseRunRow analysis = await db.PhaseRuns.SingleAsync(run => run.RunId == analysisRunId);
            analysis.RuleVersion = "page-dependencies-analysis-v0";
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<NotSupportedException>(() => ExportAsync(data, id, "other-version"));

        using (ScanContext db = data.Store.CreateContext(id))
        {
            PhaseRunRow analysis = await db.PhaseRuns.SingleAsync(run => run.RunId == analysisRunId);
            analysis.RuleVersion = PageAnalysisModule.RuleVersion;
            AnalysisReportRowEntry published = await db.AnalysisReportRows
                .OrderBy(entry => entry.RowKey)
                .FirstAsync(entry => entry.AnalysisRunId == analysisRunId);
            published.PayloadJson = VersionedJson.From(new { changed = true }).Json;
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<SnapshotIntegrityException>(() => ExportAsync(data, id, "changed"));
    }

    /// <summary>
    /// Regression for PR #198 review #3: a verified single-run export (report --id) streams directly into the
    /// staging/output folder without creating a merge SQLite database, preserves URL fallback on legacy rows, and
    /// produces byte-identical CSVs to PageDependencyExport.WriteAsync.
    /// </summary>
    [Fact]
    public async Task Single_run_export_streams_directly_without_merge_database_and_preserves_url_backfill()
    {
        using StoreCase data = new("page-export-single-direct");
        (Guid id, PhaseReply ticket) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home);
        Guid analysisRunId = Guid.Parse(ticket.AnalysisRunId);

        // Clear Url on one published dependency row and reseal the digest to verify URL fallback still runs.
        using (ScanContext db = data.Store.CreateContext(id))
        {
            string depTable = DependencyReportRows.TableOf(DependencyTables.DependenciesFile);
            AnalysisReportRowEntry pageDep = await db.AnalysisReportRows
                .Where(row => row.AnalysisRunId == analysisRunId && row.Kind == depTable)
                .OrderBy(row => row.RowKey)
                .FirstAsync();
            DependencyRow parsed = new VersionedJson(pageDep.PayloadJson).DeserializeValue<DependencyRow>()!;
            pageDep.PayloadJson = VersionedJson.From(parsed with { Url = "" }).Json;
            await db.SaveChangesAsync();
            await PipelineStore.ResealReportsDigestForTestAsync(db, analysisRunId, default);
        }

        string directOut = Path.Combine(data.DirectoryPath, "direct");
        string writeAsyncOut = await ExportAsync(data, id, "write-async");

        // Snapshot existing ephemeral merge db files in %TEMP% (should never gain any during single-run export).
        HashSet<string> tempBefore = Directory.GetFiles(Path.GetTempPath(), ".m-*.db")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        ReportManager.PageAnalysisExportSummary summary = await ReportManager.ExportPageAnalysisReportAsync(
            id,
            data.Store,
            directOut,
            ",",
            default,
            includePowerBiReport: true);

        HashSet<string> tempAfter = Directory.GetFiles(Path.GetTempPath(), ".m-*.db")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Empty(tempAfter.Except(tempBefore, StringComparer.OrdinalIgnoreCase));
        Assert.Empty(Directory.GetFiles(directOut, "*.db"));
        Assert.Empty(Directory.GetFiles(directOut, "*.sqlite"));

        Assert.Equal(1, summary.IncludedRuns);
        Assert.Equal(1, summary.ListedPages);
        Assert.Equal(0, summary.SupersededPages);
        Assert.True(summary.Dependencies > 0);
        Assert.NotNull(summary.ReportFilePath);
        Assert.True(System.IO.File.Exists(summary.ReportFilePath));

        foreach ((string file, _) in DependencyTables.Files)
        {
            if (file == DependencyTables.GroupsFile)
            {
                // WriteCompoundedAsync orders groups by SortOrder (Page first), matching Power BI SortByColumn.
                Assert.Equal(
                    DependencyTables.Groups.OrderBy(g => g.SortOrder).Select(g => g.DependencyGroup).ToList(),
                    Values(directOut, file, nameof(DependencyGroupRow.DependencyGroup)));
                continue;
            }

            Assert.Equal(
                await System.IO.File.ReadAllBytesAsync(Path.Combine(writeAsyncOut, file)),
                await System.IO.File.ReadAllBytesAsync(Path.Combine(directOut, file)));
        }

        // Verify the cleared Url was backfilled during single-run direct streaming.
        Assert.Contains(
            Values(directOut, DependencyTables.DependenciesFile, nameof(DependencyRow.Url)),
            u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A single-run legacy v1 snapshot whose PageDependencies rows are all Depth 1 with an empty ParentKey must still
    /// backfill ParentKey = PageKey during direct single-run export without emitting empty ParentKey values.
    /// </summary>
    [Fact]
    public async Task Single_run_legacy_depth1_only_empty_parent_key_backfills_directly()
    {
        using StoreCase data = new("page-export-single-legacy-d1");
        (Guid id, PhaseReply ticket) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home);
        Guid analysisRunId = Guid.Parse(ticket.AnalysisRunId);

        using (ScanContext db = data.Store.CreateContext(id))
        {
            string pdTable = DependencyReportRows.TableOf(DependencyTables.PageDependenciesFile);
            List<AnalysisReportRowEntry> rows = await db.AnalysisReportRows
                .Where(row => row.AnalysisRunId == analysisRunId && row.Kind == pdTable)
                .ToListAsync();
            foreach (AnalysisReportRowEntry entry in rows)
            {
                PageDependencyRow parsed = new VersionedJson(entry.PayloadJson).DeserializeValue<PageDependencyRow>()!;
                if (parsed.Depth > 1)
                {
                    db.AnalysisReportRows.Remove(entry);
                }
                else
                {
                    entry.PayloadJson = VersionedJson.From(parsed with { ParentKey = "" }).Json;
                }
            }

            await db.SaveChangesAsync();
            await PipelineStore.ResealReportsDigestForTestAsync(db, analysisRunId, default);
        }

        string directOut = Path.Combine(data.DirectoryPath, "direct-d1");
        await ReportManager.ExportPageAnalysisReportAsync(id, data.Store, directOut, ",", default);

        List<string> pages = Values(directOut, DependencyTables.PageDependenciesFile, nameof(PageDependencyRow.PageKey));
        List<string> parents = Values(directOut, DependencyTables.PageDependenciesFile, nameof(PageDependencyRow.ParentKey));
        Assert.NotEmpty(parents);
        Assert.Equal(pages, parents);
        Assert.Empty(Directory.GetFiles(directOut, "*.db"));
        Assert.Empty(Directory.GetFiles(directOut, "*.sqlite"));
    }

    /// <summary>
    /// CountSharedPageDependenciesAsync must extract the exact DependencyKey after the first '|' separator without
    /// dropping its first character or breaking when DependencyKey itself contains '|'.
    /// </summary>
    [Fact]
    public async Task CountSharedPageDependenciesAsync_uses_exact_dependency_key_after_separator()
    {
        using StoreCase data = new("page-export-shared-count-sql");
        (Guid id, PhaseReply ticket) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home);
        Guid analysisRunId = Guid.Parse(ticket.AnalysisRunId);

        using (ScanContext db = data.Store.CreateContext(id))
        {
            string pdTable = DependencyReportRows.TableOf(DependencyTables.PageDependenciesFile);
            List<AnalysisReportRowEntry> existing = await db.AnalysisReportRows
                .Where(row => row.AnalysisRunId == analysisRunId && row.Kind == pdTable)
                .ToListAsync();
            db.AnalysisReportRows.RemoveRange(existing);

            string payload = VersionedJson.From(new PageDependencyRow(id, "p", "d", 1, DependencyTypes.Page, "p")).Json;
            string[] syntheticKeys =
            [
                "file:contoso.sharepoint.com/p1.aspx|a_same_suffix",
                "file:contoso.sharepoint.com/p2.aspx|b_same_suffix",
                "file:contoso.sharepoint.com/p1.aspx|file:contoso.sharepoint.com/shared.js",
                "file:contoso.sharepoint.com/p2.aspx|file:contoso.sharepoint.com/shared.js",
                "file:contoso.sharepoint.com/p1.aspx|external:https://fonts.contoso-cdn.example/css?f=a|b",
                "file:contoso.sharepoint.com/p2.aspx|external:https://fonts.contoso-cdn.example/css?f=a|b",
            ];
            for (int i = 0; i < syntheticKeys.Length; i++)
            {
                db.AnalysisReportRows.Add(new AnalysisReportRowEntry
                {
                    AnalysisRunId = analysisRunId,
                    Kind = pdTable,
                    RowKey = syntheticKeys[i],
                    Ordinal = i,
                    PayloadJson = payload
                });
            }

            await db.SaveChangesAsync();
            int shared = await PipelineStore.CountSharedPageDependenciesAsync(db, analysisRunId, default);
            Assert.Equal(2, shared);
        }
    }

    // Runs the PageAnalysis export of an assessment into a new folder of the test case.
    private static async Task<string> ExportAsync(StoreCase data, Guid id, string name)
    {
        string folder = Path.Combine(data.DirectoryPath, name);
        Directory.CreateDirectory(folder);
        using ScanContext context = data.Store.CreateContext(id);
        await PnP.Scanning.Core.PageDependencies.Export.PageDependencyExport.WriteAsync(context, id, folder, Config, default);
        return folder;
    }

    // The published rows of one file, in key order, each as the line Read gives for it.
    private static List<string> Expected(IReadOnlyList<AnalysisReportRow> rows, string file, Type row)
    {
        List<string> lines = [];
        foreach (AnalysisReportRow published in DependencyReportRows.Of(rows, file)
                     .OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            object value = published.Payload.Value.Deserialize(row) ??
                           throw new InvalidOperationException($"A published row of {file} holds no row.");
            lines.Add(Line(Columns(row), name => Text(Property(row, name).GetValue(value))));
        }

        return lines;
    }

    // A value as the Classic export writes it: invariant culture, an enumeration by its name, a date as
    // MM/dd/yyyy HH:mm:ss, and nothing for a missing value.
    private static string Text(object? value) =>
        value switch
        {
            null => "",
            DateTime time => time.ToString("MM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
        };

    // The header of a file, and each row as "Column=value" pairs in the order of the header.
    private static (string[] Header, List<string> Lines) Read(string folder, string file)
    {
        using StreamReader reader = new(Path.Combine(folder, file));
        using CsvReader csv = new(reader, Config);
        Assert.True(csv.Read(), file);
        csv.ReadHeader();
        string[] header = csv.HeaderRecord ?? [];
        List<string> lines = [];
        while (csv.Read())
            lines.Add(Line(header, name => csv.GetField(name) ?? ""));

        return (header, lines);
    }

    // The values of one column of a file.
    private static List<string> Values(string folder, string file, string column)
    {
        using StreamReader reader = new(Path.Combine(folder, file));
        using CsvReader csv = new(reader, Config);
        Assert.True(csv.Read(), file);
        csv.ReadHeader();
        List<string> values = [];
        while (csv.Read())
            values.Add(csv.GetField(column) ?? "");

        return values;
    }

    private static string Line(IEnumerable<string> columns, Func<string, string> value) =>
        string.Join(" | ", columns.Select(name => name + "=" + value(name)));

    // The column names of a row record: its properties in declaration order.
    private static string[] Columns(Type row) =>
        row.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .OrderBy(property => property.MetadataToken)
            .Select(property => property.Name)
            .ToArray();

    private static PropertyInfo Property(Type row, string name) =>
        row.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) ??
        throw new InvalidOperationException($"{row.Name} has no column {name}.");
}
