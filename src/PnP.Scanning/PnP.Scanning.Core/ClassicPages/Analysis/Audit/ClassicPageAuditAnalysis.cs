#nullable enable
using System.Security.Cryptography;
using System.Text.Json;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;

namespace PnP.Scanning.Core.ClassicPages.Analysis.Audit;

/// <summary>
/// Retains audit event counts and stable user hashes reduced from one saved response.
/// </summary>
internal sealed record ClassicAuditPageStats(string PageUrl, int Views, int Creates, int Edits, string[] UserHashes);

/// <summary>
/// Reduces saved audit responses into page statistics without online access.
/// </summary>
internal static class ClassicPageAuditAnalysis
{
    internal static IEqualityComparer<string> LocatorComparer { get; } = new FullLocatorComparer();

    /// <summary>Preserves the original path-case policy while comparing query/fragment suffixes exactly, without parameter reordering.</summary>
    internal static bool LocatorEquals(string? left, string? right) => LocatorComparer.Equals(left, right);

    /// <summary>Builds a comparison-only key with the historical path-case policy and an opaque unchanged query/fragment suffix.</summary>
    internal static string LocatorKey(string value)
    {
        int delimiter = value.IndexOfAny(['?', '#']);
        return delimiter < 0 ? value.ToUpperInvariant() : value[..delimiter].ToUpperInvariant() + value[delimiter..];
    }

    /// <summary>
    /// Reduces one saved audit records response into per-page event counts and user hashes.
    /// </summary>
    internal static ClassicAuditPageStats[] Parse(string body)
    {
        using JsonDocument? doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("value", out JsonElement values) || values.ValueKind != JsonValueKind.Array)
            throw new SnapshotIntegrityException("Succeeded audit query has no records array.");
        Dictionary<string, (int Views, int Creates, int Edits, HashSet<string> Users)>? results =
            new Dictionary<string, (int Views, int Creates, int Edits, HashSet<string> Users)>(LocatorComparer);
        foreach (JsonElement record in values.EnumerateArray())
        {
            if (record.ValueKind != JsonValueKind.Object ||
                !record.TryGetProperty("operation", out JsonElement operation) ||
                !TryGetJsonString(operation, out string? op) ||
                !record.TryGetProperty("objectId", out JsonElement objectId) ||
                !TryGetJsonString(objectId, out string? url))
                continue;
            if (string.IsNullOrEmpty(url) || !IsAspxLocator(url)) continue;
            if (!results.TryGetValue(url, out (int Views, int Creates, int Edits, HashSet<string> Users) value))
                value = (0, 0, 0, new(StringComparer.Ordinal));
            if (record.TryGetProperty("userId", out JsonElement user) &&
                TryGetJsonString(user, out string? userId) &&
                !string.IsNullOrEmpty(userId) &&
                value.Users.Count < 10_000)
                value.Users.Add(
                    Convert.ToHexString(
                        SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(userId.ToUpperInvariant()))));
            results[url] = (
                value.Views + (string.Equals(op, "ClassicPageViewed", StringComparison.OrdinalIgnoreCase) ? 1 : 0),
                value.Creates + (string.Equals(op, "ClassicPageCreated", StringComparison.OrdinalIgnoreCase) ? 1 : 0),
                value.Edits + (string.Equals(op, "ClassicPageEdited", StringComparison.OrdinalIgnoreCase) ? 1 : 0),
                value.Users);
        }

        return results.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => new ClassicAuditPageStats(
                x.Key,
                x.Value.Views,
                x.Value.Creates,
                x.Value.Edits,
                x.Value.Users.OrderBy(y => y, StringComparer.Ordinal).ToArray()))
            .ToArray();
    }

    /// <summary>
    /// Extracts a JSON string safely so an unpaired escaped UTF-16 surrogate in one Purview record is isolated to that
    /// field/record instead of aborting the entire analysis run.
    /// </summary>
    private static bool TryGetJsonString(JsonElement element, out string? value)
    {
        value = null;
        if (element.ValueKind != JsonValueKind.String) return false;
        try
        {
            value = element.GetString();
            return value != null;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Checks whether a raw URI path (before query/fragment) contains any literal or percent-encoded '.' / '..'
    /// traversal segment (e.g. '.', '..', '%2e', '%2e%2e', '.%2e', '%2e.') or literal/encoded backslash.
    /// </summary>
    internal static bool HasUnsafePathSegment(ReadOnlySpan<char> rawPath)
    {
        if (rawPath.IndexOf('\\') >= 0) return true;
        for (int i = 0; i + 2 < rawPath.Length; i++)
            if (rawPath[i] == '%' && rawPath[i + 1] == '5' && rawPath[i + 2] is 'c' or 'C')
                return true;

        int start = 0;
        while (start <= rawPath.Length)
        {
            int slash = rawPath[start..].IndexOf('/');
            ReadOnlySpan<char> segment = slash < 0 ? rawPath[start..] : rawPath.Slice(start, slash);
            if (IsDotSegment(segment)) return true;
            if (slash < 0) break;
            start += slash + 1;
        }

        return false;
    }

    /// <summary>Matches a path segment that decodes to '.' or '..' via literal dots and/or %2e/%2E escapes.</summary>
    private static bool IsDotSegment(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty) return false;
        int dots = 0;
        int pos = 0;
        while (pos < segment.Length)
        {
            if (segment[pos] == '.')
            {
                dots++;
                pos++;
            }
            else if (pos + 2 < segment.Length &&
                     segment[pos] == '%' &&
                     segment[pos + 1] == '2' &&
                     segment[pos + 2] is 'e' or 'E')
            {
                dots++;
                pos += 3;
            }
            else
            {
                return false;
            }

            if (dots > 2) return false;
        }

        return dots is 1 or 2;
    }

    /// <summary>
    /// Checks the URI path and verified HTTPS locator invariants while retaining the original complete event locator as
    /// the aggregation key. Rejects non-HTTPS schemes, non-default ports, userinfo, dot-segment path traversal and
    /// malformed paths so audit entries that cannot be attributed cleanly never enter downstream materialization.
    /// </summary>
    private static bool IsAspxLocator(string locator)
    {
        Uri? uri;
        ReadOnlySpan<char> rawPath;
        if (locator.StartsWith('/') && !locator.StartsWith("//", StringComparison.Ordinal))
        {
            int end = locator.IndexOfAny(['?', '#']);
            rawPath = end < 0 ? locator.AsSpan() : locator.AsSpan(0, end);
            if (HasUnsafePathSegment(rawPath) ||
                !Uri.TryCreate("https://audit.invalid" + locator, UriKind.Absolute, out uri) ||
                uri.Scheme != "https" ||
                !uri.IsDefaultPort ||
                !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.Equals(uri.Host, "audit.invalid", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        else
        {
            if (!Uri.TryCreate(locator, UriKind.Absolute, out uri) ||
                uri.Scheme != "https" ||
                !uri.IsDefaultPort ||
                !string.IsNullOrEmpty(uri.UserInfo))
                return false;
            int authorityStart = locator.IndexOf("://", StringComparison.Ordinal) + 3;
            int suffixStart = locator.IndexOfAny(['/', '?', '#'], authorityStart);
            if (suffixStart < 0 || locator[suffixStart] != '/') return false;
            int end = locator.IndexOfAny(['?', '#'], suffixStart);
            rawPath = end < 0 ? locator.AsSpan(suffixStart) : locator.AsSpan(suffixStart, end - suffixStart);
            if (HasUnsafePathSegment(rawPath)) return false;
        }

        return ClassicPageRules.IsAspxFile(null, uri.AbsolutePath);
    }

    /// <summary>Retains the full item-address suffix as opaque observed evidence while keeping historical case-insensitive path comparison.</summary>
    private sealed class FullLocatorComparer : IEqualityComparer<string>
    {
        /// <summary>Compares path/authority without case and the complete unmodified query/fragment suffix with ordinal semantics.</summary>
        public bool Equals(string? left, string? right)
        {
            if (left == null || right == null) return left == right;
            return string.Equals(LocatorKey(left), LocatorKey(right), StringComparison.Ordinal);
        }

        /// <summary>Hashes the same path and opaque-suffix components used by equality.</summary>
        public int GetHashCode(string value)
        {
            return StringComparer.Ordinal.GetHashCode(LocatorKey(value));
        }
    }
}