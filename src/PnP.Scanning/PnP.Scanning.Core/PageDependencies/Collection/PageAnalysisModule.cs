#nullable enable
using PnP.Scanning.Core.PageDependencies.Analysis;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Orchestration;
using PnP.Scanning.Core.Services;

namespace PnP.Scanning.Core.PageDependencies.Collection;

/// <summary>
/// Registers page analysis: a run of its own beside Classic Pages, with its own module key and versions, so the
/// Classic Pages input and rules are untouched. Page analysis reads the pages a customer lists and everything they are
/// built from.
/// </summary>
internal static class PageAnalysisModule
{
    /// <summary>The module key (working name).</summary>
    internal const string Key = "classicpagedependencies";

    /// <summary>
    /// The input version. The reference patterns decide what is read, so it carries their version: a change to the
    /// patterns is a new input version.
    /// </summary>
    internal const string InputVersion = "page-dependencies-v1";

    /// <summary>
    /// The version of the analysis (working name). A rule set pinned into the run comes with a new version, so stored
    /// snapshots can be analyzed again.
    /// </summary>
    internal const string RuleVersion = "page-dependencies-analysis-v1";

    /// <summary>The Classic component that selects page analysis, as the start request names it (working name).</summary>
    internal const string Component = "PageAnalysis";

    /// <summary>The start request property that holds the path of the page list file (working name).</summary>
    internal const string PagesFileProperty = "pagesfile";

    /// <summary>
    /// Registers collection, and analysis of the sealed snapshot as the current analysis of the module. Analysis reads
    /// nothing from SharePoint.
    /// </summary>
    /// <param name="sharePoint">
    /// Opens the SharePoint reads of one collection run; by default the tool's own reads over the run's authentication.
    /// </param>
    /// <param name="rules">The rules analysis calls; none by default, as in this delivery.</param>
    internal static ModuleRegistry Registry(
        Func<CollectionContext, CancellationToken, Task<ISharePointReads>>? sharePoint = null,
        DependencyRuleSet? rules = null) =>
        new(
            [
                new CollectionRegistration(
                    Key,
                    InputVersion,
                    () => new PageAnalysisCollection(sharePoint ?? SharePointReader.OpenAsync),
                    ValidateParameters,
                    ValidateOptions)
            ],
            [
                new AnalysisRegistration(
                    Key,
                    RuleVersion,
                    [InputVersion],
                    () => new PageDependencyAnalysis(
                        rules ?? DependencyRuleSet.None,
                        VersionManager.GetCurrentVersion(),
                        (patterns, assessmentId) => new Export.SqliteWalkStore(patterns, ResolveWalkDirectory(assessmentId))),
                    ValidateAnalysisParameters)
            ],
            new Dictionary<string, string> { [Key] = RuleVersion });

    // Keeps ephemeral walk SQLite stores on the assessment's storage volume when present, falling back to system temp
    // for isolated unit tests that do not create a scan data folder.
    internal static string? ResolveWalkDirectory(Guid assessmentId)
    {
        if (assessmentId == Guid.Empty)
            return null;

        string scanFolder = Storage.StorageManager.GetScanDataFolder(assessmentId);
        return Directory.Exists(scanFolder) ? scanFolder : null;
    }

    /// <summary>
    /// Adds what a start request needs to ask for page analysis: the PageAnalysis component and the page list file.
    /// The write-side counterpart of <see cref="Handles"/> and <see cref="PagesFile"/>.
    /// </summary>
    /// <param name="request">The start request of a Classic assessment.</param>
    /// <param name="pagesFile">The full path of the page list file.</param>
    internal static void AddProperties(StartRequest request, string pagesFile)
    {
        request.Properties.Add(new PropertyRequest { Property = Component, Type = "bool", Value = true.ToString() });
        request.Properties.Add(new PropertyRequest { Property = PagesFileProperty, Type = "string", Value = pagesFile });
    }

    /// <summary>Whether a start request asks for page analysis: Classic mode with the PageAnalysis component.</summary>
    internal static bool Handles(StartRequest request) =>
        request.Mode.Equals(Mode.Classic.ToString(), StringComparison.OrdinalIgnoreCase) && IsOn(request, Component);

    /// <summary>The path of the page list file, as the start request gives it.</summary>
    internal static string? PagesFile(StartRequest request) =>
        request.Properties.FirstOrDefault(property => property.Property == PagesFileProperty)?.Value;

    /// <summary>Requires empty module parameters: everything page analysis needs is in the start request.</summary>
    internal static void ValidateParameters(VersionedJson parameters)
    {
        if (parameters.SchemaVersion != 1 || parameters.Value.ValueKind != System.Text.Json.JsonValueKind.Object ||
            parameters.Value.EnumerateObject().Any())
            throw new ArgumentException("Page analysis uses the start request; module parameters must be empty.");
    }

    /// <summary>Requires empty analysis parameters: this analysis has nothing to choose.</summary>
    internal static void ValidateAnalysisParameters(VersionedJson parameters)
    {
        if (parameters.SchemaVersion != 1 || parameters.Value.ValueKind != System.Text.Json.JsonValueKind.Object ||
            parameters.Value.EnumerateObject().Any())
            throw new ArgumentException("Page analysis takes no analysis parameters.");
    }

    /// <summary>
    /// Checks a start request before anything is read: page analysis alone, a page list file that exists, no sites
    /// list or sites file, and the sign-in details collection needs.
    /// </summary>
    internal static void ValidateOptions(StartRequest request)
    {
        if (!Handles(request))
            throw new ArgumentException("Page analysis requires Classic mode with the PageAnalysis component.");
        if (Enum.GetNames<ClassicComponent>().Any(name => name != Component && IsOn(request, name)))
            throw new ArgumentException("Page analysis cannot be combined with other Classic components.");
        if (!string.IsNullOrWhiteSpace(request.SitesList) || !string.IsNullOrWhiteSpace(request.SitesFile))
            throw new ArgumentException("The page list decides what page analysis reads; a sites list or sites file does not apply.");
        if (PagesFile(request) is not { Length: > 0 } pagesFile || !File.Exists(pagesFile))
            throw new ArgumentException("Page analysis requires a page list file that exists.");
        if (!Guid.TryParse(request.ApplicationId, out Guid application) || application == Guid.Empty)
            throw new ArgumentException("A nonempty application ID is required for page analysis.");
        if (string.IsNullOrWhiteSpace(request.Tenant))
            throw new ArgumentException("A tenant is required for page analysis.");
        if (!Enum.TryParse<Authentication.AuthenticationMode>(request.AuthMode, true, out _) ||
            !Enum.TryParse<global::PnP.Core.Services.Microsoft365Environment>(request.Environment, true, out _))
            throw new ArgumentException("A supported authentication mode and cloud environment are required.");
        if (request.Properties.GroupBy(property => property.Property, StringComparer.Ordinal).Any(group => group.Count() > 1))
            throw new ArgumentException("Collection property names must be unique.");
    }

    private static bool IsOn(StartRequest request, string name) =>
        request.Properties.Any(property =>
            property.Property == name && bool.TryParse(property.Value, out bool on) && on);
}
