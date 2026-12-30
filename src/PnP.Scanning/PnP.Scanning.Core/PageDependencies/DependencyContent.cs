#nullable enable
namespace PnP.Scanning.Core.PageDependencies;

/// <summary>What a read says about one dependency itself. Every member is optional; the walk fills what is missing.</summary>
internal sealed record SourceFacts
{
    /// <summary>Facts that say nothing.</summary>
    internal static readonly SourceFacts None = new();

    /// <summary>The path or internal name.</summary>
    public string? Name { get; init; }

    /// <summary>The title a person would recognise.</summary>
    public string? DisplayName { get; init; }

    /// <summary>The type detail: the page type, the web part type, the column type and so on.</summary>
    public string? TypeDetail { get; init; }

    /// <summary>SharePoint's own value: None, Uncustomized or Customized.</summary>
    public string? CustomizedPageStatus { get; init; }

    /// <summary>The length in bytes of a file.</summary>
    public long? Length { get; init; }

    /// <summary>The SHA-256 of a file's bytes, as lower-case hex.</summary>
    public string? Sha256 { get; init; }

    /// <summary>The id SharePoint gives it, such as a column id, when a reference may name it by id.</summary>
    public string? Id { get; init; }

    /// <summary>The key of the site collection, web, list or page that stores it.</summary>
    public DependencyKey? ContainerKey { get; init; }

    /// <summary>The site collection URL it lives in.</summary>
    public string? SiteUrl { get; init; }

    /// <summary>The relative URL of the web it lives in.</summary>
    public string? WebUrl { get; init; }

    /// <summary>The list or library title, or a fixed location such as Web settings.</summary>
    public string? Location { get; init; }

    /// <summary>The item: a file with its folder path, a column, a feature and the like.</summary>
    public string? Item { get; init; }

    /// <summary>A part inside the item: a web part zone, web part or control.</summary>
    public string? Part { get; init; }

    /// <summary>An optional direct server-relative or absolute URL reported by the source (such as a list view's ServerRelativeUrl).</summary>
    public string? Url { get; init; }
}

/// <summary>
/// Properties to match against reference patterns: the fields of a page, the properties of a web part, the settings
/// of a web or the properties of a custom action. A URL value holds the URL only, without its description.
/// </summary>
/// <param name="FoundIn">Where these properties are, one of <see cref="FoundInValues.Matched"/>.</param>
/// <param name="On">What the properties belong to: the web part type, or "*".</param>
/// <param name="Values">The values by name, without regard to case.</param>
internal sealed record PropertyBag(string FoundIn, string On, IReadOnlyDictionary<string, string> Values);

/// <summary>The web and library a listed page is in. References written relative to the page resolve against them.</summary>
/// <param name="Host">The host of the tenant.</param>
/// <param name="SiteUrl">The site collection URL.</param>
/// <param name="SitePath">The server-relative path of the site collection, empty for the root site collection.</param>
/// <param name="SiteId">The site collection id.</param>
/// <param name="WebId">The web id.</param>
/// <param name="WebPath">The server-relative path of the web, empty for a root web at the host root.</param>
/// <param name="WebUrl">The relative URL of the web, as the tool's other tables write it.</param>
/// <param name="LibraryId">The library that holds the page, when it is in one.</param>
/// <param name="MasterUrl">The server-relative URL of the web's master page.</param>
/// <param name="CustomMasterUrl">The server-relative URL of the web's custom (publishing) master page.</param>
internal sealed record PageScope(
    string Host,
    string SiteUrl,
    string SitePath,
    Guid SiteId,
    Guid WebId,
    string WebPath,
    string WebUrl,
    Guid? LibraryId,
    string? MasterUrl,
    string? CustomMasterUrl)
{
    /// <summary>The key of the page's web.</summary>
    internal DependencyKey WebKey => DependencyKey.Web(SiteId, WebId);

    /// <summary>The key of the page's site collection.</summary>
    internal DependencyKey SiteKey => DependencyKey.Site(SiteId);

    /// <summary>The key of the page's library, when it is in one.</summary>
    internal DependencyKey? LibraryKey => LibraryId is Guid id ? DependencyKey.List(SiteId, WebId, id) : null;
}

/// <summary>One column of a list's schema, so a column named by internal name or id resolves to one key.</summary>
/// <param name="InternalName">The internal name.</param>
/// <param name="Id">The column id.</param>
/// <param name="Title">The title a person would recognise.</param>
/// <param name="ColumnType">The column type, such as Text or Note.</param>
internal sealed record ColumnEntry(string InternalName, Guid Id, string Title, string ColumnType)
{
    /// <summary>The JSLink of the column, when it has one.</summary>
    public string? JSLink { get; init; }
}

/// <summary>One list of a web's list directory, so a list named by title or URL resolves without another read.</summary>
/// <param name="Id">The list id.</param>
/// <param name="Title">The list title.</param>
/// <param name="Url">The server-relative URL of the list's root folder.</param>
internal sealed record ListEntry(Guid Id, string Title, string Url);

/// <summary>
/// Whatever a read gives back, whatever was read. Things held inside a dependency come back in the same shape, so the
/// walk handles them the same way.
/// </summary>
internal sealed record DependencyContent
{
    /// <summary>The answer for something that is recorded but not read.</summary>
    internal static readonly DependencyContent NotRequested = new() { State = ReadState.NotRequested };

    /// <summary>
    /// How far it was read. What a read gave is scanned whatever its state; a read that is not complete gives only
    /// what it could read.
    /// </summary>
    public ReadState State { get; init; } = ReadState.Complete;

    /// <summary>What the read says about it.</summary>
    public SourceFacts Facts { get; init; } = SourceFacts.None;

    /// <summary>Markup to scan: a page, master page, page layout, user control, or HTML content.</summary>
    public string? Markup { get; init; }

    /// <summary>Properties to scan.</summary>
    public PropertyBag? Properties { get; init; }

    /// <summary>
    /// What SharePoint itself says this holds or sits in, needing no pattern: the web parts of a page; the settings,
    /// features, custom actions and navigation of a web; the columns, content types and views of a list; the library
    /// and web a page is stored in.
    /// </summary>
    public IReadOnlyList<FoundReference> Structure { get; init; } = [];

    /// <summary>For a listed page: its web and library.</summary>
    public PageScope? Scope { get; init; }

    /// <summary>For a web: its list directory.</summary>
    public IReadOnlyList<ListEntry> Lists { get; init; } = [];

    /// <summary>For a list: its columns. Only the columns a reference names become dependencies.</summary>
    public IReadOnlyList<ColumnEntry> Columns { get; init; } = [];

    /// <summary>
    /// What the walk found in it, once scanned: the references of its structure, markup and properties, with what they
    /// hold inside scanned too. Its markup, properties and structure are then let go. Null until it is scanned.
    /// </summary>
    public IReadOnlyList<FoundReference>? Found { get; init; }

    /// <summary>
    /// True when scanning this read (or something held inside it) stopped early because it reached the per-page
    /// reference count or reference text budget.
    /// </summary>
    internal bool ReferencesTruncated { get; init; }

    /// <summary>An answer that says only how far something was read.</summary>
    internal static DependencyContent Answer(ReadState state) => new() { State = state };

    /// <summary>HTML content held by what names it.</summary>
    internal static DependencyContent FromMarkup(string markup) => new() { Markup = markup };
}

/// <summary>One reference found in a dependency, before the walk knows its key.</summary>
/// <param name="FoundIn">Where it was found, one of <see cref="FoundInValues.All"/>.</param>
/// <param name="Type">The type of the dependency it names, one of <see cref="DependencyTypes"/>.</param>
/// <param name="AsWritten">The reference as it stands in the source.</param>
internal sealed record FoundReference(string FoundIn, string Type, string AsWritten)
{
    /// <summary>The value to resolve: the reference decoded, or one of several values written together.</summary>
    public string Value { get; init; } = AsWritten;

    /// <summary>The attribute, field or property that holds it; empty when SharePoint gave it.</summary>
    public string Attribute { get; init; } = "";

    /// <summary>The 1-based line in the markup, or 0 when it was not found in markup.</summary>
    public int Line { get; init; }

    /// <summary>
    /// Which of the references written alike on one line of one dependency this is, counted from 1 in the order they
    /// are written. A reference written twice on one line is two references.
    /// </summary>
    public int Occurrence { get; init; } = 1;

    /// <summary>The pattern that found it, when a pattern did.</summary>
    public ReferencePattern? Pattern { get; init; }

    /// <summary>For something held inside the dependency that names it: what it holds.</summary>
    public DependencyContent? InHand { get; init; }

    /// <summary>The key, when SharePoint gives it.</summary>
    public DependencyKey? Key { get; init; }
}

/// <summary>The narrow read port of the walk. Collection reads SharePoint; analysis reads the sealed snapshot.</summary>
internal interface IDependencySource
{
    /// <summary>
    /// Reads one dependency. Every answer, including Missing, Denied, TooLarge and Failed, is a state of the content,
    /// never an exception.
    /// </summary>
    Task<DependencyContent> ReadAsync(DependencyKey key, ReadAs read, CancellationToken cancellationToken);
}
