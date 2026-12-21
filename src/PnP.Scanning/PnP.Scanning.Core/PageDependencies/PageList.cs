#nullable enable
namespace PnP.Scanning.Core.PageDependencies;

/// <summary>
/// The pages a customer listed for page analysis, as absolute page URLs. The list is read once, when collection
/// starts, and kept in the snapshot, so a restart and every later analysis use the same list.
/// </summary>
/// <param name="Pages">The page URLs as listed, trimmed, in the order of the file.</param>
internal sealed record PageList(IReadOnlyList<string> Pages)
{
    /// <summary>
    /// The most pages one run analyzes. Runs on a test site measured about 2.3 s and 250 KiB of database for each listed
    /// page (design note, section 8.3).
    /// </summary>
    internal const int Limit = 100;

    /// <summary>The identity of the page list in the snapshot.</summary>
    internal const string Identity = "PageList|pages";

    /// <summary>
    /// When collection read the list from its file, in UTC: when collection started. Kept with the list, so every
    /// analysis of the snapshot gives the run the same time.
    /// </summary>
    public DateTime ReadAtUtc { get; init; }

    /// <summary>
    /// Reads a page list: one absolute page URL per line. Blank lines and lines starting with # are left out. A page
    /// listed twice, also in another case, counts once against the limit.
    /// </summary>
    /// <exception cref="FormatException">A line is not an absolute page URL, the list is empty, or it is over the limit.</exception>
    internal static PageList Parse(IEnumerable<string> lines, int limit = Limit)
    {
        List<string> pages = [];
        List<int> wrong = [];
        HashSet<DependencyKey> distinct = [];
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

            if (distinct.Add(page.Key) && distinct.Count > limit)
                throw new FormatException($"The page list holds more than {limit} pages, the most one run analyzes.");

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

        return new PageList(pages);
    }

    /// <summary>Reads the page list from a file.</summary>
    /// <exception cref="FormatException">See <see cref="Parse"/>.</exception>
    internal static PageList Read(string path) => Parse(File.ReadLines(path));
}
