#nullable enable
using System.CommandLine;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.ClassicPages;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Pipeline.Orchestration;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;
using PnP.Scanning.Core.Tests.Pipeline;
using Xunit;
using static PnP.Scanning.Core.Tests.PageDependencies.PageAnalysisSamples;
using static PnP.Scanning.Core.Tests.PageDependencies.SharePointFake;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>
/// Proves page analysis behind the existing start command: <c>--classicinclude PageAnalysis --pagesfile</c> starts a
/// page analysis run, collection and then analysis, through the real CLI and RPC service, the command line keeps page
/// analysis alone with its page list, a Classic assessment that names no components does not include it, and the page
/// list path stays local.
/// </summary>
[Collection("Native pipeline CLI")]
[Trait("Category", "Pipeline")]
public sealed class PageAnalysisStartTests
{
    /// <summary>
    /// The start command with PageAnalysis and a page list collects the listed pages and analyzes them: a sealed
    /// snapshot, an analysis that published its rows, a Classic assessment, the page list path kept as a setting, and
    /// no Classic Pages reads and no other online service.
    /// </summary>
    [Fact]
    public async Task Start_with_PageAnalysis_collects_and_analyzes_the_listed_pages()
    {
        using StoreCase data = new("page-analysis-cli");
        SharePointFake sharePoint = Site();
        ClassicContentFixture classic = new() { IncludePhysicalFacts = true };
        await using NativePipelineHost host = await NativePipelineHost.StartAsync(
            data.Store,
            ClassicPageModule.Registry(classic.OpenAsync)
                .Including(PageAnalysisModule.Registry((_, _) => Task.FromResult<ISharePointReads>(sharePoint))),
            new());
        string pagesFile = PagesFile(data, Home, NewsHome);

        (int ExitCode, PhaseReply? Ticket, string Output, string Error) result =
            await host.InvokeAsync(PageAnalysis("--pagesfile", pagesFile));

        Assert.Equal(0, result.ExitCode);
        await StoreCase.WaitUntilAsync(() => Task.FromResult(data.Store.AssessmentsOnDisk().Any()));
        Guid id = Assert.Single(data.Store.AssessmentsOnDisk());
        Assert.Equal(ScanStatus.Finished, await host.Coordinator!.WaitForCompletionAsync(id));
        Assert.Equal(0, host.Counter.Calls);
        Assert.Empty(classic.Calls);
        Assert.Equal(1, sharePoint.Reads["Page|" + Home]);
        Assert.Equal(1, sharePoint.Reads["Page|" + NewsHome]);

        using ScanContext db = data.Store.CreateContext(id, readOnly: true);
        Assert.Equal(Mode.Classic.ToString(), (await db.Scans.SingleAsync()).CLIMode);
        Assert.True((await db.SourceSnapshots.SingleAsync()).IsSealed);
        List<PhaseRunRow> runs = await db.PhaseRuns.ToListAsync();
        Assert.Equal(3, runs.Count);
        Assert.All(runs, run => Assert.Equal(PageAnalysisModule.Key, run.ModuleKey));
        Assert.Equal(PageAnalysisModule.RuleVersion, Assert.Single(runs, run => run.ParentRunId == null).RuleVersion);
        Assert.True(await db.AnalysisReportRows.AnyAsync());
        Assert.Equal(sharePoint.Reads.Count + 1, await db.SourceObservations.CountAsync());
        List<Property> settings = await db.Properties.ToListAsync();
        Assert.Contains(settings, setting => setting.Name == PageAnalysisModule.Component && setting.Value == true.ToString());
        Assert.Contains(
            settings,
            setting => setting.Name == PageAnalysisModule.PagesFileProperty && setting.Value == new FileInfo(pagesFile).FullName);
        Assert.DoesNotContain(settings, setting => setting.Name == ClassicComponent.Pages.ToString());

        // The path is kept for a restart, and properties.csv leaves it out.
        List<Property> exported = await ReportManager.ExportedProperties(db, id).ToListAsync();
        Assert.Contains(exported, setting => setting.Name == PageAnalysisModule.Component);
        Assert.DoesNotContain(
            exported,
            setting => setting.Name == PageAnalysisModule.PagesFileProperty ||
                       (setting.Value ?? "").Contains(data.DirectoryPath, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// PageAnalysis and the page list go together; PageAnalysis runs alone, without a sites list and without the
    /// page-scan options; the page list must exist; and PageAnalysis and the page list are Classic options.
    /// </summary>
    [Fact]
    public async Task The_command_line_keeps_page_analysis_alone_with_its_page_list()
    {
        using StoreCase data = new("page-analysis-command-line");
        await using NativePipelineHost host = await NativePipelineHost.StartAsync(data.Store, new(), new());
        string pagesFile = PagesFile(data, Home);

        Assert.Empty(host.Parser.Parse(PageAnalysis("--pagesfile", pagesFile)).Errors);
        string[][] rejected =
        [
            PageAnalysis(),
            Arguments("Classic", "Pages", "--pagesfile", pagesFile),
            Arguments("Classic", "PageAnalysis Pages", "--pagesfile", pagesFile),
            PageAnalysis("--pagesfile", pagesFile, "--siteslist", SiteUrl),
            PageAnalysis("--pagesfile", pagesFile, "--homepageonly"),
            PageAnalysis("--pagesfile", pagesFile, "--skipusageinformation"),
            PageAnalysis("--pagesfile", pagesFile + ".missing"),
            Arguments("InfoPath", null, "--pagesfile", pagesFile),
            Arguments("InfoPath", "PageAnalysis"),
            Arguments("InfoPath", "PageAnalysis", "--pagesfile", pagesFile),
        ];
        foreach (string[] arguments in rejected)
            Assert.NotEmpty(host.Parser.Parse(arguments).Errors);

        // Outside Classic mode, PageAnalysis is refused, not left out.
        Assert.Contains(
            host.Parser.Parse(Arguments("InfoPath", "PageAnalysis")).Errors,
            error => error.Message == "PageAnalysis can only be used with --mode classic.");
    }

    /// <summary>The help of the start command says that page analysis and its page list are a preview.</summary>
    [Fact]
    public async Task The_help_says_page_analysis_is_a_preview()
    {
        using StoreCase data = new("page-analysis-help");
        await using NativePipelineHost host = await NativePipelineHost.StartAsync(data.Store, new(), new());

        Command start = host.Parser.Parse(new[] { "start" }).CommandResult.Command;
        Option pagesFile = start.Options.Single(option => option.HasAlias("--pagesfile"));
        Option include = start.Options.Single(option => option.HasAlias("--classicinclude"));

        Assert.StartsWith("Preview. ", pagesFile.Description);
        Assert.Contains("Page dependencies (preview) tab", pagesFile.Description);
        Assert.Contains("PageAnalysis (preview)", include.Description);
    }

    /// <summary>A Classic assessment that names no components runs every component but PageAnalysis.</summary>
    [Fact]
    public void A_classic_assessment_without_components_does_not_include_page_analysis()
    {
        List<ClassicComponent> defaults = Enum.GetValues<ClassicComponent>()
            .Where(component => AssessmentAvailability.IsInDefaultSet(component))
            .ToList();

        Assert.DoesNotContain(ClassicComponent.PageAnalysis, defaults);
        Assert.DoesNotContain(ClassicComponent.Workflow, defaults);
        Assert.Contains(ClassicComponent.Pages, defaults);
        Assert.False(AssessmentAvailability.IsRetired(ClassicComponent.PageAnalysis));
    }

    /// <summary>
    /// The start request of page analysis is the one the module handles and checks; a Classic Pages request is not.
    /// </summary>
    [Fact]
    public void The_start_request_names_the_component_and_the_page_list()
    {
        using StoreCase data = new("page-analysis-request");
        string pagesFile = PagesFile(data, Home);
        StartRequest request = new()
        {
            Mode = Mode.Classic.ToString(),
            Tenant = Host,
            Environment = "Production",
            AuthMode = "Application",
            ApplicationId = ClassicContentFixture.App,
            Threads = 2,
        };
        PageAnalysisModule.AddProperties(request, pagesFile);

        Assert.True(PageAnalysisModule.Handles(request));
        Assert.Equal(pagesFile, PageAnalysisModule.PagesFile(request));
        PageAnalysisModule.ValidateOptions(request);
        Assert.False(ClassicPageModule.Handles(request));
    }

    /// <summary>The path of the page list file is a setting that is not sent.</summary>
    [Fact]
    public void The_page_list_path_is_not_sent()
    {
        Dictionary<string, string> sent = new();
        TelemetryManager.AddStoredSetting(sent, PageAnalysisModule.PagesFileProperty, @"C:\assessment\pages.txt");
        TelemetryManager.AddStoredSetting(sent, PageAnalysisModule.Component, "True");

        Assert.Equal(new[] { PageAnalysisModule.Component }, sent.Keys);
    }

    private static string[] PageAnalysis(params string[] more) => Arguments("Classic", "PageAnalysis", more);

    private static string[] Arguments(string mode, string? component, params string[] more)
    {
        List<string> arguments = ["start", "--mode", mode];
        if (component is not null)
        {
            arguments.Add("--classicinclude");
            arguments.AddRange(component.Split(' '));
        }

        arguments.AddRange(
        [
            "--tenant",
            Host,
            "--tenantid",
            ClassicContentFixture.SiteCollectionId.ToString(),
            "--applicationid",
            ClassicContentFixture.App,
            "--authmode",
            "application",
            "--certpath",
            "My|CurrentUser|SYNTHETIC",
            "--threads",
            "2",
        ]);
        arguments.AddRange(more);
        return arguments.ToArray();
    }

    private static string PagesFile(StoreCase data, params string[] paths)
    {
        string file = Path.Combine(data.DirectoryPath, "pages.txt");
        File.WriteAllLines(file, new[] { "# listed pages" }.Concat(paths.Select(Url)));
        return file;
    }
}
