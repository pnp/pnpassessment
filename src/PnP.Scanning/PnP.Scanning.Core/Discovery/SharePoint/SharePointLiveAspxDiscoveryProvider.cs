using PnP.Core.Model.SharePoint;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;

namespace PnP.Scanning.Core.Discovery;

/// <summary>
/// Authentication/context-backed live SharePoint acquisition provider. All authority collections are
/// requested without BaseType, Hidden, catalog, template or page-family admission filters.
/// </summary>
internal sealed class SharePointLiveAspxDiscoveryProvider : IAspxDiscoveryProvider, IAspxReferenceAcquisitionProvider
{
    // Display-form declarations ride along on the all-lists request. They are evidence about
    // possible rendering routes, not evidence that any particular list item is a page.
    private const string AllListsSelect =
        "Id,Title,BaseType,BaseTemplate,Hidden,IsCatalog,RootFolder/ServerRelativeUrl,RootFolder/UniqueId,DefaultViewUrl,DefaultDisplayFormUrl,ContentTypes/Id,ContentTypes/DisplayFormUrl";

    private const string AllListsExpand = "RootFolder,ContentTypes";
    private const string FormsSelect = "Id,ServerRelativeUrl,FormType";
    private const string ViewsSelect = "Id,ServerRelativeUrl,Hidden,DefaultView,PersonalView,Title";

    private const string FilesSelect =
        "UniqueId,Name,ServerRelativeUrl,CustomizedPageStatus,ListItemAllFields/Id,ListItemAllFields/ContentTypeId,Length,Properties";

    private const string FilesExpand = "ListItemAllFields,Properties";

    // A folder outside any list (the root folder of a web, a content type folder under _cts, any folder no list owns)
    // holds files without a list item. SharePoint refuses the list item expand on such a folder for the whole page,
    // so its first listing asks for the file and its property bag only and keeps the setup path.
    private const string OutsideListFilesSelect =
        "UniqueId,Name,ServerRelativeUrl,CustomizedPageStatus,Length,Properties";

    private const string OutsideListFilesExpand = "Properties";

    // REST encodes the '_' of a property bag name as '_x005f_', so vti_setuppath arrives under this name.
    private const string RestSetupPathProperty = "vti_x005f_setuppath";
    private const string FoldersSelect = "UniqueId,Name,ServerRelativeUrl";

    // The list view threshold. SharePoint refuses a query on a list or a folder that holds more items unless an index
    // narrows it; a range of this many item IDs is narrowed by the index of the item ID, whatever the list holds.
    private const int ItemRangeSize = 5000;

    // The most requests the read of one list by item ID ranges sends (its highest ID, its ranges, the details of the
    // pages it finds): 1,000 covers about 2,500,000 item IDs of a library. A list that needs more is read up to there,
    // and the read names the limit as its gap.
    private const int MaximumItemRangeRequests = 1000;

    // A range of a library: its pages, with their file's customization status and size, and its folders. The type
    // filter runs on the rows the range picked. Other lists are read without it (their pages are few, and the filter
    // is not measured there); their pages and folders are picked here.
    private const string RangePagesSelect =
        "Id,FileRef,FileDirRef,FileLeafRef,UniqueId,ContentTypeId,File/CustomizedPageStatus,File/Length";

    private const string RangeFoldersSelect = "Id,FileRef,FileDirRef,FileLeafRef,UniqueId";
    private const string RangeItemsSelect = "Id,FileRef,FileDirRef,FileLeafRef,FSObjType,UniqueId,ContentTypeId";
    private const string PageDetailsSelect = "UniqueId,CustomizedPageStatus,Length,Properties";
    private readonly SharePointLiveAspxDiscoveryOptions options;
    private readonly ISharePointAspxRestClientFactory clientFactory;
    private readonly SharePointListMetadataSnapshot sharedLists;
    private readonly Dictionary<string, LiveScope> scopes = new(StringComparer.Ordinal);
    private const string MissingFileIdentity = "file_unique_id_missing_or_invalid";

    private const string PhysicalListsSelect =
        "Id,Title,BaseType,BaseTemplate,Hidden,IsCatalog,RootFolder/ServerRelativeUrl,RootFolder/UniqueId";

    private readonly Dictionary<string, SharePointModeledFolderResult> modeledFolders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LiveCollectionResult> folderCollections = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, AspxSurfaceDenominatorRow> completedFileCollections =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, string> emittedFileScopes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> invalidFileIdentityScopes = new(StringComparer.Ordinal);
    private readonly HashSet<string> invalidFolderScopes = new(StringComparer.Ordinal);
    private readonly List<LiveScope> listRoots = new();
    private readonly Dictionary<string, string> observedFolderIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RawDiscoveryRecord> targetedFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> welcomePageByWeb = new(StringComparer.OrdinalIgnoreCase);

    // Lists read by item ID ranges, by list id: a list one of whose folders SharePoint refused by the list view
    // threshold is read once that way, and every other folder of it is served from that read.
    private readonly Dictionary<Guid, ItemRanges> itemRanges = new();

    // Cached Forms/Views collection results per list so non-library range recovery and ReadReferencesAsync share one
    // acquisition surface/pagination trail instead of emitting duplicate pagination rows for the same endpoint.
    private readonly Dictionary<(Guid ListId, bool IsForm), LiveCollectionResult> listReferenceCollections = new();

    // Why each list was read by item ID ranges, for the log line of that read: the listing the threshold refused, or
    // the listing that ended without a known result.
    private readonly Dictionary<Guid, string> rangesCauses = new();

    // Set once the lists of the web were read completely: only then does a folder that matches no list root belong to
    // no list. Until then a library folder can look ownerless, and its files keep the list item expand.
    private bool listRootsComplete;
    private bool disposed;

    /// <summary>Binds one authorized Web, shared list snapshot and provider-local physical-folder caches.</summary>
    internal SharePointLiveAspxDiscoveryProvider(
        SharePointLiveAspxDiscoveryOptions options,
        ISharePointAspxRestClientFactory clientFactory,
        AspxWebAcquisitionContext web,
        SharePointListMetadataSnapshot sharedLists = null)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        ArgumentNullException.ThrowIfNull(web);
        if (!web.SiteUrl.IsAbsoluteUri || web.SiteUrl.Scheme != Uri.UriSchemeHttps || !web.WebUrl.IsAbsoluteUri ||
            web.WebUrl.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Site and Web URLs must be absolute HTTPS URLs.", nameof(web));
        // A snapshot never authorizes reuse for another Web, including a descendant or sibling.
        this.sharedLists = sharedLists != null && sharedLists.SupportsFields(AllListsSelect) &&
                           string.Equals(
                               sharedLists.WebUrl.GetLeftPart(UriPartial.Authority),
                               web.WebUrl.GetLeftPart(UriPartial.Authority),
                               StringComparison.OrdinalIgnoreCase) &&
                           string.Equals(
                               sharedLists.WebUrl.AbsolutePath.TrimEnd('/'),
                               web.WebUrl.AbsolutePath.TrimEnd('/'),
                               StringComparison.Ordinal) && string.IsNullOrEmpty(web.WebUrl.Query) &&
                           string.IsNullOrEmpty(web.WebUrl.Fragment)
            ? sharedLists
            : null;
        LiveScope root = new LiveScope(
            Key("web", web.WebUrl.AbsoluteUri),
            null,
            DiscoveryScopeKind.Web,
            null,
            web.WebUrl.AbsoluteUri.TrimEnd('/'),
            "web",
            web.WebUrl,
            null,
            null,
            null,
            new Dictionary<string, string>
            {
                ["siteCollectionId"] = web.SiteCollectionId.ToString("D"),
                ["siteUrl"] = web.SiteUrl.AbsoluteUri,
                ["webId"] = web.WebId.ToString("D"),
                ["webTemplateConfiguration"] = web.WebTemplateConfiguration ?? string.Empty,
            });
        scopes.Add(root.ScopeKey, root);
        RootScope = Registration(root);
    }

    public DiscoveryScopeRegistration RootScope { get; }
    public AspxReferenceCollector ReferenceCollector { get; } = new();

    /// <summary>Dispatches child-scope discovery by the registered scope kind.</summary>
    public Task<DiscoveryChildEnumerationResult> EnumerateChildrenAsync(
        DiscoveryScopeRegistration parent,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var scope = scopes[parent.ScopeKey];
        return scope.Kind switch
        {
            DiscoveryScopeKind.Web => EnumerateWebAsync(scope, cancellationToken),
            DiscoveryScopeKind.Container => EnumerateContainerAsync(scope, cancellationToken),
            DiscoveryScopeKind.Folder => EnumerateFolderAsync(scope, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(parent), parent.Kind, null),
        };
    }

    /// <summary>
    /// Creates deferred readers for physical folder files, form/view references, or the targeted welcome file; structural scopes have no source.
    /// Rejects disposed providers and unsupported source roles rather than silently returning empty observations.
    /// </summary>
    public IRawDiscoverySource CreateRawSource(DiscoveryScopeRegistration surface)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var scope = scopes[surface.ScopeKey];
        if (scope.SourceKind == null) return null;
        return new LiveRawDiscoverySource(token => scope.Role switch
        {
            "folder" or "physical-forms" or "web-root-folder" => ReadFolderFilesAsync(scope, token),
            "forms" => ReadReferencesAsync(scope, isForm: true, token),
            "views" => ReadReferencesAsync(scope, isForm: false, token),
            "welcome-page" => ReadTargetedFileAsync(scope, token),
            _ => throw new InvalidOperationException($"Unsupported live raw surface role '{scope.Role}'."),
        });
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        clientFactory.Dispose();
    }

    /// <summary>Acquires all authorized list roots independently of optional role metadata, while HOME remains targeted.</summary>
    private async Task<DiscoveryChildEnumerationResult> EnumerateWebAsync(
        LiveScope parent,
        CancellationToken cancellationToken)
    {
        WelcomePageAcquisition welcomePage;
        try
        {
            welcomePage = await AcquireWelcomePageAsync(parent, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (options.Intent != AspxDiscoveryIntent.HomePageOnly &&
                                   !Storage.StorageExceptionClassifier.IsLocalStorageOrIntegrityFailure(ex))
        {
            ReferenceCollector.AddReference(
                Candidate(
                        AspxReferenceSourceKinds.WebWelcomePage,
                        parent.ScopeKey,
                        "PnP.Core welcome-page metadata",
                        null,
                        AspxReferenceDispositions.ReferenceUnavailable,
                        "welcome_page_failed",
                        null,
                        "unavailable") with
                    {
                        ErrorStage = "ReadWelcomePage", ErrorDetail = ex.Message,
                    });
            ReferenceCollector.AddGap("welcome-page:" + parent.ScopeKey + ":welcome_page_failed");
            welcomePage = new(DiscoveryTerminalOutcome.Failed, null, null, "welcome_page_failed");
        }

        if (options.Intent == AspxDiscoveryIntent.HomePageOnly)
        {
            if (welcomePage.Physical == null)
                return Result(parent, Array.Empty<LiveScope>(), welcomePage.Outcome, welcomePage.ErrorCode);

            LiveScope target = Add(
                new LiveScope(
                    Key(
                        "welcome-page",
                        parent.WebUrl.AbsoluteUri,
                        welcomePage.Physical.FileUniqueId ?? welcomePage.Locator),
                    parent.ScopeKey,
                    DiscoveryScopeKind.Folder,
                    DiscoverySourceKind.WebWelcomePage,
                    welcomePage.Locator,
                    "welcome-page",
                    parent.WebUrl,
                    welcomePage.Physical.ListId,
                    null,
                    null,
                    parent.Metadata));
            targetedFiles[target.ScopeKey] = welcomePage.Physical;
            return Result(parent, new[] { target }, DiscoveryTerminalOutcome.Complete);
        }

        IReadOnlyList<JsonElement> listItems;
        DiscoveryTerminalOutcome listOutcome;
        if (sharedLists != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            listItems = sharedLists.Items;
            listOutcome = listItems.Count == 0 ? DiscoveryTerminalOutcome.Empty : DiscoveryTerminalOutcome.Complete;
            RecordSharedListsSurface(parent, listOutcome);
        }
        else
        {
            Uri endpoint = Endpoint(parent.WebUrl, $"_api/web/lists?$select={AllListsSelect}&$expand={AllListsExpand}");
            LiveCollectionResult listResult = await ReadCollectionAsync(
                    parent.ScopeKey,
                    parent.ScopeKey,
                    "lists:" + parent.ScopeKey,
                    endpoint,
                    AllListsSelect,
                    string.Empty,
                    AspxSurfaceApplicability.Applicable,
                    "AllListsAuthority",
                    cancellationToken)
                .ConfigureAwait(false);
            listItems = listResult.Items;
            listOutcome = listResult.Validation.Outcome;
            if (!IsComplete(listOutcome))
            {
                // Content-type expansion is enrichment, never the only admission route to List.RootFolder.
                Uri physicalEndpoint = Endpoint(
                    parent.WebUrl,
                    $"_api/web/lists?$select={PhysicalListsSelect}&$expand=RootFolder");
                LiveCollectionResult physicalLists = await ReadCollectionAsync(
                        parent.ScopeKey,
                        parent.ScopeKey,
                        "physical-lists:" + parent.ScopeKey,
                        physicalEndpoint,
                        PhysicalListsSelect,
                        string.Empty,
                        AspxSurfaceApplicability.Applicable,
                        "PhysicalListsAuthorityFallback",
                        cancellationToken)
                    .ConfigureAwait(false);
                Serilog.Log.Information(
                    "[Discovery] lists of {Web} read again without their content types after the first read ended " +
                    "{First}: {Outcome}, {Lists} lists",
                    parent.WebUrl,
                    listOutcome,
                    physicalLists.Validation.Outcome,
                    physicalLists.Items.Count);
                listItems = listItems.Concat(physicalLists.Items)
                    .GroupBy(
                        item => PropertyGuid(item, "Id")?.ToString("D") ??
                                NestedString(item, "RootFolder", "ServerRelativeUrl") ?? item.GetRawText(),
                        StringComparer.Ordinal)
                    .Select(group => group.First())
                    .ToArray();
                listOutcome = physicalLists.Validation.Outcome;
            }
        }

        listRootsComplete = IsComplete(listOutcome);
        List<LiveScope> containers = new List<LiveScope>
        {
            Add(
                new LiveScope(
                    Key("web-root", parent.WebUrl.AbsoluteUri),
                    parent.ScopeKey,
                    DiscoveryScopeKind.Container,
                    null,
                    parent.WebUrl.AbsoluteUri,
                    "web-root",
                    parent.WebUrl,
                    null,
                    null,
                    null,
                    parent.Metadata)),
        };
        foreach (JsonElement item in listItems)
        {
            Guid? listId = PropertyGuid(item, "Id");
            int? baseType = PropertyInt(item, "BaseType");
            int? template = PropertyInt(item, "BaseTemplate");
            string rootFolder = NestedString(item, "RootFolder", "ServerRelativeUrl");
            string rootFolderUniqueId = NestedString(item, "RootFolder", "UniqueId");
            string title = PropertyString(item, "Title") ?? listId?.ToString("D") ?? "unknown-list";
            Dictionary<string, string> metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["siteCollectionId"] =
                    parent.Metadata?.GetValueOrDefault("siteCollectionId", string.Empty) ?? string.Empty,
                ["siteUrl"] =
                    parent.Metadata?.GetValueOrDefault("siteUrl", parent.WebUrl?.AbsoluteUri ?? string.Empty) ??
                    string.Empty,
                ["webId"] = parent.Metadata?.GetValueOrDefault("webId", string.Empty) ?? string.Empty,
                ["folderUniqueId"] = rootFolderUniqueId ?? string.Empty,
                ["title"] = title,
                ["baseType"] = baseType?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "missing",
                ["baseTemplate"] =
                    template?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "missing",
                ["hidden"] = PropertyBool(item, "Hidden")?.ToString() ?? "missing",
                ["isCatalog"] = PropertyBool(item, "IsCatalog")?.ToString() ?? "missing",
                ["defaultViewUrl"] = PropertyString(item, "DefaultViewUrl") ?? string.Empty,
            };
            LiveScope scope = Add(
                new LiveScope(
                    Key("list", parent.WebUrl.AbsoluteUri, listId?.ToString("D") ?? title),
                    parent.ScopeKey,
                    DiscoveryScopeKind.Container,
                    null,
                    rootFolder ?? title,
                    "list",
                    parent.WebUrl,
                    listId,
                    baseType,
                    rootFolder,
                    metadata));
            listRoots.Add(scope);
            RecordDisplayFormDeclarations(scope, item);
            containers.Add(scope);
            RecordListApplicability(parent, scope, template);
        }

        return Result(parent, containers, listOutcome);
    }

    /// <summary>Registers physical list roots and role-reference surfaces without a BaseType admission filter.</summary>
    private Task<DiscoveryChildEnumerationResult> EnumerateContainerAsync(
        LiveScope parent,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (parent.Role == "web-root")
        {
            LiveScope child = Add(
                new LiveScope(
                    Key("folder", parent.WebUrl.AbsoluteUri, "web-root"),
                    parent.ScopeKey,
                    DiscoveryScopeKind.Folder,
                    DiscoverySourceKind.WebRootFiles,
                    parent.WebUrl.AbsolutePath,
                    "web-root-folder",
                    parent.WebUrl,
                    null,
                    null,
                    parent.WebUrl.AbsolutePath,
                    parent.Metadata));
            return Task.FromResult(Result(parent, new[] { child }, DiscoveryTerminalOutcome.Complete));
        }

        List<LiveScope> children = new List<LiveScope>();
        AspxListAdapterDecision decision = AspxListApplicabilityPolicy.Evaluate(parent.BaseType);
        // Every list has a folder root. Ordinary lists can own physical form ASPX files
        // there as well, so BaseType must not gate recursive file discovery.
        if (!string.IsNullOrWhiteSpace(parent.FolderUrl))
            children.Add(
                Add(
                    new LiveScope(
                        Key("folder", parent.ScopeKey, parent.FolderUrl),
                        parent.ScopeKey,
                        DiscoveryScopeKind.Folder,
                        decision.RawLibraryRequired
                            ? DiscoverySourceKind.RawListLibraryFiles
                            : DiscoverySourceKind.RawListFolderFiles,
                        parent.FolderUrl,
                        "folder",
                        parent.WebUrl,
                        parent.ListId,
                        parent.BaseType,
                        parent.FolderUrl,
                        parent.Metadata)));
        if (!string.IsNullOrWhiteSpace(parent.FolderUrl))
        {
            string formsFolder = parent.FolderUrl.TrimEnd('/') + "/Forms";
            children.Add(
                Add(
                    new LiveScope(
                        Key("physical-forms", parent.ScopeKey, formsFolder),
                        parent.ScopeKey,
                        DiscoveryScopeKind.Folder,
                        DiscoverySourceKind.RawListLibraryFiles,
                        formsFolder,
                        "physical-forms",
                        parent.WebUrl,
                        parent.ListId,
                        parent.BaseType,
                        formsFolder,
                        WithMetadata(parent.Metadata, ("folderUniqueId", string.Empty)))));
        }

        // SharePoint refuses the forms request of the User Information List on every site collection: the rule
        // excludes that scope before any request, and the scope is recorded as excluded by policy.
        AspxSurfaceDispositionRule formsExclusion =
            AspxSystemListFormsPolicy.Create(parent.Metadata, parent.FolderUrl, options.PlatformBuildRef);
        children.Add(
            Add(
                new LiveScope(
                    Key("forms", parent.WebUrl.AbsoluteUri, parent.ListId?.ToString("D") ?? parent.ScopeKey),
                    parent.ScopeKey,
                    DiscoveryScopeKind.Folder,
                    DiscoverySourceKind.ListFormBackingFiles,
                    parent.Locator + "/Forms REST objects",
                    "forms",
                    parent.WebUrl,
                    parent.ListId,
                    parent.BaseType,
                    parent.FolderUrl,
                    parent.Metadata) { Exclusion = formsExclusion }));
        children.Add(
            Add(
                new LiveScope(
                    Key("views", parent.WebUrl.AbsoluteUri, parent.ListId?.ToString("D") ?? parent.ScopeKey),
                    parent.ScopeKey,
                    DiscoveryScopeKind.Folder,
                    DiscoverySourceKind.ListViewBackingFiles,
                    parent.Locator + "/Views REST objects",
                    "views",
                    parent.WebUrl,
                    parent.ListId,
                    parent.BaseType,
                    parent.FolderUrl,
                    parent.Metadata)));
        // BaseType describes a list; it cannot veto an authorized physical root.
        DiscoveryTerminalOutcome outcome = string.IsNullOrWhiteSpace(parent.FolderUrl)
            ? DiscoveryTerminalOutcome.Unknown
            : DiscoveryTerminalOutcome.Complete;
        return Task.FromResult(
            Result(
                parent,
                children,
                outcome,
                outcome == DiscoveryTerminalOutcome.Unknown ? "list_root_folder_missing" : null));
    }

    /// <summary>Enumerates each parent-bound folder scope while reusing only terminal, complete physical folder contents.</summary>
    private async Task<DiscoveryChildEnumerationResult> EnumerateFolderAsync(
        LiveScope parent,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (parent.Role is "forms" or "views" or "welcome-page")
        {
            return Result(parent, Array.Empty<LiveScope>(), DiscoveryTerminalOutcome.Empty);
        }

        parent = await ReadFolderIdentityAsync(parent, cancellationToken).ConfigureAwait(false);
        LiveCollectionResult result = await ReadFolderCollectionAsync(parent, cancellationToken).ConfigureAwait(false);
        LiveScope[] rawChildren = result.Items.Select(item => FolderChild(
                parent,
                PropertyString(item, "ServerRelativeUrl"),
                PropertyString(item, "UniqueId")))
            .Where(child => child != null)
            .ToArray();
        return Result(
            parent,
            rawChildren,
            invalidFolderScopes.Contains(parent.ScopeKey)
                ? DiscoveryTerminalOutcome.Unknown
                : result.Validation.Outcome);
    }

    /// <summary>Keeps folder scopes specific to their parent and rejects missing or cyclic locators without inventing identities.</summary>
    private LiveScope FolderChild(LiveScope parent, string folderUrl, string folderUniqueId)
    {
        if (string.IsNullOrWhiteSpace(folderUrl))
        {
            invalidFolderScopes.Add(parent.ScopeKey);
            ReferenceCollector.AddGap("folders:" + parent.ScopeKey + ":folder_url_missing");
            return null;
        }

        for (LiveScope ancestor = parent;
             ancestor != null;
             ancestor = ancestor.ParentScopeKey != null ? scopes.GetValueOrDefault(ancestor.ParentScopeKey) : null)
        {
            if (ancestor.Kind == DiscoveryScopeKind.Folder && string.Equals(
                    FolderIdentity(ancestor),
                    FolderIdentity(parent with { FolderUrl = folderUrl }),
                    StringComparison.OrdinalIgnoreCase))
            {
                invalidFolderScopes.Add(parent.ScopeKey);
                ReferenceCollector.AddGap("folders:" + parent.ScopeKey + ":folder_cycle");
                return null;
            }
        }

        if (Guid.TryParse(folderUniqueId, out Guid observedId) && observedId != Guid.Empty)
        {
            observedFolderIds[FolderIdentity(parent with { FolderUrl = folderUrl })] = observedId.ToString("D");
        }

        LiveScope owner = PhysicalOwner(parent, folderUrl);
        // Descendant folders come from SharePoint's decoded /Folders ServerRelativeUrl, never from URI AbsolutePath;
        // do not inherit WebRootFiles (URI-derived) onto descendants so literal percent sequences stay preserved.
        DiscoverySourceKind? childSourceKind = parent.SourceKind == DiscoverySourceKind.WebRootFiles
            ? DiscoverySourceKind.RawListLibraryFiles
            : parent.SourceKind;
        return Add(
            new LiveScope(
                Key("folder", parent.ScopeKey, folderUrl),
                parent.ScopeKey,
                DiscoveryScopeKind.Folder,
                childSourceKind,
                folderUrl,
                "folder",
                parent.WebUrl,
                owner?.ListId,
                owner?.BaseType,
                folderUrl,
                WithMetadata(owner?.Metadata ?? parent.Metadata, ("folderUniqueId", folderUniqueId ?? string.Empty))));
    }

    /// <summary>Emits GUID-backed file facts only from physical folder authority, once per file across overlapping folder entrances.</summary>
    private async IAsyncEnumerable<RawDiscoveryBatch> ReadFolderFilesAsync(
        LiveScope scope,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        scope = PhysicalScope(scope);
        scope = await ReadFolderIdentityAsync(scope, cancellationToken).ConfigureAwait(false);
        string key = FolderIdentity(scope);
        if (completedFileCollections.TryGetValue(key, out AspxSurfaceDenominatorRow completed))
        {
            RecordCacheSurface(completed, scope, "files");
            yield return new RawDiscoveryBatch(
                0,
                DiscoveryHash.Of("cached-files", key),
                completed.PaginationChainHash,
                Array.Empty<RawDiscoveryRecord>(),
                true,
                completed.TerminalOutcome);
            yield break;
        }

        Guid? rangesList = RangesList(scope);
        if (rangesList is Guid switched && itemRanges.TryGetValue(switched, out ItemRanges cachedRanges) &&
            (IsComplete(cachedRanges.Outcome) || HasFolderRangeIdentityConflict(scope, cachedRanges)))
        {
            yield return await FilesFromRangesAsync(scope, switched, key, cancellationToken).ConfigureAwait(false);
            yield break;
        }

        bool outsideAnyList = scope.ListId == null && listRootsComplete;
        bool readRanges = false;
        // How the first listing ended, for the log line of the second listing.
        string firstEnded = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            const string physicalSelect = "UniqueId,Name,ServerRelativeUrl,CustomizedPageStatus,Length";
            string select = attempt != 0
                ? physicalSelect
                : outsideAnyList
                    ? OutsideListFilesSelect
                    : FilesSelect;
            string expand = attempt != 0
                ? null
                : outsideAnyList
                    ? OutsideListFilesExpand
                    : FilesExpand;
            Uri endpoint = FolderEndpoint(scope, "Files", select, expand);
            bool propertiesRequested = expand != null && expand.Contains("Properties", StringComparison.Ordinal);
            bool listItemRequested = expand != null && expand.Contains("ListItemAllFields", StringComparison.Ordinal);
            string adapter = attempt != 0
                ? "PhysicalFolderFilesAuthorityFallback"
                : scope.Role == "physical-forms"
                    ? "PhysicalFormsTreeAuthority"
                    : scope.SourceKind == DiscoverySourceKind.RawListFolderFiles
                        ? "ListRootFilesAuthority"
                        : "DocumentLibraryFilesAuthority";
            string surfaceId = (attempt == 0 ? "files:" : "physical-files:") + scope.ScopeKey;
            bool retryPhysical = false;
            await foreach (LivePage page in ReadCollectionPagesAsync(
                                   scope.ScopeKey,
                                   scope.ParentScopeKey,
                                   surfaceId,
                                   endpoint,
                                   select,
                                   string.Empty,
                                   AspxSurfaceApplicability.Applicable,
                                   adapter,
                                   cancellationToken,
                                   filePaging: true)
                               .ConfigureAwait(false))
            {
                IReadOnlyList<RawDiscoveryRecord> records = ObservePhysicalRecords(
                    scope,
                    page.Page.Items.Select(item => new RawDiscoveryRecord(
                        PropertyString(item, "UniqueId"),
                        PropertyString(item, "UniqueId"),
                        scope.ListId?.ToString("D") ?? scope.ScopeKey,
                        PropertyString(item, "Name"),
                        PropertyString(item, "ServerRelativeUrl"),
                        true,
                        options.PermissionContext,
                        EvidenceMetadata(
                            page.Page.RequestUri,
                            page.Receipt.ActualSelect,
                            string.Empty,
                            page.Page.SchemaFlavor,
                            ("customizedPageStatus", PropertyString(item, "CustomizedPageStatus") ?? "unknown"),
                            ("length", PropertyString(item, "Length") ?? "unknown"),
                            SetupPathEvidence.Requested(propertiesRequested),
                            SetupPathEvidence.ListItemRequested(listItemRequested)),
                        SiteCollectionId: MetadataGuid(scope.Metadata, "siteCollectionId"),
                        WebId: MetadataGuid(scope.Metadata, "webId"),
                        ListId: scope.ListId,
                        FolderUniqueId: MetadataGuid(scope.Metadata, "folderUniqueId"),
                        ListItemId: NestedInt(item, "ListItemAllFields", "Id"),
                        HomePage: IsHomePage(scope, PropertyString(item, "ServerRelativeUrl")),
                        ContentTypeId: NestedString(item, "ListItemAllFields", "ContentTypeId"),
                        PageType: InferPageType(NestedString(item, "ListItemAllFields", "ContentTypeId")),
                        LibraryHidden: MetadataBool(scope.Metadata, "hidden"),
                        CustomizedPageStatusRaw: PropertyString(item, "CustomizedPageStatus"),
                        SetupPath: NestedString(item, "Properties", RestSetupPathProperty),
                        ObservationMethod: "SharePoint REST folder files",
                        WelcomePageStatus: HomePageStatus(scope, PropertyString(item, "ServerRelativeUrl")),
                        SiteUrl: MetadataString(scope.Metadata, "siteUrl") ??
                                 scope.WebUrl?.GetLeftPart(UriPartial.Authority),
                        WebUrl: scope.WebUrl?.AbsoluteUri)),
                    surfaceId);
                DiscoveryTerminalOutcome outcome =
                    page.Completion?.Validation.Outcome ?? DiscoveryTerminalOutcome.Pending;
                RawDiscoveryBatch batch = ToRawBatch(page, records, outcome);
                // The second listing follows a first listing that was refused, ended without a known result (its
                // paging token repeated or was lost, or its pages did not chain) or was cut short. A file without a real
                // identity is a gap of its own, which a second listing does not close.
                retryPhysical = attempt == 0 &&
                                (outcome is DiscoveryTerminalOutcome.Denied or DiscoveryTerminalOutcome.Failed ||
                                 outcome is DiscoveryTerminalOutcome.Unknown or DiscoveryTerminalOutcome.Truncated &&
                                 !invalidFileIdentityScopes.Contains(scope.ScopeKey));
                // A listing of a list's folder that the list view threshold refused, or that ended without a known
                // result, is read again by item ID ranges instead: the second listing would be refused the same way,
                // and the ranges do not depend on a paging token.
                readRanges = retryPhysical && rangesList != null &&
                             (IsListViewThreshold(page.Page) || outcome == DiscoveryTerminalOutcome.Unknown);
                if (readRanges)
                    rangesCauses.TryAdd(
                        rangesList.Value,
                        IsListViewThreshold(page.Page)
                            ? "the list view threshold refused the listing of the files of " + scope.FolderUrl
                            : "the listing of the files of " + scope.FolderUrl + " ended without a known result");
                if (retryPhysical)
                {
                    firstEnded = outcome + (batch.GapCode == null ? "" : " (" + batch.GapCode + ")");
                    // Finish the enriched evidence chain, but do not stop the consumer before fallback. The folder is
                    // read again, so the scope takes its gap from that read; this listing keeps its own on its surface.
                    batch = batch with { IsTerminal = false, GapCode = null, GapDetail = null };
                }

                if (invalidFileIdentityScopes.Contains(scope.ScopeKey))
                {
                    batch = batch with
                    {
                        TerminalOutcome =
                        batch.IsTerminal && IsComplete(batch.TerminalOutcome)
                            ? DiscoveryTerminalOutcome.Unknown
                            : batch.TerminalOutcome,
                        GapCode = MissingFileIdentity,
                        GapDetail =
                        "Folder authority returned an ASPX file without a real File.UniqueId; no physical identity was minted.",
                    };
                }

                if (batch.IsTerminal && IsComplete(batch.TerminalOutcome))
                {
                    completedFileCollections[key] = page.Completion.Surface;
                }

                if (attempt != 0 && batch.IsTerminal)
                    Serilog.Log.Information(
                        "[Discovery] folder {Folder} of {Web} listed again without its list item fields and " +
                        "properties after the first listing ended {First}: {Outcome}",
                        scope.FolderUrl,
                        scope.WebUrl,
                        firstEnded,
                        batch.TerminalOutcome);

                yield return batch;
            }

            if (readRanges)
            {
                yield return await FilesFromRangesAsync(scope, rangesList.Value, key, cancellationToken)
                    .ConfigureAwait(false);
                yield break;
            }

            if (!retryPhysical) yield break;
        }
    }

    /// <summary>Retains missing-identity gaps and suppresses duplicate physical file facts without deriving GUIDs from locators.</summary>
    private IReadOnlyList<RawDiscoveryRecord> ObservePhysicalRecords(
        LiveScope scope,
        IEnumerable<RawDiscoveryRecord> records,
        string authoritySurfaceId = null)
    {
        string gapPrefix = authoritySurfaceId ?? ("files:" + scope.ScopeKey);
        var observed = new List<RawDiscoveryRecord>();
        foreach (var record in records)
        {
            if (!Guid.TryParse(record.FileUniqueId, out var fileId) || fileId == Guid.Empty)
            {
                if (AspxAdmission.Evaluate(record).IsAspx)
                {
                    invalidFileIdentityScopes.Add(scope.ScopeKey);
                    ReferenceCollector.AddGap(gapPrefix + ":" + MissingFileIdentity);
                }

                continue;
            }

            var identity = fileId.ToString("D");
            if (!emittedFileScopes.TryAdd(identity, scope.ScopeKey))
            {
                continue;
            }

            observed.Add(record);
        }

        return observed;
    }

    /// <summary>Emits only the already acquired physical HOME target and its terminal receipt.</summary>
    private async IAsyncEnumerable<RawDiscoveryBatch> ReadTargetedFileAsync(
        LiveScope scope,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!targetedFiles.TryGetValue(scope.ScopeKey, out var record))
            throw new InvalidOperationException($"Targeted ASPX file '{scope.ScopeKey}' was not acquired.");
        await Task.CompletedTask.ConfigureAwait(false);
        yield return new RawDiscoveryBatch(
            0,
            DiscoveryHash.Of("welcome-page", scope.ScopeKey, record.PhysicalLocator),
            DiscoveryHash.Of(record.FileUniqueId, record.PhysicalLocator),
            new[] { record },
            IsTerminal: true,
            DiscoveryTerminalOutcome.Complete);
    }

    /// <summary>Enumerates Forms or Views as declaration-only evidence with their original pagination and system-list disposition.</summary>
    private async IAsyncEnumerable<RawDiscoveryBatch> ReadReferencesAsync(
        LiveScope scope,
        bool isForm,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (isForm && scope.Exclusion != null)
        {
            // The scope is registered as excluded by policy, so the discovery engine does not read it; a caller that
            // reads it anyway gets the exclusion, never the request.
            cancellationToken.ThrowIfCancellationRequested();
            yield return new RawDiscoveryBatch(
                0,
                DiscoveryHash.Of("policy-excluded", scope.ScopeKey),
                DiscoveryHash.Of(scope.Exclusion.RuleId, scope.Exclusion.RuleVersion, scope.Exclusion.RuleHash),
                Array.Empty<RawDiscoveryRecord>(),
                IsTerminal: true,
                DiscoveryTerminalOutcome.PolicyExcluded);
            yield break;
        }

        string select = isForm ? FormsSelect : ViewsSelect;
        string name = isForm ? "Forms" : "Views";
        Uri endpoint = Endpoint(scope.WebUrl, $"_api/web/lists(guid'{scope.ListId:D}')/{name}?$select={select}");
        if (scope.ListId is Guid refListId &&
            listReferenceCollections.TryGetValue((refListId, isForm), out LiveCollectionResult cached))
        {
            // Reuse the Forms/Views acquisition already captured by non-library range recovery without emitting
            // duplicate pagination rows for the same endpoint.
            RecordCacheSurface(cached.Surface, scope, name.ToLowerInvariant());
            foreach (LivePage page in cached.Pages)
            {
                foreach (JsonElement item in page.Page.Items)
                {
                    string objectId = PropertyString(item, "Id") ?? DiscoveryHash.Of(item.GetRawText());
                    ReferenceCollector.AddReference(
                        DeclaredReference(
                            scope,
                            isForm ? AspxReferenceSourceKinds.ListForm : AspxReferenceSourceKinds.ListView,
                            objectId,
                            PropertyString(item, "ServerRelativeUrl"),
                            "SharePoint REST List." + name,
                            EvidenceRef(endpoint, page.Page, select)));
                }
            }

            yield return new RawDiscoveryBatch(
                0,
                DiscoveryHash.Of("cached-" + name.ToLowerInvariant(), scope.ScopeKey),
                cached.Surface.PaginationChainHash,
                Array.Empty<RawDiscoveryRecord>(),
                true,
                cached.Validation.Outcome);
            yield break;
        }

        LiveCollectionResult result = await ReadCollectionAsync(
                scope.ScopeKey,
                scope.ParentScopeKey,
                name.ToLowerInvariant() + ":" + scope.ScopeKey,
                endpoint,
                select,
                string.Empty,
                scope.BaseType == (int)ListBaseType.DocumentLibrary
                    ? AspxSurfaceApplicability.Applicable
                    : AspxSurfaceApplicability.SystemOrVirtualOnly,
                isForm ? "AllListFormsAuthority" : "AllListViewsAuthority",
                cancellationToken)
            .ConfigureAwait(false);
        if (scope.ListId is Guid acquiredListId)
            listReferenceCollections.TryAdd((acquiredListId, isForm), result);
        foreach (LivePage page in result.Pages)
        {
            foreach (JsonElement item in page.Page.Items)
            {
                string objectId = PropertyString(item, "Id") ?? DiscoveryHash.Of(item.GetRawText());
                ReferenceCollector.AddReference(
                    DeclaredReference(
                        scope,
                        isForm ? AspxReferenceSourceKinds.ListForm : AspxReferenceSourceKinds.ListView,
                        objectId,
                        PropertyString(item, "ServerRelativeUrl"),
                        "SharePoint REST List." + name,
                        EvidenceRef(endpoint, page.Page, select)));
            }

            // Metadata enumerations retain their own pagination and failures, but cannot mint a physical file.
            yield return ToRawBatch(page, Array.Empty<RawDiscoveryRecord>(), result.Validation.Outcome);
        }
    }

    /// <summary>Records a form, view, or welcome-page locator as role evidence without resolving it into inventory authority.</summary>
    private AspxReferenceCandidate DeclaredReference(
        LiveScope scope,
        string sourceKind,
        string objectId,
        string locator,
        string method,
        params string[] evidence)
    {
        string canonical = ReferenceLocator(scope, locator);
        string disposition = string.IsNullOrWhiteSpace(locator)
            ? AspxReferenceDispositions.Unknown
            : string.Equals(Path.GetExtension(canonical), ".aspx", StringComparison.OrdinalIgnoreCase)
                ? AspxReferenceDispositions.Declared
                : AspxReferenceDispositions.NonAspx;
        return Candidate(
                sourceKind,
                scope.ListId == null ? objectId : scope.ListId.Value.ToString("D") + ":" + objectId,
                method,
                canonical,
                disposition,
                string.IsNullOrWhiteSpace(locator) ? "locator_missing" : null,
                null,
                "declared-reference",
                evidence) with
            {
                ListId = scope.ListId
            };
    }

    /// <summary>Normalizes tenant-local role locators but keeps external origins intact so path-only enrichment cannot mislink them.</summary>
    private static string ReferenceLocator(LiveScope scope, string locator)
    {
        if (Uri.TryCreate(locator, UriKind.Absolute, out var absolute) &&
            (absolute.Scheme == Uri.UriSchemeHttps || absolute.Scheme == Uri.UriSchemeHttp) && !string.Equals(
                absolute.GetLeftPart(UriPartial.Authority),
                scope.WebUrl.GetLeftPart(UriPartial.Authority),
                StringComparison.OrdinalIgnoreCase))
        {
            return locator;
        }

        return DisplayFormUrlPolicy.ToServerRelative(
            locator,
            scope.WebUrl.AbsolutePath,
            Uri.TryCreate(MetadataString(scope.Metadata, "siteUrl"), UriKind.Absolute, out var site)
                ? site.AbsolutePath
                : scope.WebUrl.AbsolutePath) ?? locator;
    }

    /// <summary>
    /// Records list and registered content-type display-form declarations without querying list items.
    /// A declaration identifies a possible renderer; it does not assert an item count or a page address.
    /// </summary>
    private void RecordDisplayFormDeclarations(LiveScope list, JsonElement row)
    {
        ListDisplayForms forms = ReadDisplayForms(row);
        string sourceId = list.ListId?.ToString("D") ?? list.ScopeKey;
        string method = sharedLists != null
            ? "PnP.Core shared Web.Lists metadata"
            : "SharePoint REST _api/web/lists metadata";
        RecordDisplayFormDeclaration(
            list,
            AspxReferenceSourceKinds.ListDefaultDisplayForm,
            sourceId + ":default",
            method,
            forms.DefaultFormUrl);
        foreach (ContentTypeForm form in forms.ContentTypeForms)
        {
            RecordDisplayFormDeclaration(
                list,
                AspxReferenceSourceKinds.ContentTypeDisplayForm,
                sourceId + ":ct:" + form.ContentTypeId,
                method,
                form.FormUrl,
                form.ContentTypeId);
        }
    }

    /// <summary>Retains each list or CT declaration independently without resolving or creating a file fact.</summary>
    private void RecordDisplayFormDeclaration(
        LiveScope list,
        string kind,
        string objectId,
        string method,
        string rawUrl,
        string contentTypeId = null)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return;
        }

        ReferenceCollector.AddReference(
            Candidate(
                    kind,
                    objectId,
                    method,
                    ReferenceLocator(list, rawUrl),
                    AspxReferenceDispositions.Declared,
                    null,
                    null,
                    "declared-display-form") with
                {
                    ListId = list.ListId, ContentTypeId = contentTypeId,
                });
    }

    /// <summary>Resolves the explicitly requested HOME file and requires a real GUID; full-inventory role declarations never call this path.</summary>
    private async
        Task<(AspxReferenceCandidate Candidate, RawDiscoveryRecord Physical, DiscoveryTerminalOutcome Outcome)>
        ResolveReferenceAsync(
            LiveScope scope,
            bool isForm,
            string objectId,
            string locator,
            string evidenceRef,
            CancellationToken cancellationToken,
            string sourceKindOverride = null,
            string methodOverride = null)
    {
        string sourceKind = sourceKindOverride ??
                            (isForm ? AspxReferenceSourceKinds.ListForm : AspxReferenceSourceKinds.ListView);
        string sourceObjectIdentity =
            scope.ListId == null ? objectId : scope.ListId.Value.ToString("D") + ":" + objectId;
        string method = methodOverride ?? (isForm
            ? "SharePoint REST List.Forms + PnP.Core file resolution"
            : "SharePoint REST List.Views + PnP.Core file resolution");
        if (string.IsNullOrWhiteSpace(locator))
            return (
                Candidate(
                    sourceKind,
                    sourceObjectIdentity,
                    method,
                    locator,
                    AspxReferenceDispositions.Unknown,
                    "locator_missing",
                    null,
                    "unknown",
                    evidenceRef), null, DiscoveryTerminalOutcome.Unknown);
        if (!string.Equals(Path.GetExtension(locator), ".aspx", StringComparison.OrdinalIgnoreCase))
            return (
                Candidate(
                    sourceKind,
                    sourceObjectIdentity,
                    method,
                    locator,
                    AspxReferenceDispositions.NonAspx,
                    "locator_not_aspx",
                    null,
                    "not-applicable",
                    evidenceRef), null, DiscoveryTerminalOutcome.Empty);

        ISharePointAspxRestClient client =
            await clientFactory.GetAsync(scope.WebUrl, cancellationToken).ConfigureAwait(false);
        SharePointResolvedFile resolved =
            await client.ResolveFileAsync(locator, cancellationToken).ConfigureAwait(false);
        if (resolved.Outcome != DiscoveryTerminalOutcome.Complete ||
            !Guid.TryParse(resolved.FileUniqueId, out Guid resolvedId) || resolvedId == Guid.Empty)
        {
            string disposition = resolved.Outcome is DiscoveryTerminalOutcome.Denied or DiscoveryTerminalOutcome.Failed
                ? AspxReferenceDispositions.ReferenceUnavailable
                : AspxReferenceDispositions.Unknown;
            return (
                Candidate(
                        sourceKind,
                        sourceObjectIdentity,
                        method,
                        locator,
                        disposition,
                        resolved.ErrorCode ?? (resolved.Outcome == DiscoveryTerminalOutcome.Complete
                            ? MissingFileIdentity
                            : null),
                        null,
                        "unavailable",
                        evidenceRef,
                        resolved.EvidenceRef) with
                    {
                        ErrorStage = resolved.ErrorStage, ErrorDetail = resolved.ErrorDetail,
                    }, null,
                resolved.Outcome == DiscoveryTerminalOutcome.Complete
                    ? DiscoveryTerminalOutcome.Unknown
                    : resolved.Outcome);
        }

        bool ghosted = string.Equals(
            resolved.CustomizedPageStatus,
            nameof(CustomizedPageStatus.Uncustomized),
            StringComparison.OrdinalIgnoreCase);
        string dispositionValue = ghosted
            ? AspxReferenceDispositions.LinkedPhysicalGhosted
            : AspxReferenceDispositions.LinkedPhysicalCustomized;
        string contentOrigin = ghosted ? "verified-ghosted" : "verified-customized-or-physical";
        Guid? physicalOwnerListId = options.Intent == AspxDiscoveryIntent.HomePageOnly ? resolved.ListId : null;
        RawDiscoveryRecord physical = new RawDiscoveryRecord(
            objectId,
            resolved.FileUniqueId,
            physicalOwnerListId?.ToString("D") ?? scope.ListId?.ToString("D") ?? scope.ScopeKey,
            resolved.Name ?? Path.GetFileName(locator),
            resolved.ServerRelativeUrl ?? locator,
            true,
            options.PermissionContext,
            EvidenceMetadata(
                new Uri(scope.WebUrl, locator),
                string.Empty,
                string.Empty,
                "pnp-file-resolution",
                ("referenceSourceKind", sourceKind),
                ("referenceObjectId", objectId),
                ("referenceListId", physicalOwnerListId?.ToString("D") ?? scope.ListId?.ToString("D") ?? string.Empty),
                ("customizedPageStatus", resolved.CustomizedPageStatus ?? "unknown")),
            SiteCollectionId: MetadataGuid(scope.Metadata, "siteCollectionId"),
            WebId: MetadataGuid(scope.Metadata, "webId"),
            // A List.Views URL may point to a page in another library. ResolveFileAsync returns
            // the physical owner for targeted home-page acquisition. Full inventory retains the
            // richer owner observed through the raw list-file surface during evidence merging.
            ListId: physicalOwnerListId,
            FolderUniqueId: null,
            ListItemId: resolved.ListItemId,
            HomePage: IsHomePage(scope, resolved.ServerRelativeUrl ?? locator),
            ContentTypeId: resolved.ContentTypeId,
            PageType: InferPageType(resolved.ContentTypeId),
            LibraryHidden: null,
            CustomizedPageStatusRaw: resolved.CustomizedPageStatus,
            ObservationMethod: method,
            WelcomePageStatus: HomePageStatus(scope, resolved.ServerRelativeUrl ?? locator),
            SiteUrl: MetadataString(scope.Metadata, "siteUrl") ?? scope.WebUrl?.GetLeftPart(UriPartial.Authority),
            WebUrl: scope.WebUrl?.AbsoluteUri);
        return (
            Candidate(
                sourceKind,
                sourceObjectIdentity,
                method,
                locator,
                dispositionValue,
                null,
                resolved.FileUniqueId,
                contentOrigin,
                evidenceRef,
                resolved.EvidenceRef), physical, DiscoveryTerminalOutcome.Complete);
    }

    /// <summary>Records the welcome-page declaration for inventory and resolves a physical file only for explicit HOME acquisition.</summary>
    private async Task<WelcomePageAcquisition> AcquireWelcomePageAsync(
        LiveScope web,
        CancellationToken cancellationToken)
    {
        ISharePointAspxRestClient client =
            await clientFactory.GetAsync(web.WebUrl, cancellationToken).ConfigureAwait(false);
        SharePointModeledValue result = await client.ReadWelcomePageAsync(cancellationToken).ConfigureAwait(false);
        DiscoveryTerminalOutcome outcome =
            result.Outcome == DiscoveryTerminalOutcome.Complete && string.IsNullOrWhiteSpace(result.Value)
                ? DiscoveryTerminalOutcome.Empty
                : result.Outcome;
        RecordModeledValueSurface(
            web,
            "welcome-page:" + web.ScopeKey,
            result,
            outcome,
            AspxSurfaceApplicability.SystemOrVirtualOnly,
            "PnPCoreWelcomePageAuthority");
        if (outcome is DiscoveryTerminalOutcome.Denied or DiscoveryTerminalOutcome.Failed
            or DiscoveryTerminalOutcome.Unknown)
        {
            ReferenceCollector.AddReference(
                Candidate(
                    AspxReferenceSourceKinds.WebWelcomePage,
                    web.ScopeKey,
                    result.Provider + ":" + result.Operation,
                    null,
                    AspxReferenceDispositions.ReferenceUnavailable,
                    result.ErrorCode ?? (outcome == DiscoveryTerminalOutcome.Denied
                        ? "welcome_page_denied"
                        : "welcome_page_failed"),
                    null,
                    "unavailable",
                    result.EvidenceRef));
            return new(outcome, null, null, result.ErrorCode);
        }

        string value = result.Value;
        if (string.IsNullOrWhiteSpace(value))
        {
            ReferenceCollector.AddReference(
                Candidate(
                    AspxReferenceSourceKinds.WebWelcomePage,
                    web.ScopeKey,
                    result.Provider + ":" + result.Operation,
                    value,
                    AspxReferenceDispositions.NonAspx,
                    "welcome_page_success_empty",
                    null,
                    "empty",
                    result.EvidenceRef));
            return new(DiscoveryTerminalOutcome.Empty, value, null, null);
        }

        string absolutePath = value.StartsWith('/')
            ? value
            : web.WebUrl.AbsolutePath.TrimEnd('/') + "/" + value.TrimStart('/');
        welcomePageByWeb[web.WebUrl.AbsoluteUri.TrimEnd('/')] = NormalizeServerRelativePath(absolutePath);
        if (options.Intent != AspxDiscoveryIntent.HomePageOnly)
        {
            ReferenceCollector.AddReference(
                DeclaredReference(
                    web,
                    AspxReferenceSourceKinds.WebWelcomePage,
                    web.ScopeKey,
                    absolutePath,
                    result.Provider + ":" + result.Operation,
                    result.EvidenceRef));
            return new(outcome, absolutePath, null, null);
        }

        (AspxReferenceCandidate Candidate, RawDiscoveryRecord Physical, DiscoveryTerminalOutcome Outcome) resolved =
            await ResolveReferenceAsync(
                    web with { ListId = null },
                    isForm: false,
                    web.ScopeKey,
                    absolutePath,
                    result.EvidenceRef,
                    cancellationToken,
                    AspxReferenceSourceKinds.WebWelcomePage,
                    result.Provider + ":" + result.Operation + " + PnP.Core file resolution")
                .ConfigureAwait(false);
        ReferenceCollector.AddReference(
            resolved.Candidate with
            {
                SourceKind = AspxReferenceSourceKinds.WebWelcomePage,
                AcquisitionMethod = result.Provider + ":" + result.Operation + " + PnP.Core file resolution",
            });
        RawDiscoveryRecord physical = resolved.Physical == null
            ? null
            : resolved.Physical with
            {
                PhysicalLocator = NormalizeServerRelativePath(absolutePath),
                HomePage = true,
                WelcomePageStatus = "Matched",
            };
        return new(resolved.Outcome, absolutePath, physical, resolved.Candidate.ReasonCode);
    }

    /// <summary>Captures the authority and terminal outcome of an already loaded native list snapshot.</summary>
    private void RecordSharedListsSurface(LiveScope web, DiscoveryTerminalOutcome outcome)
    {
        string digest = DiscoveryHash.Of(sharedLists.Items.Select(item => item.GetRawText()).ToArray());
        const string operation = "PnP.Core:Web.Lists(raw Web response projection)";
        AspxSurfaceDenominatorRow row = SurfaceRow(
                web.ScopeKey,
                web.ScopeKey,
                "lists:" + web.ScopeKey,
                operation,
                AllListsSelect,
                string.Empty,
                "PnPCoreSharedListMetadataAuthority",
                AspxSurfaceApplicability.Applicable,
                outcome,
                sharedLists.Items.Count,
                AspxExpectedCountState.Known,
                sharedLists.Items.Count,
                DiscoveryHash.Of(sharedLists.WebUrl.AbsoluteUri, digest),
                0,
                new[]
                {
                    "shared-sdk-web-lists:" + digest, "provider=PnP.Core", "operation=Web.Lists",
                    "complete-raw-expansion;no-continuation-markers;discovery-fields-projected"
                },
                "AllListsAuthority",
                outcome == DiscoveryTerminalOutcome.Empty ? "AuthorityTerminalZero" : null,
                outcome == DiscoveryTerminalOutcome.Empty ? sharedLists.WebUrl.AbsoluteUri : null) with
            {
                ActualMethod = "MODEL", ActualEndpoint = operation, AsOfUtc = sharedLists.ReceivedAtUtc,
            };
        // There was no new REST request, so do not manufacture HTTP pagination receipts.
        ReferenceCollector.AddSurface(row, Array.Empty<AspxPaginationPageReceipt>());
    }

    /// <summary>
    /// Records actual BaseType provenance and per-surface applicability for legacy library, physical-root, Forms-tree, and form/view authorities.
    /// Keeps missing authority unknown and distinguishes library classification from admission of all observed list roots.
    /// </summary>
    private void RecordListApplicability(LiveScope web, LiveScope list, int? template)
    {
        var decision = AspxListApplicabilityPolicy.Evaluate(list.BaseType);
        var applicability = decision.Applicability;
        var counterexample = decision.RuntimeCounterexampleState;
        var outcome = decision.Outcome;
        var expectedState = outcome is DiscoveryTerminalOutcome.Complete or DiscoveryTerminalOutcome.Empty
            ? AspxExpectedCountState.Known
            : AspxExpectedCountState.Unknown;
        var evidence = new[]
        {
            $"actual-BaseType={list.BaseType?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "missing"}",
            $"BaseTemplate={template?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "missing"}",
            $"surface-family={ClassifyListSurface(list, template)}",
            $"Hidden={list.Metadata?.GetValueOrDefault("hidden", "missing") ?? "missing"}",
            $"IsCatalog={list.Metadata?.GetValueOrDefault("isCatalog", "missing") ?? "missing"}",
            "Document-library classification uses actual BaseType; every observed list root is traversed for physical files.",
        };
        ReferenceCollector.AddSurface(
            SurfaceRow(
                    web.ScopeKey,
                    web.ScopeKey,
                    "list-applicability:" + list.ScopeKey,
                    list.Locator,
                    string.Empty,
                    string.Empty,
                    "ActualListBaseTypeAuthority",
                    applicability,
                    outcome,
                    expectedState == AspxExpectedCountState.Known ? 1 : null,
                    expectedState,
                    1,
                    DiscoveryHash.Of("list-applicability", list.ScopeKey),
                    0,
                    evidence,
                    "list-root-files+physical-forms+forms+views") with
                {
                    ActualMethod = sharedLists == null ? "GET" : "MODEL",
                    ActualEndpoint = sharedLists == null
                        ? list.Locator
                        : "PnP.Core:Web.Lists(raw Web response projection)",
                    AsOfUtc = sharedLists?.ReceivedAtUtc ?? DateTimeOffset.UtcNow,
                },
            Array.Empty<AspxPaginationPageReceipt>(),
            outcome == DiscoveryTerminalOutcome.Unknown
                ? new[]
                {
                    counterexample == AspxRuntimeCounterexampleState.Observed
                        ? "not_applicable_runtime_counterexample"
                        : "invalid_or_unspecified_base_type"
                }
                : Array.Empty<string>());

        RecordMatrixDisposition(
            web,
            list,
            "document-library-files",
            decision.RawLibraryRequired
                ? AspxSurfaceApplicability.Applicable
                : list.BaseType == null
                    ? AspxSurfaceApplicability.Unknown
                    : AspxSurfaceApplicability.SystemOrVirtualOnly,
            list.BaseType == null ? DiscoveryTerminalOutcome.Unknown : DiscoveryTerminalOutcome.Complete,
            "DocumentLibraryFilesAuthority",
            evidence);
        RecordMatrixDisposition(
            web,
            list,
            "list-root-files",
            string.IsNullOrWhiteSpace(list.FolderUrl)
                ? AspxSurfaceApplicability.Unknown
                : AspxSurfaceApplicability.Applicable,
            string.IsNullOrWhiteSpace(list.FolderUrl)
                ? DiscoveryTerminalOutcome.Unknown
                : DiscoveryTerminalOutcome.Complete,
            "ListRootFilesAuthority",
            evidence);
        RecordMatrixDisposition(
            web,
            list,
            "physical-forms-tree",
            string.IsNullOrWhiteSpace(list.FolderUrl)
                ? AspxSurfaceApplicability.Unknown
                : AspxSurfaceApplicability.Applicable,
            string.IsNullOrWhiteSpace(list.FolderUrl)
                ? DiscoveryTerminalOutcome.Unknown
                : DiscoveryTerminalOutcome.Complete,
            "PhysicalFormsTreeAuthority",
            evidence);
        RecordMatrixDisposition(
            web,
            list,
            "list-forms",
            decision.Applicability,
            decision.Outcome,
            "AllListFormsAuthority",
            evidence);
        RecordMatrixDisposition(
            web,
            list,
            "list-views",
            decision.Applicability,
            decision.Outcome,
            "AllListViewsAuthority",
            evidence);
    }

    /// <summary>Retains the per-list acquisition matrix disposition and its explicit evidence.</summary>
    private void RecordMatrixDisposition(
        LiveScope web,
        LiveScope list,
        string surface,
        AspxSurfaceApplicability applicability,
        DiscoveryTerminalOutcome outcome,
        string adapter,
        IReadOnlyList<string> evidence)
    {
        bool known = outcome is DiscoveryTerminalOutcome.Complete or DiscoveryTerminalOutcome.Empty;
        AspxSurfaceDenominatorRow row = SurfaceRow(
                web.ScopeKey,
                web.ScopeKey,
                $"applicability:{list.ScopeKey}:{surface}",
                list.Locator,
                string.Empty,
                string.Empty,
                "ReviewedApplicabilityMatrix",
                applicability,
                outcome,
                known ? 1 : null,
                known ? AspxExpectedCountState.Known : AspxExpectedCountState.Unknown,
                known ? 1 : 0,
                DiscoveryHash.Of("applicability", list.ScopeKey, surface, applicability.ToString(), outcome.ToString()),
                0,
                evidence,
                adapter) with
            {
                ActualMethod = "CLASSIFY",
                ClassificationEffect = applicability == AspxSurfaceApplicability.Applicable
                    ? "physical-and-reference"
                    : applicability == AspxSurfaceApplicability.SystemOrVirtualOnly
                        ? "reference-first"
                        : "fail-closed",
            };
        ReferenceCollector.AddSurface(
            row,
            Array.Empty<AspxPaginationPageReceipt>(),
            known ? Array.Empty<string>() : new[] { $"applicability:{list.ScopeKey}:{surface}:unknown" });
    }

    /// <summary>Names the observed list surface for diagnostics without gating physical root traversal.</summary>
    private static string ClassifyListSurface(LiveScope list, int? template)
    {
        bool catalog = string.Equals(
            list.Metadata?.GetValueOrDefault("isCatalog"),
            "True",
            StringComparison.OrdinalIgnoreCase);
        if (catalog || list.FolderUrl?.Contains("/_catalogs/", StringComparison.OrdinalIgnoreCase) == true)
            return template == 116 || list.FolderUrl?.Contains("masterpage", StringComparison.OrdinalIgnoreCase) == true
                ? "catalog-page-layout-library"
                : "catalog-library";
        if (template is 119 or 850) return "page-library";
        return list.BaseType == (int)ListBaseType.DocumentLibrary ? "document-library" : "list";
    }

    /// <summary>Reads only a Web-root folder identity; neither SDK child collection can bypass bounded REST acquisition.</summary>
    private async Task<LiveScope> ReadFolderIdentityAsync(LiveScope scope, CancellationToken cancellationToken)
    {
        scope = PhysicalScope(scope);
        if (scope.SourceKind != DiscoverySourceKind.WebRootFiles ||
            MetadataGuid(scope.Metadata, "folderUniqueId") != null)
        {
            return scope;
        }

        string key = FolderIdentity(scope);
        // The root folder of a web is named by the path of the web's address, which escapes a space (%20) and a letter
        // outside ASCII (%C3%A9). SharePoint takes a folder by its decoded path and answers that path, so the lookup
        // sends the decoded path and compares the answer with it.
        string path = scope.Role == "web-root-folder" ? DecodedPath(scope.FolderUrl) : scope.FolderUrl;
        if (!modeledFolders.TryGetValue(key, out SharePointModeledFolderResult result))
        {
            ISharePointAspxRestClient client =
                await clientFactory.GetAsync(scope.WebUrl, cancellationToken).ConfigureAwait(false);
            result = await client.ReadFolderAsync(path, cancellationToken).ConfigureAwait(false);
            modeledFolders[key] = result with
            {
                Files = Array.Empty<SharePointModeledFile>(), Folders = Array.Empty<SharePointModeledFolder>(),
            };
        }

        bool known = Guid.TryParse(result.FolderUniqueId, out Guid identity) && identity != Guid.Empty && string.Equals(
            NormalizeServerRelativePath(result.FolderServerRelativeUrl)?.TrimEnd('/'),
            NormalizeServerRelativePath(path)?.TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);
        if (known)
        {
            observedFolderIds[key] = identity.ToString("D");
        }

        DiscoveryTerminalOutcome outcome = known ? DiscoveryTerminalOutcome.Complete : result.Outcome;
        string surfaceId = "folder-identity:" + scope.ScopeKey;
        AspxSurfaceDenominatorRow surface = SurfaceRow(
                scope.ScopeKey,
                scope.ParentScopeKey,
                surfaceId,
                scope.FolderUrl,
                "UniqueId,ServerRelativeUrl",
                string.Empty,
                "PnPCoreFolderIdentityMetadata",
                AspxSurfaceApplicability.Applicable,
                outcome,
                known ? 1 : null,
                known ? AspxExpectedCountState.Known : AspxExpectedCountState.Unknown,
                known ? 1 : 0,
                DiscoveryHash.Of(result.Provider, result.Operation, result.FolderUniqueId),
                0,
                new[] { result.EvidenceRef, "provider=" + result.Provider, "operation=" + result.Operation },
                PnP.Scanning.Core.Services.IncompleteListingRules.FolderIdentityLookup,
                null,
                null) with
            {
                ActualMethod = "MODEL",
                ActualEndpoint = result.Provider + ":" + result.Operation,
                AsOfUtc = result.ReceivedAtUtc,
                ClassificationEffect = "metadata-only",
            };
        ReferenceCollector.AddSurface(
            surface,
            Array.Empty<AspxPaginationPageReceipt>(),
            known
                ? Array.Empty<string>()
                : new[] { surfaceId + ":" + PnP.Scanning.Core.Services.IncompleteListingRules.FolderIdentityUnavailableCode });
        return PhysicalScope(scope);
    }

    /// <summary>Shares child-folder traversal metadata without collapsing parent scopes or fabricating HTTP receipts.</summary>
    private async Task<LiveCollectionResult> ReadFolderCollectionAsync(
        LiveScope scope,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string key = FolderIdentity(scope);
        if (folderCollections.TryGetValue(key, out LiveCollectionResult existing))
        {
            RecordCacheSurface(existing.Surface, scope, "folders");
            return existing;
        }

        Guid? rangesList = RangesList(scope);
        if (rangesList is Guid switched && itemRanges.TryGetValue(switched, out ItemRanges cachedRanges) &&
            (IsComplete(cachedRanges.Outcome) || HasFolderRangeIdentityConflict(scope, cachedRanges)))
            return await FoldersFromRangesAsync(scope, switched, key, cancellationToken).ConfigureAwait(false);

        Uri endpoint = FolderEndpoint(scope, "Folders", FoldersSelect);
        LiveCollectionResult result = await ReadCollectionAsync(
                scope.ScopeKey,
                scope.ParentScopeKey,
                "folders:" + scope.ScopeKey,
                endpoint,
                FoldersSelect,
                string.Empty,
                AspxSurfaceApplicability.Applicable,
                PnP.Scanning.Core.Services.IncompleteListingRules.FolderListing,
                cancellationToken)
            .ConfigureAwait(false);
        if (rangesList != null && result.Validation.Outcome is DiscoveryTerminalOutcome.Failed &&
            result.Pages.Count > 0 && IsListViewThreshold(result.Pages[^1].Page))
        {
            // SharePoint refused the subfolders of a folder above the list view threshold: its list is read by item ID
            // ranges, and the subfolders come from that read.
            rangesCauses.TryAdd(
                rangesList.Value,
                "the list view threshold refused the listing of the subfolders of " + scope.FolderUrl);
            return await FoldersFromRangesAsync(scope, rangesList.Value, key, cancellationToken).ConfigureAwait(false);
        }

        if (result.Items.Any(item => string.IsNullOrWhiteSpace(PropertyString(item, "ServerRelativeUrl"))))
        {
            AspxSurfaceDenominatorRow incomplete = result.Surface with
            {
                TerminalOutcome = DiscoveryTerminalOutcome.Unknown,
                ExpectedCount = null,
                ExpectedCountState = AspxExpectedCountState.Unknown,
                AggregateEffect = "unknown",
            };
            ReferenceCollector.AddSurface(
                incomplete,
                Array.Empty<AspxPaginationPageReceipt>(),
                new[] { incomplete.SurfaceId + ":folder_url_missing" });
            result = result with
            {
                Validation = result.Validation with { Outcome = DiscoveryTerminalOutcome.Unknown },
                Surface = incomplete
            };
        }

        if (IsComplete(result.Validation.Outcome))
        {
            folderCollections[key] = result;
        }

        return result;
    }

    /// <summary>
    /// The list a folder's files and subfolders are read from by item ID ranges once SharePoint refused one of its
    /// folders by the list view threshold: the folder's list, unless the folder is that list's Forms folder (or below
    /// it), whose files are no list items. Null for a folder outside any list.
    /// </summary>
    private Guid? RangesList(LiveScope scope)
    {
        if (scope.ListId is not Guid listId || scope.Role == "physical-forms") return null;
        LiveScope owner = PhysicalOwner(scope, scope.FolderUrl);
        string path = NormalizeServerRelativePath(scope.FolderUrl)?.TrimEnd('/');
        if (owner?.ListId != listId || path == null) return null;
        string forms = NormalizeServerRelativePath(owner.FolderUrl).TrimEnd('/') + "/Forms";
        return path.Equals(forms, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(forms + "/", StringComparison.OrdinalIgnoreCase)
            ? null
            : listId;
    }

    /// <summary>Recognizes a request SharePoint refused by the list view threshold.</summary>
    private static bool IsListViewThreshold(SharePointRestPage page) =>
        page?.ErrorCode != null &&
        (page.ErrorCode.Contains("-2147024860", StringComparison.Ordinal) ||
         page.ErrorCode.Contains("SPQueryThrottledException", StringComparison.Ordinal));

    /// <summary>
    /// Serves the files of a folder from the read of its list by item ID ranges: the pages whose parent folder it is.
    /// Records the folder's files as found there, so the listing SharePoint refused is recovered by it.
    /// </summary>
    private async Task<RawDiscoveryBatch> FilesFromRangesAsync(
        LiveScope scope,
        Guid listId,
        string key,
        CancellationToken cancellationToken)
    {
        ItemRanges ranges = await ReadItemRangesAsync(scope, listId, cancellationToken).ConfigureAwait(false);
        bool folderConflict = HasFolderRangeIdentityConflict(scope, ranges);
        string folderKey = FolderKey(scope.FolderUrl);
        RawDiscoveryRecord[] candidates = folderConflict
            ? Array.Empty<RawDiscoveryRecord>()
            : ranges.Pages[folderKey]
                .Select(page => RangeRecord(scope, page))
                .ToArray();
        IReadOnlyList<RawDiscoveryRecord> records = candidates.Length == 0
            ? Array.Empty<RawDiscoveryRecord>()
            : ObservePhysicalRecords(
                scope,
                candidates,
                "item-ranges-files:" + scope.ScopeKey);
        bool missingIdentity = !folderConflict && invalidFileIdentityScopes.Contains(scope.ScopeKey);
        int found = candidates.Count(record => Guid.TryParse(record.FileUniqueId, out Guid id) && id != Guid.Empty);
        string overrideGap = missingIdentity
            ? MissingFileIdentity
            : folderConflict
                ? DiscoveryGapCodes.ChangedDuringScan
                : null;
        AspxSurfaceDenominatorRow surface = RangesSurface(
            scope,
            "item-ranges-files:",
            ranges,
            found,
            PnP.Scanning.Core.Services.IncompleteListingRules.ItemRangesFiles,
            overrideGap);
        if (overrideGap == null && IsComplete(surface.TerminalOutcome)) completedFileCollections[key] = surface;
        return new RawDiscoveryBatch(
            0,
            DiscoveryHash.Of("item-ranges-files", key),
            ranges.ChainHash,
            records,
            true,
            surface.TerminalOutcome,
            GapCode: overrideGap ?? (IsComplete(surface.TerminalOutcome) ? null : ranges.GapCode),
            GapDetail: missingIdentity
                ? "Item ID range authority returned an ASPX file without a real File.UniqueId; no physical identity was minted."
                : folderConflict
                    ? "The folder was moved, renamed, replaced, or deleted between folder enumeration and item ID range recovery."
                    : IsComplete(surface.TerminalOutcome)
                        ? null
                        : "The read of this folder's list by item ID ranges did not finish; its files are not all known.");
    }

    /// <summary>Serves the subfolders of a folder from the read of its list by item ID ranges.</summary>
    private async Task<LiveCollectionResult> FoldersFromRangesAsync(
        LiveScope scope,
        Guid listId,
        string key,
        CancellationToken cancellationToken)
    {
        ItemRanges ranges = await ReadItemRangesAsync(scope, listId, cancellationToken).ConfigureAwait(false);
        bool folderConflict = HasFolderRangeIdentityConflict(scope, ranges);
        JsonElement[] folders = folderConflict
            ? Array.Empty<JsonElement>()
            : ranges.Folders[FolderKey(scope.FolderUrl)]
                .Select(folder => JsonSerializer.SerializeToElement(
                    new { folder.UniqueId, folder.Name, ServerRelativeUrl = folder.Url }))
                .ToArray();
        string overrideGap = folderConflict ? DiscoveryGapCodes.ChangedDuringScan : null;
        AspxSurfaceDenominatorRow surface = RangesSurface(scope, "item-ranges-folders:", ranges, folders.Length,
            PnP.Scanning.Core.Services.IncompleteListingRules.ItemRangesFolders, overrideGap);
        string resolvedGap = overrideGap ?? ranges.GapCode;
        LiveCollectionResult result = new LiveCollectionResult(
            folders,
            Array.Empty<LivePage>(),
            new AspxPaginationValidation(
                surface.TerminalOutcome,
                ranges.ChainHash,
                0,
                resolvedGap == null ? Array.Empty<string>() : new[] { resolvedGap }),
            null,
            surface);
        if (overrideGap == null && IsComplete(surface.TerminalOutcome)) folderCollections[key] = result;
        return result;
    }

    /// <summary>
    /// Detects when a scheduled folder scope conflicts with the range hierarchy:
    /// - Positive identity contradictions (same path with a different observed GUID, same GUID at a different path, or
    ///   an intra-read GUID/path conflict) establish a conflict even during a partial range read.
    /// - A missing path establishes a conflict only when the range folder census completed; otherwise the underlying
    ///   acquisition failure (Failed/Denied/Truncated) is preserved without inferring a concurrent change.
    /// </summary>
    private static bool HasFolderRangeIdentityConflict(LiveScope scope, ItemRanges ranges)
    {
        string folderKey = FolderKey(scope.FolderUrl);
        if (!string.IsNullOrEmpty(folderKey) && ranges.ConflictedFolderKeys.Contains(folderKey))
            return true;
        if (MetadataGuid(scope.Metadata, "folderUniqueId") is Guid expectedFolderId)
        {
            if (ranges.ConflictedFolderIds.Contains(expectedFolderId))
                return true;
            if (ranges.FolderPathByUniqueId.TryGetValue(expectedFolderId, out string observedPath) &&
                !string.Equals(observedPath, folderKey, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrEmpty(folderKey) &&
                ranges.FolderUniqueIdByPath.TryGetValue(folderKey, out Guid observedIdAtPath) &&
                observedIdAtPath != expectedFolderId)
                return true;
        }

        if (ranges.FolderCensusComplete &&
            !string.IsNullOrEmpty(folderKey) &&
            !ranges.ObservedFolderKeys.Contains(folderKey))
            return true;

        return false;
    }

    /// <summary>
    /// Records what a folder took from the read of its list by item ID ranges: its files or its subfolders, under the
    /// folder's own scope, referencing the list's range-read manifest without duplicating every request reference.
    /// </summary>
    private AspxSurfaceDenominatorRow RangesSurface(
        LiveScope scope,
        string prefix,
        ItemRanges ranges,
        int found,
        string adapter,
        string overrideGapCode = null)
    {
        bool hasOverrideGap = !string.IsNullOrEmpty(overrideGapCode);
        bool complete = !hasOverrideGap && IsComplete(ranges.Outcome);
        DiscoveryTerminalOutcome outcome = hasOverrideGap
            ? DiscoveryTerminalOutcome.Unknown
            : !complete
                ? ranges.Outcome
                : found == 0
                    ? DiscoveryTerminalOutcome.Empty
                    : DiscoveryTerminalOutcome.Complete;
        string surfaceId = prefix + scope.ScopeKey;
        string gapCode = overrideGapCode ?? ranges.GapCode ?? "item_ranges_incomplete";
        AspxSurfaceDenominatorRow row = SurfaceRow(
            scope.ScopeKey,
            scope.ParentScopeKey,
            surfaceId,
            ranges.Endpoint.AbsoluteUri,
            ranges.Select,
            ranges.Filter,
            "SharePointRestListItemRanges",
            AspxSurfaceApplicability.Applicable,
            outcome,
            complete ? found : null,
            complete ? AspxExpectedCountState.Known : AspxExpectedCountState.Unknown,
            found,
            ranges.ChainHash,
            0,
            ranges.EvidenceRefs,
            adapter,
            outcome == DiscoveryTerminalOutcome.Empty ? "AuthorityTerminalZero" : null,
            outcome == DiscoveryTerminalOutcome.Empty ? ranges.Endpoint.AbsoluteUri : null);
        ReferenceCollector.AddSurface(
            row,
            Array.Empty<AspxPaginationPageReceipt>(),
            complete ? Array.Empty<string>() : new[] { surfaceId + ":" + gapCode });
        return row;
    }

    /// <summary>
    /// Reads a list by item ID ranges, once per list: its highest item ID (ordered by ID, one row: the first page of
    /// that request, whose next page SharePoint offers whenever the list holds more than one item and is not
    /// followed), then each range of <see cref="ItemRangeSize"/> IDs, every page of it. A library's range is read
    /// twice, for its pages (File_x0020_Type aspx, with their file's customization status and size) and for its folders
    /// (FSObjType 1); another list's range is read whole and its pages and folders are picked here. The setup path of
    /// each page served from a template, or whose customization status is unknown, is then read from its property bag.
    /// Every request, each page of a range included, counts toward <see cref="MaximumItemRangeRequests"/> as it is sent;
    /// a list that needs more is read up to there and named a gap.
    /// </summary>
    private async Task<ItemRanges> ReadItemRangesAsync(LiveScope scope, Guid listId, CancellationToken cancellationToken)
    {
        if (itemRanges.TryGetValue(listId, out ItemRanges known)) return known;
        cancellationToken.ThrowIfCancellationRequested();
        LiveScope owner = PhysicalOwner(scope, scope.FolderUrl);
        bool library = owner?.BaseType == 1;
        string items = "_api/web/lists(guid'" + listId.ToString("D") + "')/items";
        string read = "item-ranges:" + listId.ToString("D");
        string adapter = PnP.Scanning.Core.Services.IncompleteListingRules.ItemRangesRead;
        List<AspxSurfaceDenominatorRow> surfaces = new List<AspxSurfaceDenominatorRow>();
        List<RangePage> pages = new List<RangePage>();
        List<RangeFolder> folders = new List<RangeFolder>();
        // Track transport/budget outcome separately from per-record validation outcome so a single malformed record
        // retains an Unknown verdict without aborting subsequent independent ranges, folder reads or non-library lookups.
        DiscoveryTerminalOutcome requestOutcome = DiscoveryTerminalOutcome.Complete;
        DiscoveryTerminalOutcome validationOutcome = DiscoveryTerminalOutcome.Complete;
        string gapCode = null;
        int requests = 0;
        Uri first = Endpoint(scope.WebUrl, items + "?$select=Id&$orderby=Id%20desc&$top=1");

        void Capped()
        {
            requestOutcome = DiscoveryTerminalOutcome.Truncated;
            gapCode = PnP.Scanning.Core.Services.IncompleteListingRules.ItemRangesCappedCode;
            ReferenceCollector.AddGap(read + ":" + gapCode);
        }

        async Task<LiveCollectionResult> ReadAsync(
            string surfaceId,
            Uri endpoint,
            string select,
            string filter,
            bool firstPageOnly = false)
        {
            LiveCollectionResult collection = await ReadCollectionAsync(
                    scope.ScopeKey,
                    scope.ParentScopeKey,
                    surfaceId,
                    endpoint,
                    select,
                    filter,
                    AspxSurfaceApplicability.Applicable,
                    adapter,
                    cancellationToken,
                    firstPageOnly: firstPageOnly,
                    pageLimit: Math.Max(1, MaximumItemRangeRequests - requests),
                    pageLimitCode: PnP.Scanning.Core.Services.IncompleteListingRules.ItemRangesCappedCode)
                .ConfigureAwait(false);
            requests += Math.Max(1, collection.Pages.Count);
            surfaces.Add(collection.Surface);
            if (collection.Validation.GapCodes.Contains(
                    PnP.Scanning.Core.Services.IncompleteListingRules.ItemRangesCappedCode,
                    StringComparer.Ordinal))
                Capped();
            else if (!IsComplete(collection.Validation.Outcome) && IsComplete(requestOutcome))
            {
                requestOutcome = collection.Validation.Outcome;
                gapCode ??= collection.Validation.GapCodes.FirstOrDefault(code => !string.IsNullOrWhiteSpace(code))
                            ?? collection.Pages.LastOrDefault(page => !string.IsNullOrWhiteSpace(page.Page.ErrorCode))?.Page.ErrorCode;
            }
            return collection;
        }

        void RecordMalformed(string code)
        {
            validationOutcome = MergeOutcome(validationOutcome, DiscoveryTerminalOutcome.Unknown);
            gapCode ??= code;
            ReferenceCollector.AddGap(read + ":" + code);
        }

        bool folderRecordMalformed = false;

        static bool HasConsistentParent(string url, string parent)
        {
            if (string.IsNullOrWhiteSpace(parent)) return false;
            string expected = ParentPath(url);
            return expected != null && string.Equals(parent, expected, StringComparison.OrdinalIgnoreCase);
        }

        Uri RangeEndpoint(string select, string filter, string expand = null) =>
            Endpoint(
                scope.WebUrl,
                items + "?$select=" + select + (expand == null ? string.Empty : "&$expand=" + expand) + "&$filter=" +
                Uri.EscapeDataString(filter) + "&$top=" + ItemRangeSize.ToString(System.Globalization.CultureInfo.InvariantCulture));

        LiveCollectionResult highest = await ReadAsync(read + ":highest", first, "Id", string.Empty, firstPageOnly: true)
            .ConfigureAwait(false);
        int top = 0;
        if (IsComplete(requestOutcome) && highest.Items.Count > 0)
        {
            int? parsedTop = highest.Items.Select(item => PropertyInt(item, "Id"))
                .Where(id => id is > 0)
                .Max();
            if (parsedTop == null)
            {
                requestOutcome = DiscoveryTerminalOutcome.Unknown;
                gapCode ??= "item_ranges_invalid_highest_id";
                ReferenceCollector.AddGap(read + ":" + gapCode);
            }
            else
            {
                top = parsedTop.Value;
            }
        }
        for (int start = 1; IsComplete(requestOutcome) && start <= top; start += ItemRangeSize)
        {
            if (requests + (library ? 2 : 1) > MaximumItemRangeRequests)
            {
                Capped();
                break;
            }

            string range = "Id ge " + start.ToString(System.Globalization.CultureInfo.InvariantCulture) + " and Id lt " +
                           (start + ItemRangeSize).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string id = start.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (library)
            {
                string pagesFilter = range + " and File_x0020_Type eq 'aspx'";
                Uri pagesEndpoint = RangeEndpoint(RangePagesSelect, pagesFilter, "File");
                LiveCollectionResult found = await ReadAsync(read + ":pages:" + id, pagesEndpoint, RangePagesSelect, pagesFilter)
                    .ConfigureAwait(false);
                foreach (JsonElement item in found.Items)
                {
                    RangePage page = RangePage.From(item, pagesEndpoint, RangePagesSelect, pagesFilter,
                        NestedString(item, "File", "CustomizedPageStatus"), NestedString(item, "File", "Length"));
                    if (string.IsNullOrWhiteSpace(page.Url))
                        RecordMalformed("file_url_missing");
                    else if (!HasConsistentParent(page.Url, page.Folder))
                        RecordMalformed("file_parent_invalid");
                    else
                        pages.Add(page);
                }
                if (!IsComplete(requestOutcome)) break;
                if (requests >= MaximumItemRangeRequests)
                {
                    Capped();
                    break;
                }

                string foldersFilter = range + " and FSObjType eq 1";
                LiveCollectionResult subfolders = await ReadAsync(
                        read + ":folders:" + id,
                        RangeEndpoint(RangeFoldersSelect, foldersFilter),
                        RangeFoldersSelect,
                        foldersFilter)
                    .ConfigureAwait(false);
                foreach (JsonElement item in subfolders.Items)
                {
                    RangeFolder folder = RangeFolder.From(item);
                    if (string.IsNullOrWhiteSpace(folder.Url))
                    {
                        folderRecordMalformed = true;
                        RecordMalformed("folder_url_missing");
                    }
                    else if (!HasConsistentParent(folder.Url, folder.Parent))
                    {
                        folderRecordMalformed = true;
                        RecordMalformed("folder_parent_invalid");
                    }
                    else
                    {
                        folders.Add(folder);
                    }
                }
            }
            else
            {
                Uri itemsEndpoint = RangeEndpoint(RangeItemsSelect, range);
                LiveCollectionResult found = await ReadAsync(read + ":items:" + id, itemsEndpoint, RangeItemsSelect, range)
                    .ConfigureAwait(false);
                foreach (JsonElement item in found.Items)
                {
                    if (PropertyInt(item, "FSObjType") == 1)
                    {
                        RangeFolder folder = RangeFolder.From(item);
                        if (string.IsNullOrWhiteSpace(folder.Url))
                        {
                            folderRecordMalformed = true;
                            RecordMalformed("folder_url_missing");
                        }
                        else if (!HasConsistentParent(folder.Url, folder.Parent))
                        {
                            folderRecordMalformed = true;
                            RecordMalformed("folder_parent_invalid");
                        }
                        else
                        {
                            folders.Add(folder);
                        }
                    }
                    else if (string.Equals(
                                 Path.GetExtension(PropertyString(item, "FileLeafRef") ?? PropertyString(item, "FileRef")),
                                 ".aspx",
                                 StringComparison.OrdinalIgnoreCase))
                    {
                        RangePage page = RangePage.From(item, itemsEndpoint, RangeItemsSelect, range, null, null);
                        if (string.IsNullOrWhiteSpace(page.Url))
                            RecordMalformed("file_url_missing");
                        else if (!HasConsistentParent(page.Url, page.Folder))
                            RecordMalformed("file_parent_invalid");
                        else
                            pages.Add(page);
                    }
                }
            }
        }

        // Capture whether every item-ID range across [1..top] completed without malformed/dropped folder records
        // before non-library reference lookups run; absence-based reconciliation requires a complete folder census.
        bool folderCensusComplete = IsComplete(requestOutcome) && !folderRecordMalformed;

        // Non-library lists store their view and form .aspx files directly in the list root (outside /Forms) and not
        // as list items. Resolve declared view/form ASPX files authoritatively via GetFileByServerRelativePath so they
        // enter physical inventory instead of being silently omitted. Each declaration collection and individual file
        // lookup runs independently within the request budget, and partial results received before a continuation
        // failure are still resolved while preserving the incomplete verdict.
        ISharePointAspxRestClient client = null;
        if (!library && IsComplete(requestOutcome))
        {
            string listRootPath = FolderKey(owner?.FolderUrl ?? scope.FolderUrl);
            HashSet<string> knownUrls = new(
                pages.Where(page => !string.IsNullOrWhiteSpace(page.Url)).Select(page => FolderKey(page.Url)),
                StringComparer.OrdinalIgnoreCase);
            List<string> declaredAspx = new();
            HashSet<string> declaredSeen = new(StringComparer.OrdinalIgnoreCase);
            bool formsExcluded = AspxSystemListFormsPolicy.Create(
                owner?.Metadata ?? scope.Metadata,
                owner?.FolderUrl ?? scope.FolderUrl,
                options.PlatformBuildRef) != null;
            DiscoveryTerminalOutcome nonLibraryOutcome = DiscoveryTerminalOutcome.Complete;
            bool capped = false;

            async Task CollectDeclaredAsync(bool isForm, string name, string select)
            {
                if (capped) return;
                LiveCollectionResult refs;
                if (listReferenceCollections.TryGetValue((listId, isForm), out LiveCollectionResult existingRefs))
                {
                    refs = existingRefs;
                }
                else
                {
                    if (requests >= MaximumItemRangeRequests)
                    {
                        Capped();
                        capped = true;
                        return;
                    }

                    Uri refEndpoint = Endpoint(
                        scope.WebUrl,
                        $"_api/web/lists(guid'{listId:D}')/{name}?$select={select}");
                    refs = await ReadCollectionAsync(
                            scope.ScopeKey,
                            scope.ParentScopeKey,
                            read + ":" + name.ToLowerInvariant(),
                            refEndpoint,
                            select,
                            string.Empty,
                            AspxSurfaceApplicability.SystemOrVirtualOnly,
                            isForm ? "AllListFormsAuthority" : "AllListViewsAuthority",
                            cancellationToken,
                            pageLimit: Math.Max(1, MaximumItemRangeRequests - requests),
                            pageLimitCode: PnP.Scanning.Core.Services.IncompleteListingRules.ItemRangesCappedCode)
                        .ConfigureAwait(false);
                    requests += Math.Max(1, refs.Pages.Count);
                    surfaces.Add(refs.Surface);
                    listReferenceCollections.TryAdd((listId, isForm), refs);
                    if (refs.Validation.GapCodes.Contains(
                            PnP.Scanning.Core.Services.IncompleteListingRules.ItemRangesCappedCode,
                            StringComparer.Ordinal))
                    {
                        Capped();
                        capped = true;
                    }
                }

                if (!IsComplete(refs.Validation.Outcome))
                {
                    nonLibraryOutcome = MergeOutcome(nonLibraryOutcome, refs.Validation.Outcome);
                    gapCode ??= "non_library_" + name.ToLowerInvariant() + "_unreadable";
                }

                // Process all declarations already acquired on successful pages even when a continuation page failed.
                foreach (JsonElement item in refs.Items)
                {
                    string raw = PropertyString(item, "ServerRelativeUrl");
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string normalized = NormalizeServerRelativePath(ReferenceLocator(scope, raw));
                    if (string.IsNullOrWhiteSpace(normalized) ||
                        !string.Equals(Path.GetExtension(normalized), ".aspx", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string normalizedKey = FolderKey(normalized);
                    if (!string.IsNullOrEmpty(listRootPath) &&
                        !normalizedKey.StartsWith(listRootPath + "/", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (knownUrls.Contains(normalizedKey) || !declaredSeen.Add(normalizedKey)) continue;
                    declaredAspx.Add(normalized);
                }
            }

            if (!formsExcluded) await CollectDeclaredAsync(true, "Forms", FormsSelect).ConfigureAwait(false);
            await CollectDeclaredAsync(false, "Views", ViewsSelect).ConfigureAwait(false);

            const string physicalFileSelect = "UniqueId,Name,ServerRelativeUrl,CustomizedPageStatus,Length,Properties";
            foreach (string declaredUrl in declaredAspx)
            {
                if (capped) break;
                if (requests >= MaximumItemRangeRequests)
                {
                    Capped();
                    capped = true;
                    break;
                }

                client ??= await clientFactory.GetAsync(scope.WebUrl, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                Uri fileEndpoint = Endpoint(
                    scope.WebUrl,
                    "_api/web/GetFileByServerRelativePath(decodedUrl=@u)?@u=" + PathParameter(declaredUrl) +
                    "&$select=" + physicalFileSelect + "&$expand=Properties");
                requests++;
                SharePointRestPage answer = await client.GetPageAsync(fileEndpoint, cancellationToken)
                    .ConfigureAwait(false);
                if (answer.StatusCode == HttpStatusCode.NotFound) continue;
                if (answer.Outcome != DiscoveryTerminalOutcome.Complete || answer.Items.Count != 1)
                {
                    DiscoveryTerminalOutcome failureOutcome = !IsComplete(answer.Outcome)
                        ? answer.Outcome
                        : DiscoveryTerminalOutcome.Failed;
                    nonLibraryOutcome = MergeOutcome(nonLibraryOutcome, failureOutcome);
                    gapCode ??= "non_library_reference_file_unreadable";
                    ReferenceCollector.AddGap(read + ":non_library_reference_file_unreadable");
                    continue;
                }

                JsonElement file = answer.Items[0];
                string resolvedUrl = NormalizeServerRelativePath(PropertyString(file, "ServerRelativeUrl")) ??
                                     declaredUrl;
                pages.Add(new RangePage(
                    ItemId: null,
                    UniqueId: PropertyString(file, "UniqueId"),
                    Name: PropertyString(file, "Name") ?? resolvedUrl[(resolvedUrl.LastIndexOf('/') + 1)..],
                    Url: resolvedUrl,
                    Folder: ParentPath(resolvedUrl),
                    ContentTypeId: null,
                    Status: PropertyString(file, "CustomizedPageStatus"),
                    Length: PropertyString(file, "Length"),
                    SetupPath: NestedString(file, "Properties", RestSetupPathProperty),
                    PropertiesRead: true,
                    Endpoint: fileEndpoint,
                    Select: physicalFileSelect,
                    Filter: string.Empty));
            }

            if (!IsComplete(nonLibraryOutcome))
                requestOutcome = MergeOutcome(requestOutcome, nonLibraryOutcome);
        }

        // Verify acquired range hierarchy and reconcile against scheduled/cached folder identities:
        // - Positive identity contradictions (same path with a different GUID, same GUID at a different path, or a
        //   newly appearing folder under an already-cached parent) fire even on partial range reads.
        // - Absence checks (unreachable parents or missing triggering folder) require a complete folder census so
        //   failed/denied/capped reads preserve their real acquisition outcome and gap code.
        string listRootKey = FolderKey(owner?.FolderUrl ?? scope.FolderUrl);
        HashSet<string> observedFolderKeys = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<Guid, string> folderPathByUniqueId = new();
        Dictionary<string, Guid> folderUniqueIdByPath = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> conflictedFolderKeys = new(StringComparer.OrdinalIgnoreCase);
        HashSet<Guid> conflictedFolderIds = new();
        if (!string.IsNullOrEmpty(listRootKey))
        {
            observedFolderKeys.Add(listRootKey);
            Dictionary<string, string> folderParents = new(StringComparer.OrdinalIgnoreCase);
            bool positiveFolderConflict = false;
            foreach (RangeFolder f in folders)
            {
                string folderKey = FolderKey(f.Url);
                if (string.IsNullOrEmpty(folderKey)) continue;
                observedFolderKeys.Add(folderKey);
                folderParents.TryAdd(folderKey, FolderKey(f.Parent));
                if (Guid.TryParse(f.UniqueId, out Guid folderGuid) && folderGuid != Guid.Empty)
                {
                    if (folderUniqueIdByPath.TryGetValue(folderKey, out Guid existingGuidAtPath) &&
                        existingGuidAtPath != folderGuid)
                    {
                        conflictedFolderKeys.Add(folderKey);
                        conflictedFolderIds.Add(existingGuidAtPath);
                        conflictedFolderIds.Add(folderGuid);
                        positiveFolderConflict = true;
                    }
                    else
                    {
                        folderUniqueIdByPath[folderKey] = folderGuid;
                    }

                    if (folderPathByUniqueId.TryGetValue(folderGuid, out string existingPathForGuid) &&
                        !string.Equals(existingPathForGuid, folderKey, StringComparison.OrdinalIgnoreCase))
                    {
                        conflictedFolderIds.Add(folderGuid);
                        conflictedFolderKeys.Add(existingPathForGuid);
                        conflictedFolderKeys.Add(folderKey);
                        positiveFolderConflict = true;
                    }
                    else
                    {
                        folderPathByUniqueId[folderGuid] = folderKey;
                    }
                }
            }

            if (folderCensusComplete)
            {
                Dictionary<string, bool> reachableCache = new(StringComparer.OrdinalIgnoreCase)
                {
                    [listRootKey] = true,
                };

                bool IsReachableFromRoot(string folderKey)
                {
                    if (string.IsNullOrEmpty(folderKey)) return false;
                    if (reachableCache.TryGetValue(folderKey, out bool cached)) return cached;
                    List<string> chain = new();
                    HashSet<string> visiting = new(StringComparer.OrdinalIgnoreCase);
                    string cursor = folderKey;
                    bool reached = false;
                    while (!string.IsNullOrEmpty(cursor))
                    {
                        if (reachableCache.TryGetValue(cursor, out bool knownResult))
                        {
                            reached = knownResult;
                            break;
                        }

                        if (!visiting.Add(cursor))
                        {
                            reached = false;
                            break;
                        }

                        chain.Add(cursor);
                        if (!folderParents.TryGetValue(cursor, out string parentKey))
                        {
                            reached = false;
                            break;
                        }

                        cursor = parentKey;
                    }

                    foreach (string node in chain) reachableCache[node] = reached;
                    return reached;
                }

                foreach (RangeFolder f in folders)
                {
                    if (!IsReachableFromRoot(FolderKey(f.Url)))
                    {
                        RecordMalformed("folder_parent_unreachable");
                        break;
                    }
                }

                foreach (RangePage p in pages)
                {
                    if (!IsReachableFromRoot(FolderKey(p.Folder)))
                    {
                        RecordMalformed("file_parent_unreachable");
                        break;
                    }
                }
            }

            string triggerKey = FolderKey(scope.FolderUrl);
            Guid? triggerGuid = MetadataGuid(scope.Metadata, "folderUniqueId");
            bool triggerGuidMoved = triggerGuid is Guid expectedTriggerGuid &&
                                    folderPathByUniqueId.TryGetValue(expectedTriggerGuid, out string movedPath) &&
                                    !string.Equals(movedPath, triggerKey, StringComparison.OrdinalIgnoreCase);
            bool triggerPathReplaced = triggerGuid is Guid expectedPathGuid &&
                                       !string.IsNullOrEmpty(triggerKey) &&
                                       folderUniqueIdByPath.TryGetValue(triggerKey, out Guid observedPathGuid) &&
                                       observedPathGuid != expectedPathGuid;
            bool triggerMissing = folderCensusComplete &&
                                  !string.IsNullOrEmpty(triggerKey) &&
                                  !observedFolderKeys.Contains(triggerKey);
            bool changedDuringScan = positiveFolderConflict || triggerGuidMoved || triggerPathReplaced || triggerMissing;
            if (folders.Count > 0)
            {
                string authority = scope.WebUrl.GetLeftPart(UriPartial.Authority);
                Dictionary<string, Dictionary<string, Guid?>> cachedChildrenByParent = null;
                foreach (RangeFolder f in folders)
                {
                    string folderKey = FolderKey(f.Url);
                    string parentPath = FolderKey(f.Parent);
                    if (string.IsNullOrEmpty(folderKey) || string.IsNullOrEmpty(parentPath)) continue;
                    string parentCacheKey = authority + "|" + parentPath;
                    if (!folderCollections.TryGetValue(parentCacheKey, out LiveCollectionResult cachedParent))
                        continue;
                    cachedChildrenByParent ??= new(StringComparer.OrdinalIgnoreCase);
                    if (!cachedChildrenByParent.TryGetValue(parentPath, out Dictionary<string, Guid?> cachedChildren))
                    {
                        cachedChildren = new(StringComparer.OrdinalIgnoreCase);
                        foreach (JsonElement item in cachedParent.Items)
                        {
                            string childPath = FolderKey(PropertyString(item, "ServerRelativeUrl"));
                            if (!string.IsNullOrEmpty(childPath))
                                cachedChildren.TryAdd(childPath, PropertyGuid(item, "UniqueId"));
                        }

                        cachedChildrenByParent[parentPath] = cachedChildren;
                    }

                    if (!cachedChildren.TryGetValue(folderKey, out Guid? cachedChildGuid))
                    {
                        changedDuringScan = true;
                        continue;
                    }

                    if (cachedChildGuid is Guid expectedChildGuid &&
                        Guid.TryParse(f.UniqueId, out Guid observedChildGuid) &&
                        observedChildGuid != Guid.Empty &&
                        observedChildGuid != expectedChildGuid)
                    {
                        conflictedFolderKeys.Add(folderKey);
                        conflictedFolderIds.Add(expectedChildGuid);
                        conflictedFolderIds.Add(observedChildGuid);
                        changedDuringScan = true;
                    }
                }
            }

            if (changedDuringScan)
                RecordMalformed(DiscoveryGapCodes.ChangedDuringScan);
        }

        // The setup path of a page served from a template, or whose customization status is unknown, is in its
        // property bag, which the ranges do not read: each such page is read on its own while requests are left,
        // verifying UniqueId before merging metadata so a replacement file at the same URL cannot overwrite it.
        for (int index = 0; index < pages.Count && requests < MaximumItemRangeRequests; index++)
        {
            if (pages[index].PropertiesRead || !NeedsDetails(pages[index])) continue;
            client ??= await clientFactory.GetAsync(scope.WebUrl, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Uri details = Endpoint(
                scope.WebUrl,
                "_api/web/GetFileByServerRelativePath(decodedUrl=@u)?@u=" + PathParameter(pages[index].Url) +
                "&$select=" + PageDetailsSelect + "&$expand=Properties");
            requests++;
            SharePointRestPage answer = await client.GetPageAsync(details, cancellationToken).ConfigureAwait(false);
            if (answer.Outcome != DiscoveryTerminalOutcome.Complete || answer.Items.Count != 1) continue;
            JsonElement file = answer.Items[0];
            if (Guid.TryParse(pages[index].UniqueId, out Guid expectedFileGuid) && expectedFileGuid != Guid.Empty)
            {
                string observedUniqueId = PropertyString(file, "UniqueId");
                if (!Guid.TryParse(observedUniqueId, out Guid observedFileGuid) || observedFileGuid != expectedFileGuid)
                {
                    RecordMalformed(DiscoveryGapCodes.ChangedDuringScan);
                    continue;
                }
            }
            pages[index] = pages[index] with
            {
                Status = PropertyString(file, "CustomizedPageStatus") ?? pages[index].Status,
                Length = PropertyString(file, "Length") ?? pages[index].Length,
                SetupPath = NestedString(file, "Properties", RestSetupPathProperty),
                PropertiesRead = true,
            };
        }

        DiscoveryTerminalOutcome outcome = MergeOutcome(requestOutcome, validationOutcome);

        string chainHash = DiscoveryHash.Of(
            surfaces.Select(surface => surface.PaginationChainHash ?? string.Empty).ToArray());
        // Reference the list's range-read manifest in O(1) space per derived folder surface rather than copying every
        // range surface ID onto every folder (which would amplify evidence to O(folders x range requests)).
        string[] manifestRefs =
        {
            "item-ranges-read=" + read,
            "item-ranges-chain=" + chainHash,
            "item-ranges-surfaces=" + surfaces.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        ItemRanges result = new ItemRanges(
            outcome,
            gapCode,
            first,
            RangeItemsSelect,
            "Id ge n and Id lt n+" + ItemRangeSize.ToString(System.Globalization.CultureInfo.InvariantCulture) +
            (library ? " (pages: File_x0020_Type eq 'aspx'; folders: FSObjType eq 1)" : string.Empty),
            chainHash,
            manifestRefs,
            pages.ToLookup(page => FolderKey(page.Folder), StringComparer.OrdinalIgnoreCase),
            folders.Where(folder => folder.Url != null)
                .ToLookup(folder => FolderKey(folder.Parent), StringComparer.OrdinalIgnoreCase),
            folderCensusComplete,
            observedFolderKeys,
            folderPathByUniqueId,
            folderUniqueIdByPath,
            conflictedFolderKeys,
            conflictedFolderIds);
        itemRanges[listId] = result;
        Serilog.Log.Information(
            "[Discovery] list {List} of {Web} read by item ID ranges after {Cause}: {Pages} pages, " +
            "{Folders} folders, {Requests} requests, {Outcome}",
            listId,
            scope.WebUrl,
            rangesCauses.GetValueOrDefault(listId) ?? "the list view threshold refused a listing",
            pages.Count,
            folders.Count,
            requests,
            outcome);
        return result;
    }

    /// <summary>
    /// Whether a page found by item ID ranges needs its own read for its setup path: it is served from a template
    /// (Uncustomized) or was (Customized), or its customization status is unknown.
    /// </summary>
    private static bool NeedsDetails(RangePage page)
    {
        try
        {
            return FileCustomizationStatus.Normalize(page.Status) != "None";
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    /// <summary>Builds the file fact of a page found by item ID ranges, as a folder listing builds it.</summary>
    private RawDiscoveryRecord RangeRecord(LiveScope scope, RangePage page) =>
        new(
            page.UniqueId,
            page.UniqueId,
            scope.ListId?.ToString("D") ?? scope.ScopeKey,
            page.Name,
            page.Url,
            true,
            options.PermissionContext,
            EvidenceMetadata(
                page.Endpoint,
                page.Select,
                page.Filter,
                "odata-nometadata",
                ("customizedPageStatus", page.Status ?? "unknown"),
                ("length", page.Length ?? "unknown"),
                SetupPathEvidence.Requested(page.PropertiesRead)),
            SiteCollectionId: MetadataGuid(scope.Metadata, "siteCollectionId"),
            WebId: MetadataGuid(scope.Metadata, "webId"),
            ListId: scope.ListId,
            FolderUniqueId: MetadataGuid(scope.Metadata, "folderUniqueId"),
            ListItemId: page.ItemId,
            HomePage: IsHomePage(scope, page.Url),
            ContentTypeId: page.ContentTypeId,
            PageType: InferPageType(page.ContentTypeId),
            LibraryHidden: MetadataBool(scope.Metadata, "hidden"),
            CustomizedPageStatusRaw: page.Status,
            SetupPath: page.SetupPath,
            ObservationMethod: "SharePoint REST list item ID ranges",
            WelcomePageStatus: HomePageStatus(scope, page.Url),
            SiteUrl: MetadataString(scope.Metadata, "siteUrl") ?? scope.WebUrl?.GetLeftPart(UriPartial.Authority),
            WebUrl: scope.WebUrl?.AbsoluteUri);

    /// <summary>The key of a folder among the results of a read by item ID ranges: its path, without a trailing '/'.</summary>
    private static string FolderKey(string path) => NormalizeServerRelativePath(path)?.TrimEnd('/') ?? string.Empty;

    /// <summary>Quotes a decoded server-relative path as the @u parameter of a REST request, as folder requests do.</summary>
    private static string PathParameter(string path)
    {
        string decoded = (path ?? string.Empty).Replace('\\', '/').Replace("'", "''", StringComparison.Ordinal);
        return "'" + WebUtility.UrlEncode(decoded).Replace("+", "%20", StringComparison.Ordinal) + "'";
    }

    /// <summary>Records reuse of completed folder evidence without inventing another network observation.</summary>
    private void RecordCacheSurface(AspxSurfaceDenominatorRow surface, LiveScope scope, string child)
    {
        if (surface.ScopeKey == scope.ScopeKey) return;
        ReferenceCollector.AddSurface(
            surface with
            {
                ScopeKey = scope.ScopeKey,
                ParentScopeKey = scope.ParentScopeKey,
                SurfaceId = child + ":" + scope.ScopeKey,
                ActualMethod = "CACHE",
                EvidenceRefs =
                surface.EvidenceRefs.Concat(
                        new[]
                        {
                            "reused-surface=" + surface.SurfaceId,
                            "reused-pagination-chain=" + surface.PaginationChainHash,
                        })
                    .ToArray(),
            },
            Array.Empty<AspxPaginationPageReceipt>());
    }

    /// <summary>Recognizes ASPX physical rows solely by file name or the guaranteed folder-file locator.</summary>
    private static bool IsAspxRow(JsonElement item) =>
        string.Equals(
            Path.GetExtension(PropertyString(item, "Name") ?? PropertyString(item, "ServerRelativeUrl")),
            ".aspx",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>Identifies one physical folder within this provider's authorized Web and permission boundary, independently of its scope entrance.</summary>
    private static string FolderIdentity(LiveScope scope) =>
        scope.WebUrl.GetLeftPart(UriPartial.Authority) + "|" +
        (NormalizeServerRelativePath(scope.FolderUrl) ?? string.Empty).TrimEnd('/');

    /// <summary>Selects only observed list-root containment as physical ownership; a form/view declaration never authorizes an owner GUID.</summary>
    private LiveScope PhysicalOwner(LiveScope scope, string path) =>
        listRoots.Where(root => !string.IsNullOrWhiteSpace(root.FolderUrl) &&
                                (string.Equals(
                                     NormalizeServerRelativePath(path)?.TrimEnd('/'),
                                     NormalizeServerRelativePath(root.FolderUrl)?.TrimEnd('/'),
                                     StringComparison.OrdinalIgnoreCase) ||
                                 NormalizeServerRelativePath(path)
                                     ?.StartsWith(
                                         NormalizeServerRelativePath(root.FolderUrl).TrimEnd('/') + "/",
                                         StringComparison.OrdinalIgnoreCase) == true))
            .OrderByDescending(root => root.FolderUrl.Length)
            .FirstOrDefault();

    /// <summary>Applies physical root ownership while preserving the original parent scope and the current folder's observed GUID.</summary>
    private LiveScope PhysicalScope(LiveScope scope)
    {
        var owner = PhysicalOwner(scope, scope.FolderUrl);
        return scope with
        {
            ListId = owner?.ListId,
            BaseType = owner?.BaseType,
            Metadata = WithMetadata(
                owner?.Metadata ?? scope.Metadata,
                ("folderUniqueId",
                    observedFolderIds.GetValueOrDefault(FolderIdentity(scope)) ??
                    MetadataString(scope.Metadata, "folderUniqueId") ?? string.Empty)),
        };
    }

    /// <summary>Limits cross-entrance content reuse to terminal successful collection outcomes.</summary>
    private static bool IsComplete(DiscoveryTerminalOutcome outcome) =>
        outcome is DiscoveryTerminalOutcome.Complete or DiscoveryTerminalOutcome.Empty;

    /// <summary>Retains a modeled property read and its observed source outcome.</summary>
    private void RecordModeledValueSurface(
        LiveScope scope,
        string surfaceId,
        SharePointModeledValue result,
        DiscoveryTerminalOutcome outcome,
        AspxSurfaceApplicability applicability,
        string adapter)
    {
        bool known = outcome is DiscoveryTerminalOutcome.Complete or DiscoveryTerminalOutcome.Empty;
        int observed = string.IsNullOrWhiteSpace(result.Value) ? 0 : 1;
        AspxSurfaceDenominatorRow row = SurfaceRow(
                scope.ScopeKey,
                scope.ParentScopeKey,
                surfaceId,
                scope.WebUrl.AbsoluteUri,
                "WelcomePage",
                string.Empty,
                "PnPCoreModeledWelcomePageAuthority",
                applicability,
                outcome,
                known ? observed : null,
                known ? AspxExpectedCountState.Known : AspxExpectedCountState.Unknown,
                observed,
                DiscoveryHash.Of(result.Provider, result.Operation, result.Value ?? string.Empty),
                0,
                new[] { result.EvidenceRef, "provider=" + result.Provider, "operation=" + result.Operation },
                adapter,
                known && observed == 0 ? "AuthorityTerminalZero" : null,
                known && observed == 0 ? scope.WebUrl.AbsoluteUri : null) with
            {
                ActualMethod = "MODEL",
                ActualEndpoint = result.Provider + ":" + result.Operation,
                AsOfUtc = result.ReceivedAtUtc,
            };
        ReferenceCollector.AddSurface(
            row,
            Array.Empty<AspxPaginationPageReceipt>(),
            known
                ? Array.Empty<string>()
                : new[] { surfaceId + ":" + (result.ErrorCode ?? "modeled_authority_incomplete") });
    }

    /// <summary>Collects metadata needed for list/reference authority and overlapping child-folder traversal.</summary>
    private async Task<LiveCollectionResult> ReadCollectionAsync(
        string scopeKey,
        string parentScopeKey,
        string surfaceId,
        Uri initialEndpoint,
        string select,
        string filter,
        AspxSurfaceApplicability applicability,
        string adapter,
        CancellationToken cancellationToken,
        AspxSurfaceDispositionRule dispositionRule = null,
        bool firstPageOnly = false,
        int pageLimit = 0,
        string pageLimitCode = null)
    {
        List<LivePage> pages = new List<LivePage>();
        List<JsonElement> items = new List<JsonElement>();
        await foreach (LivePage page in ReadCollectionPagesAsync(
                               scopeKey,
                               parentScopeKey,
                               surfaceId,
                               initialEndpoint,
                               select,
                               filter,
                               applicability,
                               adapter,
                               cancellationToken,
                               dispositionRule,
                               firstPageOnly: firstPageOnly,
                               pageLimit: pageLimit,
                               pageLimitCode: pageLimitCode)
                           .ConfigureAwait(false))
        {
            pages.Add(page);
            items.AddRange(page.Page.Items);
        }

        LiveCollectionEvidence completion = pages[^1].Completion;
        return new(items, pages, completion.Validation, completion.AppliedDispositionRule, completion.Surface);
    }

    /// <summary>
    /// Yields each response before requesting another. Only counts, receipts and request evidence survive
    /// consumption; cancellation or early disposal records incomplete coverage, never a successful cache entry.
    /// A read whose answer is its first page (<paramref name="firstPageOnly"/>: one row of an ordered request) does not
    /// follow the next page SharePoint offers after it: SharePoint offers one whenever more rows exist, even for
    /// <c>$top=1</c>, and following it reads the collection row by row. A read with a <paramref name="pageLimit"/>
    /// sends at most that many requests; a page offered after the last is not asked for, and the read is cut short
    /// with <paramref name="pageLimitCode"/>.
    /// </summary>
    private async IAsyncEnumerable<LivePage> ReadCollectionPagesAsync(
        string scopeKey,
        string parentScopeKey,
        string surfaceId,
        Uri initialEndpoint,
        string select,
        string filter,
        AspxSurfaceApplicability applicability,
        string adapter,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        AspxSurfaceDispositionRule dispositionRule = null,
        bool filePaging = false,
        bool firstPageOnly = false,
        int pageLimit = 0,
        string pageLimitCode = null)
    {
        ISharePointAspxRestClient client = await clientFactory
            .GetAsync(WebUrlFromEndpoint(initialEndpoint), cancellationToken)
            .ConfigureAwait(false);
        List<AspxPaginationPageReceipt> receipts = new List<AspxPaginationPageReceipt>();
        List<string> evidenceRefs = new List<string>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        SharePointFolderFilePageReader fileReader =
            filePaging ? new SharePointFolderFilePageReader(client, initialEndpoint) : null;
        Uri next = fileReader?.NextEndpoint ?? initialEndpoint;
        string requestToken = null;
        int observed = 0;
        bool missingFileIdentity = false;
        bool dispositionApplies = false;
        bool recorded = false;
        bool limitReached = false;
        DiscoveryTerminalOutcome providerOutcome = DiscoveryTerminalOutcome.Truncated;
        try
        {
            for (int ordinal = 0; next != null; ordinal++)
            {
                SharePointRestPage page;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    page = fileReader == null
                        ? await client.GetPageAsync(next, cancellationToken).ConfigureAwait(false)
                        : await fileReader.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    providerOutcome = DiscoveryTerminalOutcome.Cancelled;
                    throw;
                }
                catch (Exception ex) when (!Storage.StorageExceptionClassifier.IsLocalStorageOrIntegrityFailure(ex))
                {
                    page = new SharePointRestPage(
                        next,
                        0,
                        Array.Empty<JsonElement>(),
                        null,
                        DiscoveryHash.Of(ex.GetType().FullName, ex.Message),
                        "transport-error",
                        DiscoveryTerminalOutcome.Failed,
                        "transport_failure",
                        SharePointSemanticDetectorResults.None,
                        DateTimeOffset.UtcNow,
                        AttemptCount: 1,
                        AttemptLimit: 1);
                }

                string nextLink = page.NextLink;
                if (firstPageOnly && !string.IsNullOrWhiteSpace(nextLink))
                {
                    // The answer is in this page; the next page SharePoint offers is no part of it.
                    nextLink = null;
                    evidenceRefs.Add("next-page-not-followed;first-page-only");
                }

                bool terminal = string.IsNullOrWhiteSpace(nextLink) ||
                                page.Outcome != DiscoveryTerminalOutcome.Complete;
                Uri nextUri = terminal ? null : ResolveNext(initialEndpoint, nextLink);
                AspxPaginationPageReceipt receipt = new AspxPaginationPageReceipt(
                    AspxAcquisitionVersions.PaginationReceipt,
                    surfaceId,
                    options.AuthorityRevision,
                    DiscoveryHash.Of(initialEndpoint.GetLeftPart(UriPartial.Path), select, filter ?? string.Empty),
                    "GET",
                    AspxDurableRequestEvidence.Endpoint(page.RequestUri),
                    select,
                    filter ?? string.Empty,
                    ordinal,
                    AspxPaginationContract.TokenHash(requestToken),
                    page.Items.Count,
                    AspxPaginationContract.TokenHash(nextLink),
                    page.ResponseDigest,
                    page.StatusCode == 0 ? null : (int)page.StatusCode,
                    page.SemanticDetectorResult,
                    page.AttemptCount,
                    page.AttemptLimit,
                    page.RequestId,
                    page.CorrelationId,
                    page.ErrorCode,
                    terminal,
                    page.ReceivedAtUtc == default ? DateTimeOffset.UtcNow : page.ReceivedAtUtc);
                receipts.Add(receipt);
                evidenceRefs.Add(EvidenceRef(initialEndpoint, page, select));
                observed += page.Items.Count;
                dispositionApplies |= dispositionRule?.Applies(page) == true;
                missingFileIdentity |= filePaging && page.Items.Any(item => IsAspxRow(item) &&
                                                                            (!Guid.TryParse(
                                                                                PropertyString(item, "UniqueId"),
                                                                                out Guid id) || id == Guid.Empty));
                if (page.Outcome != DiscoveryTerminalOutcome.Complete)
                {
                    providerOutcome = page.Outcome;
                    next = null;
                }
                else if (nextUri == null)
                {
                    providerOutcome = DiscoveryTerminalOutcome.Complete;
                    next = null;
                }
                else if (!seen.Add(nextLink))
                {
                    providerOutcome = DiscoveryTerminalOutcome.Unknown;
                    ReferenceCollector.AddGap(surfaceId + ":pagination_token_loop_or_loss");
                    next = null;
                }
                else if (pageLimit > 0 && ordinal + 1 >= pageLimit)
                {
                    // The read sent the most requests it may: the page SharePoint offers next is left, and said.
                    providerOutcome = DiscoveryTerminalOutcome.Truncated;
                    limitReached = true;
                    next = null;
                }
                else
                {
                    requestToken = nextLink;
                    next = nextUri;
                }

                LiveCollectionEvidence completion = next == null ? RecordCompletion() : null;
                yield return new LivePage(page, receipt, completion);
            }
        }
        finally
        {
            if (!recorded)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    providerOutcome = DiscoveryTerminalOutcome.Cancelled;
                }

                RecordCompletion();
            }
        }

        LiveCollectionEvidence RecordCompletion()
        {
            AspxPaginationValidation validation = AspxPaginationContract.Validate(receipts, providerOutcome);
            if (limitReached)
            {
                // The chain stops at a page that offered another: its outstanding token is the evidence, the limit
                // the reason.
                validation = validation with
                {
                    Outcome = DiscoveryTerminalOutcome.Truncated,
                    GapCodes = validation.GapCodes.Append(pageLimitCode ?? "pagination_request_limit")
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(code => code, StringComparer.Ordinal)
                        .ToArray(),
                };
            }

            if (providerOutcome == DiscoveryTerminalOutcome.Cancelled)
            {
                validation = validation with { Outcome = DiscoveryTerminalOutcome.Cancelled };
            }

            if (missingFileIdentity && IsComplete(validation.Outcome))
            {
                validation = validation with { Outcome = DiscoveryTerminalOutcome.Unknown };
            }

            AspxExpectedCountState expectedState = IsComplete(validation.Outcome)
                ? AspxExpectedCountState.Known
                : AspxExpectedCountState.Unknown;
            int? expected = expectedState == AspxExpectedCountState.Known ? observed : null;
            DiscoveryTerminalOutcome outcome = validation.Outcome == DiscoveryTerminalOutcome.Complete && observed == 0
                ? DiscoveryTerminalOutcome.Empty
                : validation.Outcome;
            AspxSurfaceDispositionRule appliedDispositionRule = dispositionApplies ? dispositionRule : null;
            string absenceKind = outcome == DiscoveryTerminalOutcome.Empty ? "AuthorityTerminalZero" : null;
            AspxSurfaceDenominatorRow row = SurfaceRow(
                scopeKey,
                parentScopeKey,
                surfaceId,
                initialEndpoint.AbsoluteUri,
                select,
                filter ?? string.Empty,
                "SharePointRestCollectionAuthority",
                applicability,
                outcome,
                expected,
                expectedState,
                observed,
                validation.ChainHash,
                validation.OutstandingTokenCount,
                evidenceRefs.Concat(
                        fileReader?.Attempts.Select(attempt =>
                            "file-page-attempt;" +
                            AspxDurableRequestEvidence.Reference(attempt.Page.RequestUri, attempt.Page, select) +
                            ";responseItemCount=" +
                            attempt.ResponseItemCount.ToString(System.Globalization.CultureInfo.InvariantCulture)) ??
                        Array.Empty<string>())
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                adapter,
                absenceKind,
                absenceKind == null ? null : initialEndpoint.AbsoluteUri,
                appliedDispositionRule);
            ReferenceCollector.AddSurface(
                row,
                receipts,
                validation.GapCodes.Select(code => surfaceId + ":" + code)
                    .Concat(
                        missingFileIdentity ? new[] { surfaceId + ":" + MissingFileIdentity } : Array.Empty<string>())
                    .ToArray());
            recorded = true;
            return new(validation with { Outcome = outcome }, appliedDispositionRule, row);
        }
    }

    /// <summary>Builds an authority record with actual request, scope, counts and pagination evidence.</summary>
    private AspxSurfaceDenominatorRow
        SurfaceRow(
            string scopeKey,
            string parentScopeKey,
            string surfaceId,
            string endpoint,
            string select,
            string filter,
            string authorityKind,
            AspxSurfaceApplicability applicability,
            DiscoveryTerminalOutcome outcome,
            int? expected,
            AspxExpectedCountState expectedState,
            int observed,
            string chainHash,
            int outstanding,
            IReadOnlyList<string> evidenceRefs,
            string adapter,
            string absenceKind = null,
            string absenceRef = null,
            AspxSurfaceDispositionRule dispositionRule = null) =>
        new(
            scopeKey,
            parentScopeKey,
            surfaceId,
            applicability,
            dispositionRule?.RuleId,
            dispositionRule?.RuleVersion,
            dispositionRule?.RuleHash,
            dispositionRule?.ReviewRef,
            dispositionRule?.PlatformBinding,
            applicability == AspxSurfaceApplicability.NotApplicable
                ? AspxRuntimeCounterexampleState.Observed
                : AspxRuntimeCounterexampleState.NoneObserved,
            authorityKind,
            endpoint,
            options.AuthorityRevision,
            options.AuthorityHash,
            "GET",
            endpoint,
            select,
            filter,
            options.VisibilityBoundary,
            options.PermissionContext,
            expected,
            expectedState,
            observed,
            outcome,
            outcome is DiscoveryTerminalOutcome.Complete or DiscoveryTerminalOutcome.Empty
                ? "satisfied"
                : outcome is DiscoveryTerminalOutcome.Denied or DiscoveryTerminalOutcome.Failed
                    or DiscoveryTerminalOutcome.Truncated or DiscoveryTerminalOutcome.Cancelled
                    ? "incomplete"
                    : "unknown",
            outstanding != 0,
            chainHash,
            outstanding,
            absenceKind,
            absenceRef,
            DateTimeOffset.UtcNow,
            (evidenceRefs ?? Array.Empty<string>()).Concat(dispositionRule?.EvidenceRefs ?? Array.Empty<string>())
            .Distinct(StringComparer.Ordinal)
            .ToArray(),
            adapter,
            dispositionRule?.ClassificationEffect ?? (applicability == AspxSurfaceApplicability.Applicable
                ? "physical-and-reference"
                : applicability == AspxSurfaceApplicability.SystemOrVirtualOnly
                    ? "reference-first"
                    : "fail-closed"));

    /// <summary>Binds a raw record batch to its original paging receipt and terminal validation.</summary>
    private static RawDiscoveryBatch ToRawBatch(
        LivePage page,
        IReadOnlyList<RawDiscoveryRecord> records,
        DiscoveryTerminalOutcome finalOutcome)
    {
        var terminal = page.Receipt.TerminalFlag;
        var outcome = terminal ? finalOutcome : DiscoveryTerminalOutcome.Pending;
        return new(
            page.Receipt.PageOrdinal,
            DiscoveryHash.Of(page.Receipt.ActualEndpointHash, page.Receipt.RequestTokenHash),
            page.Receipt.ResponseDigest,
            records,
            terminal,
            outcome,
            page.Receipt.NextTokenHash,
            outcome == DiscoveryTerminalOutcome.Unknown ? DiscoveryGapCodes.PaginationTokenLoopOrLoss : null,
            outcome == DiscoveryTerminalOutcome.Unknown
                ? "Live pagination receipt failed v3 integrity validation."
                : null);
    }

    /// <summary>Builds reference evidence without treating a declaration as a physical file.</summary>
    private AspxReferenceCandidate Candidate(
        string sourceKind,
        string objectId,
        string method,
        string locator,
        string disposition,
        string reason,
        string fileUniqueId,
        string contentOrigin,
        params string[] evidence) =>
        new(
            sourceKind,
            objectId,
            method,
            null,
            locator,
            AspxReferencePath.Normalize(locator),
            null,
            disposition,
            reason,
            fileUniqueId,
            contentOrigin,
            options.PermissionContext,
            evidence.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray());

    /// <summary>Captures the actual endpoint, select, filter, schema and supplementary raw metadata.</summary>
    private static Dictionary<string, string> EvidenceMetadata(
        Uri endpoint,
        string select,
        string filter,
        string schemaFlavor,
        params (string Key, string Value)[] additional)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["actualMethod"] = "GET",
            ["actualEndpoint"] = endpoint.AbsoluteUri,
            ["actualSelect"] = select ?? string.Empty,
            ["actualFilter"] = filter ?? string.Empty,
            ["responseSchemaFlavor"] = schemaFlavor ?? "unknown",
        };
        foreach (var (key, value) in additional) metadata[key] = value ?? string.Empty;
        return metadata;
    }

    private string EvidenceRef(Uri endpoint, SharePointRestPage page, string select) =>
        AspxDurableRequestEvidence.Reference(endpoint, page, select);

    /// <summary>Retains observed children and required expectations under their parent's terminal outcome.</summary>
    private static DiscoveryChildEnumerationResult Result(
        LiveScope parent,
        IReadOnlyList<LiveScope> children,
        DiscoveryTerminalOutcome outcome,
        string gapCode = null)
    {
        DiscoveryChildExpectation[] expected = children.Select(child => new DiscoveryChildExpectation(
                child.ScopeKey,
                child.Kind,
                child.SourceKind,
                child.Locator,
                child.PermissionContext,
                Required: child.Exclusion == null))
            .ToArray();
        return new(
            AspxDiscoveryHierarchy.ChildKindFor(parent.Kind),
            expected,
            children.Select(Registration).ToArray(),
            outcome,
            parent.PermissionContext,
            gapCode,
            gapCode == null ? null : $"Live acquisition retained '{parent.ScopeKey}' and failed closed: {gapCode}.");
    }

    /// <summary>
    /// Detaches a registered live scope without acquiring another object. A scope excluded by a rule is not required
    /// and names the rule, so the engine records it as excluded by policy instead of reading it.
    /// </summary>
    private static DiscoveryScopeRegistration Registration(LiveScope scope) =>
        new(
            scope.ScopeKey,
            scope.ParentScopeKey,
            scope.Kind,
            scope.SourceKind,
            scope.Locator,
            scope.PermissionContext,
            Required: scope.Exclusion == null,
            ExclusionRuleId: scope.Exclusion?.RuleId,
            ExclusionRuleVersion: scope.Exclusion?.RuleVersion,
            ExclusionRuleHash: scope.Exclusion?.RuleHash,
            ExclusionApprovalRef: scope.Exclusion?.ReviewRef,
            Metadata: scope.Exclusion == null
                ? WithMetadata(
                    scope.Metadata,
                    ("listId", scope.ListId?.ToString("D") ?? string.Empty),
                    ("role", scope.Role))
                : WithMetadata(
                    scope.Metadata,
                    ("listId", scope.ListId?.ToString("D") ?? string.Empty),
                    ("role", scope.Role),
                    ("exclusionReasonCode", scope.Exclusion.ReasonCode)));

    private LiveScope Add(LiveScope scope)
    {
        scopes.TryAdd(scope.ScopeKey, scope);
        return scopes[scope.ScopeKey];
    }

    private string Key(params string[] values) => DiscoveryHash.Of(values)[..24];

    /// <summary>Resolves a native REST endpoint beneath the captured Web URI.</summary>
    private static Uri Endpoint(Uri webUrl, string relative) =>
        new(webUrl.AbsoluteUri.TrimEnd('/') + "/" + relative.TrimStart('/'));

    /// <summary>Builds a folder collection request from its decoded ResourcePath, preserving literal percent sequences as OData parameter data.</summary>
    private static Uri FolderEndpoint(LiveScope scope, string child, string select, string expand = null)
    {
        string query = $"$select={select}" + (string.IsNullOrWhiteSpace(expand) ? string.Empty : $"&$expand={expand}");
        if (scope.Role == "web-root-folder") return Endpoint(scope.WebUrl, $"_api/web/RootFolder/{child}?{query}");
        // Keep decoded ResourcePath values unambiguous inside the HTTP URI. In particular, a raw '#'
        // would otherwise start the URI fragment and silently truncate the requested folder and query.
        string decoded = (scope.FolderUrl ?? string.Empty).Replace('\\', '/')
            .Replace("'", "''", StringComparison.Ordinal);
        string encoded = WebUtility.UrlEncode(decoded).Replace("+", "%20", StringComparison.Ordinal);
        return Endpoint(
            scope.WebUrl,
            $"_api/web/GetFolderByServerRelativePath(decodedUrl=@u)/{child}?@u='{encoded}'&{query}");
    }

    private static Uri ResolveNext(Uri initial, string next) =>
        Uri.TryCreate(next, UriKind.Absolute, out var absolute) ? absolute : new Uri(initial, next);

    /// <summary>Recovers the captured Web URI from a native REST endpoint.</summary>
    private static Uri WebUrlFromEndpoint(Uri endpoint)
    {
        var marker = endpoint.AbsoluteUri.IndexOf("/_api/", StringComparison.OrdinalIgnoreCase);
        return marker > 0
            ? new Uri(endpoint.AbsoluteUri[..marker])
            : new Uri(endpoint.GetLeftPart(UriPartial.Authority));
    }

    /// <summary>Reads optional returned JSON scalar text without synthesizing absent fields.</summary>
    private static string PropertyString(JsonElement item, string name) =>
        PnPContextSharePointAspxRestClient.TryProperty(item, name, out var value) &&
        value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? value.ToString()
            : null;

    /// <summary>Reads optional numeric classification metadata without rejecting null or malformed BaseType values as list-admission failures.</summary>
    private static int? PropertyInt(JsonElement item, string name) =>
        PnPContextSharePointAspxRestClient.TryProperty(item, name, out var value) &&
        ((value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) ||
         int.TryParse(value.ToString(), out number))
            ? number
            : null;

    /// <summary>Reads optional returned Boolean metadata while preserving missing values.</summary>
    private static bool? PropertyBool(JsonElement item, string name) =>
        PnPContextSharePointAspxRestClient.TryProperty(item, name, out var value) &&
        (value.ValueKind is JsonValueKind.True or JsonValueKind.False || bool.TryParse(value.ToString(), out _))
            ? value.ValueKind == JsonValueKind.True || bool.Parse(value.ToString())
            : null;

    /// <summary>Accepts only observed nonempty GUIDs for list authority identities.</summary>
    private static Guid? PropertyGuid(JsonElement item, string name) =>
        Guid.TryParse(PropertyString(item, name), out var value) && value != Guid.Empty ? value : null;

    /// <summary>Reads registered display-form declarations from the list metadata row.</summary>
    private static ListDisplayForms ReadDisplayForms(JsonElement item)
    {
        var contentTypeForms = NestedArray(item, "ContentTypes")
            .Select(contentType => new ContentTypeForm(
                ReadContentTypeId(contentType),
                PropertyString(contentType, "DisplayFormUrl")))
            .Where(form => !string.IsNullOrWhiteSpace(form.ContentTypeId) && !string.IsNullOrWhiteSpace(form.FormUrl))
            .OrderBy(form => form.ContentTypeId, StringComparer.Ordinal)
            .ToArray();
        return new ListDisplayForms(PropertyString(item, "DefaultDisplayFormUrl"), contentTypeForms);
    }

    /// <summary>Reads the actual content-type identity from supported native JSON representations.</summary>
    private static string ReadContentTypeId(JsonElement contentType)
    {
        if (!PnPContextSharePointAspxRestClient.TryProperty(contentType, "Id", out var id)) return null;
        // REST exposes SP.ContentTypeId as { StringValue: "0x..." }; it is not the list item's
        // string-valued ContentTypeId field. Retain support for already-flattened identifiers.
        if (id.ValueKind == JsonValueKind.Object)
            return PnPContextSharePointAspxRestClient.TryProperty(id, "StringValue", out var value) &&
                   value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        return id.ValueKind == JsonValueKind.String ? id.GetString() : null;
    }

    /// <summary>Enumerates returned nested JSON arrays without inferring entries from counts.</summary>

    // A $expand'ed collection arrives either as a bare array or wrapped in a "results" array,
    // depending on the OData flavour the response was negotiated with.
    private static IEnumerable<JsonElement> NestedArray(JsonElement item, string name)
    {
        if (!PnPContextSharePointAspxRestClient.TryProperty(item, name, out var nested))
            return Array.Empty<JsonElement>();
        if (nested.ValueKind == JsonValueKind.Object &&
            PnPContextSharePointAspxRestClient.TryProperty(nested, "results", out var results))
            nested = results;
        return nested.ValueKind == JsonValueKind.Array ? nested.EnumerateArray().ToArray() : Array.Empty<JsonElement>();
    }

    /// <summary>Reads optional scalar text from a captured nested JSON object.</summary>
    private static string NestedString(JsonElement item, string parent, string child) =>
        PnPContextSharePointAspxRestClient.TryProperty(item, parent, out JsonElement nested)
            ? PropertyString(nested, child)
            : null;

    /// <summary>Reads an optional integer from a captured nested JSON object.</summary>
    private static int? NestedInt(JsonElement item, string parent, string child) =>
        PnPContextSharePointAspxRestClient.TryProperty(item, parent, out JsonElement nested)
            ? PropertyInt(nested, child)
            : null;

    /// <summary>Preserves unknown identity as null rather than claiming Guid.Empty as an observed site, Web or folder GUID.</summary>
    private static Guid? MetadataGuid(IReadOnlyDictionary<string, string> metadata, string key) =>
        metadata != null && metadata.TryGetValue(key, out var value) && Guid.TryParse(value, out var parsed) &&
        parsed != Guid.Empty
            ? parsed
            : null;

    /// <summary>Reads optional captured metadata text without substituting an observation.</summary>
    private static string MetadataString(IReadOnlyDictionary<string, string> metadata, string key) =>
        metadata != null && metadata.TryGetValue(key, out string value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    /// <summary>Reads an optional captured Boolean without inferring a missing value.</summary>
    private static bool? MetadataBool(IReadOnlyDictionary<string, string> metadata, string key) =>
        metadata != null && metadata.TryGetValue(key, out string value) && bool.TryParse(value, out bool parsed)
            ? parsed
            : null;

    /// <summary>Reuses the existing content-type prefix heuristics for discovery and business export without changing their precedence.</summary>
    /// <summary>Retains the existing content-type hint without using it to admit or synthesize physical files.</summary>
    internal static string InferPageType(string contentTypeId)
    {
        if (string.IsNullOrWhiteSpace(contentTypeId)) return null;
        if (contentTypeId.StartsWith("0x0101009D1CB255DA76424F860D91F20E6C4118", StringComparison.OrdinalIgnoreCase))
            return "ModernSitePage";
        if (ClassicPageRules.IsPublishingContentType(contentTypeId)) return "PublishingPage";
        if (contentTypeId.StartsWith("0x01010901", StringComparison.OrdinalIgnoreCase)) return "WebPartPage";
        if (contentTypeId.StartsWith("0x010109", StringComparison.OrdinalIgnoreCase)) return "BasicPage";
        if (contentTypeId.StartsWith("0x010108", StringComparison.OrdinalIgnoreCase)) return "WikiPage";
        if (contentTypeId.StartsWith("0x010105", StringComparison.OrdinalIgnoreCase)) return "MasterPage";
        return "OtherAspxContentType";
    }

    /// <summary>Copies captured metadata and applies explicit key-value additions.</summary>
    private static IReadOnlyDictionary<string, string> WithMetadata(
        IReadOnlyDictionary<string, string> metadata,
        params (string Key, string Value)[] additions)
    {
        var copy = metadata == null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        foreach (var (key, value) in additions) copy[key] = value ?? string.Empty;
        return copy;
    }

    /// <summary>Uses the captured welcome-page declaration to retain nullable physical home-page identity.</summary>
    private bool? IsHomePage(LiveScope scope, string serverRelativeUrl)
    {
        if (scope.WebUrl == null || !welcomePageByWeb.TryGetValue(
                scope.WebUrl.AbsoluteUri.TrimEnd('/'),
                out string welcomePage))
            return null;
        return string.Equals(
            welcomePage,
            NormalizeServerRelativePath(serverRelativeUrl),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Preserves unknown home-page evidence separately from selected and non-selected files.</summary>
    private string HomePageStatus(LiveScope scope, string serverRelativeUrl) =>
        IsHomePage(scope, serverRelativeUrl) switch
        {
            true => "matched",
            false => "not-matched",
            null => "unknown",
        };

    private static string NormalizeServerRelativePath(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : "/" + value.Replace('\\', '/').Trim().TrimStart('/');

    /// <summary>Decodes the escapes of a path taken from an address (%20, %C3%A9) into the path SharePoint names.</summary>
    private static string DecodedPath(string value) =>
        string.IsNullOrEmpty(value) ? value : Uri.UnescapeDataString(value);

    /// <summary>Combines terminal outcomes without upgrading retained denial, failure or unknown coverage.</summary>
    private static DiscoveryTerminalOutcome MergeOutcome(
        DiscoveryTerminalOutcome current,
        DiscoveryTerminalOutcome next)
    {
        if (current == DiscoveryTerminalOutcome.Unknown || next == DiscoveryTerminalOutcome.Unknown)
            return DiscoveryTerminalOutcome.Unknown;
        if (current is DiscoveryTerminalOutcome.Denied or DiscoveryTerminalOutcome.Failed
                or DiscoveryTerminalOutcome.Truncated ||
            next is DiscoveryTerminalOutcome.Denied or DiscoveryTerminalOutcome.Failed
                or DiscoveryTerminalOutcome.Truncated)
            return next is DiscoveryTerminalOutcome.Denied or DiscoveryTerminalOutcome.Failed
                or DiscoveryTerminalOutcome.Truncated
                ? next
                : current;
        return current;
    }

    private sealed record LiveScope(
        string ScopeKey,
        string ParentScopeKey,
        DiscoveryScopeKind Kind,
        DiscoverySourceKind? SourceKind,
        string Locator,
        string Role,
        Uri WebUrl,
        Guid? ListId,
        int? BaseType,
        string FolderUrl,
        IReadOnlyDictionary<string, string> Metadata)
    {
        internal string PermissionContext => "live:" + Role;

        /// <summary>The rule that excludes this scope before any request, or null when the scope is read.</summary>
        internal AspxSurfaceDispositionRule Exclusion { get; init; }
    }

    private sealed record LivePage(
        SharePointRestPage Page,
        AspxPaginationPageReceipt Receipt,
        LiveCollectionEvidence Completion = null);

    private sealed record LiveCollectionEvidence(
        AspxPaginationValidation Validation,
        AspxSurfaceDispositionRule AppliedDispositionRule,
        AspxSurfaceDenominatorRow Surface);

    private sealed record ContentTypeForm(string ContentTypeId, string FormUrl);

    private sealed record ListDisplayForms(string DefaultFormUrl, IReadOnlyList<ContentTypeForm> ContentTypeForms);

    private sealed record WelcomePageAcquisition(
        DiscoveryTerminalOutcome Outcome,
        string Locator,
        RawDiscoveryRecord Physical,
        string ErrorCode);

    private sealed record LiveCollectionResult(
        IReadOnlyList<JsonElement> Items,
        IReadOnlyList<LivePage> Pages,
        AspxPaginationValidation Validation,
        AspxSurfaceDispositionRule AppliedDispositionRule,
        AspxSurfaceDenominatorRow Surface);

    /// <summary>
    /// The read of a list by item ID ranges: how it ended, its first request, what it asked for, the chain of its
    /// requests, and the pages and folders it found by their parent folder.
    /// </summary>
    private sealed record ItemRanges(
        DiscoveryTerminalOutcome Outcome,
        string GapCode,
        Uri Endpoint,
        string Select,
        string Filter,
        string ChainHash,
        IReadOnlyList<string> EvidenceRefs,
        ILookup<string, RangePage> Pages,
        ILookup<string, RangeFolder> Folders,
        bool FolderCensusComplete,
        IReadOnlySet<string> ObservedFolderKeys,
        IReadOnlyDictionary<Guid, string> FolderPathByUniqueId,
        IReadOnlyDictionary<string, Guid> FolderUniqueIdByPath,
        IReadOnlySet<string> ConflictedFolderKeys,
        IReadOnlySet<Guid> ConflictedFolderIds);

    /// <summary>A page found by item ID ranges, with the request that found it and what its own read added.</summary>
    private sealed record RangePage(
        int? ItemId,
        string UniqueId,
        string Name,
        string Url,
        string Folder,
        string ContentTypeId,
        string Status,
        string Length,
        string SetupPath,
        bool PropertiesRead,
        Uri Endpoint,
        string Select,
        string Filter)
    {
        internal static RangePage From(
            JsonElement item,
            Uri endpoint,
            string select,
            string filter,
            string status,
            string length)
        {
            string url = NormalizeServerRelativePath(PropertyString(item, "FileRef"));
            string rawParent = PropertyString(item, "FileDirRef");
            string parent = string.IsNullOrWhiteSpace(rawParent)
                ? ParentPath(url)
                : NormalizeServerRelativePath(rawParent)?.TrimEnd('/');
            return new RangePage(
                PropertyInt(item, "Id"),
                PropertyString(item, "UniqueId"),
                PropertyString(item, "FileLeafRef") ?? url?[(url.LastIndexOf('/') + 1)..],
                url,
                parent,
                PropertyString(item, "ContentTypeId"),
                status,
                length,
                null,
                false,
                endpoint,
                select,
                filter);
        }
    }

    /// <summary>A folder found by item ID ranges.</summary>
    private sealed record RangeFolder(string UniqueId, string Name, string Url, string Parent)
    {
        internal static RangeFolder From(JsonElement item)
        {
            string url = NormalizeServerRelativePath(PropertyString(item, "FileRef"))?.TrimEnd('/');
            string rawParent = PropertyString(item, "FileDirRef");
            string parent = string.IsNullOrWhiteSpace(rawParent)
                ? ParentPath(url)
                : NormalizeServerRelativePath(rawParent)?.TrimEnd('/');
            return new RangeFolder(
                PropertyString(item, "UniqueId"),
                PropertyString(item, "FileLeafRef") ?? url?[(url.LastIndexOf('/') + 1)..],
                url,
                parent);
        }
    }

    /// <summary>The path of the folder that holds a server-relative path, or null.</summary>
    private static string ParentPath(string path)
    {
        int slash = path?.TrimEnd('/').LastIndexOf('/') ?? -1;
        return slash > 0 ? path[..slash] : null;
    }
}