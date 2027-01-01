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
    public IReadOnlyList<Type> Requires => [typeof(DomainCatalogMetadata)];
    public IReadOnlyList<Type> Produces => [typeof(NavigationPlanMetadata)];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is not Domain domain)
            return;
        var lookup = context.GetTypeLookup(domain);
        var allEntities = lookup is null
            ? domain.Types.OfType<Entity>().ToList()
            : lookup.Entities.ToList();
        // Structural analysis reports duplicate entity names; this read pass keeps one per name
        // so it never throws over the diagnostic another analyzer owns.
        var entities = allEntities
            .GroupBy(entity => entity.Name, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
        var byName = entities.ToDictionary(e => e.Name, StringComparer.Ordinal);
        var reads = new HashSet<(string Entity, string Navigation)>();
        var writes = new HashSet<(string Entity, string Navigation)>();
        foreach (var entity in entities)
            ScanEntity(entity, byName, reads, writes);

        var raw = new List<(Entity Entity, Relationship Rel, bool Read, bool Write)>();
        foreach (var entity in entities) {
            foreach (var rel in entity.Navigations) {
                if (DirectRelationshipFacts.IsCrossDomain(domain, rel))
                    continue;
                raw.Add((entity, rel,
                    reads.Contains((entity.Name, rel.Name)),
                    writes.Contains((entity.Name, rel.Name))));
            }
        }
        var decisions = new Dictionary<(string Entity, string Name), (bool Used, bool WriteOnly)>();
        var handled = new HashSet<(string Entity, string Name)>();
        bool IsCollection(Relationship rel) =>
            rel.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
        foreach (var item in raw) {
            var key = (item.Entity.Name, item.Rel.Name);
            if (!handled.Add(key))
                continue;
            var target = byName.GetValueOrDefault(item.Rel.Target.TypeName);
            var inverse = target is null ? null : FindInverse(item.Entity, item.Rel, byName);
            var inverseKey = inverse is null ? ((string Entity, string Name)?)null : (target!.Name, inverse.Name);
            var inverseItem = inverseKey is { } ik
                ? raw.FirstOrDefault(candidate => candidate.Entity.Name == ik.Entity && candidate.Rel.Name == ik.Name)
                : default;
            if (inverse is null || inverseKey is null || inverseItem.Entity is null) {
                if (item.Read)
                    decisions[key] = (true, false);
                else if (IsCollection(item.Rel)) {
                    var keep = item.Rel.Cardinality == RelationshipCardinality.ManyToMany || item.Write;
                    decisions[key] = (false, keep);
                }
                else {
                    decisions[key] = (false, true);
                }
                continue;
            }
            handled.Add(inverseKey.Value);
            var invKey = inverseKey.Value;
            var relColl = IsCollection(item.Rel);
            var invColl = IsCollection(inverse);
            if (relColl && invColl) {
                if (item.Read && inverseItem.Read) {
                    decisions[key] = (true, false);
                    decisions[invKey] = (true, false);
                }
                else if (item.Read) {
                    decisions[key] = (true, false);
                    decisions[invKey] = (false, false);
                }
                else if (inverseItem.Read) {
                    decisions[key] = (false, false);
                    decisions[invKey] = (true, false);
                }
                else if (item.Write && !inverseItem.Write) {
                    decisions[key] = (false, true);
                    decisions[invKey] = (false, false);
                }
                else {
                    decisions[key] = (false, false);
                    decisions[invKey] = (false, true);
                }
            }
            else if (!relColl && !invColl) {
                if (item.Read && inverseItem.Read) {
                    decisions[key] = (true, false);
                    decisions[invKey] = (true, false);
                }
                else if (item.Read) {
                    decisions[key] = (true, false);
                    decisions[invKey] = (false, false);
                }
                else if (inverseItem.Read) {
                    decisions[key] = (false, false);
                    decisions[invKey] = (true, false);
                }
                else if (!item.Write && inverseItem.Write) {
                    decisions[key] = (false, false);
                    decisions[invKey] = (false, true);
                }
                else {
                    decisions[key] = (false, true);
                    decisions[invKey] = (false, false);
                }
            }
            else {
                var coll = relColl ? item : inverseItem;
                var collKey = relColl ? key : invKey;
                var sing = relColl ? inverseItem : item;
                var singKey = relColl ? invKey : key;
                if (coll.Read && sing.Read) {
                    decisions[collKey] = (true, false);
                    decisions[singKey] = (true, false);
                }
                else if (coll.Read) {
                    // parent-only: keep parent collection public, drop child reference
                    decisions[collKey] = (true, false);
                    decisions[singKey] = (false, false);
                }
                else if (sing.Read) {
                    // child-only: keep child reference public, drop parent collection
                    decisions[singKey] = (true, false);
                    decisions[collKey] = (false, false);
                }
                else if (coll.Write) {
                    // neither with create-in on the parent collection: one internal write-only collection
                    decisions[collKey] = (false, true);
                    decisions[singKey] = (false, false);
                }
                else {
                    // neither otherwise: one internal write-only child reference
                    decisions[collKey] = (false, false);
                    decisions[singKey] = (false, true);
                }
            }
        }
        // #1504 D5: an actor navigation stamp writes the reference and keeps its paired
        // inverse, so both sides stay emitted (write-only when unread) and the generated stamp
        // helpers always have their fields and properties on the entity.
        foreach (var item in raw) {
            if (item.Rel.Cardinality is not (RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne)
                || item.Rel.SourceOwnsTarget
                || !byName.TryGetValue(item.Rel.Target.TypeName, out var target)
                || target.Actor is null)
                continue;
            var key = (item.Entity.Name, item.Rel.Name);
            if (decisions.TryGetValue(key, out var decision) && !decision.Used)
                decisions[key] = (false, true);
            if (FindInverse(item.Entity, item.Rel, byName) is { } inverse) {
                var invKey = (target.Name, inverse.Name);
                if (decisions.TryGetValue(invKey, out var inverseDecision) && !inverseDecision.Used)
                    decisions[invKey] = (false, true);
            }
        }
        var entries = raw.Select(item => {
            var decision = decisions[(item.Entity.Name, item.Rel.Name)];
            return new NavigationPlanEntry(
                Name: item.Rel.Name,
                SourceEntityName: item.Entity.Name,
                TargetEntityName: item.Rel.Target.TypeName,
                Cardinality: item.Rel.Cardinality,
                Used: decision.Used) {
                WriteOnly = decision.WriteOnly,
            };
        }).ToList();
        context.SetModuleMetadata(new NavigationPlanMetadata(entries));
    }

    private static Relationship? FindInverse(Entity source, Relationship rel, IReadOnlyDictionary<string, Entity> entities) {
        if (!entities.TryGetValue(rel.Target.TypeName, out var target))
            return null;
        var peers = target.Navigations
            .Where(candidate => !ReferenceEquals(candidate, rel)
                && string.Equals(candidate.Target.TypeName, source.Name, StringComparison.Ordinal))
            .ToList();
        if (rel.Inverse is { Length: > 0 } declared)
            return peers.FirstOrDefault(candidate => string.Equals(candidate.Name, declared, StringComparison.Ordinal));
        var declaring = peers.Where(candidate =>
            string.Equals(candidate.Inverse, rel.Name, StringComparison.Ordinal)).ToList();
        if (declaring.Count > 0)
            return declaring[0];
        var unclaimed = peers.Where(candidate => candidate.Inverse is not { Length: > 0 }).ToList();
        return unclaimed.Count == 1 ? unclaimed[0] : null;
    }

    private static void ScanEntity(Entity entity, IReadOnlyDictionary<string, Entity> entities,
        HashSet<(string Entity, string Navigation)> reads, HashSet<(string Entity, string Navigation)> writes) {
        foreach (var action in entity.Actions)
            ScanAction(entity, action, entities, reads, writes);
        foreach (var policy in entity.Policies)
            ScanPolicy(entity, policy, entities, reads, writes, new HashSet<(string Entity, string Policy)>());
        foreach (var subscription in entity.Subscriptions)
            ScanSubscription(entity, subscription, entities, reads, writes);
        foreach (var stage in entity.Stages) {
            foreach (var action in stage.Actions)
                ScanAction(entity, action, entities, reads, writes);
            foreach (var policy in stage.Policies)
                ScanPolicy(entity, policy, entities, reads, writes, new HashSet<(string Entity, string Policy)>());
            foreach (var effect in stage.OnEntryEffects)
                ScanEffect(entity, effect, entities, reads, writes, new Dictionary<string, string>(StringComparer.Ordinal));
            foreach (var effect in stage.OnExitEffects)
                ScanEffect(entity, effect, entities, reads, writes, new Dictionary<string, string>(StringComparer.Ordinal));
            foreach (var subscription in stage.Subscriptions)
                ScanSubscription(entity, subscription, entities, reads, writes);
        }
    }

    private static void ScanAction(Entity entity, Action action, IReadOnlyDictionary<string, Entity> entities,
        HashSet<(string Entity, string Navigation)> reads, HashSet<(string Entity, string Navigation)> writes) {
        var binders = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in action.Parameters) {
            if (entities.ContainsKey(parameter.Type.TypeName))
                binders[parameter.Name] = parameter.Type.TypeName;
        }
        foreach (var policy in action.Policies)
            ScanPolicy(entity, policy, entities, reads, writes, new HashSet<(string Entity, string Policy)>(), binders);
        foreach (var effect in action.Effects)
            ScanEffect(entity, effect, entities, reads, writes, binders);
    }

    private static void ScanSubscription(Entity entity, StageSubscription subscription,
        IReadOnlyDictionary<string, Entity> entities, HashSet<(string Entity, string Navigation)> reads,
        HashSet<(string Entity, string Navigation)> writes) {
        reads.Add((entity.Name, subscription.RelationshipName));
        // Notify resolves a subscriber through the paired inverse when no registry was populated
        // (for example a no-tracking load), so that inverse is a real read of the subscription.
        if (entity.Navigations.FirstOrDefault(nav =>
                string.Equals(nav.Name, subscription.RelationshipName, StringComparison.Ordinal)) is { } subscriptionRelationship
            && entities.TryGetValue(subscriptionRelationship.Target.TypeName, out var target)
            && FindInverse(entity, subscriptionRelationship, entities) is { } inverse)
            reads.Add((target.Name, inverse.Name));
        var binders = new Dictionary<string, string>(StringComparer.Ordinal);
        if (subscription.PeerBinding is { Length: > 0 } peerBinding
            && entity.Navigations.FirstOrDefault(nav =>
                string.Equals(nav.Name, subscription.RelationshipName, StringComparison.Ordinal)) is { } relationship) {
            binders[peerBinding] = relationship.Target.TypeName;
        }
        foreach (var effect in subscription.Effects)
            ScanEffect(entity, effect, entities, reads, writes, binders);
    }

    private static void ScanPolicy(Entity scope, Policy policy, IReadOnlyDictionary<string, Entity> entities,
        HashSet<(string Entity, string Navigation)> reads, HashSet<(string Entity, string Navigation)> writes,
        HashSet<(string Entity, string Policy)> visited,
        IReadOnlyDictionary<string, string>? binders = null) {
        if (!visited.Add((scope.Name, policy.Name)))
            return;
        ScanExpression(scope, policy.Expression, entities, reads, writes, visited,
            binders ?? new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private static void ScanExpression(Entity scope, DomainExpression expression,
        IReadOnlyDictionary<string, Entity> entities, HashSet<(string Entity, string Navigation)> reads,
        HashSet<(string Entity, string Navigation)> writes, HashSet<(string Entity, string Policy)> visited,
        IReadOnlyDictionary<string, string> binders) {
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
                        ScanPolicy(scope, policy, entities, reads, writes, visited, binders);
                    return;
                }
            case RelationshipNavigation navigation: {
                    if (binders.TryGetValue(navigation.RelationshipName, out var boundEntityName)
                        && entities.TryGetValue(boundEntityName, out var boundEntity)) {
                        ScanExpression(boundEntity, navigation.TargetProperty, entities, reads, writes, visited, binders);
                        return;
                    }
                    if (scope.Navigations.FirstOrDefault(nav =>
                            string.Equals(nav.Name, navigation.RelationshipName, StringComparison.Ordinal)) is { } relationship) {
                        reads.Add((scope.Name, relationship.Name));
                        if (entities.TryGetValue(relationship.Target.TypeName, out var target)) {
                            ScanExpression(target, navigation.TargetProperty, entities, reads, writes, visited, binders);
                            return;
                        }
                    }
                    ScanExpression(scope, navigation.TargetProperty, entities, reads, writes, visited, binders);
                    return;
                }
            case OwnedAccess owned: {
                    if (scope.Navigations.FirstOrDefault(nav =>
                            string.Equals(nav.Name, owned.OwnedName, StringComparison.Ordinal)) is { } relationship) {
                        reads.Add((scope.Name, relationship.Name));
                        if (entities.TryGetValue(relationship.Target.TypeName, out var target))
                            ScanExpression(target, owned.Inner, entities, reads, writes, visited, binders);
                        return;
                    }
                    ScanExpression(scope, owned.Inner, entities, reads, writes, visited, binders);
                    return;
                }
            case AnyExpr any:
                ScanQuantifier(scope, any.RelationshipName, any.Body, entities, reads, writes, visited, binders);
                return;
            case AllExpr all:
                ScanQuantifier(scope, all.RelationshipName, all.Body, entities, reads, writes, visited, binders);
                return;
            case NoneExpr none:
                ScanQuantifier(scope, none.RelationshipName, none.Body, entities, reads, writes, visited, binders);
                return;
            case CountExpr count:
                ScanQuantifier(scope, count.RelationshipName, count.Body, entities, reads, writes, visited, binders);
                return;
            case SumExpr sum:
                reads.Add((scope.Name, sum.RelationshipName));
                return;
            default:
                foreach (var child in expression.Children.OfType<DomainExpression>())
                    ScanExpression(scope, child, entities, reads, writes, visited, binders);
                return;
        }
    }

    private static void ScanQuantifier(Entity scope, string relationshipName, DomainExpression? body,
        IReadOnlyDictionary<string, Entity> entities, HashSet<(string Entity, string Navigation)> reads,
        HashSet<(string Entity, string Navigation)> writes,
        HashSet<(string Entity, string Policy)> visited, IReadOnlyDictionary<string, string> binders) {
        reads.Add((scope.Name, relationshipName));
        if (body is null)
            return;
        var relationship = scope.Navigations.FirstOrDefault(nav =>
            string.Equals(nav.Name, relationshipName, StringComparison.Ordinal));
        if (relationship is not null && entities.TryGetValue(relationship.Target.TypeName, out var target))
            ScanExpression(target, body, entities, reads, writes, visited, binders);
        else
            ScanExpression(scope, body, entities, reads, writes, visited, binders);
    }

    private static void ScanEffect(Entity scope, Effect effect,
        IReadOnlyDictionary<string, Entity> entities, HashSet<(string Entity, string Navigation)> reads,
        HashSet<(string Entity, string Navigation)> writes,
        IReadOnlyDictionary<string, string> binders) {
        var visited = new HashSet<(string Entity, string Policy)>();
        void Expr(DomainExpression expression) =>
            ScanExpression(scope, expression, entities, reads, writes, visited, binders);
        switch (effect) {
            case AssignEffect assign:
                Expr(assign.Target);
                Expr(assign.Value);
                break;
            case CompositeEffect composite:
                foreach (var nested in composite.Effects)
                    ScanEffect(scope, nested, entities, reads, writes, binders);
                break;
            case ConditionalEffect conditional:
                Expr(conditional.Condition);
                foreach (var nested in conditional.ThenEffects)
                    ScanEffect(scope, nested, entities, reads, writes, binders);
                foreach (var nested in conditional.ElseEffects ?? [])
                    ScanEffect(scope, nested, entities, reads, writes, binders);
                break;
            case ForEachEffect forEach: {
                    reads.Add((scope.Name, forEach.RelationshipName));
                    var relationship = scope.Navigations.FirstOrDefault(nav =>
                        string.Equals(nav.Name, forEach.RelationshipName, StringComparison.Ordinal));
                    var loopBinders = new Dictionary<string, string>(binders, StringComparer.Ordinal);
                    if (relationship is not null)
                        loopBinders[forEach.BinderName] = relationship.Target.TypeName;
                    ScanQuantifierExpression(scope, forEach.Where, entities, reads, writes, loopBinders);
                    foreach (var nested in forEach.Body)
                        ScanEffect(scope, nested, entities, reads, writes, loopBinders);
                    break;
                }
            case ForEachInvokeEffect forEachInvoke: {
                    reads.Add((scope.Name, forEachInvoke.RelationshipName));
                    var relationship = scope.Navigations.FirstOrDefault(nav =>
                        string.Equals(nav.Name, forEachInvoke.RelationshipName, StringComparison.Ordinal));
                    var loopBinders = new Dictionary<string, string>(binders, StringComparer.Ordinal);
                    if (relationship is not null) {
                        loopBinders[forEachInvoke.BinderName] = relationship.Target.TypeName;
                        if (forEachInvoke.Predicate is ForEachNamedPolicy named
                            && entities.TryGetValue(relationship.Target.TypeName, out var target)
                            && target.Policies.FirstOrDefault(candidate =>
                                string.Equals(candidate.Name, named.PolicyName, StringComparison.Ordinal)) is { } predicatePolicy) {
                            ScanPolicy(target, predicatePolicy, entities, reads, writes,
                                new HashSet<(string Entity, string Policy)>());
                        }
                    }
                    foreach (var binding in forEachInvoke.ParameterBindings)
                        ScanExpression(scope, binding.Expression, entities, reads, writes, visited, loopBinders);
                    break;
                }
            case InvokeActionEffect invoke:
                if (invoke.TargetRelationship is { Length: > 0 } targetRelationship
                    && !binders.ContainsKey(targetRelationship)
                    && scope.Navigations.Any(nav =>
                        string.Equals(nav.Name, targetRelationship, StringComparison.Ordinal)))
                    reads.Add((scope.Name, targetRelationship));
                foreach (var binding in invoke.ParameterBindings)
                    Expr(binding.Expression);
                break;
            case CreateEntityInstance create:
                if (create.RelationshipName is { Length: > 0 } relationshipName)
                    writes.Add((scope.Name, relationshipName));
                foreach (var binding in create.Initializers)
                    Expr(binding.Expression);
                break;
            case CreateEntityInRelationshipEffect createIn:
                writes.Add((scope.Name, createIn.RelationshipName));
                foreach (var binding in createIn.Initializers)
                    Expr(binding.Expression);
                break;
            case LinkEffect link:
                writes.Add((scope.Name, link.RelationshipName));
                Expr(link.Target);
                break;
            case UnlinkEffect unlink:
                writes.Add((scope.Name, unlink.RelationshipName));
                Expr(unlink.Target);
                break;
            case StageTransitionEffect:
                break;
        }
    }

    private static void ScanQuantifierExpression(Entity scope, DomainExpression? expression,
        IReadOnlyDictionary<string, Entity> entities, HashSet<(string Entity, string Navigation)> reads,
        HashSet<(string Entity, string Navigation)> writes, IReadOnlyDictionary<string, string> binders) {
        if (expression is null)
            return;
        // A `for` where clause evaluates against the loop's source subject with the binder
        // in scope (bare names read the source entity, `binder Prop` reads the target).
        ScanExpression(scope, expression, entities, reads, writes, new HashSet<(string Entity, string Policy)>(), binders);
    }
}
