using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using PnP.Scanning.Core.ClassicPages.Collection.Module;
using PnP.Scanning.Core.ClassicPages.Compatibility.Legacy;
using PnP.Scanning.Core.Discovery;
#nullable enable
using System.Collections.Concurrent;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;

namespace PnP.Scanning.Core.ClassicPages.Collection.Page;

/// <summary>
/// Caches each site's distinct publishing-layout status with a bounded entry limit so cross-tenant scans stay O(1) RAM.
/// </summary>
internal sealed class PublishingLayoutReader
{
    private const int MaxEntries = 4096;
    private readonly ConcurrentDictionary<(Guid Site, string Path), string> observed = new();

    private readonly ConcurrentDictionary<(Guid Site, string Path), Lazy<Task<ClassicPublishingLayoutSource>>>
        reads = new();

    /// <summary>
    /// Seeds observed native layout status for masterpage/layout paths without unbounded cross-tenant growth.
    /// </summary>
    internal void Seed(Guid site, string? path, string? status)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(status) ||
            !path.Contains("/_catalogs/masterpage/", StringComparison.OrdinalIgnoreCase))
            return;
        if (observed.Count >= MaxEntries) observed.Clear();
        observed.TryAdd((site, path.ToUpperInvariant()), status);
    }

    /// <summary>
    /// Resolves a layout within its site and shares one acquisition task per native site/path key.
    /// </summary>
    internal Task<ClassicPublishingLayoutSource> ReadAsync(
        Guid site,
        Uri siteUrl,
        string url,
        Func<string, Task<string>> readStatus,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!PublishingLayoutStatusReader.TryResolveServerRelativeUrl(siteUrl, url, out string? path))
            return Task.FromResult(
                new ClassicPublishingLayoutSource(
                    url,
                    null,
                    null,
                    new SourceReadState("Failed", "Publishing layout URL is outside the selected site collection.")));
        if (reads.Count >= MaxEntries) reads.Clear();
        return reads.GetOrAdd(
                (site, path.ToUpperInvariant()),
                key => new Lazy<Task<ClassicPublishingLayoutSource>>(async () =>
                {
                    string? raw = null;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        raw = observed.TryGetValue(key, out string? value)
                            ? value
                            : await readStatus(path).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        return new(path, raw, FileCustomizationStatus.Normalize(raw), SourceReadState.Complete);
                    }
                    catch (Exception error) when (error is not OperationCanceledException &&
                                                  !token.IsCancellationRequested)
                    {
                        return new(path, raw, null, ClassicContentReader.Failure(error));
                    }
                }))
            .Value;
    }
}