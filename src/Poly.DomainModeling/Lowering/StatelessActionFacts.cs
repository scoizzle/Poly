using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// The generator-side rule for a receiver-independent action: an entity-level action with an
/// empty effect list and only inline payload guards (no named policy, stage gate, automatic
/// transition, or subscription hook). Such an action lowers to a receiver-free static invoker on
/// the entity (in a workspace domain), while the normal key-addressed instance method stays
/// unchanged.
/// </summary>
public static class StatelessActionFacts {
    /// <summary>True when <paramref name="action"/> is a receiver-independent payload-validation action.</summary>
    public static bool IsStateless(Domain domain, Entity entity, Action action) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        if (action.Effects.Count != 0 || action.Result.Members.Count != 0)
            return false;
        if (!entity.Actions.Any(candidate => ReferenceEquals(candidate, action)))
            return false;
        if (entity.Stages.Any(stage => stage.Actions.Any(candidate =>
                string.Equals(candidate.Name, action.Name, StringComparison.Ordinal))))
            return false;
        if (entity.Stages.Any(stage => stage.Policies.Count > 0))
            return false;
        if (EffectHelpers.HasAutomaticTransitions(entity))
            return false;
        if (DomainModuleLowering.ActionDispatchesSubscriptionHook(domain, entity, action.Name))
            return false;
        var entityNames = domain.Types.OfType<Entity>()
            .Select(candidate => candidate.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var parameter in action.Parameters) {
            if (entityNames.Contains(parameter.Type.TypeName))
                return false;
        }
        var parameters = action.Parameters
            .Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var policy in action.Policies) {
            if (!policy.IsInlineGuard)
                return false;
            if (!IsPayloadOnly(domain, entity, policy.Expression, parameters))
                return false;
        }
        return true;
    }

    /// <summary>The receiver-free static method name lowering emits for a stateless action.</summary>
    public static string EntityMethodName(string actionName) {
        ArgumentException.ThrowIfNullOrEmpty(actionName);
        return "__Stateless" + actionName;
    }

    private static bool IsPayloadOnly(
        Domain domain, Entity entity, DomainExpression expression, IReadOnlySet<string> parameters) =>
        expression switch {
            ParameterAccess parameter => parameters.Contains(parameter.Name),
            PropertyAccess property => parameters.Contains(property.Name)
                || IsEnumMemberReference(domain, entity, property.Name),
            MemberAccess member => IsPayloadOnly(domain, entity, member.Target, parameters),
            Literal or UnresolvedDuration => true,
            FunctionCall call => call.Arguments.All(argument =>
                IsPayloadOnly(domain, entity, argument, parameters)),
            MatchExpr match => match.Arms.All(arm =>
                    IsPayloadOnly(domain, entity, arm.Condition, parameters)
                    && IsPayloadOnly(domain, entity, arm.Value, parameters))
                && IsPayloadOnly(domain, entity, match.Else, parameters),
            RelationshipNavigation or OwnedAccess or AnyExpr or AllExpr or NoneExpr or CountExpr or SumExpr => false,
            _ => expression.Children.OfType<DomainExpression>().All(child =>
                IsPayloadOnly(domain, entity, child, parameters)),
        };

    private static bool IsEnumMemberReference(Domain domain, Entity entity, string name) {
        if (DirectRelationshipFacts.TryGetProperty(domain, entity, name, null, out _)
            || entity.Policies.Any(policy => string.Equals(policy.Name, name, StringComparison.Ordinal))
            || entity.Stages.Any(stage => stage.Policies.Any(policy =>
                string.Equals(policy.Name, name, StringComparison.Ordinal)))
            || entity.Navigations.Any(navigation =>
                string.Equals(navigation.Name, name, StringComparison.Ordinal)))
            return false;
        return DomainEnums.All(domain).Any(enumType => enumType.MemberNames.Contains(name, StringComparer.Ordinal));
    }
}
