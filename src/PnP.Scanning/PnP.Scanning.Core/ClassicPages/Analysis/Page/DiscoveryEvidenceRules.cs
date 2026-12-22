using System.Text.Json;
using System.Text.Json.Nodes;
using PnP.Scanning.Core.Discovery;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;

namespace PnP.Scanning.Core.ClassicPages.Analysis.Page;

/// <summary>Reconciles native discovery evidence and computes deterministic coverage independently of persistence.</summary>
internal static class DiscoveryEvidenceRules
{
    /// <summary>
    /// Accumulates discovery coverage across streamed Webs in O(1 Web / 1 Site) memory, producing the exact same
    /// verdict as BuildCoverage. Open coverage rows, completed second-listing keys, and non-succeeded Reference or
    /// Pagination receipts are buffered only for the current (SiteUrl, WebUrl) and finalized into scalar totals at
    /// every web boundary.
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
        private readonly CoverageGapRules.LocationTally tally = new();
        // Per-web staging buffers cleared at every (SiteUrl, WebUrl) boundary.
        private string currentSite;
        private string currentWeb;
        private bool hasCurrentWeb;
        private readonly List<CoverageGapRules.OpenRow> webOpen = new();
        private readonly HashSet<(string SiteUrl, string WebUrl, string ParentScopeKey)> webSecondListingCompleted = new();
        private readonly List<DiscoveryEvidence> webReceipts = new();

        /// <summary>Current buffered row count across per-web staging collections (bounded to one Web).</summary>
        internal int BufferedRowCount => webOpen.Count + webSecondListingCompleted.Count + webReceipts.Count;

        /// <summary>Current retained location entries in the underlying tally (bounded to one Web).</summary>
        internal int RetainedLocationEntries => tally.RetainedLocationEntries;

        /// <summary>Current retained list entries in the underlying tally (bounded to one Site).</summary>
        internal int RetainedListEntries => tally.RetainedListEntries;

        internal void Add(DiscoveryEvidence row)
        {
            string site = row.SiteUrl ?? string.Empty;
            string web = row.WebUrl ?? string.Empty;
            if (hasCurrentWeb && (!string.Equals(currentSite, site, StringComparison.OrdinalIgnoreCase) ||
                                  !string.Equals(currentWeb, web, StringComparison.Ordinal)))
            {
                FlushCurrentWeb();
            }

            currentSite = site;
            currentWeb = web;
            hasCurrentWeb = true;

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
                webOpen.Add(gap);
                return;
            }

            string rowType = row.RowType.ToString();
            if (CoverageGapRules.CompletedSecondListing(
                    rowType,
                    row.ObservationMethod,
                    row.ParentScopeKey,
                    row.DiscoveryStatus))
                webSecondListingCompleted.Add((site, web, row.ParentScopeKey));

            // A lookup of metadata only (the identity of a web's root folder) keeps its status, but neither its status
            // nor its codes change the verdict.
            bool metadataOnly = CoverageGapRules.MetadataOnly(rowType, row.ObservationMethod, row.ErrorCodes);
            if (!metadataOnly && (row.RowType == DiscoveryRowType.Reference ||
                                  (row.RowType == DiscoveryRowType.Pagination &&
                                   row.DiscoveryStatus is ("Denied" or "Failed" or "Unknown"))))
            {
                // Buffer non-succeeded Reference/Pagination rows until the web flushes so legacy 1.17.1 receipts
                // belonging to an excluded or recovered surface are correlated before affecting the verdict.
                if (row.DiscoveryStatus is "Pending" or "Unknown" or "Denied" or "Failed" or "Partial" or "Cancelled")
                {
                    webReceipts.Add(row);
                    return;
                }
            }

            AddCodes(row.ErrorCodes, failure: false, verdict: !metadataOnly);
        }

        /// <summary>Finalizes the current web's open rows and receipts into scalar totals and clears web buffers.</summary>
        internal void FlushCurrentWeb()
        {
            if (webOpen.Count == 0 && webSecondListingCompleted.Count == 0 && webReceipts.Count == 0) return;

            (IReadOnlyList<CoverageGapRules.OpenRow> countedList, CoverageGapRules.SuppressedRows suppressed) =
                tally.AddWithSuppressed(webOpen, webSecondListingCompleted);
            HashSet<CoverageGapRules.OpenRow> counted = countedList.ToHashSet();
            foreach (CoverageGapRules.OpenRow row in webOpen)
            {
                bool gap = counted.Contains(row);
                if (gap && (row.DiscoveryStatus is "Pending" or "Unknown")) hasUnknownStatus = true;
                else if (gap && (row.DiscoveryStatus is "Denied" or "Failed" or "Partial" or "Cancelled"))
                    hasIncompleteStatus = true;
                foreach (string code in CoverageGapRules.Codes(row.ErrorCodes))
                {
                    allCodes.Add(code);
                    if (!gap) continue;
                    failureCodes.Add(code);
                    verdictCodes.Add(code);
                }
            }

            foreach (DiscoveryEvidence receipt in webReceipts)
            {
                bool isSuppressed = IsSuppressedReceipt(receipt, suppressed);
                bool failure = false;
                if (!isSuppressed)
                {
                    if (receipt.DiscoveryStatus is "Pending" or "Unknown")
                    {
                        hasUnknownStatus = true;
                        failure = true;
                    }
                    else if (receipt.DiscoveryStatus is "Denied" or "Failed" or "Partial" or "Cancelled")
                    {
                        hasIncompleteStatus = true;
                        failure = true;
                    }
                }

                AddCodes(receipt.ErrorCodes, failure, verdict: !isSuppressed);
            }

            webOpen.Clear();
            webSecondListingCompleted.Clear();
            webReceipts.Clear();
        }

        /// <summary>
        /// Correlates a legacy 1.17.1 Pagination or Reference failure receipt with an excluded or recovered authority
        /// in the same web so it does not force an Incomplete verdict when zero real gaps remain.
        /// </summary>
        private static bool IsSuppressedReceipt(DiscoveryEvidence receipt, CoverageGapRules.SuppressedRows suppressed)
        {
            if (receipt.RowType == DiscoveryRowType.Pagination)
            {
                if (receipt.ParentScopeKey != null &&
                    receipt.ParentScopeKey.StartsWith("scope:", StringComparison.Ordinal) &&
                    suppressed.SurfaceIds.Contains(receipt.ParentScopeKey["scope:".Length..]))
                    return true;
                if (TryEvidenceProperty(receipt.EvidenceJson, "collectionScopeKey", out string collectionKey) &&
                    suppressed.SurfaceIds.Contains(collectionKey))
                    return true;
                return false;
            }

            if (receipt.RowType == DiscoveryRowType.Reference)
            {
                if (TryEvidenceProperty(receipt.EvidenceJson, "applicabilityRuleId", out _))
                    return true;
                if (receipt.ParentScopeKey != null && suppressed.ExpectedScopeKeys.Contains(receipt.ParentScopeKey))
                    return true;
                bool isFormsExpectedCode = CoverageGapRules.Codes(receipt.ErrorCodes)
                    .Any(code => code.StartsWith("system_list_forms_", StringComparison.Ordinal));
                if (isFormsExpectedCode &&
                    (suppressed.HasExpectedFormsRefusal ||
                     (receipt.ListId is Guid listId && suppressed.ExpectedRefusalListIds.Contains(listId))))
                    return true;
                if (receipt.ScopeType == "ListForm" &&
                    receipt.ListId is Guid formListId &&
                    suppressed.ExpectedRefusalListIds.Contains(formListId))
                    return true;
            }

            return false;
        }

        private static bool TryEvidenceProperty(string evidenceJson, string propertyName, out string value)
        {
            value = null;
            if (string.IsNullOrWhiteSpace(evidenceJson)) return false;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(evidenceJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty(propertyName, out JsonElement prop) &&
                    prop.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrEmpty(prop.GetString()))
                {
                    value = prop.GetString();
                    return true;
                }
            }
            catch (JsonException)
            {
            }

            return false;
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
            FlushCurrentWeb();
            bool unknownStatus = hasUnknownStatus;
            bool incompleteStatus = hasIncompleteStatus;
            HashSet<string> failure = new(failureCodes, StringComparer.Ordinal);
            HashSet<string> verdictRead = new(verdictCodes, StringComparer.Ordinal);
            HashSet<string> all = new(allCodes, StringComparer.Ordinal);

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
        // Group by (SiteUrl, WebUrl) so arbitrary in-memory row orders match streamed (SiteUrl, WebUrl) execution.
        foreach (DiscoveryEvidence row in allRows
                     .OrderBy(r => (r.SiteUrl ?? string.Empty).TrimEnd('/'), StringComparer.OrdinalIgnoreCase)
                     .ThenBy(r => r.WebUrl ?? string.Empty, StringComparer.Ordinal))
            accumulator.Add(row);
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