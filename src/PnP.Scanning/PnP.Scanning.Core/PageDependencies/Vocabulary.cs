#nullable enable
using System.Text.Json.Serialization;

namespace PnP.Scanning.Core.PageDependencies;

/// <summary>
/// The groups a dependency belongs to, written exactly as the Page dependencies tab and its CSV files show them.
/// </summary>
internal static class DependencyGroups
{
    internal const string Page = "Page";
    internal const string WebParts = "Web parts";
    internal const string ListsAndViews = "Lists and views";
    internal const string Columns = "Columns";
    internal const string WebSettingsAndNavigation = "Web settings and navigation";
    internal const string ServerControls = "Server controls";
    internal const string MasterPagesAndPageLayouts = "Master pages and page layouts";
    internal const string PageContentAndFiles = "Page content and files";
    internal const string Features = "Features";
    internal const string CustomActions = "Custom actions";

    /// <summary>Every group, in the order the tab lists them.</summary>
    internal static readonly IReadOnlyList<string> All =
    [
        Page, WebParts, ListsAndViews, Columns, WebSettingsAndNavigation, ServerControls,
        MasterPagesAndPageLayouts, PageContentAndFiles, Features, CustomActions
    ];
}

/// <summary>
/// The types of dependency, written exactly as the Page dependencies tab and its CSV files show them.
/// </summary>
internal static class DependencyTypes
{
    internal const string Page = "Page";
    internal const string MasterPage = "Master page";
    internal const string PageLayout = "Page layout";
    internal const string UserControl = "User control";
    internal const string PageHandler = "Page handler";
    internal const string Assembly = "Assembly";
    internal const string WebPartZone = "Web part zone";
    internal const string WebPart = "Web part";
    internal const string HtmlContent = "HTML content";
    internal const string File = "File";
    internal const string Link = "Link";
    internal const string ListOrLibrary = "List or library";
    internal const string ListView = "List view";
    internal const string ContentType = "Content type";
    internal const string Column = "Column";
    internal const string Web = "Web";
    internal const string SiteCollection = "Site collection";
    internal const string WebSetting = "Web setting";
    internal const string NavigationMenu = "Navigation menu";
    internal const string Feature = "Feature";
    internal const string CustomAction = "Custom action";
}

/// <summary>
/// Where a reference was found, written exactly as the "How it is referenced" table shows it.
/// The listed page itself has no reference, so it has no value here.
/// </summary>
internal static class FoundInValues
{
    internal const string PageDirective = "Page directive";
    internal const string ControlAttribute = "Control attribute";
    internal const string HtmlAttribute = "HTML attribute";
    internal const string PageField = "Page field";
    internal const string WebPartsOfThePage = "Web parts of the page";
    internal const string WebPartProperty = "Web part property";
    internal const string WebSetting = "Web setting";
    internal const string CustomAction = "Custom action";
    internal const string ListSchema = "List schema";
    internal const string StoredIn = "Stored in";

    /// <summary>Every value a reference can carry.</summary>
    internal static readonly IReadOnlyList<string> All =
    [
        PageDirective, ControlAttribute, HtmlAttribute, PageField, WebPartsOfThePage, WebPartProperty,
        WebSetting, CustomAction, ListSchema, StoredIn
    ];

    /// <summary>The values a reference pattern can name: the parts of a source whose text or properties are matched against patterns.</summary>
    internal static readonly IReadOnlyList<string> Matched =
    [
        PageDirective, ControlAttribute, HtmlAttribute, PageField, WebPartProperty, WebSetting, CustomAction, ListSchema
    ];
}

/// <summary>Where a dependency comes from. Kept by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
internal enum Origin
{
    /// <summary>Held inside a listed page: its web parts, zones and HTML content.</summary>
    Page,

    /// <summary>Stored on the customer's sites: files, lists, webs and their settings.</summary>
    Site,

    /// <summary>Part of SharePoint itself: files under folders such as _layouts, and the code pages run on.</summary>
    SharePoint,

    /// <summary>On another host.</summary>
    External
}

/// <summary>How far a dependency was read. Anything that was not read completely says why. Kept by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
internal enum ReadState
{
    /// <summary>Read completely.</summary>
    Complete,

    /// <summary>The site does not have it.</summary>
    Missing,

    /// <summary>The account running the assessment may not read it.</summary>
    Denied,

    /// <summary>Over the size limit, or a page whose dependencies are over the limit per page. Nothing is read in part.</summary>
    TooLarge,

    /// <summary>The read failed for another reason.</summary>
    Failed,

    /// <summary>Recorded but not read: SharePoint's own files, other hosts, other pages a page links to.</summary>
    NotRequested
}

/// <summary>
/// Where a dependency lives, as five fixed levels so that Power BI can show it as a hierarchy. No level is left blank:
/// a level that does not apply holds <see cref="NotApplicable"/>.
/// </summary>
internal sealed record WhereItLives(string SiteUrl, string WebUrl, string Location, string Item, string Part)
{
    /// <summary>The value of a level that does not apply.</summary>
    internal const string NotApplicable = "\u2013";

    /// <summary>Location of the settings of a web.</summary>
    internal const string WebSettings = "Web settings";

    /// <summary>Location of the features of a web or site collection.</summary>
    internal const string Features = "Features";

    /// <summary>Location of user custom actions.</summary>
    internal const string CustomActions = "Custom actions";

    /// <summary>Location of the navigation of a web.</summary>
    internal const string Navigation = "Navigation";

    /// <summary>Location of SharePoint's own files and code.</summary>
    internal const string SharePoint = "SharePoint";

    /// <summary>Location of everything on another host.</summary>
    internal const string OtherHosts = "Other hosts";

    /// <summary>Five levels that all do not apply.</summary>
    internal static readonly WhereItLives Unknown = new(NotApplicable, NotApplicable, NotApplicable, NotApplicable, NotApplicable);

    /// <summary>The same levels with every empty level replaced by <see cref="NotApplicable"/>.</summary>
    internal WhereItLives Filled() =>
        new(Fill(SiteUrl), Fill(WebUrl), Fill(Location), Fill(Item), Fill(Part));

    private static string Fill(string? level) => string.IsNullOrWhiteSpace(level) ? NotApplicable : level;
}
