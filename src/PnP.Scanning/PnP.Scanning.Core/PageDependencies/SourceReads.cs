#nullable enable
using AspxSourceParser = PnP.Scanning.Core.ClassicPages.Analysis.Page.AspxSourceParser;
using ClassicPageRules = PnP.Scanning.Core.ClassicPages.Analysis.Page.ClassicPageRules;

namespace PnP.Scanning.Core.PageDependencies;

/// <summary>A web part of a listed page as SharePoint stores it.</summary>
/// <param name="Id">The web part id.</param>
/// <param name="TypeName">The type name, full or short.</param>
/// <param name="Title">The title.</param>
/// <param name="Properties">The properties of its export, by name without regard to case.</param>
internal sealed record WebPartRead(Guid Id, string TypeName, string Title, IReadOnlyDictionary<string, string> Properties);

/// <summary>What the read of a listed page gives.</summary>
/// <param name="Scope">The web and library the page is in.</param>
/// <param name="PageType">
/// The page type from the page's list item, or from its template when it has none: the AssessmentPageType of
/// classicpages.csv. It decides how the web parts are read. The page type shown is
/// <see cref="DependencyContents.PageTypeOf(PageRead)"/>.
/// </param>
/// <param name="LibraryTitle">The title of the library that holds the page, when it is in one.</param>
/// <param name="Markup">The text of the page file.</param>
/// <param name="Fields">The fields of the page's list item. A URL field holds the URL only, without its description.</param>
/// <param name="WebParts">The web parts SharePoint stores for the page, in the order it gives them.</param>
internal sealed record PageRead(
    PageScope Scope,
    string PageType,
    string? LibraryTitle,
    string? Markup,
    IReadOnlyDictionary<string, string> Fields,
    IReadOnlyList<WebPartRead> WebParts)
{
    /// <summary>SharePoint's customization status of the page file.</summary>
    public string? CustomizedPageStatus { get; init; }

    /// <summary>The length of the page file in bytes.</summary>
    public long? Length { get; init; }

    /// <summary>The SHA-256 of the page file, as lower-case hex.</summary>
    public string? Sha256 { get; init; }
}

/// <summary>A feature activated on a web or site collection.</summary>
/// <param name="Id">The feature id.</param>
/// <param name="Name">The display name, when SharePoint gives one.</param>
internal sealed record FeatureRead(Guid Id, string? Name);

/// <summary>A user custom action of a site collection, web or list.</summary>
/// <param name="Id">The custom action id.</param>
/// <param name="Name">The name.</param>
/// <param name="Title">The title, when it has one.</param>
/// <param name="Location">Where SharePoint shows it, such as ScriptLink.</param>
/// <param name="Properties">Its other properties by name, such as ScriptSrc, ImageUrl and Url.</param>
internal sealed record CustomActionRead(
    Guid Id,
    string Name,
    string? Title,
    string Location,
    IReadOnlyDictionary<string, string> Properties);

/// <summary>What the read of a web gives.</summary>
/// <param name="SiteId">The site collection id.</param>
/// <param name="WebId">The web id.</param>
/// <param name="SiteUrl">The site collection URL.</param>
/// <param name="WebUrl">The relative URL of the web.</param>
/// <param name="Title">The title of the web.</param>
/// <param name="WebTemplate">The web template, such as STS#0.</param>
/// <param name="Settings">
/// Web settings by name, such as MasterUrl, CustomMasterUrl, AlternateCssUrl and SiteLogoUrl. A setting without a
/// value is left out.
/// </param>
/// <param name="Features">The features activated on the web.</param>
/// <param name="CustomActions">The user custom actions of the web.</param>
/// <param name="Lists">The list directory of the web.</param>
internal sealed record WebRead(
    Guid SiteId,
    Guid WebId,
    string SiteUrl,
    string WebUrl,
    string Title,
    string WebTemplate,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyList<FeatureRead> Features,
    IReadOnlyList<CustomActionRead> CustomActions,
    IReadOnlyList<ListEntry> Lists);

/// <summary>What the read of a site collection gives.</summary>
/// <param name="SiteUrl">The site collection URL.</param>
/// <param name="Title">The title of its root web.</param>
/// <param name="Features">The features activated on the site collection.</param>
/// <param name="CustomActions">The user custom actions of the site collection.</param>
internal sealed record SiteCollectionRead(
    string SiteUrl,
    string Title,
    IReadOnlyList<FeatureRead> Features,
    IReadOnlyList<CustomActionRead> CustomActions);

/// <summary>A view of a list.</summary>
/// <param name="Id">The view id.</param>
/// <param name="Title">The view title.</param>
/// <param name="Properties">Its properties by name, such as JSLink.</param>
/// <param name="Hidden">Whether SharePoint marks the view hidden (for example, internal web-part backing views).</param>
/// <param name="ServerRelativeUrl">The server-relative URL of the view page (.aspx), when SharePoint gives one.</param>
internal sealed record ListViewRead(
    Guid Id,
    string Title,
    IReadOnlyDictionary<string, string> Properties,
    bool Hidden = false,
    string? ServerRelativeUrl = null);

/// <summary>A content type of a list.</summary>
/// <param name="Id">The content type id, such as 0x0101....</param>
/// <param name="Name">The name.</param>
/// <param name="Properties">Its properties by name, such as JSLink.</param>
internal sealed record ContentTypeRead(string Id, string Name, IReadOnlyDictionary<string, string> Properties);

/// <summary>What the schema read of a list gives. Never its rows.</summary>
/// <param name="SiteUrl">The site collection URL.</param>
/// <param name="WebUrl">The relative URL of the web.</param>
/// <param name="Title">The list title.</param>
/// <param name="Url">The server-relative URL of the list's root folder.</param>
/// <param name="Template">The list template, such as 100 or 119.</param>
/// <param name="Columns">The columns, as a lookup for the columns a reference names.</param>
/// <param name="ContentTypes">The content types.</param>
/// <param name="Views">The views.</param>
/// <param name="CustomActions">The user custom actions of the list.</param>
internal sealed record ListSchemaRead(
    string SiteUrl,
    string WebUrl,
    string Title,
    string Url,
    string Template,
    IReadOnlyList<ColumnEntry> Columns,
    IReadOnlyList<ContentTypeRead> ContentTypes,
    IReadOnlyList<ListViewRead> Views,
    IReadOnlyList<CustomActionRead> CustomActions);

/// <summary>What the read of a file gives: its text when it was asked for, and its facts.</summary>
/// <param name="Text">The text, or null when only the facts were asked for.</param>
/// <param name="Length">The length in bytes.</param>
/// <param name="Sha256">The SHA-256 of its bytes, as lower-case hex, when it was read.</param>
/// <param name="CustomizedPageStatus">SharePoint's customization status.</param>
internal sealed record FileRead(string? Text, long? Length, string? Sha256, string? CustomizedPageStatus)
{
    /// <summary>
    /// The URL of the site collection that holds the file, when the read gives it. A file of another site collection
    /// than the listed pages' is placed in its own.
    /// </summary>
    public string? SiteUrl { get; init; }

    /// <summary>The relative URL of the web that holds the file, when the read gives it.</summary>
    public string? WebUrl { get; init; }

    /// <summary>The title of the library that holds the file, when the read gives it.</summary>
    public string? Location { get; init; }
}

/// <summary>
/// Turns what a read gives into the content the walk scans. The SharePoint source and the snapshot source both use
/// these, so collection and analysis see the same content for the same read.
/// </summary>
internal static class DependencyContents
{
    /// <summary>
    /// The page type shown for a listed page: the one the PageType column of classicpages.csv gives it, the type its
    /// page handler names. When the page file was not read, or its handler names no page type, the type from its list
    /// item or template.
    /// </summary>
    /// <remarks>
    /// The handler is read from the kept text by the Pages component's own parser, so a sealed snapshot analyzed again
    /// gets the same type without reading SharePoint.
    /// </remarks>
    internal static string PageTypeOf(PageRead read)
    {
        if (read.Markup is null)
            return read.PageType;

        string? handler = AspxSourceParser.Parse(System.Text.Encoding.UTF8.GetBytes(read.Markup)).Handler;
        return ClassicPageRules.PageTypeOfHandler(handler) ?? read.PageType;
    }

    /// <summary>The content of a listed page: its markup, its fields, its web parts, and where it is stored.</summary>
    internal static DependencyContent Page(PageRead read)
    {
        List<FoundReference> structure = read.WebParts.Select(WebPart).ToList();
        PageScope scope = read.Scope;
        if (scope.LibraryKey is DependencyKey library)
        {
            structure.Add(new FoundReference(FoundInValues.StoredIn, DependencyTypes.ListOrLibrary, read.LibraryTitle ?? "")
            {
                Key = library
            });
        }

        structure.Add(new FoundReference(FoundInValues.StoredIn, DependencyTypes.Web, scope.WebUrl) { Key = scope.WebKey });
        structure.Add(new FoundReference(FoundInValues.StoredIn, DependencyTypes.SiteCollection, scope.SiteUrl)
        {
            Key = scope.SiteKey
        });
        return new DependencyContent
        {
            Markup = read.Markup,
            Scope = scope,
            Facts = new SourceFacts
            {
                TypeDetail = PageTypeOf(read),
                Location = read.LibraryTitle,
                CustomizedPageStatus = read.CustomizedPageStatus,
                Length = read.Length,
                Sha256 = read.Sha256
            },
            Properties = new PropertyBag(FoundInValues.PageField, "*", IgnoringCase(read.Fields)),
            Structure = structure
        };
    }

    /// <summary>The content of a web: the site collection it is in, its settings, features and custom actions.</summary>
    internal static DependencyContent Web(WebRead read)
    {
        List<FoundReference> structure =
        [
            new FoundReference(FoundInValues.StoredIn, DependencyTypes.SiteCollection, read.SiteUrl)
            {
                Key = DependencyKey.Site(read.SiteId)
            }
        ];
        foreach (KeyValuePair<string, string> setting in IgnoringCase(read.Settings)
                     .Where(setting => !string.IsNullOrWhiteSpace(setting.Value))
                     .OrderBy(setting => setting.Key, StringComparer.OrdinalIgnoreCase))
        {
            structure.Add(new FoundReference(FoundInValues.WebSetting, DependencyTypes.WebSetting, setting.Key)
            {
                InHand = new DependencyContent
                {
                    Facts = new SourceFacts { DisplayName = setting.Key, TypeDetail = setting.Key },
                    Properties = new PropertyBag(
                        FoundInValues.WebSetting,
                        "*",
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [setting.Key] = setting.Value })
                }
            });
        }

        structure.AddRange(Features(read.Features, DependencyTypes.Web));
        structure.AddRange(CustomActions(read.CustomActions, FoundInValues.WebSetting));
        return new DependencyContent
        {
            Facts = new SourceFacts
            {
                Name = read.WebUrl,
                DisplayName = read.Title,
                TypeDetail = read.WebTemplate,
                SiteUrl = read.SiteUrl,
                WebUrl = read.WebUrl
            },
            Structure = structure,
            Lists = read.Lists
        };
    }

    /// <summary>The content of a site collection: its features and custom actions.</summary>
    internal static DependencyContent SiteCollection(SiteCollectionRead read) =>
        new()
        {
            Facts = new SourceFacts { Name = read.SiteUrl, DisplayName = read.Title, SiteUrl = read.SiteUrl },
            Structure = Features(read.Features, DependencyTypes.SiteCollection)
                .Concat(CustomActions(read.CustomActions, FoundInValues.WebSetting))
                .ToList()
        };

    /// <summary>The content of a list's schema: its views, content types and custom actions, and its columns as a lookup.</summary>
    internal static DependencyContent ListSchema(ListSchemaRead read)
    {
        List<FoundReference> structure = [];
        foreach (ListViewRead view in read.Views.OrderBy(view => view.Id))
        {
            // Skip SharePoint hidden/untitled internal views (such as per-web-part backing views) that users cannot see or select.
            if (view.Hidden || string.IsNullOrWhiteSpace(view.Title))
                continue;

            IReadOnlyDictionary<string, string> viewProperties = IgnoringCase(view.Properties);
            string? viewUrl = !string.IsNullOrWhiteSpace(view.ServerRelativeUrl)
                ? view.ServerRelativeUrl.Trim()
                : viewProperties.TryGetValue("ServerRelativeUrl", out string? propUrl) && !string.IsNullOrWhiteSpace(propUrl)
                    ? propUrl.Trim()
                    : null;
            structure.Add(new FoundReference(FoundInValues.ListSchema, DependencyTypes.ListView, view.Id.ToString("D"))
            {
                InHand = new DependencyContent
                {
                    Facts = new SourceFacts { DisplayName = view.Title, Url = viewUrl },
                    Properties = new PropertyBag(FoundInValues.ListSchema, "View", viewProperties)
                }
            });
        }

        foreach (ContentTypeRead contentType in read.ContentTypes.OrderBy(type => type.Id, StringComparer.OrdinalIgnoreCase))
        {
            structure.Add(new FoundReference(FoundInValues.ListSchema, DependencyTypes.ContentType, contentType.Id)
            {
                InHand = new DependencyContent
                {
                    Facts = new SourceFacts { DisplayName = contentType.Name },
                    Properties = new PropertyBag(FoundInValues.ListSchema, "Content type", IgnoringCase(contentType.Properties))
                }
            });
        }

        structure.AddRange(CustomActions(read.CustomActions, FoundInValues.ListSchema));
        return new DependencyContent
        {
            Facts = new SourceFacts
            {
                Name = read.Url,
                DisplayName = read.Title,
                TypeDetail = read.Template,
                SiteUrl = read.SiteUrl,
                WebUrl = read.WebUrl,
                Location = read.Title
            },
            Structure = structure,
            Columns = read.Columns
        };
    }

    /// <summary>The content of a file: its text when it was read, and its facts.</summary>
    internal static DependencyContent File(FileRead read) =>
        new()
        {
            Markup = read.Text,
            Facts = new SourceFacts
            {
                Length = read.Length,
                Sha256 = read.Sha256,
                CustomizedPageStatus = read.CustomizedPageStatus,
                SiteUrl = read.SiteUrl,
                WebUrl = read.WebUrl,
                Location = read.Location
            }
        };

    // Patterns name properties without regard to case. A read kept in the snapshot comes back with a plain dictionary,
    // so every builder makes its own; where two names differ only in case, the ordinal-first one wins.
    private static IReadOnlyDictionary<string, string> IgnoringCase(IReadOnlyDictionary<string, string> values)
    {
        Dictionary<string, string> copy = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> value in values.OrderBy(value => value.Key, StringComparer.Ordinal))
            copy.TryAdd(value.Key, value.Value);
        return copy;
    }

    private static FoundReference WebPart(WebPartRead part)
    {
        string type = WebPartExport.ShortTypeName(part.TypeName);
        return new FoundReference(FoundInValues.WebPartsOfThePage, DependencyTypes.WebPart, part.Id.ToString("D"))
        {
            InHand = new DependencyContent
            {
                Facts = new SourceFacts
                {
                    DisplayName = string.IsNullOrWhiteSpace(part.Title) ? type : part.Title,
                    TypeDetail = type
                },
                Properties = new PropertyBag(FoundInValues.WebPartProperty, type, IgnoringCase(part.Properties))
            }
        };
    }

    private static IEnumerable<FoundReference> Features(IReadOnlyList<FeatureRead> features, string scope) =>
        features.OrderBy(feature => feature.Id).Select(feature =>
            new FoundReference(FoundInValues.WebSetting, DependencyTypes.Feature, feature.Id.ToString("D"))
            {
                InHand = new DependencyContent
                {
                    Facts = new SourceFacts
                    {
                        DisplayName = string.IsNullOrWhiteSpace(feature.Name) ? feature.Id.ToString("D") : feature.Name,
                        TypeDetail = scope
                    }
                }
            });

    private static IEnumerable<FoundReference> CustomActions(IReadOnlyList<CustomActionRead> actions, string foundIn) =>
        actions.OrderBy(action => action.Id).Select(action =>
            new FoundReference(foundIn, DependencyTypes.CustomAction, action.Id.ToString("D"))
            {
                InHand = new DependencyContent
                {
                    Facts = new SourceFacts
                    {
                        DisplayName = string.IsNullOrWhiteSpace(action.Title) ? action.Name : action.Title,
                        TypeDetail = action.Location
                    },
                    Properties = new PropertyBag(FoundInValues.CustomAction, "*", IgnoringCase(action.Properties))
                }
            });
}
