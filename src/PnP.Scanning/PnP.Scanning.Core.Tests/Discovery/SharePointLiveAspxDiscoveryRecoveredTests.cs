using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Collection.Discovery;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Discovery;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using System.Text.Json;
using Xunit;

namespace PnP.Scanning.Core.Tests.Discovery;

/// <summary>
/// A first file listing that the second listing of the same folder recovered is written as Recovered, and a file found
/// by the second listing alone says that its setup path was not read.
/// </summary>
public sealed partial class SharePointLiveAspxDiscoveryProviderTests
{
    /// <summary>
    /// The lists of the web are not read, so the folders keep the list item expand, which the stand-in refuses as
    /// SharePoint does outside a list. Each first listing is written as Recovered with its refused pages, names the
    /// completed second listing and is no gap; the refused lists read stays a gap.
    /// </summary>
    [Fact]
    public async Task Discovery_engine_writes_a_first_listing_the_second_listing_completed_as_recovered()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.DenyLists = true;
        factory.Client.DenyExpandedFiles = true;
        factory.Client.Files[WebPath] = new[]
        {
            FileRow(31, WebPath + "/default.aspx"),
            FileRowWithStatus(32, WebPath + "/authored.aspx", "None"),
        };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, files, counted) = await RunDiscoveryEngineAsync(provider);

        ClassicPageDiscovery[] firstListings = rows.Where(row => row.ScopeType == "Surface" &&
                                                                 row.ObservationMethod ==
                                                                 "DocumentLibraryFilesAuthority")
            .ToArray();
        firstListings.Should().NotBeEmpty().And.OnlyContain(row => row.DiscoveryStatus == "Recovered");
        foreach (ClassicPageDiscovery first in firstListings)
        {
            first.ErrorCodes.Should().Contain(AssessmentWebDiscovery.RecoveredCode);
            string secondKey;
            using (JsonDocument evidence = JsonDocument.Parse(first.EvidenceJson))
                secondKey = evidence.RootElement.GetProperty("recoveredByRecordKey").GetString();
            ClassicPageDiscovery second = rows.Single(row => row.RecordKey == secondKey);
            second.ObservationMethod.Should().Be(IncompleteListingRules.SecondFileListing);
            second.ParentScopeKey.Should().Be(first.ParentScopeKey);
            second.DiscoveryStatus.Should().BeOneOf("Complete", "Empty");
        }

        rows.Where(row => row.RowType == "Pagination" &&
                          (row.Url ?? string.Empty).Contains("/Files", StringComparison.Ordinal) &&
                          (row.Url ?? string.Empty).Contains("ListItemAllFields", StringComparison.Ordinal))
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(row => row.DiscoveryStatus == "Recovered");

        // A real gap is still a gap: the refused lists read is counted, the recovered listings are not.
        rows.Should().Contain(row => row.ObservationMethod == "AllListsAuthority" && row.DiscoveryStatus == "Denied");
        int open = rows.Count(row => (row.RowType == "Scope" || row.RowType == "Gap") &&
                                     row.DiscoveryStatus is not ("Complete" or "Empty" or "PolicyExcluded" or
                                         "Recovered"));
        open.Should().BeGreaterThan(0);
        // Each location is counted once, however many of its rows stayed open.
        counted.Locations.Should().BeInRange(1, open);

        // The second listing did not ask for the property bag: a file served from a template says its setup path was
        // not read; a file SharePoint never served from a template has none to read.
        ClassicPageDiscovery ghosted = rows.Single(row => row.RowType == "Page" && row.Url == WebPath + "/default.aspx");
        ghosted.SetupPath.Should().BeNullOrEmpty();
        ghosted.ErrorCodes.Should().Contain(SetupPathEvidence.NotReadCode);
        ClassicPageDiscovery authored =
            rows.Single(row => row.RowType == "Page" && row.Url == WebPath + "/authored.aspx");
        (authored.ErrorCodes ?? string.Empty).Should().NotContain(SetupPathEvidence.NotReadCode);
        files.Single(file => file.ServerRelativeUrl == WebPath + "/default.aspx").FileErrorCodes.Should()
            .Be(SetupPathEvidence.NotReadCode);
        files.Single(file => file.ServerRelativeUrl == WebPath + "/authored.aspx").FileErrorCodes.Should().BeNull();
    }

    /// <summary>
    /// Once the lists were read, the first listing of the web's root folder completes without the list item expand: it
    /// is not Recovered, and its file keeps the setup path with no mark.
    /// </summary>
    [Fact]
    public async Task Discovery_engine_keeps_the_setup_path_unmarked_when_the_first_listing_completes()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.DenyExpandedFiles = true;
        factory.Client.Files[WebPath] = new[]
        {
            GhostedFileRow(31, WebPath + "/default.aspx", @"SiteTemplates\STS\default.aspx"),
        };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var (rows, files, _) = await RunDiscoveryEngineAsync(provider);

        rows.Where(row => row.ScopeType == "Surface" &&
                          (row.Url ?? string.Empty).Contains("/RootFolder/Files", StringComparison.Ordinal))
            .Should()
            .ContainSingle()
            .Which.DiscoveryStatus.Should()
            .Be("Complete");
        // A page of a listing followed by another page is Continued, never Pending: nothing is left to do for it.
        rows.Should().NotContain(row => row.RowType == "Pagination" && row.DiscoveryStatus == "Pending");
        ClassicPageDiscovery page = rows.Single(row => row.RowType == "Page" && row.Url == WebPath + "/default.aspx");
        page.SetupPath.Should().Be(@"SiteTemplates\STS\default.aspx");
        (page.ErrorCodes ?? string.Empty).Should().NotContain(SetupPathEvidence.NotReadCode);
        files.Single(file => file.ServerRelativeUrl == WebPath + "/default.aspx").FileErrorCodes.Should().BeNull();
    }

    /// <summary>Runs the discovery engine for the web on an in-memory database and reads back what it wrote.</summary>
    private static async Task<(List<ClassicPageDiscovery> Rows, List<SPFile> Files, ReportManager.IncompleteListings
        Counted)> RunDiscoveryEngineAsync(SharePointLiveAspxDiscoveryProvider provider)
    {
        await using SqliteConnection connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        DbContextOptions<ScanContext>
            options = new DbContextOptionsBuilder<ScanContext>().UseSqlite(connection).Options;
        using ScanContext context = new ScanContext(options);
        await context.Database.MigrateAsync();
        Guid scanId = Guid.NewGuid();
        AssessmentDiscoveryWriter writer = new AssessmentDiscoveryWriter(() => new ScanContext(options));

        await new AssessmentWebDiscovery(scanId, WebUrl.AbsoluteUri, "/", writer).RunAsync(
            provider,
            CancellationToken.None);

        List<ClassicPageDiscovery> rows = await context.ClassicPageDiscoveries.AsNoTracking()
            .Where(row => row.ScanId == scanId)
            .ToListAsync();
        List<SPFile> files = await context.SPFiles.AsNoTracking().Where(file => file.ScanId == scanId).ToListAsync();
        ReportManager.IncompleteListings counted = await ReportManager.CountIncompleteListingsAsync(context, scanId);
        return (rows, files, counted);
    }

    /// <summary>Builds a file row with the given customization status and no property bag.</summary>
    private static JsonElement FileRowWithStatus(int id, string path, string status) =>
        JsonSerializer.SerializeToElement(
            new
            {
                UniqueId = Guid.Parse("cccccccc-cccc-cccc-cccc-" + id.ToString("D12")),
                Name = path[(path.LastIndexOf('/') + 1)..],
                ServerRelativeUrl = path,
                CustomizedPageStatus = status,
            });
}
