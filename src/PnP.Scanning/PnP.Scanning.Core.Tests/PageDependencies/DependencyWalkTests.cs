#nullable enable
using System.Text.Json;
using PnP.Scanning.Core.PageDependencies;
using Xunit;
using static PnP.Scanning.Core.Tests.PageDependencies.PageDependencyFixture;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>
/// Proves the walk on synthetic pages for the groups Page, Master pages and page layouts, Server controls, Page
/// content and files, and Web parts, and the invariants every group relies on.
/// </summary>
public sealed class DependencyWalkTests
{
    private const string NewsPage = SitePath + "/Pages/news.aspx";
    private const string ToolsPage = SitePath + "/SitePages/tools.aspx";
    private const string HomePage = SitePath + "/SitePages/Home.aspx";
    private const string AboutPage = SitePath + "/SitePages/About.aspx";
    private const string DashboardPage = SitePath + "/SitePages/Dashboard.aspx";
    private const string Layout = Gallery + "/ArticleLeft.aspx";
    private const string BrandMaster = Gallery + "/brand.master";
    private const string DefaultMaster = Gallery + "/seattle.master";
    private const string Banner = SitePath + "/SiteAssets/controls/Banner.ascx";
    private const string IntroFile = SitePath + "/SiteAssets/intro.html";

    private static readonly Guid TasksList = new("44444444-4444-4444-8444-444444444444");
    private static readonly Guid ListPart = new("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid LinkedPart = new("aaaaaaaa-0000-4000-8000-000000000002");
    private static readonly Guid InlinePart = new("aaaaaaaa-0000-4000-8000-000000000003");

    private static readonly string[] EveryPage = [NewsPage, ToolsPage, HomePage, AboutPage, DashboardPage];

    private const string WikiPageMarkup =
        "<%@ Page Inherits=\"Microsoft.SharePoint.WebPartPages.WikiEditPage,Microsoft.SharePoint\" MasterPageFile=\"~masterurl/default.master\" %>\n" +
        "<SharePoint:EmbeddedFormField FieldName=\"WikiField\" runat=\"server\" />";

    private const string LayoutMarkup =
        "<%@ Page language=\"C#\" Inherits=\"Microsoft.SharePoint.Publishing.PublishingLayoutPage,Microsoft.SharePoint.Publishing\" MasterPageFile=\"~masterurl/custom.master\" %>\n" +
        "<%@ Register Tagprefix=\"SharePointWebControls\" Namespace=\"Microsoft.SharePoint.WebControls\" Assembly=\"Microsoft.SharePoint, Version=16.0.0.0\" %>\n" +
        "<asp:Content ContentPlaceholderID=\"PlaceHolderMain\" runat=\"server\">\n" +
        "<WebPartPages:WebPartZone runat=\"server\" ID=\"TopZone\" Title=\"Top\" />\n" +
        "<PublishingWebControls:RichHtmlField FieldName=\"PublishingPageContent\" runat=\"server\"/>\n" +
        "</asp:Content>";

    private const string BrandMasterMarkup =
        "<%@ Master language=\"C#\" %>\n" +
        "<SharePoint:CssRegistration Name=\"<% $SPUrl:~sitecollection/Style Library/brand/brand.css %>\" runat=\"server\" />\n" +
        "<SharePoint:ScriptLink Name=\"sp.js\" runat=\"server\" />\n" +
        "<script type=\"text/javascript\" src=\"/sites/marketing/Style Library/brand/brand.js\"></script>\n" +
        "<SharePoint:AspMenu ID=\"TopNavigationMenu\" runat=\"server\" />\n" +
        "<link rel=\"stylesheet\" href=\"//cdn.contoso-cdn.example/fonts.css\" />";

    private const string HomeBody =
        "<div><img src=\"/sites/marketing/SiteAssets/logo.png\" alt=\"\" />\n" +
        "<a href=\"/sites/marketing/Shared Documents/Guide.pdf\">Guide</a>\n" +
        "<a href=\"Contacts.aspx\">Contacts</a>\n" +
        "<a href=\"#top\">Top</a>\n" +
        "<a href=\"mailto:team@contoso.com\">Mail</a>\n" +
        "<script src=\"https://cdn.contoso-cdn.example/lib.js\"></script>\n" +
        "<a href=\"/sites/marketing/SitePages/About.aspx\">About</a></div>";

    /// <summary>A publishing page reaches its page layout, the custom master page and what both name.</summary>
    [Fact]
    public async Task Publishing_page_reaches_its_layout_master_page_and_their_files()
    {
        DependencyGraph graph = await Everything().WalkAsync(NewsPage);
        IReadOnlyDictionary<DependencyKey, PageDependency> reached = graph.Reached(NewsPage);

        Dependency layout = graph.File(Layout);
        Assert.Equal(
            (DependencyTypes.PageLayout, DependencyGroups.MasterPagesAndPageLayouts, ReadState.Complete),
            (layout.Type, layout.Group, layout.ReadState));
        Assert.Equal((1, "Page layout"), (reached[layout.Key].Depth, reached[layout.Key].AppliesThrough));

        Dependency master = graph.File(BrandMaster);
        Assert.Equal(DependencyTypes.MasterPage, master.Type);
        Assert.Equal((2, "Page layout"), (reached[master.Key].Depth, reached[master.Key].AppliesThrough));

        Dependency css = graph.File(SitePath + "/Style Library/brand/brand.css");
        Assert.Equal(("Style sheet", Origin.Site, ReadState.Complete), (css.TypeDetail, css.Origin, css.ReadState));
        Assert.Equal((3, "Page layout"), (reached[css.Key].Depth, reached[css.Key].AppliesThrough));
        Assert.Equal(ReadState.Missing, graph.File(SitePath + "/Style Library/brand/brand.js").ReadState);

        Dependency sharePoint = graph.Get(DependencyKey.SharePoint("_layouts/15/sp.js"));
        Assert.Equal(
            (Origin.SharePoint, ReadState.NotRequested, WhereItLives.SharePoint),
            (sharePoint.Origin, sharePoint.ReadState, sharePoint.WhereItLives.Location));
        Dependency external = graph.Get(DependencyKey.External("https://cdn.contoso-cdn.example/fonts.css"));
        Assert.Equal((Origin.External, WhereItLives.OtherHosts), (external.Origin, external.WhereItLives.Location));

        Dependency menu = graph.Get(Scope.WebKey.Child("navigation", "TopNavigationMenu"));
        Assert.Equal((DependencyTypes.NavigationMenu, ReadState.Complete), (menu.Type, menu.ReadState));
        Dependency zone = graph.Get(layout.Key.Child("zone", "TopZone"));
        Assert.Equal((DependencyTypes.WebPartZone, Origin.Site), (zone.Type, zone.Origin));

        // The page field and the layout's field control name one column, so it is one row with two references.
        DependencyKey column = LibraryKey.Child("column", "PublishingPageContent");
        Assert.Equal(("Page Content", "HTML"), (graph.Get(column).DisplayName, graph.Get(column).TypeDetail));
        Assert.Equal(
            new[] { FoundInValues.ControlAttribute, FoundInValues.PageField },
            graph.To(column).Select(reference => reference.FoundIn).OrderBy(value => value, StringComparer.Ordinal).ToArray());

        Dependency body = graph.Get(Key(NewsPage).Child("html", "PublishingPageContent"));
        Assert.Equal((Origin.Page, "Page body"), (body.Origin, body.TypeDetail));
        Assert.Equal(2, reached[graph.File(SitePath + "/PublishingImages/hero.png").Key].Depth);

        Dependency handler = graph.Get(DependencyKey.Handler("Microsoft.SharePoint.Publishing.TemplateRedirectionPage"));
        Assert.Equal(("TemplateRedirectionPage", Origin.SharePoint), (handler.TypeDetail, handler.Origin));
        Assert.Equal(DependencyGroups.ServerControls, graph.Get(DependencyKey.Assembly("Microsoft.SharePoint")).Group);
    }

    /// <summary>Directives name the master page, handlers, assemblies and user controls; a user control is read.</summary>
    [Fact]
    public async Task Server_controls_are_recorded_and_site_user_controls_are_read()
    {
        PageDependencyFixture site = Everything();
        DependencyGraph graph = await site.WalkAsync(ToolsPage);
        IReadOnlyDictionary<DependencyKey, PageDependency> reached = graph.Reached(ToolsPage);

        Dependency master = graph.File(DefaultMaster);
        Assert.Equal(("Uncustomized", "Master page"), (master.CustomizedPageStatus, reached[master.Key].AppliesThrough));

        Dependency control = graph.File(Banner);
        Assert.Equal(
            (DependencyTypes.UserControl, DependencyGroups.ServerControls, ReadState.Complete),
            (control.Type, control.Group, control.ReadState));
        Assert.Equal((1, "Page"), (reached[control.Key].Depth, reached[control.Key].AppliesThrough));
        Assert.Equal(1, site.Source.ReadCount(Key(Banner), ReadAs.FileText));

        Dependency image = graph.File(SitePath + "/SiteAssets/controls/banner.png");
        Assert.Equal((2, "Page"), (reached[image.Key].Depth, reached[image.Key].AppliesThrough));

        Dependency handler = graph.Get(DependencyKey.Handler("Microsoft.SharePoint.WebPartPages.WebPartPage"));
        Assert.Equal(
            ("WebPartPage", ReadState.NotRequested, WhereItLives.SharePoint),
            (handler.TypeDetail, handler.ReadState, handler.WhereItLives.Location));
        Assert.Equal("Banner", graph.Get(DependencyKey.Handler("Contoso.Controls.Banner")).TypeDetail);
        Assert.Single(graph.To(DependencyKey.Assembly("Microsoft.SharePoint")));

        Dependency template = graph.Get(DependencyKey.SharePoint("_controltemplates/15/Welcome.ascx"));
        Assert.Equal(
            (DependencyTypes.UserControl, Origin.SharePoint, ReadState.NotRequested),
            (template.Type, template.Origin, template.ReadState));
        Assert.Equal(0, site.Source.ReadCount(template.Key));
    }

    /// <summary>
    /// A wiki page's body is HTML content of the page; its files are checked, other pages are linked and not
    /// followed, and anchors and mail links are no dependencies.
    /// </summary>
    [Fact]
    public async Task Wiki_page_content_names_files_and_links_without_following_pages()
    {
        DependencyGraph graph = await Everything().WalkAsync(HomePage, AboutPage);
        IReadOnlyDictionary<DependencyKey, PageDependency> home = graph.Reached(HomePage);

        Dependency body = graph.Get(Key(HomePage).Child("html", "WikiField"));
        Assert.Equal(
            (DependencyTypes.HtmlContent, DependencyGroups.PageContentAndFiles, Origin.Page, "Page body"),
            (body.Type, body.Group, body.Origin, body.TypeDetail));

        Dependency column = graph.Get(LibraryKey.Child("column", "WikiField"));
        Assert.Equal(("Wiki Content", "Note", DependencyGroups.Columns), (column.DisplayName, column.TypeDetail, column.Group));

        Dependency logo = graph.File(SitePath + "/SiteAssets/logo.png");
        Assert.Equal(("Image", 2), (logo.TypeDetail, home[logo.Key].Depth));
        Dependency guide = graph.File(SitePath + "/Shared Documents/Guide.pdf");
        Assert.Equal(("Other", SitePath + "/Shared Documents/Guide.pdf"), (guide.TypeDetail, guide.Name));

        Dependency link = graph.File(SitePath + "/SitePages/Contacts.aspx");
        Assert.Equal(
            (DependencyTypes.Link, ReadState.NotRequested, Scope.SiteUrl),
            (link.Type, link.ReadState, link.WhereItLives.SiteUrl));

        // A listed page that another listed page links to is the same dependency, and is not walked from there.
        Dependency about = graph.File(AboutPage);
        Assert.Equal((DependencyTypes.Page, 2), (about.Type, home[about.Key].Depth));
        DependencyKey aboutBody = Key(AboutPage).Child("html", "WikiField");
        Assert.False(home.ContainsKey(aboutBody));
        Assert.True(graph.Reached(AboutPage).ContainsKey(aboutBody));

        Dependency script = graph.Get(DependencyKey.External("https://cdn.contoso-cdn.example/lib.js"));
        Assert.Equal("Script", script.TypeDetail);
        Assert.DoesNotContain(graph.Dependencies, dependency =>
            dependency.Key.Value.Contains("mailto", StringComparison.Ordinal) ||
            dependency.Key.Value.Contains('#'));

        Assert.Equal((1, "List or library"), (home[LibraryKey].Depth, home[LibraryKey].AppliesThrough));
        Assert.Equal((1, "Web"), (home[Scope.WebKey].Depth, home[Scope.WebKey].AppliesThrough));
        Assert.Equal(FoundInValues.StoredIn, Assert.Single(graph.To(Scope.WebKey), r => r.FromKey == Key(HomePage)).FoundIn);
        Assert.All(graph.Pages, page => Assert.Equal(("WikiPage", ReadState.Complete), (page.PageType, page.ReadState)));
    }

    /// <summary>Web parts are parts of the page; their properties name lists, files and HTML content.</summary>
    [Fact]
    public async Task Web_parts_name_lists_files_and_content()
    {
        PageDependencyFixture site = Everything();
        DependencyGraph graph = await site.WalkAsync(DashboardPage);
        IReadOnlyDictionary<DependencyKey, PageDependency> reached = graph.Reached(DashboardPage);

        Dependency part = graph.Get(Key(DashboardPage).Child("webpart", ListPart.ToString("D")));
        Assert.Equal(
            (DependencyTypes.WebPart, DependencyGroups.WebParts, Origin.Page, "XsltListViewWebPart", "Tasks"),
            (part.Type, part.Group, part.Origin, part.TypeDetail, part.WhereItLives.Part));

        Dependency list = graph.Get(DependencyKey.List(SiteId, WebId, TasksList));
        Assert.Equal((DependencyTypes.ListOrLibrary, ReadState.Complete, "Tasks"), (list.Type, list.ReadState, list.DisplayName));
        Assert.Equal((2, "List or library"), (reached[list.Key].Depth, reached[list.Key].AppliesThrough));

        Assert.Equal(2, reached[graph.File(SitePath + "/SiteAssets/a.js").Key].Depth);
        Assert.Equal(ReadState.Missing, graph.File(SitePath + "/SiteAssets/b.js").ReadState);
        Assert.Equal("~site/SiteAssets/a.js", Assert.Single(graph.To(graph.File(SitePath + "/SiteAssets/a.js").Key)).ReferenceAsWritten);
        Assert.Equal(Origin.SharePoint, graph.Get(DependencyKey.SharePoint("_layouts/15/xsl/main.xsl")).Origin);

        // The Content Editor's linked content is read as text, and what it names is resolved beside it.
        Dependency intro = graph.File(IntroFile);
        Assert.Equal(ReadState.Complete, intro.ReadState);
        Assert.Equal((1, 0), (site.Source.ReadCount(Key(IntroFile), ReadAs.FileText), site.Source.ReadCount(Key(IntroFile), ReadAs.FileFacts)));
        Assert.Equal(3, reached[graph.File(SitePath + "/SiteAssets/intro.js").Key].Depth);
        Assert.Equal(2, reached[graph.File(SitePath + "/SiteAssets/icon.png").Key].Depth);

        Dependency inline = graph.Get(Key(DashboardPage).Child("webpart", InlinePart.ToString("D")).Child("html", "Content"));
        Assert.Equal(
            (DependencyTypes.HtmlContent, "ContentEditorWebPart", Origin.Page, "Inline"),
            (inline.Type, inline.TypeDetail, inline.Origin, inline.WhereItLives.Part));
        Assert.Equal(3, reached[graph.File(SitePath + "/SiteAssets/inline.png").Key].Depth);
        Assert.Equal(DependencyTypes.WebPartZone, graph.Get(Key(DashboardPage).Child("zone", "Left")).Type);
    }

    /// <summary>The same answers give the same graph, whatever the order of the page list.</summary>
    [Fact]
    public async Task Same_answers_give_the_same_graph_in_any_page_order()
    {
        string first = Serialize(await Everything().WalkAsync(EveryPage));
        string again = Serialize(await Everything().WalkAsync(EveryPage));
        string reversed = Serialize(await Everything().WalkAsync(Enumerable.Reverse(EveryPage).ToArray()));

        Assert.Equal(first, again);
        Assert.Equal(first, reversed);
    }

    /// <summary>A master page shared by several pages is read once and stored once, with a reference from each page.</summary>
    [Fact]
    public async Task Shared_master_page_is_read_once_with_a_reference_for_every_page()
    {
        PageDependencyFixture site = Everything();
        DependencyGraph graph = await site.WalkAsync(EveryPage);
        DependencyKey master = Key(DefaultMaster);

        Assert.Single(graph.Dependencies, dependency => dependency.Key == master);
        Assert.Equal(1, site.Source.ReadCount(master, ReadAs.FileText));
        Assert.Equal(
            new[] { Key(AboutPage), Key(HomePage), Key(ToolsPage) }.OrderBy(key => key).ToArray(),
            graph.To(master).Select(reference => reference.FromKey).OrderBy(key => key).ToArray());
        Assert.Equal(3, graph.PageDependencies.Count(row => row.DependencyKey == master));
    }

    /// <summary>Master pages that name each other end the walk, and both references are kept.</summary>
    [Fact]
    public async Task Cycles_terminate()
    {
        PageDependencyFixture site = new();
        const string page = SitePath + "/SitePages/cycle.aspx";
        site.Page(page, "<%@ Page MasterPageFile=\"/sites/marketing/_catalogs/masterpage/a.master\" %>")
            .Text(Gallery + "/a.master", "<%@ Master MasterPageFile=\"b.master\" %>")
            .Text(Gallery + "/b.master", "<%@ Master MasterPageFile=\"a.master\" %>");

        DependencyGraph graph = await site.WalkAsync(page);

        DependencyKey a = Key(Gallery + "/a.master");
        DependencyKey b = Key(Gallery + "/b.master");
        Assert.Contains(graph.References, reference => reference.FromKey == a && reference.ToKey == b);
        Assert.Contains(graph.References, reference => reference.FromKey == b && reference.ToKey == a);
        Assert.Equal((1, 2), (graph.Reached(page)[a].Depth, graph.Reached(page)[b].Depth));
    }

    /// <summary>References that differ only in case name one dependency, read once, and keep each as written.</summary>
    [Fact]
    public async Task References_that_differ_in_case_merge()
    {
        PageDependencyFixture site = new();
        const string page = SitePath + "/SitePages/case.aspx";
        site.Page(page, "", Fields((
                "WikiField",
                "<img src=\"/Sites/Marketing/SiteAssets/Logo.PNG\" /><img src=\"/sites/marketing/siteassets/logo.png\" />")))
            .Facts(SitePath + "/SiteAssets/logo.png");

        DependencyGraph graph = await site.WalkAsync(page);

        Dependency logo = Assert.Single(graph.Dependencies, dependency => dependency.Key.Value.EndsWith("/logo.png", StringComparison.Ordinal));
        Assert.Equal(1, site.Source.ReadCount(logo.Key, ReadAs.FileFacts));
        Assert.Equal(
            new[] { "/Sites/Marketing/SiteAssets/Logo.PNG", "/sites/marketing/siteassets/logo.png" },
            graph.To(logo.Key).Select(reference => reference.ReferenceAsWritten).OrderBy(value => value, StringComparer.Ordinal).ToArray());
    }

    /// <summary>Every dependency has all five levels of where it lives.</summary>
    [Fact]
    public async Task Five_levels_are_never_blank()
    {
        DependencyGraph graph = await Everything().WalkAsync(EveryPage);

        Assert.All(graph.Dependencies, dependency =>
        {
            WhereItLives where = dependency.WhereItLives;
            Assert.All(
                new[] { where.SiteUrl, where.WebUrl, where.Location, where.Item, where.Part },
                level => Assert.False(string.IsNullOrWhiteSpace(level), dependency.Key.Value));
        });
    }

    /// <summary>Every value the walk writes for group, type, "found in" and "applies through" is a customer word.</summary>
    [Fact]
    public async Task Written_values_are_customer_words()
    {
        DependencyGraph graph = await Everything().WalkAsync(EveryPage);
        string[] through =
        [
            DependencyTypes.Page, DependencyTypes.PageLayout, DependencyTypes.MasterPage, DependencyTypes.ListOrLibrary,
            DependencyTypes.Web, DependencyTypes.SiteCollection
        ];

        Assert.All(graph.Dependencies, dependency =>
        {
            Assert.Contains(dependency.Group, DependencyGroups.All);
            Assert.Equal(DependencyTypeTable.Get(dependency.Type).Group, dependency.Group);
        });
        Assert.All(graph.References, reference => Assert.Contains(reference.FoundIn, FoundInValues.All));
        Assert.All(graph.PageDependencies, row => Assert.Contains(row.AppliesThrough, through));
        Assert.Equal(
            new[]
            {
                DependencyGroups.Page, DependencyGroups.WebParts, DependencyGroups.ListsAndViews, DependencyGroups.Columns,
                DependencyGroups.WebSettingsAndNavigation, DependencyGroups.ServerControls,
                DependencyGroups.MasterPagesAndPageLayouts, DependencyGroups.PageContentAndFiles
            }.OrderBy(group => group, StringComparer.Ordinal).ToArray(),
            graph.Dependencies.Select(dependency => dependency.Group).Distinct().OrderBy(group => group, StringComparer.Ordinal).ToArray());
    }

    /// <summary>A file the account may not read is recorded as Denied and is not looked into.</summary>
    [Fact]
    public async Task Denied_files_are_recorded_and_not_scanned()
    {
        PageDependencyFixture site = Everything();
        site.State(Banner, ReadAs.FileText, ReadState.Denied);

        DependencyGraph graph = await site.WalkAsync(ToolsPage);

        Assert.Equal(ReadState.Denied, graph.File(Banner).ReadState);
        Assert.DoesNotContain(graph.Dependencies, dependency => dependency.Key == Key(SitePath + "/SiteAssets/controls/banner.png"));
    }

    /// <summary>A page whose dependencies are over the limit stops there and is TooLarge.</summary>
    [Fact]
    public async Task Page_over_the_limit_is_too_large()
    {
        DependencyGraph graph = await Everything().WalkAsync(new WalkLimits(2), DashboardPage);

        Assert.Equal(ReadState.TooLarge, Assert.Single(graph.Pages).ReadState);
        Assert.Equal(2, graph.PageDependencies.Count);
        Assert.Equal(ReadState.Complete, graph.File(DashboardPage).ReadState);
    }

    /// <summary>
    /// A file one page only frames and another page's Content Editor links as content is read as text for both, so
    /// what it names reaches both pages, in either order.
    /// </summary>
    [Fact]
    public async Task File_read_for_text_later_reaches_every_page_in_any_order()
    {
        const string framing = SitePath + "/SitePages/framing.aspx";
        const string linking = SitePath + "/SitePages/linking.aspx";
        const string frame = SitePath + "/SiteAssets/frame.html";
        PageDependencyFixture Build()
        {
            PageDependencyFixture site = new();
            site.Page(framing, "<iframe src=\"/sites/marketing/SiteAssets/frame.html\"></iframe>")
                .Page(linking, "", webParts: [WebPart(LinkedPart, "ContentEditorWebPart", "Frame", ("ContentLink", frame))])
                .Facts(frame)
                .Text(frame, "<img src=\"framed.png\" />")
                .Facts(SitePath + "/SiteAssets/framed.png");
            return site;
        }

        PageDependencyFixture forward = Build();
        DependencyGraph one = await forward.WalkAsync(framing, linking);
        DependencyGraph other = await Build().WalkAsync(linking, framing);

        DependencyKey framed = Key(SitePath + "/SiteAssets/framed.png");
        Assert.Equal(2, one.Reached(framing)[framed].Depth);
        Assert.Equal(1, forward.Source.ReadCount(Key(frame), ReadAs.FileText));
        Assert.Equal(Serialize(one), Serialize(other));
    }

    /// <summary>
    /// A master page two pages spell in different case is one dependency named by its ordinal-first spelling, and
    /// what it names relative to itself takes the same spelling, whichever page is walked first.
    /// </summary>
    [Fact]
    public async Task Spelling_of_a_shared_file_does_not_depend_on_which_page_names_it_first()
    {
        PageDependencyFixture site = new();
        site.Page(SitePath + "/SitePages/a.aspx", "<%@ Page MasterPageFile=\"/sites/marketing/_catalogs/masterpage/case.master\" %>")
            .Page(SitePath + "/SitePages/b.aspx", "<%@ Page MasterPageFile=\"/Sites/Marketing/_catalogs/masterpage/Case.master\" %>")
            .Text(Gallery + "/case.master", "<img src=\"logo.png\" />")
            .Facts(Gallery + "/logo.png");

        DependencyGraph graph = await site.WalkAsync(SitePath + "/SitePages/a.aspx", SitePath + "/SitePages/b.aspx");

        Assert.Equal("/Sites/Marketing/_catalogs/masterpage/Case.master", graph.File(Gallery + "/case.master").Name);
        Dependency logo = graph.File(Gallery + "/logo.png");
        Assert.Equal(
            ("/Sites/Marketing/_catalogs/masterpage/logo.png", "/Sites/Marketing/_catalogs/masterpage/logo.png"),
            (logo.Name, logo.WhereItLives.Item));
        Assert.Equal(1, site.Source.ReadCount(Key(Gallery + "/case.master"), ReadAs.FileText));
    }

    /// <summary>A list one page names by id and another by title is named by its title, whatever the order.</summary>
    [Fact]
    public async Task List_named_by_id_and_by_title_is_named_by_its_title()
    {
        PageDependencyFixture site = new();
        site.Source.Answer(Scope.WebKey, ReadAs.Web, new DependencyContent
        {
            Lists =
            [
                new ListEntry(LibraryId, "Site Pages", SitePath + "/SitePages"),
                new ListEntry(TasksList, "Tasks", SitePath + "/Lists/Tasks")
            ]
        });
        site.Source.Answer(DependencyKey.List(SiteId, WebId, TasksList), ReadAs.ListSchema, new DependencyContent());
        site.Page(SitePath + "/SitePages/a.aspx", "", webParts: [WebPart(ListPart, "XsltListViewWebPart", "By id", ("ListId", TasksList.ToString("B")))])
            .Page(SitePath + "/SitePages/b.aspx", "", webParts: [WebPart(LinkedPart, "XsltListViewWebPart", "By title", ("ListName", "Tasks"))]);

        DependencyGraph graph = await site.WalkAsync(SitePath + "/SitePages/a.aspx", SitePath + "/SitePages/b.aspx");

        Dependency list = graph.Get(DependencyKey.List(SiteId, WebId, TasksList));
        Assert.Equal(("Tasks", "Tasks"), (list.Name, list.WhereItLives.Location));
        Assert.Equal(2, graph.To(list.Key).Count);
    }

    /// <summary>A file is placed in a site collection of its own host only, never in one of another host.</summary>
    [Fact]
    public async Task Files_are_placed_in_site_collections_of_their_own_host()
    {
        const string otherHost = "fabrikam.sharepoint.com";
        PageScope other = new(
            otherHost, "https://" + otherHost, "", new Guid("55555555-5555-4555-8555-555555555555"),
            new Guid("66666666-6666-4666-8666-666666666666"), "", "/", null, null, null);
        PageDependencyFixture site = new();
        site.Source.Answer(DependencyKey.File(otherHost, "/SitePages/Home.aspx"), ReadAs.Page, new DependencyContent
        {
            Markup = "<img src=\"/SiteAssets/x.png\" />",
            Scope = other
        });
        site.Page(SitePath + "/SitePages/hosts.aspx", "<img src=\"/other/logo.png\" />");

        DependencyGraph graph = await new DependencyWalk(site.Source).RunAsync(
            [Url(SitePath + "/SitePages/hosts.aspx"), "https://" + otherHost + "/SitePages/Home.aspx"],
            CancellationToken.None);

        Assert.Equal("https://" + otherHost, graph.Get(DependencyKey.File(otherHost, "/SiteAssets/x.png")).WhereItLives.SiteUrl);
        Assert.Equal(WhereItLives.NotApplicable, graph.File("/other/logo.png").WhereItLives.SiteUrl);
    }

    /// <summary>
    /// A file read in another site collection than the listed page's lives in the site collection its read names. A
    /// file that was not read is placed from the listed pages' site collections only.
    /// </summary>
    [Fact]
    public async Task A_file_read_in_another_site_collection_lives_in_it()
    {
        const string brand = "/sites/brand";
        const string page = SitePath + "/SitePages/brand.aspx";
        PageDependencyFixture site = new();
        site.Page(page, WikiPageMarkup, Fields(("WikiField",
            "<img src=\"/sites/brand/SiteAssets/logo.png\" /><img src=\"/sites/brand/SiteAssets/gone.png\" />")));
        site.Source.Answer(Key(brand + "/SiteAssets/logo.png"), ReadAs.FileFacts, DependencyContents.File(
            new FileRead(null, 10, null, "None") { SiteUrl = Url(brand), WebUrl = "/", Location = "Site Assets" }));

        DependencyGraph graph = await site.WalkAsync(page);

        Assert.Equal(
            new WhereItLives(Url(brand), "/", "Site Assets", brand + "/SiteAssets/logo.png", WhereItLives.NotApplicable),
            graph.File(brand + "/SiteAssets/logo.png").WhereItLives);
        Assert.Equal(WhereItLives.NotApplicable, graph.File(brand + "/SiteAssets/gone.png").WhereItLives.SiteUrl);
    }

    /// <summary>
    /// A control that names a column by its title names that column, as SharePoint finds it; a title no column has is a
    /// missing column of its own.
    /// </summary>
    [Fact]
    public async Task A_column_named_by_its_title_is_that_column()
    {
        const string page = SitePath + "/SitePages/titles.aspx";
        PageDependencyFixture site = new();
        site.Page(page,
            WikiPageMarkup + "\n<PublishingWebControls:RichHtmlField FieldName=\"page content\" runat=\"server\"/>\n" +
            "<SharePointWebControls:NoteField FieldName=\"No Such Column\" runat=\"server\" />");

        DependencyGraph graph = await site.WalkAsync(page);

        Dependency content = graph.Get(LibraryKey.Child("column", "PublishingPageContent"));
        Assert.Equal((ReadState.Complete, "Page Content"), (content.ReadState, content.DisplayName));
        Assert.Equal("page content", Assert.Single(graph.To(content.Key)).ReferenceAsWritten);
        Assert.DoesNotContain(graph.Dependencies, dependency => dependency.Key == LibraryKey.Child("column", "page content"));
        Assert.Equal(ReadState.Missing, graph.Get(LibraryKey.Child("column", "No Such Column")).ReadState);
    }

    /// <summary>A bar in the query of an address is part of the address: it does not name another file.</summary>
    [Fact]
    public async Task A_bar_in_an_address_does_not_name_another_file()
    {
        const string page = SitePath + "/SitePages/fonts.aspx";
        PageDependencyFixture site = new();
        site.Page(page,
            "<link rel=\"stylesheet\" href=\"https://fonts.contoso-cdn.example/css?fonts=Open+Sans|Roboto\" />\n" +
            "<link rel=\"stylesheet\" href=\"/sites/marketing/Style Library/a.css?v=1|2\" />");

        DependencyGraph graph = await site.WalkAsync(page);

        Assert.Equal(Origin.External, graph.Get(DependencyKey.External("https://fonts.contoso-cdn.example/css")).Origin);
        Assert.Equal(DependencyTypes.File, graph.File(SitePath + "/Style Library/a.css").Type);
        Assert.DoesNotContain(
            graph.Dependencies,
            dependency => dependency.Name.EndsWith("Roboto", StringComparison.OrdinalIgnoreCase) ||
                          dependency.Name.EndsWith("/2", StringComparison.Ordinal));
    }

    /// <summary>
    /// What a site collection holds resolves against the site collection's root, whichever web the listed page that
    /// reached it is in.
    /// </summary>
    [Fact]
    public async Task What_a_site_collection_holds_resolves_against_its_root()
    {
        const string page = SitePath + "/news/SitePages/today.aspx";
        PageScope news = Scope with
        {
            WebId = new Guid("77777777-7777-4777-8777-777777777777"),
            WebPath = SitePath + "/news",
            WebUrl = "/news",
            LibraryId = null
        };
        PageDependencyFixture site = new();
        site.SiteCollection(actions:
        [
            CustomAction(new Guid("88888888-8888-4888-8888-888888888888"), "Logo", "SiteActions", ("ImageUrl", "images/logo.png"))
        ]);
        site.Source.Answer(Key(page), ReadAs.Page, DependencyContents.Page(
            new PageRead(news, "WikiPage", null, "<p>Today</p>", Fields(), Array.Empty<WebPartRead>())));

        DependencyGraph graph = await site.WalkAsync(page);

        Assert.Equal(DependencyTypes.File, graph.File(SitePath + "/images/logo.png").Type);
        Assert.DoesNotContain(graph.Dependencies, dependency => dependency.Key == Key(SitePath + "/news/images/logo.png"));
    }

    /// <summary>
    /// The walk scans what it reads as soon as it reads it and keeps only what it found: whenever it reads, and when it
    /// ends, it holds no text, properties or structure of anything it read, web part properties and HTML content
    /// included. It holds the text of one read at a time, however many pages are listed.
    /// </summary>
    [Fact]
    public async Task The_walk_keeps_what_it_found_not_what_it_read()
    {
        WatchedSource source = new(Everything().Source);
        DependencyWalk walk = new(source);
        source.Walk = walk;

        DependencyGraph graph = await walk.RunAsync(EveryPage.Select(Url), CancellationToken.None);

        Assert.True(source.Reads > EveryPage.Length);
        Assert.Equal(0, source.ReadsWhileHoldingText);
        Assert.False(walk.HoldsText());
        Assert.Equal(ReadState.Complete, graph.File(SitePath + "/SiteAssets/inline.png").ReadState);
        Assert.Equal(ReadState.Complete, graph.File(SitePath + "/SiteAssets/intro.js").ReadState);
    }

    /// <summary>
    /// Two references written alike on one line are two references, each with a key of its own. A shared master page
    /// that writes one twice has two, however many listed pages use it.
    /// </summary>
    [Fact]
    public async Task References_written_alike_on_one_line_are_each_a_reference()
    {
        const string first = SitePath + "/SitePages/first.aspx";
        const string second = SitePath + "/SitePages/second.aspx";
        const string logo = SitePath + "/SiteAssets/logo.png";
        const string script = Gallery + "/a.js";
        const string markup = "<%@ Page MasterPageFile=\"~masterurl/default.master\" %>\n" +
                              "<img src=\"" + logo + "\" /><img src=\"" + logo + "\" />";
        PageDependencyFixture site = new();
        site.Page(first, markup)
            .Page(second, markup)
            .Text(DefaultMaster, "<%@ Master language=\"C#\" %>\n<script src=\"a.js\"></script><script src=\"a.js\"></script>")
            .Facts(logo)
            .Facts(script);

        DependencyGraph graph = await site.WalkAsync(first, second);

        IReadOnlyList<Reference> logos = graph.To(Key(logo));
        Assert.Equal(4, logos.Count);
        Assert.All(logos, reference => Assert.Equal(2, reference.Line));
        Assert.Equal(
            new[] { 1, 2 },
            logos.Where(reference => reference.FromKey == Key(first)).Select(reference => reference.Occurrence).ToArray());
        IReadOnlyList<Reference> scripts = graph.To(Key(script));
        Assert.Equal(new[] { 1, 2 }, scripts.Select(reference => reference.Occurrence).ToArray());
        Assert.Equal(6, logos.Concat(scripts).Select(DependencyTables.ReferenceKey).Distinct().Count());
    }

    /// <summary>
    /// Two web parts of a page whose titles differ only in case each live apart: the part shows the title and the web
    /// part id, and what a web part holds lives where the web part does. A web part whose title no other web part of
    /// the page has shows its title only. The display name of each is its title.
    /// </summary>
    [Fact]
    public async Task Web_parts_with_the_same_title_live_apart()
    {
        const string page = SitePath + "/SitePages/editors.aspx";
        Guid first = new("aaaaaaaa-0000-4000-8000-000000000004");
        Guid second = new("aaaaaaaa-0000-4000-8000-000000000005");
        PageDependencyFixture site = new();
        site.Page(page, "", pageType: "WebPartPage", webParts:
        [
            WebPart(first, "ContentEditorWebPart", "Content Editor", ("Content", "<p>One</p>")),
            WebPart(second, "ContentEditorWebPart", "content editor", ("Content", "<p>Two</p>")),
            WebPart(InlinePart, "ContentEditorWebPart", "Inline", ("Content", "<p>Three</p>"))
        ]);

        DependencyGraph graph = await site.WalkAsync(page);

        Dependency one = graph.Get(Key(page).Child("webpart", first.ToString("D")));
        Dependency two = graph.Get(Key(page).Child("webpart", second.ToString("D")));
        Assert.Equal(("Content Editor", "Content Editor (" + first.ToString("D") + ")"), (one.DisplayName, one.WhereItLives.Part));
        Assert.Equal(("content editor", "content editor (" + second.ToString("D") + ")"), (two.DisplayName, two.WhereItLives.Part));
        Assert.Equal(one.WhereItLives, graph.Get(one.Key.Child("html", "Content")).WhereItLives);
        Assert.Equal("Inline", graph.Get(Key(page).Child("webpart", InlinePart.ToString("D"))).WhereItLives.Part);
        string[] parts = graph.Dependencies.Where(dependency => dependency.Type == DependencyTypes.WebPart)
            .Select(dependency => dependency.WhereItLives.Part.ToUpperInvariant())
            .ToArray();
        Assert.Equal(3, parts.Distinct().Count());
    }

    /// <summary>A listed page that cannot be read is listed with its state and has no dependencies.</summary>
    [Fact]
    public async Task Unreadable_page_is_listed_with_its_state()
    {
        PageDependencyFixture site = new();
        site.State(SitePath + "/SitePages/secret.aspx", ReadAs.Page, ReadState.Denied);

        DependencyGraph graph = await site.WalkAsync(SitePath + "/SitePages/secret.aspx");

        Assert.Equal(ReadState.Denied, Assert.Single(graph.Pages).ReadState);
        Assert.Equal(ReadState.Denied, Assert.Single(graph.Dependencies).ReadState);
        Assert.Empty(graph.PageDependencies);
    }

    /// <summary>A page list entry that is not an absolute URL is refused.</summary>
    [Fact]
    public async Task Relative_page_url_is_refused()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new DependencyWalk(new InMemoryDependencySource()).RunAsync(["/sites/marketing/SitePages/Home.aspx"], CancellationToken.None));
    }

    /// <summary>
    /// A listed page whose web parts could not be read keeps the state of that read, and lists what its file and its
    /// fields name.
    /// </summary>
    [Fact]
    public async Task Page_without_its_web_parts_lists_what_its_file_names()
    {
        PageDependencyFixture site = new();
        site.Source.Answer(Key(ToolsPage), ReadAs.Page, DependencyContents.Page(
            new PageRead(
                PageDependencyFixture.Scope,
                "WebPartPage",
                "Site Pages",
                "<%@ Page MasterPageFile=\"~masterurl/default.master\" Inherits=\"Microsoft.SharePoint.WebPartPages.WebPartPage,Microsoft.SharePoint\" %>\n" +
                "<%@ Register TagPrefix=\"Contoso\" TagName=\"Banner\" Src=\"~site/SiteAssets/controls/Banner.ascx\" %>",
                Fields(),
                Array.Empty<WebPartRead>())) with { State = ReadState.Denied });
        site.Text(DefaultMaster, "<%@ Master language=\"C#\" %>", customized: "Uncustomized")
            .Text(Banner, "<%@ Control Language=\"C#\" %>");

        DependencyGraph graph = await site.WalkAsync(ToolsPage);
        IReadOnlyDictionary<DependencyKey, PageDependency> reached = graph.Reached(ToolsPage);

        Assert.Equal(ReadState.Denied, Assert.Single(graph.Pages).ReadState);
        Assert.Equal(ReadState.Denied, graph.File(ToolsPage).ReadState);
        Assert.Contains(graph.File(DefaultMaster).Key, reached.Keys);
        Assert.Contains(graph.File(Banner).Key, reached.Keys);
        Assert.Contains(PageDependencyFixture.Scope.WebKey, reached.Keys);
        Assert.Contains(LibraryKey, reached.Keys);
        Assert.DoesNotContain(graph.Dependencies, dependency => dependency.Type == DependencyTypes.WebPart);
    }

    /// <summary>
    /// A listed page over the size limit is TooLarge. Its text is not read, so nothing it names is listed; where it is
    /// stored and what its fields name are.
    /// </summary>
    [Fact]
    public async Task Page_over_the_size_limit_lists_where_it_is_stored_and_what_its_fields_name()
    {
        PageDependencyFixture site = new();
        site.Source.Answer(Key(HomePage), ReadAs.Page, DependencyContents.Page(
            new PageRead(
                PageDependencyFixture.Scope,
                "WikiPage",
                "Site Pages",
                null,
                Fields(("WikiField", "<p><img src=\"/sites/marketing/SiteAssets/logo.png\" /></p>")),
                Array.Empty<WebPartRead>())) with { State = ReadState.TooLarge });
        site.Facts(SitePath + "/SiteAssets/logo.png");

        DependencyGraph graph = await site.WalkAsync(HomePage);
        IReadOnlyDictionary<DependencyKey, PageDependency> reached = graph.Reached(HomePage);

        Assert.Equal(ReadState.TooLarge, Assert.Single(graph.Pages).ReadState);
        Assert.Contains(graph.File(SitePath + "/SiteAssets/logo.png").Key, reached.Keys);
        Assert.Contains(PageDependencyFixture.Scope.WebKey, reached.Keys);
        Assert.Contains(LibraryKey, reached.Keys);
        Assert.DoesNotContain(graph.References, reference =>
            reference.FromKey == Key(HomePage) && reference.FoundIn == FoundInValues.PageDirective);
    }

    /// <summary>
    /// The page type shown is the one the PageType column of classicpages.csv gives: the type the page handler names.
    /// When the page file was not read, or its handler names no page type or cannot be told, the type from the list
    /// item or template stays.
    /// </summary>
    [Theory]
    [InlineData("<%@ Page language=\"C#\" Inherits=\"Microsoft.SharePoint.WebPartPages.WebPartPage,Microsoft.SharePoint,Version=16.0.0.0\" %>", "ASPXPage", "WebPartPage")]
    [InlineData("<%@ Page Inherits=\"Microsoft.SharePoint.WebPartPages.WikiEditPage, Microsoft.SharePoint\" %>", "ASPXPage", "WikiPage")]
    [InlineData("<%@ Page Inherits=\"Microsoft.SharePoint.Publishing.TemplateRedirectionPage,Microsoft.SharePoint.Publishing\" %>", "WikiPage", "PublishingPage")]
    [InlineData("<%@ Page language=\"C#\" MasterPageFile=\"~masterurl/default.master\" %>", "WebPartPage", "ASPXPage")]
    [InlineData("<%-- <%@ Page Inherits=\"Microsoft.SharePoint.WebPartPages.WebPartPage\" %> --%><p>Text</p>", "WikiPage", "ASPXPage")]
    [InlineData("<%@ Page Inherits=\"Microsoft.SharePoint.WebControls.ClientSidePage\" %>", "ModernPage", "ModernPage")]
    [InlineData("<%@ Page Inherits=\"Contoso.Pages.ReportPage, Contoso.Pages\" %>", "WebPartPage", "WebPartPage")]
    [InlineData("<%@ Page Inherits=\"Microsoft.SharePoint.WebPartPages.WebPartPage\" %><%@ Page Inherits=\"System.Web.UI.Page\" %>", "WikiPage", "WikiPage")]
    [InlineData("<%@ Page Inherits=\"Microsoft.SharePoint.WebPartPages.WebPartPage\" ", "WikiPage", "WikiPage")]
    [InlineData(null, "WikiPage", "WikiPage")]
    public void Page_type_is_the_one_its_page_handler_names(string? markup, string itemPageType, string expected)
    {
        PageRead read = new(PageDependencyFixture.Scope, itemPageType, "Site Pages", markup, Fields(), Array.Empty<WebPartRead>());

        Assert.Equal(expected, DependencyContents.PageTypeOf(read));
        Assert.Equal(expected, DependencyContents.Page(read).Facts.TypeDetail);
    }

    /// <summary>
    /// A page whose list item makes it an ASPXPage and whose page handler is the web part page handler is a
    /// WebPartPage in the page row and in its dependency row, as in classicpages.csv, also when its web parts were
    /// refused.
    /// </summary>
    [Fact]
    public async Task Listed_page_shows_the_page_type_of_its_handler()
    {
        PageDependencyFixture site = new();
        site.Source.Answer(Key(ToolsPage), ReadAs.Page, DependencyContents.Page(
            new PageRead(
                PageDependencyFixture.Scope,
                "ASPXPage",
                "Site Pages",
                "<%@ Page language=\"C#\" Inherits=\"Microsoft.SharePoint.WebPartPages.WebPartPage,Microsoft.SharePoint,Version=16.0.0.0\" %>",
                Fields(("ContentTypeId", "0x0101"), ("FileRef", ToolsPage)),
                Array.Empty<WebPartRead>())) with { State = ReadState.Denied });

        DependencyGraph graph = await site.WalkAsync(ToolsPage);

        ListedPage page = Assert.Single(graph.Pages);
        Assert.Equal(("WebPartPage", ReadState.Denied), (page.PageType, page.ReadState));
        Assert.Equal("WebPartPage", graph.File(ToolsPage).TypeDetail);
    }

    /// <summary>
    /// A value that names no path wherever it is written, such as an image written inline as a data: URL, a script or a
    /// mail address, is let go as soon as the page is scanned: the walk holds none of its text, in the page markup or in
    /// the HTML content of a page field, and still follows the file the page names.
    /// </summary>
    [Fact]
    public async Task The_walk_holds_no_value_that_names_no_path()
    {
        const string page = SitePath + "/SitePages/inline.aspx";
        const string logo = SitePath + "/SiteAssets/logo.png";
        string inline = "data:image/png;base64," + new string('A', 256 * 1024);
        PageDependencyFixture site = new();
        site.Page(
                page,
                "<img src=\"" + inline + "\" />\n<iframe src=\"javascript:void(0)\"></iframe>\n" +
                "<img src=\"mailto:team@contoso.com\" />\n<img src=\"" + logo + "\" />",
                Fields(("WikiField", "<p><img src=\"" + inline + "\" /></p>")))
            .Facts(logo);
        DependencyWalk walk = new(site.Source);

        DependencyGraph graph = await walk.RunAsync(new[] { Url(page) }, CancellationToken.None);

        Assert.Equal(ReadState.Complete, graph.File(logo).ReadState);
        FoundReference[] held = walk.HeldReferences().ToArray();
        Assert.Contains(held, found => found.Value == logo);
        Assert.All(held, found => Assert.True(found.AsWritten.Length < 1024 && found.Value.Length < 1024, found.Attribute));
        Assert.DoesNotContain(held, found => new[] { "data:", "javascript:", "mailto:" }.Any(scheme =>
            found.AsWritten.Contains(scheme, StringComparison.OrdinalIgnoreCase) ||
            found.Value.Contains(scheme, StringComparison.OrdinalIgnoreCase)));
        Assert.False(walk.HoldsText());
    }

    /// <summary>
    /// The master page a web setting names is the file SharePoint names, as it is named: a # or % in its name is part of
    /// it, as it is for the master page token of a page.
    /// </summary>
    [Fact]
    public async Task A_master_page_setting_names_the_file_as_it_is_named()
    {
        const string page = SitePath + "/SitePages/notes.aspx";
        const string master = Gallery + "/C# Notes%20v2.master";
        PageDependencyFixture site = new();
        site.Web(settings: Fields(("MasterUrl", master), ("CustomMasterUrl", master)))
            .Page(page, "")
            .Text(master, "<%@ Master language=\"C#\" %>");

        DependencyGraph graph = await site.WalkAsync(page);

        Dependency file = graph.File(master);
        Assert.Equal((DependencyTypes.MasterPage, ReadState.Complete), (file.Type, file.ReadState));
        Assert.Equal(
            new[] { "CustomMasterUrl", "MasterUrl" },
            graph.To(file.Key).Select(reference => reference.Attribute).OrderBy(name => name, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// References written alike on one line keep keys of their own when another value on the line runs over two lines
    /// and ends in what a repeat adds: the three images are three references with three keys.
    /// </summary>
    [Fact]
    public async Task A_reference_written_again_never_shares_a_key()
    {
        const string page = SitePath + "/SitePages/versions.aspx";
        const string logo = SitePath + "/SiteAssets/logo.png";
        PageDependencyFixture site = new();
        site.Page(page, "<img src=\"" + logo + "?v=1\" /><img src=\"" + logo + "?v=1\" /><img src=\"" + logo + "?v=1\n2\" />")
            .Facts(logo);

        DependencyGraph graph = await site.WalkAsync(page);

        IReadOnlyList<Reference> logos = graph.To(Key(logo));
        Assert.Equal(new[] { 1, 1, 2 }, logos.Select(reference => reference.Occurrence).OrderBy(number => number).ToArray());
        Assert.All(logos, reference => Assert.Equal(1, reference.Line));
        Assert.Equal(3, logos.Select(DependencyTables.ReferenceKey).Distinct(StringComparer.Ordinal).Count());
    }

    /// <summary>
    /// Pages under 4 MiB with tens of thousands of repeated references to a single dependency hit the per-page
    /// reference budget, report TooLarge, drop their markup, and bound retained references instead of growing with
    /// every occurrence.
    /// </summary>
    [Fact]
    public async Task Pages_with_many_repeated_references_to_one_dependency_are_too_large()
    {
        const string tag = "<img src=\"/_layouts/15/images/logo.png\" />";
        string markup = string.Concat(Enumerable.Repeat(tag, 60_000)); // ~2.52 MB, below 4 MiB, 1 distinct dependency
        PageDependencyFixture site = new();
        string[] paths = Enumerable.Range(1, 4).Select(n => $"{SitePath}/SitePages/repeat-{n}.aspx").ToArray();
        foreach (string path in paths)
            site.Page(path, markup);
        DependencyWalk walk = new(site.Source);

        DependencyGraph graph = await walk.RunAsync(paths.Select(Url), CancellationToken.None);

        Assert.Equal(4, graph.Pages.Count);
        Assert.All(graph.Pages, page => Assert.Equal(ReadState.TooLarge, page.ReadState));
        Assert.False(walk.HoldsText());
        Assert.All(paths, path =>
        {
            int count = graph.References.Count(reference => reference.FromKey == Key(path));
            Assert.True(count <= WalkLimits.Default.ReferencesPerPage, $"Expected <= {WalkLimits.Default.ReferencesPerPage}, got {count}");
            Assert.True(count > 0);
        });
        Assert.True(graph.References.Count <= paths.Length * WalkLimits.Default.ReferencesPerPage + 100);
        Assert.Contains(graph.Dependencies, dependency => dependency.Key == DependencyKey.SharePoint("_layouts/15/images/logo.png"));
    }

    /// <summary>
    /// A page under 4 MiB whose references stay below the count limit but carry oversized attribute values hits the
    /// per-page reference-text budget, stops scanning, and is TooLarge.
    /// </summary>
    [Fact]
    public async Task Page_with_oversized_reference_values_is_too_large()
    {
        const string page = SitePath + "/SitePages/long-urls.aspx";
        const string logo = SitePath + "/SiteAssets/logo.png";
        string longTag = "<img src=\"" + logo + "?pad=" + new string('a', 10 * 1024) + "\" />\n";
        string markup = string.Concat(Enumerable.Repeat(longTag, 100)); // ~1 MB < 4 MiB, 100 refs < 5000, > 512 KiB ref text
        PageDependencyFixture site = new();
        site.Page(page, markup).Facts(logo);
        DependencyWalk walk = new(site.Source);

        DependencyGraph graph = await walk.RunAsync(new[] { Url(page) }, CancellationToken.None);

        Assert.Equal(ReadState.TooLarge, Assert.Single(graph.Pages).ReadState);
        Assert.Equal(ReadState.TooLarge, graph.File(page).ReadState);
        Assert.False(walk.HoldsText());
        int retainedChars = graph.References
            .Where(reference => reference.FromKey == Key(page))
            .Sum(reference => reference.ReferenceAsWritten.Length);
        Assert.True(retainedChars <= WalkLimits.Default.ReferenceCharsPerPage);
        Assert.True(graph.References.Count(reference => reference.FromKey == Key(page)) < 100);
    }

    /// <summary>
    /// Nested HTML content inside a listed page (such as a WikiField) shares the page's reference budget, keeps the
    /// references admitted within budget, and marks both the HTML content and the listed page TooLarge when exceeded.
    /// </summary>
    [Fact]
    public async Task Page_whose_wiki_field_exceeds_reference_limit_is_too_large()
    {
        const string page = SitePath + "/SitePages/wiki-repeat.aspx";
        string wikiHtml = string.Concat(Enumerable.Repeat("<img src=\"/_layouts/15/images/logo.png\" />", 200));
        PageDependencyFixture site = new();
        site.Page(page, "<p>Plain</p>", Fields(("WikiField", wikiHtml)));

        DependencyGraph graph = await site.WalkAsync(new WalkLimits(DependenciesPerPage: 2000, ReferencesPerPage: 25), page);

        Assert.Equal(ReadState.TooLarge, Assert.Single(graph.Pages).ReadState);
        Assert.Equal(ReadState.TooLarge, graph.Get(Key(page).Child("html", "WikiField")).ReadState);
        Assert.True(graph.References.Count <= 25);
        int logoRefs = graph.To(DependencyKey.SharePoint("_layouts/15/images/logo.png")).Count;
        Assert.True(logoRefs >= 15 && logoRefs <= 25, $"Expected admitted nested image references in graph, got {logoRefs}");
    }

    /// <summary>
    /// A wide page that registers many text-bearing user controls, each holding thousands of repeated references,
    /// defers reading sibling controls until dequeue so retained FoundReferences stay bounded to the per-page budget
    /// instead of scanning every sibling up front.
    /// </summary>
    [Fact]
    public async Task Wide_page_with_many_sibling_controls_bounds_retained_references()
    {
        const string page = SitePath + "/SitePages/wide-controls.aspx";
        const int controlCount = 200;
        const int refsPerControl = 5_000;
        string controlMarkup = "<%@ Control Language=\"C#\" %>\n" +
                               string.Concat(Enumerable.Repeat("<img src=\"/_layouts/15/images/logo.png\" />", refsPerControl));
        string pageMarkup = string.Join("\n", Enumerable.Range(1, controlCount)
            .Select(i => $"<%@ Register TagPrefix=\"C\" TagName=\"U{i}\" Src=\"~site/SiteAssets/controls/u{i}.ascx\" %>"));

        PageDependencyFixture site = new();
        site.Page(page, pageMarkup);
        for (int i = 1; i <= controlCount; i++)
            site.Text($"{SitePath}/SiteAssets/controls/u{i}.ascx", controlMarkup);

        WatchedSource watched = new(site.Source);
        DependencyWalk walk = new(watched);
        watched.Walk = walk;

        DependencyGraph graph = await walk.RunAsync(new[] { Url(page) }, CancellationToken.None);

        Assert.Equal(ReadState.TooLarge, Assert.Single(graph.Pages).ReadState);
        Assert.False(walk.HoldsText());
        Assert.Equal(0, watched.ReadsWhileHoldingText);
        Assert.True(graph.References.Count <= WalkLimits.Default.ReferencesPerPage);
        int retained = walk.HeldReferences().Count();
        Assert.True(
            retained <= WalkLimits.Default.ReferencesPerPage * 2,
            $"Expected bounded retained FoundReferences (<= {WalkLimits.Default.ReferencesPerPage * 2}), got {retained}");
        // Only the listed page, its web/list, and at most 1-2 controls should have been read before hitting the 5,000 ref budget.
        Assert.True(watched.Reads < 10, $"Expected deferred sibling reads (< 10 total reads), got {watched.Reads}");
    }

    /// <summary>
    /// Unresolvable candidates (both empty list GUIDs discarded during scanning and candidates that resolve to null
    /// during traversal, such as relative paths without a scope) cannot bypass the per-page memory budget across wide
    /// sibling controls.
    /// </summary>
    [Fact]
    public async Task Wide_page_with_unresolvable_candidates_bounds_retained_references()
    {
        const string page = SitePath + "/SitePages/unresolvable-wide.aspx";
        const int controlCount = 200;
        string emptyGuidControl = "<%@ Control Language=\"C#\" %>\n" +
            string.Concat(Enumerable.Repeat("<WebPartPages:XsltListViewWebPart ListId=\"{00000000-0000-0000-0000-000000000000}\" runat=\"server\" />", 5_000));
        string pageMarkup = string.Join("\n", Enumerable.Range(1, controlCount)
            .Select(i => $"<%@ Register TagPrefix=\"C\" TagName=\"G{i}\" Src=\"~site/SiteAssets/controls/g{i}.ascx\" %>"));

        PageDependencyFixture site = new();
        site.Page(page, pageMarkup);
        for (int i = 1; i <= controlCount; i++)
            site.Text($"{SitePath}/SiteAssets/controls/g{i}.ascx", emptyGuidControl);

        DependencyWalk walk = new(site.Source);
        DependencyGraph graph = await walk.RunAsync(new[] { Url(page) }, CancellationToken.None);

        // Empty list GUIDs are discarded at scan time so retained FoundReferences stay small (just the page + structure).
        Assert.True(walk.HeldReferences().Count() < controlCount * 2);
        Assert.DoesNotContain(graph.Dependencies, dependency => dependency.Type == DependencyTypes.ListOrLibrary && dependency.Name.Contains("00000000"));

        // Separately verify candidates that DO survive scan (e.g. ~masterurl/default.master when Scope.MasterUrl is null)
        // still consume traversal budget before LocateAsync so wide sibling controls stop early.
        const string nullMasterPage = SitePath + "/SitePages/null-master-wide.aspx";
        string nullMasterControl = "<%@ Control Language=\"C#\" %>\n" +
            string.Concat(Enumerable.Repeat("<img src=\"~masterurl/default.master\" />", 5_000));
        PageScope noMasterScope = Scope with { MasterUrl = null, CustomMasterUrl = null };
        PageDependencyFixture nullMasterSite = new();
        nullMasterSite.Source.Answer(Key(nullMasterPage), ReadAs.Page, DependencyContents.Page(
            new PageRead(noMasterScope, "WikiPage", "Site Pages", pageMarkup, Fields(), Array.Empty<WebPartRead>())));
        for (int i = 1; i <= controlCount; i++)
            nullMasterSite.Text($"{SitePath}/SiteAssets/controls/g{i}.ascx", nullMasterControl);

        WatchedSource watched = new(nullMasterSite.Source);
        DependencyWalk nullMasterWalk = new(watched);
        watched.Walk = nullMasterWalk;
        DependencyGraph nullMasterGraph = await nullMasterWalk.RunAsync(new[] { Url(nullMasterPage) }, CancellationToken.None);

        Assert.Equal(ReadState.TooLarge, Assert.Single(nullMasterGraph.Pages).ReadState);
        Assert.True(nullMasterWalk.HeldReferences().Count() <= WalkLimits.Default.ReferencesPerPage * 2);
        Assert.True(watched.Reads < 10, $"Expected deferred reads to stop early on null-resolving candidates, got {watched.Reads}");
    }

    /// <summary>
    /// When a facts-only file read on one page is upgraded to a text read by another page whose walk stops at the
    /// reference budget before dequeuing that file, the unresolved upgrade does not publish Complete for the stronger
    /// requested read.
    /// </summary>
    [Fact]
    public async Task Deferred_file_upgrade_stopped_by_budget_does_not_publish_complete()
    {
        const string pageA = SitePath + "/SitePages/facts-page.aspx";
        const string pageB = SitePath + "/SitePages/upgrade-page.aspx";
        const string file1 = SitePath + "/SiteAssets/heavy.html";
        const string file2 = SitePath + "/SiteAssets/deferred.html";
        const string logo = SitePath + "/SiteAssets/logo.png";

        PageDependencyFixture site = new();
        // Page A frames both files (ReadAs.FileFacts -> Complete).
        site.Page(pageA, $"<iframe src=\"{file1}\"></iframe><iframe src=\"{file2}\"></iframe>")
            // Page B links both via Content Editor (ReadAs.FileText upgrade).
            .Page(pageB, "", pageType: "WebPartPage", webParts:
            [
                WebPart(new Guid("bbbbbbbb-0000-4000-8000-000000000001"), "ContentEditorWebPart", "CE1", ("ContentLink", file1)),
                WebPart(new Guid("bbbbbbbb-0000-4000-8000-000000000002"), "ContentEditorWebPart", "CE2", ("ContentLink", file2))
            ])
            .Facts(file1)
            .Facts(file2)
            .Text(file1, string.Concat(Enumerable.Repeat($"<img src=\"{logo}\" />", 50)))
            .Text(file2, $"<img src=\"{logo}\" />")
            .Facts(logo);

        // Tight per-page reference limit so Page B stops while walking file1 before dequeuing file2.
        DependencyGraph graph = await site.WalkAsync(new WalkLimits(DependenciesPerPage: 2000, ReferencesPerPage: 25), pageA, pageB);

        Assert.Equal(ReadState.TooLarge, graph.Pages.Single(p => p.PageKey == Key(pageB)).ReadState);
        Assert.NotEqual(ReadState.Complete, graph.File(file2).ReadState);
        Assert.Equal(ReadState.NotRequested, graph.File(file2).ReadState);
    }

    /// <summary>
    /// A page referencing many columns that each carry thousands of pipe-separated JSLink values defers column JSLink
    /// expansion until dequeue so retained FoundReferences stay bounded to the per-page budget.
    /// </summary>
    [Fact]
    public async Task Wide_page_with_many_jslink_columns_bounds_retained_references()
    {
        const string page = SitePath + "/SitePages/wide-columns.aspx";
        const int columnCount = 200;
        string heavyJsLink = string.Join("|", Enumerable.Repeat("~site/SiteAssets/a.js", 5_000));
        ColumnEntry[] columns = Enumerable.Range(1, columnCount)
            .Select(i => new ColumnEntry($"Col{i}", new Guid($"cccccccc-0000-4000-8000-{i:000000000000}"), $"Col {i}", "Text")
            {
                JSLink = heavyJsLink
            })
            .ToArray();
        string pageMarkup = string.Join("\n", Enumerable.Range(1, columnCount)
            .Select(i => $"<SharePoint:FormField FieldName=\"Col{i}\" runat=\"server\" />"));

        PageDependencyFixture site = new();
        site.Source.Answer(LibraryKey, ReadAs.ListSchema, DependencyContents.ListSchema(
            new ListSchemaRead(Url(SitePath), "/", "Site Pages", SitePath + "/SitePages", "DocumentLibrary", columns, [], [], [])));
        site.Page(page, pageMarkup)
            .Facts(SitePath + "/SiteAssets/a.js");

        DependencyWalk walk = new(site.Source);
        DependencyGraph graph = await walk.RunAsync(new[] { Url(page) }, CancellationToken.None);

        Assert.Equal(ReadState.TooLarge, Assert.Single(graph.Pages).ReadState);
        Assert.False(walk.HoldsText());
        Assert.True(graph.References.Count <= WalkLimits.Default.ReferencesPerPage);
        int retained = walk.HeldReferences().Count();
        Assert.True(
            retained <= WalkLimits.Default.ReferencesPerPage * 2,
            $"Expected bounded retained FoundReferences (<= {WalkLimits.Default.ReferencesPerPage * 2}), got {retained}");
    }

    /// <summary>
    /// A page referencing many distinct lists whose views carry thousands of JSLink values bounds total retained
    /// nested references across all lists instead of reading every list before traversing views.
    /// </summary>
    [Fact]
    public async Task Wide_page_with_many_lists_with_jslink_views_bounds_retained_references()
    {
        const string page = SitePath + "/SitePages/wide-lists.aspx";
        const int listCount = 200;
        string heavyViewJsLink = string.Join("|", Enumerable.Repeat("~site/SiteAssets/a.js", 4_999));
        string mediumViewJsLink = string.Join("|", Enumerable.Repeat("~site/SiteAssets/a.js", 50));

        // Case 1: 200 lists x 1 view x 4,999 JSLinks
        PageDependencyFixture heavySite = new();
        WebPartRead[] heavyParts = Enumerable.Range(1, listCount).Select(i =>
        {
            Guid listId = new($"dddddddd-0000-4000-8000-{i:000000000000}");
            heavySite.Source.Answer(DependencyKey.List(Scope.SiteId, Scope.WebId, listId), ReadAs.ListSchema, DependencyContents.ListSchema(
                new ListSchemaRead(Url(SitePath), "/", $"List {i}", $"{SitePath}/Lists/L{i}", "GenericList", [], [],
                    [new ListViewRead(new Guid($"eeeeeeee-0000-4000-8000-{i:000000000000}"), "All Items", Fields(("JSLink", heavyViewJsLink)))], [])));
            return WebPart(new Guid($"ffffffff-0000-4000-8000-{i:000000000000}"), "XsltListViewWebPart", $"LV{i}", ("ListId", listId.ToString("D")));
        }).ToArray();
        heavySite.Page(page, "", pageType: "WebPartPage", webParts: heavyParts)
            .Facts(SitePath + "/SiteAssets/a.js");

        WatchedSource watchedHeavy = new(heavySite.Source);
        DependencyWalk heavyWalk = new(watchedHeavy);
        watchedHeavy.Walk = heavyWalk;
        DependencyGraph heavyGraph = await heavyWalk.RunAsync(new[] { Url(page) }, CancellationToken.None);

        Assert.Equal(ReadState.TooLarge, Assert.Single(heavyGraph.Pages).ReadState);
        Assert.False(heavyWalk.HoldsText());
        Assert.Equal(0, watchedHeavy.ReadsWhileHoldingText);
        Assert.True(heavyWalk.HeldReferences().Count() <= WalkLimits.Default.ReferencesPerPage * 2);
        Assert.True(watchedHeavy.Reads < 10, $"Expected early stop after first heavy list, got {watchedHeavy.Reads} reads");

        // Case 2: 200 lists x 8 views x 50 JSLinks (408 nested refs per list -> stops well before reading all 200 lists)
        PageDependencyFixture mediumSite = new();
        WebPartRead[] mediumParts = Enumerable.Range(1, listCount).Select(i =>
        {
            Guid listId = new($"11111111-2222-4000-8000-{i:000000000000}");
            ListViewRead[] views = Enumerable.Range(1, 8)
                .Select(v => new ListViewRead(new Guid($"22222222-{v:0000}-4000-8000-{i:000000000000}"), $"View {v}", Fields(("JSLink", mediumViewJsLink))))
                .ToArray();
            mediumSite.Source.Answer(DependencyKey.List(Scope.SiteId, Scope.WebId, listId), ReadAs.ListSchema, DependencyContents.ListSchema(
                new ListSchemaRead(Url(SitePath), "/", $"MList {i}", $"{SitePath}/Lists/M{i}", "GenericList", [], [], views, [])));
            return WebPart(new Guid($"33333333-2222-4000-8000-{i:000000000000}"), "XsltListViewWebPart", $"MLV{i}", ("ListId", listId.ToString("D")));
        }).ToArray();
        mediumSite.Page(page, "", pageType: "WebPartPage", webParts: mediumParts)
            .Facts(SitePath + "/SiteAssets/a.js");

        WatchedSource watchedMedium = new(mediumSite.Source);
        DependencyWalk mediumWalk = new(watchedMedium);
        watchedMedium.Walk = mediumWalk;
        DependencyGraph mediumGraph = await mediumWalk.RunAsync(new[] { Url(page) }, CancellationToken.None);

        Assert.Equal(ReadState.TooLarge, Assert.Single(mediumGraph.Pages).ReadState);
        Assert.False(mediumWalk.HoldsText());
        Assert.True(mediumWalk.HeldReferences().Count() <= WalkLimits.Default.ReferencesPerPage * 2);
        Assert.True(watchedMedium.Reads < 25, $"Expected early stop well before reading 200 lists, got {watchedMedium.Reads} reads");
    }

    // One site with every page of these tests.
    private static PageDependencyFixture Everything()
    {
        PageDependencyFixture site = new();
        site.Page(
                NewsPage,
                "<%@ Page Inherits=\"Microsoft.SharePoint.Publishing.TemplateRedirectionPage,Microsoft.SharePoint.Publishing\" %>",
                Fields(
                    ("PublishingPageLayout", Layout),
                    ("PublishingPageContent", "<p>News <img src=\"/sites/marketing/PublishingImages/hero.png\" /></p>")),
                pageType: "PublishingPage")
            .Text(Layout, LayoutMarkup)
            .Text(BrandMaster, BrandMasterMarkup)
            .Facts(SitePath + "/Style Library/brand/brand.css")
            .Facts(SitePath + "/PublishingImages/hero.png");

        site.Page(
                ToolsPage,
                "<%@ Page language=\"C#\" MasterPageFile=\"~masterurl/default.master\" Inherits=\"Microsoft.SharePoint.WebPartPages.WebPartPage,Microsoft.SharePoint,Version=16.0.0.0\" %>\n" +
                "<%@ Register TagPrefix=\"Contoso\" TagName=\"Banner\" Src=\"~site/SiteAssets/controls/Banner.ascx\" %>\n" +
                "<%@ Register TagPrefix=\"wssuc\" TagName=\"Welcome\" Src=\"~/_controltemplates/15/Welcome.ascx\" %>\n" +
                "<%@ Assembly Name=\"Microsoft.SharePoint, Version=16.0.0.0\" %>\n" +
                "<Contoso:Banner runat=\"server\" />",
                pageType: "WebPartPage")
            .Text(DefaultMaster, "<%@ Master language=\"C#\" %>", customized: "Uncustomized")
            .Text(Banner, "<%@ Control Language=\"C#\" Inherits=\"Contoso.Controls.Banner, Contoso.Controls\" %>\n<img src=\"banner.png\" />")
            .Facts(SitePath + "/SiteAssets/controls/banner.png");

        site.Page(HomePage, WikiPageMarkup, Fields(("WikiField", HomeBody)))
            .Page(AboutPage, WikiPageMarkup, Fields(("WikiField", "<p>About us</p>")))
            .Facts(SitePath + "/SiteAssets/logo.png")
            .Facts(SitePath + "/Shared Documents/Guide.pdf");

        site.Page(
                DashboardPage,
                "<%@ Page Inherits=\"Microsoft.SharePoint.WebPartPages.WebPartPage,Microsoft.SharePoint\" %>\n" +
                "<WebPartPages:WebPartZone runat=\"server\" ID=\"Left\" Title=\"Left\" />",
                webParts:
                [
                    WebPart(ListPart, "XsltListViewWebPart", "Tasks",
                        ("ListId", "{" + TasksList.ToString("D") + "}"),
                        ("JSLink", "~site/SiteAssets/a.js|~site/SiteAssets/b.js"),
                        ("XslLink", "main.xsl")),
                    WebPart(LinkedPart, "ContentEditorWebPart", "Intro",
                        ("ContentLink", IntroFile),
                        ("TitleIconImageUrl", SitePath + "/SiteAssets/icon.png")),
                    WebPart(InlinePart, "ContentEditorWebPart", "Inline",
                        ("Content", "<p><img src=\"/sites/marketing/SiteAssets/inline.png\" /></p>"))
                ],
                pageType: "WebPartPage")
            .List(TasksList, "Tasks")
            .Facts(SitePath + "/SiteAssets/a.js")
            .Text(IntroFile, "<script src=\"intro.js\"></script>")
            .Facts(SitePath + "/SiteAssets/intro.js")
            .Facts(SitePath + "/SiteAssets/icon.png")
            .Facts(SitePath + "/SiteAssets/inline.png");
        return site;
    }

    private static string Serialize(DependencyGraph graph) => JsonSerializer.Serialize(graph);

    // A source that counts its reads, and the reads made while the walk still held the text of an earlier read.
    private sealed class WatchedSource(IDependencySource inner) : IDependencySource
    {
        internal DependencyWalk? Walk { get; set; }

        internal int Reads { get; private set; }

        internal int ReadsWhileHoldingText { get; private set; }

        public Task<DependencyContent> ReadAsync(DependencyKey key, ReadAs read, CancellationToken cancellationToken)
        {
            Reads++;
            if (Walk?.HoldsText() == true)
                ReadsWhileHoldingText++;
            return inner.ReadAsync(key, read, cancellationToken);
        }
    }
}
