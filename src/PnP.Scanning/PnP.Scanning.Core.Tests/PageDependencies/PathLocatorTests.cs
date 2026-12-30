#nullable enable
using PnP.Scanning.Core.PageDependencies;
using Xunit;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>Proves every path form SharePoint markup writes resolves to the right target.</summary>
public sealed class PathLocatorTests
{
    private const string Folder = "/sites/marketing/_catalogs/masterpage";

    /// <summary>Tokens, expressions, absolute, protocol-relative and relative forms.</summary>
    [Theory]
    [InlineData("~site/SiteAssets/a.js", null, "Site", "/sites/marketing/SiteAssets/a.js")]
    [InlineData("~sitecollection/Style Library/a.css", null, "Site", "/sites/marketing/Style Library/a.css")]
    [InlineData("~SiteCollection/Style%20Library/a.css?rev=1#x", null, "Site", "/sites/marketing/Style Library/a.css")]
    [InlineData("<% $SPUrl:~sitecollection/Style Library/b.css %>", null, "Site", "/sites/marketing/Style Library/b.css")]
    [InlineData("<% $SPUrl:~sitecollection/Style%20Library/Brand.css %>", null, "Site", "/sites/marketing/Style Library/Brand.css")]
    [InlineData("<% $SPUrl:~sitecollection/Style Library/100%25.css %>", null, "Site", "/sites/marketing/Style Library/100%.css")]
    [InlineData("<% $SPUrl:~sitecollection/Style Library/C%23/a.css %>", null, "Site", "/sites/marketing/Style Library/C#/a.css")]
    [InlineData("Price%2520List/a.png", null, "Site", "/sites/marketing/_catalogs/masterpage/Price%20List/a.png")]
    [InlineData("~masterurl/default.master", null, "Site", "/sites/marketing/_catalogs/masterpage/seattle.master")]
    [InlineData("~masterurl/custom.master", null, "Site", "/sites/marketing/_catalogs/masterpage/brand.master")]
    [InlineData("brand.css", null, "Site", "/sites/marketing/_catalogs/masterpage/brand.css")]
    [InlineData("../../Style Library/./c.css", null, "Site", "/sites/marketing/Style Library/c.css")]
    [InlineData("/sites/other//SiteAssets/d.png", null, "Site", "/sites/other/SiteAssets/d.png")]
    [InlineData("https://contoso.sharepoint.com/sites/marketing/SiteAssets/e.png", null, "Site", "/sites/marketing/SiteAssets/e.png")]
    [InlineData("HTTPS://CONTOSO.SHAREPOINT.COM/sites/marketing/f.png", null, "Site", "/sites/marketing/f.png")]
    [InlineData("//cdn.contoso-cdn.example/lib.js?v=2", null, "External", "https://cdn.contoso-cdn.example/lib.js")]
    [InlineData("http://other.example/a/b.css", null, "External", "http://other.example/a/b.css")]
    [InlineData("sp.js", "/_layouts/15", "SharePoint", "_layouts/15/sp.js")]
    [InlineData("Themable/corev15.css", "/_layouts/15", "SharePoint", "_layouts/15/Themable/corev15.css")]
    [InlineData("/_layouts/15/init.js", null, "SharePoint", "_layouts/15/init.js")]
    [InlineData("~/_controltemplates/15/Welcome.ascx", null, "SharePoint", "_controltemplates/15/Welcome.ascx")]
    [InlineData("/sites/marketing/_layouts/15/start.js", null, "SharePoint", "_layouts/15/start.js")]
    public void Resolves_every_path_form(string value, string? under, string origin, string path)
    {
        PathTarget? target = PathLocator.Locate(value, Folder, under, PageDependencyFixture.Scope);

        Assert.NotNull(target);
        Assert.Equal(Enum.Parse<Origin>(origin), target!.Origin);
        Assert.Equal(path, target.Path);
        Assert.True(PathLocator.NamesAPath(value, decoded: false));
    }

    /// <summary>
    /// A path SharePoint gives, such as the master page a web uses, is decoded: it is taken as it is named, as the
    /// master page tokens take it, so a # or % in a name is part of it. The same text written in markup is decoded once
    /// and ends at its #.
    /// </summary>
    [Theory]
    [InlineData("/sites/marketing/_catalogs/masterpage/C# Notes.master", "/sites/marketing/_catalogs/masterpage/C# Notes.master")]
    [InlineData("/sites/marketing/_catalogs/masterpage/Price%20List.master", "/sites/marketing/_catalogs/masterpage/Price%20List.master")]
    [InlineData("/sites/marketing/_catalogs/masterpage/seattle.master", "/sites/marketing/_catalogs/masterpage/seattle.master")]
    public void A_path_SharePoint_gives_is_taken_as_it_is_named(string value, string path)
    {
        PageScope scope = PageDependencyFixture.Scope with { MasterUrl = value };

        PathTarget? setting = PathLocator.Locate(value, Folder, null, scope, decoded: true);
        PathTarget? token = PathLocator.Locate("~masterurl/default.master", Folder, null, scope);

        Assert.Equal(new PathTarget(Origin.Site, path), setting);
        Assert.Equal(setting, token);
        Assert.True(PathLocator.NamesAPath(value, decoded: true));
        Assert.Equal(
            new PathTarget(Origin.Site, "/sites/marketing/_catalogs/masterpage/C"),
            PathLocator.Locate("/sites/marketing/_catalogs/masterpage/C# Notes.master", Folder, null, scope));
    }

    /// <summary>
    /// The folder of the file that holds a value is a decoded path: it is joined as it is named, so a % in a folder name
    /// is not decoded again and a # in it does not end the path. Only the value is decoded, once.
    /// </summary>
    [Theory]
    [InlineData("/sites/marketing/Shared Documents/Price%20List", "sheet.css", "/sites/marketing/Shared Documents/Price%20List/sheet.css")]
    [InlineData("/sites/marketing/Shared Documents/C# Notes", "img.png", "/sites/marketing/Shared Documents/C# Notes/img.png")]
    [InlineData("/sites/marketing/Shared Documents/C# Notes", "../Price%2520List/a%20b.png", "/sites/marketing/Shared Documents/Price%20List/a b.png")]
    public void A_folder_is_joined_as_it_is_named(string folder, string value, string path)
    {
        PathTarget? target = PathLocator.Locate(value, folder, null, PageDependencyFixture.Scope);

        Assert.NotNull(target);
        Assert.Equal((Origin.Site, path), (target!.Origin, target.Path));
    }

    /// <summary>Values that are not addresses name nothing.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("#top")]
    [InlineData("javascript:void(0)")]
    [InlineData("mailto:team@contoso.com")]
    [InlineData("<%= SPContext.Current.Web.Url %>/a.png")]
    [InlineData("{SiteUrl}/a.png")]
    [InlineData("~language/Core Styles/a.css")]
    [InlineData("~sitecollection/Style Library/~language/a.css")]
    [InlineData("~unknown/a.png")]
    [InlineData("?page=2")]
    [InlineData("data:image/png;base64,iVBORw0KGgo=")]
    [InlineData("tel:+15550100")]
    public void Values_that_are_not_addresses_name_nothing(string value)
    {
        Assert.Null(PathLocator.Locate(value, Folder, null, PageDependencyFixture.Scope));
        Assert.Null(PathLocator.Locate(value, Folder, "/_layouts/15", PageDependencyFixture.Scope, decoded: true));
        Assert.False(PathLocator.NamesAPath(value, decoded: false));
        Assert.False(PathLocator.NamesAPath(value, decoded: true));
    }

    /// <summary>A master page token resolves to nothing when the web does not say which master page it uses.</summary>
    [Fact]
    public void Master_page_token_without_a_web_setting_names_nothing()
    {
        PageScope scope = PageDependencyFixture.Scope with { CustomMasterUrl = null };
        Assert.Null(PathLocator.Locate("~masterurl/custom.master", Folder, null, scope));
    }
}
