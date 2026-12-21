#nullable enable
using System.Linq.Expressions;
using PnP.Scanning.Core.Storage;
using CoverageGapRules = PnP.Scanning.Core.ClassicPages.Analysis.Page.CoverageGapRules;

namespace PnP.Scanning.Core.Services;

/// <summary>
/// Selects in the database the coverage rows that <see cref="CoverageGapRules"/>, the one rule that decides which
/// coverage rows of an assessment are gaps, decides on, and names for the collection and the report the listings and
/// codes that rule reads. The rule itself lives with the analysis, which decides the file inventory of a web with it.
/// </summary>
internal static class IncompleteListingRules
{
    /// <summary>
    /// Names the second, reduced listing of the files of a folder, which runs when the first listing fails.
    /// </summary>
    internal const string SecondFileListing = CoverageGapRules.SecondFileListing;

    /// <summary>
    /// Names the lookup of the identity of a web's root folder. It reads metadata only: the files of the folder are
    /// listed by requests of their own, so the lookup failing leaves no file out of the report.
    /// </summary>
    internal const string FolderIdentityLookup = CoverageGapRules.FolderIdentityLookup;

    /// <summary>The gap code of a web's root folder whose identity the lookup could not confirm.</summary>
    internal const string FolderIdentityUnavailableCode = CoverageGapRules.FolderIdentityUnavailableCode;

    /// <summary>
    /// Selects the coverage rows (Scope and Gap) whose status is not one that counts as success (see
    /// <see cref="CoverageGapRules.Succeeded"/>), in a form the database evaluates. What the rows selected mean is
    /// decided by <see cref="CoverageGapRules.MetadataOnly"/> and <see cref="CoverageGapRules.LocationTally.Add"/>.
    /// </summary>
    internal static readonly Expression<Func<ClassicPageDiscovery, bool>> NotSucceededCoverageRow = row =>
        (row.RowType == "Scope" || row.RowType == "Gap") &&
        row.DiscoveryStatus != "Complete" && row.DiscoveryStatus != "Empty" &&
        row.DiscoveryStatus != "PolicyExcluded" && row.DiscoveryStatus != "Recovered";

    /// <summary>Checks whether a request is a first listing of the files of a folder, which the second listing repeats.</summary>
    internal static bool IsFirstFileListing(string? adapter) => CoverageGapRules.IsFirstFileListing(adapter);
}
