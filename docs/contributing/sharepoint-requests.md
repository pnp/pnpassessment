# SharePoint requests of the Classic assessment

SharePoint refuses a request that reads a list or folder holding more than 5,000 items. This is the list view threshold. The page size does not matter: `$top`, smaller pages and `$skip` do not avoid it. This file lists every SharePoint request that the Classic assessment sends, for the pages and for the other Classic components, so we can see which requests can fail on large lists and folders.

Keep this file current. Every new or changed SharePoint request must get or update its entry here. The "SharePoint request checkpoint" in `AGENTS.md` points to this file.

This inventory describes the code after 1.17.1, with the two requests Package 1 of the next release changes: the forms of the User Information List are no longer requested, and a folder outside any list is listed without the list item expand; with the queries Package 2 drops: an assessment without pages asks the audit log for no page usage; and with the requests Package 3 changes: a list one of whose folders the threshold refuses is read by item ID ranges, the web parts of a page are read so that one part SharePoint cannot read does not fail the page, the identity of a web's root folder is read by its decoded path, and timeouts and gateway timeouts of the listings are sent again. Where 1.17.1 behaved differently, the entry says so. Paths are relative to `src/PnP.Scanning/PnP.Scanning.Core/` unless they say otherwise. "Where" names a class (its file has the same name) and a method.

## How to read the entries

- **Bound**: what limits the rows SharePoint must read for one request. This is an index (the item ID, the file ID, a folder path plus a file name), the folder, a set of metadata objects (lists, forms, views), or nothing.
- **Above 5,000 items**: what we expect when the list or folder holds more than 5,000 items: passes, fails (list view threshold), or depends.
- **Requests**: how many requests one web, list, folder or page costs. Symbols: `L` is the number of lists in a web, `F` the number of files directly in a folder, `N` the number of items in a list.
- `<web>` is the absolute URL of a web. `<folder path>` is a server-relative folder path.
- **Test tenant result**: what we measured in December 2026, or "not measured".
- **Later fix**: given only for requests that fail above 5,000 items. **Since Package 3** says what the next release does instead.

## What we measured

December 2026, one test site collection.

- The list view threshold is decided from the item count of the list or of the folder being read, before the query runs. `$top`, smaller pages and `$skip` do not avoid it.
- A folder holds 5,101 items directly, in a library of 5,129 items. Its `Files` are refused with HTTP 500 and the error code `-2147024860, Microsoft.SharePoint.SPQueryThrottledException` ("exceeds the list view threshold"). This happens with or without the expands, with `$orderby=Name asc&$skip=0&$top=1000`, and with only `$top=1000`. Its `Folders` are refused too, although it holds no folders. The `Folders` of a library root holding 5,101 items are refused as well. Each refusal takes about 0.3 s. A folder of 22 items in the same library answers.
- Release 1.17.1 ran against three fixtures: a library folder with 5,101 items, a library root with 5,101 items, and a custom list with 5,100 items. On these fixtures the threshold refused DocumentLibraryFilesAuthority, ListRootFilesAuthority, PhysicalFolderFilesAuthorityFallback and RecursiveFolderAuthority. That is 18 refused requests in total, 6 per fixture. See [Folders reached twice](#folders-reached-twice) for how the code arrives at 6.
- Reading the items of the same large library through the list items endpoint:
  - `$orderby=Id desc&$top=1` answers. Whenever the list holds more than one item, the answer also offers `odata.nextLink` (`$skiptoken=Paged=TRUE&p_ID=<id>` with the same `$top=1`); following it walks the list one item a request. A build of Package 3 that followed it sent about 2,700 requests on a list of 5,100 items before it was stopped.
  - `$filter=Id ge n and Id lt n+5000 and (File_x0020_Type eq 'aspx' or FSObjType eq 1)` with `$top=5000` returns every page and folder in 3 requests, in about 1.1 s.
  - The same ID ranges without the type filter return all 5,129 items in 3 requests.
  - `$expand=File` with `File/CustomizedPageStatus,File/UniqueId` inside an ID range answers.
  - `$filter=FileDirRef eq '<folder>'` is refused by the threshold.
  - `$top=5000` following `odata.nextLink` reads all 5,129 items in 2 requests.
- The forms and views of a custom list of 5,100 items answer.
- The forms of the User Information List (`_api/web/lists(guid'<list id>')/Forms`) are always refused with HTTP 400 and the error code `-2147467261, System.ArgumentNullException`, with or without `Id` in `$select`.
- Folders outside any list: a folder at the root of a web, a content type folder under `_cts`, the root folder of a classic web. Their `Files` with `$expand=ListItemAllFields,Properties` are refused with HTTP 500 and the error code `-2146232832, Microsoft.SharePoint.SPException` ("The object specified does not belong to a list."). Without the list item expand, and with `Properties` kept, the files answer with their setup path. The bare `$select` answers too. `ItemCount` of such a folder reads 0.
- All other discovery requests on that site collection answered: the all-lists read, the folders and files of small folders, forms, views, the welcome page and the folder identity lookup.
- With the Package 1 changes on the same site collection: no forms request for the User Information List; the first `Files` listing of each folder outside any list (`$select=UniqueId,Name,ServerRelativeUrl,CustomizedPageStatus,Length,Properties&$expand=Properties`) answered, so no reduced listing was sent for them, and the pages served from a template kept their setup paths. Only the requests on the three large fixtures were refused.
- A `Files` listing that returns files costs one request more than its pages: the reader asks for the next offset and gets an empty page. Its first page row is written `Pending` by version 1.17.1 and `Continued` since Package 2, the empty last one `Complete`.
- The reads of one page answered for a page in the folder of 5,101 items and for a page in the library root of 5,101 items, each in one request of 0.3 to 1.2 s: the list-item metadata (`RenderListDataAsStream`, filtered and ordered by item ID, one row), the page source by file ID, the web parts of the page and the content type of its list item. The web parts and the content type were read in their REST form (`GetLimitedWebPartManager(1)/WebParts`, `ListItemAllFields/ContentType`); the assessment sends them through CSOM.
- The Posts read (`RenderListDataAsStream` without a filter, ordered by item ID, 1,000 rows a page, following `NextHref`) read all 5,100 items of the custom list in 6 requests (3.5 s, about 16 MB) and all 5,129 items of the library in 6 requests (6.6 s, about 23 MB). With the user column (`Editor`) an item costs about 3.2 KB in the list and 4.5 KB in the library, so a Posts list of 100,000 items is read in 100 requests and several hundred MB.
- An assessment of the pages of that site collection, with the Package 1 changes, read both webs to the end: the web enumeration, the web identity, the lists of each web, the enrichment list roles and list registrations (including those of the 5,100-item custom list), the page sources, the list-item metadata and the web parts of the pages (including pages in a small folder of the 5,129-item library) and the audit log query answered. Only the requests on the three large fixtures were refused.
- The requests of the other Classic components that touch a list answered on the three large fixtures, in their REST form: the lists of the web with their content types, fields and custom actions (19 lists in one request, 0.7 s, 271,654 bytes: about 14 KB a list, 22 times the all-lists read of discovery, which loads no fields), the `PageRenderType` of the default view page of each fixture (100, `Modern`, 0.3 to 0.4 s each), and the property bag of the `Item` folder of the 5,100-item custom list (0.3 s).
- An assessment with every Classic component (`--classicinclude Pages Lists InfoPath Workflow Extensibility`), with the Package 1 changes, printed that the Workflow 2013 assessment is retired, skipped it, and read both webs to the end. The Lists component counted 11 lists that render modern and stored none; InfoPath, extensibility and user custom actions wrote no rows, because the site collection has none. The pages gave the same results as an assessment of the pages alone.
- The web parts of a page, read through CSOM: when SharePoint cannot read the properties of one web part (the list view web part of a list that no longer exists), it refuses the read of every web part with its properties, `Exception has been thrown by the target of an invocation.` (`-1, System.Reflection.TargetInvocationException`), and the read without the properties answers every part. The same read with the parts read in an exception handling scope, whose catch reads them without their properties, answered in one request; reading each part by its id with its properties in a scope of its own then kept every readable part whole and said the one that cannot be read. On the twenty pages of eight kinds tried, those SharePoint reads whole cost the requests the read costs without the scope (1, or 2 with an export), and the four with a part SharePoint cannot read cost 2.
- The identity read of a web's root folder, by the path of the web's address as the PnP Core SDK sends it: a web whose address holds a space (`%20`) is found, and SharePoint answers the path with the space; a web whose address holds a letter outside ASCII (`%C3%A9`) is refused with HTTP 400, `-2147024809, System.ArgumentException` ("Server relative urls must start with SPWeb.ServerRelativeUrl"), because the SDK sends the escape as the characters of a name. By the decoded path, both are found.
- The same assessment without pages (`--classicinclude Lists InfoPath Extensibility`) read both webs in 7 s, with 22 SharePoint requests as the engine log lists them: to find the webs, the web and the site of the site collection and the subwebs of each web (4), the web and the site of each web's context (4), the shared lists read of each web in one `$batch` (2), the `Item` folder of the custom list (1) and the `PageRenderType` of the default view page of each of the 11 lists (11). The components wrote what they wrote with pages. After the webs, version 1.17.1 still asked the audit log for page usage, although no page was assessed: 7 queries, which succeeded after about 3 minutes (see [Usage (audit log)](#usage-audit-log)). Since Package 2 an assessment without pages sends no usage query.

## Summary

| Request | Where | Bound | Above 5,000 items | Test tenant result |
|---|---|---|---|---|
| [Site collection enumeration](#site-collection-enumeration) | `SiteEnumerationManager.EnumerateSiteCollectionsToScanAsync` | decided inside the PnP Core SDK | depends on the SDK endpoint | not measured (not sent: the test named its site collection) |
| [Web enumeration](#web-enumeration) | `SiteEnumerationManager.EnumerateWebsToScanAsync` | webs of a site collection | passes | answered |
| [Web identity](#web-identity) | `ClassicContentReader.ReadIdentityAsync` | site and web objects | passes | answered |
| [Web context with lists](#web-context-with-lists) | `ClassicContentReader.OpenAsync` | lists of the web (metadata) | passes | answered |
| [Web facts](#web-facts) | `ClassicContentReader.ReadWebFactsAsync` | web objects | passes | answered |
| [PnPCoreWelcomePageAuthority](#pnpcorewelcomepageauthority) | `SharePointLiveAspxDiscoveryProvider.AcquireWelcomePageAsync` | web object | passes | answered |
| [Welcome page file resolution](#welcome-page-file-resolution) | `SharePointLiveAspxDiscoveryProvider.ResolveReferenceAsync` | file path | passes | not measured (home page only) |
| [AllListsAuthority](#alllistsauthority) | `SharePointLiveAspxDiscoveryProvider.EnumerateWebAsync` | lists of the web (metadata) | passes | answered |
| [PhysicalListsAuthorityFallback](#physicallistsauthorityfallback) | `SharePointLiveAspxDiscoveryProvider.EnumerateWebAsync` | lists of the web (metadata) | passes | not measured (not sent) |
| [AllListFormsAuthority](#alllistformsauthority) | `SharePointLiveAspxDiscoveryProvider.ReadReferencesAsync` | forms of one list | passes | answered on a 5,100-item list; User Information List refused (HTTP 400), now not sent |
| [AllListViewsAuthority](#alllistviewsauthority) | `SharePointLiveAspxDiscoveryProvider.ReadReferencesAsync` | views of one list | passes | answered on a 5,100-item list |
| [FolderIdentityMetadataLookup](#folderidentitymetadatalookup) | `SharePointLiveAspxDiscoveryProvider.ReadFolderIdentityAsync` | folder path | passes | answered; by the escaped address, a web with `%C3%A9` refused (HTTP 400), now sent by the decoded path |
| [DocumentLibraryFilesAuthority](#documentlibraryfilesauthority) | `SharePointLiveAspxDiscoveryProvider.ReadFolderFilesAsync` | the folder | fails (since Package 3 once per list, which is then read by item ID ranges) | refused on all three fixtures; on folders outside lists refused with the list item expand ("does not belong to a list"), answered without it |
| [ListRootFilesAuthority](#listrootfilesauthority) | `SharePointLiveAspxDiscoveryProvider.ReadFolderFilesAsync` | the folder | fails (since Package 3 once per list, which is then read by item ID ranges) | refused on the 5,100-item custom list |
| [PhysicalFormsTreeAuthority](#physicalformstreeauthority) | `SharePointLiveAspxDiscoveryProvider.ReadFolderFilesAsync` | the `Forms` folder | fails (only when the `Forms` folder itself holds more than 5,000 items) | answered |
| [PhysicalFolderFilesAuthorityFallback](#physicalfolderfilesauthorityfallback) | `SharePointLiveAspxDiscoveryProvider.ReadFolderFilesAsync` | the folder | fails (since Package 3 not sent after a refusal by the threshold) | refused on all three fixtures; answered on folders outside lists (1.17.1) |
| [RecursiveFolderAuthority](#recursivefolderauthority) | `SharePointLiveAspxDiscoveryProvider.ReadFolderCollectionAsync` | the folder | fails (since Package 3 not sent for a list read by item ID ranges) | refused on all three fixtures |
| [ListItemRangesAuthority](#listitemrangesauthority) | `SharePointLiveAspxDiscoveryProvider.ReadItemRangesAsync` | item ID | passes | the same requests answered on the 5,129-item library and its 5,101-item root (Package 3) |
| [Page details after item ID ranges](#page-details-after-item-id-ranges) | `SharePointLiveAspxDiscoveryProvider.ReadItemRangesAsync` | file path | passes | the property bag of a page in a 5,101-item folder answered (Package 3) |
| [Enrichment list roles](#enrichment-list-roles) | `AspxPageEnricher.LoadRolesAsync` | lists of the web (metadata) | passes | answered |
| [List registrations](#list-registrations) | `AspxPageEnricher.ReadListRegistrationsAsync` | views, content types and forms of one list | passes | answered, also on a 5,100-item list |
| [Page source](#page-source) | `AspxSourceReader.ReadAsync` | file ID | passes | answered, also for a page in a 5,101-item folder |
| [Page list-item metadata](#page-list-item-metadata) | `FilePageSourceReader.ReadFileItemMetadataAsync` | item ID | passes | answered, also for a page in a 5,101-item folder |
| [Web parts](#web-parts) | `PageWebPartSourceReader.ReadAsync` | page file path | passes | answered; REST form answered for a page in a 5,101-item folder; refused whole when one part's properties cannot be read (1.17.1), kept part by part since Package 3 |
| [Home page display form](#home-page-display-form) | `FilePageSourceReader.ReadFileEnrichmentInputsAsync` | page file path | passes | REST form answered for a page in a 5,101-item folder |
| [Publishing layout status](#publishing-layout-status) | `ClassicContentReader.ReadFileEnrichmentAsync` | layout file path | passes | not measured |
| [Posts lists read](#posts-lists-read) | `ListItemContentReader.ReadListsAsync` | lists of the web (metadata) | passes | not measured |
| [Posts items](#posts-items) | `ListItemContentReader.ReadBatchAsync` | nothing (ordered by item ID) | passes | the same request answered on a 5,100-item list and a 5,129-item library |
| [Client tag request](#client-tag-request) | `ScannerBase.SendRequestWithClientTagAsync` | web object | passes | answered |
| [Publishing layouts after the assessment](#publishing-layouts-after-the-assessment) | `ClassicScanner.EnrichPublishingLayoutsAsync` | layout file path | passes | not measured |
| [Shared lists read](#shared-lists-read) | `ClassicAssessmentMetadata.LoadAsync` | lists of the web (metadata) | passes | answered; REST form: 19 lists in 1 request, 271,654 bytes |
| [Workflow (retired)](#workflow-retired) | `WorkflowScanComponent` | none | not applicable | not sent: the start skips the retired component |
| [InfoPath Item folder](#infopath-item-folder) | `InfoPathScanComponent.ExecuteAsync` | folder path | passes | answered; REST form answered on a 5,100-item list |
| [List default view render type](#list-default-view-render-type) | `ListScanComponent.ExecuteAsync` | view page file path | passes | answered; REST form answered `Modern` on all three fixtures |
| [Usage (audit log)](#usage-audit-log) | `ClassicPageAuditCollector.CollectChunkAsync`; without pages `StorageManager.CollectAndStoreAuditLogUsageAsync` | time window | not applicable (Microsoft Graph) | answered, with and without pages |

## Shared behaviour

### Discovery listings (REST)

The discovery provider sends its list, form, view, file and folder listings with `PnPContextSharePointAspxRestClient.GetPageAsync`, which calls `ReadBoundedPageAsync` (`Discovery/SharePoint/PnPContextSharePointAspxRestClient.cs`).

- Each request is one `GET` with `Accept: application/json;odata=nometadata`. Redirects are not followed.
- A response may hold at most 16 MiB. A larger response ends as truncated (`json_response_size_limit`).
- Each attempt has a 20 s deadline. A slower request ends as truncated (`json_response_timeout`). Version 1.17.1 did not repeat it. Since Package 3 the collection's policy sends it again, see below.
- The Classic pages collection uses `SharePointRestThrottlePolicy.Collection` (set in `FileInventoryReader.ReadAsync`). HTTP 429 and 503 are retried, up to 5 attempts. The request waits as long as `Retry-After` says (1, 2, 4 and 8 s without the header), up to 10 minutes per wait. Meanwhile every other listing request to the same host waits too. A longer wait, or a fifth throttled answer, gives the request up (`json_throttle_delay_exceeds_budget`, `json_throttle_attempts_exhausted`).
- When the PnP Core SDK reports a retry of its own for HTTP 429 or 503, the listing requests to that host wait as well. `CollectionEnvironment.OpenAsync` registers this with `SharePointRestThrottlePolicy.ListenForThrottling`.
- HTTP 500 and every other error status are not retried. The page ends as failed, with the error code from the response body or `http_<status>`. HTTP 401 and 403 end as denied. Transport errors end as failed.
- Since Package 3, a request of the collection that ends by a timeout or by HTTP 504 is sent again, up to 3 times within its 5 attempts (`SharePointRestThrottlePolicy.TransientRetryLimit`, `PnPContextSharePointAspxRestClient.ReadBoundedPageAsync`). It waits the back-off of its attempt (1 s after the first, doubled after each), or the `Retry-After` of a 504 up to 1 minute, and each new attempt has its own 20 s deadline. No other request waits meanwhile. Each new attempt is logged with `[Retry]`. Version 1.17.1 retried neither.
- A receipt without an HTTP status is accepted when its code says the request ended without a response (`transport_failure`, `json_transport_failure`, `json_response_timeout`, `json_response_incomplete_stream`; `AspxPaginationContract.Validate`). Version 1.17.1 accepted only `transport_failure`, so a transport failure of the client made its listing unknown.
- Collections other than `Files` follow `odata.nextLink` (or `__next`) when SharePoint returns one. They add no `$top`, `$skip` or `$orderby` (`SharePointLiveAspxDiscoveryProvider.ReadCollectionPagesAsync`). A repeated continuation stops the read as unknown. Since Package 3, a read whose answer is its first page (`firstPageOnly`: the highest item ID of a list) does not follow the next page, and a read with a page limit (`pageLimit`: the ranges of a list) stops there as `Partial` with its gap code.
- `Files` collections are paged by `SharePointFolderFilePageReader` (`Discovery/SharePoint/SharePointFolderFilePageReader.cs`). `OffsetEndpoint` adds `$orderby=Name asc`, `$skip=<rows read so far>` and `$top=1000`. `ReadAsync` reads until a page comes back empty. When a response exceeds 16 MiB, it reads the same offset again with `$top=500`, then `$top=200`. If SharePoint returns `odata.nextLink`, the reader follows it and sets `$orderby=Name asc` and `$top` again. It stops after 10,000 requests for one folder.
- The listings, the welcome page read, the folder identity lookup and the file resolution all pass through `ClassicPageDiscoveryJournal` (`ClassicPages/Collection/Page/ClassicPageDiscoveryJournal.cs`). The journal keeps each answer under the web and the full request URL. When the same URL is requested again in the same assessment, the journal returns the kept answer and nothing is sent. A listing given up because of throttling is recorded as a partial read.

### Folders reached twice

Discovery reaches most folders from two entrances: from the list (its root folder and the subfolders below it) and from the web root folder tree (`_api/web/RootFolder/Folders` and the folders below it). The `Forms` folder of a list is also its own scope.

- A complete `Files` or `Folders` result is kept per folder and reused by the other entrance (`completedFileCollections`, `folderCollections`).
- A failed result is not kept. The other entrance builds the same request URLs, and the journal answers them with the first answers.
- So, from the code, a folder refused by the threshold costs 3 requests: the first `Files` listing, the reduced `Files` listing and the `Folders` listing. Each entrance records its own 3 refusals. The 6 refusals per fixture we measured match 3 requests seen from 2 entrances. We did not confirm that the second 3 were answered from the journal.
- Since Package 3 the first refusal in a list switches the whole list to [ListItemRangesAuthority](#listitemrangesauthority): the reduced listing and the `Folders` listing of that folder are not sent, every other folder of the list on both entrances takes its files and subfolders from that read, and the refused listing is written `Recovered`. A large list costs 1 refused request, not 6.
- The entrance decides the adapter name. Through the web root folder tree, every folder's files are listed as DocumentLibraryFilesAuthority, also the root folder of a custom list. This is why the custom list fixture shows both ListRootFilesAuthority and DocumentLibraryFilesAuthority.

### SDK, CSOM and other requests

- PnP Core SDK calls (`GetAsync`, `LoadAsync`, `GetFolderByServerRelativeUrlAsync`, `GetFileByServerRelativeUrlOrDefaultAsync`, `LoadListDataAsStreamAsync`, context creation) use the SDK's retry handler with its default settings. By default the SDK retries HTTP 429, 503 and 504. This repository does not change those settings. It removes the HTTP timeout: `options.HttpRequests.Timeout = -1` in `src/PnP.Scanning/PnP.Scanning.Process/Program.cs`, `ConfigureScannerHost`.
- Every PnP context creation sends the SDK's initialization request for the site and the web. The exact URLs are built by the SDK.
- CSOM requests use a `ClientContext` from `ClassicContentReader.Csom`. They are sent through `CollectionHttpClient` (`Pipeline/Collection/Shared/CollectionHttpClient.cs`) on the SDK's SharePoint REST `HttpClient` (`pnp.RestClient.Client`). Our code has no retry loop for them.
- Page enrichment keeps one connection per web (`WebSessionPool`, `ClassicPages/Collection/Module/WebSessionPool.cs`). A read on a kept connection that fails, is denied or does not return its item is repeated once on a new connection.
- Most reads are journaled by `AcquisitionJournal.ReadOrAcquireAsync`. An answer already in the journal is not requested again, also when an assessment resumes.

## Site and web enumeration

### Site collection enumeration

- **Where**: `Services/SiteEnumerationManager.cs`, `EnumerateSiteCollectionsToScanAsync`. Called once per assessment from `ClassicContentReader.ReadSiteSelectionAsync`.
- **Request**: sent only for a tenant scope. A sites list or a sites file sends nothing. Creates a PnP context for the tenant root site, then calls the PnP Core SDK `GetSiteCollectionManager().GetSiteCollectionsAsync` with `SiteCollectionFilter.Default` (page scans keep personal sites) and the optional vanity URLs.
- **Query options and paging**: chosen inside the SDK. Not visible in this repository.
- **Bound**: decided by the SDK.
- **Above 5,000 items**: depends on the endpoint the SDK uses, for a tenant with more than 5,000 site collections. Not determined from our code.
- **Requests**: context creation plus the SDK's enumeration requests, once per assessment.
- **Retries**: SDK defaults.
- **Known failures**: when enumeration fails, the tenant root site is scheduled and the error is recorded on the site selection row. The assessment does not report an empty tenant.
- **Test tenant result**: not measured. Not sent: the test named its site collection.

### Web enumeration

- **Where**: `Services/SiteEnumerationManager.cs`, `EnumerateWebsToScanAsync` and `LoadAllWebsInSiteCollectionAsync`. Called from `ClassicContentReader.ReadWebScopesAsync`.
- **Request**: creates a PnP context for the site collection that also loads `WebTemplateConfiguration`. Then calls the PnP Core SDK `GetSiteCollectionWebsWithDetailsAsync(skipAppWebs: false)`. The site template exclusions are applied afterwards, without a request.
- **Query options and paging**: chosen inside the SDK.
- **Bound**: the webs of the site collection. No list items are read.
- **Above 5,000 items**: passes. It reads webs, not list items.
- **Requests**: per site collection, context creation plus the SDK's enumeration requests.
- **Retries**: SDK defaults.
- **Known failures**: a failure marks the site collection failed or denied, with no webs.
- **Test tenant result**: answered. It found the root web and one subweb.

`Services/ScanEnumerationManager.cs` sends no SharePoint request. It lists the assessment databases on disk.

## Web reads

### Web identity

- **Where**: `ClassicPages/Collection/Module/ClassicContentReader.cs`, `ReadIdentityAsync`.
- **Request**: context creation without extra properties, then SDK `Site.GetAsync(Id)` and `Web.GetAsync(Id, Url, ServerRelativeUrl)`.
- **Paging**: none.
- **Bound**: the site and web objects.
- **Above 5,000 items**: passes.
- **Requests**: per web, context creation plus 2.
- **Retries**: SDK defaults.
- **Known failures**: a failure marks the web unavailable. Nothing else is read for that web.
- **Test tenant result**: answered on both webs.

### Web context with lists

- **Where**: `ClassicContentReader.OpenAsync` (the `ContextOptions` property). Used by `ReadWebFactsAsync`, `ReadListItemQueriesAsync`, `ReadClassicComponentsAsync` and `OpenSessionAsync` (page enrichment).
- **Request**: context creation that also loads the site features (`DefinitionId`), the web's `LastItemUserModifiedDate` and features, and all lists with `Id, Title, TemplateType, BaseType, RootFolder/ServerRelativeUrl`.
- **Paging**: none. The lists arrive as an SDK expansion.
- **Bound**: the lists of the web (metadata only).
- **Above 5,000 items**: passes. No items are read.
- **Requests**: per web, one for web facts, one for the Posts lists read, one when page enrichment opens its connection, one more for each enrichment read repeated on a new connection, and one when other Classic components run.
- **Retries**: SDK defaults.
- **Known failures**: page enrichment finds each page's list in these lists (`FilePageSourceReader.WebListIndex`). A list missing here means no item metadata for its pages.
- **Test tenant result**: answered. The pages that have a list item found their lists here.

### Web facts

- **Where**: `ClassicContentReader.ReadWebFactsAsync` (both overloads).
- **Request**: after the web context with lists, SDK `Site.GetAsync(Id)` and `Web.GetAsync(Id)`. Then CSOM with the client tag `SPDev:M365Scanner`: `Web.RootFolder.WelcomePage`, then `Web.CanModernizeHomepage`. Only when the second read fails: `Web.MasterUrl` and `Web.Language`, then `Utility.GetLocalizedString("$Resources:WikiPageHomePageName", "core", <language>)`.
- **Paging**: none.
- **Bound**: the web objects.
- **Above 5,000 items**: passes.
- **Requests**: per web, context creation plus 2 SDK requests plus 2 CSOM requests, and 2 more CSOM requests when `CanModernizeHomepage` fails.
- **Retries**: see [SDK, CSOM and other requests](#sdk-csom-and-other-requests). Each CSOM read records its own outcome. None is repeated.
- **Test tenant result**: answered on both webs. `CanModernizeHomepage` answered (`CanModernizeReadState` is `Complete` in `classicpages.csv`), so the fallback reads were not sent.

## Discovery

The discovery provider is `Discovery/SharePoint/SharePointLiveAspxDiscoveryProvider.cs`. `FileInventoryReader.ReadAsync` (`ClassicPages/Collection/File/FileInventoryReader.cs`) runs it once per web through `AssessmentWebDiscovery.RunAsync` (`ClassicPages/Collection/Discovery/AssessmentWebDiscovery.cs`). For each scope, the files are read first (`ReadSurfaceAsync`), then the child scopes (`EnumerateChildrenAsync`). The provider opens one PnP context per web (`PnPContextSharePointAspxRestClientFactory.GetAsync`).

Per web, a full inventory sends:

- 1 context creation, 1 welcome page read and 1 all-lists read, plus 1 physical lists read when the all-lists read does not complete;
- 2 per list: forms and views (only views for the User Information List);
- 1 folder identity lookup, for the web root folder;
- per folder: the `Files` listing (`ceil(F / 1000) + 1` requests, because the last page comes back empty; 1 for an empty folder), the reduced `Files` listing with the same count when the first listing fails, is cut short or ends unknown (since Package 3; before, only when it failed), and 1 `Folders` listing;
- since Package 3, for a list one of whose folders the threshold refuses, instead of the listings of its folders: the read by item ID ranges, `1 + ceil(highest ID / 5000)` requests (twice the ranges for a library), and 1 per page served from a template; the `Forms` folder is still listed.

The folders are every list root folder, the `Forms` folder of every list, every subfolder, and the web root folder tree, including folders outside any list. Each folder is requested once (see [Folders reached twice](#folders-reached-twice)). When the lists of the web were read completely, a folder outside any list is listed without the list item expand and gets no reduced listing; otherwise its first listing keeps the expand, fails, and the reduced listing follows.

A home-page-only assessment sends only the context creation, the welcome page read and the welcome page file resolution.

### PnPCoreWelcomePageAuthority

- **Where**: `SharePointLiveAspxDiscoveryProvider.AcquireWelcomePageAsync`, which calls `PnPContextSharePointAspxRestClient.ReadWelcomePageAsync`.
- **Request**: SDK `IWeb.GetAsync(w => w.WelcomePage)`: one REST read of the web with the welcome page selected.
- **Paging**: none.
- **Bound**: the web object.
- **Above 5,000 items**: passes.
- **Requests**: 1 per web.
- **Retries**: SDK defaults. Journaled.
- **Known failures**: a failure is recorded as `welcome_page_failed` or `welcome_page_denied`. A full inventory continues. A home-page-only assessment ends for that web.
- **Test tenant result**: answered.

### Welcome page file resolution

- **Where**: `SharePointLiveAspxDiscoveryProvider.ResolveReferenceAsync`, which calls `PnPContextSharePointAspxRestClient.ResolveFileAsync`. Home-page-only assessments only.
- **Request**: SDK `IWeb.GetFileByServerRelativeUrlOrDefaultAsync(<welcome page path>)` with `UniqueId, Name, ServerRelativeUrl, CustomizedPageStatus, ListId, ListItemAllFields`. Not sent when the welcome page is not an `.aspx` path.
- **Paging**: none.
- **Bound**: the file path.
- **Above 5,000 items**: passes.
- **Requests**: 0 or 1 per web.
- **Retries**: SDK defaults. Journaled.
- **Test tenant result**: not measured. Only home-page-only assessments send it.

### AllListsAuthority

- **Where**: `SharePointLiveAspxDiscoveryProvider.EnumerateWebAsync`, through `ReadCollectionAsync`.
- **Request**: `GET <web>/_api/web/lists?$select=Id,Title,BaseType,BaseTemplate,Hidden,IsCatalog,RootFolder/ServerRelativeUrl,RootFolder/UniqueId,DefaultViewUrl,DefaultDisplayFormUrl,ContentTypes/Id,ContentTypes/DisplayFormUrl&$expand=RootFolder,ContentTypes`. No `$filter`, `$orderby`, `$top` or `$skip`.
- **Paging**: follows `odata.nextLink` when SharePoint returns one.
- **Bound**: the lists of the web (metadata only).
- **Above 5,000 items**: passes. No items are read.
- **Requests**: 1 per web, plus 1 per continuation page.
- **Retries**: see [Discovery listings (REST)](#discovery-listings-rest).
- **Known failures**: when it does not complete, PhysicalListsAuthorityFallback is sent. The provider can take a shared lists snapshot instead of this request (`PnPCoreSharedListMetadataAuthority`), but `FileInventoryReader.ReadAsync` passes none. The Classic pages collection therefore always sends this request.
- **Test tenant result**: answered.

### PhysicalListsAuthorityFallback

- **Where**: `SharePointLiveAspxDiscoveryProvider.EnumerateWebAsync`.
- **Request**: `GET <web>/_api/web/lists?$select=Id,Title,BaseType,BaseTemplate,Hidden,IsCatalog,RootFolder/ServerRelativeUrl,RootFolder/UniqueId&$expand=RootFolder`. Sent only when AllListsAuthority did not complete. The rows are merged with the all-lists rows by list ID.
- **Paging**: follows `odata.nextLink`.
- **Bound**: the lists of the web (metadata only).
- **Above 5,000 items**: passes.
- **Requests**: 0 or 1 per web.
- **Retries**: see [Discovery listings (REST)](#discovery-listings-rest).
- **Test tenant result**: not measured. It was not sent, because the all-lists read answered.

### AllListFormsAuthority

- **Where**: `SharePointLiveAspxDiscoveryProvider.ReadReferencesAsync` (`isForm: true`).
- **Request**: `GET <web>/_api/web/lists(guid'<list id>')/Forms?$select=Id,ServerRelativeUrl,FormType`. Sent for every list, whatever its base type, except the User Information List.
- **Paging**: follows `odata.nextLink`.
- **Bound**: the forms of one list. No items are read.
- **Above 5,000 items**: passes.
- **Requests**: 1 per list, none for the User Information List.
- **Retries**: see [Discovery listings (REST)](#discovery-listings-rest). An HTTP 400 is not retried.
- **Known failures**: the forms of the User Information List are always refused with HTTP 400. Rule `sharepoint-user-information-list-forms` v2 (`AspxSystemListFormsPolicy`) decides from the list alone (template 112, root folder `_catalogs/users`) that the request is not sent, and discovery writes one `PolicyExcluded` row for it. Release 1.17.1 sent the request and labelled the refusal with version 1 of the rule (`sharepoint-user-information-list-forms-http-400`).
- **Test tenant result**: answered on a custom list with 5,100 items. Refused on the User Information List (HTTP 400, `-2147467261, System.ArgumentNullException`).

### AllListViewsAuthority

- **Where**: `SharePointLiveAspxDiscoveryProvider.ReadReferencesAsync` (`isForm: false`).
- **Request**: `GET <web>/_api/web/lists(guid'<list id>')/Views?$select=Id,ServerRelativeUrl,Hidden,DefaultView,PersonalView,Title`. Sent for every list.
- **Paging**: follows `odata.nextLink`.
- **Bound**: the views of one list. No items are read.
- **Above 5,000 items**: passes.
- **Requests**: 1 per list.
- **Retries**: see [Discovery listings (REST)](#discovery-listings-rest).
- **Test tenant result**: answered on a custom list with 5,100 items.

### FolderIdentityMetadataLookup

- **Where**: `SharePointLiveAspxDiscoveryProvider.ReadFolderIdentityAsync`, which calls `PnPContextSharePointAspxRestClient.ReadFolderAsync`.
- **Request**: SDK `IWeb.GetFolderByServerRelativeUrlAsync(<folder path>)` with `UniqueId, ServerRelativeUrl`. It reads the folder object only. Its children are not expanded. Since Package 3 the path of the web root folder is the decoded path of the web's address, and the answer is compared with it; version 1.17.1 sent the path as escaped in the address, which SharePoint refuses for a letter outside ASCII (HTTP 400) and answers decoded for a space, so the identity of such webs was unknown.
- **When**: only for folders of the web root folder tree whose ID is not known yet. In practice this is the web root folder. Other folders get their ID from the `Folders` listing of their parent.
- **Paging**: none.
- **Bound**: the folder path.
- **Above 5,000 items**: passes.
- **Requests**: 1 per web. The answer is kept per folder and journaled.
- **Retries**: SDK defaults.
- **Test tenant result**: answered.

### DocumentLibraryFilesAuthority

The first listing of the files of a folder.

- **Where**: `SharePointLiveAspxDiscoveryProvider.ReadFolderFilesAsync` (first attempt), through `ReadCollectionPagesAsync` (`filePaging: true`) and `SharePointFolderFilePageReader.ReadAsync`.
- **Used for**: folders of document libraries (base type 1) reached from the library, and every folder reached through the web root folder tree. That includes the web root folder and folders outside any list.
- **Request**: `GET <web>/_api/web/GetFolderByServerRelativePath(decodedUrl=@u)/Files?@u='<folder path>'&$select=UniqueId,Name,ServerRelativeUrl,CustomizedPageStatus,ListItemAllFields/Id,ListItemAllFields/ContentTypeId,Length,Properties&$expand=ListItemAllFields,Properties&$orderby=Name asc&$skip=<offset>&$top=1000`. The web root folder uses `<web>/_api/web/RootFolder/Files` with the same options. No `$filter`. A folder that belongs to no list, once the lists of the web were read completely, is asked for `$select=UniqueId,Name,ServerRelativeUrl,CustomizedPageStatus,Length,Properties&$expand=Properties` instead (`OutsideListFilesSelect`, `OutsideListFilesExpand`).
- **Paging**: skip/top loop by `SharePointFolderFilePageReader`, until an empty page. See [Discovery listings (REST)](#discovery-listings-rest).
- **Bound**: the folder. Nothing else narrows the rows SharePoint reads.
- **Above 5,000 items**: fails. The threshold is decided from the folder's item count before the query runs.
- **Requests**: per folder, `ceil(F / 1000) + 1`, or 1 for an empty folder. Per library, the sum over its root folder and every subfolder.
- **Retries**: see [Discovery listings (REST)](#discovery-listings-rest). HTTP 500 is not retried. Under the collection policy, HTTP 504, timeouts, transport failures and interrupted response streams are retried up to three times within the attempt limit. A failed, denied, truncated or unknown first listing triggers `PhysicalFolderFilesAuthorityFallback` (or [ListItemRangesAuthority](#listitemrangesauthority) for a threshold/unknown failure inside a list), except when the first listing observed a file with a missing `UniqueId`.
- **Known failures**:
  - A folder holding more than 5,000 items: HTTP 500, `-2147024860, Microsoft.SharePoint.SPQueryThrottledException`.
  - A folder outside any list (the web root folder, folders at the root of a web, content type folders under `_cts`) listed with the list item expand: HTTP 500, `-2146232832, Microsoft.SharePoint.SPException` ("The object specified does not belong to a list."). That happens only when the lists of the web were not read completely (in 1.17.1, always). The reduced listing then answers; it does not select `Properties`, so a file it alone found that is served from a template carries `setup_path_not_read`, and the first listing is written `Recovered`.
- **Test tenant result**: refused on all three fixtures (the library folder, the library root, and the custom list root reached through the web root folder tree). Each refusal took about 0.3 s. A 22-item folder in the same library answered. On folders outside lists: refused with the list item expand (1.17.1), answered without it.
- **Later fix**: read by ID ranges.
- **Since Package 3**: a refusal by the threshold of a folder of a list switches the list to [ListItemRangesAuthority](#listitemrangesauthority); the listing is written `Recovered` and names the files the folder took from that read (`ListItemRangesFilesAuthority`). A listing that is cut short or ends unknown gets the reduced listing too; in a list, one that ends unknown is read again by item ID ranges.

### ListRootFilesAuthority

The first listing of the files of a folder of a list that is not a document library.

- **Where**: `SharePointLiveAspxDiscoveryProvider.ReadFolderFilesAsync` (first attempt).
- **Used for**: the root folder and the subfolders of lists whose base type is not 1, reached from the list. The root folder of such a list holds the list's view and form pages, and all its items count in the folder.
- **Request**: as [DocumentLibraryFilesAuthority](#documentlibraryfilesauthority).
- **Paging**: as DocumentLibraryFilesAuthority.
- **Bound**: the folder.
- **Above 5,000 items**: fails.
- **Requests**: per folder, `ceil(F / 1000) + 1`, or 1 for an empty folder.
- **Retries**: as DocumentLibraryFilesAuthority.
- **Known failures**: a list root holding more than 5,000 items is refused by the threshold. The view and form pages it would list are still declared by the forms and views reads.
- **Test tenant result**: refused on the custom list with 5,100 items.
- **Later fix**: read by ID ranges.
- **Since Package 3**: as DocumentLibraryFilesAuthority. The list's item ID ranges are read without the type filter (the filter is not measured outside libraries) and its pages and folders are picked from each range.

### PhysicalFormsTreeAuthority

The first listing of the files of the `Forms` folder of a list.

- **Where**: `SharePointLiveAspxDiscoveryProvider.ReadFolderFilesAsync` (first attempt). The `Forms` scope is added for every list root in `EnumerateContainerAsync`.
- **Request**: as [DocumentLibraryFilesAuthority](#documentlibraryfilesauthority), for `<list root>/Forms`.
- **Paging**: as DocumentLibraryFilesAuthority.
- **Bound**: the `Forms` folder.
- **Above 5,000 items**: fails only when the `Forms` folder itself holds more than 5,000 items. A large list does not make its `Forms` folder large.
- **Requests**: per list, `ceil(F / 1000) + 1`, or 1 when the folder is empty. It is sent for every list root, also for lists that have no `Forms` folder. We did not record what SharePoint answers in that case.
- **Retries**: as DocumentLibraryFilesAuthority.
- **Test tenant result**: answered. The `Forms` folders of the test site collection are small.
- **Later fix**: named gap.

### PhysicalFolderFilesAuthorityFallback

The reduced second listing of the files of a folder.

- **Where**: `SharePointLiveAspxDiscoveryProvider.ReadFolderFilesAsync` (second attempt).
- **When**: the first listing ended failed or denied (any HTTP error status, throttling exhaustion, or transport error), or ended truncated or unknown without a missing-file-identity gap, except when the list switches to [ListItemRangesAuthority](#listitemrangesauthority) instead.
- **Request**: the same folder endpoint with `$select=UniqueId,Name,ServerRelativeUrl,CustomizedPageStatus,Length` and no `$expand`, plus `$orderby=Name asc&$skip=<offset>&$top=1000`.
- **Paging**: as DocumentLibraryFilesAuthority.
- **Bound**: the folder.
- **Above 5,000 items**: fails.
- **Requests**: per folder whose first listing failed, `ceil(F / 1000) + 1`, or 1 for an empty folder.
- **Retries**: see [Discovery listings (REST)](#discovery-listings-rest). There is no third listing.
- **Known failures**: refused by the threshold on folders above 5,000 items. Its rows have no list item ID, content type ID or setup path; a file served from a template that only it found carries `setup_path_not_read`, and a list-owned file carries `list_item_id_not_read`. List-owned pages found only by it get one bounded single-file `ListItemAllFields` lookup to recover their backing list item ID (falling back to a file-level read with an explicit metadata gap if the lookup cannot confirm absence). When it completes, the failed first listing of the folder is written `Recovered`.
- **Test tenant result**: refused on all three fixtures. Answered on folders outside lists (1.17.1, where their first listing failed).
- **Later fix**: read by ID ranges.
- **Since Package 3**: not sent after a refusal by the threshold in a list, which is read by item ID ranges instead. Sent also after a first listing cut short or ended unknown; when it completes, that first listing is `Recovered` too.

### RecursiveFolderAuthority

The listing of the subfolders of a folder.

- **Where**: `SharePointLiveAspxDiscoveryProvider.EnumerateFolderAsync`, through `ReadFolderCollectionAsync` and `ReadCollectionAsync`.
- **Request**: `GET <web>/_api/web/GetFolderByServerRelativePath(decodedUrl=@u)/Folders?@u='<folder path>'&$select=UniqueId,Name,ServerRelativeUrl`. The web root folder uses `<web>/_api/web/RootFolder/Folders?$select=UniqueId,Name,ServerRelativeUrl`. No `$filter`, `$orderby`, `$top` or `$skip`.
- **Paging**: follows `odata.nextLink` when SharePoint returns one.
- **Bound**: the folder.
- **Above 5,000 items**: fails, also when the folder holds no subfolders.
- **Requests**: 1 per folder, plus 1 per continuation page.
- **Retries**: see [Discovery listings (REST)](#discovery-listings-rest).
- **Known failures**: a refusal leaves the folder's subfolders unknown. The folders below it are not reached from this entrance.
- **Test tenant result**: refused on all three fixtures, also on the folder and the library root that hold no folders. Answered on small folders.
- **Later fix**: read by ID ranges.
- **Since Package 3**: not sent for a folder of a list read by item ID ranges; a refusal by the threshold switches the list to that read and is written `Recovered`, naming the subfolders the folder took from it (`ListItemRangesFoldersAuthority`).

### ListItemRangesAuthority

The read of a list by item ID ranges (Package 3).

- **Where**: `SharePointLiveAspxDiscoveryProvider.ReadItemRangesAsync`, through `ReadCollectionAsync`. Run once per list, the first time the threshold refuses a listing of one of its folders (or a listing of one of its folders ends unknown).
- **Request**: `GET <web>/_api/web/lists(guid'<list id>')/items?$select=Id&$orderby=Id desc&$top=1`, then for each range of 5,000 IDs, in a library `...?$select=Id,FileRef,FileDirRef,FileLeafRef,UniqueId,ContentTypeId,File/CustomizedPageStatus,File/Length&$expand=File&$filter=Id ge <n> and Id lt <n+5000> and File_x0020_Type eq 'aspx'&$top=5000` and `...?$select=Id,FileRef,FileDirRef,FileLeafRef,UniqueId&$filter=Id ge <n> and Id lt <n+5000> and FSObjType eq 1&$top=5000`; in another list `...?$select=Id,FileRef,FileDirRef,FileLeafRef,FSObjType,UniqueId,ContentTypeId&$filter=Id ge <n> and Id lt <n+5000>&$top=5000`.
- **Paging**: the highest ID is the first page of its request; the next page SharePoint offers after it is not followed. A range follows `odata.nextLink` to its last page.
- **Bound**: the item ID.
- **Above 5,000 items**: passes.
- **Requests**: per list, 1 plus 1 per range (2 in a library), plus 1 for each further page of a range, at most 1,000 with [Page details after item ID ranges](#page-details-after-item-id-ranges). Each page counts as it is sent; a list that needs more is read up to there and named a gap (`item_ranges_request_limit`).
- **Retries**: see [Discovery listings (REST)](#discovery-listings-rest).
- **Known failures**: files of a list's folder that are not list items (such as a list's views and forms) are not returned by `/items`. A library's `Forms` folder is still listed normally; on non-library lists, declared view and form `.aspx` files from `/Forms` and `/Views` are resolved authoritatively via `GetFileByServerRelativePath` within the same 1,000-request cap (and any failure retains an explicit gap).
- **Test tenant result**: the highest ID, the ranges with the type filter, the ranges without it and `$expand=File` inside a range answered on the 5,129-item library (see [What we measured](#what-we-measured)).

### Page details after item ID ranges

- **Where**: `SharePointLiveAspxDiscoveryProvider.ReadItemRangesAsync` (Package 3), with `PnPContextSharePointAspxRestClient.GetPageAsync`.
- **Request**: `GET <web>/_api/web/GetFileByServerRelativePath(decodedUrl=@u)?@u='<page path>'&$select=CustomizedPageStatus,Length,Properties&$expand=Properties`, for each page the item ID ranges found that is served from a template or whose customization status is unknown.
- **Paging**: none.
- **Bound**: the file path.
- **Above 5,000 items**: passes.
- **Requests**: 1 per such page, within the 1,000 of its list's read. A page left unread keeps `setup_path_not_read`.
- **Retries**: see [Discovery listings (REST)](#discovery-listings-rest). No row is written for this request; a failure leaves the page's setup path unread.
- **Test tenant result**: the property bag of a page in the 5,101-item folder answered, with its setup path.

## Page enrichment

After discovery, `FileInventoryReader.ReadAsync` opens one more PnP context and a CSOM context for the web (`AspxPageEnricher`, `ClassicPages/Collection/Page/AspxPageEnricher.cs`). It reads the list roles, then the source of each ASPX file.

### Enrichment list roles

- **Where**: `AspxPageEnricher.LoadRolesAsync`. Not in home-page-only assessments.
- **Request**: CSOM `Web.Lists` with `Id, BaseTemplate, IsCatalog, RootFolder.ServerRelativeUrl, DefaultDisplayFormUrl, DefaultEditFormUrl, DefaultNewFormUrl`.
- **Paging**: none.
- **Bound**: the lists of the web (metadata only).
- **Above 5,000 items**: passes.
- **Requests**: per web, context creation plus 1.
- **Retries**: see [SDK, CSOM and other requests](#sdk-csom-and-other-requests).
- **Known failures**: a failure marks the roles incomplete. The sources are still read.
- **Test tenant result**: answered on both webs (`RoleReadState` is `Complete` for every page).

### List registrations

- **Where**: `AspxPageEnricher.ReadListRegistrationsAsync`, through `ReadWithFormIdentityFallbackAsync`.
- **Request**: one CSOM batch per list: `List.Views` (`ServerRelativeUrl, Hidden`), `List.ContentTypes` (`DisplayFormUrl, EditFormUrl, NewFormUrl`) and `List.Forms` (`ServerRelativeUrl`). For the User Information List, the forms are not requested; the list's default form URLs are read instead.
- **Paging**: none.
- **Bound**: the views, content types and forms of one list. No items are read.
- **Above 5,000 items**: passes.
- **Requests**: 1 per list. One more when the forms read fails with the null GUID argument error; the batch is then repeated without the forms.
- **Retries**: only that repeat.
- **Known failures**: a failure on one list marks the roles incomplete and moves on.
- **Test tenant result**: answered for every list of both webs, including the custom list with 5,100 items and the libraries with 5,129 and 5,102 items.

### Page source

- **Where**: `AspxSourceReader.ReadAsync` (`ClassicPages/Collection/Page/AspxSourceReader.cs`), called from `AspxPageEnricher.ReadAsync`.
- **Request**: `GET <web>/_api/web/GetFileById('<file id>')/$value`.
- **When**: for every discovered `.aspx` file, except registered list views and list forms, and files whose observed length is above the source limit.
- **Paging**: none. The body is read up to the source limit.
- **Bound**: the file ID.
- **Above 5,000 items**: passes.
- **Requests**: 1 per ASPX file. Journaled.
- **Retries**: see [SDK, CSOM and other requests](#sdk-csom-and-other-requests). HTTP errors are recorded on the file.
- **Test tenant result**: answered for every page whose source was read. The same request answered for a page in the folder of 5,101 items and for a page in the library root of 5,101 items.

## Per page

`ClassicContentReader.ReadFileEnrichmentAsync` runs these reads for each discovered page, on the web's kept connection. Registered list views and list forms without a list item are recorded without a request (`ClassicContentCollectionModule.IsListViewOrFormWithoutItem`).

### Page list-item metadata

- **Where**: `FilePageSourceReader.ReadFileItemMetadataAsync`, which calls `ListItemContentReader.LoadItemFieldsAsync` with `ListItemQueryBuilder.ForFileItem`.
- **Request**: SDK `IList.LoadListDataAsStreamAsync` (`RenderListDataAsStream`) on the page's list, with `RenderOptions = ListData` and no paging token. The CAML is `<View Scope='RecursiveAll'>`, with `ViewFields` `ID, ContentTypeId, FileRef, FileLeafRef, File_x0020_Type, Modified, Created, Title, BSN, WikiField, HTML_x0020_File_x0020_Type, ClientSideApplicationId, NoExecute` (plus `Editor` unless user information is skipped), `<Where><Eq><FieldRef Name='ID' /><Value Type='Counter'><item id></Value></Eq></Where>`, `<OrderBy Override='TRUE'><FieldRef Name='ID' Ascending='FALSE' /></OrderBy>` and `<RowLimit Paged='TRUE'>2</RowLimit>`.
- **Paging**: none. Two rows are allowed so that a duplicate shows.
- **Bound**: the item ID.
- **Above 5,000 items**: passes. The filter and the order are on the item ID.
- **Requests**: 1 per page that has a list and a list item ID; 1 bounded single-file CSOM `ListItemAllFields` lookup for a list-owned page whose item ID was omitted by the reduced folder listing (`list_item_id_not_read`), followed by the normal item metadata read if an ID is recovered; 0 for confirmed file-level pages.
- **Retries**: SDK defaults, and the repeat on a new connection.
- **Known failures**: an item that is not returned exactly once is recorded as `NotReturned`.
- **Test tenant result**: answered for every page that has a list item, including pages in a small folder of the library with 5,129 items. The same request returned its one row for a page in the folder of 5,101 items and for a page in the library root of 5,101 items.

### Web parts

- **Where**: `PageWebPartSourceReader.ReadAsync`, called from `FilePageSourceReader.ReadFileEnrichmentInputsAsync`.
- **Request**: CSOM on the page file (`GetFileByServerRelativeUrl`, or `GetFileByServerRelativePath` when the path holds `#` or a literal `%`; `CsomFileLocator.GetFile`). It loads `LimitedWebPartManager(Shared).WebParts` with `Id, ZoneId, WebPart.ExportMode, WebPart.Title, WebPart.ZoneIndex, WebPart.IsClosed, WebPart.Hidden, WebPart.Properties`. Web part pages also load `File.Properties`. Publishing pages also load `File.ListItemAllFields`. Wiki pages load each web part by control ID from the placeholders in `WikiField`. A second batch exports each web part whose export mode is `All` (`ExportWebPart`), except title bar web parts of web part pages. Since Package 3, the read of the web parts with their properties is in an exception handling scope whose catch reads them without their properties; when the scope caught, the second batch also reads each web part by its id with its properties, and every read and export of a part is in a scope of its own, so a part SharePoint cannot read is kept without its properties (`WebPartsReadState` `Partial`).
- **Paging**: none.
- **Bound**: the page file path.
- **Above 5,000 items**: passes.
- **Requests**: per wiki, web part or publishing page (and file-level pages whose setup path gives a page type), 1, plus 1 when a web part can be exported, or since Package 3 when SharePoint could not read the properties of a part. 0 for a wiki page without web part placeholders.
- **Retries**: see [SDK, CSOM and other requests](#sdk-csom-and-other-requests), and the repeat on a new connection.
- **Test tenant result**: answered for every page it was sent for. The REST form of the read (`GetLimitedWebPartManager(1)/WebParts` of the file, by path) answered for a page in the folder of 5,101 items.

### Home page display form

- **Where**: `FilePageSourceReader.ReadFileEnrichmentInputsAsync`.
- **When**: the web's `CanModernizeHomepage` read failed and the page is the home page.
- **Request**: CSOM on the page file: `ListItemAllFields.ContentType.DisplayFormTemplateName`.
- **Paging**: none.
- **Bound**: the page file path.
- **Above 5,000 items**: passes.
- **Requests**: 0 or 1 per web.
- **Retries**: as Web parts.
- **Test tenant result**: not sent by the assessment, because `CanModernizeHomepage` answered. The REST form of the read (`ListItemAllFields/ContentType` of the file, by path) answered for a page in the folder of 5,101 items.

### Publishing layout status

- **Where**: `ClassicContentReader.ReadFileEnrichmentAsync` (the private overload), through `PublishingLayoutReader.ReadAsync`.
- **When**: the page metadata names a publishing page layout and discovery did not already see that layout file. Discovery records the status of files under `/_catalogs/masterpage/`, so this request is often not needed.
- **Request**: CSOM on the root web of the site collection: the layout file's `CustomizedPageStatus` (`CsomFileLocator.GetFile`).
- **Paging**: none.
- **Bound**: the layout file path.
- **Above 5,000 items**: passes.
- **Requests**: at most 1 per distinct layout per site collection. The answers are shared and kept for up to 4,096 layouts.
- **Retries**: see [SDK, CSOM and other requests](#sdk-csom-and-other-requests).
- **Test tenant result**: not measured. The test site collection has no publishing pages.

## Posts list items

Blog posts are read as list items, not as files. Not in home-page-only assessments.

### Posts lists read

- **Where**: `ListItemContentReader.ReadListsAsync` (`ClassicPages/Collection/List/ListItemContentReader.cs`), called from `ClassicContentReader.ReadListItemQueriesAsync`.
- **Request**: the web context with lists, then an SDK context clone and `Web.LoadAsync` of the lists with `Id, Title, TemplateType, DefaultDisplayFormUrl, ContentTypes(StringId, DisplayFormUrl), RootFolder(ServerRelativeUrl)`. Lists with the Posts template are kept.
- **Paging**: none.
- **Bound**: the lists of the web (metadata only).
- **Above 5,000 items**: passes.
- **Requests**: per web, context creation plus 1.
- **Retries**: SDK defaults.
- **Test tenant result**: not measured.

### Posts items

- **Where**: `ListItemContentReader.ReadBatchAsync` and `LoadItemFieldsAsync` with `ListItemQueryBuilder.ForPosts`. The loop is in `ClassicContentCollectionModule.CollectWebAsync`.
- **Request**: per batch, a context creation without extra properties (`ClassicContentReader.OpenLightweightAsync`), an SDK context clone, `Lists.GetByIdAsync(<list id>)` with `Id, Title, TemplateType, BaseType, RootFolder`, and SDK `LoadListDataAsStreamAsync` (`RenderListDataAsStream`). The CAML is `<View Scope='RecursiveAll'>`, with `ViewFields` `ID, ContentTypeId, Title, Modified, Created` (plus `Editor` unless user information is skipped), no `Where`, `<OrderBy Override='TRUE'><FieldRef Name='ID' Ascending='FALSE' /></OrderBy>` and `<RowLimit Paged='TRUE'>1000</RowLimit>`.
- **Paging**: `RenderListDataAsStream` paging. The `NextHref` of a batch (without its leading `?`) is the `Paging` value of the next one. A repeated value stops the collection with an integrity error.
- **Bound**: nothing but the order by item ID. There is no filter.
- **Above 5,000 items**: passes: no filter, ordered by item ID, 1,000 rows per page.
- **Requests**: per Posts list, `max(1, ceil(N / 1000))` batches, each with context creation plus 2 requests.
- **Retries**: SDK defaults. A failed batch is recorded and ends that list.
- **Test tenant result**: the test site collection has no Posts list. The same request, with the same view, read a custom list of 5,100 items and a library of 5,129 items in 6 requests each (3.5 s and 6.6 s; about 16 MB and 23 MB).

## Before and after the webs

### Client tag request

- **Where**: `ScannerBase.SendRequestWithClientTagAsync` (`Scanners/ScannerBase.cs`), called from `ClassicScanner.PreScanningAsync`, and from `InfoPathScanner` in its mode.
- **When**: once per assessment, before the webs are assessed.
- **Request**: CSOM with the client tag `SPDev:M365Scanner`: the web's `Id`.
- **Paging**: none.
- **Bound**: the web object.
- **Above 5,000 items**: passes.
- **Requests**: 1 per assessment.
- **Retries**: see [SDK, CSOM and other requests](#sdk-csom-and-other-requests).
- **Known failures**: with pages selected, a failure is recorded on the web (stage `PreScanClientTag`) and the assessment goes on.
- **Test tenant result**: answered.

### Publishing layouts after the assessment

- **Where**: `ClassicScanner.EnrichPublishingLayoutsAsync`, called from `ClassicScanner.PostScanningAsync`, with `PublishingLayoutStatusReader.EnrichSiteAsync` (`ClassicPages/Compatibility/Legacy/PublishingLayoutStatusReader.cs`).
- **When**: pages selected, after every web was assessed, for each site collection with publishing pages. A layout whose status a discovery row holds is not requested. The others are requested: in home-page-only assessments, or when discovery did not reach the master page gallery.
- **Request**: a context creation for the site collection, made at the first layout that needs it, then CSOM on its root web: the layout file's `CustomizedPageStatus` (`GetFileByServerRelativeUrl`).
- **Paging**: none.
- **Bound**: the layout file path.
- **Above 5,000 items**: passes.
- **Requests**: 0 when discovery saw every layout. Otherwise, per site collection, context creation plus 1 per distinct layout.
- **Retries**: see [SDK, CSOM and other requests](#sdk-csom-and-other-requests).
- **Known failures**: a failure is recorded on the page and logged. A site collection that fails does not stop the others.
- **Test tenant result**: not measured. The test site collection has no publishing pages.

## Other Classic components

`--classicinclude Lists`, `InfoPath` and `Extensibility`, or no `--classicinclude` (all components), add these requests per web. The start drops `Workflow` (retired, see [Workflow (retired)](#workflow-retired)) and `AzureACS` and `SharePointAddIns` (`--mode AddInsACS` assesses those) from a Classic assessment and prints that it skips them when `--classicinclude` named them (`StartCommandHandler.HandleStartAsync`, `src/PnP.Scanning/PnP.Scanning.Process/Commands/Handlers/`). `properties.csv` names the components that ran. With pages, `ClassicContentReader.ReadClassicComponentsAsync` runs them after the page collection of the web. Without pages, `ClassicScanner.ExecuteAsync` runs them after a context creation that loads the web's `ServerRelativeUrl`. Both call `ClassicScanner.ExecuteOtherComponentsAsync`. The components see the lists that are not hidden, not under `_catalogs` and not the microfeed list (`ScannerBase.CleanLoadedLists`).

`--mode InfoPath` runs the InfoPath component through `InfoPathScanner`. There, the context creation loads the lists itself, with fewer properties and no fields. Then the component sends the request below.

### Shared lists read

- **Where**: `ClassicAssessmentMetadata.LoadAsync` (`Scanners/Classic/ClassicAssessmentMetadata.cs`), with `ClassicScanner.AssessmentContextOptions`.
- **When**: when other Classic components are selected, with or without pages.
- **Request**: one SDK batch. It loads the root web content types (`StringId, Name`), the web's `LastItemUserModifiedDate`, and all lists with `Title, Hidden, IsCatalog, DefaultViewUrl, TemplateType, TemplateFeatureId, ListExperience, ItemCount, LastItemUserModifiedDate, DocumentTemplate, BaseType, DefaultDisplayFormUrl, RootFolder(ServerRelativeUrl, UniqueId), ContentTypes(Id, StringId, DocumentTemplateUrl, DisplayFormUrl), Fields(InternalName, FieldTypeKind, TypeAsString, Title), UserCustomActions`. With pages, it also loads the site and web features. With extensibility, it also loads the site and web custom actions and the web's `AlternateCssUrl`, `CustomMasterUrl` and `MasterUrl`.
- **Paging**: none. `SharePointListMetadataSnapshot.TryCreate` rejects a response with continuation markers. In 1.17.1 discovery does not use this snapshot.
- **Bound**: the lists of the web (metadata; `ItemCount` is a list property).
- **Above 5,000 items**: passes. The size of the answer grows with the number of lists and of their fields, not with their items.
- **Requests**: per web, context creation plus 1.
- **Retries**: SDK defaults. The whole load is repeated up to twice when the response body ends early (`ClassicAssessmentInitialization.RetryAsync`).
- **Test tenant result**: answered. The assessment with every Classic component read both webs to the end. The REST form (`_api/web/lists` with the same list properties, and `RootFolder`, `ContentTypes`, `Fields` and `UserCustomActions` expanded) answered for 19 lists in one request: 0.7 s, 271,654 bytes. That is about 14 KB a list, most of it the fields; the all-lists read of discovery, without fields, was 12,362 bytes for the same lists. A web of a few hundred lists with many fields answers with several MB in this one request.

### Workflow (retired)

The Workflow 2013 assessment is retired (`Services/AssessmentAvailability.cs`). The start refuses `--mode Workflow`, leaves `Workflow` out of the default Classic components, and drops it from `--classicinclude` with the message "The Workflow 2013 assessment has been retired and is no longer available. Skipping it." `WorkflowScanComponent` and `WorkflowScanner` stay in the code so that assessments made before can still be reported on; they send no request.

- **Test tenant result**: an assessment with `--classicinclude Pages Lists InfoPath Workflow Extensibility` printed that message; `properties.csv` named no `Workflow`, and `workflows.csv` held no row.

### InfoPath Item folder

- **Where**: `InfoPathScanComponent.ExecuteAsync` (`Scanners/InfoPath/InfoPathScanComponent.cs`).
- **When**: for each custom list (template 100). Form libraries, libraries whose document template is an `.xsn` file and libraries with a form content type (`0x010101`) are found from the list metadata, without a request.
- **Request**: SDK `IWeb.GetFolderByServerRelativeUrlAsync("<list root>/Item", Properties)`: the property bag of the list's `Item` folder, where SharePoint keeps the InfoPath form settings (`_ipfs_infopathenabled`, `_ipfs_solutionName`).
- **Paging**: none.
- **Bound**: the folder path.
- **Above 5,000 items**: passes.
- **Requests**: 1 per custom list.
- **Retries**: SDK defaults.
- **Known failures**: HTTP 404 with `-2130575338` or `-2147024894` (no such folder) is ignored. Any other error is thrown.
- **Test tenant result**: answered. The REST form (`GetFolderByServerRelativePath` of `<list root>/Item` with `Properties` expanded) answered for a custom list of 5,100 items with its property bag, in 0.3 s: reading one folder by its path is not a list query. The assessment wrote no InfoPath row, because no list of the site collection uses InfoPath.

### List default view render type

- **Where**: `ListScanComponent.ExecuteAsync` (`Scanners/Classic/ListScanComponent.cs`).
- **When**: for each list whose template can show in the modern experience (`IsClassicByDesign` is false): announcements, links, contacts, issue tracking, custom and datasheet lists, promoted links, document, picture, wiki page, asset, pages and form libraries, and the content center lists. Other lists are recorded as `ListTypeNoSupportForModernMode` without a request.
- **Request**: SDK `IWeb.GetFileByServerRelativeUrlAsync(<DefaultViewUrl>, PageRenderType)`: SharePoint says how the default view page of the list renders, and why not in modern.
- **Paging**: none.
- **Bound**: the file path of the view page. SharePoint works out `PageRenderType` from the page and its list.
- **Above 5,000 items**: passes.
- **Requests**: 1 per such list.
- **Retries**: SDK defaults.
- **Known failures**: HTTP 404 with `-2130575338` or `-2147024894` is ignored, and the render type stays `Undefined`. Any other error is thrown.
- **Test tenant result**: answered. The REST form (`GetFileByServerRelativePath` of the default view page, `$select=PageRenderType`) answered 100 (`Modern`) for a library of 5,129 items, a library root of 5,101 items and a custom list of 5,100 items, in 0.3 to 0.4 s each. In the assessment, the component counted 11 lists that render modern on the two webs and stored none: `classiclists.csv` holds only the lists that do not render modern.

### User custom actions and extensibility

No request of their own. `UserCustomActionScanComponent` reads the custom actions that the shared lists read loaded: those of each list, and those of the site and the web when extensibility is selected. `ExtensibilityScanComponent` reads the web's `MasterUrl`, `CustomMasterUrl` and `AlternateCssUrl` from the same read, and the custom actions already stored.

- **Test tenant result**: no rows. The test site collection has no custom action, custom master page or alternate CSS.

## Usage (audit log)

- **Where**: `ClassicPageAuditCollector.CollectAsync` and `CollectChunkAsync` (`ClassicPages/Collection/Audit/ClassicPageAuditCollector.cs`), with `ClassicPageAuditClient.SendWithRetryAsync`. Started by `ClassicContentCollectionModule.CollectAsync` once the scope is fixed. Version 1.17.1 sent the same queries for an assessment without pages too, from `ClassicScanner.PostScanningAsync` through `StorageManager.CollectAndStoreAuditLogUsageAsync`, after every web was read; that path skipped them only for `--skipusageinformation`. Since Package 2 it sends them only when pages are assessed (`ClassicOptions.CollectsUsageInformation`).
- **Request**: Microsoft Graph, not SharePoint. Per 2-day window: `POST /v1.0/security/auditLog/queries` (SharePoint records; `ClassicPageViewed`, `ClassicPageCreated`, `ClassicPageEdited`; site filters when the sites were listed), then `GET /v1.0/security/auditLog/queries/<query id>` every 60 s until it succeeds (at most 90 minutes), then `GET /v1.0/security/auditLog/queries/<query id>/records?$top=5000`.
- **Paging**: follows `@odata.nextLink`.
- **Bound**: the time window.
- **Above 5,000 items**: not applicable. No SharePoint list is read.
- **Requests**: per window, 1 + the polls + `max(1, ceil(records / 5000))`. Up to 7 windows run at once.
- **Retries**: HTTP 429 up to 10 times (`Retry-After`, or 60 s). HTTP 503 and 504 up to 3 times (5, 15 and 30 s). Other errors are not retried.
- **Known failures**: skipped with `--skipusageinformation`, without pages (since Package 2) and in sovereign clouds.
- **Test tenant result**: answered. The query of a 14-day window succeeded. Without pages: 7 queries of 2 days each, sent after both webs were read (7 s), checked every 60 s, and each succeeded at the third check, 182 to 183 s after it was sent; `classicpageauditusage.csv` holds one row for the site collection, with no usage.

## Not profiled yet

The other assessment modes send their own SharePoint requests. They are not in this inventory yet.

- `Scanners/AddInsACS` (`--mode AddInsACS`)
- `Scanners/Alerts` (`--mode Alerts`)

`Scanners/Syntex` is not reachable: `Syntex` is commented out of the `Mode` enum (`Services/Enums/Mode.cs`).
