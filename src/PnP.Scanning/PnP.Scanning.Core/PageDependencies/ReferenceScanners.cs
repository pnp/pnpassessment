#nullable enable
using System.Net;

namespace PnP.Scanning.Core.PageDependencies;

/// <summary>Finds references in markup: every directive, server control and HTML tag, matched against the patterns.</summary>
internal static class MarkupScanner
{
    /// <summary>Every reference the markup holds, in document order.</summary>
    internal static IEnumerable<FoundReference> Scan(string markup, ReferencePatterns patterns)
    {
        foreach (MarkupTag tag in MarkupTagReader.ReadAll(markup))
        {
            string foundIn = tag.IsDirective
                ? FoundInValues.PageDirective
                : tag.IsServerControl
                    ? FoundInValues.ControlAttribute
                    : FoundInValues.HtmlAttribute;
            foreach (ReferencePattern pattern in patterns.For(foundIn, tag.Name))
            {
                if (!tag.Attributes.TryGetValue(pattern.Attribute, out string? raw) || raw.Length == 0)
                    continue;

                foreach (FoundReference found in ReferenceValues.Expand(pattern, raw, WebUtility.HtmlDecode(raw) ?? raw, tag.Line))
                    yield return found;
            }
        }
    }
}

/// <summary>
/// Finds references in properties: page fields, web part properties, web settings and custom action properties,
/// matched against the patterns.
/// </summary>
internal static class PropertyScanner
{
    /// <summary>Every reference the properties hold, in pattern order.</summary>
    internal static IEnumerable<FoundReference> Scan(PropertyBag bag, ReferencePatterns patterns)
    {
        foreach (ReferencePattern pattern in patterns.For(bag.FoundIn, bag.On))
        {
            if (!bag.Values.TryGetValue(pattern.Attribute, out string? value))
                continue;

            if (pattern.Yields == DependencyTypes.Column && bag.FoundIn == FoundInValues.PageField)
            {
                // A page field names its column by being there, whatever its value. A value with markup is HTML
                // content of the page, read like the page body.
                yield return new FoundReference(bag.FoundIn, DependencyTypes.Column, pattern.Attribute)
                {
                    Attribute = pattern.Attribute,
                    Pattern = pattern
                };
                if (value is not null && value.Contains('<'))
                {
                    yield return new FoundReference(bag.FoundIn, DependencyTypes.HtmlContent, pattern.Attribute)
                    {
                        Attribute = pattern.Attribute,
                        Pattern = pattern,
                        InHand = DependencyContent.FromMarkup(value)
                    };
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(value))
                continue;

            foreach (FoundReference found in ReferenceValues.Expand(pattern, value, value, 0))
                yield return found;
        }
    }
}

/// <summary>Turns the value a pattern matched into the references it holds.</summary>
internal static class ReferenceValues
{
    /// <summary>
    /// The references one matched value holds. Something held inside the holder (a web part zone, HTML content) is one
    /// reference. A path value names one file, unless its pattern names a separator, as the bar of JSLink: a bar in the
    /// query of an address, such as a list of fonts, does not separate files. A path value that names no path wherever
    /// it is found, such as an image written inline as a data: URL, is no reference: it is let go at once, so the walk
    /// does not hold its text.
    /// </summary>
    /// <param name="pattern">The pattern that matched.</param>
    /// <param name="raw">The value as written.</param>
    /// <param name="value">The value decoded.</param>
    /// <param name="line">The line it was found on, or 0.</param>
    internal static IEnumerable<FoundReference> Expand(ReferencePattern pattern, string raw, string value, int line)
    {
        DependencyTypeEntry type = DependencyTypeTable.Get(pattern.Yields);
        if (type.Address == AddressForm.Inside)
        {
            bool html = pattern.Yields == DependencyTypes.HtmlContent;
            yield return new FoundReference(pattern.FoundIn, pattern.Yields, html ? pattern.Attribute : raw)
            {
                Value = html ? pattern.Attribute : value.Trim(),
                Attribute = pattern.Attribute,
                Line = line,
                Pattern = pattern,
                InHand = html ? DependencyContent.FromMarkup(value) : null
            };
            yield break;
        }

        if (type.Address != AddressForm.Path || pattern.Separator is not { Length: > 0 } separator ||
            !value.Contains(separator, StringComparison.Ordinal))
        {
            if (Kept(type, pattern, value))
            {
                yield return new FoundReference(pattern.FoundIn, pattern.Yields, raw)
                {
                    Value = value, Attribute = pattern.Attribute, Line = line, Pattern = pattern
                };
            }

            yield break;
        }

        foreach (string one in value.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Kept(type, pattern, one))
            {
                yield return new FoundReference(pattern.FoundIn, pattern.Yields, one)
                {
                    Value = one, Attribute = pattern.Attribute, Line = line, Pattern = pattern
                };
            }
        }
    }

    // Whether a value the pattern matched is a reference: the pattern accepts it and it is not conclusively empty or
    // invalid (such as a data: URL or an empty list GUID).
    private static bool Kept(DependencyTypeEntry type, ReferencePattern pattern, string value)
    {
        if (!pattern.Accepts(value))
            return false;

        return type.Address switch
        {
            AddressForm.Path => PathLocator.NamesAPath(value, pattern.Decoded),
            AddressForm.ListReference =>
                value.Trim().Trim('{', '}').Trim() is { Length: > 0 } trimmed &&
                (!Guid.TryParse(trimmed, out Guid id) || id != Guid.Empty),
            AddressForm.HandlerType or AddressForm.AssemblyName => value.Split(',')[0].Trim().Length > 0,
            AddressForm.PageLibraryColumn or AddressForm.PageWebNavigation => !string.IsNullOrWhiteSpace(value),
            _ => true
        };
    }
}
