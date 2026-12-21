#nullable enable
namespace PnP.Scanning.Core.PageDependencies;

/// <summary>A web, as the tool's other tables write it.</summary>
/// <param name="SiteUrl">The site collection URL.</param>
/// <param name="WebUrl">The relative URL of the web within its site collection, such as / or /news.</param>
internal sealed record WebLocation(string SiteUrl, string WebUrl);

/// <summary>What one read of SharePoint answered.</summary>
/// <param name="State">How far it read.</param>
/// <param name="Read">
/// What it read. With a state other than Complete it holds the facts the read still has, such as the length of a file
/// that is too large, or nothing.
/// </param>
/// <param name="Error">Why the read stopped, when it did.</param>
internal sealed record ReadAnswer<T>(ReadState State, T? Read, string? Error = null)
    where T : class
{
    /// <summary>A complete read.</summary>
    internal static ReadAnswer<T> Complete(T read) => new(ReadState.Complete, read);

    /// <summary>A read that gave nothing, and why.</summary>
    internal static ReadAnswer<T> Without(ReadState state, string? error = null) => new(state, null, error);
}

/// <summary>
/// The reads of SharePoint that page analysis makes. Nothing here writes to SharePoint. Every outcome, Missing, Denied,
/// TooLarge and Failed included, is a state of the answer; only cancellation is an exception.
/// </summary>
internal interface ISharePointReads : IAsyncDisposable
{
    /// <summary>
    /// The absolute URL of the web a page is in, so that the pages of one web are read in turn on one connection; null
    /// when it is not found.
    /// </summary>
    Task<string?> WebOfPageAsync(string host, string path, CancellationToken cancellationToken);

    /// <summary>A listed page: its file, item fields, web parts, and the web and library it is in.</summary>
    Task<ReadAnswer<PageRead>> ReadPageAsync(string host, string path, CancellationToken cancellationToken);

    /// <summary>
    /// A file's facts, and its text when asked for. A file over <see cref="WalkLimits.MaximumSourceBytes"/> is TooLarge
    /// and its text is not read in part.
    /// </summary>
    Task<ReadAnswer<FileRead>> ReadFileAsync(string host, string path, bool text, CancellationToken cancellationToken);

    /// <summary>A web: its settings, features, custom actions and list directory.</summary>
    Task<ReadAnswer<WebRead>> ReadWebAsync(WebLocation web, CancellationToken cancellationToken);

    /// <summary>A site collection: its features and custom actions.</summary>
    Task<ReadAnswer<SiteCollectionRead>> ReadSiteCollectionAsync(string siteUrl, CancellationToken cancellationToken);

    /// <summary>A list's schema: its columns, content types, views and custom actions. Never its rows.</summary>
    Task<ReadAnswer<ListSchemaRead>> ReadListSchemaAsync(
        WebLocation web,
        Guid listId,
        CancellationToken cancellationToken);
}
