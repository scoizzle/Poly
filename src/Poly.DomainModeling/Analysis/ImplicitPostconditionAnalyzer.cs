using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;
using Add = Poly.DomainModeling.Ontology.Add;
using And = Poly.DomainModeling.Ontology.And;
using Multiply = Poly.DomainModeling.Ontology.Multiply;
using Negate = Poly.DomainModeling.Ontology.Negate;
using Not = Poly.DomainModeling.Ontology.Not;
using Or = Poly.DomainModeling.Ontology.Or;
using Subtract = Poly.DomainModeling.Ontology.Subtract;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// One condition an action must leave true that no explicit <c>require</c> checks: a <c>require</c> the
/// earlier requires made vacuous at entry while the action's effects can falsify it. <see cref="Hoisted"/> is the
/// condition with the action's straight-line assigns substituted, a pre-state expression the body checks at entry
/// with the require's guards; null when the effects are not straight-line, so the body re-checks
/// <see cref="Require"/> after its effects instead.
/// </summary>
internal sealed record ImplicitPostcondition(Policy Require, DomainExpression? Hoisted);

/// <summary>The implicit post-conditions of one action definition (<see cref="ImplicitPostconditionAnalyzer"/>).</summary>
public sealed record ActionPostconditionMetadata : IAnalysisMetadata {
    internal ActionPostconditionMetadata(IReadOnlyList<ImplicitPostcondition> postconditions) => Postconditions = postconditions;

    internal IReadOnlyList<ImplicitPostcondition> Postconditions { get; init; }
}

/// <summary>
/// Combines an action's explicit <c>require</c>s with the post-conditions its effects imply (Wave 4).
/// <list type="bullet">
/// <item>A <c>require</c> that the earlier requires (or the source stage's <c>require</c>s) already make always true
/// is vacuous: <see cref="DomainModelDiagnosticCodes.VacuousRequire"/>, a warning. When the action's effects can
/// falsify it, the only meaning it can carry is the post-state, so it is published as an
/// <see cref="ImplicitPostcondition"/> and lowering enforces it.</item>
/// <item>The stage an action lands in (the destination of an unconditional transition, or its own stage) has
/// <c>require</c>s that hold after the action: a provable violation is
/// <see cref="DomainModelDiagnosticCodes.StageInvariantViolated"/> (error). A destination require the substitution
/// expresses over the pre-state is the action's implicit post-condition, so a valid action need not repeat it; a
/// transition whose effects write what the require reads in a way the walk cannot follow (a branch, an invoke, a
/// create) is uncertain: <see cref="DomainModelDiagnosticCodes.UnguardedStageTransition"/> (warning). The lowered body
/// re-checks the landing stage's requires after its effects either way (#518/#577). An entity-level action that does
/// not transition runs in any stage, so it is left to that re-check.</item>
/// </list>
/// Reasoning is propositional over the require atoms plus literal folding after substituting the action's
/// straight-line assigns into the condition (a pre-state expression); anything else is unknown, never a guess.
/// </summary>
internal sealed class ImplicitPostconditionAnalyzer : INodeAnalyzer {
    public const string Id = "DomainImplicitPostcondition";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [];
    public IReadOnlyList<Type> Produces => [typeof(ActionPostconditionMetadata)];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is Domain domain) {
            DomainAnalysis.ForEachEntity(domain, entity => AnalyzeEntity(context, domain, entity));
            return;
        }
        this.AnalyzeChildren(context, node);
    }

    private static void AnalyzeEntity(AnalysisContext context, Domain domain, Entity entity) {
        var scope = new EntityScope(domain, entity);
        foreach (var action in entity.Actions)
            AnalyzeAction(context, scope, action, sourceStage: null);
        foreach (var stage in entity.Stages)
            foreach (var action in stage.Actions)
                AnalyzeAction(context, scope, action, stage);
    }

    private static void AnalyzeAction(AnalysisContext context, EntityScope scope, Action action, Stage? sourceStage) {
        var entity = scope.Entity;
        var pre = new FactSet();
        if (sourceStage is not null)
            foreach (var policy in sourceStage.Policies.Where(p => !PolicyGuardFacts.SuppressesStageGate(action, p)))
                pre.Assert(scope.Expand(policy.Expression));

        // Vacuous against the earlier requires plus the source stage's requires (the warning), and against the
        // earlier requires alone: only a require the action's own requires make vacuous can mean its post-state. One
        // that only repeats a stage require is the stage's invariant, which the body already re-checks (#518/#577).
        var vacuous = new List<(Policy Policy, bool OwnRequires)>();
        var own = new FactSet();
        foreach (var policy in action.Policies) {
            var condition = scope.Expand(policy.Expression);
            if (pre.Decide(condition) == Truth.True)
                vacuous.Add((policy, own.Decide(condition) == Truth.True));
            pre.Assert(condition);
            own.Assert(condition);
        }

        var effects = EffectSummary.Of(action.Effects, scope, sourceStage);
        var postconditions = new List<ImplicitPostcondition>();
        foreach (var (policy, ownRequires) in vacuous) {
            var (truth, hoisted, _) = Post(scope, effects, pre, policy.Expression);
            var display = DisplayName(policy);
            if (truth == Truth.True || !ownRequires) {
                context.ReportWarning(policy,
                    $"Action '{action.Name}' requires {display}, but its earlier requires already make it always " +
                    "true, so it checks nothing. Remove it, or state the condition it was meant to guard.",
                    DomainModelDiagnosticCodes.VacuousRequire);
                continue;
            }
            context.ReportWarning(policy,
                $"Action '{action.Name}' requires {display}, but its earlier requires already make it always true " +
                "at entry, while the action's effects can make it false. A require is checked before the effects, " +
                "so the action enforces it on the state its effects leave instead.",
                DomainModelDiagnosticCodes.VacuousRequire);
            postconditions.Add(new ImplicitPostcondition(policy, hoisted));
        }
        if (postconditions.Count > 0)
            context.SetMetadata(action, new ActionPostconditionMetadata(postconditions));

        ReportLandingStage(context, scope, action, sourceStage, effects, pre);
    }

    /// <summary>The landing stage's requires judged on the action's post-state (see the type summary).</summary>
    private static void ReportLandingStage(
        AnalysisContext context, EntityScope scope, Action action, Stage? sourceStage, EffectSummary effects,
        FactSet pre) {
        var entity = scope.Entity;
        if (entity.Stages.Count == 0 || effects.TransitionUncertain)
            return;
        Stage? landing;
        if (effects.Destination is { } destination) {
            landing = entity.Stages.FirstOrDefault(s => string.Equals(s.Name, destination, StringComparison.Ordinal));
            if (landing is null)
                return;
        }
        else if (sourceStage is not null) {
            landing = sourceStage;
        }
        else {
            // An entity-level action that does not transition runs in whichever stage the record is in: one stage
            // refusing it does not make it wrong, so only the runtime re-check judges it.
            return;
        }

        var transitions = effects.Destination is not null
            && !string.Equals(landing.Name, sourceStage?.Name, StringComparison.Ordinal);
        foreach (var policy in landing.Policies) {
            if (PolicyGuardFacts.SuppressesStageGate(action, policy))
                continue;
            var (truth, _, uncertain) = Post(scope, effects, pre, policy.Expression);
            var display = DisplayName(policy);
            if (truth == Truth.False) {
                context.ReportError(action,
                    $"Action '{action.Name}' leaves entity '{entity.Name}' in stage '{landing.Name}', but its " +
                    $"effects make the stage's require {display} false, so the action can never succeed.",
                    DomainModelDiagnosticCodes.StageInvariantViolated);
            }
            else if (truth == Truth.Unknown && transitions && uncertain) {
                // A post-condition the substitution expresses over the pre-state is guarded by the implicit
                // post-condition the body enforces, so a valid action need not repeat it as a require. Only a
                // post-state the walk cannot express (an invoke, a branch or a create writing what the require
                // reads) leaves the transition uncertain.
                context.ReportWarning(action,
                    $"Action '{action.Name}' transitions entity '{entity.Name}' to stage '{landing.Name}', but its " +
                    $"effects write what the stage's require {display} reads in a way analysis cannot follow, so " +
                    "nothing establishes it. The action checks it after its effects and fails with a Policy " +
                    "failure when it does not hold.",
                    DomainModelDiagnosticCodes.UnguardedStageTransition);
            }
        }
    }

    /// <summary>
    /// The truth of <paramref name="condition"/> after the action's effects, decided as a pre-state expression
    /// (straight-line assigns substituted), with the hoistable form when the effects allow it. Uncertain means the
    /// post-state is not expressible over the pre-state: the effects are opaque, or write what the condition reads
    /// some way the substitution does not follow.
    /// </summary>
    private static (Truth Truth, DomainExpression? Hoisted, bool Uncertain) Post(
        EntityScope scope, EffectSummary effects, FactSet pre, DomainExpression condition) {
        var expanded = scope.Expand(condition);
        if (effects.Opaque)
            return (Truth.Unknown, null, true);
        var substituted = Substitution.Apply(expanded, effects.Assigned, scope);
        if (substituted is null)
            return (Truth.Unknown, null, true);
        var simplified = Simplifier.Simplify(substituted);
        var reads = scope.Reads(simplified);
        var readsDirty = reads.Overlaps(effects.Dirty);
        var facts = readsDirty ? pre.Without(atom => scope.Reads(atom).Overlaps(effects.Dirty)) : pre;
        var truth = facts.Decide(simplified);
        var hoisted = effects.StraightLine && !readsDirty ? simplified : null;
        return (truth, hoisted, readsDirty);
    }

    private static string DisplayName(Policy policy) {
        if (policy.IsInlineGuard)
            return $"'{StructuralExpressionPrinter.PrintExpression(policy.Expression)}'";
        return PolicyNegation.TryGetNegated(policy.Name, out var name) ? $"'not {name}'" : $"'{policy.Name}'";
    }

    /// <summary>The entity's state names and named policies, shared by the walks below.</summary>
    internal sealed class EntityScope {
        private readonly HashSet<string> _state = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Policy> _policies = new(StringComparer.Ordinal);

        public EntityScope(Domain domain, Entity entity) {
            Entity = entity;
            foreach (var property in DirectRelationshipFacts.GetProperties(domain, entity))
                _state.Add(property.Name);
            foreach (var navigation in entity.Navigations)
                _state.Add(navigation.Name);
            foreach (var policy in entity.Policies.Where(p => !p.IsInlineGuard))
                _policies.TryAdd(policy.Name, policy);
            foreach (var subscription in entity.Subscriptions.Concat(entity.Stages.SelectMany(s => s.Subscriptions)))
                foreach (var effect in EffectHelpers.FlattenEffects(subscription.Effects))
                    NoteSubscriptionWrite(effect);
        }

        /// <summary>What this entity's own <c>when</c> handlers write: a create or an invoke on a related record can
        /// fire one during the action, so those names are dirty after it. <see cref="SubscriptionsOpaque"/> when a
        /// handler does something the walk cannot name (an invoke, a transition, a link).</summary>
        public HashSet<string> SubscriptionWrites { get; } = new(StringComparer.Ordinal);

        public bool SubscriptionsOpaque { get; private set; }

        private void NoteSubscriptionWrite(Effect effect) {
            switch (effect) {
                case AssignEffect { Target: PropertyAccess target }:
                    SubscriptionWrites.Add(target.Name);
                    return;
                case CreateEntityInRelationshipEffect createIn:
                    SubscriptionWrites.Add(createIn.RelationshipName);
                    return;
                case CreateEntityInstance { RelationshipName: { } relationship }:
                    SubscriptionWrites.Add(relationship);
                    return;
                case CreateEntityInstance or ConditionalEffect or CompositeEffect or ForEachEffect:
                    // A branch, block or loop: FlattenEffects yields its children after it.
                    return;
                case AssignEffect:
                default:
                    SubscriptionsOpaque = true;
                    return;
            }
        }

        /// <summary>Every relationship of this entity: what a callee on a related record can change.</summary>
        public IEnumerable<string> Relationships => Entity.Navigations.Select(n => n.Name);

        public Entity Entity { get; }

        public bool IsState(string name) => _state.Contains(name);

        /// <summary>Inlines named policy references (a bare name that is a policy and not a property), so the
        /// state they read is visible; a reference cycle is left as is.</summary>
        public DomainExpression Expand(DomainExpression expression) => Expand(expression, []);

        private DomainExpression Expand(DomainExpression expression, HashSet<string> active) {
            if (expression is PropertyAccess property && !_state.Contains(property.Name)
                && _policies.TryGetValue(property.Name, out var policy) && active.Add(policy.Name)) {
                try {
                    return Expand(policy.Expression, active);
                }
                finally {
                    active.Remove(policy.Name);
                }
            }
            return Rebuild.Map(expression, child => Expand(child, active)) ?? expression;
        }

        /// <summary>The state names an expression reads on this entity: properties, and the relationship a
        /// quantifier, navigation or owned access reads. A quantifier body reads the related entity, not this one.</summary>
        public HashSet<string> Reads(DomainExpression expression) {
            var names = new HashSet<string>(StringComparer.Ordinal);
            Collect(expression);
            return names;

            void Collect(DomainExpression current) {
                switch (current) {
                    case PropertyAccess property:
                        if (_state.Contains(property.Name))
                            names.Add(property.Name);
                        return;
                    case AnyExpr any:
                        names.Add(any.RelationshipName);
                        return;
                    case AllExpr all:
                        names.Add(all.RelationshipName);
                        return;
                    case NoneExpr none:
                        names.Add(none.RelationshipName);
                        return;
                    case CountExpr count:
                        names.Add(count.RelationshipName);
                        return;
                    case SumExpr sum:
                        names.Add(sum.RelationshipName);
                        return;
                    case RelationshipNavigation navigation:
                        names.Add(navigation.RelationshipName);
                        return;
                    case OwnedAccess owned:
                        names.Add(owned.OwnedName);
                        return;
                    default:
                        foreach (var child in current.Children.OfType<DomainExpression>())
                            Collect(child);
                        return;
                }
            }
        }
    }

    /// <summary>
    /// What an action body does to its own entity, read for the post-state: <see cref="Assigned"/> is the
    /// substitution of its top-level straight-line assigns (each value rewritten in terms of the pre-state);
    /// <see cref="Dirty"/> is every state name written some other way (a branch, a loop, a create into a
    /// relationship, an assign whose value cannot be substituted). <see cref="Opaque"/> means a write the walk cannot
    /// name (an invoke, a link, a stage entry or exit block), so nothing about the post-state is known.
    /// </summary>
    private sealed class EffectSummary {
        public Dictionary<string, DomainExpression> Assigned { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Dirty { get; } = new(StringComparer.Ordinal);
        public bool Opaque { get; private set; }
        public bool StraightLine { get; private set; } = true;
        public string? Destination { get; private set; }
        public bool TransitionUncertain { get; private set; }

        public static EffectSummary Of(IReadOnlyList<Effect> effects, EntityScope scope, Stage? sourceStage) {
            var summary = new EffectSummary();
            foreach (var effect in effects)
                summary.Top(effect, scope, sourceStage);
            return summary;
        }

        private void Top(Effect effect, EntityScope scope, Stage? sourceStage) {
            switch (effect) {
                case AssignEffect { Target: PropertyAccess target } assign:
                    if (SafeValue(assign.Value, scope)
                        && !scope.Reads(assign.Value).Overlaps(Dirty)
                        && Substitution.Apply(scope.Expand(assign.Value), Assigned, scope) is { } value) {
                        Assigned[target.Name] = value;
                    }
                    else {
                        Assigned.Remove(target.Name);
                        Dirty.Add(target.Name);
                        StraightLine = false;
                    }
                    return;
                case StageTransitionEffect transition:
                    if (Destination is not null)
                        TransitionUncertain = true;
                    Destination = transition.TargetStage.StageName;
                    var targetStage = scope.Entity.Stages.FirstOrDefault(s =>
                        string.Equals(s.Name, transition.TargetStage.StageName, StringComparison.Ordinal));
                    var exits = sourceStage is null
                        ? scope.Entity.Stages.Any(s => s.OnExitEffects.Count > 0)
                        : sourceStage.OnExitEffects.Count > 0;
                    if (exits || targetStage is null || targetStage.OnEntryEffects.Count > 0)
                        MarkOpaque();
                    return;
                default:
                    StraightLine = false;
                    Nested(effect, scope);
                    return;
            }
        }

        private void Nested(Effect effect, EntityScope scope) {
            switch (effect) {
                case AssignEffect assign:
                    if (assign.Target is PropertyAccess property) {
                        Assigned.Remove(property.Name);
                        Dirty.Add(property.Name);
                    }
                    else {
                        MarkOpaque();
                    }
                    return;
                case CreateEntityInRelationshipEffect createIn:
                    Dirty.Add(createIn.RelationshipName);
                    RelatedWrite(scope);
                    return;
                case CreateEntityInstance create:
                    if (create.RelationshipName is { } relationship)
                        Dirty.Add(relationship);
                    RelatedWrite(scope);
                    return;
                case InvokeActionEffect { TargetRelationship: not null }:
                case ForEachInvokeEffect:
                    // M1: a callee on a related record cannot write this entity's properties, but it can change what
                    // this entity's relationships hold, and fire this entity's own handlers.
                    Dirty.UnionWith(scope.Relationships);
                    RelatedWrite(scope);
                    return;
                case LinkEffect link:
                    Dirty.Add(link.RelationshipName);
                    return;
                case UnlinkEffect unlink:
                    Dirty.Add(unlink.RelationshipName);
                    return;
                case StageTransitionEffect:
                    TransitionUncertain = true;
                    MarkOpaque();
                    return;
                case ConditionalEffect conditional:
                    foreach (var inner in conditional.ThenEffects)
                        Nested(inner, scope);
                    foreach (var inner in conditional.ElseEffects ?? [])
                        Nested(inner, scope);
                    return;
                case CompositeEffect composite:
                    foreach (var inner in composite.Effects)
                        Nested(inner, scope);
                    return;
                case ForEachEffect loop:
                    foreach (var inner in loop.Body)
                        Nested(inner, scope);
                    return;
                default:
                    // A self-invoke: the callee can write anything on this record.
                    MarkOpaque();
                    return;
            }
        }

        /// <summary>A write on a related record (a create, an invoke) can fire this entity's own handlers.</summary>
        private void RelatedWrite(EntityScope scope) {
            if (scope.SubscriptionsOpaque) {
                MarkOpaque();
                return;
            }
            foreach (var name in scope.SubscriptionWrites) {
                Assigned.Remove(name);
                Dirty.Add(name);
            }
        }

        private void MarkOpaque() {
            Opaque = true;
            StraightLine = false;
        }

        /// <summary>A value whose pre-state rewrite evaluates like the original: no division (a hoisted divide
        /// could fail before the effects), no clock or library node, nothing the substitution does not rebuild.</summary>
        private static bool SafeValue(DomainExpression value, EntityScope scope) => value switch {
            Literal or ParameterAccess => true,
            PropertyAccess => true,
            MemberAccess member => member.Target is ParameterAccess,
            Add add => SafeValue(add.Left, scope) && SafeValue(add.Right, scope),
            Subtract sub => SafeValue(sub.Left, scope) && SafeValue(sub.Right, scope),
            Multiply mul => SafeValue(mul.Left, scope) && SafeValue(mul.Right, scope),
            Negate negate => SafeValue(negate.Operand, scope),
            Not neg => SafeValue(neg.Operand, scope),
            And conj => SafeValue(conj.Left, scope) && SafeValue(conj.Right, scope),
            Or disj => SafeValue(disj.Left, scope) && SafeValue(disj.Right, scope),
            Comparison comparison => SafeValue(comparison.Left, scope) && SafeValue(comparison.Right, scope),
            _ => false,
        };
    }

    /// <summary>Replaces each read of an assigned property (outside quantifier bodies, which read the related
    /// entity) with its assigned pre-state value. Null when an assigned property is read under a node the
    /// rewrite does not rebuild.</summary>
    internal static class Substitution {
        public static DomainExpression? Apply(
            DomainExpression expression, IReadOnlyDictionary<string, DomainExpression> assigned, EntityScope scope) {
            if (assigned.Count == 0)
                return expression;
            var failed = false;
            var result = Visit(expression);
            return failed ? null : result;

            DomainExpression Visit(DomainExpression current) {
                if (current is PropertyAccess property)
                    return assigned.TryGetValue(property.Name, out var value) ? value : current;
                if (current is AnyExpr or AllExpr or NoneExpr or CountExpr or SumExpr or RelationshipNavigation or OwnedAccess)
                    return current;
                if (Rebuild.Map(current, Visit) is { } rebuilt)
                    return rebuilt;
                // A library node rebuilds itself (MapChildren); one that does not cannot carry a substitution.
                var mapped = current.MapChildren(Visit);
                if (!ReferenceEquals(mapped, current))
                    return mapped;
                if (scope.Reads(current).Overlaps(assigned.Keys))
                    failed = true;
                return current;
            }
        }
    }

    /// <summary>Rebuilds the core expression nodes with mapped children, keeping each node's identity so its analysis
    /// metadata still applies; null for any other node.</summary>
    internal static class Rebuild {
        public static DomainExpression? Map(DomainExpression expression, Func<DomainExpression, DomainExpression> map) =>
            expression switch {
                PropertyAccess or ParameterAccess or Literal => expression,
                And conj => conj with { Id = conj.Id, Left = map(conj.Left), Right = map(conj.Right) },
                Or disj => disj with { Id = disj.Id, Left = map(disj.Left), Right = map(disj.Right) },
                Not neg => neg with { Id = neg.Id, Operand = map(neg.Operand) },
                Comparison comparison => comparison with {
                    Id = comparison.Id,
                    Left = map(comparison.Left),
                    Right = map(comparison.Right),
                },
                Add add => add with { Id = add.Id, Left = map(add.Left), Right = map(add.Right) },
                Subtract sub => sub with { Id = sub.Id, Left = map(sub.Left), Right = map(sub.Right) },
                Multiply mul => mul with { Id = mul.Id, Left = map(mul.Left), Right = map(mul.Right) },
                Negate negate => negate with { Id = negate.Id, Operand = map(negate.Operand) },
                Exists exists => exists with { Id = exists.Id, Target = map(exists.Target) },
                NotExists notExists => notExists with { Id = notExists.Id, Target = map(notExists.Target) },
                MemberAccess member => member with { Id = member.Id, Target = map(member.Target) },
                FunctionCall call => call.MapChildren(map),
                _ => null,
            };
    }

    /// <summary>Folds Boolean literals through <c>not</c>/<c>and</c>/<c>or</c> and literal-only comparisons.</summary>
    internal static class Simplifier {
        public static DomainExpression Simplify(DomainExpression expression) {
            switch (expression) {
                case Not neg: {
                        var operand = Simplify(neg.Operand);
                        return operand is Literal { Value: bool b } ? new Literal(!b) : neg with { Id = neg.Id, Operand = operand };
                    }
                case And conj: {
                        var left = Simplify(conj.Left);
                        var right = Simplify(conj.Right);
                        if (left is Literal { Value: false } || right is Literal { Value: false }) return new Literal(false);
                        if (left is Literal { Value: true }) return right;
                        if (right is Literal { Value: true }) return left;
                        return conj with { Id = conj.Id, Left = left, Right = right };
                    }
                case Or disj: {
                        var left = Simplify(disj.Left);
                        var right = Simplify(disj.Right);
                        if (left is Literal { Value: true } || right is Literal { Value: true }) return new Literal(true);
                        if (left is Literal { Value: false }) return right;
                        if (right is Literal { Value: false }) return left;
                        return disj with { Id = disj.Id, Left = left, Right = right };
                    }
                case Comparison comparison: {
                        var folded = comparison with {
                            Id = comparison.Id,
                            Left = Simplify(comparison.Left),
                            Right = Simplify(comparison.Right),
                        };
                        return FactSet.FoldLiteralComparison(folded) is { } truth ? new Literal(truth) : folded;
                    }
                default:
                    return Rebuild.Map(expression, Simplify) ?? expression;
            }
        }
    }

    /// <summary>
    /// Known truths of Boolean atoms (any non-connective condition, compared structurally), asserted from requires
    /// and decided with Kleene logic. An atom with no fact is <see cref="Truth.Unknown"/>.
    /// </summary>
    internal sealed class FactSet {
        private readonly Dictionary<DomainExpression, bool> _atoms;

        public FactSet() => _atoms = new Dictionary<DomainExpression, bool>(StructuralComparer.Instance);

        private FactSet(Dictionary<DomainExpression, bool> atoms) =>
            _atoms = new Dictionary<DomainExpression, bool>(atoms, StructuralComparer.Instance);

        public FactSet Clone() => new(_atoms);

        public FactSet Without(Func<DomainExpression, bool> drop) {
            var copy = Clone();
            foreach (var atom in _atoms.Keys.Where(drop).ToList())
                copy._atoms.Remove(atom);
            return copy;
        }

        public void Assert(DomainExpression condition, bool value = true) {
            switch (condition) {
                case Not neg:
                    Assert(neg.Operand, !value);
                    return;
                case And conj when value:
                    Assert(conj.Left, true);
                    Assert(conj.Right, true);
                    return;
                case Or disj when !value:
                    Assert(disj.Left, false);
                    Assert(disj.Right, false);
                    return;
                case And or Or or Literal:
                    return;
                case Comparison { Kind: ComparisonKind.NotEqual } notEqual:
                    Record(notEqual with { Kind = ComparisonKind.Equal }, !value);
                    return;
                default:
                    Record(condition, value);
                    return;
            }
        }

        private void Record(DomainExpression atom, bool value) {
            // A contradictory pair is DMCS001's finding; keep the first so nothing here claims either.
            _atoms.TryAdd(atom, value);
        }

        public Truth Decide(DomainExpression condition) {
            switch (condition) {
                case Literal { Value: bool b }:
                    return b ? Truth.True : Truth.False;
                case Not neg:
                    return Negation(Decide(neg.Operand));
                case And conj: {
                        var left = Decide(conj.Left);
                        var right = Decide(conj.Right);
                        return left == Truth.False || right == Truth.False ? Truth.False
                            : left == Truth.True && right == Truth.True ? Truth.True : Truth.Unknown;
                    }
                case Or disj: {
                        var left = Decide(disj.Left);
                        var right = Decide(disj.Right);
                        return left == Truth.True || right == Truth.True ? Truth.True
                            : left == Truth.False && right == Truth.False ? Truth.False : Truth.Unknown;
                    }
                case Comparison comparison: {
                        if (FoldLiteralComparison(comparison) is { } folded)
                            return folded ? Truth.True : Truth.False;
                        if (comparison.Kind == ComparisonKind.NotEqual)
                            return Negation(Lookup(comparison with { Kind = ComparisonKind.Equal }));
                        return Lookup(comparison);
                    }
                default:
                    return Lookup(condition);
            }
        }

        private Truth Lookup(DomainExpression atom) =>
            _atoms.TryGetValue(atom, out var value) ? (value ? Truth.True : Truth.False) : Truth.Unknown;

        private static Truth Negation(Truth truth) => truth switch {
            Truth.True => Truth.False,
            Truth.False => Truth.True,
            _ => Truth.Unknown,
        };

        /// <summary>A comparison of two literals: numbers by exact value, any other pair by equality only.</summary>
        internal static bool? FoldLiteralComparison(Comparison comparison) {
            if (comparison.Left is not Literal left || comparison.Right is not Literal right)
                return null;
            if (ExactNumber.TryFrom(left.Value)?.ToDecimal() is { } l && ExactNumber.TryFrom(right.Value)?.ToDecimal() is { } r) {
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
            if (left.Value is null || right.Value is null || left.Value.GetType() != right.Value.GetType())
                return null;
            return comparison.Kind switch {
                ComparisonKind.Equal => Equals(left.Value, right.Value),
                ComparisonKind.NotEqual => !Equals(left.Value, right.Value),
                _ => null,
            };
        }

        private sealed class StructuralComparer : IEqualityComparer<DomainExpression> {
            public static readonly StructuralComparer Instance = new();
            public bool Equals(DomainExpression? x, DomainExpression? y) =>
                ReferenceEquals(x, y) || (x is not null && y is not null && DomainExpressionStructuralComparer.Equal(x, y));
            public int GetHashCode(DomainExpression obj) => DomainExpressionStructuralComparer.Hash(obj);
        }
    }
}