using Poly.DomainModeling.Ontology;

using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// The decision-table agreement oracle: for every lowerable golden domain, each entity has a
/// neutral Create row and a violating Create row per declared constraint (range above and below,
/// length, pattern, equality, unique, required null and unknown enum member), and each action is
/// invoked on a freshly created instance. Every row runs on <c>SimulateSide</c> and <c>PrintedSide</c>
/// and must agree on the typed outcome fields (success, failure kind/path/guard, exception type and
/// state). Human-readable message wording is not compared: the guard's text is not a contract fact
/// and the existing unknown-enum message differs when the printed CLR enum carries a numeric value.
/// </summary>
public class DecisionTableAgreementTests {
    /// <summary>
    /// Rows the decision table records as not run. An exclusion names a real entity or action and
    /// states why neutral inputs cannot be synthesised; none are needed for the current corpus.
    /// </summary>
    internal static readonly IReadOnlyList<DecisionTableExclusion> Exclusions = [];

    sealed record DomainTable(GoldenDomain Golden, DecisionTableScenario Scenario, IReadOnlyList<DecisionTableRow> Rows);

    static readonly Lazy<IReadOnlyList<DomainTable>> Tables = new(() =>
        [.. GoldenDomains.Lowerable.Select(golden => {
            var scenario = DecisionTableScenario.Load(golden.Poly);
            return new DomainTable(golden, scenario, DecisionTable.Rows(golden.Name, scenario.Domain));
        })]);

    public static IEnumerable<string> DomainNames() => GoldenDomains.Lowerable.Select(domain => domain.Name);

    static DomainTable Table(string domainName) =>
        Tables.Value.Single(table => string.Equals(table.Golden.Name, domainName, StringComparison.Ordinal));

    [Test]
    [MethodDataSource(nameof(DomainNames))]
    public async Task DecisionTable_RowsAgreeBetweenSimulationAndPrintedModule(string domainName) {
        var table = Table(domainName);
        var problems = new List<string>();
        foreach (var result in table.Scenario.RunRows(table.Rows)) {
            var differences = TypedDifferences(result.Simulate, result.Printed);
            if (differences.Count == 0)
                continue;
            var listed = KnownDomainDivergences.All
                .Where(entry => string.Equals(entry.Scenario, result.Row.Scenario, StringComparison.Ordinal)
                    && entry.Sides.SequenceEqual(["simulate", "printed"], StringComparer.Ordinal))
                .ToList();
            if (listed.Count == 0) {
                problems.Add($"{result.Row.Scenario}: unlisted divergence: {Describe(result.Simulate, result.Printed, differences)}");
                continue;
            }
            var expected = listed[0].ExpectedDifference.Where(difference => IsCompared(difference.Field)).ToList();
            var drifts = ParityDifferenceSet.Compare(expected, differences);
            foreach (var drift in drifts)
                problems.Add($"{result.Row.Scenario}: {drift.Kind}: {drift.Detail}");
        }
        await Assert.That(string.Join("\n", problems)).IsEmpty()
            .Because($"decision table for '{domainName}' ({table.Rows.Count} rows) diverged:\n"
                + string.Join("\n", problems));
    }

    [Test]
    public async Task Coverage_EveryEntityAndAction_HasARowOrStatedExclusion() {
        var problems = new List<string>();
        var tables = Tables.Value;
        var domains = tables.ToDictionary(table => table.Golden.Name, StringComparer.Ordinal);

        foreach (var exclusion in Exclusions) {
            if (!domains.TryGetValue(exclusion.Domain, out var table)) {
                problems.Add($"exclusion names unknown domain '{exclusion.Domain}'.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(exclusion.Reason) || exclusion.Reason.Length < 20)
                problems.Add($"{exclusion.Domain}: exclusion reason must state why (at least 20 characters).");
            var entity = table.Scenario.Domain.Types.OfType<Entity>()
                .FirstOrDefault(e => string.Equals(e.Name, exclusion.Entity, StringComparison.Ordinal));
            if (entity is null) {
                problems.Add($"{exclusion.Domain}: exclusion names unknown entity '{exclusion.Entity}'.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(exclusion.Action)) {
                if (table.Rows.Any(row => row.Entity == entity.Name && row.Kind == "create"))
                    problems.Add($"{exclusion.Domain}/{entity.Name}: excluded create also has a row.");
            }
            else if (!DecisionTable.ActionNames(entity).Contains(exclusion.Action, StringComparer.Ordinal)) {
                problems.Add($"{exclusion.Domain}/{entity.Name}: exclusion names unknown action '{exclusion.Action}'.");
            }
            else if (table.Rows.Any(row => row.Entity == entity.Name && row.Row == $"action:{exclusion.Action}")) {
                problems.Add($"{exclusion.Domain}/{entity.Name}.{exclusion.Action}: excluded action also has a row.");
            }
        }
        foreach (var duplicate in Exclusions.GroupBy(e => (e.Domain, e.Entity, e.Action)).Where(group => group.Count() > 1))
            problems.Add($"{duplicate.Key.Domain}/{duplicate.Key.Entity}: exclusion '{duplicate.Key.Action}' is listed {duplicate.Count()} times.");

        foreach (var table in tables) {
            var domainName = table.Golden.Name;
            foreach (var entity in table.Scenario.Domain.Types.OfType<Entity>()) {
                var entityName = entity.Name;
                var hasCreate = table.Rows.Any(row => row.Entity == entityName && row.Kind == "create");
                var createExcluded = Exclusions.Any(e =>
                    e.Domain == domainName && e.Entity == entityName && string.IsNullOrWhiteSpace(e.Action));
                if (!hasCreate && !createExcluded)
                    problems.Add($"{domainName}: entity '{entityName}' has no create row or exclusion.");
                foreach (var actionName in DecisionTable.ActionNames(entity)) {
                    var hasAction = table.Rows.Any(row =>
                        row.Entity == entityName && row.Kind == "action" && row.Row == $"action:{actionName}");
                    var actionExcluded = Exclusions.Any(e =>
                        e.Domain == domainName && e.Entity == entityName && e.Action == actionName);
                    if (!hasAction && !actionExcluded)
                        problems.Add($"{domainName}: entity '{entityName}' action '{actionName}' has no row or exclusion.");
                }
            }
        }

        await Assert.That(string.Join("\n", problems)).IsEmpty()
            .Because("coverage:\n" + string.Join("\n", problems));
    }

    static IReadOnlyList<ParityDifference> TypedDifferences(
        IReadOnlyList<ParityOutcome> simulate, IReadOnlyList<ParityOutcome> printed) =>
        [.. ParityScenario.DifferenceSet(simulate, printed).Where(difference => IsCompared(difference.Field))];

    static bool IsCompared(string field) =>
        field is "stepCount" or "success" or "exceptionType" or "failureKind" or "failurePath" or "failureGuard"
        || field.StartsWith("state:", StringComparison.Ordinal);

    static string Describe(
        IReadOnlyList<ParityOutcome> simulate, IReadOnlyList<ParityOutcome> printed,
        IReadOnlyList<ParityDifference> differences) =>
        string.Join("; ", differences.Select(difference => difference.ToString()))
        + "\n  simulate: " + string.Join(" | ", simulate.Select(outcome =>
            $"{outcome.Step}: ok={outcome.Success} kind={outcome.FailureKind} path={outcome.FailurePath} "
            + $"guard={outcome.FailureGuard} ex={outcome.ExceptionType} state={FormatState(outcome.State)}"))
        + "\n  printed: " + string.Join(" | ", printed.Select(outcome =>
            $"{outcome.Step}: ok={outcome.Success} kind={outcome.FailureKind} path={outcome.FailurePath} "
            + $"guard={outcome.FailureGuard} ex={outcome.ExceptionType} state={FormatState(outcome.State)}"));

    static string FormatState(IReadOnlyDictionary<string, string?> state) =>
        string.Join(",", state.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
}
