using FluentAssertions;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using Xunit;

namespace PnP.Scanning.Core.Tests.Services;

/// <summary>Checks which coverage rows the report warning counts as locations with missing files.</summary>
public sealed class IncompleteListingRulesTests
{
    private const string Site = "https://contoso.sharepoint.com/sites/a";
    private const string Web = "/";

    private const string ExpectedRefusal =
        "{\"surfaceId\":\"forms:f\",\"applicabilityRuleId\":\"sharepoint-user-information-list-forms-http-400\"}";

    private const string NoRule = "{\"surfaceId\":\"files:a\",\"applicabilityRuleId\":null}";

    /// <summary>Builds one request row below a scope.</summary>
    private static CoverageGapRules.OpenRow Request(
        string key,
        string parent,
        string method,
        string evidence = NoRule) =>
        new(Site, Web, "surface:" + key, "scope:" + parent, "Surface", method, evidence);

    /// <summary>Builds one scope or gap row.</summary>
    private static CoverageGapRules.OpenRow Scope(string key, string type = "Folder") =>
        new(Site, Web, key, "scope:parent-of-" + key, type, "WebRootFiles", null);

    /// <summary>Names the scopes whose second file listing finished.</summary>
    private static HashSet<(string SiteUrl, string WebUrl, string ParentScopeKey)> Completed(params string[] scopes) =>
        scopes.Select(scope => (Site, Web, "scope:" + scope)).ToHashSet();

    /// <summary>Checks that a failed first file listing counts only while the second listing did not finish.</summary>
    [Theory]
    [InlineData("DocumentLibraryFilesAuthority")]
    [InlineData("ListRootFilesAuthority")]
    [InlineData("PhysicalFormsTreeAuthority")]
    public void FailedFirstFileListingCountsOnlyWithoutACompletedSecondListing(string method)
    {
        CoverageGapRules.OpenRow[] open = { Request("a", "a", method) };

        CoverageGapRules.CountLocations(open, Completed("a")).Should().Be(0);
        CoverageGapRules.CountLocations(open, Completed("b")).Should().Be(1);
        CoverageGapRules.CountLocations(open, Completed()).Should().Be(1);
    }

    /// <summary>Checks that the second listing covers the file listing of its own web only.</summary>
    [Fact]
    public void SecondListingOfAnotherWebCoversNothing()
    {
        CoverageGapRules.OpenRow[] open = { Request("a", "a", "DocumentLibraryFilesAuthority") };
        HashSet<(string SiteUrl, string WebUrl, string ParentScopeKey)> anotherWeb =
            new() { (Site, "/sub", "scope:a") };

        CoverageGapRules.CountLocations(open, anotherWeb).Should().Be(1);
    }

    /// <summary>
    /// Checks that other requests of a folder count although its second file listing finished, as the one location
    /// they were sent for.
    /// </summary>
    [Fact]
    public void OtherRequestsOfTheFolderStillCountAsItsLocation()
    {
        CoverageGapRules.OpenRow[] open =
        {
            Request("folders", "a", "RecursiveFolderAuthority"),
            Request("second", "a", CoverageGapRules.SecondFileListing),
        };

        CoverageGapRules.CountLocations(open, Completed("a")).Should().Be(1);
        CoverageGapRules.CountLocations(open.Take(1).ToArray(), Completed("a")).Should().Be(1);
    }

    /// <summary>Checks that a refusal a rule expects, and the scope that failed only because of it, stay out.</summary>
    [Fact]
    public void ExpectedRefusalAndItsScopeAreNotCounted()
    {
        CoverageGapRules.OpenRow[] open =
        {
            Scope("scope:forms"), Request("forms", "forms", "AllListFormsAuthority", ExpectedRefusal),
        };

        CoverageGapRules.CountLocations(open, Completed()).Should().Be(0);
    }

    /// <summary>Checks that a scope with another failed request counts, together with that request, as one location.</summary>
    [Fact]
    public void ScopeWithAnotherFailedRequestCounts()
    {
        CoverageGapRules.OpenRow[] open =
        {
            Scope("scope:forms"), Request("forms", "forms", "AllListFormsAuthority", ExpectedRefusal),
            Request("views", "forms", "AllListViewsAuthority"),
        };

        CoverageGapRules.CountLocations(open, Completed()).Should().Be(1);
    }

    /// <summary>Checks that scopes and gaps without requests count, whatever their evidence holds.</summary>
    [Fact]
    public void ScopesAndGapsWithoutRequestsCount()
    {
        CoverageGapRules.OpenRow[] open =
        {
            Scope("scope:denied"), Scope("gap:missing", null),
            new(Site, Web, "scope:own-evidence", null, "Folder", "WebRootFiles", ExpectedRefusal),
        };

        CoverageGapRules.CountLocations(open, Completed("denied")).Should().Be(3);
    }

    /// <summary>Checks that only readable evidence naming a rule marks a refusal as expected.</summary>
    [Theory]
    [InlineData(ExpectedRefusal, true)]
    [InlineData(NoRule, false)]
    [InlineData("{\"applicabilityRuleId\":\"\"}", false)]
    [InlineData("{\"applicabilityRuleId\":7}", false)]
    [InlineData("[\"applicabilityRuleId\"]", false)]
    [InlineData("{not json", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyReadableEvidenceNamingARuleMarksARefusalAsExpected(string evidence, bool expected)
    {
        CoverageGapRules.RefusalExpected(Request("a", "a", "AllListFormsAuthority", evidence))
            .Should()
            .Be(expected);
    }

    /// <summary>
    /// Checks that one folder reached by two routes, from the web's root folder (URI-derived) and from its library
    /// (SharePoint-returned), is one location of one list, and that its requests count with it.
    /// </summary>
    [Fact]
    public void OneFolderReachedByTwoRoutesIsOneLocation()
    {
        Guid library = Guid.NewGuid();
        CoverageGapRules.OpenRow[] open =
        {
            new(Site, Web, "scope:from-root", "scope:web", "Folder", "WebRootFiles", null, "Failed",
                "/sites/a/shared%20documents/BIG/", library),
            Folder("scope:from-list", "/sites/a/Shared Documents/big", library),
            Request("files-root", "from-root", "DocumentLibraryFilesAuthority"),
            Request("folders-list", "from-list", "RecursiveFolderAuthority"),
            Folder("scope:other", "/sites/a/Shared Documents/other", library),
        };
        CoverageGapRules.LocationTally tally = new();

        tally.Add(open, Completed()).Should().HaveCount(5);

        tally.Locations.Should().Be(2);
        tally.Lists.Should().Be(1);
        tally.SiteCollections.Should().Be(1);
    }

    /// <summary>
    /// Checks that two distinct folders named "Project A" and "Project%20A" stay distinct locations, both when their
    /// SharePoint FolderUniqueIds differ and when only SharePoint-returned server-relative paths are present.
    /// </summary>
    [Fact]
    public void LiteralPercentFolderNamesStayDistinctLocations()
    {
        Guid library = Guid.NewGuid();
        CoverageGapRules.LocationTally pathOnly = new();
        pathOnly.Add(
            new[]
            {
                Folder("scope:space", "/sites/a/Shared Documents/Project A", library),
                Folder("scope:percent", "/sites/a/Shared Documents/Project%20A", library),
            },
            Completed());
        pathOnly.Locations.Should().Be(2);

        Guid idSpace = Guid.NewGuid();
        Guid idPercent = Guid.NewGuid();
        CoverageGapRules.LocationTally withGuids = new();
        withGuids.Add(
            new[]
            {
                new CoverageGapRules.OpenRow(Site, Web, "scope:space", "scope:web", "Folder", "RawListLibraryFiles",
                    null, "Failed", "/sites/a/Shared Documents/Project A", library, null, "Scope", idSpace),
                new CoverageGapRules.OpenRow(Site, Web, "scope:percent", "scope:web", "Folder", "RawListLibraryFiles",
                    null, "Failed", "/sites/a/Shared Documents/Project%20A", library, null, "Scope", idPercent),
                // Same folder reached by a second route with identical FolderUniqueId deduplicates to 1.
                new CoverageGapRules.OpenRow(Site, Web, "scope:percent-dup", "scope:web", "Folder", "WebRootFiles",
                    null, "Failed", "/sites/a/Shared%20Documents/Project%2520A", library, null, "Scope", idPercent),
            },
            Completed());
        withGuids.Locations.Should().Be(2);
    }

    /// <summary>
    /// R2 #9: Two observations of the same folder where only one carries FolderUniqueId (e.g., physical Forms with an
    /// empty GUID vs RecursiveFolderAuthority with a real GUID) deduplicate to 1 location in either arrival order.
    /// </summary>
    [Fact]
    public void GuidAndPathRoutesForSameFolderDeduplicateInEitherOrder()
    {
        Guid library = Guid.NewGuid();
        Guid formsGuid = Guid.NewGuid();
        CoverageGapRules.OpenRow withoutGuid = new(
            Site, Web, "scope:forms-explicit", "scope:list", "Folder", "RawListLibraryFiles",
            null, "Failed", "/sites/a/Shared Documents/Forms", library, null, "Scope", null);
        CoverageGapRules.OpenRow withGuid = new(
            Site, Web, "scope:forms-recursive", "scope:root", "Folder", "RawListLibraryFiles",
            null, "Failed", "/sites/a/Shared Documents/Forms", library, null, "Scope", formsGuid);

        CoverageGapRules.LocationTally pathFirst = new();
        pathFirst.Add(new[] { withoutGuid, withGuid }, Completed());
        pathFirst.Locations.Should().Be(1);

        CoverageGapRules.LocationTally guidFirst = new();
        guidFirst.Add(new[] { withGuid, withoutGuid }, Completed());
        guidFirst.Locations.Should().Be(1);
    }

    /// <summary>
    /// Checks that LocationTally and CoverageAccumulator stream in O(1 Web / 1 Site) memory across many sites and webs
    /// rather than retaining every open row or location tenant-wide.
    /// </summary>
    [Fact]
    public void LocationTallyAndCoverageAccumulatorStayBoundedInMemoryAcrossManySites()
    {
        CoverageGapRules.LocationTally tally = new();
        DiscoveryEvidenceRules.CoverageAccumulator accumulator = new();
        accumulator.Add(new DiscoveryEvidence
        {
            SiteUrl = "",
            WebUrl = "",
            RecordKey = "assessment:site-selection",
            RowType = DiscoveryRowType.Scope,
            ScopeType = "SiteSelection",
            DiscoveryStatus = "Complete",
            ObservedChildCount = 200,
        });

        for (int siteIndex = 0; siteIndex < 200; siteIndex++)
        {
            string siteUrl = $"https://contoso.sharepoint.com/sites/s{siteIndex:D4}";
            Guid listId = Guid.NewGuid();
            for (int webIndex = 0; webIndex < 2; webIndex++)
            {
                string webUrl = webIndex == 0 ? "/" : "/sub";
                string key = $"scope:big-{siteIndex}-{webIndex}";
                string path = $"/sites/s{siteIndex:D4}{(webIndex == 0 ? "" : "/sub")}/Shared Documents/big";
                tally.Add(
                    new[]
                    {
                        new CoverageGapRules.OpenRow(siteUrl, webUrl, key, "scope:web", "Folder", "RawListLibraryFiles",
                            null, "Failed", path, listId, "scope_failed", "Scope", Guid.NewGuid()),
                    },
                    new HashSet<(string, string, string)>());
                accumulator.Add(new DiscoveryEvidence
                {
                    SiteUrl = siteUrl,
                    WebUrl = webUrl,
                    RecordKey = key,
                    ParentScopeKey = "scope:web",
                    RowType = DiscoveryRowType.Scope,
                    ScopeType = "Folder",
                    Url = path,
                    ListId = listId,
                    FolderUniqueId = Guid.NewGuid(),
                    ObservationMethod = "RawListLibraryFiles",
                    DiscoveryStatus = "Failed",
                    ErrorCodes = "scope_failed",
                });
                accumulator.Add(new DiscoveryEvidence
                {
                    SiteUrl = siteUrl,
                    WebUrl = webUrl,
                    RecordKey = $"surface:second-{siteIndex}-{webIndex}",
                    ParentScopeKey = $"scope:recovered-{siteIndex}-{webIndex}",
                    RowType = DiscoveryRowType.Scope,
                    ScopeType = "Surface",
                    ObservationMethod = CoverageGapRules.SecondFileListing,
                    DiscoveryStatus = "Complete",
                });
                accumulator.FlushCurrentWeb();
            }
        }

        DiscoveryEvidence summary = accumulator.Build(Guid.NewGuid(), DateTime.UtcNow);
        tally.Locations.Should().Be(400);
        tally.Lists.Should().Be(200);
        tally.SiteCollections.Should().Be(200);
        tally.RetainedLocationEntries.Should().BeLessThanOrEqualTo(1);
        tally.RetainedListEntries.Should().BeLessThanOrEqualTo(1);
        accumulator.BufferedRowCount.Should().Be(0);
        accumulator.RetainedLocationEntries.Should().BeLessThanOrEqualTo(1);
        accumulator.RetainedListEntries.Should().BeLessThanOrEqualTo(1);
        summary.DiscoveryStatus.Should().Be("Incomplete");
        summary.EvidenceJson.Should().Contain("\"incompleteScopeCount\":400");
        summary.EvidenceJson.Should().Contain("\"incompleteListCount\":200");
        summary.EvidenceJson.Should().Contain("\"incompleteSiteCollectionCount\":200");
    }

    /// <summary>Checks that the tally counts the lists and site collections of the locations it holds, across webs.</summary>
    [Fact]
    public void ListsAndSiteCollectionsAreCountedAcrossWebs()
    {
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        CoverageGapRules.LocationTally tally = new();
        tally.Add(new[] { Folder("scope:a", "/sites/a/one", first), Folder("scope:b", "/sites/a/two", second) }, Completed());
        tally.Add(
            new[]
            {
                new CoverageGapRules.OpenRow(
                    "https://contoso.sharepoint.com/sites/b", "/sub", "scope:c", null, "Folder", "WebRootFiles", null,
                    "Failed", "/sites/b/sub", null),
            },
            Completed());

        tally.Locations.Should().Be(3);
        tally.Lists.Should().Be(2);
        tally.SiteCollections.Should().Be(2);
    }

    /// <summary>Checks which statuses count as success.</summary>
    [Theory]
    [InlineData("Complete", true)]
    [InlineData("Empty", true)]
    [InlineData("PolicyExcluded", true)]
    [InlineData("Recovered", true)]
    [InlineData("Failed", false)]
    [InlineData("Denied", false)]
    [InlineData("Unknown", false)]
    [InlineData("Pending", false)]
    [InlineData("Partial", false)]
    [InlineData(null, false)]
    public void OnlyCompleteEmptyPolicyExcludedAndRecoveredSucceed(string status, bool expected) =>
        CoverageGapRules.Succeeded(status).Should().Be(expected);

    /// <summary>
    /// Checks that the identity lookup of a web's root folder, and the gap that says only that its identity is
    /// unavailable, record metadata only, and that nothing else does.
    /// </summary>
    [Theory]
    [InlineData("Scope", "FolderIdentityMetadataLookup", "surface_unknown", true)]
    [InlineData("Scope", "FolderIdentityMetadataLookup", null, true)]
    [InlineData("Gap", null, "folder-identity:scope-a:folder_identity_unavailable", true)]
    [InlineData("Gap", null, "folder_identity_unavailable", true)]
    [InlineData("Gap", null, "folder-identity:scope-a:folder_identity_unavailable;scope_failed", false)]
    [InlineData("Gap", null, "applicability:scope-a:files:unknown", false)]
    [InlineData("Gap", null, null, false)]
    [InlineData("Scope", "WebRootFiles", "folder_identity_unavailable", false)]
    [InlineData("Pagination", "FolderIdentityMetadataLookup", null, false)]
    public void OnlyTheFolderIdentityLookupIsMetadataOnly(string rowType, string method, string codes, bool expected) =>
        CoverageGapRules.MetadataOnly(rowType, method, codes).Should().Be(expected);

    /// <summary>
    /// Checks that a web whose only open rows record the identity lookup of its root folder has no gap, and that a web
    /// with a failed folder beside them has one.
    /// </summary>
    [Fact]
    public void AWebWithOnlyAFailedIdentityLookupHasNoGap()
    {
        DiscoveryEvidence Row(string key, DiscoveryRowType type, string scopeType, string method, string status, string codes) =>
            new()
            {
                SiteUrl = Site,
                WebUrl = Web,
                RecordKey = key,
                RowType = type,
                ScopeType = scopeType,
                ParentScopeKey = "scope:root",
                ObservationMethod = method,
                DiscoveryStatus = status,
                ErrorCodes = codes,
            };
        DiscoveryEvidence[] lookupOnly =
        {
            Row("scope:root", DiscoveryRowType.Scope, "Folder", "WebRootFiles", "Complete", null),
            Row("surface:identity", DiscoveryRowType.Scope, "Surface", CoverageGapRules.FolderIdentityLookup,
                "Unknown", "surface_unknown"),
            Row("gap:identity", DiscoveryRowType.Gap, "Evidence", null, "Unknown",
                "folder-identity:root:" + CoverageGapRules.FolderIdentityUnavailableCode),
        };

        CoverageGapRules.AnyGap(lookupOnly).Should().BeFalse();
        CoverageGapRules.AnyGap(
                lookupOnly.Append(Row("scope:big", DiscoveryRowType.Scope, "Folder", "RawListLibraryFiles", "Failed",
                    "scope_failed")))
            .Should()
            .BeTrue();
    }

    /// <summary>Builds one open folder scope of a list.</summary>
    private static CoverageGapRules.OpenRow Folder(string key, string url, Guid? list) =>
        new(Site, Web, key, "scope:web", "Folder", "RawListLibraryFiles", null, "Failed", url, list);
}
