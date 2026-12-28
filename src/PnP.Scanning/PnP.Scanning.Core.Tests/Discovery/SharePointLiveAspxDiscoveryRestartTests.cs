using FluentAssertions;
using PnP.Scanning.Core.ClassicPages.Collection.Discovery;
using PnP.Scanning.Core.Discovery;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using System.Text.Json;
using Xunit;

namespace PnP.Scanning.Core.Tests.Discovery;

/// <summary>
/// A first listing that was cut short or ended without a known result is followed by another read of its folder: the
/// second listing, or for a folder of a list the read of the list by item ID ranges. When that read completes, the first
/// listing is Recovered and names it.
/// </summary>
public sealed partial class SharePointLiveAspxDiscoveryProviderTests
{
    /// <summary>A first listing cut short (a timeout) is followed by the second listing, which recovers it.</summary>
    [Fact]
    public async Task A_first_listing_cut_short_is_followed_by_the_second_listing_and_recovered()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.FolderResponse = uri =>
        {
            bool files = uri.AbsolutePath.EndsWith("/Files", StringComparison.Ordinal);
            bool root = FolderPath(uri) == RootPath;
            if (files && root && uri.Query.Contains("ListItemAllFields", StringComparison.Ordinal))
                return FixturePage(
                    uri,
                    Array.Empty<JsonElement>(),
                    DiscoveryTerminalOutcome.Truncated,
                    "json_response_timeout");
            return FixturePage(
                uri,
                files && root && QueryNumber(uri, "$skip", 0) == 0
                    ? new[] { FileRow(1, RootPath + "/page.aspx") }
                    : Array.Empty<JsonElement>());
        };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, _, _) = await RunDiscoveryEngineAsync(provider);

        rows.Should().Contain(row => row.RowType == "Page" && row.Url == RootPath + "/page.aspx");
        ClassicPageDiscovery first = FirstListing(rows);
        first.DiscoveryStatus.Should().Be(AssessmentWebDiscovery.RecoveredStatus);
        first.ErrorDetail.Should().Contain("was cut short");
        rows.Should()
            .Contain(row => row.ScopeType == "Surface" &&
                            row.ObservationMethod == IncompleteListingRules.SecondFileListing &&
                            row.DiscoveryStatus == "Complete");
    }

    /// <summary>
    /// A first listing of a list's folder that ended without a known result (its paging token repeated) is read again by
    /// item ID ranges, which do not depend on a paging token; the listing is Recovered.
    /// </summary>
    [Fact]
    public async Task A_first_listing_of_a_list_folder_without_a_known_result_is_read_again_by_item_id_ranges()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Items.Add(ItemRow(1, RootPath + "/page.aspx"));
        factory.Client.FolderResponse = uri =>
            uri.AbsolutePath.EndsWith("/Files", StringComparison.Ordinal) && FolderPath(uri) == RootPath
                ? FixturePage(
                    uri,
                    Array.Empty<JsonElement>(),
                    DiscoveryTerminalOutcome.Unknown,
                    "file_page_continuation_invalid")
                : FixturePage(uri, Array.Empty<JsonElement>());
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, _, _) = await RunDiscoveryEngineAsync(provider);

        rows.Should().Contain(row => row.RowType == "Page" && row.Url == RootPath + "/page.aspx");
        ClassicPageDiscovery first = FirstListing(rows);
        first.DiscoveryStatus.Should().Be(AssessmentWebDiscovery.RecoveredStatus);
        first.ErrorDetail.Should().Contain("ended without a known result").And.Contain("item ID ranges");
        rows.Should().NotContain(row => row.ObservationMethod == IncompleteListingRules.SecondFileListing);
        factory.Client.Requests.Should().Contain(uri => uri.AbsolutePath.EndsWith("/items", StringComparison.Ordinal));
    }

    /// <summary>
    /// The first listing of the list's root folder: the row whose request is that folder's Files. The list's
    /// applicability row names the same adapter, so the request tells the two apart.
    /// </summary>
    private static ClassicPageDiscovery FirstListing(IEnumerable<ClassicPageDiscovery> rows) =>
        rows.Single(row => row.ScopeType == "Surface" &&
                           row.ObservationMethod == "ListRootFilesAuthority" &&
                           Uri.TryCreate(row.Url, UriKind.Absolute, out Uri request) &&
                           request.AbsolutePath.EndsWith("/Files", StringComparison.Ordinal) &&
                           FolderPath(request) == RootPath);
}
