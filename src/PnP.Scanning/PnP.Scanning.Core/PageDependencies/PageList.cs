#nullable enable
using System.Runtime.CompilerServices;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.PageDependencies;

/// <summary>
/// The pages a customer listed for page analysis, as absolute page URLs. The list is read once, when collection
/// starts, and kept in the snapshot, so a restart and every later analysis use the same list. Small lists (up to
/// <see cref="InlineChunkThreshold"/> URLs) are stored inline in <see cref="Identity"/> for full v1 compatibility;
/// larger lists store chunks under <c>PageList|chunk|NNNNNN</c> with a compact index receipt in <see cref="Identity"/>.
/// </summary>
/// <param name="Pages">The inline page URLs as listed, trimmed, in the order of the file (empty when <see cref="ChunkCount"/> &gt; 0).</param>
internal sealed record PageList(IReadOnlyList<string> Pages)
{
    /// <summary>
    /// Lists up to this many URLs are stored inline inside <see cref="Identity"/>; larger lists are chunked across
    /// bounded receipts of this size so multi-ten-thousand-page lists never create a single monolithic JSON blob.
    /// </summary>
    internal const int InlineChunkThreshold = 5_000;

    /// <summary>The identity of the page list (or chunked index receipt) in the snapshot.</summary>
    internal const string Identity = "PageList|pages";

    /// <summary>
    /// When collection read the list from its file, in UTC: when collection started. Kept with the list, so every
    /// analysis of the snapshot gives the run the same time.
    /// </summary>
    public DateTime ReadAtUtc { get; init; }

    /// <summary>Number of external chunk receipts (<see cref="ChunkIdentity"/>) when the list was chunked; 0 for inline v1 lists.</summary>
    public int ChunkCount { get; init; }

    /// <summary>Total listed URL entries across inline or chunked storage.</summary>
    public int TotalEntries { get; init; }

    /// <summary>Snapshot identity for chunk <paramref name="index"/> (0-based).</summary>
    internal static string ChunkIdentity(int index) => $"PageList|chunk|{index:D6}";

    /// <summary>
    /// Reads a page list: one absolute page URL per line. Blank lines and lines starting with # are left out. A page
    /// listed twice, also in another case, counts once against <paramref name="limit"/> when specified.
    /// </summary>
    /// <exception cref="FormatException">A line is not an absolute page URL, the list is empty, or it is over <paramref name="limit"/>.</exception>
    internal static PageList Parse(IEnumerable<string> lines, int? limit = null)
    {
        List<string> pages = [];
        List<int> wrong = [];
        HashSet<DependencyKey>? distinct = limit.HasValue ? new HashSet<DependencyKey>() : null;
        int number = 0;
        foreach (string line in lines)
        {
            number++;
            string text = line.Trim();
            if (text.Length == 0 || text.StartsWith('#'))
                continue;

            if (PageAddress.Of(text) is not PageAddress page)
            {
                wrong.Add(number);
                continue;
            }

            if (distinct is not null && distinct.Add(page.Key) && distinct.Count > limit!.Value)
                throw new FormatException($"The page list holds more than {limit.Value} pages, the most one run analyzes.");

            pages.Add(text);
        }

        if (wrong.Count > 0)
        {
            string shown = string.Join(", ", wrong.Take(5));
            throw new FormatException(
                $"The page list has {wrong.Count} line(s) that are not absolute page URLs: line {shown}" +
                (wrong.Count > 5 ? " and more." : "."));
        }

        if (pages.Count == 0)
            throw new FormatException("The page list holds no page URLs.");

        return new PageList(pages) { TotalEntries = pages.Count };
    }

    /// <summary>Reads the page list from a file.</summary>
    /// <exception cref="FormatException">See <see cref="Parse"/>.</exception>
    internal static PageList Read(string path) => Parse(File.ReadLines(path));

    /// <summary>
    /// Reads and validates a page list file once and keeps it in <paramref name="store"/> (inline for up to
    /// <see cref="InlineChunkThreshold"/> entries, or in bounded chunk receipts followed by the index receipt so a
    /// crash before the index receipt is safely re-read on restart).
    /// </summary>
    internal static async Task<PageList> KeepFromFileAsync(
        IReadStore store,
        string path,
        CancellationToken cancellationToken)
    {
        byte[]? existing = await store.TryReadAsync(Identity, cancellationToken);
        if (existing is not null)
            return CollectionJson.Read<PageList>(existing);

        // Validate the entire file line-by-line first without buffering invalid files into the snapshot.
        // For inline-sized lists (<= InlineChunkThreshold), keep the validated URLs to avoid a second file pass.
        List<int> wrong = [];
        List<string> inlineBuffer = [];
        int totalEntries = 0;
        int lineNumber = 0;
        foreach (string line in File.ReadLines(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            lineNumber++;
            string text = line.Trim();
            if (text.Length == 0 || text.StartsWith('#'))
                continue;
            if (PageAddress.Of(text) is null)
            {
                wrong.Add(lineNumber);
                continue;
            }

            totalEntries++;
            if (totalEntries <= InlineChunkThreshold)
                inlineBuffer.Add(text);
            else if (inlineBuffer.Count > 0)
                inlineBuffer.Clear();
        }

        if (wrong.Count > 0)
        {
            string shown = string.Join(", ", wrong.Take(5));
            throw new FormatException(
                $"The page list has {wrong.Count} line(s) that are not absolute page URLs: line {shown}" +
                (wrong.Count > 5 ? " and more." : "."));
        }

        if (totalEntries == 0)
            throw new FormatException("The page list holds no page URLs.");

        DateTime readAtUtc = DateTime.UtcNow;
        if (totalEntries <= InlineChunkThreshold)
        {
            PageList inline = new(inlineBuffer) { ReadAtUtc = readAtUtc, TotalEntries = totalEntries };
            await store.KeepAsync(Identity, "PageList", AcquisitionStatus.Complete, null, CollectionJson.Bytes(inline), cancellationToken);
            await store.FlushAsync(cancellationToken);
            return inline;
        }

        // Write chunks first, then the index receipt under Identity so restart only treats the list as kept once every chunk exists.
        int chunkIndex = 0;
        int writtenEntries = 0;
        List<string> buffer = new(InlineChunkThreshold);
        foreach (string line in File.ReadLines(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string text = line.Trim();
            if (text.Length == 0 || text.StartsWith('#'))
                continue;
            if (PageAddress.Of(text) is null)
                throw new FormatException($"'{text}' is not an absolute page URL.");

            buffer.Add(text);
            writtenEntries++;
            if (buffer.Count >= InlineChunkThreshold)
            {
                await WriteChunkAsync(store, chunkIndex++, buffer, cancellationToken);
                buffer.Clear();
            }
        }

        if (buffer.Count > 0)
        {
            await WriteChunkAsync(store, chunkIndex++, buffer, cancellationToken);
            buffer.Clear();
        }

        PageList index = new(Array.Empty<string>())
        {
            ReadAtUtc = readAtUtc,
            ChunkCount = chunkIndex,
            TotalEntries = writtenEntries
        };
        await store.KeepAsync(Identity, "PageList", AcquisitionStatus.Complete, null, CollectionJson.Bytes(index), cancellationToken);
        await store.FlushAsync(cancellationToken);
        return index;
    }

    /// <summary>Loads the page list header from <paramref name="store"/>.</summary>
    internal static async Task<PageList> ReadHeaderAsync(IReadStore store, CancellationToken cancellationToken)
    {
        byte[] kept = await store.TryReadAsync(Identity, cancellationToken) ??
                      throw new SnapshotIntegrityException("The snapshot holds no page list.");
        return CollectionJson.Read<PageList>(kept);
    }

    /// <summary>Streams every stored listed page URL from <paramref name="store"/> (inline or chunked) without buffering huge lists.</summary>
    internal static async IAsyncEnumerable<string> StreamPagesAsync(
        IReadStore store,
        PageList header,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (header.ChunkCount <= 0)
        {
            foreach (string url in header.Pages)
                yield return url;
            yield break;
        }

        for (int i = 0; i < header.ChunkCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] chunkBytes = await store.TryReadAsync(ChunkIdentity(i), cancellationToken) ??
                                throw new SnapshotIntegrityException($"The snapshot is missing page list chunk {i}.");
            PageListChunk chunk = CollectionJson.Read<PageListChunk>(chunkBytes);
            foreach (string url in chunk.Pages)
                yield return url;
        }
    }

    /// <summary>
    /// Extracts a coarse site-collection prefix (<c>host</c>, <c>host/sites/&lt;name&gt;</c>, or
    /// <c>host/teams/&lt;name&gt;</c>) to group listed pages by site locality before probing SharePoint webs.
    /// </summary>
    internal static string SitePrefixOf(PageAddress address)
    {
        string host = address.Host.ToLowerInvariant();
        string[] segments = address.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 2 &&
            (segments[0].Equals("sites", StringComparison.OrdinalIgnoreCase) ||
             segments[0].Equals("teams", StringComparison.OrdinalIgnoreCase)))
        {
            return $"{host}/{segments[0].ToLowerInvariant()}/{segments[1].ToLowerInvariant()}";
        }

        return host;
    }

    private static Task WriteChunkAsync(
        IReadStore store,
        int chunkIndex,
        IReadOnlyList<string> pages,
        CancellationToken cancellationToken) =>
        store.KeepAsync(
            ChunkIdentity(chunkIndex),
            "PageListChunk",
            AcquisitionStatus.Complete,
            null,
            CollectionJson.Bytes(new PageListChunk(pages.ToArray())),
            cancellationToken);

    internal sealed record PageListChunk(IReadOnlyList<string> Pages);
}
