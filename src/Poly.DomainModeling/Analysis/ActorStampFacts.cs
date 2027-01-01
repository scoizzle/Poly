using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// The actor navigation-stamp fact (#1504 D5): a to-one non-owned navigation to an actor entity
/// that some action, stage entry/exit or subscription handler stamps with <c>assign Nav to actor</c>.
/// Only stamped navigations get stamp helpers and forced inverse emission, so an actor merely
/// referenced by a navigation leaves an existing domain's emitted C# and navigation plan unchanged.
/// </summary>
internal static class ActorStampFacts {
    public static bool IsStampShape(Relationship relationship, Domain domain) =>
        relationship.Cardinality is RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne
        && !relationship.SourceOwnsTarget
        && domain.Types.OfType<Entity>().Any(target =>
            string.Equals(target.Name, relationship.Target.TypeName, StringComparison.Ordinal)
            && target.Actor is not null);

    public static bool IsStamped(Relationship relationship, Domain domain) {
        if (!IsStampShape(relationship, domain))
            return false;
        var source = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
            string.Equals(entity.Name, relationship.Source.TypeName, StringComparison.Ordinal));
        if (source is null)
            return false;
        foreach (var effects in EffectLists(source)) {
            if (EffectsStamp(effects, relationship.Name))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Every effect list an operation on <paramref name="entity"/> runs: its actions, its stages'
    /// entry and exit effects and its subscription handlers (#1504 slice 7).
    /// </summary>
    private static IEnumerable<IReadOnlyList<Effect>> EffectLists(Entity entity) {
        foreach (var action in entity.Actions)
            yield return action.Effects;
        foreach (var stage in entity.Stages) {
            foreach (var action in stage.Actions)
                yield return action.Effects;
            yield return stage.OnEntryEffects;
            yield return stage.OnExitEffects;
            foreach (var subscription in stage.Subscriptions)
                yield return subscription.Effects;
        }
        foreach (var subscription in entity.Subscriptions)
            yield return subscription.Effects;
    }

    /// <summary>The paired inverse of a stamped navigation, using the declared inverse or a single unclaimed peer.</summary>
    public static Relationship? Inverse(Entity source, Relationship relationship, Domain domain) {
        var target = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
            string.Equals(entity.Name, relationship.Target.TypeName, StringComparison.Ordinal));
        if (target is null)
            return null;
        var peers = target.Navigations
            .Where(candidate => !ReferenceEquals(candidate, relationship)
                && string.Equals(candidate.Target.TypeName, source.Name, StringComparison.Ordinal))
            .ToList();
        if (relationship.Inverse is { Length: > 0 } declared)
            return peers.FirstOrDefault(candidate => string.Equals(candidate.Name, declared, StringComparison.Ordinal));
        var declaring = peers.Where(candidate =>
            string.Equals(candidate.Inverse, relationship.Name, StringComparison.Ordinal)).ToList();
        if (declaring.Count > 0)
            return declaring[0];
        var unclaimed = peers.Where(candidate => candidate.Inverse is not { Length: > 0 }).ToList();
        return unclaimed.Count == 1 ? unclaimed[0] : null;
    }

    private static bool EffectsStamp(IReadOnlyList<Effect> effects, string navigationName) {
        foreach (var effect in EffectHelpers.FlattenEffects(effects)) {
            if (effect is AssignEffect
                {
                    Target: PropertyAccess target,
                    Value: ActorReference
                }
                && string.Equals(target.Name, navigationName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
