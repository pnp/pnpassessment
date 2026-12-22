#nullable enable
using System.Globalization;
using System.Text.Json;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;

namespace PnP.Scanning.Core.ClassicPages.Analysis.Page;

/// <summary>
/// Words the pages whose retirement impact could not be determined because required evidence is missing or unparseable:
/// an .aspx file whose page source was not read or could not be parsed (<c>HandlerUnavailable</c>), or whose list role
/// (list view, list form, catalog file) was not read (<c>RoleEvidenceIncomplete</c>). Such a page has
/// <c>ImpactStatus = Unknown</c> and <c>Experience = Unknown</c>, so the report cannot say whether the retirement of
/// classic pages affects it and the analysis of its web's files is Unknown (counting as an item not assessed). A page
/// declaring a parsed handler outside the known classic/modern list (<c>UnmappedHandler</c>) keeps its parsed
/// <c>PageHandler</c> in aspx.csv with internal classification <c>Experience = Unknown</c> and
/// <c>ImpactStatus = Excluded</c>, and does not warn or mark its web unassessed.
/// </summary>
internal static class UnclassifiedPages
{
    /// <summary>The most pages the analysis result of one web names; the others are counted.</summary>
    internal const int NamedPages = 3;

    /// <summary>One page of a web that the classifier cannot place, with the classifier's reason.</summary>
    internal sealed record Entry(string? Url, string Reason, string? Handler, string? SourceReadState = null);

    /// <summary>
    /// Whether the classifier could not determine retirement impact due to missing or unparseable evidence
    /// (<c>ImpactStatus == "Unknown"</c>). Parsed custom/unmapped handlers (<c>UnmappedHandler</c>) resolve to
    /// <c>Experience = Unknown</c>, <c>ImpactStatus = Excluded</c> without warning or marking the web unassessed.
    /// </summary>
    internal static bool IsUnclassified(AspxPageClassification? classification) =>
        classification?.ImpactStatus == "Unknown";

    /// <summary>
    /// The page class a file declares, from its stored ASPX evidence: parsed from its source when the source bytes are
    /// still there, else as the evidence records it. Null without evidence or without a class.
    /// </summary>
    internal static string? Handler(string? aspxEvidenceJson)
    {
        if (aspxEvidenceJson == null) return null;
        AspxPageEvidence? evidence = JsonSerializer.Deserialize<AspxPageEvidence>(aspxEvidenceJson);
        return evidence?.OriginalBytes != null
            ? AspxSourceParser.Parse(evidence.OriginalBytes).Handler
            : evidence?.PageHandler;
    }

    /// <summary>Reads the stored SourceReadState from ASPX evidence, or null when no evidence is stored.</summary>
    internal static string? SourceReadState(string? aspxEvidenceJson)
    {
        if (aspxEvidenceJson == null) return null;
        return JsonSerializer.Deserialize<AspxPageEvidence>(aspxEvidenceJson)?.SourceReadState;
    }

    /// <summary>Says why the classifier could not place one page, in the words of a person reading the report.</summary>
    internal static string Cause(string reason, string? handler, string? sourceReadState = null) =>
        reason switch
        {
            "HandlerUnavailable" => string.Equals(sourceReadState, "Available", StringComparison.Ordinal)
                ? "has page source whose page class could not be parsed"
                : "has no page source read, so its page class is not known",
            "RoleEvidenceIncomplete" =>
                "has no list role read, so whether it is a list view, a list form or a catalog file is not known",
            _ => "could not be classified (" + reason + ")",
        };

    /// <summary>
    /// The analysis result of a web whose files hold pages the classifier cannot place: how many, each of the first
    /// <see cref="NamedPages"/> by its address and why, what that means for the report, and where to look.
    /// </summary>
    internal static string Describe(IReadOnlyList<Entry> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        string named = string.Join(
            "; ",
            pages.Take(NamedPages).Select(page => "'" + (page.Url ?? "(no address)") + "' " +
                                                  Cause(page.Reason, page.Handler, page.SourceReadState)));
        string more = pages.Count > NamedPages
            ? "; and " + (pages.Count - NamedPages).ToString(CultureInfo.InvariantCulture) + " more"
            : "";
        return pages.Count.ToString(CultureInfo.InvariantCulture) +
               " page(s) of this web could not be classified, so the report cannot say whether the retirement of " +
               "classic pages affects them: " + named + more + ". " +
               "Check them in SharePoint; aspx.csv lists them with their PageHandler, SourceReadState and " +
               "RoleReadState.";
    }

    /// <summary>The pages of an assessment that the classifier cannot place due to missing/unparseable evidence, counted by cause.</summary>
    internal sealed class Counts
    {
        /// <summary>Pages whose source was not read.</summary>
        internal int NoSource { get; private set; }

        /// <summary>Pages whose source was read, but whose page class could not be parsed.</summary>
        internal int UnparseableSource { get; private set; }

        /// <summary>Pages whose list role was not read.</summary>
        internal int NoRole { get; private set; }

        /// <summary>All such pages.</summary>
        internal int Total => NoSource + UnparseableSource + NoRole;

        /// <summary>Counts one file by the classifier's reason; null or UnmappedHandler counts nothing.</summary>
        internal void Add(string? reason, string? sourceReadState = null)
        {
            switch (reason)
            {
                case null:
                case "UnmappedHandler":
                    return;
                case "HandlerUnavailable":
                    if (string.Equals(sourceReadState, "Available", StringComparison.Ordinal))
                        UnparseableSource++;
                    else
                        NoSource++;
                    return;
                case "RoleEvidenceIncomplete":
                    NoRole++;
                    return;
            }
        }

        /// <summary>
        /// Words the counts for the person reading the report: how many pages, why, what it means for the report and
        /// the Issues column, and where they are listed. Null when there is none.
        /// </summary>
        internal string? Warning
        {
            get
            {
                if (Total == 0) return null;
                List<string> causes = [];
                if (NoSource > 0)
                    causes.Add(NoSource.ToString(CultureInfo.InvariantCulture) + " have no page source read");
                if (UnparseableSource > 0)
                    causes.Add(UnparseableSource.ToString(CultureInfo.InvariantCulture) +
                               " have page source whose page class could not be parsed");
                if (NoRole > 0)
                    causes.Add(NoRole.ToString(CultureInfo.InvariantCulture) + " have no list role read");
                return Total.ToString(CultureInfo.InvariantCulture) +
                       " page(s) could not be classified, so the report cannot say whether the retirement of classic " +
                       "pages affects them: " + string.Join(", ", causes) + ". Each web that holds one counts as an " +
                       "item not assessed in the Issues column. aspx.csv lists them with their PageHandler, " +
                       "SourceReadState and RoleReadState; classicpages.csv holds only those whose page class it " +
                       "selects, with the experience Unknown";
            }
        }
    }
}
