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
    /// Decides whether file-level enrichment for a page may read web parts, returning false when an identity conflict
    /// (changed_during_scan) was already observed so replacement-file parts can never be read from the original URL.
    /// </summary>
    internal static bool CanReadFileLevelWebParts(DiscoveryEvidence page, bool changedDuringScan) =>
        !changedDuringScan && !SetupPathEvidence.HasCode(page.ErrorCodes, DiscoveryGapCodes.ChangedDuringScan);

    /// <summary>
    /// Builds the carried-forward MetadataState and omission flags for a file-level enrichment fallback, deriving
    /// omission independently of owning-list availability and preserving the exact original failure status.
    /// </summary>
    internal static (bool ListItemMetadataOmitted, SourceReadState MetadataState, bool CarriedFromInventory)
        BuildFileLevelOmissionState(
            DiscoveryEvidence page,
            bool listItemOmitted,
            SourceReadState? itemLookupFailure,
            bool carriedFromInventory)
    {
        if (!listItemOmitted) return (false, SourceReadState.NotAttempted, false);
        if (itemLookupFailure != null) return (true, itemLookupFailure, carriedFromInventory);
        if (SetupPathEvidence.TryReadLookupFailureStatus(page.ErrorCodes, out string preservedStatus))
        {
            return (
                true,
                new SourceReadState(
                    preservedStatus,
                    string.IsNullOrWhiteSpace(page.ErrorDetail)
                        ? "ListItemAllFields recovery lookup failed during file inventory enrichment."
                        : page.ErrorDetail),
                true);
        }

        return (
            true,
            new SourceReadState(
                "NotAttempted",
                "ListItemAllFields was omitted by the reduced folder listing and the backing list item was not confirmed absent."),
            false);
    }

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
        // Omission is a fact about the original discovery request and does not depend on whether the owning list
        // remains visible in the enrichment context.
        bool listItemOmitted = page.ListItemId == null &&
                               SetupPathEvidence.HasCode(page.ErrorCodes, SetupPathEvidence.ListItemNotReadCode);
        bool changedDuringScan = SetupPathEvidence.HasCode(page.ErrorCodes, DiscoveryGapCodes.ChangedDuringScan);
        bool carriedFromInventory = false;
        SourceReadState? itemLookupFailure = null;
        if (listItemOmitted && SetupPathEvidence.TryReadLookupFailureStatus(page.ErrorCodes, out string preservedStatus))
        {
            // Early recovery during FileInventoryReader already tried and failed; reuse the recorded status and error
            // without sending a duplicate CSOM lookup or invalidating a healthy kept connection.
            carriedFromInventory = true;
            itemLookupFailure = new SourceReadState(
                preservedStatus,
                string.IsNullOrWhiteSpace(page.ErrorDetail)
                    ? "ListItemAllFields recovery lookup failed during file inventory enrichment."
                    : page.ErrorDetail);
        }
        else if (listItemOmitted && list != null && !changedDuringScan &&
                 (!string.IsNullOrWhiteSpace(page.Url) || page.FileUniqueId is Guid fid && fid != Guid.Empty))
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
                changedDuringScan = lookup.ChangedDuringScan;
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

            (bool omittedFlag, SourceReadState metadataState, bool carried) = BuildFileLevelOmissionState(
                page,
                listItemOmitted,
                itemLookupFailure,
                carriedFromInventory);
            FilePageEvidence? input = UnavailableFileEnrichment(web, page, metadataState) with
            {
                FileLevelOnly = true,
                ListRootFolderUrls = roots,
                OwningListMatched = list != null,
                ListItemMetadataOmitted = omittedFlag,
                MetadataFailureCarriedFromInventory = carried,
            };
            if (!CanReadFileLevelWebParts(page, changedDuringScan))
            {
                return input with
                {
                    WebPartsState = new SourceReadState(
                        "Failed",
                        itemLookupFailure?.Error ??
                        "changed_during_scan: File identity changed; web parts were not read from the URL."),
                };
            }
            if (FileLevelPageProjection.FileLevelPageType(SetupPathClassifier.Classify(page.SetupPath)) == null)
                return input;
            try
            {
                (Dictionary<string, SourceField>? fileProperties, ClassicPageWebPartSource[]? fileParts) =
                    await PageWebPartSourceReader.ReadAsync(
                        csom,
                        page.Url ?? string.Empty,
                        ClassicPageRules.WebPartPage,
                        input.Fields,
                        token,
                        expectedFileUniqueId: page.FileUniqueId);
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
                (properties, parts) = await PageWebPartSourceReader.ReadAsync(
                    csom,
                    page.Url ?? string.Empty,
                    type,
                    fields,
                    token,
                    expectedFileUniqueId: page.FileUniqueId);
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