using PnP.Scanning.Core.ClassicPages.Collection.Discovery;
using PnP.Scanning.Core.Discovery;
#nullable enable
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.SharePoint.Client;
using PnP.Core.Services;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;

namespace PnP.Scanning.Core.ClassicPages.Collection.Page;

/// <summary>
/// Captures bounded source bytes and independent authoritative view, form, and catalog evidence.
/// </summary>
internal sealed class AspxPageEnricher(PnPContext pnp, ClientContext csom, Uri site, Uri web)
{
    /// <summary>
    /// Retains native list identity, template, catalog flag, and observed root path.
    /// </summary>
    private sealed record ListContext(Guid Id, int Template, bool Catalog, string Root);

    /// <summary>
    /// Retains which list a registered view belongs to and whether SharePoint marks that view as hidden.
    /// </summary>
    internal sealed record ViewRegistration(Guid ListId, bool Hidden);

    private sealed class PathSegmentNode
    {
        internal Dictionary<string, PathSegmentNode>? Children;
        internal ListContext? Owner;
    }

    private readonly Dictionary<Guid, ListContext> lists = [];
    private readonly PathSegmentNode listRootTrie = new();
    private readonly Dictionary<string, System.Collections.Generic.List<ViewRegistration>> views =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> forms = new(StringComparer.OrdinalIgnoreCase);
    private readonly SharePointAspxUrlPolicy urls = new(site, web);
    private bool metadataComplete;
    private bool rolesComplete;
    private bool rolesAttempted;

    /// <summary>
    /// Captures native list context and independent registered view, form, and catalog evidence.
    /// </summary>
    internal async Task LoadRolesAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        rolesAttempted = true;
        try
        {
            csom.Load(
                csom.Web.Lists,
                values => values.Include(
                    l => l.Id,
                    l => l.BaseTemplate,
                    l => l.IsCatalog,
                    l => l.RootFolder.ServerRelativeUrl,
                    l => l.DefaultDisplayFormUrl,
                    l => l.DefaultEditFormUrl,
                    l => l.DefaultNewFormUrl));
            await csom.ExecuteQueryAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            metadataComplete = true;
            rolesComplete = true;
            foreach (Microsoft.SharePoint.Client.List? list in csom.Web.Lists)
            {
                ListContext ctx = new(list.Id, list.BaseTemplate, list.IsCatalog, list.RootFolder.ServerRelativeUrl);
                lists.Add(list.Id, ctx);
                if (ctx.Root != null)
                    IndexListRoot(ctx);
                Add(forms, list.DefaultDisplayFormUrl);
                Add(forms, list.DefaultEditFormUrl);
                Add(forms, list.DefaultNewFormUrl);
                try
                {
                    bool knownUserInfo = list.BaseTemplate == 112 && list.RootFolder.ServerRelativeUrl.TrimEnd('/')
                        .EndsWith("/_catalogs/users", StringComparison.OrdinalIgnoreCase);
                    bool usedDefaultForms = await ReadWithFormIdentityFallbackAsync(
                            knownUserInfo,
                            list.Id,
                            includeFormObjects => ReadListRegistrationsAsync(list, includeFormObjects, token),
                            token)
                        .ConfigureAwait(false);
                    foreach (View? view in list.Views) AddView(list.Id, view.ServerRelativeUrl, view.Hidden);
                    if (usedDefaultForms)
                    {
                        Add(forms, list.DefaultDisplayFormUrl);
                        Add(forms, list.DefaultEditFormUrl);
                        Add(forms, list.DefaultNewFormUrl);
                        if (!HasCompleteDefaultForms(
                                knownUserInfo,
                                list.DefaultDisplayFormUrl,
                                list.DefaultEditFormUrl,
                                list.DefaultNewFormUrl))
                        {
                            rolesComplete = false;
                            Serilog.Log.Warning(
                                "ASPX default form URLs recovered for list {ListId}, but full form registration coverage remains unknown",
                                list.Id);
                        }
                    }
                    else
                    {
                        foreach (Form? form in list.Forms) Add(forms, form.ServerRelativeUrl);
                    }

                    foreach (ContentType? type in list.ContentTypes)
                    {
                        Add(forms, type.DisplayFormUrl);
                        Add(forms, type.EditFormUrl);
                        Add(forms, type.NewFormUrl);
                    }
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    rolesComplete = false;
                    Serilog.Log.Warning(error, "ASPX View/Form registration read failed for list {ListId}", list.Id);
                }
            }
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            metadataComplete = rolesComplete = false;
            Serilog.Log.Warning(error, "ASPX list-context acquisition failed for {WebUrl}", web);
        }

        token.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Reads registered list views and content-type forms with optional form-object identities.
    /// </summary>
    private async Task ReadListRegistrationsAsync(
        Microsoft.SharePoint.Client.List list,
        bool includeFormObjects,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        csom.Load(list.Views, values => values.Include(v => v.ServerRelativeUrl, v => v.Hidden));
        csom.Load(
            list.ContentTypes,
            values => values.Include(c => c.DisplayFormUrl, c => c.EditFormUrl, c => c.NewFormUrl));
        if (includeFormObjects)
            csom.Load(list.Forms, values => values.Include(f => f.ServerRelativeUrl));
        else
            csom.Load(list, l => l.DefaultDisplayFormUrl, l => l.DefaultEditFormUrl, l => l.DefaultNewFormUrl);
        await csom.ExecuteQueryAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Retries only the recognized null-Guid form-identity failure using default form declarations.
    /// </summary>
    internal static async Task<bool> ReadWithFormIdentityFallbackAsync(
        bool knownUserInfo,
        Guid listId,
        Func<bool, Task> read,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (knownUserInfo)
        {
            await read(false).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return true;
        }

        try
        {
            await read(true).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return false;
        }
        catch (Exception error) when (IsNullGuidParameter(error))
        {
            token.ThrowIfCancellationRequested();
            Serilog.Log.Warning(
                error,
                "ASPX form identity read failed for list {ListId}; retrying once using default form URLs without Form object identities",
                listId);
            await read(false).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return true;
        }
    }

    /// <summary>
    /// Determines whether known system-list defaults establish complete form-registration evidence.
    /// </summary>
    internal static bool HasCompleteDefaultForms(bool knownUserInfo, string? display, string? edit, string? create) =>
        knownUserInfo && !string.IsNullOrWhiteSpace(display) && !string.IsNullOrWhiteSpace(edit) &&
        !string.IsNullOrWhiteSpace(create);

    /// <summary>
    /// Recognizes the specific null-Guid argument failure without treating generic safety errors as equivalent.
    /// </summary>
    internal static bool IsNullGuidParameter(Exception error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
        {
            if (current is ArgumentNullException argument && argument.ParamName == "g") return true;
            if (current is ServerException server && IsNullGuidServerError(server.ServerErrorTypeName, server.Message))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Matches the exact server argument type and Guid parameter diagnostic.
    /// </summary>
    internal static bool IsNullGuidServerError(string? errorTypeName, string? message) =>
        errorTypeName == typeof(ArgumentNullException).FullName && message != null && Regex.IsMatch(
            message,
            @"(?:^|\r?\n)\s*Parameter name:\s*g\s*(?:\r?\n|$)|\(Parameter ['""]g['""]\)",
            RegexOptions.CultureInvariant);

    /// <summary>
    /// Adds an authority-checked registration locator or marks role coverage incomplete.
    /// </summary>
    private void Add(HashSet<string> targets, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (TryNormalizeRegistration(site, web, value, out string? normalized))
            targets.Add(normalized);
        else
            rolesComplete = false;
    }

    /// <summary>
    /// Adds an authority-checked view registration with its owning list and hidden state, or marks role coverage
    /// incomplete.
    /// </summary>
    private void AddView(Guid listId, string? value, bool hidden)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (!TryNormalizeRegistration(site, web, value, out string? normalized))
        {
            rolesComplete = false;
            return;
        }

        if (!views.TryGetValue(normalized, out var registered))
        {
            registered = [];
            views.Add(normalized, registered);
        }

        registered.Add(new(listId, hidden));
    }

    /// <summary>
    /// Classifies whether a file registered by one or more SharePoint views is a list's own view page (<c>true</c>),
    /// not a list view page (<c>false</c>), or undecided (<c>null</c>). A visible view always yields <c>true</c>; a
    /// hidden view on the file's owning list yields <c>true</c> only when confirmed non-item (<c>isListItem == false</c>),
    /// <c>false</c> when confirmed list item (<c>isListItem == true</c>), and <c>null</c> when item association is
    /// unknown (<c>isListItem == null</c>, e.g., omitted by a reduced listing and not yet recovered).
    /// </summary>
    internal static bool? ClassifyListViewPage(
        IEnumerable<ViewRegistration> registrations,
        Guid? owningListId,
        bool? isListItem)
    {
        bool hiddenOnOwner = false;
        foreach (ViewRegistration view in registrations)
        {
            if (!view.Hidden) return true;
            if (view.ListId == owningListId) hiddenOnOwner = true;
        }

        if (!hiddenOnOwner) return false;
        return isListItem switch
        {
            false => true,
            true => false,
            null => null,
        };
    }

    /// <summary>
    /// Separates a list's own view page from a content page that hosts a list view web part. Returns <c>true</c> only
    /// when definitively classified as a list view page; use <see cref="ClassifyListViewPage"/> when tri-state
    /// uncertainty must be preserved.
    /// </summary>
    internal static bool IsListViewPage(
        IEnumerable<ViewRegistration> registrations,
        Guid? owningListId,
        bool? isListItem) =>
        ClassifyListViewPage(registrations, owningListId, isListItem) == true;

    /// <summary>
    /// Normalizes a declared role locator while rejecting foreign authorities.
    /// </summary>
    internal static bool TryNormalizeRegistration(Uri site, Uri web, string value, out string normalized)
    {
        normalized = "";
        if (!value.StartsWith('/') && Uri.TryCreate(value, UriKind.Absolute, out Uri? absolute) &&
            !SharePointAspxUrlPolicy.HasSameHttpsAuthority(site, absolute))
            return false;
        string? path = DisplayFormUrlPolicy.ToServerRelative(value, web.AbsolutePath, site.AbsolutePath);
        return path != null &&
               new SharePointAspxUrlPolicy(site, web).TryNormalizeResourceReference(path, out normalized);
    }

    /// <summary>
    /// Records a registered list view or list form without requesting its source. Such a file belongs to the List
    /// product family whatever its handler is, so its role evidence is retained and its handler stays unread.
    /// </summary>
    internal static AspxPageEvidence SourceNotRequested(
        int? listTemplate,
        bool? catalog,
        bool? view,
        bool? form,
        string roleState,
        DateTime observedAtUtc) =>
        new(
            ClassicAspxReadStates.NotRequested,
            null,
            null,
            ClassicAspxReadStates.NotRequested,
            null,
            null,
            listTemplate,
            catalog,
            view,
            form,
            roleState,
            observedAtUtc);

    /// <summary>
    /// Captures independent native role evidence for one physical file, and its bounded original source bytes unless
    /// the file is a registered list view or list form.
    /// </summary>
    private void IndexListRoot(ListContext ctx)
    {
        ReadOnlySpan<char> path = ctx.Root.AsSpan().TrimEnd('/');
        if (path.Length > 0 && path[0] == '/') path = path[1..];
        PathSegmentNode current = listRootTrie;
        while (!path.IsEmpty)
        {
            int slash = path.IndexOf('/');
            ReadOnlySpan<char> segment = slash < 0 ? path : path[..slash];
            path = slash < 0 ? ReadOnlySpan<char>.Empty : path[(slash + 1)..];
            current.Children ??= new Dictionary<string, PathSegmentNode>(StringComparer.OrdinalIgnoreCase);
            string key = segment.ToString();
            if (!current.Children.TryGetValue(key, out PathSegmentNode? next))
            {
                next = new PathSegmentNode();
                current.Children.Add(key, next);
            }

            current = next;
        }

        current.Owner ??= ctx;
    }

    private ListContext? FindOwnerByPathPrefix(string serverRelativeUrl)
    {
        PathSegmentNode current = listRootTrie;
        ListContext? deepest = current.Owner;
        ReadOnlySpan<char> path = serverRelativeUrl.AsSpan().TrimEnd('/');
        if (path.Length > 0 && path[0] == '/') path = path[1..];
        while (!path.IsEmpty && current.Children != null)
        {
            int slash = path.IndexOf('/');
            ReadOnlySpan<char> segment = slash < 0 ? path : path[..slash];
            path = slash < 0 ? ReadOnlySpan<char>.Empty : path[(slash + 1)..];
            if (!current.Children.TryGetValue(segment.ToString(), out PathSegmentNode? next))
                break;
            current = next;
            if (current.Owner != null)
                deepest = current.Owner;
        }

        return deepest;
    }

    internal async Task<string> ReadAsync(
        PhysicalFileFacts file,
        CancellationToken token,
        bool listItemIdOmitted = false)
    {
        token.ThrowIfCancellationRequested();
        ListContext? owner = null;
        if (file.ListId is { } id) lists.TryGetValue(id, out owner);
        if (owner == null && file.ServerRelativeUrl != null)
            owner = FindOwnerByPathPrefix(file.ServerRelativeUrl);
        string? normalized = urls.TryNormalizeDecodedPhysicalPath(file.ServerRelativeUrl, out string? path)
            ? path
            : null;
        bool? isListItem = file.ListItemId != null
            ? true
            : listItemIdOmitted
                ? null
                : false;
        bool? view = normalized != null && views.TryGetValue(normalized, out var registered)
            ? ClassifyListViewPage(registered, owner?.Id, isListItem)
            : rolesComplete
                ? false
                : null;
        bool? form = normalized != null && forms.Contains(normalized)
            ? true
            : rolesComplete
                ? false
                : null;
        bool? catalog = owner?.Catalog ?? (metadataComplete && file.ListId == null ? false : null);
        string? roleState = !rolesAttempted
            ? "NotAttempted"
            : rolesComplete && catalog != null && view != null && form != null
                ? "Complete"
                : "Partial";
        if (PnP.Scanning.Core.ClassicPages.Analysis.Page.AspxPageClassifier.IsListFamily(view, form))
            return JsonSerializer.Serialize(
                SourceNotRequested(owner?.Template, catalog, view, form, roleState, DateTime.UtcNow));
        try
        {
            AspxSourceObservation? observed = await AspxSourceReader.ReadAsync(
                    pnp.RestClient.Client,
                    request => pnp.AuthenticationProvider.AuthenticateRequestAsync(pnp.Uri, request),
                    pnp.Uri,
                    file.FileUniqueId,
                    file.Length,
                    token)
                .ConfigureAwait(false);
            return JsonSerializer.Serialize(
                new AspxPageEvidence(
                    observed.State,
                    null,
                    null,
                    "PendingAnalysis",
                    null,
                    observed.Error,
                    owner?.Template,
                    catalog,
                    view,
                    form,
                    roleState,
                    DateTime.UtcNow,
                    observed.Bytes));
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Serilog.Log.Warning(error, "ASPX source read failed for file {FileId}", file.FileUniqueId);
            return JsonSerializer.Serialize(
                new AspxPageEvidence(
                    AssessmentWebDiscovery.Status(AssessmentWebDiscovery.Classify(error)),
                    null,
                    null,
                    "Unresolved",
                    null,
                    AssessmentWebDiscovery.ErrorDetail(error),
                    owner?.Template,
                    catalog,
                    view,
                    form,
                    roleState,
                    DateTime.UtcNow));
        }
    }
}