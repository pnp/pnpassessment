#nullable enable
namespace PnP.Scanning.Core.PageDependencies;

/// <summary>
/// One dependency: one row however many listed pages use it. Every dependency type is represented by a concrete
/// sealed subclass that defines its canonical navigable <see cref="Url"/> (or <see langword="null"/> when the type has none).
/// </summary>
/// <param name="Key">The key.</param>
/// <param name="Group">The group, one of <see cref="DependencyGroups"/>.</param>
/// <param name="Type">The type, one of <see cref="DependencyTypes"/>.</param>
/// <param name="TypeDetail">The page type, web part type, file type and the like; empty when the type has none.</param>
/// <param name="Origin">Where it comes from.</param>
/// <param name="ContainerKey">The site collection, web, list or page that stores it, when known.</param>
/// <param name="Name">The path or internal name.</param>
/// <param name="DisplayName">The title a person would recognise.</param>
/// <param name="ReadState">How far it was read.</param>
/// <param name="CustomizedPageStatus">SharePoint's own value for a file, when SharePoint gave one.</param>
/// <param name="Length">The length in bytes of a file that was read.</param>
/// <param name="SourceSha256">The SHA-256 of a file that was read.</param>
/// <param name="WhereItLives">Where it lives, as five levels.</param>
internal abstract record Dependency(
    DependencyKey Key,
    string Group,
    string Type,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
{
    private static readonly string[] PartKeyMarkers = ["/zone:", "/webpart:", "/html:"];

    /// <summary>
    /// The canonical clickable HTTP(S) URL for this dependency, or <see langword="null"/> when it has no navigable URL
    /// (for example, SharePoint platform files/code, page handlers, assemblies, or items without an HTTP(S) origin).
    /// </summary>
    public abstract string? Url { get; }

    /// <summary>Creates the concrete <see cref="Dependency"/> subclass for <paramref name="type"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="type"/> is not one of <see cref="DependencyTypes"/>.</exception>
    internal static Dependency Create(
        DependencyKey key,
        string type,
        string typeDetail,
        Origin origin,
        DependencyKey? containerKey,
        string name,
        string displayName,
        ReadState readState,
        string? customizedPageStatus,
        long? length,
        string? sourceSha256,
        WhereItLives whereItLives,
        string? viewUrl = null,
        string? listedUrl = null) =>
        type switch
        {
            DependencyTypes.Page => new PageDependencyNode(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives, listedUrl),
            DependencyTypes.MasterPage => new MasterPageDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.PageLayout => new PageLayoutDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.UserControl => new UserControlDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.File => new FileDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.Link => new LinkDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.SiteCollection => new SiteCollectionDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.Web => new WebDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.ListOrLibrary => new ListOrLibraryDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.ListView => new ListViewDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives, viewUrl),
            DependencyTypes.ContentType => new ContentTypeDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.Column => new ColumnDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.Feature => new FeatureDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.WebSetting => new WebSettingDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.NavigationMenu => new NavigationMenuDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.CustomAction => new CustomActionDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.WebPartZone => new WebPartZoneDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.WebPart => new WebPartDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.HtmlContent => new HtmlContentDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.PageHandler => new PageHandlerDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            DependencyTypes.Assembly => new AssemblyDependency(
                key, typeDetail, origin, containerKey, name, displayName, readState, customizedPageStatus, length, sourceSha256, whereItLives),
            _ => throw new ArgumentException($"Unknown dependency type '{type}'.", nameof(type))
        };

    /// <summary>
    /// Computes the canonical URL for a stored <see cref="DependencyRow"/> by reconstructing its concrete
    /// <see cref="Dependency"/> subclass. Used to backfill <c>Url</c> for legacy v1 rows that predate the column.
    /// </summary>
    internal static string ResolveUrlForRow(DependencyRow row)
    {
        if (!DependencyTypeTable.Contains(row.DependencyType))
            return "";

        DependencyKey? containerKey = string.IsNullOrWhiteSpace(row.ContainerKey)
            ? null
            : new DependencyKey(row.ContainerKey);
        WhereItLives where = new WhereItLives(
            row.SiteUrl,
            row.WebUrl,
            row.Location,
            row.Item,
            row.Part).Filled();

        return Create(
            new DependencyKey(row.DependencyKey),
            row.DependencyType,
            row.TypeDetail,
            row.Origin,
            containerKey,
            row.Name,
            row.DisplayName,
            row.ReadState,
            row.CustomizedPageStatus,
            row.Length,
            row.SourceSha256,
            where).Url ?? "";
    }

    private protected static bool TryParseHttpUri(string? value, out Uri uri)
    {
        string trimmed = value?.Trim() ?? "";
        if ((trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed) &&
            (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps) &&
            !string.IsNullOrEmpty(parsed.Host) &&
            !string.Equals(parsed.Host, WhereItLives.NotApplicable, StringComparison.Ordinal))
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    /// <summary>Scheme + authority from <see cref="WhereItLives.SiteUrl"/> when it is a valid HTTP(S) URL.</summary>
    private protected static string? OriginOf(WhereItLives where) =>
        TryParseHttpUri(where.SiteUrl, out Uri uri) ? uri.GetLeftPart(UriPartial.Authority) : null;

    /// <summary>Normalized site collection base URL without trailing slash when <see cref="WhereItLives.SiteUrl"/> is HTTP(S).</summary>
    private protected static string? SiteBaseUrl(WhereItLives where)
    {
        if (!TryParseHttpUri(where.SiteUrl, out Uri uri))
            return null;

        string authority = uri.GetLeftPart(UriPartial.Authority);
        string path = uri.AbsolutePath.TrimEnd('/');
        return path.Length == 0 ? authority : authority + path;
    }

    /// <summary>Normalized web base URL combining <see cref="WhereItLives.SiteUrl"/> and <see cref="WhereItLives.WebUrl"/>.</summary>
    private protected static string? WebBaseUrl(WhereItLives where)
    {
        string? site = SiteBaseUrl(where);
        if (site is null)
            return null;

        string web = where.WebUrl.Trim();
        if (web.Length == 0 || web == "/" || web == WhereItLives.NotApplicable)
            return site;

        string webPath = EscapePath(web.TrimEnd('/'));
        return webPath == "/" ? site : site + webPath;
    }

    /// <summary>RFC-3986 path-segment escaping that preserves leading and separator slashes without double-escaping the origin.</summary>
    private protected static string EscapePath(string path, bool unescapeSegmentsFirst = false)
    {
        string normalized = path.StartsWith('/') ? path : "/" + path;
        string[] segments = normalized.Split('/');
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i].Length > 0)
            {
                string segment = unescapeSegmentsFirst ? Uri.UnescapeDataString(segments[i]) : segments[i];
                segments[i] = Uri.EscapeDataString(segment);
            }
        }

        return string.Join('/', segments);
    }

    private protected static string? ResolveExternalUrl(string name)
    {
        string trimmed = name.Trim();
        return TryParseHttpUri(trimmed, out Uri? uri) ? uri.AbsoluteUri : null;
    }

    private protected static string? ResolvePathDependencyUrl(
        DependencyKey key,
        Origin origin,
        string name,
        WhereItLives where) =>
        origin switch
        {
            Origin.External => ResolveExternalUrl(name),
            Origin.Site => ResolveSiteFileUrl(key, origin, name, where),
            _ => null
        };

    private protected static string? ResolveSiteFileUrl(
        DependencyKey key,
        Origin origin,
        string name,
        WhereItLives where,
        string? fallbackUrl = null)
    {
        if (origin == Origin.SharePoint)
            return null;

        string? path = name.StartsWith('/')
            ? name
            : where.Item.StartsWith('/')
                ? where.Item
                : null;

        if (OriginOf(where) is { } originUrl && path is not null)
            return originUrl + EscapePath(path);

        if (TryParseHttpUri(fallbackUrl, out Uri fallbackUri))
        {
            string resolvedPath = path ?? PathLocator.Normalize(Uri.UnescapeDataString(fallbackUri.AbsolutePath));
            return fallbackUri.GetLeftPart(UriPartial.Authority) + EscapePath(resolvedPath);
        }

        if (key.AsFile() is { } file &&
            !string.Equals(file.Host, WhereItLives.NotApplicable, StringComparison.Ordinal))
        {
            return "https://" + file.Host + EscapePath(path ?? file.Path);
        }

        return null;
    }

    private protected static string? ResolveHostingFileUrl(
        DependencyKey key,
        Origin origin,
        WhereItLives where)
    {
        if (origin == Origin.SharePoint)
            return null;

        string? itemPath = where.Item.StartsWith('/') ? where.Item : null;
        if (OriginOf(where) is { } originUrl && itemPath is not null)
            return originUrl + EscapePath(itemPath);

        if (ExtractHostingFile(key) is { } file &&
            !string.Equals(file.Host, WhereItLives.NotApplicable, StringComparison.Ordinal))
        {
            return "https://" + file.Host + EscapePath(itemPath ?? file.Path);
        }

        return null;
    }

    private protected static bool TryParseGuid(string? value, out Guid guid)
    {
        string trimmed = (value ?? "").Trim().Trim('{', '}').Trim();
        return Guid.TryParse(trimmed, out guid) && guid != Guid.Empty;
    }

    private protected static Guid? ResolveListId(DependencyKey? containerKey, DependencyKey key, string childSegment)
    {
        if (containerKey?.AsList() is { } containerList)
            return containerList.List;

        string marker = "/" + childSegment + ":";
        int cut = key.Value.IndexOf(marker, StringComparison.Ordinal);
        return cut > 0 ? new DependencyKey(key.Value[..cut]).AsList()?.List : null;
    }

    private static (string Host, string Path)? ExtractHostingFile(DependencyKey key)
    {
        if (key.AsFile() is not { } file)
            return null;

        string path = file.Path;
        int cut = -1;
        foreach (string marker in PartKeyMarkers)
        {
            int index = path.IndexOf(marker, StringComparison.Ordinal);
            if (index >= 0 && (cut < 0 || index < cut))
                cut = index;
        }

        if (cut >= 0)
            path = path[..cut];

        return path.Length > 0 && path.StartsWith('/') ? (file.Host, path) : null;
    }
}

/// <summary>A listed classic page (<see cref="DependencyTypes.Page"/>).</summary>
internal sealed record PageDependencyNode(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives,
    string? ListedUrl = null)
    : Dependency(
        Key, DependencyGroups.Page, DependencyTypes.Page, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url => ResolveSiteFileUrl(Key, Origin, Name, WhereItLives, ListedUrl);
}

/// <summary>A master page (<see cref="DependencyTypes.MasterPage"/>).</summary>
internal sealed record MasterPageDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.MasterPagesAndPageLayouts, DependencyTypes.MasterPage, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url => ResolvePathDependencyUrl(Key, Origin, Name, WhereItLives);
}

/// <summary>A publishing page layout (<see cref="DependencyTypes.PageLayout"/>).</summary>
internal sealed record PageLayoutDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.MasterPagesAndPageLayouts, DependencyTypes.PageLayout, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url => ResolvePathDependencyUrl(Key, Origin, Name, WhereItLives);
}

/// <summary>An ASP.NET user control (.ascx) (<see cref="DependencyTypes.UserControl"/>).</summary>
internal sealed record UserControlDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.ServerControls, DependencyTypes.UserControl, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url => ResolvePathDependencyUrl(Key, Origin, Name, WhereItLives);
}

/// <summary>A referenced file (<see cref="DependencyTypes.File"/>).</summary>
internal sealed record FileDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.PageContentAndFiles, DependencyTypes.File, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url => ResolvePathDependencyUrl(Key, Origin, Name, WhereItLives);
}

/// <summary>A hyperlinked page or URL (<see cref="DependencyTypes.Link"/>).</summary>
internal sealed record LinkDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.PageContentAndFiles, DependencyTypes.Link, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url => ResolvePathDependencyUrl(Key, Origin, Name, WhereItLives);
}

/// <summary>A site collection (<see cref="DependencyTypes.SiteCollection"/>).</summary>
internal sealed record SiteCollectionDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.WebSettingsAndNavigation, DependencyTypes.SiteCollection, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url => SiteBaseUrl(WhereItLives);
}

/// <summary>A SharePoint web (<see cref="DependencyTypes.Web"/>).</summary>
internal sealed record WebDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.WebSettingsAndNavigation, DependencyTypes.Web, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url => WebBaseUrl(WhereItLives);
}

/// <summary>A SharePoint list or document library (<see cref="DependencyTypes.ListOrLibrary"/>).</summary>
internal sealed record ListOrLibraryDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.ListsAndViews, DependencyTypes.ListOrLibrary, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url
    {
        get
        {
            if (ResolveExternalUrl(Name) is { } absoluteUrl)
                return absoluteUrl;

            if (Name.StartsWith('/'))
            {
                if (OriginOf(WhereItLives) is not { } origin)
                    return null;

                // Authoritative SharePoint list reads (GUID keys) hold decoded folder paths that can contain literal
                // "%20"; unresolved markup references (NamedList) may already be percent-encoded and must be decoded
                // once per segment so "%20" is not double-escaped to "%2520".
                return origin + EscapePath(Name, unescapeSegmentsFirst: Key.AsList() is null);
            }

            if (Key.AsList() is { } list && WebBaseUrl(WhereItLives) is { } webBase)
                return $"{webBase}/_layouts/15/listedit.aspx?List=%7B{list.List:D}%7D";

            return null;
        }
    }
}

/// <summary>A view of a SharePoint list or library (<see cref="DependencyTypes.ListView"/>).</summary>
internal sealed record ListViewDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives,
    string? ViewUrl = null)
    : Dependency(
        Key, DependencyGroups.ListsAndViews, DependencyTypes.ListView, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url
    {
        get
        {
            string? captured = ViewUrl?.Trim();
            if (!string.IsNullOrEmpty(captured) && captured.StartsWith('/'))
                return OriginOf(WhereItLives) is { } origin ? origin + EscapePath(captured) : null;

            if (WebBaseUrl(WhereItLives) is { } webBase &&
                ResolveListId(ContainerKey, Key, "view") is Guid listId &&
                TryParseGuid(Name, out Guid viewId))
            {
                return $"{webBase}/_layouts/15/ViewEdit.aspx?List=%7B{listId:D}%7D&View=%7B{viewId:D}%7D";
            }

            return null;
        }
    }
}

/// <summary>A content type (<see cref="DependencyTypes.ContentType"/>).</summary>
internal sealed record ContentTypeDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.ListsAndViews, DependencyTypes.ContentType, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url
    {
        get
        {
            string ctype = Name.Trim();
            if (WebBaseUrl(WhereItLives) is not { } webBase || ctype.Length == 0 || ctype == WhereItLives.NotApplicable)
                return null;

            string escaped = Uri.EscapeDataString(ctype);
            return ResolveListId(ContainerKey, Key, "ctype") is Guid listId
                ? $"{webBase}/_layouts/15/ManageContentType.aspx?ctype={escaped}&List=%7B{listId:D}%7D"
                : $"{webBase}/_layouts/15/ManageContentType.aspx?ctype={escaped}";
        }
    }
}

/// <summary>A SharePoint list or site column (<see cref="DependencyTypes.Column"/>).</summary>
internal sealed record ColumnDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.Columns, DependencyTypes.Column, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url
    {
        get
        {
            if (WebBaseUrl(WhereItLives) is not { } webBase)
                return null;

            string field = Name.Trim();
            if (ResolveListId(ContainerKey, Key, "column") is Guid listId &&
                field.Length > 0 && field != WhereItLives.NotApplicable)
            {
                return $"{webBase}/_layouts/15/FldEdit.aspx?List=%7B{listId:D}%7D&Field={Uri.EscapeDataString(field)}";
            }

            return $"{webBase}/_layouts/15/mngfield.aspx";
        }
    }
}

/// <summary>An activated web or site collection feature (<see cref="DependencyTypes.Feature"/>).</summary>
internal sealed record FeatureDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.Features, DependencyTypes.Feature, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url
    {
        get
        {
            bool isSiteScoped = ContainerKey?.Value.StartsWith("site:", StringComparison.Ordinal) == true ||
                                (ContainerKey is null && Key.Value.StartsWith("site:", StringComparison.Ordinal));
            if (isSiteScoped)
                return SiteBaseUrl(WhereItLives) is { } siteBase ? $"{siteBase}/_layouts/15/ManageFeatures.aspx?Scope=Site" : null;

            return WebBaseUrl(WhereItLives) is { } webBase ? $"{webBase}/_layouts/15/ManageFeatures.aspx" : null;
        }
    }
}

/// <summary>A web setting such as MasterUrl or AlternateCssUrl (<see cref="DependencyTypes.WebSetting"/>).</summary>
internal sealed record WebSettingDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.WebSettingsAndNavigation, DependencyTypes.WebSetting, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url
    {
        get
        {
            if (WebBaseUrl(WhereItLives) is not { } webBase)
                return null;

            string setting = Name.Trim();
            return string.Equals(setting, "MasterUrl", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(setting, "CustomMasterUrl", StringComparison.OrdinalIgnoreCase)
                ? $"{webBase}/_layouts/15/ChangeSiteMasterPage.aspx"
                : $"{webBase}/_layouts/15/settings.aspx";
        }
    }
}

/// <summary>A web navigation menu (<see cref="DependencyTypes.NavigationMenu"/>).</summary>
internal sealed record NavigationMenuDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.WebSettingsAndNavigation, DependencyTypes.NavigationMenu, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url
    {
        get
        {
            if (WebBaseUrl(WhereItLives) is not { } webBase)
                return null;

            if (Name.Contains("Top", StringComparison.OrdinalIgnoreCase))
                return $"{webBase}/_layouts/15/topnav.aspx";
            if (Name.Contains("QuickLaunch", StringComparison.OrdinalIgnoreCase))
                return $"{webBase}/_layouts/15/quiklnch.aspx";
            return $"{webBase}/_layouts/15/AreaNavigationSettings.aspx";
        }
    }
}

/// <summary>A user custom action on a list, web or site collection (<see cref="DependencyTypes.CustomAction"/>).</summary>
internal sealed record CustomActionDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.CustomActions, DependencyTypes.CustomAction, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url
    {
        get
        {
            if (ResolveListId(ContainerKey, Key, "action") is Guid listId)
                return WebBaseUrl(WhereItLives) is { } listWebBase ? $"{listWebBase}/_layouts/15/listedit.aspx?List=%7B{listId:D}%7D" : null;

            bool isSiteScoped = ContainerKey?.Value.StartsWith("site:", StringComparison.Ordinal) == true ||
                                (ContainerKey is null && Key.Value.StartsWith("site:", StringComparison.Ordinal));
            if (isSiteScoped)
                return SiteBaseUrl(WhereItLives) is { } siteBase ? $"{siteBase}/_layouts/15/settings.aspx" : null;

            return WebBaseUrl(WhereItLives) is { } webBase ? $"{webBase}/_layouts/15/settings.aspx" : null;
        }
    }
}

/// <summary>A web part zone hosted inside a page, page layout, or master page (<see cref="DependencyTypes.WebPartZone"/>).</summary>
internal sealed record WebPartZoneDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.WebParts, DependencyTypes.WebPartZone, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url => ResolveHostingFileUrl(Key, Origin, WhereItLives);
}

/// <summary>A web part hosted on a page (<see cref="DependencyTypes.WebPart"/>).</summary>
internal sealed record WebPartDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.WebParts, DependencyTypes.WebPart, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url => ResolveHostingFileUrl(Key, Origin, WhereItLives);
}

/// <summary>HTML content stored in a page field or web part (<see cref="DependencyTypes.HtmlContent"/>).</summary>
internal sealed record HtmlContentDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.PageContentAndFiles, DependencyTypes.HtmlContent, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url => ResolveHostingFileUrl(Key, Origin, WhereItLives);
}

/// <summary>A .NET page handler class (<see cref="DependencyTypes.PageHandler"/>); has no navigable URL.</summary>
internal sealed record PageHandlerDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.ServerControls, DependencyTypes.PageHandler, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url => null;
}

/// <summary>A .NET assembly reference (<see cref="DependencyTypes.Assembly"/>); has no navigable URL.</summary>
internal sealed record AssemblyDependency(
    DependencyKey Key,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives)
    : Dependency(
        Key, DependencyGroups.ServerControls, DependencyTypes.Assembly, TypeDetail, Origin, ContainerKey,
        Name, DisplayName, ReadState, CustomizedPageStatus, Length, SourceSha256, WhereItLives)
{
    public override string? Url => null;
}

/// <summary>One reference as written. A dependency named twice has two references.</summary>
/// <param name="FromKey">The dependency that holds the reference.</param>
/// <param name="ToKey">The dependency it names.</param>
/// <param name="FoundIn">Where it was found, one of <see cref="FoundInValues.All"/>.</param>
/// <param name="Attribute">The attribute, field or property that holds it; empty when SharePoint gave it.</param>
/// <param name="ReferenceAsWritten">The reference as it stands in the source.</param>
/// <param name="Line">The 1-based line in the markup, or 0.</param>
/// <param name="Occurrence">Which of the references written alike on that line this is, counted from 1.</param>
internal sealed record Reference(
    DependencyKey FromKey,
    DependencyKey ToKey,
    string FoundIn,
    string Attribute,
    string ReferenceAsWritten,
    int Line,
    int Occurrence = 1);

/// <summary>One dependency a listed page reached.</summary>
/// <param name="PageKey">The listed page.</param>
/// <param name="DependencyKey">The dependency.</param>
/// <param name="Depth">The number of references on the shortest path from the page.</param>
/// <param name="AppliesThrough">
/// "Page" when the page owns the whole path, otherwise the type of the first shared dependency on it: a page layout,
/// master page, list or library, web or site collection.
/// </param>
internal sealed record PageDependency(
    DependencyKey PageKey,
    DependencyKey DependencyKey,
    int Depth,
    string AppliesThrough,
    DependencyKey? ParentKey = null);

/// <summary>One page of the page list.</summary>
/// <param name="PageKey">Its key.</param>
/// <param name="Url">The URL as listed.</param>
/// <param name="PageUrl">The server-relative URL.</param>
/// <param name="SiteUrl">The site collection URL, when the page was read.</param>
/// <param name="WebUrl">The relative URL of its web, when the page was read.</param>
/// <param name="PageType">The tool's page type, when the page was read.</param>
/// <param name="ReadState">How far the page was read; TooLarge when its dependencies are over the limit per page.</param>
internal sealed record ListedPage(
    DependencyKey PageKey,
    string Url,
    string PageUrl,
    string SiteUrl,
    string WebUrl,
    string PageType,
    ReadState ReadState);

/// <summary>Everything the listed pages are built from, sorted so that the same answers give the same graph.</summary>
/// <param name="Pages">The listed pages.</param>
/// <param name="Dependencies">Every dependency, listed pages included, by key.</param>
/// <param name="References">Every reference as written.</param>
/// <param name="PageDependencies">What each listed page reached.</param>
/// <param name="PatternVersion">The version of the reference patterns the walk used.</param>
internal sealed record DependencyGraph(
    IReadOnlyList<ListedPage> Pages,
    IReadOnlyList<Dependency> Dependencies,
    IReadOnlyList<Reference> References,
    IReadOnlyList<PageDependency> PageDependencies,
    int PatternVersion);

/// <summary>The limits of a walk.</summary>
/// <param name="DependenciesPerPage">Over this many distinct dependencies the walk of a page stops and the page is TooLarge.</param>
/// <param name="ReferencesPerPage">Over this many references scanned from one read or reached from a page the walk stops and the page or source is TooLarge.</param>
/// <param name="ReferenceCharsPerPage">Over this many total reference-value characters scanned from one read or reached from a page the walk stops and the page or source is TooLarge.</param>
internal sealed record WalkLimits(
    int DependenciesPerPage = 2000,
    int ReferencesPerPage = 5000,
    int ReferenceCharsPerPage = 512 * 1024)
{
    /// <summary>The largest file a source reads as text, in bytes. A larger file is TooLarge and not read in part.</summary>
    internal const long MaximumSourceBytes = 4L * 1024 * 1024;

    /// <summary>The limits used unless a test says otherwise.</summary>
    internal static readonly WalkLimits Default = new();
}
