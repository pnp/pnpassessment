#nullable enable
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.PageDependencies.Analysis;
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Orchestration;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;
using PnP.Scanning.Core.Tests.Fixtures;
using PnP.Scanning.Core.Tests.Pipeline;
using Xunit;
using static PnP.Scanning.Core.Tests.PageDependencies.PageAnalysisSamples;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>
/// Proves the CSV files of the Page dependencies tab: a Classic report writes every table from the rows the latest page
/// analysis published, in the dialect of the Classic export and in key order; a Classic report without page analysis
/// writes every file with its header only; a second analysis of the same snapshot reports the same bytes; and a report
/// refuses rows that another version published or that differ from their digest.
/// </summary>
[Trait("Category", "Pipeline")]
public sealed class PageDependencyExportTests(ScanContextFixture fixture) : IClassFixture<ScanContextFixture>
{
    private static readonly CsvConfiguration Config = new(CultureInfo.InvariantCulture) { Delimiter = "," };

    /// <summary>
    /// After a page analysis run, the report check accepts the assessment, and the Classic report writes each file with
    /// the columns of its row record and one line per published row, in key order, as the Classic export writes values.
    /// </summary>
    [Fact]
    public async Task A_report_writes_every_table_from_the_published_rows()
    {
        using StoreCase data = new("page-export-rows");
        (Guid id, PhaseReply ticket) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home, NewsHome, About);
        PipelineCoordinator coordinator = new(
            data.Store,
            PageAnalysisModule.Registry(PageDependencyAnalysisTests.Offline),
            new ForbiddenOnlineEnvironment { ForbidRestore = true });
        await coordinator.EnsureReportReadyAsync(id, default);

        string folder = await ExportAsync(data, id, "report");
        IReadOnlyList<AnalysisReportRow> rows =
            await PageDependencyAnalysisTests.RowsAsync(data, id, ticket.AnalysisRunId);

        foreach ((string file, Type row) in DependencyTables.Files)
        {
            (string[] header, List<string> lines) = Read(folder, file);
            Assert.Equal(Columns(row), header);
            Assert.Equal(Expected(rows, file, row), lines);
        }

        Assert.Equal(3, Read(folder, DependencyTables.PagesFile).Lines.Count);
        Assert.NotEmpty(Read(folder, DependencyTables.ReferencesFile).Lines);
        Assert.Equal(DependencyTables.Groups.Count, Read(folder, DependencyTables.GroupsFile).Lines.Count);
        Assert.Empty(Read(folder, DependencyTables.RulesFile).Lines);
        Assert.Empty(Read(folder, DependencyTables.FindingsFile).Lines);
        Assert.Contains(nameof(ReadState.Missing), Values(folder, DependencyTables.PagesFile, "ReadState"));
        Assert.Contains(WhereItLives.NotApplicable, Values(folder, DependencyTables.DependenciesFile, "Part"));
        Assert.Matches(
            @"^\d{2}/\d{2}/\d{4} \d{2}:\d{2}:\d{2}$",
            Assert.Single(Values(folder, DependencyTables.RunFile, "CollectedAtUtc")));
        Assert.Equal(
            new[] { PageAnalysisModule.InputVersion, PageAnalysisModule.RuleVersion },
            new[]
            {
                Assert.Single(Values(folder, DependencyTables.RunFile, "InputVersion")),
                Assert.Single(Values(folder, DependencyTables.RunFile, "AnalysisVersion"))
            });
    }

    /// <summary>
    /// A Classic report of an assessment without page analysis writes every file with its header and no rows, so the
    /// shared template finds every table it reads.
    /// </summary>
    [Fact]
    public async Task A_Classic_report_without_page_analysis_writes_every_table_with_its_header_only()
    {
        using StoreCase data = new("page-export-headers");
        string folder = Path.Combine(data.DirectoryPath, "report");
        Directory.CreateDirectory(folder);
        using (ScanContext context = fixture.CreateContext())
            await ReportManager.ExportClassicReportDataAsync(context, Guid.NewGuid(), folder, Config);

        foreach ((string file, Type row) in DependencyTables.Files)
        {
            Assert.Equal(
                new[] { string.Join(",", Columns(row)) },
                await System.IO.File.ReadAllLinesAsync(Path.Combine(folder, file)));
        }
    }

    /// <summary>
    /// The sealed snapshot is analyzed again without SharePoint. The report reads the latest analysis and writes every
    /// file with the same bytes as before.
    /// </summary>
    [Fact]
    public async Task A_second_analysis_reports_the_same_bytes()
    {
        using StoreCase data = new("page-export-again");
        (Guid id, PhaseReply first) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home, NewsHome, About);
        string before = await ExportAsync(data, id, "first");

        ForbiddenOnlineEnvironment offline = new() { ForbidRestore = true };
        PipelineCoordinator again = new(
            new PipelineStore(data.DirectoryPath),
            PageAnalysisModule.Registry(PageDependencyAnalysisTests.Offline),
            offline);
        PhaseReply second = await again.AnalyzeAsync(
            new AnalyzeRequest { Id = id.ToString(), SnapshotId = first.SnapshotId });
        await PageDependencyAnalysisTests.AssertFinishedAsync(data, again, id);
        await again.EnsureReportReadyAsync(id, default);
        string after = await ExportAsync(data, id, "second");

        using (ScanContext context = data.Store.CreateContext(id, readOnly: true))
        {
            Assert.Equal(
                Guid.Parse(second.AnalysisRunId),
                await PipelineStore.FindPageDependencyRowsAsync(context, id, default));
        }

        Assert.NotEqual(first.AnalysisRunId, second.AnalysisRunId);
        foreach ((string file, _) in DependencyTables.Files)
        {
            Assert.Equal(
                await System.IO.File.ReadAllBytesAsync(Path.Combine(before, file)),
                await System.IO.File.ReadAllBytesAsync(Path.Combine(after, file)));
        }

        Assert.Equal(0, offline.OnlineRequests + offline.RestoreRequests + offline.ProtectionRequests);
    }

    /// <summary>
    /// A report does not write rows that another version of the analysis published, nor rows that differ from the digest
    /// committed with them.
    /// </summary>
    [Fact]
    public async Task A_report_refuses_rows_of_another_version_or_that_differ_from_their_digest()
    {
        using StoreCase data = new("page-export-refused");
        (Guid id, PhaseReply ticket) = await PageDependencyAnalysisTests.StartAsync(data, Site(), Home);
        Guid analysisRunId = Guid.Parse(ticket.AnalysisRunId);

        using (ScanContext db = data.Store.CreateContext(id))
        {
            PhaseRunRow analysis = await db.PhaseRuns.SingleAsync(run => run.RunId == analysisRunId);
            analysis.RuleVersion = "page-dependencies-analysis-v0";
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<NotSupportedException>(() => ExportAsync(data, id, "other-version"));

        using (ScanContext db = data.Store.CreateContext(id))
        {
            PhaseRunRow analysis = await db.PhaseRuns.SingleAsync(run => run.RunId == analysisRunId);
            analysis.RuleVersion = PageAnalysisModule.RuleVersion;
            AnalysisReportRowEntry published = await db.AnalysisReportRows
                .OrderBy(entry => entry.RowKey)
                .FirstAsync(entry => entry.AnalysisRunId == analysisRunId);
            published.PayloadJson = VersionedJson.From(new { changed = true }).Json;
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<SnapshotIntegrityException>(() => ExportAsync(data, id, "changed"));
    }

    // Runs the Classic export of an assessment into a new folder of the test case.
    private static async Task<string> ExportAsync(StoreCase data, Guid id, string name)
    {
        string folder = Path.Combine(data.DirectoryPath, name);
        Directory.CreateDirectory(folder);
        using ScanContext context = data.Store.CreateContext(id);
        await ReportManager.ExportClassicReportDataAsync(context, id, folder, Config);
        return folder;
    }

    // The published rows of one file, in key order, each as the line Read gives for it.
    private static List<string> Expected(IReadOnlyList<AnalysisReportRow> rows, string file, Type row)
    {
        List<string> lines = [];
        foreach (AnalysisReportRow published in DependencyReportRows.Of(rows, file)
                     .OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            object value = published.Payload.Value.Deserialize(row) ??
                           throw new InvalidOperationException($"A published row of {file} holds no row.");
            lines.Add(Line(Columns(row), name => Text(Property(row, name).GetValue(value))));
        }

        return lines;
    }

    // A value as the Classic export writes it: invariant culture, an enumeration by its name, a date as
    // MM/dd/yyyy HH:mm:ss, and nothing for a missing value.
    private static string Text(object? value) =>
        value switch
        {
            null => "",
            DateTime time => time.ToString("MM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
        };

    // The header of a file, and each row as "Column=value" pairs in the order of the header.
    private static (string[] Header, List<string> Lines) Read(string folder, string file)
    {
        using StreamReader reader = new(Path.Combine(folder, file));
        using CsvReader csv = new(reader, Config);
        Assert.True(csv.Read(), file);
        csv.ReadHeader();
        string[] header = csv.HeaderRecord ?? [];
        List<string> lines = [];
        while (csv.Read())
            lines.Add(Line(header, name => csv.GetField(name) ?? ""));

        return (header, lines);
    }

    // The values of one column of a file.
    private static List<string> Values(string folder, string file, string column)
    {
        using StreamReader reader = new(Path.Combine(folder, file));
        using CsvReader csv = new(reader, Config);
        Assert.True(csv.Read(), file);
        csv.ReadHeader();
        List<string> values = [];
        while (csv.Read())
            values.Add(csv.GetField(column) ?? "");

        return values;
    }

    private static string Line(IEnumerable<string> columns, Func<string, string> value) =>
        string.Join(" | ", columns.Select(name => name + "=" + value(name)));

    // The column names of a row record: its properties in declaration order.
    private static string[] Columns(Type row) =>
        row.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .OrderBy(property => property.MetadataToken)
            .Select(property => property.Name)
            .ToArray();

    private static PropertyInfo Property(Type row, string name) =>
        row.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) ??
        throw new InvalidOperationException($"{row.Name} has no column {name}.");
}
