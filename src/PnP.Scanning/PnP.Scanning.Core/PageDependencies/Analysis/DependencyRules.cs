#nullable enable
namespace PnP.Scanning.Core.PageDependencies.Analysis;

/// <summary>
/// A rule over what the listed pages are built from: the connection point for findings. Once the dependencies are
/// built, the analysis calls every registered rule with each dependency. This delivery registers no rule.
/// </summary>
internal interface IDependencyRule
{
    /// <summary>The id of the rule. Its findings carry it.</summary>
    string RuleId { get; }

    /// <summary>What the rule finds on one dependency. A rule that finds nothing yields nothing.</summary>
    /// <param name="input">The dependency, its references and a reader of the kept answers.</param>
    /// <param name="cancellationToken">Cancels the rule.</param>
    IAsyncEnumerable<RuleFinding> FindAsync(RuleInput input, CancellationToken cancellationToken);
}

/// <summary>What a rule is given for one dependency.</summary>
/// <param name="Dependency">The dependency, as its row in the dependencies table describes it.</param>
/// <param name="ReferencedBy">The references that name it.</param>
/// <param name="Holds">The references found in it.</param>
/// <param name="Sources">The answers the snapshot keeps, for this dependency and any other. Nothing is read from SharePoint.</param>
internal sealed record RuleInput(
    Dependency Dependency,
    IReadOnlyList<Reference> ReferencedBy,
    IReadOnlyList<Reference> Holds,
    IKeptSources Sources);

/// <summary>One finding of a rule on a dependency.</summary>
/// <param name="Line">The 1-based line in the dependency's text, or 0 when the finding is not on a line.</param>
/// <param name="EvidenceJson">What the rule saw, as JSON.</param>
/// <param name="ExistingCode">The value of the ExistingCode column, which delivery 2 defines; empty unless a rule gives one.</param>
internal sealed record RuleFinding(int Line, string EvidenceJson, string ExistingCode = "");

/// <summary>The rules an analysis calls, and the version of the set, which the run row records.</summary>
/// <param name="PackVersion">The version of the rule set; empty when no rule is registered.</param>
/// <param name="Rules">The rules, each with its own id.</param>
internal sealed record DependencyRuleSet(string PackVersion, IReadOnlyList<IDependencyRule> Rules)
{
    /// <summary>No rule. This delivery ships no rule.</summary>
    internal static readonly DependencyRuleSet None = new("", Array.Empty<IDependencyRule>());
}

/// <summary>Reads the answers a sealed snapshot keeps. It reads nothing from SharePoint.</summary>
internal interface IKeptSources
{
    /// <summary>The kept answer to one read of one dependency; Failed when the snapshot does not hold that read.</summary>
    /// <param name="key">The dependency, or the dependency that holds it, such as the page of a web part.</param>
    /// <param name="read">The read, such as FileText for the text of a master page.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<StoredRead> ReadAsync(DependencyKey key, ReadAs read, CancellationToken cancellationToken);
}

/// <summary>The kept answers of a snapshot, decoded as the walk decodes them.</summary>
/// <param name="store">The answers of a sealed snapshot.</param>
internal sealed class KeptSources(IReadStore store) : IKeptSources
{
    private readonly SnapshotSource source = new(store);

    /// <inheritdoc />
    public Task<StoredRead> ReadAsync(DependencyKey key, ReadAs read, CancellationToken cancellationToken) =>
        source.AnswerAsync(key, read, cancellationToken);
}

/// <summary>Calls the rules on the dependencies of a run and turns what they find into rows of the findings table.</summary>
internal static class DependencyRules
{
    /// <summary>
    /// Calls every rule on every dependency, the dependencies in key order and the rules in id order, and returns the
    /// findings sorted by dependency, rule and line. A finding a rule gives twice is one row.
    /// </summary>
    /// <param name="scanId">The assessment.</param>
    /// <param name="graph">The dependencies, their references and the pages that use them.</param>
    /// <param name="rules">The rules.</param>
    /// <param name="sources">The kept answers the rules may read.</param>
    /// <param name="cancellationToken">Cancels the rules.</param>
    /// <exception cref="InvalidOperationException">Two rules share an id, or a rule has none.</exception>
    internal static Task<IReadOnlyList<DependencyFindingRow>> FindAsync(
        Guid scanId,
        DependencyGraph graph,
        DependencyRuleSet rules,
        IKeptSources sources,
        CancellationToken cancellationToken)
    {
        if (rules.Rules.Count == 0)
            return Task.FromResult<IReadOnlyList<DependencyFindingRow>>(Array.Empty<DependencyFindingRow>());

        ILookup<DependencyKey, Reference> referencedBy = graph.References.ToLookup(reference => reference.ToKey);
        ILookup<DependencyKey, Reference> holds = graph.References.ToLookup(reference => reference.FromKey);
        return FindCoreAsync(
            scanId,
            graph.Dependencies,
            key => referencedBy[key].ToList(),
            key => holds[key].ToList(),
            rules,
            sources,
            cancellationToken);
    }

    /// <summary>
    /// Streaming overload over a disk-backed <see cref="WalkSession"/> so rule evaluation runs in O(1) RAM using
    /// indexed SQLite reference lookups instead of whole-run in-memory lookups.
    /// </summary>
    internal static Task<IReadOnlyList<DependencyFindingRow>> FindAsync(
        Guid scanId,
        WalkSession session,
        DependencyRuleSet rules,
        IKeptSources sources,
        CancellationToken cancellationToken) =>
        FindCoreAsync(
            scanId,
            session.StreamDependencies(),
            session.GetReferencesTo,
            session.GetReferencesFrom,
            rules,
            sources,
            cancellationToken);

    private static async Task<IReadOnlyList<DependencyFindingRow>> FindCoreAsync(
        Guid scanId,
        IEnumerable<Dependency> dependencies,
        Func<DependencyKey, IReadOnlyList<Reference>> referencesTo,
        Func<DependencyKey, IReadOnlyList<Reference>> referencesFrom,
        DependencyRuleSet rules,
        IKeptSources sources,
        CancellationToken cancellationToken)
    {
        if (rules.Rules.Count == 0)
            return Array.Empty<DependencyFindingRow>();

        IDependencyRule[] ordered = rules.Rules.OrderBy(rule => rule.RuleId, StringComparer.Ordinal).ToArray();
        if (ordered.Any(rule => string.IsNullOrWhiteSpace(rule.RuleId)) ||
            ordered.Select(rule => rule.RuleId).Distinct(StringComparer.Ordinal).Count() != ordered.Length)
            throw new InvalidOperationException("Every rule needs an id of its own.");

        Dictionary<string, DependencyFindingRow> findings = new(StringComparer.Ordinal);
        foreach (Dependency dependency in dependencies)
        {
            RuleInput input = new(
                dependency,
                referencesTo(dependency.Key),
                referencesFrom(dependency.Key),
                sources);
            foreach (IDependencyRule rule in ordered)
            {
                await foreach (RuleFinding finding in rule.FindAsync(input, cancellationToken).WithCancellation(cancellationToken))
                {
                    DependencyFindingRow row = new(
                        scanId,
                        DependencyTables.FindingKey(rule.RuleId, dependency.Key, finding.Line, finding.EvidenceJson),
                        rule.RuleId,
                        dependency.Key.Value,
                        finding.Line > 0 ? finding.Line : null,
                        finding.EvidenceJson,
                        finding.ExistingCode);
                    findings.TryAdd(row.FindingKey, row);
                }
            }
        }

        return findings.Values
            .OrderBy(row => row.DependencyKey, StringComparer.Ordinal)
            .ThenBy(row => row.RuleId, StringComparer.Ordinal)
            .ThenBy(row => row.Line ?? 0)
            .ThenBy(row => row.FindingKey, StringComparer.Ordinal)
            .ToList();
    }
}
