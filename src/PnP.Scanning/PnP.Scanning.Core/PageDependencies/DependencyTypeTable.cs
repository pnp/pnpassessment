#nullable enable
namespace PnP.Scanning.Core.PageDependencies;

/// <summary>How a reference writes the address of a dependency of a type, and so how the walk finds its key.</summary>
internal enum AddressForm
{
    /// <summary>A URL or path, resolved against the listed page's web and the folder of the file that holds it.</summary>
    Path,

    /// <summary>A list named by id, title or URL in the listed page's web.</summary>
    ListReference,

    /// <summary>A column of the library that holds the listed page, by internal name or id.</summary>
    PageLibraryColumn,

    /// <summary>A navigation menu of the listed page's web.</summary>
    PageWebNavigation,

    /// <summary>Held inside the dependency that names it; its key extends that dependency's key.</summary>
    Inside,

    /// <summary>A .NET type name, as "Type, Assembly, Version=...".</summary>
    HandlerType,

    /// <summary>An assembly name, as "Assembly, Version=...".</summary>
    AssemblyName,

    /// <summary>The source gives the key itself: the web, list and site collection a page is stored in.</summary>
    Given
}

/// <summary>Which read of the source a dependency needs.</summary>
internal enum ReadAs
{
    /// <summary>No read: recorded only, or held by what names it.</summary>
    None,

    /// <summary>A listed page: its file, item fields, web parts and the web it is in.</summary>
    Page,

    /// <summary>A file's existence, length and customization status, without its content.</summary>
    FileFacts,

    /// <summary>A file's text, within the size limit, with its facts.</summary>
    FileText,

    /// <summary>A web: its settings, features, custom actions, navigation and list directory.</summary>
    Web,

    /// <summary>A site collection: its features and custom actions.</summary>
    SiteCollection,

    /// <summary>A list's schema: columns, content types and views. Never its rows.</summary>
    ListSchema
}

/// <summary>Everything the walk needs to know about one type of dependency. Adding a type is adding a row.</summary>
/// <param name="Type">The type, one of <see cref="DependencyTypes"/>.</param>
/// <param name="Group">The group, one of <see cref="DependencyGroups"/>.</param>
/// <param name="Address">How a reference writes its address.</param>
/// <param name="Read">The read it needs when the walk reaches it.</param>
/// <param name="Shared">True when the first dependency of this type on a path from a listed page is what the path applies through.</param>
/// <param name="Segment">The key segment of a dependency held inside another one; empty for other types.</param>
internal sealed record DependencyTypeEntry(
    string Type,
    string Group,
    AddressForm Address,
    ReadAs Read,
    bool Shared,
    string Segment);

/// <summary>
/// The type table. Its order is also the precedence when two references give one key different types: the earlier
/// row, the more specific type, wins.
/// </summary>
internal static class DependencyTypeTable
{
    /// <summary>Every type, in precedence order.</summary>
    internal static readonly IReadOnlyList<DependencyTypeEntry> All =
    [
        new(DependencyTypes.Page, DependencyGroups.Page, AddressForm.Path, ReadAs.Page, false, ""),
        new(DependencyTypes.MasterPage, DependencyGroups.MasterPagesAndPageLayouts, AddressForm.Path, ReadAs.FileText, true, ""),
        new(DependencyTypes.PageLayout, DependencyGroups.MasterPagesAndPageLayouts, AddressForm.Path, ReadAs.FileText, true, ""),
        new(DependencyTypes.UserControl, DependencyGroups.ServerControls, AddressForm.Path, ReadAs.FileText, false, ""),
        new(DependencyTypes.PageHandler, DependencyGroups.ServerControls, AddressForm.HandlerType, ReadAs.None, false, ""),
        new(DependencyTypes.Assembly, DependencyGroups.ServerControls, AddressForm.AssemblyName, ReadAs.None, false, ""),
        new(DependencyTypes.WebPartZone, DependencyGroups.WebParts, AddressForm.Inside, ReadAs.None, false, "zone"),
        new(DependencyTypes.WebPart, DependencyGroups.WebParts, AddressForm.Inside, ReadAs.None, false, "webpart"),
        new(DependencyTypes.HtmlContent, DependencyGroups.PageContentAndFiles, AddressForm.Inside, ReadAs.None, false, "html"),
        new(DependencyTypes.File, DependencyGroups.PageContentAndFiles, AddressForm.Path, ReadAs.FileFacts, false, ""),
        new(DependencyTypes.Link, DependencyGroups.PageContentAndFiles, AddressForm.Path, ReadAs.None, false, ""),
        new(DependencyTypes.ListOrLibrary, DependencyGroups.ListsAndViews, AddressForm.ListReference, ReadAs.ListSchema, true, ""),
        new(DependencyTypes.ListView, DependencyGroups.ListsAndViews, AddressForm.Inside, ReadAs.None, false, "view"),
        new(DependencyTypes.ContentType, DependencyGroups.ListsAndViews, AddressForm.Inside, ReadAs.None, false, "ctype"),
        new(DependencyTypes.Column, DependencyGroups.Columns, AddressForm.PageLibraryColumn, ReadAs.None, false, "column"),
        new(DependencyTypes.Web, DependencyGroups.WebSettingsAndNavigation, AddressForm.Given, ReadAs.Web, true, ""),
        new(DependencyTypes.SiteCollection, DependencyGroups.WebSettingsAndNavigation, AddressForm.Given, ReadAs.SiteCollection, true, ""),
        new(DependencyTypes.WebSetting, DependencyGroups.WebSettingsAndNavigation, AddressForm.Inside, ReadAs.None, false, "setting"),
        new(DependencyTypes.NavigationMenu, DependencyGroups.WebSettingsAndNavigation, AddressForm.PageWebNavigation, ReadAs.None, false, "navigation"),
        new(DependencyTypes.Feature, DependencyGroups.Features, AddressForm.Inside, ReadAs.None, false, "feature"),
        new(DependencyTypes.CustomAction, DependencyGroups.CustomActions, AddressForm.Inside, ReadAs.None, false, "action")
    ];

    private static readonly Dictionary<string, int> Ranks =
        All.Select((entry, rank) => (entry.Type, rank)).ToDictionary(pair => pair.Type, pair => pair.rank, StringComparer.Ordinal);

    /// <summary>The row of a type.</summary>
    /// <exception cref="ArgumentException">The type is not in the table.</exception>
    internal static DependencyTypeEntry Get(string type) =>
        Ranks.TryGetValue(type, out int rank) ? All[rank] : throw new ArgumentException($"Unknown dependency type '{type}'.", nameof(type));

    /// <summary>Whether the table has the type.</summary>
    internal static bool Contains(string type) => Ranks.ContainsKey(type);

    /// <summary>The precedence of a type: lower wins.</summary>
    internal static int Rank(string type) => Ranks.TryGetValue(type, out int rank) ? rank : int.MaxValue;
}
