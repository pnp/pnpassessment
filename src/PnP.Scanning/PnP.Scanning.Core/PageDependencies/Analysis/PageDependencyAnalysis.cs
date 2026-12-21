#nullable enable
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.PageDependencies.Analysis;

/// <summary>
/// Analyzes a sealed page analysis snapshot without SharePoint. It walks the listed pages again over the answers
/// collection kept, so it finds what the collection walk found; gives a result for every kept answer; calls the rules on
/// every dependency; and publishes the rows of the Page dependencies tables.
/// </summary>
/// <remarks>
/// The walk runs once for the run, when the snapshot is prepared, not once per listed page: a dependency several pages
/// share has one type, one read and one name for the run (design note section 4.2), so a page walked alone could
/// differ from what collection found. Memory is therefore that of the collection walk: the dependencies of the listed
/// pages and their references, never their text, which is let go once scanned.
/// </remarks>
/// <param name="rules">The rules to call; <see cref="DependencyRuleSet.None"/> in this delivery.</param>
/// <param name="toolVersion">The version of the tool, for the run row.</param>
internal sealed class PageDependencyAnalysis(DependencyRuleSet rules, string toolVersion)
    : IAnalysisModule, IAnalysisSnapshotPreparation, IAnalysisFinalizer
{
    private Prepared? prepared;

    /// <inheritdoc />
    public string ModuleKey => PageAnalysisModule.Key;

    /// <inheritdoc />
    public string RuleVersion => PageAnalysisModule.RuleVersion;

    /// <summary>
    /// Checks that the snapshot is one of page analysis, reads the page list it keeps, and walks the listed pages over
    /// the kept answers. An answer the snapshot does not hold is Failed; nothing is read from SharePoint.
    /// </summary>
    public async Task PrepareAsync(ISnapshotReader snapshot, CancellationToken cancellationToken)
    {
        SnapshotInfo info = await snapshot.OpenAsync(cancellationToken);
        if (!string.Equals(info.ModuleKey, ModuleKey, StringComparison.OrdinalIgnoreCase) ||
            info.InputVersion != PageAnalysisModule.InputVersion)
            throw new NotSupportedException(
                $"Analysis '{RuleVersion}' reads page analysis snapshots of '{PageAnalysisModule.InputVersion}'; " +
                $"this snapshot is '{info.InputVersion}' of '{info.ModuleKey}'.");

        SealedReadStore store = new(snapshot);
        byte[] kept = await store.TryReadAsync(PageList.Identity, cancellationToken) ??
                      throw new SnapshotIntegrityException("The snapshot holds no page list.");
        PageList list = CollectionJson.Read<PageList>(kept);
        DependencyGraph graph = await new DependencyWalk(new SnapshotSource(store)).RunAsync(list.Pages, cancellationToken);

        Dictionary<DependencyKey, int> reached = graph.PageDependencies
            .GroupBy(row => row.PageKey)
            .ToDictionary(group => group.Key, group => group.Count());
        Dictionary<string, (ListedPage Page, int Dependencies)> pages = graph.Pages.ToDictionary(
            page => SnapshotSource.Identity(ReadAs.Page, page.PageKey),
            page => (Page: page, Dependencies: reached.GetValueOrDefault(page.PageKey)),
            StringComparer.Ordinal);
        prepared = new Prepared(info, list.ReadAtUtc, graph, pages);
    }

    /// <summary>
    /// The result for one kept answer. A listed page is Analyzed when its read state is Complete and Unknown otherwise,
    /// so that the assessment list counts it. Every other answer was read for the walk and is NotApplicable.
    /// </summary>
    public Task<AnalysisResult> AnalyzeAsync(
        SourceRecord source,
        VersionedJson parameters,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Prepared run = prepared ?? throw new InvalidOperationException("The snapshot was not prepared.");
        string read = source.SourceIdentity.Split('|')[0];
        if (!run.Pages.TryGetValue(source.SourceIdentity, out (ListedPage Page, int Dependencies) listed))
        {
            return Task.FromResult(new AnalysisResult(
                source.ObservationId,
                AnalysisOutcome.NotApplicable,
                "Kept for the walk of the listed pages.",
                VersionedJson.From(new { read })));
        }

        ReadState state = listed.Page.ReadState;
        return Task.FromResult(new AnalysisResult(
            source.ObservationId,
            state == ReadState.Complete ? AnalysisOutcome.Analyzed : AnalysisOutcome.Unknown,
            state == ReadState.Complete
                ? $"The listed page has {listed.Dependencies} dependencies."
                : $"The listed page's read state is {state}.",
            VersionedJson.From(new { read, readState = state.ToString(), dependencies = listed.Dependencies })));
    }

    /// <summary>
    /// Calls every rule on every dependency, then publishes the rows of every table. The same snapshot gives the same
    /// rows, byte for byte.
    /// </summary>
    public async Task FinalizeAsync(
        ISnapshotReader snapshot,
        IAnalysisResultReader results,
        IAnalysisReportWriter reports,
        VersionedJson parameters,
        CancellationToken cancellationToken)
    {
        Prepared run = prepared ?? throw new InvalidOperationException("The snapshot was not prepared.");
        IReadOnlyList<DependencyFindingRow> findings = await DependencyRules.FindAsync(
            run.Info.AssessmentId,
            run.Graph,
            rules,
            new KeptSources(new SealedReadStore(snapshot)),
            cancellationToken);
        DependencyTableSet tables = DependencyTables.From(
            run.Info.AssessmentId,
            run.Graph,
            new DependencyRunFacts(
                run.Info.SnapshotId,
                run.Info.InputVersion,
                RuleVersion,
                toolVersion,
                run.CollectedAtUtc,
                rules.PackVersion),
            findings);
        await reports.PublishStreamingAsync(StreamAsync(DependencyReportRows.From(tables)), cancellationToken);
    }

    private static async IAsyncEnumerable<AnalysisReportRow> StreamAsync(IEnumerable<AnalysisReportRow> rows)
    {
        foreach (AnalysisReportRow row in rows)
            yield return row;

        await Task.CompletedTask;
    }

    // What the preparation of the snapshot found: the snapshot, when collection started, the walk, and the result of
    // each listed page by the identity of its kept answer.
    private sealed record Prepared(
        SnapshotInfo Info,
        DateTime CollectedAtUtc,
        DependencyGraph Graph,
        IReadOnlyDictionary<string, (ListedPage Page, int Dependencies)> Pages);
}
