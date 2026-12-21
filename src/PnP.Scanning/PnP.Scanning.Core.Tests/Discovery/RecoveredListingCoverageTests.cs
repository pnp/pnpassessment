using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Collection.Discovery;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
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
                        Folder("scope:big-from-root", "WebRootFiles", "/sites/recovered/Shared%20Documents/big"),
                        Folder("scope:big-from-list", "RawListLibraryFiles", "/sites/recovered/Shared Documents/big"),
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

    /// <summary>
    /// M2: A full 1.17.1-shaped row set (Scope + Surface + failed Pagination + failed Reference for an expected User
    /// Information List refusal, plus failed Surface + failed Pagination + completed second listing for an ownerless
    /// folder) produces a Complete Summary verdict with zero incomplete locations rather than Incomplete/0.
    /// </summary>
    [Fact]
    public async Task Legacy_1171_expected_refusal_and_recovered_listing_receipts_give_complete_summary()
    {
        Guid scan = Guid.NewGuid();
        Guid userInfoListId = Guid.NewGuid();
        AssessmentDiscoveryWriter writer = new AssessmentDiscoveryWriter(database.CreateContext);

        ClassicPageDiscovery formsScope = Row(scan, "scope:uil-forms", "Scope", "Folder", "scope:web", "ListFormBackingFiles", "Failed", "scope_failed");
        formsScope.ListId = userInfoListId;
        ClassicPageDiscovery formsSurface = Row(scan, "surface:uil-forms", "Scope", "Surface", "scope:uil-forms", "AllListFormsAuthority", "Failed", "surface_failed");
        formsSurface.EvidenceJson = "{\"surfaceId\":\"forms:uil-forms\",\"applicabilityRuleId\":\"sharepoint-user-information-list-forms-http-400\"}";
        ClassicPageDiscovery formsPage = Row(scan, "pagination:uil-forms", "Pagination", "RequestPage", "scope:forms:uil-forms", "GET", "Failed", "http_400");
        ClassicPageDiscovery formsRef = Row(scan, "reference:uil-forms", "Reference", "ListForm", null, "SharePoint REST List.Forms", "Failed", "system_list_forms_http_400_reference_unknown");
        formsRef.ListId = userInfoListId;

        ClassicPageDiscovery ownerlessScope = Row(scan, "scope:ownerless", "Scope", "Folder", "scope:web", "WebRootFiles", "Complete");
        ClassicPageDiscovery firstSurface = Row(scan, "surface:ownerless-first", "Scope", "Surface", "scope:ownerless", "DocumentLibraryFilesAuthority", "Failed", "surface_failed");
        firstSurface.EvidenceJson = "{\"surfaceId\":\"files:ownerless\",\"applicabilityRuleId\":null}";
        ClassicPageDiscovery firstPage = Row(scan, "pagination:ownerless-first", "Pagination", "RequestPage", "scope:files:ownerless", "GET", "Failed", "-2146232832, Microsoft.SharePoint.SPException");
        ClassicPageDiscovery secondSurface = Row(scan, "surface:ownerless-second", "Scope", "Surface", "scope:ownerless", IncompleteListingRules.SecondFileListing, "Complete");

        await writer.WriteAsync(
            Selection(scan)
                .Concat(new[]
                {
                    formsScope, formsSurface, formsPage, formsRef,
                    ownerlessScope, firstSurface, firstPage, secondSurface,
                })
                .ToArray());
        using ScanContext db = database.CreateContext();

        ReportManager.IncompleteListings counted = await ReportManager.CountIncompleteListingsAsync(db, scan);

        counted.Locations.Should().Be(0);
        counted.Message.Should().BeNull();
        (await writer.FinalizeScanAsync(scan)).Should().Be(DiscoveryVerdict.CompleteDeclaredSubset);
        IncompleteScopeCount(scan).Should().Be(0);
        Summary(scan).ErrorCodes.Should().BeNullOrEmpty();
    }

    /// <summary>
    /// M3: A throttled listing that a subsequent listing recovered does not increment the throttled-request warning
    /// count or mark FileInventory as Partial.
    /// </summary>
    [Fact]
    public async Task Recovered_throttled_request_does_not_inflate_throttled_count_or_inventory_status()
    {
        Guid scan = Guid.NewGuid();
        AssessmentDiscoveryWriter writer = new AssessmentDiscoveryWriter(database.CreateContext);
        await writer.WriteAsync(
            Selection(scan)
                .Concat(new[]
                {
                    Row(scan, "scope:folder", "Scope", "Folder", "scope:web", "Folder", "Complete"),
                    Row(scan, "surface:first", "Scope", "Surface", "scope:folder", "DocumentLibraryFilesAuthority",
                        AssessmentWebDiscovery.RecoveredStatus, AssessmentWebDiscovery.RecoveredCode),
                    Row(scan, "surface:second", "Scope", "Surface", "scope:folder", IncompleteListingRules.SecondFileListing,
                        "Complete"),
                    Row(scan, "pagination:first", "Pagination", "RequestPage", "scope:files:folder", "GET",
                        AssessmentWebDiscovery.RecoveredStatus, "json_throttle_attempts_exhausted"),
                })
                .ToArray());
        using ScanContext db = database.CreateContext();

        ReportManager.IncompleteListings counted = await ReportManager.CountIncompleteListingsAsync(db, scan);
        counted.Locations.Should().Be(0);
        counted.ThrottledRequests.Should().Be(0);

        DiscoveryEvidence[] recoveredEvidence =
        [
            new DiscoveryEvidence
            {
                SiteUrl = Site,
                WebUrl = Web,
                RecordKey = "scope:folder",
                RowType = DiscoveryRowType.Scope,
                ScopeType = "Folder",
                DiscoveryStatus = "Complete",
            },
            new DiscoveryEvidence
            {
                SiteUrl = Site,
                WebUrl = Web,
                RecordKey = "surface:first",
                ParentScopeKey = "scope:folder",
                RowType = DiscoveryRowType.Scope,
                ScopeType = "Surface",
                ObservationMethod = "DocumentLibraryFilesAuthority",
                DiscoveryStatus = AssessmentWebDiscovery.RecoveredStatus,
            },
            new DiscoveryEvidence
            {
                SiteUrl = Site,
                WebUrl = Web,
                RecordKey = "pagination:first",
                RowType = DiscoveryRowType.Pagination,
                DiscoveryStatus = AssessmentWebDiscovery.RecoveredStatus,
                ErrorCodes = "json_throttle_attempts_exhausted",
            },
        ];
        PnP.Scanning.Core.ClassicPages.Collection.Module.ClassicContentCollectionModule
            .FileInventoryStatus(new(Site, Web, recoveredEvidence, []))
            .Should()
            .Be(PnP.Scanning.Core.Pipeline.Contracts.Module.AcquisitionStatus.Complete);

        DiscoveryEvidence[] unrecoveredEvidence =
        [
            new DiscoveryEvidence
            {
                SiteUrl = Site,
                WebUrl = Web,
                RecordKey = "scope:folder",
                RowType = DiscoveryRowType.Scope,
                ScopeType = "Folder",
                DiscoveryStatus = "Failed",
            },
            new DiscoveryEvidence
            {
                SiteUrl = Site,
                WebUrl = Web,
                RecordKey = "surface:first",
                ParentScopeKey = "scope:folder",
                RowType = DiscoveryRowType.Scope,
                ScopeType = "Surface",
                ObservationMethod = "DocumentLibraryFilesAuthority",
                DiscoveryStatus = "Failed",
            },
            new DiscoveryEvidence
            {
                SiteUrl = Site,
                WebUrl = Web,
                RecordKey = "pagination:first",
                RowType = DiscoveryRowType.Pagination,
                DiscoveryStatus = "Failed",
                ErrorCodes = "json_throttle_attempts_exhausted",
            },
        ];
        PnP.Scanning.Core.ClassicPages.Collection.Module.ClassicContentCollectionModule
            .FileInventoryStatus(new(Site, Web, unrecoveredEvidence, []))
            .Should()
            .Be(PnP.Scanning.Core.Pipeline.Contracts.Module.AcquisitionStatus.Partial);
        PnP.Scanning.Core.ClassicPages.Collection.Module.ClassicContentCollectionModule
            .FileInventoryError(new(Site, Web, unrecoveredEvidence, []))
            .Should()
            .Contain("json_throttle_attempts_exhausted");

        // R2 #11: Duplicate throttled Pagination rows for the exact same request URL count as one stopped request.
        Guid dupScan = Guid.NewGuid();
        ClassicPageDiscovery p1 = Row(dupScan, "pagination:range-forms", "Pagination", "RequestPage", "scope:range", "GET",
            "Failed", "json_throttle_attempts_exhausted");
        p1.Url = Site + "/_api/web/lists(guid'11111111-1111-1111-1111-111111111111')/Forms?$select=Id";
        ClassicPageDiscovery p2 = Row(dupScan, "pagination:ref-forms", "Pagination", "RequestPage", "scope:forms", "GET",
            "Failed", "json_throttle_attempts_exhausted");
        p2.Url = p1.Url;
        await writer.WriteAsync(Selection(dupScan).Concat(new[] { p1, p2 }).ToArray());
        ReportManager.IncompleteListings dupCounted = await ReportManager.CountIncompleteListingsAsync(db, dupScan);
        dupCounted.ThrottledRequests.Should().Be(1);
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
