using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (GuardPruning) — the effect conditions an action's handler can bound like its guards.
// What the entity method never evaluates (ActionAggregateFacts.VacuousGuardOperands) and what its effects can
// change (ActionAggregateFacts.EffectMutatedRelationships) are domain facts lowering reads too.
public sealed partial class MinimalApiGenerator {
    /// <summary>The conditions of an action's conditional effects, outermost first.</summary>
    private static IEnumerable<DomainExpression> EffectConditions(IEnumerable<Effect> effects) {
        foreach (var effect in effects) {
            switch (effect) {
                case ConditionalEffect conditional:
                    yield return conditional.Condition;
                    foreach (var nested in EffectConditions(conditional.ThenEffects))
                        yield return nested;
                    foreach (var nested in EffectConditions(conditional.ElseEffects ?? []))
                        yield return nested;
                    break;
                case CompositeEffect composite:
                    foreach (var nested in EffectConditions(composite.Effects))
                        yield return nested;
                    break;
            }
        }
    }
}
