using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using PnP.Scanning.Core.ClassicPages.Collection.Module;
using PnP.Scanning.Core.Discovery;
#nullable enable
using Microsoft.SharePoint.Client;
using PnP.Core.QueryModel;
using PnP.Core.Services;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Collection.List;
using PnP.Scanning.Core.ClassicPages.Collection.File;
using PnP.Scanning.Core.ClassicPages.Contracts.List;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;
using SdkList = PnP.Core.Model.SharePoint.IList;


namespace PnP.Scanning.Core.ClassicPages.Collection.Page;

/// <summary>Reads detached file-page metadata and optional web-part inputs without performing readiness analysis.</summary>
internal static class FilePageSourceReader
{
    /// <summary>Per-Web indexed list and root-folder lookup built once so enrichment stays O(F + L) instead of O(F x L).</summary>
    internal sealed class WebListIndex
    {
        private readonly Dictionary<Guid, SdkList> byId = new();
        private readonly HashSet<string> rootFolders = new(StringComparer.OrdinalIgnoreCase);

        internal WebListIndex(PnPContext pnp)
        {
            foreach (SdkList list in pnp.Web.Lists.AsRequested())
            {
                byId[list.Id] = list;
                string? root = list.RootFolder?.ServerRelativeUrl?.TrimEnd('/');
                if (!string.IsNullOrEmpty(root))
                    rootFolders.Add(root);
            }
        }

        internal SdkList? FindById(Guid listId) => byId.GetValueOrDefault(listId);

        internal string? FindContainingRoot(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || rootFolders.Count == 0) return null;
            ReadOnlySpan<char> path = url.TrimEnd('/').AsSpan();
            int pos = path.LastIndexOf('/');
            while (pos > 0)
            {
                string candidate = path[..pos].ToString();
                if (rootFolders.TryGetValue(candidate, out string? actual))
                    return actual;
                pos = path[..pos].LastIndexOf('/');
            }

            return null;
        }
    }

    /// <summary>Outcome of a bounded single-file ListItemAllFields.Id recovery lookup for a reduced-listing page.</summary>
    internal readonly record struct ListItemIdLookupResult(
        int? ListItemId,
        bool ConfirmedAbsent,
        SourceReadState? Failure,
        bool ChangedDuringScan = false);

    /// <summary>
    /// Attempts one bounded single-file CSOM lookup for a list-owned file whose ListItemAllFields was omitted by a
    /// reduced folder listing. Resolves by immutable FileUniqueId when known and verifies File.UniqueId in the same
    /// CSOM query so a file replaced at the same URL cannot donate its list item to the originally discovered file.
    /// Structural absence is confirmed ONLY from an explicit ServerObjectIsNull result; all server exceptions
    /// (including generic SPException / HRESULT -2146232832, which is not unique to item absence) remain unresolved.
    /// </summary>
    internal static async Task<ListItemIdLookupResult> TryResolveListItemIdAsync(
        ClientContext csom,
        string pageUrl,
        Guid? expectedFileUniqueId,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(pageUrl) && (expectedFileUniqueId == null || expectedFileUniqueId == Guid.Empty))
            return new(null, false, null);
        try
        {
            Microsoft.SharePoint.Client.File csomFile = expectedFileUniqueId is Guid expectedId && expectedId != Guid.Empty
                ? csom.Web.GetFileById(expectedId)
                : CsomFileLocator.GetFile(csom.Web, pageUrl);
            Microsoft.SharePoint.Client.ListItem csomItem = csomFile.ListItemAllFields;
            csom.Load(csomFile, f => f.UniqueId);
            csom.Load(csomItem, item => item.Id);
            await csom.ExecuteQueryAsync();
            return ValidateRecoveredFileIdentity(
                expectedFileUniqueId,
                fileExists: csomFile.ServerObjectIsNull != true,
                observedFileUniqueId: csomFile.ServerObjectIsNull == true ? Guid.Empty : csomFile.UniqueId,
                itemIsNull: csomItem.ServerObjectIsNull == true,
                itemId: csomItem.ServerObjectIsNull == true ? null : csomItem.Id);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            return ClassifyLookupException(error);
        }
    }

    /// <summary>
    /// Validates the file identity and list-item ID returned by a single-file CSOM recovery lookup. Only explicit
    /// item ServerObjectIsNull confirms structural absence; a mismatched File.UniqueId is rejected as changed_during_scan.
    /// </summary>
    internal static ListItemIdLookupResult ValidateRecoveredFileIdentity(
        Guid? expectedFileUniqueId,
        bool fileExists,
        Guid observedFileUniqueId,
        bool itemIsNull,
        int? itemId)
    {
        if (!fileExists)
            return new(null, false, new SourceReadState("NotReturned", "The discovered file was not found during list-item recovery."));
        if (expectedFileUniqueId is Guid expected && expected != Guid.Empty && observedFileUniqueId != expected)
            return new(
                null,
                false,
                new SourceReadState(
                    "Failed",
                    $"changed_during_scan: File UniqueId changed between discovery ({expected:D}) and list-item recovery ({observedFileUniqueId:D})."),
                ChangedDuringScan: true);
        if (itemIsNull)
            return new(null, true, null);
        if (itemId is > 0)
            return new(itemId, false, null);
        return new(null, false, new SourceReadState("NotReturned", "ListItemAllFields lookup returned no positive item ID."));
    }

    /// <summary>
    /// Treats every server or transport exception from ListItemAllFields recovery (including SPException / -2146232832,
    /// which SharePoint also uses for unrelated errors such as missing form digests) as an unresolved metadata failure.
    /// </summary>
    internal static ListItemIdLookupResult ClassifyLookupException(Exception error) =>
        new(null, false, ClassicContentReader.Failure(error));

    /// <summary>
    /// Captures physical page inputs without performing detached readiness analysis.
    /// </summary>
    internal static async Task<FilePageEvidence> ReadFileEnrichmentInputsAsync(
        PnPContext pnp,
        ClientContext csom,
        WebFacts web,
        DiscoveryEvidence page,
        bool skipUsers,
        CancellationToken token,
        WebListIndex? listIndex = null)
    {
        WebListIndex index = listIndex ?? new WebListIndex(pnp);
        SdkList? list = page.ListId is Guid listId ? index.FindById(listId) : null;
        bool listItemOmitted = list != null && page.ListItemId == null &&
                               SetupPathEvidence.HasCode(page.ErrorCodes, SetupPathEvidence.ListItemNotReadCode);
        SourceReadState? itemLookupFailure = null;
        if (listItemOmitted && SetupPathEvidence.HasCode(page.ErrorCodes, SetupPathEvidence.ListItemLookupFailedCode))
        {
            // Early recovery during FileInventoryReader already tried and failed; reuse the recorded outcome instead
            // of sending a duplicate CSOM lookup for the same page.
            itemLookupFailure = new SourceReadState(
                "Failed",
                string.IsNullOrWhiteSpace(page.ErrorDetail)
                    ? "ListItemAllFields recovery lookup failed during file inventory enrichment."
                    : page.ErrorDetail);
        }
        else if (listItemOmitted && (!string.IsNullOrWhiteSpace(page.Url) || page.FileUniqueId is Guid fid && fid != Guid.Empty))
        {
            ListItemIdLookupResult lookup = await TryResolveListItemIdAsync(
                csom,
                page.Url ?? string.Empty,
                page.FileUniqueId,
                token);
            if (lookup.ConfirmedAbsent)
            {
                listItemOmitted = false;
            }
            else if (lookup.ListItemId is int foundId)
            {
                page = new DiscoveryEvidence
                {
                    ScanId = page.ScanId,
                    SiteUrl = page.SiteUrl,
                    WebUrl = page.WebUrl,
                    RecordKey = page.RecordKey,
                    RowType = page.RowType,
                    ScopeType = page.ScopeType,
                    ParentScopeKey = page.ParentScopeKey,
                    Url = page.Url,
                    SiteCollectionId = page.SiteCollectionId,
                    WebId = page.WebId,
                    ListId = page.ListId,
                    FolderUniqueId = page.FolderUniqueId,
                    FileUniqueId = page.FileUniqueId,
                    ListItemId = foundId,
                    FileName = page.FileName,
                    ContentTypeId = page.ContentTypeId,
                    PageType = page.PageType,
                    CustomizedPageStatus = page.CustomizedPageStatus,
                    SetupPath = page.SetupPath,
                    HomePage = page.HomePage,
                    LibraryHidden = page.LibraryHidden,
                    ObservationMethod = page.ObservationMethod,
                    DiscoveryStatus = page.DiscoveryStatus,
                    AssessmentStatus = page.AssessmentStatus,
                    ExpectedChildCount = page.ExpectedChildCount,
                    ObservedChildCount = page.ObservedChildCount,
                    ErrorStage = page.ErrorStage,
                    ErrorCodes = SetupPathEvidence.RemoveCode(page.ErrorCodes, SetupPathEvidence.ListItemNotReadCode),
                    ErrorDetail = page.ErrorDetail,
                    EvidenceJson = page.EvidenceJson,
                    ObservedAtUtc = page.ObservedAtUtc,
                };
                listItemOmitted = false;
            }
            else
            {
                itemLookupFailure = lookup.Failure;
            }
        }

        if (list == null || page.ListItemId == null)
        {
            // Store at most the single matching list root (O(1) per file) rather than copying all Web list roots
            // into every file receipt (which caused O(F x L) disk & analysis overhead on list-heavy Webs).
            string[] roots = [];
            if (page.ListId == null && !string.IsNullOrWhiteSpace(page.Url))
            {
                string? matchedRoot = index.FindContainingRoot(page.Url);
                if (matchedRoot != null) roots = [matchedRoot];
            }

            SourceReadState metadataState = itemLookupFailure ?? (listItemOmitted
                ? new SourceReadState(
                    "NotAttempted",
                    "ListItemAllFields was omitted by the reduced folder listing and the backing list item was not confirmed absent.")
                : SourceReadState.NotAttempted);
            FilePageEvidence? input = UnavailableFileEnrichment(web, page, metadataState) with
            {
                FileLevelOnly = true,
                ListRootFolderUrls = roots,
                OwningListMatched = list != null,
                ListItemMetadataOmitted = listItemOmitted,
            };
            if (FileLevelPageProjection.FileLevelPageType(SetupPathClassifier.Classify(page.SetupPath)) == null)
                return input;
            try
            {
                (Dictionary<string, SourceField>? fileProperties, ClassicPageWebPartSource[]? fileParts) =
                    await PageWebPartSourceReader.ReadAsync(
                        csom,
                        page.Url,
                        ClassicPageRules.WebPartPage,
                        input.Fields,
                        token);
                return input with
                {
                    FileProperties = fileProperties,
                    WebParts = fileParts,
                    WebPartsState = ClassicWebPartReadStates.Of(fileParts)
                };
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                return input with { WebPartsState = ClassicContentReader.Failure(error) };
            }
        }

        FilePageEvidence? metadata = await ReadFileItemMetadataAsync(list, page, skipUsers, token);
        if (!metadata.MetadataState.Succeeded) return metadata;
        Dictionary<string, SourceField>? fields = metadata.Fields;
        string? type =
            ClassicPageRules.IsPublishingContentType(
                fields.GetValueOrDefault("ContentTypeId")?.Text ?? page.ContentTypeId)
                ? ClassicPageRules.PublishingPage
                : ClassicPageRules.GetPageType(fields.ToDictionary(x => x.Key, x => x.Value.ToValue()));
        Dictionary<string, SourceField>? properties = new Dictionary<string, SourceField>();
        ClassicPageWebPartSource[] parts = [];
        SourceReadState? partsState = SourceReadState.NotAttempted;
        if (type is ClassicPageRules.WikiPage or ClassicPageRules.WebPartPage or ClassicPageRules.PublishingPage)
        {
            try
            {
                (properties, parts) = await PageWebPartSourceReader.ReadAsync(csom, page.Url, type, fields, token);
                partsState = ClassicWebPartReadStates.Of(parts);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                partsState = ClassicContentReader.Failure(error);
            }
        }

        string? display = null;
        SourceReadState? fallback = SourceReadState.NotAttempted;
        if (!web.CanModernizeState.Succeeded && HomePageDetector.IsHomePage(page.Url, web.WelcomePage) == true)
        {
            try
            {
                Microsoft.SharePoint.Client.ListItem? item = CsomFileLocator.GetFile(csom.Web, page.Url)
                    .ListItemAllFields;
                csom.Load(item.ContentType, ct => ct.DisplayFormTemplateName);
                await csom.ExecuteQueryAsync();
                display = item.ContentType.DisplayFormTemplateName;
                fallback = SourceReadState.Complete;
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                fallback = ClassicContentReader.Failure(error);
            }
        }

        token.ThrowIfCancellationRequested();
        return metadata with
        {
            FileProperties = properties,
            WebParts = parts,
            WebPartsState = partsState,
            ContentTypeDisplayFormTemplateName = display,
            HomeFallbackState = fallback
        };
    }

    /// <summary>
    /// Reads the exact discovered list item and retains returned identity and explicit metadata failure.
    /// </summary>
    internal static async Task<FilePageEvidence> ReadFileItemMetadataAsync(
        SdkList list,
        DiscoveryEvidence page,
        bool skipUsers,
        CancellationToken token)
    {
        if (page.ListId != list.Id || page.ListItemId == null || page.ListItemId <= 0)
            throw new InvalidDataException(
                "Physical page metadata requires its discovered list and list-item identity.");

        ListItemFieldBatch batch = await ListItemContentReader.LoadItemFieldsAsync(
            list,
            ListItemQueryBuilder.ForFileItem(page.ListItemId.Value, skipUsers),
            null,
            token);
        SourceReadState? state = SourceReadState.Complete;
        Dictionary<string, SourceField>? fields = new Dictionary<string, SourceField>();
        if (batch.Items.Length != 1 || batch.NextPage != null ||
            !batch.Items[0].TryGetValue("ID", out SourceField? id) || id.Text != page.ListItemId.Value.ToString())
            state = new("NotReturned", "The discovered list item was not returned uniquely.");
        else
        {
            fields = batch.Items[0];
            ClassicPageRules.ResolvePhysicalPageUrl(fields.ToDictionary(x => x.Key, x => x.Value.ToValue()), page.Url);
        }

        PhysicalFileFacts? fileFacts = state.Succeeded
            ? PhysicalFileProjection.FromItemMetadata(page, fields.ToDictionary(x => x.Key, x => x.Value.ToValue()))
            : PhysicalFileProjection.FromItemFailure(page, new InvalidDataException(state.Error ?? state.Status));
        return new(
            page.SiteUrl,
            page.WebUrl,
            page.RecordKey,
            batch.ListId,
            batch.ListTitle,
            batch.ListUrl,
            fields,
            new(),
            [],
            state,
            SourceReadState.NotAttempted,
            null,
            SourceReadState.NotAttempted,
            fileFacts,
            ReturnedItems: batch.Items);
    }

    /// <summary>
    /// Records a registered list view or list form that has no backing list item without contacting SharePoint. Such
    /// a file has no item fields to read and belongs to the List product family, so its web parts are not requested.
    /// </summary>
    internal static FilePageEvidence ListViewOrFormEnrichment(WebFacts web, DiscoveryEvidence page) =>
        UnavailableFileEnrichment(web, page, SourceReadState.NotAttempted) with
        {
            FileLevelOnly = true,
            ListRootFolderUrls = [],
            WebPartsState = new(ClassicAspxReadStates.NotRequested)
        };

    /// <summary>
    /// Constructs an unavailable page input without inventing successful metadata or web-part acquisition.
    /// </summary>
    internal static FilePageEvidence UnavailableFileEnrichment(
        WebFacts web,
        DiscoveryEvidence page,
        SourceReadState state)
    {
        PhysicalFileFacts? facts = state.Status is "Failed" or "Denied" or "NotReturned"
            ? PhysicalFileProjection.FromItemFailure(page, new InvalidDataException(state.Error ?? state.Status))
            : null;
        return new(
            web.SiteUrl,
            web.WebUrl,
            page.RecordKey,
            page.ListId,
            null,
            null,
            new(),
            new(),
            [],
            state,
            SourceReadState.NotAttempted,
            null,
            SourceReadState.NotAttempted,
            facts);
    }
}