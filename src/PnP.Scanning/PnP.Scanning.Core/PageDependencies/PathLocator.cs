#nullable enable
using System.Text.RegularExpressions;

namespace PnP.Scanning.Core.PageDependencies;

/// <summary>Where a path or URL leads.</summary>
/// <param name="Origin">Site for a path of the tenant, SharePoint for SharePoint's own files, External for another host.</param>
/// <param name="Path">
/// For Site, the server-relative path, decoded and without "." or ".." segments; for SharePoint, the path from the
/// SharePoint folder, such as _layouts/15/init.js; for External, the absolute address without query or fragment.
/// </param>
internal sealed record PathTarget(Origin Origin, string Path);

internal enum ScopeTokenKind
{
    None,
    Site,
    SiteCollection,
    MasterDefault,
    MasterCustom
}

/// <summary>
/// Resolves a path or URL as SharePoint markup writes it: the tokens ~site, ~sitecollection and ~masterurl, the
/// $SPUrl expression, protocol-relative and absolute URLs, and paths relative to the file that holds them.
/// </summary>
internal static class PathLocator
{
    // The URL of the expression runs to the %> that ends it, so an escape such as %20 inside the URL is part of it.
    private static readonly Regex SiteUrlExpression = new(
        "^<%\\s*\\$SPUrl\\s*:(?<url>.*?)%>$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline,
        TimeSpan.FromSeconds(2));

    private static readonly string[] SharePointFolders = ["_layouts", "_controltemplates", "_vti_bin", "_api", "_wpresources"];

    // The tokens a path can start with.
    private static readonly string[] Tokens =
        ["~masterurl/default.master", "~masterurl/custom.master", "~sitecollection/", "~site/", "~/"];

    /// <summary>
    /// Says where a value leads, or null when the value is not an address: an anchor, a script, a mail address, an
    /// expression or a token that only SharePoint can resolve.
    /// </summary>
    /// <param name="value">The value as the markup writes it, HTML decoded: a URL escape such as %20 is still in it.</param>
    /// <param name="folder">The server-relative folder of the file that holds the value, decoded.</param>
    /// <param name="under">Where the pattern says a value that is not server-relative is looked for, or null.</param>
    /// <param name="scope">The web and site collection of the listed page.</param>
    /// <param name="decoded">
    /// True when the value is a server-relative path as SharePoint gives it, such as the master page a web uses: it is
    /// taken as it is named, as the master page tokens are.
    /// </param>
    /// <remarks>
    /// The folder, the paths of the web and site collection and the master page URLs are decoded paths, as SharePoint
    /// gives them. Only the value is decoded, once, before it is joined to one of them: a folder whose name holds % or #
    /// stays as it is named.
    /// </remarks>
    internal static PathTarget? Locate(string value, string folder, string? under, PageScope scope, bool decoded = false)
    {
        if (decoded && IsServerRelative(value.Trim()))
            return TargetOf(value.Trim());

        string? text = AddressOf(value);
        if (text is null)
            return null;

        string path;
        if (text.StartsWith("~masterurl/default.master", StringComparison.OrdinalIgnoreCase))
            path = scope.MasterUrl ?? string.Empty;
        else if (text.StartsWith("~masterurl/custom.master", StringComparison.OrdinalIgnoreCase))
            path = scope.CustomMasterUrl ?? string.Empty;
        else if (text.StartsWith("~sitecollection/", StringComparison.OrdinalIgnoreCase))
            path = scope.SitePath.TrimEnd('/') + Uri.UnescapeDataString(text["~sitecollection".Length..]);
        else if (text.StartsWith("~site/", StringComparison.OrdinalIgnoreCase))
            path = scope.WebPath.TrimEnd('/') + Uri.UnescapeDataString(text["~site".Length..]);
        else if (text.StartsWith("~/", StringComparison.Ordinal))
            path = Uri.UnescapeDataString(text[1..]);
        else if (IsWeb(text))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? address))
                return null;
            if (!string.Equals(address.Host, scope.Host, StringComparison.OrdinalIgnoreCase))
                return new PathTarget(Origin.External, address.GetLeftPart(UriPartial.Path));

            path = Uri.UnescapeDataString(address.AbsolutePath);
        }
        else if (under is not null && !text.StartsWith('/'))
        {
            // A name that is not server-relative is looked for where the pattern says, also with a folder of its
            // own: a style sheet a CssRegistration names is one of SharePoint's, not one beside the master page.
            path = under.TrimEnd('/') + "/" + Uri.UnescapeDataString(text);
        }
        else if (!text.StartsWith('/'))
        {
            path = folder.TrimEnd('/') + "/" + Uri.UnescapeDataString(text);
        }
        else
        {
            path = Uri.UnescapeDataString(text);
        }

        return path.Length == 0 ? null : TargetOf(path);
    }

    /// <summary>
    /// Whether a value can name a path, wherever it is found. A value that cannot, such as an image written inline as a
    /// data: URL, a javascript: or mailto: value, an anchor or an expression, names nothing: <see cref="Locate"/> gives
    /// null for it with any folder and scope, so a scan lets it go at once.
    /// </summary>
    /// <param name="value">The value as <see cref="Locate"/> takes it.</param>
    /// <param name="decoded">True when the value is a path as SharePoint gives it, as for <see cref="Locate"/>.</param>
    internal static bool NamesAPath(string value, bool decoded) =>
        (decoded && IsServerRelative(value.Trim())) || AddressOf(value) is not null;

    /// <summary>
    /// Identifies which page-scope token (<c>~site/</c>, <c>~sitecollection/</c>, <c>~masterurl/default.master</c>,
    /// or <c>~masterurl/custom.master</c>) begins the resolved address of <paramref name="value"/>, using the exact
    /// same <c>$SPUrl</c> unwrapping and query/fragment stripping as <see cref="Locate"/>.
    /// </summary>
    internal static ScopeTokenKind GetScopeTokenKind(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return ScopeTokenKind.None;

        string? text = AddressOf(value);
        if (text is null)
            return ScopeTokenKind.None;

        if (text.StartsWith("~masterurl/default.master", StringComparison.OrdinalIgnoreCase))
            return ScopeTokenKind.MasterDefault;
        if (text.StartsWith("~masterurl/custom.master", StringComparison.OrdinalIgnoreCase))
            return ScopeTokenKind.MasterCustom;
        if (text.StartsWith("~sitecollection/", StringComparison.OrdinalIgnoreCase))
            return ScopeTokenKind.SiteCollection;
        if (text.StartsWith("~site/", StringComparison.OrdinalIgnoreCase))
            return ScopeTokenKind.Site;

        return ScopeTokenKind.None;
    }

    /// <summary>
    /// Unwraps a SharePoint <c>&lt;% $SPUrl:... %&gt;</c> expression into its inner URL, or returns the trimmed value.
    /// </summary>
    internal static string UnwrapExpression(string value)
    {
        string text = value.Trim();
        Match expression = SiteUrlExpression.Match(text);
        return expression.Success ? expression.Groups["url"].Value.Trim() : text;
    }

    // The address a value writes, ready to resolve: the URL of a $SPUrl expression, without the query and fragment,
    // and with a scheme when it is protocol-relative. Null when the value names no path wherever it is found: empty,
    // an anchor, an expression, a token SharePoint resolves alone, or a scheme other than http and https.
    private static string? AddressOf(string value)
    {
        string text = UnwrapExpression(value);

        if (text.Length == 0 || text[0] == '#' || text.Contains("<%", StringComparison.Ordinal) || text.Contains('{') ||
            text.Contains("~language", StringComparison.OrdinalIgnoreCase))
            return null;

        // What follows a question mark or a hash is not part of the path; an escaped one, %3F or %23, is.
        int cut = text.IndexOfAny(['?', '#']);
        if (cut >= 0)
            text = text[..cut];
        if (text.Length == 0)
            return null;

        if (text.StartsWith('~'))
            return Tokens.Any(token => text.StartsWith(token, StringComparison.OrdinalIgnoreCase)) ? text : null;

        if (text.StartsWith("//", StringComparison.Ordinal))
            text = "https:" + text;

        return IsWeb(text) || !text.Contains(':') ? text : null;
    }

    private static bool IsWeb(string text) =>
        text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static bool IsServerRelative(string text) =>
        text.StartsWith('/') && !text.StartsWith("//", StringComparison.Ordinal);

    // Where a server-relative path leads: a file of SharePoint when one of its segments is a SharePoint folder, else a
    // path of the tenant.
    private static PathTarget TargetOf(string path)
    {
        path = Normalize(path);
        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        int inside = Array.FindIndex(segments, segment => SharePointFolders.Contains(segment, StringComparer.OrdinalIgnoreCase));
        return inside >= 0
            ? new PathTarget(Origin.SharePoint, string.Join('/', segments[inside..]))
            : new PathTarget(Origin.Site, path);
    }

    /// <summary>The server-relative folder of a path: everything before its last slash.</summary>
    internal static string Folder(string path)
    {
        int cut = path.LastIndexOf('/');
        return cut <= 0 ? string.Empty : path[..cut];
    }

    /// <summary>A server-relative path without "." and ".." segments and doubled slashes.</summary>
    internal static string Normalize(string path)
    {
        List<string> kept = [];
        foreach (string segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                if (kept.Count > 0)
                    kept.RemoveAt(kept.Count - 1);
            }
            else if (segment != ".")
            {
                kept.Add(segment);
            }
        }

        return "/" + string.Join('/', kept);
    }
}
