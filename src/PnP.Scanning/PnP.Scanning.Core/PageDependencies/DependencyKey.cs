#nullable enable
namespace PnP.Scanning.Core.PageDependencies;

/// <summary>
/// The key of a dependency. It depends only on what the dependency is, never on which page reached it or in what
/// order, so one dependency is one row however many pages use it. Names and paths are lower case, so references that
/// differ only in case meet. Where the dependency is read, the key is also the identity of what the read stored.
/// </summary>
/// <param name="Value">The key text.</param>
internal readonly record struct DependencyKey(string Value) : IComparable<DependencyKey>
{
    /// <summary>A page or file of the tenant, by host and server-relative path.</summary>
    internal static DependencyKey File(string host, string path) =>
        new($"file:{host.ToLowerInvariant()}{path.ToLowerInvariant()}");

    /// <summary>A file of SharePoint itself, by its path from the SharePoint folder, such as _layouts/15/init.js.</summary>
    internal static DependencyKey SharePoint(string path) => new($"sharepoint:{path.ToLowerInvariant()}");

    /// <summary>An address on another host.</summary>
    internal static DependencyKey External(string address) => new($"external:{address.ToLowerInvariant()}");

    /// <summary>A site collection.</summary>
    internal static DependencyKey Site(Guid site) => new($"site:{site:D}");

    /// <summary>A web.</summary>
    internal static DependencyKey Web(Guid site, Guid web) => new($"web:{site:D}:{web:D}");

    /// <summary>A list or library by id.</summary>
    internal static DependencyKey List(Guid site, Guid web, Guid list) => new($"list:{site:D}:{web:D}:{list:D}");

    /// <summary>A list or library named by a title or URL that the web does not have.</summary>
    internal static DependencyKey NamedList(Guid site, Guid web, string name) =>
        new($"list:{site:D}:{web:D}:name:{name.ToLowerInvariant()}");

    /// <summary>A page handler, by its type name.</summary>
    internal static DependencyKey Handler(string typeName) => new($"handler:{typeName.ToLowerInvariant()}");

    /// <summary>An assembly, by its name.</summary>
    internal static DependencyKey Assembly(string name) => new($"assembly:{name.ToLowerInvariant()}");

    /// <summary>Something held inside this dependency: a web part zone, web part, column, feature and the like.</summary>
    internal DependencyKey Child(string segment, string id) => new($"{Value}/{segment}:{id.ToLowerInvariant()}");

    /// <summary>The host and server-relative path of a page or file of the tenant; null for another key.</summary>
    internal (string Host, string Path)? AsFile()
    {
        if (!Value.StartsWith("file:", StringComparison.Ordinal))
            return null;

        int slash = Value.IndexOf('/', 5);
        return slash <= 5 ? null : (Value[5..slash], Value[slash..]);
    }

    /// <summary>The id of a site collection; null for another key.</summary>
    internal Guid? AsSite() =>
        Ids("site:", 1) is [Guid site] ? site : null;

    /// <summary>The ids of a web; null for another key.</summary>
    internal (Guid Site, Guid Web)? AsWeb() =>
        Ids("web:", 2) is [Guid site, Guid web] ? (site, web) : null;

    /// <summary>The ids of a list or library read by id; null for another key, a list named but not found included.</summary>
    internal (Guid Site, Guid Web, Guid List)? AsList() =>
        Ids("list:", 3) is [Guid site, Guid web, Guid list] ? (site, web, list) : null;

    /// <summary>Orders keys by ordinal comparison of their text.</summary>
    public int CompareTo(DependencyKey other) => string.CompareOrdinal(Value, other.Value);

    /// <summary>The key text.</summary>
    public override string ToString() => Value;

    // The ids of a key made of a prefix and exactly that many ids, separated by colons.
    private Guid[]? Ids(string prefix, int count)
    {
        if (!Value.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        string[] parts = Value[prefix.Length..].Split(':');
        if (parts.Length != count)
            return null;

        Guid[] ids = new Guid[count];
        for (int index = 0; index < count; index++)
        {
            if (!Guid.TryParseExact(parts[index], "D", out ids[index]))
                return null;
        }

        return ids;
    }
}

/// <summary>A listed page: its key, and the host and server-relative path SharePoint is asked for.</summary>
/// <param name="Key">The key of the page.</param>
/// <param name="Host">The host.</param>
/// <param name="Path">The server-relative path, decoded.</param>
internal sealed record PageAddress(DependencyKey Key, string Host, string Path)
{
    /// <summary>The address of an absolute http or https page URL; null for anything else.</summary>
    internal static PageAddress? Of(string? url)
    {
        if (!Uri.TryCreate(url?.Trim() ?? string.Empty, UriKind.Absolute, out Uri? address) ||
            (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
            return null;

        string path = PathLocator.Normalize(Uri.UnescapeDataString(address.AbsolutePath));
        return new PageAddress(DependencyKey.File(address.Host, path), address.Host, path);
    }
}
