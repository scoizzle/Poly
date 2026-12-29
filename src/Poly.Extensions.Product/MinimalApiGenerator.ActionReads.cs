using Poly.Extensions.Storage;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (ActionReads) — structural eager-load plan from StorageModel/AggregateModel.
// The host never walks the lowered module to guess what an action reads: a route loads every
// navigation the model names up to the deepest read its policies, effects and invoked actions can
// express.
public sealed partial class MinimalApiGenerator {
    /// <summary>
    /// The structural navigation tree an action route loads: <c>this</c> (the route entity), every
    /// navigation the model names up to <see cref="MaxNavigationDepth"/>, and the same tree for
    /// every entity-typed parameter. What an action reads is meaning owned by the module, not a
    /// second Product walk.
    /// </summary>
    internal ActionReads ReadsOf(Entity entity, BehaviorAction action) =>
        ReadsOf(entity, action, ignoredGuardNodes: null);

    /// <summary><see cref="ReadsOf(Entity, BehaviorAction)"/> with guard terms the handler decides in SQL,
    /// so the collection a term alone reads is not included. A decided node (an aggregate fact the handler projects)
    /// reads nothing wherever it occurs, a destination stage's invariants included.</summary>
    internal ActionReads ReadsOf(Entity entity, BehaviorAction action, IReadOnlySet<DomainExpression>? ignoredGuardNodes,
        IReadOnlySet<DomainExpression>? ignoredEffectConditionNodes = null, IReadOnlySet<DomainExpression>? decidedNodes = null) {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(action);
        var builder = new ActionReadPlanBuilder(this, entity, ignoredGuardNodes, ignoredEffectConditionNodes, decidedNodes);
        builder.AddAction(entity, action.Name);
        return builder.Build(action.Name);
    }

    /// <summary><see cref="ReadsOf(Entity, BehaviorAction)"/> by name.</summary>
    /// <summary>The read plan of one public read-only policy: every navigation and called
    /// policy its expression reads, so the generated query loads the graph before evaluating.</summary>
    internal ActionReads ReadsOfPolicy(Entity entity, string policyName) {
        ArgumentNullException.ThrowIfNull(entity);
        var builder = new ActionReadPlanBuilder(this, entity);
        builder.AddPolicy(entity, policyName);
        return builder.Build(policyName);
    }

    internal ActionReads ReadsOf(string entityName, string actionName) {
        var entity = _entities.Single(e => e.Name == entityName);
        return ReadsOf(entity, GetBehaviorActions(entity).First(a => a.Name == actionName));
    }

    /// <summary>
    /// The structural tree a create route loads for each Required link target: one root per
    /// Required link slot (named by its camel-case parameter), holding the target's structural
    /// navigation tree; <c>this</c> has no children because Create reads no stored navigation of it.
    /// </summary>
    internal ActionReads ReadsOfCreate(Entity entity, IReadOnlySet<string>? linksOverride = null) {
        ArgumentNullException.ThrowIfNull(entity);
        var slots = GetCreateSlots(entity).Where(IsRequiredLink).ToList();
        var links = linksOverride
            ?? slots.Select(s => DomainTypeMapping.ToCamelCase(s.Name)).ToHashSet(StringComparer.Ordinal);
        var byParameter = slots.ToDictionary(s => DomainTypeMapping.ToCamelCase(s.Name), StringComparer.Ordinal);
        foreach (var link in links) {
            if (!byParameter.ContainsKey(link))
                throw new ActionReadsRefusedException(
                    $"Action '{entity.Name}.Create' cannot be served over HTTP: link parameter '{link}' matches no required link slot.");
        }
        var roots = new List<ReadRoot> { new("this", entity.Name, []) };
        var createDepth = Math.Max(2, MaxNavigationDepth());
        foreach (var (parameter, slot) in byParameter) {
            if (!links.Contains(parameter))
                continue;
            roots.Add(new ReadRoot(parameter, slot.Type.TypeName,
                StructuralChildren(slot.Type.TypeName, createDepth, referencedOnly: false)));
        }
        return new ActionReads(entity.Name, "Create", roots);
    }

    /// <summary>
    /// The watcher-side navigations a set of subscriptions reads: the subscriber relationship its
    /// <c>InitializeSubscriptions</c> and <c>any</c>/<c>all</c> gates walk, plus every navigation the
    /// subscription effects read on the subscriber. Peer-bound reads belong to the notified target's
    /// own instance and are not loaded onto the watcher.
    /// </summary>
    /// <summary>The navigations a subscriber-only subscription plan entry's effects read on the
    /// receiver entity. Peer binder reads are carried scalars, not navigations on the producer.</summary>
    internal ActionReads ReadsOfSubscriptionEntry(Entity consumer, SubscriptionPlanEntry entry) {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(entry);
        var builder = new ActionReadPlanBuilder(this, consumer);
        builder.AddSubscriptionEntry(consumer, entry);
        var reads = builder.Build("subscription");
        return new ActionReads(consumer.Name, "subscription",
            [.. reads.Roots.Where(root => string.Equals(root.Name, "this", StringComparison.Ordinal))]);
    }

    internal ActionReads ReadsOfSubscriptions(Entity watcher, IEnumerable<StageSubscription> subscriptions, bool includeRelationship = true) {
        ArgumentNullException.ThrowIfNull(watcher);
        ArgumentNullException.ThrowIfNull(subscriptions);
        var builder = new ActionReadPlanBuilder(this, watcher);
        foreach (var subscription in subscriptions)
            builder.AddSubscription(watcher, subscription, includeRelationship);
        var reads = builder.Build("subscriptions");
        return new ActionReads(watcher.Name, "subscriptions",
            [.. reads.Roots.Where(root => string.Equals(root.Name, "this", StringComparison.Ordinal))]);
    }

    /// <summary>Precise per-action read plan: guards, effect conditions, referenced policies and
    /// called actions, without the old domain-wide structural walk.</summary>
    private sealed class ActionReadPlanBuilder {
        private readonly MinimalApiGenerator _gen;
        private readonly Domain _domain;
        private readonly Entity _entity;
        private readonly Dictionary<string, Entity> _entities;
        private readonly Dictionary<string, MutableRoot> _roots = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ScanContext> _binders = new(StringComparer.Ordinal);
        private readonly HashSet<(string Entity, string Action, string Path)> _actions = [];
        private readonly HashSet<(string Entity, string Policy, string Path)> _policies = [];
        private readonly HashSet<(string Target, string Stage, string Subscriber, string Relationship)> _subscriptions = [];
        private readonly IReadOnlySet<DomainExpression>? _ignoredGuardNodes;
        private readonly IReadOnlySet<DomainExpression>? _ignoredEffectConditionNodes;
        private readonly IReadOnlySet<DomainExpression>? _decidedNodes;
        private bool _ignoringGuardTerms;
        private bool _ignoringEffectConditionTerms;

        public ActionReadPlanBuilder(MinimalApiGenerator gen, Entity entity, IReadOnlySet<DomainExpression>? ignoredGuardNodes = null,
            IReadOnlySet<DomainExpression>? ignoredEffectConditionNodes = null, IReadOnlySet<DomainExpression>? decidedNodes = null) {
            _gen = gen;
            _domain = gen._domain;
            _entity = entity;
            _entities = _domain.Types.OfType<Entity>().ToDictionary(e => e.Name, StringComparer.Ordinal);
            _ignoredGuardNodes = ignoredGuardNodes;
            _ignoredEffectConditionNodes = ignoredEffectConditionNodes;
            _decidedNodes = decidedNodes;
        }

        public void AddAction(Entity entity, string actionName) {
            var root = Root("this", entity.Name);
            var ctx = new ScanContext(root, null, entity.Name, "this");
            var actions = entity.Actions
                .Concat(entity.Stages.SelectMany(stage => stage.Actions))
                .Where(action => string.Equals(action.Name, actionName, StringComparison.Ordinal))
                .ToList();
            if (actions.Count == 0)
                return;
            foreach (var action in actions) {
                var parameterRoots = new Dictionary<string, ScanContext>(StringComparer.Ordinal);
                foreach (var parameter in action.Parameters) {
                    if (!_entities.TryGetValue(parameter.Type.TypeName, out var parameterEntity))
                        continue;
                    var parameterRoot = Root(parameter.Name, parameterEntity.Name);
                    parameterRoots[parameter.Name] = new ScanContext(parameterRoot, null, parameterEntity.Name, parameter.Name);
                }
                foreach (var (name, parameterCtx) in parameterRoots)
                    _binders[name] = parameterCtx;
                try {
                    _ignoringGuardTerms = _ignoredGuardNodes is { Count: > 0 };
                    try {
                        foreach (var policy in action.Policies)
                            ScanPolicyExpression(entity, policy, ctx);
                    }
                    finally {
                        _ignoringGuardTerms = false;
                    }
                    ScanEffects(entity, action.Effects, ctx);
                    _ignoringGuardTerms = _ignoredGuardNodes is { Count: > 0 };
                    try {
                        foreach (var stage in entity.Stages)
                            foreach (var policy in stage.Policies)
                                ScanPolicyExpression(entity, policy, ctx);
                    }
                    finally {
                        _ignoringGuardTerms = false;
                    }
                }
                finally {
                    foreach (var name in parameterRoots.Keys)
                        _binders.Remove(name);
                }
            }
        }

        public void AddPolicy(Entity entity, string policyName) {
            var root = Root("this", entity.Name);
            var ctx = new ScanContext(root, null, entity.Name, "this");
            foreach (var policy in entity.Policies
                         .Concat(entity.Stages.SelectMany(stage => stage.Policies))
                         .Where(policy => string.Equals(policy.Name, policyName, StringComparison.Ordinal))) {
                ScanPolicy(entity, policy, ctx);
            }
        }

        public void AddSubscription(Entity watcher, StageSubscription subscription, bool includeRelationship = true) {
            var root = Root("this", watcher.Name);
            var ctx = new ScanContext(root, null, watcher.Name, "this");
            var peerEntity = ChildEntity(ctx, subscription.RelationshipName);
            // The subscriber walks its relationship during InitializeSubscriptions and the any/all gates.
            if (includeRelationship)
                TryAddNavigation(ctx, subscription.RelationshipName, out _);
            var peerBinding = subscription.PeerBinding;
            var hasPeer = !string.IsNullOrEmpty(peerBinding);
            ScanContext? previousPeer = null;
            if (hasPeer) {
                // Peer-bound reads resolve on the notified target instance; scan them into a discarded
                // root so they never widen the watcher query.
                var peerRoot = Root("__peer", peerEntity);
                _binders.TryGetValue(peerBinding!, out previousPeer);
                _binders[peerBinding!] = new ScanContext(peerRoot, null, peerEntity, "__peer");
            }
            try {
                ScanEffects(watcher, subscription.Effects, ctx);
            }
            finally {
                if (hasPeer) {
                    if (previousPeer is { } previous)
                        _binders[peerBinding!] = previous;
                    else
                        _binders.Remove(peerBinding!);
                }
            }
        }

        public void AddSubscriptionEntry(Entity consumer, SubscriptionPlanEntry entry) {
            var root = Root("this", consumer.Name);
            var ctx = new ScanContext(root, null, consumer.Name, "this");
            var boundKeys = new List<string>();
            if (entry.PeerBinding is { Length: > 0 } peerBinding)
                boundKeys.Add(peerBinding);
            // A local receiver relationship is a navigation the Apply body may traverse
            // (for example `invoke b.Ping`); scan it onto `this` so the host loads it.
            // Imported contract targets have no local navigation to load.
            if (entry.RelationshipName is { Length: > 0 } relationshipName
                && !_entities.ContainsKey(entry.ProducerEntityName))
                boundKeys.Add(relationshipName);
            var peerRoot = Root("__peer", entry.ProducerEntityName);
            var previous = new Dictionary<string, ScanContext?>(StringComparer.Ordinal);
            foreach (var key in boundKeys.Distinct(StringComparer.Ordinal)) {
                previous[key] = _binders.TryGetValue(key, out var old) ? old : null;
                _binders[key] = new ScanContext(peerRoot, null, entry.ProducerEntityName, "__peer");
            }
            try {
                ScanEffects(consumer, entry.Effects, ctx);
            }
            finally {
                foreach (var (key, old) in previous) {
                    if (old is { } existing)
                        _binders[key] = existing;
                    else
                        _binders.Remove(key);
                }
            }
        }

        public ActionReads Build(string actionName) {
            var roots = _roots.Values
                .Select(root => new ReadRoot(root.Name, root.Entity, [.. root.Children.Select(ToNode)]))
                .ToList();
            return new ActionReads(_entity.Name, actionName, roots);
        }

        private static ReadNode ToNode(MutableBranch branch) => new(
            branch.Navigation,
            branch.IsCollection,
            branch.TargetEntity,
            [.. branch.Children.Select(ToNode)],
            branch.IsCollection && branch.Children.Count > 0);

        private MutableRoot Root(string name, string entityName) {
            if (!_roots.TryGetValue(name, out var root))
                _roots[name] = root = new MutableRoot(name, entityName);
            return root;
        }

        private void ScanPolicyExpression(Entity owner, Policy policy, ScanContext ctx) {
            var name = policy.Name;
            if (PolicyNegation.TryGetNegated(name, out var real))
                name = real;
            if (_entities.TryGetValue(owner.Name, out var ownerEntity)) {
                var definition = ownerEntity.Policies
                    .Concat(ownerEntity.Stages.SelectMany(stage => stage.Policies))
                    .FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal))
                    ?? policy;
                ScanPolicy(ownerEntity, definition, ctx);
            }
        }

        private void ScanPolicy(Entity owner, Policy policy, ScanContext ctx) {
            var key = (owner.Name, policy.Name, ctx.Path);
            if (!_ignoringGuardTerms && !_ignoringEffectConditionTerms && !_policies.Add(key))
                return;
            var policyCtx = ctx with { Entity = owner.Name };
            ScanExpression(owner, policy.Expression, policyCtx);
        }

        private void ScanExpression(Entity scope, DomainExpression expression, ScanContext ctx) {
            if (_gen._analysis.GetMetadata<CrossDomainMemberReadMetadata>(expression) is not null)
                return;
            if (_decidedNodes is not null && _decidedNodes.Contains(expression))
                return;
            if (_ignoringGuardTerms && _ignoredGuardNodes is not null && _ignoredGuardNodes.Contains(expression))
                return;
            if (_ignoringEffectConditionTerms && _ignoredEffectConditionNodes!.Contains(expression))
                return;
            switch (expression) {
                case PropertyAccess property: {
                        if (scope.Navigations.Any(n => string.Equals(n.Name, property.Name, StringComparison.Ordinal))) {
                            TryAddNavigation(ctx, property.Name, out _);
                            return;
                        }
                        if (_gen.TryGetEffectiveProperty(scope, property.Name, out _))
                            return;
                        var policy = scope.Policies
                            .Concat(scope.Stages.SelectMany(stage => stage.Policies))
                            .FirstOrDefault(candidate => string.Equals(candidate.Name, property.Name, StringComparison.Ordinal));
                        if (policy is not null)
                            ScanPolicy(scope, policy, ctx);
                        return;
                    }
                case RelationshipNavigation navigation: {
                        if (_binders.TryGetValue(navigation.RelationshipName, out var bound)) {
                            ScanExpression(scope, navigation.TargetProperty, bound);
                            return;
                        }
                        if (TryAddNavigation(ctx, navigation.RelationshipName, out var child))
                            ScanExpression(EntityOf(ChildEntity(ctx, navigation.RelationshipName)), navigation.TargetProperty, child);
                        else
                            ScanExpression(scope, navigation.TargetProperty, ctx);
                        return;
                    }
                case OwnedAccess owned: {
                        if (TryAddNavigation(ctx, owned.OwnedName, out var child))
                            ScanExpression(EntityOf(ChildEntity(ctx, owned.OwnedName)), owned.Inner, child);
                        else
                            ScanExpression(scope, owned.Inner, ctx);
                        return;
                    }
                case AnyExpr any: {
                        if (TryAddNavigation(ctx, any.RelationshipName, out var child))
                            ScanExpression(EntityOf(ChildEntity(ctx, any.RelationshipName)), any.Body, child);
                        return;
                    }
                case AllExpr all: {
                        if (TryAddNavigation(ctx, all.RelationshipName, out var child))
                            ScanExpression(EntityOf(ChildEntity(ctx, all.RelationshipName)), all.Body, child);
                        return;
                    }
                case NoneExpr none: {
                        if (TryAddNavigation(ctx, none.RelationshipName, out var child))
                            ScanExpression(EntityOf(ChildEntity(ctx, none.RelationshipName)), none.Body, child);
                        return;
                    }
                case CountExpr count: {
                        if (TryAddNavigation(ctx, count.RelationshipName, out var child) && count.Body is not null)
                            ScanExpression(EntityOf(ChildEntity(ctx, count.RelationshipName)), count.Body, child);
                        return;
                    }
                case SumExpr sum: {
                        TryAddNavigation(ctx, sum.RelationshipName, out _);
                        return;
                    }
                case Exists exists:
                    ScanExpression(scope, exists.Target, ctx);
                    return;
                case NotExists notExists:
                    ScanExpression(scope, notExists.Target, ctx);
                    return;
                default:
                    foreach (var child in expression.Children.OfType<DomainExpression>())
                        ScanExpression(scope, child, ctx);
                    return;
            }
        }

        private void ScanEffects(Entity entity, IEnumerable<Effect> effects, ScanContext ctx) {
            foreach (var effect in effects) {
                switch (effect) {
                    case AssignEffect assign:
                        ScanExpression(entity, assign.Value, ctx);
                        ScanExpression(entity, assign.Target, ctx);
                        break;
                    case CompositeEffect composite:
                        ScanEffects(entity, composite.Effects, ctx);
                        break;
                    case ConditionalEffect conditional:
                        _ignoringEffectConditionTerms = _ignoredEffectConditionNodes is { Count: > 0 }
                            && ReferenceEquals(entity, _entity);
                        try {
                            ScanExpression(entity, conditional.Condition, ctx);
                        }
                        finally {
                            _ignoringEffectConditionTerms = false;
                        }
                        ScanEffects(entity, conditional.ThenEffects, ctx);
                        if (conditional.ElseEffects is { Count: > 0 } otherwise)
                            ScanEffects(entity, otherwise, ctx);
                        break;
                    case ForEachEffect forEach:
                        if (TryAddNavigation(ctx, forEach.RelationshipName, out var forEachChild)) {
                            var targetName = ChildEntity(ctx, forEach.RelationshipName);
                            var previous = _binders.TryGetValue(forEach.BinderName, out var old) ? old : (ScanContext?)null;
                            var binder = forEachChild with { Entity = targetName, Path = forEachChild.Path };
                            _binders[forEach.BinderName] = binder;
                            try {
                                if (forEach.Where is not null)
                                    ScanExpression(entity, forEach.Where, ctx);
                                ScanEffects(entity, forEach.Body, ctx);
                            }
                            finally {
                                if (previous is { } p) _binders[forEach.BinderName] = p;
                                else _binders.Remove(forEach.BinderName);
                            }
                        }
                        break;
                    case ForEachInvokeEffect forEachInvoke:
                        if (TryAddNavigation(ctx, forEachInvoke.RelationshipName, out var invokeChild)) {
                            var targetName = ChildEntity(ctx, forEachInvoke.RelationshipName);
                            if (forEachInvoke.Predicate is ForEachNamedPolicy named
                                && _entities.TryGetValue(targetName, out var targetEntity)) {
                                var policy = targetEntity.Policies.FirstOrDefault(candidate =>
                                    string.Equals(candidate.Name, named.PolicyName, StringComparison.Ordinal));
                                if (policy is not null)
                                    ScanPolicy(targetEntity, policy, invokeChild with { Entity = targetName });
                            }
                            var previous = _binders.TryGetValue(forEachInvoke.BinderName, out var old) ? old : (ScanContext?)null;
                            _binders[forEachInvoke.BinderName] = invokeChild with { Entity = targetName };
                            try {
                                foreach (var binding in forEachInvoke.ParameterBindings)
                                    ScanExpression(entity, binding.Expression, ctx);
                            }
                            finally {
                                if (previous is { } p) _binders[forEachInvoke.BinderName] = p;
                                else _binders.Remove(forEachInvoke.BinderName);
                            }
                            ScanInvokedAction(entity, targetName, forEachInvoke.ActionName, invokeChild with { Entity = targetName });
                        }
                        break;
                    case InvokeActionEffect invoke:
                        foreach (var binding in invoke.ParameterBindings)
                            ScanExpression(entity, binding.Expression, ctx);
                        if (_gen._analysis.GetMetadata<CrossDomainInvokeMetadata>(invoke) is not null)
                            break;
                        if (invoke.TargetRelationship is null) {
                            ScanInvokedAction(entity, ctx.Entity, invoke.ActionName, ctx);
                        }
                        else if (_binders.TryGetValue(invoke.TargetRelationship, out var bound)) {
                            ScanInvokedAction(_entity, bound.Entity, invoke.ActionName, bound);
                        }
                        else if (TryAddNavigation(ctx, invoke.TargetRelationship, out var invokeTarget)) {
                            var targetName = ChildEntity(ctx, invoke.TargetRelationship);
                            ScanInvokedAction(entity, targetName, invoke.ActionName, invokeTarget with { Entity = targetName });
                        }
                        break;
                    case StageTransitionEffect transition:
                        if (_entities.TryGetValue(ctx.Entity, out var transitionEntity)) {
                            foreach (var stage in transitionEntity.Stages) {
                                if (string.Equals(stage.Name, transition.TargetStage.StageName, StringComparison.Ordinal)) {
                                    foreach (var entryEffect in stage.OnEntryEffects)
                                        ScanSingleEffect(transitionEntity, entryEffect, ctx);
                                    foreach (var policy in stage.Policies)
                                        ScanPolicy(transitionEntity, policy, ctx);
                                }
                                foreach (var exitEffect in stage.OnExitEffects)
                                    ScanSingleEffect(transitionEntity, exitEffect, ctx);
                            }
                            ScanTransitionSubscriptions(transitionEntity, transition.TargetStage.StageName, ctx);
                        }
                        break;
                    case CreateEntityInstance create:
                        foreach (var binding in create.Initializers)
                            ScanExpression(entity, binding.Expression, ctx);
                        ScanCreatedEntity(create.Type.TypeName, create.Initializers, ctx);
                        break;
                    case CreateEntityInRelationshipEffect createIn:
                        foreach (var binding in createIn.Initializers)
                            ScanExpression(entity, binding.Expression, ctx);
                        if (!IsCollectionNavigation(ctx.Entity, createIn.RelationshipName))
                            TryAddNavigation(ctx, createIn.RelationshipName, out _);
                        if (createIn.ResolvedTargetType is { } createdType)
                            ScanCreatedEntity(createdType.TypeName, createIn.Initializers, ctx);
                        break;
                    case LinkEffect link:
                        ScanExpression(entity, link.Target, ctx);
                        break;
                    case UnlinkEffect unlink:
                        ScanExpression(entity, unlink.Target, ctx);
                        break;
                }
            }
        }

        private void ScanTransitionSubscriptions(Entity target, string stageName, ScanContext targetCtx) {
            foreach (var subscriber in _entities.Values) {
                foreach (var subscription in subscriber.Subscriptions
                             .Concat(subscriber.Stages.SelectMany(stage => stage.Subscriptions))) {
                    if (!subscription.StageNames.Contains(stageName, StringComparer.Ordinal))
                        continue;
                    var nav = subscriber.Navigations.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, subscription.RelationshipName, StringComparison.Ordinal));
                    if (nav is null || !string.Equals(nav.Target.TypeName, target.Name, StringComparison.Ordinal))
                        continue;
                    if (!_subscriptions.Add((target.Name, stageName, subscriber.Name, nav.Name)))
                        continue;
                    var existingSubscriber = FindAncestor(targetCtx, subscriber.Name);
                    ScanContext subscriberCtx;
                    if (existingSubscriber is not null) {
                        subscriberCtx = existingSubscriber with { Entity = subscriber.Name };
                    }
                    else {
                        var backReference = BackReferenceName(target, subscriber, nav);
                        if (backReference is null || !TryAddNavigation(targetCtx, backReference, out var addedSubscriber)) {
                            ScanOneWaySubscriptionEffects(subscriber, target, subscription, targetCtx);
                            continue;
                        }
                        subscriberCtx = addedSubscriber with { Entity = subscriber.Name };
                    }
                    if (subscription.PeerBinding is { Length: > 0 } peerBinding) {
                        var previousPeer = _binders.TryGetValue(peerBinding, out var oldPeer) ? oldPeer : (ScanContext?)null;
                        _binders[peerBinding] = targetCtx with { Entity = target.Name };
                        try {
                            ScanEffects(subscriber, subscription.Effects, subscriberCtx);
                        }
                        finally {
                            if (previousPeer is { } p) _binders[peerBinding] = p;
                            else _binders.Remove(peerBinding);
                        }
                    }
                    else {
                        ScanEffects(subscriber, subscription.Effects, subscriberCtx);
                    }
                }
            }
        }

        private static ScanContext? FindAncestor(ScanContext ctx, string entityName) {
            for (var current = ctx.Ancestor; current is not null; current = current.Ancestor) {
                if (string.Equals(current.Entity, entityName, StringComparison.Ordinal))
                    return current;
            }
            return null;
        }

        private string? BackReferenceName(Entity target, Entity subscriber, Relationship subscriberNavigation) {
            if (_gen._storageLookup.TryGetValue(subscriber.Name, out var subscriberStore)) {
                var navigation = subscriberStore.CollectionNavigations
                    .Concat(subscriberStore.ReferenceNavigations)
                    .FirstOrDefault(nav => string.Equals(nav.Source.Name, subscriberNavigation.Name, StringComparison.Ordinal)
                        || string.Equals(nav.PropertyName, DomainTypeMapping.ToPascalCase(subscriberNavigation.Name), StringComparison.Ordinal));
                if (navigation?.InversePropertyName is { Length: > 0 } inverse)
                    return inverse;
            }
            if (subscriberNavigation.Inverse is { Length: > 0 } declaredInverse)
                return declaredInverse;
            return target.Navigations.FirstOrDefault(n =>
                string.Equals(n.Target.TypeName, subscriber.Name, StringComparison.Ordinal))?.Name;
        }

        private void ScanOneWaySubscriptionEffects(
            Entity subscriber, Entity target, StageSubscription subscription, ScanContext targetCtx) {
            void Walk(IEnumerable<Effect> effects) {
                foreach (var effect in effects) {
                    switch (effect) {
                        case InvokeActionEffect invoke
                            when invoke.TargetRelationship is not null
                                && string.Equals(invoke.TargetRelationship, subscription.RelationshipName, StringComparison.Ordinal):
                            ScanInvokedAction(subscriber, target.Name, invoke.ActionName, targetCtx);
                            break;
                        case CompositeEffect composite:
                            Walk(composite.Effects);
                            break;
                        case ConditionalEffect conditional:
                            Walk(conditional.ThenEffects);
                            if (conditional.ElseEffects is { Count: > 0 } otherwise)
                                Walk(otherwise);
                            break;
                        case ForEachEffect forEach:
                            Walk(forEach.Body);
                            break;
                    }
                }
            }
            Walk(subscription.Effects);
        }

        private void ScanSingleEffect(Entity entity, Effect effect, ScanContext ctx) =>
            ScanEffects(entity, [effect], ctx);

        private void ScanCreatedEntity(string typeName, IReadOnlyList<PropertyBinding> initializers, ScanContext ctx) {
            if (!_entities.TryGetValue(typeName, out var created))
                return;
            foreach (var policy in created.Policies)
                ScanPolicy(created, policy, ctx with { Entity = created.Name });
        }

        private void ScanInvokedAction(Entity source, string targetEntityName, string actionName, ScanContext ctx) {
            if (!_entities.TryGetValue(targetEntityName, out var target))
                return;
            var key = (target.Name, actionName, ctx.Path);
            if (!_actions.Add(key))
                return;
            foreach (var action in target.Actions
                         .Concat(target.Stages.SelectMany(stage => stage.Actions))
                         .Where(action => string.Equals(action.Name, actionName, StringComparison.Ordinal))) {
                foreach (var policy in action.Policies)
                    ScanPolicyExpression(target, policy, ctx);
                ScanEffects(target, action.Effects, ctx);
            }
        }

        private bool IsCollectionNavigation(string entityName, string relationshipName) {
            var pascal = DomainTypeMapping.ToPascalCase(relationshipName);
            if (_gen._storageLookup.TryGetValue(entityName, out var store)) {
                if (store.CollectionNavigations.Any(nav => string.Equals(nav.PropertyName, pascal, StringComparison.Ordinal)))
                    return true;
                if (store.ReferenceNavigations.Any(nav => string.Equals(nav.PropertyName, pascal, StringComparison.Ordinal)))
                    return false;
            }
            if (_entities.TryGetValue(entityName, out var entity)) {
                var nav = entity.Navigations.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal)
                    || string.Equals(candidate.Name, pascal, StringComparison.Ordinal));
                if (nav is not null)
                    return nav.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
            }
            return false;
        }

        private bool TryAddNavigation(ScanContext ctx, string relationshipName, out ScanContext child) {
            var pascal = DomainTypeMapping.ToPascalCase(relationshipName);
            bool isCollection = false;
            string? target = null;
            if (_gen._storageLookup.TryGetValue(ctx.Entity, out var store)) {
                var collection = store.CollectionNavigations.FirstOrDefault(nav =>
                    string.Equals(nav.PropertyName, pascal, StringComparison.Ordinal));
                if (collection is not null) {
                    isCollection = true;
                    target = collection.TargetEntityName;
                }
                else {
                    var reference = store.ReferenceNavigations.FirstOrDefault(nav =>
                        string.Equals(nav.PropertyName, pascal, StringComparison.Ordinal));
                    if (reference is not null) {
                        isCollection = false;
                        target = reference.TargetEntityName;
                    }
                }
            }
            if (target is null && _entities.TryGetValue(ctx.Entity, out var entity)) {
                var nav = entity.Navigations.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal)
                    || string.Equals(candidate.Name, pascal, StringComparison.Ordinal));
                if (nav is not null) {
                    isCollection = nav.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
                    target = nav.Target.TypeName;
                }
            }
            if (target is null) {
                child = ctx;
                return false;
            }
            var branch = FindOrAdd(ctx, pascal, isCollection, target);
            var path = ctx.Path + "/" + pascal;
            child = new ScanContext(ctx.Root, branch, target, path) { Ancestor = ctx };
            return true;
        }

        private MutableBranch FindOrAdd(ScanContext ctx, string navigation, bool isCollection, string target) {
            var siblings = ctx.Parent?.Children ?? ctx.Root.Children;
            var branch = siblings.FirstOrDefault(candidate =>
                string.Equals(candidate.Navigation, navigation, StringComparison.Ordinal));
            if (branch is null) {
                branch = new MutableBranch(navigation, isCollection, target);
                siblings.Add(branch);
            }
            return branch;
        }

        private Entity EntityOf(string name) =>
            _entities.TryGetValue(name, out var entity) ? entity : _entity;

        private string ChildEntity(ScanContext ctx, string relationshipName) {
            var pascal = DomainTypeMapping.ToPascalCase(relationshipName);
            var branch = ctx.Parent?.Children.Concat(ctx.Root.Children).FirstOrDefault(candidate =>
                string.Equals(candidate.Navigation, pascal, StringComparison.Ordinal));
            if (branch is not null && !ReferenceEquals(branch, ctx.Parent))
                return branch.TargetEntity;
            if (_gen._storageLookup.TryGetValue(ctx.Entity, out var store)) {
                var collection = store.CollectionNavigations.FirstOrDefault(nav =>
                    string.Equals(nav.PropertyName, pascal, StringComparison.Ordinal));
                if (collection is not null) return collection.TargetEntityName;
                var reference = store.ReferenceNavigations.FirstOrDefault(nav =>
                    string.Equals(nav.PropertyName, pascal, StringComparison.Ordinal));
                if (reference is not null) return reference.TargetEntityName;
            }
            if (_entities.TryGetValue(ctx.Entity, out var entity)) {
                var nav = entity.Navigations.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal)
                    || string.Equals(candidate.Name, pascal, StringComparison.Ordinal));
                if (nav is not null) return nav.Target.TypeName;
            }
            return ctx.Entity;
        }

        private sealed class MutableRoot(string name, string entity) {
            public string Name { get; } = name;
            public string Entity { get; } = entity;
            public List<MutableBranch> Children { get; } = [];
        }

        private sealed class MutableBranch(string navigation, bool isCollection, string targetEntity) {
            public string Navigation { get; } = navigation;
            public bool IsCollection { get; } = isCollection;
            public string TargetEntity { get; } = targetEntity;
            public List<MutableBranch> Children { get; } = [];
        }

        private sealed record ScanContext(MutableRoot Root, MutableBranch? Parent, string Entity, string Path) {
            public ScanContext? Ancestor { get; init; }
        }
    }

    private int? _maxNavigationDepth;
    private int? _maxNavigationChainDepth;
    private IReadOnlySet<string>? _referencedNames;
    private readonly Dictionary<(string Entity, string Action), int> _actionDepthCache = [];
    private readonly HashSet<string> _depthVisiting = [];

    private IReadOnlySet<string> ReferencedNavigationNames() {
        if (_referencedNames is not null)
            return _referencedNames;
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? name) {
            if (!string.IsNullOrEmpty(name))
                names.Add(DomainTypeMapping.ToPascalCase(name));
        }
        void Walk(Node node) {
            switch (node) {
                case RelationshipNavigation navigation:
                    Add(navigation.RelationshipName);
                    break;
                case OwnedAccess owned:
                    Add(owned.OwnedName);
                    break;
                case AnyExpr any:
                    Add(any.RelationshipName);
                    break;
                case AllExpr all:
                    Add(all.RelationshipName);
                    break;
                case NoneExpr none:
                    Add(none.RelationshipName);
                    break;
                case CountExpr count:
                    Add(count.RelationshipName);
                    break;
                case SumExpr sum:
                    Add(sum.RelationshipName);
                    break;
                case StageSubscription subscription:
                    Add(subscription.RelationshipName);
                    break;
                case ForEachEffect forEach:
                    Add(forEach.RelationshipName);
                    break;
                case ForEachInvokeEffect forEachInvoke:
                    Add(forEachInvoke.RelationshipName);
                    break;
                case InvokeActionEffect invoke:
                    Add(invoke.TargetRelationship);
                    break;
                case LinkEffect link:
                    Add(link.RelationshipName);
                    break;
                case UnlinkEffect unlink:
                    Add(unlink.RelationshipName);
                    break;
                case CreateEntityInstance create:
                    Add(create.RelationshipName);
                    break;
                case CreateEntityInRelationshipEffect createInRelationship:
                    Add(createInRelationship.RelationshipName);
                    break;
            }
            foreach (var child in node.Children)
                Walk(child);
        }
        Walk(_domain);
        _referencedNames = names;
        return names;
    }

    private IReadOnlyList<ReadNode> StructuralChildren(string entityName, int maxDepth, bool referencedOnly) {
        if (!_storageLookup.ContainsKey(entityName) || maxDepth <= 0)
            return [];
        return StructuralChildrenAt(entityName, maxDepth, referencedOnly, depth: 0);
    }

    /// <summary>
    /// Every navigation path up to the deepest read the domain's policies, effects and invoked
    /// actions can express. Action routes load only navigations the model actually names; a create
    /// target also loads its structural links to the same depth.
    /// </summary>
    private List<ReadNode> StructuralChildrenAt(
        string entityName,
        int maxDepth,
        bool referencedOnly,
        int depth) {
        if (!_storageLookup.TryGetValue(entityName, out var store) || depth >= maxDepth)
            return [];
        var nodes = new List<ReadNode>();
        foreach (var navigation in store.CollectionNavigations.Concat(store.ReferenceNavigations)) {
            if (!navigation.IsEmitted)
                continue;
            var target = navigation.TargetEntityName;
            if (!_storageLookup.ContainsKey(target))
                continue;
            if (referencedOnly && !ReferencedNavigationNames().Contains(navigation.PropertyName))
                continue;
            var children = StructuralChildrenAt(target, maxDepth, referencedOnly, depth + 1);
            nodes.Add(new ReadNode(
                navigation.PropertyName,
                navigation.IsCollection,
                target,
                children,
                navigation.IsCollection && children.Count > 0));
        }
        return nodes;
    }

    /// <summary>
    /// The deepest navigation path a route can read: expression navigation chains, effect
    /// relationship hops, and invoked actions across the whole call chain. A path beyond this
    /// bound cannot be reached by the model's own policies or actions.
    /// </summary>
    private int MaxNavigationDepth() {
        if (_maxNavigationDepth is not null)
            return _maxNavigationDepth.Value;
        var max = Math.Max(1, MaxNavigationChainDepth());
        foreach (var entity in _entities) {
            foreach (var action in entity.Actions)
                max = Math.Max(max, ActionDepth(entity.Name, action.Name));
            foreach (var stage in entity.Stages) {
                foreach (var action in stage.Actions)
                    max = Math.Max(max, ActionDepth(entity.Name, action.Name));
                max = Math.Max(max, GuardedEffectListDepth(entity.Name, stage.OnEntryEffects, $"stage:{entity.Name}:{stage.Name}:entry"));
                max = Math.Max(max, GuardedEffectListDepth(entity.Name, stage.OnExitEffects, $"stage:{entity.Name}:{stage.Name}:exit"));
                foreach (var subscription in stage.Subscriptions)
                    max = Math.Max(max, SubscriptionDepth(entity.Name, subscription));
            }
            foreach (var subscription in entity.Subscriptions)
                max = Math.Max(max, SubscriptionDepth(entity.Name, subscription));
        }
        _maxNavigationDepth = max;
        return max;
    }

    private int ActionDepth(string entityName, string actionName) {
        var key = (entityName, actionName);
        if (_actionDepthCache.TryGetValue(key, out var cached))
            return cached;
        var visitKey = $"action:{entityName}:{actionName}";
        if (!_depthVisiting.Add(visitKey))
            return 0;
        try {
            var max = Math.Max(1, MaxNavigationChainDepth());
            if (FindEntity(entityName) is { } entity) {
                foreach (var action in entity.Actions.Where(a => string.Equals(a.Name, actionName, StringComparison.Ordinal))
                    .Concat(entity.Stages.SelectMany(s => s.Actions).Where(a => string.Equals(a.Name, actionName, StringComparison.Ordinal))))
                    max = Math.Max(max, EffectListDepth(entityName, action.Effects));
            }
            _actionDepthCache[key] = max;
            return max;
        }
        finally {
            _depthVisiting.Remove(visitKey);
        }
    }

    private int SubscriptionDepth(string entityName, StageSubscription subscription) =>
        Math.Max(MaxNavigationChainDepth(),
            1 + EffectListDepth(entityName, subscription.Effects));

    private int GuardedEffectListDepth(
        string entityName, IReadOnlyList<Effect> effects, string key,
        IReadOnlyDictionary<string, string>? binders = null) {
        if (!_depthVisiting.Add(key))
            return 0;
        try {
            return EffectListDepth(entityName, effects, binders);
        }
        finally {
            _depthVisiting.Remove(key);
        }
    }

    private int EffectListDepth(
        string entityName, IReadOnlyList<Effect> effects,
        IReadOnlyDictionary<string, string>? binders = null) {
        var max = 0;
        foreach (var effect in effects)
            max = Math.Max(max, EffectDepth(entityName, effect, binders));
        return max;
    }

    private int EffectDepth(
        string entityName, Effect effect,
        IReadOnlyDictionary<string, string>? binders = null) {
        var expressionDepth = Math.Max(1, MaxNavigationChainDepth());
        switch (effect) {
            case CompositeEffect composite:
                return Math.Max(expressionDepth, EffectListDepth(entityName, composite.Effects, binders));
            case ConditionalEffect conditional:
                return Math.Max(expressionDepth, Math.Max(
                    EffectListDepth(entityName, conditional.ThenEffects, binders),
                    conditional.ElseEffects is null ? 0 : EffectListDepth(entityName, conditional.ElseEffects, binders)));
            case ForEachEffect forEach:
                if (RelationshipTarget(entityName, forEach.RelationshipName) is not { } forEachTarget)
                    return expressionDepth;
                var bodyBinders = new Dictionary<string, string>(
                    binders ?? new Dictionary<string, string>(StringComparer.Ordinal),
                    StringComparer.Ordinal) {
                    [forEach.BinderName] = forEachTarget,
                };
                return Math.Max(expressionDepth,
                    1 + Math.Max(expressionDepth, EffectListDepth(forEachTarget, forEach.Body, bodyBinders)));
            case ForEachInvokeEffect forEachInvoke:
                return RelationshipTarget(entityName, forEachInvoke.RelationshipName) is { } fanTarget
                    ? Math.Max(expressionDepth, 1 + Math.Max(expressionDepth, ActionDepth(fanTarget, forEachInvoke.ActionName)))
                    : expressionDepth;
            case InvokeActionEffect { TargetRelationship: null } sameEntityInvoke:
                return Math.Max(expressionDepth, ActionDepth(entityName, sameEntityInvoke.ActionName));
            case InvokeActionEffect crossDomainInvoke when _analysis.GetMetadata<CrossDomainInvokeMetadata>(crossDomainInvoke) is not null:
                return expressionDepth;
            case InvokeActionEffect binderInvoke when binderInvoke.TargetRelationship is not null
                && binders is not null
                && binders.TryGetValue(binderInvoke.TargetRelationship, out var binderTarget):
                return Math.Max(expressionDepth, ActionDepth(binderTarget, binderInvoke.ActionName));
            case InvokeActionEffect crossInvoke:
                return RelationshipTarget(entityName, crossInvoke.TargetRelationship!) is { } invokeTarget
                    ? Math.Max(expressionDepth, 1 + ActionDepth(invokeTarget, crossInvoke.ActionName))
                    : expressionDepth;
            case StageTransitionEffect transition:
                return TransitionDepth(entityName, transition.TargetStage.StageName, expressionDepth);
            case LinkEffect:
            case UnlinkEffect:
                return Math.Max(expressionDepth, 1);
            case CreateEntityInstance create:
                var createDepth = Math.Max(expressionDepth, InitialStageDepth(create.Type.TypeName));
                return Math.Max(expressionDepth, create.RelationshipName is null ? createDepth : 1 + createDepth);
            case CreateEntityInRelationshipEffect createIn:
                var createInTarget = RelationshipTarget(entityName, createIn.RelationshipName)
                    ?? createIn.ResolvedTargetType?.TypeName;
                var createdDepth = createInTarget is null ? 0 : InitialStageDepth(createInTarget);
                return Math.Max(expressionDepth, 1 + Math.Max(expressionDepth, createdDepth));
            case AssignEffect:
                return expressionDepth;
            default:
                var childMax = expressionDepth;
                foreach (var child in effect.Children) {
                    if (child is Effect nested)
                        childMax = Math.Max(childMax, EffectDepth(entityName, nested, binders));
                }
                return childMax;
        }
    }

    private int TransitionDepth(string entityName, string targetStageName, int expressionDepth) {
        var max = expressionDepth;
        if (FindEntity(entityName) is not { } entity)
            return max;
        foreach (var stage in entity.Stages) {
            max = Math.Max(max, GuardedEffectListDepth(
                entityName, stage.OnExitEffects, $"stage:{entityName}:{stage.Name}:exit"));
            if (string.Equals(stage.Name, targetStageName, StringComparison.Ordinal))
                max = Math.Max(max, GuardedEffectListDepth(
                    entityName, stage.OnEntryEffects, $"stage:{entityName}:{stage.Name}:entry"));
        }
        return max;
    }

    private int InitialStageDepth(string entityName) {
        if (FindEntity(entityName) is not { InitialStage: { } stage } entity)
            return 0;
        return GuardedEffectListDepth(
            entityName, stage.OnEntryEffects, $"stage:{entity.Name}:{stage.Name}:entry");
    }

    private Entity? FindEntity(string entityName) =>
        _entities.FirstOrDefault(e => string.Equals(e.Name, entityName, StringComparison.Ordinal));

    private string? RelationshipTarget(string entityName, string relationshipName) {
        if (_analysis.TryGetRelationship(_domain, entityName, relationshipName, out var relationship)
            && relationship is not null)
            return relationship.Target.TypeName;
        if (_analysis.TryGetRelationship(entityName, relationshipName, out relationship)
            && relationship is not null)
            return relationship.Target.TypeName;
        var pascal = DomainTypeMapping.ToPascalCase(relationshipName);
        var fallback = FindEntity(entityName)?.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, relationshipName, StringComparison.Ordinal)
            || string.Equals(DomainTypeMapping.ToPascalCase(n.Name), pascal, StringComparison.Ordinal));
        return fallback?.Target.TypeName;
    }

    /// <summary>The deepest navigation chain (relationship/owned/quantifier count) any expression in
    /// the domain spells.</summary>
    private int MaxNavigationChainDepth() {
        _maxNavigationChainDepth ??= ComputeMaxNavigationChainDepth(_domain);
        return _maxNavigationChainDepth.Value;
    }

    private static int ComputeMaxNavigationChainDepth(Domain domain) {
        var max = 1;
        void Walk(Node node) {
            if (node is DomainExpression expression)
                max = Math.Max(max, NavigationChainDepth(expression));
            foreach (var child in node.Children)
                Walk(child);
        }
        Walk(domain);
        return max;
    }

    private static int NavigationChainDepth(DomainExpression expression) {
        static int Nested(Node node) => node is DomainExpression nested
            ? NavigationChainDepth(nested)
            : node.Children.Select(Nested).DefaultIfEmpty(0).Max();
        static int ChildrenDepth(Node node) =>
            node.Children.Select(Nested).DefaultIfEmpty(0).Max();

        return expression switch {
            RelationshipNavigation navigation => 1 + Nested(navigation.TargetProperty),
            OwnedAccess owned => 1 + Nested(owned.Inner),
            AnyExpr any => 1 + Nested(any.Body),
            AllExpr all => 1 + Nested(all.Body),
            NoneExpr none => 1 + Nested(none.Body),
            CountExpr count => 1 + (count.Body is null ? 0 : Nested(count.Body)),
            SumExpr => 1,
            _ => ChildrenDepth(expression),
        };
    }
}

/// <summary>One action's structural load tree. A root is <c>this</c> or an entity-typed parameter.</summary>
internal sealed record ActionReads(string Entity, string Action, IReadOnlyList<ReadRoot> Roots) {
    public string Render() => string.Join("; ", Roots.Select(r => r.Render()));
}

/// <summary>A root of the tree and the navigations loaded from it.</summary>
internal sealed record ReadRoot(string Name, string Entity, IReadOnlyList<ReadNode> Children) {
    public string Render() => $"{Name}{{{ReadNode.RenderAll(Children)}}}";
}

/// <summary>One navigation load. A collection node's children apply to every item; <c>ItemsDescended</c>
/// says the items are iterated (it has deeper loads) rather than only loaded.</summary>
internal sealed record ReadNode(
    string Navigation,
    bool IsCollection,
    string TargetEntity,
    IReadOnlyList<ReadNode> Children,
    bool ItemsDescended) {
    public string Render() {
        var name = IsCollection ? $"{Navigation}[{(ItemsDescended ? "items" : "loaded")}]" : Navigation;
        return Children.Count == 0 ? name : $"{name}{{{RenderAll(Children)}}}";
    }

    internal static string RenderAll(IReadOnlyList<ReadNode> nodes) => string.Join(", ", nodes.Select(n => n.Render()));
}

/// <summary>A host-generation refusal naming an action/create whose structural links cannot be served.</summary>
internal sealed class ActionReadsRefusedException(string message) : InvalidOperationException(message);

/// <summary>C#'s scalar/top definition classification shared by Product's host shaping.</summary>
internal static class ProductTypeShape {
    internal static bool IsTopDefinition(ITypeSystem system, ITypeDefinition definition) =>
        system.Bind("object") is { } top && system.IsSame(top, definition);

    internal static bool IsScalarDefinition(ITypeSystem system, ITypeDefinition definition) =>
        system.Rule<Poly.Interpretation.Analysis.Semantics.ITypeShapeRules>() is { } shape
        && (shape.ShapeOf(definition) is not null
            || (system.Bind("string") is { } text && system.IsSame(text, definition))
            || ClrBuiltInRules.IsCalendarType(definition) || ClrBuiltInRules.IsGuid(definition)
            || ClrBuiltInRules.IsByteArray(definition));
}
