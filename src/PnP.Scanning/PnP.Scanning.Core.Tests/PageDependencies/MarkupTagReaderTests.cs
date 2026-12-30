#nullable enable
using PnP.Scanning.Core.PageDependencies;
using Xunit;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>Proves the tag reader finds directives, server controls and HTML tags with their lines, and skips the rest.</summary>
public sealed class MarkupTagReaderTests
{
    /// <summary>Directives, controls and tags come back in document order with prefix, attributes and line.</summary>
    [Fact]
    public void Reads_directives_controls_and_tags_with_their_lines()
    {
        const string markup =
            "<%@ Page Language=\"C#\" MasterPageFile=\"~masterurl/default.master\" %>\n" +
            "<%-- <img src=\"commented.png\" /> --%>\n" +
            "<!-- <img src=\"hidden.png\" /> -->\n" +
            "<WebPartPages:WebPartZone runat=\"server\" ID=\"Left\" Title='Left zone'/>\n" +
            "<% var x = \"<img src='code.png'/>\"; %>\n" +
            "<script>var s = '<img src=\"inline-script.png\">';</script>\n" +
            "<IMG SRC=logo.png alt=\"\">";

        IReadOnlyList<MarkupTag> tags = MarkupTagReader.Read(markup);

        Assert.Equal(new[] { "Page", "WebPartZone", "script", "IMG" }, tags.Select(tag => tag.Name).ToArray());
        Assert.True(tags[0].IsDirective);
        Assert.Equal("~masterurl/default.master", tags[0].Attributes["masterpagefile"]);
        Assert.Equal(1, tags[0].Line);
        Assert.True(tags[1].IsServerControl);
        Assert.Equal("WebPartPages", tags[1].Prefix);
        Assert.Equal("Left zone", tags[1].Attributes["Title"]);
        Assert.Equal(4, tags[1].Line);
        Assert.Equal(6, tags[2].Line);
        Assert.Equal("logo.png", tags[3].Attributes["src"]);
        Assert.Equal(7, tags[3].Line);
    }

    /// <summary>An attribute that holds an expression with the same quote inside keeps the whole expression.</summary>
    [Fact]
    public void Keeps_an_expression_value_whole()
    {
        IReadOnlyList<MarkupTag> tags = MarkupTagReader.Read(
            "<SharePoint:CssRegistration Name=\"<% $SPUrl:~sitecollection/Style Library/a.css %>\" runat=\"server\" />");

        MarkupTag tag = Assert.Single(tags);
        Assert.Equal("<% $SPUrl:~sitecollection/Style Library/a.css %>", tag.Attributes["Name"]);
        Assert.Equal("server", tag.Attributes["runat"]);
    }

    /// <summary>Markup that is cut off gives the tags before the cut and never throws.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("<")]
    [InlineData("<img src=\"a.png")]
    [InlineData("<%@ Page")]
    [InlineData("<script>never closed")]
    public void Cut_markup_never_throws(string markup)
    {
        IReadOnlyList<MarkupTag> tags = MarkupTagReader.Read(markup);
        Assert.True(tags.Count <= 1);
    }
}
