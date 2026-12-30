using System.Collections.Immutable;

using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;
using Add = Poly.DomainModeling.Ontology.Add;
using And = Poly.DomainModeling.Ontology.And;
using Divide = Poly.DomainModeling.Ontology.Divide;
using Multiply = Poly.DomainModeling.Ontology.Multiply;
using Negate = Poly.DomainModeling.Ontology.Negate;
using Not = Poly.DomainModeling.Ontology.Not;
using Or = Poly.DomainModeling.Ontology.Or;
using Subtract = Poly.DomainModeling.Ontology.Subtract;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// A postcondition an effect must respect: assigning to <see cref="TargetProperty"/>
/// must satisfy <see cref="Constraints"/>; <see cref="Value"/> is the abstract value
/// the effect's expression can produce in this stage context. <see cref="ValueRange"/>
/// is that value's numeric envelope, when statically known. <see cref="DeclaringAction"/>
/// is the action whose body contains the effect — it differs from the context action for
/// call-chain postconditions.
/// </summary>
public sealed record EffectPostcondition(
    Node Effect,
    string TargetProperty,
    IReadOnlyList<Constraint> Constraints,
    AbstractValue Value,
    Action DeclaringAction) {
    /// <summary>The value's numeric range, when the value carries one.</summary>
    public ValueRange? ValueRange => Value.NumericRange;
}

/// <summary>
/// A create or create-in initializer's abstract value in one stage context: <see cref="Initializer"/>'s expression
/// evaluated in the creating action's environment at the create (guards, branch conditions and earlier assigns
/// applied), in the creator's scope. <see cref="DeclaringAction"/> is the action whose body holds the create.
/// </summary>
public sealed record InitializerValue(PropertyBinding Initializer, AbstractValue Value, Action DeclaringAction) {
    /// <summary>The value's numeric range, when the value carries one.</summary>
    public ValueRange? ValueRange => Value.NumericRange;
}

/// <summary>The additive invariant picture for an action in ONE stage context.</summary>
public sealed record ActionStageInvariant(
    string? StageName,
    IReadOnlyList<Policy> Preconditions,
    IReadOnlyDictionary<string, ValueRange?> NarrowedRanges,
    IReadOnlyDictionary<string, IReadOnlyList<Constraint>> MergedConstraints,
    IReadOnlyList<EffectPostcondition> Postconditions) {
    /// <summary>The values of the action's own create and create-in initializers in this context. An initializer
    /// with no entry here (a create in a loop body, or after an effect the flow does not model) is judged against
    /// declared ranges.</summary>
    public IReadOnlyList<InitializerValue> InitializerValues { get; init; } = [];
}

/// <summary>Per-action invariant metadata: one <see cref="ActionStageInvariant"/> per stage
/// the action is valid in.</summary>
public sealed record ActionInvariantMetadata(
    IReadOnlyList<ActionStageInvariant> StageContexts) : IAnalysisMetadata;

/// <summary>
/// Publishes <see cref="ActionInvariantMetadata"/> per action using the unified abstract
/// interpretation model: an <see cref="AbstractValue"/> per symbol, refined by preconditions
/// (guards, if-conditions, callers, where-filters), composed through expressions via
/// <see cref="Eval"/>, and stepped through effects via <see cref="ApplyEffects"/>.
/// </summary>
internal sealed class EffectInvariantAnalyzer : INodeAnalyzer {
    public const string Id = "DomainEffectInvariant";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {

        if (node is Domain domain) {
            var axes = new DomainGuardAxes(TypeModelOf(context, domain), domain);
            var walks = new EffectWalkCache();
            foreach (var (entity, action) in ActionsCalleesFirst(domain))
                Publish(context, action, entity, domain, axes, walks);
            return;
        }

        this.AnalyzeChildren(context, node);
    }

    /// <summary>
    /// The domain type model this pass reads integrality from: <see cref="DomainTypeModelMetadata"/>, stamped on the
    /// <see cref="Domain"/> node by the <c>DomainExpressionType</c> pass, which runs before this one (<c>CorePasses</c>
    /// order). An absent stamp is a wrong pass order: this fails closed rather than treat every axis as non-integral.
    /// </summary>
    private static DomainTypeModel TypeModelOf(AnalysisContext context, Domain domain) =>
        context.GetMetadata<DomainTypeModelMetadata>(domain)?.Model
        ?? throw new InvalidOperationException(
            $"The {Id} pass reads {nameof(DomainTypeModelMetadata)} on domain '{domain.Name}', which the " +
            $"{ExpressionTypeAnalyzer.Id} pass stamps; it is absent, so that pass did not run before this one.");

    /// <summary>What a guard needs to know about one entity's properties: which hold integers (a strict bound on one
    /// is exact) and which are optional (a guard that also holds for a null value cannot empty one).</summary>
    internal sealed record GuardAxes(IReadOnlySet<string> Integral, IReadOnlySet<string> Optional);

    /// <summary>The <see cref="GuardAxes"/> of each entity, computed once per entity from the domain type model:
    /// integral is <see cref="NumericKind.Integer64"/>. A guard narrows an environment with the axes of the entity
    /// that environment belongs to, so a callee's guard uses the callee entity's.</summary>
    private sealed class DomainGuardAxes(DomainTypeModel model, Domain domain) {
        private readonly Dictionary<Entity, GuardAxes> _byEntity = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Action, GuardAxes> _parameterAxesByAction = new(ReferenceEqualityComparer.Instance);

        public GuardAxes For(Entity entity, Action? action = null) {
            var axes = ForEntity(entity);
            return action is null || action.Parameters.Count == 0
                ? axes
                : Combined(entity, action, axes, ForParameters(action));
        }

        private GuardAxes ForEntity(Entity entity) {
            if (_byEntity.TryGetValue(entity, out var axes)) return axes;
            var effective = DirectRelationshipFacts.GetProperties(domain, entity);
            axes = new GuardAxes(
                effective.Where(p => model.KindOf(model.OfProperty(p)) == NumericKind.Integer64)
                    .Select(p => p.Name).ToHashSet(StringComparer.Ordinal),
                effective.Where(p => !EntityStructureAnalyzer.IsRequired(p))
                    .Select(p => p.Name).ToHashSet(StringComparer.Ordinal));
            _byEntity[entity] = axes;
            return axes;
        }

        private GuardAxes ForParameters(Action action) {
            if (_parameterAxesByAction.TryGetValue(action, out var axes)) return axes;
            axes = new GuardAxes(
                action.Parameters.Where(p => model.KindOf(model.OfProperty(p)) == NumericKind.Integer64)
                    .Select(p => p.Name).ToHashSet(StringComparer.Ordinal),
                action.Parameters.Where(p => !EntityStructureAnalyzer.IsRequired(p))
                    .Select(p => p.Name).ToHashSet(StringComparer.Ordinal));
            _parameterAxesByAction[action] = axes;
            return axes;
        }

        private GuardAxes Combined(Entity entity, Action action, GuardAxes entityAxes, GuardAxes parameterAxes) {
            var integral = entityAxes.Integral.Concat(parameterAxes.Integral).ToHashSet(StringComparer.Ordinal);
            // A name shared by a property and a parameter resolves to the parameter, so when their types disagree on
            // integrality neither scope's strict-bound exactness may be assumed: fall back to the inclusive rule.
            foreach (var parameter in action.Parameters) {
                if (!EffectiveProperties(domain, entity).Any(p => string.Equals(p.Name, parameter.Name, StringComparison.Ordinal)))
                    continue;
                if (!(entityAxes.Integral.Contains(parameter.Name) && parameterAxes.Integral.Contains(parameter.Name)))
                    integral.Remove(parameter.Name);
            }
            return new GuardAxes(
                integral,
                entityAxes.Optional.Concat(parameterAxes.Optional).ToHashSet(StringComparer.Ordinal));
        }
    }

    /// <summary>The result of stepping one action's body for one entry state: the postconditions and untrusted-write
    /// positions it recorded, the properties its effects actually changed (with the final values), the actions it
    /// entered, and whether the walk still trusted it. Postconditions hold values computed under the entry state, so
    /// an outcome is reusable only for an equal entry state (see <see cref="EffectWalkKey"/>). Only the entries the
    /// effects rewrote are carried back, so the callee's guard refinements stay in the callee, exactly as a fresh
    /// merge does; the entered actions let a replay refuse a stack that a fresh walk would have cut as a cycle.</summary>
    private sealed record WalkOutcome(
        EffectPostcondition[] Posts,
        Dictionary<string, AbstractValue> Changes,
        bool FinalTrusted,
        int[] UntrustedOffsets,
        ImmutableHashSet<Action> Entered);

    /// <summary>A structural snapshot of an environment or parameter map. Values are immutable, so the snapshot holds
    /// them by reference, but equality compares their constraints semantically: every walk clones the dictionary and
    /// refines its entries into new instances with fresh constraint node ids, so reference equality (or record
    /// equality that includes <see cref="Node.Id"/>) would never describe the same entry state. Equality is a
    /// one-to-one match on <see cref="ConstraintMerge.Identical"/>, and <see cref="GetHashCode"/> combines each
    /// constraint's <see cref="ConstraintMerge.SemanticHashCode"/> order-independently so equal entries hash equal.</summary>
    internal sealed class EnvFingerprint : IEquatable<EnvFingerprint> {
        private readonly (string Name, AbstractValue Value)[] _entries;

        private EnvFingerprint((string Name, AbstractValue Value)[] entries) => _entries = entries;

        public static EnvFingerprint Of(IReadOnlyDictionary<string, AbstractValue>? env) =>
            new(env is null
                ? []
                : env.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => (kv.Key, kv.Value)).ToArray());

        public bool Equals(EnvFingerprint? other) {
            if (other is null || _entries.Length != other._entries.Length) return false;
            for (var i = 0; i < _entries.Length; i++)
                if (!string.Equals(_entries[i].Name, other._entries[i].Name, StringComparison.Ordinal)
                    || !ValueEquals(_entries[i].Value, other._entries[i].Value))
                    return false;
            return true;
        }

        public override bool Equals(object? obj) => Equals(obj as EnvFingerprint);

        public override int GetHashCode() {
            var hash = new HashCode();
            foreach (var (name, value) in _entries) {
                hash.Add(name, StringComparer.Ordinal);
                hash.Add(value.Unsatisfiable);
                hash.Add(value.Constraints.Count);
                var constraints = 0;
                foreach (var constraint in value.Constraints)
                    constraints = unchecked(constraints + ConstraintMerge.SemanticHashCode(constraint));
                hash.Add(constraints);
            }
            return hash.ToHashCode();
        }

        internal static bool ValueEquals(AbstractValue left, AbstractValue right) {
            if (ReferenceEquals(left, right)) return true;
            if (left.Unsatisfiable != right.Unsatisfiable) return false;
            if (left.Constraints.Count != right.Constraints.Count) return false;
            if (left.Constraints.Count == 0) return true;
            var matched = new bool[right.Constraints.Count];
            foreach (var constraint in left.Constraints) {
                var found = false;
                for (var i = 0; i < right.Constraints.Count; i++) {
                    if (matched[i] || !ConstraintMerge.Identical(constraint, right.Constraints[i])) continue;
                    matched[i] = true;
                    found = true;
                    break;
                }
                if (!found) return false;
            }
            return true;
        }
    }

    /// <summary>One action entered with one caller environment. Every part of the entry state the walk reads is in the
    /// key: the action, its entity and current stage, the guard set (a second walk narrows callees by preconditions
    /// only), the flow's trust, the caller's environment, and the callee's ACTUAL argument values. The caller's own
    /// parameter map is not needed: an argument expression is evaluated in the caller's scope, so its value is the
    /// only thing the callee reads.</summary>
    private readonly record struct EffectWalkKey(
        Action Target, Entity Entity, string? Stage, bool PreconditionGuardsOnly, bool Trusted,
        EnvFingerprint Caller, EnvFingerprint Arguments);

    /// <summary>
    /// Per-domain memo of action walks, created once with <see cref="DomainGuardAxes"/> and shared by every root
    /// action's publish. Without it each action re-walks every shared callee, so a chain of N invoking actions costs
    /// N + (N-1) + ... steps and a long chain takes quadratic time. An entry is stored only when its walk never
    /// refused to re-enter an action already on the stack (<see cref="WalkTrust.CycleHits"/>), and a hit is used only
    /// when the entered closure it records misses the current stack (<see cref="WalkOutcome.Entered"/>). Entries are
    /// keyed by the whole entry state, not just the action, because a callee's postcondition values are narrowed by
    /// its caller's environment and arguments.
    /// </summary>
    private sealed class EffectWalkCache {
        private readonly Dictionary<EffectWalkKey, WalkOutcome> _byEntry = [];

        public bool TryGet(EffectWalkKey key, out WalkOutcome outcome) =>
            _byEntry.TryGetValue(key, out outcome!);

        public void Store(EffectWalkKey key, WalkOutcome outcome) => _byEntry[key] = outcome;
    }

    /// <summary>
    /// Union of two entered-action sets that preserves structural sharing: add the smaller set's entries into the
    /// larger persistent set, so replaying a long invoke chain copies only a path per link instead of the whole
    /// growing closure (#1125).
    /// </summary>
    private static ImmutableHashSet<Action> UnionEntered(ImmutableHashSet<Action> left, ImmutableHashSet<Action> right) {
        if (left.IsEmpty) return right;
        if (right.IsEmpty) return left;
        if (left.Count < right.Count)
            (left, right) = (right, left);
        var merged = left;
        foreach (var action in right)
            merged = merged.Add(action);
        return merged;
    }

    /// <summary>Whether any action in <paramref name="visited"/> is in <paramref name="entered"/>, probing the
    /// smaller collection's entries into the other so a deep active stack is not scanned when the closure is large.</summary>
    private static bool EntersVisited(ImmutableHashSet<Action> entered, HashSet<Action> visited) {
        if (entered.IsEmpty || visited.Count == 0)
            return false;
        if (entered.Count <= visited.Count) {
            foreach (var action in entered)
                if (visited.Contains(action))
                    return true;
            return false;
        }
        foreach (var action in visited)
            if (entered.Contains(action))
                return true;
        return false;
    }

    /// <summary>
    /// Every action of the domain ordered so a self-invoke's callee is published before its caller, in post-order
    /// over the invoke graph (a cycle keeps one arbitrary order and is cut by the walk itself). Publishing a callee
    /// first lets <see cref="Publish"/> find the callee's walk already cached when a caller reaches it, so a chain of
    /// N actions publishes in N steps at constant depth instead of re-walking its suffix from every root. The order
    /// changes no published metadata: each action's invariants depend only on the domain, not on when they are built.
    /// </summary>
    private static List<(Entity Entity, Action Action)> ActionsCalleesFirst(Domain domain) {
        var entries = new List<(Entity Entity, Action Action)>();
        foreach (var type in domain.Types) {
            if (type is not Entity entity) continue;
            foreach (var action in entity.Actions) entries.Add((entity, action));
            foreach (var stage in entity.Stages)
                foreach (var action in stage.Actions)
                    entries.Add((entity, action));
        }

        var byEntity = new Dictionary<Entity, Dictionary<string, List<int>>>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < entries.Count; i++) {
            var (entity, action) = entries[i];
            if (!byEntity.TryGetValue(entity, out var byName)) {
                byName = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                byEntity[entity] = byName;
            }
            if (!byName.TryGetValue(action.Name, out var indexes)) {
                indexes = [];
                byName[action.Name] = indexes;
            }
            indexes.Add(i);
        }

        var dependencies = new List<int>[entries.Count];
        for (var i = 0; i < entries.Count; i++) {
            var names = new List<string>();
            CollectSelfInvokeNames(entries[i].Action.Effects, names);
            var deps = new List<int>();
            foreach (var name in names)
                if (byEntity[entries[i].Entity].TryGetValue(name, out var targets))
                    foreach (var target in targets)
                        if (target != i && !deps.Contains(target))
                            deps.Add(target);
            dependencies[i] = deps;
        }

        var order = new List<(Entity Entity, Action Action)>(entries.Count);
        var state = new byte[entries.Count];
        var stack = new Stack<(int Index, int Next)>();
        for (var i = 0; i < entries.Count; i++) {
            if (state[i] != 0) continue;
            state[i] = 1;
            stack.Push((i, 0));
            while (stack.Count > 0) {
                var (index, next) = stack.Pop();
                if (next < dependencies[index].Count) {
                    stack.Push((index, next + 1));
                    var callee = dependencies[index][next];
                    if (state[callee] == 0) {
                        state[callee] = 1;
                        stack.Push((callee, 0));
                    }
                }
                else {
                    state[index] = 2;
                    order.Add(entries[index]);
                }
            }
        }
        return order;
    }

    /// <summary>The action names this body self-invokes, looking through branches, composites and loop bodies; a
    /// cross-entity invoke is not an edge in this entity's publication order.</summary>
    private static void CollectSelfInvokeNames(IReadOnlyList<Effect> effects, List<string> names) {
        foreach (var effect in effects) {
            switch (effect) {
                case InvokeActionEffect { TargetRelationship: null } invoke:
                    names.Add(invoke.ActionName);
                    break;
                case ConditionalEffect conditional:
                    CollectSelfInvokeNames(conditional.ThenEffects, names);
                    if (conditional.ElseEffects is not null)
                        CollectSelfInvokeNames(conditional.ElseEffects, names);
                    break;
                case CompositeEffect composite:
                    CollectSelfInvokeNames(composite.Effects, names);
                    break;
                case ForEachEffect loop:
                    CollectSelfInvokeNames(loop.Body, names);
                    break;
            }
        }
    }

    private static void Publish(
        AnalysisContext context, Action action, Entity entity, Domain domain, DomainGuardAxes axes,
        EffectWalkCache walks) {
        var contexts = new List<ActionStageInvariant>();
        foreach (var (stageName, stage) in ValidStages(action, entity)) {
            var preconditions = CollectPreconditions(action, entity, stage);
            var guards = PolicyGuardFacts.Guards(action, stage);
            var actionAxes = axes.For(entity, action);
            var conflicts = new List<RelationConflict>();
            var (env, paramEnv) = BuildInitialScopes(entity, action, guards, actionAxes, domain, conflicts);
            var scalarEnv = conflicts.Count == 0
                ? env
                : BuildInitialScopes(entity, action, guards, actionAxes, domain, relations: false).Env;
            ReportUnsatisfiablePreconditions(context, action, stageName, env, scalarEnv, conflicts);
            var narrowed = env.ToDictionary(kv => kv.Key, kv => kv.Value.NumericRange, StringComparer.Ordinal);
            var merged = env.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<Constraint>)kv.Value.Constraints, StringComparer.Ordinal);
            var postconditions = new List<EffectPostcondition>();
            // Call-stack scoped: an action is in the set only while its walk is on the stack.
            var visited = new HashSet<Action>(ReferenceEqualityComparer.Instance) { action };
            var flow = new WalkTrust(action, preconditionGuardsOnly: false, walks);
            ApplyEffects(action.Effects, entity, action, env, paramEnv, visited, postconditions, flow, domain, stageName, axes);
            if (flow.UntrustedWrites.Count > 0)
                JudgeUntrustedWritesByPreconditions(action, entity, stage, stageName, domain, axes, walks, postconditions, flow.UntrustedWrites);
            contexts.Add(new ActionStageInvariant(stageName, preconditions, narrowed, merged, postconditions) {
                InitializerValues = flow.Values,
            });
        }
        context.SetMetadata(action, new ActionInvariantMetadata(contexts));
    }

    /// <summary>
    /// An assign the walk records where it no longer models the instance (<see cref="WalkTrust.Trusted"/> false:
    /// after a loop, a transition, a cross-entity invoke, ...) takes its value from a second walk over the guards
    /// master narrowed by (<see cref="PolicyGuardFacts.PreconditionGuards"/>, callees included), so V-18's
    /// <c>require not</c> and stage-gate narrowing never compose with an untrusted effect into a new clean
    /// (#863, V-15). The walk's shape does not depend on the environment, so the two walks record the same effects
    /// in the same order; a mismatch is a broken invariant and throws.
    /// </summary>
    private static void JudgeUntrustedWritesByPreconditions(
        Action action, Entity entity, Stage? stage, string? stageName, Domain domain, DomainGuardAxes axes,
        EffectWalkCache walks, List<EffectPostcondition> postconditions, IReadOnlyList<int> untrusted) {
        var shadow = new List<EffectPostcondition>();
        var (shadowEnv, shadowParams) = BuildInitialScopes(
            entity, action, PolicyGuardFacts.PreconditionGuards(action, stage), axes.For(entity, action), domain);
        ApplyEffects(action.Effects, entity, action,
            shadowEnv, shadowParams,
            new HashSet<Action>(ReferenceEqualityComparer.Instance) { action }, shadow,
            new WalkTrust(action, preconditionGuardsOnly: true, walks), domain, stageName, axes);
        foreach (var i in untrusted) {
            if (i >= shadow.Count || !ReferenceEquals(shadow[i].Effect, postconditions[i].Effect))
                throw new InvalidOperationException(
                    $"The {Id} pass walked action '{action.Name}' twice and the walks recorded different effects.");
            postconditions[i] = postconditions[i] with { Value = shadow[i].Value };
        }
    }

    /// <summary>The stages the action is valid in: its own stage if stage-scoped, else every
    /// stage (or a single null-stage context for a no-stage entity).</summary>
    private static List<(string? StageName, Stage? Stage)> ValidStages(Action action, Entity entity) {
        foreach (var stage in entity.Stages)
            if (stage.Actions.Contains(action))
                return [(stage.Name, stage)];
        if (entity.Stages.Count == 0)
            return [(null, null)];
        return entity.Stages.Select(s => ((string?)s.Name, (Stage?)s)).ToList();
    }

    // ── Preconditions ───────────────────────────────────────────

    internal static IReadOnlyList<Policy> CollectPreconditions(Action action, Entity entity, Stage? stage) {
        return action.Policies
            .Where(p => !p.IsInlineGuard && !PolicyNegation.IsMarker(p))
            .Concat(stage?.Policies ?? [])
            .ToList();
    }

    // ── Abstract environment ────────────────────────────────────

    /// <summary>The initial abstract scopes: each property's declared constraints as an
    /// <see cref="AbstractValue"/>, each parameter's declared constraints when the action has any,
    /// both refined by every guard (<see cref="PolicyGuardFacts"/>).</summary>
    private static (Dictionary<string, AbstractValue> Env, Dictionary<string, AbstractValue>? ParamEnv)
        BuildInitialScopes(
            Entity entity, Action action, IReadOnlyList<GuardedPolicy> guards, GuardAxes axes, Domain domain,
            List<RelationConflict>? conflicts = null, bool relations = true) {
        var env = new Dictionary<string, AbstractValue>(StringComparer.Ordinal);
        foreach (var prop in EffectiveProperties(domain, entity)) {
            env[prop.Name] = AbstractValue.From(prop.Constraints);
            MemberAccessFacts.Seed(env, prop.Name, prop.Type.TypeName, domain);
        }
        Dictionary<string, AbstractValue>? paramEnv = null;
        if (action.Parameters.Count > 0) {
            paramEnv = new Dictionary<string, AbstractValue>(StringComparer.Ordinal);
            foreach (var parameter in action.Parameters) {
                paramEnv[parameter.Name] = AbstractValue.From(parameter.Constraints);
                MemberAccessFacts.Seed(paramEnv, parameter.Name, parameter.Type.TypeName, domain);
            }
        }
        foreach (var guard in guards)
            PolicyGuardFacts.Refine(env, guard, entity, args: null, instantiate: null, axes, conflicts, relations,
                paramEnv, domain);
        return (env, paramEnv);
    }

    /// <summary>A relation (<c>Start &lt; End</c>) whose refinement is what made two previously
    /// satisfiable properties unsatisfiable: one cause, reported once (#367 B-7).</summary>
    internal readonly record struct RelationConflict(string Left, string Right, RelationalOrdering Orderings);

    /// <summary>
    /// Narrows the symbols an environment mentions by a boolean condition (a guard, an if-branch, or a where-filter).
    /// With <see cref="RefineNegated"/> this is the one condition refiner: a comparison against a literal, a
    /// <c>Length(...)</c> comparison, or a comparison between two properties, <c>and</c>, <c>or</c> (the hull of the
    /// arms) and <c>not</c> (the complement). <paramref name="paramEnv"/> is the action's parameter scope, refined
    /// only when supplied (inline guards and action-body conditions, never named entity policies). Soundness
    /// contract: the refined environment never excludes a value the condition admits, so a leaf the flow does not
    /// model narrows nothing, positively or negated. A strict bound is exact on an integral axis
    /// (<see cref="GuardAxes.Integral"/>) and inclusive on any other (OQ-5). Ranges describe present values: a guard
    /// that is also true for a null optional property still narrows its present values (F4, as the else-branch does),
    /// but never empties it.
    /// </summary>
    internal static void Refine(
        Dictionary<string, AbstractValue> env, DomainExpression condition, GuardAxes axes,
        List<RelationConflict>? conflicts = null, bool relations = true,
        Dictionary<string, AbstractValue>? paramEnv = null, Domain? domain = null) {
        switch (condition) {
            case And and:
                Refine(env, and.Left, axes, conflicts, relations, paramEnv, domain);
                Refine(env, and.Right, axes, conflicts, relations, paramEnv, domain);
                return;
            case Or or:
                RefineDisjunction(env, paramEnv,
                    (arm, armParams) => Refine(arm, or.Left, axes, conflicts: null, relations: false,
                        armParams, domain),
                    (arm, armParams) => Refine(arm, or.Right, axes, conflicts: null, relations: false,
                        armParams, domain));
                return;
            case Not not:
                RefineNegated(env, not.Operand, axes, conflicts, relations, paramEnv, domain);
                return;
            case Comparison cmp:
                RefineComparison(env, cmp, negated: false, axes, conflicts, relations, paramEnv, domain);
                return;
        }
    }

    /// <summary>Narrows an environment by the negation of <paramref name="condition"/> (an else-branch, or the operand
    /// of <c>not</c>): <c>not not x</c> is <c>x</c>, <c>not (a and b)</c> is <c>not a or not b</c>, <c>not (a or b)</c>
    /// is <c>not a and not b</c>, and a comparison takes its complement kind. Same contract as <see cref="Refine"/>.</summary>
    internal static void RefineNegated(
        Dictionary<string, AbstractValue> env, DomainExpression condition, GuardAxes axes,
        List<RelationConflict>? conflicts = null, bool relations = true,
        Dictionary<string, AbstractValue>? paramEnv = null, Domain? domain = null) {
        switch (condition) {
            case Not not:
                Refine(env, not.Operand, axes, conflicts, relations, paramEnv, domain);
                return;
            case And and:
                RefineDisjunction(env, paramEnv,
                    (arm, armParams) => RefineNegated(arm, and.Left, axes, conflicts: null, relations: false,
                        armParams, domain),
                    (arm, armParams) => RefineNegated(arm, and.Right, axes, conflicts: null, relations: false,
                        armParams, domain));
                return;
            case Or or:
                RefineNegated(env, or.Left, axes, conflicts, relations, paramEnv, domain);
                RefineNegated(env, or.Right, axes, conflicts, relations, paramEnv, domain);
                return;
            case Comparison cmp:
                RefineComparison(env, cmp, negated: true, axes, conflicts, relations, paramEnv, domain);
                return;
        }
    }

    /// <summary>
    /// One comparison leaf, or its negation. A comparison is false for a null operand except <c>!=</c>, which is
    /// true, so the leaf holds for a null value exactly when it is a positive <c>!=</c> or a negated other kind. Such
    /// a leaf never empties an optional property, and a relation it records is dropped when it would contradict one:
    /// the value is then null, which a range does not describe, so neither is a contradiction.
    /// </summary>
    private static void RefineComparison(
        Dictionary<string, AbstractValue> env, Comparison cmp, bool negated, GuardAxes axes,
        List<RelationConflict>? conflicts, bool relations,
        Dictionary<string, AbstractValue>? paramEnv, Domain? domain) {
        var holdsForNull = negated != (cmp.Kind == ComparisonKind.NotEqual);
        if (TryGetRelation(cmp, out var left, out var right, out var orderings)) {
            // A property-vs-property comparison negates exactly: the ordering is trichotomous
            // (Less | Equal | Greater), so the negation is the complement of the positive orderings.
            if (!relations) return;
            var relation = negated ? RelationalOrdering.All & ~orderings : orderings;
            if (holdsForNull && (axes.Optional.Contains(left) || axes.Optional.Contains(right))) {
                var trial = CloneEnv(env);
                RefineRelation(trial, left, right, relation);
                if (!ArmIsDead(env, trial)) AdoptArm(env, trial);
                return;
            }
            RefineRelation(env, left, right, relation, conflicts);
            return;
        }
        if (TryGetLengthComparison(cmp, domain, out var lengthName, out var lengthIsParameter,
                out var lengthValue, out var lengthKind)) {
            if (!TryResolveNarrowTarget(lengthName, lengthIsParameter, env, paramEnv, out var lengthTarget, out var lengthKey))
                return;
            var currentLength = lengthTarget[lengthKey];
            var holdsForNullLength = negated
                ? !LengthComparisonHolds(0m, lengthValue, lengthKind)
                : LengthComparisonHolds(0m, lengthValue, lengthKind);
            if (negated) lengthKind = Complement(lengthKind);
            var narrowedLength = lengthKind == ComparisonKind.NotEqual
                ? NarrowLengthNotEqual(currentLength, lengthValue)
                : LengthBoundConstraint(lengthKind, lengthValue, out var impossible) is { } lengthConstraint
                    ? currentLength.Narrow(lengthConstraint)
                    : impossible ? currentLength.AsUnsatisfiable() : currentLength;
            if (narrowedLength.Unsatisfiable && !currentLength.Unsatisfiable && holdsForNullLength
                && axes.Optional.Contains(lengthKey))
                return;
            lengthTarget[lengthKey] = narrowedLength;
            return;
        }
        if (!TryGetComparisonBound(cmp, out var propName, out var isParameter, out decimal value, out var bound)) return;
        if (!TryResolveNarrowTarget(propName, isParameter, env, paramEnv, out var target, out var key)) return;
        var current = target[key];
        if (negated) bound = Complement(bound);
        var integral = axes.Integral.Contains(key);
        var narrowed = bound == ComparisonKind.NotEqual
            ? NarrowNotEqual(current, value, integral)
            : BoundConstraint(bound, value, integral) is { } narrowing ? current.Narrow(narrowing) : current;
        if (narrowed.Unsatisfiable && !current.Unsatisfiable && holdsForNull && axes.Optional.Contains(key))
            return;
        target[key] = narrowed;
    }

    /// <summary>
    /// <c>a or b</c>: each arm refines its own copy and the environment becomes their hull (lub), never one arm alone.
    /// The dead-arm and branch-join discipline of <see cref="JoinBranches"/>: an arm whose refinement turned a
    /// satisfiable symbol unsatisfiable cannot hold and is skipped; both dead leaves the incoming environment; a
    /// symbol an arm left as it came in admits every incoming value, so only symbols both arms changed are rewritten.
    /// The arms run with relations off (their callers pass <c>relations: false</c>), so no relation recorded inside an
    /// arm is kept or reported.
    /// </summary>
    private static void RefineDisjunction(
        Dictionary<string, AbstractValue> env,
        Dictionary<string, AbstractValue>? paramEnv,
        System.Action<Dictionary<string, AbstractValue>, Dictionary<string, AbstractValue>?> refineLeft,
        System.Action<Dictionary<string, AbstractValue>, Dictionary<string, AbstractValue>?> refineRight) {
        var left = CloneEnv(env);
        var leftParams = paramEnv is null ? null : CloneEnv(paramEnv);
        refineLeft(left, leftParams);
        var right = CloneEnv(env);
        var rightParams = paramEnv is null ? null : CloneEnv(paramEnv);
        refineRight(right, rightParams);
        var leftDead = ArmIsDead(env, left, paramEnv, leftParams);
        var rightDead = ArmIsDead(env, right, paramEnv, rightParams);
        if (leftDead && rightDead) return;
        if (leftDead) {
            AdoptArm(env, right);
            if (paramEnv is not null && rightParams is not null) AdoptArm(paramEnv, rightParams);
            return;
        }
        if (rightDead) {
            AdoptArm(env, left);
            if (paramEnv is not null && leftParams is not null) AdoptArm(paramEnv, leftParams);
            return;
        }
        HullInPlace(env, left, right);
        if (paramEnv is not null && leftParams is not null && rightParams is not null)
            HullInPlace(paramEnv, leftParams, rightParams);
    }

    private static void HullInPlace(
        Dictionary<string, AbstractValue> target,
        Dictionary<string, AbstractValue> left,
        Dictionary<string, AbstractValue> right) {
        foreach (var key in target.Keys.ToList()) {
            var incoming = target[key];
            if (!left.TryGetValue(key, out var fromLeft) || !right.TryGetValue(key, out var fromRight)) continue;
            if (ReferenceEquals(fromLeft, incoming) || ReferenceEquals(fromRight, incoming)) continue;
            target[key] = fromLeft.Join(fromRight);
        }
    }

    /// <summary>Finds the mutable slot a guard comparison narrows: an action parameter first (runtime parameter
    /// scope), then an entity property; an explicit <see cref="ParameterAccess"/> never falls back to a property.</summary>
    private static bool TryResolveNarrowTarget(
        string name, bool isParameter, Dictionary<string, AbstractValue> env,
        Dictionary<string, AbstractValue>? paramEnv, out Dictionary<string, AbstractValue> target, out string key) {
        if (paramEnv is not null && paramEnv.ContainsKey(name)) {
            target = paramEnv;
            key = name;
            return true;
        }
        if (!isParameter && env.ContainsKey(name)) {
            target = env;
            key = name;
            return true;
        }
        target = null!;
        key = "";
        return false;
    }

    /// <summary><c>Length(x) &lt;op&gt; literal</c> (either side order), where <c>Length</c> is the built-in and
    /// <c>x</c> names an action parameter or entity property. The bound is in <c>x</c>'s length domain.</summary>
    private static bool TryGetLengthComparison(
        Comparison cmp, Domain? domain, out string name, out bool isParameter,
        out decimal value, out ComparisonKind kind) {
        if (TryLengthOperand(cmp.Left, domain, out name, out isParameter)
            && cmp.Right is Literal { Value: not null } rightLit
            && DeclaredBound(rightLit.Value) is { } rightBound
            && SetBound(cmp.Kind, rightBound, out value, out kind))
            return true;
        if (TryLengthOperand(cmp.Right, domain, out name, out isParameter)
            && cmp.Left is Literal { Value: not null } leftLit
            && DeclaredBound(leftLit.Value) is { } leftBound
            && SetBound(Flip(cmp.Kind), leftBound, out value, out kind))
            return true;
        name = "";
        isParameter = false;
        value = 0;
        kind = default;
        return false;
    }

    private static bool TryLengthOperand(
        DomainExpression expression, Domain? domain, out string name, out bool isParameter) {
        name = "";
        isParameter = false;
        if (expression is not FunctionCall { Arguments.Count: 1 } call
            || BuiltinFunctions.Find(domain, call.Name) is not { Function: BuiltinNumericFunction.Length })
            return false;
        switch (call.Arguments[0]) {
            case PropertyAccess property:
                name = property.Name;
                return true;
            case ParameterAccess parameter:
                name = parameter.Name;
                isParameter = true;
                return true;
            case MemberAccess member when MemberAccessFacts.TryKey(member, out var memberKey, out _):
                name = memberKey;
                return true;
            default:
                return false;
        }
    }

    private static bool LengthComparisonHolds(decimal length, decimal value, ComparisonKind kind) => kind switch {
        ComparisonKind.LessThan => length < value,
        ComparisonKind.LessThanOrEqual => length <= value,
        ComparisonKind.GreaterThan => length > value,
        ComparisonKind.GreaterThanOrEqual => length >= value,
        ComparisonKind.Equal => length == value,
        ComparisonKind.NotEqual => length != value,
        _ => false,
    };

    /// <summary>
    /// The length interval a comparison implies, with one-sided bounds clamped to the exact string-length domain
    /// <c>[0, int.MaxValue]</c> and strict endpoints made exact because a length is an integer. A point equality
    /// outside that domain or a fractional length is impossible (an unreachable guard/arm). <c>!=</c> is handled by
    /// <see cref="NarrowLengthNotEqual"/> instead.
    /// </summary>
    private static LengthConstraint? LengthBoundConstraint(ComparisonKind kind, decimal value, out bool impossible) {
        impossible = false;
        decimal? min = null;
        decimal? max = null;
        switch (kind) {
            case ComparisonKind.LessThan:
                max = decimal.Ceiling(value) - 1;
                break;
            case ComparisonKind.LessThanOrEqual:
                max = decimal.Floor(value);
                break;
            case ComparisonKind.GreaterThan:
                min = decimal.Floor(value) + 1;
                break;
            case ComparisonKind.GreaterThanOrEqual:
                min = decimal.Ceiling(value);
                break;
            case ComparisonKind.Equal:
                if (value != decimal.Truncate(value)) {
                    impossible = true;
                    return null;
                }
                min = value;
                max = value;
                break;
            default:
                return null;
        }
        var lo = min ?? 0m;
        var hi = max ?? int.MaxValue;
        if (lo < 0m) lo = 0m;
        if (hi > int.MaxValue) hi = int.MaxValue;
        if (lo > int.MaxValue || hi < 0m || lo > hi) {
            impossible = true;
            return null;
        }
        return new LengthConstraint((int)lo, (int)hi);
    }

    /// <summary>Excludes one integer length from the length interval (the implicit full interval <c>[0, int.MaxValue]</c>
    /// when the value carries none): a point becomes empty, an endpoint moves inward by one, and anything else (a
    /// fractional/out-of-range value, an interior length) is not narrowed.</summary>
    private static AbstractValue NarrowLengthNotEqual(AbstractValue current, decimal value) {
        if (value != decimal.Truncate(value) || value < 0m || value > int.MaxValue) return current;
        var length = current.Constraints.OfType<LengthConstraint>().FirstOrDefault();
        var min = length?.MinLength ?? 0;
        var max = length?.MaxLength ?? int.MaxValue;
        var excluded = (int)value;
        if (excluded < min || excluded > max) return current;
        if (min == excluded && max == excluded) return current.AsUnsatisfiable();
        if (min == excluded)
            return current.Narrow(new LengthConstraint(excluded + 1, max));
        if (max == excluded)
            return current.Narrow(new LengthConstraint(min, excluded - 1));
        return current;
    }

    /// <summary>
    /// <c>x != v</c> excludes one value, which an interval can drop only at an endpoint: a point range at
    /// <paramref name="value"/> becomes empty on any axis; on an integral axis an endpoint equal to an integral
    /// <paramref name="value"/> moves inward by one. Anything else (an interior value, a decimal axis, a range
    /// open on that side) is not narrowed. <see cref="ValueRange.Above"/>/<see cref="ValueRange.Below"/> run only on
    /// the bounded receiver, where null means empty.
    /// </summary>
    private static AbstractValue NarrowNotEqual(AbstractValue current, decimal value, bool integral) {
        if (current.NumericRange is not { } range) return current;
        if (range.Min == value && range.Max == value) return current.AsUnsatisfiable();
        if (!integral || value != decimal.Truncate(value)) return current;
        ValueRange? tightened;
        if (range.Min == value) tightened = range.Above(value, integral: true);
        else if (range.Max == value) tightened = range.Below(value, integral: true);
        else return current;
        return tightened?.ToRangeConstraint() is { } narrowing ? current.Narrow(narrowing) : current.AsUnsatisfiable();
    }

    /// <summary>The comparison that holds exactly when <paramref name="kind"/> does not.</summary>
    private static ComparisonKind Complement(ComparisonKind kind) => kind switch {
        ComparisonKind.LessThan => ComparisonKind.GreaterThanOrEqual,
        ComparisonKind.LessThanOrEqual => ComparisonKind.GreaterThan,
        ComparisonKind.GreaterThan => ComparisonKind.LessThanOrEqual,
        ComparisonKind.GreaterThanOrEqual => ComparisonKind.LessThan,
        ComparisonKind.Equal => ComparisonKind.NotEqual,
        ComparisonKind.NotEqual => ComparisonKind.Equal,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "no complement for this comparison kind"),
    };

    /// <summary>A comparison between two properties (<c>Start &lt; End</c>) as the orderings the left
    /// property may have against the right one (#367 A-6).</summary>
    private static bool TryGetRelation(
        Comparison cmp, out string left, out string right, out RelationalOrdering orderings) {
        left = right = "";
        orderings = cmp.Kind switch {
            ComparisonKind.LessThan => RelationalOrdering.Less,
            ComparisonKind.LessThanOrEqual => RelationalOrdering.Less | RelationalOrdering.Equal,
            ComparisonKind.GreaterThan => RelationalOrdering.Greater,
            ComparisonKind.GreaterThanOrEqual => RelationalOrdering.Greater | RelationalOrdering.Equal,
            ComparisonKind.Equal => RelationalOrdering.Equal,
            ComparisonKind.NotEqual => RelationalOrdering.Less | RelationalOrdering.Greater,
            _ => RelationalOrdering.None,
        };
        if (orderings == RelationalOrdering.None
            || cmp.Left is not PropertyAccess l || cmp.Right is not PropertyAccess r
            || string.Equals(l.Name, r.Name, StringComparison.Ordinal))
            return false;
        left = l.Name;
        right = r.Name;
        return true;
    }

    /// <summary>Records the relation on both properties (each seen from its own side), then lets the two
    /// properties' ranges decide it: a relation no value pair can satisfy makes the symbols
    /// unsatisfiable. An undecidable relation is only recorded, never assumed true or false.</summary>
    private static void RefineRelation(
        Dictionary<string, AbstractValue> env, string left, string right, RelationalOrdering orderings,
        List<RelationConflict>? conflicts = null) {
        if (!env.TryGetValue(left, out var l) || !env.TryGetValue(right, out var r)) return;
        var wasBottom = l.Unsatisfiable || r.Unsatisfiable;
        var relation = new RelationalConstraint(right, orderings);
        l = l.Narrow(relation);
        r = r.Narrow(relation.MirroredFrom(left));
        if (!l.Unsatisfiable && !r.Unsatisfiable
            && ConstraintValidation.DecideRelation(relation, l.Range, r.Range) == ConstraintVerdict.Violated) {
            l = l.AsUnsatisfiable();
            r = r.AsUnsatisfiable();
        }
        if (!wasBottom && (l.Unsatisfiable || r.Unsatisfiable))
            conflicts?.Add(new RelationConflict(left, right, orderings));
        env[left] = l;
        env[right] = r;
    }

    /// <summary>
    /// The one-sided (or point) constraint a comparison against an exact bound implies. A strict bound goes through
    /// <see cref="ValueRange.Below"/>/<see cref="ValueRange.Above"/>: exact on an integral axis (<c>ceil(v) − 1</c>,
    /// <c>floor(v) + 1</c>), inclusive on any other, where the endpoint is the bound itself (F5, OQ-5: soundly
    /// over-approximate). The constraint carries CLR decimals (A1).
    /// </summary>
    private static RangeConstraint? BoundConstraint(ComparisonKind kind, decimal value, bool integral) => kind switch {
        ComparisonKind.LessThan => new ValueRange(null, null).Below(value, integral)?.ToRangeConstraint(),
        ComparisonKind.LessThanOrEqual => new RangeConstraint(null, value),
        ComparisonKind.GreaterThan => new ValueRange(null, null).Above(value, integral)?.ToRangeConstraint(),
        ComparisonKind.GreaterThanOrEqual => new RangeConstraint(value, null),
        ComparisonKind.Equal => new RangeConstraint(value, value),
        _ => null,
    };

    private static bool TryGetComparisonBound(
        Comparison cmp, out string propName, out bool isParameter, out decimal value, out ComparisonKind bound) {
        propName = "";
        isParameter = false;
        value = 0;
        bound = default;
        if (TryAccessName(cmp.Left, out propName, out isParameter) && cmp.Right is Literal { Value: not null } lit) {
            return DeclaredBound(lit.Value) is { } d && SetBound(cmp.Kind, d, out value, out bound);
        }
        if (cmp.Left is Literal { Value: not null } lit2 && TryAccessName(cmp.Right, out propName, out isParameter)) {
            return DeclaredBound(lit2.Value) is { } d2 && SetBound(Flip(cmp.Kind), d2, out value, out bound);
        }
        return false;
    }

    private static bool TryAccessName(DomainExpression expr, out string name, out bool isParameter) {
        switch (expr) {
            case PropertyAccess property:
                name = property.Name;
                isParameter = false;
                return true;
            case ParameterAccess parameter:
                name = parameter.Name;
                isParameter = true;
                return true;
            case MemberAccess member when MemberAccessFacts.TryKey(member, out var memberKey, out _):
                name = memberKey;
                isParameter = false;
                return true;
            default:
                name = "";
                isParameter = false;
                return false;
        }
    }

    private static ComparisonKind Flip(ComparisonKind kind) => kind switch {
        ComparisonKind.LessThan => ComparisonKind.GreaterThan,
        ComparisonKind.LessThanOrEqual => ComparisonKind.GreaterThanOrEqual,
        ComparisonKind.GreaterThan => ComparisonKind.LessThan,
        ComparisonKind.GreaterThanOrEqual => ComparisonKind.LessThanOrEqual,
        _ => kind
    };

    private static bool SetBound(ComparisonKind kind, decimal v, out decimal value, out ComparisonKind bound) {
        switch (kind) {
            case ComparisonKind.LessThan or ComparisonKind.LessThanOrEqual
                or ComparisonKind.GreaterThan or ComparisonKind.GreaterThanOrEqual
                or ComparisonKind.Equal or ComparisonKind.NotEqual:
                value = v;
                bound = kind;
                return true;
            default:
                value = v;
                bound = kind;
                return false;
        }
    }

    // ── Expression evaluation (abstract interpretation) ─────────

    /// <summary>Computes the abstract value of an expression under an environment.</summary>
    internal static AbstractValue Eval(
        DomainExpression expr, Entity entity, Action? action,
        IReadOnlyDictionary<string, AbstractValue> env,
        IReadOnlyDictionary<string, AbstractValue>? paramEnv = null,
        Entity? targetEntity = null,
        Domain? domain = null) {
        switch (expr) {
            case Literal { Value: not null } lit:
                // The literal keeps its declared bound: a long stays long, a decimal stays decimal (A1).
                return DeclaredClrBound(lit.Value) is { } declared
                    ? AbstractValue.From([new RangeConstraint(declared, declared)])
                    : AbstractValue.From(lit.Value is string s ? [new EqualityConstraint(s)] : []);
            case PropertyAccess pa:
                if (paramEnv is not null && paramEnv.TryGetValue(pa.Name, out var fromParam))
                    return fromParam.WithoutRelations();
                if (env.TryGetValue(pa.Name, out var pv)) return pv.WithoutRelations();
                // Cross-entity read: the property belongs to the target entity.
                var owner = targetEntity ?? entity;
                var prop = FindProperty(domain, owner, pa.Name);
                return prop is null ? AbstractValue.Unknown : AbstractValue.From(prop.Constraints);
            case ParameterAccess pa2:
                if (paramEnv is not null && paramEnv.TryGetValue(pa2.Name, out var bv)) return bv.WithoutRelations();
                var param = action?.Parameters.FirstOrDefault(p =>
                    string.Equals(p.Name, pa2.Name, StringComparison.Ordinal));
                return param is null ? AbstractValue.Unknown : AbstractValue.From(param.Constraints);
            case MemberAccess ma:
                if (MemberAccessFacts.TryKey(ma, out var memberKey, out _)) {
                    AbstractValue? known = null;
                    if (paramEnv is not null && paramEnv.TryGetValue(memberKey, out var fromParamMember))
                        known = fromParamMember;
                    else if (env.TryGetValue(memberKey, out var fromEnvMember))
                        known = fromEnvMember;
                    if (known is not null && !ReferenceEquals(known, AbstractValue.Unknown))
                        return known.WithoutRelations();
                    if (MemberAccessFacts.TryResolveMember(ma, entity, action, domain, out var memberInfo)
                        && memberInfo.Constraints.Count > 0)
                        return AbstractValue.From(memberInfo.Constraints);
                    return known ?? AbstractValue.Unknown;
                }
                return AbstractValue.Unknown;
            case RelationshipNavigation rn:
                // The leaf belongs to the RELATED entity, never to the caller. It is evaluated against that
                // entity's DECLARED constraints (no flow state is tracked per related entity). If the
                // relationship does not resolve to exactly one single target entity the result is Unknown.
                return ResolveSingleTarget(rn.RelationshipName, targetEntity ?? entity, domain) is { } related
                    ? Eval(rn.TargetProperty, related, null, EmptyEnv, null, null, domain)
                    : AbstractValue.Unknown;
            case Add add:
                return EvalArithmetic(add, add.Left, add.Right,
                    operand => Eval(operand, entity, action, env, paramEnv, targetEntity, domain));
            case Subtract sub:
                return EvalArithmetic(sub, sub.Left, sub.Right,
                    operand => Eval(operand, entity, action, env, paramEnv, targetEntity, domain));
            case Multiply mul:
                return EvalArithmetic(mul, mul.Left, mul.Right,
                    operand => Eval(operand, entity, action, env, paramEnv, targetEntity, domain));
            case Negate negate:
                return EvalUnary(negate, negate.Operand,
                    operand => Eval(operand, entity, action, env, paramEnv, targetEntity, domain));
            case FunctionCall call:
                return EvalCall(call, operand => Eval(operand, entity, action, env, paramEnv, targetEntity, domain), domain);
            case Divide divide:
                return EvalArithmetic(divide, divide.Left, divide.Right,
                    operand => Eval(operand, entity, action, env, paramEnv, targetEntity, domain));
            case MatchExpr match:
                return EvalMatch(match, operand => Eval(operand, entity, action, env, paramEnv, targetEntity, domain));
            default:
                return AbstractValue.Unknown;
        }
    }

    /// <summary>
    /// A built-in numeric call's abstract value (#547): only with a domain, so a declared function of the same
    /// name is known to win (<see cref="BuiltinFunctions.Find(Domain?, string)"/>), and only where
    /// <see cref="IntervalTransfers.TransferCall"/> has a sound row. No usable range is Unknown, never a guess.
    /// </summary>
    private static AbstractValue EvalCall(
        FunctionCall call, Func<DomainExpression, AbstractValue> evalOperand, Domain? domain) {
        if (domain is null
            || BuiltinFunctions.Find(domain, call.Name) is not { } builtin
            || call.Arguments.Count != builtin.Parameters.Count)
            return AbstractValue.Unknown;
        var operands = call.Arguments.Select(argument => evalOperand(argument).NumericRange).ToList();
        return IntervalTransfers.TransferCall(builtin.Function, operands)?.ToRangeConstraint() is { } range
            ? AbstractValue.From([range])
            : AbstractValue.Unknown;
    }

    private static readonly IReadOnlyDictionary<string, AbstractValue> EmptyEnv =
        new Dictionary<string, AbstractValue>(StringComparer.Ordinal);

    /// <summary>The single entity a to-one relationship of <paramref name="source"/> points at, or null when
    /// there is no domain, the relationship is unknown or declared more than once, it is to-many, or the target
    /// type is not exactly one entity. Null means the caller must answer Unknown.</summary>
    private static Entity? ResolveSingleTarget(string relationshipName, Entity source, Domain? domain) {
        if (domain is null) return null;
        var matches = source.Navigations
            .Where(r => string.Equals(r.Name, relationshipName, StringComparison.Ordinal)).Take(2).ToList();
        if (matches.Count != 1) return null;
        if (matches[0].Cardinality is not (RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne))
            return null;
        var targets = domain.Types.OfType<Entity>()
            .Where(e => string.Equals(e.Name, matches[0].Target.TypeName, StringComparison.Ordinal)).Take(2).ToList();
        return targets.Count == 1 ? targets[0] : null;
    }

    /// <summary>
    /// The one arithmetic evaluator (A4, A10): both <see cref="Eval"/> and the for-each binding walk
    /// reach it. <c>X − X</c> is 0 when both operands are structurally equal and pure — checked before
    /// any range is looked up, so an operand with no range still cancels. Otherwise each operand's
    /// interval goes through <see cref="IntervalTransfers"/>, the only arithmetic path: an operand with
    /// no range is a null interval, an unregistered node a null result, and an interval that is open on
    /// both sides carries no information (Unknown), never a <c>range(−∞, +∞)</c>.
    /// </summary>
    private static AbstractValue EvalArithmetic(
        DomainExpression node, DomainExpression left, DomainExpression right,
        Func<DomainExpression, AbstractValue> evalOperand) {
        if (node is Subtract
            && !EffectAnalyzer.HasUnmodelledOperator(left) && !EffectAnalyzer.HasUnmodelledOperator(right)
            && DomainExpressionStructuralComparer.Equal(left, right))
            return AbstractValue.From([new RangeConstraint(0m, 0m)]);
        var operands = new[] { evalOperand(left).NumericRange, evalOperand(right).NumericRange };
        return IntervalTransfers.Transfer(node, operands)?.ToRangeConstraint() is { } range
            ? AbstractValue.From([range])
            : AbstractValue.Unknown;
    }

    /// <summary>
    /// The one unary-arithmetic evaluator: the operand's interval goes through <see cref="IntervalTransfers"/>
    /// (a negated range is the swapped, sign-flipped range); an operand with no range, or a node with no
    /// row, is Unknown — never a guess.
    /// </summary>
    private static AbstractValue EvalUnary(
        DomainExpression node, DomainExpression operand, Func<DomainExpression, AbstractValue> evalOperand) =>
        IntervalTransfers.Transfer(node, [evalOperand(operand).NumericRange])?.ToRangeConstraint() is { } range
            ? AbstractValue.From([range])
            : AbstractValue.Unknown;

    /// <summary>
    /// A <c>match</c>'s interval (#608, #1040): the hull of the values it can produce, which is its
    /// arms and its required <c>else</c>. An arm with no interval — an unbounded read, a call — leaves
    /// the whole match unknown rather than guessing; an arm the analysis cannot reach still widens the
    /// hull, which is sound. The arms' conditions do not narrow it: a wider hull is never a false proof.
    /// </summary>
    private static AbstractValue EvalMatch(MatchExpr match, Func<DomainExpression, AbstractValue> eval) {
        ValueRange? hull = null;
        foreach (var arm in match.Arms.Select(a => a.Value).Append(match.Else)) {
            if (eval(arm).NumericRange is not { } range) return AbstractValue.Unknown;
            hull = hull is null ? range : hull.Join(range);
            if (hull is null) return AbstractValue.Unknown;
        }
        return hull?.ToRangeConstraint() is { } constraint ? AbstractValue.From([constraint]) : AbstractValue.Unknown;
    }

    /// <summary>A literal's numeric value exactly, or null when it is not a number or has no exact form.</summary>
    private static decimal? DeclaredBound(object? value) => ExactNumber.TryFrom(value)?.ToDecimal();

    /// <summary>A literal's declared bound as the CLR value a <see cref="RangeConstraint"/> keeps: integral
    /// numbers are <see cref="long"/>, everything else exact is <see cref="decimal"/>; never a
    /// <see cref="double"/> and never an <see cref="ExactNumber"/> (A1).</summary>
    private static object? DeclaredClrBound(object? value) => value switch {
        long or decimal => value,
        _ when DeclaredBound(value) is { } exact => exact == decimal.Truncate(exact) && exact is >= long.MinValue and <= long.MaxValue
            ? (long)exact
            : exact,
        _ => null,
    };

    // ── Effect stepping ─────────────────────────────────────────

    private static void ApplyEffects(
        IReadOnlyList<Effect> effects, Entity entity, Action action,
        Dictionary<string, AbstractValue> env,
        Dictionary<string, AbstractValue>? paramEnv,
        HashSet<Action> visited, List<EffectPostcondition> result, WalkTrust flow, Domain domain,
        string? currentStage, DomainGuardAxes axes, HashSet<string>? stageChain = null) {
        // A self-invoke steps the callee's body here (ApplyInvoke), so this walk's depth follows an invoke
        // chain (#1115): a chain deeper than the thread's stack is a typed failure, never an abort.
        ExecutionStack.Ensure();
        foreach (var effect in effects) {
            switch (effect) {
                case AssignEffect { Target: PropertyAccess target } assign: {
                        var prop = FindProperty(domain, entity, target.Name);
                        if (prop is null) break;
                        var value = Eval(assign.Value, entity, action, env, paramEnv, domain: domain);
                        // Strong update: the assigned value replaces the old one, so it is intersected with the
                        // property's DECLARED constraints, not the (possibly branch-refined) incoming value.
                        env[target.Name] = AbstractValue.From(prop.Constraints).Merge(value);
                        // Relations to the reassigned property are stale on every other symbol.
                        foreach (var key in env.Keys.ToList())
                            if (!string.Equals(key, target.Name, StringComparison.Ordinal))
                                env[key] = env[key].WithoutRelationsTo(target.Name);
                        if (!flow.Trusted) flow.UntrustedWrites.Add(result.Count);
                        result.Add(new EffectPostcondition(
                            assign, prop.Name,
                            BuildPostconditionConstraints(prop, assign.Value, action, paramEnv),
                            value,
                            action));
                        break;
                    }
                case ConditionalEffect cond:
                    var thenEnv = CloneEnv(env);
                    var thenParams = paramEnv is null ? null : CloneEnv(paramEnv);
                    Refine(thenEnv, cond.Condition, axes.For(entity, action), paramEnv: thenParams, domain: domain);
                    var thenDead = ArmIsDead(env, thenEnv, paramEnv, thenParams);
                    var trustedBefore = flow.Trusted;
                    ApplyEffects(cond.ThenEffects, entity, action, thenEnv, thenParams, visited, result, flow, domain, currentStage, axes, stageChain);
                    var thenTrusted = flow.Trusted;
                    flow.Trusted = trustedBefore;
                    Dictionary<string, AbstractValue>? elseEnv = null;
                    Dictionary<string, AbstractValue>? elseParams = null;
                    var elseDead = false;
                    if (cond.ElseEffects is not null) {
                        elseEnv = CloneEnv(env);
                        elseParams = paramEnv is null ? null : CloneEnv(paramEnv);
                        RefineNegated(elseEnv, cond.Condition, axes.For(entity, action), paramEnv: elseParams, domain: domain);
                        elseDead = ArmIsDead(env, elseEnv, paramEnv, elseParams);
                        ApplyEffects(cond.ElseEffects, entity, action, elseEnv, elseParams, visited, result, flow, domain, currentStage, axes, stageChain);
                    }
                    // Each arm is its own path: an effect the walk does not model in one arm leaves the other arm
                    // trusted, and the join is trusted only when both arms are.
                    flow.Trusted = thenTrusted && flow.Trusted;
                    JoinBranches(env, thenEnv, thenDead, elseEnv, elseDead, entity, domain,
                        paramEnv, thenParams, elseParams, action);
                    break;
                case CompositeEffect composite:
                    ApplyEffects(composite.Effects, entity, action, env, paramEnv, visited, result, flow, domain, currentStage, axes, stageChain);
                    break;
                case InvokeActionEffect invoke:
                    // A cross-entity callee can invoke back into this instance, and a callee the walk does not
                    // enter still runs: either way the environment no longer describes this instance.
                    if (!ApplyInvoke(invoke, entity, action, env, paramEnv, visited, result, flow, domain, currentStage, axes)) {
                        flow.Untrust();
                        RefreshToDeclared(env, entity, domain);
                    }
                    DropAllRelations(env);
                    break;
                case ForEachEffect fe:
                    // Zero or more iterations: the body is iterated to a sound loop fixpoint on the properties
                    // it can write (widened to their declared constraints when it does not converge quickly) and
                    // the post-loop environment merges the entry environment with that fixpoint (#863, V-15).
                    flow.Untrust();
                    ApplyLoop(fe, entity, action, env, paramEnv, visited, result, flow, domain, currentStage, axes, stageChain);
                    break;
                case ForEachInvokeEffect efe:
                    flow.Untrust();
                    ApplyForEachInvoke(efe, entity, action, env, paramEnv, visited, result, flow, domain, axes);
                    // A fan-out callee can invoke back into this instance (or create records whose handlers do),
                    // so the caller's properties may have been rewritten to any value their declarations admit.
                    RefreshToDeclared(env, entity, domain);
                    DropAllRelations(env);
                    break;
                case CreateEntityInstance create:
                    RecordInitializers(create.Initializers, entity, action, env, paramEnv, flow, domain);
                    flow.Untrust();
                    // A bare create has no link back to the creator, so it cannot rewrite the creator's
                    // properties; a create that links into a relationship can only do so through the
                    // created record's initial entry or a subscription the creator declared on it.
                    if (CreateCanReachCreator(entity, create.RelationshipName, domain)) {
                        RefreshToDeclared(env, entity, domain);
                        DropAllRelations(env);
                    }
                    break;
                case CreateEntityInRelationshipEffect createIn:
                    RecordInitializers(createIn.Initializers, entity, action, env, paramEnv, flow, domain);
                    flow.Untrust();
                    if (CreateCanReachCreator(entity, createIn.RelationshipName, domain)) {
                        RefreshToDeclared(env, entity, domain);
                        DropAllRelations(env);
                    }
                    break;
                case StageTransitionEffect transition:
                    // A transition runs the source stage's exit and the target stage's entry block; entry assigns
                    // rewrite this instance's properties, so refresh to declarations and step the entry effects.
                    flow.Untrust();
                    RefreshToDeclared(env, entity, domain);
                    DropAllRelations(env);
                    var targetStage = transition.TargetStage.StageName;
                    var chain = stageChain is null
                        ? new HashSet<string>(StringComparer.Ordinal)
                        : new HashSet<string>(stageChain, StringComparer.Ordinal);
                    if (chain.Add(targetStage))
                        ApplyStageEntry(transition, entity, action, env, paramEnv, visited, flow, domain, axes, chain);
                    break;
                default:
                    // An effect without an arm here (a link or an unlink, which analysis refuses today, or a later
                    // kind) is one the walk does not model.
                    flow.Untrust();
                    RefreshToDeclared(env, entity, domain);
                    DropAllRelations(env);
                    break;
            }
        }
    }

    /// <summary>
    /// The create initializers one stage context records for its action (#809): each one's value in the walk's
    /// environment at the create, so an initializer reads the guard, branch and assign facts an assignment reads.
    /// Only the context's own action's creates are recorded; a callee's creates are judged in the callee's context.
    /// The environment is trusted for an initializer only while every effect walked so far is one the walk models
    /// exactly (an assign, an <c>if</c>, a composite, a self-invoke it entered): after anything else, in the
    /// branch it was in and every effect after it, nothing more is recorded, and those creates are judged against
    /// declared ranges as before (lock amendments 1 and 3). Each arm of an <c>if</c> is its own path; after the
    /// <c>if</c> the flag is the conjunction of the arms, and it never turns true again further along a path. An assign
    /// recorded while it is false is listed in <see cref="UntrustedWrites"/> (see
    /// <see cref="JudgeUntrustedWritesByPreconditions"/>), whose second walk sets <see cref="PreconditionGuardsOnly"/>.
    /// </summary>
    private sealed class WalkTrust(Action root, bool preconditionGuardsOnly, EffectWalkCache cache) {
        public Action Root { get; } = root;
        public List<InitializerValue> Values { get; } = [];
        public List<int> UntrustedWrites { get; } = [];
        public bool PreconditionGuardsOnly { get; } = preconditionGuardsOnly;
        public bool Trusted { get; set; } = true;
        public EffectWalkCache Cache { get; } = cache;
        /// <summary>How often this walk has refused to re-enter an action already on its stack. An outcome computed
        /// while that number changed depended on the caller's stack, so it is not reusable by another root.</summary>
        public int CycleHits { get; private set; }
        public void NoteCycleHit() => CycleHits++;

        /// <summary>The actions entered by the walk currently being computed. A nested walk swaps in its own set and
        /// merges it back, so each <see cref="WalkOutcome"/> carries the closure it entered (including cross-entity
        /// hops) and a replay can reject a stack that closure already holds.</summary>
        public ImmutableHashSet<Action> Entered { get; set; } =
            ImmutableHashSet.Create<Action>(ReferenceEqualityComparer.Instance);
        public void Untrust() => Trusted = false;

        /// <summary>The guards a callee's entry environment is narrowed by in this walk.</summary>
        public IReadOnlyList<GuardedPolicy> CalleeGuards(Action callee) => PreconditionGuardsOnly
            ? PolicyGuardFacts.PreconditionGuards(callee, stage: null)
            : PolicyGuardFacts.Guards(callee, stage: null);
    }

    /// <summary>Properties a loop body can write, or <see cref="AllWrites"/> when some nested effect can write
    /// an unknown set (a cross-entity or fan-out invoke, a create whose handlers may fire, a transition, or an
    /// unmodelled effect). Writes reached through a self-invoke are collected from the callee's body.</summary>
    private sealed record LoopWrites(HashSet<string> Names, bool AllWrites);

    private static LoopWrites CollectLoopWrites(
        IReadOnlyList<Effect> effects, Entity entity, Domain domain, string? currentStage) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var all = false;
        Collect(effects, names, ref all, entity, domain, currentStage, new HashSet<Action>(ReferenceEqualityComparer.Instance));
        return new LoopWrites(names, all);

        static void Collect(
            IReadOnlyList<Effect> list, HashSet<string> names, ref bool all, Entity entity, Domain domain,
            string? currentStage, HashSet<Action> seen) {
            foreach (var effect in list) {
                if (all) return;
                switch (effect) {
                    case AssignEffect { Target: PropertyAccess pa }:
                        names.Add(pa.Name);
                        break;
                    case AssignEffect:
                        all = true;
                        break;
                    case ConditionalEffect cond:
                        Collect(cond.ThenEffects, names, ref all, entity, domain, currentStage, seen);
                        if (cond.ElseEffects is not null)
                            Collect(cond.ElseEffects, names, ref all, entity, domain, currentStage, seen);
                        break;
                    case CompositeEffect composite:
                        Collect(composite.Effects, names, ref all, entity, domain, currentStage, seen);
                        break;
                    case ForEachEffect nested:
                        Collect(nested.Body, names, ref all, entity, domain, currentStage, seen);
                        break;
                    case InvokeActionEffect { TargetRelationship: null } invoke:
                        var target = DomainAnalysis.FindAction(entity, invoke.ActionName, currentStage);
                        if (target is null || !seen.Add(target)) {
                            all = true;
                            break;
                        }
                        Collect(target.Effects, names, ref all, entity, domain, currentStage, seen);
                        seen.Remove(target);
                        break;
                    case InvokeActionEffect or ForEachInvokeEffect or CreateEntityInstance
                        or CreateEntityInRelationshipEffect or StageTransitionEffect:
                        all = true;
                        break;
                    default:
                        all = true;
                        break;
                }
            }
        }
    }

    /// <summary>
    /// Sound loop transfer (#863): compute the loop fixpoint for the properties the body can write and merge the
    /// entry environment into it, so zero iterations keeps the entry facts and any later iteration is judged
    /// against every value it can carry. A body that can write an unknown property, or a fixpoint that does not
    /// settle in a few rounds, widens the written properties to their declared constraints. The body is then
    /// walked once on the fixpoint with the real flow so its postconditions carry the sound values.</summary>
    private static void ApplyLoop(
        ForEachEffect loop, Entity entity, Action action,
        Dictionary<string, AbstractValue> env,
        Dictionary<string, AbstractValue>? paramEnv,
        HashSet<Action> visited, List<EffectPostcondition> result, WalkTrust flow, Domain domain,
        string? currentStage, DomainGuardAxes axes, HashSet<string>? stageChain = null) {
        var writes = CollectLoopWrites(loop.Body, entity, domain, currentStage);
        var header = CloneEnv(env);
        if (writes.AllWrites) {
            RefreshToDeclared(header, entity, domain);
        }
        else {
            // A written property may change on any iteration, so relations naming it are stale at
            // every loop header (and a written property's own relations cannot be carried either).
            foreach (var name in writes.Names) {
                foreach (var key in header.Keys.ToList()) {
                    header[key] = string.Equals(key, name, StringComparison.Ordinal)
                        ? header[key].WithoutRelations()
                        : header[key].WithoutRelationsTo(name);
                }
            }
            if (writes.Names.Count > 0) {
                const int MaxFixpointRounds = 4;
                for (var round = 0; ; round++) {
                    var bodyOut = CloneEnv(header);
                    ApplyScratchEffects(loop.Body, entity, action, bodyOut, paramEnv, visited, flow, domain, currentStage, axes, stageChain);
                    var next = CloneEnv(header);
                    var changed = false;
                    foreach (var name in writes.Names) {
                        if (!next.TryGetValue(name, out var current) || !bodyOut.TryGetValue(name, out var after))
                            continue;
                        var joined = SoundArm(current, name, entity, domain).Join(SoundArm(after, name, entity, domain));
                        if (!SameAbstractValue(current, joined)) changed = true;
                        next[name] = joined;
                    }
                    if (!changed) {
                        header = next;
                        break;
                    }
                    if (round >= MaxFixpointRounds) {
                        foreach (var name in writes.Names) {
                            if (!next.ContainsKey(name)) continue;
                            var prop = FindProperty(domain, entity, name);
                            if (prop is not null) next[name] = AbstractValue.From(prop.Constraints);
                        }
                        header = next;
                        break;
                    }
                    header = next;
                }
            }
        }

        var bodyEnv = CloneEnv(header);
        ApplyEffects(loop.Body, entity, action, bodyEnv, paramEnv, visited, result, flow, domain, currentStage, axes, stageChain);
        foreach (var key in env.Keys.ToList()) env.Remove(key);
        foreach (var (key, value) in header) env[key] = value;
        DropAllRelations(env);
    }

    /// <summary>Steps effects on a temporary environment with a scratch flow so the real outcome and flow are
    /// touched only by the final loop/entry walk.</summary>
    private static void ApplyScratchEffects(
        IReadOnlyList<Effect> effects, Entity entity, Action action,
        Dictionary<string, AbstractValue> env,
        Dictionary<string, AbstractValue>? paramEnv,
        HashSet<Action> visited, WalkTrust parentFlow, Domain domain, string? currentStage,
        DomainGuardAxes axes, HashSet<string>? stageChain = null) {
        var scratchFlow = new WalkTrust(action, parentFlow.PreconditionGuardsOnly, parentFlow.Cache) { Trusted = false };
        var scratchVisited = new HashSet<Action>(visited, ReferenceEqualityComparer.Instance);
        var scratchResult = new List<EffectPostcondition>();
        ApplyEffects(effects, entity, action, env, paramEnv, scratchVisited, scratchResult, scratchFlow, domain, currentStage, axes, stageChain);
    }

    /// <summary>Steps the target stage's entry block on the caller's environment after a transition; the entry
    /// assigns rewrite this instance's properties. Only this action's effects produce postconditions, so the
    /// entry block runs against a scratch result and flow.</summary>
    private static void ApplyStageEntry(
        StageTransitionEffect transition, Entity entity, Action action,
        Dictionary<string, AbstractValue> env,
        Dictionary<string, AbstractValue>? paramEnv,
        HashSet<Action> visited, WalkTrust flow, Domain domain, DomainGuardAxes axes,
        HashSet<string> stageChain) {
        var target = entity.Stages.FirstOrDefault(s =>
            string.Equals(s.Name, transition.TargetStage.StageName, StringComparison.Ordinal));
        if (target is null || target.OnEntryEffects.Count == 0) return;
        ApplyScratchEffects(target.OnEntryEffects, entity, action, env, paramEnv, visited, flow, domain,
            transition.TargetStage.StageName, axes, stageChain);
    }

    /// <summary>Resets every tracked property to its declared constraints, dropping any guard or flow fact a
    /// callee, handler or transition may have invalidated.</summary>
    private static void RefreshToDeclared(Dictionary<string, AbstractValue> env, Entity entity, Domain domain) {
        foreach (var key in env.Keys.ToList()) {
            var prop = FindProperty(domain, entity, key);
            env[key] = prop is null ? AbstractValue.Unknown : AbstractValue.From(prop.Constraints);
        }
    }

    private static IReadOnlyList<Property> EffectiveProperties(Domain? domain, Entity entity) =>
        domain is not null ? DirectRelationshipFacts.GetProperties(domain, entity) : entity.Properties;

    private static Property? FindProperty(Domain? domain, Entity entity, string name) =>
        domain is not null && DirectRelationshipFacts.TryGetProperty(domain, entity, name, null, out var derived)
            ? derived
            : entity.Properties.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));

    private static bool SameAbstractValue(AbstractValue left, AbstractValue right) =>
        EnvFingerprint.ValueEquals(left, right);

    /// <summary>
    /// True when creating a record through <paramref name="relationshipName"/> can run code that writes
    /// back into the creator: the creator declares a subscription on that relationship (the created
    /// record's initial stage or a replayed transition notifies it), or the created entity's entry
    /// effects can reach outside themselves (for example an invoke through its navigation back to the
    /// creator). A bare create, or one with no back link, cannot reach the creator.
    /// </summary>
    private static bool CreateCanReachCreator(Entity creator, string? relationshipName, Domain domain) {
        if (string.IsNullOrEmpty(relationshipName)) return false;
        if (creator.Subscriptions.Any(s =>
                string.Equals(s.RelationshipName, relationshipName, StringComparison.Ordinal)))
            return true;
        foreach (var stage in creator.Stages) {
            if (stage.Subscriptions.Any(s =>
                    string.Equals(s.RelationshipName, relationshipName, StringComparison.Ordinal)))
                return true;
        }
        var relationship = creator.Navigations.FirstOrDefault(r =>
            string.Equals(r.Name, relationshipName, StringComparison.Ordinal));
        if (relationship is null) return true;
        var target = domain.Types.OfType<Entity>().FirstOrDefault(e =>
            string.Equals(e.Name, relationship.Target.TypeName, StringComparison.Ordinal));
        if (target is null) return true;
        if (CreateInWiring.FilledNavigation(creator, relationship, target) is null) return false;
        var seen = new HashSet<Action>(ReferenceEqualityComparer.Instance);
        return target.Stages.Any(stage =>
            EffectsCanReachOther(stage.OnEntryEffects, target, domain, stage.Name, seen,
                new HashSet<string>(StringComparer.Ordinal) { stage.Name }));
    }

    /// <summary>Conservatively true when any effect can invoke, create, transition into, or otherwise run
    /// code on another instance; pure assignments and conditions over the entity's own properties cannot.</summary>
    private static bool EffectsCanReachOther(
        IReadOnlyList<Effect> effects, Entity entity, Domain domain, string? currentStage, HashSet<Action> seen,
        HashSet<string>? stageChain = null) {
        ExecutionStack.Ensure();
        foreach (var effect in effects) {
            switch (effect) {
                case AssignEffect:
                    break;
                case ConditionalEffect cond:
                    if (EffectsCanReachOther(cond.ThenEffects, entity, domain, currentStage, seen, stageChain)) return true;
                    if (cond.ElseEffects is not null && EffectsCanReachOther(cond.ElseEffects, entity, domain, currentStage, seen, stageChain))
                        return true;
                    break;
                case CompositeEffect composite:
                    if (EffectsCanReachOther(composite.Effects, entity, domain, currentStage, seen, stageChain)) return true;
                    break;
                case ForEachEffect loop:
                    if (EffectsCanReachOther(loop.Body, entity, domain, currentStage, seen, stageChain)) return true;
                    break;
                case InvokeActionEffect { TargetRelationship: null } invoke:
                    var target = DomainAnalysis.FindAction(entity, invoke.ActionName, currentStage);
                    if (target is null) return true;
                    if (seen.Add(target)) {
                        var reaches = EffectsCanReachOther(target.Effects, entity, domain, currentStage: null, seen, stageChain);
                        seen.Remove(target);
                        if (reaches) return true;
                    }
                    break;
                case StageTransitionEffect transition:
                    var stage = entity.Stages.FirstOrDefault(s =>
                        string.Equals(s.Name, transition.TargetStage.StageName, StringComparison.Ordinal));
                    if (stage is null) return true;
                    // A stage already on this chain adds nothing beyond its earlier visit: its entry effects are
                    // the same walk, so a transition cycle is not by itself reachability.
                    var chain = stageChain is null
                        ? new HashSet<string>(StringComparer.Ordinal)
                        : new HashSet<string>(stageChain, StringComparer.Ordinal);
                    if (chain.Add(stage.Name)
                        && EffectsCanReachOther(stage.OnEntryEffects, entity, domain, stage.Name, seen, chain))
                        return true;
                    break;
                default:
                    return true;
            }
        }
        return false;
    }

    /// <summary>Records each initializer's value, evaluated in the creator's scope as
    /// <see cref="InferValue"/> evaluates it (no domain, so a navigation stays Unknown), under the walk's
    /// environment. Nothing is recorded where a symbol is <see cref="AbstractValue.Unsatisfiable"/>: no execution
    /// reaches that point (a dead <c>if</c> arm, unsatisfiable guards, or an assign that always fails), and an empty
    /// value keeps its stale range, which would read as a definite violation; the create keeps the declared path.</summary>
    private static void RecordInitializers(
        IReadOnlyList<PropertyBinding> initializers, Entity entity, Action action,
        Dictionary<string, AbstractValue> env, IReadOnlyDictionary<string, AbstractValue>? paramEnv,
        WalkTrust flow, Domain domain) {
        if (!ReferenceEquals(action, flow.Root) || env.Values.Any(v => v.Unsatisfiable)) return;
        foreach (var initializer in initializers) {
            // An action's parameters are immutable locals: no effect (loop, transition, cross-entity or
            // fan-out invoke, create handler) can rewrite them, so a guard fact on the parameter scope
            // survives a path whose entity state is no longer trusted. Entity-state reads keep the
            // declared-range path there.
            if (!flow.Trusted && !ReadsOnlyParameters(initializer.Expression, action)) continue;
            flow.Values.Add(new InitializerValue(
                initializer, Eval(initializer.Expression, entity, action, env, paramEnv, domain: domain), action));
        }
    }

    /// <summary>True when the expression reads only literals and the action's immutable parameters (including
    /// member reads on value/reference parameters), never entity state, policies or calls.</summary>
    private static bool ReadsOnlyParameters(DomainExpression expression, Action action) =>
        expression switch {
            Literal => true,
            ParameterAccess parameter => HasParameter(action, parameter.Name),
            PropertyAccess property => HasParameter(action, property.Name),
            MemberAccess member => ReadsOnlyParameters(member.Target, action),
            Add add => ReadsOnlyParameters(add.Left, action) && ReadsOnlyParameters(add.Right, action),
            Subtract sub => ReadsOnlyParameters(sub.Left, action) && ReadsOnlyParameters(sub.Right, action),
            Multiply mul => ReadsOnlyParameters(mul.Left, action) && ReadsOnlyParameters(mul.Right, action),
            Divide divide => ReadsOnlyParameters(divide.Left, action) && ReadsOnlyParameters(divide.Right, action),
            Negate negate => ReadsOnlyParameters(negate.Operand, action),
            _ => false,
        };

    private static bool HasParameter(Action action, string name) =>
        action.Parameters.Any(parameter => string.Equals(parameter.Name, name, StringComparison.Ordinal));

    /// <summary>A callee runs on a copy of the environment and may reassign any property, so after
    /// an invoke no relation between symbols is known (conservative widening).</summary>
    private static void DropAllRelations(Dictionary<string, AbstractValue> env) {
        foreach (var key in env.Keys.ToList())
            env[key] = env[key].WithoutRelations();
    }

    /// <summary>Call-chain propagation. Self-invoke threads the current environment into the
    /// callee (refined by its own preconditions) with argument bindings mapped to its params.
    /// Cross-entity invoke (Rel.Action) builds the related entity's environment and steps
    /// the callee on it. True when the callee's effects were stepped on this instance's environment (a self-invoke
    /// the walk entered), so the environment after it still describes this instance.</summary>
    private static bool ApplyInvoke(
        InvokeActionEffect invoke, Entity entity, Action action,
        Dictionary<string, AbstractValue> env,
        IReadOnlyDictionary<string, AbstractValue>? paramEnv,
        HashSet<Action> visited, List<EffectPostcondition> result, WalkTrust flow, Domain domain,
        string? currentStage, DomainGuardAxes axes) {
        if (invoke.TargetRelationship is not null) {
            ApplyCrossEntityInvoke(invoke, entity, action, env, paramEnv, visited, result, flow, domain, axes);
            return false;
        }

        var target = DomainAnalysis.FindAction(entity, invoke.ActionName, currentStage);
        if (target is null) return false;

        // A callee already on this walk's stack is a cycle, whether or not some other caller's walk was cached.
        if (visited.Contains(target)) {
            flow.NoteCycleHit();
            return false;
        }

        // The argument values are part of the callee's entry state, not the caller's parameter map: an argument
        // expression is evaluated here, in the caller's scope, so two call sites with the same caller environment
        // can still hand the callee different values.
        var targetParams = BuildCalleeParameterValues(target,
            invoke.ParameterBindings.Select(binding =>
                (binding.PropertyName, Eval(binding.Expression, entity, action, env, paramEnv, domain: domain))),
            domain);

        var key = new EffectWalkKey(
            target, entity, currentStage, flow.PreconditionGuardsOnly, flow.Trusted,
            EnvFingerprint.Of(env), EnvFingerprint.Of(targetParams));
        // A cached walk is only reusable when its own entered closure misses THIS stack: the cycle guard was checked
        // against the stack the outcome was computed under, and a cross-entity hop can resolve an action name
        // differently at replay time, so a hit must also be safe for the caller's stack.
        if (flow.Cache.TryGet(key, out var cached) && !EntersVisited(cached.Entered, visited)) {
            ReplayWalk(cached, entity, env, result, flow, domain);
            return true;
        }

        visited.Add(target);

        var targetEnv = CloneEnv(env);
        var targetAxes = axes.For(entity, target);
        foreach (var guard in flow.CalleeGuards(target))
            PolicyGuardFacts.Refine(targetEnv, guard, entity, args: null, instantiate: null, targetAxes,
                paramEnv: targetParams, domain: domain);

        // The callee's own guards refine its entry state; only what its EFFECTS change afterwards is
        // carried back to the caller (the guard facts stay the callee's).
        var atEntry = CloneEnv(targetEnv);

        var startCycleHits = flow.CycleHits;
        var startPosts = result.Count;
        var parentEntered = flow.Entered;
        var childEntered = ImmutableHashSet.Create<Action>(ReferenceEqualityComparer.Instance).Add(target);
        flow.Entered = childEntered;
        try {
            ApplyEffects(target.Effects, entity, target, targetEnv, targetParams, visited, result, flow, domain, currentStage, axes);
        }
        finally {
            childEntered = flow.Entered;
            flow.Entered = parentEntered;
            visited.Remove(target);
        }
        flow.Entered = UnionEntered(parentEntered, childEntered);

        var changes = CalleeChanges(targetEnv, atEntry);
        MergeCalleeChanges(env, changes, entity, domain);

        // The walk's shape is the same for every caller, but its values are not: cache only when the walk never
        // depended on this stack, and key by the whole entry state so a narrower caller gets its own outcome.
        if (flow.CycleHits == startCycleHits) {
            var posts = result.GetRange(startPosts, result.Count - startPosts).ToArray();
            var untrusted = flow.UntrustedWrites.Where(i => i >= startPosts)
                .Select(i => i - startPosts).ToArray();
            flow.Cache.Store(key, new WalkOutcome(posts, changes, flow.Trusted, untrusted, childEntered));
        }
        return true;
    }

    /// <summary>The callee's parameter scope: each supplied argument's abstract value, then declared
    /// constraints for any declared parameter the invoke did not bind (invalid DSL, reported elsewhere).
    /// Null when the target action has no parameters.</summary>
    private static Dictionary<string, AbstractValue>? BuildCalleeParameterValues(
        Action target, IEnumerable<(string Name, AbstractValue Value)> bindings, Domain domain) {
        if (target.Parameters.Count == 0) return null;
        var values = new Dictionary<string, AbstractValue>(StringComparer.Ordinal);
        foreach (var (name, value) in bindings)
            values[name] = value;
        foreach (var parameter in target.Parameters)
            if (!values.ContainsKey(parameter.Name))
                values[parameter.Name] = AbstractValue.From(parameter.Constraints);
        foreach (var parameter in target.Parameters)
            MemberAccessFacts.Seed(values, parameter.Name, parameter.Type.TypeName, domain);
        return values;
    }

    /// <summary>Replays a cached action walk on this caller's environment: append the recorded postconditions and
    /// untrusted-write positions, apply exactly the properties the callee's effects rewrote, restore the trust the
    /// walk ended with, and record the entered closure in the caller's walk. The entry state is equal to the cached
    /// one (that is the key), so the recorded values and the changes are the ones a fresh walk would produce.</summary>
    private static void ReplayWalk(
        WalkOutcome cached, Entity entity, Dictionary<string, AbstractValue> env,
        List<EffectPostcondition> result, WalkTrust flow, Domain domain) {
        var start = result.Count;
        foreach (var offset in cached.UntrustedOffsets) flow.UntrustedWrites.Add(start + offset);
        result.AddRange(cached.Posts);
        flow.Trusted = cached.FinalTrusted;
        MergeCalleeChanges(env, cached.Changes, entity, domain);
        flow.Entered = UnionEntered(flow.Entered, cached.Entered);
    }

    /// <summary>#367 B-3: a self-invoke runs on the SAME entity (the callee env is keyed by this
    /// entity's property names), so the properties its effects rewrote now hold the callee's final
    /// values in the caller. A strong update is sound because a failed invoke returns the caller's
    /// failure (fail-fast, <c>EffectLoweringPass.WrapInvokeResult</c>) and the action's transaction
    /// restores the instance, so effects after the invoke only run on the callee's success path. The
    /// callee's conditionals are already joined (B-1) inside its env. A value the callee assigned
    /// outside its declared range looks empty here (assign narrows by intersection), which is not
    /// proof the path is unreachable, so it falls back to the declared constraints.</summary>
    /// <remarks>The caller keeps its own values for every property the callee's effects left alone: a reference
    /// comparison against the callee's entry state distinguishes an assignment from the fresh, guard-refined copy.
    /// The delta is stored in <see cref="WalkOutcome.Changes"/> so a replay applies exactly what a fresh merge
    /// would, and the callee's guard narrowing never leaks into the caller.</remarks>
    private static void MergeCalleeChanges(
        Dictionary<string, AbstractValue> env, Dictionary<string, AbstractValue> changes, Entity entity, Domain domain) {
        foreach (var (key, value) in changes) {
            if (!env.ContainsKey(key)) continue;
            env[key] = SoundArm(value, key, entity, domain);
        }
    }

    /// <summary>The entries the callee's effects actually rewrote: every key whose final value is not the object the
    /// callee's guarded entry state held. A guard refinement (applied before <paramref name="atEntry"/>) shares the
    /// entry object, so it is not a change.</summary>
    private static Dictionary<string, AbstractValue> CalleeChanges(
        Dictionary<string, AbstractValue> post, Dictionary<string, AbstractValue> atEntry) {
        var changes = new Dictionary<string, AbstractValue>(StringComparer.Ordinal);
        foreach (var (key, value) in post)
            if (!atEntry.TryGetValue(key, out var before) || !ReferenceEquals(before, value))
                changes[key] = value;
        return changes;
    }

    /// <summary>Cross-entity invoke: build the related entity's environment (declared
    /// constraints refined by its own preconditions) and step the target action on it.</summary>
    private static void ApplyCrossEntityInvoke(
        InvokeActionEffect invoke, Entity entity, Action action,
        Dictionary<string, AbstractValue> env,
        IReadOnlyDictionary<string, AbstractValue>? paramEnv,
        HashSet<Action> visited, List<EffectPostcondition> result, WalkTrust flow, Domain domain, DomainGuardAxes axes) {
        var relationship = entity.Navigations.FirstOrDefault(r =>
            string.Equals(r.Name, invoke.TargetRelationship, StringComparison.Ordinal));
        if (relationship is null) return;
        var targetEntity = domain.Types.OfType<Entity>().FirstOrDefault(e =>
            string.Equals(e.Name, relationship.Target.TypeName, StringComparison.Ordinal));
        if (targetEntity is null) return;

        var targetAction = DomainAnalysis.FindAction(targetEntity, invoke.ActionName);
        if (targetAction is null) return;
        if (!visited.Add(targetAction)) {
            flow.NoteCycleHit();
            return;
        }
        flow.Entered = flow.Entered.Add(targetAction);

        // The target entity's environment: declared constraints, and the target parameters' bounds,
        // both refined by its own preconditions.
        var targetEnv = new Dictionary<string, AbstractValue>(StringComparer.Ordinal);
        foreach (var prop in EffectiveProperties(domain, targetEntity)) {
            targetEnv[prop.Name] = AbstractValue.From(prop.Constraints);
            MemberAccessFacts.Seed(targetEnv, prop.Name, prop.Type.TypeName, domain);
        }
        var targetParams = BuildCalleeParameterValues(targetAction,
            invoke.ParameterBindings.Select(binding =>
                (binding.PropertyName, Eval(binding.Expression, entity, action, env, paramEnv, domain: domain))),
            domain);
        var targetAxes = axes.For(targetEntity, targetAction);
        foreach (var guard in flow.CalleeGuards(targetAction))
            PolicyGuardFacts.Refine(targetEnv, guard, targetEntity, args: null, instantiate: null, targetAxes,
                paramEnv: targetParams, domain: domain);

        try {
            ApplyEffects(targetAction.Effects, targetEntity, targetAction, targetEnv, targetParams, visited, result, flow, domain, currentStage: null, axes);
        }
        finally {
            visited.Remove(targetAction);
        }
    }

    /// <summary>Fan-out invoke (<c>for Rel as x [where x.Policy] invoke x.Action</c>): build
    /// the target entity's environment refined by the predicate's NAMED policy (the same
    /// reasoning as a require gate) and step the callee on it.</summary>
    private static void ApplyForEachInvoke(
        ForEachInvokeEffect efe, Entity entity, Action action,
        Dictionary<string, AbstractValue> env,
        IReadOnlyDictionary<string, AbstractValue>? paramEnv,
        HashSet<Action> visited, List<EffectPostcondition> result, WalkTrust flow, Domain domain, DomainGuardAxes axes) {
        var relationship = entity.Navigations.FirstOrDefault(r =>
            string.Equals(r.Name, efe.RelationshipName, StringComparison.Ordinal));
        if (relationship is null) return;
        var targetEntity = domain.Types.OfType<Entity>().FirstOrDefault(e =>
            string.Equals(e.Name, relationship.Target.TypeName, StringComparison.Ordinal));
        if (targetEntity is null) return;

        var targetAction = DomainAnalysis.FindAction(targetEntity, efe.ActionName);
        if (targetAction is null) return;
        if (!visited.Add(targetAction)) {
            flow.NoteCycleHit();
            return;
        }
        flow.Entered = flow.Entered.Add(targetAction);

        // Target environment: declared constraints and target parameter bounds refined by its own
        // preconditions and the predicate's named policy (a require-gate-style refinement).
        var targetEnv = new Dictionary<string, AbstractValue>(StringComparer.Ordinal);
        foreach (var prop in EffectiveProperties(domain, targetEntity)) {
            targetEnv[prop.Name] = AbstractValue.From(prop.Constraints);
            MemberAccessFacts.Seed(targetEnv, prop.Name, prop.Type.TypeName, domain);
        }
        var targetParams = BuildCalleeParameterValues(targetAction,
            efe.ParameterBindings.Select(binding =>
                (binding.PropertyName, EvalForEachBinding(
                    binding.Expression, efe.BinderName, targetEntity, entity, action, env, paramEnv, domain))),
            domain);
        var targetAxes = axes.For(targetEntity, targetAction);
        foreach (var guard in flow.CalleeGuards(targetAction))
            PolicyGuardFacts.Refine(targetEnv, guard, targetEntity, args: null, instantiate: null, targetAxes,
                paramEnv: targetParams, domain: domain);
        if (efe.Predicate is ForEachNamedPolicy { PolicyName: var policyName }) {
            var predicatePolicy = targetEntity.Policies.FirstOrDefault(p =>
                string.Equals(p.Name, policyName, StringComparison.Ordinal));
            if (predicatePolicy is not null)
                PolicyGuardFacts.Refine(targetEnv, new GuardedPolicy(predicatePolicy, Negated: false), targetEntity,
                    args: null, instantiate: null, targetAxes, paramEnv: targetParams, domain: domain);
        }

        try {
            ApplyEffects(targetAction.Effects, targetEntity, targetAction, targetEnv, targetParams, visited, result, flow, domain, currentStage: null, axes);
        }
        finally {
            visited.Remove(targetAction);
        }
    }

    /// <summary>A for-each binding argument's only legal navigation root is the BINDER (<c>line Qty</c>), which
    /// names the ITERATED entity, not a caller relationship that happens to share the binder's name. The leaf
    /// is evaluated against the iterated entity's declared constraints. A non-binder root is rejected by the
    /// validator (DMEFF007); an API-built one keeps its caller-relative meaning.</summary>
    private static AbstractValue EvalForEachBinding(
        DomainExpression expr, string binder, Entity iterated, Entity caller, Action action,
        Dictionary<string, AbstractValue> env, IReadOnlyDictionary<string, AbstractValue>? paramEnv, Domain domain) {
        switch (expr) {
            case RelationshipNavigation rn:
                return string.Equals(rn.RelationshipName, binder, StringComparison.Ordinal)
                    ? Eval(rn.TargetProperty, iterated, null, EmptyEnv, null, null, domain)
                    : Eval(rn, caller, action, env, paramEnv, domain: domain);
            case Add add:
                return EvalArithmetic(add, add.Left, add.Right,
                    operand => EvalForEachBinding(operand, binder, iterated, caller, action, env, paramEnv, domain));
            case Subtract sub:
                return EvalArithmetic(sub, sub.Left, sub.Right,
                    operand => EvalForEachBinding(operand, binder, iterated, caller, action, env, paramEnv, domain));
            case Multiply mul:
                return EvalArithmetic(mul, mul.Left, mul.Right,
                    operand => EvalForEachBinding(operand, binder, iterated, caller, action, env, paramEnv, domain));
            case Negate negate:
                return EvalUnary(negate, negate.Operand,
                    operand => EvalForEachBinding(operand, binder, iterated, caller, action, env, paramEnv, domain));
            case Divide divide:
                return EvalArithmetic(divide, divide.Left, divide.Right,
                    operand => EvalForEachBinding(operand, binder, iterated, caller, action, env, paramEnv, domain));
            case MatchExpr match:
                // A match in a binding evaluates its arms in the BINDING's scope: falling through to
                // Eval would resolve a binder-rooted read against the caller's same-named navigation.
                return EvalMatch(match,
                    operand => EvalForEachBinding(operand, binder, iterated, caller, action, env, paramEnv, domain));
        }
        return Eval(expr, caller, action, env, paramEnv, domain: domain);
    }

    /// <summary>#367 B-1: after an <c>if</c>, each symbol either arm touched becomes the join
    /// (lub) of the two arms; with no <c>else</c> the unchanged incoming environment is the
    /// implicit else. A symbol both arms left as the incoming instance is not rewritten.
    /// An arm value that is <see cref="AbstractValue.Unsatisfiable"/> is not treated as an
    /// unreachable arm: the assign step narrows by intersection, so an arm that assigns
    /// outside its refinement looks empty while the value really exists. That arm contributes
    /// the property's declared constraints instead, which keeps the join sound.</summary>
    private static void JoinBranches(
        Dictionary<string, AbstractValue> env,
        Dictionary<string, AbstractValue> thenEnv, bool thenDead,
        Dictionary<string, AbstractValue>? elseEnv, bool elseDead,
        Entity entity,
        Domain domain,
        Dictionary<string, AbstractValue>? paramEnv = null,
        Dictionary<string, AbstractValue>? thenParams = null,
        Dictionary<string, AbstractValue>? elseParams = null,
        Action? action = null) {
        var properties = EffectiveProperties(domain, entity);
        JoinScope(env, thenEnv, thenDead, elseEnv, elseDead, key => DeclaredArm(properties, key));
        if (paramEnv is not null && thenParams is not null)
            JoinScope(paramEnv, thenParams, thenDead, elseParams, elseDead,
                key => DeclaredArm(action?.Parameters, key));
    }

    private static void JoinScope(
        Dictionary<string, AbstractValue> target,
        Dictionary<string, AbstractValue> thenMap, bool thenDead,
        Dictionary<string, AbstractValue>? elseMap, bool elseDead,
        Func<string, AbstractValue> declaredFallback) {
        // A dead arm (its condition contradicts the incoming facts) is bottom: it is skipped.
        // Both dead: the incoming state is already the best statement.
        if (thenDead && elseDead) return;
        if (thenDead) { if (elseMap is not null) AdoptArm(target, elseMap); return; }
        if (elseDead) { AdoptArm(target, thenMap); return; }
        var keys = new HashSet<string>(target.Keys, StringComparer.Ordinal);
        keys.UnionWith(thenMap.Keys);
        if (elseMap is not null) keys.UnionWith(elseMap.Keys);

        foreach (var key in keys) {
            target.TryGetValue(key, out var incoming);
            if (!thenMap.TryGetValue(key, out var fromThen)) continue;
            AbstractValue? fromElse;
            if (elseMap is null) fromElse = incoming;
            else if (!elseMap.TryGetValue(key, out fromElse)) continue;
            if (fromElse is null) continue;
            if (ReferenceEquals(fromThen, incoming) && ReferenceEquals(fromElse, incoming)) continue;

            var thenArm = fromThen.Unsatisfiable ? declaredFallback(key) : fromThen;
            var elseArm = fromElse.Unsatisfiable ? declaredFallback(key) : fromElse;
            target[key] = thenArm.Join(elseArm);
        }
    }

    private static AbstractValue DeclaredArm(IReadOnlyList<Property>? declarations, string key) {
        var declared = declarations?.FirstOrDefault(p => string.Equals(p.Name, key, StringComparison.Ordinal));
        return declared is null ? AbstractValue.Unknown : AbstractValue.From(declared.Constraints);
    }

    /// <summary>With the then arm dead and an else present, the else arm is the only path.</summary>
    private static void AdoptArm(Dictionary<string, AbstractValue> env, Dictionary<string, AbstractValue> arm) {
        foreach (var (key, value) in arm)
            env[key] = value;
    }

    /// <summary>True when refining by the branch condition turned a satisfiable incoming
    /// symbol into an unsatisfiable one: the arm is unreachable.</summary>
    private static bool ArmIsDead(
        Dictionary<string, AbstractValue> incoming, Dictionary<string, AbstractValue> refined,
        Dictionary<string, AbstractValue>? incomingParams = null,
        Dictionary<string, AbstractValue>? refinedParams = null) {
        foreach (var (key, value) in refined)
            if (value.Unsatisfiable && incoming.TryGetValue(key, out var before) && !before.Unsatisfiable)
                return true;
        if (incomingParams is null || refinedParams is null) return false;
        foreach (var (key, value) in refinedParams)
            if (value.Unsatisfiable && incomingParams.TryGetValue(key, out var before) && !before.Unsatisfiable)
                return true;
        return false;
    }

    private static AbstractValue SoundArm(AbstractValue arm, string key, Entity entity, Domain domain) {
        if (!arm.Unsatisfiable) return arm;
        return DeclaredArm(EffectiveProperties(domain, entity), key);
    }

    private static Dictionary<string, AbstractValue> CloneEnv(Dictionary<string, AbstractValue> env) =>
        new(env, StringComparer.Ordinal);

    /// <summary>The net postcondition constraint for an assign: the target's constraints
    /// merged with a parameter's constraints when the RHS is a parameter.</summary>
    private static IReadOnlyList<Constraint> BuildPostconditionConstraints(
        Property targetProp, DomainExpression value, Action action,
        IReadOnlyDictionary<string, AbstractValue>? paramEnv) {
        var merged = new List<Constraint>(targetProp.Constraints);
        if (value is ParameterAccess pa) {
            var param = action.Parameters.FirstOrDefault(p =>
                string.Equals(p.Name, pa.Name, StringComparison.Ordinal));
            if (param is not null) {
                foreach (var pc in param.Constraints) {
                    var idx = merged.FindIndex(c => c.GetType() == pc.GetType());
                    if (idx >= 0) {
                        if (merged[idx].Merge(pc) is { } net) merged[idx] = net;
                    }
                    else {
                        merged.Add(pc);
                    }
                }
            }
        }
        return merged;
    }

    // ── Unsatisfiable precondition detection ────────────────────

    private static void ReportUnsatisfiablePreconditions(
        AnalysisContext context, Action action, string? stageName,
        IReadOnlyDictionary<string, AbstractValue> env,
        IReadOnlyDictionary<string, AbstractValue> scalarEnv,
        IReadOnlyList<RelationConflict> conflicts) {
        var prefix = $"Action '{action.Name}'{(stageName is null ? "" : $" in stage '{stageName}'")} has unsatisfiable preconditions: ";
        // A property is reported by name only when its own (non-relational) constraints are empty;
        // a property that only the relation emptied is covered by the relation's single report.
        foreach (var (prop, value) in env) {
            if (!value.Unsatisfiable) continue;
            if (!(scalarEnv.TryGetValue(prop, out var scalar) && scalar.Unsatisfiable)
                && conflicts.Any(c => c.Left == prop || c.Right == prop))
                continue;
            context.ReportError(
                action,
                prefix + $"its guard policies narrow property '{prop}' to an empty admissible set " +
                "given the property's declared constraint.",
                DomainModelDiagnosticCodes.ConstraintSatisfiability);
        }
        var seen = new HashSet<(string, string)>();
        foreach (var c in conflicts) {
            var pair = string.CompareOrdinal(c.Left, c.Right) <= 0 ? (c.Left, c.Right) : (c.Right, c.Left);
            if (!seen.Add(pair)) continue;
            context.ReportError(
                action,
                prefix + $"the relation '{c.Left} {RelationalConstraint.Symbol(c.Orderings)} {c.Right}' between " +
                $"properties '{c.Left}' and '{c.Right}' contradicts the other constraints on them.",
                DomainModelDiagnosticCodes.ConstraintSatisfiability);
        }
    }

    // ── Numeric fallback for diagnostics (no-metadata contexts) ──

    /// <summary>
    /// The abstract value of <paramref name="expr"/> evaluated in <paramref name="entity"/>'s scope.
    /// Create initializers call this with the CREATOR entity, not the created one: an initializer's
    /// expression is written in the creating action's scope, exactly as an assign's RHS is.
    /// </summary>
    internal static AbstractValue InferValue(
        DomainExpression expr, Entity entity, Action? action,
        IReadOnlyDictionary<string, ValueRange?>? narrowed = null, Domain? domain = null) {
        var env = new Dictionary<string, AbstractValue>(StringComparer.Ordinal);
        if (narrowed is not null) {
            foreach (var (k, v) in narrowed)
                env[k] = v is { } r ? AbstractValue.From([new RangeConstraint(r.Min, r.Max)]) : AbstractValue.Unknown;
        }
        return Eval(expr, entity, action, env, domain: domain);
    }

    internal static (decimal? Min, decimal? Max) InferNumericRange(
        DomainExpression expr, Entity entity, Action? action,
        IReadOnlyDictionary<string, ValueRange?>? narrowed = null, Domain? domain = null) =>
        InferValue(expr, entity, action, narrowed, domain).NumericRange is { } nr ? (nr.Min, nr.Max) : (null, null);
}

/// <summary>Queryable surface for the additive invariant model.</summary>
public static class EffectInvariantQueries {
    public static ActionInvariantMetadata? GetActionInvariants(this INodeMetadataProvider provider, Action action) =>
        provider.GetMetadata<ActionInvariantMetadata>(action);

    public static IReadOnlyList<ActionStageInvariant> StageContexts(this ActionInvariantMetadata metadata) =>
        metadata.StageContexts;

    public static ActionStageInvariant? ContextForStage(this ActionInvariantMetadata metadata, string? stageName) =>
        metadata.StageContexts.FirstOrDefault(c =>
            string.Equals(c.StageName, stageName, StringComparison.Ordinal));

    /// <summary>Net constraints for a property in a context (declared + policy-narrowed, per type).</summary>
    public static IReadOnlyList<Constraint> ImplicitConstraints(
        this ActionStageInvariant context, Entity entity, string propertyName) {
        if (context.MergedConstraints.TryGetValue(propertyName, out var merged))
            return merged;
        return entity.Properties.FirstOrDefault(p =>
            string.Equals(p.Name, propertyName, StringComparison.Ordinal))?.Constraints ?? [];
    }

    /// <summary>Strictest per-property numeric narrowing across every stage context.</summary>
    public static IReadOnlyDictionary<string, ValueRange> CombinedRanges(this ActionInvariantMetadata metadata) {
        var result = new Dictionary<string, ValueRange>(StringComparer.Ordinal);
        foreach (var context in metadata.StageContexts) {
            foreach (var (prop, range) in context.NarrowedRanges) {
                if (range is null) continue;
                if (!result.TryGetValue(prop, out var current)) { result[prop] = range; continue; }
                result[prop] = new ValueRange(
                    current.Min is null || (range.Min is not null && range.Min > current.Min) ? range.Min : current.Min,
                    current.Max is null || (range.Max is not null && range.Max < current.Max) ? range.Max : current.Max);
            }
        }
        return result;
    }

    /// <summary>Net constraints for a property across every stage context (per-type intersection).</summary>
    public static IReadOnlyList<Constraint> CombinedConstraints(
        this ActionInvariantMetadata metadata, Entity entity, string propertyName) {
        var merged = new List<Constraint>();
        foreach (var context in metadata.StageContexts) {
            if (!context.MergedConstraints.TryGetValue(propertyName, out var perContext)) continue;
            foreach (var constraint in perContext) {
                var idx = merged.FindIndex(c => c.GetType() == constraint.GetType());
                if (idx < 0) { merged.Add(constraint); continue; }
                if (merged[idx].Merge(constraint) is { } net) merged[idx] = net;
            }
        }
        return merged;
    }

    public static (IReadOnlyList<Policy> Preconditions, IReadOnlyList<EffectPostcondition> Postconditions)
        PreAndPostConditions(this ActionStageInvariant context) =>
        (context.Preconditions, context.Postconditions);
}