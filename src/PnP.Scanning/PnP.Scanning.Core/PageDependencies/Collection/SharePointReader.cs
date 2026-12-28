#nullable enable
using System.Collections.Concurrent;
using Microsoft.SharePoint.Client;
using PnP.Core.Auth;
using PnP.Core.Services;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Collection.Module;
using PnP.Scanning.Core.ClassicPages.Collection.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Collection.Shared;
using StorageExceptionClassifier = PnP.Scanning.Core.Storage.StorageExceptionClassifier;

namespace PnP.Scanning.Core.PageDependencies.Collection;

/// <summary>
/// The reads of SharePoint that page analysis makes, over the tool's authentication and connections. Nothing here writes
/// to SharePoint. Open web connections are managed by a ref-counted bounded LRU pool so multi-thousand-web assessments
/// stay in bounded memory and handle count; reads on any single web run serially on its connection while distinct webs
/// open and run concurrently.
/// </summary>
/// <remarks>
/// The client collections of SharePoint are also queries (<see cref="IQueryable{T}"/>). What a read loaded is turned into
/// the tool's records after <c>AsEnumerable()</c>, so that the work is done in memory over the loaded items and is not
/// built into a new query.
/// </remarks>
internal sealed class SharePointReader : ISharePointReads
{
    private const int DefaultFolderCacheCapacity = 8192;
    private const int DefaultWebFactsCacheCapacity = 256;

    private readonly CollectionContext context;
    private readonly CollectionServices services;
    private readonly CancellationToken run;
    private readonly ExternalAuthenticationProvider authentication;
    private readonly WebConnectionPool<Connection> pool;
    private readonly BoundedCache<string, string?> webOfFolder = new(DefaultFolderCacheCapacity, StringComparer.OrdinalIgnoreCase);
    private readonly BoundedCache<string, WebFacts> webFacts = new(DefaultWebFactsCacheCapacity, StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> inflightFolderProbes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads SharePoint for one collection run.</summary>
    /// <param name="context">The collection run.</param>
    /// <param name="services">The authenticated services of the run.</param>
    /// <param name="run">The cancellation of the whole run, which the kept connections follow.</param>
    internal SharePointReader(CollectionContext context, CollectionServices services, CancellationToken run)
    {
        this.context = context;
        this.services = services;
        this.run = run;
        authentication = new((_, scopes) => services.Authentication.GetAccessTokenAsync(scopes));
        int maxOpenWebs = Math.Max(32, Math.Max(1, context.Options.Threads) * 4);
        pool = new WebConnectionPool<Connection>(maxOpenWebs);
    }

    /// <summary>Opens the SharePoint reads of a collection run: the run's authentication and services.</summary>
    internal static async Task<ISharePointReads> OpenAsync(CollectionContext context, CancellationToken cancellationToken) =>
        new SharePointReader(context, await context.Environment.OpenAsync(context.Options, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task<string?> WebOfPageAsync(string host, string path, CancellationToken cancellationToken) =>
        ResolveWebUrlAsync(host, PathLocator.Folder(path), cancellationToken);

    /// <inheritdoc />
    public Task<ReadAnswer<PageRead>> ReadPageAsync(string host, string path, CancellationToken cancellationToken) =>
        AnswerAsync(async () =>
        {
            using WebConnectionPool<Connection>.Lease? lease = await LeaseOfAsync(host, PathLocator.Folder(path), cancellationToken);
            return lease is null
                ? ReadAnswer<PageRead>.Without(ReadState.Missing, SharePointAnswers.NoWeb)
                : await lease.Connection.UseAsync(connection => ReadPageAsync(connection, host, path, cancellationToken), cancellationToken);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<ReadAnswer<FileRead>> ReadFileAsync(
        string host,
        string path,
        bool text,
        CancellationToken cancellationToken) =>
        AnswerAsync(async () =>
        {
            using WebConnectionPool<Connection>.Lease? lease = await LeaseOfAsync(host, PathLocator.Folder(path), cancellationToken);
            return lease is null
                ? ReadAnswer<FileRead>.Without(ReadState.Missing, SharePointAnswers.NoWeb)
                : await lease.Connection.UseAsync(connection => ReadFileAsync(connection, path, text, cancellationToken), cancellationToken);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<ReadAnswer<WebRead>> ReadWebAsync(WebLocation web, CancellationToken cancellationToken) =>
        AnswerAsync(async () =>
        {
            using WebConnectionPool<Connection>.Lease lease = await LeaseAtAsync(SharePointAnswers.WebAddress(web), cancellationToken);
            return await lease.Connection.UseAsync(open => ReadWebAsync(open, cancellationToken), cancellationToken);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<ReadAnswer<SiteCollectionRead>> ReadSiteCollectionAsync(
        string siteUrl,
        CancellationToken cancellationToken) =>
        AnswerAsync(async () =>
        {
            using WebConnectionPool<Connection>.Lease lease = await LeaseAtAsync(siteUrl.TrimEnd('/'), cancellationToken);
            return await lease.Connection.UseAsync(open => ReadSiteCollectionAsync(open, cancellationToken), cancellationToken);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<ReadAnswer<ListSchemaRead>> ReadListSchemaAsync(
        WebLocation web,
        Guid listId,
        CancellationToken cancellationToken) =>
        AnswerAsync(async () =>
        {
            using WebConnectionPool<Connection>.Lease lease = await LeaseAtAsync(SharePointAnswers.WebAddress(web), cancellationToken);
            return await lease.Connection.UseAsync(open => ReadListSchemaAsync(open, listId, cancellationToken), cancellationToken);
        }, cancellationToken);

    /// <summary>Closes every connection currently held in the pool.</summary>
    public ValueTask DisposeAsync()
    {
        pool.Dispose();
        return ValueTask.CompletedTask;
    }

    // A listed page: its file, item fields, web parts, and the web and library it is in.
    private static async Task<ReadAnswer<PageRead>> ReadPageAsync(
        Connection web,
        string host,
        string path,
        CancellationToken cancellationToken)
    {
        WebFacts facts = await web.FactsAsync(cancellationToken);
        ClientContext csom = web.Csom;
        Microsoft.SharePoint.Client.File file = FileAt(csom.Web, path);
        csom.Load(file, f => f.Exists, f => f.Length, f => f.CustomizedPageStatus);
        await csom.ExecuteQueryAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (!file.Exists)
            return ReadAnswer<PageRead>.Without(ReadState.Missing);

        // What could not be read is kept with its state and reason beside what was read: the walk scans the page file
        // and its fields, and the page row shows that the rest is not known.
        List<(ReadState State, string Reason)> gaps = [];
        ItemFields itemFields = await ItemFieldsAsync(csom, file, cancellationToken);
        if (itemFields.Gap is { } itemGap)
            gaps.Add((itemGap.State, "List item: " + itemGap.Reason));

        IReadOnlyDictionary<string, string>? fields = itemFields.Fields;
        ListEntry? library = SharePointAnswers.LibraryOf(path, facts.Lists);
        IReadOnlyDictionary<string, SourceField>? item = fields is null
            ? null
            : await PageItemAsync(web, library, itemFields.ItemId, cancellationToken);

        // The template decides the type of a file without a list item. A file whose list item is not known may have
        // one, so neither its template nor its web parts are read.
        string? setupPath = fields is null && itemFields.Gap is null ? await SetupPathAsync(csom, file) : null;
        string pageType = item is not null
            ? SharePointAnswers.PageTypeOf(item)
            : SharePointAnswers.PageTypeOf(fields, setupPath);
        PageScope scope = new(
            host,
            facts.SiteUrl,
            facts.SitePath,
            facts.SiteId,
            facts.WebId,
            facts.WebPath,
            facts.WebUrl,
            library?.Id,
            facts.MasterUrl,
            facts.CustomMasterUrl);
        PageRead read = new(scope, pageType, library?.Title, null, fields ?? SharePointAnswers.Values(), [])
        {
            CustomizedPageStatus = file.CustomizedPageStatus.ToString(),
            Length = file.Length
        };
        if (SharePointAnswers.IsOverTheLimit(file.Length))
            return PageAnswer(read, [(ReadState.TooLarge, SharePointAnswers.OverTheLimit), .. gaps]);

        byte[] bytes = await ContentAsync(csom, file, cancellationToken);
        if (SharePointAnswers.IsOverTheLimit(bytes.LongLength))
            return PageAnswer(read with { Length = bytes.LongLength }, [(ReadState.TooLarge, SharePointAnswers.OverTheLimit), .. gaps]);

        read = read with
        {
            Markup = SharePointAnswers.Text(bytes),
            Length = bytes.LongLength,
            Sha256 = SharePointAnswers.Sha256(bytes)
        };
        string? partsReadAs = itemFields.Gap is null
            ? SharePointAnswers.WebPartsReadAs(pageType, fields is not null, setupPath)
            : null;
        if (partsReadAs is not null)
        {
            try
            {
                read = read with
                {
                    WebParts = await WebPartsAsync(
                        csom,
                        SharePointAnswers.WebPartPath(path),
                        partsReadAs,
                        WebPartFields(item, fields),
                        cancellationToken)
                };
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                (ReadState state, string reason) = SharePointAnswers.Failure(error);
                gaps.Add((state == ReadState.Missing ? ReadState.Failed : state, "Web parts: " + reason));
            }
        }

        return PageAnswer(read, gaps);
    }

    // The answer for a listed page: Complete, or the state of the first part that was not read, with every reason.
    private static ReadAnswer<PageRead> PageAnswer(PageRead read, IReadOnlyList<(ReadState State, string Reason)> gaps) =>
        gaps.Count == 0
            ? ReadAnswer<PageRead>.Complete(read)
            : new(gaps[0].State, read, string.Join("; ", gaps.Select(gap => gap.Reason)));

    // The list item of a page as the Pages component reads it. When the library of the page is not known or the read
    // fails, null: the item fields read with the file then decide the page type.
    private static async Task<IReadOnlyDictionary<string, SourceField>?> PageItemAsync(
        Connection web,
        ListEntry? library,
        int itemId,
        CancellationToken cancellationToken)
    {
        if (library is null || itemId <= 0)
            return null;

        try
        {
            return await web.PageItems.ReadAsync(library.Id, itemId, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    // The fields the web parts of a page are read with: the list item as the Pages component reads it, else the
    // wiki content from the item fields read with the file.
    private static Dictionary<string, SourceField> WebPartFields(
        IReadOnlyDictionary<string, SourceField>? item,
        IReadOnlyDictionary<string, string>? fields) =>
        item is not null
            ? new Dictionary<string, SourceField>(item, StringComparer.Ordinal)
            : new Dictionary<string, SourceField>(StringComparer.Ordinal)
            {
                [ClassicPageRules.WikiField] =
                    SourceField.Of("String", fields?.GetValueOrDefault(ClassicPageRules.WikiField))
            };

    // A file's facts, and its text when asked for.
    private static async Task<ReadAnswer<FileRead>> ReadFileAsync(
        Connection web,
        string path,
        bool text,
        CancellationToken cancellationToken)
    {
        WebFacts facts = await web.FactsAsync(cancellationToken);
        ClientContext csom = web.Csom;
        Microsoft.SharePoint.Client.File file = FileAt(csom.Web, path);
        csom.Load(file, f => f.Exists, f => f.Length, f => f.CustomizedPageStatus);
        await csom.ExecuteQueryAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (!file.Exists)
            return ReadAnswer<FileRead>.Without(ReadState.Missing);

        FileRead read = new(null, file.Length, null, file.CustomizedPageStatus.ToString())
        {
            SiteUrl = facts.SiteUrl,
            WebUrl = facts.WebUrl,
            Location = SharePointAnswers.LibraryOf(path, facts.Lists)?.Title
        };
        if (!text)
            return ReadAnswer<FileRead>.Complete(read);
        if (SharePointAnswers.IsOverTheLimit(file.Length))
            return new(ReadState.TooLarge, read, SharePointAnswers.OverTheLimit);

        byte[] bytes = await ContentAsync(csom, file, cancellationToken);
        return SharePointAnswers.IsOverTheLimit(bytes.LongLength)
            ? new(ReadState.TooLarge, read with { Length = bytes.LongLength }, SharePointAnswers.OverTheLimit)
            : ReadAnswer<FileRead>.Complete(read with
            {
                Text = SharePointAnswers.Text(bytes),
                Length = bytes.LongLength,
                Sha256 = SharePointAnswers.Sha256(bytes)
            });
    }

    // A web: its settings, features, custom actions and list directory.
    private static async Task<ReadAnswer<WebRead>> ReadWebAsync(Connection web, CancellationToken cancellationToken)
    {
        WebFacts facts = await web.FactsAsync(cancellationToken);
        ClientContext csom = web.Csom;
        IReadOnlyList<FeatureRead> features = await FeaturesAsync(csom, csom.Web.Features);
        UserCustomActionCollection actions = csom.Web.UserCustomActions;
        LoadCustomActions(csom, actions);
        await csom.ExecuteQueryAsync();
        cancellationToken.ThrowIfCancellationRequested();
        return ReadAnswer<WebRead>.Complete(new WebRead(
            facts.SiteId,
            facts.WebId,
            facts.SiteUrl,
            facts.WebUrl,
            facts.Title,
            facts.Template,
            facts.Settings,
            features,
            CustomActions(actions),
            facts.Lists));
    }

    // A site collection: its features and custom actions.
    private static async Task<ReadAnswer<SiteCollectionRead>> ReadSiteCollectionAsync(
        Connection web,
        CancellationToken cancellationToken)
    {
        WebFacts facts = await web.FactsAsync(cancellationToken);
        ClientContext csom = web.Csom;
        IReadOnlyList<FeatureRead> features = await FeaturesAsync(csom, csom.Site.Features);
        UserCustomActionCollection actions = csom.Site.UserCustomActions;
        LoadCustomActions(csom, actions);
        Web root = csom.Site.RootWeb;
        csom.Load(root, w => w.Title);
        await csom.ExecuteQueryAsync();
        cancellationToken.ThrowIfCancellationRequested();
        return ReadAnswer<SiteCollectionRead>.Complete(
            new SiteCollectionRead(facts.SiteUrl, root.Title, features, CustomActions(actions)));
    }

    // A list's schema: its columns, content types, views and custom actions. Never its rows.
    private static async Task<ReadAnswer<ListSchemaRead>> ReadListSchemaAsync(
        Connection web,
        Guid listId,
        CancellationToken cancellationToken)
    {
        WebFacts facts = await web.FactsAsync(cancellationToken);
        if (facts.Lists.All(list => list.Id != listId))
            return ReadAnswer<ListSchemaRead>.Without(ReadState.Missing, "The web has no list with this id.");

        ClientContext csom = web.Csom;
        Microsoft.SharePoint.Client.List list = csom.Web.Lists.GetById(listId);
        csom.Load(list, l => l.Title, l => l.BaseTemplate, l => l.RootFolder.ServerRelativeUrl);
        csom.Load(list.Fields, columns => columns.Include(
            c => c.InternalName,
            c => c.Id,
            c => c.Title,
            c => c.TypeAsString,
            c => c.JSLink));
        csom.Load(list.ContentTypes, types => types.Include(
            t => t.StringId,
            t => t.Name,
            t => t.JSLink,
            t => t.DisplayFormUrl,
            t => t.EditFormUrl,
            t => t.NewFormUrl));
        csom.Load(list.Views, views => views.Include(
            v => v.Id,
            v => v.Title,
            v => v.Hidden,
            v => v.JSLink,
            v => v.ServerRelativeUrl,
            v => v.ListViewXml));
        LoadCustomActions(csom, list.UserCustomActions);
        await csom.ExecuteQueryAsync();
        cancellationToken.ThrowIfCancellationRequested();

        return ReadAnswer<ListSchemaRead>.Complete(new ListSchemaRead(
            facts.SiteUrl,
            facts.WebUrl,
            list.Title,
            SharePointAnswers.PathOf(list.RootFolder.ServerRelativeUrl),
            list.BaseTemplate.ToString(System.Globalization.CultureInfo.InvariantCulture),
            list.Fields.AsEnumerable().Select(column =>
                new ColumnEntry(column.InternalName, column.Id, column.Title, column.TypeAsString)
                {
                    JSLink = string.IsNullOrWhiteSpace(column.JSLink) ? null : column.JSLink
                }).ToList(),
            list.ContentTypes.AsEnumerable().Select(type => new ContentTypeRead(
                type.StringId,
                type.Name,
                SharePointAnswers.Values(
                    ("JSLink", type.JSLink),
                    ("DisplayFormUrl", type.DisplayFormUrl),
                    ("EditFormUrl", type.EditFormUrl),
                    ("NewFormUrl", type.NewFormUrl)))).ToList(),
            list.Views.AsEnumerable().Select(view => new ListViewRead(
                view.Id,
                view.Title,
                SharePointAnswers.Values(
                    ("JSLink", view.JSLink),
                    ("XslLink", SharePointAnswers.XslLinkOf(view.ListViewXml)),
                    ("ServerRelativeUrl", view.ServerRelativeUrl)),
                view.Hidden,
                string.IsNullOrWhiteSpace(view.ServerRelativeUrl) ? null : SharePointAnswers.PathOf(view.ServerRelativeUrl))).ToList(),
            CustomActions(list.UserCustomActions)));
    }

    // The fields of a file's list item and the item's id. A file outside a list has no item: SharePoint answers it
    // without one, or with an error that says so. Any other failure of the read, an error SharePoint gives or a request
    // that does not reach it, leaves the item unknown, with the state and reason of the failure; the page file is read
    // all the same. Only cancellation ends the read.
    internal static async Task<ItemFields> ItemFieldsAsync(
        ClientContext csom,
        Microsoft.SharePoint.Client.File file,
        CancellationToken cancellationToken)
    {
        ListItem item = file.ListItemAllFields;
        csom.Load(item);
        try
        {
            await csom.ExecuteQueryAsync();
        }
        catch (ServerException error) when (
            SharePointAnswers.SaysNoListItem(error.ServerErrorTypeName, error.ServerErrorCode, error.Message))
        {
            return new ItemFields(null, 0);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            return new ItemFields(null, 0, SharePointAnswers.Failure(error));
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (item.ServerObjectIsNull == true || item.FieldValues.Count == 0)
            return new ItemFields(null, 0);

        int itemId = item.FieldValues.TryGetValue("ID", out object? id) &&
                     int.TryParse(
                         SharePointAnswers.Value(id),
                         System.Globalization.NumberStyles.None,
                         System.Globalization.CultureInfo.InvariantCulture,
                         out int parsed)
            ? parsed
            : 0;
        return new ItemFields(SharePointAnswers.Values(item.FieldValues), itemId);
    }

    // The file at a decoded server-relative path. A path that holds # or % is passed as a decoded path, so that a
    // folder or file whose name holds one is read as it is named; any other path is passed as a URL, as before.
    private static Microsoft.SharePoint.Client.File FileAt(Microsoft.SharePoint.Client.Web web, string path) =>
        path.Contains('#') || path.Contains('%')
            ? web.GetFileByServerRelativePath(Microsoft.SharePoint.Client.ResourcePath.FromDecodedUrl(path))
            : web.GetFileByServerRelativeUrl(path);

    // The template a file without a list item was provisioned from.
    private static async Task<string?> SetupPathAsync(ClientContext csom, Microsoft.SharePoint.Client.File file)
    {
        PropertyValues properties = file.Properties;
        csom.Load(properties);
        await csom.ExecuteQueryAsync();
        return SharePointAnswers.SetupPathOf(properties.FieldValues);
    }

    // The bytes of a file, after its length was checked.
    private static async Task<byte[]> ContentAsync(
        ClientContext csom,
        Microsoft.SharePoint.Client.File file,
        CancellationToken cancellationToken)
    {
        ClientResult<Stream> content = file.OpenBinaryStream();
        await csom.ExecuteQueryAsync();
        using Stream stream = content.Value;
        using MemoryStream copy = new();
        await stream.CopyToAsync(copy, cancellationToken);
        return copy.ToArray();
    }

    // The web parts SharePoint stores for a page, read the way the Pages component reads them. The properties of a web
    // part are those of its export, then those SharePoint gives for it.
    private static async Task<IReadOnlyList<WebPartRead>> WebPartsAsync(
        ClientContext csom,
        string path,
        string readAs,
        Dictionary<string, SourceField> fields,
        CancellationToken cancellationToken)
    {
        (Dictionary<string, SourceField> _, ClassicPageWebPartSource[] parts) =
            await PageWebPartSourceReader.ReadAsync(csom, path, readAs, fields, cancellationToken);
        return parts.Select(part =>
        {
            Dictionary<string, string> properties = new(StringComparer.OrdinalIgnoreCase);
            if (part.ExportXml is { Length: > 0 } export)
            {
                foreach (KeyValuePair<string, string> property in WebPartExport.Properties(export))
                    properties.TryAdd(property.Key, property.Value);
            }

            foreach (KeyValuePair<string, SourceField> property in part.Properties.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (property.Value.Text is { Length: > 0 } value)
                    properties.TryAdd(property.Key, value);
            }

            return new WebPartRead(
                part.Id,
                part.ExportXml is { Length: > 0 } xml ? WebPartExport.TypeName(xml) : "",
                part.Title ?? "",
                properties);
        }).ToList();
    }

    // Features with their display names; when SharePoint cannot give the names, their ids only.
    private static async Task<IReadOnlyList<FeatureRead>> FeaturesAsync(ClientContext csom, FeatureCollection features)
    {
        try
        {
            csom.Load(features, all => all.Include(f => f.DefinitionId, f => f.DisplayName));
            await csom.ExecuteQueryAsync();
            return features.AsEnumerable()
                .Select(f => new FeatureRead(f.DefinitionId, string.IsNullOrWhiteSpace(f.DisplayName) ? null : f.DisplayName))
                .OrderBy(f => f.Id)
                .ToList();
        }
        catch (ServerException error) when (error is not ServerUnauthorizedAccessException)
        {
            csom.Load(features, all => all.Include(f => f.DefinitionId));
            await csom.ExecuteQueryAsync();
            return features.AsEnumerable().Select(f => new FeatureRead(f.DefinitionId, null)).OrderBy(f => f.Id).ToList();
        }
    }

    private static void LoadCustomActions(ClientContext csom, UserCustomActionCollection actions) =>
        csom.Load(actions, all => all.Include(
            a => a.Id,
            a => a.Name,
            a => a.Title,
            a => a.Location,
            a => a.ScriptSrc,
            a => a.ScriptBlock,
            a => a.Url,
            a => a.ImageUrl,
            a => a.CommandUIExtension,
            a => a.RegistrationType,
            a => a.RegistrationId,
            a => a.Sequence,
            a => a.ClientSideComponentId,
            a => a.ClientSideComponentProperties));

    private static IReadOnlyList<CustomActionRead> CustomActions(UserCustomActionCollection actions) =>
        actions.AsEnumerable().Select(a => new CustomActionRead(
                a.Id,
                a.Name ?? "",
                string.IsNullOrWhiteSpace(a.Title) ? null : a.Title,
                a.Location ?? "",
                SharePointAnswers.Values(
                    ("ScriptSrc", a.ScriptSrc),
                    ("ScriptBlock", a.ScriptBlock),
                    ("Url", a.Url),
                    ("ImageUrl", a.ImageUrl),
                    ("CommandUIExtension", a.CommandUIExtension),
                    ("RegistrationType", a.RegistrationType.ToString()),
                    ("RegistrationId", a.RegistrationId),
                    ("Sequence", a.Sequence),
                    ("ClientSideComponentId", a.ClientSideComponentId == Guid.Empty ? null : (object)a.ClientSideComponentId),
                    ("ClientSideComponentProperties", a.ClientSideComponentProperties))))
            .OrderBy(a => a.Id)
            .ToList();

    // Every SharePoint acquisition outcome is an answer; cancellation and local storage/integrity faults propagate.
    private static async Task<ReadAnswer<T>> AnswerAsync<T>(
        Func<Task<ReadAnswer<T>>> read,
        CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            return await read();
        }
        catch (Exception error) when (StorageExceptionClassifier.IsAcquisitionFailure(error, cancellationToken))
        {
            (ReadState state, string reason) = SharePointAnswers.Failure(error);
            return ReadAnswer<T>.Without(state, reason);
        }
    }

    // Resolves the deepest web URL at or above a folder without serializing unrelated folders behind one global lock.
    // Concurrent lookups for the exact same folder address share one single-flight probe; successful opens warm the LRU pool.
    private async Task<string?> ResolveWebUrlAsync(string host, string folder, CancellationToken cancellationToken)
    {
        List<string> passed = [];
        string? foundWebUrl = null;
        foreach (string candidate in SharePointAnswers.FoldersUp(folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string address = "https://" + host + (candidate == "/" ? "" : candidate);
            if (webOfFolder.TryGet(address, out string? known))
            {
                foundWebUrl = known;
                break;
            }

            passed.Add(address);
            string? probed = await ProbeAddressSingleFlightAsync(host, candidate, address, cancellationToken);
            if (probed is not null)
            {
                foundWebUrl = probed;
                break;
            }
        }

        foreach (string address in passed)
            webOfFolder.Set(address, foundWebUrl);
        return foundWebUrl;
    }

    private async Task<string?> ProbeAddressSingleFlightAsync(
        string host,
        string candidate,
        string address,
        CancellationToken cancellationToken)
    {
        Lazy<Task<string?>> lazy = inflightFolderProbes.GetOrAdd(
            address,
            key => new Lazy<Task<string?>>(async () =>
            {
                try
                {
                    PnPContext? opened = await TryOpenAsync(SharePointAnswers.AddressOf(host, candidate));
                    if (opened is null)
                        return null;

                    string webUrl = opened.Uri.AbsoluteUri.TrimEnd('/');
                    Connection connection = CreateConnection(webUrl, opened);
                    using WebConnectionPool<Connection>.Lease warm = pool.AdoptOrLease(webUrl, connection, out _);
                    webOfFolder.Set(webUrl, webUrl);
                    webOfFolder.Set(key, webUrl);
                    return webUrl;
                }
                finally
                {
                    inflightFolderProbes.TryRemove(key, out _);
                }
            }));

        try
        {
            return await lazy.Value.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = lazy.Value.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
    }

    private async Task<WebConnectionPool<Connection>.Lease?> LeaseOfAsync(
        string host,
        string folder,
        CancellationToken cancellationToken)
    {
        string? webUrl = await ResolveWebUrlAsync(host, folder, cancellationToken);
        return webUrl is null ? null : await LeaseAtAsync(webUrl, cancellationToken);
    }

    private Task<WebConnectionPool<Connection>.Lease> LeaseAtAsync(string webUrl, CancellationToken cancellationToken)
    {
        string canonical = webOfFolder.TryGet(webUrl, out string? known) && known is not null ? known : webUrl;
        return pool.AcquireAsync(
            canonical,
            async () =>
            {
                PnPContext pnp = await OpenAsync(new Uri(canonical + "/"));
                string actualWebUrl = pnp.Uri.AbsoluteUri.TrimEnd('/');
                webOfFolder.Set(canonical, actualWebUrl);
                webOfFolder.Set(actualWebUrl, actualWebUrl);
                return CreateConnection(actualWebUrl, pnp);
            },
            cancellationToken);
    }

    // Opens a web; null when SharePoint does not find one at the address.
    private async Task<PnPContext?> TryOpenAsync(Uri address)
    {
        try
        {
            return await OpenAsync(address);
        }
        catch (Exception error) when (!run.IsCancellationRequested &&
                                      SharePointAnswers.Failure(error).State == ReadState.Missing)
        {
            return null;
        }
    }

    // SharePoint answers with the web that holds the address, and the context takes that web's URL.
    private Task<PnPContext> OpenAsync(Uri address) =>
        services.ContextFactory.CreateAsync(
            address,
            authentication,
            run,
            new PnPContextOptions
            {
                Properties = new Dictionary<string, object> { ["PipelineAssessmentId"] = context.AssessmentId }
            });

    private Connection CreateConnection(string webUrl, PnPContext pnp)
    {
        ClassicContentReader.CsomLease csom;
        try
        {
            csom = ClassicContentReader.Csom(pnp, services, run);
        }
        catch
        {
            pnp.Dispose();
            throw;
        }

        csom.Context.ClientTag = "SPDev:M365Scanner";
        return new Connection(webUrl, pnp, csom, webFacts);
    }

    // The fields of a file's list item and its id. Null fields when the file has no list item, or when the item is not
    // known: then the gap says why.
    internal sealed record ItemFields(
        IReadOnlyDictionary<string, string>? Fields,
        int ItemId,
        (ReadState State, string Reason)? Gap = null);

    // What every read of a web needs, read once per connection.
    private sealed record WebFacts(
        Guid SiteId,
        string SiteUrl,
        string SitePath,
        Guid WebId,
        string WebPath,
        string WebUrl,
        string Title,
        string Template,
        string? MasterUrl,
        string? CustomMasterUrl,
        IReadOnlyDictionary<string, string> Settings,
        IReadOnlyList<ListEntry> Lists);

    // One opened web: its connections, used by one read at a time.
    private sealed class Connection(
        string webUrl,
        PnPContext pnp,
        ClassicContentReader.CsomLease csom,
        BoundedCache<string, WebFacts> sharedFacts) : IDisposable
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private WebFacts? facts;
        private PageItemReader? pageItems;

        internal string WebUrl { get; } = webUrl;

        internal ClientContext Csom => csom.Context;

        // The list items of the web's pages, read as the Pages component reads them.
        internal PageItemReader PageItems => pageItems ??= new PageItemReader(pnp);

        internal async Task<T> UseAsync<T>(Func<Connection, Task<T>> read, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                return await read(this);
            }
            finally
            {
                gate.Release();
            }
        }

        internal async Task<WebFacts> FactsAsync(CancellationToken cancellationToken)
        {
            if (facts is not null)
                return facts;
            if (sharedFacts.TryGet(WebUrl, out WebFacts cached))
            {
                facts = cached;
                return cached;
            }

            ClientContext context = Csom;
            Site site = context.Site;
            Web web = context.Web;
            context.Load(site, s => s.Id, s => s.Url, s => s.ServerRelativeUrl);
            context.Load(
                web,
                w => w.Id,
                w => w.Title,
                w => w.WebTemplate,
                w => w.Configuration,
                w => w.ServerRelativeUrl,
                w => w.MasterUrl,
                w => w.CustomMasterUrl,
                w => w.AlternateCssUrl,
                w => w.SiteLogoUrl);
            context.Load(web.Lists, lists => lists.Include(l => l.Id, l => l.Title, l => l.RootFolder.ServerRelativeUrl));
            await context.ExecuteQueryAsync();
            cancellationToken.ThrowIfCancellationRequested();

            string sitePath = SharePointAnswers.PathOf(site.ServerRelativeUrl);
            string webPath = SharePointAnswers.PathOf(web.ServerRelativeUrl);
            facts = new WebFacts(
                site.Id,
                site.Url.TrimEnd('/'),
                sitePath,
                web.Id,
                webPath,
                SharePointAnswers.WebUrlWithin(sitePath, webPath),
                web.Title,
                SharePointAnswers.TemplateOf(web.WebTemplate, web.Configuration),
                string.IsNullOrWhiteSpace(web.MasterUrl) ? null : web.MasterUrl,
                string.IsNullOrWhiteSpace(web.CustomMasterUrl) ? null : web.CustomMasterUrl,
                SharePointAnswers.Values(
                    ("MasterUrl", web.MasterUrl),
                    ("CustomMasterUrl", web.CustomMasterUrl),
                    ("AlternateCssUrl", web.AlternateCssUrl),
                    ("SiteLogoUrl", web.SiteLogoUrl)),
                web.Lists.AsEnumerable()
                    .Select(list =>
                        new ListEntry(list.Id, list.Title, SharePointAnswers.PathOf(list.RootFolder.ServerRelativeUrl)))
                    .OrderBy(list => list.Id)
                    .ToList());
            sharedFacts.Set(WebUrl, facts);
            return facts;
        }

        public void Dispose()
        {
            try
            {
                csom.Dispose();
            }
            finally
            {
                pnp.Dispose();
                gate.Dispose();
            }
        }
    }
}
