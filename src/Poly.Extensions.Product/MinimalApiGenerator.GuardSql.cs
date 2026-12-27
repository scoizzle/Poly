using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Extensions.Storage;

using Action = Poly.DomainModeling.Ontology.Action;
using SN = Poly.AbstractSyntax.Nodes;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (GuardSql) — decides collection guards in SQL so an action handler loads the
// graph it actually mutates instead of a whole guarded collection. A term is lowered only when it
// is a top-level conjunction of a collection predicate that is true on an empty collection and the
// whole term translates to one EF predicate; the handler filters the entity query by the term and
// keeps the exact Policy failure when the row exists but the predicate is false.
public sealed partial class MinimalApiGenerator {
    private sealed record SafeActionGuards(
        Action Definition,
        IReadOnlyList<SqlGuardTerm> Terms,
        IReadOnlySet<DomainExpression> IgnoredNodes,
        IReadOnlyDictionary<string, Entity> ParameterEntities,
        IReadOnlyDictionary<string, SqlValue> ParameterValues);

    private SafeActionGuards? FindSafeActionGuards(Entity entity, BehaviorAction action) {
        if (action.StageName is not null || entity.Stages.Count > 0)
            return null;
        var definitions = entity.Actions
            .Where(candidate => string.Equals(candidate.Name, action.Name, StringComparison.Ordinal))
            .ToList();
        if (definitions.Count != 1)
            return null;
        var definition = definitions[0];
        if (definition.Policies.Count == 0)
            return null;

        var parameterEntities = new Dictionary<string, Entity>(StringComparer.Ordinal);
        foreach (var parameter in definition.Parameters) {
            if (_domain.Types.OfType<Entity>().FirstOrDefault(e =>
                    string.Equals(e.Name, parameter.Type.TypeName, StringComparison.Ordinal)) is { } parameterEntity)
                parameterEntities[parameter.Name] = parameterEntity;
        }
        var parameterValues = BuildPolicyParameterValues(definition, parameterEntities);
        var requiredEntityParameters = definition.Parameters
            .Where(parameter => parameterEntities.ContainsKey(parameter.Name)
                && !parameter.Constraints.Any(static c => c is OptionalConstraint))
            .Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.Ordinal);
        var guards = new List<SqlGuardTerm>();
        var ignored = new HashSet<DomainExpression>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        var subject = new Variable("x");
        foreach (var policy in definition.Policies) {
            // Every guard in the prefix is checked in SQL so a later collection guard can never
            // mask an earlier guard's failure. A guard the SQL translator cannot promise
            // (arithmetic overflow, a composite value) ends the prefix; later guards are left to
            // the entity method, whose loaded graph keeps them.
            var predicate = TryTranslatePolicyPredicate(entity, subject, policy.Expression, parameterValues, parameterEntities,
                allowArithmetic: false);
            // A required entity parameter can be null at a direct handler call; the entity method answers
            // Required before any guard, so this guard stays with that method rather than the SQL predicate.
            if (predicate is null || ReferencesEntityParameter(predicate, requiredEntityParameters))
                break;
            var (failureKind, message, elementPath, guard) = GuardFailure(definition, entity, policy);
            var collections = RootCollectionReferences(entity, policy.Expression);
            if (collections.Count > 0 && EmptyValue(policy.Expression, entity) is bool trueOnEmpty && trueOnEmpty)
                ignored.Add(policy.Expression);
            guards.Add(new SqlGuardTerm(policy.Expression, predicate, failureKind, message, elementPath, guard, collections));
        }
        if (ignored.Count == 0)
            return null;
        return new SafeActionGuards(definition, guards, ignored, parameterEntities, parameterValues);
    }

    private static bool ReferencesEntityParameter(Node predicate, IReadOnlySet<string> parameterNames) {
        if (predicate is Variable variable && parameterNames.Contains(variable.Name))
            return true;
        foreach (var child in predicate.Children)
            if (ReferencesEntityParameter(child, parameterNames))
                return true;
        return false;
    }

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

    /// <summary>The root entity's collection navigations a term reads, including through named policies.</summary>
    private IReadOnlyList<string> RootCollectionReferences(Entity entity, DomainExpression expression) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        Walk(entity, expression);
        return [.. names];

        void Walk(Entity scope, DomainExpression current) {
            switch (current) {
                case AnyExpr any:
                    if (IsCollectionOf(scope, any.RelationshipName))
                        names.Add(any.RelationshipName);
                    if (EntityTarget(scope, any.RelationshipName) is { } anyTarget)
                        Walk(anyTarget, any.Body);
                    return;
                case NoneExpr none:
                    if (IsCollectionOf(scope, none.RelationshipName))
                        names.Add(none.RelationshipName);
                    if (EntityTarget(scope, none.RelationshipName) is { } noneTarget)
                        Walk(noneTarget, none.Body);
                    return;
                case AllExpr all:
                    if (IsCollectionOf(scope, all.RelationshipName))
                        names.Add(all.RelationshipName);
                    if (EntityTarget(scope, all.RelationshipName) is { } allTarget)
                        Walk(allTarget, all.Body);
                    return;
                case CountExpr count:
                    if (IsCollectionOf(scope, count.RelationshipName))
                        names.Add(count.RelationshipName);
                    if (count.Body is not null && EntityTarget(scope, count.RelationshipName) is { } countTarget)
                        Walk(countTarget, count.Body);
                    return;
                case SumExpr sum:
                    if (IsCollectionOf(scope, sum.RelationshipName))
                        names.Add(sum.RelationshipName);
                    return;
                case PropertyAccess property:
                    if (scope.Properties.All(p => !string.Equals(p.Name, property.Name, StringComparison.Ordinal))
                        && scope.Policies.FirstOrDefault(p => !p.IsInlineGuard
                            && string.Equals(p.Name, property.Name, StringComparison.Ordinal)) is { } policy
                        && active.Add(scope.Name + "." + policy.Name)) {
                        try {
                            Walk(scope, policy.Expression);
                        }
                        finally {
                            active.Remove(scope.Name + "." + policy.Name);
                        }
                    }
                    return;
                default:
                    foreach (var child in current.Children.OfType<DomainExpression>())
                        Walk(scope, child);
                    return;
            }
        }
    }

    private bool IsCollectionOf(Entity entity, string relationshipName) =>
        entity.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, relationshipName, StringComparison.Ordinal)) is { } relationship
        && relationship.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;

    private Entity? EntityTarget(Entity entity, string relationshipName) {
        var target = entity.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, relationshipName, StringComparison.Ordinal))?.Target.TypeName;
        return target is null
            ? null
            : _domain.Types.OfType<Entity>().FirstOrDefault(e =>
                string.Equals(e.Name, target, StringComparison.Ordinal));
    }

    /// <summary>
    /// Evaluates an expression with every collection read as an empty collection. A guard term whose value is
    /// then true cannot be falsified by skipping the collection load: SQL passes only when the loaded-empty body
    /// also satisfies it. Unknown scalar parts stay unknown and refuse the term.
    /// </summary>
    private object? EmptyValue(DomainExpression expression, Entity entity) {
        switch (expression) {
            case Poly.DomainModeling.Ontology.And and: {
                    var left = EmptyValue(and.Left, entity);
                    if (left is bool leftBool && !leftBool)
                        return false;
                    var right = EmptyValue(and.Right, entity);
                    if (right is bool rightBool && !rightBool)
                        return false;
                    return left is bool l && l && right is bool r && r ? true : null;
                }
            case Poly.DomainModeling.Ontology.Or or: {
                    var left = EmptyValue(or.Left, entity);
                    if (left is bool leftBool && leftBool)
                        return true;
                    var right = EmptyValue(or.Right, entity);
                    if (right is bool rightBool && rightBool)
                        return true;
                    return left is bool l && !l && right is bool r && !r ? false : null;
                }
            case Poly.DomainModeling.Ontology.Not not:
                return EmptyValue(not.Operand, entity) is bool notValue ? !notValue : null;
            case AnyExpr:
                return false;
            case NoneExpr:
                return true;
            case AllExpr:
                return false;
            case CountExpr:
                return 0L;
            case SumExpr:
                return 0L;
            case Comparison comparison: {
                    var left = EmptyValue(comparison.Left, entity);
                    var right = EmptyValue(comparison.Right, entity);
                    if (left is null || right is null)
                        return null;
                    if (left is long or int && right is long or int) {
                        var l = Convert.ToInt64(left, System.Globalization.CultureInfo.InvariantCulture);
                        var r = Convert.ToInt64(right, System.Globalization.CultureInfo.InvariantCulture);
                        return comparison.Kind switch {
                            ComparisonKind.Equal => l == r,
                            ComparisonKind.NotEqual => l != r,
                            ComparisonKind.LessThan => l < r,
                            ComparisonKind.LessThanOrEqual => l <= r,
                            ComparisonKind.GreaterThan => l > r,
                            ComparisonKind.GreaterThanOrEqual => l >= r,
                            _ => null,
                        };
                    }
                    if (left is bool lb && right is bool rb && comparison.Kind is ComparisonKind.Equal or ComparisonKind.NotEqual)
                        return comparison.Kind == ComparisonKind.Equal ? lb == rb : lb != rb;
                    return null;
                }
            case Literal literal:
                return literal.Value switch {
                    bool b => b,
                    long l => l,
                    int i => (long)i,
                    _ => null,
                };
            case PropertyAccess property: {
                    if (entity.Properties.Any(p => string.Equals(p.Name, property.Name, StringComparison.Ordinal)))
                        return null;
                    if (entity.Policies.Concat(entity.Stages.SelectMany(stage => stage.Policies))
                        .FirstOrDefault(p => !p.IsInlineGuard
                            && string.Equals(p.Name, property.Name, StringComparison.Ordinal)) is { } policy)
                        return EmptyValue(policy.Expression, entity);
                    return null;
                }
            case Exists exists when exists.Target is PropertyAccess existsProperty:
                return IsCollectionOf(entity, existsProperty.Name) ? false : null;
            case NotExists notExists when notExists.Target is PropertyAccess missingProperty:
                return IsCollectionOf(entity, missingProperty.Name) ? true : null;
            default:
                return null;
        }
    }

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
