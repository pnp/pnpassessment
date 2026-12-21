#nullable enable
using System.Text.Json;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.Storage;
using Xunit;

namespace PnP.Scanning.Core.Tests.Pipeline;

/// <summary>
/// A page the classifier cannot place (a page class the assessment does not know, no page source read, no list role
/// read) is named with why: in the analysis result of its web, and counted by cause in the warning of the report.
/// </summary>
public class UnclassifiedPagesTests
{
    private static readonly Guid Assessment = Guid.Parse("44444444-4444-4444-4444-444444444444");

    /// <summary>The analysis result of a web names the page, its page class and what that means for the report.</summary>
    [Fact]
    public void The_result_of_a_web_names_the_page_and_its_page_class()
    {
        string reason = UnclassifiedPages.Describe(
        [
            new UnclassifiedPages.Entry("/sites/a/Pages/custom.aspx", "UnmappedHandler", "Contoso.Gone.Page"),
        ]);

        Assert.StartsWith("1 page(s) of this web could not be classified", reason, StringComparison.Ordinal);
        Assert.Contains(
            "'/sites/a/Pages/custom.aspx' declares the page class 'Contoso.Gone.Page', which the assessment does not know",
            reason,
            StringComparison.Ordinal);
        Assert.Contains("cannot say whether the retirement of classic pages affects them", reason, StringComparison.Ordinal);
        Assert.Contains("aspx.csv lists them", reason, StringComparison.Ordinal);
    }

    /// <summary>Each cause has its words; the first three pages are named and the others counted.</summary>
    [Fact]
    public void The_result_of_a_web_names_three_pages_and_counts_the_others()
    {
        string reason = UnclassifiedPages.Describe(
        [
            new UnclassifiedPages.Entry("/sites/a/1.aspx", "HandlerUnavailable", null),
            new UnclassifiedPages.Entry("/sites/a/2.aspx", "RoleEvidenceIncomplete", "System.Web.UI.Page"),
            new UnclassifiedPages.Entry("/sites/a/3.aspx", "UnmappedHandler", null),
            new UnclassifiedPages.Entry("/sites/a/4.aspx", "UnmappedHandler", "Contoso.Page"),
            new UnclassifiedPages.Entry("/sites/a/5.aspx", "UnmappedHandler", "Contoso.Page"),
        ]);

        Assert.StartsWith("5 page(s) of this web could not be classified", reason, StringComparison.Ordinal);
        Assert.Contains("'/sites/a/1.aspx' has no page source read", reason, StringComparison.Ordinal);
        Assert.Contains("'/sites/a/2.aspx' has no list role read", reason, StringComparison.Ordinal);
        Assert.Contains(
            "'/sites/a/3.aspx' declares a page class the assessment does not know",
            reason,
            StringComparison.Ordinal);
        Assert.DoesNotContain("4.aspx", reason, StringComparison.Ordinal);
        Assert.Contains("; and 2 more.", reason, StringComparison.Ordinal);
    }

    /// <summary>The report warns only when there is such a page, and counts them by cause.</summary>
    [Fact]
    public void The_report_warning_counts_the_pages_by_cause()
    {
        UnclassifiedPages.Counts none = new();
        none.Add(null);
        Assert.Equal(0, none.Total);
        Assert.Null(none.Warning);

        UnclassifiedPages.Counts counts = new();
        foreach (string? reason in new[]
                 {
                     "UnmappedHandler", null, "HandlerUnavailable", "RoleEvidenceIncomplete", "UnmappedHandler",
                 })
            counts.Add(reason);

        Assert.Equal(4, counts.Total);
        Assert.Equal(2, counts.UnknownClass);
        Assert.Equal(1, counts.NoSource);
        Assert.Equal(1, counts.NoRole);
        Assert.StartsWith("4 page(s) could not be classified", counts.Warning, StringComparison.Ordinal);
        Assert.Contains(
            "2 declare a page class the assessment does not know, 1 have no page source read, 1 have no list role read",
            counts.Warning,
            StringComparison.Ordinal);
        Assert.Contains("item not assessed in the Issues column", counts.Warning, StringComparison.Ordinal);

        UnclassifiedPages.Counts one = new();
        one.Add("UnmappedHandler");
        Assert.DoesNotContain("page source", one.Warning, StringComparison.Ordinal);
        Assert.DoesNotContain("list role read", one.Warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// The report counts the files the analysis of their web cannot place: an .aspx file whose page class is unknown,
    /// or whose list role was not read. A known page class, a list view or form, a catalog file and a file that is not
    /// .aspx are placed.
    /// </summary>
    [Theory]
    [InlineData("custom.aspx", "Contoso.Gone.Page", false, false, false, "UnmappedHandler")]
    [InlineData("page.aspx", "Microsoft.SharePoint.WebPartPages.WebPartPage", false, false, false, null)]
    [InlineData("view.aspx", "Contoso.Gone.Page", false, true, false, null)]
    [InlineData("catalog.aspx", "Contoso.Gone.Page", true, false, false, null)]
    [InlineData("roles.aspx", "Microsoft.SharePoint.WebPartPages.WebPartPage", null, null, null, "RoleEvidenceIncomplete")]
    [InlineData("custom.txt", "Contoso.Gone.Page", false, false, false, null)]
    public void The_report_counts_what_the_classifier_cannot_place(
        string name,
        string handler,
        bool? catalog,
        bool? view,
        bool? form,
        string? expected)
    {
        SPFile file = File(name);
        file.AspxEvidenceJson = JsonSerializer.Serialize(
            new AspxPageEvidence(
                "Available",
                null,
                handler,
                "Declared",
                null,
                null,
                null,
                catalog,
                view,
                form,
                "Complete",
                DateTime.UnixEpoch));

        Assert.Equal(expected, ClassicReportCsvProjection.UnclassifiedReason(file));
        Assert.Equal(handler, UnclassifiedPages.Handler(file.AspxEvidenceJson));
    }

    /// <summary>An .aspx file without any stored source evidence has no page class: it cannot be placed.</summary>
    [Fact]
    public void A_page_without_source_evidence_cannot_be_placed()
    {
        SPFile file = File("unread.aspx");

        Assert.Equal("HandlerUnavailable", ClassicReportCsvProjection.UnclassifiedReason(file));
        Assert.Null(UnclassifiedPages.Handler(file.AspxEvidenceJson));
    }

    /// <summary>
    /// M7: Acquired source that failed directive parsing is described as unparseable source rather than "no page source read".
    /// </summary>
    [Fact]
    public void Acquired_but_unparseable_source_is_distinguished_from_unread_source()
    {
        SPFile unparseable = File("corrupt.aspx");
        unparseable.AspxEvidenceJson = JsonSerializer.Serialize(
            new AspxPageEvidence(
                "Available",
                "abc",
                null,
                "Unresolved",
                null,
                "MalformedPageDirective",
                null,
                false,
                false,
                false,
                "Complete",
                DateTime.UnixEpoch));

        string? reason = ClassicReportCsvProjection.UnclassifiedReason(unparseable, out string? sourceState);
        Assert.Equal("HandlerUnavailable", reason);
        Assert.Equal("Available", sourceState);

        UnclassifiedPages.Counts counts = new();
        counts.Add(reason, sourceState);
        counts.Add("HandlerUnavailable", "Failed");
        Assert.Equal(2, counts.Total);
        Assert.Equal(1, counts.UnparseableSource);
        Assert.Equal(1, counts.NoSource);
        Assert.Contains("1 have page source whose page class could not be parsed", counts.Warning, StringComparison.Ordinal);
        Assert.Contains("1 have no page source read", counts.Warning, StringComparison.Ordinal);

        string described = UnclassifiedPages.Describe(
        [
            new UnclassifiedPages.Entry("/sites/a/Pages/corrupt.aspx", "HandlerUnavailable", null, "Available"),
        ]);
        Assert.Contains("whose page class could not be parsed", described, StringComparison.Ordinal);
        Assert.DoesNotContain("has no page source read", described, StringComparison.Ordinal);
    }

    /// <summary>
    /// M8: Report unclassified-page counting uses the exact same ServerRelativeUrl .aspx predicate as PhysicalFileAnalysisRules.
    /// </summary>
    [Fact]
    public void Report_counter_matches_analyzer_when_filename_and_path_disagree()
    {
        SPFile missingPath = File("page.aspx");
        missingPath.ServerRelativeUrl = null;
        Assert.Null(ClassicReportCsvProjection.UnclassifiedReason(missingPath));

        SPFile nonAspxPath = File("page.aspx");
        nonAspxPath.ServerRelativeUrl = "/sites/a/Pages/page.txt";
        Assert.Null(ClassicReportCsvProjection.UnclassifiedReason(nonAspxPath));

        SPFile aspxPath = File("renamed-no-ext");
        aspxPath.ServerRelativeUrl = "/sites/a/Pages/actual.aspx";
        Assert.Equal("HandlerUnavailable", ClassicReportCsvProjection.UnclassifiedReason(aspxPath));
    }

    private static SPFile File(string name) =>
        new()
        {
            ScanId = Assessment,
            SiteCollectionId = Guid.Parse("55555555-5555-5555-5555-555555555555"),
            FileUniqueId = Guid.NewGuid(),
            SiteUrl = "https://contoso.invalid/sites/a",
            WebUrl = "/",
            ServerRelativeUrl = "/sites/a/Pages/" + name,
            FileName = name,
            FileReadState = "Complete",
            CoverageState = "Observed",
            FirstObservedAtUtc = DateTime.UnixEpoch,
            ObservedAtUtc = DateTime.UnixEpoch,
        };
}
