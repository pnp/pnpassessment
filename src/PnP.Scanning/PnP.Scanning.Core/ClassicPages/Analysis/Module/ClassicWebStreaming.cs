#nullable enable
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Audit;
using PnP.Scanning.Core.ClassicPages.Contracts.List;
using PnP.Scanning.Core.ClassicPages.Contracts.Module;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Site;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.ClassicPages.Analysis.Module;

/// <summary>Detached single-Web evidence loaded on demand so validation, analysis, and publication stay O(1 Web) in RAM.</summary>
internal sealed record ClassicWebContext(
    string WebKey,
    WebFacts Web,
    WebFileInventory? Inventory,
    Dictionary<string, DiscoveryEvidence> FileCandidates,
    List<DiscoveryEvidence> Evidence,
    Dictionary<(Guid Site, Guid File), PhysicalFileFacts> Files,
    WebListItemQueries ItemQueries,
    List<ListItemBatch> ItemBatches,
    ClassicComponentSource? Components);

/// <summary>Lightweight single-Web metadata for FileEnrichment and ListItems analysis without touching AspxSource or Components.</summary>
internal sealed record ClassicWebLite(
    string WebKey,
    WebFacts Web,
    Dictionary<string, DiscoveryEvidence> FileCandidates);

/// <summary>Compact assessment-level metadata retained across per-Web streaming passes.</summary>
internal sealed record ClassicStreamingSummary(
    ClassicCollectionScope Scope,
    Dictionary<int, ClassicPageAuditChunkSource> AuditChunks,
    IReadOnlyList<Guid> AuditChunkObservationIds);

/// <summary>
/// Validates and loads Classic Pages snapshots one Web at a time using indexed SQLite identity/prefix lookups.
/// Preserves every integrity check of <see cref="ClassicContentIndex"/> while keeping memory bounded to O(1 Web).
/// </summary>
internal static class ClassicWebStreaming
{
    /// <summary>Adapter allowing the same O(1) validation/loading pipeline to read either a collection journal or a sealed snapshot.</summary>
    internal sealed class ObservationSource
    {
        private readonly Func<string, CancellationToken, Task<byte[]?>> tryReadIdentity;
        private readonly Func<string, CancellationToken, IAsyncEnumerable<byte[]?>> readPrefix;
        private readonly Func<CancellationToken, IAsyncEnumerable<ObservationHeader>> streamHeaders;

        private ObservationSource(
            Func<string, CancellationToken, Task<byte[]?>> tryReadIdentity,
            Func<string, CancellationToken, IAsyncEnumerable<byte[]?>> readPrefix,
            Func<CancellationToken, IAsyncEnumerable<ObservationHeader>> streamHeaders)
        {
            this.tryReadIdentity = tryReadIdentity;
            this.readPrefix = readPrefix;
            this.streamHeaders = streamHeaders;
        }

        internal static ObservationSource Create(
            Func<string, CancellationToken, Task<byte[]?>> tryReadIdentity,
            Func<string, CancellationToken, IAsyncEnumerable<byte[]?>> readPrefix,
            Func<CancellationToken, IAsyncEnumerable<ObservationHeader>> streamHeaders) =>
            new(tryReadIdentity, readPrefix, streamHeaders);

        internal static ObservationSource FromSnapshot(ISnapshotReader reader) => new(
            async (id, ct) => (await reader.TryReadByIdentityAsync(id, ct))?.Artifact.GetBytes(),
            (prefix, ct) => StreamSnapshotPrefix(reader, prefix, ct),
            ct => reader.StreamHeadersAsync(ct));

        internal Task<byte[]?> TryReadIdentityAsync(string identity, CancellationToken token) =>
            tryReadIdentity(identity, token);

        internal IAsyncEnumerable<byte[]?> ReadPrefixAsync(string prefix, CancellationToken token) =>
            readPrefix(prefix, token);

        internal IAsyncEnumerable<ObservationHeader> StreamHeadersAsync(CancellationToken token) =>
            streamHeaders(token);

        private static async IAsyncEnumerable<byte[]?> StreamSnapshotPrefix(
            ISnapshotReader reader,
            string prefix,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await foreach (SourceRecord item in reader.ReadByPrefixAsync(prefix, token))
                yield return item.Artifact.GetBytes();
        }
    }

    /// <summary>Validates fixed scope, headers, audit coverage, and every Web sequentially in O(1 Web) memory.</summary>
    internal static async Task<ClassicStreamingSummary> ValidateAsync(
        ObservationSource source,
        Guid? assessmentId,
        CancellationToken token)
    {
        byte[]? scopeBytes = await source.TryReadIdentityAsync("CollectionScope:assessment", token);
        if (scopeBytes == null)
            throw new SnapshotIntegrityException("Collection requires one fixed scope.");
        ClassicCollectionScope scope = CollectionJson.Read<ClassicCollectionScope>(scopeBytes);

        if (scope.AuditWindowEnd < scope.AuditWindowStart ||
            scope.SiteCollectionUrls.Distinct(StringComparer.OrdinalIgnoreCase).Count() !=
            scope.SiteCollectionUrls.Length ||
            scope.SiteCollections.Length != scope.SiteCollectionUrls.Length ||
            !scope.SiteCollectionUrls.ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(scope.SiteCollections.Select(site => site.SiteUrl)))
            throw new SnapshotIntegrityException("The fixed site-collection scope or audit window is invalid.");

        if (assessmentId is Guid expectedAssessment &&
            scope.Evidence.Concat(scope.SiteCollections.SelectMany(site => site.Evidence ?? []))
                .Any(row => row.ScanId != expectedAssessment))
            throw new SnapshotIntegrityException("Discovery evidence belongs to a different assessment.");

        Dictionary<string, (WebScope Scope, int Index)> expectedWebs = new(StringComparer.Ordinal);
        foreach (SiteCollectionScope site in scope.SiteCollections)
        {
            if (site.State.Status is "Pending" or "Running")
                throw new SnapshotIntegrityException("Web enumeration has not settled.");
            foreach (WebScope webScope in site.Webs)
            {
                string key = CollectionJson.WebKey(webScope.SiteCollectionUrl, webScope.WebUrl);
                if (!string.Equals(webScope.SiteCollectionUrl, site.SiteUrl, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(webScope.WebTemplate) ||
                    !expectedWebs.TryAdd(key, (webScope, expectedWebs.Count)))
                    throw new SnapshotIntegrityException(
                        "Web scopes have foreign owners, missing templates, or repeated identities.");
            }
        }

        // Metadata-only streaming pass verifies exact set membership without loading any BLOBs or retaining duplicate keys.
        const byte FlagWebFacts = 1;
        const byte FlagItemQueries = 2;
        const byte FlagInventory = 4;
        const byte FlagComponents = 8;
        int scopeCount = 0;
        byte[] seenFlags = new byte[expectedWebs.Count];
        int webFactsCount = 0;
        int itemQueriesCount = 0;
        int componentsCount = 0;
        List<Guid> auditChunkObservationIds = [];
        await foreach (ObservationHeader header in source.StreamHeadersAsync(token))
        {
            switch (header.Kind)
            {
                case "CollectionScope":
                    if (++scopeCount > 1)
                        throw new SnapshotIntegrityException("Collection requires one fixed scope.");
                    break;
                case "AuditChunk":
                    auditChunkObservationIds.Add(header.ObservationId);
                    break;
                case "WebFacts":
                {
                    string wfKey = StripKindPrefix(header.SourceIdentity, "WebFacts:");
                    if (!expectedWebs.TryGetValue(wfKey, out (WebScope Scope, int Index) target))
                        throw new SnapshotIntegrityException("Web facts differ from their fixed scope.");
                    if ((seenFlags[target.Index] & FlagWebFacts) != 0)
                        throw new SnapshotIntegrityException("Duplicate Web facts.");
                    seenFlags[target.Index] |= FlagWebFacts;
                    webFactsCount++;
                    break;
                }
                case "ListItemQueries":
                {
                    string lqKey = StripKindPrefix(header.SourceIdentity, "ListItemQueries:");
                    if (!expectedWebs.TryGetValue(lqKey, out (WebScope Scope, int Index) target))
                        throw new SnapshotIntegrityException("Selected-item query scope is incomplete.");
                    if ((seenFlags[target.Index] & FlagItemQueries) != 0)
                        throw new SnapshotIntegrityException("Invalid or repeated native list-query scope.");
                    seenFlags[target.Index] |= FlagItemQueries;
                    itemQueriesCount++;
                    break;
                }
                case "FileInventory":
                {
                    string fiKey = StripKindPrefix(header.SourceIdentity, "FileInventory:");
                    if (!expectedWebs.TryGetValue(fiKey, out (WebScope Scope, int Index) target))
                        throw new SnapshotIntegrityException("File inventory references an unobserved Web identity.");
                    if ((seenFlags[target.Index] & FlagInventory) != 0)
                        throw new SnapshotIntegrityException("Duplicate Web file inventory.");
                    seenFlags[target.Index] |= FlagInventory;
                    break;
                }
                case "ClassicComponents":
                {
                    string ccKey = StripKindPrefix(header.SourceIdentity, "ClassicComponents:");
                    if (!expectedWebs.TryGetValue(ccKey, out (WebScope Scope, int Index) target))
                        throw new SnapshotIntegrityException("Classic component evidence has incomplete or foreign Web scope.");
                    if ((seenFlags[target.Index] & FlagComponents) != 0)
                        throw new SnapshotIntegrityException("Duplicate Classic component scope.");
                    seenFlags[target.Index] |= FlagComponents;
                    componentsCount++;
                    break;
                }
                case "FileEnrichment":
                {
                    string feWebKey = ExtractWebKeyFromCompound(StripKindPrefix(header.SourceIdentity, "FileEnrichment:"));
                    if (!expectedWebs.ContainsKey(feWebKey))
                        throw new SnapshotIntegrityException("File inventory or its required enrichment receipts are missing.");
                    break;
                }
                case "ListItems":
                {
                    string liWebKey = ExtractWebKeyFromCompound(StripKindPrefix(header.SourceIdentity, "ListItems:"));
                    if (!expectedWebs.ContainsKey(liWebKey))
                        throw new SnapshotIntegrityException("List-item batch has foreign scope or unsettled paging.");
                    break;
                }
            }
        }

        if (webFactsCount != expectedWebs.Count)
            throw new SnapshotIntegrityException("Web facts differ from their fixed scope.");
        if (itemQueriesCount != expectedWebs.Count)
            throw new SnapshotIntegrityException("Selected-item query scope is incomplete.");
        if (scope.ClassicComponentsRequested && componentsCount != expectedWebs.Count)
            throw new SnapshotIntegrityException("Classic component evidence has incomplete or foreign Web scope.");

        // Validate audit chunks & pagination (bounded by 180-day window).
        Dictionary<int, ClassicPageAuditChunkSource> auditChunks = [];
        await foreach (byte[]? chunkBytes in source.ReadPrefixAsync("AuditChunk:", token))
        {
            ClassicPageAuditChunkSource chunk = CollectionJson.Read<ClassicPageAuditChunkSource>(chunkBytes);
            if (!auditChunks.TryAdd(chunk.Chunk, chunk))
                throw new SnapshotIntegrityException("Duplicate audit chunk.");
        }

        Dictionary<(int Chunk, int Page), (string Query, string? Next)> auditPages = [];
        await foreach (byte[]? pageBytes in source.ReadPrefixAsync("AuditPage:", token))
        {
            ClassicPageAuditPageSource audit = CollectionJson.Read<ClassicPageAuditPageSource>(pageBytes);
            if (!auditPages.TryAdd((audit.Chunk, audit.Page), (audit.QueryId, audit.NextLink)))
                throw new SnapshotIntegrityException("Duplicate audit response page.");
        }

        ValidateAudit(scope, auditChunks, auditPages);

        // Validate each Web sequentially in O(1 Web) RAM while enforcing cross-Web file and native item uniqueness in SQLite.
        using EphemeralFileOwnershipIndex fileOwnership = new();
        foreach (KeyValuePair<string, (WebScope Scope, int Index)> entry in expectedWebs)
        {
            ClassicWebContext webCtx = await LoadAndValidateWebAsync(
                source,
                entry.Key,
                entry.Value.Scope,
                scope,
                assessmentId,
                resolveAspxSources: false,
                preResolvedAspxEvidence: null,
                token);
            fileOwnership.VerifyAndRecordWebFiles(entry.Key, webCtx.Files.Values);
            fileOwnership.VerifyAndRecordWebItems(entry.Key, webCtx.Web.SiteCollectionId, webCtx.ItemBatches);
        }

        return new(scope, auditChunks, auditChunkObservationIds);
    }

    /// <summary>
    /// File-backed ephemeral SQLite index detecting cross-Web (SiteCollectionId, FileUniqueId) and native
    /// (SiteCollectionId, ListId, ListItemId) collisions in O(1) RAM during snapshot validation before sealing or analysis.
    /// </summary>
    private sealed class EphemeralFileOwnershipIndex : IDisposable
    {
        private readonly string path;
        private readonly SqliteConnection connection;
        private readonly SqliteCommand insertFile;
        private readonly SqliteParameter pSite;
        private readonly SqliteParameter pFile;
        private readonly SqliteParameter pWeb;
        private readonly SqliteCommand lookupItem;
        private readonly SqliteParameter pItemSite;
        private readonly SqliteParameter pItemList;
        private readonly SqliteParameter pItemId;
        private readonly SqliteCommand insertItem;
        private readonly SqliteParameter pInsSite;
        private readonly SqliteParameter pInsList;
        private readonly SqliteParameter pInsId;
        private readonly SqliteParameter pInsWeb;
        private readonly SqliteParameter pInsHash;

        internal EphemeralFileOwnershipIndex()
        {
            path = Path.Combine(Path.GetTempPath(), $"pnp-file-own-{Guid.NewGuid():N}.db");
            connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Pooling = false,
            }.ToString());
            connection.Open();
            try
            {
                using SqliteCommand setup = connection.CreateCommand();
                setup.CommandText =
                    """
                    PRAGMA journal_mode = OFF;
                    PRAGMA synchronous = OFF;
                    PRAGMA cache_size = -2000;
                    CREATE TABLE SeenFiles (
                        SiteId BLOB NOT NULL,
                        FileId BLOB NOT NULL,
                        WebKey TEXT NOT NULL,
                        PRIMARY KEY (SiteId, FileId)
                    ) WITHOUT ROWID;
                    CREATE TABLE SeenItems (
                        SiteId BLOB NOT NULL,
                        ListId BLOB NOT NULL,
                        ListItemId INTEGER NOT NULL,
                        WebKey TEXT NOT NULL,
                        FieldsSha256 TEXT NOT NULL,
                        PRIMARY KEY (SiteId, ListId, ListItemId)
                    ) WITHOUT ROWID;
                    """;
                setup.ExecuteNonQuery();

                insertFile = connection.CreateCommand();
                insertFile.CommandText =
                    "INSERT OR IGNORE INTO SeenFiles (SiteId, FileId, WebKey) VALUES ($s, $f, $w);";
                pSite = insertFile.Parameters.Add("$s", SqliteType.Blob);
                pFile = insertFile.Parameters.Add("$f", SqliteType.Blob);
                pWeb = insertFile.Parameters.Add("$w", SqliteType.Text);

                lookupItem = connection.CreateCommand();
                lookupItem.CommandText =
                    "SELECT WebKey, FieldsSha256 FROM SeenItems WHERE SiteId = $s AND ListId = $l AND ListItemId = $i;";
                pItemSite = lookupItem.Parameters.Add("$s", SqliteType.Blob);
                pItemList = lookupItem.Parameters.Add("$l", SqliteType.Blob);
                pItemId = lookupItem.Parameters.Add("$i", SqliteType.Integer);

                insertItem = connection.CreateCommand();
                insertItem.CommandText =
                    "INSERT INTO SeenItems (SiteId, ListId, ListItemId, WebKey, FieldsSha256) VALUES ($s, $l, $i, $w, $h);";
                pInsSite = insertItem.Parameters.Add("$s", SqliteType.Blob);
                pInsList = insertItem.Parameters.Add("$l", SqliteType.Blob);
                pInsId = insertItem.Parameters.Add("$i", SqliteType.Integer);
                pInsWeb = insertItem.Parameters.Add("$w", SqliteType.Text);
                pInsHash = insertItem.Parameters.Add("$h", SqliteType.Text);
            }
            catch
            {
                connection.Dispose();
                TryDelete(path);
                throw;
            }
        }

        internal void VerifyAndRecordWebFiles(string webKey, IEnumerable<PhysicalFileFacts> files)
        {
            using SqliteTransaction tx = connection.BeginTransaction();
            insertFile.Transaction = tx;
            pWeb.Value = webKey;
            foreach (PhysicalFileFacts file in files)
            {
                pSite.Value = file.SiteCollectionId.ToByteArray();
                pFile.Value = file.FileUniqueId.ToByteArray();
                if (insertFile.ExecuteNonQuery() == 0)
                    throw new SnapshotIntegrityException(
                        "A physical file identity conflicts across Webs or backing items.");
            }

            tx.Commit();
        }

        internal void VerifyAndRecordWebItems(string webKey, Guid siteCollectionId, IEnumerable<ListItemBatch> batches)
        {
            byte[] siteBytes = siteCollectionId.ToByteArray();
            using SqliteTransaction tx = connection.BeginTransaction();
            lookupItem.Transaction = tx;
            insertItem.Transaction = tx;
            pItemSite.Value = siteBytes;
            pInsSite.Value = siteBytes;
            pInsWeb.Value = webKey;

            foreach (ListItemBatch batch in batches)
            {
                byte[] listBytes = batch.ListId.ToByteArray();
                pItemList.Value = listBytes;
                pInsList.Value = listBytes;
                foreach (ListItemFacts item in batch.Items)
                {
                    string fieldsHash = Convert.ToHexString(
                        System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(SortedFieldsJson(item))));
                    pItemId.Value = item.ListItemId;
                    using SqliteDataReader reader = lookupItem.ExecuteReader();
                    if (reader.Read())
                    {
                        string existingWeb = reader.GetString(0);
                        string existingHash = reader.GetString(1);
                        if (!string.Equals(existingWeb, webKey, StringComparison.Ordinal) ||
                            !string.Equals(existingHash, fieldsHash, StringComparison.Ordinal))
                            throw new SnapshotIntegrityException(
                                "Repeated native item has conflicting Web ownership or fields.");
                    }
                    else
                    {
                        reader.Close();
                        pInsId.Value = item.ListItemId;
                        pInsHash.Value = fieldsHash;
                        insertItem.ExecuteNonQuery();
                    }
                }
            }

            tx.Commit();
        }

        public void Dispose()
        {
            try { insertFile.Dispose(); } catch { }
            try { lookupItem.Dispose(); } catch { }
            try { insertItem.Dispose(); } catch { }
            try { connection.Dispose(); } catch { }
            TryDelete(path);
        }

        private static void TryDelete(string file)
        {
            try
            {
                if (File.Exists(file)) File.Delete(file);
            }
            catch
            {
                // Best-effort cleanup of temp scratch file.
            }
        }
    }

    /// <summary>Loads only WebFacts and FileCandidates for one Web without reading AspxSource, ListItems, or Components.</summary>
    internal static async Task<ClassicWebLite> LoadWebLiteAsync(
        ObservationSource source,
        string webKey,
        CancellationToken token)
    {
        byte[] webBytes = await source.TryReadIdentityAsync("WebFacts:" + webKey, token)
            ?? throw new SnapshotIntegrityException("Web facts differ from their fixed scope.");
        WebFacts web = CollectionJson.Read<WebFacts>(webBytes);
        Dictionary<string, DiscoveryEvidence> candidates = new(StringComparer.Ordinal);
        byte[]? inventoryBytes = await source.TryReadIdentityAsync("FileInventory:" + webKey, token);
        if (inventoryBytes != null)
        {
            WebFileInventory inventory = CollectionJson.Read<WebFileInventory>(inventoryBytes);
            foreach (DiscoveryEvidence evidence in inventory.Evidence)
                if (evidence.RowType == DiscoveryRowType.Page)
                    candidates[webKey + "|" + evidence.RecordKey] = evidence;
        }

        return new(webKey, web, candidates);
    }

    /// <summary>
    /// Loads and consolidates one Web's physical files and resolves AspxSource bytes ONCE during FileInventory analysis.
    /// </summary>
    internal static async Task<Dictionary<(Guid Site, Guid File), PhysicalFileFacts>> LoadWebFilesWithAspxAsync(
        ObservationSource source,
        string webKey,
        WebFileInventory inventory,
        Guid? assessmentId,
        CancellationToken token)
    {
        Dictionary<(Guid Site, Guid File), PhysicalFileFacts> files = [];
        Dictionary<(Guid Site, Guid File), (Guid List, int Item)> nativeLinks = [];
        foreach (PhysicalFileFacts file in inventory.Files ?? [])
            RegisterFile(files, nativeLinks, file, webKey, assessmentId);
        await foreach (byte[]? feBytes in source.ReadPrefixAsync("FileEnrichment:" + webKey + "|", token))
        {
            FilePageEvidence fileEvidence = CollectionJson.Read<FilePageEvidence>(feBytes);
            if (fileEvidence.FileFacts != null)
                RegisterFile(files, nativeLinks, fileEvidence.FileFacts, webKey, assessmentId);
        }

        foreach (PhysicalFileFacts file in files.Values)
        {
            if (file.AspxEvidenceJson == null) continue;
            string? aspxSourceJson = await ReadRequiredAspxSourceAsync(source, file, token);
            file.AspxEvidenceJson = PhysicalFileAnalysisRules.ParseAndStripOriginalBytes(
                file.AspxEvidenceJson,
                aspxSourceJson);
        }

        return files;
    }

    private static bool RequiresSeparateAspxSource(string aspxEvidenceJson)
    {
        AspxPageEvidence? evidence = JsonSerializer.Deserialize<AspxPageEvidence>(aspxEvidenceJson);
        return evidence is
        {
            SourceReadState: "Available",
            OriginalBytes: null,
            PageHandler: null,
            PageDeclaration: null,
            SourceError: null,
        };
    }

    private static async Task<string?> ReadRequiredAspxSourceAsync(
        ObservationSource source,
        PhysicalFileFacts file,
        CancellationToken token)
    {
        string identity = "AspxSource:" + file.SiteCollectionId.ToString("D") + "|" + file.FileUniqueId.ToString("D");
        byte[]? aspxBytes = await source.TryReadIdentityAsync(identity, token);
        bool requiresSource = file.AspxEvidenceJson != null && RequiresSeparateAspxSource(file.AspxEvidenceJson);
        if (aspxBytes != null)
        {
            string receiptJson = CollectionJson.Read<string>(aspxBytes);
            if (requiresSource)
            {
                AspxPageEvidence? receipt = JsonSerializer.Deserialize<AspxPageEvidence>(receiptJson);
                if (receipt is not { SourceReadState: "Available", OriginalBytes: not null })
                    throw new SnapshotIntegrityException(
                        $"AspxSource observation does not supply the claimed available ASPX source bytes ({identity}).");
            }

            return receiptJson;
        }

        if (requiresSource)
            throw new SnapshotIntegrityException(
                $"Missing AspxSource observation for available ASPX file evidence ({identity}).");
        return null;
    }

    /// <summary>Loads one Web's detached context on demand, optionally applying pre-resolved ASPX evidence to avoid reparsing.</summary>
    internal static async Task<ClassicWebContext> LoadWebContextAsync(
        ObservationSource source,
        string webKey,
        Guid? assessmentId,
        bool resolveAspxSources,
        CancellationToken token,
        IReadOnlyDictionary<(Guid Site, Guid File), string>? preResolvedAspxEvidence = null) =>
        await LoadAndValidateWebAsync(
            source,
            webKey,
            expectedScope: null,
            scope: null,
            assessmentId,
            resolveAspxSources,
            preResolvedAspxEvidence,
            token);

    private static async Task<ClassicWebContext> LoadAndValidateWebAsync(
        ObservationSource source,
        string webKey,
        WebScope? expectedScope,
        ClassicCollectionScope? scope,
        Guid? assessmentId,
        bool resolveAspxSources,
        IReadOnlyDictionary<(Guid Site, Guid File), string>? preResolvedAspxEvidence,
        CancellationToken token)
    {
        byte[]? webBytes = await source.TryReadIdentityAsync("WebFacts:" + webKey, token)
            ?? throw new SnapshotIntegrityException("Web facts differ from their fixed scope.");
        WebFacts web = CollectionJson.Read<WebFacts>(webBytes);
        if (CollectionJson.WebKey(web.SiteUrl, web.WebUrl) != webKey)
            throw new SnapshotIntegrityException("Web facts differ from their fixed scope.");
        if (expectedScope != null && web.WebTemplate != expectedScope.WebTemplate)
            throw new SnapshotIntegrityException("Web scopes have foreign owners, missing templates, or repeated identities.");

        Dictionary<(Guid Site, Guid File), PhysicalFileFacts> files = [];
        Dictionary<(Guid Site, Guid File), (Guid List, int Item)> nativeLinks = [];
        Dictionary<string, DiscoveryEvidence> fileCandidates = new(StringComparer.Ordinal);
        List<DiscoveryEvidence> evidenceRows = [];

        byte[]? inventoryBytes = await source.TryReadIdentityAsync("FileInventory:" + webKey, token);
        WebFileInventory? inventory = null;
        if (inventoryBytes != null)
        {
            if (web.SiteCollectionId == Guid.Empty || web.WebId == Guid.Empty)
                throw new SnapshotIntegrityException("File inventory references an unobserved Web identity.");
            inventory = CollectionJson.Read<WebFileInventory>(inventoryBytes);
            if (CollectionJson.WebKey(inventory.SiteUrl, inventory.WebUrl) != webKey)
                throw new SnapshotIntegrityException("File inventory references an unobserved Web identity.");
            foreach (PhysicalFileFacts file in inventory.Files ?? [])
                RegisterFile(files, nativeLinks, file, webKey, assessmentId);
            foreach (DiscoveryEvidence evidence in inventory.Evidence)
            {
                if (!string.Equals(evidence.SiteUrl, inventory.SiteUrl, StringComparison.OrdinalIgnoreCase) ||
                    evidence.WebUrl != inventory.WebUrl)
                    throw new SnapshotIntegrityException("Discovery evidence belongs to a different Web inventory.");
                if (assessmentId is Guid expected && evidence.ScanId != expected)
                    throw new SnapshotIntegrityException("Discovery evidence belongs to a different assessment.");
                evidenceRows.Add(evidence);
                if (evidence.RowType == DiscoveryRowType.Page &&
                    !ClassicPageRules.IsAspxFile(evidence.FileName, evidence.Url))
                    throw new SnapshotIntegrityException(
                        "The v4 file-enrichment scope permits only physical ASPX candidates.");
                if (evidence.RowType == DiscoveryRowType.Page &&
                    !fileCandidates.TryAdd(webKey + "|" + evidence.RecordKey, evidence))
                    throw new SnapshotIntegrityException("Repeated file-enrichment candidate identity.");
            }
        }
        else if (web.State.Succeeded)
        {
            throw new SnapshotIntegrityException("File inventory or its required enrichment receipts are missing.");
        }

        Dictionary<string, FilePageEvidence> enrichments = new(StringComparer.Ordinal);
        await foreach (byte[]? feBytes in source.ReadPrefixAsync("FileEnrichment:" + webKey + "|", token))
        {
            FilePageEvidence fileEvidence = CollectionJson.Read<FilePageEvidence>(feBytes);
            string owner = CollectionJson.WebKey(fileEvidence.SiteUrl, fileEvidence.WebUrl);
            if (owner != webKey)
                throw new SnapshotIntegrityException("File enrichment points to different native file or item ownership.");
            if (!enrichments.TryAdd(owner + "|" + fileEvidence.DiscoveryKey, fileEvidence))
                throw new SnapshotIntegrityException("Repeated file-enrichment acquisition.");
            if (fileEvidence.FileFacts != null)
                RegisterFile(files, nativeLinks, fileEvidence.FileFacts, owner, assessmentId);
        }

        if (!enrichments.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(fileCandidates.Keys))
            throw new SnapshotIntegrityException("File inventory or its required enrichment receipts are missing.");

        foreach (KeyValuePair<string, FilePageEvidence> entry in enrichments)
        {
            DiscoveryEvidence candidate = fileCandidates[entry.Key];
            if (candidate.ListId != entry.Value.ListId || entry.Value.FileFacts is PhysicalFileFacts file &&
                (file.SiteCollectionId != candidate.SiteCollectionId || file.FileUniqueId != candidate.FileUniqueId ||
                 file.ScanId != candidate.ScanId))
                throw new SnapshotIntegrityException(
                    "File enrichment points to different native file or item ownership.");
        }

        foreach (PhysicalFileFacts file in files.Values)
        {
            if (CollectionJson.WebKey(file.SiteUrl!, file.WebUrl!) != webKey ||
                web.SiteCollectionId != file.SiteCollectionId ||
                file.WebId.HasValue && file.WebId != web.WebId)
                throw new SnapshotIntegrityException("Physical file identity differs from its owning Web.");
        }

        if (preResolvedAspxEvidence != null)
        {
            foreach (PhysicalFileFacts file in files.Values)
            {
                if (file.AspxEvidenceJson == null) continue;
                if (preResolvedAspxEvidence.TryGetValue((file.SiteCollectionId, file.FileUniqueId), out string? compact))
                    file.AspxEvidenceJson = compact;
                else
                    file.AspxEvidenceJson = PhysicalFileAnalysisRules.ParseAndStripOriginalBytes(file.AspxEvidenceJson);
            }
        }
        else if (resolveAspxSources)
        {
            foreach (PhysicalFileFacts file in files.Values)
            {
                if (file.AspxEvidenceJson == null) continue;
                string? aspxSourceJson = await ReadRequiredAspxSourceAsync(source, file, token);
                file.AspxEvidenceJson = PhysicalFileAnalysisRules.ParseAndStripOriginalBytes(
                    file.AspxEvidenceJson,
                    aspxSourceJson);
            }
        }
        else if (expectedScope != null)
        {
            // During pre-seal / pre-analysis validation, verify every split available ASPX file has its AspxSource receipt.
            foreach (PhysicalFileFacts file in files.Values)
            {
                if (file.AspxEvidenceJson != null && RequiresSeparateAspxSource(file.AspxEvidenceJson))
                    _ = await ReadRequiredAspxSourceAsync(source, file, token);
            }
        }

        byte[]? queriesBytes = await source.TryReadIdentityAsync("ListItemQueries:" + webKey, token)
            ?? throw new SnapshotIntegrityException("Selected-item query scope is incomplete.");
        WebListItemQueries queries = CollectionJson.Read<WebListItemQueries>(queriesBytes);
        if (CollectionJson.WebKey(queries.SiteUrl, queries.WebUrl) != webKey ||
            queries.Queries.Select(q => q.ListId).Distinct().Count() != queries.Queries.Length ||
            queries.Queries.Any(q => q.ListId == Guid.Empty || string.IsNullOrWhiteSpace(q.ListUrl) ||
                                     q.QueryKind != ListItemQueryKind.Posts || q.ListTemplate != 301))
            throw new SnapshotIntegrityException("Invalid or repeated native list-query scope.");

        List<ListItemBatch> itemBatches = [];
        await foreach (byte[]? batchBytes in source.ReadPrefixAsync("ListItems:" + webKey + "|", token))
            itemBatches.Add(CollectionJson.Read<ListItemBatch>(batchBytes));

        ValidateWebItems(web, queries, itemBatches);

        ClassicComponentSource? components = null;
        byte[]? componentBytes = await source.TryReadIdentityAsync("ClassicComponents:" + webKey, token);
        if (componentBytes != null)
        {
            components = CollectionJson.Read<ClassicComponentSource>(componentBytes);
            if (CollectionJson.WebKey(components.SiteUrl, components.WebUrl) != webKey)
                throw new SnapshotIntegrityException("Classic component evidence has incomplete or foreign Web scope.");
            if (components.Rows.Keys.Any(kind =>
                    kind is not ("ClassicList" or "ClassicInfoPath" or "Workflow" or "ClassicExtensibility"
                        or "ClassicUserCustomAction" or "ClassicWebSummary")))
                throw new SnapshotIntegrityException("Unsupported Classic component contract.");
            foreach (JsonElement row in components.Rows.Values.SelectMany(values => values))
                if (assessmentId.HasValue && row.GetProperty("ScanId").GetGuid() != assessmentId.Value ||
                    row.GetProperty("SiteUrl").GetString() != components.SiteUrl ||
                    row.GetProperty("WebUrl").GetString() != components.WebUrl)
                    throw new SnapshotIntegrityException("Classic component evidence has foreign ownership.");
        }
        else if (scope?.ClassicComponentsRequested == true)
        {
            throw new SnapshotIntegrityException("Classic component evidence has incomplete or foreign Web scope.");
        }

        return new(webKey, web, inventory, fileCandidates, evidenceRows, files, queries, itemBatches, components);
    }

    private static void RegisterFile(
        Dictionary<(Guid Site, Guid File), PhysicalFileFacts> files,
        Dictionary<(Guid Site, Guid File), (Guid List, int Item)> links,
        PhysicalFileFacts file,
        string owner,
        Guid? assessmentId)
    {
        if (file.ScanId == Guid.Empty || assessmentId.HasValue && file.ScanId != assessmentId ||
            file.SiteUrl != null && file.WebUrl != null && CollectionJson.WebKey(file.SiteUrl, file.WebUrl) != owner)
            throw new SnapshotIntegrityException("Physical file evidence belongs to a different assessment or Web.");
        if (file.SiteCollectionId == Guid.Empty || file.FileUniqueId == Guid.Empty || file.ListId == Guid.Empty ||
            file.ListItemId <= 0)
            throw new SnapshotIntegrityException("Physical file facts contain an empty or invalid native identity.");
        (Guid Site, Guid File) key = (file.SiteCollectionId, file.FileUniqueId);
        if (file.ListId is Guid list && file.ListItemId is int item)
        {
            (Guid List, int Item) association = (list, item);
            if (list == Guid.Empty || item <= 0 ||
                links.TryGetValue(key, out (Guid List, int Item) previous) && previous != association)
                throw new SnapshotIntegrityException("A physical file has conflicting native backing-item identities.");
            links[key] = association;
        }

        files[key] = PhysicalFileConsolidator.Consolidate(files.GetValueOrDefault(key), file);
    }

    private static void ValidateWebItems(
        WebFacts web,
        WebListItemQueries queries,
        List<ListItemBatch> batches)
    {
        Dictionary<Guid, ListItemQueryScope> queriesByListId = queries.Queries.ToDictionary(q => q.ListId);
        Dictionary<Guid, List<ListItemBatch>> batchesByListId = new();
        Dictionary<(Guid Site, Guid List, int Item), ListItemFacts> items = [];
        string expectedWebKey = CollectionJson.WebKey(web.SiteUrl, web.WebUrl);
        foreach (ListItemBatch batch in batches)
        {
            if (CollectionJson.WebKey(batch.SiteUrl, batch.WebUrl) != expectedWebKey ||
                batch.ListId == Guid.Empty || !Enum.IsDefined(batch.QueryKind) ||
                !batch.State.Succeeded && batch.NextPage != null)
                throw new SnapshotIntegrityException("List-item batch has foreign scope or unsettled paging.");
            if (!queriesByListId.TryGetValue(batch.ListId, out ListItemQueryScope? query) ||
                query.QueryKind != batch.QueryKind || query.ListTemplate != batch.ListTemplate ||
                query.ListUrl != batch.ListUrl || query.DisplayFormUrl != batch.DisplayFormUrl ||
                !(query.ContentTypeForms ?? []).SequenceEqual(batch.ContentTypeForms ?? []))
                throw new SnapshotIntegrityException(
                    "List-item batch differs from its fixed query and observed list template.");
            if (!batchesByListId.TryGetValue(batch.ListId, out List<ListItemBatch>? listGroup))
            {
                listGroup = [];
                batchesByListId.Add(batch.ListId, listGroup);
            }

            listGroup.Add(batch);
            foreach (ListItemFacts item in batch.Items)
            {
                if (web.SiteCollectionId == Guid.Empty || web.WebId == Guid.Empty || item.ListItemId <= 0 ||
                    item.Fields.GetValueOrDefault("ID")?.Text !=
                    item.ListItemId.ToString(CultureInfo.InvariantCulture))
                    throw new SnapshotIntegrityException("Selected item lacks its returned native identity.");
                (Guid Site, Guid List, int Item) itemKey = (web.SiteCollectionId, batch.ListId, item.ListItemId);
                if (items.TryGetValue(itemKey, out ListItemFacts? previous))
                {
                    if (SortedFieldsJson(previous) != SortedFieldsJson(item))
                        throw new SnapshotIntegrityException(
                            "Repeated native item has conflicting fields or File association evidence.");
                }
                else
                {
                    items.Add(itemKey, item);
                }
            }
        }

        foreach (ListItemQueryScope query in queries.Queries)
        {
            if (!batchesByListId.TryGetValue(query.ListId, out List<ListItemBatch>? rawBatches) || rawBatches.Count == 0)
                throw new SnapshotIntegrityException(
                    "List-item acquisition has an incomplete or repeated native pagination chain.");
            ListItemBatch[] listBatches = rawBatches.OrderBy(batch => batch.PageOrdinal).ToArray();
            if (listBatches.Where((b, i) => b.PageOrdinal != i).Any() ||
                listBatches[0].PagingToken != null || listBatches[^1].NextPage != null ||
                listBatches.Take(listBatches.Length - 1).Any(b => b.NextPage == null) ||
                listBatches.Skip(1).Where((b, i) => b.PagingToken != listBatches[i].NextPage).Any() ||
                listBatches.Take(listBatches.Length - 1).Select(b => b.NextPage).Distinct().Count() !=
                listBatches.Length - 1)
                throw new SnapshotIntegrityException(
                    "List-item acquisition has an incomplete or repeated native pagination chain.");
        }
    }

    private static string SortedFieldsJson(ListItemFacts item) =>
        VersionedJson.From(new SortedDictionary<string, Contracts.Shared.SourceField>(item.Fields, StringComparer.Ordinal)).Json;

    private static void ValidateAudit(
        ClassicCollectionScope scope,
        Dictionary<int, ClassicPageAuditChunkSource> auditChunks,
        Dictionary<(int Chunk, int Page), (string Query, string? Next)> pages)
    {
        foreach (KeyValuePair<(int Chunk, int Page), (string Query, string? Next)> page in pages)
            if (!auditChunks.TryGetValue(page.Key.Chunk, out ClassicPageAuditChunkSource? chunk) ||
                chunk.QueryId != page.Value.Query)
                throw new SnapshotIntegrityException("Audit response references an unrecorded query.");
        if (scope.Options.SkipUsageInformation) return;
        DateTime cursor = scope.AuditWindowStart;
        foreach (ClassicPageAuditChunkSource chunk in auditChunks.Values.OrderBy(chunk => chunk.Start))
        {
            if (chunk.Start != cursor || chunk.End <= chunk.Start || chunk.End > scope.AuditWindowEnd ||
                chunk.Status is not ("succeeded" or "failed" or "skipped"))
                throw new SnapshotIntegrityException("Audit chunks do not cover the pinned window exactly.");
            cursor = chunk.End;
            if (chunk.Status != "succeeded") continue;
            KeyValuePair<(int Chunk, int Page), (string Query, string? Next)>[] receipts =
                pages.Where(page => page.Key.Chunk == chunk.Chunk).OrderBy(page => page.Key.Page).ToArray();
            if (receipts.Length == 0 || receipts.Where((page, ordinal) => page.Key.Page != ordinal).Any() ||
                receipts[^1].Value.Next != null ||
                receipts.Take(receipts.Length - 1).Any(page => page.Value.Next == null))
                throw new SnapshotIntegrityException("Succeeded audit chunk has incomplete pagination receipts.");
        }

        if (cursor != scope.AuditWindowEnd)
            throw new SnapshotIntegrityException("Audit window has an unrecorded acquisition gap.");
    }

    private static string StripKindPrefix(string identity, string prefix) =>
        identity.StartsWith(prefix, StringComparison.Ordinal)
            ? identity[prefix.Length..]
            : throw new SnapshotIntegrityException($"Unexpected observation identity '{identity}' for prefix '{prefix}'.");

    /// <summary>Extracts the SiteUrl|WebUrl web key from a compound key of the form SiteUrl|WebUrl|rest.</summary>
    private static string ExtractWebKeyFromCompound(string rest)
    {
        int first = rest.IndexOf('|');
        int second = first < 0 ? -1 : rest.IndexOf('|', first + 1);
        if (first <= 0 || second <= first + 1 || second >= rest.Length - 1)
            throw new SnapshotIntegrityException($"Malformed compound observation key '{rest}'.");
        return rest[..second];
    }
}
