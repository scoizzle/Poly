using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Analysis;

/// <summary>One exhaustive read-only classifier over the closed <see cref="Effect"/> hierarchy.</summary>
internal static class ReadOnlyEffectClassifier {
    public static bool IsReadOnly(IReadOnlyList<Effect> effects) => effects.All(IsReadOnly);

    public static bool IsReadOnly(Effect effect) => effect switch {
        ConditionalEffect conditional => IsReadOnly(conditional.ThenEffects)
            && IsReadOnly(conditional.ElseEffects ?? []),
        CompositeEffect composite => IsReadOnly(composite.Effects),
        ForEachEffect loop => IsReadOnly(loop.Body),
        AssignEffect => false,
        CreateEntityInstance => false,
        CreateEntityInRelationshipEffect => false,
        LinkEffect => false,
        UnlinkEffect => false,
        StageTransitionEffect => false,
        InvokeActionEffect => false,
        ForEachInvokeEffect => false,
    };
}
