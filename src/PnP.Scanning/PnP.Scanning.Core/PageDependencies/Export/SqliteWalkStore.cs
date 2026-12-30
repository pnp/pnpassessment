#nullable enable
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PnP.Scanning.Core.PageDependencies.Collection;

namespace PnP.Scanning.Core.PageDependencies.Export;

/// <summary>
/// Ephemeral disk-backed SQLite <see cref="IWalkStore"/> for <see cref="DependencyWalk"/>. Keeps nodes, scanned
/// references, graph edges, and per-page reachability on disk (<c>COLLATE BINARY</c>) with small bounded LRU caches
/// for hot shared nodes and scans so runs of tens of thousands of classic pages execute in O(1) RAM.
/// </summary>
internal sealed class SqliteWalkStore : IWalkStore
{
    private const int NodeCacheCapacity = 2048;
    private const int ScanCacheCapacity = 512;
    private const int ScopeCacheCapacity = 4096;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null
    };

    private readonly string dbPath;
    private readonly object dbGate = new();
    private readonly SqliteConnection conn;
    private readonly ReferencePatterns patterns;
    private readonly BoundedCache<string, WalkNode> nodeCache = new(NodeCacheCapacity, StringComparer.Ordinal);
    private readonly BoundedCache<string, CachedScan> scanCache = new(ScanCacheCapacity, StringComparer.Ordinal);
    private readonly BoundedCache<(string HostLower, string SitePathLower), string?> scopeCache = new(ScopeCacheCapacity);
    private int maxScopeDepth;
    private SqliteTransaction? activeTx;
    private bool disposed;

    internal SqliteWalkStore(ReferencePatterns patterns, string? workingDirectory = null)
    {
        this.patterns = patterns;
        dbPath = ResolveEphemeralDbPath(workingDirectory, "pw-");
        string cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
        conn = new SqliteConnection(cs);
        try
        {
            conn.Open();
            ExecuteNonQuery(@"
            PRAGMA journal_mode = OFF;
            PRAGMA synchronous = OFF;
            PRAGMA temp_store = FILE;
            PRAGMA cache_size = -16384;

            CREATE TABLE ListedPages (
                PageKey TEXT PRIMARY KEY COLLATE BINARY,
                ListedUrl TEXT NOT NULL COLLATE BINARY,
                Path TEXT NOT NULL,
                SitePrefix TEXT NOT NULL DEFAULT '' COLLATE BINARY,
                ScopeJson TEXT,
                SiteUrl TEXT NOT NULL DEFAULT '',
                WebUrl TEXT NOT NULL DEFAULT '',
                PageType TEXT NOT NULL DEFAULT '',
                ReadState INTEGER NOT NULL DEFAULT 0,
                Stopped INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IX_ListedPages_SitePrefix ON ListedPages (SitePrefix, PageKey);

            CREATE TABLE Scopes (
                HostLower TEXT NOT NULL COLLATE BINARY,
                SitePathLower TEXT NOT NULL COLLATE BINARY,
                SiteUrl TEXT NOT NULL,
                PRIMARY KEY (HostLower, SitePathLower)
            );

            CREATE TABLE Nodes (
                Key TEXT PRIMARY KEY COLLATE BINARY,
                Type TEXT NOT NULL,
                Origin INTEGER NOT NULL,
                Name TEXT NOT NULL,
                Display TEXT,
                Folder TEXT NOT NULL,
                ReadLevel INTEGER NOT NULL,
                State INTEGER NOT NULL,
                ContainerKey TEXT,
                HolderKey TEXT,
                TypeDetail TEXT,
                Upgradable INTEGER NOT NULL,
                PathNamed INTEGER NOT NULL,
                Listed INTEGER NOT NULL,
                ListedUrl TEXT,
                PendingRead INTEGER NOT NULL,
                PendingJsLink TEXT,
                ScannedWithParent INTEGER NOT NULL,
                ReferencesTruncated INTEGER NOT NULL,
                WhereJson TEXT NOT NULL,
                FactsJson TEXT NOT NULL,
                ListsJson TEXT,
                ColumnsJson TEXT
            );
            CREATE INDEX IX_Nodes_Holder ON Nodes (HolderKey);

            CREATE TABLE NodeScans (
                Key TEXT PRIMARY KEY COLLATE BINARY,
                FoundJson TEXT NOT NULL,
                RefCount INTEGER NOT NULL,
                RefChars INTEGER NOT NULL,
                ScannedWithParent INTEGER NOT NULL
            );

            CREATE TABLE Refs (
                FromKey TEXT NOT NULL COLLATE BINARY,
                ToKey TEXT NOT NULL COLLATE BINARY,
                FoundIn TEXT NOT NULL COLLATE BINARY,
                Attribute TEXT NOT NULL COLLATE BINARY,
                Line INTEGER NOT NULL,
                AsWritten TEXT NOT NULL COLLATE BINARY,
                Occurrence INTEGER NOT NULL,
                PRIMARY KEY (FromKey, ToKey, FoundIn, Attribute, Line, AsWritten, Occurrence)
            );
            CREATE INDEX IX_Refs_ToKey ON Refs (ToKey, FromKey);

            CREATE TABLE PageDeps (
                PageKey TEXT NOT NULL COLLATE BINARY,
                DependencyKey TEXT NOT NULL COLLATE BINARY,
                Depth INTEGER NOT NULL,
                AppliesThrough TEXT NOT NULL,
                PRIMARY KEY (PageKey, DependencyKey)
            );
            CREATE INDEX IX_PageDeps_Dep ON PageDeps (DependencyKey, PageKey);

            CREATE TABLE PageIncoming (
                PageKey TEXT NOT NULL COLLATE BINARY,
                ToKey TEXT NOT NULL COLLATE BINARY,
                FromKey TEXT NOT NULL COLLATE BINARY,
                PRIMARY KEY (PageKey, ToKey, FromKey)
            );

            CREATE TABLE UsedKeys (
                Key TEXT PRIMARY KEY COLLATE BINARY
            );

            CREATE TABLE ShownApart (
                Key TEXT PRIMARY KEY COLLATE BINARY,
                Shown TEXT NOT NULL
            );

            CREATE TABLE DepMeta (
                Key TEXT PRIMARY KEY COLLATE BINARY,
                Type TEXT NOT NULL,
                DisplayName TEXT NOT NULL,
                CleanName TEXT NOT NULL,
                ContainerKey TEXT NOT NULL
            );
        ");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public int PatternVersion => patterns.Version;
    internal string DatabasePath => dbPath;

    public void BeginBatch()
    {
        if (activeTx is null)
            activeTx = conn.BeginTransaction();
    }

    public void CommitBatch()
    {
        if (activeTx is not null)
        {
            activeTx.Commit();
            activeTx.Dispose();
            activeTx = null;
        }
    }

    public void AddListedPage(DependencyKey key, string url, string path, string sitePrefix = "")
    {
        using SqliteCommand cmd = CreateCommand(@"
            INSERT INTO ListedPages (PageKey, ListedUrl, Path, SitePrefix)
            VALUES ($k, $u, $p, $sp)
            ON CONFLICT(PageKey) DO UPDATE SET
                ListedUrl = excluded.ListedUrl,
                Path = excluded.Path
            WHERE excluded.ListedUrl < ListedPages.ListedUrl;");
        cmd.Parameters.AddWithValue("$k", key.Value);
        cmd.Parameters.AddWithValue("$u", url);
        cmd.Parameters.AddWithValue("$p", path);
        cmd.Parameters.AddWithValue("$sp", sitePrefix);
        cmd.ExecuteNonQuery();
    }

    public List<(string SitePrefix, ListedPageEntry Entry)> ReadNextPageWave(
        string? afterSitePrefix,
        string? afterPageKey,
        int maxPages,
        int maxSitePrefixes)
    {
        if (maxPages <= 0 || maxSitePrefixes <= 0)
            return [];

        List<(string SitePrefix, ListedPageEntry Entry)> wave = new(Math.Min(maxPages, 256));
        using SqliteCommand cmd = CreateCommand(afterSitePrefix is null
            ? "SELECT SitePrefix, PageKey, ListedUrl, Path, ScopeJson, SiteUrl, WebUrl, PageType, ReadState, Stopped " +
              "FROM ListedPages ORDER BY SitePrefix COLLATE BINARY, PageKey COLLATE BINARY LIMIT $lim;"
            : "SELECT SitePrefix, PageKey, ListedUrl, Path, ScopeJson, SiteUrl, WebUrl, PageType, ReadState, Stopped " +
              "FROM ListedPages WHERE (SitePrefix, PageKey) > ($sp, $pk) " +
              "ORDER BY SitePrefix COLLATE BINARY, PageKey COLLATE BINARY LIMIT $lim;");
        if (afterSitePrefix is not null)
        {
            cmd.Parameters.AddWithValue("$sp", afterSitePrefix);
            cmd.Parameters.AddWithValue("$pk", afterPageKey ?? "");
        }

        cmd.Parameters.AddWithValue("$lim", maxPages);
        using SqliteDataReader reader = cmd.ExecuteReader();
        int distinctPrefixes = 0;
        string? lastPrefix = null;
        while (reader.Read())
        {
            string prefix = reader.GetString(0);
            bool newPrefix = lastPrefix is null || !string.Equals(prefix, lastPrefix, StringComparison.Ordinal);
            if (wave.Count > 0 && newPrefix && distinctPrefixes >= maxSitePrefixes)
                break;

            if (newPrefix)
            {
                distinctPrefixes++;
                lastPrefix = prefix;
            }

            wave.Add((prefix, ReadListedPageAt(reader, offset: 1)));
        }

        return wave;
    }

    public int CountListedPages()
    {
        using SqliteCommand cmd = CreateCommand("SELECT COUNT(*) FROM ListedPages;");
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public int CountUsedDependencies()
    {
        using SqliteCommand cmd = CreateCommand("SELECT COUNT(*) FROM UsedKeys;");
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public IEnumerable<ListedPageEntry> StreamListedPages()
    {
        string? after = null;
        List<ListedPageEntry> batch = new(256);
        while (true)
        {
            batch.Clear();
            using (SqliteCommand cmd = CreateCommand(after is null
                ? "SELECT PageKey, ListedUrl, Path, ScopeJson, SiteUrl, WebUrl, PageType, ReadState, Stopped " +
                  "FROM ListedPages ORDER BY PageKey COLLATE BINARY LIMIT 256;"
                : "SELECT PageKey, ListedUrl, Path, ScopeJson, SiteUrl, WebUrl, PageType, ReadState, Stopped " +
                  "FROM ListedPages WHERE PageKey > $after ORDER BY PageKey COLLATE BINARY LIMIT 256;"))
            {
                if (after is not null)
                    cmd.Parameters.AddWithValue("$after", after);
                using SqliteDataReader reader = cmd.ExecuteReader();
                while (reader.Read())
                    batch.Add(ReadListedPage(reader));
            }

            if (batch.Count == 0)
                yield break;

            foreach (ListedPageEntry item in batch)
                yield return item;
            after = batch[^1].PageKey.Value;
        }
    }

    public ListedPageEntry? TryGetListedPage(string pageKey)
    {
        using SqliteCommand cmd = CreateCommand(
            "SELECT PageKey, ListedUrl, Path, ScopeJson, SiteUrl, WebUrl, PageType, ReadState, Stopped " +
            "FROM ListedPages WHERE PageKey = $k;");
        cmd.Parameters.AddWithValue("$k", pageKey);
        using SqliteDataReader reader = cmd.ExecuteReader();
        return reader.Read() ? ReadListedPage(reader) : null;
    }

    public void UpdateListedPageRead(
        DependencyKey key,
        PageScope? scope,
        SourceFacts facts,
        ReadState state)
    {
        using SqliteCommand cmd = CreateCommand(@"
            UPDATE ListedPages
            SET ScopeJson = $scope, SiteUrl = $site, WebUrl = $web, PageType = $type, ReadState = $state
            WHERE PageKey = $k;");
        cmd.Parameters.AddWithValue("$k", key.Value);
        cmd.Parameters.AddWithValue("$scope", scope is null ? DBNull.Value : JsonSerializer.Serialize(scope, JsonOptions));
        cmd.Parameters.AddWithValue("$site", scope?.SiteUrl ?? facts.SiteUrl ?? "");
        cmd.Parameters.AddWithValue("$web", scope?.WebUrl ?? facts.WebUrl ?? "");
        cmd.Parameters.AddWithValue("$type", facts.TypeDetail ?? "");
        cmd.Parameters.AddWithValue("$state", (int)state);
        cmd.ExecuteNonQuery();

        if (scope is not null)
        {
            string hostLower = scope.Host.ToLowerInvariant();
            string sitePathLower = WalkScopeLookup.NormalizeSitePath(scope.SitePath);
            using SqliteCommand scopeCmd = CreateCommand(@"
                INSERT OR IGNORE INTO Scopes (HostLower, SitePathLower, SiteUrl)
                VALUES ($hl, $pl, $u);");
            scopeCmd.Parameters.AddWithValue("$hl", hostLower);
            scopeCmd.Parameters.AddWithValue("$pl", sitePathLower);
            scopeCmd.Parameters.AddWithValue("$u", scope.SiteUrl);
            if (scopeCmd.ExecuteNonQuery() > 0)
            {
                scopeCache.Set((hostLower, sitePathLower), scope.SiteUrl);
                int depth = WalkScopeLookup.PathDepth(sitePathLower);
                if (depth > maxScopeDepth)
                    maxScopeDepth = depth;
            }
        }
    }

    public void SetPageStopped(DependencyKey key, bool stopped)
    {
        using SqliteCommand cmd = CreateCommand("UPDATE ListedPages SET Stopped = $s WHERE PageKey = $k;");
        cmd.Parameters.AddWithValue("$s", stopped ? 1 : 0);
        cmd.Parameters.AddWithValue("$k", key.Value);
        cmd.ExecuteNonQuery();
    }

    public string? TryFindSiteUrl(string host, string path) =>
        WalkScopeLookup.FindSiteUrl(host, path, maxScopeDepth, LookupExactScope);

    private string? LookupExactScope(string hostLower, string sitePathLower)
    {
        (string, string) key = (hostLower, sitePathLower);
        if (scopeCache.TryGet(key, out string? cached))
            return cached;

        using SqliteCommand cmd = CreateCommand(
            "SELECT SiteUrl FROM Scopes WHERE HostLower = $h AND SitePathLower = $p LIMIT 1;");
        cmd.Parameters.AddWithValue("$h", hostLower);
        cmd.Parameters.AddWithValue("$p", sitePathLower);
        string? siteUrl = cmd.ExecuteScalar() as string;
        scopeCache.Set(key, siteUrl);
        return siteUrl;
    }

    public WalkNode? TryGetNode(DependencyKey key) => TryGetNode(key.Value);

    public WalkNode? TryGetNode(string key)
    {
        if (nodeCache.TryGet(key, out WalkNode cached))
            return cached;

        using SqliteCommand cmd = CreateCommand(@"
            SELECT Key, Type, Origin, Name, Display, Folder, ReadLevel, State, ContainerKey, HolderKey, TypeDetail,
                   Upgradable, PathNamed, Listed, ListedUrl, PendingRead, PendingJsLink, ScannedWithParent,
                   ReferencesTruncated, WhereJson, FactsJson, ListsJson, ColumnsJson
            FROM Nodes WHERE Key = $k;");
        cmd.Parameters.AddWithValue("$k", key);
        using SqliteDataReader reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        WalkNode node = ReadNode(reader);
        nodeCache.Set(key, node);
        return node;
    }

    public void UpsertNode(WalkNode node)
    {
        using SqliteCommand cmd = CreateCommand(@"
            INSERT INTO Nodes (
                Key, Type, Origin, Name, Display, Folder, ReadLevel, State, ContainerKey, HolderKey, TypeDetail,
                Upgradable, PathNamed, Listed, ListedUrl, PendingRead, PendingJsLink, ScannedWithParent,
                ReferencesTruncated, WhereJson, FactsJson, ListsJson, ColumnsJson
            ) VALUES (
                $k, $type, $origin, $name, $display, $folder, $read, $state, $container, $holder, $detail,
                $up, $pn, $listed, $lurl, $pr, $js, $swp, $trunc, $where, $facts, $lists, $cols
            )
            ON CONFLICT(Key) DO UPDATE SET
                Type = excluded.Type,
                Origin = excluded.Origin,
                Name = excluded.Name,
                Display = excluded.Display,
                Folder = excluded.Folder,
                ReadLevel = excluded.ReadLevel,
                State = excluded.State,
                ContainerKey = excluded.ContainerKey,
                HolderKey = excluded.HolderKey,
                TypeDetail = excluded.TypeDetail,
                Upgradable = excluded.Upgradable,
                PathNamed = excluded.PathNamed,
                Listed = excluded.Listed,
                ListedUrl = excluded.ListedUrl,
                PendingRead = excluded.PendingRead,
                PendingJsLink = excluded.PendingJsLink,
                ScannedWithParent = excluded.ScannedWithParent,
                ReferencesTruncated = excluded.ReferencesTruncated,
                WhereJson = excluded.WhereJson,
                FactsJson = excluded.FactsJson,
                ListsJson = excluded.ListsJson,
                ColumnsJson = excluded.ColumnsJson;");
        cmd.Parameters.AddWithValue("$k", node.Key.Value);
        cmd.Parameters.AddWithValue("$type", node.Type);
        cmd.Parameters.AddWithValue("$origin", (int)node.Origin);
        cmd.Parameters.AddWithValue("$name", node.Name);
        cmd.Parameters.AddWithValue("$display", (object?)node.Display ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$folder", node.Folder);
        cmd.Parameters.AddWithValue("$read", (int)node.Read);
        cmd.Parameters.AddWithValue("$state", (int)node.State);
        cmd.Parameters.AddWithValue("$container", (object?)node.ContainerKey?.Value ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$holder", (object?)node.HolderKey?.Value ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$detail", (object?)node.TypeDetail ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$up", node.Upgradable ? 1 : 0);
        cmd.Parameters.AddWithValue("$pn", node.PathNamed ? 1 : 0);
        cmd.Parameters.AddWithValue("$listed", node.Listed ? 1 : 0);
        cmd.Parameters.AddWithValue("$lurl", (object?)node.ListedUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pr", node.PendingRead ? 1 : 0);
        cmd.Parameters.AddWithValue("$js", (object?)node.PendingJsLink ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$swp", node.ScannedWithParent ? 1 : 0);
        cmd.Parameters.AddWithValue("$trunc", node.ReferencesTruncated ? 1 : 0);
        cmd.Parameters.AddWithValue("$where", JsonSerializer.Serialize(node.Where, JsonOptions));
        cmd.Parameters.AddWithValue("$facts", JsonSerializer.Serialize(node.Facts, JsonOptions));
        cmd.Parameters.AddWithValue("$lists", node.Lists.Count == 0 ? DBNull.Value : JsonSerializer.Serialize(node.Lists, JsonOptions));
        cmd.Parameters.AddWithValue("$cols", node.Columns.Count == 0 ? DBNull.Value : JsonSerializer.Serialize(node.Columns, JsonOptions));
        cmd.ExecuteNonQuery();
        nodeCache.Set(node.Key.Value, node);
    }

    public CachedScan? TryGetScan(DependencyKey key)
    {
        if (scanCache.TryGet(key.Value, out CachedScan cached))
            return cached;

        using SqliteCommand cmd = CreateCommand("SELECT FoundJson, RefCount, RefChars, ScannedWithParent FROM NodeScans WHERE Key = $k;");
        cmd.Parameters.AddWithValue("$k", key.Value);
        using SqliteDataReader reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        StoredFound[] stored = JsonSerializer.Deserialize<StoredFound[]>(reader.GetString(0), JsonOptions) ?? [];
        FoundReference[] hydrated = stored.Select(HydrateFound).ToArray();
        CachedScan scan = new(hydrated, reader.GetInt32(1), reader.GetInt64(2), reader.GetInt32(3) != 0);
        scanCache.Set(key.Value, scan);
        return scan;
    }

    public void PutScan(DependencyKey key, IReadOnlyList<FoundReference> found, int refCount, long refChars, bool scannedWithParent)
    {
        StoredFound[] compact = found.Select(DehydrateFound).ToArray();
        string json = JsonSerializer.Serialize(compact, JsonOptions);
        using SqliteCommand cmd = CreateCommand(@"
            INSERT INTO NodeScans (Key, FoundJson, RefCount, RefChars, ScannedWithParent)
            VALUES ($k, $j, $c, $ch, $swp)
            ON CONFLICT(Key) DO UPDATE SET
                FoundJson = excluded.FoundJson,
                RefCount = excluded.RefCount,
                RefChars = excluded.RefChars,
                ScannedWithParent = excluded.ScannedWithParent;");
        cmd.Parameters.AddWithValue("$k", key.Value);
        cmd.Parameters.AddWithValue("$j", json);
        cmd.Parameters.AddWithValue("$c", refCount);
        cmd.Parameters.AddWithValue("$ch", refChars);
        cmd.Parameters.AddWithValue("$swp", scannedWithParent ? 1 : 0);
        cmd.ExecuteNonQuery();
        scanCache.Set(key.Value, new CachedScan(found, refCount, refChars, scannedWithParent));
    }

    public IEnumerable<FoundReference> SnapshotCachedReferences()
    {
        foreach (CachedScan scan in scanCache.SnapshotValues())
        {
            if (scan.ScannedWithParent)
                continue;
            foreach (FoundReference found in WalkNestedFound(scan.Found))
                yield return found;
        }
    }

    private static IEnumerable<FoundReference> WalkNestedFound(IReadOnlyList<FoundReference> list)
    {
        foreach (FoundReference found in list)
        {
            yield return found;
            if (found.InHand?.Found is { Count: > 0 } nested)
            {
                foreach (FoundReference inner in WalkNestedFound(nested))
                    yield return inner;
            }
        }
    }

    public void InsertRef(Reference reference)
    {
        using SqliteCommand cmd = CreateCommand(@"
            INSERT OR IGNORE INTO Refs (FromKey, ToKey, FoundIn, Attribute, Line, AsWritten, Occurrence)
            VALUES ($f, $t, $fi, $a, $l, $aw, $o);");
        cmd.Parameters.AddWithValue("$f", reference.FromKey.Value);
        cmd.Parameters.AddWithValue("$t", reference.ToKey.Value);
        cmd.Parameters.AddWithValue("$fi", reference.FoundIn);
        cmd.Parameters.AddWithValue("$a", reference.Attribute);
        cmd.Parameters.AddWithValue("$l", reference.Line);
        cmd.Parameters.AddWithValue("$aw", reference.ReferenceAsWritten);
        cmd.Parameters.AddWithValue("$o", reference.Occurrence);
        cmd.ExecuteNonQuery();
    }

    public void InsertPageDep(DependencyKey pageKey, DependencyKey depKey, int depth, string appliesThrough)
    {
        using SqliteCommand cmd = CreateCommand(@"
            INSERT OR REPLACE INTO PageDeps (PageKey, DependencyKey, Depth, AppliesThrough)
            VALUES ($p, $d, $depth, $through);");
        cmd.Parameters.AddWithValue("$p", pageKey.Value);
        cmd.Parameters.AddWithValue("$d", depKey.Value);
        cmd.Parameters.AddWithValue("$depth", depth);
        cmd.Parameters.AddWithValue("$through", appliesThrough);
        cmd.ExecuteNonQuery();
    }

    public void InsertPageIncoming(DependencyKey pageKey, string toKey, string fromKey)
    {
        using SqliteCommand cmd = CreateCommand(@"
            INSERT OR IGNORE INTO PageIncoming (PageKey, ToKey, FromKey)
            VALUES ($p, $t, $f);");
        cmd.Parameters.AddWithValue("$p", pageKey.Value);
        cmd.Parameters.AddWithValue("$t", toKey);
        cmd.Parameters.AddWithValue("$f", fromKey);
        cmd.ExecuteNonQuery();
    }

    public void ClearPageTraversal(DependencyKey pageKey)
    {
        using SqliteCommand c1 = CreateCommand("DELETE FROM PageDeps WHERE PageKey = $p;");
        c1.Parameters.AddWithValue("$p", pageKey.Value);
        c1.ExecuteNonQuery();

        using SqliteCommand c2 = CreateCommand("DELETE FROM PageIncoming WHERE PageKey = $p;");
        c2.Parameters.AddWithValue("$p", pageKey.Value);
        c2.ExecuteNonQuery();

        SetPageStopped(pageKey, false);
    }

    public void ClearAllTraversal()
    {
        ExecuteNonQuery(@"
            DELETE FROM Refs;
            DELETE FROM PageDeps;
            DELETE FROM PageIncoming;
            UPDATE ListedPages SET Stopped = 0;");
    }

    public List<string> FindPagesReaching(IReadOnlyCollection<string> dirtyKeys)
    {
        if (dirtyKeys.Count == 0)
            return [];

        HashSet<string> affected = new(StringComparer.Ordinal);
        using SqliteCommand depCmd = CreateCommand("SELECT PageKey FROM PageDeps WHERE DependencyKey = $d;");
        SqliteParameter depParam = depCmd.Parameters.Add("$d", SqliteType.Text);
        using SqliteCommand pageCmd = CreateCommand("SELECT PageKey FROM ListedPages WHERE PageKey = $p;");
        SqliteParameter pageParam = pageCmd.Parameters.Add("$p", SqliteType.Text);

        foreach (string key in dirtyKeys)
        {
            depParam.Value = key;
            using (SqliteDataReader r = depCmd.ExecuteReader())
            {
                while (r.Read())
                    affected.Add(r.GetString(0));
            }

            pageParam.Value = key;
            using (SqliteDataReader r = pageCmd.ExecuteReader())
            {
                while (r.Read())
                    affected.Add(r.GetString(0));
            }
        }

        List<string> ordered = affected.ToList();
        ordered.Sort(StringComparer.Ordinal);
        return ordered;
    }

    public void FinalizeMaterialization(
        Func<WalkNode, string?> levelOf,
        Func<WalkNode, string?, Dependency> materializeDependency)
    {
        BeginBatch();
        try
        {
            ExecuteNonQuery(@"
                DELETE FROM UsedKeys;
                DELETE FROM ShownApart;
                DELETE FROM DepMeta;
                INSERT OR IGNORE INTO UsedKeys (Key) SELECT PageKey FROM ListedPages;
                INSERT OR IGNORE INTO UsedKeys (Key) SELECT DISTINCT ToKey FROM Refs;");

            ExecuteNonQuery(@"
                CREATE TEMP TABLE IF NOT EXISTS TempShownCandidates (
                    Key TEXT PRIMARY KEY COLLATE BINARY,
                    HolderKey TEXT NOT NULL COLLATE BINARY,
                    Level TEXT NOT NULL COLLATE BINARY,
                    DisplayUpper TEXT NOT NULL COLLATE BINARY,
                    Display TEXT NOT NULL,
                    Name TEXT NOT NULL,
                    SameIgnoreCase INTEGER NOT NULL
                );
                DELETE FROM TempShownCandidates;");

            using (SqliteCommand insertCand = CreateCommand(@"
                INSERT INTO TempShownCandidates (Key, HolderKey, Level, DisplayUpper, Display, Name, SameIgnoreCase)
                VALUES ($k, $h, $l, $du, $d, $n, $same);"))
            {
                SqliteParameter pk = insertCand.Parameters.Add("$k", SqliteType.Text);
                SqliteParameter ph = insertCand.Parameters.Add("$h", SqliteType.Text);
                SqliteParameter pl = insertCand.Parameters.Add("$l", SqliteType.Text);
                SqliteParameter pdu = insertCand.Parameters.Add("$du", SqliteType.Text);
                SqliteParameter pd = insertCand.Parameters.Add("$d", SqliteType.Text);
                SqliteParameter pn = insertCand.Parameters.Add("$n", SqliteType.Text);
                SqliteParameter psame = insertCand.Parameters.Add("$same", SqliteType.Integer);

                foreach (WalkNode node in StreamUsedNodes())
                {
                    if (node.HolderKey is null)
                        continue;

                    string? level = levelOf(node);
                    if (level is null)
                        continue;

                    string display = node.Display ?? node.Name;
                    pk.Value = node.Key.Value;
                    ph.Value = node.HolderKey.Value.Value;
                    pl.Value = level;
                    pdu.Value = display.ToUpperInvariant();
                    pd.Value = display;
                    pn.Value = node.Name;
                    psame.Value = string.Equals(display, node.Name, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                    insertCand.ExecuteNonQuery();
                }
            }

            ExecuteNonQuery(@"
                INSERT INTO ShownApart (Key, Shown)
                SELECT c.Key, c.Display || ' (' || c.Name || ')'
                FROM TempShownCandidates c
                JOIN (
                    SELECT HolderKey, Level, DisplayUpper
                    FROM TempShownCandidates
                    GROUP BY HolderKey, Level, DisplayUpper
                    HAVING COUNT(*) >= 2
                ) dup ON dup.HolderKey = c.HolderKey AND dup.Level = c.Level AND dup.DisplayUpper = c.DisplayUpper
                WHERE c.SameIgnoreCase = 0;
                DROP TABLE TempShownCandidates;");

            using SqliteCommand metaCmd = CreateCommand(@"
                INSERT INTO DepMeta (Key, Type, DisplayName, CleanName, ContainerKey)
                VALUES ($k, $t, $dn, $cn, $ck);");
            SqliteParameter mk = metaCmd.Parameters.Add("$k", SqliteType.Text);
            SqliteParameter mt = metaCmd.Parameters.Add("$t", SqliteType.Text);
            SqliteParameter mdn = metaCmd.Parameters.Add("$dn", SqliteType.Text);
            SqliteParameter mcn = metaCmd.Parameters.Add("$cn", SqliteType.Text);
            SqliteParameter mck = metaCmd.Parameters.Add("$ck", SqliteType.Text);

            foreach (WalkNode node in StreamUsedNodes())
            {
                string? shown = TryGetShownApart(node.Key.Value);
                Dependency dep = materializeDependency(node, shown);
                mk.Value = dep.Key.Value;
                mt.Value = dep.Type;
                mdn.Value = dep.DisplayName;
                mcn.Value = DependencyTables.CleanTreeLabel(dep.DisplayName, dep.Name, dep.Type);
                mck.Value = dep.ContainerKey?.Value ?? "";
                metaCmd.ExecuteNonQuery();
            }

            CommitBatch();
        }
        catch
        {
            try { activeTx?.Rollback(); }
            catch { }
            activeTx?.Dispose();
            activeTx = null;
            throw;
        }
    }

    public string? TryGetShownApart(string key)
    {
        using SqliteCommand cmd = CreateCommand("SELECT Shown FROM ShownApart WHERE Key = $k;");
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public (ReadState State, int DependencyCount)? TryGetListedPageOutcome(string pageKey)
    {
        // AnalysisExecutor invokes PageDependencyAnalysis.AnalyzeAsync across multiple worker threads concurrently;
        // serialize reads on the single SqliteConnection so concurrent readers never race on native handles.
        lock (dbGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using SqliteCommand cmd = CreateCommand(@"
                SELECT l.ReadState, l.Stopped, (SELECT COUNT(*) FROM PageDeps pd WHERE pd.PageKey = l.PageKey)
                FROM ListedPages l
                WHERE l.PageKey = $k;");
            cmd.Parameters.AddWithValue("$k", pageKey);
            using SqliteDataReader reader = cmd.ExecuteReader();
            if (!reader.Read())
                return null;

            ReadState state = reader.GetInt32(1) != 0 ? ReadState.TooLarge : (ReadState)reader.GetInt32(0);
            return (state, reader.GetInt32(2));
        }
    }

    public IEnumerable<WalkNode> StreamUsedNodes()
    {
        string? after = null;
        List<WalkNode> batch = new(256);
        while (true)
        {
            batch.Clear();
            using (SqliteCommand cmd = CreateCommand(after is null
                ? @"SELECT n.Key, n.Type, n.Origin, n.Name, n.Display, n.Folder, n.ReadLevel, n.State, n.ContainerKey,
                           n.HolderKey, n.TypeDetail, n.Upgradable, n.PathNamed, n.Listed, n.ListedUrl, n.PendingRead,
                           n.PendingJsLink, n.ScannedWithParent, n.ReferencesTruncated, n.WhereJson, n.FactsJson,
                           n.ListsJson, n.ColumnsJson
                    FROM UsedKeys u
                    JOIN Nodes n ON n.Key = u.Key
                    ORDER BY u.Key COLLATE BINARY LIMIT 256;"
                : @"SELECT n.Key, n.Type, n.Origin, n.Name, n.Display, n.Folder, n.ReadLevel, n.State, n.ContainerKey,
                           n.HolderKey, n.TypeDetail, n.Upgradable, n.PathNamed, n.Listed, n.ListedUrl, n.PendingRead,
                           n.PendingJsLink, n.ScannedWithParent, n.ReferencesTruncated, n.WhereJson, n.FactsJson,
                           n.ListsJson, n.ColumnsJson
                    FROM UsedKeys u
                    JOIN Nodes n ON n.Key = u.Key
                    WHERE u.Key > $after
                    ORDER BY u.Key COLLATE BINARY LIMIT 256;"))
            {
                if (after is not null)
                    cmd.Parameters.AddWithValue("$after", after);
                using SqliteDataReader reader = cmd.ExecuteReader();
                while (reader.Read())
                    batch.Add(ReadNode(reader));
            }

            if (batch.Count == 0)
                yield break;

            foreach (WalkNode node in batch)
                yield return node;
            after = batch[^1].Key.Value;
        }
    }

    public IEnumerable<ListedPage> StreamListedPageModels()
    {
        using SqliteCommand cmd = CreateCommand(@"
            SELECT PageKey, ListedUrl, Path, SiteUrl, WebUrl, PageType, ReadState, Stopped
            FROM ListedPages
            ORDER BY PageKey COLLATE BINARY;");
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ReadState state = reader.GetInt32(7) != 0 ? ReadState.TooLarge : (ReadState)reader.GetInt32(6);
            yield return new ListedPage(
                new DependencyKey(reader.GetString(0)),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                state);
        }
    }

    public IEnumerable<DependencyPageRow> StreamPageRows(Guid scanId)
    {
        using SqliteCommand cmd = CreateCommand(@"
            SELECT l.PageKey, l.SiteUrl, l.WebUrl, l.Path, l.PageType, l.ReadState, l.Stopped,
                   (SELECT COUNT(*) FROM PageDeps pd WHERE pd.PageKey = l.PageKey)
            FROM ListedPages l
            ORDER BY l.PageKey COLLATE BINARY;");
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string siteUrl = reader.GetString(1);
            string webUrl = reader.GetString(2);
            ReadState state = reader.GetInt32(6) != 0 ? ReadState.TooLarge : (ReadState)reader.GetInt32(5);
            yield return new DependencyPageRow(
                scanId,
                reader.GetString(0),
                string.IsNullOrWhiteSpace(siteUrl) ? WhereItLives.NotApplicable : siteUrl,
                string.IsNullOrWhiteSpace(webUrl) ? WhereItLives.NotApplicable : webUrl,
                reader.GetString(3),
                reader.GetString(4),
                state,
                reader.GetInt32(7));
        }
    }

    public IEnumerable<Reference> StreamReferences()
    {
        using SqliteCommand cmd = CreateCommand(@"
            SELECT FromKey, ToKey, FoundIn, Attribute, AsWritten, Line, Occurrence
            FROM Refs
            ORDER BY FromKey COLLATE BINARY, ToKey COLLATE BINARY, FoundIn COLLATE BINARY,
                     Attribute COLLATE BINARY, Line, AsWritten COLLATE BINARY, Occurrence;");
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
            yield return ReadReference(reader);
    }

    public IEnumerable<DependencyReferenceRow> StreamReferenceRows(Guid scanId)
    {
        using SqliteCommand cmd = CreateCommand(@"
            SELECT r.FromKey, r.ToKey, r.FoundIn, r.Attribute, r.AsWritten, r.Line, r.Occurrence,
                   f.DisplayName, t.DisplayName
            FROM Refs r
            JOIN DepMeta f ON f.Key = r.FromKey
            JOIN DepMeta t ON t.Key = r.ToKey
            ORDER BY r.FromKey COLLATE BINARY, r.ToKey COLLATE BINARY, r.FoundIn COLLATE BINARY,
                     r.Attribute COLLATE BINARY, r.Line, r.AsWritten COLLATE BINARY, r.Occurrence;");
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            Reference reference = ReadReference(reader);
            yield return new DependencyReferenceRow(
                scanId,
                DependencyTables.ReferenceKey(reference),
                reference.FromKey.Value,
                reference.ToKey.Value,
                reference.FoundIn,
                reference.Attribute,
                reference.ReferenceAsWritten,
                reference.Line > 0 ? reference.Line : null,
                reader.GetString(7),
                reader.GetString(8));
        }
    }

    public IEnumerable<PageDependency> StreamPageDependencies()
    {
        string? after = null;
        List<string> pageBatch = new(256);
        while (true)
        {
            pageBatch.Clear();
            using (SqliteCommand pagesCmd = CreateCommand(after is null
                ? "SELECT PageKey FROM ListedPages ORDER BY PageKey COLLATE BINARY LIMIT 256;"
                : "SELECT PageKey FROM ListedPages WHERE PageKey > $after ORDER BY PageKey COLLATE BINARY LIMIT 256;"))
            {
                if (after is not null)
                    pagesCmd.Parameters.AddWithValue("$after", after);
                using SqliteDataReader pageReader = pagesCmd.ExecuteReader();
                while (pageReader.Read())
                    pageBatch.Add(pageReader.GetString(0));
            }

            if (pageBatch.Count == 0)
                yield break;

            foreach (string pageKey in pageBatch)
            {
                foreach (PageDependency row in ResolvePageDependenciesForOnePage(pageKey))
                    yield return row;
            }

            after = pageBatch[^1];
        }
    }

    public IReadOnlyList<Reference> GetReferencesTo(DependencyKey key)
    {
        List<Reference> list = [];
        using SqliteCommand cmd = CreateCommand(@"
            SELECT FromKey, ToKey, FoundIn, Attribute, AsWritten, Line, Occurrence
            FROM Refs
            WHERE ToKey = $k
            ORDER BY FromKey COLLATE BINARY, ToKey COLLATE BINARY, FoundIn COLLATE BINARY,
                     Attribute COLLATE BINARY, Line, AsWritten COLLATE BINARY, Occurrence;");
        cmd.Parameters.AddWithValue("$k", key.Value);
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(ReadReference(reader));

        return list;
    }

    public IReadOnlyList<Reference> GetReferencesFrom(DependencyKey key)
    {
        List<Reference> list = [];
        using SqliteCommand cmd = CreateCommand(@"
            SELECT FromKey, ToKey, FoundIn, Attribute, AsWritten, Line, Occurrence
            FROM Refs
            WHERE FromKey = $k
            ORDER BY FromKey COLLATE BINARY, ToKey COLLATE BINARY, FoundIn COLLATE BINARY,
                     Attribute COLLATE BINARY, Line, AsWritten COLLATE BINARY, Occurrence;");
        cmd.Parameters.AddWithValue("$k", key.Value);
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(ReadReference(reader));

        return list;
    }

    private IEnumerable<PageDependency> ResolvePageDependenciesForOnePage(string pageKey)
    {
        List<(string DepKey, int Depth, string AppliesThrough)> rows = [];
        Dictionary<string, (int Depth, string AppliesThrough)> pageDepths = new(StringComparer.Ordinal);
        Dictionary<string, (string Type, string CleanName, string ContainerKey)> depMeta = new(StringComparer.Ordinal);

        using (SqliteCommand cmd = CreateCommand(@"
            SELECT pd.DependencyKey, pd.Depth, pd.AppliesThrough, m.Type, m.CleanName, m.ContainerKey
            FROM PageDeps pd
            LEFT JOIN DepMeta m ON m.Key = pd.DependencyKey
            WHERE pd.PageKey = $p
            ORDER BY pd.DependencyKey COLLATE BINARY;"))
        {
            cmd.Parameters.AddWithValue("$p", pageKey);
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string dk = reader.GetString(0);
                int depth = reader.GetInt32(1);
                string through = reader.GetString(2);
                rows.Add((dk, depth, through));
                pageDepths[dk] = (depth, through);
                if (!reader.IsDBNull(3))
                    depMeta[dk] = (reader.GetString(3), reader.GetString(4), reader.GetString(5));
            }
        }

        if (rows.Count == 0)
            yield break;

        Dictionary<string, List<string>> incoming = new(StringComparer.Ordinal);
        using (SqliteCommand incCmd = CreateCommand("SELECT ToKey, FromKey FROM PageIncoming WHERE PageKey = $p;"))
        {
            incCmd.Parameters.AddWithValue("$p", pageKey);
            using SqliteDataReader reader = incCmd.ExecuteReader();
            while (reader.Read())
            {
                string to = reader.GetString(0);
                string from = reader.GetString(1);
                if (!incoming.TryGetValue(to, out List<string>? froms))
                {
                    froms = [];
                    incoming[to] = froms;
                }

                froms.Add(from);
            }
        }

        DependencyKey pk = new(pageKey);
        foreach ((string dk, int depth, string through) in rows)
        {
            string parentKey = DependencyTables.ResolveParentKey(
                pageKey,
                dk,
                depth,
                through,
                pageDepths,
                incoming,
                depMeta);
            yield return new PageDependency(pk, new DependencyKey(dk), depth, through, new DependencyKey(parentKey));
        }
    }

    private static ListedPageEntry ReadListedPage(SqliteDataReader reader) => ReadListedPageAt(reader, 0);

    private static ListedPageEntry ReadListedPageAt(SqliteDataReader reader, int offset) =>
        new(
            new DependencyKey(reader.GetString(offset)),
            reader.GetString(offset + 1),
            reader.GetString(offset + 2),
            reader.IsDBNull(offset + 3) ? null : JsonSerializer.Deserialize<PageScope>(reader.GetString(offset + 3), JsonOptions),
            reader.GetString(offset + 4),
            reader.GetString(offset + 5),
            reader.GetString(offset + 6),
            (ReadState)reader.GetInt32(offset + 7),
            reader.GetInt32(offset + 8) != 0);

    private static Reference ReadReference(SqliteDataReader reader) =>
        new(
            new DependencyKey(reader.GetString(0)),
            new DependencyKey(reader.GetString(1)),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.GetInt32(6));

    private static WalkNode ReadNode(SqliteDataReader reader) =>
        new(
            new DependencyKey(reader.GetString(0)),
            reader.GetString(1),
            (Origin)reader.GetInt32(2),
            reader.GetString(3),
            reader.GetString(5),
            (ReadAs)reader.GetInt32(6))
        {
            Display = reader.IsDBNull(4) ? null : reader.GetString(4),
            State = (ReadState)reader.GetInt32(7),
            ContainerKey = reader.IsDBNull(8) ? null : new DependencyKey(reader.GetString(8)),
            HolderKey = reader.IsDBNull(9) ? null : new DependencyKey(reader.GetString(9)),
            TypeDetail = reader.IsDBNull(10) ? null : reader.GetString(10),
            Upgradable = reader.GetInt32(11) != 0,
            PathNamed = reader.GetInt32(12) != 0,
            Listed = reader.GetInt32(13) != 0,
            ListedUrl = reader.IsDBNull(14) ? null : reader.GetString(14),
            PendingRead = reader.GetInt32(15) != 0,
            PendingJsLink = reader.IsDBNull(16) ? null : reader.GetString(16),
            ScannedWithParent = reader.GetInt32(17) != 0,
            ReferencesTruncated = reader.GetInt32(18) != 0,
            Where = JsonSerializer.Deserialize<WhereItLives>(reader.GetString(19), JsonOptions) ?? WhereItLives.Unknown,
            Facts = JsonSerializer.Deserialize<SourceFacts>(reader.GetString(20), JsonOptions) ?? SourceFacts.None,
            Lists = reader.IsDBNull(21) ? [] : JsonSerializer.Deserialize<ListEntry[]>(reader.GetString(21), JsonOptions) ?? [],
            Columns = reader.IsDBNull(22) ? [] : JsonSerializer.Deserialize<ColumnEntry[]>(reader.GetString(22), JsonOptions) ?? []
        };

    private StoredFound DehydrateFound(FoundReference found) =>
        new(
            found.FoundIn,
            found.Type,
            found.AsWritten,
            found.Value,
            found.Attribute,
            found.Line,
            found.Occurrence,
            found.Key?.Value,
            found.Pattern?.Ordinal,
            found.InHand is null
                ? null
                : new StoredInHand(
                    found.InHand.State,
                    found.InHand.Facts,
                    found.InHand.ReferencesTruncated,
                    found.InHand.Found?.Select(DehydrateFound).ToArray() ?? []));

    private FoundReference HydrateFound(StoredFound stored) =>
        new(stored.FoundIn, stored.Type, stored.AsWritten)
        {
            Value = stored.Value,
            Attribute = stored.Attribute,
            Line = stored.Line,
            Occurrence = stored.Occurrence,
            Key = stored.Key is null ? null : new DependencyKey(stored.Key),
            Pattern = stored.PatternOrdinal is int ord && ord >= 0 && ord < patterns.All.Count
                ? patterns.All[ord]
                : null,
            InHand = stored.InHand is null
                ? null
                : new DependencyContent
                {
                    State = stored.InHand.State,
                    Facts = stored.InHand.Facts,
                    ReferencesTruncated = stored.InHand.ReferencesTruncated,
                    Found = stored.InHand.Found.Select(HydrateFound).ToArray()
                }
        };

    private SqliteCommand CreateCommand(string sql)
    {
        SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = activeTx;
        return cmd;
    }

    private void ExecuteNonQuery(string sql)
    {
        using SqliteCommand cmd = CreateCommand(sql);
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        lock (dbGate)
        {
            if (disposed)
                return;
            disposed = true;
            try
            {
                activeTx?.Dispose();
                activeTx = null;
                conn.Close();
                conn.Dispose();
            }
            finally
            {
                nodeCache.Clear();
                scanCache.Clear();
                scopeCache.Clear();
                DeleteSqliteFile(dbPath);
            }
        }
    }

    internal static string ResolveEphemeralDbPath(string? preferredDirectory, string prefix, bool allowParentFallback = false)
    {
        // Keep paths comfortably under Windows MAX_PATH (260) including -journal/-wal sidecar suffixes so native
        // sqlite3_open_v2 never fails with SQLite Error 14 on deep directories while staying on the target volume
        // whenever possible.
        const int maxWindowsDbPathLength = 240;
        string fileName = prefix + Guid.NewGuid().ToString("N")[..12] + ".db";
        if (!string.IsNullOrWhiteSpace(preferredDirectory) && Directory.Exists(preferredDirectory))
        {
            string fullPreferred = Path.GetFullPath(preferredDirectory);
            string candidate = Path.Combine(fullPreferred, fileName);
            if (!OperatingSystem.IsWindows() || candidate.Length <= maxWindowsDbPathLength)
                return candidate;

            if (allowParentFallback)
            {
                string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(fullPreferred));
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
                {
                    string parentCandidate = Path.Combine(parent, fileName);
                    if (parentCandidate.Length <= maxWindowsDbPathLength)
                        return parentCandidate;
                }
            }
        }

        return Path.Combine(Path.GetTempPath(), fileName);
    }

    internal static void DeleteSqliteFile(string path)
    {
        foreach (string candidate in new[] { path, path + "-journal", path + "-wal", path + "-shm" })
        {
            try
            {
                if (File.Exists(candidate))
                    File.Delete(candidate);
            }
            catch
            {
            }
        }
    }

    private sealed record StoredFound(
        string FoundIn,
        string Type,
        string AsWritten,
        string Value,
        string Attribute,
        int Line,
        int Occurrence,
        string? Key,
        int? PatternOrdinal,
        StoredInHand? InHand);

    private sealed record StoredInHand(
        ReadState State,
        SourceFacts Facts,
        bool ReferencesTruncated,
        StoredFound[] Found);
}
