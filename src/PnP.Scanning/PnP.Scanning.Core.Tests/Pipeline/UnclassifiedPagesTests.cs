#nullable enable
using System.Text.Json;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.Storage;
using Xunit;

namespace PnP.Scanning.Core.Tests.Pipeline;

/// <summary>
/// A page the classifier cannot place due to missing or unparseable evidence (no page source read, unparseable page
/// source, or no list role read) is named with why in the analysis result of its web and counted by cause in the
/// warning of the report. A page declaring a parsed custom/unmapped handler stays Experience = Unknown in aspx.csv
/// without triggering warnings or marking its web unassessed.
/// </summary>
public class UnclassifiedPagesTests
{
    private static readonly Guid Assessment = Guid.Parse("44444444-4444-4444-4444-444444444444");

    /// <summary>The analysis result of a web names each page with missing/unparseable evidence and why.</summary>
    [Fact]
    public void The_result_of_a_web_names_the_page_and_its_missing_evidence()
    {
        string reason = UnclassifiedPages.Describe(
        [
            new UnclassifiedPages.Entry("/sites/a/Pages/unread.aspx", "HandlerUnavailable", null, "Failed"),
        ]);

        Assert.StartsWith("1 page(s) of this web could not be classified", reason, StringComparison.Ordinal);
        Assert.Contains(
            "'/sites/a/Pages/unread.aspx' has no page source read, so its page class is not known",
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
            new UnclassifiedPages.Entry("/sites/a/1.aspx", "HandlerUnavailable", null, "Failed"),
            new UnclassifiedPages.Entry("/sites/a/2.aspx", "RoleEvidenceIncomplete", "System.Web.UI.Page"),
            new UnclassifiedPages.Entry("/sites/a/3.aspx", "HandlerUnavailable", null, "Available"),
            new UnclassifiedPages.Entry("/sites/a/4.aspx", "HandlerUnavailable", null, "Failed"),
            new UnclassifiedPages.Entry("/sites/a/5.aspx", "RoleEvidenceIncomplete", "System.Web.UI.Page"),
        ]);

        Assert.StartsWith("5 page(s) of this web could not be classified", reason, StringComparison.Ordinal);
        Assert.Contains("'/sites/a/1.aspx' has no page source read", reason, StringComparison.Ordinal);
        Assert.Contains("'/sites/a/2.aspx' has no list role read", reason, StringComparison.Ordinal);
        Assert.Contains("'/sites/a/3.aspx' has page source whose page class could not be parsed", reason, StringComparison.Ordinal);
        Assert.DoesNotContain("4.aspx", reason, StringComparison.Ordinal);
        Assert.Contains("; and 2 more.", reason, StringComparison.Ordinal);
    }

    /// <summary>The report warns only for missing/unparseable evidence and ignores parsed unmapped handlers.</summary>
    [Fact]
    public void The_report_warning_counts_the_pages_by_cause()
    {
        UnclassifiedPages.Counts none = new();
        none.Add(null);
        none.Add("UnmappedHandler", "Available");
        Assert.Equal(0, none.Total);
        Assert.Null(none.Warning);

        UnclassifiedPages.Counts counts = new();
        counts.Add("UnmappedHandler", "Available");
        counts.Add(null);
        counts.Add("HandlerUnavailable", "Failed");
        counts.Add("HandlerUnavailable", "Available");
        counts.Add("RoleEvidenceIncomplete", "Available");

        Assert.Equal(3, counts.Total);
        Assert.Equal(1, counts.NoSource);
        Assert.Equal(1, counts.UnparseableSource);
        Assert.Equal(1, counts.NoRole);
        Assert.StartsWith("3 page(s) could not be classified", counts.Warning, StringComparison.Ordinal);
        Assert.Contains(
            "1 have no page source read, 1 have page source whose page class could not be parsed, 1 have no list role read",
            counts.Warning,
            StringComparison.Ordinal);
        Assert.Contains("item not assessed in the Issues column", counts.Warning, StringComparison.Ordinal);

        UnclassifiedPages.Counts roleOnly = new();
        roleOnly.Add("RoleEvidenceIncomplete", "Available");
        Assert.DoesNotContain("page source", roleOnly.Warning, StringComparison.Ordinal);
        Assert.Contains("1 have no list role read", roleOnly.Warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// The report counts only files whose source or list role could not be determined. A parsed unmapped custom page
    /// class stays Experience = Unknown in aspx.csv without warning or marking the web unassessed.
    /// </summary>
    [Theory]
    [InlineData("custom.aspx", "Contoso.Gone.Page", false, false, false, null)]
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

    /// <summary>
    /// A parsed custom/unmapped handler keeps Experience = Unknown and sets ImpactStatus = Excluded (ImpactedBy = null,
    /// Reason = UnmappedHandler) while IsUnclassified returns false so it neither warns on report nor marks its web
    /// unassessed. Genuine missing-evidence reasons remain ImpactStatus = Unknown and IsUnclassified = true.
    /// </summary>
    [Fact]
    public void Parsed_unmapped_handler_keeps_unknown_experience_without_warning_or_unassessed_issue()
    {
        AspxPageClassification classification = AspxPageClassifier.Classify(
            "Contoso.Gone.Page",
            101,
            listView: false,
            listForm: false,
            catalog: false);

        Assert.Equal("Unknown", classification.Experience);
        Assert.Equal("Excluded", classification.ImpactStatus);
        Assert.Null(classification.ImpactedBy);
        Assert.Equal("UnmappedHandler", classification.Reason);
        Assert.False(UnclassifiedPages.IsUnclassified(classification));

        AspxPageClassification missingSource = AspxPageClassifier.Classify(null, 101, false, false, false);
        Assert.Equal("Unknown", missingSource.ImpactStatus);
        Assert.Equal("HandlerUnavailable", missingSource.Reason);
        Assert.True(UnclassifiedPages.IsUnclassified(missingSource));

        AspxPageClassification missingRole = AspxPageClassifier.Classify(
            "Microsoft.SharePoint.WebPartPages.WebPartPage",
            101,
            listView: null,
            listForm: null,
            catalog: null);
        Assert.Equal("Unknown", missingRole.ImpactStatus);
        Assert.Equal("RoleEvidenceIncomplete", missingRole.Reason);
        Assert.True(UnclassifiedPages.IsUnclassified(missingRole));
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
