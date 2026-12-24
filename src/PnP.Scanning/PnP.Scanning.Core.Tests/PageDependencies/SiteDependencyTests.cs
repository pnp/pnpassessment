#nullable enable
using System.Text.Json;
using PnP.Scanning.Core.PageDependencies;
using Xunit;
using static PnP.Scanning.Core.Tests.PageDependencies.PageDependencyFixture;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>
/// Proves the walk on synthetic sites for the groups Columns, Lists and views, Web settings and navigation, Features
/// and Custom actions: what the web, site collection and list reads hold, and how it reaches the listed pages.
/// </summary>
public sealed class SiteDependencyTests
{
    internal const string HomePage = SitePath + "/SitePages/Home.aspx";
    internal const string DashboardPage = SitePath + "/SitePages/Dashboard.aspx";
    internal static readonly Guid TasksList = new("44444444-4444-4444-8444-444444444444");
    internal static readonly Guid TasksView = new("bbbbbbbb-0000-4000-8000-000000000001");
    internal static readonly Guid TasksPart = new("aaaaaaaa-0000-4000-8000-000000000011");
    internal static readonly Guid ArchivePart = new("aaaaaaaa-0000-4000-8000-000000000012");
    internal static readonly Guid WebFeature = new("cccccccc-0000-4000-8000-000000000001");
    internal static readonly Guid SiteFeature = new("cccccccc-0000-4000-8000-000000000002");
    internal static readonly Guid WebAction = new("dddddddd-0000-4000-8000-000000000001");
    internal static readonly Guid SiteAction = new("dddddddd-0000-4000-8000-000000000002");
    internal static readonly Guid ListAction = new("dddddddd-0000-4000-8000-000000000003");
    internal static readonly Guid StatusColumn = new("eeeeeeee-0000-4000-8000-000000000001");
    private static readonly DependencyKey TasksKey = DependencyKey.List(SiteId, WebId, TasksList);

    /// <summary>Web settings are dependencies of the web, and name its master pages, style sheet and logo.</summary>
    [Fact]
    public async Task Web_settings_name_master_pages_and_files()
    {
        DependencyGraph graph = await Site().WalkAsync(HomePage, DashboardPage);

        DependencyKey masterUrl = Scope.WebKey.Child("setting", "MasterUrl");
        Dependency setting = graph.Get(masterUrl);
        Assert.Equal(
            (DependencyTypes.WebSetting, DependencyGroups.WebSettingsAndNavigation, "MasterUrl", Origin.Site),
            (setting.Type, setting.Group, setting.TypeDetail, setting.Origin));
        Assert.Equal(
            (Scope.SiteUrl, "/", WhereItLives.WebSettings, "MasterUrl", WhereItLives.NotApplicable),
            (setting.WhereItLives.SiteUrl, setting.WhereItLives.WebUrl, setting.WhereItLives.Location, setting.WhereItLives.Item, setting.WhereItLives.Part));
        Assert.Equal((Scope.WebKey, FoundInValues.WebSetting), (Assert.Single(graph.To(masterUrl)).FromKey, Assert.Single(graph.To(masterUrl)).FoundIn));

        // The home page names its master page itself; the dashboard reaches it only through the web's setting.
        DependencyKey master = Key(Gallery + "/seattle.master");
        Reference fromSetting = Assert.Single(graph.To(master), reference => reference.FromKey == masterUrl);
        Assert.Equal((FoundInValues.WebSetting, "MasterUrl"), (fromSetting.FoundIn, fromSetting.Attribute));
        Assert.Equal((1, "Master page"), (graph.Reached(HomePage)[master].Depth, graph.Reached(HomePage)[master].AppliesThrough));
        Assert.Equal((3, "Web"), (graph.Reached(DashboardPage)[master].Depth, graph.Reached(DashboardPage)[master].AppliesThrough));

        Dependency css = graph.File(SitePath + "/Style Library/alt.css");
        Assert.Equal(("Style sheet", "Style Library", "/"), (css.TypeDetail, css.WhereItLives.Location, css.WhereItLives.WebUrl));
        Assert.Equal((3, "Web"), (graph.Reached(HomePage)[css.Key].Depth, graph.Reached(HomePage)[css.Key].AppliesThrough));
        Assert.Equal(ReadState.Missing, graph.File(Gallery + "/brand.master").ReadState);

        Dependency menu = graph.Get(Scope.WebKey.Child("navigation", "QuickLaunchMenu"));
        Assert.Equal((DependencyGroups.WebSettingsAndNavigation, WhereItLives.Navigation), (menu.Group, menu.WhereItLives.Location));
    }

    /// <summary>Features of the web and of the site collection are dependencies of each, reached through it.</summary>
    [Fact]
    public async Task Features_of_the_web_and_the_site_collection()
    {
        DependencyGraph graph = await Site().WalkAsync(HomePage);
        IReadOnlyDictionary<DependencyKey, PageDependency> reached = graph.Reached(HomePage);

        Dependency web = graph.Get(Scope.WebKey.Child("feature", WebFeature.ToString("D")));
        Assert.Equal(
            (DependencyTypes.Feature, DependencyGroups.Features, "Web", "Wiki Page Home Page"),
            (web.Type, web.Group, web.TypeDetail, web.DisplayName));
        Assert.Equal(
            (Scope.SiteUrl, "/", WhereItLives.Features, "Wiki Page Home Page"),
            (web.WhereItLives.SiteUrl, web.WhereItLives.WebUrl, web.WhereItLives.Location, web.WhereItLives.Item));
        Assert.Equal((2, "Web"), (reached[web.Key].Depth, reached[web.Key].AppliesThrough));
        Assert.Equal(FoundInValues.WebSetting, Assert.Single(graph.To(web.Key)).FoundIn);

        Dependency site = graph.Get(Scope.SiteKey.Child("feature", SiteFeature.ToString("D")));
        Assert.Equal(("Site collection", WhereItLives.NotApplicable), (site.TypeDetail, site.WhereItLives.WebUrl));
        Assert.Equal((2, "Site collection"), (reached[site.Key].Depth, reached[site.Key].AppliesThrough));
    }

    /// <summary>
    /// Custom actions of the web, the site collection and a list are dependencies of each; what they name is reached
    /// through them, and a list's custom action only by the pages that show the list.
    /// </summary>
    [Fact]
    public async Task Custom_actions_of_the_web_site_collection_and_list()
    {
        DependencyGraph graph = await Site().WalkAsync(HomePage, DashboardPage);
        IReadOnlyDictionary<DependencyKey, PageDependency> home = graph.Reached(HomePage);
        IReadOnlyDictionary<DependencyKey, PageDependency> dashboard = graph.Reached(DashboardPage);

        Dependency web = graph.Get(Scope.WebKey.Child("action", WebAction.ToString("D")));
        Assert.Equal(
            (DependencyTypes.CustomAction, DependencyGroups.CustomActions, "ScriptLink", "Analytics", WhereItLives.CustomActions),
            (web.Type, web.Group, web.TypeDetail, web.DisplayName, web.WhereItLives.Location));
        Dependency script = graph.File(SitePath + "/Style Library/analytics.js");
        Reference scriptReference = Assert.Single(graph.To(script.Key));
        Assert.Equal(
            (web.Key, FoundInValues.CustomAction, "ScriptSrc", "~sitecollection/Style Library/analytics.js"),
            (scriptReference.FromKey, scriptReference.FoundIn, scriptReference.Attribute, scriptReference.ReferenceAsWritten));
        Assert.Equal((3, "Web"), (home[script.Key].Depth, home[script.Key].AppliesThrough));

        Dependency banner = graph.Get(DependencyKey.External("https://cdn.fabrikam-cdn.example/banner.js"));
        Assert.Equal((Origin.External, "Site collection"), (banner.Origin, home[banner.Key].AppliesThrough));

        DependencyKey listAction = TasksKey.Child("action", ListAction.ToString("D"));
        Dependency export = graph.Get(listAction);
        Assert.Equal(("Tasks", "Export", "EditControlBlock"), (export.WhereItLives.Location, export.WhereItLives.Item, export.TypeDetail));
        Assert.Equal(FoundInValues.ListSchema, Assert.Single(graph.To(listAction)).FoundIn);
        Assert.False(home.ContainsKey(listAction));
        Assert.Equal((3, "List or library"), (dashboard[listAction].Depth, dashboard[listAction].AppliesThrough));

        Dependency link = graph.File(SitePath + "/SitePages/Export.aspx");
        Assert.Equal((DependencyTypes.Link, ReadState.NotRequested), (link.Type, link.ReadState));
        Assert.DoesNotContain(graph.Dependencies, dependency => dependency.Key.Value.Contains("javascript", StringComparison.Ordinal));
    }

    /// <summary>A list's schema read gives its views and content types; what they name is reached through the list.</summary>
    [Fact]
    public async Task List_schema_gives_views_and_content_types()
    {
        DependencyGraph graph = await Site().WalkAsync(DashboardPage);
        IReadOnlyDictionary<DependencyKey, PageDependency> reached = graph.Reached(DashboardPage);

        Dependency list = graph.Get(TasksKey);
        Assert.Equal(("Tasks", "100", SitePath + "/Lists/Tasks"), (list.DisplayName, list.TypeDetail, list.Name));

        Dependency view = graph.Get(TasksKey.Child("view", TasksView.ToString("D")));
        Assert.Equal(
            (DependencyTypes.ListView, DependencyGroups.ListsAndViews, "All Tasks", "Tasks", "All Tasks"),
            (view.Type, view.Group, view.DisplayName, view.WhereItLives.Location, view.WhereItLives.Item));
        Dependency viewScript = graph.File(SitePath + "/SiteAssets/tasks-view.js");
        Reference viewReference = Assert.Single(graph.To(viewScript.Key));
        Assert.Equal((view.Key, FoundInValues.ListSchema, "JSLink"), (viewReference.FromKey, viewReference.FoundIn, viewReference.Attribute));
        Assert.Equal((4, "List or library"), (reached[viewScript.Key].Depth, reached[viewScript.Key].AppliesThrough));

        Dependency contentType = graph.Get(TasksKey.Child("ctype", "0x0108"));
        Assert.Equal((DependencyTypes.ContentType, "Task"), (contentType.Type, contentType.DisplayName));
        Assert.Equal(Origin.SharePoint, graph.Get(DependencyKey.SharePoint("_layouts/15/clienttemplates.js")).Origin);

        Dependency archive = graph.Get(DependencyKey.NamedList(SiteId, WebId, "Archive"));
        Assert.Equal((ReadState.Missing, "Archive"), (archive.ReadState, archive.WhereItLives.Location));
    }

    /// <summary>
    /// A column named by internal name or by id is one dependency; only the columns a reference names are
    /// dependencies, and only their scripts are reached.
    /// </summary>
    [Fact]
    public async Task Columns_are_named_by_name_or_id_and_only_named_columns_count()
    {
        DependencyGraph graph = await Site().WalkAsync(HomePage);

        DependencyKey status = LibraryKey.Child("column", "Status");
        Dependency column = graph.Get(status);
        Assert.Equal(
            (DependencyTypes.Column, DependencyGroups.Columns, "Choice", "Status", "Site Pages", "Status"),
            (column.Type, column.Group, column.TypeDetail, column.DisplayName, column.WhereItLives.Location, column.WhereItLives.Item));
        Assert.Equal(
            new[] { "Status", StatusColumn.ToString("B") },
            graph.To(status).Select(reference => reference.ReferenceAsWritten).OrderBy(value => value, StringComparer.Ordinal).ToArray());

        Dependency script = graph.File(SitePath + "/SiteAssets/status.js");
        Assert.Equal(FoundInValues.ListSchema, Assert.Single(graph.To(script.Key)).FoundIn);
        Assert.DoesNotContain(graph.Dependencies, dependency => dependency.Key == LibraryKey.Child("column", "Priority"));
        Assert.DoesNotContain(graph.Dependencies, dependency => dependency.Key == Key(SitePath + "/SiteAssets/priority.js"));
        Assert.Equal(ReadState.Missing, graph.Get(LibraryKey.Child("column", "Retired")).ReadState);
    }

    /// <summary>A page is stored in its library, web and site collection, and reaches each directly.</summary>
    [Fact]
    public async Task Pages_reach_where_they_are_stored_directly()
    {
        DependencyGraph graph = await Site().WalkAsync(HomePage);
        IReadOnlyDictionary<DependencyKey, PageDependency> reached = graph.Reached(HomePage);

        Assert.Equal((1, "Site collection"), (reached[Scope.SiteKey].Depth, reached[Scope.SiteKey].AppliesThrough));
        Assert.Equal(
            new[] { Key(HomePage), Scope.WebKey },
            graph.To(Scope.SiteKey).Where(reference => reference.FoundIn == FoundInValues.StoredIn)
                .Select(reference => reference.FromKey).OrderBy(key => key).ToArray());
        Dependency site = graph.Get(Scope.SiteKey);
        Assert.Equal((DependencyTypes.SiteCollection, "Marketing", Scope.SiteUrl), (site.Type, site.DisplayName, site.Name));
        Dependency web = graph.Get(Scope.WebKey);
        Assert.Equal(("STS#0", (DependencyKey?)Scope.SiteKey), (web.TypeDetail, web.ContainerKey));
    }

    /// <summary>A full site gives a dependency in every group, the same in any page order.</summary>
    [Fact]
    public async Task Full_site_covers_every_group_in_any_order()
    {
        DependencyGraph graph = await Site().WalkAsync(HomePage, DashboardPage);
        DependencyGraph reversed = await Site().WalkAsync(DashboardPage, HomePage);

        Assert.Equal(
            DependencyGroups.All.OrderBy(group => group, StringComparer.Ordinal).ToArray(),
            graph.Dependencies.Select(dependency => dependency.Group).Distinct().OrderBy(group => group, StringComparer.Ordinal).ToArray());
        Assert.All(graph.References, reference => Assert.Contains(reference.FoundIn, FoundInValues.All));
        Assert.Equal(JsonSerializer.Serialize(graph), JsonSerializer.Serialize(reversed));
    }

    [Fact]
    public async Task HiddenAndUntitledListViewsAreExcluded()
    {
        Guid hiddenView = new("cccccccc-0000-4000-8000-000000000091");
        Guid untitledView = new("cccccccc-0000-4000-8000-000000000092");

        PageDependencyFixture site = Site();
        site.List(
            TasksList,
            "Tasks",
            views:
            [
                new ListViewRead(TasksView, "All Tasks", Fields(("JSLink", "~site/SiteAssets/tasks-view.js"))),
                new ListViewRead(hiddenView, "Hidden Internal View", Fields(("JSLink", "~site/SiteAssets/hidden-only.js")), Hidden: true),
                new ListViewRead(untitledView, "   ", Fields(("ServerRelativeUrl", SitePath + "/SitePages/Dashboard.aspx")))
            ],
            contentTypes: [new ContentTypeRead("0x0108", "Task", Fields(("JSLink", "clienttemplates.js")))]);

        DependencyGraph graph = await site.WalkAsync(DashboardPage);

        Dependency[] listViews = graph.Dependencies
            .Where(dependency => dependency.Type == DependencyTypes.ListView && dependency.ContainerKey == TasksKey)
            .ToArray();
        Assert.Single(listViews);
        Assert.Equal("All Tasks", listViews[0].DisplayName);
        Assert.DoesNotContain(graph.Dependencies, dependency => dependency.DisplayName == "hidden-only.js");
    }

    /// <summary>
    /// A content type customized only via DisplayFormUrl, EditFormUrl, or NewFormUrl (without JSLink) emits outgoing
    /// File references to each custom form so the report keeps it visible as a customized component.
    /// </summary>
    [Fact]
    public async Task ContentTypeCustomFormUrlsAreExtracted()
    {
        string dispForm = SitePath + "/Lists/Tasks/CustomDisp.aspx";
        string editForm = SitePath + "/Lists/Tasks/CustomEdit.aspx";
        string newForm = SitePath + "/Lists/Tasks/CustomNew.aspx";
        PageDependencyFixture site = Site();
        site.List(
            TasksList,
            "Tasks",
            views: [new ListViewRead(TasksView, "All Tasks", Fields())],
            contentTypes:
            [
                new ContentTypeRead(
                    "0x0108",
                    "Custom Task",
                    Fields(
                        ("DisplayFormUrl", dispForm),
                        ("EditFormUrl", editForm),
                        ("NewFormUrl", newForm)))
            ])
            .Facts(dispForm)
            .Facts(editForm)
            .Facts(newForm);

        DependencyGraph graph = await site.WalkAsync(DashboardPage);
        DependencyKey ctKey = TasksKey.Child("ctype", "0x0108");

        Assert.Contains(graph.References, r => r.FromKey == ctKey && r.ToKey == Key(dispForm) && r.Attribute == "DisplayFormUrl");
        Assert.Contains(graph.References, r => r.FromKey == ctKey && r.ToKey == Key(editForm) && r.Attribute == "EditFormUrl");
        Assert.Contains(graph.References, r => r.FromKey == ctKey && r.ToKey == Key(newForm) && r.Attribute == "NewFormUrl");
    }

    // One site with a web, its site collection, a Tasks list and two listed pages, using every site-level read.
    internal static PageDependencyFixture Site()
    {
        PageDependencyFixture site = new();
        site.Web(
                settings: Fields(
                    ("MasterUrl", Gallery + "/seattle.master"),
                    ("CustomMasterUrl", Gallery + "/brand.master"),
                    ("AlternateCssUrl", SitePath + "/Style Library/alt.css"),
                    ("SiteLogoUrl", SitePath + "/SiteAssets/logo.png")),
                features: [new FeatureRead(WebFeature, "Wiki Page Home Page")],
                actions: [CustomAction(WebAction, "Analytics", "ScriptLink", ("ScriptSrc", "~sitecollection/Style Library/analytics.js"))],
                lists:
                [
                    new ListEntry(LibraryId, "Site Pages", SitePath + "/SitePages"),
                    new ListEntry(TasksList, "Tasks", SitePath + "/Lists/Tasks")
                ])
            .SiteCollection(
                features: [new FeatureRead(SiteFeature, "Publishing Infrastructure")],
                actions: [CustomAction(SiteAction, "Banner", "ScriptLink", ("ScriptSrc", "https://cdn.fabrikam-cdn.example/banner.js"))])
            .Library(
                new ColumnEntry("WikiField", new Guid("c33527b4-d920-4587-b791-45024d00068a"), "Wiki Content", "Note"),
                new ColumnEntry("Status", StatusColumn, "Status", "Choice") { JSLink = "~site/SiteAssets/status.js" },
                new ColumnEntry("Priority", new Guid("eeeeeeee-0000-4000-8000-000000000002"), "Priority", "Choice")
                {
                    JSLink = "~site/SiteAssets/priority.js"
                })
            .List(
                TasksList,
                "Tasks",
                views: [new ListViewRead(TasksView, "All Tasks", Fields(("JSLink", "~site/SiteAssets/tasks-view.js")))],
                contentTypes: [new ContentTypeRead("0x0108", "Task", Fields(("JSLink", "clienttemplates.js")))],
                actions:
                [
                    CustomAction(ListAction, "Export", "EditControlBlock", ("Url", "~site/SitePages/Export.aspx")),
                    CustomAction(new Guid("dddddddd-0000-4000-8000-000000000004"), "Print", "EditControlBlock", ("Url", "javascript:window.print()"))
                ])
            .Page(
                HomePage,
                "<%@ Page Inherits=\"Microsoft.SharePoint.WebPartPages.WikiEditPage, Microsoft.SharePoint\" MasterPageFile=\"~masterurl/default.master\" %>\n" +
                "<SharePoint:FormField FieldName=\"Status\" runat=\"server\" />\n" +
                "<SharePoint:FormField FieldName=\"" + StatusColumn.ToString("B") + "\" runat=\"server\" />\n" +
                "<SharePoint:TextField FieldName=\"Retired\" runat=\"server\" />")
            .Page(
                DashboardPage,
                "",
                webParts:
                [
                    WebPart(TasksPart, "XsltListViewWebPart", "Tasks", ("ListId", TasksList.ToString("B"))),
                    WebPart(ArchivePart, "ListViewWebPart", "Archive", ("ListName", "Archive"))
                ],
                pageType: "WebPartPage")
            .Text(Gallery + "/seattle.master", "<SharePoint:AspMenu ID=\"QuickLaunchMenu\" runat=\"server\" />", "Uncustomized");
        foreach (string file in new[]
                 {
                     "/Style Library/alt.css", "/SiteAssets/logo.png", "/Style Library/analytics.js",
                     "/SiteAssets/tasks-view.js", "/SiteAssets/status.js"
                 })
        {
            site.Source.Answer(
                Key(SitePath + file),
                ReadAs.FileFacts,
                DependencyContents.File(new FileRead(null, 100, null, "None")
                {
                    WebUrl = "/",
                    Location = file.StartsWith("/Style Library", StringComparison.Ordinal) ? "Style Library" : "Site Assets"
                }));
        }

        return site;
    }
}
