# discovery.csv file details

## Summary

This csv file contains the physical ASPX inventory and acquisition evidence collected within the requested page scope. The existing assessment ScanId, database and report lifecycle own every row. A normal classic pages assessment uses the full physical inventory scope. With `--homepageonly`, discovery resolves only each web's configured welcome page so the scan remains a fast home-page assessment.

`Url` identifies each physical page, while `FileName` provides its leaf name directly. Final page classification belongs to [classicpages.csv](csv-classicpages.md); discovery rows retain the physical identity, acquisition coverage and assessment disposition needed to explain which files did or did not produce classic-page results.

`Page` rows represent physical ASPX files. `Scope` rows represent tenant, site, web, list, folder and API surfaces. `Reference` rows record Forms, Views and welcome-page references. `Pagination` rows record sanitized request-chain evidence. `Gap` rows retain acquisition gaps that are not owned by one scope. After post-scan processing, the `Summary` row records the scan-wide coverage verdict.

> [!NOTE]
> A finished assessment can contain `Denied`, `Failed`, `Partial` or `Unknown` coverage rows. These rows identify parts of the requested scope with incomplete inspection. Discovered pages remain as Page rows when their assessment fails. `discovery.csv` records discovery and assessment gaps through Scope and Gap rows together with the `ErrorStage`, `ErrorCodes` and `ErrorDetail` columns. The Summary evidence records `pageScope=HomePageOnly` for a scoped home-page scan and `pageScope=FullInventory` otherwise.

## Summary coverage verdicts

The `Summary` row stores the scan-wide coverage verdict in `DiscoveryStatus`. Verdict evaluation follows the order shown below, so uncertainty and incomplete coverage take precedence over successful scope classifications.

Verdict | Condition
--------|----------
`Unknown` | No Scope rows were recorded, `assessment:site-selection` is absent or unrecognized, a coverage row that is a gap remains `Pending` or `Unknown`, or an acquisition gap prevents the scanner from establishing the observed denominator or identity. Which coverage rows are gaps is described in [Gaps, locations and informational codes](#gaps-locations-and-informational-codes).
`Incomplete` | A coverage row that is a gap is `Denied`, `Failed`, `Partial` or `Cancelled`, a `Reference` row or a `Pagination` row is `Denied` or `Failed`, or an expected child scope was not observed.
`CompleteDeclaredSubset` | All recorded coverage succeeded and the assessment used an explicit site selection or `HomePageOnly` page selection.
`CompleteTenantVerified` | All recorded coverage succeeded and `assessment:site-selection` records a completed `Tenant` enumeration.

## Gaps, locations and informational codes

One rule decides which coverage rows (`Scope` and `Gap`) are gaps, that is, locations whose files may be missing from the report. The `report` warning, the Summary verdict and its `incompleteScopeCount`, and the Issues column of `status` and `list` all use it, so they agree.

- A row is a gap when its `DiscoveryStatus` is not `Complete`, `Empty`, `PolicyExcluded` or `Recovered`.
- The lookup of the identity of a web's root folder (`ObservationMethod` `FolderIdentityMetadataLookup`), and the `Gap` row whose only code is `folder_identity_unavailable`, read metadata only. The files of that folder are listed by requests of their own, so such a row is no gap even when it is `Failed` or `Unknown`. It keeps its status, and its codes are informational. The lookup asks for the folder by the decoded path of the web's address, so a web whose address holds a space (`%20`) or a letter outside ASCII (for example `%C3%A9`) has its root folder's identity known like any other web; assessments collected by version 1.17.1 or earlier hold `folder_identity_unavailable` for such webs.
- A failed first file listing that the second listing of the same folder completed, and a request that SharePoint refuses on every site collection, are no gap either, see [Listing under throttling](#listing-under-throttling).
- The gaps are counted by location: the folder (or other scope) a row stands for. A request (`Surface` row) counts as the scope it was sent for, and a folder reached by two routes, from the root folder of its web and from its list, is one location, because both scopes have the same address. The `report` warning also says how many site collections and lists these locations belong to.

The Summary row keeps the codes behind its verdict in `ErrorCodes`: the codes of the gaps and of the `Reference` and `Pagination` rows that were refused, together with every code that makes the verdict `Unknown` or `Incomplete` by itself. Its `EvidenceJson` holds:

Field | Meaning
------|--------
`incompleteScopeCount` | The number of locations with a gap, the number the `report` warning prints.
`incompleteListCount` | The number of lists those locations belong to, written when there is a location.
`incompleteSiteCollectionCount` | The number of site collections those locations belong to, written when there is a location.
`informationalCodes` | Every other code of the assessment's rows, written when there is one: the codes of pages (for example `list_item_absent` or `system_page_template`), of lookups of metadata only, and of rows that are no gap (for example `surface_recovered`). They describe the inventory; they do not change the verdict.

A page that has no list item (`list_association_absent` or `list_item_absent`) has no item metadata to read. The Issues column counts its read as incomplete only when its web parts could not be read. A page with a web part whose properties SharePoint cannot read (`web_part_properties_unreadable`) is not counted: its other web parts were read, and no new run can read that one. A page inside a list whose list association was not observed (`list_association_unknown`), or that names a list the web does not hold (`owning_list_unresolved`), is still counted.

## Listing under throttling

Collection lists the files and folders of each web with its own requests. When SharePoint throttles one of them (HTTP 429 or 503), the request waits for the time SharePoint directs, up to 10 minutes per wait, and is then sent again, for up to five attempts. Every other listing request to the same SharePoint host holds for the same time. The hold also applies when SharePoint throttles another request of the assessment, such as a file download. The log records each wait in a line that starts with `[Throttling]`.

A listing request that is still throttled at its last attempt, or that SharePoint directs to wait longer than 10 minutes, is given up. Its `Pagination` row has `DiscoveryStatus` `Failed` and one of the codes below, and the scope it belongs to is `Failed`, so the inventory holds only the files that other requests returned for that location.

Code | Meaning
-----|--------
`json_throttle_attempts_exhausted` | SharePoint throttled every attempt.
`json_throttle_delay_exceeds_budget` | SharePoint directed a wait longer than the request honors, or a wait the request cannot read.

A listing request that ends by a timeout (its 20-second budget ran out before its answer was read, code `json_response_timeout`) or by a gateway timeout (HTTP 504) is sent again, up to three times within its five attempts. It waits one second after its first attempt and twice as long after each later one, or the time SharePoint directs in `Retry-After` after a gateway timeout, up to one minute, and each new attempt has a full budget of its own. These waits hold no other request: a timeout belongs to the request, not to the host. The log records each new attempt in a line that starts with `[Retry]`. A request that still ends this way keeps the code of its last attempt.

Each request given up this way counts as an incomplete read in the Issues column of `status` and `list`. The `report` command prints how many locations stayed incompletely listed and how many listing requests throttling stopped, as long as at least one location is counted. A new assessment lists those locations again.

The count holds the locations of the `Scope` and `Gap` rows that are gaps, see [Gaps, locations and informational codes](#gaps-locations-and-informational-codes). Besides the lookups of metadata only, two kinds of rows are left out because no file is missing behind them:

- A file listing that failed while the second, reduced listing of the same folder finished. The second listing is the `Surface` row with `ObservationMethod` `PhysicalFolderFilesAuthorityFallback` and the same `ParentScopeKey`. It returns every file of the folder. Newer assessments write such a listing as `Recovered`, see [Listings the second listing recovered](#listings-the-second-listing-recovered); this rule matters for assessments collected by version 1.17.1 or earlier.
- A request that SharePoint refuses on every site collection, together with the scope that failed only because of it. The `EvidenceJson` of such a row names the rule in `applicabilityRuleId`. Assessments collected by version 1.17.1 or earlier hold such rows for the forms of the User Information List.

`incompleteScopeCount` in the Summary evidence and the Summary verdict follow the same rule, so `incompleteScopeCount` is the number of locations the `report` command prints. A Summary written by version 1.17.1 or earlier counted rows, not locations, and counted these rows too.

## Requests not sent

Some requests are known in advance to fail or to lose data, so discovery does not send them or sends a narrower one:

- The forms of the User Information List (list template 112, root folder `_catalogs/users`) are not requested, because SharePoint refuses that request on every site collection. Their scope is one `Scope` row with `DiscoveryStatus` `PolicyExcluded`, and its `EvidenceJson` names the rule: `exclusionRuleId` `sharepoint-user-information-list-forms`, `exclusionRuleVersion` `v2` and `exclusionReasonCode` `user_information_list_forms_not_requested`. Nothing is missing behind this row; the files of the list's `Forms` folder are still listed.
- The files of a folder that belongs to no list, such as the root folder of a web or a content type folder under `_cts`, have no list item. Their first listing asks for each file and its property bag, without the list item, so `SetupPath` is kept. This applies only when the lists of the web were read completely; otherwise the folder is listed as a library folder.

## Listings the second listing recovered

When the first listing of a folder's files fails, is denied, is cut short (`Partial`, for example after its last timeout) or ends without a known result (`Unknown`, for example when its paging token repeats), discovery lists the folder again with a reduced request that asks only for each file's identity, name, URL, customization status and size. A first listing that found a file without a real identity is not repeated: that file is a gap of its own (`file_unique_id_missing_or_invalid`). When that second listing completes, the first listing's `Surface` row and its refused `Pagination` rows have `DiscoveryStatus` `Recovered`: the files of the folder were read, so nothing is missing behind them, and no warning, count or verdict treats them as a gap. The `Surface` row keeps the reason: `ErrorCodes` holds `surface_recovered`, its `Pagination` rows keep the code of the refused request, and its `EvidenceJson` names the row of the second listing in `recoveredByRecordKey`. A first listing that completed never becomes `Recovered`; when the second listing does not complete, both listings keep their status and are counted. A `Gap` row the first listing left, such as `pagination_token_loop_or_loss`, is `Recovered` with it.

The second listing does not read the property bag, so it cannot read the setup path. A file found by the second listing alone that SharePoint serves from a template (`CustomizedPageStatus` `Uncustomized` or `Customized`, or a status that is not known) has an empty `SetupPath` and the code `setup_path_not_read` in `ErrorCodes`; in [aspx.csv](csv-aspx.md) the code is in `FileErrorCodes`. A file with `CustomizedPageStatus` `None` was never served from a template, so its empty `SetupPath` is known and carries no code. Until the setup path is read, the page type of such a file is decided as for a file without one.

## Lists above the list view threshold

SharePoint refuses a listing of a folder, or of a list's root folder, that holds more than 5,000 items, however the listing is paged or sorted. This is the list view threshold, with the code `-2147024860, Microsoft.SharePoint.SPQueryThrottledException`. When it refuses a listing of a folder that belongs to a list, discovery reads that list once by ranges of item IDs instead, which the threshold does not refuse:

- The highest item ID of the list, in one request ordered by ID that asks for one item. SharePoint offers a next page after that item whenever the list holds more; the read does not follow it.
- For each range of 5,000 item IDs: in a library, its pages (`File_x0020_Type eq 'aspx'`, with each file's customization status and size) and its folders (`FSObjType eq 1`); in another list, every item of the range, from which the pages and folders are taken.
- For each page served from a template, or whose customization status is not known, its property bag, for its `SetupPath`.

Every folder of the list then takes its files and subfolders from that read: the large folders, the root and the folders below them. No further listing of the list's folders is sent. The `Forms` folder of a library holds no list items and is still listed. A first listing of a list's folder that ends without a known result (`Unknown`, for example when its paging token repeats or is lost) is read again the same way, instead of by the second listing: the ranges do not depend on a paging token.

The refused listing and its refused `Pagination` rows are `Recovered`, as described above. `recoveredByRecordKey` names the `Surface` row of the folder's files (`ObservationMethod` `ListItemRangesFilesAuthority`) or subfolders (`ListItemRangesFoldersAuthority`) taken from that read. The requests of the read itself are `Surface` rows with `ObservationMethod` `ListItemRangesAuthority`. Files of a list's folder that are not list items, such as a list's views and forms, are not in that read; the list's views and forms requests read them.

The read sends at most 1,000 requests for one list, which covers about 2,500,000 item IDs of a library. A range that SharePoint answers in more than one page is read to its last page, and every page counts toward the 1,000 as it is sent. A list that needs more is read up to that point. The read and the folders that took their contents from it are then `Partial`, with the gap code `item_ranges_request_limit`, and they count as incomplete locations. The log records each such read in a line that starts with `[Discovery]`.

## The log of each fallback

When a read of discovery does not end as it was first sent, the assessment tries another way. The log of the assessment (`log_<assessment id>.txt` in the sub folder of the assessment, see [the status of an assessment](../using-the-assessment-tool/assess-operations.md#im-scanning-a-huge-number-of-site-collections-and-the-assessment-seems-to-be-stuck-what-should-i-do)) records each such fallback in one line that says what was tried and how it ended:

Line starts with | Written when
-----------------|-------------
`[Throttling]` | SharePoint throttled a listing request: the request waits, or is given up after its last attempt (see [Listing under throttling](#listing-under-throttling)).
`[Retry]` | A timeout or a gateway timeout ended a listing request, which is sent again.
`[Discovery] lists of` | The read of a web's lists with their content types did not complete, so the lists were read again without them. The line gives how each read ended and how many lists the second one returned.
`[Discovery] folder` | The first listing of a folder's files did not complete, so the folder was listed again without the list item fields and properties (see [Listings the second listing recovered](#listings-the-second-listing-recovered)). The line gives how each listing ended.
`[Discovery] list` | A list was read by item ID ranges (see [Lists above the list view threshold](#lists-above-the-list-view-threshold)). The line names the listing that led to it, refused by the list view threshold or ended without a known result, and gives the pages, folders and requests of the read and how it ended.
`[WebParts]` | SharePoint refused the read of a page's web parts with their properties, so each web part was read on its own. The line names the page and the web parts read without their properties; the page is assessed with the others.

## Columns

The following columns are included:

Column|Description
------|-----------
RecordKey | Stable key for the page or discovery scope within the assessment.
RowType | `Page`, `Scope`, `Reference`, `Pagination`, `Gap` or `Summary`.
ScopeType | Type of scope or object represented by the row, such as `Tenant`, `SiteCollection`, `PageSelection`, `Web`, `List`, `Folder`, `Surface` or `File`.
ParentScopeKey | Record key of the parent discovery scope.
Url | Server-relative page URL for a Page row. For a Scope row this is the inspected scope or endpoint.
SiteCollectionId | Id of the owning site collection when it could be resolved.
WebId | Id of the owning web when it could be resolved.
ListId | Id of the owning list or library when the row is list-backed.
FolderUniqueId | Unique id of the owning or inspected folder when available.
FileUniqueId | Unique id of the discovered file for Page rows when available.
ListItemId | List item id of the discovered file when the page is list-backed.
FileName | File name of the discovered page.
CustomizedPageStatus | SharePoint page-file customization status: `Uncustomized` (ghosted), `Customized` (unghosted), or `None` (no customization classification). Empty when unavailable or on non-Page rows. Unrecognized values produce `PageCustomizationMetadata` errors rather than an inferred status. Repeated observations retain known values when a later read omits the status.
SetupPath | The file's `vti_setuppath`: the on-disk template a ghosted file was provisioned from. Empty means the file is unghosted, so it is user authored or user uploaded, unless `ErrorCodes` holds `setup_path_not_read`: then the setup path was not read, see [Listings the second listing recovered](#listings-the-second-listing-recovered).
HomePage | True or False when the web's welcome page could be resolved and compared with this page. Empty means the home-page state is unknown.
LibraryHidden | True when the owning library is hidden, False when it is visible, or empty when this could not be determined.
ObservationMethod | API surface or adapter that observed the page or scope.
DiscoveryStatus | Page existence, scope completion, reference disposition, pagination completion, gap state or the final scan-wide coverage verdict, depending on `RowType`. The Summary values and their conditions are defined in Summary coverage verdicts. `Recovered` marks a first file listing, and its refused pages, that the second listing of the same folder completed; it counts as success, as `Complete`, `Empty` and `PolicyExcluded` do. A `Pagination` row is `Complete` for the last page of a listing and `Continued` for a page that SharePoint answered with another page to follow; assessments collected by version 1.17.1 or earlier wrote `Pending` for such a page.
AssessmentStatus | Page enrichment result: `Complete`, `NotSelected`, `NotApplicable` or `Failed`. Empty for Scope rows. A home-page-only run discovers only the selected welcome pages rather than emitting every other page as `NotSelected`. A file whose list item could not be read is still assessed from the file alone, with the inapplicable item-dependent operations recorded in `ErrorCodes`: `list_association_absent` when the file belongs to no list, which is the normal state of a web-root file; `list_item_absent` for a confirmed absence of any backing item; `owning_list_unresolved` when the file names an owning list that was not matched in the web; `list_association_unknown` when the file lies inside a loaded list, so it is list-backed, but no observation of it reported a list association — the identity is unknown rather than absent; and `system_page_template` when `SetupPath` proves the file ghosts from the stock list view or list form template and therefore carries no page content of its own. The first two are confirmed structural absences and do not make the page a failure. The next two are read gaps and leave the assessment `Failed`, because the item metadata may exist and was simply unreachable. `registered_list_view_or_form` marks a file without a backing item that is a registered list view or list form: its web parts are left unread and it is `NotApplicable`. `web_part_properties_unreadable` (stage `WebPartProperties`) marks a page with a web part whose properties SharePoint could not read, for example the list view web part of a list that no longer exists: the page and its other web parts are assessed, the web part is kept without its properties, `ErrorDetail` names it and what SharePoint said, and the page is not a failure.
ExpectedChildCount | Number of child scopes or objects expected when the source can provide a reliable count.
ObservedChildCount | Number of child scopes or objects that were observed.
ErrorStage | Discovery or assessment stage that produced an error or coverage gap.
ErrorCodes | One or more error or coverage-gap codes.
ErrorDetail | Details associated with `ErrorCodes`.
EvidenceJson | Structured surface, reference, pagination or summary evidence. Continuation values are represented by hashes rather than raw tokens. The fields of the Summary evidence are described in [Gaps, locations and informational codes](#gaps-locations-and-informational-codes).
ObservedAtUtc | UTC timestamp at which the page or scope was recorded.
ScanId | Id of the assessment.
SiteUrl | Fully qualified site collection URL associated with the row.
WebUrl | Relative URL of the web associated with the row.
