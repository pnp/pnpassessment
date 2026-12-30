#nullable enable
using PnP.Scanning.Core.PageDependencies;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>An in-memory source: answers from a dictionary and counts every read. Anything not answered is Missing.</summary>
internal sealed class InMemoryDependencySource : IDependencySource
{
    private readonly Dictionary<(DependencyKey Key, ReadAs Read), DependencyContent> answers = new();
    private readonly Dictionary<(DependencyKey Key, ReadAs Read), int> reads = new();

    /// <summary>Sets the answer for one read.</summary>
    internal void Answer(DependencyKey key, ReadAs read, DependencyContent content) => answers[(key, read)] = content;

    /// <summary>How many times one read was made.</summary>
    internal int ReadCount(DependencyKey key, ReadAs read) => reads.GetValueOrDefault((key, read));

    /// <summary>How many reads were made of one key, whatever the read.</summary>
    internal int ReadCount(DependencyKey key) => reads.Where(pair => pair.Key.Key == key).Sum(pair => pair.Value);

    /// <inheritdoc />
    public Task<DependencyContent> ReadAsync(DependencyKey key, ReadAs read, CancellationToken cancellationToken)
    {
        reads[(key, read)] = reads.GetValueOrDefault((key, read)) + 1;
        return Task.FromResult(
            answers.TryGetValue((key, read), out DependencyContent? content)
                ? content
                : DependencyContent.Answer(ReadState.Missing));
    }
}

/// <summary>
/// One synthetic site collection with one web and its Site Pages library, and helpers to answer reads of pages,
/// files, lists and the web.
/// </summary>
internal sealed class PageDependencyFixture
{
    internal const string Host = "contoso.sharepoint.com";
    internal const string SitePath = "/sites/marketing";
    internal const string Gallery = SitePath + "/_catalogs/masterpage";
    internal static readonly Guid SiteId = new("11111111-1111-4111-8111-111111111111");
    internal static readonly Guid WebId = new("22222222-2222-4222-8222-222222222222");
    internal static readonly Guid LibraryId = new("33333333-3333-4333-8333-333333333333");

    /// <summary>Sets up the site collection, the web and the Site Pages library with the columns the pages use.</summary>
    internal PageDependencyFixture()
    {
        Web(lists: [new ListEntry(LibraryId, "Site Pages", SitePath + "/SitePages")]);
        SiteCollection();
        Library(
            new ColumnEntry("WikiField", new Guid("c33527b4-d920-4587-b791-45024d00068a"), "Wiki Content", "Note"),
            new ColumnEntry("PublishingPageContent", new Guid("f55c4d88-1f2e-4ad9-aaa8-819af4ee7ee8"), "Page Content", "HTML"));
    }

    /// <summary>The source the walk reads.</summary>
    internal InMemoryDependencySource Source { get; } = new();

    /// <summary>The web and library every page of the fixture is in.</summary>
    internal static PageScope Scope { get; } = new(
        Host,
        "https://" + Host + SitePath,
        SitePath,
        SiteId,
        WebId,
        SitePath,
        "/",
        LibraryId,
        Gallery + "/seattle.master",
        Gallery + "/brand.master");

    /// <summary>The absolute URL of a server-relative path.</summary>
    internal static string Url(string path) => "https://" + Host + path;

    /// <summary>The key of a server-relative path.</summary>
    internal static DependencyKey Key(string path) => DependencyKey.File(Host, path);

    /// <summary>The key of the Site Pages library.</summary>
    internal static DependencyKey LibraryKey => DependencyKey.List(SiteId, WebId, LibraryId);

    /// <summary>Page fields by name, without regard to case.</summary>
    internal static IReadOnlyDictionary<string, string> Fields(params (string Name, string Value)[] fields) =>
        fields.ToDictionary(field => field.Name, field => field.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>A web part of a page with its properties.</summary>
    internal static WebPartRead WebPart(Guid id, string type, string title, params (string Name, string Value)[] properties) =>
        new(id, "Microsoft.SharePoint.WebPartPages." + type, title, Fields(properties));

    /// <summary>A user custom action with its properties.</summary>
    internal static CustomActionRead CustomAction(Guid id, string name, string location, params (string Name, string Value)[] properties) =>
        new(id, name, null, location, Fields(properties));

    /// <summary>Answers the read of a listed page.</summary>
    internal PageDependencyFixture Page(
        string path,
        string markup,
        IReadOnlyDictionary<string, string>? fields = null,
        IReadOnlyList<WebPartRead>? webParts = null,
        string pageType = "WikiPage")
    {
        Source.Answer(Key(path), ReadAs.Page, DependencyContents.Page(
            new PageRead(Scope, pageType, "Site Pages", markup, fields ?? Fields(), webParts ?? Array.Empty<WebPartRead>())
            {
                Length = markup.Length,
                CustomizedPageStatus = "Customized"
            }));
        return this;
    }

    /// <summary>Answers the read of the web.</summary>
    internal PageDependencyFixture Web(
        IReadOnlyDictionary<string, string>? settings = null,
        IReadOnlyList<FeatureRead>? features = null,
        IReadOnlyList<CustomActionRead>? actions = null,
        IReadOnlyList<ListEntry>? lists = null)
    {
        Source.Answer(Scope.WebKey, ReadAs.Web, DependencyContents.Web(new WebRead(
            SiteId,
            WebId,
            Scope.SiteUrl,
            Scope.WebUrl,
            "Marketing",
            "STS#0",
            settings ?? Fields(),
            features ?? Array.Empty<FeatureRead>(),
            actions ?? Array.Empty<CustomActionRead>(),
            lists ?? [new ListEntry(LibraryId, "Site Pages", SitePath + "/SitePages")])));
        return this;
    }

    /// <summary>Answers the read of the site collection.</summary>
    internal PageDependencyFixture SiteCollection(
        IReadOnlyList<FeatureRead>? features = null,
        IReadOnlyList<CustomActionRead>? actions = null)
    {
        Source.Answer(Scope.SiteKey, ReadAs.SiteCollection, DependencyContents.SiteCollection(new SiteCollectionRead(
            Scope.SiteUrl,
            "Marketing",
            features ?? Array.Empty<FeatureRead>(),
            actions ?? Array.Empty<CustomActionRead>())));
        return this;
    }

    /// <summary>Answers the text read of a file.</summary>
    internal PageDependencyFixture Text(string path, string markup, string customized = "Customized")
    {
        Source.Answer(Key(path), ReadAs.FileText, DependencyContents.File(new FileRead(markup, markup.Length, null, customized)));
        return this;
    }

    /// <summary>Answers the facts read of a file.</summary>
    internal PageDependencyFixture Facts(string path, long length = 100)
    {
        Source.Answer(Key(path), ReadAs.FileFacts, DependencyContents.File(new FileRead(null, length, null, "None")));
        return this;
    }

    /// <summary>Answers a read with a state only, such as Denied.</summary>
    internal PageDependencyFixture State(string path, ReadAs read, ReadState state)
    {
        Source.Answer(Key(path), read, DependencyContent.Answer(state));
        return this;
    }

    /// <summary>Answers the schema read of the Site Pages library.</summary>
    internal PageDependencyFixture Library(params ColumnEntry[] columns)
    {
        Source.Answer(LibraryKey, ReadAs.ListSchema, DependencyContents.ListSchema(new ListSchemaRead(
            Scope.SiteUrl,
            Scope.WebUrl,
            "Site Pages",
            SitePath + "/SitePages",
            "119",
            columns,
            Array.Empty<ContentTypeRead>(),
            Array.Empty<ListViewRead>(),
            Array.Empty<CustomActionRead>())));
        return this;
    }

    /// <summary>Answers the schema read of another list of the web.</summary>
    internal PageDependencyFixture List(
        Guid id,
        string title,
        IReadOnlyList<ListViewRead>? views = null,
        IReadOnlyList<ContentTypeRead>? contentTypes = null,
        IReadOnlyList<CustomActionRead>? actions = null,
        IReadOnlyList<ColumnEntry>? columns = null)
    {
        Source.Answer(DependencyKey.List(SiteId, WebId, id), ReadAs.ListSchema, DependencyContents.ListSchema(new ListSchemaRead(
            Scope.SiteUrl,
            Scope.WebUrl,
            title,
            SitePath + "/Lists/" + title,
            "100",
            columns ?? Array.Empty<ColumnEntry>(),
            contentTypes ?? Array.Empty<ContentTypeRead>(),
            views ?? Array.Empty<ListViewRead>(),
            actions ?? Array.Empty<CustomActionRead>())));
        return this;
    }

    /// <summary>Walks the pages, given as server-relative paths.</summary>
    internal Task<DependencyGraph> WalkAsync(params string[] paths) => WalkAsync(WalkLimits.Default, paths);

    /// <summary>Walks the pages with limits.</summary>
    internal Task<DependencyGraph> WalkAsync(WalkLimits limits, params string[] paths) =>
        new DependencyWalk(Source, ReferencePatterns.Embedded, limits).RunAsync(paths.Select(Url), CancellationToken.None);
}

/// <summary>Lookups over a walk result that keep the tests short.</summary>
internal static class GraphLookups
{
    /// <summary>The dependency with a key; fails the test when there is none.</summary>
    internal static Dependency Get(this DependencyGraph graph, DependencyKey key) =>
        graph.Dependencies.SingleOrDefault(dependency => dependency.Key == key) ??
        throw new Xunit.Sdk.XunitException($"No dependency {key}. Keys: {string.Join(", ", graph.Dependencies.Select(d => d.Key.Value))}");

    /// <summary>The dependency with a server-relative path.</summary>
    internal static Dependency File(this DependencyGraph graph, string path) => graph.Get(PageDependencyFixture.Key(path));

    /// <summary>What one listed page reached, by dependency key.</summary>
    internal static IReadOnlyDictionary<DependencyKey, PageDependency> Reached(this DependencyGraph graph, string pagePath) =>
        graph.PageDependencies.Where(row => row.PageKey == PageDependencyFixture.Key(pagePath))
            .ToDictionary(row => row.DependencyKey);

    /// <summary>The references to a dependency.</summary>
    internal static IReadOnlyList<Reference> To(this DependencyGraph graph, DependencyKey key) =>
        graph.References.Where(reference => reference.ToKey == key).ToList();
}
