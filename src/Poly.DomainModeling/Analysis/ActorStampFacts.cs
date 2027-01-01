using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// The actor navigation-stamp fact (#1504 D5): a to-one non-owned navigation to an actor entity
/// that some action stamps with <c>assign Nav to actor</c>. Only stamped navigations get stamp
/// helpers and forced inverse emission, so an actor merely referenced by a navigation leaves an
/// existing domain's emitted C# and navigation plan unchanged.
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
        foreach (var action in source.Actions.Concat(source.Stages.SelectMany(stage => stage.Actions))) {
            if (ActionStamps(action, relationship.Name))
                return true;
        }
        return false;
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

    public static bool ActionStamps(Poly.DomainModeling.Ontology.Action action, string navigationName) {
        foreach (var effect in EffectHelpers.FlattenEffects(action.Effects)) {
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
