using System.Text.Json;
using System.Text.Json.Nodes;
using PnP.Scanning.Core.Discovery;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;

namespace PnP.Scanning.Core.ClassicPages.Analysis.Page;

/// <summary>Reconciles native discovery evidence and computes deterministic coverage independently of persistence.</summary>
internal static class DiscoveryEvidenceRules
{
    /// <summary>
    /// Accumulates discovery coverage across streamed Webs, producing the exact same verdict as BuildCoverage. It holds
    /// only the rows that are not a success (the gaps of the assessment) and the folders whose second listing finished,
    /// so its memory follows the gaps, not the tenant.
    /// </summary>
    internal sealed class CoverageAccumulator
    {
        private DiscoveryEvidence selection;
        private DiscoveryEvidence pageSelection;
        private int scopeCount;
        private int pageCount;
        private bool hasUnknownStatus;
        private bool hasIncompleteStatus;
        // The codes of the rows behind the verdict; the codes the verdict reads; every code.
        private readonly HashSet<string> failureCodes = new(StringComparer.Ordinal);
        private readonly HashSet<string> verdictCodes = new(StringComparer.Ordinal);
        private readonly HashSet<string> allCodes = new(StringComparer.Ordinal);
        // Coverage rows that are not a success wait for Build, where the shared rule decides them beside the other
        // rows of their web.
        private readonly List<CoverageGapRules.OpenRow> open = new();
        private readonly HashSet<(string SiteUrl, string WebUrl, string ParentScopeKey)> secondListingCompleted = new();

        internal void Add(DiscoveryEvidence row)
        {
            if (row.RowType == DiscoveryRowType.Scope)
            {
                scopeCount++;
                if (selection == null && row.RecordKey == "assessment:site-selection") selection = row;
                if (pageSelection == null && row.RecordKey == "assessment:page-selection") pageSelection = row;
            }
            else if (row.RowType == DiscoveryRowType.Page)
            {
                pageCount++;
            }

            if (row.RowType == DiscoveryRowType.Assessment) return;

            CoverageGapRules.OpenRow gap = CoverageGapRules.Open(row);
            if (gap != null)
            {
                open.Add(gap);
                return;
            }

            string rowType = row.RowType.ToString();
            if (CoverageGapRules.CompletedSecondListing(
                    rowType,
                    row.ObservationMethod,
                    row.ParentScopeKey,
                    row.DiscoveryStatus))
                secondListingCompleted.Add((row.SiteUrl ?? string.Empty, row.WebUrl ?? string.Empty, row.ParentScopeKey));

            // A lookup of metadata only (the identity of a web's root folder) keeps its status, but neither its status
            // nor its codes change the verdict.
            bool metadataOnly = CoverageGapRules.MetadataOnly(rowType, row.ObservationMethod, row.ErrorCodes);
            bool failure = false;
            if (!metadataOnly && (row.RowType == DiscoveryRowType.Reference ||
                                  (row.RowType == DiscoveryRowType.Pagination &&
                                   row.DiscoveryStatus is ("Denied" or "Failed" or "Unknown"))))
            {
                if (row.DiscoveryStatus is "Pending" or "Unknown")
                {
                    hasUnknownStatus = true;
                    failure = true;
                }
                else if (row.DiscoveryStatus is "Denied" or "Failed" or "Partial" or "Cancelled")
                {
                    hasIncompleteStatus = true;
                    failure = true;
                }
            }

            AddCodes(row.ErrorCodes, failure, verdict: !metadataOnly);
        }

        /// <summary>Keeps the codes of a row, as codes behind the verdict, codes the verdict reads, or both.</summary>
        private void AddCodes(string errorCodes, bool failure, bool verdict)
        {
            foreach (string code in CoverageGapRules.Codes(errorCodes))
            {
                allCodes.Add(code);
                if (verdict) verdictCodes.Add(code);
                if (failure) failureCodes.Add(code);
            }
        }

        internal DiscoveryEvidence Build(Guid scanId, DateTime observedAtUtc)
        {
            bool unknownStatus = hasUnknownStatus;
            bool incompleteStatus = hasIncompleteStatus;
            HashSet<string> failure = new(failureCodes, StringComparer.Ordinal);
            HashSet<string> verdictRead = new(verdictCodes, StringComparer.Ordinal);
            HashSet<string> all = new(allCodes, StringComparer.Ordinal);
            CoverageGapRules.LocationTally tally = new();
            HashSet<CoverageGapRules.OpenRow> counted = tally.Add(open, secondListingCompleted).ToHashSet();
            foreach (CoverageGapRules.OpenRow row in open)
            {
                bool gap = counted.Contains(row);
                if (gap && (row.DiscoveryStatus is "Pending" or "Unknown")) unknownStatus = true;
                else if (gap && (row.DiscoveryStatus is "Denied" or "Failed" or "Partial" or "Cancelled")) incompleteStatus = true;
                foreach (string code in CoverageGapRules.Codes(row.ErrorCodes))
                {
                    all.Add(code);
                    if (!gap) continue;
                    failure.Add(code);
                    verdictRead.Add(code);
                }
            }

            DiscoveryVerdict verdict;
            if (scopeCount == 0 || selection?.ScopeType is not ("Tenant" or "SiteSelection") ||
                unknownStatus || verdictRead.Any(DiscoveryGapCodes.ForcesUnknown))
            {
                verdict = DiscoveryVerdict.Unknown;
            }
            else if (incompleteStatus || verdictRead.Contains(DiscoveryGapCodes.ExpectedChildMissing))
            {
                verdict = DiscoveryVerdict.Incomplete;
            }
            else if (pageSelection?.ObservationMethod == "HomePageOnly" || selection?.ScopeType == "SiteSelection")
            {
                verdict = DiscoveryVerdict.CompleteDeclaredSubset;
            }
            else
            {
                verdict = DiscoveryVerdict.CompleteTenantVerified;
            }

            // The codes that changed the verdict are failure codes wherever they were read.
            foreach (string code in verdictRead)
                if (DiscoveryGapCodes.ForcesUnknown(code) || code == DiscoveryGapCodes.ExpectedChildMissing)
                    failure.Add(code);
            string[] informational = all.Where(code => !failure.Contains(code))
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToArray();
            string evidence = JsonSerializer.Serialize(
                new
                {
                    verdict = verdict.ToString(),
                    declaredScope = selection?.ScopeType == "SiteSelection" || pageSelection != null,
                    pageScope = pageSelection?.ObservationMethod ?? AspxDiscoveryIntent.FullInventory.ToString(),
                    siteCount = selection?.ObservedChildCount,
                    pageCount,
                    scopeCount,
                    incompleteScopeCount = tally.Locations,
                });
            if (tally.Locations > 0 || informational.Length > 0)
            {
                // Written only when there is something to say, so the evidence of a complete assessment with no
                // informational code keeps its shape.
                JsonObject extended = JsonNode.Parse(evidence).AsObject();
                if (tally.Locations > 0)
                {
                    extended["incompleteListCount"] = tally.Lists;
                    extended["incompleteSiteCollectionCount"] = tally.SiteCollections;
                }

                if (informational.Length > 0)
                    extended["informationalCodes"] =
                        new JsonArray(informational.Select(code => (JsonNode)JsonValue.Create(code)).ToArray());
                evidence = extended.ToJsonString();
            }

            return new DiscoveryEvidence
            {
                ScanId = scanId,
                RecordKey = "summary:coverage",
                RowType = DiscoveryRowType.Summary,
                ScopeType = "Assessment",
                Url = selection?.Url,
                ObservationMethod = pageSelection?.ObservationMethod ?? selection?.ObservationMethod,
                DiscoveryStatus = verdict.ToString(),
                ExpectedChildCount = selection?.ExpectedChildCount,
                ObservedChildCount = pageCount,
                ErrorCodes = string.Join(';', failure.OrderBy(value => value, StringComparer.Ordinal)),
                EvidenceJson = evidence,
                ObservedAtUtc = observedAtUtc,
            };
        }
    }

    /// <summary>
    /// Builds a deterministic coverage verdict from scope, pagination, reference, and gap evidence.
    /// </summary>
    internal static DiscoveryEvidence BuildCoverage(
        Guid scanId,
        IReadOnlyList<DiscoveryEvidence> allRows,
        DateTime observedAtUtc)
    {
        CoverageAccumulator accumulator = new();
        foreach (DiscoveryEvidence row in allRows) accumulator.Add(row);
        return accumulator.Build(scanId, observedAtUtc);
    }

    /// <summary>
    /// Preserves richer observed file metadata and reports identity conflicts when discovery surfaces return the same record.
    /// </summary>
    internal static void Reconcile(DiscoveryEvidence previous, DiscoveryEvidence row)
    {
        // Observing the same file through Forms/Views and raw files must not erase
        // richer metadata previously read through its list-item surface.
        if (row.RowType == DiscoveryRowType.Page)
        {
            List<string> changed = new List<string>();
            if (!string.Equals(previous.Url, row.Url, StringComparison.OrdinalIgnoreCase)) changed.Add("Url");
            if (previous.ListId.HasValue && row.ListId.HasValue && previous.ListId != row.ListId) changed.Add("ListId");
            if (previous.ListItemId.HasValue && row.ListItemId.HasValue && previous.ListItemId != row.ListItemId)
                changed.Add("ListItemId");
            if (previous.HomePage.HasValue && row.HomePage.HasValue && previous.HomePage != row.HomePage)
                changed.Add("HomePage");
            if (previous.ContentTypeId != null && row.ContentTypeId != null &&
                previous.ContentTypeId != row.ContentTypeId)
                changed.Add("ContentTypeId");
            if (previous.CustomizedPageStatus != null && row.CustomizedPageStatus != null &&
                previous.CustomizedPageStatus != row.CustomizedPageStatus)
                changed.Add("CustomizedPageStatus");
            if (changed.Count != 0)
                AddError(
                    row,
                    "DiscoveryMetadata",
                    DiscoveryGapCodes.ChangedDuringScan,
                    "Repeated file identity changed: " + string.Join(", ", changed));
            row.ListId ??= previous.ListId;
            row.FolderUniqueId ??= previous.FolderUniqueId;
            row.ListItemId ??= previous.ListItemId;
            row.ContentTypeId ??= previous.ContentTypeId;
            row.PageType ??= previous.PageType;
            row.SetupPath ??= previous.SetupPath;
            row.HomePage ??= previous.HomePage;
            row.LibraryHidden ??= previous.LibraryHidden;
            row.CustomizedPageStatus ??= previous.CustomizedPageStatus;
            row.AssessmentStatus ??= previous.AssessmentStatus;
        }
        else if (row.RowType == DiscoveryRowType.Reference)
        {
            if (previous.FileUniqueId.HasValue && row.FileUniqueId.HasValue &&
                previous.FileUniqueId != row.FileUniqueId)
            {
                row.DiscoveryStatus = "Unknown";
                AddError(
                    row,
                    "ReferenceReconciliation",
                    DiscoveryGapCodes.MetadataConflict,
                    "Repeated reference identity resolved to a different physical file.");
                row.FileUniqueId = previous.FileUniqueId;
            }

            row.FileUniqueId ??= previous.FileUniqueId;
        }
        else if (row.RowType == DiscoveryRowType.Pagination && previous.EvidenceJson != null &&
                 row.EvidenceJson != null && previous.EvidenceJson != row.EvidenceJson)
        {
            row.DiscoveryStatus = "Unknown";
            AddError(
                row,
                "PaginationReconciliation",
                DiscoveryGapCodes.ChangedDuringScan,
                "Repeated pagination evidence changed for the same request identity.");
        }
        else if (row.RowType == DiscoveryRowType.Scope && row.ScopeType == "Surface" &&
                 !TerminalSuccess(previous.DiscoveryStatus) && TerminalSuccess(row.DiscoveryStatus))
        {
            // A later successful visit cannot erase a retained denied/failed/unknown surface.
            row.DiscoveryStatus = previous.DiscoveryStatus;
            row.EvidenceJson = previous.EvidenceJson;
        }

        row.ErrorStage = Join(previous.ErrorStage, row.ErrorStage);
        row.ErrorCodes = Join(previous.ErrorCodes, row.ErrorCodes);
        row.ErrorDetail = Join(previous.ErrorDetail, row.ErrorDetail, "\n");
        row.EvidenceJson ??= previous.EvidenceJson;
    }

    /// <summary>Unions diagnostic blocks without splitting multiline messages and orders distinct delimited codes.</summary>
    internal static string Join(string left, string right, string separator = ";")
    {
        IEnumerable<string> values = new[] { left, right }.Where(value => !string.IsNullOrWhiteSpace(value));
        // Preserve complete human-readable messages, including embedded newlines and commas.
        if (separator == "\n") return string.Join(separator, values.Distinct(StringComparer.Ordinal));
        return string.Join(
            separator,
            values.SelectMany(value => value.Split(separator, StringSplitOptions.RemoveEmptyEntries))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal));
    }

    /// <summary>Recognizes successful, recovered or explicitly excluded discovery dispositions.</summary>
    private static bool TerminalSuccess(string status) =>
        status is "Complete" or "Empty" or "PolicyExcluded" or "Recovered" or "Discovered";

    /// <summary>Retains distinct stages, codes and complete error messages on native discovery evidence.</summary>
    internal static void AddError(DiscoveryEvidence row, string stage, string code, string detail)
    {
        if (string.IsNullOrWhiteSpace(code) && string.IsNullOrWhiteSpace(detail)) return;
        row.ErrorStage = Join(row.ErrorStage, stage);
        row.ErrorCodes = Join(row.ErrorCodes, code);
        row.ErrorDetail = Join(row.ErrorDetail, detail, "\n");
    }
}