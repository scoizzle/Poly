using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;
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
    public IReadOnlyList<Type> Requires => [typeof(DomainCatalogMetadata), typeof(DomainTypeLookupMetadata), typeof(RelationshipLookupMetadata), typeof(OwnerEntityMetadata), typeof(OwnershipAggregateMetadata)];
    public IReadOnlyList<Type> Produces => [typeof(RelationshipContractMetadata), typeof(SubscriptionDispatchPlanMetadata), typeof(DomainSubscriptionPlanMetadata)];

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
    /// resolution; only stage entry observables enter the dispatch set.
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
            var observables = new List<SubscriptionObservablePlan>();
            foreach (var name in subscription.StageNames.Distinct(StringComparer.Ordinal)) {
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                var resolved = SubscriptionPlanFacts.ResolveObservable(domain, relation, sourceEntity, name);
                if (resolved.Status != SubscriptionObservableStatus.Resolved)
                    continue;
                observables.Add(new SubscriptionObservablePlan(
                    SubscriptionObservableKind.Stage, resolved.Name, resolved.FiresOnCreate));
                stageNames.Add(resolved.Name);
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
                Observables = observables,
            });
        }

        return entries;
    }

    private static void PublishDomainSubscriptionPlan(AnalysisContext context, Domain domain) {
        var ownership = context.RequireMetadata<OwnershipAggregateMetadata>(domain);
        var lookup = context.GetTypeLookup();
        if (lookup is null) {
            context.SetMetadata(domain, new DomainSubscriptionPlanMetadata([]));
            return;
        }

        var entries = new List<SubscriptionPlanEntry>();
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var subscriptionNodes = new Dictionary<string, StageSubscription>(StringComparer.Ordinal);
        foreach (var entity in domain.Types.OfType<Entity>()) {
            AddPlanEntries(context, domain, ownership, entity, entity.Subscriptions, consumerStageName: null, entries, occurrences, subscriptionNodes);
            foreach (var stage in entity.Stages)
                AddPlanEntries(context, domain, ownership, entity, stage.Subscriptions, stage.Name, entries, occurrences, subscriptionNodes);
        }

        ApplyCycleFlags(context, domain, entries, subscriptionNodes, out var cycleFlags);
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
        OwnershipAggregateMetadata ownership,
        Entity entity,
        IReadOnlyList<StageSubscription> subscriptions,
        string? consumerStageName,
        List<SubscriptionPlanEntry> entries,
        Dictionary<string, int> occurrences,
        Dictionary<string, StageSubscription> subscriptionNodes) {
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
                    SubscriptionObservableKind.Stage.ToString().ToLowerInvariant(),
                    resolved.Name);
                occurrences.TryGetValue(baseId, out var occurrence);
                occurrence++;
                occurrences[baseId] = occurrence;
                var subscriptionId = occurrence == 1 ? $"sub:{baseId}" : $"sub:{baseId}#{occurrence}";
                var carriedFields = SubscriptionPlanFacts.CollectCarriedFields(subscription, relation);
                var producerAggregateRoot = ProducerAggregateRoot(domain, ownership, relation);
                ClassifyBoundary(domain, relation, subscriptionId, producerAggregateRoot, resolved.Name,
                    out var isBoundary, out var boundaryReason, out var commitGroup);
                if (isBoundary && boundaryReason is not null)
                    context.ReportWarning(subscription, boundaryReason, DomainModelDiagnosticCodes.SubscriptionStorageBoundary);
                var spanningConflicts = isBoundary
                    ? SpanningInvariantFacts.FindConflicts(
                        domain, entity, relation.ProducerEntityName, relation.Contract,
                        resolved.Name, subscription.Effects)
                    : [];
                var spanningConflict = spanningConflicts.Count > 0;
                var spanningDetail = spanningConflict
                    ? string.Join(" ", spanningConflicts.Select(conflict => conflict.Detail))
                    : null;
                if (spanningDetail is not null)
                    context.ReportError(subscription, spanningDetail,
                        DomainModelDiagnosticCodes.SubscriptionSpanningInvariantConflict);
                subscriptionNodes[subscriptionId] = subscription;

                entries.Add(new SubscriptionPlanEntry(
                    SubscriptionId: subscriptionId,
                    ConsumerDomainName: domain.Name,
                    ConsumerEntityName: entity.Name,
                    ConsumerStageName: consumerStageName,
                    RelationshipName: relation.Relationship.Name,
                    ProducerDomainName: relation.ProducerDomainName,
                    ProducerContractName: relation.ProducerContractName,
                    ProducerEntityName: relation.ProducerEntityName,
                    ObservableKind: SubscriptionObservableKind.Stage,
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
                    IsBoundary: isBoundary,
                    BoundaryReason: boundaryReason,
                    RequiresCycleBackstop: false,
                    CycleTerminationProven: true,
                    SpanningInvariantConflict: spanningConflict,
                    SpanningInvariantDetail: spanningDetail));
            }
        }
    }

    private static string ProducerAggregateRoot(
        Domain consumerDomain,
        OwnershipAggregateMetadata ownership,
        SubscriptionRelationshipResolution relation) {
        if (!string.Equals(relation.ProducerDomainName, consumerDomain.Name, StringComparison.Ordinal))
            return relation.ProducerEntityName;
        var byName = ownership.Aggregate.Entities
            .GroupBy(static entity => entity.Name, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Last(), StringComparer.Ordinal);
        if (!byName.TryGetValue(relation.ProducerEntityName, out var current))
            return relation.ProducerEntityName;
        var visited = new HashSet<string>(StringComparer.Ordinal) { current.Name };
        while (!current.IsRoot && current.AggregateParentName is { } parentName) {
            if (!byName.TryGetValue(parentName, out var parent) || !visited.Add(parent.Name))
                return relation.ProducerEntityName;
            current = parent;
        }
        return current.Name;
    }

    private static void ClassifyBoundary(
        Domain consumerDomain,
        SubscriptionRelationshipResolution relation,
        string subscriptionId,
        string producerAggregateRoot,
        string observableName,
        out bool isBoundary,
        out string? boundaryReason,
        out string commitGroup) {
        var producer = $"{relation.ProducerDomainName}.{relation.ProducerEntityName}";
        var consumerVendor = CommitBoundaryFacts.VendorOf(consumerDomain);
        var producerVendor = relation.Contract?.StoreVendor;
        string? reason = null;
        if (!relation.IsCrossDomain) {
            isBoundary = false;
        }
        else if (relation.Contract is { SourceKind: ContractSourceKind.ExternalProvider } external) {
            isBoundary = true;
            var provider = string.IsNullOrWhiteSpace(external.SourceIdentifier) ? external.Name : external.SourceIdentifier;
            reason = $"Subscription '{subscriptionId}' targets external contract '{external.Name}' from provider '{provider}'; " +
                $"producer '{producer}' is outside the workspace storage, so the subscription cannot commit atomically with the producer in one transaction.";
        }
        else if (producerVendor is not null && consumerVendor is not null
            && !string.Equals(producerVendor, consumerVendor, StringComparison.Ordinal)) {
            isBoundary = true;
            reason = $"Subscription '{subscriptionId}' cannot commit atomically in one transaction: " +
                $"producer '{producer}' uses storage vendor '{producerVendor}' but consumer domain '{consumerDomain.Name}' uses storage vendor '{consumerVendor}'. " +
                "The commit group crosses a storage boundary; the compiler routes delivery through the generated subscription outbox instead of an inline transaction.";
        }
        else {
            isBoundary = false;
        }
        boundaryReason = reason;
        commitGroup = isBoundary
            ? $"boundary:{relation.ProducerDomainName}.{producerAggregateRoot}.{observableName}"
            : $"inline:{relation.ProducerDomainName}.{producerAggregateRoot}.{observableName}";
    }

    private readonly record struct ObservableNode(
        string Domain,
        string Entity,
        string Name);

    private sealed record SubscriptionEdge(
        ObservableNode From,
        ObservableNode To,
        IReadOnlyList<Effect> Effects,
        Entity Owner,
        bool StageChangesMembership);

    private enum CycleVerdict {
        Terminating,
        RequiresBackstop,
        NonTerminating,
    }

    private readonly record struct CycleFlags(bool CycleTerminationProven, bool RequiresCycleBackstop);

    private static void ApplyCycleFlags(
        AnalysisContext context,
        Domain domain,
        IReadOnlyList<SubscriptionPlanEntry> entries,
        IReadOnlyDictionary<string, StageSubscription> subscriptionNodes,
        out Dictionary<string, CycleFlags> flagsById) {
        var graph = BuildSubscriptionGraph(domain, entries);
        var cycles = FindSimpleCycles(graph);
        var classified = new List<(List<ObservableNode> Nodes, CycleVerdict Verdict)>();
        foreach (var cycle in cycles)
            classified.Add((cycle, ClassifyCycle(cycle, graph)));

        var erroredSubscriptions = new HashSet<string>(StringComparer.Ordinal);
        flagsById = new Dictionary<string, CycleFlags>(StringComparer.Ordinal);
        foreach (var entry in entries) {
            var node = new ObservableNode(
                entry.ProducerDomainName, entry.ProducerEntityName, entry.ObservableName);
            var relevant = classified.Where(cycle => cycle.Nodes.Contains(node)).ToList();
            if (relevant.Count == 0) {
                flagsById[entry.SubscriptionId] = new CycleFlags(CycleTerminationProven: true, RequiresCycleBackstop: false);
                continue;
            }
            var nonTerminating = relevant.FirstOrDefault(cycle => cycle.Verdict == CycleVerdict.NonTerminating);
            if (nonTerminating.Nodes is not null) {
                if (erroredSubscriptions.Add(entry.SubscriptionId)
                    && subscriptionNodes.TryGetValue(entry.SubscriptionId, out var subscriptionNode)) {
                    var cyclePath = string.Join(" -> ", nonTerminating.Nodes.Append(nonTerminating.Nodes[0]).Select(DescribeNode));
                    context.ReportError(
                        subscriptionNode,
                        $"Subscription '{entry.SubscriptionId}' is part of a provably non-terminating subscription cycle " +
                        $"({cyclePath}): every trigger in the cycle is unconditional, no stage transition changes stage " +
                        "membership along it, and no write can disable the next trigger. Add a conditional guard on a " +
                        "property the cycle changes or a stage transition that leaves the observed stage.",
                        DomainModelDiagnosticCodes.SubscriptionNonTerminatingCycle);
                }
                flagsById[entry.SubscriptionId] = new CycleFlags(CycleTerminationProven: false, RequiresCycleBackstop: true);
                continue;
            }
            if (relevant.Any(cycle => cycle.Verdict == CycleVerdict.RequiresBackstop)) {
                flagsById[entry.SubscriptionId] = new CycleFlags(CycleTerminationProven: false, RequiresCycleBackstop: true);
                continue;
            }
            flagsById[entry.SubscriptionId] = new CycleFlags(CycleTerminationProven: true, RequiresCycleBackstop: false);
        }
    }

    private static string DescribeNode(ObservableNode node) =>
        $"{node.Domain}.{node.Entity}.stage '{node.Name}'";

    private static Dictionary<ObservableNode, List<SubscriptionEdge>> BuildSubscriptionGraph(
        Domain domain,
        IReadOnlyList<SubscriptionPlanEntry> entries) {
        var graph = new Dictionary<ObservableNode, List<SubscriptionEdge>>();

        void AddEdge(SubscriptionEdge edge) {
            if (!graph.TryGetValue(edge.From, out var list))
                graph[edge.From] = list = [];
            list.Add(edge);
        }

        foreach (var entry in entries) {
            var trigger = new ObservableNode(
                entry.ProducerDomainName, entry.ProducerEntityName, entry.ObservableName);
            var consumer = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
                string.Equals(entity.Name, entry.ConsumerEntityName, StringComparison.Ordinal));
            if (consumer is null)
                continue;
            foreach (var effect in entry.Effects)
                CollectHandlerProducedObservables(
                    domain, consumer, entry, effect, entry.Effects, trigger, AddEdge);
        }

        return graph;
    }

    private static bool StageTransitionChangesMembership(
        ObservableNode trigger,
        string domainName,
        string targetEntityName,
        string targetStageName,
        string? consumerEntityName = null,
        string? consumerStageName = null) {
        // A stage-scoped consumer only remains active while its own entity occupies the gate
        // stage; a transition of that same entity to another stage disables the subscription.
        if (consumerStageName is { Length: > 0 } gate
            && consumerEntityName is { Length: > 0 } gateEntity
            && string.Equals(gateEntity, targetEntityName, StringComparison.Ordinal)
            && string.Equals(domainName, trigger.Domain, StringComparison.Ordinal))
            return !string.Equals(gate, targetStageName, StringComparison.Ordinal);
        return !string.Equals(trigger.Domain, domainName, StringComparison.Ordinal)
            || !string.Equals(trigger.Entity, targetEntityName, StringComparison.Ordinal)
            || !string.Equals(trigger.Name, targetStageName, StringComparison.Ordinal);
    }

    private static bool EffectsChangeStageMembership(
        IReadOnlyList<Effect> effects,
        ObservableNode trigger,
        string domainName,
        string targetEntityName,
        string? consumerEntityName = null,
        string? consumerStageName = null) {
        foreach (var effect in effects) {
            switch (effect) {
                case StageTransitionEffect transition when StageTransitionChangesMembership(
                    trigger, domainName, targetEntityName, transition.TargetStage.StageName,
                    consumerEntityName, consumerStageName):
                    return true;
                case ConditionalEffect conditional
                    when EffectsChangeStageMembership(conditional.ThenEffects, trigger, domainName, targetEntityName,
                            consumerEntityName, consumerStageName)
                        || (conditional.ElseEffects is not null
                            && EffectsChangeStageMembership(conditional.ElseEffects, trigger, domainName, targetEntityName,
                                consumerEntityName, consumerStageName)):
                    return true;
                case CompositeEffect composite
                    when EffectsChangeStageMembership(composite.Effects, trigger, domainName, targetEntityName,
                        consumerEntityName, consumerStageName):
                    return true;
                case ForEachEffect forEach
                    when EffectsChangeStageMembership(forEach.Body, trigger, domainName, targetEntityName,
                        consumerEntityName, consumerStageName):
                    return true;
            }
        }
        return false;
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
                    new ObservableNode(domain.Name, consumer.Name, transition.TargetStage.StageName),
                    allEffects,
                    consumer,
                    StageTransitionChangesMembership(
                        trigger, domain.Name, consumer.Name, transition.TargetStage.StageName,
                        entry.ConsumerEntityName, entry.ConsumerStageName)));
                break;
            case InvokeActionEffect invoke: {
                    Entity? targetEntity = consumer;
                    ContractEntitySurface? crossSurface = null;
                    string? crossDomainName = null;
                    string? crossEntityName = null;
                    if (invoke.TargetRelationship is { } relationshipName) {
                        if (SubscriptionPlanFacts.TryResolveRelationship(
                                domain, consumer, relationshipName, null, out var relation)) {
                            if (relation.IsCrossDomain) {
                                // A cross-domain action emits stage-entry facts only for stages it
                                // transitions into; action completion alone is not observable.
                                targetEntity = relation.LocalTarget;
                                if (relation.Contract is { } contract) {
                                    crossSurface = contract.EntitySurfaces.FirstOrDefault(surface =>
                                        string.Equals(surface.Entity, relation.ProducerEntityName, StringComparison.Ordinal));
                                    crossDomainName = relation.ProducerDomainName;
                                    crossEntityName = relation.ProducerEntityName;
                                }
                                if (targetEntity is null && crossSurface is null)
                                    break;
                            }
                            else {
                                targetEntity = relation.LocalTarget;
                            }
                        }
                        else {
                            targetEntity = null;
                        }
                    }
                    if (targetEntity is null && crossSurface is null)
                        break;
                    var action = targetEntity?.Actions
                        .Concat(targetEntity.Stages.SelectMany(stage => stage.Actions))
                        .FirstOrDefault(candidate => string.Equals(candidate.Name, invoke.ActionName, StringComparison.Ordinal));
                    var effects = action is null ? allEffects : [.. allEffects, .. action.Effects];
                    if (action is not null) {
                        var targets = new List<string>();
                        CollectTransitionTargets(action.Effects, targets);
                        foreach (var target in targets.Distinct(StringComparer.Ordinal)) {
                            addEdge(new SubscriptionEdge(
                                trigger,
                                new ObservableNode(domain.Name, targetEntity!.Name, target),
                                effects,
                                targetEntity,
                                EffectsChangeStageMembership(effects, trigger, domain.Name, targetEntity.Name,
                                    entry.ConsumerEntityName, entry.ConsumerStageName)));
                        }
                    }
                    else if (crossSurface is { } surface) {
                        var crossAction = surface.Actions.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, invoke.ActionName, StringComparison.Ordinal));
                        if (crossAction is not null) {
                            var targetEntityForEffects = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
                                string.Equals(entity.Name, crossEntityName, StringComparison.Ordinal)) ?? consumer;
                            foreach (var target in crossAction.TransitionTargets.Distinct(StringComparer.Ordinal)) {
                                addEdge(new SubscriptionEdge(
                                    trigger,
                                    new ObservableNode(crossDomainName!, crossEntityName!, target),
                                    allEffects,
                                    targetEntityForEffects,
                                    EffectsChangeStageMembership(allEffects, trigger, crossDomainName!, crossEntityName!,
                                        entry.ConsumerEntityName, entry.ConsumerStageName)));
                            }
                        }
                    }
                    break;
                }
            case ForEachInvokeEffect forEachInvoke:
                if (SubscriptionPlanFacts.TryResolveRelationship(
                        domain, consumer, forEachInvoke.RelationshipName, null, out var iterated)
                    && !iterated.IsCrossDomain && iterated.LocalTarget is { } iteratedTarget) {
                    var iteratedAction = iteratedTarget.Actions
                        .Concat(iteratedTarget.Stages.SelectMany(stage => stage.Actions))
                        .FirstOrDefault(candidate => string.Equals(candidate.Name, forEachInvoke.ActionName, StringComparison.Ordinal));
                    if (iteratedAction is not null) {
                        var targets = new List<string>();
                        CollectTransitionTargets(iteratedAction.Effects, targets);
                        foreach (var target in targets.Distinct(StringComparer.Ordinal)) {
                            addEdge(new SubscriptionEdge(
                                trigger,
                                new ObservableNode(domain.Name, iteratedTarget.Name, target),
                                allEffects,
                                iteratedTarget,
                                EffectsChangeStageMembership(allEffects, trigger, domain.Name, iteratedTarget.Name,
                                    entry.ConsumerEntityName, entry.ConsumerStageName)));
                        }
                    }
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
        $"{node.Domain}\u001f{node.Entity}\u001f{node.Name}";

    private static CycleVerdict ClassifyCycle(
        List<ObservableNode> cycle,
        Dictionary<ObservableNode, List<SubscriptionEdge>> graph) {
        var cycleEdges = new List<SubscriptionEdge>();
        for (var i = 0; i < cycle.Count; i++) {
            var from = cycle[i];
            var to = cycle[(i + 1) % cycle.Count];
            if (graph.TryGetValue(from, out var edges))
                cycleEdges.AddRange(edges.Where(edge => edge.To.Equals(to)));
        }
        if (cycleEdges.Any(edge => edge.StageChangesMembership))
            return CycleVerdict.Terminating;
        if (cycleEdges.Any(edge => ContainsConditional(edge.Effects)))
            return CycleVerdict.RequiresBackstop;
        return CycleVerdict.NonTerminating;
    }

    private static bool ContainsConditional(IReadOnlyList<Effect> effects) {
        foreach (var effect in effects) {
            switch (effect) {
                case ConditionalEffect:
                    return true;
                case CompositeEffect composite when ContainsConditional(composite.Effects):
                    return true;
                case ForEachEffect forEach when forEach.Where is not null || ContainsConditional(forEach.Body):
                    return true;
            }
        }
        return false;
    }

    private static Entity? FindOwnerEntity(AnalysisContext context, Stage stage) =>
        context.GetMetadata<OwnerEntityMetadata>(stage)?.Owner;
}
