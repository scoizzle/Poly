using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;

using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// The decision-table agreement oracle: for every lowerable golden domain, each entity has a
/// neutral Create row and a violating Create row per declared constraint of every closed
/// <see cref="Constraint"/> kind on a Create input (range above and below, length, pattern,
/// equality, unique, required null and unknown enum member), each action is invoked on a freshly
/// created instance, and each action-parameter envelope constraint has a violating Invoke row
/// where its parameter type can represent the violation. Rows are generated from ontology and
/// analysis facts: policies, subscriptions and OnEntry/OnExit effects get no rows of their own.
/// Coverage fails closed: an input that cannot be synthesised throws instead of silently dropping
/// a row, every constraint has a planned row or a reasoned exclusion, and every entity and action
/// must have a row or a recorded exclusion in <see cref="DecisionTableExclusions"/>.
/// <para>
/// Every row runs through the existing parity sides and must agree on the typed outcome fields
/// (success, failure kind/path/guard, exception type and state). Human-readable message wording is
/// not compared: the guard's text is not a contract fact and the existing unknown-enum message
/// differs when the printed CLR enum carries a numeric value.
/// </para>
/// </summary>
public class DecisionTableAgreementTests {
    sealed record DomainTable(GoldenDomain Golden, DecisionTableScenario Scenario, IReadOnlyList<DecisionTableRow> Rows);

    static readonly Lazy<IReadOnlyList<DomainTable>> Tables = new(() =>
        [.. GoldenDomains.Lowerable.Select(golden => {
            var scenario = DecisionTableScenario.Load(golden.Poly);
            return new DomainTable(golden, scenario,
                DecisionTable.Rows(golden.Name, scenario.Domain, scenario.Analysis));
        })]);

    public static IEnumerable<string> DomainNames() => GoldenDomains.Lowerable.Select(domain => domain.Name);

    static DomainTable Table(string domainName) =>
        Tables.Value.Single(table => string.Equals(table.Golden.Name, domainName, StringComparison.Ordinal));

    internal static IReadOnlyList<DecisionTableResult> RunRows(string domainName) {
        var table = Table(domainName);
        return table.Scenario.RunRows(table.Rows);
    }

    internal static IReadOnlyList<DecisionTableResult> RunRowsTraced(string domainName) {
        var table = Table(domainName);
        using var capture = VmTraceCapture.Start();
        var results = table.Scenario.RunRows(table.Rows);
        if (!capture.All.Any(activity => activity.Name == "vm.run"))
            throw new InvalidOperationException($"decision table for '{domainName}' produced no vm.run activity.");
        return results;
    }

    [Test]
    [MethodDataSource(nameof(DomainNames))]
    public async Task DecisionTable_RowsAgreeBetweenSimulationAndPrintedModule(string domainName) {
        var problems = new List<string>();
        foreach (var result in RunRows(domainName))
            problems.AddRange(DecisionTable.DivergenceProblems(result));
        await Assert.That(string.Join("\n", problems)).IsEmpty()
            .Because($"decision table for '{domainName}' diverged:\n"
                + string.Join("\n", problems));
    }

    [Test]
    [MethodDataSource(nameof(DomainNames))]
    public async Task DecisionTable_RowsAgreeBetweenSimulationAndPrintedModule_WithTraceListener(string domainName) {
        var problems = new List<string>();
        foreach (var result in RunRowsTraced(domainName))
            problems.AddRange(DecisionTable.DivergenceProblems(result));
        await Assert.That(string.Join("\n", problems)).IsEmpty()
            .Because($"decision table with trace listener for '{domainName}' diverged:\n"
                + string.Join("\n", problems));
    }

    [Test]
    public async Task Coverage_EveryEntityAndAction_HasARowOrStatedExclusion() {
        var problems = new List<string>();
        var tables = Tables.Value;
        var domains = tables.ToDictionary(table => table.Golden.Name, StringComparer.Ordinal);
        var exclusions = DecisionTableExclusions.All;

        foreach (var exclusion in exclusions) {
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
        foreach (var duplicate in exclusions.GroupBy(e => (e.Domain, e.Entity, e.Action)).Where(group => group.Count() > 1))
            problems.Add($"{duplicate.Key.Domain}/{duplicate.Key.Entity}: exclusion '{duplicate.Key.Action}' is listed {duplicate.Count()} times.");

        foreach (var table in tables) {
            var domainName = table.Golden.Name;
            foreach (var entity in table.Scenario.Domain.Types.OfType<Entity>()) {
                var entityName = entity.Name;
                var hasCreate = table.Rows.Any(row => row.Entity == entityName && row.Kind == "create");
                var createExcluded = exclusions.Any(e =>
                    e.Domain == domainName && e.Entity == entityName && string.IsNullOrWhiteSpace(e.Action));
                if (!hasCreate && !createExcluded)
                    problems.Add($"{domainName}: entity '{entityName}' has no create row or exclusion.");
                foreach (var actionName in DecisionTable.ActionNames(entity)) {
                    var hasAction = table.Rows.Any(row =>
                        row.Entity == entityName && row.Kind == "action" && row.Row == $"action:{actionName}");
                    var actionExcluded = exclusions.Any(e =>
                        e.Domain == domainName && e.Entity == entityName && e.Action == actionName);
                    if (!hasAction && !actionExcluded)
                        problems.Add($"{domainName}: entity '{entityName}' action '{actionName}' has no row or exclusion.");
                }
            }
        }

        await Assert.That(string.Join("\n", problems)).IsEmpty()
            .Because("coverage:\n" + string.Join("\n", problems));
    }

    [Test]
    public async Task Coverage_ConstraintPlan_CoversEveryClosedConstraintKindWithRowsOrReasonedExclusion() {
        var problems = new List<string>();
        var concrete = typeof(Constraint).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && typeof(Constraint).IsAssignableFrom(type))
            .ToHashSet();
        var plans = DecisionTableConstraintPlans.All;
        foreach (var duplicate in plans.GroupBy(plan => plan.ConstraintType).Where(group => group.Count() > 1))
            problems.Add($"constraint plan '{duplicate.Key.Name}' is listed {duplicate.Count()} times.");
        foreach (var type in concrete) {
            if (!plans.Any(plan => plan.ConstraintType == type))
                problems.Add($"constraint plan has no entry for closed constraint '{type.Name}'.");
        }
        foreach (var plan in plans) {
            if (!concrete.Contains(plan.ConstraintType)) {
                problems.Add($"constraint plan '{plan.Kind}' names non-concrete type '{plan.ConstraintType.Name}'.");
                continue;
            }
            var constraint = plan.Sample();
            if (constraint.GetType() != plan.ConstraintType) {
                problems.Add($"constraint plan '{plan.Kind}' sample is '{constraint.GetType().Name}'.");
                continue;
            }
            var property = new ConstraintInput(
                "Entity", "Value", "Text", [constraint],
                IsEnvelope: false, IsCreateRequired: true, IsEntryAssigned: false,
                Property: new Property("Value", new DomainTypeReference("Text"), [constraint]));
            var samples = new[] {
                property,
                property with { IsCreateRequired = false, IsEntryAssigned = true },
                property with {
                    Name = "Action.Value", IsEnvelope = true, IsCreateRequired = true, IsEntryAssigned = false,
                },
                property with {
                    Name = "Action.Value", TypeName = "Number", IsEnvelope = true, IsCreateRequired = true,
                    IsEntryAssigned = false,
                },
            };
            foreach (var input in samples)
                _ = plan.Plan(constraint, input);
        }

        var unboundedLength = new LengthConstraint(0, int.MaxValue);
        var lengthOutcome = DecisionTableConstraintPlans.For(unboundedLength).Plan(
            unboundedLength,
            new ConstraintInput(
                "Entity", "Value", "Text", [unboundedLength],
                IsEnvelope: false, IsCreateRequired: true, IsEntryAssigned: false,
                Property: new Property("Value", new DomainTypeReference("Text"), [unboundedLength])));
        await Assert.That(lengthOutcome.Rows).IsNull();
        await Assert.That(lengthOutcome.ExclusionReason).IsNotNull();

        await Assert.That(string.Join("\n", problems)).IsEmpty()
            .Because("constraint plan:\n" + string.Join("\n", problems));
    }
}
