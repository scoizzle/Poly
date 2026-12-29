using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Publishes <see cref="NavigationPlanMetadata"/>: for every non-cross-domain navigation, whether
/// authored domain logic (actions, policies, guards, stage hooks, subscriptions and entity-reference
/// parameter reads) uses that navigation. Generated handler includes, read DTO projections, EF
/// configuration and create/attach plumbing do not count.
/// </summary>
internal sealed class NavigationReadAnalyzer : INodeAnalyzer {
    public const string Id = "DomainNavigationReadAnalyzer";

    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        if (node is not Domain domain)
            return;
        var lookup = context.GetTypeLookup(domain);
        var entities = lookup is null
            ? domain.Types.OfType<Entity>().ToList()
            : lookup.Entities.ToList();
        var byName = entities.ToDictionary(e => e.Name, StringComparer.Ordinal);
        var reads = new HashSet<(string Entity, string Navigation)>();
        foreach (var entity in entities)
            ScanEntity(entity, byName, reads);

        var entries = new List<NavigationPlanEntry>();
        foreach (var entity in entities) {
            foreach (var rel in entity.Navigations) {
                if (DirectRelationshipFacts.IsCrossDomain(domain, rel))
                    continue;
                entries.Add(new NavigationPlanEntry(
                    Name: rel.Name,
                    SourceEntityName: rel.Source.TypeName,
                    TargetEntityName: rel.Target.TypeName,
                    Cardinality: rel.Cardinality,
                    Used: reads.Contains((entity.Name, rel.Name))));
            }
        }
        context.SetModuleMetadata(new NavigationPlanMetadata(entries));
    }

    private static void ScanEntity(Entity entity, IReadOnlyDictionary<string, Entity> entities,
        HashSet<(string Entity, string Navigation)> reads) {
        foreach (var action in entity.Actions)
            ScanAction(entity, action, entities, reads);
        foreach (var policy in entity.Policies)
            ScanPolicy(entity, policy, entities, reads, new HashSet<(string Entity, string Policy)>());
        foreach (var subscription in entity.Subscriptions)
            ScanSubscription(entity, subscription, entities, reads);
        foreach (var stage in entity.Stages) {
            foreach (var action in stage.Actions)
                ScanAction(entity, action, entities, reads);
            foreach (var policy in stage.Policies)
                ScanPolicy(entity, policy, entities, reads, new HashSet<(string Entity, string Policy)>());
            foreach (var effect in stage.OnEntryEffects)
                ScanEffect(entity, effect, entities, reads, new Dictionary<string, string>(StringComparer.Ordinal));
            foreach (var effect in stage.OnExitEffects)
                ScanEffect(entity, effect, entities, reads, new Dictionary<string, string>(StringComparer.Ordinal));
            foreach (var subscription in stage.Subscriptions)
                ScanSubscription(entity, subscription, entities, reads);
        }
    }

    private static void ScanAction(Entity entity, Action action, IReadOnlyDictionary<string, Entity> entities,
        HashSet<(string Entity, string Navigation)> reads) {
        var binders = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in action.Parameters) {
            if (entities.ContainsKey(parameter.Type.TypeName))
                binders[parameter.Name] = parameter.Type.TypeName;
        }
        foreach (var policy in action.Policies)
            ScanPolicy(entity, policy, entities, reads, new HashSet<(string Entity, string Policy)>(), binders);
        foreach (var effect in action.Effects)
            ScanEffect(entity, effect, entities, reads, binders);
    }

    private static void ScanSubscription(Entity entity, StageSubscription subscription,
        IReadOnlyDictionary<string, Entity> entities, HashSet<(string Entity, string Navigation)> reads) {
        reads.Add((entity.Name, subscription.RelationshipName));
        var binders = new Dictionary<string, string>(StringComparer.Ordinal);
        if (subscription.PeerBinding is { Length: > 0 } peerBinding
            && entity.Navigations.FirstOrDefault(nav =>
                string.Equals(nav.Name, subscription.RelationshipName, StringComparison.Ordinal)) is { } relationship) {
            binders[peerBinding] = relationship.Target.TypeName;
        }
        foreach (var effect in subscription.Effects)
            ScanEffect(entity, effect, entities, reads, binders);
    }

    private static void ScanPolicy(Entity scope, Policy policy, IReadOnlyDictionary<string, Entity> entities,
        HashSet<(string Entity, string Navigation)> reads, HashSet<(string Entity, string Policy)> visited,
        IReadOnlyDictionary<string, string>? binders = null) {
        if (!visited.Add((scope.Name, policy.Name)))
            return;
        ScanExpression(scope, policy.Expression, entities, reads, visited,
            binders ?? new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private static void ScanExpression(Entity scope, DomainExpression expression,
        IReadOnlyDictionary<string, Entity> entities, HashSet<(string Entity, string Navigation)> reads,
        HashSet<(string Entity, string Policy)> visited, IReadOnlyDictionary<string, string> binders) {
        switch (expression) {
            case PropertyAccess property: {
                    if (scope.Navigations.Any(nav => string.Equals(nav.Name, property.Name, StringComparison.Ordinal))) {
                        reads.Add((scope.Name, property.Name));
                        return;
                    }
                    if (scope.Properties.Any(prop => string.Equals(prop.Name, property.Name, StringComparison.Ordinal)))
                        return;
                    var policy = scope.Policies
                        .Concat(scope.Stages.SelectMany(stage => stage.Policies))
                        .FirstOrDefault(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                    if (policy is not null)
                        ScanPolicy(scope, policy, entities, reads, visited, binders);
                    return;
                }
            case RelationshipNavigation navigation: {
                    if (binders.TryGetValue(navigation.RelationshipName, out var boundEntityName)
                        && entities.TryGetValue(boundEntityName, out var boundEntity)) {
                        ScanExpression(boundEntity, navigation.TargetProperty, entities, reads, visited, binders);
                        return;
                    }
                    if (scope.Navigations.FirstOrDefault(nav =>
                            string.Equals(nav.Name, navigation.RelationshipName, StringComparison.Ordinal)) is { } relationship) {
                        reads.Add((scope.Name, relationship.Name));
                        if (entities.TryGetValue(relationship.Target.TypeName, out var target)) {
                            ScanExpression(target, navigation.TargetProperty, entities, reads, visited, binders);
                            return;
                        }
                    }
                    ScanExpression(scope, navigation.TargetProperty, entities, reads, visited, binders);
                    return;
                }
            case OwnedAccess owned: {
                    if (scope.Navigations.FirstOrDefault(nav =>
                            string.Equals(nav.Name, owned.OwnedName, StringComparison.Ordinal)) is { } relationship) {
                        reads.Add((scope.Name, relationship.Name));
                        if (entities.TryGetValue(relationship.Target.TypeName, out var target))
                            ScanExpression(target, owned.Inner, entities, reads, visited, binders);
                        return;
                    }
                    ScanExpression(scope, owned.Inner, entities, reads, visited, binders);
                    return;
                }
            case AnyExpr any:
                ScanQuantifier(scope, any.RelationshipName, any.Body, entities, reads, visited, binders);
                return;
            case AllExpr all:
                ScanQuantifier(scope, all.RelationshipName, all.Body, entities, reads, visited, binders);
                return;
            case NoneExpr none:
                ScanQuantifier(scope, none.RelationshipName, none.Body, entities, reads, visited, binders);
                return;
            case CountExpr count:
                ScanQuantifier(scope, count.RelationshipName, count.Body, entities, reads, visited, binders);
                return;
            case SumExpr sum:
                reads.Add((scope.Name, sum.RelationshipName));
                return;
            default:
                foreach (var child in expression.Children.OfType<DomainExpression>())
                    ScanExpression(scope, child, entities, reads, visited, binders);
                return;
        }
    }

    private static void ScanQuantifier(Entity scope, string relationshipName, DomainExpression? body,
        IReadOnlyDictionary<string, Entity> entities, HashSet<(string Entity, string Navigation)> reads,
        HashSet<(string Entity, string Policy)> visited, IReadOnlyDictionary<string, string> binders) {
        reads.Add((scope.Name, relationshipName));
        if (body is null)
            return;
        var relationship = scope.Navigations.FirstOrDefault(nav =>
            string.Equals(nav.Name, relationshipName, StringComparison.Ordinal));
        if (relationship is not null && entities.TryGetValue(relationship.Target.TypeName, out var target))
            ScanExpression(target, body, entities, reads, visited, binders);
        else
            ScanExpression(scope, body, entities, reads, visited, binders);
    }

    private static void ScanEffect(Entity scope, Effect effect,
        IReadOnlyDictionary<string, Entity> entities, HashSet<(string Entity, string Navigation)> reads,
        IReadOnlyDictionary<string, string> binders) {
        var visited = new HashSet<(string Entity, string Policy)>();
        void Expr(DomainExpression expression) =>
            ScanExpression(scope, expression, entities, reads, visited, binders);
        switch (effect) {
            case AssignEffect assign:
                Expr(assign.Target);
                Expr(assign.Value);
                break;
            case CompositeEffect composite:
                foreach (var nested in composite.Effects)
                    ScanEffect(scope, nested, entities, reads, binders);
                break;
            case ConditionalEffect conditional:
                Expr(conditional.Condition);
                foreach (var nested in conditional.ThenEffects)
                    ScanEffect(scope, nested, entities, reads, binders);
                foreach (var nested in conditional.ElseEffects ?? [])
                    ScanEffect(scope, nested, entities, reads, binders);
                break;
            case ForEachEffect forEach:
                reads.Add((scope.Name, forEach.RelationshipName));
                ScanQuantifierExpression(scope, forEach.RelationshipName, forEach.Where, entities, reads, binders);
                foreach (var nested in forEach.Body)
                    ScanEffect(scope, nested, entities, reads, binders);
                break;
            case ForEachInvokeEffect forEachInvoke:
                reads.Add((scope.Name, forEachInvoke.RelationshipName));
                foreach (var binding in forEachInvoke.ParameterBindings)
                    Expr(binding.Expression);
                break;
            case InvokeActionEffect invoke:
                if (invoke.TargetRelationship is { Length: > 0 } targetRelationship) {
                    if (binders.ContainsKey(targetRelationship))
                        reads.Add((scope.Name, targetRelationship));
                    else if (scope.Navigations.Any(nav =>
                                 string.Equals(nav.Name, targetRelationship, StringComparison.Ordinal)))
                        reads.Add((scope.Name, targetRelationship));
                }
                foreach (var binding in invoke.ParameterBindings)
                    Expr(binding.Expression);
                break;
            case CreateEntityInstance create:
                if (create.RelationshipName is { Length: > 0 } relationshipName)
                    reads.Add((scope.Name, relationshipName));
                foreach (var binding in create.Initializers)
                    Expr(binding.Expression);
                break;
            case CreateEntityInRelationshipEffect createIn:
                reads.Add((scope.Name, createIn.RelationshipName));
                foreach (var binding in createIn.Initializers)
                    Expr(binding.Expression);
                break;
            case LinkEffect link:
                reads.Add((scope.Name, link.RelationshipName));
                Expr(link.Target);
                break;
            case UnlinkEffect unlink:
                reads.Add((scope.Name, unlink.RelationshipName));
                Expr(unlink.Target);
                break;
            case StageTransitionEffect:
                break;
        }
    }

    private static void ScanQuantifierExpression(Entity scope, string relationshipName, DomainExpression? expression,
        IReadOnlyDictionary<string, Entity> entities, HashSet<(string Entity, string Navigation)> reads,
        IReadOnlyDictionary<string, string> binders) {
        if (expression is null)
            return;
        var relationship = scope.Navigations.FirstOrDefault(nav =>
            string.Equals(nav.Name, relationshipName, StringComparison.Ordinal));
        var targetScope = relationship is not null && entities.TryGetValue(relationship.Target.TypeName, out var target)
            ? target
            : scope;
        ScanExpression(targetScope, expression, entities, reads, new HashSet<(string Entity, string Policy)>(), binders);
    }
}
