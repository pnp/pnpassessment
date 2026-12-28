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
    /// <summary>Shared distinct-user saturation cap enforced across SQLite materialization and CSV report exports.</summary>
    internal const int MaxUniqueUsers = 10_000;

    internal static IEqualityComparer<string> LocatorComparer { get; } = new FullLocatorComparer();
    internal static IEqualityComparer<string> AuditUriComparer { get; } = new AuditUriEqualityComparer();

    /// <summary>Preserves the original path-case policy while comparing query/fragment suffixes exactly, without parameter reordering.</summary>
    internal static bool LocatorEquals(string? left, string? right) => LocatorComparer.Equals(left, right);

    /// <summary>Compares two URI-encoded Purview audit locators using single-pass UTF-8 path decoding and exact opaque query/fragment suffixes.</summary>
    internal static bool AuditUriEquals(string? left, string? right) => AuditUriComparer.Equals(left, right);

    /// <summary>
    /// Builds a comparison-only physical address key with the historical path-case policy and an opaque unchanged
    /// query/fragment suffix. Never percent-decodes physical paths so distinct SharePoint folders like <c>A%20B</c>
    /// and <c>A B</c> retain distinct identities.
    /// </summary>
    internal static string LocatorKey(string value)
    {
        int delimiter = value.IndexOfAny(['?', '#']);
        return delimiter < 0 ? value.ToUpperInvariant() : value[..delimiter].ToUpperInvariant() + value[delimiter..];
    }

    /// <summary>
    /// Builds a comparison-only key for a URI-encoded Purview audit locator by decoding valid UTF-8 percent-encoded
    /// path segments once (preserving %2f encoded-slash boundaries and ASCII control escapes) while keeping any
    /// query/fragment suffix opaque and separated from the path with a non-NUL control delimiter (\x02).
    /// </summary>
    internal static string AuditUriKey(string auditLocator)
    {
        int delimiter = auditLocator.IndexOfAny(['?', '#']);
        string pathPart = delimiter < 0 ? auditLocator : auditLocator[..delimiter];
        string normalizedPath = NormalizePathForComparison(pathPart);
        return delimiter < 0 ? normalizedPath : normalizedPath + "\x02" + auditLocator[delimiter..];
    }

    /// <summary>
    /// Builds an audit-index lookup key for a discovered physical SharePoint file locator. Preserves literal percent
    /// sequences and literal <c>#</c> characters in decoded physical folder/file names (so <c>A%20B</c>, <c>A B</c>,
    /// and <c>A#B.aspx</c> stay exact), while normalizing only a verified leading site-collection prefix against
    /// <paramref name="ownerSiteUrl"/>.
    /// </summary>
    internal static string PhysicalPageAuditKey(string canonicalPageLocator, string? ownerSiteUrl = null)
    {
        int queryStart = canonicalPageLocator.IndexOf('?');
        string pathPart = queryStart < 0 ? canonicalPageLocator : canonicalPageLocator[..queryStart];
        string normalizedPath = NormalizePhysicalPagePathPrefixOnly(pathPart, ownerSiteUrl);
        return queryStart < 0 ? normalizedPath : normalizedPath + "\x02" + canonicalPageLocator[queryStart..];
    }

    private static string NormalizePhysicalPagePathPrefixOnly(string pathPart, string? ownerSiteUrl)
    {
        if (string.IsNullOrEmpty(pathPart))
            return string.Empty;
        if (pathPart.IndexOf('%') < 0 || string.IsNullOrEmpty(ownerSiteUrl))
            return pathPart.ToUpperInvariant();

        if (!TryParseStrictHttpsLocator(ownerSiteUrl, out Uri? siteUri, out string? siteSuffix, out _) ||
            siteSuffix == null)
            return pathPart.ToUpperInvariant();

        string trimmedSitePath = siteSuffix.Split(['?', '#'], 2)[0].TrimEnd('/');
        if (trimmedSitePath.Length == 0)
            return pathPart.ToUpperInvariant();

        int scheme = pathPart.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0)
            return pathPart.ToUpperInvariant();
        int firstSlash = pathPart.IndexOf('/', scheme + 3);
        if (firstSlash < 0)
            return pathPart.ToUpperInvariant();

        string pageAuthority = pathPart[..firstSlash];
        string siteAuthority = siteUri!.GetLeftPart(UriPartial.Authority);
        if (!string.Equals(pageAuthority, siteAuthority, StringComparison.OrdinalIgnoreCase))
            return pathPart.ToUpperInvariant();

        string relPath = pathPart[firstSlash..];
        string[] siteSegments = trimmedSitePath.TrimStart('/').Split('/');
        string[] pageSegments = relPath.TrimStart('/').Split('/');
        if (pageSegments.Length <= siteSegments.Length)
            return pathPart.ToUpperInvariant();

        for (int i = 0; i < siteSegments.Length; i++)
        {
            if (string.Equals(pageSegments[i], siteSegments[i], StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.Equals(
                    DecodeSegmentForComparison(pageSegments[i]),
                    DecodeSegmentForComparison(siteSegments[i]),
                    StringComparison.OrdinalIgnoreCase))
                return pathPart.ToUpperInvariant();
        }

        for (int i = 0; i < pageSegments.Length; i++)
        {
            pageSegments[i] = i < siteSegments.Length
                ? DecodeSegmentForComparison(pageSegments[i]).ToUpperInvariant()
                : pageSegments[i].ToUpperInvariant();
        }

        return pageAuthority.ToUpperInvariant() + "/" + string.Join('/', pageSegments);
    }

    /// <summary>
    /// Normalizes a URI or server-relative path (without query/fragment) for case- and Unicode-encoding-invariant
    /// comparison while keeping %2f encoded-slash segment boundaries and ASCII control escapes intact.
    /// </summary>
    internal static string NormalizePathForComparison(string pathPart)
    {
        if (string.IsNullOrEmpty(pathPart))
            return string.Empty;
        if (pathPart.IndexOf('%') < 0)
            return pathPart.ToUpperInvariant();

        string prefix;
        string relPath;
        int scheme = pathPart.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            int firstSlash = pathPart.IndexOf('/', scheme + 3);
            if (firstSlash < 0)
                return pathPart.ToUpperInvariant();
            prefix = pathPart[..firstSlash].ToUpperInvariant();
            relPath = pathPart[firstSlash..];
        }
        else
        {
            prefix = string.Empty;
            relPath = pathPart;
        }

        string[] segments = relPath.Split('/');
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i].Length > 0)
                segments[i] = DecodeSegmentForComparison(segments[i]).ToUpperInvariant();
        }

        return prefix + string.Join('/', segments);
    }

    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Decodes valid UTF-8 percent-encoded sequences inside one URI path segment while representing preserved escapes
    /// (%2f encoded slash, %00..%1F/%7F control bytes, and invalid UTF-8 sequences) with a control-character sentinel
    /// (\x01XX) that is strictly disjoint from decoded literal-percent text (e.g. %252F -> "%2F" != "\x012F").
    /// </summary>
    internal static string DecodeSegmentForComparison(string segment)
    {
        if (segment.IndexOf('%') < 0)
            return segment;

        System.Text.StringBuilder sb = new(segment.Length);
        List<byte>? pendingBytes = null;
        int i = 0;
        while (i < segment.Length)
        {
            if (segment[i] == '%' &&
                i + 2 < segment.Length &&
                TryParseHexByte(segment[i + 1], segment[i + 2], out byte value))
            {
                if (value == 0x2F || value < 0x20 || value == 0x7F)
                {
                    FlushPendingBytes(sb, ref pendingBytes, segment, i);
                    sb.Append('\x01').Append(char.ToUpperInvariant(segment[i + 1])).Append(char.ToUpperInvariant(segment[i + 2]));
                }
                else
                {
                    pendingBytes ??= [];
                    pendingBytes.Add(value);
                }

                i += 3;
                continue;
            }

            FlushPendingBytes(sb, ref pendingBytes, segment, i);
            sb.Append(segment[i]);
            i++;
        }

        FlushPendingBytes(sb, ref pendingBytes, segment, i);
        return sb.ToString();
    }

    private static void FlushPendingBytes(
        System.Text.StringBuilder sb,
        ref List<byte>? pendingBytes,
        string source,
        int endExclusive)
    {
        if (pendingBytes == null || pendingBytes.Count == 0)
            return;

        byte[] bytes = pendingBytes.ToArray();
        pendingBytes.Clear();
        try
        {
            sb.Append(StrictUtf8.GetString(bytes));
        }
        catch (System.Text.DecoderFallbackException)
        {
            int start = endExclusive - (bytes.Length * 3);
            for (int j = start; j < endExclusive; j += 3)
            {
                sb.Append('\x01')
                    .Append(char.ToUpperInvariant(source[j + 1]))
                    .Append(char.ToUpperInvariant(source[j + 2]));
            }
        }
    }

    private static bool TryParseHexByte(char hi, char lo, out byte value)
    {
        int h = HexVal(hi);
        int l = HexVal(lo);
        if (h < 0 || l < 0)
        {
            value = 0;
            return false;
        }

        value = (byte)((h << 4) | l);
        return true;
    }

    private static int HexVal(char c) =>
        c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'a' and <= 'f' => c - 'a' + 10,
            >= 'A' and <= 'F' => c - 'A' + 10,
            _ => -1,
        };

    private static bool IsClassicPageOperation(string operation) =>
        string.Equals(operation, "ClassicPageViewed", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(operation, "ClassicPageCreated", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(operation, "ClassicPageEdited", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reduces one saved audit records response into per-page event counts and user hashes.
    /// </summary>
    internal static ClassicAuditPageStats[] Parse(string body) => Parse(body, out _, null);

    /// <summary>
    /// Reduces one saved audit records response into per-page event counts and user hashes, recovering hostless
    /// server-relative locators from <c>auditData</c> when verified HTTPS context is present and returning the number
    /// of unrecognized/malformed records skipped.
    /// </summary>
    internal static ClassicAuditPageStats[] Parse(string body, out int skippedRecordCount, Guid? scanId = null)
    {
        using JsonDocument? doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("value", out JsonElement values) || values.ValueKind != JsonValueKind.Array)
            throw new SnapshotIntegrityException("Succeeded audit query has no records array.");
        Dictionary<string, (int Views, int Creates, int Edits, HashSet<string> Users)>? results =
            new Dictionary<string, (int Views, int Creates, int Edits, HashSet<string> Users)>(AuditUriComparer);
        int skippedLocators = 0;
        Dictionary<string, int>? skippedByReason = null;

        void RecordSkipped(string reason)
        {
            skippedLocators++;
            skippedByReason ??= new Dictionary<string, int>(StringComparer.Ordinal);
            skippedByReason[reason] = skippedByReason.GetValueOrDefault(reason) + 1;
        }

        foreach (JsonElement record in values.EnumerateArray())
        {
            if (record.ValueKind != JsonValueKind.Object)
            {
                RecordSkipped("invalid_record");
                continue;
            }

            if (!TryGetExactPropertySafe(record, "operation", out JsonElement operation) ||
                !TryGetJsonString(operation, out string? op) ||
                string.IsNullOrEmpty(op))
            {
                RecordSkipped("invalid_operation");
                continue;
            }

            if (!IsClassicPageOperation(op))
                continue;

            if (!TryGetExactPropertySafe(record, "objectId", out JsonElement objectId))
            {
                RecordSkipped("missing_object_id");
                continue;
            }

            if (!TryGetJsonString(objectId, out string? url))
            {
                RecordSkipped("invalid_object_id_token");
                continue;
            }

            if (string.IsNullOrEmpty(url))
            {
                RecordSkipped("empty_locator");
                continue;
            }

            if (!IsAspxLocator(url))
            {
                // Classify only malformed/non-HTTPS/unsafe locators as skipped-locator warnings (normal non-.aspx
                // SharePoint events that still parse as valid HTTPS URLs are ordinary out-of-scope audit records).
                string? rejectReason = ClassifyMalformedAuditLocator(url);
                if (rejectReason != null)
                    RecordSkipped(rejectReason);

                continue;
            }

            // Recover the verified HTTPS host for server-relative objectId values from auditData (e.g. SiteUrl)
            // so multi-host assessments (SharePoint + OneDrive / Multi-Geo) do not lose attribution.
            if (url.StartsWith('/'))
            {
                HostRecoveryOutcome recovery = TryRecoverHostlessLocator(record, url, out string? recovered);
                if (recovery == HostRecoveryOutcome.Conflict)
                {
                    RecordSkipped("conflicting_audit_data_authority");
                    continue;
                }

                if (recovery == HostRecoveryOutcome.Recovered)
                    url = recovered!;
            }

            if (!results.TryGetValue(url, out (int Views, int Creates, int Edits, HashSet<string> Users) value))
                value = (0, 0, 0, new(StringComparer.Ordinal));
            if (TryGetExactPropertySafe(record, "userId", out JsonElement user) &&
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
            if (scanId.HasValue)
            {
                Serilog.Log.ForContext("ScanId", scanId.Value).Warning(
                    "[Audit] skipped {SkippedCount} malformed/unsupported Purview audit locator(s) during parsing for assessment {ScanId} ({Reasons})",
                    skippedLocators,
                    scanId.Value,
                    summary);
            }
            else
            {
                Serilog.Log.Warning(
                    "[Audit] skipped {SkippedCount} malformed/unsupported Purview audit locator(s) during parsing ({Reasons})",
                    skippedLocators,
                    summary);
            }
        }

        skippedRecordCount = skippedLocators;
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

    private enum HostRecoveryOutcome
    {
        None,
        Recovered,
        Conflict,
    }

    /// <summary>
    /// Attempts to recover the verified HTTPS origin for a server-relative Purview <c>objectId</c> from the record's
    /// <c>auditData</c> payload (<c>SiteUrl</c> matching the path prefix, or an absolute <c>ObjectId</c> with the exact
    /// same server-relative suffix). Evaluates both candidates before committing so conflicting authorities are
    /// explicitly rejected instead of silently attributed to either host.
    /// </summary>
    private static HostRecoveryOutcome TryRecoverHostlessLocator(
        JsonElement record,
        string serverRelativeUrl,
        out string? recovered)
    {
        recovered = null;
        if (!TryGetObjectPropertyIgnoreCase(record, "auditData", out JsonElement auditData) ||
            auditData.ValueKind != JsonValueKind.Object)
            return HostRecoveryOutcome.None;

        string? siteAuthority = null;
        if (TryGetObjectPropertyIgnoreCase(auditData, "SiteUrl", out JsonElement siteUrlEl) &&
            TryGetJsonString(siteUrlEl, out string? siteUrl) &&
            TryParseStrictHttpsLocator(siteUrl, out Uri? siteUri, out string? siteSuffix, out _) &&
            siteSuffix != null &&
            siteSuffix.IndexOfAny(['?', '#']) < 0 &&
            IsUnderSitePath(siteSuffix, serverRelativeUrl))
        {
            siteAuthority = siteUri!.GetLeftPart(UriPartial.Authority);
        }

        string? objAnyAuthority = null;
        string? objMatchingAuthority = null;
        if (TryGetObjectPropertyIgnoreCase(auditData, "ObjectId", out JsonElement innerObjEl) &&
            TryGetJsonString(innerObjEl, out string? innerObj) &&
            TryParseStrictHttpsLocator(innerObj, out Uri? objUri, out string? objSuffix, out bool hasExplicitPath) &&
            hasExplicitPath)
        {
            objAnyAuthority = objUri!.GetLeftPart(UriPartial.Authority);
            if (AuditUriEquals(objSuffix, serverRelativeUrl))
                objMatchingAuthority = objAnyAuthority;
        }

        if (siteAuthority != null &&
            objAnyAuthority != null &&
            !string.Equals(siteAuthority, objAnyAuthority, StringComparison.OrdinalIgnoreCase))
            return HostRecoveryOutcome.Conflict;

        string? authority = siteAuthority ?? objMatchingAuthority;
        if (authority == null)
            return HostRecoveryOutcome.None;

        string candidate = authority + serverRelativeUrl;
        if (IsAspxLocator(candidate))
        {
            recovered = candidate;
            return HostRecoveryOutcome.Recovered;
        }

        return HostRecoveryOutcome.None;
    }

    private static bool TryGetExactPropertySafe(JsonElement obj, string expectedName, out JsonElement value)
    {
        try
        {
            if (obj.TryGetProperty(expectedName, out value))
                return true;
        }
        catch (InvalidOperationException)
        {
            // Fall through to isolated property enumeration when a sibling property name has malformed UTF-16 escapes.
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (TryGetPropertyName(prop, out string? name) &&
                string.Equals(name, expectedName, StringComparison.Ordinal))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryGetObjectPropertyIgnoreCase(JsonElement obj, string expectedName, out JsonElement value)
    {
        try
        {
            if (obj.TryGetProperty(expectedName, out value))
                return true;
        }
        catch (InvalidOperationException)
        {
            // Fall through to isolated property enumeration when a property name contains malformed UTF-16 surrogates.
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (TryGetPropertyName(prop, out string? name) &&
                string.Equals(name, expectedName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryGetPropertyName(JsonProperty prop, out string? name)
    {
        try
        {
            name = prop.Name;
            return true;
        }
        catch (InvalidOperationException)
        {
            name = null;
            return false;
        }
    }

    /// <summary>
    /// Verifies that a server-relative page URL sits under a site collection path by comparing segments with
    /// percent-decoded Unicode equivalence while keeping encoded slashes (%2f) inside their segment.
    /// </summary>
    private static bool IsUnderSitePath(string sitePath, string serverRelativeUrl)
    {
        string trimmedSite = sitePath.TrimEnd('/');
        if (trimmedSite.Length == 0)
            return true;

        int suffixEnd = serverRelativeUrl.IndexOfAny(['?', '#']);
        string pagePath = suffixEnd < 0 ? serverRelativeUrl : serverRelativeUrl[..suffixEnd];
        string[] siteSegments = trimmedSite.TrimStart('/').Split('/');
        string[] pageSegments = pagePath.TrimStart('/').Split('/');
        if (pageSegments.Length <= siteSegments.Length)
            return false;

        for (int i = 0; i < siteSegments.Length; i++)
        {
            if (string.Equals(pageSegments[i], siteSegments[i], StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.Equals(
                    DecodeSegmentForComparison(pageSegments[i]),
                    DecodeSegmentForComparison(siteSegments[i]),
                    StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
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

    private sealed class AuditUriEqualityComparer : IEqualityComparer<string>
    {
        public bool Equals(string? left, string? right)
        {
            if (left == null || right == null) return left == right;
            return string.Equals(AuditUriKey(left), AuditUriKey(right), StringComparison.Ordinal);
        }

        public int GetHashCode(string value) => StringComparer.Ordinal.GetHashCode(AuditUriKey(value));
    }
}