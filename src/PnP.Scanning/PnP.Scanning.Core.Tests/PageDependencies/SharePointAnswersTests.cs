#nullable enable
using System.Net;
using System.Text;
using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.PageDependencies.Collection;
using Xunit;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>
/// Proves what the SharePoint reads decide offline: where the web of an address is looked for, which library holds a
/// file, the tool's page type, the text of a file, how values are written, and the read state of a failure.
/// </summary>
public sealed class SharePointAnswersTests
{
    /// <summary>The web of an address is looked for from its folder up to the host root, deepest first.</summary>
    [Fact]
    public void The_web_of_a_folder_is_looked_for_from_the_folder_up()
    {
        Assert.Equal(
            new[] { "/sites/marketing/SitePages", "/sites/marketing", "/sites", "/" },
            SharePointAnswers.FoldersUp("/sites/marketing/SitePages"));
        Assert.Equal(new[] { "/news", "/" }, SharePointAnswers.FoldersUp("/news/"));
        Assert.Equal(new[] { "/" }, SharePointAnswers.FoldersUp(""));
    }

    /// <summary>A web's relative URL is written the way the tool's other tables write it.</summary>
    [Theory]
    [InlineData("/sites/marketing", "/sites/marketing", "/")]
    [InlineData("/sites/marketing", "/sites/marketing/news", "/news")]
    [InlineData("", "", "/")]
    [InlineData("", "/news", "/news")]
    public void A_web_url_is_relative_to_its_site_collection(string sitePath, string webPath, string expected)
    {
        Assert.Equal(expected, SharePointAnswers.WebUrlWithin(sitePath, webPath));
    }

    /// <summary>The absolute URL of a web, from the site collection URL and the relative web URL.</summary>
    [Fact]
    public void A_web_address_joins_the_site_collection_and_the_web()
    {
        Assert.Equal(
            "https://contoso.sharepoint.com/sites/marketing",
            SharePointAnswers.WebAddress(new WebLocation("https://contoso.sharepoint.com/sites/marketing/", "/")));
        Assert.Equal(
            "https://contoso.sharepoint.com/sites/marketing/news",
            SharePointAnswers.WebAddress(new WebLocation("https://contoso.sharepoint.com/sites/marketing", "/news")));
    }

    /// <summary>The library of a file is the deepest list whose root folder holds it, without regard to case.</summary>
    [Fact]
    public void The_library_of_a_file_is_the_deepest_list_that_holds_it()
    {
        ListEntry pages = new(Guid.NewGuid(), "Site Pages", "/sites/marketing/SitePages");
        ListEntry gallery = new(Guid.NewGuid(), "Master Page Gallery", "/sites/marketing/_catalogs/masterpage");
        ListEntry nested = new(Guid.NewGuid(), "Nested", "/sites/marketing/SitePages/Archive");
        ListEntry[] lists = [pages, gallery, nested];

        Assert.Equal(pages, SharePointAnswers.LibraryOf("/sites/marketing/sitepages/Home.aspx", lists));
        Assert.Equal(nested, SharePointAnswers.LibraryOf("/sites/marketing/SitePages/Archive/Old.aspx", lists));
        Assert.Equal(gallery, SharePointAnswers.LibraryOf("/sites/marketing/_catalogs/masterpage/seattle.master", lists));
        Assert.Null(SharePointAnswers.LibraryOf("/sites/marketing/default.aspx", lists));
        Assert.Null(SharePointAnswers.LibraryOf("/sites/marketing/SitePagesOld/Home.aspx", lists));
    }

    /// <summary>
    /// A page with a list item is classified as the Pages component classifies it; a page without one by the template
    /// it was provisioned from, and a list view or form is an ASPXPage.
    /// </summary>
    [Theory]
    [InlineData("HTML_x0020_File_x0020_Type", "SharePoint.WebPartPage.Document", null, "WebPartPage")]
    [InlineData("WikiField", "<div>Welcome</div>", null, "WikiPage")]
    [InlineData("ContentTypeId", "0x010100C568DB52D9D0A14D9B2FDCC96666E9F2007948130EC3DB064584E219954237AF3900", null, "PublishingPage")]
    [InlineData(null, null, @"SiteTemplates\STS\default.aspx", "WebPartPage")]
    [InlineData(null, null, null, "ASPXPage")]
    [InlineData(null, null, @"pages\viewpage.aspx", "ASPXPage")]
    public void Pages_have_the_tools_page_type(string? field, string? value, string? setupPath, string expected)
    {
        IReadOnlyDictionary<string, string>? fields = field is null
            ? null
            : new Dictionary<string, string> { [field] = value!, ["Title"] = "Home" };

        Assert.Equal(expected, SharePointAnswers.PageTypeOf(fields, setupPath));
    }

    /// <summary>
    /// A page's list item as the Pages component reads it is classified with the Pages component's expression. A field
    /// without a value is kept, as it decides too: an empty BSN makes a page without wiki content a WikiPage.
    /// </summary>
    [Theory]
    [InlineData("HTML_x0020_File_x0020_Type", "SharePoint.WebPartPage.Document", "WebPartPage")]
    [InlineData("ClientSideApplicationId", "b6917cb1-93a0-4b97-a84d-7cf49975d4ec", "ModernPage")]
    [InlineData("WikiField", "<div>Welcome</div>", "WikiPage")]
    [InlineData("BSN", "", "WikiPage")]
    [InlineData("BSN", "1", "ASPXPage")]
    [InlineData("File_x0020_Type", "aspx", "ASPXPage")]
    [InlineData("ContentTypeId", "0x01010007FF3E057FA8AB4AA42FCB67B453FFC100E214EEE741181F4E9F7ACC43278EE811", "PublishingPage")]
    public void A_list_item_read_as_the_pages_component_reads_it_has_its_page_type(
        string field,
        string value,
        string expected)
    {
        Dictionary<string, SourceField> item = new(StringComparer.Ordinal)
        {
            ["ID"] = SourceField.Of("Int32", 7),
            ["FileRef"] = SourceField.Of("String", "/sites/marketing/Shared Documents/Report.aspx"),
            ["HTML_x0020_File_x0020_Type"] = SourceField.Of("String", null),
            [field] = SourceField.Of("String", value)
        };

        Assert.Equal(expected, SharePointAnswers.PageTypeOf(item));
    }

    /// <summary>
    /// The template a file was provisioned from is read whether SharePoint writes its property name as is or with its
    /// underscores escaped. A file without one has none.
    /// </summary>
    [Theory]
    [InlineData("vti_setuppath")]
    [InlineData("vti_x005f_setuppath")]
    [InlineData("VTI_SETUPPATH")]
    public void The_template_of_a_file_is_read_under_either_spelling(string name)
    {
        Dictionary<string, object?> properties = new(StringComparer.Ordinal)
        {
            ["vti_x005f_author"] = "someone",
            [name] = @"1033\STS\doctemp\smartpgs\spstd2.aspx"
        };

        string? setupPath = SharePointAnswers.SetupPathOf(properties);

        Assert.Equal(@"1033\STS\doctemp\smartpgs\spstd2.aspx", setupPath);
        Assert.Equal("WebPartPage", SharePointAnswers.PageTypeOf(null, setupPath));
        Assert.Null(SharePointAnswers.SetupPathOf(new Dictionary<string, object?> { ["vti_x005f_setuppath"] = "" }));
        Assert.Null(SharePointAnswers.SetupPathOf(new Dictionary<string, object?> { ["vti_author"] = "someone" }));
    }

    /// <summary>
    /// Web parts are read for wiki, web part and publishing pages, and for a page without a list item unless it is a
    /// list view or form.
    /// </summary>
    [Theory]
    [InlineData("WikiPage", true, null, "WikiPage")]
    [InlineData("WebPartPage", true, null, "WebPartPage")]
    [InlineData("PublishingPage", true, null, "PublishingPage")]
    [InlineData("ASPXPage", true, null, null)]
    [InlineData("ASPXPage", false, null, "WebPartPage")]
    [InlineData("WebPartPage", false, @"SiteTemplates\STS\default.aspx", "WebPartPage")]
    [InlineData("ASPXPage", false, @"pages\form.aspx", null)]
    public void Web_parts_are_read_as_the_pages_component_reads_them(
        string pageType,
        bool hasItem,
        string? setupPath,
        string? expected)
    {
        Assert.Equal(expected, SharePointAnswers.WebPartsReadAs(pageType, hasItem, setupPath));
    }

    /// <summary>Text is UTF-8 unless a byte order mark says otherwise; the hash is of the bytes.</summary>
    [Fact]
    public void Text_and_hash_come_from_the_bytes()
    {
        Assert.Equal("<%@ Page %>é", SharePointAnswers.Text(Encoding.UTF8.GetBytes("<%@ Page %>é")));
        Assert.Equal("<%@ Page %>é", SharePointAnswers.Text([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("<%@ Page %>é")]));
        Assert.Equal("<%@ Page %>é", SharePointAnswers.Text([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("<%@ Page %>é")]));
        Assert.Equal(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            SharePointAnswers.Sha256(Encoding.ASCII.GetBytes("abc")));
    }

    /// <summary>Text is read up to 4 MiB; a larger file keeps its facts only.</summary>
    [Fact]
    public void Text_is_read_up_to_the_size_limit()
    {
        Assert.False(SharePointAnswers.IsOverTheLimit(WalkLimits.MaximumSourceBytes));
        Assert.True(SharePointAnswers.IsOverTheLimit(WalkLimits.MaximumSourceBytes + 1));
        Assert.Contains("4 MiB", SharePointAnswers.OverTheLimit);
    }

    /// <summary>
    /// Values are written as text: a URL without its description, a lookup by its value or id, a date in round-trip
    /// form, several values joined. People are left out.
    /// </summary>
    [Fact]
    public void Values_are_written_as_text_and_people_are_left_out()
    {
        Assert.Null(SharePointAnswers.Value(null));
        Assert.Equal("text", SharePointAnswers.Value("text"));
        Assert.Equal(
            "/sites/marketing/_catalogs/masterpage/ArticleLeft.aspx",
            SharePointAnswers.Value(new Microsoft.SharePoint.Client.FieldUrlValue
            {
                Url = "/sites/marketing/_catalogs/masterpage/ArticleLeft.aspx",
                Description = "Article page with image on left"
            }));
        Assert.Equal("7", SharePointAnswers.Value(new Microsoft.SharePoint.Client.FieldLookupValue { LookupId = 7 }));
        Assert.Null(SharePointAnswers.Value(new Microsoft.SharePoint.Client.FieldUserValue { LookupId = 12 }));
        Assert.Equal("2026-12-17T08:30:00.0000000Z", SharePointAnswers.Value(new DateTime(2026, 12, 17, 8, 30, 0, DateTimeKind.Utc)));
        Assert.Equal("True", SharePointAnswers.Value(true));
        Assert.Equal("1.5", SharePointAnswers.Value(1.5));
        Assert.Equal("22222222-2222-4222-8222-222222222222", SharePointAnswers.Value(new Guid("22222222-2222-4222-8222-222222222222")));
        Assert.Equal("a; b", SharePointAnswers.Value(new[] { "a", "b" }));
        Assert.Equal("{\"Label\":\"News\"}", SharePointAnswers.Value(new Dictionary<string, object> { ["Label"] = "News" }));

        IReadOnlyDictionary<string, string> values = SharePointAnswers.Values(
            ("Title", "Home"),
            ("Author", new Microsoft.SharePoint.Client.FieldUserValue { LookupId = 12 }),
            ("Comments", ""),
            ("ArticleStartDate", null),
            ("PublishingPageLayout", new Microsoft.SharePoint.Client.FieldUrlValue { Url = "/layout.aspx", Description = "Layout" }));
        Assert.Equal(new[] { "PublishingPageLayout", "Title" }, values.Keys);
        Assert.Equal("/layout.aspx", values["PublishingPageLayout"]);
    }

    /// <summary>A web's template is written as SharePoint names it, and a view's XSL file is found in its schema.</summary>
    [Fact]
    public void Templates_and_view_xsl_links_are_read_from_what_SharePoint_gives()
    {
        Assert.Equal("STS#0", SharePointAnswers.TemplateOf("STS", 0));
        Assert.Equal("BLOG#0", SharePointAnswers.TemplateOf("BLOG", 0));
        Assert.Equal(
            "/Style Library/XSL Style Sheets/custom.xsl",
            SharePointAnswers.XslLinkOf(
                "<View Name=\"{0B5A2C4D-1111-4111-8111-111111111111}\" Type=\"HTML\"><ViewFields /><XslLink Default=\"FALSE\">/Style Library/XSL Style Sheets/custom.xsl</XslLink></View>"));
        Assert.Null(SharePointAnswers.XslLinkOf("<View Name=\"x\"><XslLink /></View>"));
        Assert.Null(SharePointAnswers.XslLinkOf("not a view"));
        Assert.Null(SharePointAnswers.XslLinkOf(null));
    }

    /// <summary>Not found is Missing, an access error is Denied, anything else is Failed.</summary>
    [Theory]
    [InlineData(404, null, null, "Missing")]
    [InlineData(401, null, null, "Denied")]
    [InlineData(403, null, null, "Denied")]
    [InlineData(500, null, null, "Failed")]
    [InlineData(null, "System.IO.FileNotFoundException", -2147024894, "Missing")]
    [InlineData(null, "System.IO.DirectoryNotFoundException", null, "Missing")]
    [InlineData(null, "Microsoft.SharePoint.SPException", -2130575338, "Missing")]
    [InlineData(null, "System.UnauthorizedAccessException", -2147024891, "Denied")]
    [InlineData(null, "System.ArgumentException", -2147024809, "Failed")]
    public void What_SharePoint_answers_has_a_read_state(int? status, string? type, int? code, string expected)
    {
        Assert.Equal(Enum.Parse<ReadState>(expected), SharePointAnswers.StateOf(status, type, code));
    }

    /// <summary>
    /// The list item read of a file says that the file has no item only when SharePoint says the file is in no list or
    /// the item is not there. SharePoint Online's error for a file outside a list says so in any language; the general
    /// error code of SharePoint says so only with the words of that error. An access error, or any other error, leaves
    /// the item unknown.
    /// </summary>
    [Theory]
    [InlineData("Microsoft.SharePoint.SPException", -2113929210, "The object specified does not belong to a list.", true)]
    [InlineData("Microsoft.SharePoint.SPException", -2113929210, "O objeto especificado n\u00e3o pertence a uma lista.", true)]
    [InlineData("Microsoft.SharePoint.SPException", -2113929210, "Access denied.", false)]
    [InlineData("System.ArgumentException", -2113929210, "The object specified does not belong to a list.", false)]
    [InlineData("Microsoft.SharePoint.SPException", -2146232832, "O objeto especificado n\u00e3o pertence a uma lista.", false)]
    [InlineData("Microsoft.SharePoint.SPException", -2146232832, "The object specified does not belong to a list.", true)]
    [InlineData("System.IO.FileNotFoundException", -2147024894, "File Not Found.", true)]
    [InlineData("Microsoft.SharePoint.SPException", -2130575338, "Item does not exist.", true)]
    [InlineData("System.UnauthorizedAccessException", -2147024891, "Access denied.", false)]
    [InlineData("Microsoft.SharePoint.SPException", -2146232832, "Access denied.", false)]
    [InlineData("Microsoft.SharePoint.SPException", -2146232832, "Cannot complete this action.", false)]
    [InlineData("Microsoft.SharePoint.SPQueryThrottledException", -2147024860, "The attempted operation is prohibited because it exceeds the list view threshold.", false)]
    [InlineData("System.ArgumentException", -2147024809, "Value does not fall within the expected range.", false)]
    [InlineData("Microsoft.SharePoint.SPException", -2130575257, "The operation failed.", false)]
    public void Only_an_answer_without_a_list_item_says_the_file_has_none(string type, int code, string message, bool none)
    {
        Assert.Equal(none, SharePointAnswers.SaysNoListItem(type, code, message));
    }

    /// <summary>
    /// A folder is asked for at an address that keeps its name: a # in it does not start a fragment, and a % in it is
    /// not read as an escape.
    /// </summary>
    [Theory]
    [InlineData("/sites/marketing/Shared Documents/C# Notes")]
    [InlineData("/sites/marketing/Shared Documents/Price%20List")]
    [InlineData("/sites/marketing")]
    [InlineData("/")]
    public void A_folder_is_asked_for_as_it_is_named(string folder)
    {
        Uri address = SharePointAnswers.AddressOf("contoso.sharepoint.com", folder);

        Assert.Equal(("https", "contoso.sharepoint.com", ""), (address.Scheme, address.Host, address.Fragment));
        Assert.Equal(folder.TrimEnd('/') + "/", Uri.UnescapeDataString(address.AbsolutePath));
    }

    /// <summary>
    /// The web part read finds a listed page as it is named: a path that holds # stays a decoded path, and a % of any
    /// other path is written as its escape, so that reading the escapes gives the path back.
    /// </summary>
    [Theory]
    [InlineData("/sites/marketing/Shared Documents/Price%20List/Home.aspx", "/sites/marketing/Shared Documents/Price%2520List/Home.aspx", false)]
    [InlineData("/sites/marketing/Shared Documents/C# Notes/Home.aspx", "/sites/marketing/Shared Documents/C# Notes/Home.aspx", true)]
    [InlineData("/sites/marketing/SitePages/Home.aspx", "/sites/marketing/SitePages/Home.aspx", false)]
    public void Web_parts_are_read_from_the_page_as_it_is_named(string path, string passed, bool decodedPath)
    {
        string webPartPath = SharePointAnswers.WebPartPath(path);

        Assert.Equal(passed, webPartPath);
        Assert.Equal(
            decodedPath,
            PnP.Scanning.Core.ClassicPages.Collection.Page.CsomFileLocator.NeedsDecodedPath(webPartPath));
        Assert.Equal(path, decodedPath ? webPartPath : Uri.UnescapeDataString(webPartPath));
    }

    /// <summary>
    /// An error on the server whose message says access was denied is Denied, whatever its type: SharePoint answers
    /// the web parts of some pages this way. Other errors of that type are Failed.
    /// </summary>
    [Theory]
    [InlineData("Access denied.", "Denied")]
    [InlineData("Access denied. You do not have permission to perform this action or access this resource.", "Denied")]
    [InlineData("The file is not a valid web part page.", "Failed")]
    [InlineData(null, "Failed")]
    public void A_server_error_that_says_access_was_denied_is_denied(string? message, string expected)
    {
        Assert.Equal(
            Enum.Parse<ReadState>(expected),
            SharePointAnswers.StateOf(null, "Microsoft.SharePoint.WebPartPages.WebPartPageUserException", -1, message));
    }

    /// <summary>A failure keeps its read state and a reason that names it.</summary>
    [Fact]
    public void A_failure_keeps_its_state_and_reason()
    {
        Assert.Equal(ReadState.Denied, SharePointAnswers.Failure(new UnauthorizedAccessException("no access")).State);
        (ReadState missing, string reason) =
            SharePointAnswers.Failure(new HttpRequestException("not found", null, HttpStatusCode.NotFound));
        Assert.Equal(ReadState.Missing, missing);
        Assert.Contains("HTTP404", reason);
        (ReadState failed, string why) = SharePointAnswers.Failure(new InvalidOperationException("broken", new TimeoutException("slow")));
        Assert.Equal(ReadState.Failed, failed);
        Assert.Equal("InvalidOperationException: slow", why);
    }
}
