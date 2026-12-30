using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Analysis-owned planner behind <see cref="ActionAggregateFacts.Candidates"/> and
/// <see cref="ActionAggregateFacts.VacuousGuardOperands"/>. The published action-entry plan stores
/// its result so lowering and hosts never re-walk policies.
/// </summary>
internal static class ActionAggregateFactPlanner {
    internal static IReadOnlyList<ActionAggregateFact> Candidates(
        Domain domain, Entity entity, Action action, INodeMetadataProvider analysis) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(analysis);
        return new Planner(domain, entity, action, analysis, vacuous: null).Plan();
    }

    internal static (IReadOnlyList<ActionAggregateFact> Candidates, IReadOnlySet<DomainExpression> VacuousGuardOperands)
        CandidatesAndVacuous(Domain domain, Entity entity, Action action, INodeMetadataProvider analysis) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(analysis);
        var vacuous = new VacuityScan(domain, entity, action, analysis).Scan();
        return (new Planner(domain, entity, action, analysis, vacuous).Plan(), vacuous);
    }

    internal static IReadOnlySet<DomainExpression> VacuousGuardOperands(
        Domain domain, Entity entity, Action action, INodeMetadataProvider analysis) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(analysis);
        return new VacuityScan(domain, entity, action, analysis).Scan();
    }

    internal static IReadOnlySet<string>? EffectMutatedRelationships(IReadOnlyList<Effect> effects) {
        ArgumentNullException.ThrowIfNull(effects);
        return MutatedRelationships(effects, transitionsMutateNothing: false);
    }

    internal static bool TryGetEmptinessTest(Comparison comparison, out CountExpr count, out bool nonEmpty) {
        ArgumentNullException.ThrowIfNull(comparison);
        count = null!;
        nonEmpty = false;
        ComparisonKind kind;
        long bound;
        if (comparison.Left is CountExpr left && IntegerLiteral(comparison.Right) is { } right) {
            count = left;
            kind = comparison.Kind;
            bound = right;
        }
        else if (comparison.Right is CountExpr rightCount && IntegerLiteral(comparison.Left) is { } leftBound) {
            count = rightCount;
            bound = leftBound;
            kind = comparison.Kind switch {
                ComparisonKind.LessThan => ComparisonKind.GreaterThan,
                ComparisonKind.LessThanOrEqual => ComparisonKind.GreaterThanOrEqual,
                ComparisonKind.GreaterThan => ComparisonKind.LessThan,
                ComparisonKind.GreaterThanOrEqual => ComparisonKind.LessThanOrEqual,
                _ => comparison.Kind,
            };
        }
        else {
            return false;
        }
        bool? answer = (kind, bound) switch {
            (ComparisonKind.Equal, 0) or (ComparisonKind.LessThanOrEqual, 0) or (ComparisonKind.LessThan, 1) => false,
            (ComparisonKind.NotEqual, 0) or (ComparisonKind.GreaterThan, 0) or (ComparisonKind.GreaterThanOrEqual, 1) => true,
            _ => null,
        };
        if (answer is not { } value) {
            count = null!;
            return false;
        }
        nonEmpty = value;
        return true;

        static long? IntegerLiteral(DomainExpression expression) => expression switch {
            Literal { Value: long l } => l,
            Literal { Value: int i } => i,
            _ => null,
        };
    }

    internal static HashSet<string>? MutatedRelationships(IEnumerable<Effect> effects, bool transitionsMutateNothing) {
        var mutated = new HashSet<string>(StringComparer.Ordinal);
        return Collect(effects) ? mutated : null;

        bool Collect(IEnumerable<Effect> list) {
            foreach (var effect in list) {
                switch (effect) {
                    case AssignEffect { Target: PropertyAccess }:
                        continue;
                    case StageTransitionEffect when transitionsMutateNothing:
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

    /// <summary>The unique definition of the action's name on the entity (an entity-level action or one stage copy).</summary>
    private static bool IsUniqueDefinition(Entity entity, Action action) {
        var count = 0;
        foreach (var candidate in entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))) {
            if (string.Equals(candidate.Name, action.Name, StringComparison.Ordinal))
                count++;
        }
        return count == 1;
    }

    private static Policy ResolvePolicyDefinition(Entity entity, Policy policy, out bool negated) {
        negated = PolicyNegation.TryGetNegated(policy.Name, out var realName);
        if (!negated)
            realName = policy.Name;
        return entity.Policies.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, realName, StringComparison.Ordinal)) ?? policy;
    }

    private static Policy? NamedPolicy(Domain domain, Entity entity, string name, INodeMetadataProvider analysis) =>
        DirectRelationshipFacts.TryGetProperty(domain, entity, name, analysis, out _)
            ? null
            : entity.Policies.Concat(entity.Stages.SelectMany(stage => stage.Policies))
                .FirstOrDefault(policy => !policy.IsInlineGuard
                    && string.Equals(policy.Name, name, StringComparison.Ordinal));

    private static bool HasSelfTypedCollection(Entity entity) =>
        entity.Navigations.Any(n => string.Equals(n.Target.TypeName, entity.Name, StringComparison.Ordinal));

    private enum Phase {
        /// <summary>Before any effect: a guard, a stage gate or a hoisted post-condition.</summary>
        Entry,
        /// <summary>After effects that do not change the relationship (effect expressions, post-checks).</summary>
        AfterEffects,
        /// <summary>Somewhere the entry value cannot stand in (a loop body, an opaque effect).</summary>
        Opaque,
    }

    private sealed class Planner(
        Domain domain, Entity entity, Action action, INodeMetadataProvider analysis,
        IReadOnlySet<DomainExpression>? vacuous) {
        private readonly List<DomainExpression> _order = [];
        private readonly HashSet<DomainExpression> _candidates = new(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        private readonly HashSet<DomainExpression> _disqualified = new(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        private readonly HashSet<DomainExpression> _actionScoped = new(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        private readonly HashSet<DomainExpression> _policyScoped = new(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        private readonly Dictionary<DomainExpression, (string Nav, string Member, bool IsPolicy)> _referenceFacts = new(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        private readonly HashSet<string> _activePolicies = new(StringComparer.Ordinal);
        private IReadOnlySet<DomainExpression> _vacuous = new HashSet<DomainExpression>();
        private HashSet<string>? _mutated;
        private Dictionary<string, Property>? _scalarParameters;

        public IReadOnlyList<ActionAggregateFact> Plan() {
            if (!IsUniqueDefinition(entity, action)
                || DomainModuleLowering.ActionDispatchesSubscriptionHook(domain, entity, action.Name)
                || (DomainAccess.WorkspaceDomainApi(domain) && StatelessActionFacts.IsStateless(domain, entity, action))
                || HasSelfTypedCollection(entity))
                return [];
            _vacuous = vacuous ?? new VacuityScan(domain, entity, action, analysis).Scan();
            _mutated = MutatedRelationships(action.Effects, transitionsMutateNothing: true);
            // A transition runs the stages' entry and exit effects inline: what they change is changed after entry too.
            if (_mutated is not null && ContainsTransition(action.Effects)) {
                foreach (var stage in entity.Stages) {
                    if (MutatedRelationships([.. stage.OnEntryEffects, .. stage.OnExitEffects], transitionsMutateNothing: true)
                        is not { } stageMutated) {
                        _mutated = null;
                        break;
                    }
                    _mutated.UnionWith(stageMutated);
                }
            }
            var entityNames = domain.Types.OfType<Entity>().Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
            _scalarParameters = action.Parameters
                .Where(parameter => !entityNames.Contains(parameter.Type.TypeName))
                .ToDictionary(parameter => parameter.Name, StringComparer.Ordinal);

            // Entry: the requires in order, the stage gates, the hoisted post-conditions.
            foreach (var policy in action.Policies) {
                if (policy.IsInlineGuard)
                    Walk(policy.Expression, actionScope: true, Phase.Entry);
                else
                    WalkPolicy(ResolvePolicyDefinition(entity, policy, out _), Phase.Entry);
            }
            foreach (var stage in entity.Stages)
                foreach (var policy in stage.Policies)
                    WalkPolicy(ResolvePolicyDefinition(entity, policy, out _), Phase.Entry);
            var postconditions = analysis.GetMetadata<ActionPostconditionMetadata>(action)?.Postconditions ?? [];
            foreach (var postcondition in postconditions) {
                if (postcondition.Hoisted is { } hoisted)
                    Walk(hoisted, actionScope: true, Phase.Entry);
            }

            // After the effects: every expression the effects read, the re-checked post-conditions and the stage
            // invariants. A transition runs the stages' entry/exit effects inline, which the entry value cannot see.
            var afterEffects = _mutated is null ? Phase.Opaque : Phase.AfterEffects;
            WalkEffects(action.Effects, afterEffects);
            if (ContainsTransition(action.Effects)) {
                foreach (var stage in entity.Stages) {
                    WalkEffects(stage.OnEntryEffects, Phase.Opaque);
                    WalkEffects(stage.OnExitEffects, Phase.Opaque);
                }
            }
            foreach (var postcondition in postconditions) {
                if (postcondition.Hoisted is not null)
                    continue;
                if (postcondition.Require.IsInlineGuard)
                    Walk(postcondition.Require.Expression, actionScope: true, afterEffects);
                else
                    WalkPolicy(ResolvePolicyDefinition(entity, postcondition.Require, out _), afterEffects);
            }
            foreach (var stage in entity.Stages)
                foreach (var policy in stage.Policies)
                    WalkPolicy(ResolvePolicyDefinition(entity, policy, out _), afterEffects);

            var taken = action.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
            taken.Add("db");
            // An aggregate the action evaluates over loaded rows makes the host load that collection, and then every
            // aggregate over it is computed from those rows: a fact over it would only add a query.
            var loaded = _disqualified
                .Where(expression => !_referenceFacts.ContainsKey(expression))
                .Select(expression => Describe(expression).Relationship)
                .ToHashSet(StringComparer.Ordinal);
            // Structurally equal aggregates (the same kind over the same rows and body) are one fact.
            var groups = new List<(ActionAggregateFactKind Kind, string Relationship, string Stem, List<DomainExpression> Occurrences)>();
            var byShape = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var expression in _order) {
                var isReference = _referenceFacts.TryGetValue(expression, out var reference);
                if (_disqualified.Contains(expression)
                    || (!isReference && loaded.Contains(Describe(expression).Relationship)))
                    continue;
                // A row-scoped name that is also an action parameter reads differently in the action's scope (where
                // the wrapper computes every fact) and in a named policy's: a policy-scoped node reading such a name
                // stays in its policy.
                if (_policyScoped.Contains(expression) && ReadsActionParameterName(expression))
                    continue;
                ActionAggregateFactKind kind;
                string relationship, stem, shape;
                if (isReference) {
                    kind = ActionAggregateFactKind.ReferenceScalar;
                    relationship = reference.Nav;
                    stem = DomainTypeMapping.ToPascalCase(reference.Nav) + DomainTypeMapping.ToPascalCase(reference.Member);
                    shape = "ref:" + reference.Nav + ":" + reference.Member + ":" + reference.IsPolicy;
                }
                else {
                    (kind, relationship, stem) = Describe(expression);
                    shape = Shape(expression);
                }
                stem = DomainTypeMapping.ToCamelCase(stem);
                if (byShape.TryGetValue(shape, out var index)) {
                    groups[index].Occurrences.Add(expression);
                    continue;
                }
                byShape[shape] = groups.Count;
                groups.Add((kind, relationship, stem, [expression]));
            }
            var facts = new List<ActionAggregateFact>(groups.Count);
            foreach (var (kind, relationship, stem, occurrences) in groups) {
                var name = stem;
                for (var suffix = 2; !taken.Add(name); suffix++)
                    name = stem + suffix;
                var reference = kind == ActionAggregateFactKind.ReferenceScalar
                    ? _referenceFacts[occurrences[0]]
                    : default;
                facts.Add(new ActionAggregateFact(occurrences, kind, relationship, name,
                    kind == ActionAggregateFactKind.ReferenceScalar ? reference.Member : null,
                    kind == ActionAggregateFactKind.ReferenceScalar && reference.IsPolicy));
            }
            return facts;
        }

        private static bool ContainsTransition(IEnumerable<Effect> effects) {
            foreach (var effect in effects) {
                switch (effect) {
                    case StageTransitionEffect:
                        return true;
                    case ConditionalEffect conditional
                        when ContainsTransition(conditional.ThenEffects) || ContainsTransition(conditional.ElseEffects ?? []):
                        return true;
                    case CompositeEffect composite when ContainsTransition(composite.Effects):
                        return true;
                    case ForEachEffect loop when ContainsTransition(loop.Body):
                        return true;
                }
            }
            return false;
        }

        private void WalkEffects(IEnumerable<Effect> effects, Phase phase) {
            foreach (var effect in effects) {
                var effectPhase = effect is ForEachEffect or ForEachInvokeEffect ? Phase.Opaque : phase;
                WalkNode(effect, effectPhase);
            }
        }

        private void WalkNode(Poly.AbstractSyntax.Node node, Phase phase) {
            foreach (var child in node.Children) {
                switch (child) {
                    case null:
                        continue;
                    case DomainExpression expression:
                        Walk(expression, actionScope: true, phase);
                        continue;
                    case Effect nested:
                        WalkNode(nested, nested is ForEachEffect or ForEachInvokeEffect ? Phase.Opaque : phase);
                        continue;
                    default:
                        WalkNode(child, phase);
                        continue;
                }
            }
        }

        private void WalkPolicy(Policy policy, Phase phase) {
            var key = policy.Name;
            if (!_activePolicies.Add(key))
                return;
            try {
                // A policy that reads a fact is lowered inline, so its aggregates are read where the policy is.
                Walk(policy.Expression, actionScope: false, phase);
            }
            finally {
                _activePolicies.Remove(key);
            }
        }

        private void Walk(DomainExpression expression, bool actionScope, Phase phase) {
            if (phase != Phase.Opaque && _vacuous.Contains(expression))
                return;
            switch (expression) {
                case Comparison comparison
                    when TryGetEmptinessTest(comparison, out var tested, out _) && IsCollection(tested.RelationshipName):
                    Consider(expression, tested.RelationshipName, tested.Body, actionScope, phase);
                    return;
                case AnyExpr any when IsCollection(any.RelationshipName):
                    Consider(expression, any.RelationshipName, any.Body, actionScope, phase);
                    return;
                case NoneExpr none when IsCollection(none.RelationshipName):
                    Consider(expression, none.RelationshipName, none.Body, actionScope, phase);
                    return;
                case AllExpr all when IsCollection(all.RelationshipName):
                    Consider(expression, all.RelationshipName, all.Body, actionScope, phase);
                    return;
                case CountExpr count when IsCollection(count.RelationshipName):
                    Consider(expression, count.RelationshipName, count.Body, actionScope, phase);
                    return;
                case SumExpr sum when IsCollection(sum.RelationshipName):
                    Consider(expression, sum.RelationshipName, body: null, actionScope, phase);
                    return;
                case OwnedAccess owned when TryReferenceScalar(owned.OwnedName, owned.Inner, out var target, out var member, out var isPolicy):
                    ConsiderReference(expression, owned.OwnedName, target, member, isPolicy, phase);
                    return;
                case RelationshipNavigation navigation
                    when TryReferenceScalar(navigation.RelationshipName, navigation.TargetProperty, out var navTarget, out var navMember, out var navIsPolicy):
                    ConsiderReference(expression, navigation.RelationshipName, navTarget, navMember, navIsPolicy, phase);
                    return;
                case AnyExpr or NoneExpr or AllExpr or CountExpr or SumExpr or RelationshipNavigation or OwnedAccess:
                    // Another entity's reads: never a fact of this entity.
                    return;
                case PropertyAccess property:
                    if (analysis.GetMetadata<PolicyReferenceMetadata>(property) is { } reference) {
                        if (ReferenceEquals(reference.Owner, entity))
                            WalkPolicy(reference.Policy, phase);
                        return;
                    }
                    if (!actionScope || !_scalarParameters!.ContainsKey(property.Name))
                        if (NamedPolicy(domain, entity, property.Name, analysis) is { } named)
                            WalkPolicy(named, phase);
                    return;
                default:
                    foreach (var child in expression.Children.OfType<DomainExpression>())
                        Walk(child, actionScope, phase);
                    return;
            }
        }

        private bool TryReferenceScalar(string relationshipName, DomainExpression inner, out Entity target,
            out string memberName, out bool isPolicy) {
            target = null!;
            memberName = "";
            isPolicy = false;
            var navigation = entity.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, relationshipName, StringComparison.Ordinal));
            if (navigation is null || navigation.Cardinality is not (RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne)
                || !navigation.IsRequiredToOne())
                return false;
            target = domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
                string.Equals(candidate.Name, navigation.Target.TypeName, StringComparison.Ordinal))!;
            if (target is null || inner is not PropertyAccess property)
                return false;
            if (DirectRelationshipFacts.TryGetProperty(domain, target, property.Name, analysis, out var scalar)
                && scalar.Type.TypeName is "Boolean" or "Bool"
                && !scalar.Constraints.Any(static c => c is OptionalConstraint)) {
                memberName = property.Name;
                return true;
            }
            var policy = target.Policies.Concat(target.Stages.SelectMany(stage => stage.Policies))
                .FirstOrDefault(candidate => !candidate.IsInlineGuard
                    && string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
            if (policy is null)
                return false;
            memberName = policy.Name;
            isPolicy = true;
            return true;
        }

        private void ConsiderReference(DomainExpression expression, string navigation, Entity target,
            string memberName, bool isPolicy, Phase phase) {
            var key = expression;
            if (_candidates.Add(key)) {
                _referenceFacts[key] = (navigation, memberName, isPolicy);
                _order.Add(key);
            }
            if (phase != Phase.Entry)
                _disqualified.Add(key);
        }

        private void Consider(DomainExpression aggregate, string relationshipName, DomainExpression? body,
            bool actionScope, Phase phase) {
            if (!_candidates.Contains(aggregate) && !_disqualified.Contains(aggregate)) {
                if (Eligible(aggregate, relationshipName, body, actionScope)) {
                    _candidates.Add(aggregate);
                    _order.Add(aggregate);
                }
                else {
                    _disqualified.Add(aggregate);
                }
            }
            else if (_candidates.Contains(aggregate) && !Eligible(aggregate, relationshipName, body, actionScope)) {
                _disqualified.Add(aggregate);
            }
            (actionScope ? _actionScoped : _policyScoped).Add(aggregate);
            switch (phase) {
                case Phase.Opaque:
                    _disqualified.Add(aggregate);
                    break;
                case Phase.AfterEffects when _mutated is null || _mutated.Contains(relationshipName):
                    _disqualified.Add(aggregate);
                    break;
            }
        }

        private bool IsCollection(string relationshipName) =>
            entity.Navigations.FirstOrDefault(n => string.Equals(n.Name, relationshipName, StringComparison.Ordinal))
                is { Cardinality: RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany };

        private Entity? Target(string relationshipName) {
            var target = entity.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, relationshipName, StringComparison.Ordinal))?.Target.TypeName;
            return target is null
                ? null
                : domain.Types.OfType<Entity>().FirstOrDefault(e => string.Equals(e.Name, target, StringComparison.Ordinal));
        }

        private bool Eligible(DomainExpression aggregate, string relationshipName, DomainExpression? body, bool actionScope) {
            if (Target(relationshipName) is not { } target)
                return false;
            if (aggregate is SumExpr sum) {
                return DirectRelationshipFacts.TryGetProperty(domain, target, sum.PropertyName, analysis, out var summed)
                    && !summed.Constraints.Any(static c => c is OptionalConstraint)
                    && DomainExpressionLoweringPass.SumSeedOf(domain, target, sum.PropertyName, analysis) is long;
            }
            return body is null || SafeBody(target, body, actionScope, comparisonOperand: false);
        }

        /// <summary>
        /// A quantifier body that evaluates without failing on any row and reads nothing that changes while the
        /// action runs: the row's scalar properties, scalar action parameters (action scope only), literals, enum
        /// members, comparisons and Boolean operators.
        /// </summary>
        private bool SafeBody(Entity target, DomainExpression body, bool actionScope, bool comparisonOperand) {
            switch (body) {
                case Literal:
                    return true;
                case ParameterAccess parameter:
                    return actionScope && _scalarParameters!.ContainsKey(parameter.Name);
                case PropertyAccess property: {
                        if (analysis.GetMetadata<PolicyReferenceMetadata>(property) is not null)
                            return false;
                        var isParameter = actionScope && _scalarParameters!.ContainsKey(property.Name);
                        if (DirectRelationshipFacts.TryGetProperty(domain, target, property.Name, analysis, out _))
                            return !isParameter;
                        if (target.Navigations.Any(n => string.Equals(n.Name, property.Name, StringComparison.Ordinal))
                            || NamedPolicy(domain, target, property.Name, analysis) is not null)
                            return false;
                        if (isParameter)
                            return true;
                        // A bare enum member compared with the row's enum property.
                        return comparisonOperand
                            && DomainEnums.All(domain).Any(e => e.MemberNames.Contains(property.Name, StringComparer.Ordinal));
                    }
                case Comparison comparison:
                    return SafeBody(target, comparison.Left, actionScope, comparisonOperand: true)
                        && SafeBody(target, comparison.Right, actionScope, comparisonOperand: true);
                case Poly.DomainModeling.Ontology.And and:
                    return SafeBody(target, and.Left, actionScope, false) && SafeBody(target, and.Right, actionScope, false);
                case Poly.DomainModeling.Ontology.Or or:
                    return SafeBody(target, or.Left, actionScope, false) && SafeBody(target, or.Right, actionScope, false);
                case Poly.DomainModeling.Ontology.Not not:
                    return SafeBody(target, not.Operand, actionScope, false);
                case FunctionCall { Name: "Length", Arguments.Count: 1 } length:
                    return SafeBody(target, length.Arguments[0], actionScope, comparisonOperand: true);
                default:
                    return false;
            }
        }

        private bool ReadsActionParameterName(DomainExpression expression) =>
            expression is PropertyAccess property && _scalarParameters!.ContainsKey(property.Name)
            || expression.Children.OfType<DomainExpression>().Any(ReadsActionParameterName);

        /// <summary>
        /// The structural key two aggregates share exactly when they compute the same value over the same rows: the
        /// kind, the relationship and the printed body (or summed property). An eligible body reads only the row's
        /// properties, scalar action parameters, enum members and literals, and a policy-scoped body never reads a
        /// name that is also an action parameter, so equal text is equal meaning in every scope.
        /// </summary>
        private string Shape(DomainExpression expression) {
            var (kind, relationship, _) = Describe(expression);
            var (body, bare) = expression switch {
                Comparison comparison when TryGetEmptinessTest(comparison, out var count, out _) => (count.Body, false),
                CountExpr count => (count.Body, count.Body is null),
                AnyExpr any => (any.Body, false),
                NoneExpr none => (none.Body, false),
                AllExpr all => (all.Body, false),
                SumExpr => ((DomainExpression?)null, false),
                _ => throw new System.Diagnostics.UnreachableException(
                    $"'{expression.GetType().Name}' is not an aggregate fact."),
            };
            var detail = expression is SumExpr summed
                ? "sum:" + summed.PropertyName
                : body is null ? (bare ? "bare" : "all-rows") : "where:" + StructuralExpressionPrinter.PrintExpression(body);
            return string.Join("\u0001", kind.ToString(), relationship, detail);
        }

        private (ActionAggregateFactKind Kind, string Relationship, string Stem) Describe(DomainExpression expression) =>
            expression switch {
                Comparison comparison when TryGetEmptinessTest(comparison, out var tested, out var nonEmpty) => nonEmpty
                    ? (ActionAggregateFactKind.Any, tested.RelationshipName,
                        "any" + DomainTypeMapping.ToPascalCase(tested.RelationshipName) + PredicateStem(tested.Body, tested.RelationshipName))
                    : (ActionAggregateFactKind.None, tested.RelationshipName,
                        "no" + DomainTypeMapping.ToPascalCase(tested.RelationshipName) + PredicateStem(tested.Body, tested.RelationshipName)),
                CountExpr { Body: null } count => (ActionAggregateFactKind.Count, count.RelationshipName,
                    DomainTypeMapping.ToPascalCase(count.RelationshipName) + "Count"),
                CountExpr count => (ActionAggregateFactKind.Count, count.RelationshipName,
                    DomainTypeMapping.ToPascalCase(count.RelationshipName) + PredicateStem(count.Body, count.RelationshipName) + "Count"),
                AnyExpr any => (ActionAggregateFactKind.Any, any.RelationshipName,
                    "any" + DomainTypeMapping.ToPascalCase(any.RelationshipName) + PredicateStem(any.Body, any.RelationshipName)),
                NoneExpr none => (ActionAggregateFactKind.None, none.RelationshipName,
                    "no" + DomainTypeMapping.ToPascalCase(none.RelationshipName) + PredicateStem(none.Body, none.RelationshipName)),
                AllExpr all => (ActionAggregateFactKind.All, all.RelationshipName,
                    "all" + DomainTypeMapping.ToPascalCase(all.RelationshipName) + PredicateStem(all.Body, all.RelationshipName)),
                SumExpr sum => (ActionAggregateFactKind.Sum, sum.RelationshipName,
                    DomainTypeMapping.ToPascalCase(sum.RelationshipName) + DomainTypeMapping.ToPascalCase(sum.PropertyName) + "Sum"),
                _ => throw new System.Diagnostics.UnreachableException(
                    $"'{expression.GetType().Name}' is not an aggregate fact."),
            };

        /// <summary>
        /// The concise predicate part of a fact's semantic name: up to two row-property (or
        /// predicate-function) names read by the predicate, in walk order, in Pascal words.
        /// Callers disambiguate structurally different predicates with the ordinary numeric
        /// suffix, so the common case stays short and reads like a hand-written member name.
        /// </summary>
        private string PredicateStem(DomainExpression? body, string relationshipName) {
            if (body is null)
                return "";
            var target = Target(relationshipName);
            var subjects = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Add(string name) {
                if (subjects.Count >= 2)
                    return;
                var pascal = DomainTypeMapping.ToPascalCase(name);
                if (pascal.Length > 0 && seen.Add(pascal))
                    subjects.Add(pascal);
            }
            void Walk(DomainExpression expression) {
                if (subjects.Count >= 2)
                    return;
                switch (expression) {
                    case PropertyAccess property:
                        if (_scalarParameters?.ContainsKey(property.Name) != true
                            && target is not null
                            && DirectRelationshipFacts.TryGetProperty(domain, target, property.Name, analysis, out _))
                            Add(property.Name);
                        return;
                    case FunctionCall function:
                        Add(function.Name);
                        return;
                    case ParameterAccess:
                        return;
                    default:
                        foreach (var child in expression.Children.OfType<DomainExpression>())
                            Walk(child);
                        return;
                }
            }
            Walk(body);
            if (subjects.Count == 0) {
                void WalkAnyName(DomainExpression expression) {
                    if (subjects.Count >= 2)
                        return;
                    switch (expression) {
                        case PropertyAccess property:
                            Add(property.Name);
                            return;
                        case ParameterAccess parameter:
                            Add(parameter.Name);
                            return;
                        default:
                            foreach (var child in expression.Children.OfType<DomainExpression>())
                                WalkAnyName(child);
                            return;
                    }
                }
                WalkAnyName(body);
            }
            return string.Concat(subjects);
        }
    }

    /// <summary>The vacuous-operand scan behind <see cref="VacuousGuardOperands"/>.</summary>
    private sealed class VacuityScan(Domain domain, Entity entity, Action action, INodeMetadataProvider analysis) {
        private readonly HashSet<DomainExpression> _vacuous = new(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        private readonly HashSet<DomainExpression> _evaluated = new(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        private readonly HashSet<string> _active = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _facts = new(StringComparer.Ordinal);

        public IReadOnlySet<DomainExpression> Scan() {
            // A collection of the root's own type lets a quantifier body name root members; root facts would not
            // hold there.
            if (HasSelfTypedCollection(entity))
                return _vacuous;
            foreach (var policy in action.Policies) {
                Visit(policy.Expression);
                AddFacts(policy.Expression);
            }
            // Stage policies are scanned with the guards and carry no action facts.
            _facts.Clear();
            foreach (var stage in entity.Stages)
                foreach (var policy in stage.Policies)
                    Visit(policy.Expression);
            // An implicit post-condition and every expression the effects read evaluate whatever the requires
            // fixed at entry.
            foreach (var postcondition in analysis.GetMetadata<ActionPostconditionMetadata>(action)?.Postconditions ?? []) {
                MarkEvaluated(postcondition.Require.Expression);
                if (postcondition.Hoisted is { } hoisted)
                    MarkEvaluated(hoisted);
            }
            foreach (var effect in action.Effects)
                MarkEffect(effect);
            foreach (var stage in entity.Stages) {
                foreach (var effect in stage.OnEntryEffects)
                    MarkEffect(effect);
                foreach (var effect in stage.OnExitEffects)
                    MarkEffect(effect);
            }
            _vacuous.ExceptWith(_evaluated);
            return _vacuous;
        }

        private void MarkEffect(Poly.AbstractSyntax.Node node) {
            foreach (var child in node.Children) {
                if (child is DomainExpression expression)
                    MarkEvaluated(expression);
                else if (child is not null)
                    MarkEffect(child);
            }
        }

        private void Visit(DomainExpression expression) {
            _evaluated.Add(expression);
            switch (expression) {
                case Poly.DomainModeling.Ontology.Or or:
                    Visit(or.Left);
                    if (Evaluate(or.Left) == true)
                        _vacuous.Add(or.Right);
                    else
                        Visit(or.Right);
                    return;
                case Poly.DomainModeling.Ontology.And and:
                    Visit(and.Left);
                    if (Evaluate(and.Left) == false)
                        _vacuous.Add(and.Right);
                    else
                        Visit(and.Right);
                    return;
                case Poly.DomainModeling.Ontology.Not not:
                    Visit(not.Operand);
                    return;
                case PropertyAccess property when Named(property.Name) is { } policy:
                    if (_active.Add(policy.Name)) {
                        try {
                            Visit(policy.Expression);
                        }
                        finally {
                            _active.Remove(policy.Name);
                        }
                    }
                    return;
                default:
                    // Quantifier bodies, navigations and operands of other terms are never pruned.
                    MarkEvaluated(expression);
                    return;
            }
        }

        private void MarkEvaluated(DomainExpression expression) {
            _evaluated.Add(expression);
            if (expression is PropertyAccess property && Named(property.Name) is { } policy) {
                if (_active.Add("evaluated:" + policy.Name)) {
                    try {
                        MarkEvaluated(policy.Expression);
                    }
                    finally {
                        _active.Remove("evaluated:" + policy.Name);
                    }
                }
                return;
            }
            foreach (var child in expression.Children.OfType<DomainExpression>())
                MarkEvaluated(child);
        }

        private void AddFacts(DomainExpression expression) {
            switch (expression) {
                case PropertyAccess property when RequiredBoolean(property.Name):
                    _facts.TryAdd(property.Name, true);
                    return;
                case Poly.DomainModeling.Ontology.Not { Operand: PropertyAccess property } when RequiredBoolean(property.Name):
                    _facts.TryAdd(property.Name, false);
                    return;
                case Poly.DomainModeling.Ontology.And and:
                    AddFacts(and.Left);
                    AddFacts(and.Right);
                    return;
                case PropertyAccess property when Named(property.Name) is { } policy:
                    if (_active.Add(policy.Name)) {
                        try {
                            AddFacts(policy.Expression);
                        }
                        finally {
                            _active.Remove(policy.Name);
                        }
                    }
                    return;
            }
        }

        private bool? Evaluate(DomainExpression expression) {
            switch (expression) {
                case PropertyAccess property when RequiredBoolean(property.Name):
                    return _facts.TryGetValue(property.Name, out var known) ? known : null;
                case PropertyAccess property when Named(property.Name) is { } policy: {
                        if (!_active.Add(policy.Name))
                            return null;
                        try {
                            return Evaluate(policy.Expression);
                        }
                        finally {
                            _active.Remove(policy.Name);
                        }
                    }
                case Poly.DomainModeling.Ontology.Not not:
                    return Evaluate(not.Operand) is { } operand ? !operand : null;
                case Poly.DomainModeling.Ontology.And and: {
                        var left = Evaluate(and.Left);
                        var right = Evaluate(and.Right);
                        if (left == false || right == false)
                            return false;
                        return left == true && right == true ? true : null;
                    }
                case Poly.DomainModeling.Ontology.Or or: {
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

        private bool RequiredBoolean(string name) =>
            DirectRelationshipFacts.TryGetProperty(domain, entity, name, analysis, out var property)
            && property.Type.TypeName is "Boolean" or "Bool"
            && !property.Constraints.Any(static c => c is OptionalConstraint);

        private Policy? Named(string name) =>
            DirectRelationshipFacts.TryGetProperty(domain, entity, name, analysis, out _)
                ? null
                : entity.Policies.FirstOrDefault(p => !p.IsInlineGuard
                    && string.Equals(p.Name, name, StringComparison.Ordinal));
    }
}
