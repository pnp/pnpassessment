#nullable enable
using System.Globalization;
using System.Runtime.CompilerServices;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.PageDependencies.Analysis;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;

namespace PnP.Scanning.Core.PageDependencies.Export;

/// <summary>
/// The counts the done event of an assessment sends about its page analysis: the listed pages by read state and page
/// type, the dependencies by group, origin and read state, the shared dependencies, the references and the page
/// dependency rows. Only numbers are sent, under names the tool chooses. No URL, path, title, key, field value or page
/// text leaves the machine.
/// </summary>
internal static class PageDependencyTelemetry
{
    /// <summary>The start of the name of every count.</summary>
    internal const string Prefix = "PageAnalysis";

    private static readonly string[] PageTypes =
    [
        ClassicPageRules.WikiPage, ClassicPageRules.WebPartPage, ClassicPageRules.PublishingPage,
        ClassicPageRules.ASPXPage, ClassicPageRules.ModernPage
    ];

    /// <summary>
    /// Adds the counts of the page analysis whose rows a report writes. An assessment without page analysis adds
    /// nothing, and so does one whose rows a report refuses: its latest run has not finished, another version of the
    /// tool wrote it, or its rows differ from their digest.
    /// </summary>
    internal static async Task AddMetricsAsync(
        ScanContext context,
        Guid assessmentId,
        IDictionary<string, double> metric,
        CancellationToken token)
    {
        Guid? analysisRunId;
        try
        {
            analysisRunId = await PipelineStore.FindPageDependencyRowsAsync(context, assessmentId, token);
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or SnapshotIntegrityException)
        {
            return;
        }

        if (analysisRunId is not Guid runId)
            return;

        Dictionary<string, double> counts = new(StringComparer.Ordinal);
        Zero(counts, ["ListedPages", "PagesMostDependencies", "Dependencies", "SharedDependencies", "PageDependencies", "References"]);
        Zero(counts, Enum.GetNames<ReadState>().Select(state => "Pages" + state));
        Zero(counts, PageTypes.Append("Other").Select(type => "PageType" + type));
        Zero(counts, Enum.GetNames<ReadState>().Select(state => "Dependencies" + state));
        Zero(counts, Enum.GetNames<Origin>().Select(origin => "Origin" + origin));
        Zero(counts, DependencyGroups.All.Select(group => "Group" + NameOf(group)));

        await foreach (DependencyPageRow page in RowsAsync<DependencyPageRow>(context, runId, DependencyTables.PagesFile, token))
        {
            counts["ListedPages"]++;
            counts["Pages" + page.ReadState]++;
            if (!string.IsNullOrEmpty(page.PageType))
                counts["PageType" + (PageTypes.Contains(page.PageType, StringComparer.Ordinal) ? page.PageType : "Other")]++;
            counts["PagesMostDependencies"] = Math.Max(counts["PagesMostDependencies"], page.DependencyCount);
        }

        await foreach (DependencyRow dependency in RowsAsync<DependencyRow>(context, runId, DependencyTables.DependenciesFile, token))
        {
            counts["Dependencies"]++;
            counts["Dependencies" + dependency.ReadState]++;
            counts["Origin" + dependency.Origin]++;
            if (DependencyGroups.All.Contains(dependency.DependencyGroup, StringComparer.Ordinal))
                counts["Group" + NameOf(dependency.DependencyGroup)]++;
        }

        // The number of listed pages that use each dependency: one entry per dependency of the run, which the page
        // limit and the limit of dependencies per page bound.
        Dictionary<string, int> usedBy = new(StringComparer.Ordinal);
        await foreach (PageDependencyRow row in RowsAsync<PageDependencyRow>(context, runId, DependencyTables.PageDependenciesFile, token))
        {
            counts["PageDependencies"]++;
            usedBy[row.DependencyKey] = usedBy.GetValueOrDefault(row.DependencyKey) + 1;
        }

        counts["SharedDependencies"] = usedBy.Values.Count(pages => pages >= 2);
        counts["References"] = await PipelineStore.CountPublishedRowsAsync(
            context,
            runId,
            DependencyReportRows.TableOf(DependencyTables.ReferencesFile),
            token);

        foreach ((string name, double value) in counts)
            metric[Prefix + name] = value;
    }

    // A group name as part of a count name: "Web parts" is WebParts.
    private static string NameOf(string group) =>
        string.Concat(group.Split(' ').Select(word => CultureInfo.InvariantCulture.TextInfo.ToUpper(word[0]) + word[1..]));

    private static void Zero(Dictionary<string, double> counts, IEnumerable<string> names)
    {
        foreach (string name in names)
            counts[name] = 0;
    }

    // The published rows of one table, read one at a time in key order.
    private static async IAsyncEnumerable<T> RowsAsync<T>(
        ScanContext context,
        Guid analysisRunId,
        string file,
        [EnumeratorCancellation] CancellationToken token)
        where T : class
    {
        await foreach (string json in PipelineStore.StreamPublishedRowsAsync(
                           context,
                           analysisRunId,
                           DependencyReportRows.TableOf(file),
                           token))
        {
            yield return new VersionedJson(json).DeserializeValue<T>() ??
                         throw new SnapshotIntegrityException($"A published row of {file} holds no row.");
        }
    }
}
