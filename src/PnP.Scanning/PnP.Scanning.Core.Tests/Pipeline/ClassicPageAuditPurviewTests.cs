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

        // 9 views on the hostless server-relative locator + 7 views on the dot-segment traversal locator = 16 skipped.
        Assert.Equal(16L, index.SkippedRecordCount);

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
        string locatorKey = ClassicPageAuditAnalysis.AuditUriKey(encodedAuditLocator);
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

    [Fact]
    public void Parse_recovers_hostless_server_relative_locators_from_auditData_and_rejects_unsafe_or_mismatched_context()
    {
        string body = JsonSerializer.Serialize(new
        {
            value = new object[]
            {
                // 1. Standard auditData.SiteUrl recovery + merge with explicit absolute record
                new
                {
                    operation = "ClassicPageViewed",
                    objectId = "/sites/a/SitePages/Home.aspx",
                    userId = "alice@contoso.invalid",
                    auditData = new { SiteUrl = "https://contoso.sharepoint.com/sites/a/" },
                },
                new
                {
                    operation = "ClassicPageViewed",
                    objectId = "https://contoso.sharepoint.com/sites/a/SitePages/Home.aspx",
                    userId = "bob@contoso.invalid",
                },
                // 2. Root site recovery with explicit :443 default port + query suffix preserved
                new
                {
                    operation = "ClassicPageViewed",
                    objectId = "/Lists/Posts/Post.aspx?ID=42",
                    userId = "carol@contoso.invalid",
                    auditData = new { SiteUrl = "https://contoso.sharepoint.com:443/" },
                },
                // 3. Unicode percent-encoded SiteUrl matching decoded server-relative objectId
                new
                {
                    operation = "ClassicPageEdited",
                    objectId = "/sites/café/SitePages/News.aspx",
                    userId = "dave@contoso.invalid",
                    auditData = new { siteUrl = "https://contoso.sharepoint.com/sites/caf%C3%A9/" },
                },
                // 4. Fallback to auditData.ObjectId when SiteUrl is absent and suffix matches exactly
                new
                {
                    operation = "ClassicPageCreated",
                    objectId = "/sites/b/SitePages/Landing.aspx?Tab=1",
                    userId = "erin@contoso.invalid",
                    auditData = new { ObjectId = "https://contoso-my.sharepoint.com/sites/b/SitePages/Landing.aspx?Tab=1" },
                },
                // 5. Unsafe / mismatched auditData must NOT fabricate a host — locator stays server-relative:
                // 5a. Non-HTTPS SiteUrl
                new
                {
                    operation = "ClassicPageViewed",
                    objectId = "/sites/a/SitePages/NonHttpsSite.aspx",
                    userId = "u1",
                    auditData = new { SiteUrl = "http://contoso.sharepoint.com/sites/a/" },
                },
                // 5b. Mismatched site path
                new
                {
                    operation = "ClassicPageViewed",
                    objectId = "/sites/a/SitePages/WrongSite.aspx",
                    userId = "u2",
                    auditData = new { SiteUrl = "https://contoso.sharepoint.com/sites/other/" },
                },
                // 5c. Prefix collision (/sites/a must NOT match /sites/ab/...)
                new
                {
                    operation = "ClassicPageViewed",
                    objectId = "/sites/ab/SitePages/PrefixCollision.aspx",
                    userId = "u3",
                    auditData = new { SiteUrl = "https://contoso.sharepoint.com/sites/a" },
                },
                // 5d. Encoded slash (%2f) must NOT break segment boundary
                new
                {
                    operation = "ClassicPageViewed",
                    objectId = "/sites/a%2fb/SitePages/EncodedSlash.aspx",
                    userId = "u4",
                    auditData = new { SiteUrl = "https://contoso.sharepoint.com/sites/a" },
                },
                // 5e. Non-default port / userinfo / query on SiteUrl
                new
                {
                    operation = "ClassicPageViewed",
                    objectId = "/sites/a/SitePages/BadSiteUrl.aspx",
                    userId = "u5",
                    auditData = new { SiteUrl = "https://contoso.sharepoint.com:8443/sites/a/" },
                },
                new
                {
                    operation = "ClassicPageViewed",
                    objectId = "/sites/a/SitePages/QuerySiteUrl.aspx",
                    userId = "u6",
                    auditData = new { SiteUrl = "https://contoso.sharepoint.com/sites/a/?x=1" },
                },
                // 5f. Mismatched query in auditData.ObjectId
                new
                {
                    operation = "ClassicPageViewed",
                    objectId = "/sites/b/SitePages/DiffQuery.aspx?ID=1",
                    userId = "u7",
                    auditData = new { ObjectId = "https://contoso.sharepoint.com/sites/b/SitePages/DiffQuery.aspx?ID=2" },
                },
                // 6. Malformed record still counted as skipped (never silently ignored)
                new
                {
                    operation = "ClassicPageViewed",
                    objectId = "http://contoso.sharepoint.com/sites/a/Legacy.aspx",
                    userId = "u8",
                },
            },
        });

        ClassicAuditPageStats[] stats = ClassicPageAuditAnalysis.Parse(body, out int skipped);
        Assert.Equal(1, skipped);

        ClassicAuditPageStats home = Assert.Single(stats, s => s.PageUrl == "https://contoso.sharepoint.com/sites/a/SitePages/Home.aspx");
        Assert.Equal(2, home.Views);
        Assert.Equal(2, home.UserHashes.Length);

        ClassicAuditPageStats post = Assert.Single(stats, s => s.PageUrl == "https://contoso.sharepoint.com/Lists/Posts/Post.aspx?ID=42");
        Assert.Equal(1, post.Views);

        ClassicAuditPageStats news = Assert.Single(stats, s => s.PageUrl == "https://contoso.sharepoint.com/sites/café/SitePages/News.aspx");
        Assert.Equal(1, news.Edits);

        ClassicAuditPageStats landing = Assert.Single(stats, s => s.PageUrl == "https://contoso-my.sharepoint.com/sites/b/SitePages/Landing.aspx?Tab=1");
        Assert.Equal(1, landing.Creates);

        // Every unsafe/mismatched auditData case stayed server-relative rather than fabricating an unverified host.
        Assert.Contains(stats, s => s.PageUrl == "/sites/a/SitePages/NonHttpsSite.aspx");
        Assert.Contains(stats, s => s.PageUrl == "/sites/a/SitePages/WrongSite.aspx");
        Assert.Contains(stats, s => s.PageUrl == "/sites/ab/SitePages/PrefixCollision.aspx");
        Assert.Contains(stats, s => s.PageUrl == "/sites/a%2fb/SitePages/EncodedSlash.aspx");
        Assert.Contains(stats, s => s.PageUrl == "/sites/a/SitePages/BadSiteUrl.aspx");
        Assert.Contains(stats, s => s.PageUrl == "/sites/a/SitePages/QuerySiteUrl.aspx");
        Assert.Contains(stats, s => s.PageUrl == "/sites/b/SitePages/DiffQuery.aspx?ID=1");
    }

    [Fact]
    public async Task End_to_end_export_recovers_auditData_host_and_records_unrecognized_audit_count_for_export_warning()
    {
        using StoreCase data = new("audit-recover-and-export-warning");
        ClassicContentFixture source = new()
        {
            TransformInventory = inventory =>
            {
                PnP.Scanning.Core.ClassicPages.Contracts.Page.PhysicalFileFacts homeFile =
                    inventory.Files!.Single(file => file.ListItemId == 1);
                homeFile.AspxEvidenceJson = JsonSerializer.Serialize(
                    new PnP.Scanning.Core.ClassicPages.Contracts.Page.AspxPageEvidence(
                        "Available",
                        "hash",
                        "Microsoft.SharePoint.WebPartPages.WikiEditPage",
                        "Declared",
                        null,
                        null,
                        null,
                        false,
                        false,
                        false,
                        "Complete",
                        DateTime.UnixEpoch));
                return inventory;
            },
            TransformEnrichment = input =>
            {
                if (input.DiscoveryKey == "page:1" && input.FileFacts != null)
                {
                    input.FileFacts.NoExecuteRaw = "0";
                    return input with
                    {
                        Fields = new Dictionary<string, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceField>(input.Fields)
                        {
                            ["NoExecute"] = PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceField.Of("String", "0"),
                        },
                    };
                }

                return input;
            },
            AuditStatus = "succeeded",
            AuditBody = JsonSerializer.Serialize(new
            {
                value = new object[]
                {
                    // Absolute event on Home.aspx (1 view)
                    new
                    {
                        operation = "ClassicPageViewed",
                        objectId = "https://contoso.sharepoint.com/sites/a/SitePages/Home.aspx",
                        userId = "u1@contoso.invalid",
                    },
                    // Hostless event WITH auditData.SiteUrl -> recovered at parse time (+1 view on Home.aspx even on multi-host!)
                    new
                    {
                        operation = "ClassicPageViewed",
                        objectId = "/sites/a/SitePages/Home.aspx",
                        userId = "u2@contoso.invalid",
                        auditData = new { SiteUrl = "https://contoso.sharepoint.com/sites/a/" },
                    },
                    // Out-of-scope valid HTTPS event on another site -> must NOT count as unrecognized!
                    new
                    {
                        operation = "ClassicPageViewed",
                        objectId = "https://contoso.sharepoint.com/sites/other/SitePages/Ignored.aspx",
                        userId = "u3@contoso.invalid",
                    },
                    // Stage 1 parse-skipped malformed records (2 records: http:// + missing objectId)
                    new
                    {
                        operation = "ClassicPageViewed",
                        objectId = "http://contoso.sharepoint.com/sites/a/SitePages/LegacyHttp.aspx",
                        userId = "u4@contoso.invalid",
                    },
                    new
                    {
                        operation = "ClassicPageViewed",
                        userId = "u5@contoso.invalid",
                    },
                    // Hostless events WITHOUT auditData (3 views): attributed on single-host, skipped on multi-host!
                    new
                    {
                        operation = "ClassicPageViewed",
                        objectId = "/sites/a/SitePages/HostlessNoAuditData.aspx",
                        userId = "u6@contoso.invalid",
                    },
                    new
                    {
                        operation = "ClassicPageViewed",
                        objectId = "/sites/a/SitePages/HostlessNoAuditData.aspx",
                        userId = "u7@contoso.invalid",
                    },
                    new
                    {
                        operation = "ClassicPageViewed",
                        objectId = "/sites/a/SitePages/HostlessNoAuditData.aspx",
                        userId = "u8@contoso.invalid",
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

        CsvHelper.Configuration.CsvConfiguration csvConfig = new(System.Globalization.CultureInfo.InvariantCulture);

        // 1. Single-host export: only the 2 Stage-1 malformed records are unrecognized; the 3 hostless views resolve via unique authority.
        string singleHostExportDir = Path.Combine(data.DirectoryPath, "export-single-host");
        Directory.CreateDirectory(singleHostExportDir);
        using (ScanContext db = data.Store.CreateContext(assessment, readOnly: true))
        {
            await ClassicReportCsvProjection.ExportAsync(db, assessment, singleHostExportDir, csvConfig, CancellationToken.None);
        }

        Assert.Equal(2L, ClassicReportCsvProjection.ReadUnrecognizedAuditRecordCount(singleHostExportDir, assessment));
        string? singleWarning = ClassicReportCsvProjection.UnrecognizedAuditWarning(
            ClassicReportCsvProjection.ReadUnrecognizedAuditRecordCount(singleHostExportDir, assessment));
        Assert.NotNull(singleWarning);
        Assert.Contains("2 Purview audit log record(s)", singleWarning);
        Assert.Contains("https://github.com/pnp/pnpassessment/issues", singleWarning);
        Assert.DoesNotContain("[", singleWarning);
        Assert.DoesNotContain("]", singleWarning);

        // 2. Multi-host export (inject contoso-my.sharepoint.com into scope & re-seal digest):
        //    - Home.aspx STILL gets 2 views (1 absolute + 1 recovered from auditData.SiteUrl!)
        //    - The 3 hostless views without auditData are now skipped at Stage 2, so total unrecognized = 2 + 3 = 5!
        using (ScanContext db = data.Store.CreateContext(assessment))
        {
            AnalysisRunRow run = await db.AnalysisRuns.SingleAsync();
            AnalysisReportRowEntry scopeRow = await db.AnalysisReportRows
                .SingleAsync(r => r.AnalysisRunId == run.AnalysisRunId && r.Kind == ClassicCompatibility.ScopeKind);
            ClassicCompatibilityScopePayload scopePayload =
                new VersionedJson(scopeRow.PayloadJson).DeserializeValue<ClassicCompatibilityScopePayload>()!;
            ClassicCompatibilityScopePayload multiScopePayload = scopePayload with
            {
                Scope = scopePayload.Scope with
                {
                    SiteCollectionUrls =
                    [
                        .. scopePayload.Scope.SiteCollectionUrls,
                        "https://contoso-my.sharepoint.com/personal/alice_contoso_com",
                    ],
                },
            };
            scopeRow.PayloadJson = VersionedJson.From(multiScopePayload).Json;
            await db.SaveChangesAsync();

            AnalysisReportRowEntry[] allRows = await db.AnalysisReportRows.AsNoTracking()
                .Where(r => r.AnalysisRunId == run.AnalysisRunId)
                .OrderBy(r => r.Kind)
                .ThenBy(r => r.RowKey)
                .ToArrayAsync();
            run.ReportDigest = AnalysisReportDigest.Compute(allRows.Select(r => new AnalysisReportRow(
                r.Kind, r.RowKey, r.Ordinal, new VersionedJson(r.PayloadJson))));
            await db.SaveChangesAsync();
        }

        string multiHostExportDir = Path.Combine(data.DirectoryPath, "export-multi-host");
        Directory.CreateDirectory(multiHostExportDir);
        using (ScanContext db = data.Store.CreateContext(assessment, readOnly: true))
        {
            await ClassicReportCsvProjection.ExportAsync(db, assessment, multiHostExportDir, csvConfig, CancellationToken.None);
        }

        Assert.Equal(5L, ClassicReportCsvProjection.ReadUnrecognizedAuditRecordCount(multiHostExportDir, assessment));
        string? multiWarning = ClassicReportCsvProjection.UnrecognizedAuditWarning(
            ClassicReportCsvProjection.ReadUnrecognizedAuditRecordCount(multiHostExportDir, assessment));
        Assert.NotNull(multiWarning);
        Assert.Contains("5 Purview audit log record(s)", multiWarning);
        Assert.Contains("assessment log", multiWarning);
        Assert.Contains("https://github.com/pnp/pnpassessment/issues", multiWarning);

        // Verify Home.aspx still received BOTH views (1 absolute + 1 recovered from auditData.SiteUrl) in classicpages.csv!
        using (StreamReader reader = new(Path.Combine(multiHostExportDir, ClassicReportCsvProjection.PagesCsv)))
        using (CsvHelper.CsvReader csv = new(reader, csvConfig))
        {
            csv.Read();
            csv.ReadHeader();
            bool sawHome = false;
            while (csv.Read())
            {
                if (csv.GetField("PageUrl") == "/sites/a/SitePages/Home.aspx")
                {
                    sawHome = true;
                    Assert.Equal("2", csv.GetField("AuditViewsCount"));
                    Assert.Equal("ExactContentLocator", csv.GetField("UsageAttributionState"));
                }
            }

            Assert.True(sawHome);
        }
    }

    [Fact]
    public async Task Parse_and_export_handle_conflicting_auditData_malformed_property_names_unicode_mismatch_out_of_scope_hostless_non_classic_ops_and_scanId_log_routing()
    {
        Guid scanId = Guid.NewGuid();
        List<Serilog.Events.LogEvent> capturedEvents = [];
        Serilog.ILogger previous = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Warning()
            .WriteTo.Sink(new CapturingSink(capturedEvents.Add))
            .CreateLogger();
        try
        {
            // 1. Conflicting auditData authorities (root SiteUrl host != ObjectId host) + malformed \uD800 property names
            //    on both top-level record and nested auditData + non-ClassicPage operation (FileAccessed) + valid record.
            const string trickyBody =
                """
                {
                  "value": [
                    {
                      "operation": "ClassicPageViewed",
                      "objectId": "/sites/a/SitePages/Home.aspx",
                      "userId": "conflict@contoso.invalid",
                      "auditData": {
                        "SiteUrl": "https://one.sharepoint.com/",
                        "ObjectId": "https://two.sharepoint.com/sites/a/SitePages/Home.aspx"
                      }
                    },
                    {
                      "\uD800": "bad-top-prop",
                      "operation": "ClassicPageViewed",
                      "objectId": "/sites/a/SitePages/AfterTopSurrogate.aspx",
                      "userId": "u1@contoso.invalid",
                      "auditData": {
                        "\uD800": "bad-nested-prop",
                        "SiteUrl": "https://contoso.sharepoint.com/sites/a/"
                      }
                    },
                    {
                      "operation": "FileAccessed",
                      "objectId": "/sites/a/SitePages/NonClassicOp.aspx",
                      "userId": "u2@contoso.invalid"
                    },
                    {
                      "operation": "ClassicPageViewed",
                      "objectId": "https://contoso.sharepoint.com/sites/a/SitePages/TrailingValid.aspx",
                      "userId": "u3@contoso.invalid"
                    }
                  ]
                }
                """;

            ClassicAuditPageStats[] parsed = ClassicPageAuditAnalysis.Parse(trickyBody, out int parseSkipped, scanId);
            // Only the conflicting-authority record is skipped; FileAccessed is silently ignored; surrogate names are isolated.
            Assert.Equal(1, parseSkipped);
            Assert.DoesNotContain(parsed, s => s.PageUrl.Contains("Home.aspx", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(parsed, s => s.PageUrl.Contains("NonClassicOp.aspx", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(parsed, s => s.PageUrl == "https://contoso.sharepoint.com/sites/a/SitePages/AfterTopSurrogate.aspx" && s.Views == 1);
            Assert.Contains(parsed, s => s.PageUrl == "https://contoso.sharepoint.com/sites/a/SitePages/TrailingValid.aspx" && s.Views == 1);

            // Stage-1 warning MUST carry structured ScanId property so WriteTo.Map("ScanId", ...) routes it to the assessment log,
            // and MUST NOT leak hostnames, paths, or user IDs.
            Serilog.Events.LogEvent parseLog = Assert.Single(
                capturedEvents,
                e => e.RenderMessage().Contains("conflicting_audit_data_authority", StringComparison.Ordinal));
            Assert.True(parseLog.Properties.TryGetValue("ScanId", out Serilog.Events.LogEventPropertyValue? parseScanProp));
            Assert.Equal(scanId.ToString(), parseScanProp!.ToString().Trim('"'));
            Assert.DoesNotContain("one.sharepoint.com", parseLog.RenderMessage(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("conflict@contoso.invalid", parseLog.RenderMessage(), StringComparison.OrdinalIgnoreCase);

            // 2. Multi-host Stage 2:
            //    - Hostless event for out-of-scope /sites/unrelated/... MUST NOT inflate SkippedRecordCount.
            //    - Zero-event legacy aggregate (0 views/creates/edits) MUST NOT inflate SkippedRecordCount or produce usage.
            //    - Hostless event for in-scope /sites/a/... MUST be counted once (4 views) and logged with ScanId.
            string[] multiSites =
            [
                "https://one.sharepoint.com/sites/a",
                "https://two.sharepoint.com/sites/a",
            ];
            ClassicAuditPageStats[] stage2Stats =
            [
                new("/sites/unrelated/SitePages/Other.aspx", 11, 0, 0, ["out-of-scope"]),
                new("/sites/a/SitePages/LegacyZeroOp.aspx", 0, 0, 0, ["zero-user"]),
                new("https://one.sharepoint.com/sites/a/SitePages/LegacyZeroAbs.aspx", 0, 0, 0, ["zero-abs"]),
                new("/sites/a/SitePages/InScopeAmbiguous.aspx", 4, 0, 0, ["ambig-user"]),
            ];

            await using EphemeralAuditIndex stage2Index = await EphemeralAuditIndex.BuildFromStatsAsync(
                stage2Stats,
                multiSites,
                CancellationToken.None,
                scanId);

            Assert.Equal(4L, stage2Index.SkippedRecordCount);
            Assert.Null(stage2Index.LookupAggregated(
                ClassicPageAuditAnalysis.LocatorKey("https://one.sharepoint.com/sites/a/SitePages/LegacyZeroAbs.aspx"),
                null));

            Serilog.Events.LogEvent exportLog = Assert.Single(
                capturedEvents,
                e => e.RenderMessage().Contains("ambiguous_server_relative_authority=4", StringComparison.Ordinal));
            Assert.True(exportLog.Properties.TryGetValue("ScanId", out Serilog.Events.LogEventPropertyValue? exportScanProp));
            Assert.Equal(scanId.ToString(), exportScanProp!.ToString().Trim('"'));
            Assert.DoesNotContain("InScopeAmbiguous.aspx", exportLog.RenderMessage(), StringComparison.OrdinalIgnoreCase);

            // 3. End-to-end Unicode encoding mismatch between hostless event (/sites/caf%C3%A9/...) with decoded
            //    auditData.SiteUrl (https://contoso.sharepoint.com/sites/café/) and discovered page (/sites/café/SitePages/Home.aspx).
            string unicodeBody = JsonSerializer.Serialize(new
            {
                value = new[]
                {
                    new
                    {
                        operation = "ClassicPageViewed",
                        objectId = "/sites/caf%C3%A9/SitePages/Home.aspx",
                        userId = "uni@contoso.invalid",
                        auditData = new { SiteUrl = "https://contoso.sharepoint.com/sites/café/" },
                    },
                },
            });
            ClassicAuditPageStats[] unicodeStats = ClassicPageAuditAnalysis.Parse(unicodeBody, out int unicodeSkipped, scanId);
            Assert.Equal(0, unicodeSkipped);
            string[] unicodeSites =
            [
                "https://contoso.sharepoint.com/sites/café",
                "https://contoso-my.sharepoint.com/sites/café",
            ];
            await using EphemeralAuditIndex unicodeIndex = await EphemeralAuditIndex.BuildFromStatsAsync(
                unicodeStats,
                unicodeSites,
                CancellationToken.None,
                scanId);
            Assert.Equal(0L, unicodeIndex.SkippedRecordCount);

            // Lookup using DECODED discovered page URL matches ENCODED recovered audit event!
            AggregatedAuditUsage? matched = unicodeIndex.LookupAggregatedForSite(
                "https://contoso.sharepoint.com/sites/café",
                ClassicPageAuditAnalysis.PhysicalPageAuditKey(
                    "https://contoso.sharepoint.com/sites/café/SitePages/Home.aspx",
                    "https://contoso.sharepoint.com/sites/café"),
                null);
            Assert.NotNull(matched);
            Assert.Equal(1, matched!.Value.Views);
            Assert.Equal(1, matched.Value.UniqueUsers);

            // Also verify SelectPages CSV projection matches decoded discovered page with encoded recovered event!
            Guid uniScanId = Guid.NewGuid();
            Guid siteId = Guid.NewGuid(), webId = Guid.NewGuid(), fileId = Guid.NewGuid();
            string aspxEvidence = JsonSerializer.Serialize(new PnP.Scanning.Core.ClassicPages.Contracts.Page.AspxPageEvidence(
                "Available", "hash", "Microsoft.SharePoint.WebPartPages.WebPartPage", "Declared", null, null, null,
                false, false, false, "Complete", DateTime.UnixEpoch));
            ClassicCollectionScope uniScope = new(
                unicodeSites,
                unicodeSites.Select(s => new PnP.Scanning.Core.ClassicPages.Contracts.Site.SiteCollectionScope(
                    s, [new(s, "/", "STS#0")], PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete)).ToArray(),
                true,
                new ClassicCollectionOptions(false, false, false, false, 14),
                DateTime.UnixEpoch,
                DateTime.UnixEpoch.AddDays(1),
                []);
            ClassicCompatibilityPayload uniPayload = new(
                [
                    new PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow
                    {
                        ScanId = uniScanId,
                        Identity = PnP.Scanning.Core.ClassicPages.Contracts.Page.PageIdentity.File(siteId, fileId),
                        SiteCollectionId = siteId, WebId = webId, FileUniqueId = fileId,
                        SiteUrl = unicodeSites[0], WebUrl = "/", PageUrl = "/sites/café/SitePages/Home.aspx",
                        PageName = "Home.aspx", PageType = "WebPartPage", AssessmentStatus = "Complete",
                    },
                ],
                [],
                [],
                [
                    new SPFile
                    {
                        ScanId = uniScanId, SiteCollectionId = siteId, WebId = webId, FileUniqueId = fileId,
                        SiteUrl = unicodeSites[0], WebUrl = "/", ServerRelativeUrl = "/sites/café/SitePages/Home.aspx",
                        FileName = "Home.aspx", FileReadState = "Complete", CoverageState = "Observed",
                        NoExecuteRaw = "0", AspxEvidenceJson = aspxEvidence,
                        FirstObservedAtUtc = DateTime.UnixEpoch, ObservedAtUtc = DateTime.UnixEpoch,
                    },
                ],
                [
                    new PnP.Scanning.Core.ClassicPages.Contracts.Web.WebFacts(
                        unicodeSites[0], "/", "STS#0", siteId, webId, DateTime.UnixEpoch, [], [],
                        null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                        null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                        null, 0, null,
                        PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
                        PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete),
                ],
                uniScope,
                [],
                unicodeStats);
            ClassicReportSource uniSource = new(
                uniScanId, Guid.NewGuid(), Guid.NewGuid(), uniPayload,
                [new(0, uniScope.AuditWindowStart, uniScope.AuditWindowEnd, "q1", "succeeded", null)]);
            ClassicPageCsvRow uniRow = Assert.Single(ClassicReportCsvProjection.SelectPages(uniSource));
            Assert.Equal("ExactContentLocator", uniRow.UsageAttributionState);
            Assert.Equal(1, uniRow.AuditViewsCount);
            Assert.Equal(1, uniRow.AuditUniqueUsers);
        }
        finally
        {
            Serilog.Log.Logger = previous;
        }
    }

    [Fact]
    public async Task Distinct_literal_percent_and_space_physical_pages_survive_export_and_receive_isolated_usage()
    {
        // SharePoint physical paths are already decoded: folder "A%20B" and folder "A B" are distinct physical resources.
        // Neither may be dropped as SharedAddress, and URI-encoded audit events must attribute only to their own page.
        string siteUrl = "https://contoso.sharepoint.com/sites/a";
        string literalPercentPath = "/sites/a/A%20B/page.aspx";
        string spacePath = "/sites/a/A B/page.aspx";
        Guid scanId = Guid.NewGuid();
        Guid siteId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        Guid webId = Guid.Parse("22222222-3333-4444-5555-666666666666");
        Guid percentFileId = Guid.Parse("33333333-4444-5555-6666-777777777777");
        Guid spaceFileId = Guid.Parse("44444444-5555-6666-7777-888888888888");
        string aspxEvidence = JsonSerializer.Serialize(new PnP.Scanning.Core.ClassicPages.Contracts.Page.AspxPageEvidence(
            "Available", "hash", "Microsoft.SharePoint.WebPartPages.WebPartPage", "Declared", null, null, null,
            false, false, false, "Complete", DateTime.UnixEpoch));

        string auditBody = JsonSerializer.Serialize(new
        {
            value = new object[]
            {
                // URI-encoded space (%20) -> folder "A B" (3 views)
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A%20B/page.aspx", userId = "s1" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A%20B/page.aspx", userId = "s2" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A B/page.aspx", userId = "s3" },
                // URI-encoded literal percent (%2520) -> folder "A%20B" (7 views)
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A%2520B/page.aspx", userId = "p1" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A%2520B/page.aspx", userId = "p2" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A%2520B/page.aspx", userId = "p3" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A%2520B/page.aspx", userId = "p4" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A%2520B/page.aspx", userId = "p5" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A%2520B/page.aspx", userId = "p6" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A%2520B/page.aspx", userId = "p7" },
            },
        });
        ClassicAuditPageStats[] stats = ClassicPageAuditAnalysis.Parse(auditBody, out int skipped);
        Assert.Equal(0, skipped);
        Assert.Equal(2, stats.Length);

        ClassicCollectionScope scope = new(
            [siteUrl],
            [new(siteUrl, [new(siteUrl, "/", "STS#0")], PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete)],
            true,
            new ClassicCollectionOptions(false, false, false, false, 14),
            DateTime.UnixEpoch,
            DateTime.UnixEpoch.AddDays(1),
            []);

        SPFile MakeFile(Guid fileId, string path) => new()
        {
            ScanId = scanId, SiteCollectionId = siteId, WebId = webId, FileUniqueId = fileId,
            SiteUrl = siteUrl, WebUrl = "/", ServerRelativeUrl = path,
            FileName = "page.aspx", FileReadState = "Complete", CoverageState = "Observed",
            NoExecuteRaw = "0", AspxEvidenceJson = aspxEvidence,
            FirstObservedAtUtc = DateTime.UnixEpoch, ObservedAtUtc = DateTime.UnixEpoch,
        };
        PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow MakePage(Guid fileId, string path) => new()
        {
            ScanId = scanId,
            Identity = PnP.Scanning.Core.ClassicPages.Contracts.Page.PageIdentity.File(siteId, fileId),
            SiteCollectionId = siteId, WebId = webId, FileUniqueId = fileId,
            SiteUrl = siteUrl, WebUrl = "/", PageUrl = path,
            PageName = "page.aspx", PageType = "WebPartPage", AssessmentStatus = "Complete",
        };
        PnP.Scanning.Core.ClassicPages.Contracts.Web.WebFacts web = new(
            siteUrl, "/", "STS#0", siteId, webId, DateTime.UnixEpoch, [], [],
            null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
            null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
            null, 0, null,
            PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
            PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete);

        // 1. In-memory SelectPages
        ClassicCompatibilityPayload payload = new(
            [MakePage(percentFileId, literalPercentPath), MakePage(spaceFileId, spacePath)],
            [], [],
            [MakeFile(percentFileId, literalPercentPath), MakeFile(spaceFileId, spacePath)],
            [web], scope, [], stats);
        ClassicReportSource reportSource = new(
            scanId, Guid.NewGuid(), Guid.NewGuid(), payload,
            [new(0, scope.AuditWindowStart, scope.AuditWindowEnd, "q1", "succeeded", null)]);
        ClassicPageCsvRow[] rows = ClassicReportCsvProjection.SelectPages(reportSource, out ClassicPageOmission[] omitted);
        Assert.Empty(omitted);
        Assert.Equal(2, rows.Length);
        ClassicPageCsvRow spaceRow = Assert.Single(rows, r => r.PageUrl == spacePath);
        ClassicPageCsvRow percentRow = Assert.Single(rows, r => r.PageUrl == literalPercentPath);
        Assert.Equal(3, spaceRow.AuditViewsCount);
        Assert.Equal(3, spaceRow.AuditUniqueUsers);
        Assert.Equal(7, percentRow.AuditViewsCount);
        Assert.Equal(7, percentRow.AuditUniqueUsers);

        // 2. Streaming EphemeralAuditIndex lookup parity
        await using EphemeralAuditIndex index = await EphemeralAuditIndex.BuildFromStatsAsync(
            stats, [siteUrl], CancellationToken.None);
        AggregatedAuditUsage? spaceAgg = index.LookupAggregatedForSite(
            siteUrl, ClassicPageAuditAnalysis.PhysicalPageAuditKey(siteUrl + "/A B/page.aspx", siteUrl), null);
        AggregatedAuditUsage? percentAgg = index.LookupAggregatedForSite(
            siteUrl, ClassicPageAuditAnalysis.PhysicalPageAuditKey(siteUrl + "/A%20B/page.aspx", siteUrl), null);
        Assert.NotNull(spaceAgg);
        Assert.NotNull(percentAgg);
        Assert.Equal(3, spaceAgg!.Value.Views);
        Assert.Equal(7, percentAgg!.Value.Views);

        // 3. Literal '#' in decoded physical filename (A#B.aspx) must match %23 Purview audit URI,
        //    and URI-encoded ListItem (Posts) renderer (/sites/a/Lists/Team%20Posts/Post.aspx?ID=7) must match too!
        Guid hashFileId = Guid.Parse("55555555-6666-7777-8888-999999999999");
        Guid postsListId = Guid.Parse("66666666-7777-8888-9999-aaaaaaaaaaaa");
        string hashFilePath = "/sites/a/SitePages/A#B.aspx";
        string encodedPostPath = "/sites/a/Lists/Team%20Posts/Post.aspx?ID=7";
        string extraAuditBody = JsonSerializer.Serialize(new
        {
            value = new object[]
            {
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/SitePages/A%23B.aspx", userId = "h1" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/SitePages/A%23B.aspx", userId = "h2" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/Lists/Team%20Posts/Post.aspx?ID=7", userId = "b1" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/Lists/Team%20Posts/Post.aspx?ID=7", userId = "b2" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/Lists/Team%20Posts/Post.aspx?ID=7", userId = "b3" },
                // Preserved escape vs encoded literal-percent collision pairs MUST stay separate!
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A%2FB.aspx", userId = "e1" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A%252FB.aspx", userId = "e2" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A%00B.aspx", userId = "n1" },
                new { operation = "ClassicPageViewed", objectId = "https://contoso.sharepoint.com/sites/a/A%2500B.aspx", userId = "n2" },
                // Host recovery via auditData.ObjectId MUST NOT match A%2FB.aspx against A%252FB.aspx!
                new
                {
                    operation = "ClassicPageViewed",
                    objectId = "/sites/a/Rec%2FTest.aspx",
                    userId = "r1",
                    auditData = new { ObjectId = "https://contoso.sharepoint.com/sites/a/Rec%252FTest.aspx" },
                },
            },
        });
        ClassicAuditPageStats[] extraStats = ClassicPageAuditAnalysis.Parse(extraAuditBody, out int extraSkipped);
        Assert.Equal(0, extraSkipped);
        Assert.Single(extraStats, s => s.PageUrl == "https://contoso.sharepoint.com/sites/a/A%2FB.aspx" && s.Views == 1);
        Assert.Single(extraStats, s => s.PageUrl == "https://contoso.sharepoint.com/sites/a/A%252FB.aspx" && s.Views == 1);
        Assert.Single(extraStats, s => s.PageUrl == "https://contoso.sharepoint.com/sites/a/A%00B.aspx" && s.Views == 1);
        Assert.Single(extraStats, s => s.PageUrl == "https://contoso.sharepoint.com/sites/a/A%2500B.aspx" && s.Views == 1);
        // Non-matching auditData.ObjectId (Rec%252FTest vs Rec%2FTest) did NOT falsely recover authority:
        Assert.Single(extraStats, s => s.PageUrl == "/sites/a/Rec%2FTest.aspx");
        Assert.NotEqual(
            ClassicPageAuditAnalysis.AuditUriKey("https://contoso.sharepoint.com/sites/a/A%2FB.aspx"),
            ClassicPageAuditAnalysis.AuditUriKey("https://contoso.sharepoint.com/sites/a/A%252FB.aspx"));
        Assert.NotEqual(
            ClassicPageAuditAnalysis.AuditUriKey("https://contoso.sharepoint.com/sites/a/A%00B.aspx"),
            ClassicPageAuditAnalysis.AuditUriKey("https://contoso.sharepoint.com/sites/a/A%2500B.aspx"));

        Guid litSlashFileId = Guid.Parse("77777777-8888-9999-aaaa-bbbbbbbbbbbb");
        string literalEncodedSlashPath = "/sites/a/A%2fB.aspx";
        PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow blogPostRow = new()
        {
            ScanId = scanId,
            Identity = PnP.Scanning.Core.ClassicPages.Contracts.Page.PageIdentity.Item(siteId, postsListId, 7),
            SiteCollectionId = siteId, WebId = webId, ListId = postsListId, ListItemId = 7, ListTemplate = 301,
            SiteUrl = siteUrl, WebUrl = "/", PageUrl = encodedPostPath,
            PageName = "Post 7", PageType = "BlogPage", AssessmentStatus = "Complete",
        };
        ClassicCompatibilityPayload extraPayload = new(
            [MakePage(hashFileId, hashFilePath), MakePage(litSlashFileId, literalEncodedSlashPath), blogPostRow],
            [], [],
            [MakeFile(hashFileId, hashFilePath), MakeFile(litSlashFileId, literalEncodedSlashPath)],
            [web], scope, [], extraStats);
        ClassicReportSource extraSource = new(
            scanId, Guid.NewGuid(), Guid.NewGuid(), extraPayload,
            [new(0, scope.AuditWindowStart, scope.AuditWindowEnd, "q1", "succeeded", null)]);
        ClassicPageCsvRow[] extraRows = ClassicReportCsvProjection.SelectPages(extraSource, out ClassicPageOmission[] extraOmitted);
        Assert.Empty(extraOmitted);
        ClassicPageCsvRow hashCsv = Assert.Single(extraRows, r => r.PageUrl == hashFilePath);
        Assert.Equal("ExactContentLocator", hashCsv.UsageAttributionState);
        Assert.Equal(2, hashCsv.AuditViewsCount);
        ClassicPageCsvRow postCsv = Assert.Single(extraRows, r => r.PageUrl == encodedPostPath);
        Assert.Equal("ExactContentLocator", postCsv.UsageAttributionState);
        Assert.Equal(3, postCsv.AuditViewsCount);
        // Physical file literally named "A%2fB.aspx" gets ONLY A%252FB.aspx (1 view), NEVER A%2FB.aspx!
        ClassicPageCsvRow litSlashCsv = Assert.Single(extraRows, r => r.PageUrl == literalEncodedSlashPath);
        Assert.Equal("ExactContentLocator", litSlashCsv.UsageAttributionState);
        Assert.Equal(1, litSlashCsv.AuditViewsCount);

        // Verify streaming EphemeralAuditIndex parity for A#B.aspx, Team%20Posts/Post.aspx?ID=7, and A%2fB.aspx!
        await using EphemeralAuditIndex extraIndex = await EphemeralAuditIndex.BuildFromStatsAsync(
            extraStats, [siteUrl], CancellationToken.None);
        Assert.Equal(2, extraIndex.LookupAggregatedForSite(
            siteUrl, ClassicPageAuditAnalysis.PhysicalPageAuditKey("https://contoso.sharepoint.com" + hashFilePath, siteUrl), null)?.Views);
        Assert.Equal(3, extraIndex.LookupAggregatedForSite(
            siteUrl, ClassicPageAuditAnalysis.AuditUriKey("https://contoso.sharepoint.com" + encodedPostPath), null)?.Views);
        Assert.Equal(1, extraIndex.LookupAggregatedForSite(
            siteUrl, ClassicPageAuditAnalysis.PhysicalPageAuditKey("https://contoso.sharepoint.com" + literalEncodedSlashPath, siteUrl), null)?.Views);

        // 4. Two distinct Posts lists with URI-equivalent renderer addresses (/Team%20Posts/ vs /Team Posts/ for ID=7)
        //    MUST deduplicate to ONE owner + ONE SharedAddress omission so audit views are never double-counted!
        Guid secondPostsListId = Guid.Parse("88888888-9999-aaaa-bbbb-cccccccccccc");
        PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow decodedDuplicatePostRow = new()
        {
            ScanId = scanId,
            Identity = PnP.Scanning.Core.ClassicPages.Contracts.Page.PageIdentity.Item(siteId, secondPostsListId, 7),
            SiteCollectionId = siteId, WebId = webId, ListId = secondPostsListId, ListItemId = 7, ListTemplate = 301,
            SiteUrl = siteUrl, WebUrl = "/", PageUrl = "/sites/a/Lists/Team Posts/Post.aspx?ID=7",
            PageName = "Post 7 Duplicate", PageType = "BlogPage", AssessmentStatus = "Complete",
        };
        ClassicCompatibilityPayload dupPostsPayload = new(
            [blogPostRow, decodedDuplicatePostRow], [], [], [], [web], scope, [], extraStats);
        ClassicReportSource dupPostsSource = new(
            scanId, Guid.NewGuid(), Guid.NewGuid(), dupPostsPayload,
            [new(0, scope.AuditWindowStart, scope.AuditWindowEnd, "q1", "succeeded", null)]);
        ClassicPageCsvRow[] dedupedRows = ClassicReportCsvProjection.SelectPages(dupPostsSource, out ClassicPageOmission[] dedupedOmitted);
        ClassicPageCsvRow singleOwner = Assert.Single(dedupedRows);
        Assert.Equal(3, singleOwner.AuditViewsCount);
        ClassicPageOmission sharedOmission = Assert.Single(dedupedOmitted);
        Assert.Equal(ClassicPageOmission.SharedAddress, sharedOmission.Reason);

        // 5. Two DIFFERENT WEBS in the same site collection declaring encoding-equivalent site-relative Posts renderers
        //    (/Team%20Posts/Post.aspx?ID=7 on "/" and /Team Posts/Post.aspx?ID=7 on "/sub") MUST NOT double-count views!
        Guid subWebId = Guid.Parse("99999999-aaaa-bbbb-cccc-dddddddddddd");
        PnP.Scanning.Core.ClassicPages.Contracts.Web.WebFacts subWeb = new(
            siteUrl, "/sub", "BLOG#0", siteId, subWebId, DateTime.UnixEpoch, [], [],
            null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
            null, PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
            null, 0, null,
            PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.NotAttempted,
            PnP.Scanning.Core.ClassicPages.Contracts.Shared.SourceReadState.Complete);
        PnP.Scanning.Core.ClassicPages.Contracts.Page.ClassicPageRow subWebPostRow = new()
        {
            ScanId = scanId,
            Identity = PnP.Scanning.Core.ClassicPages.Contracts.Page.PageIdentity.Item(siteId, secondPostsListId, 7),
            SiteCollectionId = siteId, WebId = subWebId, ListId = secondPostsListId, ListItemId = 7, ListTemplate = 301,
            SiteUrl = siteUrl, WebUrl = "/sub", PageUrl = "/sites/a/Lists/Team Posts/Post.aspx?ID=7",
            PageName = "SubWeb Post 7", PageType = "BlogPage", AssessmentStatus = "Complete",
        };
        ClassicCompatibilityPayload twoWebPayload = new(
            [blogPostRow, subWebPostRow], [], [], [], [web, subWeb], scope, [], extraStats);
        ClassicReportSource twoWebSource = new(
            scanId, Guid.NewGuid(), Guid.NewGuid(), twoWebPayload,
            [new(0, scope.AuditWindowStart, scope.AuditWindowEnd, "q1", "succeeded", null)]);
        ClassicPageCsvRow[] twoWebRows = ClassicReportCsvProjection.SelectPages(twoWebSource, out ClassicPageOmission[] twoWebOmitted);
        Assert.Empty(twoWebOmitted);
        Assert.Equal(2, twoWebRows.Length);
        ClassicPageCsvRow rootWebPost = Assert.Single(twoWebRows, r => r.WebUrl == "/");
        ClassicPageCsvRow childWebPost = Assert.Single(twoWebRows, r => r.WebUrl == "/sub");
        Assert.Equal("ExactContentLocator", rootWebPost.UsageAttributionState);
        Assert.Equal(3, rootWebPost.AuditViewsCount);
        Assert.Equal("ItemLocatorNotObserved", childWebPost.UsageAttributionState);
        Assert.Null(childWebPost.AuditViewsCount);
        Assert.Equal(3, twoWebRows.Sum(r => r.AuditViewsCount ?? 0));

        // Streaming EphemeralAuditIndex.TryClaimListItemAuditKey enforces the exact same single-claim guarantee across webs!
        string encodedKey = ClassicPageAuditAnalysis.AuditUriKey("https://contoso.sharepoint.com/sites/a/Lists/Team%20Posts/Post.aspx?ID=7");
        string decodedKey = ClassicPageAuditAnalysis.AuditUriKey("https://contoso.sharepoint.com/sites/a/Lists/Team Posts/Post.aspx?ID=7");
        Assert.Equal(encodedKey, decodedKey);
        Assert.True(extraIndex.TryClaimListItemAuditKey(siteUrl, encodedKey));
        Assert.False(extraIndex.TryClaimListItemAuditKey(siteUrl, decodedKey));

        // 6. Long Unicode Posts renderer exceeding 512 UTF-8 bytes MUST keep ?ID=7 and ?ID=8 strictly distinct in
        //    SQLite (no NUL-character truncation at >512 bytes in Microsoft.Data.Sqlite / SQLitePCLRaw)!
        string longUnicodeFolder = string.Concat(Enumerable.Repeat("café-页面-", 45)); // > 512 UTF-8 bytes!
        string longPost7 = $"{siteUrl}/Lists/{longUnicodeFolder}/Post.aspx?ID=7";
        string longPost8 = $"{siteUrl}/Lists/{longUnicodeFolder}/Post.aspx?ID=8";
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(ClassicPageAuditAnalysis.AuditUriKey(longPost7)) > 550);
        ClassicAuditPageStats[] longStats =
        [
            new(longPost7, 3, 0, 0, ["u7a", "u7b"]),
            new(longPost8, 7, 1, 0, ["u8a", "u8b", "u8c"]),
        ];
        await using EphemeralAuditIndex longIndex = await EphemeralAuditIndex.BuildFromStatsAsync(
            longStats, [siteUrl], CancellationToken.None);
        string longKey7 = ClassicPageAuditAnalysis.AuditUriKey(longPost7);
        string longKey8 = ClassicPageAuditAnalysis.AuditUriKey(longPost8);
        Assert.True(longIndex.TryClaimListItemAuditKey(siteUrl, longKey7));
        Assert.True(longIndex.TryClaimListItemAuditKey(siteUrl, longKey8));
        AggregatedAuditUsage? agg7 = longIndex.LookupAggregatedForSite(siteUrl, longKey7, null);
        AggregatedAuditUsage? agg8 = longIndex.LookupAggregatedForSite(siteUrl, longKey8, null);
        Assert.NotNull(agg7);
        Assert.NotNull(agg8);
        Assert.Equal(3, agg7!.Value.Views);
        Assert.Equal(2, agg7.Value.UniqueUsers);
        Assert.Equal(7, agg8!.Value.Views);
        Assert.Equal(1, agg8.Value.Creates);
        Assert.Equal(3, agg8.Value.UniqueUsers);
    }

    [Fact]
    public async Task Pre_upgrade_v5_finished_export_succeeds_and_production_RestartAsync_upgrades_paused_v5_analysis_and_collection_cleanly()
    {
        using StoreCase data = new("v5-upgrade-and-no-mixed-resume");
        ClassicContentFixture source = new()
        {
            AuditStatus = "succeeded",
            AuditBody = JsonSerializer.Serialize(new
            {
                value = new object[]
                {
                    new
                    {
                        operation = "ClassicPageViewed",
                        objectId = "/sites/a/SitePages/Home.aspx",
                        userId = "u1@contoso.invalid",
                        auditData = new { SiteUrl = "https://contoso.sharepoint.com/sites/a/" },
                    },
                    new
                    {
                        operation = "ClassicPageViewed",
                        objectId = "http://contoso.sharepoint.com/sites/a/SitePages/Bad.aspx",
                        userId = "u2@contoso.invalid",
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
        Guid snapshotId = Guid.Parse(ticket.SnapshotId);
        Guid pipelineRootId = Guid.Parse(ticket.RunId);
        Assert.Equal(ScanStatus.Finished, await coordinator.WaitForCompletionAsync(assessment));

        // 1. Simulate a finished pre-upgrade classic-pages-v5 analysis run materialized under version "2" with stale
        //    split encoding-equivalent audit usage rows -> EnsureClassicReportReadyAsync MUST rebuild ONCE to version "3"
        //    and reuse read-only on subsequent exports, while CSV export succeeds cleanly!
        Guid finishedAnalysisRunId;
        using (ScanContext db = data.Store.CreateContext(assessment))
        {
            foreach (PhaseRunRow pr in await db.PhaseRuns.Where(r => r.RuleVersion == ClassicContentContract.RuleVersion).ToListAsync())
                pr.RuleVersion = ClassicContentContract.PreviousExportableRuleVersion;
            foreach (AnalysisRunRow ar in await db.AnalysisRuns.ToListAsync())
                ar.RuleVersion = ClassicContentContract.PreviousExportableRuleVersion;
            finishedAnalysisRunId = (await db.AnalysisRuns.SingleAsync()).AnalysisRunId;
            Property versionProp = await db.Properties.SingleAsync(
                p => p.ScanId == assessment && p.Name == PipelineStore.MaterializedVersionProperty);
            versionProp.Value = "2";
            // Inject stale split audit row that version "2" could retain before AuditUriKey unification
            db.ClassicPageAuditUsages.Add(new ClassicPageAuditUsage
            {
                ScanId = assessment,
                SiteUrl = ClassicContentFixture.Site,
                WebUrl = "/",
                PageUrl = "/sites/a/SitePages/StaleV2Split.aspx",
                AuditWindowStart = DateTime.UnixEpoch,
                AuditWindowEnd = DateTime.UnixEpoch.AddDays(1),
                QueryStatus = "succeeded",
                AuditViewsCount = 99,
            });
            await db.SaveChangesAsync();
        }

        int beforeUpgradeMaterializes = data.Store.MaterializeExecutionsForTesting;
        await data.Store.EnsureClassicReportReadyAsync(assessment, finishedAnalysisRunId, CancellationToken.None);
        Assert.Equal(beforeUpgradeMaterializes + 1, data.Store.MaterializeExecutionsForTesting);
        // Second call MUST reuse read-only without rebuilding again!
        await data.Store.EnsureClassicReportReadyAsync(assessment, finishedAnalysisRunId, CancellationToken.None);
        Assert.Equal(beforeUpgradeMaterializes + 1, data.Store.MaterializeExecutionsForTesting);
        using (ScanContext db = data.Store.CreateContext(assessment, readOnly: true))
        {
            Property versionProp = await db.Properties.SingleAsync(
                p => p.ScanId == assessment && p.Name == PipelineStore.MaterializedVersionProperty);
            Assert.Equal(PipelineStore.CurrentMaterializedVersion, versionProp.Value);
            Assert.DoesNotContain(
                await db.ClassicPageAuditUsages.AsNoTracking().ToListAsync(),
                r => r.PageUrl == "/sites/a/SitePages/StaleV2Split.aspx");
        }

        string v5ExportDir = Path.Combine(data.DirectoryPath, "export-v5-finished");
        Directory.CreateDirectory(v5ExportDir);
        using (ScanContext db = data.Store.CreateContext(assessment, readOnly: true))
        {
            await ClassicReportCsvProjection.ExportAsync(
                db,
                assessment,
                v5ExportDir,
                new CsvHelper.Configuration.CsvConfiguration(System.Globalization.CultureInfo.InvariantCulture),
                CancellationToken.None);
        }

        Assert.True(File.Exists(Path.Combine(v5ExportDir, ClassicReportCsvProjection.PagesCsv)));

        // 2. Simulate a PAUSED / incomplete pre-upgrade classic-pages-v5 PIPELINE root during Analysis (preserving
        //    its Collection child with 2 recorded ReadIssues + partial v5 Analysis child with missing skippedRecords):
        //    production RestartAsync MUST upgrade IN PLACE on the same Pipeline root with a brand-new v6 Analysis child!
        Guid staleV5ChildId;
        using (ScanContext db = data.Store.CreateContext(assessment))
        {
            PhaseRunRow root = await db.PhaseRuns.SingleAsync(r => r.RunId == pipelineRootId);
            PhaseRunRow collChild = await db.PhaseRuns.SingleAsync(r => r.ParentRunId == pipelineRootId && r.Kind == PhaseKind.Collection);
            collChild.ErrorCount = 2; // Verify original collection read issues survive the v5 -> v6 upgrade!
            PhaseRunRow analysisChild = await db.PhaseRuns.SingleAsync(r => r.ParentRunId == pipelineRootId && r.Kind == PhaseKind.Analysis);
            staleV5ChildId = analysisChild.RunId;

            root.Status = ScanStatus.Paused;
            root.CurrentPhase = PhaseKind.Analysis;
            root.RuleVersion = ClassicContentContract.PreviousExportableRuleVersion;
            analysisChild.Status = ScanStatus.Paused;
            analysisChild.RuleVersion = ClassicContentContract.PreviousExportableRuleVersion;

            // Replace AuditPage result on the paused v5 child with a pre-upgrade checkpoint missing skippedRecords
            SourceObservationRow auditObs = await db.SourceObservations.AsNoTracking()
                .SingleAsync(o => o.SnapshotId == snapshotId && o.SourceIdentity.StartsWith("AuditPage:"));
            AnalysisResultRow auditResult = await db.AnalysisResults
                .SingleAsync(r => r.AnalysisRunId == staleV5ChildId && r.ObservationId == auditObs.ObservationId);
            auditResult.PayloadJson = VersionedJson.From(new { kind = "AuditPage", Chunk = 0, output = Array.Empty<ClassicAuditPageStats>() }).Json;
            (await db.Scans.SingleAsync(s => s.ScanId == assessment)).Status = ScanStatus.Paused;
            await db.SaveChangesAsync();
        }

        // 2a. A tampered/mismatched CheckpointJson manifestDigest MUST fail closed with SnapshotIntegrityException
        //     without mutating RuleVersion, root Status, or the prior v5 analysis child!
        string originalCheckpointJson;
        using (ScanContext db = data.Store.CreateContext(assessment))
        {
            PhaseRunRow root = await db.PhaseRuns.SingleAsync(r => r.RunId == pipelineRootId);
            originalCheckpointJson = root.CheckpointJson!;
            root.CheckpointJson = VersionedJson.From(new { stage = "Analysis", manifestDigest = "mismatched-digest" }).Json;
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<SnapshotIntegrityException>(() => coordinator.RestartAsync(assessment));
        using (ScanContext db = data.Store.CreateContext(assessment))
        {
            PhaseRunRow root = await db.PhaseRuns.SingleAsync(r => r.RunId == pipelineRootId);
            PhaseRunRow v5Child = await db.PhaseRuns.SingleAsync(r => r.RunId == staleV5ChildId);
            Assert.Equal(ClassicContentContract.PreviousExportableRuleVersion, root.RuleVersion);
            Assert.Equal(ScanStatus.Paused, root.Status);
            Assert.Equal(ScanStatus.Paused, v5Child.Status);
            // Restore valid checkpoint for the live upgrade assertion below.
            root.CheckpointJson = originalCheckpointJson;
            await db.SaveChangesAsync();
        }

        int finishNotifications = 0;
        TaskCompletionSource<Guid> firstNotified = new(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.AssessmentFinished = id =>
        {
            Interlocked.Increment(ref finishNotifications);
            firstNotified.TrySetResult(id);
            return Task.CompletedTask;
        };

        PhaseReply upgradedPipeline = await coordinator.RestartAsync(assessment);
        Assert.Equal(pipelineRootId.ToString(), upgradedPipeline.RunId); // Same Pipeline root — zero duplicate roots!
        Assert.NotEqual(staleV5ChildId.ToString(), upgradedPipeline.AnalysisRunId); // Fresh v6 analysis child!
        Assert.Equal(ClassicContentContract.RuleVersion, upgradedPipeline.RuleVersion);
        Assert.Equal(ScanStatus.Finished, await coordinator.WaitForCompletionAsync(assessment));
        Assert.Equal(assessment, await firstNotified.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, finishNotifications);

        // Single assessment entry in ListAsync, status Finished, and original Collection ReadIssues == 2 retained!
        ListReply listed = await coordinator.ListAsync(new ListRequest());
        ListScanResponse onlyEntry = Assert.Single(listed.Status, s => s.Id == assessment.ToString());
        Assert.Equal(ScanStatus.Finished.ToString(), onlyEntry.Status);
        Assert.Equal(2, onlyEntry.ReadIssues);

        string v6ExportDir = Path.Combine(data.DirectoryPath, "export-v6-reanalyzed");
        Directory.CreateDirectory(v6ExportDir);
        using (ScanContext db = data.Store.CreateContext(assessment, readOnly: true))
        {
            await ClassicReportCsvProjection.ExportAsync(
                db,
                assessment,
                v6ExportDir,
                new CsvHelper.Configuration.CsvConfiguration(System.Globalization.CultureInfo.InvariantCulture),
                CancellationToken.None);
        }

        Assert.Equal(1L, ClassicReportCsvProjection.ReadUnrecognizedAuditRecordCount(v6ExportDir, assessment));

        // 2b. Verify crash recovery between FinishAnalysisAsync(v6Child) and MaterializeClassicAsync/SettleRootAsync
        //     AND durable AssessmentFinished notification across coordinator recreation!
        using (ScanContext db = data.Store.CreateContext(assessment))
        {
            PhaseRunRow root = await db.PhaseRuns.SingleAsync(r => r.RunId == pipelineRootId);
            root.Status = ScanStatus.Running;
            root.EndedAtUtc = null;
            (await db.Scans.SingleAsync(s => s.ScanId == assessment)).Status = ScanStatus.Running;
            await db.Properties.Where(p => p.ScanId == assessment &&
                                           (p.Name == "ClassicMaterializedRunId" || p.Name == "ClassicMaterializedReportDigest"))
                .ExecuteDeleteAsync();
            await db.SaveChangesAsync();
        }

        // Simulate engine restart: MarkInterruptedRunsAsync terminates the Running Pipeline root while leaving the Finished v6 child intact.
        await data.Store.MarkInterruptedRunsAsync(CancellationToken.None);
        int secondCoordinatorNotifications = 0;
        TaskCompletionSource<Guid> secondNotified = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PipelineCoordinator restartedCoordinator = new(
            new(data.DirectoryPath),
            ClassicPageModule.Registry(source.OpenAsync),
            new ForbiddenOnlineEnvironment())
        {
            AssessmentFinished = id =>
            {
                Interlocked.Increment(ref secondCoordinatorNotifications);
                secondNotified.TrySetResult(id);
                return Task.CompletedTask;
            },
        };
        PhaseReply recoveredReply = await restartedCoordinator.RestartAsync(assessment);
        Assert.Equal(pipelineRootId.ToString(), recoveredReply.RunId);
        Assert.Equal(upgradedPipeline.AnalysisRunId, recoveredReply.AnalysisRunId);
        Assert.Equal(ScanStatus.Finished, await restartedCoordinator.WaitForCompletionAsync(assessment));
        Assert.Equal(assessment, await secondNotified.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, secondCoordinatorNotifications);
        using (ScanContext db = data.Store.CreateContext(assessment, readOnly: true))
        {
            Assert.Equal(ScanStatus.Finished, (await db.Scans.SingleAsync(s => s.ScanId == assessment)).Status);
            Assert.Equal(
                upgradedPipeline.AnalysisRunId,
                (await db.Properties.SingleAsync(p => p.ScanId == assessment && p.Name == "ClassicMaterializedRunId")).Value);
        }

        // 3. Simulate a v5 pipeline paused DURING COLLECTION (unsealed snapshot, zero analysis runs):
        //    production RestartAsync MUST upgrade the root to v6, preserve already-collected checkpoints (no duplicate
        //    sites/webs reads), seal, analyze consistently under v6, and finish!
        using StoreCase collData = new("v5-paused-in-collection-upgrade");
        ClassicContentFixture collSource = new()
        {
            BlockAt = "discovery",
            AuditStatus = "succeeded",
            AuditBody = source.AuditBody,
        };
        PipelineCoordinator collCoord = new(
            collData.Store,
            ClassicPageModule.Registry(collSource.OpenAsync),
            new ForbiddenOnlineEnvironment());
        PhaseReply collTicket = await collCoord.StartPipelineAsync(
            new() { Collection = new() { Module = ClassicPageModule.Key, ParametersJson = VersionedJson.Empty.Json, CollectionOptions = start } });
        Guid collAssessment = Guid.Parse(collTicket.AssessmentId);
        await collSource.Reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await collCoord.PauseAsync(collAssessment, all: false);
        Assert.Equal(ScanStatus.Paused, await collCoord.WaitForCompletionAsync(collAssessment));

        // Rewrite persisted RuleVersion on the paused collection-phase root to classic-pages-v5 (simulating pre-upgrade pause).
        using (ScanContext db = collData.Store.CreateContext(collAssessment))
        {
            foreach (PhaseRunRow pr in await db.PhaseRuns.Where(r => r.RuleVersion == ClassicContentContract.RuleVersion).ToListAsync())
                pr.RuleVersion = ClassicContentContract.PreviousExportableRuleVersion;
            await db.SaveChangesAsync();
        }

        collSource.BlockAt = null;
        PhaseReply resumedColl = await collCoord.RestartAsync(collAssessment);
        Assert.Equal(collTicket.RunId, resumedColl.RunId);
        Assert.Equal(ClassicContentContract.RuleVersion, resumedColl.RuleVersion);
        Assert.Equal(ScanStatus.Finished, await collCoord.WaitForCompletionAsync(collAssessment));
        // Already-collected sites and webs checkpoints were preserved (never re-acquired)!
        Assert.Equal(1, collSource.Calls["sites"]);
        Assert.Equal(1, collSource.Calls["webs"]);

        string collExportDir = Path.Combine(collData.DirectoryPath, "export-coll-v6");
        Directory.CreateDirectory(collExportDir);
        using (ScanContext db = collData.Store.CreateContext(collAssessment, readOnly: true))
        {
            await ClassicReportCsvProjection.ExportAsync(
                db,
                collAssessment,
                collExportDir,
                new CsvHelper.Configuration.CsvConfiguration(System.Globalization.CultureInfo.InvariantCulture),
                CancellationToken.None);
        }

        Assert.Equal(1L, ClassicReportCsvProjection.ReadUnrecognizedAuditRecordCount(collExportDir, collAssessment));
    }

    private sealed class CapturingSink(Action<Serilog.Events.LogEvent> onEmit) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent) => onEmit(logEvent);
    }

    private sealed class DelegatingSink(Action<string> onEmit) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent) => onEmit(logEvent.RenderMessage());
    }
}
