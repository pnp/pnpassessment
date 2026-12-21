using FluentAssertions;
using PnP.Scanning.Core.ClassicPages.Collection.Discovery;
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
