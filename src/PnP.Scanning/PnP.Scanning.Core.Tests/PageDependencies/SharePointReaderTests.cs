#nullable enable
using System.Net;
using System.Text;
using System.Xml.Linq;
using Microsoft.SharePoint.Client;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Scanners;
using Xunit;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>
/// Proves what the list item read of a page gives when its request does not reach SharePoint, with a transport whose
/// first request fails and no tenant.
/// </summary>
public sealed class SharePointReaderTests
{
    private const string Site = "https://contoso.sharepoint.com/sites/a";

    /// <summary>
    /// A list item read whose request does not reach SharePoint leaves the item unknown, with the state and reason of
    /// the failure, and the page file is read all the same on the same connection: the page row says what is not
    /// known.
    /// </summary>
    [Fact]
    public async Task A_list_item_read_that_does_not_reach_SharePoint_leaves_the_item_unknown()
    {
        FailingTransport transport = new(null);
        using HttpClient client = new(transport);
        using ClientContext csom = new(Site) { WebRequestExecutorFactory = new HttpClientWebRequestExecutorFactory(client) };
        Microsoft.SharePoint.Client.File file = csom.Web.GetFileByServerRelativeUrl("/sites/a/SitePages/home.aspx");

        SharePointReader.ItemFields fields = await SharePointReader.ItemFieldsAsync(csom, file, CancellationToken.None);

        Assert.True(transport.Requests > 0);
        Assert.Null(fields.Fields);
        Assert.Equal(0, fields.ItemId);
        Assert.True(fields.Gap.HasValue);
        (ReadState state, string reason) = fields.Gap.GetValueOrDefault();
        Assert.Equal(ReadState.Failed, state);
        Assert.Contains(FailingTransport.Message, reason, StringComparison.Ordinal);

        csom.Load(file, value => value.CustomizedPageStatus);
        await csom.ExecuteQueryAsync();
        Assert.Equal(CustomizedPageStatus.Uncustomized, file.CustomizedPageStatus);
    }

    /// <summary>A list item read that is cancelled is not an answer: the cancellation ends the read.</summary>
    [Fact]
    public async Task A_cancelled_list_item_read_is_not_an_answer()
    {
        using CancellationTokenSource cancel = new();
        FailingTransport transport = new(cancel);
        using HttpClient client = new(transport);
        using ClientContext csom = new(Site) { WebRequestExecutorFactory = new HttpClientWebRequestExecutorFactory(client) };
        Microsoft.SharePoint.Client.File file = csom.Web.GetFileByServerRelativeUrl("/sites/a/SitePages/home.aspx");

        await Assert.ThrowsAnyAsync<Exception>(() => SharePointReader.ItemFieldsAsync(csom, file, cancel.Token));
        Assert.True(transport.Requests > 0);
    }

    // A transport whose first request fails before it reaches SharePoint, after it cancels the read when it is given
    // one to cancel. A later request is answered with the customization status of a file.
    private sealed class FailingTransport(CancellationTokenSource? cancel) : HttpMessageHandler
    {
        internal const string Message = "The connection was reset.";

        internal int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests++;
            if (Requests == 1)
            {
                cancel?.Cancel();
                throw new HttpRequestException(Message);
            }

            XDocument xml = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            XElement query = xml.Descendants()
                .Single(element => element.Name.LocalName == "Query" && element.Attribute("Id") != null);
            string body = $$"""
                            [{"SchemaVersion":"15.0.0.0","LibraryVersion":"16.0.0.0","ErrorInfo":null},
                             {{query.Attribute("Id")!.Value}},
                             {"_ObjectType_":"SP.File","_ObjectIdentity_":"page-file","CustomizedPageStatus":1}]
                            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
