#nullable enable
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;

namespace PnP.Scanning.Core.PageDependencies.Analysis;

/// <summary>
/// Analyzes a sealed page analysis snapshot without SharePoint. It walks the listed pages again over the answers
/// collection kept using a disk-backed <see cref="WalkSession"/>, so it finds what the collection walk found in O(1)
/// RAM; gives a result for every kept answer; calls the rules on every dependency; and streams the rows of the Page
/// dependencies tables into report publication.
/// </summary>
/// <param name="rules">The rules to call; <see cref="DependencyRuleSet.None"/> in this delivery.</param>
/// <param name="toolVersion">The version of the tool, for the run row.</param>
internal sealed class PageDependencyAnalysis(
    DependencyRuleSet rules,
    string toolVersion,
    Func<ReferencePatterns, Guid, IWalkStore>? walkStoreFactory = null)
    : IAnalysisModule, IAnalysisSnapshotPreparation, IAnalysisFinalizer, IDisposable
{
    private Prepared? prepared;

    /// <inheritdoc />
    public string ModuleKey => PageAnalysisModule.Key;

    /// <inheritdoc />
    public string RuleVersion => PageAnalysisModule.RuleVersion;

    /// <summary>
    /// Checks that the snapshot is one of page analysis, reads the page list it keeps, and walks the listed pages over
    /// the kept answers into an ephemeral disk-backed <see cref="WalkSession"/>. Nothing is read from SharePoint.
    /// </summary>
    public async Task PrepareAsync(ISnapshotReader snapshot, CancellationToken cancellationToken)
    {
        Dispose();
        SnapshotInfo info = await snapshot.OpenAsync(cancellationToken);
        if (!string.Equals(info.ModuleKey, ModuleKey, StringComparison.OrdinalIgnoreCase) ||
            info.InputVersion != PageAnalysisModule.InputVersion)
            throw new NotSupportedException(
                $"Analysis '{RuleVersion}' reads page analysis snapshots of '{PageAnalysisModule.InputVersion}'; " +
                $"this snapshot is '{info.InputVersion}' of '{info.ModuleKey}'.");

        SealedReadStore store = new(snapshot);
        PageList list = await PageList.ReadHeaderAsync(store, cancellationToken);
        Func<ReferencePatterns, IWalkStore>? factory = walkStoreFactory is null
            ? null
            : patterns => walkStoreFactory(patterns, info.AssessmentId);
        WalkSession session = await new DependencyWalk(new SnapshotSource(store), storeFactory: factory).RunToStoreAsync(
            PageList.StreamPagesAsync(store, list, cancellationToken),
            cancellationToken);
        prepared = new Prepared(info, list.ReadAtUtc, session);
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
        int sep = source.SourceIdentity.IndexOf('|');
        string read = sep < 0 ? source.SourceIdentity : source.SourceIdentity[..sep];
        string keyPart = sep < 0 ? "" : source.SourceIdentity[(sep + 1)..];
        (ReadState State, int Dependencies)? listed = read == nameof(ReadAs.Page)
            ? run.Session.TryGetListedPageOutcome(keyPart)
            : null;
        if (listed is null)
        {
            return Task.FromResult(new AnalysisResult(
                source.ObservationId,
                AnalysisOutcome.NotApplicable,
                "Kept for the walk of the listed pages.",
                VersionedJson.From(new { read })));
        }

        ReadState state = listed.Value.State;
        return Task.FromResult(new AnalysisResult(
            source.ObservationId,
            state == ReadState.Complete ? AnalysisOutcome.Analyzed : AnalysisOutcome.Unknown,
            state == ReadState.Complete
                ? $"The listed page has {listed.Value.Dependencies} dependencies."
                : $"The listed page's read state is {state}.",
            VersionedJson.From(new { read, readState = state.ToString(), dependencies = listed.Value.Dependencies })));
    }

    /// <summary>
    /// Calls every rule on every dependency, then streams the rows of every table. The same snapshot gives the same
    /// rows, byte for byte.
    /// </summary>
    public async Task FinalizeAsync(
        ISnapshotReader snapshot,
        IAnalysisResultReader results,
        IAnalysisReportWriter reports,
        VersionedJson parameters,
        CancellationToken cancellationToken)
    {
        Prepared run = Interlocked.Exchange(ref prepared, null) ??
                       throw new InvalidOperationException("The snapshot was not prepared.");
        using (run.Session)
        {
            IReadOnlyList<DependencyFindingRow> findings = await DependencyRules.FindAsync(
                run.Info.AssessmentId,
                run.Session,
                rules,
                new KeptSources(new SealedReadStore(snapshot)),
                cancellationToken);
            DependencyRunFacts facts = new(
                run.Info.SnapshotId,
                run.Info.InputVersion,
                RuleVersion,
                toolVersion,
                run.CollectedAtUtc,
                rules.PackVersion);
            await reports.PublishStreamingAsync(
                StreamAsync(DependencyReportRows.From(run.Info.AssessmentId, run.Session, facts, findings)),
                cancellationToken);
        }
    }

    public void Dispose()
    {
        Prepared? current = Interlocked.Exchange(ref prepared, null);
        current?.Session.Dispose();
    }

    private static async IAsyncEnumerable<AnalysisReportRow> StreamAsync(IEnumerable<AnalysisReportRow> rows)
    {
        foreach (AnalysisReportRow row in rows)
            yield return row;

        await Task.CompletedTask;
    }

    private sealed record Prepared(
        SnapshotInfo Info,
        DateTime CollectedAtUtc,
        WalkSession Session);
}
