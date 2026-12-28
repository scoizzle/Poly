using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (AggregateFacts) — an action whose guards and post-checks read only read-only aggregates
// (count / any / none / all / sum) of its child collections lowers an internal facts method that takes those
// aggregates as arguments. The handler projects them as scalar subqueries next to the tracked root in the one
// route-key query and calls the facts method, so no child row is loaded or tracked for them.
public sealed partial class MinimalApiGenerator {
    private sealed record HandlerFact(string ParameterName, string PropertyName, Node TypeReference, Node Sql, string Navigation);

    private sealed record HandlerFactPlan(
        MethodDefinitionNode FactsMethod,
        IReadOnlyList<HandlerFact> Facts,
        IReadOnlySet<DomainExpression> Decided,
        IReadOnlyList<NormalizedDateTimeParameter> NormalizedDateTimes);

    private readonly List<TypeDefinitionNode> _actionLoadRecords = [];
    private readonly HashSet<string> _actionLoadRecordNames = new(StringComparer.Ordinal);

    /// <summary>
    /// The facts the lowered facts method takes, each translated to an EF scalar subquery over the root row
    /// <c>x</c>. Null when the action has no facts method or any fact cannot be promised to agree with the
    /// in-memory aggregate; the handler then loads what the action reads and calls the action itself.
    /// </summary>
    private HandlerFactPlan? PlanHandlerFacts(Entity entity, BehaviorAction action, IEnumerable<string> reservedNames) {
        if (ModuleMethod(entity, ActionAggregateFacts.MethodName(action.Name)) is not { } factsMethod)
            return null;
        if (ResolveActionDefinition(entity, action) is not { } resolved)
            return null;
        var definition = resolved.Definition;
        var candidates = ActionAggregateFacts.Candidates(_domain, entity, definition, _analysis)
            .ToDictionary(fact => fact.ParameterName, StringComparer.Ordinal);
        var parameterEntities = ParameterEntitiesOf(definition);
        var usedNames = GuardLocalNames(definition, reservedNames);
        var normalized = new List<NormalizedDateTimeParameter>();
        var parameterValues = BuildPolicyParameterValues(definition, parameterEntities, usedNames, normalized);
        var subject = new Variable("x");
        var facts = new List<HandlerFact>();
        var decided = new HashSet<DomainExpression>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        foreach (var parameter in factsMethod.Parameters ?? []) {
            if (!candidates.TryGetValue(parameter.Name, out var fact))
                continue;
            if (parameter.TypeReference is null
                || TryTranslateGuardValue(entity, subject, fact.Expression, parameterValues, parameterEntities) is not { } value
                || value.Nullable
                || value.Kind != (fact.Kind is ActionAggregateFactKind.Count or ActionAggregateFactKind.Sum
                    ? SqlValueKind.Integer
                    : SqlValueKind.Boolean))
                return null;
            facts.Add(new HandlerFact(parameter.Name, DomainTypeMapping.ToPascalCase(parameter.Name),
                parameter.TypeReference, value.Node, DomainTypeMapping.ToPascalCase(fact.RelationshipName)));
            decided.UnionWith(fact.Occurrences);
        }
        if (facts.Count == 0)
            return null;
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fact in facts)
            CollectReferencedVariables(fact.Sql, referenced);
        return new HandlerFactPlan(factsMethod, facts, decided,
            [.. normalized.Where(local => referenced.Contains(local.LocalName))]);
    }

    private Dictionary<string, Entity> ParameterEntitiesOf(Action definition) {
        var parameterEntities = new Dictionary<string, Entity>(StringComparer.Ordinal);
        foreach (var parameter in definition.Parameters) {
            if (_domain.Types.OfType<Entity>().FirstOrDefault(e =>
                    string.Equals(e.Name, parameter.Type.TypeName, StringComparison.Ordinal)) is { } parameterEntity)
                parameterEntities[parameter.Name] = parameterEntity;
        }
        return parameterEntities;
    }

    /// <summary>The names a guard query's normalized locals avoid: every one derives the same local for a parameter.</summary>
    private static HashSet<string> GuardLocalNames(Action definition, IEnumerable<string>? reservedNames) =>
        definition.Parameters.Select(parameter => parameter.Name)
            .Append("x")
            .Append("ct")
            .Append("entity")
            .Append("result")
            .Append("failure")
            .Concat(reservedNames ?? [])
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// <c>query.Where(x => key).Select(x => new Load(x, facts...)).SingleOrDefaultAsync(ct)</c>: one SELECT returning
    /// the root (tracked unless the query says otherwise) with each fact as a scalar subquery.
    /// </summary>
    private Node BuildFactProjectionLoad(Node query, Node routePredicate, string recordName, HandlerFactPlan plan) {
        Node[] arguments = [new Variable("x"), .. plan.Facts.Select(fact => fact.Sql)];
        var filtered = new Invoke(new Member(query, "Where"), new Lambda([new Parameter("x")], routePredicate));
        var projected = new Invoke(new Member(filtered, "Select"),
            new Lambda([new Parameter("x")], new New(new NamedTypeReference(recordName), arguments)));
        return ConfiguredAwait(new Invoke(new Member(projected, "SingleOrDefaultAsync"), new Variable("ct")));
    }

    /// <summary>The handler's nested positional record for one action's projection.</summary>
    private string AddActionLoadRecord(Entity entity, BehaviorAction action, HandlerFactPlan plan) {
        var stem = DomainTypeMapping.ToPascalCase(action.Name) + "Load";
        var name = stem;
        for (var suffix = 2; !IsFreeLoadRecordName(name); suffix++)
            name = stem + suffix;
        _actionLoadRecordNames.Add(name);
        var parameters = new List<Parameter> { new("Entity", new NamedTypeReference(entity.Name)) };
        foreach (var fact in plan.Facts)
            parameters.Add(new Parameter(fact.PropertyName, fact.TypeReference));
        _actionLoadRecords.Add(new TypeDefinitionNode(
            name,
            PrimaryConstructorParameters: parameters,
            Form: TypeDeclarationForm.Record,
            AccessModifier: Poly.Introspection.AccessModifier.Private) {
            IsSealed = true,
        });
        return name;
    }

    private bool IsFreeLoadRecordName(string name) =>
        !_actionLoadRecordNames.Contains(name)
        && !_entities.Any(e => string.Equals(e.Name, name, StringComparison.Ordinal))
        && !_enumLookup.ContainsKey(name)
        && !_domain.Types.Any(type => string.Equals(type.Name, name, StringComparison.Ordinal));

    /// <summary>The facts method's arguments: authored values by name, each fact from the projection, then the
    /// contributed dependencies the action method itself would take.</summary>
    private List<Node>? TryBuildFactsInvokeArguments(Entity entity, BehaviorAction action, HandlerFactPlan plan,
        IReadOnlyList<Parameter> actionParameters, Node loaded,
        IReadOnlyDictionary<string, ContractDependency> dependencies) {
        var authored = new Dictionary<string, Node>(StringComparer.Ordinal);
        for (var i = 0; i < action.Parameters.Count && i < actionParameters.Count; i++)
            authored[action.Parameters[i].Name] = new Variable(actionParameters[i].Name);
        var facts = plan.Facts.ToDictionary(fact => fact.ParameterName, StringComparer.Ordinal);
        var arguments = new List<Node>();
        foreach (var parameter in plan.FactsMethod.Parameters ?? []) {
            if (facts.TryGetValue(parameter.Name, out var fact)) {
                arguments.Add(new Member(loaded, fact.PropertyName));
                continue;
            }
            if (authored.TryGetValue(parameter.Name, out var argument)) {
                arguments.Add(argument);
                continue;
            }
            if (string.Equals(parameter.Name, "db", StringComparison.Ordinal)
                || IsStoragePortType(parameter.TypeReference)) {
                arguments.Add(Db);
                continue;
            }
            if (ContractInterfaceName(parameter.TypeReference) is { } interfaceName
                && IsContractInterface(interfaceName)
                && dependencies.TryGetValue(interfaceName, out var dependency)) {
                arguments.Add(new Variable(dependency.FieldName));
                continue;
            }
            RefuseUnsupportedHandlerParameter(entity, action.Name, parameter.Name);
            return null;
        }
        return arguments;
    }
}
