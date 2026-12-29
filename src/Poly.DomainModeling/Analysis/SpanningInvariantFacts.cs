using Poly.AbstractSyntax;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Detects a boundary subscription whose producer commit-time guarantee depends on state the
/// subscriber writes. A boundary route commits the producer first and the subscriber later, so a
/// producer invariant that reads the subscriber's row cannot be evaluated soundly in the producer
/// transaction. Subscriber later-action preconditions and read-only guards are not commit-time
/// guarantees of the producer group and are not conflicts.
/// <para>
/// A workspace is a dependency DAG (<c>uses</c> cycles are refused), while a producer cannot
/// <c>uses</c> its consumer, so a compiled producer guarantee cannot name the consumer's entity.
/// Contract-surface preconditions carry no producer navigation targets into the consumer analysis,
/// so a relationship navigation is classified only when the caller supplies the producer domain
/// and entity metadata to resolve its target; an unresolved leaf property name is never treated
/// as subscriber state. The producer-domain walk remains a classifier helper for that resolved
/// shape. A structurally explicit reference rooted at the consumer entity name still matches.
/// </para>
/// </summary>
internal static class SpanningInvariantFacts {
    internal sealed record Conflict(string Guarantee, string Detail);

    internal static IReadOnlyList<Conflict> FindConflicts(
        Domain consumerDomain,
        Entity consumerEntity,
        string producerEntityName,
        ImportedContract? contract,
        string stageName,
        IReadOnlyList<Effect> effects,
        Domain? producerDomain = null,
        Entity? producerEntity = null) {
        ArgumentNullException.ThrowIfNull(consumerDomain);
        ArgumentNullException.ThrowIfNull(consumerEntity);
        ArgumentNullException.ThrowIfNull(effects);
        var written = CollectWrittenProperties(effects);
        if (written.Count == 0)
            return [];

        var conflicts = new List<Conflict>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Check(string guarantee, DomainExpression expression) {
            if (!TryFindReference(expression, consumerEntity, written, producerDomain, producerEntity, out var reference))
                return;
            var detail = $"Boundary subscription crosses a spanning invariant: producer commit-time guarantee '{guarantee}' " +
                $"depends on subscriber-written state '{consumerEntity.Name}.{reference}', which commits in a later transaction.";
            if (seen.Add(detail))
                conflicts.Add(new Conflict(guarantee, detail));
        }

        if (producerDomain is not null && producerEntity is not null) {
            CheckProducerDomain(producerDomain, producerEntity, consumerEntity, stageName, written, Check);
        }
        if (contract is not null) {
            var surface = contract.EntitySurfaces.FirstOrDefault(candidate =>
                string.Equals(candidate.Entity, producerEntity?.Name ?? producerEntityName, StringComparison.Ordinal));
            // A boundary stage subscription through an imported contract carries the commit-time
            // guarantees of actions transitioning into the watched stage (their surface
            // preconditions) plus the destination stage policies. Inspect them for direct
            // references to subscriber-written state; a bare producer property or an unresolved
            // producer navigation leaf is not a subscriber reference.
            if (surface is not null) {
                if (surface.StagePolicies.TryGetValue(stageName, out var stagePolicies)) {
                    foreach (var policy in stagePolicies) {
                        if (!PolicyNegation.IsMarker(policy)) {
                            Check($"producer stage '{surface.Entity}.{stageName}' policy '{policy.Name}'",
                                policy.Expression);
                        }
                    }
                }
                foreach (var action in surface.Actions.Where(candidate =>
                             candidate.TransitionTargets.Contains(stageName, StringComparer.Ordinal))) {
                    foreach (var precondition in action.Preconditions) {
                        Check($"producer action '{surface.Entity}.{action.Name}' precondition '{precondition.Name}'",
                            precondition.Expression);
                    }
                }
            }
        }
        return conflicts;
    }

    private static void CheckProducerDomain(
        Domain producerDomain,
        Entity producerEntity,
        Entity consumerEntity,
        string stageName,
        IReadOnlySet<string> written,
        Action<string, DomainExpression> check) {
        foreach (var policy in producerEntity.Policies) {
            if (PolicyNegation.IsMarker(policy))
                continue;
            check($"producer entity '{producerEntity.Name}' policy '{policy.Name}'", policy.Expression);
        }
        foreach (var property in producerEntity.Properties) {
            foreach (var constraint in property.Constraints)
                CheckConstraint($"producer entity '{producerEntity.Name}' property '{property.Name}' constraint", constraint, check);
        }
        foreach (var navigation in producerEntity.Navigations) {
            foreach (var policy in navigation.Policies) {
                if (PolicyNegation.IsMarker(policy))
                    continue;
                check($"producer relationship '{producerEntity.Name}.{navigation.Name}' policy '{policy.Name}'", policy.Expression);
            }
            if (navigation.IsRequiredToOne()
                && (string.Equals(navigation.Target.TypeName, consumerEntity.Name, StringComparison.Ordinal)
                    || producerDomain.ImportedContracts.Any(contract =>
                        string.Equals(contract.Name, navigation.Target.TypeName, StringComparison.Ordinal)
                        && contract.EntitySurfaces.Any(surface =>
                            string.Equals(surface.Entity, consumerEntity.Name, StringComparison.Ordinal))))) {
                check($"producer entity '{producerEntity.Name}' required relationship '{navigation.Name}' to subscriber entity '{consumerEntity.Name}'",
                    new RelationshipNavigation(navigation.Name, new PropertyAccess(written.First())));
            }
        }

        foreach (var stage in producerEntity.Stages.Where(stage =>
                     string.Equals(stage.Name, stageName, StringComparison.Ordinal))) {
            foreach (var policy in stage.Policies) {
                if (!PolicyNegation.IsMarker(policy))
                    check($"producer stage '{producerEntity.Name}.{stage.Name}' policy '{policy.Name}'", policy.Expression);
            }
        }
        var actions = producerEntity.Actions
            .Concat(producerEntity.Stages.SelectMany(stage => stage.Actions))
            .Where(action => TransitionsInto(action, stageName))
            .ToList();
        foreach (var action in actions) {
            foreach (var policy in action.Policies) {
                if (PolicyNegation.IsMarker(policy))
                    continue;
                check($"producer action '{producerEntity.Name}.{action.Name}' policy '{policy.Name}'", policy.Expression);
            }
            var ownerStage = producerEntity.Stages.FirstOrDefault(stage => stage.Actions.Contains(action));
            if (ownerStage is not null) {
                foreach (var policy in ownerStage.Policies) {
                    if (!PolicyNegation.IsMarker(policy))
                        check($"producer stage '{producerEntity.Name}.{ownerStage.Name}' policy '{policy.Name}'", policy.Expression);
                }
            }
            var destinations = new List<string>();
            CollectTransitionTargets(action.Effects, destinations);
            foreach (var destination in destinations.Distinct(StringComparer.Ordinal)) {
                if (string.Equals(destination, stageName, StringComparison.Ordinal))
                    continue;
                var stage = producerEntity.Stages.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, destination, StringComparison.Ordinal));
                if (stage is null)
                    continue;
                foreach (var policy in stage.Policies) {
                    if (!PolicyNegation.IsMarker(policy))
                        check($"producer destination stage '{producerEntity.Name}.{stage.Name}' policy '{policy.Name}'", policy.Expression);
                }
            }
        }
    }

    private static bool TransitionsInto(Action action, string stageName) {
        var targets = new List<string>();
        CollectTransitionTargets(action.Effects, targets);
        return targets.Contains(stageName, StringComparer.Ordinal);
    }

    private static void CheckConstraint(
        string description, Constraint constraint, Action<string, DomainExpression> check) {
        foreach (var child in constraint.Children) {
            if (child is DomainExpression expression)
                check(description, expression);
            else if (child is not null)
                CheckNode(description, child, check);
        }
    }

    private static void CheckNode(string description, Node node, Action<string, DomainExpression> check) {
        foreach (var child in node.Children) {
            if (child is DomainExpression expression)
                check(description, expression);
            else if (child is not null)
                CheckNode(description, child, check);
        }
    }

    private static void CollectTransitionTargets(IReadOnlyList<Effect> effects, List<string> targets) {
        foreach (var effect in effects) {
            switch (effect) {
                case StageTransitionEffect transition:
                    targets.Add(transition.TargetStage.StageName);
                    break;
                case ConditionalEffect conditional:
                    CollectTransitionTargets(conditional.ThenEffects, targets);
                    if (conditional.ElseEffects is not null)
                        CollectTransitionTargets(conditional.ElseEffects, targets);
                    break;
                case CompositeEffect composite:
                    CollectTransitionTargets(composite.Effects, targets);
                    break;
                case ForEachEffect forEach:
                    CollectTransitionTargets(forEach.Body, targets);
                    break;
            }
        }
    }

    internal static IReadOnlySet<string> CollectWrittenProperties(IReadOnlyList<Effect> effects) {
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var effect in effects)
            CollectWrittenProperties(effect, written);
        return written;
    }

    private static void CollectWrittenProperties(Effect effect, HashSet<string> written) {
        switch (effect) {
            case AssignEffect assign:
                foreach (var name in TargetPropertyNames(assign.Target))
                    written.Add(name);
                break;
            case CreateEntityInstance create:
                foreach (var initializer in create.Initializers)
                    written.Add(initializer.PropertyName);
                break;
            case CreateEntityInRelationshipEffect createIn:
                foreach (var initializer in createIn.Initializers)
                    written.Add(initializer.PropertyName);
                break;
            case ConditionalEffect conditional:
                foreach (var nested in conditional.ThenEffects)
                    CollectWrittenProperties(nested, written);
                if (conditional.ElseEffects is not null)
                    foreach (var nested in conditional.ElseEffects)
                        CollectWrittenProperties(nested, written);
                break;
            case CompositeEffect composite:
                foreach (var nested in composite.Effects)
                    CollectWrittenProperties(nested, written);
                break;
            case ForEachEffect forEach:
                foreach (var nested in forEach.Body)
                    CollectWrittenProperties(nested, written);
                break;
        }
    }

    private static IEnumerable<string> TargetPropertyNames(DomainExpression target) {
        switch (target) {
            case PropertyAccess property:
                yield return property.Name;
                break;
            case MemberAccess member:
                foreach (var name in TargetPropertyNames(member.Target))
                    yield return name;
                yield return member.MemberName;
                break;
        }
    }

    private static bool TryFindReference(
        DomainExpression expression,
        Entity consumerEntity,
        IReadOnlySet<string> written,
        Domain? producerDomain,
        Entity? producerEntity,
        out string reference) {
        reference = "";
        foreach (var node in PreOrder(expression)) {
            switch (node) {
                case RelationshipNavigation navigation: {
                        if (producerDomain is null || producerEntity is null)
                            continue;
                        var referenced = LeafNames(navigation.TargetProperty)
                            .FirstOrDefault(name => written.Contains(name));
                        if (referenced is null)
                            continue;
                        var target = ResolveNavigationTarget(producerDomain, producerEntity, navigation.RelationshipName);
                        if (target is null || !string.Equals(target.Name, consumerEntity.Name, StringComparison.Ordinal))
                            continue;
                        reference = referenced;
                        return true;
                    }
                case MemberAccess member: {
                        var root = RootName(member.Target);
                        if (root is not null
                            && string.Equals(root, consumerEntity.Name, StringComparison.Ordinal)
                            && written.Contains(member.MemberName)) {
                            reference = member.MemberName;
                            return true;
                        }
                        break;
                    }
            }
        }
        return false;
    }

    private static Entity? ResolveNavigationTarget(Domain domain, Entity source, string relationshipName) {
        var navigation = source.Navigations.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal));
        if (navigation is null)
            return null;
        return domain.Types.OfType<Entity>().FirstOrDefault(entity =>
            string.Equals(entity.Name, navigation.Target.TypeName, StringComparison.Ordinal));
    }

    private static IEnumerable<string> LeafNames(DomainExpression expression) {
        foreach (var node in PreOrder(expression)) {
            if (node is PropertyAccess property)
                yield return property.Name;
            else if (node is MemberAccess member)
                yield return member.MemberName;
        }
    }

    private static string? RootName(DomainExpression expression) => expression switch {
        PropertyAccess property => property.Name,
        ParameterAccess parameter => parameter.Name,
        MemberAccess member => RootName(member.Target),
        _ => null,
    };

    private static IEnumerable<DomainExpression> PreOrder(DomainExpression root) {
        yield return root;
        foreach (var child in root.Children.OfType<DomainExpression>())
            foreach (var nested in PreOrder(child))
                yield return nested;
    }
}
