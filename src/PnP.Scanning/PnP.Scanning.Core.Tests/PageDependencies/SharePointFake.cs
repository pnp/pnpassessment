#nullable enable
using System.Collections.Concurrent;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.Pipeline.Contracts.Module;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>Keeps answers in memory, the way the snapshot keeps them. Keeping one identity twice is an error.</summary>
internal sealed class MemoryReadStore : IReadStore
{
    /// <summary>The kept answers by identity.</summary>
    internal ConcurrentDictionary<string, (string Read, AcquisitionStatus Status, string? Error, byte[] Bytes)> Kept { get; } =
        new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<bool> ContainsAsync(string identity, CancellationToken cancellationToken) =>
        Task.FromResult(Kept.ContainsKey(identity));

    /// <inheritdoc />
    public Task<byte[]?> TryReadAsync(string identity, CancellationToken cancellationToken) =>
        Task.FromResult(Kept.TryGetValue(identity, out var kept) ? kept.Bytes : null);

    /// <inheritdoc />
    public Task KeepAsync(
        string identity,
        string read,
        AcquisitionStatus status,
        string? error,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        if (!Kept.TryAdd(identity, (read, status, error, bytes)))
            throw new InvalidOperationException($"'{identity}' was kept twice.");
        return Task.CompletedTask;
    }
}

/// <summary>
/// A synthetic SharePoint: one site collection with a root web and a News web, each with a Site Pages library. It
/// answers what it was given and Missing for anything else, counts every read, can hold one read until released, and
/// can make reads wait for each other. Every answer is also given to <see cref="Direct"/>, a source that hands the walk
/// the same content without a snapshot.
/// </summary>
internal sealed class SharePointFake : ISharePointReads
{
    internal const string Host = "contoso.sharepoint.com";
    internal const string SitePath = "/sites/marketing";
    internal const string SiteUrl = "https://" + Host + SitePath;
    internal const string Gallery = SitePath + "/_catalogs/masterpage";
    internal const string NewsPath = SitePath + "/news";
    internal static readonly Guid SiteId = new("11111111-1111-4111-8111-111111111111");
    internal static readonly Guid RootWebId = new("22222222-2222-4222-8222-222222222222");
    internal static readonly Guid NewsWebId = new("22222222-2222-4222-8222-000000000002");
    internal static readonly Guid RootPagesId = new("33333333-3333-4333-8333-333333333333");
    internal static readonly Guid NewsPagesId = new("33333333-3333-4333-8333-000000000002");

    /// <summary>The root web and its Site Pages library.</summary>
    internal static readonly PageScope RootScope =
        new(Host, SiteUrl, SitePath, SiteId, RootWebId, SitePath, "/", RootPagesId, Gallery + "/seattle.master", null);

    /// <summary>The News web and its Site Pages library.</summary>
    internal static readonly PageScope NewsScope =
        new(Host, SiteUrl, SitePath, SiteId, NewsWebId, NewsPath, "/news", NewsPagesId, Gallery + "/seattle.master", null);

    private readonly ConcurrentDictionary<string, object> answers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Exception> failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> running = new(StringComparer.OrdinalIgnoreCase);
    private TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource allMet = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int met;

    /// <summary>Sets up both webs, the site collection and both Site Pages libraries.</summary>
    internal SharePointFake()
    {
        foreach (PageScope scope in new[] { RootScope, NewsScope })
        {
            Give($"Web|{SiteUrl}{scope.WebUrl}", scope.WebKey, ReadAs.Web, ReadAnswer<WebRead>.Complete(new WebRead(
                SiteId,
                scope.WebId,
                SiteUrl,
                scope.WebUrl,
                scope.WebUrl == "/" ? "Marketing" : "News",
                "STS#0",
                Values(("MasterUrl", scope.MasterUrl!)),
                [],
                [],
                [new ListEntry(scope.LibraryId!.Value, "Site Pages", scope.WebPath + "/SitePages")])));
            Give($"ListSchema|{scope.LibraryId:D}", scope.LibraryKey!.Value, ReadAs.ListSchema, ReadAnswer<ListSchemaRead>.Complete(
                new ListSchemaRead(
                    SiteUrl,
                    scope.WebUrl,
                    "Site Pages",
                    scope.WebPath + "/SitePages",
                    "119",
                    [new ColumnEntry("WikiField", new Guid("c33527b4-d920-4587-b791-45024d00068a"), "Wiki Content", "Note")],
                    [],
                    [],
                    [])));
        }

        Give($"SiteCollection|{SiteUrl}", RootScope.SiteKey, ReadAs.SiteCollection, ReadAnswer<SiteCollectionRead>.Complete(
            new SiteCollectionRead(SiteUrl, "Marketing", [new FeatureRead(new Guid("f6924d36-2fa8-4f0b-b16d-06b7250180fa"), "Publishing")], [])));
    }

    /// <summary>The same answers as a source without a snapshot.</summary>
    internal InMemoryDependencySource Direct { get; } = new();

    /// <summary>How many times each read was made, by the identity of the fake.</summary>
    internal ConcurrentDictionary<string, int> Reads { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The most reads of one web that ran at once, by web.</summary>
    internal ConcurrentDictionary<string, int> MostAtOnce { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The read to hold until <see cref="Release"/>.</summary>
    internal string? HoldAt { get; set; }

    /// <summary>Set when the held read is reached.</summary>
    internal TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Reads that only answer once all of them are running at the same time.</summary>
    internal HashSet<string> MeetAt { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How often the reads were opened and closed.</summary>
    internal int Disposed { get; private set; }

    /// <summary>The absolute URL of a server-relative path.</summary>
    internal static string Url(string path) => "https://" + Host + path;

    /// <summary>The key of a server-relative path.</summary>
    internal static DependencyKey Key(string path) => DependencyKey.File(Host, path);

    /// <summary>Values by name, with case as given: a kept read comes back with case-sensitive names too.</summary>
    internal static IReadOnlyDictionary<string, string> Values(params (string Name, string Value)[] values) =>
        values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);

    /// <summary>Releases the held read.</summary>
    internal void Release()
    {
        HoldAt = null;
        release.TrySetResult();
    }

    /// <summary>Answers the read of a listed page in one of the two webs.</summary>
    internal SharePointFake Page(
        string path,
        string markup,
        PageScope? scope = null,
        IReadOnlyList<WebPartRead>? webParts = null,
        IReadOnlyDictionary<string, string>? fields = null)
    {
        PageRead read = new(scope ?? ScopeOf(path), "WikiPage", "Site Pages", markup, fields ?? Values(), webParts ?? Array.Empty<WebPartRead>())
        {
            Length = markup.Length,
            CustomizedPageStatus = "Customized"
        };
        Give("Page|" + path, Key(path), ReadAs.Page, ReadAnswer<PageRead>.Complete(read));
        return this;
    }

    /// <summary>Overrides the web settings returned for the root or News web.</summary>
    internal SharePointFake WebSettings(Guid webId, params (string Name, string Value)[] settings)
    {
        PageScope scope = webId == RootWebId ? RootScope : NewsScope;
        Give($"Web|{SiteUrl}{scope.WebUrl}", scope.WebKey, ReadAs.Web, ReadAnswer<WebRead>.Complete(new WebRead(
            SiteId,
            scope.WebId,
            SiteUrl,
            scope.WebUrl,
            scope.WebUrl == "/" ? "Marketing" : "News",
            "STS#0",
            Values(settings),
            [],
            [],
            [new ListEntry(scope.LibraryId!.Value, "Site Pages", scope.WebPath + "/SitePages")])));
        return this;
    }

    /// <summary>Answers the text read of a file.</summary>
    internal SharePointFake Text(string path, string markup)
    {
        Give("FileText|" + path, Key(path), ReadAs.FileText, ReadAnswer<FileRead>.Complete(
            new FileRead(markup, markup.Length, null, "Customized")));
        return this;
    }

    /// <summary>Answers the facts read of a file.</summary>
    internal SharePointFake Facts(string path, long length = 100)
    {
        Give("FileFacts|" + path, Key(path), ReadAs.FileFacts, ReadAnswer<FileRead>.Complete(
            new FileRead(null, length, null, "None")));
        return this;
    }

    /// <summary>Answers the facts read of a file with a state only, such as Denied.</summary>
    internal SharePointFake FactsState(string path, ReadState state, string? error = null)
    {
        Give("FileFacts|" + path, Key(path), ReadAs.FileFacts, ReadAnswer<FileRead>.Without(state, error));
        return this;
    }

    /// <summary>Makes the facts read of a file throw.</summary>
    internal SharePointFake FactsThrow(string path, Exception error)
    {
        failures["FileFacts|" + path] = error;
        return this;
    }

    /// <inheritdoc />
    public Task<string?> WebOfPageAsync(string host, string path, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(SiteUrl + ScopeOf(path).WebUrl.TrimEnd('/'));

    /// <inheritdoc />
    public Task<ReadAnswer<PageRead>> ReadPageAsync(string host, string path, CancellationToken cancellationToken) =>
        AnswerAsync<PageRead>("Page|" + path, ScopeOf(path).WebUrl, cancellationToken);

    /// <inheritdoc />
    public Task<ReadAnswer<FileRead>> ReadFileAsync(string host, string path, bool text, CancellationToken cancellationToken) =>
        AnswerAsync<FileRead>((text ? "FileText|" : "FileFacts|") + path, ScopeOf(path).WebUrl, cancellationToken);

    /// <inheritdoc />
    public Task<ReadAnswer<WebRead>> ReadWebAsync(WebLocation web, CancellationToken cancellationToken) =>
        AnswerAsync<WebRead>($"Web|{web.SiteUrl}{web.WebUrl}", web.WebUrl, cancellationToken);

    /// <inheritdoc />
    public Task<ReadAnswer<SiteCollectionRead>> ReadSiteCollectionAsync(string siteUrl, CancellationToken cancellationToken) =>
        AnswerAsync<SiteCollectionRead>("SiteCollection|" + siteUrl, "/", cancellationToken);

    /// <inheritdoc />
    public Task<ReadAnswer<ListSchemaRead>> ReadListSchemaAsync(
        WebLocation web,
        Guid listId,
        CancellationToken cancellationToken) =>
        AnswerAsync<ListSchemaRead>($"ListSchema|{listId:D}", web.WebUrl, cancellationToken);

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Disposed++;
        return ValueTask.CompletedTask;
    }

    private static PageScope ScopeOf(string path) =>
        path.StartsWith(NewsPath + "/", StringComparison.OrdinalIgnoreCase) ? NewsScope : RootScope;

    private void Give<T>(string identity, DependencyKey key, ReadAs read, ReadAnswer<T> answer)
        where T : class
    {
        answers[identity] = answer;
        DependencyContent? content = answer.Read switch
        {
            PageRead page => DependencyContents.Page(page),
            FileRead file => DependencyContents.File(file),
            WebRead web => DependencyContents.Web(web),
            SiteCollectionRead site => DependencyContents.SiteCollection(site),
            ListSchemaRead list => DependencyContents.ListSchema(list),
            _ => null
        };
        Direct.Answer(key, read, content is null ? DependencyContent.Answer(answer.State) : content with { State = answer.State });
    }

    private async Task<ReadAnswer<T>> AnswerAsync<T>(string identity, string web, CancellationToken cancellationToken)
        where T : class
    {
        Reads.AddOrUpdate(identity, 1, (_, count) => count + 1);
        int now = running.AddOrUpdate(web, 1, (_, count) => count + 1);
        MostAtOnce.AddOrUpdate(web, now, (_, most) => Math.Max(most, now));
        try
        {
            if (string.Equals(HoldAt, identity, StringComparison.OrdinalIgnoreCase))
            {
                Held.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }
            else if (MeetAt.Contains(identity))
            {
                if (Interlocked.Increment(ref met) == MeetAt.Count)
                    allMet.TrySetResult();
                await allMet.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            else
            {
                await Task.Yield();
            }

            if (failures.TryGetValue(identity, out Exception? error))
                throw error;
            return answers.TryGetValue(identity, out object? answer)
                ? (ReadAnswer<T>)answer
                : ReadAnswer<T>.Without(ReadState.Missing);
        }
        finally
        {
            running.AddOrUpdate(web, 0, (_, count) => count - 1);
        }
    }
}
