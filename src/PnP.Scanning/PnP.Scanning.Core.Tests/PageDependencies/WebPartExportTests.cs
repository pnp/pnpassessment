#nullable enable
using PnP.Scanning.Core.PageDependencies;
using Xunit;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>Proves both web part export formats give their type and properties.</summary>
public sealed class WebPartExportTests
{
    /// <summary>A .webpart export names properties by attribute.</summary>
    [Fact]
    public void Reads_a_webpart_export()
    {
        const string export =
            "<webParts><webPart xmlns=\"http://schemas.microsoft.com/WebPart/v3\"><metaData>" +
            "<type name=\"Microsoft.SharePoint.WebPartPages.XsltListViewWebPart, Microsoft.SharePoint, Version=16.0.0.0\" />" +
            "</metaData><data><properties>" +
            "<property name=\"Title\" type=\"string\">Tasks</property>" +
            "<property name=\"JSLink\" type=\"string\">~site/SiteAssets/a.js</property>" +
            "<property name=\"title\" type=\"string\">Second title</property>" +
            "</properties></data></webPart></webParts>";

        Assert.Equal("Microsoft.SharePoint.WebPartPages.XsltListViewWebPart", WebPartExport.TypeName(export));
        Assert.Equal("XsltListViewWebPart", WebPartExport.ShortTypeName(WebPartExport.TypeName(export)));
        IReadOnlyDictionary<string, string> properties = WebPartExport.Properties(export);
        Assert.Equal("Tasks", properties["TITLE"]);
        Assert.Equal("~site/SiteAssets/a.js", properties["JSLink"]);
    }

    /// <summary>A .dwp export writes properties as elements, content included.</summary>
    [Fact]
    public void Reads_a_dwp_export()
    {
        const string export =
            "<WebPart xmlns=\"http://schemas.microsoft.com/WebPart/v2\"><Title>Intro</Title>" +
            "<TypeName>Microsoft.SharePoint.WebPartPages.ContentEditorWebPart</TypeName>" +
            "<ContentLink xmlns=\"http://schemas.microsoft.com/WebPart/v2/ContentEditor\">/sites/a/intro.html</ContentLink>" +
            "<Content xmlns=\"http://schemas.microsoft.com/WebPart/v2/ContentEditor\"><![CDATA[<p>Hello</p>]]></Content>" +
            "</WebPart>";

        Assert.Equal("Microsoft.SharePoint.WebPartPages.ContentEditorWebPart", WebPartExport.TypeName(export));
        IReadOnlyDictionary<string, string> properties = WebPartExport.Properties(export);
        Assert.Equal("/sites/a/intro.html", properties["ContentLink"]);
        Assert.Equal("<p>Hello</p>", properties["Content"]);
    }

    /// <summary>Text that is not XML, or XML with a document type, has no properties and does not throw.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("not xml")]
    [InlineData("<WebPart><Title>cut")]
    [InlineData("<!DOCTYPE x [<!ENTITY e \"boom\">]><WebPart><Title>&e;</Title></WebPart>")]
    public void Invalid_exports_have_no_properties(string export)
    {
        Assert.Empty(WebPartExport.Properties(export));
        Assert.Equal(string.Empty, WebPartExport.TypeName(export));
    }
}
