using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (GuardPruning) — what the entity method never evaluates or never sees change.
// The entity method checks the action's requires in order and short-circuits `or`/`and`, so once an
// earlier require has fixed a required root Boolean (`require not success`), a later `not success or
// <collection aggregate>` never reads its right operand: the handler does not load what only that
// operand reads.
public sealed partial class MinimalApiGenerator {
    /// <summary>
    /// The guard operands the entity method provably never evaluates: the right operand of an
    /// <c>or</c> whose left operand an earlier unconditional require of the same action has made true,
    /// or of an <c>and</c> whose left operand it has made false. An operand that any other scanned
    /// guard context (a stage policy, or a require without that fact) can evaluate is not returned.
    /// </summary>
    private IReadOnlySet<DomainExpression> FindVacuousGuardOperands(Entity entity, Poly.DomainModeling.Ontology.Action definition) {
        var vacuous = new HashSet<DomainExpression>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        // A collection of the root's own type lets a quantifier body name root members; root facts
        // would not hold there.
        if (entity.Navigations.Any(n => string.Equals(n.Target.TypeName, entity.Name, StringComparison.Ordinal)))
            return vacuous;
        var evaluated = new HashSet<DomainExpression>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        var active = new HashSet<string>(StringComparer.Ordinal);
        var facts = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var policy in definition.Policies) {
            Visit(policy.Expression);
            AddFacts(policy.Expression);
        }
        // Stage policies are scanned with the guards and carry no action facts.
        facts.Clear();
        foreach (var stage in entity.Stages)
            foreach (var policy in stage.Policies)
                Visit(policy.Expression);
        vacuous.ExceptWith(evaluated);
        return vacuous;

        void Visit(DomainExpression expression) {
            evaluated.Add(expression);
            switch (expression) {
                case Or or:
                    Visit(or.Left);
                    if (Evaluate(or.Left) == true)
                        vacuous.Add(or.Right);
                    else
                        Visit(or.Right);
                    return;
                case Poly.DomainModeling.Ontology.And and:
                    Visit(and.Left);
                    if (Evaluate(and.Left) == false)
                        vacuous.Add(and.Right);
                    else
                        Visit(and.Right);
                    return;
                case Not not:
                    Visit(not.Operand);
                    return;
                case PropertyAccess property when NamedPolicy(property.Name) is { } policy:
                    if (active.Add(policy.Name)) {
                        try {
                            Visit(policy.Expression);
                        }
                        finally {
                            active.Remove(policy.Name);
                        }
                    }
                    return;
                default:
                    // Quantifier bodies, navigations and operands of other terms are never pruned.
                    MarkEvaluated(expression);
                    return;
            }
        }

        void MarkEvaluated(DomainExpression expression) {
            evaluated.Add(expression);
            foreach (var child in expression.Children.OfType<DomainExpression>())
                MarkEvaluated(child);
        }

        void AddFacts(DomainExpression expression) {
            switch (expression) {
                case PropertyAccess property when RequiredBoolean(property.Name):
                    facts.TryAdd(property.Name, true);
                    return;
                case Not { Operand: PropertyAccess property } when RequiredBoolean(property.Name):
                    facts.TryAdd(property.Name, false);
                    return;
                case Poly.DomainModeling.Ontology.And and:
                    AddFacts(and.Left);
                    AddFacts(and.Right);
                    return;
                case PropertyAccess property when NamedPolicy(property.Name) is { } policy:
                    if (active.Add(policy.Name)) {
                        try {
                            AddFacts(policy.Expression);
                        }
                        finally {
                            active.Remove(policy.Name);
                        }
                    }
                    return;
            }
        }

        bool? Evaluate(DomainExpression expression) {
            switch (expression) {
                case PropertyAccess property when RequiredBoolean(property.Name):
                    return facts.TryGetValue(property.Name, out var known) ? known : null;
                case PropertyAccess property when NamedPolicy(property.Name) is { } policy: {
                        if (!active.Add(policy.Name))
                            return null;
                        try {
                            return Evaluate(policy.Expression);
                        }
                        finally {
                            active.Remove(policy.Name);
                        }
                    }
                case Not not:
                    return Evaluate(not.Operand) is { } operand ? !operand : null;
                case Poly.DomainModeling.Ontology.And and: {
                        var left = Evaluate(and.Left);
                        var right = Evaluate(and.Right);
                        if (left == false || right == false)
                            return false;
                        return left == true && right == true ? true : null;
                    }
                case Or or: {
                        var left = Evaluate(or.Left);
                        var right = Evaluate(or.Right);
                        if (left == true || right == true)
                            return true;
                        return left == false && right == false ? false : null;
                    }
                default:
                    return null;
            }
        }

        bool RequiredBoolean(string name) =>
            TryGetEffectiveProperty(entity, name, out var property)
            && property.Type.TypeName is "Boolean" or "Bool"
            && !property.Constraints.Any(static c => c is OptionalConstraint);

        Policy? NamedPolicy(string name) =>
            TryGetEffectiveProperty(entity, name, out _)
                ? null
                : entity.Policies.FirstOrDefault(p => !p.IsInlineGuard
                    && string.Equals(p.Name, name, StringComparison.Ordinal));
    }

    /// <summary>
    /// The relationships an action's effects may change, or <see langword="null"/> when an effect can
    /// change state the generator cannot see from here (an invoked action, a loop, a stage transition
    /// or a detached create). An effect condition over a relationship outside this set reads the same
    /// rows the handler loaded.
    /// </summary>
    private static HashSet<string>? EffectMutatedRelationships(IReadOnlyList<Effect> effects) {
        var mutated = new HashSet<string>(StringComparer.Ordinal);
        return Collect(effects) ? mutated : null;

        bool Collect(IEnumerable<Effect> list) {
            foreach (var effect in list) {
                switch (effect) {
                    case AssignEffect { Target: PropertyAccess }:
                        continue;
                    case CreateEntityInRelationshipEffect create:
                        mutated.Add(create.RelationshipName);
                        continue;
                    case LinkEffect link:
                        mutated.Add(link.RelationshipName);
                        continue;
                    case UnlinkEffect unlink:
                        mutated.Add(unlink.RelationshipName);
                        continue;
                    case ConditionalEffect conditional:
                        if (!Collect(conditional.ThenEffects) || !Collect(conditional.ElseEffects ?? []))
                            return false;
                        continue;
                    case CompositeEffect composite:
                        if (!Collect(composite.Effects))
                            return false;
                        continue;
                    default:
                        return false;
                }
            }
            return true;
        }
    }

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
