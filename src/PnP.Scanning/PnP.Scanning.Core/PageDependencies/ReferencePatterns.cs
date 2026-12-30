#nullable enable
using System.Text.Json;

namespace PnP.Scanning.Core.PageDependencies;

/// <summary>
/// Where a classic page, or a file or setting it uses, can name another dependency: an attribute of a
/// directive, server control or HTML tag, a page field, a web part property or a web setting.
/// </summary>
/// <param name="Ordinal">The position of the pattern in the pattern file.</param>
/// <param name="FoundIn">Where the reference is found, one of <see cref="FoundInValues.Matched"/>.</param>
/// <param name="On">The directive, control, tag or web part type the pattern applies to, or "*" for every one.</param>
/// <param name="Attribute">The attribute, field or property that holds the reference.</param>
/// <param name="Yields">The type of the dependency the reference names, one of <see cref="DependencyTypes"/>.</param>
/// <param name="Only">When set, a comma-separated list of extensions: a value is a reference only when its path ends in one.</param>
/// <param name="Under">When set, the folder a value that is not server-relative is looked for in.</param>
/// <param name="ReadsText">True when the file named is read as text, not only checked.</param>
/// <param name="Separator">
/// When set, what separates the several paths one value names, such as the bar of a JSLink value. Any other value names
/// one path, whatever it holds.
/// </param>
/// <param name="Decoded">
/// True when the value is a server-relative path as SharePoint gives it, not as markup writes it, such as the master page
/// a web uses: it is taken as it is named, so a # or % in a name is part of it.
/// </param>
internal sealed record ReferencePattern(
    int Ordinal,
    string FoundIn,
    string On,
    string Attribute,
    string Yields,
    string? Only,
    string? Under,
    bool ReadsText,
    string? Separator = null,
    bool Decoded = false)
{
    /// <summary>Whether the pattern applies to the directive, control, tag or web part type named.</summary>
    internal bool AppliesTo(string foundIn, string on) =>
        string.Equals(FoundIn, foundIn, StringComparison.Ordinal) &&
        (On == "*" || string.Equals(On, on, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a value is a reference of this pattern: always, unless the pattern names the extensions it accepts.</summary>
    internal bool Accepts(string value) => Only is null || EndsInOneOf(value, Only);

    // Whether the path a value names, after unwrapping $SPUrl and without what follows a question mark or a hash and
    // without the spaces around it, ends in one of the extensions.
    private static bool EndsInOneOf(string value, string extensions)
    {
        string unwrapped = PathLocator.UnwrapExpression(value);
        int cut = unwrapped.IndexOfAny(['?', '#']);
        string path = (cut < 0 ? unwrapped : unwrapped[..cut]).Trim();
        string leaf = path[(path.LastIndexOf('/') + 1)..];
        int dot = leaf.LastIndexOf('.');
        return dot > 0 && extensions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(leaf[dot..], StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// The reference patterns, loaded from the embedded pattern file. The patterns decide what the walk reads, so their
/// version is part of what a collection depends on.
/// </summary>
internal sealed class ReferencePatterns
{
    /// <summary>The name of the embedded pattern file.</summary>
    internal const string ResourceName = "PnP.Scanning.Core.PageDependencies.ReferencePatterns.json";

    private static readonly Lazy<ReferencePatterns> embedded = new(LoadEmbedded);

    private readonly Dictionary<string, ReferencePattern[]> byFoundIn;

    /// <summary>Validates and indexes patterns.</summary>
    /// <exception cref="InvalidDataException">A pattern names a value outside the vocabulary or misses a field.</exception>
    internal ReferencePatterns(int version, IEnumerable<ReferencePattern> patterns)
    {
        if (version < 1)
            throw new InvalidDataException("The reference pattern version must be 1 or higher.");

        Version = version;
        All = patterns.ToArray();
        foreach (ReferencePattern pattern in All)
        {
            if (!FoundInValues.Matched.Contains(pattern.FoundIn, StringComparer.Ordinal))
                throw new InvalidDataException($"Reference pattern {pattern.Ordinal} names an unknown 'found in' value '{pattern.FoundIn}'.");
            if (!DependencyTypeTable.Contains(pattern.Yields))
                throw new InvalidDataException($"Reference pattern {pattern.Ordinal} names an unknown type '{pattern.Yields}'.");
            if (string.IsNullOrWhiteSpace(pattern.On) || string.IsNullOrWhiteSpace(pattern.Attribute))
                throw new InvalidDataException($"Reference pattern {pattern.Ordinal} has no target or no attribute.");
        }

        byFoundIn = All.GroupBy(pattern => pattern.FoundIn, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
    }

    /// <summary>The patterns shipped with the tool.</summary>
    internal static ReferencePatterns Embedded => embedded.Value;

    /// <summary>The version of the pattern file.</summary>
    internal int Version { get; }

    /// <summary>Every pattern, in file order.</summary>
    internal IReadOnlyList<ReferencePattern> All { get; }

    /// <summary>The patterns for a 'found in' value and a directive, control, tag or web part type, in file order.</summary>
    internal IEnumerable<ReferencePattern> For(string foundIn, string on) =>
        byFoundIn.TryGetValue(foundIn, out ReferencePattern[]? patterns)
            ? patterns.Where(pattern => pattern.AppliesTo(foundIn, on))
            : Array.Empty<ReferencePattern>();

    /// <summary>Reads a pattern file.</summary>
    /// <exception cref="InvalidDataException">The file is not a valid pattern file.</exception>
    internal static ReferencePatterns Parse(Stream json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("version", out JsonElement version) || version.ValueKind != JsonValueKind.Number ||
                !root.TryGetProperty("patterns", out JsonElement entries) || entries.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The reference pattern file needs a version and a list of patterns.");

            return new ReferencePatterns(
                version.GetInt32(),
                entries.EnumerateArray().Select((entry, ordinal) => new ReferencePattern(
                    ordinal,
                    Text(entry, "foundIn") ?? "",
                    Text(entry, "on") ?? "",
                    Text(entry, "attribute") ?? "",
                    Text(entry, "yields") ?? "",
                    Text(entry, "only"),
                    Text(entry, "under"),
                    Flag(entry, "readsText"),
                    Text(entry, "separator"),
                    Flag(entry, "decoded"))).ToArray());
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The reference pattern file is not valid JSON.", exception);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("The reference pattern version is not a whole number.", exception);
        }
    }

    // A string member of a pattern, or null when it is missing or empty.
    private static string? Text(JsonElement entry, string name) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    // A true/false member of a pattern: true only when it is there and true.
    private static bool Flag(JsonElement entry, string name) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out JsonElement value) &&
        value.ValueKind == JsonValueKind.True;

    private static ReferencePatterns LoadEmbedded()
    {
        using Stream stream = typeof(ReferencePatterns).Assembly.GetManifestResourceStream(ResourceName) ??
                              throw new InvalidOperationException($"The embedded resource {ResourceName} is missing.");
        return Parse(stream);
    }
}
