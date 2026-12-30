using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Publishes <see cref="CommitGroupPlanMetadata"/> on <see cref="Domain"/> after
/// <see cref="OwnershipAggregatePass"/> and <see cref="RuntimeContractAnalyzer"/>.
/// Commit groups are keyed by producer aggregate root + observable, and action and
/// inline subscription write facts record whether a write crosses the acting
/// aggregate boundary. Pure plan facts: never reports diagnostics.
/// </summary>
internal sealed class CommitGroupPlanPass : INodeAnalyzer {
    public const string Id = "CommitGroupPlanPass";

    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [
        typeof(OwnershipAggregateMetadata),
        typeof(EffectTopologyMetadata),
        typeof(DomainSubscriptionPlanMetadata),
        typeof(CrossDomainInvokeMetadata),
    ];
    public IReadOnlyList<Type> Produces => [typeof(CommitGroupPlanMetadata)];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is not Domain domain)
            return;

        var ownership = context.RequireMetadata<OwnershipAggregateMetadata>(domain);
        var topology = context.RequireMetadata<EffectTopologyMetadata>(domain);
        var subscriptionPlan = context.RequireMetadata<DomainSubscriptionPlanMetadata>(domain);

        var roots = ownership.AggregateRoots;
        var entities = domain.Types.OfType<Entity>()
            .GroupBy(static entity => entity.Name, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Last(), StringComparer.Ordinal);
        var groups = BuildCommitGroups(context, domain, topology.Topology, subscriptionPlan, roots, entities);
        var actionWrites = BuildActionWrites(context, domain, roots, entities, topology.Topology);
        context.SetMetadata(domain, new CommitGroupPlanMetadata(groups, actionWrites));
    }

    private static string RootOf(string entityName, IReadOnlyDictionary<string, string> roots) =>
        roots.TryGetValue(entityName, out var root) ? root : entityName;

    private static List<CommitGroupPlanEntry> BuildCommitGroups(
        AnalysisContext context,
        Domain domain,
        EffectTopology topology,
        DomainSubscriptionPlanMetadata subscriptionPlan,
        IReadOnlyDictionary<string, string> roots,
        Dictionary<string, Entity> entities) {
        var groups = new List<CommitGroupPlanEntry>();
        foreach (var group in subscriptionPlan.Entries
                     .GroupBy(static entry => entry.CommitGroup, StringComparer.Ordinal)
                     .OrderBy(static group => group.Key, StringComparer.Ordinal)) {
            var orderedEntries = group.ToList();
            var first = orderedEntries[0];
            var producerRoot = string.Equals(first.ProducerDomainName, domain.Name, StringComparison.Ordinal)
                ? RootOf(first.ProducerEntityName, roots)
                : first.ProducerEntityName;

            var observables = orderedEntries
                .GroupBy(entry => (entry.ProducerDomainName, entry.ProducerEntityName, entry.ObservableKind, entry.ObservableName))
                .Select(observableGroup => {
                    var sample = observableGroup.First();
                    var observableRoot = string.Equals(sample.ProducerDomainName, domain.Name, StringComparison.Ordinal)
                        ? RootOf(sample.ProducerEntityName, roots)
                        : sample.ProducerEntityName;
                    return new CommitGroupMemberObservable(
                        sample.ProducerEntityName,
                        observableRoot,
                        sample.ObservableKind,
                        sample.ObservableName,
                        observableGroup.Select(entry => entry.SubscriptionId).Distinct(StringComparer.Ordinal).ToList());
                })
                .OrderBy(static observable => observable.ProducerEntityName, StringComparer.Ordinal)
                .ThenBy(static observable => observable.ObservableName, StringComparer.Ordinal)
                .ToList();

            var crossWrites = new List<CommitGroupWriteFact>();
            foreach (var entry in orderedEntries) {
                if (entry.IsBoundary)
                    continue;
                if (!entities.TryGetValue(entry.ConsumerEntityName, out var consumer))
                    continue;
                var consumerRoot = RootOf(consumer.Name, roots);
                var originDomain = entry.ProducerDomainName;
                var originRoot = producerRoot;
                CollectWrites(
                    context,
                    domain,
                    entities,
                    roots,
                    topology,
                    consumer,
                    entry.Effects,
                    null,
                    originDomain,
                    originRoot,
                    out var targets);
                foreach (var target in targets.Where(static target => target.CrossesAggregateBoundary)) {
                    crossWrites.Add(new CommitGroupWriteFact(
                        entry.SubscriptionId,
                        entry.ConsumerDomainName,
                        entry.ConsumerEntityName,
                        entry.ConsumerStageName,
                        consumerRoot,
                        target.DomainName,
                        target.EntityName,
                        target.AggregateRoot,
                        target.EffectKind));
                }
            }

            var boundaryReason = orderedEntries
                .Select(entry => entry.BoundaryReason)
                .FirstOrDefault(reason => !string.IsNullOrWhiteSpace(reason));
            groups.Add(new CommitGroupPlanEntry(
                CommitGroup: group.Key,
                ProducerDomainName: first.ProducerDomainName,
                ProducerEntityName: first.ProducerEntityName,
                ProducerAggregateRoot: producerRoot,
                ObservableKind: first.ObservableKind,
                ObservableName: first.ObservableName,
                IsBoundary: orderedEntries.Any(entry => entry.IsBoundary),
                BoundaryReason: boundaryReason,
                RequiresCycleBackstop: orderedEntries.Any(entry => entry.RequiresCycleBackstop),
                CycleTerminationProven: orderedEntries.All(entry => entry.CycleTerminationProven),
                CrossesAggregateBoundary: crossWrites.Count > 0,
                MemberObservables: observables,
                SubscriptionIds: orderedEntries.Select(entry => entry.SubscriptionId).ToList(),
                CrossAggregateWrites: crossWrites));
        }
        return groups;
    }

    private static List<ActionWriteFact> BuildActionWrites(
        AnalysisContext context,
        Domain domain,
        IReadOnlyDictionary<string, string> roots,
        Dictionary<string, Entity> entities,
        EffectTopology topology) {
        var writes = new List<ActionWriteFact>();
        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var action in entity.Actions)
                AddActionWrite(context, domain, roots, entities, topology, entity, action, stageName: null, writes);
            foreach (var stage in entity.Stages) {
                foreach (var action in stage.Actions)
                    AddActionWrite(context, domain, roots, entities, topology, entity, action, stage.Name, writes);
            }
        }
        return writes;
    }

    private static void AddActionWrite(
        AnalysisContext context,
        Domain domain,
        IReadOnlyDictionary<string, string> roots,
        Dictionary<string, Entity> entities,
        EffectTopology topology,
        Entity entity,
        Action action,
        string? stageName,
        List<ActionWriteFact> writes) {
        var root = RootOf(entity.Name, roots);
        CollectWrites(
            context,
            domain,
            entities,
            roots,
            topology,
            entity,
            action.Effects,
            action,
            domain.Name,
            root,
            out var targets);
        if (targets.Count == 0)
            return;
        writes.Add(new ActionWriteFact(
            entity.Name,
            action.Name,
            stageName,
            root,
            targets.Any(static target => target.CrossesAggregateBoundary),
            targets));
    }

    private static string ContractDomainName(ImportedContract contract) =>
        string.IsNullOrWhiteSpace(contract.SourceIdentifier)
            ? contract.UsesId ?? contract.Name
            : contract.SourceIdentifier;

    private static void CollectWrites(
        AnalysisContext context,
        Domain domain,
        Dictionary<string, Entity> entities,
        IReadOnlyDictionary<string, string> roots,
        EffectTopology topology,
        Entity subject,
        IReadOnlyList<Effect> effects,
        Action? callerAction,
        string originDomain,
        string originRoot,
        out List<AggregateWriteTarget> targets) {
        var collected = new List<AggregateWriteTarget>();
        var seen = new HashSet<(string Domain, string Entity, string EffectKind)>();
        Walk(subject, effects, collected, seen);
        targets = collected;

        void Walk(Entity currentSubject, IReadOnlyList<Effect> currentEffects, List<AggregateWriteTarget> result,
            HashSet<(string Domain, string Entity, string EffectKind)> seenTargets) {
            foreach (var effect in currentEffects) {
                switch (effect) {
                    case AssignEffect:
                        AddTarget(currentSubject.Name, "assign");
                        break;
                    case StageTransitionEffect:
                        AddTarget(currentSubject.Name, "transition");
                        break;
                    case LinkEffect:
                        AddTarget(currentSubject.Name, "link");
                        break;
                    case UnlinkEffect:
                        AddTarget(currentSubject.Name, "unlink");
                        break;
                    case CreateEntityInstance create:
                        AddTarget(create.Type.TypeName, "create");
                        break;
                    case CreateEntityInRelationshipEffect createIn: {
                            var relationship = FindRelationship(currentSubject, createIn.RelationshipName);
                            if (relationship is not null)
                                AddRelationshipTarget(relationship, "create-in");
                            else if (createIn.ResolvedTargetType is { } resolved)
                                AddTarget(resolved.TypeName, "create-in");
                            else
                                AddTarget(createIn.RelationshipName, "create-in");
                            break;
                        }
                    case InvokeActionEffect invoke: {
                            if (invoke.TargetRelationship is null) {
                                AddTarget(currentSubject.Name, "invoke");
                                break;
                            }
                            var relationship = FindRelationship(currentSubject, invoke.TargetRelationship);
                            if (relationship is not null) {
                                if (CrossDomainAccess.TryResolveRelationshipTarget(
                                        domain, relationship, out _, out _, out var surface)
                                    && IsCrossDomainActionReadOnly(invoke, surface))
                                    break;
                                AddRelationshipTarget(relationship, "invoke");
                                break;
                            }
                            if (callerAction is not null
                                && CrossDomainAccess.TryResolveRefParameterTarget(
                                    domain, callerAction, invoke.TargetRelationship, out var contract, out var key, out var refSurface)) {
                                if (IsCrossDomainActionReadOnly(invoke, refSurface))
                                    break;
                                AddExplicitTarget(ContractDomainName(contract), key.Entity, key.Entity, "invoke");
                                break;
                            }
                            if (context.GetMetadata<CrossDomainInvokeMetadata>(invoke) is { } crossDomain) {
                                if (crossDomain.Action.IsReadOnly)
                                    break;
                                AddExplicitTarget(
                                    ContractDomainName(crossDomain.Target.Contract),
                                    crossDomain.Target.Entity,
                                    crossDomain.Target.Entity,
                                    "invoke");
                                break;
                            }
                            AddTarget(invoke.TargetRelationship, "invoke");
                            break;
                        }
                    case ForEachInvokeEffect forEachInvoke: {
                            var relationship = FindRelationship(currentSubject, forEachInvoke.RelationshipName);
                            if (relationship is not null)
                                AddRelationshipTarget(relationship, "for-each-invoke");
                            else
                                AddTarget(forEachInvoke.RelationshipName, "for-each-invoke");
                            break;
                        }
                    case ForEachEffect forEach: {
                            var relationship = FindRelationship(currentSubject, forEach.RelationshipName);
                            var nextSubject = relationship is not null && entities.TryGetValue(relationship.Target.TypeName, out var targetEntity)
                                ? targetEntity
                                : currentSubject;
                            Walk(nextSubject, forEach.Body, result, seenTargets);
                            break;
                        }
                    case CompositeEffect composite:
                        Walk(currentSubject, composite.Effects, result, seenTargets);
                        break;
                    case ConditionalEffect conditional:
                        Walk(currentSubject, conditional.ThenEffects, result, seenTargets);
                        if (conditional.ElseEffects is not null)
                            Walk(currentSubject, conditional.ElseEffects, result, seenTargets);
                        break;
                }
            }
        }

        Relationship? FindRelationship(Entity currentSubject, string relationshipName) =>
            currentSubject.Navigations.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal));

        void AddRelationshipTarget(Relationship relationship, string effectKind) {
            if (DirectRelationshipFacts.TryResolveTarget(domain, relationship, out var contract, out var key)) {
                AddExplicitTarget(ContractDomainName(contract), key.Entity, key.Entity, effectKind);
                return;
            }
            AddTarget(relationship.Target.TypeName, effectKind);
        }

        bool IsCrossDomainActionReadOnly(InvokeActionEffect invoke, ContractEntitySurface? surface) {
            if (context.GetMetadata<CrossDomainInvokeMetadata>(invoke) is { } crossDomain)
                return crossDomain.Action.IsReadOnly;
            var action = surface?.Actions.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, invoke.ActionName, StringComparison.Ordinal));
            return action?.IsReadOnly == true;
        }

        void AddTarget(string entityName, string effectKind) {
            if (entities.ContainsKey(entityName) || string.Equals(entityName, subject.Name, StringComparison.Ordinal)) {
                AddExplicitTarget(domain.Name, entityName, RootOf(entityName, roots), effectKind);
                return;
            }
            // A create-in relationship can name the created entity through topology even when
            // the relationship lookup above did not find a local target.
            var created = topology.CreateInRelations.FirstOrDefault(relation =>
                string.Equals(relation.CreatorEntity, subject.Name, StringComparison.Ordinal)
                && string.Equals(relation.CreatedEntity, entityName, StringComparison.Ordinal));
            if (created is not null)
                AddExplicitTarget(domain.Name, created.CreatedEntity, RootOf(created.CreatedEntity, roots), effectKind);
            else
                AddExplicitTarget(domain.Name, entityName, RootOf(entityName, roots), effectKind);
        }

        void AddExplicitTarget(string targetDomain, string targetEntity, string targetRoot, string effectKind) {
            if (!seen.Add((targetDomain, targetEntity, effectKind)))
                return;
            var crosses = !string.Equals(targetDomain, originDomain, StringComparison.Ordinal)
                || !string.Equals(targetRoot, originRoot, StringComparison.Ordinal);
            collected.Add(new AggregateWriteTarget(targetDomain, targetEntity, targetRoot, effectKind, crosses));
        }
    }
}
