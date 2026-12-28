#nullable enable
using PnP.Scanning.Core.PageDependencies;
using Xunit;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>Proves how a page list file is read: what counts as a page, what is left out and what is refused.</summary>
public sealed class PageListTests
{
    private const string Home = "https://contoso.sharepoint.com/sites/marketing/SitePages/Home.aspx";
    private const string About = "https://contoso.sharepoint.com/sites/marketing/SitePages/About.aspx";
    private const string News = "https://contoso.sharepoint.com/sites/marketing/news/SitePages/Home.aspx";

    /// <summary>Blank lines and lines starting with # are left out; pages are trimmed and keep their order.</summary>
    [Fact]
    public void Blank_lines_and_comments_are_left_out()
    {
        PageList list = PageList.Parse(["# pages to analyze", "", "  " + About + "  ", "\t", Home]);

        Assert.Equal(new[] { About, Home }, list.Pages);
    }

    /// <summary>Every line that is not an absolute page URL is named by its number.</summary>
    [Fact]
    public void Lines_that_are_not_page_urls_are_named()
    {
        FormatException error = Assert.Throws<FormatException>(() => PageList.Parse(
            [Home, "SitePages/About.aspx", "ftp://contoso.sharepoint.com/a.aspx", About, "not a page"]));

        Assert.Contains("3 line(s)", error.Message);
        Assert.Contains("line 2, 3, 5.", error.Message);
    }

    /// <summary>A list with no page is refused.</summary>
    [Fact]
    public void A_list_without_pages_is_refused()
    {
        Assert.Throws<FormatException>(() => PageList.Parse(["# nothing yet", ""]));
    }

    /// <summary>An optional explicit limit counts distinct pages; by default lists of more than 100 pages are accepted.</summary>
    [Fact]
    public void The_limit_counts_distinct_pages_and_default_has_no_100_page_cap()
    {
        PageList list = PageList.Parse([Home, Home.ToUpperInvariant(), About, News], limit: 3);
        Assert.Equal(4, list.Pages.Count);

        FormatException error = Assert.Throws<FormatException>(() => PageList.Parse(
            [Home, About, News, "https://contoso.sharepoint.com/sites/marketing/SitePages/Team.aspx"],
            limit: 3));
        Assert.Contains("more than 3 pages", error.Message);

        string[] large = Enumerable.Range(1, 250)
            .Select(i => $"https://contoso.sharepoint.com/sites/marketing/SitePages/Page{i}.aspx")
            .ToArray();
        PageList parsedLarge = PageList.Parse(large);
        Assert.Equal(250, parsedLarge.Pages.Count);
        Assert.Equal(250, parsedLarge.TotalEntries);
    }

    /// <summary>A page list file is read line by line.</summary>
    [Fact]
    public void A_page_list_file_is_read()
    {
        string file = Path.Combine(Path.GetTempPath(), "page-list-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllLines(file, new[] { "# listed pages", Home, News });
            Assert.Equal(new[] { Home, News }, PageList.Read(file).Pages);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
