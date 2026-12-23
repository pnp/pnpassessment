#nullable enable
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.ClassicPages;
using PnP.Scanning.Core.ClassicPages.Analysis.Audit;
using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Orchestration;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;
using Xunit;

namespace PnP.Scanning.Core.Tests.Pipeline;

/// <summary>
/// Covers real-world Microsoft Graph Purview Unified Audit Log objectId and record quirks (#197):
/// legacy http:// URLs, non-default ports, userinfo, server-relative paths across single- and multi-authority
/// (SPO + OneDrive / Multi-Geo) tenants, special SharePoint filename characters, non-string JSON tokens, and
/// malformed locators persisted by earlier versions.
/// </summary>
public sealed class ClassicPageAuditPurviewTests
{
    [Theory]
    [InlineData("http://contoso.sharepoint.com/sites/a/SitePages/Home.aspx")]
    [InlineData("HTTP://contoso.sharepoint.com/sites/a/SitePages/Home.aspx")]
    [InlineData("https://contoso.sharepoint.com:8443/sites/a/SitePages/Home.aspx")]
    [InlineData("https://contoso.sharepoint.com:8080/sites/a/SitePages/Home.aspx")]
    [InlineData("https://user@contoso.sharepoint.com/sites/a/SitePages/Home.aspx")]
    [InlineData("https://user:pass@contoso.sharepoint.com/sites/a/SitePages/Home.aspx")]
    [InlineData("//contoso.sharepoint.com/sites/a/SitePages/Home.aspx")]
    [InlineData("/\\contoso.sharepoint.com/sites/a/SitePages/Home.aspx")]
    [InlineData("\\sites\\a\\SitePages\\Home.aspx")]
    [InlineData("sites/a/SitePages/Home.aspx")]
    [InlineData("https:///sites/a/SitePages/Home.aspx")]
    [InlineData("https://[invalid-host/sites/a/SitePages/Home.aspx")]
    [InlineData("file:///C:/sites/a/SitePages/Home.aspx")]
    [InlineData("javascript:alert('Home.aspx')")]
    [InlineData("00000000-0000-0000-0000-000000000001")]
    [InlineData("SharePoint")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://contoso.sharepoint.com/sites/a/Documents/report.docx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/Documents/report.docx?next=Home.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/SitePages/Report #1.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/../b/SitePages/Home.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/./SitePages/Home.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/%2e%2e/b/SitePages/Home.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/.%2e/b/SitePages/Home.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/%2E./b/SitePages/Home.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/%2e/SitePages/Home.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/%5cHome.aspx")]
    [InlineData("https:\\\\contoso.invalid/sites/a/Home.aspx?Source=https://other.invalid/sites/b/Other.aspx")]
    [InlineData("https:\\\\contoso.invalid/sites/a/Home.aspx")]
    [InlineData("https://contoso.invalid\\sites/a/Home.aspx")]
    [InlineData("https://contoso.invalid\\sites/a/Home.aspx?Source=https://other.invalid/sites/b/Other.aspx")]
    [InlineData(" https://contoso.sharepoint.com/sites/a/SitePages/Home.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/SitePages/Home.aspx ")]
    [InlineData("/sites/a/SitePages/Home.aspx ")]
    [InlineData("https://contoso.sharepoint.com/sites/a/.\t./b/SitePages/Home.aspx")]
    [InlineData("https://contoso.invalid:443//sites/a/SitePages/Home.aspx")]
    [InlineData("https://contoso.invalid//sites/a/SitePages/Home.aspx")]
    [InlineData("/sites/a/../b/SitePages/Home.aspx")]
    [InlineData("/sites/a/./SitePages/Home.aspx")]
    [InlineData("/sites/a/%2e%2e/b/SitePages/Home.aspx")]
    [InlineData("/sites/a/.%2e/b/SitePages/Home.aspx")]
    [InlineData("/sites/a/%2e/SitePages/Home.aspx")]
    [InlineData("/sites/a/%5CHome.aspx")]
    public void Parse_ignores_non_https_malformed_and_non_aspx_purview_object_ids(string objectId)
    {
        string body = JsonSerializer.Serialize(new
        {
            value = new[]
            {
                new { operation = "ClassicPageViewed", objectId, userId = "alice@contoso.invalid" },
            },
        });

        ClassicAuditPageStats[] stats = ClassicPageAuditAnalysis.Parse(body);
        Assert.Empty(stats);
    }

    [Theory]
    [InlineData("https://contoso.sharepoint.com/SitePages/Home.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/SitePages/My%20Page.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/SitePages/My Page.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/caf\u00e9/SitePages/\u9875\u9762.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/SitePages/Q1%20100%25%20%231.aspx")]
    [InlineData("https://contoso.sharepoint.com/sites/a/Lists/Posts/Post.aspx?ID=42&Source=A#Top")]
    [InlineData("https://contoso.sharepoint.com/sites/a/SitePages/Home.aspx?Source=https://other.invalid/sites/b/Other.aspx")]
    [InlineData("https://contoso.sharepoint.com:443/sites/a/SitePages/Explicit443.aspx")]
    [InlineData("/sites/a/SitePages/Relative.aspx")]
    [InlineData("/sites/a/Lists/Posts/Post.aspx?ID=7&Source=B")]
    public void Parse_retains_valid_https_and_server_relative_sharepoint_aspx_locators(string objectId)
    {
        string body = JsonSerializer.Serialize(new
        {
            value = new[]
            {
                new { operation = "ClassicPageViewed", objectId, userId = "Alice@contoso.invalid" },
                new { operation = "ClassicPageEdited", objectId, userId = "alice@contoso.invalid" },
                new { operation = "ClassicPageCreated", objectId, userId = "bob@contoso.invalid" },
            },
        });

        ClassicAuditPageStats[] stats = ClassicPageAuditAnalysis.Parse(body);
        ClassicAuditPageStats entry = Assert.Single(stats);
        Assert.Equal(objectId, entry.PageUrl);
        Assert.Equal(1, entry.Views);
        Assert.Equal(1, entry.Edits);
        Assert.Equal(1, entry.Creates);
        Assert.Equal(2, entry.UserHashes.Length);
    }

    [Fact]
    public void Parse_skips_malformed_or_non_string_json_record_fields_without_throwing()
    {
        const string body =
            """
            {
              "value": [
                null,
                42,
                "raw-string",
                { "operation": null, "objectId": "https://contoso.sharepoint.com/sites/a/Home.aspx", "userId": "u1" },
                { "operation": 123, "objectId": "https://contoso.sharepoint.com/sites/a/Home.aspx", "userId": "u1" },
                { "operation": "ClassicPageViewed", "objectId": null, "userId": "u1" },
                { "operation": "ClassicPageViewed", "objectId": 999, "userId": "u1" },
                { "operation": "ClassicPageViewed", "objectId": { "nested": true }, "userId": "u1" },
                { "operation": "ClassicPageViewed", "objectId": "https://contoso.sharepoint.com/sites/a/Valid.aspx", "userId": null },
                { "operation": "ClassicPageViewed", "objectId": "https://contoso.sharepoint.com/sites/a/Valid.aspx", "userId": { "bad": 1 } },
                { "operation": "ClassicPageViewed", "objectId": "https://contoso.sharepoint.com/sites/a/Valid.aspx", "userId": "alice@contoso.invalid" }
              ]
            }
            """;

        ClassicAuditPageStats[] stats = ClassicPageAuditAnalysis.Parse(body);
        ClassicAuditPageStats valid = Assert.Single(stats);
        Assert.Equal("https://contoso.sharepoint.com/sites/a/Valid.aspx", valid.PageUrl);
        Assert.Equal(3, valid.Views);
        Assert.Single(valid.UserHashes);
    }

    [Fact]
    public async Task Multi_authority_tenant_skips_ambiguous_server_relative_audit_locators_without_crashing()
    {
        // Multi-authority tenant (e.g. SharePoint + OneDrive -my.sharepoint.com, or Multi-Geo):
        // an absolute HTTPS audit locator still attributes cleanly, while a server-relative /sites/... locator
        // cannot be tied to a unique host and is skipped + logged instead of throwing SnapshotIntegrityException.
        using StoreCase data = new("audit-multi-authority");
        ClassicContentFixture source = new()
        {
            AuditStatus = "succeeded",
            AuditBody = JsonSerializer.Serialize(new
            {
                value = new[]
                {
                    new
                    {
                        operation = "ClassicPageViewed",
                        objectId = "https://contoso.sharepoint.com/sites/a/SitePages/Home.aspx",
                        userId = "u1",
                    },
                    new
                    {
                        operation = "ClassicPageViewed",
                        objectId = "/sites/a/SitePages/AmbiguousRelative.aspx",
                        userId = "u2",
                    },
                },
            }),
        };

        PipelineCoordinator coordinator = new(
            data.Store,
            ClassicPageModule.Registry(source.OpenAsync),
            new ForbiddenOnlineEnvironment());
        StartRequest start = ClassicContentFixture.Request().CollectionOptions;
        start.Properties.Remove(start.Properties.First(p => p.Property == "skipusageinformation"));
        start.Properties.Add(new PropertyRequest { Property = "skipusageinformation", Type = "System.Boolean", Value = "False" });
        PhaseReply ticket = await coordinator.StartPipelineAsync(
            new() { Collection = new() { Module = ClassicPageModule.Key, ParametersJson = VersionedJson.Empty.Json, CollectionOptions = start } });
        Guid assessment = Guid.Parse(ticket.AssessmentId);
        Assert.Equal(ScanStatus.Finished, await coordinator.WaitForCompletionAsync(assessment));

        // Inject a second authority (OneDrive -my.sharepoint.com) into the published scope row and re-materialize
        // to simulate a multi-authority tenant receiving a server-relative audit record.
        Guid analysisRunId;
        using (ScanContext db = data.Store.CreateContext(assessment))
        {
            AnalysisRunRow run = await db.AnalysisRuns.SingleAsync();
            analysisRunId = run.AnalysisRunId;
            await db.Properties.Where(p => p.ScanId == assessment &&
                                           (p.Name == "ClassicMaterializedRunId" || p.Name == "ClassicMaterializedReportDigest"))
                .ExecuteDeleteAsync();

            AnalysisReportRowEntry scopeRow = await db.AnalysisReportRows
                .SingleAsync(r => r.AnalysisRunId == analysisRunId && r.Kind == ClassicCompatibility.ScopeKind);
            ClassicCompatibilityScopePayload scopePayload =
                new VersionedJson(scopeRow.PayloadJson).DeserializeValue<ClassicCompatibilityScopePayload>()!;
            ClassicCollectionScope multiAuthorityScope = scopePayload.Scope with
            {
                SiteCollectionUrls =
                [
                    .. scopePayload.Scope.SiteCollectionUrls,
                    "https://contoso-my.sharepoint.com/personal/alice_contoso_com",
                ],
            };
            scopeRow.PayloadJson = VersionedJson.From(scopePayload with { Scope = multiAuthorityScope }).Json;
            await db.SaveChangesAsync();

            AnalysisReportRowEntry[] ordered = await db.AnalysisReportRows.AsNoTracking()
                .Where(x => x.AnalysisRunId == analysisRunId)
                .OrderBy(x => x.Kind)
                .ThenBy(x => x.RowKey)
                .ToArrayAsync();
            run.ReportDigest = AnalysisReportDigest.Compute(
                ordered.Select(r => new AnalysisReportRow(
                    r.Kind,
                    r.RowKey,
                    r.Ordinal,
                    new VersionedJson(r.PayloadJson))).ToArray());
            await db.SaveChangesAsync();
        }

        await data.Store.MaterializeClassicAsync(assessment, analysisRunId, CancellationToken.None);

        using ScanContext verify = data.Store.CreateContext(assessment, readOnly: true);
        ClassicPageAuditUsage[] rows = await verify.ClassicPageAuditUsages.AsNoTracking().ToArrayAsync();
        Assert.Contains(rows, r => r.PageUrl == "/sites/a/SitePages/Home.aspx" && r.AuditViewsCount == 1);
        Assert.DoesNotContain(rows, r => r.PageUrl.Contains("AmbiguousRelative.aspx", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(rows, r => r.SiteUrl == "https://contoso-my.sharepoint.com/personal/alice_contoso_com" &&
                                   r.PageUrl == "/personal/alice_contoso_com");
    }

    [Fact]
    public void ResolveOwnerSite_assigns_longest_matching_site_prefix_including_root_site()
    {
        Dictionary<string, string> lookup = PipelineStore.BuildSitePrefixLookup(
        [
            "https://contoso.sharepoint.com",
            "https://contoso.sharepoint.com/sites/eng",
            "https://contoso.sharepoint.com/sites/eng-archive",
        ]);

        Assert.Equal(
            "https://contoso.sharepoint.com",
            PipelineStore.ResolveOwnerSite("https://contoso.sharepoint.com/SitePages/Home.aspx", lookup));
        Assert.Equal(
            "https://contoso.sharepoint.com/sites/eng",
            PipelineStore.ResolveOwnerSite("https://contoso.sharepoint.com/sites/eng/SitePages/Home.aspx", lookup));
        Assert.Equal(
            "https://contoso.sharepoint.com/sites/eng-archive",
            PipelineStore.ResolveOwnerSite("https://contoso.sharepoint.com/sites/eng-archive/SitePages/Home.aspx?ID=1", lookup));
        Assert.Null(
            PipelineStore.ResolveOwnerSite("https://other.sharepoint.com/sites/eng/SitePages/Home.aspx", lookup));
        // Issue 6: Explicit default :443 authority canonicalizes to match declared https site prefix.
        Assert.Equal(
            "https://contoso.sharepoint.com/sites/eng",
            PipelineStore.ResolveOwnerSite("https://contoso.sharepoint.com:443/sites/eng/SitePages/Home.aspx", lookup));
        Assert.False(
            PipelineStore.TryNormalizeAuditLocator(
                "https://contoso.sharepoint.com/sites/eng/../eng-archive/SitePages/Home.aspx",
                "https://contoso.sharepoint.com",
                out _,
                out _));
        Assert.False(
            PipelineStore.TryNormalizeAuditLocator(
                "https://contoso.sharepoint.com/sites/eng/%2e%2e/eng-archive/SitePages/Home.aspx",
                "https://contoso.sharepoint.com",
                out _,
                out _));
        Assert.False(
            PipelineStore.TryNormalizeAuditLocator(
                "https://contoso.sharepoint.com/sites/eng/.%2e/eng-archive/SitePages/Home.aspx",
                "https://contoso.sharepoint.com",
                out _,
                out _));
        Assert.False(
            PipelineStore.TryNormalizeAuditLocator(
                "/sites/eng/%2E%2E/eng-archive/SitePages/Home.aspx",
                "https://contoso.sharepoint.com",
                out _,
                out _));
    }

    /// <summary>
    /// Issue 7: Unpaired escaped UTF-16 surrogates in Purview JSON strings (which pass JsonDocument.Parse with
    /// ValueKind.String but throw InvalidOperationException from GetString) are isolated per field/record.
    /// </summary>
    [Fact]
    public void Parse_isolates_unpaired_utf16_surrogates_in_objectId_operation_and_userId()
    {
        const string body =
            """
            {
              "value": [
                { "operation": "ClassicPageViewed", "objectId": "https://contoso.sharepoint.com/sites/a/\ud800.aspx", "userId": "u1" },
                { "operation": "Bad\ud800Op", "objectId": "https://contoso.sharepoint.com/sites/a/Valid.aspx", "userId": "u2" },
                { "operation": "ClassicPageViewed", "objectId": "https://contoso.sharepoint.com/sites/a/Valid.aspx", "userId": "bad\ud800user" },
                { "operation": "ClassicPageViewed", "objectId": "https://contoso.sharepoint.com/sites/a/Valid.aspx", "userId": "good@contoso.invalid" }
              ]
            }
            """;

        ClassicAuditPageStats[] stats = ClassicPageAuditAnalysis.Parse(body);
        ClassicAuditPageStats valid = Assert.Single(stats);
        Assert.Equal("https://contoso.sharepoint.com/sites/a/Valid.aspx", valid.PageUrl);
        Assert.Equal(2, valid.Views);
        Assert.Single(valid.UserHashes);
    }

    /// <summary>
    /// Issues 1 & 6: Multi-authority CSV export (streaming EphemeralAuditIndex and non-streaming SelectPages) applies
    /// the exact same authority-attribution and :443 canonicalization policy as SQLite materialization — never
    /// attributing an ambiguous server-relative event to either authority while attributing valid absolute and :443
    /// events only to their owning authority.
    /// </summary>
    [Fact]
    public async Task Csv_export_and_ephemeral_index_enforce_multi_authority_and_explicit_443_canonicalization()
    {
        string[] multiSites =
        [
            "https://contoso.sharepoint.com/sites/a",
            "https://contoso-my.sharepoint.com/sites/a",
        ];
        ClassicAuditPageStats[] stats =
        [
            new("/sites/a/SitePages/Home.aspx", 9, 0, 0, ["rel-user"]),
            new("https://contoso.sharepoint.com:443/sites/a/SitePages/Home.aspx", 3, 1, 2, ["abs-user"]),
            new("https://contoso.sharepoint.com/sites/a/../b/SitePages/Home.aspx", 7, 0, 0, ["dot-user"]),
        ];

        await using EphemeralAuditIndex index = await EphemeralAuditIndex.BuildFromStatsAsync(
            stats,
            multiSites,
            CancellationToken.None);

        AggregatedAuditUsage? spoHome = index.LookupAggregated(
            ClassicPageAuditAnalysis.LocatorKey("https://contoso.sharepoint.com/sites/a/SitePages/Home.aspx"),
            null);
        Assert.NotNull(spoHome);
        Assert.Equal(3, spoHome!.Value.Views);
        Assert.Equal(1, spoHome.Value.Creates);
        Assert.Equal(2, spoHome.Value.Edits);
        Assert.Equal(1, spoHome.Value.UniqueUsers);

        // Identical path on the second authority must NOT receive either the ambiguous relative event or SPO's event.
        AggregatedAuditUsage? oneDriveHome = index.LookupAggregated(
            ClassicPageAuditAnalysis.LocatorKey("https://contoso-my.sharepoint.com/sites/a/SitePages/Home.aspx"),
            null);
        Assert.Null(oneDriveHome);

        // Bare relative key must not be indexed when authorities are ambiguous.
        AggregatedAuditUsage? bareRelative = index.LookupAggregated(
            ClassicPageAuditAnalysis.LocatorKey("/sites/a/SitePages/Home.aspx"),
            null);
        Assert.Null(bareRelative);

        // Verify dot-segment traversal was rejected and not indexed.
        AggregatedAuditUsage? traversal = index.LookupAggregated(
            ClassicPageAuditAnalysis.LocatorKey("https://contoso.sharepoint.com/sites/a/../b/SitePages/Home.aspx"),
            null);
        Assert.Null(traversal);

        // Also verify non-streaming ClassicReportCsvProjection.SelectPages (UsageIndex.Create + ApplyUsageCore)
        // produces the exact same attribution across two authorities with identical page paths.
        Guid scanId = Guid.NewGuid();
        Guid spoSiteId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Guid odSiteId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        Guid spoWebId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        Guid odWebId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        Guid spoFileId = Guid.Parse("55555555-5555-5555-5555-555555555555");
        Guid odFileId = Guid.Parse("66666666-6666-6666-6666-666666666666");
        string aspxEvidence = JsonSerializer.Serialize(new PnP.Scanning.Core.ClassicPages.Contracts.Page.AspxPageEvidence(
            "Available", "hash", "Microsoft.SharePoint.WebPartPages.WebPartPage", "Declared", null, null, null,
            false, false, false, "Complete", DateTime.UnixEpoch));

        SPFile MakeFile(string siteUrl, Guid siteId, Guid webId, Guid fileId) => new()
        {
            ScanId = scanId,
            SiteCollectionId = siteId,
            WebId = webId,
            FileUniqueId = fileId,
            SiteUrl = siteUrl,
            WebUrl = "/",
            ServerRelativeUrl = "/sites/a/SitePages/Home.aspx",
            FileName = "Home.aspx",
            FileReadState = "Complete",
            CoverageState = "Observed",
            NoExecuteRaw = "0",
            AspxEvidenceJson = aspxEvidence,
            FirstObservedAtUtc = DateTime.UnixEpoch,
            ObservedAtUtc = DateTime.UnixEpoch,
        };

        PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow MakePage(string siteUrl, Guid siteId, Guid webId, Guid fileId) => new()
        {
            ScanId = scanId,
            Identity = PnP.Scanning.Core.ClassicPages.Contracts.Page.PageIdentity.File(siteId, fileId),
            SiteCollectionId = siteId,
            WebId = webId,
            FileUniqueId = fileId,
            SiteUrl = siteUrl,
            WebUrl = "/",
            PageUrl = "/sites/a/SitePages/Home.aspx",
            PageName = "Home.aspx",
            PageType = "WebPartPage",
            AssessmentStatus = "Complete",
        };

        PnP.Scanning.Core.ClassicPages.Contracts.Web.WebFacts MakeWeb(string siteUrl, Guid siteId, Guid webId) => new(
            siteUrl, "/", "STS#0", siteId, webId, DateTime.UnixEpoch, [], [],
            null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
            null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
            null, 0, null,
            PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
            PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete);

        ClassicCollectionScope multiScope = new(
            multiSites,
            multiSites.Select(s => new PnP.Scanning.Core.ClassicPages.Contracts.Site.SiteCollectionScope(
                s, [new(s, "/", "STS#0")], PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete)).ToArray(),
            true,
            new ClassicCollectionOptions(false, false, false, false, 14),
            DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddDays(1),
            []);
        ClassicCompatibilityPayload multiPayload = new(
            [MakePage(multiSites[0], spoSiteId, spoWebId, spoFileId), MakePage(multiSites[1], odSiteId, odWebId, odFileId)],
            [],
            [],
            [MakeFile(multiSites[0], spoSiteId, spoWebId, spoFileId), MakeFile(multiSites[1], odSiteId, odWebId, odFileId)],
            [MakeWeb(multiSites[0], spoSiteId, spoWebId), MakeWeb(multiSites[1], odSiteId, odWebId)],
            multiScope,
            [],
            stats);
        ClassicReportSource reportSource = new(
            scanId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            multiPayload,
            [new(0, multiScope.AuditWindowStart, multiScope.AuditWindowEnd, "q1", "succeeded", null)]);

        ClassicPageCsvRow[] csvRows = ClassicReportCsvProjection.SelectPages(reportSource);
        ClassicPageCsvRow spoRow = Assert.Single(csvRows, r => r.SiteUrl == multiSites[0]);
        ClassicPageCsvRow odRow = Assert.Single(csvRows, r => r.SiteUrl == multiSites[1]);
        Assert.Equal("ExactContentLocator", spoRow.UsageAttributionState);
        Assert.Equal(3, spoRow.AuditViewsCount);
        Assert.Equal(1, spoRow.AuditCreatesCount);
        Assert.Equal(2, spoRow.AuditEditsCount);
        Assert.Equal("CoveredFileNoEvents", odRow.UsageAttributionState);
        Assert.Equal(0, odRow.AuditViewsCount);
    }

    /// <summary>
    /// Round 2 Issue 1: A previously materialized assessment retaining pre-upgrade RunId + ReportDigest markers
    /// (without ClassicMaterializedVersion = "2") refreshes its SQLite audit table once on EnsureClassicReportReadyAsync
    /// so SQLite matches the new :443 canonicalization rules, and subsequent exports reuse it read-only.
    /// </summary>
    [Fact]
    public async Task Upgrade_from_unversioned_materialization_markers_refreshes_stale_sqlite_audit_usage_once()
    {
        using StoreCase data = new("audit-materialization-upgrade");
        ClassicContentFixture source = new()
        {
            AuditStatus = "succeeded",
            AuditBody = JsonSerializer.Serialize(new
            {
                value = new[]
                {
                    new
                    {
                        operation = "ClassicPageViewed",
                        objectId = "https://contoso.sharepoint.com:443/sites/a/SitePages/Home.aspx",
                        userId = "u1",
                    },
                },
            }),
        };
        PipelineCoordinator coordinator = new(
            data.Store,
            ClassicPageModule.Registry(source.OpenAsync),
            new ForbiddenOnlineEnvironment());
        StartRequest start = ClassicContentFixture.Request().CollectionOptions;
        start.Properties.Remove(start.Properties.First(p => p.Property == "skipusageinformation"));
        start.Properties.Add(new PropertyRequest { Property = "skipusageinformation", Type = "System.Boolean", Value = "False" });
        PhaseReply ticket = await coordinator.StartPipelineAsync(
            new() { Collection = new() { Module = ClassicPageModule.Key, ParametersJson = VersionedJson.Empty.Json, CollectionOptions = start } });
        Guid assessment = Guid.Parse(ticket.AssessmentId);
        Assert.Equal(ScanStatus.Finished, await coordinator.WaitForCompletionAsync(assessment));

        Guid analysisRunId;
        using (ScanContext db = data.Store.CreateContext(assessment))
        {
            analysisRunId = (await db.AnalysisRuns.SingleAsync()).AnalysisRunId;
            // Simulate a v1.17.1 database: keep ClassicMaterializedRunId + ClassicMaterializedReportDigest,
            // remove ClassicMaterializedVersion, and remove the :443 audit row that v1.17.1 missed.
            await db.Properties
                .Where(p => p.ScanId == assessment && p.Name == PipelineStore.MaterializedVersionProperty)
                .ExecuteDeleteAsync();
            await db.ClassicPageAuditUsages
                .Where(r => r.ScanId == assessment && r.PageUrl == "/sites/a/SitePages/Home.aspx")
                .ExecuteDeleteAsync();
        }

        int beforeUpgradeMaterializations = data.Store.MaterializeExecutionsForTesting;

        // Two concurrent EnsureClassicReportReadyAsync calls on an unversioned assessment must rebuild SQLite ONCE.
        await Task.WhenAll(
            Task.Run(() => data.Store.EnsureClassicReportReadyAsync(assessment, analysisRunId, CancellationToken.None)),
            Task.Run(() => data.Store.EnsureClassicReportReadyAsync(assessment, analysisRunId, CancellationToken.None)));
        Assert.Equal(beforeUpgradeMaterializations + 1, data.Store.MaterializeExecutionsForTesting);

        using (ScanContext verify = data.Store.CreateContext(assessment, readOnly: true))
        {
            ClassicPageAuditUsage row = await verify.ClassicPageAuditUsages.AsNoTracking()
                .SingleAsync(r => r.ScanId == assessment && r.PageUrl == "/sites/a/SitePages/Home.aspx");
            Assert.Equal(1, row.AuditViewsCount);
            Property version = await verify.Properties.AsNoTracking()
                .SingleAsync(p => p.ScanId == assessment && p.Name == PipelineStore.MaterializedVersionProperty);
            Assert.Equal(PipelineStore.CurrentMaterializedVersion, version.Value);
        }

        // Subsequent EnsureClassicReportReadyAsync reuses the refreshed projection read-only (0 additional rebuilds).
        await data.Store.EnsureClassicReportReadyAsync(assessment, analysisRunId, CancellationToken.None);
        Assert.Equal(beforeUpgradeMaterializations + 1, data.Store.MaterializeExecutionsForTesting);
    }

    /// <summary>
    /// Round 4 Issue 2: Malformed HTTPS locators using backslash delimiters (accepted by .NET Uri.TryCreate) must be
    /// rejected on both fresh parse and persisted normalization so an embedded query URL cannot misattribute usage.
    /// </summary>
    [Fact]
    public async Task Malformed_backslash_https_locator_is_rejected_and_cannot_attribute_to_embedded_query_url()
    {
        const string backslashScheme = "https:\\\\contoso.invalid/sites/a/Home.aspx?Source=https://other.invalid/sites/b/Other.aspx";
        const string backslashAuthority = "https://contoso.invalid\\sites/a/Home.aspx?Source=https://other.invalid/sites/b/Other.aspx";
        const string doubleSlashPath = "https://contoso.invalid:443//sites/b/Other.aspx";
        const string validWithQueryUrl = "https://contoso.invalid/sites/a/Home.aspx?Source=https://other.invalid/sites/b/Other.aspx";

        Assert.False(PipelineStore.TryCanonicalizeAuditLocator(backslashScheme, out _));
        Assert.False(PipelineStore.TryAuditServerRelativeLocator(backslashScheme, out _));
        Assert.False(PipelineStore.TryCanonicalizeAuditLocator(backslashAuthority, out _));
        Assert.False(PipelineStore.TryAuditServerRelativeLocator(backslashAuthority, out _));
        Assert.False(PipelineStore.TryCanonicalizeAuditLocator(doubleSlashPath, out _));
        Assert.False(PipelineStore.TryAuditServerRelativeLocator(doubleSlashPath, out _));
        Assert.True(PipelineStore.TryCanonicalizeAuditLocator(validWithQueryUrl, out string? canonical));
        Assert.Equal(validWithQueryUrl, canonical);

        string[] sites = ["https://contoso.invalid/sites/a", "https://contoso.invalid/sites/b"];
        ClassicAuditPageStats[] persisted =
        [
            new(backslashScheme, 5, 0, 0, ["u1"]),
            new(backslashAuthority, 3, 0, 0, ["u2"]),
            new(doubleSlashPath, 4, 0, 0, ["u3"]),
        ];

        await using EphemeralAuditIndex index = await EphemeralAuditIndex.BuildFromStatsAsync(
            persisted,
            sites,
            CancellationToken.None);
        Assert.Null(index.LookupAggregated(ClassicPageAuditAnalysis.LocatorKey("https://contoso.invalid/sites/b/Other.aspx"), null));
        Assert.Null(index.LookupAggregated(ClassicPageAuditAnalysis.LocatorKey("https://contoso.invalid/sites/a/Home.aspx"), null));

        Guid scanId = Guid.NewGuid();
        Guid siteId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        Guid webId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        Guid fileId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
        string aspxEvidence = JsonSerializer.Serialize(new PnP.Scanning.Core.ClassicPages.Contracts.Page.AspxPageEvidence(
            "Available", "hash", "Microsoft.SharePoint.WebPartPages.WebPartPage", "Declared", null, null, null,
            false, false, false, "Complete", DateTime.UnixEpoch));
        ClassicCollectionScope scope = new(
            sites,
            sites.Select(s => new PnP.Scanning.Core.ClassicPages.Contracts.Site.SiteCollectionScope(
                s, [new(s, "/", "STS#0")], PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete)).ToArray(),
            true,
            new ClassicCollectionOptions(false, false, false, false, 14),
            DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddDays(1),
            []);
        ClassicCompatibilityPayload payload = new(
            [
                new PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow
                {
                    ScanId = scanId,
                    Identity = PnP.Scanning.Core.ClassicPages.Contracts.Page.PageIdentity.File(siteId, fileId),
                    SiteCollectionId = siteId,
                    WebId = webId,
                    FileUniqueId = fileId,
                    SiteUrl = "https://contoso.invalid/sites/b",
                    WebUrl = "/",
                    PageUrl = "/sites/b/Other.aspx",
                    PageName = "Other.aspx",
                    PageType = "WebPartPage",
                    AssessmentStatus = "Complete",
                },
            ],
            [],
            [],
            [
                new SPFile
                {
                    ScanId = scanId,
                    SiteCollectionId = siteId,
                    WebId = webId,
                    FileUniqueId = fileId,
                    SiteUrl = "https://contoso.invalid/sites/b",
                    WebUrl = "/",
                    ServerRelativeUrl = "/sites/b/Other.aspx",
                    FileName = "Other.aspx",
                    FileReadState = "Complete",
                    CoverageState = "Observed",
                    NoExecuteRaw = "0",
                    AspxEvidenceJson = aspxEvidence,
                    FirstObservedAtUtc = DateTime.UnixEpoch,
                    ObservedAtUtc = DateTime.UnixEpoch,
                },
            ],
            [
                new PnP.Scanning.Core.ClassicPages.Contracts.Web.WebFacts(
                    "https://contoso.invalid/sites/b", "/", "STS#0", siteId, webId, DateTime.UnixEpoch, [], [],
                    null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    null, 0, null,
                    PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete),
            ],
            scope,
            [],
            persisted);
        ClassicReportSource reportSource = new(
            scanId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            payload,
            [new(0, scope.AuditWindowStart, scope.AuditWindowEnd, "q1", "succeeded", null)]);
        ClassicPageCsvRow otherRow = Assert.Single(ClassicReportCsvProjection.SelectPages(reportSource));
        Assert.Equal("CoveredFileNoEvents", otherRow.UsageAttributionState);
        Assert.Equal(0, otherRow.AuditViewsCount);
    }

    /// <summary>
    /// Round 7 Issue 2: Persisted malformed root or non-ASPX audit locators (e.g. https://contoso.sharepoint.com:443,
    /// https://contoso.sharepoint.com/, /sites/a/report.docx) are rejected by TryNormalizeAuditLocator so they cannot
    /// canonicalize to PageUrl="/" and collide with the site-level summary PK under partial audit coverage.
    /// </summary>
    [Fact]
    public async Task Persisted_root_or_non_aspx_audit_locator_is_skipped_under_partial_audit_without_pk_collision()
    {
        Assert.False(PipelineStore.TryNormalizeAuditLocator("https://contoso.sharepoint.com:443", "https://contoso.sharepoint.com", out _, out _));
        Assert.False(PipelineStore.TryNormalizeAuditLocator("https://contoso.sharepoint.com/", "https://contoso.sharepoint.com", out _, out _));
        Assert.False(PipelineStore.TryNormalizeAuditLocator("https://contoso.sharepoint.com/sites/a/report.docx", "https://contoso.sharepoint.com", out _, out _));
        Assert.False(PipelineStore.TryNormalizeAuditLocator("/", "https://contoso.sharepoint.com", out _, out _));

        using StoreCase data = new("audit-root-pk-collision");
        Guid assessmentId = Guid.NewGuid();
        Guid snapshotId = Guid.NewGuid();
        Guid collectionId = Guid.NewGuid();
        string siteUrl = "https://contoso.sharepoint.com";
        Guid siteId = Guid.NewGuid();
        Guid webId = Guid.NewGuid();
        string webKey = CollectionJson.WebKey(siteUrl, "/");
        DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime mid = new(2026, 1, 8, 0, 0, 0, DateTimeKind.Utc);
        DateTime end = new(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);

        await data.Store.CreateCollectionAsync(
            new PnP.Scanning.Core.Storage.Scan { ScanId = assessmentId, CLIMode = "Pipeline:" + ClassicPageModule.Key, Status = ScanStatus.Queued, StartDate = start },
            new SourceSnapshotRow
            {
                SnapshotId = snapshotId,
                AssessmentId = assessmentId,
                ModuleKey = ClassicPageModule.Key,
                InputVersion = ClassicPageModule.InputVersion,
                ScopeJson = VersionedJson.From(new { sites = new[] { siteUrl } }).Json,
                CreatedAtUtc = start,
            },
            new PhaseRunRow
            {
                RunId = collectionId,
                AssessmentId = assessmentId,
                SnapshotId = snapshotId,
                ModuleKey = ClassicPageModule.Key,
                InputVersion = ClassicPageModule.InputVersion,
                Kind = PhaseKind.Collection,
                CurrentPhase = PhaseKind.Collection,
                Status = ScanStatus.Queued,
                ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(),
                CreatedAtUtc = start,
            },
            null,
            CancellationToken.None);
        await data.Store.SetRunningAsync(assessmentId, collectionId, collectionId, CancellationToken.None);
        ISnapshotWriter writer = data.Store.SnapshotWriter(assessmentId, snapshotId, collectionId);

        async Task CommitJsonAsync<T>(string kind, string key, T payload)
        {
            byte[] bytes = CollectionJson.Bytes(payload);
            await writer.CommitAsync(
                new CollectionRecord(
                    new CollectedObservation(
                        Guid.NewGuid(),
                        $"{kind}:{key}",
                        null,
                        AcquisitionStatus.Complete,
                        VersionedJson.From(new { kind, key }),
                        bytes,
                        null),
                    VersionedJson.From(new { kind, key })),
                CancellationToken.None);
        }

        ClassicCollectionScope scope = new(
            [siteUrl],
            [new PnP.Scanning.Core.ClassicPages.Contracts.Site.SiteCollectionScope(
                siteUrl,
                [new PnP.Scanning.Core.ClassicPages.Contracts.Web.WebScope(siteUrl, "/", "STS#0")],
                PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete)],
            true,
            new ClassicCollectionOptions(false, false, true, false, 14, ""),
            start,
            end,
            []);
        await CommitJsonAsync("CollectionScope", "assessment", scope);
        await CommitJsonAsync("WebFacts", webKey,
            new PnP.Scanning.Core.ClassicPages.Contracts.Web.WebFacts(
                siteUrl, "/", "STS#0", siteId, webId, start, [], [], "SitePages/Home.aspx",
                PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete,
                false, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete,
                null, 1033, null,
                PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete));
        await CommitJsonAsync("AuditChunk", "0",
            new PnP.Scanning.Core.ClassicPages.Contracts.Audit.ClassicPageAuditChunkSource(0, start, mid, "q0", "succeeded", null));
        await CommitJsonAsync("AuditChunk", "1",
            new PnP.Scanning.Core.ClassicPages.Contracts.Audit.ClassicPageAuditChunkSource(1, mid, end, "q1", "failed", "PartialTimeout"));

        SnapshotInfo sealedInfo = await writer.SealAsync(CancellationToken.None);
        Guid analysisRunId = Guid.NewGuid();
        await data.Store.CreateAnalysisAsync(
            new PhaseRunRow
            {
                RunId = analysisRunId,
                AssessmentId = assessmentId,
                ParentRunId = collectionId,
                SnapshotId = snapshotId,
                ModuleKey = ClassicPageModule.Key,
                InputVersion = ClassicPageModule.InputVersion,
                RuleVersion = ClassicPageModule.RuleVersion,
                Kind = PhaseKind.Analysis,
                CurrentPhase = PhaseKind.Analysis,
                Status = ScanStatus.Queued,
                ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(),
                CreatedAtUtc = end,
            },
            CancellationToken.None);
        await data.Store.SetRunningAsync(assessmentId, analysisRunId, analysisRunId, CancellationToken.None);
        IAnalysisResultWriter resultWriter = data.Store.ResultWriter(assessmentId, analysisRunId);
        Guid[] auditChunkIds;
        using (ScanContext db = data.Store.CreateContext(assessmentId, readOnly: true))
        {
            auditChunkIds = await db.SourceObservations
                .Where(x => x.SnapshotId == snapshotId && x.SourceIdentity.StartsWith("AuditChunk:"))
                .Select(x => x.ObservationId)
                .ToArrayAsync();
        }
        foreach (Guid id in sealedInfo.ObservationIds)
            await resultWriter.WriteAsync(
                new AnalysisResult(id, AnalysisOutcome.Analyzed, "ok", VersionedJson.From(new { kind = "Synthetic" })),
                CancellationToken.None);

        static async IAsyncEnumerable<AnalysisReportRow> Stream(IEnumerable<AnalysisReportRow> items)
        {
            foreach (AnalysisReportRow item in items) yield return item;
            await Task.CompletedTask;
        }

        AnalysisReportRow[] reportRows =
        [
            ClassicCompatibility.CreateScopeReportRow(scope, [], auditChunkIds),
            ClassicCompatibility.CreateAuditReportRow(0,
            [
                new ClassicAuditPageStats("https://contoso.sharepoint.com:443", 5, 0, 0, ["u1"]),
                new ClassicAuditPageStats("https://contoso.sharepoint.com/", 3, 0, 0, ["u2"]),
                new ClassicAuditPageStats("https://contoso.sharepoint.com/Documents/report.docx", 2, 0, 0, ["u3"]),
                new ClassicAuditPageStats("https://contoso.sharepoint.com/SitePages/Home.aspx", 1, 0, 0, ["u4"]),
            ]),
        ];
        await data.Store.ReportWriter(assessmentId, analysisRunId).PublishStreamingAsync(Stream(reportRows), CancellationToken.None);
        await data.Store.FinishAnalysisAsync(assessmentId, analysisRunId);

        // Materialization must succeed without SQLite UNIQUE constraint failure on (ScanId, SiteUrl, PageUrl="/").
        await data.Store.MaterializeClassicAsync(assessmentId, analysisRunId, CancellationToken.None);

        using (ScanContext verify = data.Store.CreateContext(assessmentId, readOnly: true))
        {
            ClassicPageAuditUsage[] rows = await verify.ClassicPageAuditUsages.AsNoTracking().ToArrayAsync();
            ClassicPageAuditUsage rootSummary = Assert.Single(
                rows,
                r => r.SiteUrl == "https://contoso.sharepoint.com" && r.PageUrl == "/");
            Assert.Equal("partial", rootSummary.QueryStatus);
            Assert.Equal(0, rootSummary.AuditViewsCount);
            ClassicPageAuditUsage homeRow = Assert.Single(rows, r => r.PageUrl == "/SitePages/Home.aspx");
            Assert.Equal(1, homeRow.AuditViewsCount);
        }
    }
}

[CollectionDefinition("GlobalLoggerSerial", DisableParallelization = true)]
public sealed class GlobalLoggerSerialCollection;

/// <summary>
/// Isolated non-parallel collection for tests that intercept process-wide Serilog.Log.Logger.
/// </summary>
[Collection("GlobalLoggerSerial")]
public sealed class ClassicPageAuditLogRedactionTests
{
    /// <summary>
    /// Issue 5: Skipped audit-locator warnings log reason counts and non-reversible SHA-256 fingerprints without
    /// disclosing raw userinfo, credentials, query tokens, or personal-site URLs.
    /// </summary>
    [Fact]
    public async Task Skipped_audit_locator_warning_redacts_userinfo_queries_and_raw_urls()
    {
        System.Collections.Concurrent.ConcurrentQueue<string> capturedWarnings = new();
        Serilog.ILogger previous = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Warning()
            .WriteTo.Sink(new DelegatingSink(msg => capturedWarnings.Enqueue(msg)))
            .CreateLogger();
        try
        {
            using StoreCase data = new("audit-redacted-log");
            ClassicContentFixture source = new()
            {
                AuditStatus = "succeeded",
                AuditBody = JsonSerializer.Serialize(new
                {
                    value = new[]
                    {
                        new
                        {
                            operation = "ClassicPageViewed",
                            objectId = "https://contoso.sharepoint.com:443/sites/a/SitePages/Home.aspx",
                            userId = "u1",
                        },
                    },
                }),
            };
            PipelineCoordinator coordinator = new(
                data.Store,
                ClassicPageModule.Registry(source.OpenAsync),
                new ForbiddenOnlineEnvironment());
            StartRequest start = ClassicContentFixture.Request().CollectionOptions;
            start.Properties.Remove(start.Properties.First(p => p.Property == "skipusageinformation"));
            start.Properties.Add(new PropertyRequest { Property = "skipusageinformation", Type = "System.Boolean", Value = "False" });
            PhaseReply ticket = await coordinator.StartPipelineAsync(
                new() { Collection = new() { Module = ClassicPageModule.Key, ParametersJson = VersionedJson.Empty.Json, CollectionOptions = start } });
            Guid assessment = Guid.Parse(ticket.AssessmentId);
            Assert.Equal(ScanStatus.Finished, await coordinator.WaitForCompletionAsync(assessment));

            Guid analysisRunId;
            using (ScanContext db = data.Store.CreateContext(assessment))
            {
                AnalysisRunRow run = await db.AnalysisRuns.SingleAsync();
                analysisRunId = run.AnalysisRunId;
                await db.Properties.Where(p => p.ScanId == assessment &&
                                               (p.Name == "ClassicMaterializedRunId" ||
                                                p.Name == "ClassicMaterializedReportDigest" ||
                                                p.Name == PipelineStore.MaterializedVersionProperty))
                    .ExecuteDeleteAsync();
                db.AnalysisReportRows.Add(new AnalysisReportRowEntry
                {
                    AnalysisRunId = analysisRunId,
                    Kind = ClassicCompatibility.AuditKind,
                    RowKey = "audit:99999999",
                    Ordinal = 99999999,
                    PayloadJson = VersionedJson.From(new[]
                    {
                        new ClassicAuditPageStats(
                            "https://secretuser:secretpass@contoso.sharepoint.com/personal/alice/Page.aspx?token=SENSITIVE_SECRET#frag",
                            1, 0, 0, ["u1"]),
                    }).Json,
                });
                await db.SaveChangesAsync();
                AnalysisReportRowEntry[] ordered = await db.AnalysisReportRows.AsNoTracking()
                    .Where(x => x.AnalysisRunId == analysisRunId)
                    .OrderBy(x => x.Kind)
                    .ThenBy(x => x.RowKey)
                    .ToArrayAsync();
                run.ReportDigest = AnalysisReportDigest.Compute(
                    ordered.Select(r => new AnalysisReportRow(
                        r.Kind, r.RowKey, r.Ordinal, new VersionedJson(r.PayloadJson))).ToArray());
                await db.SaveChangesAsync();
            }

            await data.Store.MaterializeClassicAsync(assessment, analysisRunId, CancellationToken.None);

            // Also verify explicit :443 event materialized cleanly under /sites/a/SitePages/Home.aspx.
            using (ScanContext verify = data.Store.CreateContext(assessment, readOnly: true))
            {
                ClassicPageAuditUsage[] rows = await verify.ClassicPageAuditUsages.AsNoTracking().ToArrayAsync();
                Assert.Contains(rows, r => r.PageUrl == "/sites/a/SitePages/Home.aspx" && r.AuditViewsCount == 1);
            }

            string scanIdText = assessment.ToString("D");
            string auditWarning = Assert.Single(
                capturedWarnings,
                msg => msg.Contains("[Audit] skipped", StringComparison.Ordinal) &&
                       msg.Contains(scanIdText, StringComparison.OrdinalIgnoreCase));
            Assert.Contains("invalid_https_locator=1", auditWarning, StringComparison.Ordinal);
            Assert.DoesNotContain("secretuser", auditWarning, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secretpass", auditWarning, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SENSITIVE_SECRET", auditWarning, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("personal/alice", auditWarning, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Serilog.Log.Logger = previous;
        }
    }

    [Fact]
    public void Interior_double_slash_paths_are_rejected_while_embedded_query_urls_remain_valid()
    {
        string body = """
        {
          "value": [
            { "operation": "ClassicPageViewed", "objectId": "https://contoso.sharepoint.com/sites/a//SitePages/Home.aspx", "userId": "u1@contoso.com" },
            { "operation": "ClassicPageViewed", "objectId": "/sites/a//SitePages/Home.aspx", "userId": "u2@contoso.com" },
            { "operation": "ClassicPageViewed", "objectId": "https://contoso.sharepoint.com/sites/a/SitePages/Home.aspx?source=https://contoso.sharepoint.com/sites/a", "userId": "u3@contoso.com" }
          ]
        }
        """;

        ClassicAuditPageStats[] parsed = ClassicPageAuditAnalysis.Parse(body);
        ClassicAuditPageStats kept = Assert.Single(parsed);
        Assert.Equal(
            "https://contoso.sharepoint.com/sites/a/SitePages/Home.aspx?source=https://contoso.sharepoint.com/sites/a",
            kept.PageUrl);
        Assert.Equal(1, kept.Views);

        Assert.False(PipelineStore.TryNormalizeAuditLocator(
            "https://contoso.sharepoint.com/sites/a//SitePages/Home.aspx",
            "https://contoso.sharepoint.com",
            out _,
            out _));
        Assert.False(PipelineStore.TryNormalizeAuditLocator(
            "/sites/a//SitePages/Home.aspx",
            "https://contoso.sharepoint.com",
            out _,
            out _));
    }

    [Fact]
    public void Fresh_audit_Parse_logs_aggregated_redacted_warning_for_rejected_locators()
    {
        System.Collections.Concurrent.ConcurrentQueue<string> capturedWarnings = new();
        Serilog.ILogger previous = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Warning()
            .WriteTo.Sink(new DelegatingSink(msg => capturedWarnings.Enqueue(msg)))
            .CreateLogger();
        try
        {
            string body = """
            {
              "value": [
                { "operation": "ClassicPageViewed", "objectId": "http://secret.contoso.com/sites/a/SitePages/Legacy.aspx", "userId": "u1@contoso.com" },
                { "operation": "ClassicPageViewed", "objectId": "https://secretuser:secretpass@contoso.sharepoint.com/sites/a/SitePages/Bad.aspx", "userId": "u2@contoso.com" },
                { "operation": "ClassicPageViewed", "objectId": "/sites/a//SitePages/Double.aspx", "userId": "u3@contoso.com" },
                { "operation": "ClassicPageViewed", "userId": "u5@contoso.com" },
                { "operation": "ClassicPageViewed", "objectId": "https://contoso.sharepoint.com/sites/a/Shared Documents/file.docx", "userId": "u4@contoso.com" }
              ]
            }
            """;

            ClassicAuditPageStats[] parsed = ClassicPageAuditAnalysis.Parse(body);
            Assert.Empty(parsed);

            string warning = Assert.Single(
                capturedWarnings,
                msg => msg.Contains("[Audit] skipped 4 malformed/unsupported", StringComparison.Ordinal));
            Assert.Contains("non_https_scheme=1", warning, StringComparison.Ordinal);
            Assert.Contains("invalid_https_locator=1", warning, StringComparison.Ordinal);
            Assert.Contains("invalid_relative_locator=1", warning, StringComparison.Ordinal);
            Assert.Contains("missing_object_id=1", warning, StringComparison.Ordinal);
            Assert.DoesNotContain("secret.contoso.com", warning, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secretuser", warning, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secretpass", warning, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Serilog.Log.Logger = previous;
        }
    }

    [Fact]
    public async Task Csv_EphemeralAuditIndex_and_UsageIndex_exclude_same_authority_locators_outside_declared_site_scope()
    {
        string inScopeUrl = "https://contoso.sharepoint.com/sites/declared/SitePages/InScope.aspx";
        string outOfScopeUrl = "https://contoso.sharepoint.com/sites/other/SitePages/OutOfScope.aspx";

        ClassicAuditPageStats[] stats =
        [
            new(inScopeUrl, 3, 0, 0, ["u1"]),
            new(outOfScopeUrl, 9, 0, 0, ["u2"]),
        ];

        await using EphemeralAuditIndex index = await EphemeralAuditIndex.BuildFromStatsAsync(
            stats,
            ["https://contoso.sharepoint.com/sites/declared"],
            CancellationToken.None);

        AggregatedAuditUsage? inScope =
            index.LookupAggregated(ClassicPageAuditAnalysis.LocatorKey(inScopeUrl), null);
        AggregatedAuditUsage? outOfScope =
            index.LookupAggregated(ClassicPageAuditAnalysis.LocatorKey(outOfScopeUrl), null);

        Assert.NotNull(inScope);
        Assert.Equal(3, inScope!.Value.Views);
        Assert.Null(outOfScope);

        // Also exercise ClassicReportCsvProjection.SelectPages (UsageIndex.Create) on a same-authority Posts item
        // whose ExactContentLocator falls outside the declared site collection scope!
        Guid scanId = Guid.NewGuid();
        Guid siteId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Guid webId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        Guid inFileId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        Guid postListId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        string[] declaredSites = ["https://contoso.sharepoint.com/sites/declared"];
        string aspxEvidence = JsonSerializer.Serialize(new PnP.Scanning.Core.ClassicPages.Contracts.Page.AspxPageEvidence(
            "Available", "hash", "Microsoft.SharePoint.WebPartPages.WebPartPage", "Declared", null, null, null,
            false, false, false, "Complete", DateTime.UnixEpoch));
        ClassicCollectionScope scope = new(
            declaredSites,
            [new PnP.Scanning.Core.ClassicPages.Contracts.Site.SiteCollectionScope(
                declaredSites[0],
                [new(declaredSites[0], "/", "STS#0")],
                PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete)],
            true,
            new ClassicCollectionOptions(false, false, false, false, 14),
            DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddDays(1),
            []);
        ClassicCompatibilityPayload payload = new(
            [
                new PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow
                {
                    ScanId = scanId,
                    Identity = PnP.Scanning.Core.ClassicPages.Contracts.Page.PageIdentity.File(siteId, inFileId),
                    SiteCollectionId = siteId,
                    WebId = webId,
                    FileUniqueId = inFileId,
                    SiteUrl = declaredSites[0],
                    WebUrl = "/",
                    PageUrl = "/sites/declared/SitePages/InScope.aspx",
                    PageName = "InScope.aspx",
                    PageType = "WebPartPage",
                    AssessmentStatus = "Complete",
                },
                new PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow
                {
                    ScanId = scanId,
                    Identity = PnP.Scanning.Core.ClassicPages.Contracts.Page.PageIdentity.File(siteId, postListId),
                    SiteCollectionId = siteId,
                    WebId = webId,
                    FileUniqueId = postListId,
                    SiteUrl = declaredSites[0],
                    WebUrl = "/",
                    PageUrl = "/sites/other/SitePages/OutOfScope.aspx",
                    PageName = "OutOfScope.aspx",
                    PageType = "WebPartPage",
                    AssessmentStatus = "Complete",
                },
            ],
            [],
            [],
            [
                new SPFile
                {
                    ScanId = scanId,
                    SiteCollectionId = siteId,
                    WebId = webId,
                    FileUniqueId = inFileId,
                    SiteUrl = declaredSites[0],
                    WebUrl = "/",
                    ServerRelativeUrl = "/sites/declared/SitePages/InScope.aspx",
                    FileName = "InScope.aspx",
                    FileReadState = "Complete",
                    CoverageState = "Observed",
                    NoExecuteRaw = "0",
                    AspxEvidenceJson = aspxEvidence,
                    FirstObservedAtUtc = DateTime.UnixEpoch,
                    ObservedAtUtc = DateTime.UnixEpoch,
                },
                new SPFile
                {
                    ScanId = scanId,
                    SiteCollectionId = siteId,
                    WebId = webId,
                    FileUniqueId = postListId,
                    SiteUrl = declaredSites[0],
                    WebUrl = "/",
                    ServerRelativeUrl = "/sites/other/SitePages/OutOfScope.aspx",
                    FileName = "OutOfScope.aspx",
                    FileReadState = "Complete",
                    CoverageState = "Observed",
                    NoExecuteRaw = "0",
                    AspxEvidenceJson = aspxEvidence,
                    FirstObservedAtUtc = DateTime.UnixEpoch,
                    ObservedAtUtc = DateTime.UnixEpoch,
                },
            ],
            [
                new PnP.Scanning.Core.ClassicPages.Contracts.Web.WebFacts(
                    declaredSites[0], "/", "STS#0", siteId, webId, DateTime.UnixEpoch, [], [],
                    null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    null, 0, null,
                    PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete),
            ],
            scope,
            [],
            stats);
        ClassicReportSource reportSource = new(
            scanId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            payload,
            [new(0, scope.AuditWindowStart, scope.AuditWindowEnd, "q1", "succeeded", null)]);

        ClassicPageCsvRow[] csvRows = ClassicReportCsvProjection.SelectPages(reportSource);
        ClassicPageCsvRow inScopeRow = Assert.Single(csvRows, r => r.PageName == "InScope.aspx");
        ClassicPageCsvRow outOfScopeRow = Assert.Single(csvRows, r => r.PageName == "OutOfScope.aspx");
        Assert.Equal("ExactContentLocator", inScopeRow.UsageAttributionState);
        Assert.Equal(3, inScopeRow.AuditViewsCount);
        Assert.Equal(0, outOfScopeRow.AuditViewsCount);
        Assert.NotEqual("ExactContentLocator", outOfScopeRow.UsageAttributionState);

        // Two-declared-site ownership parity: site A and site B are BOTH declared on the same authority, and a row in
        // site A references a locator owned by site B (/sites/b/SitePages/Shared.aspx) -> ONLY site B receives usage!
        string siteA = "https://contoso.sharepoint.com/sites/a";
        string siteB = "https://contoso.sharepoint.com/sites/b";
        string siteBLocator = "https://contoso.sharepoint.com/sites/b/SitePages/Shared.aspx";
        ClassicAuditPageStats[] twoSiteStats = [new(siteBLocator, 7, 1, 2, ["u1"])];
        await using EphemeralAuditIndex twoSiteIndex = await EphemeralAuditIndex.BuildFromStatsAsync(
            twoSiteStats,
            [siteA, siteB],
            CancellationToken.None);
        string sharedKey = ClassicPageAuditAnalysis.LocatorKey(siteBLocator);
        Assert.Null(twoSiteIndex.LookupAggregatedForSite(siteA, sharedKey, null));
        AggregatedAuditUsage? siteBUsage = twoSiteIndex.LookupAggregatedForSite(siteB, sharedKey, null);
        Assert.NotNull(siteBUsage);
        Assert.Equal(7, siteBUsage!.Value.Views);

        Guid siteAId = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111");
        Guid siteBId = Guid.Parse("bbbbbbbb-2222-2222-2222-222222222222");
        Guid webAId = Guid.Parse("aaaaaaaa-3333-3333-3333-333333333333");
        Guid webBId = Guid.Parse("bbbbbbbb-4444-4444-4444-444444444444");
        Guid fileAId = Guid.Parse("aaaaaaaa-5555-5555-5555-555555555555");
        Guid fileBId = Guid.Parse("bbbbbbbb-6666-6666-6666-666666666666");
        ClassicCollectionScope twoSiteScope = new(
            [siteA, siteB],
            [
                new(siteA, [new(siteA, "/", "STS#0")], PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete),
                new(siteB, [new(siteB, "/", "STS#0")], PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete),
            ],
            true,
            new ClassicCollectionOptions(false, false, false, false, 14),
            DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddDays(1),
            []);
        ClassicCompatibilityPayload twoSitePayload = new(
            [
                new PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow
                {
                    ScanId = scanId,
                    Identity = PnP.Scanning.Core.ClassicPages.Contracts.Page.PageIdentity.File(siteAId, fileAId),
                    SiteCollectionId = siteAId,
                    WebId = webAId,
                    FileUniqueId = fileAId,
                    SiteUrl = siteA,
                    WebUrl = "/",
                    PageUrl = "/sites/b/SitePages/Shared.aspx",
                    PageName = "Shared.aspx",
                    PageType = "WebPartPage",
                    AssessmentStatus = "Complete",
                },
                new PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow
                {
                    ScanId = scanId,
                    Identity = PnP.Scanning.Core.ClassicPages.Contracts.Page.PageIdentity.File(siteBId, fileBId),
                    SiteCollectionId = siteBId,
                    WebId = webBId,
                    FileUniqueId = fileBId,
                    SiteUrl = siteB,
                    WebUrl = "/",
                    PageUrl = "/sites/b/SitePages/Shared.aspx",
                    PageName = "Shared.aspx",
                    PageType = "WebPartPage",
                    AssessmentStatus = "Complete",
                },
            ],
            [],
            [],
            [
                new SPFile
                {
                    ScanId = scanId, SiteCollectionId = siteAId, WebId = webAId, FileUniqueId = fileAId,
                    SiteUrl = siteA, WebUrl = "/", ServerRelativeUrl = "/sites/b/SitePages/Shared.aspx",
                    FileName = "Shared.aspx", FileReadState = "Complete", CoverageState = "Observed",
                    NoExecuteRaw = "0", AspxEvidenceJson = aspxEvidence,
                    FirstObservedAtUtc = DateTime.UnixEpoch, ObservedAtUtc = DateTime.UnixEpoch,
                },
                new SPFile
                {
                    ScanId = scanId, SiteCollectionId = siteBId, WebId = webBId, FileUniqueId = fileBId,
                    SiteUrl = siteB, WebUrl = "/", ServerRelativeUrl = "/sites/b/SitePages/Shared.aspx",
                    FileName = "Shared.aspx", FileReadState = "Complete", CoverageState = "Observed",
                    NoExecuteRaw = "0", AspxEvidenceJson = aspxEvidence,
                    FirstObservedAtUtc = DateTime.UnixEpoch, ObservedAtUtc = DateTime.UnixEpoch,
                },
            ],
            [
                new PnP.Scanning.Core.ClassicPages.Contracts.Web.WebFacts(
                    siteA, "/", "STS#0", siteAId, webAId, DateTime.UnixEpoch, [], [],
                    null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    null, 0, null,
                    PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete),
                new PnP.Scanning.Core.ClassicPages.Contracts.Web.WebFacts(
                    siteB, "/", "STS#0", siteBId, webBId, DateTime.UnixEpoch, [], [],
                    null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    null, 0, null,
                    PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete),
            ],
            twoSiteScope,
            [],
            twoSiteStats);
        ClassicReportSource twoSiteSource = new(
            scanId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            twoSitePayload,
            [new(0, twoSiteScope.AuditWindowStart, twoSiteScope.AuditWindowEnd, "q1", "succeeded", null)]);
        ClassicPageCsvRow[] twoSiteRows = ClassicReportCsvProjection.SelectPages(twoSiteSource);
        ClassicPageCsvRow siteARow = Assert.Single(twoSiteRows, r => r.SiteUrl == siteA);
        ClassicPageCsvRow siteBRow = Assert.Single(twoSiteRows, r => r.SiteUrl == siteB);
        Assert.Equal("CoveredFileNoEvents", siteARow.UsageAttributionState);
        Assert.Equal(0, siteARow.AuditViewsCount);
        Assert.Equal("ExactContentLocator", siteBRow.UsageAttributionState);
        Assert.Equal(7, siteBRow.AuditViewsCount);
    }

    [Fact]
    public async Task Encoded_Unicode_site_paths_resolve_to_decoded_owner_site_ahead_of_tenant_root_across_SQLite_and_CSV()
    {
        string rootSite = "https://contoso.sharepoint.com";
        string cafeSite = "https://contoso.sharepoint.com/sites/café";
        string encodedItemPath = "/sites/caf%C3%A9/_layouts/15/listform.aspx?PageType=4&ListId=%7B11111111-1111-1111-1111-111111111111%7D&ID=7";
        string encodedAuditLocator = "https://contoso.sharepoint.com" + encodedItemPath;

        // 1. Direct ResolveOwnerSite must pick /sites/café (NOT rootSite and NOT null)!
        Dictionary<string, string> lookup = PipelineStore.BuildSitePrefixLookup([rootSite, cafeSite]);
        Assert.Equal(cafeSite, PipelineStore.ResolveOwnerSite(encodedAuditLocator, lookup));

        // 2. EphemeralAuditIndex (streaming CSV path) must attribute ONLY to cafeSite, NEVER to rootSite!
        ClassicAuditPageStats[] stats = [new(encodedAuditLocator, 5, 1, 0, ["u1", "u2"])];
        await using EphemeralAuditIndex index = await EphemeralAuditIndex.BuildFromStatsAsync(
            stats,
            [rootSite, cafeSite],
            CancellationToken.None);
        string locatorKey = ClassicPageAuditAnalysis.LocatorKey(encodedAuditLocator);
        Assert.Null(index.LookupAggregatedForSite(rootSite, locatorKey, null));
        AggregatedAuditUsage? cafeUsage = index.LookupAggregatedForSite(cafeSite, locatorKey, null);
        Assert.NotNull(cafeUsage);
        Assert.Equal(5, cafeUsage!.Value.Views);
        Assert.Equal(2, cafeUsage.Value.UniqueUsers);

        // 3. ClassicReportCsvProjection.SelectPages (in-memory CSV UsageIndex path) must attribute to cafeSite!
        Guid scanId = Guid.NewGuid();
        Guid cafeSiteId = Guid.Parse("cccccccc-1111-1111-1111-111111111111");
        Guid cafeWebId = Guid.Parse("cccccccc-2222-2222-2222-222222222222");
        Guid cafeFileId = Guid.Parse("cccccccc-3333-3333-3333-333333333333");
        string aspxEvidence = JsonSerializer.Serialize(new PnP.Scanning.Core.ClassicPages.Contracts.Page.AspxPageEvidence(
            "Available", "hash", "Microsoft.SharePoint.WebPartPages.WebPartPage", "Declared", null, null, null,
            false, false, false, "Complete", DateTime.UnixEpoch));
        ClassicCollectionScope scope = new(
            [rootSite, cafeSite],
            [
                new(rootSite, [new(rootSite, "/", "STS#0")], PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete),
                new(cafeSite, [new(cafeSite, "/", "STS#0")], PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete),
            ],
            true,
            new ClassicCollectionOptions(false, false, false, false, 14),
            DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddDays(1),
            []);
        ClassicCompatibilityPayload payload = new(
            [
                new PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow
                {
                    ScanId = scanId,
                    Identity = PnP.Scanning.Core.ClassicPages.Contracts.Page.PageIdentity.File(cafeSiteId, cafeFileId),
                    SiteCollectionId = cafeSiteId,
                    WebId = cafeWebId,
                    FileUniqueId = cafeFileId,
                    SiteUrl = cafeSite,
                    WebUrl = "/",
                    PageUrl = encodedItemPath,
                    PageName = "listform.aspx",
                    PageType = "WebPartPage",
                    AssessmentStatus = "Complete",
                },
            ],
            [],
            [],
            [
                new SPFile
                {
                    ScanId = scanId, SiteCollectionId = cafeSiteId, WebId = cafeWebId, FileUniqueId = cafeFileId,
                    SiteUrl = cafeSite, WebUrl = "/", ServerRelativeUrl = encodedItemPath,
                    FileName = "listform.aspx", FileReadState = "Complete", CoverageState = "Observed",
                    NoExecuteRaw = "0", AspxEvidenceJson = aspxEvidence,
                    FirstObservedAtUtc = DateTime.UnixEpoch, ObservedAtUtc = DateTime.UnixEpoch,
                },
            ],
            [
                new PnP.Scanning.Core.ClassicPages.Contracts.Web.WebFacts(
                    cafeSite, "/", "STS#0", cafeSiteId, cafeWebId, DateTime.UnixEpoch, [], [],
                    null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    null, 0, null,
                    PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                    PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete),
            ],
            scope,
            [],
            stats);
        ClassicReportSource source = new(
            scanId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            payload,
            [new(0, scope.AuditWindowStart, scope.AuditWindowEnd, "q1", "succeeded", null)]);
        ClassicPageCsvRow row = Assert.Single(ClassicReportCsvProjection.SelectPages(source));
        Assert.Equal("ExactContentLocator", row.UsageAttributionState);
        Assert.Equal(5, row.AuditViewsCount);
        Assert.Equal(2, row.AuditUniqueUsers);

        // 4. SQLite materialization must also resolve the exact owner site (/sites/café, NOT tenant root)!
        using StoreCase data = new("unicode-site-prefix-sqlite");
        Guid snapId = Guid.NewGuid(), collId = Guid.NewGuid(), runId = Guid.NewGuid();
        await data.Store.CreateCollectionAsync(
            new PnP.Scanning.Core.Storage.Scan { ScanId = scanId, CLIMode = "Classic", Status = PnP.Scanning.Core.Storage.ScanStatus.Queued, StartDate = DateTime.UnixEpoch },
            new SourceSnapshotRow { SnapshotId = snapId, AssessmentId = scanId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, ScopeJson = VersionedJson.From(scope).Json, CreatedAtUtc = DateTime.UnixEpoch },
            new PhaseRunRow { RunId = collId, AssessmentId = scanId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, Kind = PhaseKind.Collection, CurrentPhase = PhaseKind.Collection, Status = PnP.Scanning.Core.Storage.ScanStatus.Queued, ParametersJson = new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json).Serialize(), CreatedAtUtc = DateTime.UnixEpoch },
            null,
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, collId, collId, CancellationToken.None);
        ISnapshotWriter sw = data.Store.SnapshotWriter(scanId, snapId, collId);
        Guid scopeObsId = Guid.NewGuid();
        Guid chunkObsId = Guid.NewGuid();
        await sw.CommitAsync(new CollectionRecord(new CollectedObservation(scopeObsId, "CollectionScope:assessment", null, AcquisitionStatus.Complete, VersionedJson.From(new { kind = "CollectionScope" }), CollectionJson.Bytes(scope), null), VersionedJson.From(new { kind = "CollectionScope" })), CancellationToken.None);
        await sw.CommitAsync(new CollectionRecord(new CollectedObservation(chunkObsId, "AuditChunk:0", null, AcquisitionStatus.Complete, VersionedJson.From(new { kind = "AuditChunk" }), CollectionJson.Bytes(new PnP.Scanning.Core.ClassicPages.Contracts.Audit.ClassicPageAuditChunkSource(0, scope.AuditWindowStart, scope.AuditWindowEnd, "q1", "succeeded", null)), null), VersionedJson.From(new { kind = "AuditChunk" })), CancellationToken.None);
        await sw.SealAsync(CancellationToken.None);
        await data.Store.SettleRootAsync(scanId, collId, PnP.Scanning.Core.Storage.ScanStatus.Finished, null, CancellationToken.None);
        await data.Store.CreateAnalysisAsync(
            new PhaseRunRow { RunId = runId, AssessmentId = scanId, ParentRunId = collId, SnapshotId = snapId, ModuleKey = ClassicPageModule.Key, InputVersion = ClassicPageModule.InputVersion, RuleVersion = ClassicPageModule.RuleVersion, Kind = PhaseKind.Analysis, CurrentPhase = PhaseKind.Analysis, Status = PnP.Scanning.Core.Storage.ScanStatus.Queued, ParametersJson = (new PipelineRunSettings(1, VersionedJson.Empty.Json, VersionedJson.Empty.Json) with { AnalysisRunId = runId }).Serialize(), CreatedAtUtc = DateTime.UnixEpoch.AddMinutes(1) },
            CancellationToken.None);
        await data.Store.SetRunningAsync(scanId, runId, runId, CancellationToken.None);
        IAnalysisResultWriter rw = data.Store.ResultWriter(scanId, runId);
        await rw.WriteAsync(new AnalysisResult(scopeObsId, AnalysisOutcome.Analyzed, "ok", VersionedJson.From(new { ok = true })), CancellationToken.None);
        await rw.WriteAsync(new AnalysisResult(chunkObsId, AnalysisOutcome.Analyzed, "ok", VersionedJson.From(new { ok = true })), CancellationToken.None);
        static async IAsyncEnumerable<AnalysisReportRow> StreamRows(IEnumerable<AnalysisReportRow> items)
        {
            foreach (AnalysisReportRow item in items) yield return item;
            await Task.CompletedTask;
        }

        await data.Store.ReportWriter(scanId, runId).PublishStreamingAsync(
            StreamRows(
            [
                new AnalysisReportRow(
                    ClassicCompatibility.ScopeKind,
                    "scope",
                    0,
                    VersionedJson.From(new ClassicCompatibilityScopePayload(scope, [], [chunkObsId]))),
                new AnalysisReportRow(ClassicCompatibility.AuditKind, "audit:0", 0, VersionedJson.From(stats)),
            ]),
            CancellationToken.None);
        await data.Store.FinishAnalysisAsync(scanId, runId);
        await data.Store.MaterializeClassicAsync(scanId, runId, CancellationToken.None);

        using ScanContext verify = data.Store.CreateContext(scanId, readOnly: true);
        ClassicPageAuditUsage[] allRows = await verify.ClassicPageAuditUsages.AsNoTracking().ToArrayAsync();
        ClassicPageAuditUsage usageRow = Assert.Single(allRows, r => r.PageUrl == encodedItemPath);
        Assert.Equal(cafeSite, usageRow.SiteUrl);
        Assert.Equal(5, usageRow.AuditViewsCount);
        Assert.Equal(2, usageRow.AuditUniqueUsers);
        Assert.DoesNotContain(allRows, r => r.SiteUrl == rootSite && r.AuditViewsCount > 0);
    }

    private sealed class DelegatingSink(Action<string> onEmit) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent) => onEmit(logEvent.RenderMessage());
    }
}
