using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Publishes runtime-oriented contracts that are not the domain name→member
/// catalog: relationship contracts, subscription dispatch plans (stage-scoped on
/// <see cref="Stage"/>; entity-level always-active on <see cref="Entity"/>), and the
/// domain-wide subscriber subscription plan on <see cref="Domain"/>.
/// </summary>
internal sealed class RuntimeContractAnalyzer : INodeAnalyzer {
    public const string Id = "DomainRuntimeContractAnalyzer";

    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        switch (node) {
            case Domain domain:
                PublishRelationshipContracts(context, domain);
                PublishDomainSubscriptionPlan(context, domain);
                break;
            case Entity entity:
                PublishEntitySubscriptionDispatchPlan(context, entity);
                break;
            case Stage stage:
                PublishSubscriptionDispatchPlan(context, stage);
                break;
        }

        this.AnalyzeChildren(context, node);
    }

    private static void PublishRelationshipContracts(AnalysisContext context, Domain domain) {
        var lookup = context.GetTypeLookup(domain);
        Entity? EntityNamed(string name) =>
            lookup is not null && lookup.Types.TryGetValue(name, out var type) ? type as Entity : null;
        var contracts = context.GetAllRelationships(domain)
            .Where(r => !DirectRelationshipFacts.IsCrossDomain(domain, r))
            .Select(r => new RelationshipContract(
                Name: r.Name,
                SourceEntityName: r.Source.TypeName,
                TargetEntityName: r.Target.TypeName,
                Cardinality: r.Cardinality,
                SourceOwnsTarget: r.SourceOwnsTarget,
                IsRequired: r.IsRequiredToOne(),
                CreateInFilledNavigation: EntityNamed(r.Source.TypeName) is { } source
                    && EntityNamed(r.Target.TypeName) is { } target
                        ? CreateInWiring.FilledNavigation(source, r, target)?.Name
                        : null))
            .ToList();

        context.SetModuleMetadata(new RelationshipContractMetadata(contracts));
    }

    private static void PublishEntitySubscriptionDispatchPlan(AnalysisContext context, Entity entity) {
        if (entity.Subscriptions.Count == 0) {
            context.SetMetadata(entity,
                new SubscriptionDispatchPlanMetadata(
                    new Dictionary<string, IReadOnlyList<SubscriptionDispatchPlanEntry>>(StringComparer.Ordinal)));
            return;
        }

        var domain = context.GetTypeLookup()?.Domain;
        if (domain is null) {
            return;
        }

        var entries = BuildSubscriptionEntries(
            context,
            domain,
            entity,
            entity.Subscriptions,
            scopeLabel: $"entity '{entity.Name}'",
            reportOn: entity);

        var byRelationship = entries
            .GroupBy(e => e.RelationshipName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<SubscriptionDispatchPlanEntry>)g.ToList(), StringComparer.Ordinal);

        context.SetMetadata(entity, new SubscriptionDispatchPlanMetadata(byRelationship));
    }

    private static void PublishSubscriptionDispatchPlan(AnalysisContext context, Stage stage) {
        if (stage.Subscriptions.Count == 0) {
            context.SetMetadata(stage,
                new SubscriptionDispatchPlanMetadata(
                    new Dictionary<string, IReadOnlyList<SubscriptionDispatchPlanEntry>>(StringComparer.Ordinal)));
            return;
        }

        var domain = context.GetTypeLookup()?.Domain;
        if (domain is null) {
            return;
        }

        var sourceEntity = FindOwnerEntity(context, stage);
        if (sourceEntity is null) {
            return;
        }

        var entries = BuildSubscriptionEntries(
            context,
            domain,
            sourceEntity,
            stage.Subscriptions,
            scopeLabel: $"stage '{stage.Name}'",
            reportOn: stage);

        var byRelationship = entries
            .GroupBy(e => e.RelationshipName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<SubscriptionDispatchPlanEntry>)g.ToList(), StringComparer.Ordinal);

        context.SetMetadata(stage, new SubscriptionDispatchPlanMetadata(byRelationship));
    }

    /// <summary>
    /// Shared contract resolution for stage- and entity-scoped subscription plans.
    /// Resolves local and cross-domain direct relationships through the one shared subscription
    /// resolution; stage names dispatch only to stage entry and action names stay out of the
    /// stage dispatch set.
    /// </summary>
    private static List<SubscriptionDispatchPlanEntry> BuildSubscriptionEntries(
        AnalysisContext context,
        Domain domain,
        Entity sourceEntity,
        IReadOnlyList<StageSubscription> subscriptions,
        string scopeLabel,
        Node reportOn) {
        var entries = new List<SubscriptionDispatchPlanEntry>();
        foreach (var subscription in subscriptions) {
            if (!SubscriptionPlanFacts.TryResolveRelationship(
                    domain, sourceEntity, subscription.RelationshipName, context, out var relation)) {
                context.ReportError(reportOn,
                    $"Subscription relationship '{subscription.RelationshipName}' on {scopeLabel} could not be uniquely resolved for source entity '{sourceEntity.Name}'.",
                    DomainModelDiagnosticCodes.SemanticReferenceResolution);
                continue;
            }

            var stageNames = new HashSet<string>(StringComparer.Ordinal);
            var actionNames = new HashSet<string>(StringComparer.Ordinal);
            var observables = new List<SubscriptionObservablePlan>();
            foreach (var name in subscription.StageNames.Distinct(StringComparer.Ordinal)) {
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                var resolved = SubscriptionPlanFacts.ResolveObservable(domain, relation, sourceEntity, name);
                if (resolved.Status != SubscriptionObservableStatus.Resolved)
                    continue;
                observables.Add(new SubscriptionObservablePlan(resolved.Kind, resolved.Name, resolved.FiresOnCreate));
                if (resolved.Kind == SubscriptionObservableKind.Stage)
                    stageNames.Add(resolved.Name);
                else
                    actionNames.Add(resolved.Name);
            }
            if (observables.Count == 0)
                continue;

            entries.Add(new SubscriptionDispatchPlanEntry(
                RelationshipName: relation.Relationship.Name,
                SourceEntityName: sourceEntity.Name,
                TargetEntityName: relation.ProducerEntityName,
                Quantifier: subscription.Quantifier,
                StageNames: stageNames,
                Effects: subscription.Effects,
                PeerBinding: subscription.PeerBinding) {
                ActionNames = actionNames,
                Observables = observables,
            });
        }

        return entries;
    }

    private static void PublishDomainSubscriptionPlan(AnalysisContext context, Domain domain) {
        var lookup = context.GetTypeLookup();
        if (lookup is null) {
            context.SetMetadata(domain, new DomainSubscriptionPlanMetadata([]));
            return;
        }

        var entries = new List<SubscriptionPlanEntry>();
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entity in domain.Types.OfType<Entity>()) {
            AddPlanEntries(context, domain, entity, entity.Subscriptions, consumerStageName: null, entries, occurrences);
            foreach (var stage in entity.Stages)
                AddPlanEntries(context, domain, entity, stage.Subscriptions, stage.Name, entries, occurrences);
        }

        ApplyCycleFlags(domain, entries, out var cycleFlags);
        var finalEntries = new List<SubscriptionPlanEntry>(entries.Count);
        foreach (var entry in entries) {
            cycleFlags.TryGetValue(entry.SubscriptionId, out var flags);
            finalEntries.Add(entry with {
                CycleTerminationProven = flags.CycleTerminationProven,
                RequiresCycleBackstop = flags.RequiresCycleBackstop,
            });
        }

        context.SetMetadata(domain, new DomainSubscriptionPlanMetadata(finalEntries));
    }

    private static void AddPlanEntries(
        AnalysisContext context,
        Domain domain,
        Entity entity,
        IReadOnlyList<StageSubscription> subscriptions,
        string? consumerStageName,
        List<SubscriptionPlanEntry> entries,
        Dictionary<string, int> occurrences) {
        foreach (var subscription in subscriptions) {
            if (!SubscriptionPlanFacts.TryResolveRelationship(
                    domain, entity, subscription.RelationshipName, context, out var relation))
                continue;
            foreach (var observableName in subscription.StageNames.Distinct(StringComparer.Ordinal)) {
                if (string.IsNullOrWhiteSpace(observableName))
                    continue;
                var resolved = SubscriptionPlanFacts.ResolveObservable(domain, relation, entity, observableName);
                if (resolved.Status != SubscriptionObservableStatus.Resolved)
                    continue;

                var baseId = string.Join(".",
                    domain.Name,
                    entity.Name,
                    consumerStageName ?? "-",
                    relation.Relationship.Name,
                    resolved.Kind.ToString().ToLowerInvariant(),
                    resolved.Name);
                occurrences.TryGetValue(baseId, out var occurrence);
                occurrence++;
                occurrences[baseId] = occurrence;
                var subscriptionId = occurrence == 1 ? $"sub:{baseId}" : $"sub:{baseId}#{occurrence}";
                var carriedFields = SubscriptionPlanFacts.CollectCarriedFields(subscription, relation);
                var commitGroup = $"inline:{relation.ProducerDomainName}.{relation.ProducerEntityName}.{resolved.Name}";

                entries.Add(new SubscriptionPlanEntry(
                    SubscriptionId: subscriptionId,
                    ConsumerDomainName: domain.Name,
                    ConsumerEntityName: entity.Name,
                    ConsumerStageName: consumerStageName,
                    RelationshipName: relation.Relationship.Name,
                    ProducerDomainName: relation.ProducerDomainName,
                    ProducerContractName: relation.ProducerContractName,
                    ProducerEntityName: relation.ProducerEntityName,
                    ObservableKind: resolved.Kind,
                    ObservableName: resolved.Name,
                    ProducerKeyPropertyName: relation.ProducerKeyPropertyName,
                    ReceiverKeyPropertyName: relation.ReceiverKeyPropertyName,
                    ReceiverRelationshipRequired: relation.ReceiverRelationshipRequired,
                    PeerBinding: subscription.PeerBinding,
                    Quantifier: subscription.Quantifier,
                    Effects: subscription.Effects,
                    CarriedFields: carriedFields,
                    IsStateless: false,
                    FiresOnCreate: resolved.FiresOnCreate,
                    CommitGroup: commitGroup,
                    IsBoundary: false,
                    BoundaryReason: null,
                    RequiresCycleBackstop: false,
                    CycleTerminationProven: true,
                    SpanningInvariantConflict: false,
                    SpanningInvariantDetail: null));
            }
        }
    }

    private readonly record struct ObservableNode(
        string Domain,
        string Entity,
        SubscriptionObservableKind Kind,
        string Name);

    private sealed record SubscriptionEdge(
        ObservableNode From,
        ObservableNode To,
        IReadOnlyList<Effect> Effects,
        Entity Owner);

    private readonly record struct CycleFlags(bool CycleTerminationProven, bool RequiresCycleBackstop);

    private static void ApplyCycleFlags(
        Domain domain,
        IReadOnlyList<SubscriptionPlanEntry> entries,
        out Dictionary<string, CycleFlags> flagsById) {
        var graph = BuildSubscriptionGraph(domain, entries, out var nodeEffects);
        var cycles = FindSimpleCycles(graph);
        var allCycles = new List<(List<ObservableNode> Nodes, bool Terminating)>();
        foreach (var cycle in cycles) {
            var terminating = CycleTerminates(cycle, graph, nodeEffects, domain);
            allCycles.Add((cycle, terminating));
        }

        flagsById = new Dictionary<string, CycleFlags>(StringComparer.Ordinal);
        foreach (var entry in entries) {
            var node = new ObservableNode(
                entry.ProducerDomainName, entry.ProducerEntityName, entry.ObservableKind, entry.ObservableName);
            var relevant = allCycles.Where(cycle => cycle.Nodes.Contains(node)).ToList();
            if (relevant.Count == 0) {
                flagsById[entry.SubscriptionId] = new CycleFlags(CycleTerminationProven: true, RequiresCycleBackstop: false);
                continue;
            }
            var anyNonTerminating = relevant.Any(cycle => !cycle.Terminating);
            flagsById[entry.SubscriptionId] = new CycleFlags(
                CycleTerminationProven: !anyNonTerminating,
                RequiresCycleBackstop: anyNonTerminating);
        }
    }

    private static Dictionary<ObservableNode, List<SubscriptionEdge>> BuildSubscriptionGraph(
        Domain domain,
        IReadOnlyList<SubscriptionPlanEntry> entries,
        out Dictionary<ObservableNode, IReadOnlyList<Effect>> nodeEffects) {
        var graph = new Dictionary<ObservableNode, List<SubscriptionEdge>>();
        var effectsByNode = new Dictionary<ObservableNode, List<Effect>>();

        void AddEdge(SubscriptionEdge edge) {
            if (!graph.TryGetValue(edge.From, out var list))
                graph[edge.From] = list = [];
            list.Add(edge);
            if (!effectsByNode.TryGetValue(edge.From, out var effects))
                effectsByNode[edge.From] = effects = [];
            effects.AddRange(edge.Effects);
        }

        // Producer action completion causes the stage entries that action transitions to.
        var entitiesByName = new Dictionary<string, Entity>(StringComparer.Ordinal);
        foreach (var entity in domain.Types.OfType<Entity>())
            entitiesByName.TryAdd(entity.Name, entity);
        foreach (var entity in entitiesByName.Values) {
            foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))) {
                var targets = new List<string>();
                CollectTransitionTargets(action.Effects, targets);
                if (targets.Count == 0)
                    continue;
                var from = new ObservableNode(domain.Name, entity.Name, SubscriptionObservableKind.Action, action.Name);
                foreach (var target in targets.Distinct(StringComparer.Ordinal)) {
                    var to = new ObservableNode(domain.Name, entity.Name, SubscriptionObservableKind.Stage, target);
                    AddEdge(new SubscriptionEdge(from, to, action.Effects, entity));
                }
            }
        }

        foreach (var entry in entries) {
            var trigger = new ObservableNode(
                entry.ProducerDomainName, entry.ProducerEntityName, entry.ObservableKind, entry.ObservableName);
            var consumer = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
                string.Equals(entity.Name, entry.ConsumerEntityName, StringComparison.Ordinal));
            if (consumer is null)
                continue;
            foreach (var effect in entry.Effects)
                CollectHandlerProducedObservables(
                    domain, consumer, entry, effect, entry.Effects, trigger, AddEdge);
        }

        nodeEffects = effectsByNode.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<Effect>)pair.Value,
            EqualityComparer<ObservableNode>.Default);
        return graph;
    }

    private static void CollectHandlerProducedObservables(
        Domain domain,
        Entity consumer,
        SubscriptionPlanEntry entry,
        Effect effect,
        IReadOnlyList<Effect> allEffects,
        ObservableNode trigger,
        Action<SubscriptionEdge> addEdge) {
        switch (effect) {
            case StageTransitionEffect transition:
                addEdge(new SubscriptionEdge(
                    trigger,
                    new ObservableNode(domain.Name, consumer.Name, SubscriptionObservableKind.Stage,
                        transition.TargetStage.StageName),
                    allEffects,
                    consumer));
                break;
            case InvokeActionEffect invoke: {
                    Entity? targetEntity = consumer;
                    if (invoke.TargetRelationship is { } relationshipName) {
                        if (SubscriptionPlanFacts.TryResolveRelationship(
                                domain, consumer, relationshipName, null, out var relation)) {
                            if (relation.IsCrossDomain) {
                                // Cross-domain action completion is observable on the imported producer.
                                var to = new ObservableNode(
                                    relation.ProducerDomainName, relation.ProducerEntityName,
                                    SubscriptionObservableKind.Action, invoke.ActionName);
                                addEdge(new SubscriptionEdge(trigger, to, allEffects, consumer));
                                return;
                            }
                            targetEntity = relation.LocalTarget;
                        }
                        else {
                            targetEntity = null;
                        }
                    }
                    if (targetEntity is null)
                        break;
                    var action = targetEntity.Actions
                        .Concat(targetEntity.Stages.SelectMany(stage => stage.Actions))
                        .FirstOrDefault(candidate => string.Equals(candidate.Name, invoke.ActionName, StringComparison.Ordinal));
                    var effects = action is null ? allEffects : [.. allEffects, .. action.Effects];
                    addEdge(new SubscriptionEdge(
                        trigger,
                        new ObservableNode(domain.Name, targetEntity.Name, SubscriptionObservableKind.Action,
                            invoke.ActionName),
                        effects,
                        targetEntity));
                    break;
                }
            case ForEachInvokeEffect forEachInvoke:
                if (SubscriptionPlanFacts.TryResolveRelationship(
                        domain, consumer, forEachInvoke.RelationshipName, null, out var iterated)
                    && !iterated.IsCrossDomain && iterated.LocalTarget is { } iteratedTarget) {
                    addEdge(new SubscriptionEdge(
                        trigger,
                        new ObservableNode(domain.Name, iteratedTarget.Name, SubscriptionObservableKind.Action,
                            forEachInvoke.ActionName),
                        allEffects,
                        iteratedTarget));
                }
                break;
            case ConditionalEffect conditional:
                foreach (var nested in conditional.ThenEffects)
                    CollectHandlerProducedObservables(domain, consumer, entry, nested, allEffects, trigger, addEdge);
                if (conditional.ElseEffects is not null)
                    foreach (var nested in conditional.ElseEffects)
                        CollectHandlerProducedObservables(domain, consumer, entry, nested, allEffects, trigger, addEdge);
                break;
            case CompositeEffect composite:
                foreach (var nested in composite.Effects)
                    CollectHandlerProducedObservables(domain, consumer, entry, nested, allEffects, trigger, addEdge);
                break;
            case ForEachEffect forEach:
                foreach (var nested in forEach.Body)
                    CollectHandlerProducedObservables(domain, consumer, entry, nested, allEffects, trigger, addEdge);
                break;
        }
    }

    private static void CollectTransitionTargets(IReadOnlyList<Effect> effects, List<string> targets) {
        foreach (var effect in effects) {
            switch (effect) {
                case StageTransitionEffect transition:
                    targets.Add(transition.TargetStage.StageName);
                    break;
                case ConditionalEffect conditional:
                    CollectTransitionTargets(conditional.ThenEffects, targets);
                    if (conditional.ElseEffects is not null)
                        CollectTransitionTargets(conditional.ElseEffects, targets);
                    break;
                case CompositeEffect composite:
                    CollectTransitionTargets(composite.Effects, targets);
                    break;
                case ForEachEffect forEach:
                    CollectTransitionTargets(forEach.Body, targets);
                    break;
            }
        }
    }

    private static List<List<ObservableNode>> FindSimpleCycles(
        Dictionary<ObservableNode, List<SubscriptionEdge>> graph) {
        var cycles = new List<List<ObservableNode>>();
        var nodes = graph.Keys.OrderBy(NodeOrderKey, StringComparer.Ordinal).ToList();
        foreach (var start in nodes) {
            var path = new List<ObservableNode>();
            var onPath = new HashSet<ObservableNode>();
            void Dfs(ObservableNode current) {
                if (cycles.Count >= 1024)
                    return;
                if (path.Count > 0 && current.Equals(start)) {
                    cycles.Add([.. path]);
                    return;
                }
                if (!onPath.Add(current))
                    return;
                path.Add(current);
                if (graph.TryGetValue(current, out var edges)) {
                    foreach (var edge in edges.OrderBy(edge => NodeOrderKey(edge.To), StringComparer.Ordinal))
                        Dfs(edge.To);
                }
                path.RemoveAt(path.Count - 1);
                onPath.Remove(current);
            }
            Dfs(start);
        }
        return cycles;
    }

    private static string NodeOrderKey(ObservableNode node) =>
        $"{node.Domain}\u001f{node.Entity}\u001f{node.Kind}\u001f{node.Name}";

    private static bool CycleTerminates(
        List<ObservableNode> cycle,
        Dictionary<ObservableNode, List<SubscriptionEdge>> graph,
        Dictionary<ObservableNode, IReadOnlyList<Effect>> nodeEffects,
        Domain domain) {
        var guardNames = new HashSet<string>(StringComparer.Ordinal);
        var cycleEffects = new List<Effect>();
        for (var i = 0; i < cycle.Count; i++) {
            var from = cycle[i];
            var to = cycle[(i + 1) % cycle.Count];
            if (graph.TryGetValue(from, out var edges)) {
                foreach (var edge in edges.Where(edge => edge.To.Equals(to))) {
                    cycleEffects.AddRange(edge.Effects);
                    CollectGuardNames(edge.Effects, guardNames);
                }
            }
        }
        if (cycleEffects.Count == 0) {
            foreach (var node in cycle) {
                if (nodeEffects.TryGetValue(node, out var effects)) {
                    cycleEffects.AddRange(effects);
                    CollectGuardNames(effects, guardNames);
                }
            }
        }
        foreach (var effect in cycleEffects) {
            if (EffectCanDisableLaterTrigger(effect, domain, guardNames))
                return true;
        }
        return false;
    }

    private static void CollectGuardNames(IReadOnlyList<Effect> effects, HashSet<string> names) {
        foreach (var effect in effects) {
            switch (effect) {
                case ConditionalEffect conditional:
                    CollectExpressionNames(conditional.Condition, names);
                    CollectGuardNames(conditional.ThenEffects, names);
                    if (conditional.ElseEffects is not null)
                        CollectGuardNames(conditional.ElseEffects, names);
                    break;
                case CompositeEffect composite:
                    CollectGuardNames(composite.Effects, names);
                    break;
                case ForEachEffect forEach:
                    if (forEach.Where is not null)
                        CollectExpressionNames(forEach.Where, names);
                    CollectGuardNames(forEach.Body, names);
                    break;
            }
        }
    }

    private static void CollectExpressionNames(DomainExpression expression, HashSet<string> names) {
        if (expression is PropertyAccess property)
            names.Add(property.Name);
        foreach (var child in expression.Children.OfType<DomainExpression>())
            CollectExpressionNames(child, names);
    }

    private static bool EffectCanDisableLaterTrigger(
        Effect effect,
        Domain domain,
        HashSet<string> guardNames) {
        switch (effect) {
            case StageTransitionEffect:
                return true;
            case AssignEffect assign when assign.Target is PropertyAccess property: {
                    if (guardNames.Contains(property.Name))
                        return true;
                    foreach (var entity in domain.Types.OfType<Entity>()) {
                        if (DirectRelationshipFacts.TryGetProperty(domain, entity, property.Name, null, out var found)
                            && found.Constraints.Any(constraint =>
                                constraint is RangeConstraint or LengthConstraint or UniqueConstraint))
                            return true;
                    }
                    return false;
                }
            case ConditionalEffect conditional:
                return conditional.ThenEffects.Any(effect => EffectCanDisableLaterTrigger(effect, domain, guardNames))
                    || (conditional.ElseEffects?.Any(effect => EffectCanDisableLaterTrigger(effect, domain, guardNames)) ?? false);
            case CompositeEffect composite:
                return composite.Effects.Any(effect => EffectCanDisableLaterTrigger(effect, domain, guardNames));
            case ForEachEffect forEach:
                return forEach.Body.Any(effect => EffectCanDisableLaterTrigger(effect, domain, guardNames));
            default:
                return false;
        }
    }

    private static Entity? FindOwnerEntity(AnalysisContext context, Stage stage) =>
        context.GetMetadata<OwnerEntityMetadata>(stage)?.Owner;
}
