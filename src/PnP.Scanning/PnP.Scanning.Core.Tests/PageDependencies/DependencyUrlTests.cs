#nullable enable
using System.Reflection;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.PageDependencies.Analysis;
using PnP.Scanning.Core.PageDependencies.Collection;
using Xunit;
using static PnP.Scanning.Core.Tests.PageDependencies.PageDependencyFixture;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>
/// Proves the <see cref="Dependency"/> abstract record hierarchy and the canonical <see cref="Dependency.Url"/>
/// contract across all 21 dependency types, origins, URL escaping edge cases, and legacy v1 row backfill.
/// </summary>
public sealed class DependencyUrlTests
{
    private const string SiteUrl = "https://contoso.sharepoint.com/sites/marketing";
    private const string HttpSiteUrl = "http://intranet.contoso.local:8080/sites/marketing";
    private static readonly Guid SampleSiteId = new("11111111-1111-4111-8111-111111111111");
    private static readonly Guid SampleWebId = new("22222222-2222-4222-8222-222222222222");
    private static readonly Guid SampleListId = new("44444444-4444-4444-8444-444444444444");
    private static readonly Guid SampleViewId = new("bbbbbbbb-0000-4000-8000-000000000001");
    private static readonly DependencyKey SampleSiteKey = DependencyKey.Site(SampleSiteId);
    private static readonly DependencyKey SampleWebKey = DependencyKey.Web(SampleSiteId, SampleWebId);
    private static readonly DependencyKey SampleListKey = DependencyKey.List(SampleSiteId, SampleWebId, SampleListId);

    private static WhereItLives Where(
        string siteUrl = SiteUrl,
        string webUrl = "/",
        string location = WhereItLives.NotApplicable,
        string item = WhereItLives.NotApplicable,
        string part = WhereItLives.NotApplicable) =>
        new WhereItLives(siteUrl, webUrl, location, item, part).Filled();

    /// <summary>
    /// Dependency is an abstract record with a public abstract Url getter, and there is an exact 1-to-1 bijection
    /// between the 21 DependencyTypeTable entries and the 21 concrete sealed record subclasses.
    /// </summary>
    [Fact]
    public void Dependency_hierarchy_enforces_abstract_url_and_covers_all_21_types()
    {
        Assert.True(typeof(Dependency).IsAbstract);
        PropertyInfo? urlProperty = typeof(Dependency).GetProperty(nameof(Dependency.Url), BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(urlProperty);
        Assert.Equal(typeof(string), urlProperty!.PropertyType);
        Assert.True(urlProperty.GetMethod?.IsAbstract);

        Type[] concreteSubclasses = typeof(Dependency).Assembly
            .GetTypes()
            .Where(t => t.IsSubclassOf(typeof(Dependency)) && !t.IsAbstract)
            .ToArray();

        Assert.Equal(21, DependencyTypeTable.All.Count);
        Assert.Equal(DependencyTypeTable.All.Count, concreteSubclasses.Length);
        Assert.All(concreteSubclasses, t => Assert.True(t.IsSealed, $"{t.Name} must be sealed"));

        HashSet<Type> producedTypes = [];
        foreach (DependencyTypeEntry entry in DependencyTypeTable.All)
        {
            Dependency instance = Dependency.Create(
                new DependencyKey("test:key"),
                entry.Type,
                "",
                Origin.Site,
                null,
                "sample",
                "sample",
                ReadState.Complete,
                null,
                null,
                null,
                Where());

            Assert.Equal(entry.Type, instance.Type);
            Assert.Equal(entry.Group, instance.Group);
            Assert.True(producedTypes.Add(instance.GetType()), $"Duplicate concrete type for {entry.Type}");
        }

        Assert.Equal(
            concreteSubclasses.OrderBy(t => t.FullName, StringComparer.Ordinal),
            producedTypes.OrderBy(t => t.FullName, StringComparer.Ordinal));

        Assert.Throws<ArgumentException>(() => Dependency.Create(
            new DependencyKey("test:unknown"),
            "NonExistentType",
            "",
            Origin.Site,
            null,
            "x",
            "x",
            ReadState.Complete,
            null,
            null,
            null,
            Where()));
    }

    [Fact]
    public void File_based_types_resolve_direct_urls_with_escaping_and_cross_site_fallback()
    {
        // 1. Page
        Dependency page = Dependency.Create(
            DependencyKey.File("contoso.sharepoint.com", "/sites/marketing/SitePages/My Home #1.aspx"),
            DependencyTypes.Page, "WikiPage", Origin.Page, SampleListKey,
            "/sites/marketing/SitePages/My Home #1.aspx", "My Home #1.aspx",
            ReadState.Complete, "Customized", 123, null,
            Where(item: "/sites/marketing/SitePages/My Home #1.aspx"));
        Assert.IsType<PageDependencyNode>(page);
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/SitePages/My%20Home%20%231.aspx", page.Url);

        // Page on http:// with non-default port
        Dependency httpPage = Dependency.Create(
            DependencyKey.File("intranet.contoso.local", "/sites/marketing/SitePages/Home.aspx"),
            DependencyTypes.Page, "WikiPage", Origin.Page, SampleListKey,
            "/sites/marketing/SitePages/Home.aspx", "Home.aspx",
            ReadState.Complete, null, null, null,
            Where(siteUrl: HttpSiteUrl, item: "/sites/marketing/SitePages/Home.aspx"));
        Assert.Equal("http://intranet.contoso.local:8080/sites/marketing/SitePages/Home.aspx", httpPage.Url);

        // 2. Master page (Site, fallback when SiteUrl is –, and SharePoint -> null)
        Dependency masterSite = Dependency.Create(
            DependencyKey.File("contoso.sharepoint.com", "/sites/marketing/_catalogs/masterpage/seattle.master"),
            DependencyTypes.MasterPage, "", Origin.Site, null,
            "/sites/marketing/_catalogs/masterpage/seattle.master", "seattle.master",
            ReadState.Complete, "Uncustomized", 100, null,
            Where(item: "/sites/marketing/_catalogs/masterpage/seattle.master"));
        Assert.IsType<MasterPageDependency>(masterSite);
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/_catalogs/masterpage/seattle.master", masterSite.Url);

        Dependency masterFallback = Dependency.Create(
            DependencyKey.File("contoso.sharepoint.com", "/sites/other/_catalogs/masterpage/custom brand.master"),
            DependencyTypes.MasterPage, "", Origin.Site, null,
            "/sites/other/_catalogs/masterpage/Custom Brand.master", "Custom Brand.master",
            ReadState.Missing, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable, item: "/sites/other/_catalogs/masterpage/Custom Brand.master"));
        Assert.Equal("https://contoso.sharepoint.com/sites/other/_catalogs/masterpage/Custom%20Brand.master", masterFallback.Url);

        Dependency masterPlatform = Dependency.Create(
            DependencyKey.SharePoint("_layouts/15/default.master"),
            DependencyTypes.MasterPage, "", Origin.SharePoint, null,
            "_layouts/15/default.master", "default.master",
            ReadState.NotRequested, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable, location: WhereItLives.SharePoint));
        Assert.Null(masterPlatform.Url);

        // 3. Page layout (Site and SharePoint -> null)
        Dependency layout = Dependency.Create(
            DependencyKey.File("contoso.sharepoint.com", "/sites/marketing/_catalogs/masterpage/Article Left.aspx"),
            DependencyTypes.PageLayout, "", Origin.Site, null,
            "/sites/marketing/_catalogs/masterpage/Article Left.aspx", "Article Left.aspx",
            ReadState.Complete, "Customized", 200, null,
            Where(item: "/sites/marketing/_catalogs/masterpage/Article Left.aspx"));
        Assert.IsType<PageLayoutDependency>(layout);
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/_catalogs/masterpage/Article%20Left.aspx", layout.Url);

        Dependency layoutPlatform = Dependency.Create(
            DependencyKey.SharePoint("_layouts/15/blank.aspx"),
            DependencyTypes.PageLayout, "", Origin.SharePoint, null,
            "_layouts/15/blank.aspx", "blank.aspx",
            ReadState.NotRequested, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable));
        Assert.Null(layoutPlatform.Url);

        // 4. User control (Site and SharePoint -> null)
        Dependency controlSite = Dependency.Create(
            DependencyKey.File("contoso.sharepoint.com", "/sites/marketing/SiteAssets/Banner.ascx"),
            DependencyTypes.UserControl, "", Origin.Site, null,
            "/sites/marketing/SiteAssets/Banner.ascx", "Banner.ascx",
            ReadState.Complete, "None", 50, null,
            Where(item: "/sites/marketing/SiteAssets/Banner.ascx"));
        Assert.IsType<UserControlDependency>(controlSite);
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/SiteAssets/Banner.ascx", controlSite.Url);

        Dependency controlPlatform = Dependency.Create(
            DependencyKey.SharePoint("_controltemplates/15/Welcome.ascx"),
            DependencyTypes.UserControl, "", Origin.SharePoint, null,
            "_controltemplates/15/Welcome.ascx", "Welcome.ascx",
            ReadState.NotRequested, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable));
        Assert.Null(controlPlatform.Url);

        // 5. File (External, Site with special chars, Site with SiteUrl=– fallback, SharePoint -> null)
        Dependency fileExternal = Dependency.Create(
            DependencyKey.External("https://cdn.contoso-cdn.example/jquery.min.js"),
            DependencyTypes.File, "Script", Origin.External, null,
            "https://cdn.contoso-cdn.example/jquery.min.js", "jquery.min.js",
            ReadState.NotRequested, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable, location: WhereItLives.OtherHosts));
        Assert.IsType<FileDependency>(fileExternal);
        Assert.Equal("https://cdn.contoso-cdn.example/jquery.min.js", fileExternal.Url);

        Dependency fileSiteSpecial = Dependency.Create(
            DependencyKey.File("contoso.sharepoint.com", "/sites/marketing/Style Library/100% + a&b #2.css"),
            DependencyTypes.File, "Style sheet", Origin.Site, null,
            "/sites/marketing/Style Library/100% + a&b #2.css", "100% + a&b #2.css",
            ReadState.Complete, "None", 10, null,
            Where(item: "/sites/marketing/Style Library/100% + a&b #2.css"));
        Assert.Equal(
            "https://contoso.sharepoint.com/sites/marketing/Style%20Library/100%25%20%2B%20a%26b%20%232.css",
            fileSiteSpecial.Url);

        Dependency fileCrossSiteMissing = Dependency.Create(
            DependencyKey.File("contoso.sharepoint.com", "/sites/other/Shared Documents/Spec.pdf"),
            DependencyTypes.File, "Other", Origin.Site, null,
            "/sites/other/Shared Documents/Spec.pdf", "Spec.pdf",
            ReadState.Missing, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable, item: "/sites/other/Shared Documents/Spec.pdf"));
        Assert.Equal("https://contoso.sharepoint.com/sites/other/Shared%20Documents/Spec.pdf", fileCrossSiteMissing.Url);

        Dependency fileSharePoint = Dependency.Create(
            DependencyKey.SharePoint("_layouts/15/sp.js"),
            DependencyTypes.File, "Script", Origin.SharePoint, null,
            "_layouts/15/sp.js", "sp.js",
            ReadState.NotRequested, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable, location: WhereItLives.SharePoint));
        Assert.Null(fileSharePoint.Url);

        // 6. Link (External, Site, SharePoint -> null)
        Dependency linkExternal = Dependency.Create(
            DependencyKey.External("https://docs.contoso.example/help.aspx"),
            DependencyTypes.Link, "", Origin.External, null,
            "https://docs.contoso.example/help.aspx", "help.aspx",
            ReadState.NotRequested, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable));
        Assert.IsType<LinkDependency>(linkExternal);
        Assert.Equal("https://docs.contoso.example/help.aspx", linkExternal.Url);

        Dependency linkSite = Dependency.Create(
            DependencyKey.File("contoso.sharepoint.com", "/sites/marketing/Pages/Contacts.aspx"),
            DependencyTypes.Link, "", Origin.Site, null,
            "/sites/marketing/Pages/Contacts.aspx", "Contacts.aspx",
            ReadState.NotRequested, null, null, null,
            Where(webUrl: WhereItLives.NotApplicable, item: "/sites/marketing/Pages/Contacts.aspx"));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/Pages/Contacts.aspx", linkSite.Url);

        Dependency linkSharePoint = Dependency.Create(
            DependencyKey.SharePoint("_layouts/15/viewlsts.aspx"),
            DependencyTypes.Link, "", Origin.SharePoint, null,
            "_layouts/15/viewlsts.aspx", "viewlsts.aspx",
            ReadState.NotRequested, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable));
        Assert.Null(linkSharePoint.Url);
    }

    [Fact]
    public void Site_web_list_view_content_type_and_column_urls_follow_contract()
    {
        // 7. SiteCollection
        Dependency site = Dependency.Create(
            SampleSiteKey, DependencyTypes.SiteCollection, "", Origin.Site, null,
            SiteUrl, "Marketing", ReadState.Complete, null, null, null,
            Where(siteUrl: SiteUrl + "/", webUrl: WhereItLives.NotApplicable));
        Assert.IsType<SiteCollectionDependency>(site);
        Assert.Equal(SiteUrl, site.Url);

        Dependency siteNoUrl = Dependency.Create(
            SampleSiteKey, DependencyTypes.SiteCollection, "", Origin.Site, null,
            WhereItLives.NotApplicable, "Unknown", ReadState.Failed, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable));
        Assert.Null(siteNoUrl.Url);

        // 8. Web (root web, subweb with spaces, missing SiteUrl -> null)
        Dependency rootWeb = Dependency.Create(
            SampleWebKey, DependencyTypes.Web, "STS#0", Origin.Site, SampleSiteKey,
            "/", "Marketing", ReadState.Complete, null, null, null,
            Where(webUrl: "/"));
        Assert.IsType<WebDependency>(rootWeb);
        Assert.Equal(SiteUrl, rootWeb.Url);

        Dependency subWeb = Dependency.Create(
            SampleWebKey, DependencyTypes.Web, "STS#0", Origin.Site, SampleSiteKey,
            "/hr team/q1 #2", "Q1", ReadState.Complete, null, null, null,
            Where(webUrl: "/hr team/q1 #2"));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/hr%20team/q1%20%232", subWeb.Url);

        Dependency webNoSite = Dependency.Create(
            SampleWebKey, DependencyTypes.Web, "STS#0", Origin.Site, SampleSiteKey,
            "/news", "News", ReadState.Failed, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: "/news"));
        Assert.Null(webNoSite.Url);

        // 9. ListOrLibrary (server-relative path, GUID fallback, missing named list -> null)
        Dependency listWithPath = Dependency.Create(
            SampleListKey, DependencyTypes.ListOrLibrary, "100", Origin.Site, SampleWebKey,
            "/sites/marketing/Lists/Project Tasks", "Project Tasks", ReadState.Complete, null, null, null,
            Where(location: "Project Tasks"));
        Assert.IsType<ListOrLibraryDependency>(listWithPath);
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/Lists/Project%20Tasks", listWithPath.Url);

        Dependency listGuidFallback = Dependency.Create(
            SampleListKey, DependencyTypes.ListOrLibrary, "", Origin.Site, SampleWebKey,
            "Project Tasks", "Project Tasks", ReadState.Denied, null, null, null,
            Where(webUrl: "/news", location: "Project Tasks"));
        Assert.Equal(
            $"https://contoso.sharepoint.com/sites/marketing/news/_layouts/15/listedit.aspx?List=%7B{SampleListId:D}%7D",
            listGuidFallback.Url);

        Dependency namedMissingList = Dependency.Create(
            DependencyKey.NamedList(SampleSiteId, SampleWebId, "Archive"),
            DependencyTypes.ListOrLibrary, "", Origin.Site, SampleWebKey,
            "Archive", "Archive", ReadState.Missing, null, null, null,
            Where(location: "Archive"));
        Assert.Null(namedMissingList.Url);

        // 10. ListView (captured direct view URL vs ViewEdit.aspx fallback vs missing GUID -> null)
        Dependency viewDirect = Dependency.Create(
            SampleListKey.Child("view", SampleViewId.ToString("D")),
            DependencyTypes.ListView, "", Origin.Site, SampleListKey,
            SampleViewId.ToString("D"), "By Author", ReadState.Complete, null, null, null,
            Where(location: "Tasks", item: "By Author"),
            viewUrl: "/sites/marketing/Lists/Tasks/By Author.aspx");
        Assert.IsType<ListViewDependency>(viewDirect);
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/Lists/Tasks/By%20Author.aspx", viewDirect.Url);

        Dependency viewFallback = Dependency.Create(
            SampleListKey.Child("view", SampleViewId.ToString("D")),
            DependencyTypes.ListView, "", Origin.Site, SampleListKey,
            SampleViewId.ToString("D"), "All Tasks", ReadState.Complete, null, null, null,
            Where(webUrl: "/news", location: "Tasks", item: "All Tasks"));
        Assert.Equal(
            $"https://contoso.sharepoint.com/sites/marketing/news/_layouts/15/ViewEdit.aspx?List=%7B{SampleListId:D}%7D&View=%7B{SampleViewId:D}%7D",
            viewFallback.Url);

        Dependency viewUnresolvable = Dependency.Create(
            SampleListKey.Child("view", "not-a-guid"),
            DependencyTypes.ListView, "", Origin.Site, SampleListKey,
            "not-a-guid", "Bad View", ReadState.Complete, null, null, null,
            Where());
        Assert.Null(viewUnresolvable.Url);

        // 11. ContentType (list-scoped vs web/site-scoped)
        Dependency listCtype = Dependency.Create(
            SampleListKey.Child("ctype", "0x0108"),
            DependencyTypes.ContentType, "", Origin.Site, SampleListKey,
            "0x0108", "Task", ReadState.Complete, null, null, null,
            Where(location: "Tasks", item: "Task"));
        Assert.IsType<ContentTypeDependency>(listCtype);
        Assert.Equal(
            $"https://contoso.sharepoint.com/sites/marketing/_layouts/15/ManageContentType.aspx?ctype=0x0108&List=%7B{SampleListId:D}%7D",
            listCtype.Url);

        Dependency webCtype = Dependency.Create(
            SampleWebKey.Child("ctype", "0x010108"),
            DependencyTypes.ContentType, "", Origin.Site, SampleWebKey,
            "0x010108", "Wiki Page", ReadState.Complete, null, null, null,
            Where(webUrl: "/news"));
        Assert.Equal(
            "https://contoso.sharepoint.com/sites/marketing/news/_layouts/15/ManageContentType.aspx?ctype=0x010108",
            webCtype.Url);

        // 12. Column (list-scoped vs web-scoped fallback)
        Dependency listCol = Dependency.Create(
            SampleListKey.Child("column", "My Field+1"),
            DependencyTypes.Column, "Text", Origin.Site, SampleListKey,
            "My Field+1", "My Field", ReadState.Complete, null, null, null,
            Where(location: "Tasks", item: "My Field"));
        Assert.IsType<ColumnDependency>(listCol);
        Assert.Equal(
            $"https://contoso.sharepoint.com/sites/marketing/_layouts/15/FldEdit.aspx?List=%7B{SampleListId:D}%7D&Field=My%20Field%2B1",
            listCol.Url);

        Dependency webCol = Dependency.Create(
            SampleWebKey.Child("column", "Orphan"),
            DependencyTypes.Column, "", Origin.Site, SampleWebKey,
            "Orphan", "Orphan", ReadState.Missing, null, null, null,
            Where(webUrl: "/news"));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/news/_layouts/15/mngfield.aspx", webCol.Url);
    }

    [Fact]
    public void Settings_navigation_features_actions_parts_and_code_types_follow_contract()
    {
        // 13. Feature (site-scoped vs web-scoped)
        Dependency siteFeature = Dependency.Create(
            SampleSiteKey.Child("feature", "cccccccc-0000-4000-8000-000000000002"),
            DependencyTypes.Feature, "Site collection", Origin.Site, SampleSiteKey,
            "cccccccc-0000-4000-8000-000000000002", "Publishing", ReadState.Complete, null, null, null,
            Where(webUrl: WhereItLives.NotApplicable, location: WhereItLives.Features));
        Assert.IsType<FeatureDependency>(siteFeature);
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/_layouts/15/ManageFeatures.aspx?Scope=Site", siteFeature.Url);

        Dependency webFeature = Dependency.Create(
            SampleWebKey.Child("feature", "cccccccc-0000-4000-8000-000000000001"),
            DependencyTypes.Feature, "Web", Origin.Site, SampleWebKey,
            "cccccccc-0000-4000-8000-000000000001", "Wiki", ReadState.Complete, null, null, null,
            Where(webUrl: "/news", location: WhereItLives.Features));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/news/_layouts/15/ManageFeatures.aspx", webFeature.Url);

        // 14. WebSetting (MasterUrl/CustomMasterUrl case-insensitive vs other settings)
        Dependency masterSetting = Dependency.Create(
            SampleWebKey.Child("setting", "masterurl"),
            DependencyTypes.WebSetting, "MasterUrl", Origin.Site, SampleWebKey,
            "masterurl", "MasterUrl", ReadState.Complete, null, null, null,
            Where(webUrl: "/news", location: WhereItLives.WebSettings));
        Assert.IsType<WebSettingDependency>(masterSetting);
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/news/_layouts/15/ChangeSiteMasterPage.aspx", masterSetting.Url);

        Dependency customMasterSetting = Dependency.Create(
            SampleWebKey.Child("setting", "CustomMasterUrl"),
            DependencyTypes.WebSetting, "CustomMasterUrl", Origin.Site, SampleWebKey,
            "CustomMasterUrl", "CustomMasterUrl", ReadState.Complete, null, null, null,
            Where(location: WhereItLives.WebSettings));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/_layouts/15/ChangeSiteMasterPage.aspx", customMasterSetting.Url);

        Dependency cssSetting = Dependency.Create(
            SampleWebKey.Child("setting", "AlternateCssUrl"),
            DependencyTypes.WebSetting, "AlternateCssUrl", Origin.Site, SampleWebKey,
            "AlternateCssUrl", "AlternateCssUrl", ReadState.Complete, null, null, null,
            Where(location: WhereItLives.WebSettings));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/_layouts/15/settings.aspx", cssSetting.Url);

        // 15. NavigationMenu (Top, QuickLaunch, other)
        Dependency topNav = Dependency.Create(
            SampleWebKey.Child("navigation", "TopNavigationMenu"),
            DependencyTypes.NavigationMenu, "", Origin.Site, SampleWebKey,
            "TopNavigationMenu", "TopNavigationMenu", ReadState.Complete, null, null, null,
            Where(location: WhereItLives.Navigation));
        Assert.IsType<NavigationMenuDependency>(topNav);
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/_layouts/15/topnav.aspx", topNav.Url);

        Dependency quickLaunch = Dependency.Create(
            SampleWebKey.Child("navigation", "V4QuickLaunchMenu"),
            DependencyTypes.NavigationMenu, "", Origin.Site, SampleWebKey,
            "V4QuickLaunchMenu", "V4QuickLaunchMenu", ReadState.Complete, null, null, null,
            Where(webUrl: "/news", location: WhereItLives.Navigation));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/news/_layouts/15/quiklnch.aspx", quickLaunch.Url);

        Dependency otherNav = Dependency.Create(
            SampleWebKey.Child("navigation", "GlobalNav"),
            DependencyTypes.NavigationMenu, "", Origin.Site, SampleWebKey,
            "GlobalNav", "GlobalNav", ReadState.Complete, null, null, null,
            Where(location: WhereItLives.Navigation));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/_layouts/15/AreaNavigationSettings.aspx", otherNav.Url);

        // 16. CustomAction (list, site, web)
        Dependency listAction = Dependency.Create(
            SampleListKey.Child("action", "dddddddd-0000-4000-8000-000000000003"),
            DependencyTypes.CustomAction, "EditControlBlock", Origin.Site, SampleListKey,
            "dddddddd-0000-4000-8000-000000000003", "Export", ReadState.Complete, null, null, null,
            Where(location: "Tasks"));
        Assert.IsType<CustomActionDependency>(listAction);
        Assert.Equal(
            $"https://contoso.sharepoint.com/sites/marketing/_layouts/15/listedit.aspx?List=%7B{SampleListId:D}%7D",
            listAction.Url);

        Dependency siteAction = Dependency.Create(
            SampleSiteKey.Child("action", "dddddddd-0000-4000-8000-000000000002"),
            DependencyTypes.CustomAction, "ScriptLink", Origin.Site, SampleSiteKey,
            "dddddddd-0000-4000-8000-000000000002", "Banner", ReadState.Complete, null, null, null,
            Where(webUrl: WhereItLives.NotApplicable, location: WhereItLives.CustomActions));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/_layouts/15/settings.aspx", siteAction.Url);

        Dependency webAction = Dependency.Create(
            SampleWebKey.Child("action", "dddddddd-0000-4000-8000-000000000001"),
            DependencyTypes.CustomAction, "ScriptLink", Origin.Site, SampleWebKey,
            "dddddddd-0000-4000-8000-000000000001", "Analytics", ReadState.Complete, null, null, null,
            Where(webUrl: "/news", location: WhereItLives.CustomActions));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/news/_layouts/15/settings.aspx", webAction.Url);

        // 17. WebPartZone (hosted file URL + key prefix fallback when SiteUrl=–)
        DependencyKey layoutKey = DependencyKey.File("contoso.sharepoint.com", "/sites/other/_catalogs/masterpage/Article Left.aspx");
        Dependency zone = Dependency.Create(
            layoutKey.Child("zone", "TopZone"),
            DependencyTypes.WebPartZone, "", Origin.Site, layoutKey,
            "TopZone", "TopZone", ReadState.Complete, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable, item: WhereItLives.NotApplicable, part: "TopZone"));
        Assert.IsType<WebPartZoneDependency>(zone);
        Assert.Equal("https://contoso.sharepoint.com/sites/other/_catalogs/masterpage/article%20left.aspx", zone.Url);

        // 18. WebPart (hosted file URL + key prefix fallback)
        DependencyKey pageKey = DependencyKey.File("contoso.sharepoint.com", "/sites/marketing/SitePages/Dashboard Page.aspx");
        Dependency webPart = Dependency.Create(
            pageKey.Child("webpart", "aaaaaaaa-0000-4000-8000-000000000011"),
            DependencyTypes.WebPart, "XsltListViewWebPart", Origin.Page, pageKey,
            "aaaaaaaa-0000-4000-8000-000000000011", "Tasks", ReadState.Complete, null, null, null,
            Where(item: "/sites/marketing/SitePages/Dashboard Page.aspx", part: "Tasks"));
        Assert.IsType<WebPartDependency>(webPart);
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/SitePages/Dashboard%20Page.aspx", webPart.Url);

        // 19. HtmlContent (both direct page child and nested inside webpart with SiteUrl=– key fallback!)
        Dependency htmlDirect = Dependency.Create(
            pageKey.Child("html", "WikiField"),
            DependencyTypes.HtmlContent, "Page body", Origin.Page, pageKey,
            "WikiField", "WikiField", ReadState.Complete, null, null, null,
            Where(item: "/sites/marketing/SitePages/Dashboard Page.aspx", part: "WikiField"));
        Assert.IsType<HtmlContentDependency>(htmlDirect);
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/SitePages/Dashboard%20Page.aspx", htmlDirect.Url);

        DependencyKey nestedHtmlKey = pageKey.Child("webpart", "aaaaaaaa-0000-4000-8000-000000000012").Child("html", "Content");
        Dependency htmlNestedFallback = Dependency.Create(
            nestedHtmlKey,
            DependencyTypes.HtmlContent, "ContentEditorWebPart", Origin.Page,
            pageKey.Child("webpart", "aaaaaaaa-0000-4000-8000-000000000012"),
            "Content", "Content", ReadState.Complete, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable, item: WhereItLives.NotApplicable, part: "Intro"));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/sitepages/dashboard%20page.aspx", htmlNestedFallback.Url);

        // 20. PageHandler -> always null
        Dependency handler = Dependency.Create(
            DependencyKey.Handler("Microsoft.SharePoint.WebPartPages.WikiEditPage"),
            DependencyTypes.PageHandler, "WikiEditPage", Origin.SharePoint, null,
            "Microsoft.SharePoint.WebPartPages.WikiEditPage", "Microsoft.SharePoint.WebPartPages.WikiEditPage",
            ReadState.NotRequested, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable, location: WhereItLives.SharePoint));
        Assert.IsType<PageHandlerDependency>(handler);
        Assert.Null(handler.Url);

        // 21. Assembly -> always null
        Dependency assembly = Dependency.Create(
            DependencyKey.Assembly("Microsoft.SharePoint"),
            DependencyTypes.Assembly, "", Origin.SharePoint, null,
            "Microsoft.SharePoint", "Microsoft.SharePoint",
            ReadState.NotRequested, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable, location: WhereItLives.SharePoint));
        Assert.IsType<AssemblyDependency>(assembly);
        Assert.Null(assembly.Url);
    }

    [Fact]
    public void Never_produces_dash_host_url_when_site_url_is_missing_or_not_applicable()
    {
        foreach (DependencyTypeEntry entry in DependencyTypeTable.All)
        {
            foreach (string badSite in new[] { "", " ", WhereItLives.NotApplicable, "http://–/sites/a" })
            {
                Dependency dep = Dependency.Create(
                    new DependencyKey("web:11111111-1111-4111-8111-111111111111:22222222-2222-4222-8222-222222222222"),
                    entry.Type,
                    "",
                    Origin.Site,
                    SampleWebKey,
                    "SomeItem",
                    "SomeItem",
                    ReadState.Complete,
                    null,
                    null,
                    null,
                    new WhereItLives(badSite, "/news", "Loc", "Item", WhereItLives.NotApplicable).Filled());

                Assert.Null(dep.Url);
            }
        }
    }

    [Fact]
    public async Task Walk_captures_list_view_server_relative_url_and_tables_match_report_rows()
    {
        Guid viewWithDirectProp = new("bbbbbbbb-0000-4000-8000-000000000011");
        Guid viewWithBagProp = new("bbbbbbbb-0000-4000-8000-000000000012");
        Guid viewWithoutUrl = new("bbbbbbbb-0000-4000-8000-000000000013");

        PageDependencyFixture site = SiteDependencyTests.Site();
        site.List(
            SiteDependencyTests.TasksList,
            "Tasks",
            views:
            [
                new ListViewRead(
                    viewWithDirectProp,
                    "Open Tasks",
                    Fields(("JSLink", "~site/SiteAssets/tasks-view.js")),
                    ServerRelativeUrl: SitePath + "/Lists/Tasks/Open Tasks.aspx"),
                new ListViewRead(
                    viewWithBagProp,
                    "My Tasks",
                    Fields(("ServerRelativeUrl", SitePath + "/Lists/Tasks/My Tasks.aspx"))),
                new ListViewRead(
                    viewWithoutUrl,
                    "Legacy View",
                    Fields())
            ]);

        DependencyGraph graph = await site.WalkAsync(SiteDependencyTests.HomePage, SiteDependencyTests.DashboardPage);
        DependencyKey tasksKey = DependencyKey.List(SiteId, WebId, SiteDependencyTests.TasksList);

        Assert.Equal(
            "https://contoso.sharepoint.com/sites/marketing/Lists/Tasks/Open%20Tasks.aspx",
            graph.Get(tasksKey.Child("view", viewWithDirectProp.ToString("D"))).Url);
        Assert.Equal(
            "https://contoso.sharepoint.com/sites/marketing/Lists/Tasks/My%20Tasks.aspx",
            graph.Get(tasksKey.Child("view", viewWithBagProp.ToString("D"))).Url);
        Assert.Equal(
            $"https://contoso.sharepoint.com/sites/marketing/_layouts/15/ViewEdit.aspx?List=%7B{SiteDependencyTests.TasksList:D}%7D&View=%7B{viewWithoutUrl:D}%7D",
            graph.Get(tasksKey.Child("view", viewWithoutUrl.ToString("D"))).Url);

        // DependencyTables.From and DependencyReportRows.From must produce identical DependencyRow sequences including Url.
        Guid scanId = Guid.NewGuid();
        DependencyRunFacts run = new(
            Guid.NewGuid(),
            PageAnalysisModule.InputVersion,
            PageAnalysisModule.RuleVersion,
            "1.17.1",
            new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc));

        DependencyTableSet tableSet = DependencyTables.From(scanId, graph, run);
        IReadOnlyList<DependencyRow> streamed = DependencyReportRows.Read<DependencyRow>(
            DependencyReportRows.From(scanId, graph, run),
            DependencyTables.DependenciesFile);

        Assert.Equal(tableSet.Dependencies, streamed);
        Assert.Contains(streamed, row => row.Url == "https://contoso.sharepoint.com/sites/marketing/Lists/Tasks/Open%20Tasks.aspx");
    }

    [Fact]
    public async Task External_master_page_page_layout_and_user_control_preserve_clickable_urls()
    {
        const string extMaster = "https://cdn.fabrikam.example/themes/brand.master";
        const string extLayout = "https://cdn.fabrikam.example/layouts/article.aspx";
        const string extControl = "https://cdn.fabrikam.example/controls/nav.ascx";

        // Direct model checks across MasterPage, PageLayout, and UserControl with Origin.External
        Dependency directMaster = Dependency.Create(
            DependencyKey.External(extMaster), DependencyTypes.MasterPage, "", Origin.External, null,
            extMaster, "brand.master", ReadState.NotRequested, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable, location: WhereItLives.OtherHosts));
        Assert.Equal(extMaster, directMaster.Url);

        Dependency directLayout = Dependency.Create(
            DependencyKey.External(extLayout), DependencyTypes.PageLayout, "", Origin.External, null,
            extLayout, "article.aspx", ReadState.NotRequested, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable, location: WhereItLives.OtherHosts));
        Assert.Equal(extLayout, directLayout.Url);

        Dependency directControl = Dependency.Create(
            DependencyKey.External(extControl), DependencyTypes.UserControl, "", Origin.External, null,
            extControl, "nav.ascx", ReadState.NotRequested, null, null, null,
            Where(siteUrl: WhereItLives.NotApplicable, webUrl: WhereItLives.NotApplicable, location: WhereItLives.OtherHosts));
        Assert.Equal(extControl, directControl.Url);

        // End-to-end walk where a listed page references an external master page, publishing layout, and user control
        string pagePath = SitePath + "/SitePages/ExternalRefs.aspx";
        PageDependencyFixture site = new();
        site.Page(
            pagePath,
            $"<%@ Page MasterPageFile=\"{extMaster}\" %>\n" +
            $"<%@ Register TagPrefix=\"ext\" TagName=\"Nav\" Src=\"{extControl}\" %>",
            fields: Fields(("PublishingPageLayout", extLayout)),
            pageType: "PublishingPage");

        DependencyGraph graph = await site.WalkAsync(pagePath);

        Dependency walkedMaster = graph.Get(DependencyKey.External(extMaster));
        Assert.IsType<MasterPageDependency>(walkedMaster);
        Assert.Equal(Origin.External, walkedMaster.Origin);
        Assert.Equal(extMaster, walkedMaster.Url);

        Dependency walkedLayout = graph.Get(DependencyKey.External(extLayout));
        Assert.IsType<PageLayoutDependency>(walkedLayout);
        Assert.Equal(Origin.External, walkedLayout.Origin);
        Assert.Equal(extLayout, walkedLayout.Url);

        Dependency walkedControl = graph.Get(DependencyKey.External(extControl));
        Assert.IsType<UserControlDependency>(walkedControl);
        Assert.Equal(Origin.External, walkedControl.Origin);
        Assert.Equal(extControl, walkedControl.Url);
    }

    [Fact]
    public async Task List_urls_do_not_double_escape_encoded_missing_references_and_preserve_literal_percent_folders()
    {
        Guid literalPercentListId = new("44444444-4444-4444-8444-444444444455");
        Guid sharedDocsListId = new("44444444-4444-4444-8444-444444444466");
        string literalPercentPath = SitePath + "/Lists/Lit%20Folder";
        string sharedDocsPath = SitePath + "/Shared Documents";
        string missingEncodedRef = "/sites/news/Shared%20Documents";
        string rootLevelEncodedRef = "/Shared%20Documents";
        string absoluteListRef = "https://contoso.sharepoint.com/sites/archive/Lists/Quarterly%20Reports";
        string absoluteRawSpaceAndPercentRef = "https://contoso.sharepoint.com/sites/archive/Lists/100% Real Reports";
        string expectedAbsoluteEscaped = "https://contoso.sharepoint.com/sites/archive/Lists/100%25%20Real%20Reports";

        // 1. Direct + legacy backfill checks
        DependencyKey missingNamedKey = DependencyKey.NamedList(SampleSiteId, SampleWebId, missingEncodedRef);
        Dependency missingNamedList = Dependency.Create(
            missingNamedKey, DependencyTypes.ListOrLibrary, "", Origin.Site, SampleWebKey,
            missingEncodedRef, "Shared%20Documents", ReadState.Missing, null, null, null,
            Where(location: missingEncodedRef));
        Assert.Equal("https://contoso.sharepoint.com/sites/news/Shared%20Documents", missingNamedList.Url);

        DependencyRow legacyNamedRow = new(
            Guid.NewGuid(), missingNamedKey.Value, DependencyGroups.ListsAndViews, DependencyTypes.ListOrLibrary, "",
            Origin.Site, SampleWebKey.Value, missingEncodedRef, "Shared%20Documents", ReadState.Missing,
            null, null, null, SiteUrl, "/", missingEncodedRef, WhereItLives.NotApplicable, WhereItLives.NotApplicable);
        Assert.Equal("https://contoso.sharepoint.com/sites/news/Shared%20Documents", Dependency.ResolveUrlForRow(legacyNamedRow));

        DependencyKey absNamedKey = DependencyKey.NamedList(SampleSiteId, SampleWebId, absoluteListRef);
        DependencyRow legacyAbsListRow = new(
            Guid.NewGuid(), absNamedKey.Value, DependencyGroups.ListsAndViews, DependencyTypes.ListOrLibrary, "",
            Origin.Site, SampleWebKey.Value, absoluteListRef, absoluteListRef, ReadState.Missing,
            null, null, null, SiteUrl, "/", absoluteListRef, WhereItLives.NotApplicable, WhereItLives.NotApplicable);
        Assert.Equal(absoluteListRef, Dependency.ResolveUrlForRow(legacyAbsListRow));

        DependencyKey absRawKey = DependencyKey.NamedList(SampleSiteId, SampleWebId, absoluteRawSpaceAndPercentRef);
        DependencyRow legacyAbsRawRow = new(
            Guid.NewGuid(), absRawKey.Value, DependencyGroups.ListsAndViews, DependencyTypes.ListOrLibrary, "",
            Origin.Site, SampleWebKey.Value, absoluteRawSpaceAndPercentRef, absoluteRawSpaceAndPercentRef, ReadState.Missing,
            null, null, null, SiteUrl, "/", absoluteRawSpaceAndPercentRef, WhereItLives.NotApplicable, WhereItLives.NotApplicable);
        Assert.Equal(expectedAbsoluteEscaped, Dependency.ResolveUrlForRow(legacyAbsRawRow));

        Dependency literalPercentList = Dependency.Create(
            DependencyKey.List(SampleSiteId, SampleWebId, literalPercentListId),
            DependencyTypes.ListOrLibrary, "100", Origin.Site, SampleWebKey,
            literalPercentPath, "Lit%20Folder", ReadState.Complete, null, null, null,
            Where(location: "Lit%20Folder"));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/Lists/Lit%2520Folder", literalPercentList.Url);

        // 2. End-to-end walk covering all three cases simultaneously
        string pagePath = SitePath + "/SitePages/ListEscaping.aspx";
        PageDependencyFixture site = new();
        site.Web(lists:
        [
            new ListEntry(LibraryId, "Site Pages", SitePath + "/SitePages"),
            new ListEntry(literalPercentListId, "Lit%20Folder", literalPercentPath),
            new ListEntry(sharedDocsListId, "Shared Documents", sharedDocsPath)
        ]);
        site.Source.Answer(
            DependencyKey.List(SiteId, WebId, literalPercentListId),
            ReadAs.ListSchema,
            DependencyContents.ListSchema(new ListSchemaRead(
                Scope.SiteUrl, Scope.WebUrl, "Lit%20Folder", literalPercentPath, "100",
                Array.Empty<ColumnEntry>(), Array.Empty<ContentTypeRead>(), Array.Empty<ListViewRead>(), Array.Empty<CustomActionRead>())));
        site.Source.Answer(
            DependencyKey.List(SiteId, WebId, sharedDocsListId),
            ReadAs.ListSchema,
            DependencyContents.ListSchema(new ListSchemaRead(
                Scope.SiteUrl, Scope.WebUrl, "Shared Documents", sharedDocsPath, "101",
                Array.Empty<ColumnEntry>(), Array.Empty<ContentTypeRead>(), Array.Empty<ListViewRead>(), Array.Empty<CustomActionRead>())));
        site.Page(
            pagePath,
            "",
            webParts:
            [
                WebPart(new Guid("aaaaaaaa-0000-4000-8000-000000000021"), "XsltListViewWebPart", "MissingEncoded", ("ListName", missingEncodedRef)),
                WebPart(new Guid("aaaaaaaa-0000-4000-8000-000000000022"), "XsltListViewWebPart", "LiteralPercent", ("ListId", literalPercentListId.ToString("B"))),
                WebPart(new Guid("aaaaaaaa-0000-4000-8000-000000000023"), "XsltListViewWebPart", "ExistingEncoded", ("ListName", "Shared%20Documents")),
                WebPart(new Guid("aaaaaaaa-0000-4000-8000-000000000024"), "XsltListViewWebPart", "AbsoluteMissing", ("ListName", absoluteListRef)),
                WebPart(new Guid("aaaaaaaa-0000-4000-8000-000000000025"), "XsltListViewWebPart", "RootLevelEncoded", ("ListName", rootLevelEncodedRef)),
                WebPart(new Guid("aaaaaaaa-0000-4000-8000-000000000026"), "XsltListViewWebPart", "AbsoluteRawEscaped", ("ListName", absoluteRawSpaceAndPercentRef))
            ],
            pageType: "WebPartPage");

        DependencyGraph graph = await site.WalkAsync(pagePath);

        Dependency walkedMissing = graph.Get(DependencyKey.NamedList(SiteId, WebId, missingEncodedRef));
        Assert.Equal("https://contoso.sharepoint.com/sites/news/Shared%20Documents", walkedMissing.Url);

        Dependency walkedLiteral = graph.Get(DependencyKey.List(SiteId, WebId, literalPercentListId));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/Lists/Lit%2520Folder", walkedLiteral.Url);

        Dependency walkedExisting = graph.Get(DependencyKey.List(SiteId, WebId, sharedDocsListId));
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/Shared%20Documents", walkedExisting.Url);

        Dependency walkedAbsolute = graph.Get(DependencyKey.NamedList(SiteId, WebId, absoluteListRef));
        Assert.Equal(absoluteListRef, walkedAbsolute.Url);

        // Server-relative /Shared%20Documents must NOT resolve to /sites/marketing/Shared Documents!
        Dependency walkedRootLevel = graph.Get(DependencyKey.NamedList(SiteId, WebId, rootLevelEncodedRef));
        Assert.Equal(ReadState.Missing, walkedRootLevel.ReadState);
        Assert.Equal("https://contoso.sharepoint.com/Shared%20Documents", walkedRootLevel.Url);

        Dependency walkedAbsoluteRaw = graph.Get(DependencyKey.NamedList(SiteId, WebId, absoluteRawSpaceAndPercentRef));
        Assert.Equal(expectedAbsoluteEscaped, walkedAbsoluteRaw.Url);
    }

    [Fact]
    public async Task Encoded_list_path_resolves_to_space_library_not_literal_percent_sibling()
    {
        Guid priceSpaceId = new("44444444-4444-4444-8444-444444444471");
        Guid priceLiteralPercentId = new("44444444-4444-4444-8444-444444444472");
        string priceSpaceUrl = SitePath + "/Lists/Price List";
        string priceLiteralUrl = SitePath + "/Lists/Price%20List";

        string pagePath = SitePath + "/SitePages/PriceCollision.aspx";
        PageDependencyFixture site = new();
        site.Web(lists:
        [
            new ListEntry(LibraryId, "Site Pages", SitePath + "/SitePages"),
            new ListEntry(priceLiteralPercentId, "Price Literal Percent", priceLiteralUrl),
            new ListEntry(priceSpaceId, "Price List", priceSpaceUrl)
        ]);
        site.Source.Answer(
            DependencyKey.List(SiteId, WebId, priceSpaceId),
            ReadAs.ListSchema,
            DependencyContents.ListSchema(new ListSchemaRead(
                Scope.SiteUrl, Scope.WebUrl, "Price List", priceSpaceUrl, "100",
                Array.Empty<ColumnEntry>(), Array.Empty<ContentTypeRead>(), Array.Empty<ListViewRead>(), Array.Empty<CustomActionRead>())));
        site.Source.Answer(
            DependencyKey.List(SiteId, WebId, priceLiteralPercentId),
            ReadAs.ListSchema,
            DependencyContents.ListSchema(new ListSchemaRead(
                Scope.SiteUrl, Scope.WebUrl, "Price Literal Percent", priceLiteralUrl, "100",
                Array.Empty<ColumnEntry>(), Array.Empty<ContentTypeRead>(), Array.Empty<ListViewRead>(), Array.Empty<CustomActionRead>())));

        Guid wpEncodedSpace = new("aaaaaaaa-0000-4000-8000-000000000031");
        Guid wpEncodedLiteral = new("aaaaaaaa-0000-4000-8000-000000000032");
        site.Page(
            pagePath,
            "",
            webParts:
            [
                WebPart(wpEncodedSpace, "XsltListViewWebPart", "SpaceRef", ("ListName", SitePath + "/Lists/Price%20List")),
                WebPart(wpEncodedLiteral, "XsltListViewWebPart", "PercentRef", ("ListName", SitePath + "/Lists/Price%2520List"))
            ],
            pageType: "WebPartPage");

        DependencyGraph graph = await site.WalkAsync(pagePath);

        DependencyKey wpSpaceKey = Key(pagePath).Child("webpart", wpEncodedSpace.ToString("D"));
        DependencyKey wpLiteralKey = Key(pagePath).Child("webpart", wpEncodedLiteral.ToString("D"));
        DependencyKey spaceKey = DependencyKey.List(SiteId, WebId, priceSpaceId);
        DependencyKey literalKey = DependencyKey.List(SiteId, WebId, priceLiteralPercentId);

        Assert.Contains(graph.References, r => r.FromKey == wpSpaceKey && r.ToKey == spaceKey);
        Assert.Contains(graph.References, r => r.FromKey == wpLiteralKey && r.ToKey == literalKey);
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/Lists/Price%20List", graph.Get(spaceKey).Url);
        Assert.Equal("https://contoso.sharepoint.com/sites/marketing/Lists/Price%2520List", graph.Get(literalKey).Url);
    }

    [Fact]
    public async Task Unread_listed_page_preserves_original_scheme_and_port_while_legacy_rows_keep_file_key_fallback()
    {
        const string unreadUrl = "http://intranet.example:8080/sites/news/Home.aspx";
        const string unreadEncodedUrl = "http://intranet.example:8080/sites/news/My%20Page%20%231.aspx?view=1#top";

        // Empty source: neither listed page can be read (ReadState.Missing, SiteUrl = "–")
        DependencyGraph graph = await new DependencyWalk(new InMemoryDependencySource())
            .RunAsync([unreadUrl, unreadEncodedUrl], CancellationToken.None);

        Dependency unreadPage = graph.Get(DependencyKey.File("intranet.example", "/sites/news/Home.aspx"));
        Assert.IsType<PageDependencyNode>(unreadPage);
        Assert.Equal(ReadState.Missing, unreadPage.ReadState);
        Assert.Equal(WhereItLives.NotApplicable, unreadPage.WhereItLives.SiteUrl);
        Assert.Equal(unreadUrl, unreadPage.Url);

        Dependency unreadEncoded = graph.Get(DependencyKey.File("intranet.example", "/sites/news/My Page #1.aspx"));
        Assert.Equal("http://intranet.example:8080/sites/news/My%20Page%20%231.aspx", unreadEncoded.Url);

        // Fresh export carries the preserved scheme + port into classicdependencies.csv
        DependencyRunFacts run = new(
            Guid.NewGuid(),
            PageAnalysisModule.InputVersion,
            PageAnalysisModule.RuleVersion,
            "1.17.1",
            new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc));
        DependencyTableSet tables = DependencyTables.From(Guid.NewGuid(), graph, run);
        DependencyRow exportedRow = Assert.Single(tables.Dependencies, d => d.DependencyKey == unreadPage.Key.Value);
        Assert.Equal(unreadUrl, exportedRow.Url);

        // Legacy v1 rows without ListedUrl continue to fall back cleanly to https://<host><escapedPath>
        DependencyRow legacyRow = exportedRow with { Url = "" };
        Assert.Equal("https://intranet.example/sites/news/Home.aspx", Dependency.ResolveUrlForRow(legacyRow));
    }
}
