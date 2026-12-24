#nullable enable
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.ClassicPages;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.PageDependencies.Analysis;
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Orchestration;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;
using PnP.Scanning.Core.Tests.Pipeline;
using Xunit;
using static PnP.Scanning.Core.Tests.PageDependencies.PageAnalysisSamples;
using static PnP.Scanning.Core.Tests.PageDependencies.SharePointFake;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>
/// Proves page analysis through the real coordinator and store, with a synthetic SharePoint: a run collects and then
/// analyzes; analysis publishes the rows the collection walk gives; a second analysis of the sealed snapshot gives the
/// same bytes without SharePoint; analysis reads each kept answer once; and a rule's finding joins the pages that use
/// its dependency, with no other change.
/// </summary>
[Trait("Category", "Pipeline")]
public sealed class PageDependencyAnalysisTests
{
    /// <summary>
    /// A run collects the listed pages and analyzes the sealed snapshot. The published rows are those of a walk straight
    /// over SharePoint's answers, with the time the page list was read. A listed page that is missing is an analysis
    /// issue; the rules and findings tables are empty.
    /// </summary>
    [Fact]
    public async Task A_run_publishes_the_rows_of_the_collection_walk()
    {
        using StoreCase data = new("page-analysis-rows");
        SharePointFake sharePoint = Site();
        (Guid id, PhaseReply ticket) = await StartAsync(data, sharePoint, Home, NewsHome, About);

        IReadOnlyList<AnalysisReportRow> rows = await RowsAsync(data, id, ticket.AnalysisRunId);
        PageList list = await PageListAsync(data, id);
        DependencyGraph direct = await new DependencyWalk(sharePoint.Direct).RunAsync(list.Pages, default);
        DependencyTableSet expected = DependencyTables.From(
            id,
            direct,
            new DependencyRunFacts(
                Guid.Parse(ticket.SnapshotId),
                PageAnalysisModule.InputVersion,
                PageAnalysisModule.RuleVersion,
                VersionManager.GetCurrentVersion(),
                list.ReadAtUtc));

        Assert.Equal(expected.Pages, DependencyReportRows.Read<DependencyPageRow>(rows, DependencyTables.PagesFile));
        Assert.Equal(
            expected.Dependencies,
            DependencyReportRows.Read<DependencyRow>(rows, DependencyTables.DependenciesFile));
        Assert.Equal(
            expected.References,
            DependencyReportRows.Read<DependencyReferenceRow>(rows, DependencyTables.ReferencesFile));
        Assert.Equal(
            expected.PageDependencies,
            DependencyReportRows.Read<PageDependencyRow>(rows, DependencyTables.PageDependenciesFile));
        Assert.Equal(expected.Groups, DependencyReportRows.Read<DependencyGroupRow>(rows, DependencyTables.GroupsFile));
        Assert.Equal(expected.Run, DependencyReportRows.Read<DependencyRunRow>(rows, DependencyTables.RunFile));
        Assert.Empty(DependencyReportRows.Of(rows, DependencyTables.RulesFile));
        Assert.Empty(DependencyReportRows.Of(rows, DependencyTables.FindingsFile));
        Assert.Equal(3, expected.Pages.Count);
        Assert.NotEqual(default, list.ReadAtUtc);

        Guid analysisRunId = Guid.Parse(ticket.AnalysisRunId);
        using ScanContext db = data.Store.CreateContext(id, readOnly: true);
        PhaseRunRow analysis = await db.PhaseRuns.SingleAsync(run => run.RunId == analysisRunId);
        Assert.Equal(await db.SourceObservations.CountAsync(), analysis.CompletedRecords);
        Assert.Equal(1, analysis.ErrorCount);
        Assert.Contains(nameof(ReadState.Missing), analysis.LastError);
    }

    /// <summary>
    /// The sealed snapshot is analyzed again by a coordinator that may not reach SharePoint or restore the sign-in. The
    /// second analysis publishes the same rows, byte for byte, under the same digest.
    /// </summary>
    [Fact]
    public async Task A_second_analysis_reads_only_the_snapshot_and_gives_the_same_bytes()
    {
        using StoreCase data = new("page-analysis-again");
        (Guid id, PhaseReply first) = await StartAsync(data, Site(), Home, NewsHome, About);

        ForbiddenOnlineEnvironment offline = new() { ForbidRestore = true };
        int opened = 0;
        PipelineCoordinator again = new(
            new PipelineStore(data.DirectoryPath),
            PageAnalysisModule.Registry((_, _) =>
            {
                Interlocked.Increment(ref opened);
                throw new InvalidOperationException("Analysis does not read SharePoint.");
            }),
            offline);
        PhaseReply second = await again.AnalyzeAsync(
            new AnalyzeRequest { Id = id.ToString(), SnapshotId = first.SnapshotId });
        await AssertFinishedAsync(data, again, id);

        Assert.NotEqual(first.AnalysisRunId, second.AnalysisRunId);
        Assert.Equal(await RowsAsync(data, id, first.AnalysisRunId), await RowsAsync(data, id, second.AnalysisRunId));
        using (ScanContext db = data.Store.CreateContext(id, readOnly: true))
        {
            List<string?> digests = await db.AnalysisRuns.Select(run => run.ReportDigest).ToListAsync();
            Assert.Equal(2, digests.Count);
            Assert.NotNull(digests[0]);
            Assert.Single(digests.Distinct());
        }

        Assert.Equal(0, opened);
        Assert.Equal(0, offline.OnlineRequests + offline.RestoreRequests + offline.ProtectionRequests);
    }

    /// <summary>
    /// Analysis reads every answer the snapshot keeps, and each one once: its work and memory follow what collection
    /// kept, not the number of pages times their dependencies.
    /// </summary>
    [Fact]
    public async Task Analysis_reads_each_kept_answer_once()
    {
        using StoreCase data = new("page-analysis-reads");
        (Guid id, PhaseReply ticket) = await StartAsync(data, Site(), Home, NewsHome, About);
        int kept;
        using (ScanContext db = data.Store.CreateContext(id, readOnly: true))
            kept = await db.SourceObservations.CountAsync();

        ISnapshotReader inner = data.Store.SnapshotReader(id, Guid.Parse(ticket.SnapshotId));
        try
        {
            CountingSnapshotReader reader = new(inner);
            await new PageDependencyAnalysis(DependencyRuleSet.None, "0.0.0.0").PrepareAsync(reader, default);

            Assert.Equal(kept, reader.Reads.Count);
            Assert.All(reader.Reads.Values, count => Assert.Equal(1, count));
            Assert.Equal(1, reader.Reads[PageList.Identity]);
        }
        finally
        {
            (inner as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// A rule registered for a second analysis of the same snapshot gives a finding on the master page, which joins,
    /// through the page dependencies, the two pages that use it and not the missing one. Every other table is the same
    /// as without the rule, and the run row names the rule set: a rule needs no change to collection or to the tables.
    /// </summary>
    [Fact]
    public async Task A_rule_finding_joins_the_pages_that_use_its_dependency()
    {
        using StoreCase data = new("page-analysis-rule");
        (Guid id, PhaseReply first) = await StartAsync(data, Site(), Home, NewsHome, About);
        PipelineCoordinator ruled = new(
            new PipelineStore(data.DirectoryPath),
            PageAnalysisModule.Registry(Offline, new DependencyRuleSet("test-1", [new LinkTagRule()])),
            new ForbiddenOnlineEnvironment { ForbidRestore = true });
        PhaseReply second = await ruled.AnalyzeAsync(
            new AnalyzeRequest { Id = id.ToString(), SnapshotId = first.SnapshotId });
        await AssertFinishedAsync(data, ruled, id);

        IReadOnlyList<AnalysisReportRow> plain = await RowsAsync(data, id, first.AnalysisRunId);
        IReadOnlyList<AnalysisReportRow> found = await RowsAsync(data, id, second.AnalysisRunId);
        DependencyFindingRow finding = Assert.Single(
            DependencyReportRows.Read<DependencyFindingRow>(found, DependencyTables.FindingsFile));
        Assert.Equal(
            (LinkTagRule.Id, Key(Master).Value, (int?)2, "{\"tag\":\"link\"}"),
            (finding.RuleId, finding.DependencyKey, finding.Line, finding.EvidenceJson));
        Assert.Equal(DependencyTables.FindingKey(LinkTagRule.Id, Key(Master), 2, finding.EvidenceJson), finding.FindingKey);
        string[] pages = DependencyReportRows.Read<PageDependencyRow>(found, DependencyTables.PageDependenciesFile)
            .Where(row => row.DependencyKey == finding.DependencyKey)
            .Select(row => row.PageKey)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(new[] { Key(Home).Value, Key(NewsHome).Value }.Order(StringComparer.Ordinal).ToArray(), pages);

        foreach (string file in new[]
                 {
                     DependencyTables.PagesFile, DependencyTables.DependenciesFile, DependencyTables.ReferencesFile,
                     DependencyTables.PageDependenciesFile, DependencyTables.GroupsFile, DependencyTables.RulesFile
                 })
            Assert.Equal(DependencyReportRows.Of(plain, file), DependencyReportRows.Of(found, file));
        Assert.Empty(DependencyReportRows.Of(plain, DependencyTables.FindingsFile));
        DependencyRunRow before =
            Assert.Single(DependencyReportRows.Read<DependencyRunRow>(plain, DependencyTables.RunFile));
        DependencyRunRow after = Assert.Single(DependencyReportRows.Read<DependencyRunRow>(found, DependencyTables.RunFile));
        Assert.Equal(before with { RulePackVersion = "test-1" }, after);
    }

    /// <summary>
    /// Analysis is registered beside collection as the module's current analysis, for the module's input version only,
    /// and takes no parameters.
    /// </summary>
    [Fact]
    public void Analysis_is_registered_beside_collection()
    {
        ModuleRegistry registry = ClassicPageModule.Registry().Including(PageAnalysisModule.Registry(Offline));

        AnalysisRegistration analysis =
            registry.GetAnalyzer(PageAnalysisModule.Key, inputVersion: PageAnalysisModule.InputVersion);
        Assert.Equal(PageAnalysisModule.RuleVersion, analysis.RuleVersion);
        Assert.Equal(new[] { PageAnalysisModule.InputVersion }, analysis.InputVersions);
        Assert.Equal(PageAnalysisModule.RuleVersion, analysis.Create().RuleVersion);
        Assert.Throws<NotSupportedException>(() =>
            registry.GetAnalyzer(PageAnalysisModule.Key, inputVersion: ClassicPageModule.InputVersion));
        analysis.ValidateParameters!(VersionedJson.Empty);
        Assert.Throws<ArgumentException>(() => analysis.ValidateParameters!(VersionedJson.From(new { rules = "all" })));
    }

    // Opens no SharePoint: analysis must not ask for it.
    internal static Task<ISharePointReads> Offline(
        PnP.Scanning.Core.Pipeline.Collection.Module.CollectionContext context,
        CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Analysis does not read SharePoint.");

    internal static async Task<(Guid Id, PhaseReply Ticket)> StartAsync(
        StoreCase data,
        SharePointFake sharePoint,
        params string[] paths)
    {
        PipelineCoordinator coordinator = new(
            data.Store,
            PageAnalysisModule.Registry((_, _) => Task.FromResult<ISharePointReads>(sharePoint)),
            new ForbiddenOnlineEnvironment());
        PhaseReply ticket = await coordinator.StartPipelineAsync(
            new StartPipelineRequest
            {
                Collection = PageAnalysisCollectionTests.Collect(PageAnalysisCollectionTests.PagesFile(data, paths))
            });
        Guid id = Guid.Parse(ticket.AssessmentId);
        await AssertFinishedAsync(data, coordinator, id);
        return (id, ticket);
    }

    internal static async Task AssertFinishedAsync(StoreCase data, PipelineCoordinator coordinator, Guid id)
    {
        ScanStatus status = await coordinator.WaitForCompletionAsync(id).WaitAsync(TimeSpan.FromSeconds(45));
        Assert.True(
            status == ScanStatus.Finished,
            $"Expected {ScanStatus.Finished}, received {status}: {(await data.Store.LatestRootAsync(id))?.LastError}");
    }

    internal static Task<IReadOnlyList<AnalysisReportRow>> RowsAsync(StoreCase data, Guid id, string analysisRunId) =>
        data.Store.ReportReader(id, Guid.Parse(analysisRunId)).ReadAsync(default);

    /// <summary>
    /// Streaming report rows directly from a DependencyGraph produces the exact same tables, keys, ordinals and JSON
    /// payloads as projecting through DependencyTableSet.
    /// </summary>
    [Fact]
    public async Task Streaming_report_rows_match_table_projection()
    {
        SharePointFake sharePoint = Site();
        DependencyGraph graph = await new DependencyWalk(sharePoint.Direct).RunAsync([Url(Home), Url(NewsHome)], default);
        Guid scanId = Guid.NewGuid();
        DependencyRunFacts facts = new(
            Guid.NewGuid(),
            PageAnalysisModule.InputVersion,
            PageAnalysisModule.RuleVersion,
            "1.17.1.0",
            new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc));

        AnalysisReportRow[] fromTables = DependencyReportRows.From(DependencyTables.From(scanId, graph, facts)).ToArray();
        AnalysisReportRow[] streamed = DependencyReportRows.From(scanId, graph, facts).ToArray();

        Assert.Equal(fromTables, streamed);
    }

    private static async Task<PageList> PageListAsync(StoreCase data, Guid id)
    {
        using ScanContext db = data.Store.CreateContext(id, readOnly: true);
        SourceObservationRow kept = await db.SourceObservations.SingleAsync(row => row.SourceIdentity == PageList.Identity);
        return CollectionJson.Read<PageList>(kept.RawBytes);
    }
}

/// <summary>A rule for tests only: a finding on each line of a master page that holds a link tag.</summary>
internal sealed class LinkTagRule : IDependencyRule
{
    internal const string Id = "TEST-LINK-TAG";

    /// <inheritdoc />
    public string RuleId => Id;

    /// <inheritdoc />
    public async IAsyncEnumerable<RuleFinding> FindAsync(
        RuleInput input,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (input.Dependency.Type != DependencyTypes.MasterPage)
            yield break;

        StoredRead kept = await input.Sources.ReadAsync(input.Dependency.Key, ReadAs.FileText, cancellationToken);
        string[] lines = (kept.File?.Text ?? "").Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            if (lines[index].Contains("<link", StringComparison.OrdinalIgnoreCase))
                yield return new RuleFinding(index + 1, "{\"tag\":\"link\"}");
        }
    }
}

/// <summary>Reads a sealed snapshot and counts how often each answer is read by its identity.</summary>
internal sealed class CountingSnapshotReader(ISnapshotReader inner) : ISnapshotReader
{
    /// <summary>How often each identity was read.</summary>
    internal ConcurrentDictionary<string, int> Reads { get; } = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<SnapshotInfo> OpenAsync(CancellationToken cancellationToken) => inner.OpenAsync(cancellationToken);

    /// <inheritdoc />
    public Task<SourceRecord> ReadAsync(Guid observationId, CancellationToken cancellationToken) =>
        inner.ReadAsync(observationId, cancellationToken);

    /// <inheritdoc />
    public Task<SourceRecord?> TryReadByIdentityAsync(string sourceIdentity, CancellationToken cancellationToken)
    {
        Reads.AddOrUpdate(sourceIdentity, 1, (_, count) => count + 1);
        return inner.TryReadByIdentityAsync(sourceIdentity, cancellationToken);
    }

    /// <inheritdoc />
    public IAsyncEnumerable<SourceRecord> ReadByPrefixAsync(string identityPrefix, CancellationToken cancellationToken) =>
        inner.ReadByPrefixAsync(identityPrefix, cancellationToken);

    /// <inheritdoc />
    public IAsyncEnumerable<ObservationHeader> StreamHeadersAsync(CancellationToken cancellationToken) =>
        inner.StreamHeadersAsync(cancellationToken);
}
