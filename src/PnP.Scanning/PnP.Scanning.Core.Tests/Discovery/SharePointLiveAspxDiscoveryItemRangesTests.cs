using FluentAssertions;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Collection.Discovery;
using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.Discovery;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using System.Text.Json;
using Xunit;

namespace PnP.Scanning.Core.Tests.Discovery;

/// <summary>
/// A list one of whose folders SharePoint refuses by the list view threshold is read by item ID ranges: every page and
/// folder of the list is found there, the refused listing is Recovered and names that read, and no gap is left that
/// the listing of the same folders below the threshold does not leave.
/// </summary>
public sealed partial class SharePointLiveAspxDiscoveryProviderTests
{
    /// <summary>
    /// The library's root folder is above the threshold. Read by item ID ranges, the library gives the pages of its
    /// root and of its small folder below it, a page served from a template keeps its setup path, the document is no
    /// page, and the files of Forms are listed as before. The assessment of the same library below the threshold,
    /// listed folder by folder, finds the same pages and leaves the same open rows.
    /// </summary>
    [Fact]
    public async Task A_library_above_the_list_view_threshold_is_read_by_item_id_ranges()
    {
        using FolderFactory ranged = LibraryFixture(large: true);
        using FolderFactory listed = LibraryFixture(large: false);
        using SharePointLiveAspxDiscoveryProvider rangedProvider = Provider(ranged);
        using SharePointLiveAspxDiscoveryProvider listedProvider = Provider(listed);

        var (rows, _, counted) = await RunDiscoveryEngineAsync(rangedProvider);
        var (listedRows, _, listedCounted) = await RunDiscoveryEngineAsync(listedProvider);

        static string[] Pages(List<ClassicPageDiscovery> all) => all.Where(row => row.RowType == "Page")
            .Select(row => row.Url)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(url => url, StringComparer.Ordinal)
            .ToArray();
        static string[] Open(List<ClassicPageDiscovery> all) => all
            .Where(row => (row.RowType == "Scope" || row.RowType == "Gap") &&
                          row.DiscoveryStatus is not ("Complete" or "Empty" or "PolicyExcluded" or "Recovered"))
            .Select(row => row.RowType + " " + row.ObservationMethod + " " + row.DiscoveryStatus)
            .OrderBy(text => text, StringComparer.Ordinal)
            .ToArray();
        Pages(rows).Should()
            .Equal(Pages(listedRows))
            .And.Contain(new[]
            {
                RootPath + "/Forms/AllItems.aspx", RootPath + "/few/few-1.aspx", RootPath + "/ghosted.aspx",
                RootPath + "/root-1.aspx",
            })
            .And.NotContain(RootPath + "/report.docx");
        Open(rows).Should().Equal(Open(listedRows));
        counted.Locations.Should().Be(listedCounted.Locations);

        // A page served from a template keeps the setup path its own read gave it.
        ClassicPageDiscovery ghosted = rows.Single(row => row.RowType == "Page" && row.Url == RootPath + "/ghosted.aspx");
        ghosted.SetupPath.Should().Be(@"SiteTemplates\STS\default.aspx");
        (ghosted.ErrorCodes ?? string.Empty).Should().NotContain(SetupPathEvidence.NotReadCode);

        // The one listing SharePoint refused is Recovered, with its refused request, and names the read by ranges.
        rows.Where(row => (row.ErrorCodes ?? string.Empty).Contains("-2147024860", StringComparison.Ordinal))
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(row => row.DiscoveryStatus == AssessmentWebDiscovery.RecoveredStatus);
        ClassicPageDiscovery first = rows.Single(row => row.ScopeType == "Surface" &&
                                                        row.ObservationMethod == "DocumentLibraryFilesAuthority" &&
                                                        row.DiscoveryStatus == AssessmentWebDiscovery.RecoveredStatus);
        first.ErrorCodes.Should().Contain(AssessmentWebDiscovery.RecoveredCode);
        string recoveredBy;
        using (JsonDocument evidence = JsonDocument.Parse(first.EvidenceJson))
            recoveredBy = evidence.RootElement.GetProperty("recoveredByRecordKey").GetString();
        ClassicPageDiscovery read = rows.Single(row => row.RecordKey == recoveredBy);
        read.ObservationMethod.Should().Be(IncompleteListingRules.ItemRangesFiles);
        read.ParentScopeKey.Should().Be(first.ParentScopeKey);
        read.DiscoveryStatus.Should().Be("Complete");

        // The list was read once: its highest ID, then one range for its pages and one for its folders, and the one
        // page served from a template on its own. No folder of the library but Forms was listed after the refusal.
        ranged.Client.Requests.Count(uri => uri.AbsolutePath.EndsWith("/items", StringComparison.Ordinal)).Should().Be(3);
        ranged.Client.Requests.Count(uri => uri.AbsolutePath.EndsWith("GetFileByServerRelativePath(decodedUrl=@u)",
            StringComparison.Ordinal)).Should().Be(1);
        ranged.Client.Requests.Should().NotContain(uri => IsFolderCollection(uri) &&
                                                          FolderPath(uri) == RootPath + "/few");
    }

    /// <summary>
    /// A list that is no library is read by item ID ranges without the type filter, which is not measured there: its
    /// pages and folders are picked from each range.
    /// </summary>
    [Fact]
    public async Task A_list_above_the_list_view_threshold_is_read_by_item_id_ranges_without_the_type_filter()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.Items.AddRange(new[]
        {
            ItemRow(1, RootPath + "/1_.000"),
            ItemRow(2, RootPath + "/Folder A", folder: true),
            ItemRow(3, RootPath + "/Folder A/3_.000"),
            ItemRow(4, RootPath + "/custom.aspx"),
        });
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (scopes, records) = await TraverseAsync(provider);

        records.Select(record => record.PhysicalLocator).Should().Contain(RootPath + "/custom.aspx")
            .And.NotContain(RootPath + "/1_.000");
        scopes.Should().Contain(scope => scope.Locator == RootPath + "/Folder A");
        factory.Client.Requests.Where(uri => uri.AbsolutePath.EndsWith("/items", StringComparison.Ordinal))
            .Should()
            .HaveCount(2)
            .And.OnlyContain(uri => !Uri.UnescapeDataString(uri.Query).Contains("File_x0020_Type", StringComparison.Ordinal));
    }

    /// <summary>
    /// A list whose item IDs need more requests than the read allows is read up to the limit, and the read names the
    /// limit as its gap: the folder is not complete.
    /// </summary>
    [Fact]
    public async Task A_list_read_by_item_id_ranges_stops_at_its_request_limit_and_says_so()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.Items.Add(ItemRow(5_000_001, RootPath + "/last.aspx"));
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        List<RawDiscoveryBatch> batches = await ReadBatchesAsync(provider, await ListRootAsync(provider));

        batches[^1].IsTerminal.Should().BeTrue();
        batches[^1].TerminalOutcome.Should().Be(DiscoveryTerminalOutcome.Truncated);
        provider.ReferenceCollector.ReadGaps()
            .Should()
            .Contain(gap => gap.EndsWith(":" + IncompleteListingRules.ItemRangesCappedCode, StringComparison.Ordinal));
        factory.Client.Requests.Count(uri => uri.AbsolutePath.EndsWith("/items", StringComparison.Ordinal))
            .Should()
            .BeLessThanOrEqualTo(1000);
    }

    /// <summary>
    /// SharePoint offers a next page after the one row of the request for the highest item ID whenever the list holds
    /// more than one item. That row is the answer: the request is sent once, not once an item, and the ranges follow.
    /// </summary>
    [Fact]
    public async Task The_highest_item_id_is_read_in_one_request_though_sharepoint_offers_a_next_page()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.Items.AddRange(Enumerable.Range(1, 50)
            .Select(id => ItemRow(id, RootPath + (id == 50 ? "/last.aspx" : "/" + id + "_.000"))));
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        List<RawDiscoveryBatch> batches = await ReadBatchesAsync(provider, await ListRootAsync(provider));

        batches[^1].TerminalOutcome.Should().Be(DiscoveryTerminalOutcome.Complete);
        batches.SelectMany(batch => batch.Records).Select(record => record.PhysicalLocator).Should()
            .Contain(RootPath + "/last.aspx");
        factory.Client.Requests.Count(uri => uri.AbsolutePath.EndsWith("/items", StringComparison.Ordinal) &&
                                             Uri.UnescapeDataString(uri.Query).Contains("$orderby=Id desc",
                                                 StringComparison.Ordinal))
            .Should()
            .Be(1);
        factory.Client.Requests.Count(uri => uri.AbsolutePath.EndsWith("/items", StringComparison.Ordinal)).Should().Be(2);
    }

    /// <summary>
    /// A range SharePoint answers in more than one page is read to its last page, and every page is a request of the
    /// read: here two items a page, five items, so three pages after the highest ID.
    /// </summary>
    [Fact]
    public async Task A_range_answered_in_pages_is_read_to_its_last_page()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.ItemsPageSize = 2;
        factory.Client.Items.AddRange(Enumerable.Range(1, 5).Select(id => ItemRow(id, RootPath + "/page-" + id + ".aspx")));
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        List<RawDiscoveryBatch> batches = await ReadBatchesAsync(provider, await ListRootAsync(provider));

        batches[^1].TerminalOutcome.Should().Be(DiscoveryTerminalOutcome.Complete);
        batches.SelectMany(batch => batch.Records).Select(record => record.PhysicalLocator).Should()
            .BeEquivalentTo(Enumerable.Range(1, 5).Select(id => RootPath + "/page-" + id + ".aspx"));
        factory.Client.Requests.Count(uri => uri.AbsolutePath.EndsWith("/items", StringComparison.Ordinal)).Should().Be(4);
    }

    /// <summary>
    /// The pages of a range count toward the most requests a list may cost as they are sent, not once the range is
    /// read: a range SharePoint answers one item a page stops at the limit, and the read names the limit as its gap.
    /// </summary>
    [Fact]
    public async Task The_pages_of_a_range_count_toward_the_request_limit_as_they_are_sent()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.ItemsPageSize = 1;
        factory.Client.Items.AddRange(Enumerable.Range(1, 1001).Select(id => ItemRow(id, RootPath + "/" + id + "_.000")));
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        List<RawDiscoveryBatch> batches = await ReadBatchesAsync(provider, await ListRootAsync(provider));

        batches[^1].IsTerminal.Should().BeTrue();
        batches[^1].TerminalOutcome.Should().Be(DiscoveryTerminalOutcome.Truncated);
        provider.ReferenceCollector.ReadGaps()
            .Should()
            .Contain(gap => gap.EndsWith(":" + IncompleteListingRules.ItemRangesCappedCode, StringComparison.Ordinal));
        factory.Client.Requests.Count(uri => uri.AbsolutePath.EndsWith("/items", StringComparison.Ordinal))
            .Should()
            .Be(1000);
    }

    /// <summary>
    /// H1: Range-derived folder surfaces reference the list's range-read manifest in O(1) space instead of embedding
    /// every range request surface ID onto every folder.
    /// </summary>
    [Fact]
    public async Task Range_derived_surfaces_reference_manifest_in_constant_size()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.ItemsPageSize = 2;
        for (int i = 1; i <= 10; i++)
            factory.Client.Items.Add(ItemRow(i, RootPath + $"/f{i}", folder: true));
        for (int i = 11; i <= 20; i++)
            factory.Client.Items.Add(ItemRow(i, RootPath + $"/f{i - 10}/p{i}.aspx"));
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, _, _) = await RunDiscoveryEngineAsync(provider);

        ClassicPageDiscovery[] derived = rows
            .Where(row => row.ObservationMethod is IncompleteListingRules.ItemRangesFiles or IncompleteListingRules.ItemRangesFolders)
            .ToArray();
        derived.Should().NotBeEmpty();
        foreach (ClassicPageDiscovery surface in derived)
        {
            using JsonDocument doc = JsonDocument.Parse(surface.EvidenceJson);
            string[] refs = doc.RootElement.GetProperty("evidenceRefs")
                .EnumerateArray()
                .Select(e => e.GetString())
                .ToArray();
            refs.Should().NotContain(r => r.StartsWith("item-ranges-surface=", StringComparison.Ordinal));
            refs.Should().Contain(r => r.StartsWith("item-ranges-read=", StringComparison.Ordinal));
            refs.Should().HaveCountLessThanOrEqualTo(5);
        }
    }

    /// <summary>
    /// H3: A failed range read triggered by one large folder does not poison the cache for small readable sibling
    /// folders in the same library.
    /// </summary>
    [Fact]
    public async Task A_failed_range_read_does_not_prevent_reading_small_sibling_folders()
    {
        using FolderFactory failing = new FolderFactory();
        failing.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        failing.Client.FailItems = true;
        failing.Client.Folders[RootPath] = new[]
        {
            FolderRow(RootPath + "/large-a"),
            FolderRow(RootPath + "/small-b"),
        };
        failing.Client.LargeFolders.Add(RootPath + "/large-a");
        failing.Client.Files[RootPath + "/small-b"] = new[] { FileRow(7, RootPath + "/small-b/ok.aspx") };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(failing);

        var (rows, _, _) = await RunDiscoveryEngineAsync(provider);

        rows.Where(row => row.RowType == "Page").Select(row => row.Url)
            .Should()
            .Contain(RootPath + "/small-b/ok.aspx");
        // R6 #2: An incomplete/failed range read must preserve its acquisition failure and not fabricate changed_during_scan.
        rows.Should().NotContain(row => (row.ErrorCodes ?? string.Empty).Contains(
            DiscoveryGapCodes.ChangedDuringScan,
            StringComparison.Ordinal));
        ClassicPageDiscovery[] largeDerived = rows
            .Where(row => row.ObservationMethod is IncompleteListingRules.ItemRangesFiles or IncompleteListingRules.ItemRangesFolders)
            .ToArray();
        largeDerived.Should().NotBeEmpty();
        largeDerived.Should().OnlyContain(row => row.DiscoveryStatus == "Failed" && row.ErrorCodes == "surface_failed");
        rows.Should().Contain(row => row.RowType == "Gap" &&
                                     (row.ErrorCodes ?? string.Empty).Contains(
                                         "fixture_items_failed",
                                         StringComparison.Ordinal));
        rows.Where(row => row.ObservationMethod == "DocumentLibraryFilesAuthority" && row.ScopeType == "Surface")
            .Should()
            .NotContain(row => row.DiscoveryStatus == AssessmentWebDiscovery.RecoveredStatus);
    }

    /// <summary>
    /// H5: A large non-library list acquires physical view/form ASPX pages via authoritative GetFileByServerRelativePath
    /// lookups and retains an explicit gap if a declared view/form file cannot be read.
    /// </summary>
    [Fact]
    public async Task A_large_non_library_list_acquires_physical_views_and_retains_gap_when_unreadable()
    {
        using FolderFactory readable = new FolderFactory();
        readable.Client.LargeFolders.Add(RootPath);
        readable.Client.ReferencePath = RootPath + "/AllItems.aspx";
        readable.Client.Items.Add(ItemRow(1, RootPath + "/1_.000"));
        readable.Client.FileDetails[RootPath + "/AllItems.aspx"] = JsonSerializer.SerializeToElement(
            new
            {
                UniqueId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000099"),
                Name = "AllItems.aspx",
                ServerRelativeUrl = RootPath + "/AllItems.aspx",
                CustomizedPageStatus = 1,
                Length = "42",
                Properties = new Dictionary<string, string> { ["vti_x005f_setuppath"] = @"pages\viewpage.aspx" },
            });
        using SharePointLiveAspxDiscoveryProvider readableProvider = Provider(readable);

        var (rows, _, counted) = await RunDiscoveryEngineAsync(readableProvider);

        rows.Where(row => row.RowType == "Page").Select(row => row.Url).Should().Contain(RootPath + "/AllItems.aspx");
        ClassicPageDiscovery allItems = rows.Single(row => row.RowType == "Page" && row.Url == RootPath + "/AllItems.aspx");
        allItems.FileUniqueId.Should().Be(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000099"));
        allItems.SetupPath.Should().Be(@"pages\viewpage.aspx");
        counted.Locations.Should().Be(0);

        // When the authoritative file lookup fails (non-404), do not mark the listing Recovered; retain an open gap.
        using FolderFactory unreadable = new FolderFactory();
        unreadable.Client.LargeFolders.Add(RootPath);
        unreadable.Client.ReferencePath = RootPath + "/DispForm.aspx";
        unreadable.Client.Items.Add(ItemRow(1, RootPath + "/1_.000"));
        using SharePointLiveAspxDiscoveryProvider unreadableProvider = Provider(unreadable);

        var (badRows, _, badCounted) = await RunDiscoveryEngineAsync(unreadableProvider);

        badRows.Where(row => row.RowType == "Page").Select(row => row.Url).Should().NotContain(RootPath + "/DispForm.aspx");
        badCounted.Locations.Should().BeGreaterThan(0);
    }

    /// <summary>
    /// H6: Missing File.UniqueId in range results downgrades the folder surface to Unknown, skips cache reuse, and
    /// never marks the missing-identity gap as Recovered.
    /// </summary>
    [Fact]
    public async Task Missing_file_identity_in_range_results_is_never_recovered()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.Items.Add(JsonSerializer.SerializeToElement(new
        {
            Id = 1,
            FileRef = RootPath + "/missing-id.aspx",
            FileDirRef = RootPath,
            FileLeafRef = "missing-id.aspx",
            FSObjType = 0,
            UniqueId = string.Empty,
            ContentTypeId = "0x0101",
            File = new { CustomizedPageStatus = 0, Length = "10" },
        }));
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, _, counted) = await RunDiscoveryEngineAsync(provider);

        DiscoveryEvidence summary = BuildTestSummary(rows);
        summary.DiscoveryStatus.Should().Be("Unknown");
        counted.Locations.Should().BeGreaterThan(0);
        rows.Where(row => row.RowType == "Gap" &&
                          (row.ErrorCodes ?? string.Empty).Contains("file_unique_id_missing_or_invalid", StringComparison.Ordinal))
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(row => row.DiscoveryStatus == "Unknown");
        rows.Where(row => row.ObservationMethod == IncompleteListingRules.ItemRangesFiles)
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(row => row.DiscoveryStatus == "Unknown");
    }

    /// <summary>
    /// M1: A single capped range read counts as 1 incomplete location (1 list, 1 site collection) in both the report
    /// warning and Summary rather than counting each request-level gap separately.
    /// </summary>
    [Fact]
    public async Task A_capped_range_read_counts_as_one_incomplete_location_in_summary_and_warning()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.Items.Add(ItemRow(5_000_001, RootPath + "/last.aspx"));
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, _, counted) = await RunDiscoveryEngineAsync(provider);

        counted.Locations.Should().Be(1);
        counted.Lists.Should().Be(1);
        counted.SiteCollections.Should().Be(1);
        DiscoveryEvidence summary = BuildTestSummary(rows);
        summary.DiscoveryStatus.Should().Be("Unknown");
        using JsonDocument doc = JsonDocument.Parse(summary.EvidenceJson);
        doc.RootElement.GetProperty("incompleteScopeCount").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("incompleteListCount").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("incompleteSiteCollectionCount").GetInt32().Should().Be(1);
    }

    /// <summary>
    /// R2 #4 & #11: When Views fails and one Form file lookup fails on a large non-library list, every other readable
    /// declared Form page is still acquired authoritatively, an explicit gap is retained, and Forms/Views reuse avoids
    /// emitting duplicate Pagination rows for the same endpoint.
    /// </summary>
    [Fact]
    public async Task Mixed_readable_and_failed_non_library_declarations_retain_readable_pages_without_duplicate_receipts()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.DenyViews = true;
        factory.Client.FormPaths = new[] { RootPath + "/BrokenForm.aspx", RootPath + "/GoodForm.aspx" };
        factory.Client.Items.Add(ItemRow(1, RootPath + "/1_.000"));
        factory.Client.FileDetails[RootPath + "/GoodForm.aspx"] = JsonSerializer.SerializeToElement(
            new
            {
                UniqueId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000042"),
                Name = "GoodForm.aspx",
                ServerRelativeUrl = RootPath + "/GoodForm.aspx",
                CustomizedPageStatus = 1,
                Length = "64",
                Properties = new Dictionary<string, string> { ["vti_x005f_setuppath"] = @"pages\form.aspx" },
            });
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, _, counted) = await RunDiscoveryEngineAsync(provider);

        rows.Where(row => row.RowType == "Page").Select(row => row.Url)
            .Should()
            .Contain(RootPath + "/GoodForm.aspx")
            .And.NotContain(RootPath + "/BrokenForm.aspx");
        counted.Locations.Should().BeGreaterThan(0);

        // Forms and Views endpoints are each paginated at most once (cached between range recovery and ReadReferencesAsync).
        rows.Count(row => row.RowType == "Pagination" &&
                          (row.Url ?? string.Empty).Contains("/Forms?", StringComparison.Ordinal))
            .Should()
            .Be(1);
        rows.Count(row => row.RowType == "Pagination" &&
                          (row.Url ?? string.Empty).Contains("/Views?", StringComparison.Ordinal))
            .Should()
            .Be(1);
    }

    /// <summary>
    /// R2 #5: Missing folder FileRef or invalid highest-ID Id in range results never produces false completeness.
    /// </summary>
    [Fact]
    public async Task Missing_range_folder_locator_and_invalid_highest_id_retain_explicit_gaps()
    {
        // Case A: range returns a folder with missing FileRef.
        using FolderFactory missingFolderUrl = new FolderFactory();
        missingFolderUrl.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        missingFolderUrl.Client.LargeFolders.Add(RootPath);
        missingFolderUrl.Client.Items.Add(JsonSerializer.SerializeToElement(new
        {
            Id = 1,
            FileRef = (string)null,
            FileDirRef = RootPath,
            FileLeafRef = "broken-folder",
            FSObjType = 1,
            UniqueId = Guid.Parse("cccccccc-0000-0000-0000-000000000001"),
            ContentTypeId = "0x0120",
        }));
        using SharePointLiveAspxDiscoveryProvider folderProvider = Provider(missingFolderUrl);
        var (folderRows, _, folderCounted) = await RunDiscoveryEngineAsync(folderProvider);
        BuildTestSummary(folderRows).DiscoveryStatus.Should().Be("Unknown");
        folderCounted.Locations.Should().BeGreaterThan(0);
        folderRows.Should().Contain(row => row.RowType == "Gap" &&
                                           (row.ErrorCodes ?? string.Empty).Contains("folder_url_missing", StringComparison.Ordinal));

        // Case B: highest-ID request returns a nonempty item with invalid/null Id.
        using FolderFactory invalidHighest = new FolderFactory();
        invalidHighest.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        invalidHighest.Client.LargeFolders.Add(RootPath);
        invalidHighest.Client.Items.Add(JsonSerializer.SerializeToElement(new
        {
            Id = (int?)null,
            FileRef = RootPath + "/hidden.aspx",
            FileDirRef = RootPath,
            FileLeafRef = "hidden.aspx",
            FSObjType = 0,
            UniqueId = Guid.Parse("cccccccc-0000-0000-0000-000000000002"),
            ContentTypeId = "0x0101",
        }));
        using SharePointLiveAspxDiscoveryProvider highestProvider = Provider(invalidHighest);
        var (highestRows, _, highestCounted) = await RunDiscoveryEngineAsync(highestProvider);
        BuildTestSummary(highestRows).DiscoveryStatus.Should().Be("Unknown");
        highestCounted.Locations.Should().BeGreaterThan(0);
        highestRows.Should().Contain(row => row.RowType == "Gap" &&
                                            (row.ErrorCodes ?? string.Empty).Contains("item_ranges_invalid_highest_id", StringComparison.Ordinal));
    }

    /// <summary>
    /// R2 #8: A missing File.UniqueId inside a nested child folder served directly from the range cache emits one
    /// bound gap and counts as exactly 1 incomplete location in both Summary and report warning.
    /// </summary>
    [Fact]
    public async Task Nested_range_child_folder_missing_file_identity_counts_as_one_location()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.Items.Add(ItemRow(1, RootPath + "/sub", folder: true));
        factory.Client.Items.Add(JsonSerializer.SerializeToElement(new
        {
            Id = 2,
            FileRef = RootPath + "/sub/bad.aspx",
            FileDirRef = RootPath + "/sub",
            FileLeafRef = "bad.aspx",
            FSObjType = 0,
            UniqueId = string.Empty,
            ContentTypeId = "0x0101",
            File = new { CustomizedPageStatus = 0, Length = "10" },
        }));
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, _, counted) = await RunDiscoveryEngineAsync(provider);

        DiscoveryEvidence summary = BuildTestSummary(rows);
        summary.DiscoveryStatus.Should().Be("Unknown");
        counted.Locations.Should().Be(1);
        using JsonDocument doc = JsonDocument.Parse(summary.EvidenceJson);
        doc.RootElement.GetProperty("incompleteScopeCount").GetInt32().Should().Be(1);
    }

    /// <summary>
    /// R3 #3: A range folder with valid FileRef and empty FileDirRef falls back to ParentPath(url) so nested ASPX
    /// files are scheduled and emitted, while an inconsistent non-empty FileDirRef retains an explicit gap.
    /// </summary>
    [Fact]
    public async Task Empty_file_dir_ref_falls_back_to_parent_path_and_inconsistent_parent_retains_gap()
    {
        using FolderFactory emptyParent = new FolderFactory();
        emptyParent.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        emptyParent.Client.LargeFolders.Add(RootPath);
        emptyParent.Client.Items.Add(JsonSerializer.SerializeToElement(new
        {
            Id = 1,
            FileRef = RootPath + "/Child",
            FileDirRef = "",
            FileLeafRef = "Child",
            FSObjType = 1,
            UniqueId = Guid.Parse("cccccccc-0000-0000-0000-000000000010"),
            ContentTypeId = "0x0120",
        }));
        emptyParent.Client.Items.Add(ItemRow(2, RootPath + "/Child/nested.aspx"));
        using SharePointLiveAspxDiscoveryProvider emptyParentProvider = Provider(emptyParent);

        var (okRows, _, okCounted) = await RunDiscoveryEngineAsync(emptyParentProvider);

        okRows.Where(row => row.RowType == "Page").Select(row => row.Url)
            .Should()
            .Contain(RootPath + "/Child/nested.aspx");
        okCounted.Locations.Should().Be(0);

        using FolderFactory badParent = new FolderFactory();
        badParent.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        badParent.Client.LargeFolders.Add(RootPath);
        badParent.Client.Items.Add(JsonSerializer.SerializeToElement(new
        {
            Id = 1,
            FileRef = RootPath + "/Child",
            FileDirRef = "/sites/a/WrongParent",
            FileLeafRef = "Child",
            FSObjType = 1,
            UniqueId = Guid.Parse("cccccccc-0000-0000-0000-000000000011"),
            ContentTypeId = "0x0120",
        }));
        using SharePointLiveAspxDiscoveryProvider badParentProvider = Provider(badParent);

        var (badRows, _, badCounted) = await RunDiscoveryEngineAsync(badParentProvider);

        BuildTestSummary(badRows).DiscoveryStatus.Should().Be("Unknown");
        badCounted.Locations.Should().BeGreaterThan(0);
        badRows.Should().Contain(row => row.RowType == "Gap" &&
                                        (row.ErrorCodes ?? string.Empty).Contains("folder_parent_invalid", StringComparison.Ordinal));
    }

    /// <summary>
    /// R3 #5: When page 1 of a non-library list's /Views declarations succeeds and page 2 fails, physical pages
    /// declared on page 1 are still resolved and emitted while preserving the incomplete gap.
    /// </summary>
    [Fact]
    public async Task Partial_views_continuation_still_acquires_declarations_from_earlier_pages()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.ViewPaths = new[] { RootPath + "/Page1View.aspx" };
        factory.Client.FailSecondViewsPage = true;
        factory.Client.Items.Add(ItemRow(1, RootPath + "/1_.000"));
        factory.Client.FileDetails[RootPath + "/Page1View.aspx"] = JsonSerializer.SerializeToElement(
            new
            {
                UniqueId = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001"),
                Name = "Page1View.aspx",
                ServerRelativeUrl = RootPath + "/Page1View.aspx",
                CustomizedPageStatus = 1,
                Length = "48",
                Properties = new Dictionary<string, string> { ["vti_x005f_setuppath"] = @"pages\viewpage.aspx" },
            });
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, _, counted) = await RunDiscoveryEngineAsync(provider);

        rows.Where(row => row.RowType == "Page").Select(row => row.Url)
            .Should()
            .Contain(RootPath + "/Page1View.aspx");
        counted.Locations.Should().BeGreaterThan(0);
    }

    /// <summary>
    /// R3 #6: One malformed record in range 1 retains the Unknown verdict and explicit gap without aborting range 1's
    /// folder query or valid subsequent ID ranges.
    /// </summary>
    [Fact]
    public async Task Malformed_first_range_record_does_not_abort_folders_or_subsequent_ranges()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.LargeFolders.Add(RootPath + "/sub");
        factory.Client.Items.Add(JsonSerializer.SerializeToElement(new
        {
            Id = 1,
            FileRef = (string)null,
            FileDirRef = RootPath,
            FileLeafRef = "broken.aspx",
            FSObjType = 0,
            UniqueId = Guid.Parse("ffffffff-0000-0000-0000-000000000001"),
            ContentTypeId = "0x0101",
            File = new { CustomizedPageStatus = 0, Length = "10" },
        }));
        factory.Client.Items.Add(ItemRow(2, RootPath + "/sub", folder: true));
        factory.Client.Items.Add(ItemRow(5001, RootPath + "/range2.aspx"));
        factory.Client.Items.Add(ItemRow(5002, RootPath + "/sub/nested.aspx"));
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, _, counted) = await RunDiscoveryEngineAsync(provider);

        rows.Where(row => row.RowType == "Page").Select(row => row.Url)
            .Should()
            .Contain(new[] { RootPath + "/range2.aspx", RootPath + "/sub/nested.aspx" });
        BuildTestSummary(rows).DiscoveryStatus.Should().Be("Unknown");
        counted.Locations.Should().BeGreaterThan(0);
        rows.Should().Contain(row => row.RowType == "Gap" &&
                                     (row.ErrorCodes ?? string.Empty).Contains("file_url_missing", StringComparison.Ordinal));
    }

    /// <summary>
    /// R4 #2: A range page whose parent folder was renamed or absent between the page and folder range queries fails
    /// parent-chain reachability validation (file_parent_unreachable) instead of leaving a false-complete/Recovered read.
    /// </summary>
    [Fact]
    public async Task Range_page_under_renamed_or_absent_parent_folder_retains_unreachable_hierarchy_gap()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.Items.Add(ItemRow(1, RootPath + "/OldFolder/report.aspx"));
        factory.Client.Items.Add(ItemRow(2, RootPath + "/NewFolder", folder: true));
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, _, counted) = await RunDiscoveryEngineAsync(provider);

        BuildTestSummary(rows).DiscoveryStatus.Should().Be("Unknown");
        counted.Locations.Should().BeGreaterThan(0);
        rows.Should().Contain(row => row.RowType == "Gap" &&
                                     (row.ErrorCodes ?? string.Empty).Contains("file_parent_unreachable", StringComparison.Ordinal));
        rows.Where(row => row.ObservationMethod == "DocumentLibraryFilesAuthority" && row.ScopeType == "Surface")
            .Should()
            .NotContain(row => row.DiscoveryStatus == AssessmentWebDiscovery.RecoveredStatus);
    }

    /// <summary>
    /// R5 #1: When a normally readable library root caches OldFolder and OldFolder triggers range recovery after being
    /// renamed to NewFolder, range reconciliation detects the concurrent rename (changed_during_scan) rather than
    /// returning a false-complete Empty/Recovered surface.
    /// </summary>
    [Fact]
    public async Task Renamed_threshold_triggering_subfolder_is_not_falsely_recovered_as_empty()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        factory.Client.Folders[RootPath] = new[] { FolderRow(RootPath + "/OldFolder") };
        factory.Client.LargeFolders.Add(RootPath + "/OldFolder");
        // Range read sees the renamed folder NewFolder and its page, while OldFolder no longer exists.
        factory.Client.Items.Add(ItemRow(1, RootPath + "/NewFolder", folder: true));
        factory.Client.Items.Add(ItemRow(2, RootPath + "/NewFolder/report.aspx"));
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, _, counted) = await RunDiscoveryEngineAsync(provider);

        BuildTestSummary(rows).DiscoveryStatus.Should().Be("Unknown");
        counted.Locations.Should().BeGreaterThan(0);
        rows.Should().Contain(row => row.RowType == "Gap" &&
                                     (row.ErrorCodes ?? string.Empty).Contains(DiscoveryGapCodes.ChangedDuringScan, StringComparison.Ordinal));
        rows.Where(row => row.ObservationMethod == "DocumentLibraryFilesAuthority" && row.ScopeType == "Surface")
            .Should()
            .NotContain(row => row.DiscoveryStatus == AssessmentWebDiscovery.RecoveredStatus);
    }

    /// <summary>
    /// R5 #2: Range property-bag follow-ups include and verify File.UniqueId before merging customization status, length
    /// and setup path so a replacement file at the same URL cannot attach its metadata to the originally discovered page.
    /// </summary>
    [Fact]
    public async Task Range_property_bag_followup_rejects_mismatched_file_unique_id()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        factory.Client.LargeFolders.Add(RootPath);
        factory.Client.Items.Add(ItemRow(4, RootPath + "/ghosted.aspx", status: 1));
        // Details request returns a DIFFERENT UniqueId (file replaced at same URL) with huge length & different setup path.
        factory.Client.FileDetails[RootPath + "/ghosted.aspx"] = JsonSerializer.SerializeToElement(
            new
            {
                UniqueId = Guid.Parse("eeeeeeee-ffff-ffff-ffff-ffffffffffff"),
                CustomizedPageStatus = 2,
                Length = "99999999",
                Properties = new Dictionary<string, string> { ["vti_x005f_setuppath"] = @"SiteTemplates\WRONG\replaced.aspx" },
            });
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, files, counted) = await RunDiscoveryEngineAsync(provider);

        ClassicPageDiscovery page = rows.Single(row => row.RowType == "Page" && row.Url == RootPath + "/ghosted.aspx");
        page.SetupPath.Should().BeNull();
        page.CustomizedPageStatus.Should().Be("Uncustomized");
        (page.ErrorCodes ?? string.Empty).Should().Contain(SetupPathEvidence.NotReadCode);
        SPFile storedFile = files.Single(file => file.ServerRelativeUrl == RootPath + "/ghosted.aspx");
        storedFile.Length.Should().Be(10);
        BuildTestSummary(rows).DiscoveryStatus.Should().Be("Unknown");
        counted.Locations.Should().BeGreaterThan(0);
        rows.Should().Contain(row => row.RowType == "Gap" &&
                                     (row.ErrorCodes ?? string.Empty).Contains(DiscoveryGapCodes.ChangedDuringScan, StringComparison.Ordinal));
    }

    /// <summary>
    /// R6 #1: When a parent folder enumerates /Large with GUID A, and the completed range read returns /Large with
    /// replacement GUID B and a valid ASPX child, reconciliation flags changed_during_scan, does not recover A, and
    /// does not associate B's child page with stale GUID A.
    /// </summary>
    [Fact]
    public async Task Replacement_folder_at_same_path_with_different_guid_is_rejected_without_stale_guid_association()
    {
        Guid folderA = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111");
        Guid folderB = Guid.Parse("bbbbbbbb-2222-2222-2222-222222222222");
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        factory.Client.Folders[RootPath] = new[] { FolderRow(RootPath + "/Large", folderA) };
        factory.Client.LargeFolders.Add(RootPath + "/Large");
        factory.Client.Items.Add(ItemRow(1, RootPath + "/Large", folder: true, uniqueId: folderB));
        factory.Client.Items.Add(ItemRow(2, RootPath + "/Large/child.aspx"));
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, files, counted) = await RunDiscoveryEngineAsync(provider);

        BuildTestSummary(rows).DiscoveryStatus.Should().Be("Unknown");
        counted.Locations.Should().BeGreaterThan(0);
        rows.Should().Contain(row => row.RowType == "Gap" &&
                                     (row.ErrorCodes ?? string.Empty).Contains(DiscoveryGapCodes.ChangedDuringScan, StringComparison.Ordinal));
        rows.Where(row => row.ObservationMethod == "DocumentLibraryFilesAuthority" && row.ScopeType == "Surface")
            .Should()
            .NotContain(row => row.DiscoveryStatus == AssessmentWebDiscovery.RecoveredStatus);
        rows.Where(row => row.RowType == "Page")
            .Should()
            .NotContain(row => row.FolderUniqueId == folderA);
        files.Should().NotContain(file => file.FolderUniqueId == folderA);
    }

    /// <summary>
    /// R6 #2: When a range read triggered by a nested folder hits the request cap before reaching the triggering
    /// folder's own item ID, absence is unproven: the derived surfaces preserve Truncated and
    /// item_ranges_request_limit_reached without fabricating changed_during_scan.
    /// </summary>
    [Fact]
    public async Task Capped_range_read_beyond_nested_trigger_folder_preserves_truncated_without_changed_during_scan()
    {
        Guid nestedFolderId = Guid.Parse("cccccccc-3333-3333-3333-333333333333");
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        factory.Client.Folders[RootPath] = new[] { FolderRow(RootPath + "/LargeNested", nestedFolderId) };
        factory.Client.LargeFolders.Add(RootPath + "/LargeNested");
        // Triggering folder's own item ID lies past the 1,000-request cap.
        factory.Client.Items.Add(ItemRow(5_000_001, RootPath + "/LargeNested", folder: true, uniqueId: nestedFolderId));
        factory.Client.Items.Add(ItemRow(5_000_002, RootPath + "/LargeNested/deep.aspx"));
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, _, counted) = await RunDiscoveryEngineAsync(provider);

        counted.Locations.Should().BeGreaterThan(0);
        rows.Should().NotContain(row => (row.ErrorCodes ?? string.Empty).Contains(
            DiscoveryGapCodes.ChangedDuringScan,
            StringComparison.Ordinal));
        rows.Should().Contain(row => row.RowType == "Gap" &&
                                     (row.ErrorCodes ?? string.Empty).Contains(
                                         IncompleteListingRules.ItemRangesCappedCode,
                                         StringComparison.Ordinal));
        ClassicPageDiscovery[] derived = rows
            .Where(row => row.ObservationMethod is IncompleteListingRules.ItemRangesFiles or IncompleteListingRules.ItemRangesFolders)
            .ToArray();
        derived.Should().NotBeEmpty();
        derived.Should().OnlyContain(row => row.DiscoveryStatus == "Partial" && row.ErrorCodes == "surface_truncated");
        derived.Should().OnlyContain(row => row.EvidenceJson.Contains(
            "\"terminalOutcome\":\"Truncated\"",
            StringComparison.Ordinal));
        rows.Where(row => row.ObservationMethod == "DocumentLibraryFilesAuthority" && row.ScopeType == "Surface")
            .Should()
            .NotContain(row => row.DiscoveryStatus == AssessmentWebDiscovery.RecoveredStatus);
    }

    /// <summary>
    /// R7 #1: When a threshold-triggered range read detects replacement GUID B for a readable sibling /Small
    /// previously enumerated with GUID A (causing the aggregate range outcome to be Unknown), ordinary file/folder
    /// listings for /Small still honor the range identity conflict without associating B's files with stale GUID A,
    /// while unaffected sibling /Healthy remains discoverable via ordinary listing.
    /// </summary>
    [Fact]
    public async Task Readable_sibling_with_detected_range_identity_conflict_cannot_bypass_via_ordinary_listing()
    {
        Guid largeId = Guid.Parse("11111111-aaaa-1111-1111-111111111111");
        Guid smallIdA = Guid.Parse("22222222-aaaa-2222-2222-222222222222");
        Guid smallIdB = Guid.Parse("22222222-bbbb-2222-2222-222222222222");
        Guid healthyId = Guid.Parse("33333333-cccc-3333-3333-333333333333");
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        factory.Client.Folders[RootPath] = new[]
        {
            FolderRow(RootPath + "/Large", largeId),
            FolderRow(RootPath + "/Small", smallIdA),
            FolderRow(RootPath + "/Healthy", healthyId),
        };
        factory.Client.LargeFolders.Add(RootPath + "/Large");
        factory.Client.Items.Add(ItemRow(1, RootPath + "/Large", folder: true, uniqueId: largeId));
        factory.Client.Items.Add(ItemRow(2, RootPath + "/Large/large.aspx"));
        factory.Client.Items.Add(ItemRow(3, RootPath + "/Small", folder: true, uniqueId: smallIdB));
        factory.Client.Items.Add(ItemRow(4, RootPath + "/Small/replaced.aspx"));
        factory.Client.Items.Add(ItemRow(5, RootPath + "/Healthy", folder: true, uniqueId: healthyId));
        factory.Client.Files[RootPath + "/Small"] = new[] { FileRow(40, RootPath + "/Small/replaced.aspx") };
        factory.Client.Files[RootPath + "/Healthy"] = new[] { FileRow(50, RootPath + "/Healthy/ok.aspx") };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, files, counted) = await RunDiscoveryEngineAsync(provider);

        rows.Where(row => row.RowType == "Page").Should().NotContain(row => row.FolderUniqueId == smallIdA);
        files.Should().NotContain(file => file.FolderUniqueId == smallIdA);
        rows.Where(row => row.RowType == "Page").Select(row => row.Url)
            .Should()
            .NotContain(RootPath + "/Small/replaced.aspx");
        factory.Client.Requests.Should().NotContain(uri =>
            IsFolderCollection(uri) &&
            string.Equals(FolderPath(uri), RootPath + "/Small", StringComparison.OrdinalIgnoreCase));
        ClassicPageDiscovery[] smallScopes = rows.Where(row =>
            row.RowType == "Scope" &&
            row.ScopeType == "Folder" &&
            string.Equals(row.Url, RootPath + "/Small", StringComparison.OrdinalIgnoreCase)).ToArray();
        smallScopes.Should().NotBeEmpty();
        foreach (ClassicPageDiscovery smallScope in smallScopes)
        {
            rows.Should().Contain(row =>
                row.RowType == "Gap" &&
                (row.RecordKey.Contains(smallScope.RecordKey, StringComparison.Ordinal) ||
                 row.ParentScopeKey == smallScope.RecordKey) &&
                (row.ErrorCodes ?? string.Empty).Contains(DiscoveryGapCodes.ChangedDuringScan, StringComparison.Ordinal));
        }
        rows.Where(row => row.RowType == "Page").Select(row => row.Url)
            .Should()
            .Contain(RootPath + "/Healthy/ok.aspx");
        files.Single(file => file.ServerRelativeUrl == RootPath + "/Healthy/ok.aspx")
            .FolderUniqueId.Should().Be(healthyId);
        BuildTestSummary(rows).DiscoveryStatus.Should().Be("Unknown");
        counted.Locations.Should().BeGreaterThan(0);
    }

    /// <summary>Builds a Summary row from RunDiscoveryEngineAsync rows with a SiteSelection root scope.</summary>
    private static DiscoveryEvidence BuildTestSummary(IReadOnlyList<ClassicPageDiscovery> rows)
    {
        Guid scan = rows[0].ScanId;
        DiscoveryEvidence selection = new()
        {
            ScanId = scan,
            SiteUrl = "",
            WebUrl = "",
            RecordKey = "assessment:site-selection",
            RowType = DiscoveryRowType.Scope,
            ScopeType = "SiteSelection",
            DiscoveryStatus = "Complete",
            ObservedChildCount = 1,
        };
        DiscoveryEvidence[] all = new[] { selection }
            .Concat(rows.Select(DiscoveryEvidenceMapper.FromLegacy))
            .ToArray();
        return DiscoveryEvidenceRules.BuildCoverage(scan, all, DateTime.UtcNow);
    }

    /// <summary>
    /// The library of the first test: a root with a page, a page served from a template and a document, a small folder
    /// with a page, and Forms. Above the threshold its root's listings are refused and its items answer by ID range;
    /// below it, each folder is listed.
    /// </summary>
    private static FolderFactory LibraryFixture(bool large)
    {
        FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, 1, 101) };
        factory.Client.Files[RootPath + "/Forms"] = new[] { FileRow(9, RootPath + "/Forms/AllItems.aspx") };
        if (large)
        {
            factory.Client.LargeFolders.Add(RootPath);
            factory.Client.Items.AddRange(new[]
            {
                ItemRow(1, RootPath + "/root-1.aspx"),
                ItemRow(2, RootPath + "/few", folder: true),
                ItemRow(3, RootPath + "/few/few-1.aspx"),
                ItemRow(4, RootPath + "/ghosted.aspx", status: 1),
                ItemRow(5, RootPath + "/report.docx"),
            });
            factory.Client.FileDetails[RootPath + "/ghosted.aspx"] = JsonSerializer.SerializeToElement(
                new
                {
                    UniqueId = Guid.Parse("dddddddd-0000-0000-0000-000000000004"),
                    CustomizedPageStatus = 1,
                    Length = "12",
                    Properties = new Dictionary<string, string> { ["vti_x005f_setuppath"] = @"SiteTemplates\STS\default.aspx" },
                });
        }
        else
        {
            factory.Client.Files[RootPath] = new[]
            {
                FileRow(1, RootPath + "/root-1.aspx"),
                GhostedFileRow(4, RootPath + "/ghosted.aspx", @"SiteTemplates\STS\default.aspx"),
                FileRow(5, RootPath + "/report.docx"),
            };
            factory.Client.Folders[RootPath] = new[] { FolderRow(RootPath + "/few"), FolderRow(RootPath + "/Forms") };
            factory.Client.Files[RootPath + "/few"] = new[] { FileRow(3, RootPath + "/few/few-1.aspx") };
        }

        return factory;
    }
}
