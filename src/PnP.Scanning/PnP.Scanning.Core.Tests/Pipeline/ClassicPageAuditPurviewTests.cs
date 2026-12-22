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
    }
}
