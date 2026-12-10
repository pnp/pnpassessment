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
