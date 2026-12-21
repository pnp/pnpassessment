#nullable enable
using System.Text.Json;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;

namespace PnP.Scanning.Core.ClassicPages.Analysis.Page;

/// <summary>
/// The one rule that decides which coverage rows of an assessment are gaps: locations whose files may be missing from
/// the report. The report warning, the Summary verdict with its <c>incompleteScopeCount</c>, the coverage of a web and
/// the analysis result of a web's file inventory all decide with it, so they give one number. It lives with the
/// analysis, which may depend on neither services nor storage; the report reads the rows it decides on through
/// <c>IncompleteListingRules</c>.
/// </summary>
internal static class CoverageGapRules
{
    /// <summary>
    /// Names the second, reduced listing of the files of a folder, which runs when the first listing fails.
    /// </summary>
    internal const string SecondFileListing = "PhysicalFolderFilesAuthorityFallback";

    /// <summary>
    /// Names the lookup of the identity of a web's root folder. It reads metadata only: the files of the folder are
    /// listed by requests of their own, so the lookup failing leaves no file out of the report.
    /// </summary>
    internal const string FolderIdentityLookup = "FolderIdentityMetadataLookup";

    /// <summary>The gap code of a web's root folder whose identity the lookup could not confirm.</summary>
    internal const string FolderIdentityUnavailableCode = "folder_identity_unavailable";

    /// <summary>Names the scope type of a row that describes one request to SharePoint.</summary>
    private const string Surface = "Surface";

    /// <summary>Names the first listings of the files of a folder, which the second listing repeats.</summary>
    private static readonly HashSet<string> FirstFileListings = new(StringComparer.Ordinal)
    {
        "DocumentLibraryFilesAuthority", "ListRootFilesAuthority", "PhysicalFormsTreeAuthority",
    };

    /// <summary>
    /// Holds the columns of a coverage row whose status is other than Complete, Empty, PolicyExcluded or Recovered.
    /// </summary>
    internal sealed record OpenRow(
        string SiteUrl,
        string WebUrl,
        string RecordKey,
        string? ParentScopeKey,
        string? ScopeType,
        string? ObservationMethod,
        string? EvidenceJson,
        string? DiscoveryStatus = null,
        string? Url = null,
        Guid? ListId = null,
        string? ErrorCodes = null,
        string? RowType = null);

    /// <summary>Recognizes the statuses that count as success: Complete, Empty, PolicyExcluded and Recovered.</summary>
    internal static bool Succeeded(string? status) => status is "Complete" or "Empty" or "PolicyExcluded" or "Recovered";

    /// <summary>
    /// Checks whether a coverage row records a lookup of metadata only: the identity lookup of a web's root folder
    /// (its <c>Surface</c> row), or the <c>Gap</c> row whose only code says that identity is unavailable. Such a row
    /// keeps its status in discovery.csv, but it is no gap: it does not count as a location, does not make the verdict
    /// Unknown or Incomplete, and its codes are informational.
    /// </summary>
    internal static bool MetadataOnly(string? rowType, string? observationMethod, string? errorCodes)
    {
        if (rowType == "Scope") return observationMethod == FolderIdentityLookup;
        if (rowType != "Gap") return false;
        string[] codes = Codes(errorCodes);
        return codes.Length > 0 && codes.All(code => code == FolderIdentityUnavailableCode);
    }

    /// <summary>
    /// Checks whether a row is a gap by itself: a Scope or Gap row whose status is not a success and that does not
    /// record a lookup of metadata only. Whether it stays counted beside the other rows of its web is decided by
    /// <see cref="LocationTally.Add"/>.
    /// </summary>
    internal static bool OpenCoverage(string? rowType, string? status, string? observationMethod, string? errorCodes) =>
        (rowType is "Scope" or "Gap") && !Succeeded(status) && !MetadataOnly(rowType, observationMethod, errorCodes);

    /// <summary>Returns the columns the rules read of a discovery row that is a gap by itself, or null.</summary>
    internal static OpenRow? Open(DiscoveryEvidence row)
    {
        string rowType = row.RowType.ToString();
        return OpenCoverage(rowType, row.DiscoveryStatus, row.ObservationMethod, row.ErrorCodes)
            ? new OpenRow(
                row.SiteUrl ?? string.Empty,
                row.WebUrl ?? string.Empty,
                row.RecordKey,
                row.ParentScopeKey,
                row.ScopeType,
                row.ObservationMethod,
                row.EvidenceJson,
                row.DiscoveryStatus,
                row.Url,
                row.ListId,
                row.ErrorCodes,
                rowType)
            : null;
    }

    /// <summary>
    /// Checks whether a row is a second file listing that finished, so that the first listing of its folder
    /// (<see cref="OpenRow.ParentScopeKey"/>) left no file out.
    /// </summary>
    internal static bool CompletedSecondListing(
        string? rowType,
        string? observationMethod,
        string? parentScopeKey,
        string? status) =>
        rowType == "Scope" && observationMethod == SecondFileListing && parentScopeKey != null &&
        (status is "Complete" or "Empty");

    /// <summary>
    /// Decides from all the discovery rows of one web whether any of them stays a gap. It holds only the rows that are
    /// not a success, so it costs no memory for a web whose rows all completed.
    /// </summary>
    internal static bool AnyGap(IEnumerable<DiscoveryEvidence> webRows)
    {
        List<OpenRow> open = new();
        HashSet<(string SiteUrl, string WebUrl, string ParentScopeKey)> completed = new();
        foreach (DiscoveryEvidence row in webRows)
        {
            OpenRow? gap = Open(row);
            if (gap != null)
                open.Add(gap);
            else if (CompletedSecondListing(
                         row.RowType.ToString(),
                         row.ObservationMethod,
                         row.ParentScopeKey,
                         row.DiscoveryStatus))
                completed.Add((row.SiteUrl ?? string.Empty, row.WebUrl ?? string.Empty, row.ParentScopeKey!));
        }

        return open.Count > 0 && new LocationTally().Add(open, completed).Count > 0;
    }

    /// <summary>
    /// Splits the ErrorCodes of a row into its codes. A code that names a scope before it (<c>scope:code</c>) is
    /// returned without the scope.
    /// </summary>
    internal static string[] Codes(string? errorCodes) =>
        string.IsNullOrWhiteSpace(errorCodes)
            ? Array.Empty<string>()
            : errorCodes.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(code => code.Contains(':') ? code[(code.LastIndexOf(':') + 1)..] : code)
                .ToArray();

    /// <summary>
    /// Counts the locations of <paramref name="open"/> whose files the inventory may lack, as
    /// <see cref="LocationTally.Add"/> decides them.
    /// </summary>
    internal static int CountLocations(
        IReadOnlyCollection<OpenRow> open,
        IReadOnlySet<(string SiteUrl, string WebUrl, string ParentScopeKey)> secondListingCompleted)
    {
        LocationTally tally = new();
        tally.Add(open, secondListingCompleted);
        return tally.Locations;
    }

    /// <summary>
    /// Counts the locations, the lists and the site collections that hold a gap. A location is the folder (or other
    /// scope) a gap row stands for: the scope of a Scope row, the scope a request (Surface) row was sent for, or the
    /// Gap row itself. The rows of one folder reached by two routes, from the web's root folder and from its list, are
    /// one location: their scopes have the same address.
    /// </summary>
    internal sealed class LocationTally
    {
        private readonly HashSet<(string SiteUrl, string WebUrl, string Location)> locations = new();
        private readonly HashSet<(string SiteUrl, Guid ListId)> lists = new();
        private readonly HashSet<string> siteCollections = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The number of locations whose files the inventory may lack.</summary>
        internal int Locations => locations.Count;

        /// <summary>The number of lists those locations belong to, where their scope names a list.</summary>
        internal int Lists => lists.Count;

        /// <summary>The number of site collections those locations belong to.</summary>
        internal int SiteCollections => siteCollections.Count;

        /// <summary>
        /// Adds the open rows of one or more webs and returns the rows that stay counted. Two kinds of rows hold no
        /// missing file and stay out: a first file listing that failed while the second listing of the same folder,
        /// named in <paramref name="secondListingCompleted"/> by site, web and parent scope, finished; and a request
        /// that a reviewed rule expects SharePoint to refuse, together with the scope that failed only because of such
        /// requests. Newer assessments write such a first listing as Recovered and do not send such a request, so these
        /// rules matter for assessments collected by 1.17.1 and earlier.
        /// </summary>
        internal IReadOnlyList<OpenRow> Add(
            IReadOnlyCollection<OpenRow> open,
            IReadOnlySet<(string SiteUrl, string WebUrl, string ParentScopeKey)> secondListingCompleted)
        {
            OpenRow[] rows = open.ToArray();
            bool[] expected = new bool[rows.Length];
            Dictionary<(string, string, string), (int Open, int Expected)> requests = new();
            Dictionary<(string, string, string), OpenRow> scopes = new();
            for (int index = 0; index < rows.Length; index++)
            {
                OpenRow row = rows[index];
                if (row.ScopeType != Surface)
                {
                    scopes.TryAdd((row.SiteUrl, row.WebUrl, row.RecordKey), row);
                    continue;
                }

                if (row.ParentScopeKey == null) continue;
                expected[index] = RefusalExpected(row);
                (string, string, string) parent = (row.SiteUrl, row.WebUrl, row.ParentScopeKey);
                (int Open, int Expected) seen = requests.GetValueOrDefault(parent);
                requests[parent] = (seen.Open + 1, seen.Expected + (expected[index] ? 1 : 0));
            }

            List<OpenRow> counted = new();
            for (int index = 0; index < rows.Length; index++)
            {
                OpenRow row = rows[index];
                if (expected[index]) continue;
                OpenRow place = row;
                if (row.ScopeType == Surface)
                {
                    if (row.ParentScopeKey != null && row.ObservationMethod != null &&
                        FirstFileListings.Contains(row.ObservationMethod) &&
                        secondListingCompleted.Contains((row.SiteUrl, row.WebUrl, row.ParentScopeKey)))
                        continue;
                    if (row.ParentScopeKey != null &&
                        scopes.TryGetValue((row.SiteUrl, row.WebUrl, row.ParentScopeKey), out OpenRow? parent))
                        place = parent;
                }
                else if (requests.TryGetValue((row.SiteUrl, row.WebUrl, row.RecordKey), out var own) &&
                         own.Open == own.Expected)
                {
                    continue;
                }

                counted.Add(row);
                locations.Add((row.SiteUrl, row.WebUrl, LocationOf(place)));
                if (place.ListId is Guid list && list != Guid.Empty) lists.Add((row.SiteUrl, list));
                if (!string.IsNullOrEmpty(row.SiteUrl)) siteCollections.Add(row.SiteUrl.TrimEnd('/'));
            }

            return counted;
        }

        /// <summary>
        /// Names the location of a counted row: the address of its scope, compared without case and escapes, or, for a
        /// scope without an address, its key; a request whose scope is not open is located by its scope's key.
        /// </summary>
        private static string LocationOf(OpenRow place)
        {
            if (place.ScopeType != Surface && !string.IsNullOrWhiteSpace(place.Url))
                return Uri.UnescapeDataString(place.Url).TrimEnd('/').ToLowerInvariant();
            if (place.ScopeType == Surface && place.ParentScopeKey != null) return place.ParentScopeKey;
            return place.RecordKey;
        }
    }

    /// <summary>Checks whether a request is a first listing of the files of a folder, which the second listing repeats.</summary>
    internal static bool IsFirstFileListing(string? adapter) => adapter != null && FirstFileListings.Contains(adapter);

    /// <summary>
    /// Checks whether the evidence of a request names the reviewed rule that expected SharePoint to refuse it.
    /// Evidence that cannot be read names no rule.
    /// </summary>
    internal static bool RefusalExpected(OpenRow row)
    {
        if (string.IsNullOrWhiteSpace(row.EvidenceJson)) return false;
        try
        {
            using JsonDocument evidence = JsonDocument.Parse(row.EvidenceJson);
            return evidence.RootElement.ValueKind == JsonValueKind.Object &&
                   evidence.RootElement.TryGetProperty("applicabilityRuleId", out JsonElement rule) &&
                   rule.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(rule.GetString());
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
