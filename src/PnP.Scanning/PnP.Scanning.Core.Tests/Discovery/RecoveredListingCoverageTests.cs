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

        // Folder c (its scope and its two listings) and the denied site collection.
        counted.Locations.Should().Be(2);
        counted.Message.Should().StartWith("2 location(s) could not be listed completely in 1 site collection(s)");
        (await writer.ReadWebCoverageAsync(scan, Site, Web)).Should().Be("Partial");
        (await writer.FinalizeScanAsync(scan)).Should().Be(DiscoveryVerdict.Incomplete);
        IncompleteScopeCount(scan).Should().Be(2);
        // The codes behind the verdict are its ErrorCodes; the recovered listing's code is informational.
        Summary(scan).ErrorCodes.Split(';').Should()
            .Contain(new[] { threshold, "scope_denied", "surface_failed" })
            .And.NotContain(AssessmentWebDiscovery.RecoveredCode);
        Evidence(scan).GetProperty("informationalCodes").EnumerateArray().Select(code => code.GetString())
            .Should()
            .Contain(AssessmentWebDiscovery.RecoveredCode);
        Evidence(scan).GetProperty("incompleteSiteCollectionCount").GetInt32().Should().Be(1);
    }

    /// <summary>
    /// The identity lookup of a web's root folder reads metadata only: when it fails, the files of the folder are
    /// still listed, so it is no location, does not make the verdict Unknown, and its codes are informational, as are
    /// the codes of pages that have no list item.
    /// </summary>
    [Fact]
    public async Task A_failed_identity_lookup_and_pages_without_a_list_item_are_no_gap()
    {
        Guid scan = Guid.NewGuid();
        AssessmentDiscoveryWriter writer = new AssessmentDiscoveryWriter(database.CreateContext);
        ClassicPageDiscovery page = Row(scan, "page:outside", "Page", "File", "scope:root", "WebRootFiles", "Discovered",
            "list_association_absent;list_item_absent");
        page.AssessmentStatus = "Complete";
        await writer.WriteAsync(
            Selection(scan)
                .Concat(
                    new[]
                    {
                        Row(scan, "scope:root", "Scope", "Folder", "scope:web", "WebRootFiles", "Complete"),
                        Row(scan, "surface:identity", "Scope", "Surface", "scope:root",
                            IncompleteListingRules.FolderIdentityLookup, "Unknown", "surface_unknown"),
                        Row(scan, "gap:identity", "Gap", "Evidence", null, null, "Unknown",
                            "folder-identity:root:" + IncompleteListingRules.FolderIdentityUnavailableCode),
                        page,
                    })
                .ToArray());
        using ScanContext db = database.CreateContext();

        ReportManager.IncompleteListings counted = await ReportManager.CountIncompleteListingsAsync(db, scan);

        counted.Locations.Should().Be(0);
        counted.Message.Should().BeNull();
        (await writer.ReadWebCoverageAsync(scan, Site, Web)).Should().Be("Complete");
        (await writer.FinalizeScanAsync(scan)).Should().Be(DiscoveryVerdict.CompleteDeclaredSubset);
        IncompleteScopeCount(scan).Should().Be(0);
        Summary(scan).ErrorCodes.Should().BeNullOrEmpty();
        Evidence(scan).GetProperty("informationalCodes").EnumerateArray().Select(code => code.GetString())
            .Should()
            .BeEquivalentTo(
                IncompleteListingRules.FolderIdentityUnavailableCode,
                "list_association_absent",
                "list_item_absent",
                "surface_unknown");
        // The rows keep the status the lookup ended with.
        db.ClassicPageDiscoveries.Single(row => row.ScanId == scan && row.RecordKey == "surface:identity")
            .DiscoveryStatus.Should()
            .Be("Unknown");
    }

    /// <summary>
    /// One folder reached by two routes, from the web's root folder and from its library, is one location of one list,
    /// for the report warning and for the Summary alike.
    /// </summary>
    [Fact]
    public async Task One_folder_reached_by_two_routes_is_one_location()
    {
        Guid scan = Guid.NewGuid();
        Guid library = Guid.NewGuid();
        AssessmentDiscoveryWriter writer = new AssessmentDiscoveryWriter(database.CreateContext);
        ClassicPageDiscovery Folder(string key, string method, string url)
        {
            ClassicPageDiscovery folder = Row(scan, key, "Scope", "Folder", "scope:web", method, "Failed", "scope_failed");
            folder.Url = url;
            folder.ListId = library;
            return folder;
        }

        await writer.WriteAsync(
            Selection(scan)
                .Concat(
                    new[]
                    {
                        Folder("scope:big-from-root", "WebRootFiles", "/sites/recovered/Shared Documents/big"),
                        Folder("scope:big-from-list", "RawListLibraryFiles", "/sites/recovered/Shared%20Documents/big"),
                        Row(scan, "surface:big-files", "Scope", "Surface", "scope:big-from-list",
                            "DocumentLibraryFilesAuthority", "Failed", "surface_failed"),
                        Row(scan, "surface:big-folders", "Scope", "Surface", "scope:big-from-root",
                            "RecursiveFolderAuthority", "Failed", "surface_failed"),
                    })
                .ToArray());
        using ScanContext db = database.CreateContext();

        ReportManager.IncompleteListings counted = await ReportManager.CountIncompleteListingsAsync(db, scan);

        counted.Locations.Should().Be(1);
        counted.Lists.Should().Be(1);
        counted.Message.Should()
            .StartWith("1 location(s) could not be listed completely in 1 site collection(s) and 1 list(s)");
        (await writer.FinalizeScanAsync(scan)).Should().Be(DiscoveryVerdict.Incomplete);
        IncompleteScopeCount(scan).Should().Be(1);
        Evidence(scan).GetProperty("incompleteListCount").GetInt32().Should().Be(1);
    }

    /// <summary>Reads incompleteScopeCount from the Summary row of an assessment.</summary>
    private int IncompleteScopeCount(Guid scan) => Evidence(scan).GetProperty("incompleteScopeCount").GetInt32();

    /// <summary>Reads the Summary row of an assessment.</summary>
    private ClassicPageDiscovery Summary(Guid scan)
    {
        using ScanContext read = database.CreateContext();
        return read.ClassicPageDiscoveries.Single(row => row.ScanId == scan && row.RecordKey == "summary:coverage");
    }

    /// <summary>Reads the evidence of the Summary row of an assessment.</summary>
    private JsonElement Evidence(Guid scan)
    {
        using JsonDocument document = JsonDocument.Parse(Summary(scan).EvidenceJson);
        return document.RootElement.Clone();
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
