using FluentAssertions;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;
using PnP.Scanning.Core.Discovery;
using PnP.Scanning.Core.Scanners.WebPartMapping;
using Xunit;

namespace PnP.Scanning.Core.Tests.Scanners;

/// <summary>Verifies native file-level assessment without inventing backing items or complete readiness.</summary>
public sealed class FileLevelPageProjectionTests
{
    private const string Site = "https://contoso.sharepoint.com/sites/team";
    private const string Web = "/sites/team/subweb";
    private static readonly string[] PagesLibrary = [Web + "/Pages"];

    /// <summary>Retains files without items and chooses only the extractor justified by their setup family.</summary>
    [Theory]
    [InlineData("SiteTemplates\\STS\\default.aspx", ClassicPageRules.WebPartPage)]
    [InlineData("SiteTemplates\\STS\\defaultdws.aspx", ClassicPageRules.WebPartPage)]
    [InlineData("SiteTemplates\\PROJECTSITE\\default.aspx", ClassicPageRules.WebPartPage)]
    [InlineData("Features\\BDR\\default.aspx", ClassicPageRules.WebPartPage)]
    [InlineData("1033\\STS\\doctemp\\smartpgs\\spstd1.aspx", ClassicPageRules.WebPartPage)]
    [InlineData("1033\\STS\\doctemp\\smartpgs\\bpstd.aspx", ClassicPageRules.WebPartPage)]
    [InlineData("Features\\SiteFeed\\newsfeed.aspx", ClassicPageRules.ASPXPage)]
    [InlineData("Features\\GettingStarted\\GettingStarted.aspx", ClassicPageRules.ASPXPage)]
    [InlineData("Features\\MobilityRedirect\\default.aspx", ClassicPageRules.ASPXPage)]
    [InlineData("Features\\GroupHomepage\\Home.aspx", ClassicPageRules.ASPXPage)]
    [InlineData("DocumentTemplates\\wkpstd.aspx", ClassicPageRules.ASPXPage)]
    [InlineData("Features\\BlogContent\\Post.aspx", ClassicPageRules.ASPXPage)]
    [InlineData("contoso\\templates\\myform.aspx", ClassicPageRules.ASPXPage)]
    [InlineData("", ClassicPageRules.ASPXPage)]
    [InlineData(null, ClassicPageRules.ASPXPage)]
    public void Missing_item_does_not_discard_physical_content(string setupPath, string expectedType)
    {
        DiscoveryEvidence row = Row(setupPath);
        row.HomePage = true;
        ClassicPageRow page = FileLevelPageProjection.Project(
            row,
            FileLevelPageProjection.ListAssociationState.Resolved);

        page.PageType.Should().Be(expectedType);
        page.RemediationCode.Should().Be(expectedType == ClassicPageRules.WebPartPage ? "CP1" : "CP5");
        page.ScanId.Should().Be(row.ScanId);
        page.SiteCollectionId.Should().Be(row.SiteCollectionId);
        page.WebId.Should().Be(row.WebId);
        page.FileUniqueId.Should().Be(row.FileUniqueId);
        page.PageUrl.Should().Be(row.Url);
        page.PageName.Should().Be("page");
        page.HomePage.Should().BeTrue();
        page.ListId.Should().BeNull();
        page.ListItemId.Should().BeNull();
        page.ListUrl.Should().BeNull();
        page.ListTitle.Should().BeNull();
        page.ModifiedBy.Should().BeNull();
        page.ModifiedAt.Should().Be(default);
        row.AssessmentStatus.Should().Be("Complete");
        row.DiscoveryStatus.Should().Be("Discovered");
        row.ErrorCodes.Should()
            .Contain(FileLevelPageProjection.ListAssociationAbsentCode)
            .And.Contain(FileLevelPageProjection.ListItemAbsentCode);
    }

    /// <summary>Excludes proven stock forms and views while preserving their existence and diagnostics.</summary>
    [Theory]
    [InlineData("pages\\viewpage.aspx")]
    [InlineData("GLOBAL\\pages\\form.aspx")]
    public void Stock_forms_and_views_have_no_independent_content_surface(string setupPath)
    {
        DiscoveryEvidence row = Row(setupPath);
        FileLevelPageProjection.Project(row, FileLevelPageProjection.ListAssociationState.Resolved).Should().BeNull();
        row.AssessmentStatus.Should().Be("NotApplicable");
        row.DiscoveryStatus.Should().Be("Discovered");
        row.ErrorCodes.Should()
            .Contain(FileLevelPageProjection.SystemPageTemplateCode)
            .And.Contain(FileLevelPageProjection.ListItemAbsentCode);
    }

    /// <summary>Separates an absent association, an unmatched named owner and an unobserved list-backed association.</summary>
    [Theory]
    [InlineData(false, false, false, "Resolved")]
    [InlineData(true, false, false, "OwningListUnresolved")]
    [InlineData(true, true, false, "Resolved")]
    [InlineData(false, false, true, "Unknown")]
    public void Association_states_remain_distinct(bool namedList, bool matched, bool insideList, string expected)
    {
        DiscoveryEvidence row = Row("");
        if (namedList) row.ListId = Guid.NewGuid();
        if (insideList) row.Url = Web + "/Pages/page.aspx";
        FileLevelPageProjection.ListAssociationState actual =
            FileLevelPageProjection.ClassifyListAssociation(row, matched, PagesLibrary);
        actual.ToString().Should().Be(expected);
        FileLevelPageProjection.Project(row, actual).Should().NotBeNull();
        row.AssessmentStatus.Should()
            .Be(actual == FileLevelPageProjection.ListAssociationState.Resolved ? "Complete" : "Failed");
        if (actual == FileLevelPageProjection.ListAssociationState.OwningListUnresolved)
            row.ErrorCodes.Should()
                .Contain(FileLevelPageProjection.OwningListUnresolvedCode)
                .And.NotContain(FileLevelPageProjection.ListAssociationAbsentCode);
        if (actual == FileLevelPageProjection.ListAssociationState.Unknown)
            row.ErrorCodes.Should()
                .Contain(FileLevelPageProjection.ListAssociationUnknownCode)
                .And.NotContain(FileLevelPageProjection.ListAssociationAbsentCode);
    }

    /// <summary>Does not report an absent item when the native observation actually contains an item ID.</summary>
    [Fact]
    public void Unmatched_owner_with_observed_item_retains_only_the_owner_gap()
    {
        DiscoveryEvidence row = Row("");
        row.ListId = Guid.NewGuid();
        row.ListItemId = 12;
        FileLevelPageProjection.Project(row, FileLevelPageProjection.ListAssociationState.OwningListUnresolved);
        row.ErrorCodes.Should()
            .Contain(FileLevelPageProjection.OwningListUnresolvedCode)
            .And.NotContain(FileLevelPageProjection.ListItemAbsentCode);
    }

    /// <summary>Requires a physical server-relative path before claiming a file-level page.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    public void Missing_physical_locator_produces_a_failure_not_a_page(string url)
    {
        DiscoveryEvidence row = Row("");
        row.Url = url;
        FileLevelPageProjection.Project(row, FileLevelPageProjection.ListAssociationState.Resolved).Should().BeNull();
        row.AssessmentStatus.Should().Be("Failed");
        row.ErrorCodes.Should().Contain(DiscoveryGapCodes.IdentityMissing);
    }

    /// <summary>Matches list roots case-insensitively at a folder boundary rather than a shared textual prefix.</summary>
    [Theory]
    [InlineData(Web + "/Pages/foo.aspx", true)]
    [InlineData(Web + "/Pages/sub/foo.aspx", true)]
    [InlineData(Web + "/PAGES/foo.aspx", true)]
    [InlineData(Web + "/PagesArchive/foo.aspx", false)]
    [InlineData(Web + "/default.aspx", false)]
    [InlineData(Web + "/Pages", false)]
    [InlineData(null, false)]
    public void List_containment_respects_directory_boundaries(string url, bool expected) =>
        FileLevelPageProjection.IsInsideAnyListRootFolder(url, PagesLibrary).Should().Be(expected);

    /// <summary>Does not infer list membership from an unavailable or empty list-root set.</summary>
    [Fact]
    public void Empty_list_roots_do_not_invent_an_owner()
    {
        FileLevelPageProjection.IsInsideAnyListRootFolder(Web + "/Pages/foo.aspx", null).Should().BeFalse();
        FileLevelPageProjection.IsInsideAnyListRootFolder(Web + "/Pages/foo.aspx", []).Should().BeFalse();
        FileLevelPageProjection.IsInsideAnyListRootFolder(Web + "/Pages/foo.aspx", ["", "   "]).Should().BeFalse();
    }

    /// <summary>Never promotes empty or unread file-only zones to complete 100-percent page readiness.</summary>
    [Theory]
    [InlineData("Complete")]
    [InlineData("Denied")]
    [InlineData("NotAttempted")]
    public void Empty_or_unread_file_level_inventory_has_no_full_readiness(string status)
    {
        DiscoveryEvidence row = Row("SiteTemplates\\STS\\default.aspx");
        FilePageAnalysis output = Analyze(row, new(status));
        output.Page.Should().NotBeNull();
        output.Page.MappingPercentage.Should().Be(0);
        output.Page.WebPartCount.Should().Be(0);
        output.Page.UnmappedWebParts.Should().BeNull();
        output.Page.Identity.Should().Be(PageIdentity.File(row.SiteCollectionId.Value, row.FileUniqueId.Value));
        output.Discovery.DiscoveryStatus.Should().Be("Discovered");
        if (status != "Complete") output.Page.AssessmentStatus.Should().Be("Failed");
    }

    /// <summary>Keeps a registered list view or form that collection left unread out of the Pages, with its reason.</summary>
    [Fact]
    public void A_registered_list_view_or_form_left_unread_by_collection_is_not_a_page()
    {
        const string setupPath = "Features\\DocumentLibrary\\doclib\\Upload.aspx";
        FilePageAnalysis output = Analyze(Row(setupPath), new(ClassicAspxReadStates.NotRequested));
        output.Page.Should().BeNull();
        output.Parts.Should().BeEmpty();
        output.Error.Should().BeNull();
        output.Discovery.AssessmentStatus.Should().Be("NotApplicable");
        output.Discovery.ErrorCodes.Should().Be(FileLevelPageProjection.RegisteredListViewOrFormCode);
        Analyze(Row(setupPath), SourceReadState.NotAttempted).Page.Should().NotBeNull();
    }

    /// <summary>Reports a page whose stored web part data cannot be interpreted as failed and keeps the page.</summary>
    [Fact]
    public void Unreadable_web_part_data_fails_the_page_and_keeps_it()
    {
        ClassicPageWebPartSource part = new(
            Guid.NewGuid(),
            null,
            "Left",
            0,
            "Unreadable",
            false,
            false,
            "All",
            [],
            "<webParts><webPart",
            SourceReadState.Complete);
        FilePageAnalysis output = Analyze(Row("SiteTemplates\\STS\\default.aspx"), SourceReadState.Complete, [part]);
        output.Page.Should().NotBeNull();
        output.Page.AssessmentStatus.Should().Be("Failed");
        output.Page.WebPartCount.Should().Be(0);
        output.Parts.Should().BeEmpty();
        output.Error.Should().StartWith("XmlException: ");
        output.Discovery.AssessmentStatus.Should().Be("Failed");
        output.Discovery.ErrorStage.Should().Contain("WebPartAssessment");
        output.Discovery.ErrorCodes.Should().Contain("Failed");
        output.Discovery.ErrorDetail.Should().Contain("XmlException: ");
    }

    /// <summary>
    /// R1: On a page with readable web parts alongside a malformed export XML or structurally empty export XML,
    /// readable sibling parts are preserved rather than discarded.
    /// </summary>
    [Fact]
    public void Malformed_or_empty_export_xml_on_one_part_keeps_readable_sibling_parts()
    {
        ClassicPageWebPartSource image = new(
            Guid.NewGuid(),
            null,
            "Left",
            0,
            "Image",
            false,
            false,
            "All",
            [],
            "<webParts xmlns=\"http://schemas.microsoft.com/WebPart/v3\"><webPart><metaData><type name=\"Microsoft.SharePoint.WebPartPages.ImageWebPart, Microsoft.SharePoint, Version=16.0.0.0, Culture=neutral, PublicKeyToken=71e9bce111e9429c\" /></metaData></webPart></webParts>",
            SourceReadState.Complete);
        ClassicPageWebPartSource malformed = new(
            Guid.NewGuid(),
            null,
            "Left",
            1,
            "Malformed",
            false,
            false,
            "All",
            [],
            "<webParts><broken",
            SourceReadState.Complete);
        ClassicPageWebPartSource emptyXml = new(
            Guid.NewGuid(),
            null,
            "Left",
            2,
            "EmptyXml",
            false,
            false,
            "All",
            [],
            "<webParts />",
            SourceReadState.Complete);

        FilePageAnalysis output = Analyze(
            Row("SiteTemplates\\STS\\default.aspx"),
            SourceReadState.Complete,
            [image, malformed, emptyXml]);

        output.Page.Should().NotBeNull();
        output.Page.AssessmentStatus.Should().Be("Complete");
        output.Parts.Select(p => p.WebPartTitle).Should().Equal("Image", "Malformed", "EmptyXml");
        output.Parts.Single(p => p.WebPartTitle == "Image").WebPartType.Should().Contain("ImageWebPart");
        output.Parts.Single(p => p.WebPartTitle == "Malformed").WebPartType.Should().Be("Unknown");
        output.Parts.Single(p => p.WebPartTitle == "EmptyXml").WebPartType.Should().Be("Unknown");
        output.Discovery.ErrorStage.Should().Contain(ClassicWebPartReadStates.ExportXmlStage);
        output.Discovery.ErrorStage.Should().NotContain("WebPartAssessment");
        output.Discovery.ErrorDetail.Should().Contain("XmlException: ");

        // R2 #10: Verify downstream ClassicPageMeasurements preserves known WebPartCount while withholding mapping.
        FilePageEvidence capturedInput = new(
            Site,
            "/",
            output.Discovery.RecordKey,
            output.Discovery.ListId,
            null,
            null,
            [],
            [],
            [image, malformed, emptyXml],
            SourceReadState.NotAttempted,
            SourceReadState.Complete,
            null,
            SourceReadState.NotAttempted,
            FileLevelOnly: true,
            ListRootFolderUrls: []);
        PnP.Scanning.Core.Storage.ClassicPageDiscovery legacyDisposition = PnP.Scanning.Core.ClassicPages.Compatibility
            .DiscoveryEvidenceMapper.ToLegacy(output.Discovery);
        WebFacts measuredWeb = new(
            Site,
            "/",
            "STS#0",
            output.Discovery.SiteCollectionId!.Value,
            output.Discovery.WebId!.Value,
            default,
            [],
            [],
            null,
            SourceReadState.NotAttempted,
            null,
            SourceReadState.NotAttempted,
            null,
            0,
            null,
            SourceReadState.NotAttempted,
            SourceReadState.Complete);
        PnP.Scanning.Core.ClassicPages.Compatibility.ClassicPageMeasurements measured =
            PnP.Scanning.Core.ClassicPages.Compatibility.ClassicPageMeasurements.FromCaptured(
                capturedInput,
                output.Page,
                legacyDisposition,
                measuredWeb,
                output.Parts.Length);
        measured.PartCountKnown.Should().BeTrue();
        measured.MappingKnown.Should().BeFalse();
        measured.MappingReadState.Should().Be("Unavailable");
        measured.WebPartsReadState.Should().Be(ClassicWebPartReadStates.Partial);
    }

    /// <summary>
    /// R2 #1: When enrichment recovers a backing ListItemId that a reduced folder listing omitted, FilePageProjection
    /// reconciles the recovered ID onto the detached discovery candidate and runs full item-backed wiki/web-part
    /// assessment instead of discarding it as NotApplicable.
    /// </summary>
    [Fact]
    public void Recovered_list_item_id_survives_through_wiki_and_web_part_analysis()
    {
        Guid siteId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Guid webId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        Guid listId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        Guid fileId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        Guid partId = Guid.Parse("55555555-5555-5555-5555-555555555555");
        string pageUrl = "/sites/file/SitePages/Wiki.aspx";
        string controlId = "g_" + partId.ToString("D").Replace('-', '_');

        DiscoveryEvidence originalCandidate = new()
        {
            ScanId = Guid.NewGuid(),
            SiteUrl = Site,
            WebUrl = "/",
            RecordKey = "page:wiki-recovered",
            RowType = DiscoveryRowType.Page,
            ScopeType = "File",
            Url = pageUrl,
            FileName = "Wiki.aspx",
            SiteCollectionId = siteId,
            WebId = webId,
            ListId = listId,
            FileUniqueId = fileId,
            ListItemId = null,
            DiscoveryStatus = "Discovered",
            ErrorStage = "ReadFiles",
            ErrorCodes = PnP.Scanning.Core.Discovery.SetupPathEvidence.ListItemNotReadCode,
        };

        PhysicalFileFacts recoveredFacts = new()
        {
            ScanId = originalCandidate.ScanId,
            SiteCollectionId = siteId,
            FileUniqueId = fileId,
            WebId = webId,
            ListId = listId,
            ListItemId = 42,
            Length = 100,
            SiteUrl = Site,
            WebUrl = "/",
            ServerRelativeUrl = pageUrl,
            FileName = "Wiki.aspx",
            ContentTypeId = "0x010108",
            CustomizedPageStatus = "Customized",
            FileReadState = "Complete",
            ProvenanceJson = "[]",
            CoverageState = "Observed",
            FirstObservedAtUtc = DateTime.UnixEpoch,
            ObservedAtUtc = DateTime.UnixEpoch,
        };

        ClassicPageWebPartSource wikiPart = new(
            partId,
            controlId,
            "",
            0,
            "Image",
            false,
            false,
            "All",
            [],
            "<webParts xmlns=\"http://schemas.microsoft.com/WebPart/v3\"><webPart><metaData><type name=\"Microsoft.SharePoint.WebPartPages.ImageWebPart, Microsoft.SharePoint, Version=16.0.0.0, Culture=neutral, PublicKeyToken=71e9bce111e9429c\" /></metaData></webPart></webParts>",
            SourceReadState.Complete);

        Dictionary<string, SourceField> fields = new()
        {
            ["ID"] = SourceField.Of("Int32", 42),
            ["Title"] = SourceField.Of("String", "Recovered Wiki"),
            ["FileRef"] = SourceField.Of("String", pageUrl),
            ["FileLeafRef"] = SourceField.Of("String", "Wiki.aspx"),
            ["ContentTypeId"] = SourceField.Of("String", "0x010108"),
            ["WikiField"] = SourceField.Of(
                "String",
                $"<div class=\"ExternalClass\"><table id=\"layoutsTable\"><tbody><tr><td><div class=\"ms-rte-layoutszone-outer\"><div class=\"ms-rte-layoutszone-inner\"><div class=\"ms-rtestate-read ms-rte-wpbox\"><div class=\"ms-rtestate-read {partId:D}\" id=\"div_{partId:D}\"></div></div></div></div></td></tr></tbody></table></div>"),
        };

        FilePageEvidence enriched = new(
            Site,
            "/",
            originalCandidate.RecordKey,
            listId,
            "Site Pages",
            "/sites/file/SitePages",
            fields,
            [],
            [wikiPart],
            SourceReadState.Complete,
            SourceReadState.Complete,
            null,
            SourceReadState.NotAttempted,
            FileFacts: recoveredFacts,
            FileLevelOnly: false);

        WebFacts web = new(
            Site,
            "/",
            "STS#0",
            siteId,
            webId,
            default,
            [],
            [],
            null,
            SourceReadState.NotAttempted,
            null,
            SourceReadState.NotAttempted,
            null,
            0,
            null,
            SourceReadState.NotAttempted,
            SourceReadState.Complete);

        FilePageAnalysis output = FilePageProjection.Analyze(
            originalCandidate.ScanId,
            web,
            originalCandidate,
            enriched,
            new PnP.Scanning.Core.ClassicPages.Contracts.Module.ClassicCollectionOptions(false, true, true, false, 14),
            new PnP.Scanning.Core.Scanners.WebPartMapping.WebPartMappingManager());

        output.Error.Should().BeNull();
        output.Page.Should().NotBeNull();
        output.Page!.PageType.Should().Be(ClassicPageRules.WikiPage);
        output.Page.ListItemId.Should().Be(42);
        output.Page.AssessmentStatus.Should().Be("Complete");
        output.Discovery!.ListItemId.Should().Be(42);
        (output.Discovery.ErrorCodes ?? string.Empty).Should()
            .NotContain(PnP.Scanning.Core.Discovery.SetupPathEvidence.ListItemNotReadCode);
        output.Parts.Should().ContainSingle(p => p.WebPartType.Contains("ImageWebPart", StringComparison.Ordinal));
        // R3 #8: Omitted list item metadata never emits the contradictory list_item_absent code.
        DiscoveryEvidence omittedRow = Row("SiteTemplates\\STS\\default.aspx");
        omittedRow.ListId = listId;
        omittedRow.ListItemId = null;
        omittedRow.ErrorCodes = PnP.Scanning.Core.Discovery.SetupPathEvidence.ListItemNotReadCode;
        ClassicPageRow omittedPage = FileLevelPageProjection.Project(
            omittedRow,
            FileLevelPageProjection.ListAssociationState.Unknown,
            listItemMetadataOmitted: true);
        omittedPage.Should().NotBeNull();
        omittedRow.AssessmentStatus.Should().Be("Failed");
        omittedRow.ErrorCodes.Should().Contain(FileLevelPageProjection.ListAssociationUnknownCode);
        omittedRow.ErrorCodes.Should().NotContain(FileLevelPageProjection.ListItemAbsentCode);
    }

    /// <summary>
    /// M4: SiteSummaryAccumulator weights AvgMappingPercentage over the measurable population
    /// (MappableWebPartPages + UnmappedWebPartPages) so partial web-part pages counted in PagesWithWebParts do not
    /// dilute site-level average mapping percentage.
    /// </summary>
    [Fact]
    public void Site_summary_weights_average_mapping_by_measurable_pages_not_withheld_partial_pages()
    {
        PnP.Scanning.Core.Storage.ClassicWebSummary webWithMeasuredAndPartial = new()
        {
            SiteUrl = Site,
            WebUrl = "/",
            Template = "STS#0",
            PagesWithWebParts = 2,
            MappableWebPartPages = 1,
            UnmappedWebPartPages = 0,
            AvgMappingPercentage = 100,
        };
        PnP.Scanning.Core.Storage.ClassicWebSummary webWithPartialOnly = new()
        {
            SiteUrl = Site,
            WebUrl = "/sub",
            Template = "STS#0",
            PagesWithWebParts = 1,
            MappableWebPartPages = 0,
            UnmappedWebPartPages = 0,
            AvgMappingPercentage = 0,
        };

        PnP.Scanning.Core.Storage.ClassicSiteSummary site = PnP.Scanning.Core.ClassicPages.Compatibility
            .ClassicCompatibility.BuildSite(
                Guid.NewGuid(),
                Site,
                [webWithMeasuredAndPartial, webWithPartialOnly]);

        site.PagesWithWebParts.Should().Be(3);
        site.MappableWebPartPages.Should().Be(1);
        site.UnmappedWebPartPages.Should().Be(0);
        site.AvgMappingPercentage.Should().Be(100);
    }

    /// <summary>
    /// A web part SharePoint cannot read the properties of (the list view web part of a list that is not there) is kept
    /// without them beside the parts read whole: the page is assessed, keeps both parts and says which one was not read.
    /// </summary>
    [Fact]
    public void A_web_part_whose_properties_cannot_be_read_keeps_the_page_and_its_other_parts()
    {
        ClassicPageWebPartSource image = new(
            Guid.NewGuid(),
            null,
            "Left",
            0,
            "Image",
            false,
            false,
            "All",
            [],
            "<webParts xmlns=\"http://schemas.microsoft.com/WebPart/v3\"><webPart><metaData><type name=\"Microsoft.SharePoint.WebPartPages.ImageWebPart, Microsoft.SharePoint, Version=16.0.0.0, Culture=neutral, PublicKeyToken=71e9bce111e9429c\" /></metaData></webPart></webParts>",
            SourceReadState.Complete);
        ClassicPageWebPartSource lost = new(
            Guid.NewGuid(),
            null,
            "Left",
            1,
            "Lost list",
            false,
            false,
            "None",
            [],
            null,
            SourceReadState.NotAttempted,
            new SourceReadState(
                "Failed",
                "TargetInvocationException: Exception has been thrown by the target of an invocation."));
        ClassicPageWebPartSource[] parts = [image, lost];
        SourceReadState state = ClassicWebPartReadStates.Of(parts);
        state.Status.Should().Be(ClassicWebPartReadStates.Partial);
        state.Error.Should().Contain("'Lost list'").And.Contain("TargetInvocationException").And.NotContain("'Image'");

        FilePageAnalysis output = Analyze(Row("SiteTemplates\\STS\\default.aspx"), state, parts);

        output.Page.Should().NotBeNull();
        output.Page.AssessmentStatus.Should().Be("Complete");
        output.Error.Should().BeNull();
        output.Parts.Select(part => part.WebPartTitle).Should().Equal("Image", "Lost list");
        output.Parts.Single(part => part.WebPartTitle == "Lost list").WebPartType.Should().Be("Unknown");
        output.Parts.Single(part => part.WebPartTitle == "Image").WebPartType.Should().Contain("ImageWebPart");
        output.Discovery.AssessmentStatus.Should().Be("Complete");
        output.Discovery.ErrorStage.Should()
            .Contain(ClassicWebPartReadStates.PropertiesStage)
            .And.NotContain("WebPartAssessment");
        output.Discovery.ErrorCodes.Should()
            .Contain(ClassicWebPartReadStates.PropertiesUnreadableCode)
            .And.NotContain("Failed");
        output.Discovery.ErrorDetail.Should().Contain("'Lost list'");
    }

    /// <summary>A web part read with its properties keeps the stored shape of earlier versions and a complete read.</summary>
    [Fact]
    public void A_web_part_read_whole_keeps_its_stored_shape_and_a_complete_read()
    {
        ClassicPageWebPartSource part = new(
            Guid.Empty,
            null,
            "Left",
            0,
            "Image",
            false,
            false,
            "All",
            [],
            null,
            SourceReadState.NotAttempted);
        System.Text.Json.JsonSerializer.Serialize(part).Should().NotContain("PropertiesState");
        ClassicWebPartReadStates.Of([part]).Should().Be(SourceReadState.Complete);
        ClassicWebPartReadStates.Of([]).Should().Be(SourceReadState.Complete);
        ClassicWebPartReadStates.Read(SourceReadState.Complete).Should().BeTrue();
        ClassicWebPartReadStates.Read(new(ClassicWebPartReadStates.Partial)).Should().BeTrue();
        ClassicWebPartReadStates.Read(new("Failed")).Should().BeFalse();
    }

    /// <summary>Builds native analysis inputs with no online context or fabricated list item.</summary>
    private static FilePageAnalysis Analyze(
        DiscoveryEvidence row,
        SourceReadState partsState,
        ClassicPageWebPartSource[] webParts = null)
    {
        WebFacts web = new(
            Site,
            Web,
            "STS#0",
            row.SiteCollectionId.Value,
            row.WebId.Value,
            default,
            [],
            [],
            null,
            SourceReadState.NotAttempted,
            null,
            SourceReadState.NotAttempted,
            null,
            0,
            null,
            SourceReadState.NotAttempted,
            SourceReadState.Complete);
        FilePageEvidence source = new(
            Site,
            Web,
            row.RecordKey,
            null,
            null,
            null,
            [],
            [],
            webParts ?? [],
            SourceReadState.NotAttempted,
            partsState,
            null,
            SourceReadState.NotAttempted,
            FileLevelOnly: true,
            ListRootFolderUrls: []);
        return FilePageProjection.Analyze(
            row.ScanId,
            web,
            row,
            source,
            new(false, true, true, false, 14, null),
            new WebPartMappingManager());
    }

    /// <summary>Creates synthetic physical discovery evidence with real native GUIDs and no backing item.</summary>
    private static DiscoveryEvidence Row(string setupPath) =>
        new()
        {
            ScanId = Guid.NewGuid(),
            SiteUrl = Site,
            WebUrl = Web,
            RecordKey = "page:fixture",
            RowType = DiscoveryRowType.Page,
            ScopeType = "File",
            Url = Web + "/page.aspx",
            FileName = "page.aspx",
            SiteCollectionId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            WebId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            FileUniqueId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            SetupPath = setupPath,
            DiscoveryStatus = "Discovered",
            ObservedAtUtc = DateTime.UtcNow,
        };
}