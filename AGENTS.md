# Contributing

Follow the [EF Core migration tips](docs/contributing/readme.md#ef-core-migration-tips) when changing database models or migrations.

## Scalability checkpoint (time, memory, and disk)

Changes to collection, snapshotting, analysis, materialization, storage, or CSV export must be checked against **all three** dimensions for large tenants (10,000+ site collections, 100,000+ files/pages, multi-MB ASPX payloads):

- **Time:** Avoid `O(N²)` loops, N+1 SQLite/HTTP round-trips, and repeated whole-snapshot revalidation per observation.
- **Memory (keep bounded to `O(threads × 1 Web)`, never `O(tenant)`):**
  - Do not materialize whole-tenant lists/dictionaries (`Files`, `Pages`, `WebParts`, `Discovery`, `AnalysisResults`, `AnalysisReportRows`, `ManifestJson`) in RAM or serialize an entire assessment into a single JSON string or `JsonDocument`.
  - Do not retain unbounded per-observation/per-file caches or locks (`ConcurrentDictionary`, `SemaphoreSlim`, layout caches) across sites; evict after use, scope to a site/web, or query SQLite by indexed key.
  - Serialize payloads directly to UTF-8 bytes/streams instead of multi-copy `string` → `JsonDocument.Parse` → `GetRawText()` → `byte[]` chains.
  - Stream reads (`AsAsyncEnumerable()`), batch EF Core writes with `ChangeTracker.Clear()`, and compute rollups with SQL `GROUP BY` or per-web/per-site streaming instead of full-table `.ToListAsync()`.
- **Disk (avoid storage amplification in `assessment.db` and CSV exports):**
  - Persist large raw artifacts (e.g., ASPX source bytes) **at most once** in `SourceObservations` (compressed). Never duplicate raw bytes into `FileInventory`, `AnalysisResults`, `AnalysisReportRows`, `SPFiles`, or exported CSVs.
  - Avoid monolithic `ManifestJson`/`MemberIdsJson` or single-row whole-tenant report blobs, and avoid duplicating identical field maps inside observation payloads.
  - For changes touching pipeline serialization, storage, or reporting, estimate peak RAM and disk for a 10k-site / 500k-file tenant and add regression tests covering bounded memory/storage invariants.

## Customer signal checkpoint

Changes to discovery, collection, counting or reporting must keep what the customer reads true and quiet:

1. **Classify by what the customer loses, once, when the row is written.** Four classes: Expected (SharePoint always refuses, nothing is missing), Recovered (another read returned the content), Gap (content may be missing) and Blocked (access denied). Only Gap and Blocked may be warned about, counted, or change a verdict.
2. **One classifier feeds every surface.** The `report` warning, the `list` and `status` Issues column and the Summary verdict must agree.
3. **Count things a person can find.** Count folders, lists and site collections, not evidence rows. Every printed number must be reproducible with one stated filter on a CSV.
4. **Do not create failures you can predict.** Do not send a request that a rule already expects to fail. Do not record a recovered attempt as `Failed`.
5. **Retry what is transient; change strategy for what is deterministic.** Throttling, timeouts, 504 and transport errors retry through the shared retry loop. Threshold errors get a different query. Every Gap records whether a re-run can help.
6. **One meaning per status word, in SharePoint terms.** `Pending` means work not done, everywhere. Messages name the object, the cause, the effect on the report and the action, not internal names such as `surface_failed`.
7. **Outcomes for customers, evidence for engineers.** Request-level detail stays in evidence columns and logs, not in the numbers the customer reads.
8. **Prove it with a quiet-tenant test.** A fixture that holds only expected conditions must give no warning, a dash in Issues and a complete verdict.

## SharePoint request checkpoint

Every new or changed SharePoint request (REST, CSOM or PnP Core SDK) must hold up on a list or library with more than 5,000 items. The requests the tool sends today, and which of them do not, are listed in [SharePoint requests](docs/contributing/sharepoint-requests.md).

- **The list view threshold is decided from the item count of the list or current folder, before the query runs.** `$top`, smaller pages and `$skip` do not avoid it. Above 5,000 items, a query passes only when its filter or sort uses an index (the item ID, or folder path plus file name) and it pages with a row limit.
- **Do not sort or skip on unindexed columns** (such as `$orderby=Name` or `$skip`) on a collection that can exceed 5,000 items. To read a large library, page by ID ranges and filter inside each range.
- **A narrower `$select` does not prevent server-side serialization failures.** SharePoint still serializes object identities. If a request always fails for a class of objects, do not send it: skip it under a named, versioned rule.
- **Expand list item fields only for files that belong to a list.** Files in content type folders, list forms and other folders outside a list have no list item, and the expand fails the whole page.
- **Use the shared retry loop.** Throttling, timeouts and 504 responses retry through the client's throttle policy and its back-off. Do not add separate retry loops or hard-coded waits.
- **Profile before merging.** For each changed request, record its entry in [SharePoint requests](docs/contributing/sharepoint-requests.md): index path, the most rows SharePoint must read for one request, and requests per web and per library. Run it against the test tenant's large-list fixtures.
