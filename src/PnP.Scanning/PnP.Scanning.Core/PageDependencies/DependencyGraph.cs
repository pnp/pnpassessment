#nullable enable
namespace PnP.Scanning.Core.PageDependencies;

/// <summary>One dependency: one row however many listed pages use it.</summary>
/// <param name="Key">The key.</param>
/// <param name="Group">The group, one of <see cref="DependencyGroups"/>.</param>
/// <param name="Type">The type, one of <see cref="DependencyTypes"/>.</param>
/// <param name="TypeDetail">The page type, web part type, file type and the like; empty when the type has none.</param>
/// <param name="Origin">Where it comes from.</param>
/// <param name="ContainerKey">The site collection, web, list or page that stores it, when known.</param>
/// <param name="Name">The path or internal name.</param>
/// <param name="DisplayName">The title a person would recognise.</param>
/// <param name="ReadState">How far it was read.</param>
/// <param name="CustomizedPageStatus">SharePoint's own value for a file, when SharePoint gave one.</param>
/// <param name="Length">The length in bytes of a file that was read.</param>
/// <param name="SourceSha256">The SHA-256 of a file that was read.</param>
/// <param name="WhereItLives">Where it lives, as five levels.</param>
internal sealed record Dependency(
    DependencyKey Key,
    string Group,
    string Type,
    string TypeDetail,
    Origin Origin,
    DependencyKey? ContainerKey,
    string Name,
    string DisplayName,
    ReadState ReadState,
    string? CustomizedPageStatus,
    long? Length,
    string? SourceSha256,
    WhereItLives WhereItLives);

/// <summary>One reference as written. A dependency named twice has two references.</summary>
/// <param name="FromKey">The dependency that holds the reference.</param>
/// <param name="ToKey">The dependency it names.</param>
/// <param name="FoundIn">Where it was found, one of <see cref="FoundInValues.All"/>.</param>
/// <param name="Attribute">The attribute, field or property that holds it; empty when SharePoint gave it.</param>
/// <param name="ReferenceAsWritten">The reference as it stands in the source.</param>
/// <param name="Line">The 1-based line in the markup, or 0.</param>
/// <param name="Occurrence">Which of the references written alike on that line this is, counted from 1.</param>
internal sealed record Reference(
    DependencyKey FromKey,
    DependencyKey ToKey,
    string FoundIn,
    string Attribute,
    string ReferenceAsWritten,
    int Line,
    int Occurrence = 1);

/// <summary>One dependency a listed page reached.</summary>
/// <param name="PageKey">The listed page.</param>
/// <param name="DependencyKey">The dependency.</param>
/// <param name="Depth">The number of references on the shortest path from the page.</param>
/// <param name="AppliesThrough">
/// "Page" when the page owns the whole path, otherwise the type of the first shared dependency on it: a page layout,
/// master page, list or library, web or site collection.
/// </param>
internal sealed record PageDependency(
    DependencyKey PageKey,
    DependencyKey DependencyKey,
    int Depth,
    string AppliesThrough,
    DependencyKey? ParentKey = null);

/// <summary>One page of the page list.</summary>
/// <param name="PageKey">Its key.</param>
/// <param name="Url">The URL as listed.</param>
/// <param name="PageUrl">The server-relative URL.</param>
/// <param name="SiteUrl">The site collection URL, when the page was read.</param>
/// <param name="WebUrl">The relative URL of its web, when the page was read.</param>
/// <param name="PageType">The tool's page type, when the page was read.</param>
/// <param name="ReadState">How far the page was read; TooLarge when its dependencies are over the limit per page.</param>
internal sealed record ListedPage(
    DependencyKey PageKey,
    string Url,
    string PageUrl,
    string SiteUrl,
    string WebUrl,
    string PageType,
    ReadState ReadState);

/// <summary>Everything the listed pages are built from, sorted so that the same answers give the same graph.</summary>
/// <param name="Pages">The listed pages.</param>
/// <param name="Dependencies">Every dependency, listed pages included, by key.</param>
/// <param name="References">Every reference as written.</param>
/// <param name="PageDependencies">What each listed page reached.</param>
/// <param name="PatternVersion">The version of the reference patterns the walk used.</param>
internal sealed record DependencyGraph(
    IReadOnlyList<ListedPage> Pages,
    IReadOnlyList<Dependency> Dependencies,
    IReadOnlyList<Reference> References,
    IReadOnlyList<PageDependency> PageDependencies,
    int PatternVersion);

/// <summary>The limits of a walk.</summary>
/// <param name="DependenciesPerPage">Over this many distinct dependencies the walk of a page stops and the page is TooLarge.</param>
/// <param name="ReferencesPerPage">Over this many references scanned from one read or reached from a page the walk stops and the page or source is TooLarge.</param>
/// <param name="ReferenceCharsPerPage">Over this many total reference-value characters scanned from one read or reached from a page the walk stops and the page or source is TooLarge.</param>
internal sealed record WalkLimits(
    int DependenciesPerPage = 2000,
    int ReferencesPerPage = 5000,
    int ReferenceCharsPerPage = 512 * 1024)
{
    /// <summary>The largest file a source reads as text, in bytes. A larger file is TooLarge and not read in part.</summary>
    internal const long MaximumSourceBytes = 4L * 1024 * 1024;

    /// <summary>The limits used unless a test says otherwise.</summary>
    internal static readonly WalkLimits Default = new();
}
