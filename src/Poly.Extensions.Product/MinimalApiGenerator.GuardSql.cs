using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Extensions.Storage;
using Poly.Interpretation;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (GuardSql) — the action handler loads the row once by route key and the entity
// method is the single state/collection guard evaluator, returning the exact typed failure. Only the
// leading parameter-only guards are evaluated in C# before the query so a bad payload never loses to
// a missing row; value-payload, required entry and entity-reference key guards keep that precedence.
public sealed partial class MinimalApiGenerator {
    private sealed record ActionGuardPlan(Action Definition, IReadOnlyList<SqlGuardTerm> ClientTerms);

    private sealed record ResolvedAction(Action Definition, bool HasStageGate);

    private ResolvedAction? ResolveActionDefinition(Entity entity, BehaviorAction action) {
        // Stage copies of one action name share a stage-dispatched method whose branches carry different
        // guards; lowering one branch's predicate would not match the row's branch. Only a unique action
        // definition (entity-level or one stage copy) has one guard prefix the handler can lower.
        var variants = new List<(Action Action, string? StageName)>();
        foreach (var candidate in entity.Actions)
            variants.Add((candidate, null));
        foreach (var stage in entity.Stages)
            foreach (var candidate in stage.Actions)
                variants.Add((candidate, stage.Name));
        var named = variants
            .Where(candidate => string.Equals(candidate.Action.Name, action.Name, StringComparison.Ordinal))
            .ToList();
        if (named.Count != 1)
            return null;
        var chosen = named[0];
        if (action.StageName is not null && !string.Equals(action.StageName, chosen.StageName, StringComparison.Ordinal))
            return null;
        var stageEnum = _entityStructureLookup.TryGetValue(entity.Name, out var structure)
            ? structure.StageEnumTypeName
            : GetStorageEntity(entity).StageEnumTypeName;
        return new ResolvedAction(chosen.Action, chosen.StageName is not null && stageEnum is not null);
    }

    /// <summary>The parameter-only policy guards that run before any stored-row guard.</summary>
    private ActionGuardPlan? FindActionGuardPlan(Entity entity, BehaviorAction action) {
        if (ResolveActionDefinition(entity, action) is not { } resolved)
            return null;
        var definition = resolved.Definition;
        var guards = new List<SqlGuardTerm>();
        // A stage gate precedes every action policy; no action policy can run before the query then.
        if (resolved.HasStageGate)
            return new ActionGuardPlan(definition, guards);
        var localNames = new LocalNames();
        foreach (var policy in definition.Policies) {
            if (!IsClientOnlyGuard(entity, definition, policy.Expression))
                break;
            if (TryLowerClientGuard(entity, definition, policy.Expression, localNames) is not { } condition)
                return null;
            var (failureKind, message, elementPath, guard) = GuardFailure(definition, entity, policy);
            guards.Add(new SqlGuardTerm(condition, failureKind, message, elementPath, guard));
        }
        return new ActionGuardPlan(definition, guards);
    }

    private bool IsClientOnlyGuard(Entity entity, Action action, DomainExpression expression) =>
        IsClientOnlyExpression(entity, action, expression,
            action.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal));

    private bool IsClientOnlyExpression(Entity entity, Action action, DomainExpression expression, IReadOnlySet<string> parameters) {
        switch (expression) {
            case Literal:
            case ParameterAccess { Name: var name } when parameters.Contains(name):
                return true;
            case PropertyAccess property: {
                    if (parameters.Contains(property.Name))
                        return true;
                    if (TryGetEffectiveProperty(entity, property.Name, out _)
                        || entity.Navigations.Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal))
                        || entity.Policies.Concat(entity.Stages.SelectMany(stage => stage.Policies))
                            .Any(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal)))
                        return false;
                    return IsEnumMemberLiteral(action, property.Name);
                }
            case MemberAccess access:
                return IsClientOnlyExpression(entity, action, access.Target, parameters);
            case FunctionCall call:
                return !_domain.Functions.Any(function => string.Equals(function.Name, call.Name, StringComparison.Ordinal))
                    && call.Arguments.All(argument => IsClientOnlyExpression(entity, action, argument, parameters));
            case Poly.DomainModeling.Ontology.And and:
                return IsClientOnlyExpression(entity, action, and.Left, parameters)
                    && IsClientOnlyExpression(entity, action, and.Right, parameters);
            case Poly.DomainModeling.Ontology.Or or:
                return IsClientOnlyExpression(entity, action, or.Left, parameters)
                    && IsClientOnlyExpression(entity, action, or.Right, parameters);
            case Poly.DomainModeling.Ontology.Not not:
                return IsClientOnlyExpression(entity, action, not.Operand, parameters);
            case Comparison comparison:
                return IsClientOnlyExpression(entity, action, comparison.Left, parameters)
                    && IsClientOnlyExpression(entity, action, comparison.Right, parameters);
            default:
                return false;
        }
    }

    private bool IsEnumMemberLiteral(Action action, string memberName) {
        foreach (var parameter in action.Parameters) {
            if (!_enumLookup.TryGetValue(parameter.Type.TypeName, out var enumType))
                continue;
            if (enumType.MemberNames.Contains(memberName, StringComparer.Ordinal))
                return true;
        }
        return false;
    }

    private LoweredExpression? TryLowerClientGuard(
        Entity entity, Action action, DomainExpression expression, LocalNames names) {
        try {
            var parameters = action.Parameters.ToDictionary(
                parameter => parameter.Name,
                parameter => (Node)new Parameter(parameter.Name),
                StringComparer.Ordinal);
            var enumNames = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in GetEffectiveProperties(entity)) {
                if (_enumLookup.ContainsKey(property.Type.TypeName))
                    enumNames[property.Name] = property.Type.TypeName;
            }
            foreach (var parameter in action.Parameters) {
                if (_enumLookup.ContainsKey(parameter.Type.TypeName))
                    enumNames[parameter.Name] = parameter.Type.TypeName;
            }
            var context = new LoweringContext(
                new ThisReference(),
                _analysis,
                _domain,
                Parameters: parameters,
                ActionParameterNames: action.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal),
                EnumPropertyNames: enumNames,
                ActionName: action.Name,
                NavigationNameResolver: name => DomainTypeMapping.ToPascalCase(name),
                IsCollectionNavigation: name => IsCollectionOf(entity, name),
                PropertyTypeResolver: name => (TryGetEffectiveProperty(entity, name, out var property)
                        ? property.Type.TypeName
                        : null)
                    ?? action.Parameters
                        .FirstOrDefault(parameter => string.Equals(parameter.Name, name, StringComparison.Ordinal))?.Type.TypeName,
                SourceEntityName: entity.Name,
                Names: names);
            return new DomainExpressionLoweringPass(context).LowerExpression(expression, new ThisReference());
        }
        catch (InvalidOperationException) {
            return null;
        }
        catch (NotSupportedException) {
            return null;
        }
    }

    private bool IsValuePayloadType(string typeName) =>
        _domain.Types.OfType<ValueType>().Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal))
        || _domain.ImportedContracts.SelectMany(contract => contract.Types)
            .OfType<ValueType>()
            .Any(type => string.Equals(type.Name, typeName, StringComparison.Ordinal));

    private static (string FailureKind, string Message, string ElementPath, string Guard) GuardFailure(
        Action action, Entity entity, Policy policy) {
        var elementPath = $"{entity.Name}.{action.Name}";
        if (policy.IsInlineGuard) {
            var guardText = StructuralExpressionPrinter.PrintExpression(policy.Expression);
            return ("Policy", $"'{action.Name}' blocked by guard '{guardText}'.", elementPath, guardText);
        }
        var realName = PolicyNegation.TryGetNegated(policy.Name, out var name) ? name : policy.Name;
        return ("Policy", $"'{action.Name}' blocked by policy '{realName}'.", elementPath, realName);
    }

    private bool IsCollectionOf(Entity entity, string relationshipName) =>
        entity.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, relationshipName, StringComparison.Ordinal)) is { } relationship
        && relationship.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;

    private static Node GuardFailureReturn(Node resultType, SqlGuardTerm term) =>
        new Return(new Invoke(new Member(resultType, "Failure"),
            new Invoke(new Member(new NamedTypeReference("DomainFailure", "Poly.Runtime"), term.FailureKind),
                new Constant(term.Message),
                new Constant(term.ElementPath),
                new Constant(term.Guard))));

    private bool IsReadOnlyBehaviorAction(Entity entity, BehaviorAction action) {
        var definitions = entity.Actions
            .Concat(entity.Stages.SelectMany(stage => stage.Actions))
            .Where(candidate => string.Equals(candidate.Name, action.Name, StringComparison.Ordinal))
            .ToList();
        return definitions.Count > 0 && definitions.All(definition => IsReadOnlyEffects(definition.Effects));
    }

    private static bool IsReadOnlyEffects(IReadOnlyList<Effect> effects) => effects.All(IsReadOnlyEffect);

    private static bool IsReadOnlyEffect(Effect effect) => effect switch {
        ConditionalEffect conditional => IsReadOnlyEffects(conditional.ThenEffects)
            && IsReadOnlyEffects(conditional.ElseEffects ?? []),
        CompositeEffect composite => IsReadOnlyEffects(composite.Effects),
        ForEachEffect loop => IsReadOnlyEffects(loop.Body),
        AssignEffect => false,
        CreateEntityInstance => false,
        CreateEntityInRelationshipEffect => false,
        LinkEffect => false,
        UnlinkEffect => false,
        StageTransitionEffect => false,
        InvokeActionEffect => false,
        ForEachInvokeEffect => false,
        _ => false,
    };
}
