using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using AccessModifier = Poly.Introspection.AccessModifier;
using ValueType = Poly.DomainModeling.Ontology.ValueType;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Compile;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// Stage-3 operation module: type definitions from an analyzed <see cref="Domain"/>.
/// <see cref="DomainSession.Lower"/> is the product door.
/// </summary>
public static class DomainProgramProjection {
    /// <summary>
    /// Projects the domain into language-agnostic Syntax type definitions
    /// for downstream consumers where analysis is required.
    /// </summary>
    public static IReadOnlyList<TypeDefinitionNode> ToSyntax(
        Domain domain, CleanAnalysis analysis) {
        ArgumentNullException.ThrowIfNull(analysis);
        return ToSyntax(domain, (INodeMetadataProvider)analysis.Result);
    }

    /// <summary>
    /// Projects the domain into Syntax type definitions (entity types, stage
    /// enums, value types, lowered operations; the result family is Poly.Runtime's). Called from
    /// <see cref="DomainSession.Lower"/>.
    /// </summary>
    internal static IReadOnlyList<TypeDefinitionNode> ToSyntax(
        Domain domain, INodeMetadataProvider metadata) =>
        ToSyntax(domain, metadata, policyBodies: null, subscriptionBodies: null, provenance: null);

    /// <summary>
    /// Projects the domain and, when collectors are provided, records the same
    /// policy / subscription trees the type definitions carry (simulate binds
    /// those nodes; print emits the methods).
    /// </summary>
    internal static IReadOnlyList<TypeDefinitionNode> ToSyntax(
        Domain domain,
        INodeMetadataProvider metadata,
        Dictionary<(string Entity, string Policy), Node>? policyBodies,
        Dictionary<SubscriptionDispatchPlanEntry, Dictionary<string, Node>>? subscriptionBodies,
        LoweringProvenance? provenance = null) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(metadata);
        ContractToleranceGate.ThrowIfAny(domain, metadata);
        using var paths = LoweringSourceLocations.IndexPaths(domain);
        var domainRelationships = metadata.GetAllRelationships(domain)
            .Where(relationship => !DirectRelationshipFacts.IsCrossDomain(domain, relationship))
            .ToList();
        var entities = domain.Types.OfType<Entity>().ToList();
        var entityLookup = entities.ToDictionary(e => e.Name, StringComparer.Ordinal);
        var result = new List<TypeDefinitionNode>();

        // ── Collect all subscriptions ─────────────────────────────
        var subscriptionsByTarget = new Dictionary<string, List<DomainModuleLowering.SubscriptionInfo>>(
            StringComparer.Ordinal);
        var subscriptionsBySubscriber = new Dictionary<string, List<DomainModuleLowering.SubscriptionInfo>>(
            StringComparer.Ordinal);

        foreach (var entity in entities) {
            var subList = new List<DomainModuleLowering.SubscriptionInfo>();

            // Read the analysis-published dispatch plans — the SAME metadata the runtime
            // consumes — instead of re-walking StageSubscription (no per-site derivation).
            // Fail-closed: an entity with subscriptions whose plan is absent means the
            // contract analyzer did not publish (missing relationship contracts) — throw,
            // never silently drop the subscriptions.
            var entityPlan = metadata.GetMetadata<SubscriptionDispatchPlanMetadata>(entity);
            if (entityPlan is null && (entity.Subscriptions.Count > 0
                || entity.Stages.Any(s => s.Subscriptions.Count > 0))) {
                throw new InvalidOperationException(
                    $"Subscription dispatch plan metadata is missing for entity '{entity.Name}'.");
            }

            if (entityPlan is not null)
                DomainModuleLowering.CollectSubscriptionInfo(entityPlan, entity, null, entityLookup, subList, subscriptionsByTarget);

            foreach (var stage in entity.Stages) {
                var stagePlan = metadata.GetMetadata<SubscriptionDispatchPlanMetadata>(stage);
                if (stagePlan is null && stage.Subscriptions.Count > 0) {
                    throw new InvalidOperationException(
                        $"Subscription dispatch plan metadata is missing for stage '{stage.Name}' on entity '{entity.Name}'.");
                }
                if (stagePlan is not null)
                    DomainModuleLowering.CollectSubscriptionInfo(stagePlan, entity, stage.Name, entityLookup, subList, subscriptionsByTarget);
            }

            if (subList.Count > 0)
                subscriptionsBySubscriber[entity.Name] = subList;
        }

        // ── Build enum type definitions ────────────────────────
        var emittedEnums = new HashSet<string>(StringComparer.Ordinal);
        foreach (var enumType in domain.Types.OfType<EnumType>()) {
            if (!emittedEnums.Add(enumType.Name))
                continue;
            result.Add(DomainModuleLowering.BuildEnumTypeDef(enumType.Name, enumType.MemberNames, AccessModifier.Public));
            provenance?.AddType(enumType.Name, LoweringSourceLocations.Path(domain, enumType), LoweringSourceLocations.Own(enumType));
        }
        foreach (var contract in domain.ImportedContracts) {
            foreach (var enumType in contract.Enums) {
                if (!emittedEnums.Add(enumType.Name))
                    continue;
                result.Add(DomainModuleLowering.BuildEnumTypeDef(enumType.Name, enumType.MemberNames, AccessModifier.Public));
                provenance?.AddType(enumType.Name, LoweringSourceLocations.Path(domain, contract), LoweringSourceLocations.Own(enumType));
            }
        }

        foreach (var namedType in domain.Types.OfType<NamedConstrainedType>()) {
            result.Add(DomainModuleLowering.BuildNamedConstrainedTypeDef(namedType, domain, metadata));
            provenance?.AddType(namedType.Name, LoweringSourceLocations.Path(domain, namedType), LoweringSourceLocations.Own(namedType));
        }
        foreach (var ruleType in ConstraintRules.BuildRuleTypes(domain))
            result.Add(ruleType);
        if (FailureMessageCatalogLowering.BuildType(domain) is { } failureMessages)
            result.Add(failureMessages);

        foreach (var valueType in domain.Types.OfType<ValueType>()) {
            result.Add(DomainModuleLowering.BuildValueTypeTypeDef(valueType, domain, metadata, DomainAccess.ForValue(domain, valueType)));
            provenance?.AddType(valueType.Name, LoweringSourceLocations.Path(domain, valueType), LoweringSourceLocations.Own(valueType));
        }
        foreach (var contract in domain.ImportedContracts) {
            foreach (var valueType in contract.Types) {
                if (!emittedEnums.Add(valueType.Name))
                    continue;
                result.Add(DomainModuleLowering.BuildValueTypeTypeDef(valueType, domain, metadata, AccessModifier.Public));
                provenance?.AddType(valueType.Name, LoweringSourceLocations.Path(domain, valueType), LoweringSourceLocations.Own(valueType));
            }
            foreach (var entityKey in contract.EntityKeys) {
                var reference = entityKey.ToReferenceValueType();
                if (!emittedEnums.Add(reference.Name))
                    continue;
                result.Add(DomainModuleLowering.BuildValueTypeTypeDef(reference, domain, metadata, AccessModifier.Public));
                provenance?.AddType(reference.Name, LoweringSourceLocations.Path(domain, contract), LoweringSourceLocations.Own(contract));
            }
        }

        // ── Build subscription hook interfaces ────────────────────
        foreach (var hook in DomainModuleLowering.SubscriptionHooksForDomain(domain)) {
            var interfaceName = Poly.DomainModeling.Analysis.SubscriptionHookFacts.InterfaceName(hook);
            if (result.Any(type => string.Equals(type.Name, interfaceName, StringComparison.Ordinal)))
                continue;
            result.Add(DomainModuleLowering.BuildSubscriptionHookInterface(domain, metadata, hook));
        }

        // ── Build cross-domain access interfaces ──
        if (DomainAccess.WorkspaceDomainApi(domain)) {
            foreach (var contract in domain.ImportedContracts.OrderBy(candidate => candidate.Name, StringComparer.Ordinal)) {
                foreach (var surface in contract.EntitySurfaces.OrderBy(candidate => candidate.Entity, StringComparer.Ordinal)) {
                    if (!contract.EntityKeys.Any(key =>
                            string.Equals(key.Entity, surface.Entity, StringComparison.Ordinal)))
                        continue;
                    result.Add(CrossDomainPorts.BuildInterface(contract, surface, domain, metadata));
                }
            }
        }

        // ── Build entity type definitions ─────────────────────────
        var handlerNames = DomainModuleLowering.BuildHandlerNames(subscriptionsBySubscriber);
        foreach (var entity in entities) {
            var targetSubs = subscriptionsByTarget.GetValueOrDefault(entity.Name);
            var subscriberSubs = subscriptionsBySubscriber.GetValueOrDefault(entity.Name);

            result.AddRange(DomainModuleLowering.BuildTypeDefsForEntity(
                entity, domain, domainRelationships, entityLookup, metadata,
                targetSubs, subscriberSubs, handlerNames,
                policyBodies, subscriptionBodies, provenance));
        }

        return result;
    }
}