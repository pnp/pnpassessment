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
        int skippedLocators = 0;
        Dictionary<string, int>? skippedByReason = null;
        foreach (JsonElement record in values.EnumerateArray())
        {
            if (record.ValueKind != JsonValueKind.Object ||
                !record.TryGetProperty("operation", out JsonElement operation) ||
                !TryGetJsonString(operation, out string? op))
                continue;
            if (!record.TryGetProperty("objectId", out JsonElement objectId))
            {
                skippedLocators++;
                skippedByReason ??= new Dictionary<string, int>(StringComparer.Ordinal);
                skippedByReason["missing_object_id"] =
                    skippedByReason.GetValueOrDefault("missing_object_id") + 1;
                continue;
            }

            if (!TryGetJsonString(objectId, out string? url))
            {
                skippedLocators++;
                skippedByReason ??= new Dictionary<string, int>(StringComparer.Ordinal);
                skippedByReason["invalid_object_id_token"] =
                    skippedByReason.GetValueOrDefault("invalid_object_id_token") + 1;
                continue;
            }

            if (string.IsNullOrEmpty(url))
            {
                skippedLocators++;
                skippedByReason ??= new Dictionary<string, int>(StringComparer.Ordinal);
                skippedByReason["empty_locator"] = skippedByReason.GetValueOrDefault("empty_locator") + 1;
                continue;
            }

            if (!IsAspxLocator(url))
            {
                // Classify only malformed/non-HTTPS/unsafe locators as skipped-locator warnings (normal non-.aspx
                // SharePoint events that still parse as valid HTTPS URLs are ordinary out-of-scope audit records).
                string? rejectReason = ClassifyMalformedAuditLocator(url);
                if (rejectReason != null)
                {
                    skippedLocators++;
                    skippedByReason ??= new Dictionary<string, int>(StringComparer.Ordinal);
                    skippedByReason[rejectReason] = skippedByReason.GetValueOrDefault(rejectReason) + 1;
                }

                continue;
            }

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

        if (skippedLocators > 0 && skippedByReason != null)
        {
            string summary = string.Join(
                ", ",
                skippedByReason.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
            Serilog.Log.Warning(
                "[Audit] skipped {SkippedCount} malformed/unsupported Purview audit locator(s) during parsing ({Reasons})",
                skippedLocators,
                summary);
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

    private const int HttpsPrefixLength = 8; // "https://".Length

    /// <summary>
    /// Checks whether a raw URI path (before query/fragment) contains any literal or percent-encoded '.' / '..'
    /// traversal segment (e.g. '.', '..', '%2e', '%2e%2e', '.%2e', '%2e.'), literal/encoded backslash, or ASCII control char.
    /// </summary>
    internal static bool HasUnsafePathSegment(ReadOnlySpan<char> rawPath)
    {
        for (int i = 0; i < rawPath.Length; i++)
        {
            char c = rawPath[i];
            if (c == '\\' || char.IsControl(c)) return true;
            if (c == '/' && i + 1 < rawPath.Length && rawPath[i + 1] == '/') return true;
            if (c == '%' && i + 2 < rawPath.Length && rawPath[i + 1] == '5' && rawPath[i + 2] is 'c' or 'C')
                return true;
        }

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

    /// <summary>
    /// Classifies why a non-empty Purview audit locator failed validation (using only redacted reason codes — never
    /// logging hostnames, paths, query strings, or user info). Returns <c>null</c> for a syntactically valid HTTPS or
    /// server-relative locator that simply does not end in <c>.aspx</c>.
    /// </summary>
    private static string? ClassifyMalformedAuditLocator(string locator)
    {
        if (locator.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return "non_https_scheme";
        if (locator.StartsWith('/'))
        {
            if (locator.StartsWith("//", StringComparison.Ordinal) || char.IsWhiteSpace(locator[^1]))
                return "invalid_relative_locator";
            int end = locator.IndexOfAny(['?', '#']);
            ReadOnlySpan<char> rawPath = end < 0 ? locator.AsSpan() : locator.AsSpan(0, end);
            if (HasUnsafePathSegment(rawPath) ||
                !Uri.TryCreate("https://audit.invalid" + locator, UriKind.Absolute, out Uri? relUri) ||
                relUri.Scheme != "https" ||
                !relUri.IsDefaultPort ||
                !string.IsNullOrEmpty(relUri.UserInfo) ||
                !string.Equals(relUri.Host, "audit.invalid", StringComparison.OrdinalIgnoreCase))
                return "invalid_relative_locator";
            return null;
        }

        if (!TryParseStrictHttpsLocator(locator, out _, out _, out bool hasExplicitPath) || !hasExplicitPath)
            return "invalid_https_locator";
        return null;
    }

    /// <summary>
    /// Validates an absolute HTTPS locator using a literal case-insensitive <c>https://</c> prefix (rejecting backslash
    /// scheme/authority delimiters that .NET <see cref="Uri.TryCreate"/> accepts, non-default ports, userinfo, leading or
    /// trailing whitespace, backslashes/control characters before query/fragment, and dot-segment traversal).
    /// Extracts the server-relative suffix starting at '/' while preserving exact path encoding, query and fragment.
    /// </summary>
    internal static bool TryParseStrictHttpsLocator(
        string? locator,
        out Uri? uri,
        out string? serverRelativeSuffix,
        out bool hasExplicitPath)
    {
        uri = null;
        serverRelativeSuffix = null;
        hasExplicitPath = false;
        if (string.IsNullOrEmpty(locator) ||
            char.IsWhiteSpace(locator[0]) ||
            char.IsWhiteSpace(locator[^1]) ||
            !locator.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;

        int queryOrFragment = locator.IndexOfAny(['?', '#'], HttpsPrefixLength);
        ReadOnlySpan<char> beforeSuffix = queryOrFragment < 0
            ? locator.AsSpan(HttpsPrefixLength)
            : locator.AsSpan(HttpsPrefixLength, queryOrFragment - HttpsPrefixLength);
        if (beforeSuffix.IsEmpty || beforeSuffix[0] == '/')
            return false;
        for (int i = 0; i < beforeSuffix.Length; i++)
            if (beforeSuffix[i] == '\\' || char.IsControl(beforeSuffix[i]))
                return false;

        if (!Uri.TryCreate(locator, UriKind.Absolute, out uri) ||
            uri.Scheme != "https" ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
            return false;

        int suffixStart = locator.IndexOfAny(['/', '?', '#'], HttpsPrefixLength);
        if (suffixStart < 0)
        {
            serverRelativeSuffix = "/";
            return true;
        }

        hasExplicitPath = locator[suffixStart] == '/';
        string candidate = hasExplicitPath ? locator[suffixStart..] : "/" + locator[suffixStart..];
        if (candidate.StartsWith("//", StringComparison.Ordinal))
            return false;
        int pathEnd = candidate.IndexOfAny(['?', '#']);
        ReadOnlySpan<char> rawPath = pathEnd < 0 ? candidate.AsSpan() : candidate.AsSpan(0, pathEnd);
        if (HasUnsafePathSegment(rawPath))
            return false;

        serverRelativeSuffix = candidate;
        return true;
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
        if (locator.StartsWith('/') && !locator.StartsWith("//", StringComparison.Ordinal))
        {
            if (char.IsWhiteSpace(locator[^1])) return false;
            int end = locator.IndexOfAny(['?', '#']);
            ReadOnlySpan<char> rawPath = end < 0 ? locator.AsSpan() : locator.AsSpan(0, end);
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
            if (!TryParseStrictHttpsLocator(locator, out uri, out _, out bool hasExplicitPath) || !hasExplicitPath)
                return false;
        }

        return ClassicPageRules.IsAspxFile(null, uri!.AbsolutePath);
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