#nullable enable
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Collection.Discovery;
using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using PnP.Scanning.Core.Discovery;

namespace PnP.Scanning.Core.PageDependencies.Collection;

/// <summary>
/// What the SharePoint reads decide without SharePoint: which folders may hold a web, which library holds a file, the
/// tool's page type and the template it is told by, the text of a file, how a field value is written, and the read
/// state of a failure. Kept apart from <see cref="SharePointReader"/> so it is tested offline.
/// </summary>
internal static class SharePointAnswers
{
    /// <summary>Why the text of a file is not read.</summary>
    internal static readonly string OverTheLimit =
        $"The file is larger than {WalkLimits.MaximumSourceBytes / (1024 * 1024)} MiB; its text is not read.";

    /// <summary>Why a page or file has no answer: no web was found at or above its folder.</summary>
    internal const string NoWeb = "No web was found at or above the folder of this address.";

    /// <summary>
    /// The folder and every folder above it, deepest first, ending with the host root. The first that SharePoint opens as
    /// a web is the web that holds the folder.
    /// </summary>
    /// <param name="folder">A server-relative folder, such as /sites/marketing/SitePages; empty for the host root.</param>
    internal static IReadOnlyList<string> FoldersUp(string folder)
    {
        List<string> folders = [];
        string current = folder.TrimEnd('/');
        while (current.Length > 0)
        {
            folders.Add(current);
            current = PathLocator.Folder(current);
        }

        folders.Add("/");
        return folders;
    }

    /// <summary>A server-relative URL without its trailing slash; empty for the host root.</summary>
    internal static string PathOf(string serverRelativeUrl) => serverRelativeUrl.TrimEnd('/');

    /// <summary>The relative URL of a web within its site collection, as the tool's other tables write it: / or /news.</summary>
    /// <param name="sitePath">The server-relative path of the site collection, empty for the host root.</param>
    /// <param name="webPath">The server-relative path of the web, empty for a root web at the host root.</param>
    internal static string WebUrlWithin(string sitePath, string webPath) =>
        webPath.Length > sitePath.Length && webPath.StartsWith(sitePath, StringComparison.OrdinalIgnoreCase)
            ? webPath[sitePath.Length..]
            : "/";

    /// <summary>
    /// The address SharePoint is asked at for a decoded server-relative folder, ending with a slash. Each segment is
    /// escaped, so a folder whose name holds # or % is asked for as it is named, not cut at the # or decoded again.
    /// </summary>
    /// <param name="host">The host of the tenant.</param>
    /// <param name="folder">A decoded server-relative folder; / or empty for the host root.</param>
    internal static Uri AddressOf(string host, string folder) =>
        new("https://" + host +
            string.Concat(folder.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(segment => "/" + Uri.EscapeDataString(segment))) +
            "/");

    /// <summary>The absolute URL of a web.</summary>
    internal static string WebAddress(WebLocation web) =>
        web.SiteUrl.TrimEnd('/') + (web.WebUrl == "/" ? "" : web.WebUrl);

    /// <summary>The list or library whose root folder holds a path, the deepest when several do; null when none does.</summary>
    internal static ListEntry? LibraryOf(string path, IEnumerable<ListEntry> lists) =>
        lists.Where(list => list.Url.Length > 0 &&
                            path.StartsWith(list.Url.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(list => list.Url.TrimEnd('/').Length)
            .FirstOrDefault();

    /// <summary>
    /// The page type from the page's list item or template, as the Pages component gives it in AssessmentPageType. A
    /// page with a list item is classified the way the Pages component classifies it: a publishing content type is a
    /// PublishingPage, otherwise its fields decide. A page without a list item is classified by the template SharePoint
    /// provisioned it from; a list view or form is an ASPXPage here. It decides how the web parts are read; the page
    /// type shown is <see cref="DependencyContents.PageTypeOf(PageRead)"/>.
    /// </summary>
    /// <param name="fields">The fields of the page's list item, or null when it has none.</param>
    /// <param name="setupPath">The template of a page without a list item, from its property vti_setuppath.</param>
    /// <remarks>
    /// A field without a value is not among <paramref name="fields"/>. The list item as the Pages component reads it
    /// keeps such fields, and is classified by <see cref="PageTypeOf(IReadOnlyDictionary{string, SourceField})"/>.
    /// </remarks>
    internal static string PageTypeOf(IReadOnlyDictionary<string, string>? fields, string? setupPath)
    {
        if (fields is null)
            return FileLevelPageProjection.FileLevelPageType(SetupPathClassifier.Classify(setupPath ?? "")) ??
                   ClassicPageRules.ASPXPage;

        return ClassicPageRules.IsPublishingContentType(fields.GetValueOrDefault(ClassicPageRules.ContentTypeIdField))
            ? ClassicPageRules.PublishingPage
            : ClassicPageRules.GetPageType(fields.ToDictionary(field => field.Key, field => (object?)field.Value));
    }

    /// <summary>
    /// The tool's page type of a page with a list item, from the item as the Pages component reads it, with the
    /// expression the Pages component classifies it by. Fields without a value are kept, as they decide too.
    /// </summary>
    /// <param name="fields">The fields of the list item, as <c>ListItemContentReader.LoadItemFieldsAsync</c> gives them.</param>
    internal static string PageTypeOf(IReadOnlyDictionary<string, SourceField> fields) =>
        ClassicPageRules.IsPublishingContentType(fields.GetValueOrDefault(ClassicPageRules.ContentTypeIdField)?.Text)
            ? ClassicPageRules.PublishingPage
            : ClassicPageRules.GetPageType(fields.ToDictionary(field => field.Key, field => field.Value.ToValue()));

    /// <summary>
    /// The template a file was provisioned from: its property vti_setuppath. SharePoint may write the names of a
    /// file's properties with their underscores escaped (vti_x005f_setuppath); both spellings are read.
    /// </summary>
    /// <param name="properties">The properties of the file by name.</param>
    /// <returns>The template, or null when the file has none.</returns>
    internal static string? SetupPathOf(IEnumerable<KeyValuePair<string, object?>> properties) =>
        properties
            .Where(property => string.Equals(
                XmlConvert.DecodeName(property.Key),
                SetupPathProperty,
                StringComparison.OrdinalIgnoreCase))
            .Select(property => Value(property.Value))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    /// <summary>The name of the file property that holds the template a file was provisioned from.</summary>
    internal const string SetupPathProperty = "vti_setuppath";

    /// <summary>
    /// How the web parts of a page are read, as the Pages component reads them; null when they are not read. A page
    /// without a list item is read as a web part page unless it is a list view or form.
    /// </summary>
    internal static string? WebPartsReadAs(string pageType, bool hasItem, string? setupPath)
    {
        if (!hasItem)
            return FileLevelPageProjection.FileLevelPageType(SetupPathClassifier.Classify(setupPath ?? "")) is null
                ? null
                : ClassicPageRules.WebPartPage;

        return pageType is ClassicPageRules.WikiPage or ClassicPageRules.WebPartPage or ClassicPageRules.PublishingPage
            ? pageType
            : null;
    }

    /// <summary>The text of a file: UTF-8 unless a byte order mark says otherwise.</summary>
    internal static string Text(byte[] bytes)
    {
        using StreamReader reader = new(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>The SHA-256 of bytes, as lower-case hex.</summary>
    internal static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>Whether a length is over the size limit of a text read.</summary>
    internal static bool IsOverTheLimit(long length) => length > WalkLimits.MaximumSourceBytes;

    /// <summary>
    /// A field or property value as text. A URL field is its URL without its description; a lookup is its value; a date
    /// is written in round-trip form; several values are joined with "; ". A person is null: people are not kept.
    /// </summary>
    internal static string? Value(object? value) =>
        value switch
        {
            null => null,
            string text => text,
            Microsoft.SharePoint.Client.FieldUserValue or Microsoft.SharePoint.Client.FieldUserValue[] => null,
            Microsoft.SharePoint.Client.FieldUrlValue url => url.Url,
            Microsoft.SharePoint.Client.FieldLookupValue lookup =>
                lookup.LookupValue ?? lookup.LookupId.ToString(CultureInfo.InvariantCulture),
            Microsoft.SharePoint.Client.FieldLookupValue[] lookups =>
                string.Join("; ", lookups.Select(lookup => lookup.LookupValue ?? lookup.LookupId.ToString(CultureInfo.InvariantCulture))),
            Microsoft.SharePoint.Client.ContentTypeId contentType => contentType.StringValue,
            DateTime date => date.ToString("o", CultureInfo.InvariantCulture),
            bool flag => flag ? "True" : "False",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            IEnumerable<string> texts => string.Join("; ", texts),
            IDictionary<string, object> structured => Json(structured),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)
        };

    /// <summary>Values by name, in ordinal order of the names, without the ones that are null or empty.</summary>
    internal static IReadOnlyDictionary<string, string> Values(IEnumerable<KeyValuePair<string, object?>> values)
    {
        Dictionary<string, string> kept = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> value in values.OrderBy(value => value.Key, StringComparer.Ordinal))
        {
            if (Value(value.Value) is { Length: > 0 } text)
                kept.TryAdd(value.Key, text);
        }

        return kept;
    }

    /// <summary>Values by name, as <see cref="Values(IEnumerable{KeyValuePair{string, object}})"/>.</summary>
    internal static IReadOnlyDictionary<string, string> Values(params (string Name, object? Value)[] values) =>
        Values(values.Select(value => new KeyValuePair<string, object?>(value.Name, value.Value)));

    /// <summary>The template of a web as SharePoint names it, such as STS#0.</summary>
    internal static string TemplateOf(string webTemplate, short configuration) =>
        string.Create(CultureInfo.InvariantCulture, $"{webTemplate}#{configuration}");

    /// <summary>The XSL file a view names in its schema, or null.</summary>
    internal static string? XslLinkOf(string? listViewXml)
    {
        if (string.IsNullOrWhiteSpace(listViewXml))
            return null;

        try
        {
            using StringReader text = new(listViewXml);
            using XmlReader reader = XmlReader.Create(
                text,
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            XElement view = XElement.Load(reader);
            return view.Descendants().FirstOrDefault(element => element.Name.LocalName == "XslLink")?.Value.Trim() is
                { Length: > 0 } link
                ? link
                : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// The read state of a failed read, and its reason: Missing when SharePoint says the item is not there, Denied when
    /// the account may not read it, Failed otherwise.
    /// </summary>
    internal static (ReadState State, string Error) Failure(Exception error)
    {
        Exception cause = error.GetBaseException();
        return error switch
        {
            Microsoft.SharePoint.Client.ServerUnauthorizedAccessException server =>
                (ReadState.Denied, ServerReason(server)),
            Microsoft.SharePoint.Client.ServerException server =>
                (StateOf(null, server.ServerErrorTypeName, server.ServerErrorCode, server.Message), ServerReason(server)),
            HttpRequestException { StatusCode: HttpStatusCode status } =>
                (StateOf((int)status, null, null), $"HTTP{(int)status}: {error.Message}"),
            _ when AssessmentWebDiscovery.Classify(error) == DiscoveryTerminalOutcome.Denied =>
                (ReadState.Denied, $"{AssessmentWebDiscovery.ErrorCode(error)}: {AssessmentWebDiscovery.ErrorDetail(error)}"),
            PnP.Core.ServiceException { Error: PnP.Core.ServiceError { HttpResponseCode: int status } } =>
                (StateOf(status, null, null), $"{AssessmentWebDiscovery.ErrorCode(error)}: {AssessmentWebDiscovery.ErrorDetail(error)}"),
            _ => (ReadState.Failed, $"{error.GetType().Name}: {cause.Message}")
        };
    }

    /// <summary>
    /// The read state of what SharePoint answered: Missing for not found, Denied for an access error, Failed otherwise.
    /// An error on the server that says access was denied is an access error, whatever its type: SharePoint answers
    /// the web parts of some pages with a web part page error whose message is "Access denied.".
    /// </summary>
    /// <param name="httpStatus">The HTTP status, when the answer has one.</param>
    /// <param name="serverErrorType">The type of the error on the server, such as System.IO.FileNotFoundException.</param>
    /// <param name="serverErrorCode">The error code on the server.</param>
    /// <param name="serverMessage">The message of the error on the server.</param>
    internal static ReadState StateOf(
        int? httpStatus,
        string? serverErrorType,
        int? serverErrorCode,
        string? serverMessage = null) =>
        httpStatus is 401 or 403 || serverErrorType is "System.UnauthorizedAccessException" ||
        serverMessage?.Contains(AccessDenied, StringComparison.OrdinalIgnoreCase) == true
            ? ReadState.Denied
            : httpStatus is 404 ||
              serverErrorType is "System.IO.FileNotFoundException" or "System.IO.DirectoryNotFoundException" ||
              serverErrorCode is FileNotFound or PathNotFound or ItemNotFound
                ? ReadState.Missing
                : ReadState.Failed;

    /// <summary>
    /// Whether an error SharePoint gave for the list item of a file says that the file has no list item: the error
    /// SharePoint Online gives for a file outside a list, in whatever language its message is written; the general
    /// error code of SharePoint with a message that says the file does not belong to a list; or an error that says the
    /// item is not there. Any other error, an access error among them, leaves the item unknown: the general code is
    /// shared by many errors of SharePoint.
    /// </summary>
    /// <param name="serverErrorType">The type of the error on the server.</param>
    /// <param name="serverErrorCode">The error code on the server.</param>
    /// <param name="serverMessage">The message of the error on the server.</param>
    internal static bool SaysNoListItem(string? serverErrorType, int? serverErrorCode, string? serverMessage) =>
        StateOf(null, serverErrorType, serverErrorCode, serverMessage) switch
        {
            ReadState.Missing => true,
            ReadState.Denied => false,
            _ => serverErrorType == "Microsoft.SharePoint.SPException" &&
                 (serverErrorCode == NotInAList ||
                  (serverErrorCode == SharePointError &&
                   serverMessage?.Contains(NotInAListMessage, StringComparison.OrdinalIgnoreCase) == true))
        };

    /// <summary>
    /// The page path as the web part read of the Pages component takes it. That read passes a path that holds # as a
    /// decoded path, and any other path as a URL, whose escapes SharePoint reads: so a % of a decoded path without # is
    /// written as its escape %25, and the read finds the page as it is named.
    /// </summary>
    internal static string WebPartPath(string path) =>
        path.Contains('#') ? path : path.Replace("%", "%25", StringComparison.Ordinal);

    // What SharePoint's message says when access was denied, as the tool's discovery reads it.
    private const string AccessDenied = "Access denied";

    // The server error code SharePoint Online gives for a file outside a list, seen on a test site and seen only with
    // the message "The object specified does not belong to a list." or that message in another language. The general
    // error code of SharePoint, which SharePoint has also given with that message, and the words of the message in
    // English.
    private const int NotInAList = -2113929210;
    private const int SharePointError = -2146232832;
    private const string NotInAListMessage = "does not belong to a list";

    // Server error codes for a file, a folder and an item that do not exist.
    private const int FileNotFound = -2147024894;
    private const int PathNotFound = -2147024893;
    private const int ItemNotFound = -2130575338;

    private static string ServerReason(Microsoft.SharePoint.Client.ServerException error) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{error.ServerErrorTypeName} ({error.ServerErrorCode}): {error.Message}");

    private static string Json(IDictionary<string, object> structured)
    {
        try
        {
            return JsonSerializer.Serialize(structured);
        }
        catch (Exception error) when (error is NotSupportedException or JsonException or InvalidOperationException)
        {
            return string.Join("; ", structured.Select(pair => $"{pair.Key}={pair.Value}"));
        }
    }
}
