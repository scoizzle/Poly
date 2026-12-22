// EffectAnalyzer partial: recursive invoke cycle detection (#535, #1101).
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

internal sealed partial class EffectAnalyzer {
    [ThreadStatic] private static long _invokeCycleWork;

    /// <summary>Work units the invoke-cycle analysis has performed on this thread (#1125): graph edges
    /// visited, reach evaluations, and effect steps walked. A linear pass over a chain grows this
    /// linearly; the scaling guard in <c>InvokeCycleTests</c> uses it instead of a wall clock.</summary>
    internal static long InvokeCycleWork => _invokeCycleWork;

    internal static void ResetInvokeCycleWork() => _invokeCycleWork = 0;

    private static void CountInvokeWork(long amount = 1) => _invokeCycleWork += amount;

    /// <summary>
    /// DMEFF021: refuse every recursive invoke cycle in the domain (owner ruling 2026-11-23, #1101). A guard does not
    /// make recursion safe: the simulator stops a deep chain cleanly, but the printed C# has no invoke depth guard and
    /// overflows the process.
    /// <para>
    /// Every copy of an action is its own node: the entity-level copy and each stage's copy, plus one node per stage
    /// entry and exit. An invoke on the same instance reaches the copy the module dispatches for the instance's
    /// <i>current</i> stage at the moment of the invoke: the stage's copy when that stage declares the action, else the
    /// entity-level copy. So the walk carries the set of stages the instance may be in:
    /// </para>
    /// <list type="bullet">
    ///   <item>a stage action, stage entry or stage exit body starts in <c>{that stage}</c>;</item>
    ///   <item>an entity-level body starts in every stage, or "no stage" for a stageless entity;</item>
    ///   <item><c>transition to T</c> sets it to <c>{T}</c> for the effects after it, or to every stage when T's
    ///   entry, flattened, can transition or invoke on the same instance: lowering inlines that entry right after the
    ///   stage assignment, so it may move the instance again before the next effect runs;</item>
    ///   <item>a conditional joins its branches (with no else, joins with the incoming set);</item>
    ///   <item>a <c>for</c> body may run zero or more times, so its result joins its incoming set;</item>
    ///   <item>after a same-instance invoke it becomes every stage, because the callee may transition.</item>
    /// </list>
    /// <para>
    /// An invoke across a relationship, a binder or an entity parameter reaches every copy of the action on the target
    /// entity (the target instance's stage is unknown). Edges are every invoke (same instance, over a relationship, a
    /// binder or an entity parameter, and the <c>for … invoke</c> fan-out, whether guarded or not), a transition into
    /// the target stage's entry and out of the possible current stages' exits, and a create's initial entry. A cycle is
    /// reported when it passes through an action: a cycle of transitions alone is DMEFF013's rule, which allows a
    /// guarded one. A subscription handler is not an edge: the printed notify dispatch has its own depth guard, so a
    /// cycle driven only by subscriptions is not DMEFF021. It does count when widening the stage set after a
    /// transition into a watched stage: lowering runs those handlers before the body's next effect, and a handler
    /// may move this instance (see <see cref="SubscribersMayChangeStage"/>). A create-in widens the same way: no
    /// transition occurs, but lowering still notifies the creator's subscriptions watching the new child's initial
    /// stage, and that handler runs on this instance.
    /// </para>
    /// <para>
    /// #1116: an invoke over a relationship, a binder or an entity parameter, or a create whose initial entry invokes
    /// back, may land on <i>this same instance</i> and move its stage. After such an effect the walk widens the stage
    /// set to every stage when the target's type-level reach (over the action/entry call graph, ignoring stages)
    /// includes a transition on this entity type; a reach that never touches this type cannot move it. The decision is
    /// made at the type level: a same-type relationship may alias this instance, so it is treated as may-alias.
    /// </para>
    /// <para>#1125: the graph is built from one index of action copies, entries, exits and handlers. The reach
    /// question is one memoized boolean per (self type, node) computed bottom-up over the SCC condensation, and the
    /// cycle report is one iterative Tarjan pass over the action graph.</para>
    /// </summary>
    private static void ValidateInvokeCycles(AnalysisContext context, Domain domain) {
        // A duplicated entity name is the structural pass's error; the graph takes the first of each name.
        var entities = new Dictionary<string, Entity>(StringComparer.Ordinal);
        foreach (var candidate in domain.Types.OfType<Entity>())
            entities.TryAdd(candidate.Name, candidate);
        var graph = new InvokeGraph(entities);
        var none = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var action in entity.Actions)
                graph.Walk(InvokeGraph.ActionNode(entity.Name, null, action.Name), entity, null, action, action.Effects, none);
            foreach (var stage in entity.Stages) {
                foreach (var action in stage.Actions)
                    graph.Walk(
                        InvokeGraph.ActionNode(entity.Name, stage.Name, action.Name),
                        entity, stage.Name, action, action.Effects, none);
                graph.Walk(InvokeGraph.EntryNode(entity.Name, stage.Name), entity, stage.Name, null, stage.OnEntryEffects, none);
                graph.Walk(InvokeGraph.ExitNode(entity.Name, stage.Name), entity, stage.Name, null, stage.OnExitEffects, none);
            }
        }

        graph.ReportCycles(context, entities);
    }

    private sealed class InvokeGraph {
        private const char Separator = '\u0001';

        private sealed record ActionCopy(string Node, Entity Entity, Action Action, string? Stage);

        private sealed class ReachNode(string key, Entity entity, Action? action, IReadOnlyList<Effect> effects) {
            public string Key { get; } = key;
            public Entity Entity { get; } = entity;
            public Action? Action { get; } = action;
            public IReadOnlyList<Effect> Effects { get; } = effects;
            public HashSet<string> Edges { get; } = new(StringComparer.Ordinal);
            public HashSet<string> TransitionsOn { get; } = new(StringComparer.Ordinal);
        }

        private sealed record SccResult(List<List<string>> Components, Dictionary<string, int> ComponentOf);

        private readonly IReadOnlyDictionary<string, Entity> entities;
        private readonly Dictionary<string, HashSet<string>> _edges = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _subscriptionMovesStage = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Entity, string Action), List<ActionCopy>> _copiesByAction = new();
        private readonly Dictionary<(string Entity, string? Stage, string Action), string> _copyNodeBySlot = new();
        private readonly Dictionary<(string Entity, string Stage), Stage> _stagesByKey = new();
        private readonly List<ActionCopy> _allCopies = [];
        private readonly List<(string Node, string Entity)> _actions = [];
        private readonly Dictionary<(string Entity, string Relationship), string> _navigationTargets = new();
        private readonly Dictionary<(string Entity, string Relationship, string Stage), bool> _creatorWatches = new();
        private readonly Dictionary<(string Publisher, string Stage), List<string>> _subscribersByStage = new();
        private readonly Dictionary<string, ReachNode> _reachNodes = new(StringComparer.Ordinal);
        private readonly List<ReachNode> _reachNodeList = [];
        private readonly Dictionary<(string Self, string Node), bool> _reachMemo = new();
        private readonly SccResult _reachScc;

        /// <summary>Every action copy, in declaration order, with its entity.</summary>
        public List<(string Node, string Entity)> Actions => _actions;

        public static string ActionNode(string entity, string? stage, string action) =>
            $"{entity}{Separator}{stage ?? ""}{Separator}action{Separator}{action}";
        public static string EntryNode(string entity, string stage) => $"{entity}{Separator}{stage}{Separator}entry{Separator}";
        public static string ExitNode(string entity, string stage) => $"{entity}{Separator}{stage}{Separator}exit{Separator}";

        public InvokeGraph(IReadOnlyDictionary<string, Entity> entities) {
            this.entities = entities;
            foreach (var entity in entities.Values) {
                foreach (var stage in entity.Stages)
                    _stagesByKey[(entity.Name, stage.Name)] = stage;
                foreach (var navigation in entity.Navigations)
                    _navigationTargets.TryAdd((entity.Name, navigation.Name), navigation.Target.TypeName);
                foreach (var action in entity.Actions)
                    AddCopy(entity, null, action);
                foreach (var stage in entity.Stages)
                    foreach (var action in stage.Actions)
                        AddCopy(entity, stage.Name, action);
            }
            BuildSubscriptionIndex();
            foreach (var copy in _allCopies)
                AddReachNode(copy.Node, copy.Entity, copy.Action, copy.Action.Effects);
            foreach (var entity in entities.Values) {
                foreach (var stage in entity.Stages) {
                    AddReachNode(EntryNode(entity.Name, stage.Name), entity, null, stage.OnEntryEffects);
                    AddReachNode(ExitNode(entity.Name, stage.Name), entity, null, stage.OnExitEffects);
                }
            }
            foreach (var node in _reachNodeList.ToArray())
                CollectReachEdges(node);
            _reachScc = Tarjan(
                _reachNodeList.Select(node => node.Key).ToArray(),
                key => _reachNodes[key].Edges);
            ComputeReachMemo();
        }

        private void AddCopy(Entity entity, string? stage, Action action) {
            var node = ActionNode(entity.Name, stage, action.Name);
            var copy = new ActionCopy(node, entity, action, stage);
            if (!_copiesByAction.TryGetValue((entity.Name, action.Name), out var copies)) {
                copies = [];
                _copiesByAction[(entity.Name, action.Name)] = copies;
            }
            copies.Add(copy);
            _copyNodeBySlot[(entity.Name, stage, action.Name)] = node;
            _allCopies.Add(copy);
            _actions.Add((node, entity.Name));
        }

        private void BuildSubscriptionIndex() {
            foreach (var subscriber in entities.Values) {
                var ordinal = 0;
                foreach (var subscription in SubscriptionsOf(subscriber)) {
                    ordinal++;
                    var target = NavigationTarget(subscriber, subscription.RelationshipName);
                    if (target is not null) {
                        foreach (var stageName in subscription.StageNames.Distinct(StringComparer.Ordinal)) {
                            var key = $"{subscriber.Name}{Separator}when{Separator}{ordinal}{Separator}{stageName}";
                            if (!_subscribersByStage.TryGetValue((target, stageName), out var keys)) {
                                keys = [];
                                _subscribersByStage[(target, stageName)] = keys;
                            }
                            keys.Add(key);
                            AddReachNode(key, subscriber, null, subscription.Effects);
                        }
                    }
                    foreach (var stageName in subscription.StageNames.Distinct(StringComparer.Ordinal))
                        _creatorWatches[(subscriber.Name, subscription.RelationshipName, stageName)] = true;
                }
            }
        }

        private void AddReachNode(string key, Entity entity, Action? action, IReadOnlyList<Effect> effects) {
            if (_reachNodes.ContainsKey(key))
                return;
            var node = new ReachNode(key, entity, action, effects);
            _reachNodes[key] = node;
            _reachNodeList.Add(node);
        }

        private void AddReachEdge(ReachNode node, string target) {
            if (_reachNodes.ContainsKey(target) && node.Edges.Add(target))
                CountInvokeWork();
        }

        /// <summary>Collects one reach node's outgoing dependencies in one iterative pass over its body,
        /// with the local binder environment each nested <c>for</c> establishes (#1125).</summary>
        private void CollectReachEdges(ReachNode node) {
            var work = new Stack<(IReadOnlyList<Effect> Effects, IReadOnlyDictionary<string, string> Binders, Entity Entity, Action? Action)>();
            work.Push((node.Effects, NoBinders, node.Entity, node.Action));
            while (work.Count > 0) {
                var (effects, binders, entity, action) = work.Pop();
                foreach (var effect in effects) {
                    CountInvokeWork();
                    switch (effect) {
                        case StageTransitionEffect transition:
                            node.TransitionsOn.Add(entity.Name);
                            if (_stagesByKey.ContainsKey((entity.Name, transition.TargetStage.StageName)))
                                AddReachEdge(node, EntryNode(entity.Name, transition.TargetStage.StageName));
                            foreach (var source in entity.Stages)
                                AddReachEdge(node, ExitNode(entity.Name, source.Name));
                            AddSubscriberEdges(node, entity.Name, transition.TargetStage.StageName);
                            break;
                        case InvokeActionEffect invoke:
                            if (invoke.TargetRelationship is null)
                                AddActionCopyEdges(node, entity.Name, invoke.ActionName);
                            else if (TargetOf(entity, action, binders, invoke.TargetRelationship) is { } target)
                                AddActionCopyEdges(node, target, invoke.ActionName);
                            break;
                        case ForEachInvokeEffect fan:
                            if (NavigationTarget(entity, fan.RelationshipName) is { } fanTarget)
                                AddActionCopyEdges(node, fanTarget, fan.ActionName);
                            break;
                        case ForEachEffect loop:
                            var inner = new Dictionary<string, string>(binders, StringComparer.Ordinal);
                            if (NavigationTarget(entity, loop.RelationshipName) is { } loopTarget)
                                inner[loop.BinderName] = loopTarget;
                            work.Push((loop.Body, inner, entity, action));
                            break;
                        case ConditionalEffect conditional:
                            if (conditional.ElseEffects is { Count: > 0 } elseEffects)
                                work.Push((elseEffects, binders, entity, action));
                            work.Push((conditional.ThenEffects, binders, entity, action));
                            break;
                        case CompositeEffect composite:
                            work.Push((composite.Effects, binders, entity, action));
                            break;
                        case CreateEntityInRelationshipEffect createIn:
                            if (NavigationTarget(entity, createIn.RelationshipName) is { } createdName
                                && entities.TryGetValue(createdName, out var createdEntity)
                                && createdEntity.InitialStage is { } initial) {
                                AddReachEdge(node, EntryNode(createdName, initial.Name));
                                if (CreatorWatchesCreatedStage(entity, createIn.RelationshipName, initial.Name))
                                    AddSubscriberEdges(node, createdEntity.Name, initial.Name);
                            }
                            break;
                        case CreateEntityInstance create:
                            if (entities.TryGetValue(create.Type.TypeName, out var createdType)
                                && createdType.InitialStage is { } createdInitial)
                                AddReachEdge(node, EntryNode(create.Type.TypeName, createdInitial.Name));
                            break;
                    }
                }
            }
        }

        private void AddActionCopyEdges(ReachNode node, string entityName, string actionName) {
            if (!_copiesByAction.TryGetValue((entityName, actionName), out var copies))
                return;
            foreach (var copy in copies)
                AddReachEdge(node, copy.Node);
        }

        private void AddSubscriberEdges(ReachNode node, string publisherName, string stageName) {
            if (!_subscribersByStage.TryGetValue((publisherName, stageName), out var keys))
                return;
            foreach (var key in keys)
                AddReachEdge(node, key);
        }

        private void ComputeReachMemo() {
            var components = _reachScc.Components;
            foreach (var self in entities.Values) {
                var selfName = self.Name;
                var reach = new bool[components.Count];
                for (var i = 0; i < components.Count; i++) {
                    var local = false;
                    foreach (var key in components[i]) {
                        CountInvokeWork();
                        if (_reachNodes[key].TransitionsOn.Contains(selfName)) {
                            local = true;
                            break;
                        }
                    }
                    var value = local;
                    if (!value) {
                        foreach (var key in components[i]) {
                            foreach (var edge in _reachNodes[key].Edges) {
                                CountInvokeWork();
                                if (_reachScc.ComponentOf.TryGetValue(edge, out var target)
                                    && target != i && reach[target]) {
                                    value = true;
                                    break;
                                }
                                if (value) break;
                            }
                            if (value) break;
                        }
                    }
                    reach[i] = value;
                }
                foreach (var node in _reachNodeList) {
                    _reachMemo[(selfName, node.Key)] = reach[_reachScc.ComponentOf[node.Key]];
                    CountInvokeWork();
                }
            }
        }

        private bool ReachOf(string selfName, string nodeKey) =>
            _reachMemo.TryGetValue((selfName, nodeKey), out var value) && value;

        /// <summary>
        /// The edges of one body. <paramref name="stage"/> is the stage the body runs in (null for an entity-level
        /// action, which may run in any stage); <paramref name="binders"/> maps a <c>for</c> binder to its entity.
        /// </summary>
        public void Walk(
            string from, Entity entity, string? stage, Action? action,
            IReadOnlyList<Effect> effects, IReadOnlyDictionary<string, string> binders) {
            _ = WalkBody(from, entity, action, effects, binders, StartStages(entity, stage));
        }

        private static HashSet<string?> StartStages(Entity entity, string? stage) {
            if (stage is not null)
                return new HashSet<string?>(StringComparer.Ordinal) { stage };
            return AllStages(entity);
        }

        private static HashSet<string?> AllStages(Entity entity) =>
            entity.Stages.Count == 0
                ? new HashSet<string?>(StringComparer.Ordinal) { null }
                : new HashSet<string?>(entity.Stages.Select(s => (string?)s.Name), StringComparer.Ordinal);

        /// <summary>True when <paramref name="stageName"/>'s entry, flattened, can transition or invoke on the same
        /// instance, so lowering's inlined entry may leave the instance in some other stage.</summary>
        private bool EntryMayChangeStage(Entity entity, string stageName) =>
            _stagesByKey.TryGetValue((entity.Name, stageName), out var stage)
            && EffectsMayChangeStage(entity, stage.OnEntryEffects);

        /// <summary>
        /// Whether the flattened effects can move an instance of <paramref name="self"/> to another stage. A
        /// same-instance transition or invoke already counts (#1101). An invoke across a relationship, a binder or an
        /// entity parameter, and a create's initial entry, count only when their type-level reach (#1116) reaches
        /// stage-changing code on <paramref name="self"/>: the invoked instance may be this one, but a reach that never
        /// touches this entity type cannot move it.
        /// </summary>
        private bool EffectsMayChangeStage(Entity self, IReadOnlyList<Effect> effects) =>
            EffectsMayChangeStage(self, effects, NoBinders);

        /// <summary><paramref name="binders"/> maps a <c>for</c> binder to its entity, as in the reach graph:
        /// without it an invoke on a loop binder resolves to nothing and the body looks stage-preserving.</summary>
        private bool EffectsMayChangeStage(
            Entity self, IReadOnlyList<Effect> effects, IReadOnlyDictionary<string, string> binders) {
            foreach (var effect in effects) {
                switch (effect) {
                    case StageTransitionEffect:
                    case InvokeActionEffect { TargetRelationship: null }:
                        return true;
                    case InvokeActionEffect invoke:
                        if (TargetOf(self, null, binders, invoke.TargetRelationship!) is { } target
                            && ReachTransitions(self, target, invoke.ActionName))
                            return true;
                        break;
                    case ForEachInvokeEffect fan:
                        if (NavigationTarget(self, fan.RelationshipName) is { } fanTarget
                            && ReachTransitions(self, fanTarget, fan.ActionName))
                            return true;
                        break;
                    case CreateEntityInRelationshipEffect createIn:
                        if (NavigationTarget(self, createIn.RelationshipName) is { } createdName
                            && entities.TryGetValue(createdName, out var createdEntity)) {
                            if (ReachInitialEntry(self, createdName))
                                return true;
                            // The notify for the child's initial stage runs the creator's handler, which runs on
                            // this instance and may move it: the same site as the create-in cases below.
                            if (createdEntity.InitialStage is { } initial
                                && CreatorWatchesCreatedStage(self, createIn.RelationshipName, initial.Name)
                                && SubscribersMayChangeStage(self, createdEntity, initial.Name))
                                return true;
                        }
                        break;
                    case CreateEntityInstance create:
                        if (ReachInitialEntry(self, create.Type.TypeName))
                            return true;
                        break;
                    case ConditionalEffect conditional:
                        if (EffectsMayChangeStage(self, conditional.ThenEffects, binders)
                            || (conditional.ElseEffects is { } elseEffects
                                && EffectsMayChangeStage(self, elseEffects, binders)))
                            return true;
                        break;
                    case CompositeEffect composite:
                        if (EffectsMayChangeStage(self, composite.Effects, binders))
                            return true;
                        break;
                    case ForEachEffect loop:
                        var inner = new Dictionary<string, string>(binders, StringComparer.Ordinal);
                        if (NavigationTarget(self, loop.RelationshipName) is { } loopTarget)
                            inner[loop.BinderName] = loopTarget;
                        if (EffectsMayChangeStage(self, loop.Body, inner))
                            return true;
                        break;
                }
            }
            return false;
        }

        private static readonly IReadOnlyDictionary<string, string> NoBinders =
            new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// #1116: the type-level reach of an invoke, ignoring stages. True when any action copy of
        /// <paramref name="actionName"/> on <paramref name="entityName"/> can transition an instance of
        /// <paramref name="self"/>. The starting entity can be a different type; the walk follows every invoke back,
        /// so a reach that lands on <paramref name="self"/>'s type counts even when the invoked instance was reached
        /// through another relationship. Same-type relationships may alias this instance (the analysis cannot prove
        /// them distinct), so this is deliberately conservative.
        /// </summary>
        private bool ReachTransitions(Entity self, string entityName, string actionName) =>
            ReachActionCopies(self, entityName, actionName);

        private bool ReachActionCopies(Entity self, string entityName, string actionName) {
            if (!_copiesByAction.TryGetValue((entityName, actionName), out var copies))
                return false;
            foreach (var copy in copies) {
                CountInvokeWork();
                if (ReachOf(self.Name, copy.Node))
                    return true;
            }
            return false;
        }

        private bool ReachInitialEntry(Entity self, string entityName) =>
            entities.TryGetValue(entityName, out var created)
            && created.InitialStage is { } initial
            && ReachEntryOf(self, entityName, initial.Name);

        /// <summary>A stage entry reached by a transition: lowering inlines it right after the stage assignment, so
        /// the reach continues through it.</summary>
        private bool ReachEntryOf(Entity self, string entityName, string stageName) =>
            _stagesByKey.ContainsKey((entityName, stageName))
            && ReachOf(self.Name, EntryNode(entityName, stageName));

        /// <summary>A stage exit reached by a transition out of the possible current stages. Type-level reach does
        /// not know the source stage, so every exit of the entity is followed.</summary>
        private bool ReachExitOf(Entity self, string entityName, string stageName) =>
            _stagesByKey.ContainsKey((entityName, stageName))
            && ReachOf(self.Name, ExitNode(entityName, stageName));

        /// <summary>
        /// Whether <paramref name="stageName"/> is watched by a <c>when</c> handler on some entity whose relationship
        /// targets <paramref name="entity"/>, and that handler's body can move an instance of <paramref name="entity"/>.
        /// Lowering emits the notify dispatch right after the stage assignment and before the next effect of the
        /// transition's body, so such a handler runs there and may move this instance again. This widens the stage set
        /// only: a subscription is not an invoke-graph edge, so a cycle with no invoke re-entry stays out of DMEFF021.
        /// </summary>
        private bool SubscribersMayChangeStage(Entity entity, string stageName) =>
            SubscribersMayChangeStage(entity, entity, stageName);

        /// <summary>The memoized form for a publisher other than <paramref name="self"/>'s own type (a create-in's
        /// new child), whose subscriptions run on <paramref name="self"/> as well: the key carries both types,
        /// because the same publisher and stage may or may not move a given instance's entity type.</summary>
        private bool SubscribersMayChangeStage(Entity self, Entity publisher, string stageName) {
            var cacheKey = $"{self.Name}{Separator}{publisher.Name}{Separator}{stageName}";
            if (_subscriptionMovesStage.TryGetValue(cacheKey, out var cached))
                return cached;
            var moves = false;
            if (_subscribersByStage.TryGetValue((publisher.Name, stageName), out var keys)) {
                foreach (var key in keys) {
                    CountInvokeWork();
                    if (ReachOf(self.Name, key)) {
                        moves = true;
                        break;
                    }
                }
            }
            _subscriptionMovesStage[cacheKey] = moves;
            return moves;
        }

        /// <summary>Every <c>when</c> handler on the entity, entity-level and per stage. A stage-scoped handler is
        /// included: the subscriber's stage is unknown here, so it may be in the stage that gates the handler.</summary>
        private static IEnumerable<StageSubscription> SubscriptionsOf(Entity entity) {
            foreach (var subscription in entity.Subscriptions)
                yield return subscription;
            foreach (var stage in entity.Stages)
                foreach (var subscription in stage.Subscriptions)
                    yield return subscription;
        }

        /// <summary>
        /// The gate lowering uses for a create-in's initial notify (DomainModuleLowering.Create): only when the
        /// creator has a subscription over the create-in's own relationship that watches the child's initial stage
        /// does the printed create emit <c>Notify{Initial}Subscribers</c> on the new child. Without such an entry no
        /// handler runs on the creator, so the create-in cannot move it.
        /// </summary>
        private bool CreatorWatchesCreatedStage(Entity creator, string relationshipName, string stageName) =>
            _creatorWatches.ContainsKey((creator.Name, relationshipName, stageName));

        /// <summary>Walks a body from the possible current stages and returns the stages it may leave the instance in.</summary>
        private HashSet<string?> WalkBody(
            string from, Entity entity, Action? action,
            IReadOnlyList<Effect> effects, IReadOnlyDictionary<string, string> binders, HashSet<string?> current) {
            var stages = new HashSet<string?>(current, StringComparer.Ordinal);
            foreach (var effect in effects) {
                CountInvokeWork();
                switch (effect) {
                    case InvokeActionEffect invoke:
                        if (invoke.TargetRelationship is null) {
                            // Same instance: dispatch against the stage it is in at this effect.
                            foreach (var stage in stages)
                                if (CopyFor(entity, stage, invoke.ActionName) is { } copy)
                                    Edge(from, copy);
                            // The callee may transition, so the next effect sees any stage.
                            stages = AllStages(entity);
                        }
                        else if (TargetOf(entity, action, binders, invoke.TargetRelationship) is { } target) {
                            // Another instance: its stage is unknown, so every copy of the name can run.
                            foreach (var copy in CopiesOn(target, invoke.ActionName))
                                Edge(from, copy);
                            // #1116: the invoked instance may be this one; a reach through it that transitions this
                            // entity type leaves the instance in any stage before the next effect runs.
                            if (ReachTransitions(entity, target, invoke.ActionName))
                                stages = AllStages(entity);
                        }
                        break;
                    case ForEachInvokeEffect fan:
                        if (NavigationTarget(entity, fan.RelationshipName) is { } fanTarget) {
                            foreach (var copy in CopiesOn(fanTarget, fan.ActionName))
                                Edge(from, copy);
                            if (ReachTransitions(entity, fanTarget, fan.ActionName))
                                stages = AllStages(entity);
                        }
                        break;
                    case ForEachEffect loop:
                        var inner = new Dictionary<string, string>(binders, StringComparer.Ordinal);
                        if (NavigationTarget(entity, loop.RelationshipName) is { } loopTarget)
                            inner[loop.BinderName] = loopTarget;
                        // Zero or more iterations: the result includes the incoming stages, and a later
                        // iteration may start from a stage an earlier one reached.
                        var combined = new HashSet<string?>(stages, StringComparer.Ordinal);
                        while (true) {
                            var after = WalkBody(
                                from, entity, action, loop.Body, inner, new HashSet<string?>(combined, StringComparer.Ordinal));
                            var grown = new HashSet<string?>(combined, StringComparer.Ordinal);
                            grown.UnionWith(after);
                            if (grown.SetEquals(combined))
                                break;
                            combined = grown;
                        }
                        stages = combined;
                        break;
                    case ConditionalEffect conditional:
                        var then = WalkBody(
                            from, entity, action, conditional.ThenEffects, binders,
                            new HashSet<string?>(stages, StringComparer.Ordinal));
                        var otherwise = conditional.ElseEffects is { Count: > 0 } elseEffects
                            ? WalkBody(
                                from, entity, action, elseEffects, binders,
                                new HashSet<string?>(stages, StringComparer.Ordinal))
                            : new HashSet<string?>(stages, StringComparer.Ordinal);
                        stages = new HashSet<string?>(then, StringComparer.Ordinal);
                        stages.UnionWith(otherwise);
                        break;
                    case CompositeEffect composite:
                        stages = WalkBody(from, entity, action, composite.Effects, binders, stages);
                        break;
                    case StageTransitionEffect transition:
                        foreach (var left in stages)
                            if (left is not null)
                                Edge(from, ExitNode(entity.Name, left));
                        Edge(from, EntryNode(entity.Name, transition.TargetStage.StageName));
                        // Lowering emits the notify dispatch for the target stage before the next effect, so a
                        // watching handler that can move this instance leaves it in any stage too.
                        stages = EntryMayChangeStage(entity, transition.TargetStage.StageName)
                            || SubscribersMayChangeStage(entity, transition.TargetStage.StageName)
                            ? AllStages(entity)
                            : new HashSet<string?>(StringComparer.Ordinal) { transition.TargetStage.StageName };
                        break;
                    case CreateEntityInRelationshipEffect createIn:
                        if (NavigationTarget(entity, createIn.RelationshipName) is { } createdName) {
                            InitialEntry(from, createdName);
                            // The create-in lands the child in its initial stage without a transition, and
                            // lowering still dispatches that stage to the creator's subscriptions over this
                            // relationship, so a handler that moves this instance leaves it in any stage too.
                            if (ReachInitialEntry(entity, createdName)
                                || (entities.TryGetValue(createdName, out var createdEntity)
                                    && createdEntity.InitialStage is { } initial
                                    && CreatorWatchesCreatedStage(entity, createIn.RelationshipName, initial.Name)
                                    && SubscribersMayChangeStage(entity, createdEntity, initial.Name)))
                                stages = AllStages(entity);
                        }
                        break;
                    case CreateEntityInstance create:
                        InitialEntry(from, create.Type.TypeName);
                        if (ReachInitialEntry(entity, create.Type.TypeName))
                            stages = AllStages(entity);
                        break;
                }
            }
            return stages;
        }

        /// <summary>The copy a same-instance invoke runs in <paramref name="stage"/>: that stage's, else entity-level.</summary>
        private string? CopyFor(Entity entity, string? stage, string actionName) {
            if (stage is not null && _copyNodeBySlot.TryGetValue((entity.Name, stage, actionName), out var staged))
                return staged;
            return _copyNodeBySlot.TryGetValue((entity.Name, null, actionName), out var onEntity) ? onEntity : null;
        }

        /// <summary>Every copy of <paramref name="actionName"/> on the entity, entity-level and per stage.</summary>
        private IEnumerable<string> CopiesOn(string entityName, string actionName) {
            if (!_copiesByAction.TryGetValue((entityName, actionName), out var copies))
                yield break;
            foreach (var copy in copies)
                yield return copy.Node;
        }

        private void InitialEntry(string from, string entityName) {
            if (entities.TryGetValue(entityName, out var created) && created.InitialStage is { } initial)
                Edge(from, EntryNode(entityName, initial.Name));
        }

        private string? TargetOf(Entity entity, Action? action, IReadOnlyDictionary<string, string> binders, string name) {
            if (binders.TryGetValue(name, out var bound))
                return bound;
            if (NavigationTarget(entity, name) is { } navigated)
                return navigated;
            var parameter = action?.Parameters.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));
            return parameter is not null && entities.ContainsKey(parameter.Type.TypeName) ? parameter.Type.TypeName : null;
        }

        private string? NavigationTarget(Entity entity, string relationship) =>
            _navigationTargets.TryGetValue((entity.Name, relationship), out var target) ? target : null;

        private void Edge(string from, string to) {
            if (!_edges.TryGetValue(from, out var targets))
                _edges[from] = targets = new HashSet<string>(StringComparer.Ordinal);
            if (targets.Add(to))
                CountInvokeWork();
        }

        /// <summary>Reports one shortest cycle per cyclic SCC that contains an action (#1125). The SCC pass is
        /// iterative; a cycle's start is the first action in declaration order, preserving the reported path.</summary>
        public void ReportCycles(AnalysisContext context, IReadOnlyDictionary<string, Entity> entityOwners) {
            var nodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in _edges.Keys)
                nodes.Add(node);
            foreach (var targets in _edges.Values)
                foreach (var target in targets)
                    nodes.Add(target);
            foreach (var (node, _) in _actions)
                nodes.Add(node);
            var ordered = nodes.ToList();
            var scc = Tarjan(ordered, key => _edges.GetValueOrDefault(key) ?? []);
            var reported = new HashSet<int>();
            foreach (var (start, owner) in _actions) {
                if (!scc.ComponentOf.TryGetValue(start, out var componentId) || !reported.Add(componentId))
                    continue;
                var component = scc.Components[componentId];
                if (component.Count == 1 && !(_edges.TryGetValue(start, out var outgoing) && outgoing.Contains(start)))
                    continue;
                var members = new HashSet<string>(component, StringComparer.Ordinal);
                if (ShortestCycle(start, members) is not { } cycle)
                    continue;
                context.ReportError(
                    entityOwners[owner],
                    $"Entity '{owner}' has a recursive invoke cycle: {Describe(cycle)}. A recursive invoke is not " +
                    "supported, guarded or not: the printed C# has no invoke depth guard, so a recursion that runs deep " +
                    "overflows the process. Remove one invoke on the cycle.",
                    DomainModelDiagnosticCodes.InvokeCycle);
            }
        }

        /// <summary>The shortest path from <paramref name="start"/> back to itself within its SCC, start included at
        /// both ends.</summary>
        private List<string>? ShortestCycle(string start, HashSet<string> members) {
            var previous = new Dictionary<string, string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            foreach (var next in _edges.GetValueOrDefault(start) ?? []) {
                CountInvokeWork();
                if (!members.Contains(next))
                    continue;
                if (next == start)
                    return [start, start];
                if (previous.TryAdd(next, start))
                    queue.Enqueue(next);
            }
            while (queue.Count > 0) {
                var node = queue.Dequeue();
                foreach (var next in _edges.GetValueOrDefault(node) ?? []) {
                    CountInvokeWork();
                    if (!members.Contains(next))
                        continue;
                    if (next == start) {
                        var path = new List<string> { start, node };
                        for (var at = node; previous[at] != start; at = previous[at])
                            path.Insert(1, previous[at]);
                        path.Add(start);
                        return path;
                    }
                    if (previous.TryAdd(next, node))
                        queue.Enqueue(next);
                }
            }
            return null;
        }

        /// <summary>Iterative Tarjan SCC, emitting sink components first. One pass over <paramref name="nodes"/>.</summary>
        private static SccResult Tarjan(IReadOnlyList<string> nodes, Func<string, IEnumerable<string>> neighbors) {
            var count = nodes.Count;
            var idOf = new Dictionary<string, int>(count, StringComparer.Ordinal);
            for (var i = 0; i < count; i++)
                idOf[nodes[i]] = i;
            var adjacency = new int[count][];
            for (var i = 0; i < count; i++) {
                var targets = new List<int>();
                foreach (var neighbor in neighbors(nodes[i])) {
                    CountInvokeWork();
                    if (idOf.TryGetValue(neighbor, out var target))
                        targets.Add(target);
                }
                adjacency[i] = targets.ToArray();
            }
            var index = new int[count];
            Array.Fill(index, -1);
            var low = new int[count];
            var onStack = new bool[count];
            var stack = new int[count];
            var stackPointer = 0;
            var callStack = new Stack<(int Node, int NextEdge)>();
            var components = new List<List<string>>();
            var nextIndex = 0;
            for (var root = 0; root < count; root++) {
                if (index[root] >= 0)
                    continue;
                index[root] = low[root] = nextIndex++;
                stack[stackPointer++] = root;
                onStack[root] = true;
                callStack.Push((root, 0));
                while (callStack.Count > 0) {
                    var (node, edgeIndex) = callStack.Pop();
                    var targets = adjacency[node];
                    if (edgeIndex < targets.Length) {
                        callStack.Push((node, edgeIndex + 1));
                        var target = targets[edgeIndex];
                        if (index[target] < 0) {
                            index[target] = low[target] = nextIndex++;
                            stack[stackPointer++] = target;
                            onStack[target] = true;
                            callStack.Push((target, 0));
                        }
                        else if (onStack[target] && index[target] < low[node]) {
                            low[node] = index[target];
                        }
                    }
                    else {
                        if (low[node] == index[node]) {
                            var component = new List<string>();
                            while (true) {
                                var member = stack[--stackPointer];
                                onStack[member] = false;
                                component.Add(nodes[member]);
                                if (member == node)
                                    break;
                            }
                            components.Add(component);
                        }
                        if (callStack.Count > 0) {
                            var parent = callStack.Peek().Node;
                            if (low[node] < low[parent])
                                low[parent] = low[node];
                        }
                    }
                }
            }
            var componentOf = new Dictionary<string, int>(count, StringComparer.Ordinal);
            for (var i = 0; i < components.Count; i++)
                foreach (var key in components[i])
                    componentOf[key] = i;
            return new SccResult(components, componentOf);
        }

        /// <summary><c>Ping → Pong → Ping</c> on one entity; <c>A.Go → B.Ping → A.Go</c> across entities; a stage
        /// step reads <c>Shipped (entry)</c>. An action copy reads by name: the cycle is within one entity, and the
        /// stage it runs in is the copy's identity, not part of the path the author wrote.</summary>
        public string Describe(IReadOnlyList<string> cycle) {
            var oneEntity = cycle.Select(n => n.Split(Separator)[0]).Distinct(StringComparer.Ordinal).Count() == 1;
            return string.Join(" → ", cycle.Select(node => {
                var parts = node.Split(Separator);
                var name = string.Equals(parts[2], "action", StringComparison.Ordinal)
                    ? parts[3]
                    : $"{parts[1]} ({parts[2]})";
                return oneEntity ? name : $"{parts[0]}.{name}";
            }));
        }
    }
}
