#nullable enable
namespace PnP.Scanning.Core.PageDependencies;

/// <summary>
/// One directive or tag of a markup file. A directive has the prefix "@", a server control the prefix written before
/// its colon, and a plain HTML tag none. Attribute values are as written: quotes removed, nothing decoded.
/// </summary>
/// <param name="Prefix">"@" for a directive, the control prefix for a server control, empty for HTML.</param>
/// <param name="Name">The directive name, the control name without its prefix, or the HTML tag name.</param>
/// <param name="Attributes">The attributes by name, without regard to case; the first value of a name wins.</param>
/// <param name="Line">The 1-based line the directive or tag starts on.</param>
internal sealed record MarkupTag(string Prefix, string Name, IReadOnlyDictionary<string, string> Attributes, int Line)
{
    /// <summary>True for a directive such as &lt;%@ Page ... %&gt;.</summary>
    internal bool IsDirective => Prefix == "@";

    /// <summary>True for a server control such as &lt;WebPartPages:WebPartZone ...&gt;.</summary>
    internal bool IsServerControl => Prefix.Length > 0 && !IsDirective;
}

/// <summary>
/// Reads ASP.NET markup (.aspx, .master, .ascx) or a piece of HTML into the flat list of its directives and tags, in
/// document order. Nesting is not kept, because a reference pattern looks at one tag at a time. Server comments, HTML
/// comments, code blocks and the inside of script and style elements are skipped. Text only, no IO: any input gives a
/// list, and markup that is cut off gives the tags before the cut.
/// </summary>
internal static class MarkupTagReader
{
    /// <summary>Lists every directive and tag of the text.</summary>
    internal static IReadOnlyList<MarkupTag> Read(string text) => ReadAll(text).ToList();

    /// <summary>
    /// Streams directives and tags of the text in document order without materializing the full tag list up front,
    /// so a caller that stops at a reference budget does not scan or allocate past the stop point.
    /// </summary>
    internal static IEnumerable<MarkupTag> ReadAll(string text)
    {
        int line = 1;
        int counted = 0;
        int at = 0;
        while (at < text.Length)
        {
            int open = text.IndexOf('<', at);
            if (open < 0 || open + 1 >= text.Length)
                yield break;

            if (Starts(text, open, "<%--"))
            {
                at = After(text, open + 4, "--%>");
            }
            else if (Starts(text, open, "<%@"))
            {
                int end = text.IndexOf("%>", open + 3, StringComparison.Ordinal);
                int stop = end < 0 ? text.Length : end;
                int cursor = open + 3;
                string name = Word(text, ref cursor, stop);
                line = AdvanceLine(text, ref counted, open, line);
                yield return new MarkupTag("@", name, Attributes(text, ref cursor, stop), line);
                at = end < 0 ? text.Length : end + 2;
            }
            else if (Starts(text, open, "<%"))
            {
                at = After(text, open + 2, "%>");
            }
            else if (Starts(text, open, "<!--"))
            {
                at = After(text, open + 4, "-->");
            }
            else if (char.IsAsciiLetter(text[open + 1]))
            {
                int cursor = open + 1;
                string full = Word(text, ref cursor, text.Length);
                IReadOnlyDictionary<string, string> attributes = Attributes(text, ref cursor, text.Length);
                int colon = full.IndexOf(':', StringComparison.Ordinal);
                line = AdvanceLine(text, ref counted, open, line);
                yield return new MarkupTag(
                    colon < 0 ? string.Empty : full[..colon],
                    colon < 0 ? full : full[(colon + 1)..],
                    attributes,
                    line);
                bool raw = full.Equals("script", StringComparison.OrdinalIgnoreCase) ||
                           full.Equals("style", StringComparison.OrdinalIgnoreCase);
                bool closed = cursor >= 2 && text[cursor - 2] == '/';
                at = raw && !closed ? After(text, cursor, "</" + full) : cursor;
            }
            else
            {
                at = open + 1;
            }
        }
    }

    // Counts line breaks between the previous tag position and the next one.
    private static int AdvanceLine(string text, ref int counted, int position, int line)
    {
        while (counted < position)
        {
            int next = text.IndexOf('\n', counted, position - counted);
            if (next < 0)
            {
                counted = position;
                break;
            }

            line++;
            counted = next + 1;
        }

        return line;
    }

    private static bool Starts(string text, int at, string marker) =>
        at + marker.Length <= text.Length && string.CompareOrdinal(text, at, marker, 0, marker.Length) == 0;

    // The position after the next marker, or the end of the text when there is none.
    private static int After(string text, int from, string marker)
    {
        int found = from >= text.Length ? -1 : text.IndexOf(marker, from, StringComparison.OrdinalIgnoreCase);
        return found < 0 ? text.Length : found + marker.Length;
    }

    // Reads a directive or tag name at the cursor, after any white space.
    private static string Word(string text, ref int cursor, int stop)
    {
        while (cursor < stop && char.IsWhiteSpace(text[cursor]))
            cursor++;

        int start = cursor;
        while (cursor < stop && (char.IsLetterOrDigit(text[cursor]) || text[cursor] is ':' or '-' or '_' or '.'))
            cursor++;

        return text[start..cursor];
    }

    // Reads attributes up to the end of the tag and leaves the cursor after its closing bracket, or at the stop.
    // The first value of a name wins; a name without a value gets an empty one.
    private static IReadOnlyDictionary<string, string> Attributes(string text, ref int cursor, int stop)
    {
        Dictionary<string, string> attributes = new(StringComparer.OrdinalIgnoreCase);

        while (cursor < stop)
        {
            char next = text[cursor];
            if (next == '>')
            {
                cursor++;
                break;
            }

            if (char.IsWhiteSpace(next) || next == '/')
            {
                cursor++;
                continue;
            }

            if (Starts(text, cursor, "<%"))
            {
                cursor = Math.Min(stop, After(text, cursor + 2, "%>"));
                continue;
            }

            int start = cursor;
            while (cursor < stop && !char.IsWhiteSpace(text[cursor]) && text[cursor] is not ('=' or '>' or '/'))
                cursor++;

            string name = text[start..cursor];
            while (cursor < stop && char.IsWhiteSpace(text[cursor]))
                cursor++;

            string value = string.Empty;
            if (cursor < stop && text[cursor] == '=')
            {
                cursor++;
                while (cursor < stop && char.IsWhiteSpace(text[cursor]))
                    cursor++;

                if (cursor < stop && text[cursor] is '"' or '\'')
                {
                    char quote = text[cursor];

                    // A value that starts with an expression may hold the same quote inside the expression, so the
                    // closing quote is looked for after the expression.
                    int expression = Starts(text, cursor + 1, "<%")
                        ? text.IndexOf("%>", cursor + 1, StringComparison.Ordinal)
                        : -1;
                    int close = text.IndexOf(quote, expression >= 0 ? expression + 2 : cursor + 1);
                    int end = close < 0 || close > stop ? stop : close;
                    value = text[(cursor + 1)..end];
                    cursor = Math.Min(stop, end + 1);
                }
                else
                {
                    int begin = cursor;
                    while (cursor < stop && !char.IsWhiteSpace(text[cursor]) && text[cursor] != '>')
                        cursor++;

                    value = text[begin..cursor];
                }
            }

            if (name.Length > 0)
                attributes.TryAdd(name, value);
        }

        return attributes;
    }
}
