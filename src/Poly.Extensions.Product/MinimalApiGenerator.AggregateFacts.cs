using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Interpretation;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (AggregateFacts) — an action whose guards and post-checks read only read-only aggregates
// (count / any / none / all / sum) of its child collections lowers an internal facts method that takes those
// aggregates as arguments. The handler projects them as scalar subqueries next to the tracked root in the one
// route-key query and calls the facts method, so no child row is loaded or tracked for them.
public sealed partial class MinimalApiGenerator {
    private sealed record HandlerFact(string PropertyName, Node TypeReference, Node Sql, string Navigation);

    private sealed record HandlerFactPlan(
        MethodDefinitionNode FactsMethod,
        string FactsTypeName,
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
        if (ResolveHandlerFactsShape(entity, action, factsMethod, out var resolvedFactsTypeName) is not { } factShape)
            return null;
        var factsTypeName = resolvedFactsTypeName;
        var candidates = ActionAggregateFacts.Candidates(_domain, entity, definition, _analysis);
        var parameterEntities = ParameterEntitiesOf(definition);
        var usedNames = GuardLocalNames(definition, reservedNames);
        var normalized = new List<NormalizedDateTimeParameter>();
        var parameterValues = BuildPolicyParameterValues(definition, parameterEntities, usedNames, normalized);
        var subject = new Variable("x");
        var facts = new List<HandlerFact>();
        var decided = new HashSet<DomainExpression>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        foreach (var fact in candidates) {
            var propertyName = DomainTypeMapping.ToPascalCase(fact.ParameterName);
            if (!factShape.TryGetValue(propertyName, out var typeReference))
                continue;
            if (typeReference is null)
                return null;
            var translated = fact.Kind == ActionAggregateFactKind.ReferenceScalar
                ? TryTranslateReferenceFact(entity, subject, fact, parameterValues, parameterEntities)
                : TryTranslateGuardValue(entity, subject, fact.Expression, parameterValues, parameterEntities);
            if (translated is not { } value
                || value.Nullable
                || value.Kind != (fact.Kind is ActionAggregateFactKind.Count or ActionAggregateFactKind.Sum
                    ? SqlValueKind.Integer
                    : SqlValueKind.Boolean))
                return null;
            facts.Add(new HandlerFact(propertyName, typeReference, value.Node,
                DomainTypeMapping.ToPascalCase(fact.RelationshipName)));
            decided.UnionWith(fact.Occurrences);
        }
        if (facts.Count == 0)
            return null;
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fact in facts)
            CollectReferencedVariables(fact.Sql, referenced);
        return new HandlerFactPlan(factsMethod, factsTypeName, facts, decided,
            [.. normalized.Where(local => referenced.Contains(local.LocalName))]);
    }

    /// <summary>
    /// The facts property names and types realized by the lowered facts struct, in its constructor
    /// order. Uses the catalog's struct definition when present, else the fact references in the facts
    /// method body in plan order.
    /// </summary>
    private Dictionary<string, Node>? ResolveHandlerFactsShape(Entity entity, BehaviorAction action,
        MethodDefinitionNode factsMethod, out string factsTypeName) {
        var resolvedName = entity.Name + DomainTypeMapping.ToPascalCase(action.Name) + "Facts";
        var factsParameter = (factsMethod.Parameters ?? []).FirstOrDefault(parameter =>
            string.Equals(parameter.Name, "facts", StringComparison.Ordinal));
        if (factsParameter?.TypeReference is NamedTypeReference named)
            resolvedName = named.TypeName;
        factsTypeName = resolvedName;
        var definition = _catalog?.AllTypes().FirstOrDefault(type =>
            string.Equals(type.Name, resolvedName, StringComparison.Ordinal));
        if (definition is not null) {
            var shape = new Dictionary<string, Node>(StringComparer.Ordinal);
            foreach (var property in definition.Properties ?? [])
                shape[property.Name] = property.MemberType;
            foreach (var parameter in definition.PrimaryConstructorParameters ?? []) {
                if (parameter.TypeReference is not null)
                    shape.TryAdd(parameter.Name, parameter.TypeReference);
            }
            return shape;
        }
        if (factsParameter is null)
            return null;
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        void Walk(Node node) {
            if (node is Member { Value: Variable { Name: "facts" } } member)
                referenced.Add(member.MemberName);
            foreach (var child in node.Children) {
                if (child is not null)
                    Walk(child);
            }
        }
        if (factsMethod.Body is not null)
            Walk(factsMethod.Body);
        var fallback = new Dictionary<string, Node>(StringComparer.Ordinal);
        var entityAction = entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))
            .FirstOrDefault(candidate => string.Equals(candidate.Name, action.Name, StringComparison.Ordinal));
        if (entityAction is null)
            return fallback;
        foreach (var fact in ActionAggregateFacts.Candidates(_domain, entity, entityAction, _analysis)) {
            var propertyName = DomainTypeMapping.ToPascalCase(fact.ParameterName);
            if (!referenced.Contains(propertyName))
                continue;
            fallback[propertyName] = fact.Kind switch {
                ActionAggregateFactKind.Count when fact.Expression is CountExpr { Body: null } => TypeReference.To(typeof(int)),
                ActionAggregateFactKind.Count or ActionAggregateFactKind.Sum => TypeReference.To(typeof(long)),
                _ => TypeReference.To(typeof(bool)),
            };
        }
        return fallback;
    }

    private SqlValue? TryTranslateReferenceFact(Entity rootEntity, Node rootSubject, ActionAggregateFact fact,
        IReadOnlyDictionary<string, SqlValue> parameterValues,
        IReadOnlyDictionary<string, Entity> parameterEntities) {
        var relationship = rootEntity.Navigations.FirstOrDefault(navigation =>
            string.Equals(navigation.Name, fact.RelationshipName, StringComparison.Ordinal));
        var target = relationship is null
            ? null
            : _domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
                string.Equals(candidate.Name, relationship.Target.TypeName, StringComparison.Ordinal));
        if (target is null || fact.ReferenceMember is null)
            return null;
        var subject = new Member(rootSubject, DomainTypeMapping.ToPascalCase(fact.RelationshipName));
        DomainExpression expression;
        if (fact.ReferenceIsPolicy) {
            var policy = target.Policies.Concat(target.Stages.SelectMany(stage => stage.Policies))
                .FirstOrDefault(candidate => string.Equals(candidate.Name, fact.ReferenceMember, StringComparison.Ordinal));
            if (policy is null)
                return null;
            expression = policy.Expression;
        }
        else {
            expression = new PropertyAccess(fact.ReferenceMember);
        }
        return TryTranslateGuardValue(target, subject, expression, parameterValues, parameterEntities);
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
        var arguments = new List<Node>();
        foreach (var parameter in plan.FactsMethod.Parameters ?? []) {
            if (string.Equals(parameter.Name, "facts", StringComparison.Ordinal)
                && parameter.TypeReference is NamedTypeReference factsType
                && string.Equals(factsType.TypeName, plan.FactsTypeName, StringComparison.Ordinal)) {
                arguments.Add(new New(new NamedTypeReference(plan.FactsTypeName),
                    [.. plan.Facts.Select(fact => (Node)new Member(loaded, fact.PropertyName))]));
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
