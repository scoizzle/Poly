using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Whether running an operation of one domain can read <c>actor</c> (#1504 slice 7), over the
/// analyzed model. An operation reads the actor through its own guards and effects and through
/// every body it runs in the same execution: invoked actions, created instances' create bodies,
/// stage entry and exit effects a transition runs, and the same-domain subscription handlers a
/// stage entry fires, including cross-domain subscribers whose composed hook carries the principal
/// (<see cref="Compile.SessionOptions.SubscriptionHooks"/>). Lowering threads the principal seam the same way; where the model cannot
/// say which body runs (which stage a hop leaves, which subscribers a stage entry reaches) the
/// answer includes every candidate, so it never misses a body lowering threads. Workspace facts
/// that are decided before any domain is lowered (a contract action's principal, a subscription
/// hook's principal, a seed's create) read it.
/// </summary>
internal sealed class ActorReach {
    private readonly Domain _domain;
    private readonly INodeMetadataProvider? _analysis;
    private readonly Dictionary<string, Entity> _entities;
    private readonly Dictionary<string, HashSet<string>> _actorPolicies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _direct = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _edges = new(StringComparer.Ordinal);
    private HashSet<string>? _reads;

    public ActorReach(Domain domain, INodeMetadataProvider? analysis = null) {
        ArgumentNullException.ThrowIfNull(domain);
        _domain = domain;
        _analysis = analysis;
        _entities = domain.Types.OfType<Entity>()
            .GroupBy(entity => entity.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        Build();
    }

    /// <summary>True when invoking <paramref name="actionName"/> on <paramref name="entity"/> can read the actor.</summary>
    public bool ActionReadsActor(Entity entity, string actionName) => Reads(ActionKey(entity.Name, actionName));

    /// <summary>True when creating <paramref name="entity"/> can read the actor.</summary>
    public bool CreateReadsActor(Entity entity) => Reads(CreateKey(entity.Name));

    /// <summary>
    /// True when the handler of <paramref name="subscription"/> on <paramref name="owner"/>
    /// can read the actor: its effects, or the stage policies lowering guards every handler with.
    /// </summary>
    public bool HandlerReadsActor(Entity owner, StageSubscription subscription) {
        var edges = new HashSet<string>(StringComparer.Ordinal);
        var peer = TargetOf(owner, subscription.RelationshipName);
        if (StagePoliciesReadActor(owner)
            || Collect(owner, subscription.Effects, edges, Bind(null, subscription.PeerBinding, peer)))
            return true;
        return edges.Any(Reads);
    }

    private bool Reads(string key) {
        _reads ??= Solve();
        return _reads.Contains(key);
    }

    private static string ActionKey(string entity, string action) => $"action:{entity}.{action}";
    private static string CreateKey(string entity) => $"create:{entity}";
    private static string EntryKey(string entity, string stage) => $"entry:{entity}.{stage}";
    private static string ExitKey(string entity) => $"exit:{entity}";
    private static string NotifyKey(string entity, string stage) => $"notify:{entity}.{stage}";

    private void Build() {
        foreach (var entity in _entities.Values) {
            foreach (var group in entity.Actions
                         .Select(action => (Action: action, Stage: (Stage?)null))
                         .Concat(entity.Stages.SelectMany(stage => stage.Actions.Select(action => (Action: action, Stage: (Stage?)stage))))
                         .GroupBy(pair => pair.Action.Name, StringComparer.Ordinal)) {
                var key = ActionKey(entity.Name, group.Key);
                var edges = Edges(key);
                // Lowering guards every action with the stage policies of every stage, not just its own.
                var direct = StagePoliciesReadActor(entity);
                foreach (var (action, _) in group) {
                    direct |= action.Policies.Any(policy => PolicyReadsActor(entity, policy));
                    direct |= Collect(entity, action.Effects, edges, ParameterBinders(action));
                }
                _direct[key] = direct;
            }

            var createEdges = Edges(CreateKey(entity.Name));
            var createDirect = StagePoliciesReadActor(entity) || ConstructionInvariantsReadActor(entity);
            if (entity.InitialStage is { } initial) {
                createEdges.Add(EntryKey(entity.Name, initial.Name));
                createEdges.Add(NotifyKey(entity.Name, initial.Name));
            }
            _direct[CreateKey(entity.Name)] = createDirect;

            foreach (var stage in entity.Stages) {
                var entryKey = EntryKey(entity.Name, stage.Name);
                _direct[entryKey] = Collect(entity, stage.OnEntryEffects, Edges(entryKey))
                    || stage.Policies.Any(policy => PolicyReadsActor(entity, policy));
            }
            var exitKey = ExitKey(entity.Name);
            var exitEdges = Edges(exitKey);
            _direct[exitKey] = entity.Stages.Aggregate(false, (reads, stage) => Collect(entity, stage.OnExitEffects, exitEdges) | reads);
        }

        // A stage entry notifies every same-domain subscriber whose relationship targets the entity.
        foreach (var subscriber in _entities.Values) {
            var subscriptions = subscriber.Subscriptions
                .Concat(subscriber.Stages.SelectMany(stage => stage.Subscriptions));
            foreach (var subscription in subscriptions) {
                var navigation = subscriber.Navigations.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, subscription.RelationshipName, StringComparison.Ordinal));
                if (navigation is null || !_entities.ContainsKey(navigation.Target.TypeName))
                    continue;
                foreach (var stageName in subscription.StageNames) {
                    var key = NotifyKey(navigation.Target.TypeName, stageName);
                    var edges = Edges(key);
                    var reads = StagePoliciesReadActor(subscriber)
                        | Collect(subscriber, subscription.Effects, edges,
                            Bind(null, subscription.PeerBinding, navigation.Target.TypeName));
                    _direct[key] = (_direct.TryGetValue(key, out var prior) && prior) || reads;
                }
            }
        }

        // A stage entry that fires a cross-domain hook carrying the principal reads it in that
        // subscriber's handler. The workspace compiler feeds back the composed hooks until they are stable.
        var hooks = RuntimeAnalysisCache.BoundSession(_domain)?.Options.SubscriptionHooks ?? [];
        foreach (var hook in hooks) {
            if (hook.CarriesPrincipal
                && hook.ObservableKind == SubscriptionObservableKind.Stage
                && string.Equals(hook.ProducerDomainName, _domain.Name, StringComparison.Ordinal)
                && _entities.TryGetValue(hook.ProducerEntityName, out var producer)
                && producer.Stages.Any(stage => string.Equals(stage.Name, hook.ObservableName, StringComparison.Ordinal)))
                _direct[NotifyKey(hook.ProducerEntityName, hook.ObservableName)] = true;
        }
    }

    private bool StagePoliciesReadActor(Entity entity) =>
        entity.Stages.Any(stage => stage.Policies.Any(policy => PolicyReadsActor(entity, policy)));

    private HashSet<string> Edges(string key) {
        if (!_edges.TryGetValue(key, out var edges))
            _edges[key] = edges = new HashSet<string>(StringComparer.Ordinal);
        return edges;
    }

    private HashSet<string> Solve() {
        var reads = new HashSet<string>(_direct.Where(pair => pair.Value).Select(pair => pair.Key), StringComparer.Ordinal);
        var callers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (key, targets) in _edges) {
            foreach (var target in targets) {
                if (!callers.TryGetValue(target, out var list))
                    callers[target] = list = [];
                list.Add(key);
            }
        }
        var pending = new Queue<string>(reads);
        while (pending.Count > 0) {
            var key = pending.Dequeue();
            if (!callers.TryGetValue(key, out var list))
                continue;
            foreach (var caller in list) {
                if (reads.Add(caller))
                    pending.Enqueue(caller);
            }
        }
        return reads;
    }

    /// <summary>
    /// Adds the bodies <paramref name="effects"/> run to <paramref name="edges"/> and returns true
    /// when an effect reads the actor itself.
    /// </summary>
    /// <param name="binders">Names bound to a local entity in scope: loop and peer binders, entity-typed action parameters.</param>
    private bool Collect(
        Entity owner, IEnumerable<Effect> effects, HashSet<string> edges,
        IReadOnlyDictionary<string, string>? binders = null) {
        var reads = false;
        foreach (var effect in effects) {
            switch (effect) {
                case InvokeActionEffect invoke:
                    if (invoke.TargetRelationship is null)
                        edges.Add(ActionKey(owner.Name, invoke.ActionName));
                    else if (TargetOf(owner, invoke.TargetRelationship, binders) is { } invokeTarget)
                        edges.Add(ActionKey(invokeTarget, invoke.ActionName));
                    else
                        reads |= ImportedActionUsesActor(owner, invoke.TargetRelationship, invoke.ActionName);
                    break;
                case ForEachInvokeEffect fanOut:
                    if (TargetOf(owner, fanOut.RelationshipName, binders) is { } fanOutTarget) {
                        edges.Add(ActionKey(fanOutTarget, fanOut.ActionName));
                        reads |= fanOut.Predicate is ForEachNamedPolicy named
                            && ActorPolicies(_entities[fanOutTarget]).Contains(named.PolicyName);
                    }
                    break;
                case StageTransitionEffect transition:
                    edges.Add(EntryKey(owner.Name, transition.TargetStage.StageName));
                    edges.Add(NotifyKey(owner.Name, transition.TargetStage.StageName));
                    edges.Add(ExitKey(owner.Name));
                    break;
                case CreateEntityInstance create:
                    if (_entities.ContainsKey(create.Type.TypeName))
                        edges.Add(CreateKey(create.Type.TypeName));
                    break;
                case CreateEntityInRelationshipEffect createIn:
                    if (TargetOf(owner, createIn.RelationshipName, binders) is { } createTarget)
                        edges.Add(CreateKey(createTarget));
                    break;
                case ConditionalEffect conditional:
                    reads |= Collect(owner, conditional.ThenEffects, edges, binders);
                    reads |= Collect(owner, conditional.ElseEffects ?? [], edges, binders);
                    break;
                case CompositeEffect composite:
                    reads |= Collect(owner, composite.Effects, edges, binders);
                    break;
                case ForEachEffect loop:
                    reads |= Collect(owner, loop.Body, edges, Bind(binders, loop.BinderName, TargetOf(owner, loop.RelationshipName, binders)));
                    break;
            }
            reads |= ExpressionsReadActor(owner, effect);
        }
        return reads;
    }

    /// <summary>True when an expression directly under <paramref name="node"/> (not a nested effect) reads the actor.</summary>
    private bool ExpressionsReadActor(Entity owner, Node node) {
        foreach (var child in node.Children) {
            switch (child) {
                case null or Effect:
                    continue;
                case DomainExpression expression when ExpressionReadsActor(owner, expression):
                    return true;
                case DomainExpression:
                    continue;
                default:
                    if (ExpressionsReadActor(owner, child))
                        return true;
                    break;
            }
        }
        return false;
    }

    private bool PolicyReadsActor(Entity owner, Policy policy) =>
        policy.Expression is QualifiedPolicyReference or Not { Operand: QualifiedPolicyReference }
        || ExpressionReadsActor(owner, policy.Expression);

    private bool ExpressionReadsActor(Entity owner, DomainExpression expression) {
        if (expression is QualifiedPolicyReference || ActorExpressionFacts.ContainsActorNode(expression))
            return true;
        if (expression is PropertyAccess property && ActorPolicies(owner).Contains(property.Name))
            return true;
        // A binder's or navigation's policy (`x.Approved`) may belong to any local entity: over-approximate.
        if (expression is MemberAccess member
            && _entities.Values.Any(entity => ActorPolicies(entity).Contains(member.MemberName)))
            return true;
        foreach (var child in expression.Children.OfType<DomainExpression>()) {
            if (ExpressionReadsActor(owner, child))
                return true;
        }
        return false;
    }

    /// <summary>The names of <paramref name="owner"/>'s policies that read the actor, directly or through another policy.</summary>
    private HashSet<string> ActorPolicies(Entity owner) {
        if (_actorPolicies.TryGetValue(owner.Name, out var cached))
            return cached;
        var names = new HashSet<string>(StringComparer.Ordinal);
        _actorPolicies[owner.Name] = names;
        var policies = owner.Policies.Concat(owner.Stages.SelectMany(stage => stage.Policies)).ToList();
        bool changed;
        do {
            changed = false;
            foreach (var policy in policies) {
                if (names.Contains(policy.Name))
                    continue;
                if (PolicyReadsActor(owner, policy)) {
                    names.Add(policy.Name);
                    changed = true;
                }
            }
        } while (changed);
        return names;
    }

    private bool ConstructionInvariantsReadActor(Entity entity) {
        var actorPolicies = entity.Policies.Where(policy => PolicyReadsActor(entity, policy)).ToList();
        if (actorPolicies.Count == 0)
            return false;
        // Without the structure facts every actor policy counts: construction invariants are a subset.
        if (_analysis?.GetMetadata<EntityStructureMetadata>(entity) is not { } structure)
            return true;
        var properties = DirectRelationshipFacts.GetProperties(_domain, entity, _analysis);
        return actorPolicies.Any(policy => ConstructionInvariantFacts.Classify(entity, structure, policy, properties).IsInvariant);
    }

    private static IReadOnlyDictionary<string, string>? Bind(
        IReadOnlyDictionary<string, string>? binders, string? name, string? entityName) {
        if (string.IsNullOrEmpty(name) || entityName is null)
            return binders;
        var bound = binders is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(binders, StringComparer.Ordinal);
        bound[name] = entityName;
        return bound;
    }

    /// <summary>Entity-typed action parameters, which an effect can invoke through (<c>invoke param.Action</c>).</summary>
    private IReadOnlyDictionary<string, string>? ParameterBinders(Action action) {
        IReadOnlyDictionary<string, string>? binders = null;
        foreach (var parameter in action.Parameters) {
            if (_entities.ContainsKey(parameter.Type.TypeName))
                binders = Bind(binders, parameter.Name, parameter.Type.TypeName);
        }
        return binders;
    }

    private string? TargetOf(Entity owner, string relationshipName, IReadOnlyDictionary<string, string>? binders) =>
        TargetOf(owner, relationshipName)
        ?? (binders is not null && binders.TryGetValue(relationshipName, out var bound) ? bound : null);

    private string? TargetOf(Entity owner, string relationshipName) {
        var navigation = owner.Navigations.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal));
        return navigation is not null && _entities.ContainsKey(navigation.Target.TypeName)
            ? navigation.Target.TypeName
            : null;
    }

    /// <summary>A cross-domain invoke reads the actor when the imported contract action says so.</summary>
    private bool ImportedActionUsesActor(Entity owner, string relationshipName, string actionName) {
        var navigation = owner.Navigations.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal));
        if (navigation is null)
            return false;
        foreach (var contract in _domain.ImportedContracts) {
            foreach (var surface in contract.EntitySurfaces) {
                if (!string.Equals(surface.Entity, navigation.Target.TypeName, StringComparison.Ordinal))
                    continue;
                if (surface.Actions.Any(action => action.UsesActor
                        && string.Equals(action.Name, actionName, StringComparison.Ordinal)))
                    return true;
            }
        }
        return false;
    }
}
