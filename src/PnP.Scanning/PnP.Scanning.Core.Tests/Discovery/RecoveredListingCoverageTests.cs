using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Collection.Discovery;
using FluentAssertions;
using PnP.Scanning.Core.Discovery;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Tests.Fixtures;
using System.Text.Json;
using Xunit;

namespace PnP.Scanning.Core.Tests.Discovery;

/// <summary>
/// A Recovered row counts as success wherever Complete, Empty and PolicyExcluded do; a real gap beside it is still
/// counted and still changes the verdict.
/// </summary>
[Trait("Category", "ClassicDiscoveryIntegration")]
public sealed class RecoveredListingCoverageTests : IClassFixture<ScanContextFixture>
{
    private const string Site = "https://contoso.sharepoint.com/sites/recovered";
    private const string Web = "/";
    private readonly ScanContextFixture database;

    public RecoveredListingCoverageTests(ScanContextFixture database) => this.database = database;

    /// <summary>A recovered first listing and its recovered page leave no warning, a complete web and a complete verdict.</summary>
    [Fact]
    public async Task Recovered_first_listing_is_no_gap()
    {
        Guid scan = Guid.NewGuid();
        AssessmentDiscoveryWriter writer = new AssessmentDiscoveryWriter(database.CreateContext);
        await writer.WriteAsync(Selection(scan).Concat(RecoveredListing(scan, "a")).ToArray());
        using ScanContext db = database.CreateContext();

        ReportManager.IncompleteListings counted = await ReportManager.CountIncompleteListingsAsync(db, scan);

        counted.Locations.Should().Be(0);
        counted.Message.Should().BeNull();
        (await writer.ReadWebCoverageAsync(scan, Site, Web)).Should().Be("Complete");
        (await writer.FinalizeScanAsync(scan)).Should().Be(DiscoveryVerdict.CompleteDeclaredSubset);
        IncompleteScopeCount(scan).Should().Be(0);
    }

    /// <summary>
    /// Beside a recovered listing, a listing whose second listing failed too (the list view threshold) and a denied site
    /// collection are counted by the warning, leave the web partial and make the verdict Incomplete.
    /// </summary>
    [Fact]
    public async Task Threshold_failures_and_denied_site_collections_are_still_gaps_beside_a_recovered_listing()
    {
        Guid scan = Guid.NewGuid();
        const string threshold = "-2147024860, Microsoft.SharePoint.SPQueryThrottledException";
        AssessmentDiscoveryWriter writer = new AssessmentDiscoveryWriter(database.CreateContext);
        await writer.WriteAsync(
            Selection(scan)
                .Concat(RecoveredListing(scan, "a"))
                .Concat(
                    new[]
                    {
                        Row(scan, "scope:c", "Scope", "Folder", "scope:web", "Folder", "Failed"),
                        Row(scan, "surface:first-c", "Scope", "Surface", "scope:c", "DocumentLibraryFilesAuthority",
                            "Failed", "surface_failed"),
                        Row(scan, "surface:second-c", "Scope", "Surface", "scope:c",
                            IncompleteListingRules.SecondFileListing, "Failed", "surface_failed"),
                        Row(scan, "pagination:first-c", "Pagination", "RequestPage", "scope:files:c", "GET", "Failed",
                            threshold),
                        Row(scan, "scope:site-denied", "Scope", "SiteCollection", "assessment:site-selection",
                            "SiteCollection", "Denied", "scope_denied"),
                    })
                .ToArray());
        using ScanContext db = database.CreateContext();

        ReportManager.IncompleteListings counted = await ReportManager.CountIncompleteListingsAsync(db, scan);

        counted.Locations.Should().Be(4);
        counted.Message.Should().StartWith("4 location(s) could not be listed completely");
        (await writer.ReadWebCoverageAsync(scan, Site, Web)).Should().Be("Partial");
        (await writer.FinalizeScanAsync(scan)).Should().Be(DiscoveryVerdict.Incomplete);
        IncompleteScopeCount(scan).Should().Be(4);
    }

    /// <summary>Reads incompleteScopeCount from the Summary row of an assessment.</summary>
    private int IncompleteScopeCount(Guid scan)
    {
        using ScanContext read = database.CreateContext();
        string evidence = read.ClassicPageDiscoveries
            .Single(row => row.ScanId == scan && row.RecordKey == "summary:coverage")
            .EvidenceJson;
        using JsonDocument document = JsonDocument.Parse(evidence);
        return document.RootElement.GetProperty("incompleteScopeCount").GetInt32();
    }

    /// <summary>Declares the selected sites, as an assessment of a site list does.</summary>
    private static IEnumerable<ClassicPageDiscovery> Selection(Guid scan) =>
        new[]
        {
            Row(scan, "assessment:site-selection", "Scope", "SiteSelection", null, "SiteList", "Complete"),
            Row(scan, "scope:web", "Scope", "Web", "assessment:site-selection", "Web", "Complete"),
        };

    /// <summary>A folder whose first listing failed and whose second listing completed, as discovery writes it.</summary>
    private static IEnumerable<ClassicPageDiscovery> RecoveredListing(Guid scan, string folder) =>
        new[]
        {
            Row(scan, "scope:" + folder, "Scope", "Folder", "scope:web", "Folder", "Complete"),
            Row(scan, "surface:first-" + folder, "Scope", "Surface", "scope:" + folder,
                "DocumentLibraryFilesAuthority", AssessmentWebDiscovery.RecoveredStatus,
                AssessmentWebDiscovery.RecoveredCode),
            Row(scan, "surface:second-" + folder, "Scope", "Surface", "scope:" + folder,
                IncompleteListingRules.SecondFileListing, "Complete"),
            Row(scan, "pagination:first-" + folder, "Pagination", "RequestPage", "scope:files:" + folder, "GET",
                AssessmentWebDiscovery.RecoveredStatus, "-2146232832, Microsoft.SharePoint.SPException"),
        };

    /// <summary>Builds one stored discovery row of the test web.</summary>
    private static ClassicPageDiscovery Row(
        Guid scan,
        string key,
        string rowType,
        string scopeType,
        string parent,
        string method,
        string status,
        string errorCodes = null) =>
        new ClassicPageDiscovery
        {
            ScanId = scan,
            SiteUrl = Site,
            WebUrl = Web,
            RecordKey = key,
            RowType = rowType,
            ScopeType = scopeType,
            ParentScopeKey = parent,
            ObservationMethod = method,
            DiscoveryStatus = status,
            ErrorCodes = errorCodes,
            ObservedAtUtc = new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc),
        };
}
