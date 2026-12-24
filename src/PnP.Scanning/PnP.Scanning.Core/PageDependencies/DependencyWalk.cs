#nullable enable
namespace PnP.Scanning.Core.PageDependencies;

/// <summary>
/// Walks the listed pages and everything they are built from. One loop handles every type of dependency: what
/// differs by type is a row of <see cref="DependencyTypeTable"/>, and where references are found is the reference
/// patterns. The walk reads only through <see cref="IDependencySource"/>, so collection and analysis run the same code.
/// </summary>
/// <remarks>
/// Each dependency is read once and scanned once for the whole run, however many listed pages reach it, and it is
/// scanned as soon as it is read: the walk keeps what it found, not the text it read. Each listed page is then walked
/// breadth first over those scans, which gives its depth and what each dependency applies through.
/// A file first read for its facts and later asked for its text is read again and the pages are walked again, so the
/// result does not depend on the order of the page list.
/// </remarks>
internal sealed class DependencyWalk
{
    private readonly IDependencySource source;
    private readonly ReferencePatterns patterns;
    private readonly WalkLimits limits;
    private readonly Dictionary<DependencyKey, Entry> entries = new();
    private readonly HashSet<Reference> references = [];
    private readonly List<PageDependency> pageDependencies = [];
    private readonly Dictionary<DependencyKey, Dictionary<string, List<string>>> incomingByPage = new();
    private readonly HashSet<DependencyKey> stopped = [];
    private List<PageScope> scopes = [];
    private bool changed;

    /// <summary>Prepares a walk over a source.</summary>
    /// <param name="source">Where everything is read from.</param>
    /// <param name="patterns">The reference patterns; the embedded ones when null.</param>
    /// <param name="limits">The limits; the defaults when null.</param>
    internal DependencyWalk(IDependencySource source, ReferencePatterns? patterns = null, WalkLimits? limits = null)
    {
        this.source = source;
        this.patterns = patterns ?? ReferencePatterns.Embedded;
        this.limits = limits ?? WalkLimits.Default;
    }

    /// <summary>Walks the listed pages, given as absolute URLs. A page listed twice is walked once.</summary>
    /// <exception cref="ArgumentException">A URL is not an absolute http or https URL.</exception>
    internal async Task<DependencyGraph> RunAsync(IEnumerable<string> pageUrls, CancellationToken cancellationToken)
    {
        List<ListedUrl> listed = [];
        foreach (string url in pageUrls)
        {
            PageAddress page = PageAddress.Of(url) ??
                throw new ArgumentException($"'{url}' is not an absolute page URL.", nameof(pageUrls));
            listed.Add(new ListedUrl(page.Key, url.Trim(), page.Path));
        }

        // A page listed twice, also with another case, is walked once, under its ordinal-first spelling.
        listed = listed.GroupBy(page => page.Key)
            .Select(group => group.OrderBy(page => page.Url, StringComparer.Ordinal).First())
            .OrderBy(page => page.Key)
            .ToList();

        // Every listed page is read first: a reference to a listed page then meets it, and the site collections of
        // the listed pages are known before any path is placed.
        foreach (ListedUrl page in listed)
            await ReachPageAsync(page, cancellationToken);

        scopes = listed.Select(page => entries[page.Key].Content.Scope).OfType<PageScope>()
            .DistinctBy(scope => (scope.Host.ToLowerInvariant(), scope.SitePath.ToLowerInvariant()))
            .OrderBy(scope => scope.Host, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(scope => scope.SitePath.Length)
            .ThenBy(scope => scope.SitePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        do
        {
            changed = false;
            references.Clear();
            pageDependencies.Clear();
            incomingByPage.Clear();
            stopped.Clear();
            foreach (ListedUrl page in listed)
                await TraverseAsync(entries[page.Key], cancellationToken);
        }
        while (changed);

        return Build(listed);
    }

    /// <summary>
    /// Whether the walk holds the text, properties or structure of anything it read, what it read holds inside
    /// included. It lets them go as soon as it has scanned a read.
    /// </summary>
    internal bool HoldsText() => entries.Values.Any(entry => Holds(entry.Content));

    private static bool Holds(DependencyContent content) =>
        content.Markup is not null || content.Properties is not null || content.Structure.Count > 0 ||
        content.Found?.Any(found => found.InHand is { } inHand && Holds(inHand)) == true;

    /// <summary>Every reference the walk holds from what it read, what it read holds inside included.</summary>
    internal IEnumerable<FoundReference> HeldReferences()
    {
        HashSet<DependencyContent> seen = new(ReferenceEqualityComparer.Instance);
        foreach (Entry entry in entries.Values)
        {
            foreach (FoundReference found in Held(entry.Content, seen))
                yield return found;
        }
    }

    private static IEnumerable<FoundReference> Held(DependencyContent content, HashSet<DependencyContent> seen)
    {
        if (!seen.Add(content) || content.Found is null)
            yield break;

        foreach (FoundReference found in content.Found)
        {
            yield return found;
            if (found.InHand is DependencyContent inHand)
            {
                foreach (FoundReference nested in Held(inHand, seen))
                    yield return nested;
            }
        }
    }

    private async Task ReachPageAsync(ListedUrl page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DependencyContent content = Scanned(await source.ReadAsync(page.Key, ReadAs.Page, cancellationToken));
        PageScope? scope = content.Scope;
        entries[page.Key] = new Entry(
            page.Key, DependencyTypes.Page, Origin.Page, page.Path, PathLocator.Folder(page.Path), ReadAs.Page, content)
        {
            Where = new WhereItLives(scope?.SiteUrl ?? "", scope?.WebUrl ?? "", "", page.Path, ""),
            ContainerKey = scope?.LibraryKey,
            Listed = true,
            ListedUrl = page.Url
        };
    }

    // Breadth first from one listed page over the scans of the run.
    private async Task TraverseAsync(Entry page, CancellationToken cancellationToken)
    {
        PageScope? scope = page.Content.Scope;
        HashSet<DependencyKey> reached = [page.Key];
        Dictionary<string, List<string>> pageIncoming = new(StringComparer.Ordinal);
        incomingByPage[page.Key] = pageIncoming;
        Queue<(Entry Holder, int Depth, string Through)> queue = new();
        queue.Enqueue((page, 0, DependencyTypes.Page));
        int pageReferences = 0;
        long pageReferenceChars = 0;
        (int pageRetainedRefs, long pageRetainedChars) = CountScan(page.Content);

        while (queue.Count > 0)
        {
            (Entry holder, int depth, string through) = queue.Dequeue();
            if (holder != page && !holder.ScannedWithParent)
            {
                if (pageRetainedRefs > limits.ReferencesPerPage || pageRetainedChars > limits.ReferenceCharsPerPage)
                {
                    stopped.Add(page.Key);
                    continue;
                }

                await EnsureReadAsync(holder, cancellationToken);
                (int holderRefs, long holderChars) = CountScan(holder.Content);
                pageRetainedRefs += holderRefs;
                pageRetainedChars += holderChars;
            }
            else
            {
                await EnsureReadAsync(holder, cancellationToken);
            }

            if (holder.Content.ReferencesTruncated)
                stopped.Add(page.Key);

            foreach (FoundReference found in Scan(holder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int refChars = ReferenceChars(found);
                if (pageReferences >= limits.ReferencesPerPage || pageReferenceChars + refChars > limits.ReferenceCharsPerPage)
                {
                    stopped.Add(page.Key);
                    return;
                }

                pageReferences++;
                pageReferenceChars += refChars;

                Target? target = await LocateAsync(found, holder, scope, cancellationToken);
                if (target is null)
                    continue;

                bool seen = reached.Contains(target.Key);
                if (!seen && reached.Count > limits.DependenciesPerPage)
                {
                    stopped.Add(page.Key);
                    return;
                }

                Entry entry = await ReachAsync(target, cancellationToken, eagerRead: false);
                if (!pageIncoming.TryGetValue(entry.Key.Value, out List<string>? incomingFroms))
                {
                    incomingFroms = [];
                    pageIncoming[entry.Key.Value] = incomingFroms;
                }

                incomingFroms.Add(holder.Key.Value);
                references.Add(new Reference(
                    holder.Key, entry.Key, found.FoundIn, found.Attribute, found.AsWritten, found.Line, found.Occurrence));
                if (seen)
                    continue;

                reached.Add(entry.Key);
                string next = through == DependencyTypes.Page && DependencyTypeTable.Get(entry.Type).Shared
                    ? entry.Type
                    : through;
                pageDependencies.Add(new PageDependency(page.Key, entry.Key, depth + 1, next));

                // Another listed page is recorded, not followed.
                if (!entry.Listed)
                    queue.Enqueue((entry, depth + 1, next));
            }
        }
    }

    private async Task EnsureReadAsync(Entry entry, CancellationToken cancellationToken)
    {
        if (!entry.PendingRead)
            return;

        entry.PendingRead = false;
        if (entry.PendingJsLink is string jsLink)
        {
            entry.PendingJsLink = null;
            entry.Content = Scanned(entry.Content with
            {
                Properties = new PropertyBag(
                    FoundInValues.ListSchema,
                    "Column",
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["JSLink"] = jsLink })
            });
            return;
        }

        entry.Content = Scanned(await source.ReadAsync(entry.Key, entry.Read, cancellationToken));
    }

    // What a dependency holds: what was found when it was read.
    private IReadOnlyList<FoundReference> Scan(Entry holder)
    {
        if (holder.Content.Found is null)
            holder.Content = Scanned(holder.Content);
        return holder.Content.Found ?? [];
    }

    // Scans what a read gave as soon as it is read, complete or not: a read that is not complete gives only what it
    // could read, such as a listed page whose file was read and whose web parts were not, and its state says that the
    // rest is not known. What it holds inside, such as the properties of its web parts and their HTML content, is
    // scanned with it under the same per-read reference budget. Its text, properties and structure are then let go, so
    // the walk keeps what it found (bounded by WalkLimits), not what it read, and holds the text of one read at a time.
    private DependencyContent Scanned(DependencyContent content) =>
        content.Found is not null
            ? content
            : Scanned(content, new ScanBudget(limits.ReferencesPerPage, limits.ReferenceCharsPerPage));

    private DependencyContent Scanned(DependencyContent content, ScanBudget budget)
    {
        if (content.Found is not null)
            return content;

        List<FoundReference> found = [];
        Dictionary<(string, string, string, string, int), int> written = new();
        bool truncated = false;

        void Collect(IEnumerable<FoundReference> items)
        {
            foreach (FoundReference one in items)
            {
                if (!budget.TryTake(ReferenceChars(one)))
                {
                    truncated = true;
                    break;
                }

                (string, string, string, string, int) alike = (one.FoundIn, one.Type, one.Attribute, one.AsWritten, one.Line);
                int occurrence = written.GetValueOrDefault(alike) + 1;
                written[alike] = occurrence;
                DependencyContent? inHand = one.InHand is null ? null : Scanned(one.InHand, budget);
                if (inHand?.ReferencesTruncated == true)
                    truncated = true;

                found.Add(one with { Occurrence = occurrence, InHand = inHand });
                if (budget.Exceeded)
                {
                    truncated = true;
                    break;
                }
            }
        }

        if (content.Structure.Count > 0 && !budget.Exceeded)
            Collect(content.Structure);
        if (!string.IsNullOrEmpty(content.Markup) && !budget.Exceeded)
            Collect(MarkupScanner.Scan(content.Markup, patterns));
        if (content.Properties is not null && !budget.Exceeded)
            Collect(PropertyScanner.Scan(content.Properties, patterns));

        ReadState state = truncated && content.State == ReadState.Complete ? ReadState.TooLarge : content.State;
        return content with
        {
            State = state,
            Markup = null,
            Properties = null,
            Structure = [],
            Found = found,
            ReferencesTruncated = truncated || content.ReferencesTruncated
        };
    }

    private static int ReferenceChars(FoundReference found) =>
        found.AsWritten.Length +
        (ReferenceEquals(found.Value, found.AsWritten) ? 0 : found.Value.Length) +
        found.Attribute.Length +
        found.FoundIn.Length;

    private static (int Count, long Chars) CountScan(DependencyContent content)
    {
        int count = 0;
        long chars = 0;
        if (content.Found is not { Count: > 0 } found)
            return (0, 0);

        foreach (FoundReference one in found)
        {
            count++;
            chars += ReferenceChars(one);
            if (one.InHand is DependencyContent inHand)
            {
                (int nestedCount, long nestedChars) = CountScan(inHand);
                count += nestedCount;
                chars += nestedChars;
            }
        }

        return (count, chars);
    }

    private sealed class ScanBudget(int maxReferences, int maxChars)
    {
        private int count;
        private long chars;

        internal bool Exceeded { get; private set; }

        internal bool TryTake(int referenceChars)
        {
            if (Exceeded || count >= maxReferences || chars + referenceChars > maxChars)
            {
                Exceeded = true;
                return false;
            }

            count++;
            chars += referenceChars;
            return true;
        }
    }

    // Finds the key of what a reference names. Null means the reference names nothing the walk can locate: an anchor,
    // a script, an expression, or a reference relative to a page that could not be read.
    private async Task<Target?> LocateAsync(
        FoundReference found, Entry holder, PageScope? scope, CancellationToken cancellationToken)
    {
        DependencyTypeEntry type = DependencyTypeTable.Get(found.Type);
        if (found.Key is DependencyKey given)
            return Given(found, type, given, scope);

        switch (type.Address)
        {
            case AddressForm.Inside:
                return Inside(found, type, holder);
            case AddressForm.HandlerType:
            case AddressForm.AssemblyName:
                return Code(found, type.Address == AddressForm.HandlerType);
        }

        if (scope is null)
            return null;

        return type.Address switch
        {
            AddressForm.Path => OnPath(found, holder, scope),
            AddressForm.ListReference => await ListAsync(found, scope, cancellationToken),
            AddressForm.PageLibraryColumn => await ColumnAsync(found, scope, cancellationToken),
            AddressForm.PageWebNavigation => await NavigationAsync(found, scope, cancellationToken),
            _ => null
        };
    }

    // The web, list or site collection a dependency is stored in, keyed by the source.
    private static Target Given(FoundReference found, DependencyTypeEntry type, DependencyKey key, PageScope? scope)
    {
        string siteUrl = scope?.SiteUrl ?? "";
        string webUrl = scope?.WebUrl ?? "";
        WhereItLives where = found.Type switch
        {
            DependencyTypes.SiteCollection => new WhereItLives(siteUrl, "", "", "", ""),
            DependencyTypes.Web => new WhereItLives(siteUrl, webUrl, "", "", ""),
            DependencyTypes.ListOrLibrary => new WhereItLives(siteUrl, webUrl, found.AsWritten, "", ""),
            _ => new WhereItLives("", "", "", found.AsWritten, "")
        };
        DependencyKey? container = found.Type switch
        {
            DependencyTypes.Web => scope?.SiteKey,
            DependencyTypes.ListOrLibrary => scope?.WebKey,
            _ => null
        };

        // What a site collection holds resolves against its own root, whichever listed page reached it first.
        string folder = found.Type == DependencyTypes.SiteCollection ? scope?.SitePath ?? "" : scope?.WebPath ?? "";
        return new Target(key, found.Type, Origin.Site, found.AsWritten, folder, type.Read, where)
        {
            ContainerKey = container,
            Content = found.InHand
        };
    }

    // Something held inside the dependency that names it.
    private static Target? Inside(FoundReference found, DependencyTypeEntry type, Entry holder)
    {
        string id = found.Value.Trim();
        if (id.Length == 0)
            return null;

        string? detail = found.Type == DependencyTypes.HtmlContent
            ? holder.Type == DependencyTypes.Page ? "Page body" : holder.Content.Facts.TypeDetail ?? holder.TypeDetail
            : null;
        return new Target(
            holder.Key.Child(type.Segment, id),
            found.Type,
            holder.Type == DependencyTypes.Page ? Origin.Page : holder.Origin,
            id,
            holder.Folder,
            ReadAs.None,
            WhereItLives.Unknown)
        {
            ContainerKey = holder.Key,
            Content = found.InHand ?? new DependencyContent(),
            TypeDetail = detail,
            Holder = holder,
            Display = found.InHand?.Facts.DisplayName ?? id
        };
    }

    // A page handler or assembly: code of SharePoint, recorded by name and never read.
    private static Target? Code(FoundReference found, bool handler)
    {
        string name = found.Value.Split(',')[0].Trim();
        if (name.Length == 0)
            return null;

        return new Target(
            handler ? DependencyKey.Handler(name) : DependencyKey.Assembly(name),
            found.Type,
            Origin.SharePoint,
            name,
            "",
            ReadAs.None,
            new WhereItLives("", "", WhereItLives.SharePoint, name, ""));
    }

    // A path or URL: a file of the tenant, a file of SharePoint, or an address on another host.
    private Target? OnPath(FoundReference found, Entry holder, PageScope scope)
    {
        PathTarget? path = PathLocator.Locate(
            found.Value, holder.Folder, found.Pattern?.Under, scope, found.Pattern?.Decoded == true);
        if (path is null)
            return null;

        if (path.Origin == Origin.External)
        {
            return new Target(
                DependencyKey.External(path.Path), found.Type, Origin.External, path.Path, "", ReadAs.None,
                new WhereItLives("", "", WhereItLives.OtherHosts, path.Path, "")) { PathNamed = true };
        }

        if (path.Origin == Origin.SharePoint)
        {
            return new Target(
                DependencyKey.SharePoint(path.Path), found.Type, Origin.SharePoint, path.Path, "", ReadAs.None,
                new WhereItLives("", "", WhereItLives.SharePoint, path.Path, "")) { PathNamed = true };
        }

        // A directive can name a master page or a user control without saying which: the file name says.
        string type = found.Type;
        if (type is DependencyTypes.MasterPage or DependencyTypes.UserControl)
        {
            if (path.Path.EndsWith(".master", StringComparison.OrdinalIgnoreCase))
                type = DependencyTypes.MasterPage;
            else if (path.Path.EndsWith(".ascx", StringComparison.OrdinalIgnoreCase))
                type = DependencyTypes.UserControl;
        }

        ReadAs read = DependencyTypeTable.Get(type).Read;
        if (found.Pattern?.ReadsText == true && read == ReadAs.FileFacts &&
            !path.Path.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase))
            read = ReadAs.FileText;

        return new Target(
            DependencyKey.File(scope.Host, path.Path), type, Origin.Site, path.Path, PathLocator.Folder(path.Path), read,
            new WhereItLives(SiteFor(scope.Host, path.Path), "", "", path.Path, ""))
        {
            Upgradable = true,
            PathNamed = true
        };
    }

    // A list named by id, title or URL in the listed page's web.
    private async Task<Target?> ListAsync(FoundReference found, PageScope scope, CancellationToken cancellationToken)
    {
        string value = found.Value.Trim().Trim('{', '}').Trim();
        if (value.Length == 0)
            return null;

        WhereItLives where = new(scope.SiteUrl, scope.WebUrl, "", "", "");
        if (Guid.TryParse(value, out Guid id))
        {
            return id == Guid.Empty
                ? null
                : new Target(
                    DependencyKey.List(scope.SiteId, scope.WebId, id), DependencyTypes.ListOrLibrary, Origin.Site, value,
                    scope.WebPath, ReadAs.ListSchema, where) { ContainerKey = scope.WebKey };
        }

        Entry web = await ReachAsync(WebOf(scope), cancellationToken);
        bool isServerRelative = value.StartsWith('/');
        string decoded = value.Contains('%') ? Uri.UnescapeDataString(value) : value;
        string decodedTarget = isServerRelative
            ? decoded.TrimEnd('/')
            : (scope.WebPath.TrimEnd('/') + "/" + decoded).TrimEnd('/');
        string rawTarget = isServerRelative
            ? value.TrimEnd('/')
            : (scope.WebPath.TrimEnd('/') + "/" + value).TrimEnd('/');

        // 1. Exact literal title match (never percent-decoded).
        ListEntry? match = web.Content.Lists.FirstOrDefault(list =>
            string.Equals(list.Title, value, StringComparison.OrdinalIgnoreCase));
        // 2. Single-decoded URL match so "%20" resolves to " " and "%2520" resolves to literal "%20".
        match ??= web.Content.Lists.FirstOrDefault(list =>
            string.Equals(list.Url.TrimEnd('/'), decodedTarget, StringComparison.OrdinalIgnoreCase));
        // 3. Raw URL fallback when markup wrote an unencoded literal '%' (only if no decoded library matched).
        if (match is null && !string.Equals(rawTarget, decodedTarget, StringComparison.Ordinal))
        {
            match = web.Content.Lists.FirstOrDefault(list =>
                string.Equals(list.Url.TrimEnd('/'), rawTarget, StringComparison.OrdinalIgnoreCase));
        }

        if (match is not null)
        {
            return new Target(
                DependencyKey.List(scope.SiteId, scope.WebId, match.Id), DependencyTypes.ListOrLibrary, Origin.Site,
                match.Title, scope.WebPath, ReadAs.ListSchema, where) { ContainerKey = scope.WebKey };
        }

        // A list the web does not have is a dependency of its own, keyed by what was written.
        ReadState state = web.Content.State == ReadState.Complete ? ReadState.Missing : web.Content.State;
        return new Target(
            DependencyKey.NamedList(scope.SiteId, scope.WebId, value), DependencyTypes.ListOrLibrary, Origin.Site, value,
            scope.WebPath, ReadAs.None, where with { Location = value })
        {
            ContainerKey = scope.WebKey,
            Content = DependencyContent.Answer(state)
        };
    }

    // A column of the library that holds the listed page. SharePoint finds the column a control names by its internal
    // name or id, else by its title; among columns with that title, the ordinal-first internal name is taken.
    private async Task<Target?> ColumnAsync(FoundReference found, PageScope scope, CancellationToken cancellationToken)
    {
        string value = found.Value.Trim();
        if (value.Length == 0)
            return null;

        if (scope.LibraryKey is not DependencyKey libraryKey)
        {
            return new Target(
                scope.WebKey.Child("column", value), DependencyTypes.Column, Origin.Site, value, scope.WebPath,
                ReadAs.None, new WhereItLives(scope.SiteUrl, scope.WebUrl, "", value, ""))
            {
                ContainerKey = scope.WebKey,
                Content = DependencyContent.Answer(ReadState.Missing)
            };
        }

        Entry library = await ReachAsync(LibraryOf(scope, libraryKey), cancellationToken);
        string id = value.Trim('{', '}');
        ColumnEntry? column = library.Content.Columns.FirstOrDefault(entry =>
                                  string.Equals(entry.InternalName, value, StringComparison.OrdinalIgnoreCase) ||
                                  Guid.TryParse(id, out Guid named) && entry.Id == named) ??
                              library.Content.Columns
                                  .Where(entry => string.Equals(entry.Title, value, StringComparison.OrdinalIgnoreCase))
                                  .OrderBy(entry => entry.InternalName, StringComparer.Ordinal)
                                  .FirstOrDefault();
        string name = column?.InternalName ?? value;
        DependencyContent content = column is not null
            ? new DependencyContent
            {
                Facts = new SourceFacts { DisplayName = column.Title, TypeDetail = column.ColumnType, Id = column.Id.ToString("D") }
            }
            : DependencyContent.Answer(
                library.Content.State == ReadState.Complete ? ReadState.Missing : library.Content.State);
        return new Target(
            libraryKey.Child("column", name), DependencyTypes.Column, Origin.Site, name, scope.WebPath, ReadAs.None,
            WhereItLives.Unknown)
        {
            ContainerKey = libraryKey,
            Content = content,
            PendingJsLink = string.IsNullOrWhiteSpace(column?.JSLink) ? null : column.JSLink,
            Holder = library,
            Display = column?.Title ?? name
        };
    }

    // A navigation menu of the listed page's web: it shows the navigation of the web it renders in.
    private async Task<Target?> NavigationAsync(FoundReference found, PageScope scope, CancellationToken cancellationToken)
    {
        string value = found.Value.Trim();
        if (value.Length == 0)
            return null;

        Entry web = await ReachAsync(WebOf(scope), cancellationToken);
        return new Target(
            scope.WebKey.Child("navigation", value), DependencyTypes.NavigationMenu, Origin.Site, value, scope.WebPath,
            ReadAs.None, new WhereItLives(scope.SiteUrl, scope.WebUrl, WhereItLives.Navigation, value, ""))
        {
            ContainerKey = scope.WebKey,
            Content = DependencyContent.Answer(web.Content.State)
        };
    }

    private static Target WebOf(PageScope scope) =>
        new(scope.WebKey, DependencyTypes.Web, Origin.Site, scope.WebUrl, scope.WebPath, ReadAs.Web,
            new WhereItLives(scope.SiteUrl, scope.WebUrl, "", "", "")) { ContainerKey = scope.SiteKey };

    private static Target LibraryOf(PageScope scope, DependencyKey key) =>
        new(key, DependencyTypes.ListOrLibrary, Origin.Site, "", scope.WebPath, ReadAs.ListSchema,
            new WhereItLives(scope.SiteUrl, scope.WebUrl, "", "", "")) { ContainerKey = scope.WebKey };

    // The one method that registers or reads a dependency. A key is read at most once for its read level; only a
    // file's read can grow, from its facts to its text. When eagerRead is false (child discovery during BFS), reading
    // and scanning are deferred until the entry is dequeued so an oversized wide level cannot allocate millions of
    // references before the page budget stops traversal.
    private async Task<Entry> ReachAsync(Target target, CancellationToken cancellationToken, bool eagerRead = true)
    {
        if (entries.TryGetValue(target.Key, out Entry? known))
        {
            // References that differ only in case, or that name a list by id and by title, name one dependency. The
            // name chosen does not depend on which page came first. A file named another way resolves its own
            // references against the new folder, so the pages are walked again.
            if (!known.Listed && Better(target.Name, known.Name))
            {
                known.Name = target.Name;
                if (known.PathNamed && known.Origin == Origin.Site)
                {
                    known.Folder = PathLocator.Folder(target.Name);
                    changed = true;
                }
            }

            if (target.Display is not null && (known.Display is null || Better(target.Display, known.Display)))
                known.Display = target.Display;

            if (DependencyTypeTable.Rank(target.Type) < DependencyTypeTable.Rank(known.Type))
            {
                known.Type = target.Type;
                changed = true;
            }

            if (known.Upgradable && Strength(target.Read) > Strength(known.Read))
            {
                known.Read = target.Read;
                known.PendingRead = true;
                changed = true;
            }

            if (eagerRead)
                await EnsureReadAsync(known, cancellationToken);

            return known;
        }

        bool defer = !eagerRead &&
            (target.PendingJsLink is not null || (target.Content is null && target.Read != ReadAs.None));
        DependencyContent content = target.PendingJsLink is not null
            ? target.Content!
            : defer
                ? DependencyContent.NotRequested
                : Scanned(target.Content ?? (target.Read == ReadAs.None
                    ? DependencyContent.NotRequested
                    : await source.ReadAsync(target.Key, target.Read, cancellationToken)));
        Entry entry = new(target.Key, target.Type, target.Origin, target.Name, target.Folder, target.Read, content)
        {
            Where = target.Where,
            ContainerKey = target.ContainerKey,
            TypeDetail = target.TypeDetail,
            Upgradable = target.Upgradable,
            PathNamed = target.PathNamed,
            Holder = target.Holder,
            Display = target.Display,
            PendingRead = target.PendingJsLink is not null || defer,
            PendingJsLink = target.PendingJsLink,
            ScannedWithParent = target.Content is not null && target.PendingJsLink is null
        };
        if (eagerRead)
            await EnsureReadAsync(entry, cancellationToken);
        entries[target.Key] = entry;
        return entry;
    }

    // Whether a name is a better choice than another: a name beats an id, an id beats nothing, and otherwise the
    // ordinal-first spelling wins.
    private static bool Better(string candidate, string current)
    {
        int rank = NameRank(candidate).CompareTo(NameRank(current));
        return rank < 0 || rank == 0 && string.CompareOrdinal(candidate, current) < 0;
    }

    private static int NameRank(string name) =>
        string.IsNullOrWhiteSpace(name) ? 2 : Guid.TryParse(name.Trim('{', '}'), out _) ? 1 : 0;

    private static int Strength(ReadAs read) => read switch
    {
        ReadAs.FileFacts => 1,
        ReadAs.FileText => 2,
        _ => 0
    };

    private static bool IsPart(string type) =>
        type is DependencyTypes.WebPartZone or DependencyTypes.WebPart or DependencyTypes.HtmlContent;

    // Where a dependency lives: what its read says, else where the walk placed it. Something held inside another
    // dependency is placed from where that one lives when the walk ends, so the order of the pages does not matter. It
    // shows under the name it is shown apart by, when it has one.
    private static WhereItLives WhereOf(Entry entry, IReadOnlyDictionary<Entry, string> shown)
    {
        WhereItLives placed;
        if (entry.Holder is Entry holder)
        {
            WhereItLives at = WhereOf(holder, shown);
            string display = shown.GetValueOrDefault(entry) ?? entry.Display ?? entry.Name;
            placed = entry.Type switch
            {
                DependencyTypes.WebPartZone or DependencyTypes.WebPart or DependencyTypes.HtmlContent =>
                    at with { Part = IsPart(holder.Type) ? at.Part : display },
                DependencyTypes.WebSetting => at with { Location = WhereItLives.WebSettings, Item = display, Part = "" },
                DependencyTypes.Feature => at with { Location = WhereItLives.Features, Item = display, Part = "" },
                DependencyTypes.CustomAction when holder.Type == DependencyTypes.ListOrLibrary =>
                    at with { Item = display, Part = "" },
                DependencyTypes.CustomAction => at with { Location = WhereItLives.CustomActions, Item = display, Part = "" },
                DependencyTypes.NavigationMenu => at with { Location = WhereItLives.Navigation, Item = display, Part = "" },
                _ => at with { Item = display, Part = "" }
            };
        }
        else if (entry.PathNamed)
        {
            placed = entry.Where with { Item = entry.Name };
        }
        else if (entry.Type == DependencyTypes.ListOrLibrary)
        {
            placed = entry.Where with { Location = NameRank(entry.Name) == 0 ? entry.Name : "" };
        }
        else
        {
            placed = entry.Where;
        }

        SourceFacts facts = entry.Content.Facts;
        return new WhereItLives(
            facts.SiteUrl ?? placed.SiteUrl,
            facts.WebUrl ?? placed.WebUrl,
            facts.Location ?? placed.Location,
            facts.Item ?? placed.Item,
            facts.Part ?? placed.Part);
    }

    // Things held in one dependency that would show at the same level of where they live under the same name, such as
    // two web parts of a page with the same title, also show their id or internal name, so that where each lives names
    // it alone. Names are compared without regard to case, as Power BI groups them. The name a read gives is kept.
    private static Dictionary<Entry, string> ShownApart(IEnumerable<Entry> used)
    {
        Dictionary<Entry, string> shown = new();
        IEnumerable<IGrouping<(DependencyKey, string, string), Entry>> alike = used
            .Where(entry => entry.Holder is not null && LevelOf(entry) is not null)
            .GroupBy(entry => (entry.Holder!.Key, LevelOf(entry)!, (entry.Display ?? entry.Name).ToUpperInvariant()));
        foreach (IGrouping<(DependencyKey, string, string), Entry> same in alike)
        {
            if (same.Count() < 2)
                continue;

            foreach (Entry entry in same)
            {
                string display = entry.Display ?? entry.Name;
                if (!string.Equals(display, entry.Name, StringComparison.OrdinalIgnoreCase))
                    shown[entry] = $"{display} ({entry.Name})";
            }
        }

        return shown;
    }

    // The level of where it lives that something held in another dependency fills with its own name: its part, or its
    // item under its location, as WhereOf fills them. Null for something held in a part, which lives where the part does.
    private static string? LevelOf(Entry entry) => entry.Type switch
    {
        DependencyTypes.WebPartZone or DependencyTypes.WebPart or DependencyTypes.HtmlContent =>
            IsPart(entry.Holder!.Type) ? null : nameof(WhereItLives.Part),
        DependencyTypes.WebSetting => WhereItLives.WebSettings,
        DependencyTypes.Feature => WhereItLives.Features,
        DependencyTypes.CustomAction when entry.Holder!.Type != DependencyTypes.ListOrLibrary => WhereItLives.CustomActions,
        DependencyTypes.NavigationMenu => WhereItLives.Navigation,
        _ => nameof(WhereItLives.Item)
    };

    // The site collection URL of a path that was not read, from the listed pages' site collections. The root site
    // collection is not assumed for a path under /sites/ or /teams/.
    private string SiteFor(string host, string path)
    {
        foreach (PageScope scope in scopes)
        {
            if (!string.Equals(scope.Host, host, StringComparison.OrdinalIgnoreCase))
                continue;

            string site = scope.SitePath.TrimEnd('/');
            if (site.Length == 0)
            {
                if (!path.StartsWith("/sites/", StringComparison.OrdinalIgnoreCase) &&
                    !path.StartsWith("/teams/", StringComparison.OrdinalIgnoreCase))
                    return scope.SiteUrl;
            }
            else if (path.Equals(site, StringComparison.OrdinalIgnoreCase) ||
                     path.StartsWith(site + "/", StringComparison.OrdinalIgnoreCase))
            {
                return scope.SiteUrl;
            }
        }

        return "";
    }

    private DependencyGraph Build(List<ListedUrl> listed)
    {
        SortedSet<DependencyKey> used = new(listed.Select(page => page.Key));
        foreach (Reference reference in references)
            used.Add(reference.ToKey);

        Dictionary<Entry, string> shown = ShownApart(used.Select(key => entries[key]));
        List<Dependency> dependencies = used.Select(key => ToDependency(entries[key], shown)).ToList();
        List<Reference> sortedReferences = references
            .OrderBy(reference => reference.FromKey)
            .ThenBy(reference => reference.ToKey)
            .ThenBy(reference => reference.FoundIn, StringComparer.Ordinal)
            .ThenBy(reference => reference.Attribute, StringComparer.Ordinal)
            .ThenBy(reference => reference.Line)
            .ThenBy(reference => reference.ReferenceAsWritten, StringComparer.Ordinal)
            .ThenBy(reference => reference.Occurrence)
            .ToList();
        Dictionary<string, (string Type, string CleanName, string ContainerKey)> depMeta =
            dependencies.ToDictionary(
                d => d.Key.Value,
                d => (d.Type, DependencyTables.CleanTreeLabel(d.DisplayName, d.Name, d.Type), d.ContainerKey?.Value ?? ""),
                StringComparer.Ordinal);
        Dictionary<string, Dictionary<string, (int Depth, string AppliesThrough)>> perPageDepths =
            pageDependencies
                .GroupBy(row => row.PageKey.Value, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => g.ToDictionary(r => r.DependencyKey.Value, r => (r.Depth, r.AppliesThrough), StringComparer.Ordinal),
                    StringComparer.Ordinal);
        List<PageDependency> sortedPageDependencies = pageDependencies
            .Select(row =>
            {
                string pk = row.PageKey.Value;
                string dk = row.DependencyKey.Value;
                Dictionary<string, List<string>> pageIncoming =
                    incomingByPage.TryGetValue(row.PageKey, out Dictionary<string, List<string>>? inc) ? inc : [];
                string parentKey = DependencyTables.ResolveParentKey(
                    pk, dk, row.Depth, row.AppliesThrough, perPageDepths[pk], pageIncoming, depMeta);
                return row with { ParentKey = new DependencyKey(parentKey) };
            })
            .OrderBy(row => row.PageKey)
            .ThenBy(row => row.DependencyKey)
            .ToList();
        List<ListedPage> pages = listed
            .Select(page => ToListedPage(page))
            .OrderBy(page => page.PageKey)
            .ToList();
        return new DependencyGraph(pages, dependencies, sortedReferences, sortedPageDependencies, patterns.Version);
    }

    private ListedPage ToListedPage(ListedUrl page)
    {
        Entry entry = entries[page.Key];
        PageScope? scope = entry.Content.Scope;
        SourceFacts facts = entry.Content.Facts;
        return new ListedPage(
            page.Key,
            page.Url,
            page.Path,
            scope?.SiteUrl ?? facts.SiteUrl ?? "",
            scope?.WebUrl ?? facts.WebUrl ?? "",
            facts.TypeDetail ?? "",
            stopped.Contains(page.Key) ? ReadState.TooLarge : entry.Content.State);
    }

    private static Dependency ToDependency(Entry entry, IReadOnlyDictionary<Entry, string> shown)
    {
        SourceFacts facts = entry.Content.Facts;
        string name = facts.Name ?? (entry.Name.Length > 0 ? entry.Name : entry.Key.Value);
        ReadState state = entry.PendingRead && entry.Content.State == ReadState.Complete
            ? ReadState.NotRequested
            : entry.Content.State;
        return Dependency.Create(
            entry.Key,
            entry.Type,
            facts.TypeDetail ?? Detail(entry.Type, name, entry.TypeDetail),
            entry.Origin,
            facts.ContainerKey ?? entry.ContainerKey,
            name,
            facts.DisplayName ?? Leaf(name),
            state,
            facts.CustomizedPageStatus,
            facts.Length,
            facts.Sha256,
            WhereOf(entry, shown).Filled(),
            viewUrl: facts.Url,
            listedUrl: entry.ListedUrl);
    }

    // The type detail the walk can tell by itself: the file type by its extension, the class name of a handler.
    private static string Detail(string type, string name, string? fallback)
    {
        if (type == DependencyTypes.PageHandler)
            return name[(name.LastIndexOf('.') + 1)..];
        if (type != DependencyTypes.File)
            return fallback ?? "";

        string leaf = Leaf(name);
        int dot = leaf.LastIndexOf('.');
        return (dot < 0 ? "" : leaf[dot..].ToLowerInvariant()) switch
        {
            ".js" => "Script",
            ".css" => "Style sheet",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".svg" or ".ico" or ".webp" => "Image",
            ".xsl" or ".xslt" => "XSL",
            _ => "Other"
        };
    }

    private static string Leaf(string name)
    {
        string trimmed = name.TrimEnd('/');
        string leaf = trimmed[(trimmed.LastIndexOf('/') + 1)..];
        return leaf.Length > 0 ? leaf : name;
    }

    private sealed record ListedUrl(DependencyKey Key, string Url, string Path);

    // Where a reference leads, before the walk has an entry for it.
    private sealed record Target(
        DependencyKey Key,
        string Type,
        Origin Origin,
        string Name,
        string Folder,
        ReadAs Read,
        WhereItLives Where)
    {
        public DependencyKey? ContainerKey { get; init; }

        public DependencyContent? Content { get; init; }

        public string? TypeDetail { get; init; }

        public bool Upgradable { get; init; }

        public bool PathNamed { get; init; }

        public Entry? Holder { get; init; }

        public string? Display { get; init; }

        public string? PendingJsLink { get; init; }
    }

    // One dependency while the walk runs.
    private sealed class Entry(
        DependencyKey key, string type, Origin origin, string name, string folder, ReadAs read, DependencyContent content)
    {
        public DependencyKey Key { get; } = key;

        public string Type { get; set; } = type;

        public Origin Origin { get; } = origin;

        public string Name { get; set; } = name;

        // The server-relative folder that relative references in it resolve against: that of the dependency it is
        // held in, if any.
        public string Folder
        {
            get => Holder?.Folder ?? folder;
            set => folder = value;
        }

        public ReadAs Read { get; set; } = read;

        public DependencyContent Content { get; set; } = content;

        public bool PendingRead { get; set; }

        public string? PendingJsLink { get; set; }

        public bool ScannedWithParent { get; init; }

        public WhereItLives Where { get; init; } = WhereItLives.Unknown;

        public DependencyKey? ContainerKey { get; init; }

        public string? TypeDetail { get; init; }

        public bool Listed { get; init; }

        public string? ListedUrl { get; init; }

        public bool Upgradable { get; init; }

        // Named by a path: the ordinal-first spelling of the path names it.
        public bool PathNamed { get; init; }

        // For something held inside another dependency: that dependency, and the name to show for it.
        public Entry? Holder { get; init; }

        public string? Display { get; set; }
    }
}
