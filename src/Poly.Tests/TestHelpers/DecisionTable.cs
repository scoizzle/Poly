using System.Reflection;

using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.Extensions.CSharp;
using Poly.Extensions.Dsl;
using Poly.Extensions.Http;
using Poly.Extensions.Product;
using Poly.Extensions.Storage.Sqlite;

using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Tests.TestHelpers;

/// <summary>One generated decision-table row: setup plus the operation it observes on both sides.</summary>
public sealed record DecisionTableRow(
    string Entity, string Row, string Kind, string Scenario, Action<ParitySide> Steps);

/// <summary>A row's outcomes from the simulator and the printed module, compared independently of other rows.</summary>
public sealed record DecisionTableResult(
    DecisionTableRow Row, IReadOnlyList<ParityOutcome> Simulate, IReadOnlyList<ParityOutcome> Printed);

/// <summary>
/// A decision-table row that is recorded as excluded rather than skipped: the entity or action
/// it names still has to exist in the domain, and the reason has to explain why no row is run.
/// </summary>
public sealed record DecisionTableExclusion(string Domain, string Entity, string Action, string Reason);

/// <summary>
/// One domain prepared for the decision table: a domain lowered on the full authoring catalog
/// (including HTTP and storage) and its printed C# loaded once. Rows run against the existing
/// <see cref="SimulateSide"/> and <see cref="PrintedSide"/> parity sides.
/// </summary>
public sealed class DecisionTableScenario {
    static readonly LibraryCatalog Catalog = TestCatalogs.Core
        .With(new SqliteLibrary())
        .With(new HttpLibrary());
    static readonly string[] Seed = [.. ProductCatalog.AuthoringSeed, "sqlite"];

    readonly Assembly _assembly;

    public Domain Domain { get; }
    public AnalysisResult Analysis { get; }

    DecisionTableScenario(Domain domain, AnalysisResult analysis, Assembly assembly) {
        Domain = domain;
        Analysis = analysis;
        _assembly = assembly;
    }

    public static DecisionTableScenario Load(string poly) {
        ArgumentNullException.ThrowIfNull(poly);
        var session = DomainSession.ForSource(DslFrontEnd.Instance, poly, Seed, Catalog);
        var changes = new PolyDslParser(poly, session).Parse();
        var outcome = new DomainEvolution(TestCatalogs.Core, new Domain("_", []))
            .ApplyAndAnalyze(changes, session: session);
        if (!outcome.Succeeded)
            throw new InvalidOperationException(string.Join("; ", outcome.Analysis.Diagnostics
                .Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
                .Select(d => d.Message)));
        var domain = outcome.Root!;
        var module = session.Lower(domain, outcome.Analysis.RequireClean());
        var cs = new CSharpGenerator().Generate(module);
        var assembly = PrintedModule.CompileForTest(cs);
        return new(domain, outcome.Analysis, assembly);
    }

    /// <summary>One pair of parity sides for a sequential run; rows share the sides as they always have.</summary>
    public sealed class RowSession : IDisposable {
        readonly SimulateSide _simulate;
        readonly PrintedSide _printed;
        readonly VmTraceCapture? _capture;

        internal RowSession(Domain domain, Assembly assembly, bool traced) {
            _simulate = new SimulateSide(domain);
            _printed = new PrintedSide(domain, assembly);
            if (traced)
                _capture = VmTraceCapture.Start();
        }

        public bool SawVmRun => _capture?.All.Any(static activity => activity.Name == "vm.run") ?? false;

        public DecisionTableResult Run(DecisionTableRow row) {
            ArgumentNullException.ThrowIfNull(row);
            try {
                return new(row, RunIsolated(_simulate, row.Steps), RunIsolated(_printed, row.Steps));
            }
            catch (Exception ex) {
                throw new InvalidOperationException($"Row '{row.Scenario}' threw: {ex.Message}", ex);
            }
        }

        public void Dispose() => _capture?.Dispose();
    }

    public RowSession OpenSession(bool traced = false) => new(Domain, _assembly, traced);

    /// <summary>Runs every row on one pair of parity sides and returns each row's own outcome slice.</summary>
    public IReadOnlyList<DecisionTableResult> RunRows(IReadOnlyList<DecisionTableRow> rows) {
        ArgumentNullException.ThrowIfNull(rows);
        using var session = OpenSession();
        return [.. rows.Select(session.Run)];
    }

    /// <summary>Runs one row on its own fresh sides.</summary>
    public DecisionTableResult RunRow(DecisionTableRow row) {
        ArgumentNullException.ThrowIfNull(row);
        using var session = OpenSession();
        return session.Run(row);
    }

    /// <summary>Runs one row under a VM trace capture and requires the trace to observe a <c>vm.run</c>.</summary>
    public DecisionTableResult RunRowTraced(DecisionTableRow row) {
        using var session = OpenSession(traced: true);
        var result = session.Run(row);
        if (!session.SawVmRun)
            throw new InvalidOperationException($"decision-table row '{row.Scenario}' produced no vm.run activity.");
        return result;
    }

    static IReadOnlyList<ParityOutcome> RunIsolated(ParitySide side, Action<ParitySide> steps) {
        var before = side.Outcomes.Count;
        try {
            steps(side);
            var count = side.Outcomes.Count - before;
            var outcomes = side.Outcomes.GetRange(before, count);
            side.Outcomes.RemoveRange(before, count);
            return outcomes;
        }
        catch {
            if (side.Outcomes.Count > before)
                side.Outcomes.RemoveRange(before, side.Outcomes.Count - before);
            throw;
        }
    }
}

/// <summary>
/// Generic generator of the decision-table rows for a domain: a neutral Create per entity, one
/// violating row per declared constraint of every closed <see cref="Constraint"/> kind on a
/// Create input, one violating Invoke per action-parameter envelope constraint, an unknown enum
/// value per enum property, and one neutral Invoke per action. Rows come from ontology and
/// analysis facts only; policies, subscriptions and OnEntry/OnExit effects get no rows of their
/// own. The generator synthesises plain host data and never predicts outcomes; a value it cannot
/// synthesise throws rather than silently dropping a row, and
/// <see cref="DecisionTableExclusions.All"/> removes rows explicitly recorded as excluded.
/// </summary>
public static class DecisionTable {
    public static IReadOnlyList<DecisionTableRow> Rows(
        string domainName, Domain domain, AnalysisResult analysis) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainName);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        var facts = new DecisionTableFacts(domain);
        var excluded = DecisionTableExclusions.All
            .Where(entry => string.Equals(entry.Domain, domainName, StringComparison.Ordinal))
            .ToList();
        bool IsExcluded(string entityName, string action) => excluded.Any(entry =>
            string.Equals(entry.Entity, entityName, StringComparison.Ordinal)
            && string.Equals(entry.Action, action, StringComparison.Ordinal));
        var rows = new List<DecisionTableRow>();
        foreach (var entity in domain.Types.OfType<Entity>()) {
            var used = new HashSet<string>(StringComparer.Ordinal);
            void Add(string row, string kind, Action<ParitySide> steps) {
                var key = row;
                var suffix = 2;
                while (!used.Add(key))
                    key = $"{row}#{suffix++}";
                rows.Add(new DecisionTableRow(entity.Name, key, kind,
                    $"decision-table/{domainName}/{entity.Name}/{key}", steps));
            }
            int NextSeed() => rows.Count * 11 + 1;

            if (!IsExcluded(entity.Name, "")) {
                var createSeed = NextSeed();
                Add("create", "create",
                    side => new CreationRun(side, facts, createSeed).CreateEntity(entity.Name));
            }

            foreach (var property in entity.Properties) {
                var name = property.Name;
                var input = DecisionTableConstraintPlans.ForProperty(entity, property, facts);
                var constraints = property.Constraints;
                if (input.IsCreateRequired && !constraints.Any(c => c is RequiredConstraint))
                    constraints = [.. constraints, new RequiredConstraint()];
                foreach (var constraint in constraints) {
                    var plan = DecisionTableConstraintPlans.For(constraint);
                    var outcome = plan.Plan(constraint, input);
                    foreach (var spec in outcome.Rows ?? []) {
                        var seed = NextSeed();
                        var value = spec.Value(facts, seed);
                        var key = $"constraint:{name}:{spec.KeySuffix}";
                        switch (spec.Operation) {
                            case ConstraintRowOperation.CreateWithValue:
                                Add(key, "constraint", CreateWith(facts, entity, name, value, seed));
                                break;
                            case ConstraintRowOperation.CreateUniquePair:
                                Add(key, "constraint", side => {
                                    var run = new CreationRun(side, facts, seed);
                                    run.CreateEntity(entity.Name, new Dictionary<string, object?> { [name] = value });
                                    run.CreateEntity(entity.Name, new Dictionary<string, object?> { [name] = value });
                                });
                                break;
                            case ConstraintRowOperation.InvokeWithValue:
                                throw new InvalidOperationException(
                                    $"Decision table property constraint plan '{plan.Kind}' on "
                                    + $"'{entity.Name}.{property.Name}' requested an Invoke row.");
                        }
                    }
                }
                if (input.IsEntryAssigned)
                    continue;
                if (facts.Enums.TryGetValue(property.Type.TypeName, out var enumType)) {
                    var value = DecisionTableFacts.UnknownEnumMember(enumType);
                    var seed = NextSeed();
                    Add($"constraint:{name}:enum-unknown", "constraint", CreateWith(facts, entity, name, value, seed));
                }
            }

            foreach (var action in ActionsOf(entity)) {
                if (IsExcluded(entity.Name, action.Name))
                    continue;
                var seed = NextSeed();
                Add($"action:{action.Name}", "action", side => {
                    var run = new CreationRun(side, facts, seed);
                    var subject = run.CreateEntity(entity.Name)
                        ?? throw new InvalidOperationException(
                            $"Decision table neutral create of '{entity.Name}' failed before action '{action.Name}'.");
                    var args = run.ActionArgs(action);
                    side.Use(subject);
                    side.Invoke(action.Name, [.. args]);
                });
                foreach (var parameter in action.Parameters) {
                    var envelope = analysis.GetActionParameterEnvelope(action, parameter.Name)
                        ?? throw new InvalidOperationException(
                            $"Decision table analysis published no parameter envelope for "
                            + $"'{entity.Name}.{action.Name}({parameter.Name})'.");
                    var input = DecisionTableConstraintPlans.ForParameter(
                        entity.Name, action.Name, parameter, envelope);
                    foreach (var constraint in envelope) {
                        var plan = DecisionTableConstraintPlans.For(constraint);
                        var outcome = plan.Plan(constraint, input);
                        foreach (var spec in outcome.Rows ?? []) {
                            if (spec.Operation != ConstraintRowOperation.InvokeWithValue)
                                throw new InvalidOperationException(
                                    $"Decision table envelope constraint plan '{plan.Kind}' on "
                                    + $"'{entity.Name}.{action.Name}({parameter.Name})' requested a non-Invoke row.");
                            var rowSeed = NextSeed();
                            var value = spec.Value(facts, rowSeed);
                            var key = $"action:{action.Name}:param:{parameter.Name}:{spec.KeySuffix}";
                            Add(key, "constraint", side => {
                                var run = new CreationRun(side, facts, rowSeed);
                                var subject = run.CreateEntity(entity.Name)
                                    ?? throw new InvalidOperationException(
                                        $"Decision table neutral create of '{entity.Name}' failed before envelope "
                                        + $"row for action '{action.Name}'.");
                                var args = run.ActionArgs(action).ToList();
                                for (var i = 0; i < args.Count; i++)
                                    if (string.Equals(args[i].Name, parameter.Name, StringComparison.Ordinal))
                                        args[i] = (parameter.Name, value);
                                side.Use(subject);
                                side.Invoke(action.Name, [.. args]);
                            });
                        }
                    }
                }
            }
        }
        return rows;
    }

    /// <summary>Every distinct action name an entity declares at entity or stage level, in declaration order.</summary>
    public static IReadOnlyList<string> ActionNames(Entity entity) {
        ArgumentNullException.ThrowIfNull(entity);
        return [.. ActionsOf(entity).Select(a => a.Name)];
    }

    static Action<ParitySide> CreateWith(
        DecisionTableFacts facts, Entity entity, string property, object? value, int seed) =>
        side => new CreationRun(side, facts, seed).CreateEntity(
            entity.Name, new Dictionary<string, object?> { [property] = value });

    /// <summary>
    /// The divergence messages for one row: the typed outcome differences that are neither empty
    /// nor covered exactly by a <see cref="KnownDomainDivergences"/> entry. Empty when the sides agree.
    /// </summary>
    public static IReadOnlyList<string> DivergenceProblems(DecisionTableResult result) {
        ArgumentNullException.ThrowIfNull(result);
        var differences = TypedDifferences(result.Simulate, result.Printed);
        if (differences.Count == 0)
            return [];
        var listed = KnownDomainDivergences.All
            .Where(entry => string.Equals(entry.Scenario, result.Row.Scenario, StringComparison.Ordinal)
                && entry.Sides.SequenceEqual(["simulate", "printed"], StringComparer.Ordinal))
            .ToList();
        if (listed.Count == 0)
            return [$"{result.Row.Scenario}: unlisted divergence: {Describe(result.Simulate, result.Printed, differences)}"];
        var expected = listed[0].ExpectedDifference.Where(difference => IsCompared(difference.Field)).ToList();
        return [.. ParityDifferenceSet.Compare(expected, differences)
            .Select(drift => $"{result.Row.Scenario}: {drift.Kind}: {drift.Detail}")];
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

    static IReadOnlyList<Poly.DomainModeling.Ontology.Action> ActionsOf(Entity entity) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<Poly.DomainModeling.Ontology.Action>();
        foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(s => s.Actions))) {
            if (seen.Add(action.Name))
                list.Add(action);
        }
        return list;
    }

    sealed class CreationRun(ParitySide side, DecisionTableFacts facts, int baseSalt) {
        int _nextSalt = baseSalt;

        public object? CreateEntity(string entityName, IReadOnlyDictionary<string, object?>? overrides = null) {
            var entity = facts.Domain.Types.OfType<Entity>()
                .FirstOrDefault(e => string.Equals(e.Name, entityName, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"Decision table has no entity '{entityName}'.");
            var salt = _nextSalt++;
            var values = new List<(string Name, object? Value)>();
            foreach (var property in entity.Properties) {
                if (overrides is not null && overrides.TryGetValue(property.Name, out var forced)) {
                    values.Add((property.Name, forced));
                    continue;
                }
                if (!DecisionTableFacts.IsCreateRequired(entity, property))
                    continue;
                values.Add((property.Name, DecisionTableFacts.Neutral(property, facts, salt)));
            }
            foreach (var navigation in entity.Navigations.Where(n => n.IsRequiredToOne())) {
                var target = CreateEntity(navigation.Target.TypeName)
                    ?? throw new InvalidOperationException(
                        $"Decision table neutral create of '{navigation.Target.TypeName}' (required by "
                        + $"'{entity.Name}.{navigation.Name}') failed.");
                values.Add((navigation.Name, target));
            }
            return side.Create(entity.Name, [.. values]);
        }

        public IReadOnlyList<(string Name, object? Value)> ActionArgs(
            Poly.DomainModeling.Ontology.Action action) {
            var args = new List<(string Name, object? Value)>();
            foreach (var parameter in action.Parameters) {
                var typeName = parameter.Type.TypeName;
                object? value;
                var salt = _nextSalt++;
                if (facts.Domain.Types.OfType<Entity>().Any(e => string.Equals(e.Name, typeName, StringComparison.Ordinal))) {
                    value = CreateEntity(typeName)
                        ?? throw new InvalidOperationException(
                            $"Decision table neutral create of parameter type '{typeName}' for action "
                            + $"'{action.Name}' failed.");
                }
                else if (facts.Enums.TryGetValue(typeName, out var enumType)) {
                    value = enumType.MemberNames.Count > 0 ? enumType.MemberNames[0] : null;
                }
                else if (facts.ValueTypes.TryGetValue(typeName, out var valueType)) {
                    value = DecisionTableFacts.ValueObject(valueType, facts, salt);
                }
                else {
                    value = DecisionTableFacts.Neutral(parameter, facts, salt);
                }
                args.Add((parameter.Name, value));
            }
            return args;
        }
    }
}
