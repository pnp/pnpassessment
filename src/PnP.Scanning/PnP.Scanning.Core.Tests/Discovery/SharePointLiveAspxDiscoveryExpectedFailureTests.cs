using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Collection.Discovery;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Discovery;
using PnP.Scanning.Core.Storage;
using System.Text.Json;
using Xunit;

namespace PnP.Scanning.Core.Tests.Discovery;

/// <summary>
/// Requests SharePoint is known to refuse are not sent: the forms of the User Information List are excluded by rule, and a
/// folder outside any list is listed without the list item expand.
/// </summary>
public sealed partial class SharePointLiveAspxDiscoveryProviderTests
{
    private const string WebPath = "/sites/a";
    private const string UsersPath = "/sites/a/_catalogs/users";
    private static readonly Guid UsersListId = Guid.Parse("12121212-1212-1212-1212-121212121212");

    /// <summary>The forms scope of the User Information List names the rule, is not required and sends no request.</summary>
    [Fact]
    public async Task User_information_list_forms_are_excluded_by_rule_and_never_requested()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath), UserInformationListRow() };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var result = await TraverseAsync(provider);

        DiscoveryScopeRegistration[] forms =
            result.Scopes.Where(scope => scope.Metadata["role"] == "forms").ToArray();
        forms.Should().HaveCount(2);
        DiscoveryScopeRegistration users =
            forms.Single(scope => scope.Metadata["listId"] == UsersListId.ToString("D"));
        users.Required.Should().BeFalse();
        users.ExclusionRuleId.Should().Be(AspxSystemListFormsPolicy.RuleId);
        users.ExclusionRuleVersion.Should().Be(AspxSystemListFormsPolicy.RuleVersion);
        users.ExclusionApprovalRef.Should().Be(AspxSystemListFormsPolicy.ReviewRef);
        users.Metadata["exclusionReasonCode"].Should().Be(AspxSystemListFormsPolicy.ReasonCode);
        forms.Single(scope => scope.Metadata["listId"] == ListId.ToString("D")).Required.Should().BeTrue();
        factory.Client.Requests.Should()
            .NotContain(uri => IsFormsRequest(uri, UsersListId))
            .And.Contain(uri => IsFormsRequest(uri, ListId));
        (await ReadBatchesAsync(provider, users)).Should()
            .ContainSingle()
            .Which.TerminalOutcome.Should()
            .Be(DiscoveryTerminalOutcome.PolicyExcluded);
        factory.Client.Requests.Should().NotContain(uri => IsFormsRequest(uri, UsersListId));
    }

    /// <summary>The engine writes the excluded forms as one PolicyExcluded scope row naming the rule, and no failure.</summary>
    [Fact]
    public async Task Discovery_engine_writes_the_user_information_list_forms_as_one_policy_excluded_row()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath), UserInformationListRow() };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);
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
        ClassicPageDiscovery excluded = rows.Should()
            .ContainSingle(row => row.DiscoveryStatus == "PolicyExcluded")
            .Which;
        excluded.RowType.Should().Be("Scope");
        excluded.ObservationMethod.Should().Be(nameof(DiscoverySourceKind.ListFormBackingFiles));
        excluded.ListId.Should().Be(UsersListId);
        excluded.ErrorCodes.Should().BeNullOrEmpty();
        using (JsonDocument evidence = JsonDocument.Parse(excluded.EvidenceJson))
        {
            evidence.RootElement.GetProperty("exclusionRuleId").GetString().Should()
                .Be(AspxSystemListFormsPolicy.RuleId);
            evidence.RootElement.GetProperty("exclusionRuleVersion").GetString().Should().Be("v2");
            evidence.RootElement.GetProperty("exclusionReasonCode").GetString().Should()
                .Be(AspxSystemListFormsPolicy.ReasonCode);
        }

        // The views of the list are still read; only its forms request is not sent.
        string usersForms = $"/_api/web/lists(guid'{UsersListId:D}')/Forms";
        rows.Should()
            .NotContain(row => row.RowType == "Pagination" &&
                               (row.Url ?? string.Empty).Contains(usersForms, StringComparison.OrdinalIgnoreCase));
        rows.Should()
            .Contain(row => row.RowType == "Pagination" &&
                            (row.Url ?? string.Empty).Contains(
                                $"/_api/web/lists(guid'{UsersListId:D}')/Views",
                                StringComparison.OrdinalIgnoreCase));
        rows.Should()
            .NotContain(row => row.RowType == "Reference" &&
                               (row.DiscoveryStatus == "Failed" || row.DiscoveryStatus == "Unknown"));
        rows.Should()
            .NotContain(row => row.ObservationMethod == "AllListFormsAuthority" &&
                               (row.DiscoveryStatus == "Failed" || row.DiscoveryStatus == "Unknown" ||
                                row.DiscoveryStatus == "Denied"));
    }

    /// <summary>
    /// The root folder of a web belongs to no list: its first listing asks for the property bag without the list item,
    /// keeps the setup path and completes where the list item expand is refused. A library folder keeps the expand.
    /// </summary>
    [Fact]
    public async Task Folder_outside_any_list_keeps_its_setup_path_without_the_list_item_expand()
    {
        using FolderFactory factory = new FolderFactory();
        // As SharePoint does outside a list, the stand-in refuses every listing that expands the list item.
        factory.Client.DenyExpandedFiles = true;
        factory.Client.Files[WebPath] = new[]
        {
            GhostedFileRow(31, WebPath + "/default.aspx", @"SiteTemplates\STS\default.aspx"),
        };
        factory.Client.Files[RootPath] = new[] { FileRow(1, RootPath + "/page.aspx") };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        var result = await TraverseAsync(provider);

        result.Records.Should()
            .ContainSingle(record => record.PhysicalLocator == WebPath + "/default.aspx")
            .Which.SetupPath.Should()
            .Be(@"SiteTemplates\STS\default.aspx");
        factory.Client.Requests.Where(uri => uri.AbsolutePath.EndsWith("/RootFolder/Files", StringComparison.Ordinal))
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(uri => !uri.Query.Contains("ListItemAllFields", StringComparison.Ordinal) &&
                                    Uri.UnescapeDataString(uri.Query)
                                        .Contains("$expand=Properties", StringComparison.Ordinal));
        DiscoveryScopeRegistration webRoot =
            result.Scopes.Single(scope => scope.Metadata["role"] == "web-root-folder");
        IReadOnlyList<AspxSurfaceDenominatorRow> surfaces = provider.ReferenceCollector.ReadSurfaceEvidence();
        surfaces.Should()
            .Contain(surface => surface.SurfaceId == "files:" + webRoot.ScopeKey &&
                                surface.TerminalOutcome == DiscoveryTerminalOutcome.Complete);
        surfaces.Should().NotContain(surface => surface.SurfaceId == "physical-files:" + webRoot.ScopeKey);
        factory.Client.Requests.Should()
            .Contain(uri => FolderPath(uri) == RootPath &&
                            uri.Query.Contains("ListItemAllFields", StringComparison.Ordinal));
        result.Records.Should().Contain(record => record.PhysicalLocator == RootPath + "/page.aspx");
    }

    /// <summary>
    /// Until the lists of the web were read completely, a folder that matches no list root may still be a library
    /// folder, so its first listing keeps the list item expand.
    /// </summary>
    [Fact]
    public async Task Folder_that_matches_no_list_keeps_the_list_item_expand_when_the_lists_were_not_read()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.DenyLists = true;
        factory.Client.Files[WebPath] = new[] { FileRow(31, WebPath + "/default.aspx") };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        DiscoveryScopeRegistration webRoot = await WebRootAsync(provider);
        List<RawDiscoveryBatch> batches = await ReadBatchesAsync(provider, webRoot);

        batches.SelectMany(batch => batch.Records).Should().ContainSingle();
        factory.Client.Requests.Where(uri => uri.AbsolutePath.EndsWith("/RootFolder/Files", StringComparison.Ordinal))
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(uri => uri.Query.Contains("ListItemAllFields", StringComparison.Ordinal));
    }

    /// <summary>Recognizes the REST forms request of one list.</summary>
    private static bool IsFormsRequest(Uri uri, Guid listId) =>
        uri.AbsolutePath.EndsWith("/Forms", StringComparison.Ordinal) &&
        Uri.UnescapeDataString(uri.AbsoluteUri).Contains(listId.ToString("D"), StringComparison.OrdinalIgnoreCase);

    /// <summary>Builds the User Information List as the all-lists request returns it.</summary>
    private static JsonElement UserInformationListRow() =>
        JsonSerializer.SerializeToElement(
            new
            {
                Id = UsersListId,
                Title = "User Information List",
                BaseType = 0,
                BaseTemplate = AspxSystemListFormsPolicy.UserInformationListTemplate,
                Hidden = true,
                IsCatalog = true,
                RootFolder = new
                {
                    ServerRelativeUrl = UsersPath,
                    UniqueId = Guid.Parse("13131313-1313-1313-1313-131313131313"),
                },
            });

    /// <summary>Builds a file SharePoint serves from a template, with its setup path in the property bag.</summary>
    private static JsonElement GhostedFileRow(int id, string path, string setupPath) =>
        JsonSerializer.SerializeToElement(
            new
            {
                UniqueId = Guid.Parse("cccccccc-cccc-cccc-cccc-" + id.ToString("D12")),
                Name = path[(path.LastIndexOf('/') + 1)..],
                ServerRelativeUrl = path,
                CustomizedPageStatus = "Uncustomized",
                Properties = new Dictionary<string, string> { ["vti_x005f_setuppath"] = setupPath },
            });
}
