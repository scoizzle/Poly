using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.DomainModeling.Ontology.Effects;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// First metadata pass: one name→member catalog plus type-reference resolution.
/// Downstream passes read <see cref="DomainCatalogMetadata"/> (and the same
/// type/relationship maps aliased on <c>default</c>). They do not rebuild indexes.
/// </summary>
internal sealed class DomainCatalogPass : INodeAnalyzer {
    public const string Id = "DomainCatalogPass";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [];
    public IReadOnlyList<Type> Produces => [typeof(DomainCatalogMetadata), typeof(DomainTypeLookupMetadata), typeof(RelationshipLookupMetadata), typeof(ResolvedTypeReferenceMetadata), typeof(OwnerEntityMetadata)];

    public void Analyze(AnalysisContext context, Node node) {
        switch (node) {
            case Domain domain:
                PublishCatalog(context, domain);
                break;
            case Property property:
                ResolveTypeReference(context, property.Type, property, UsageLabel(context, property));
                break;
            case NamedConstrainedType namedType:
                ResolveTypeReference(context, namedType.BaseType, namedType, $"Named type '{namedType.Name}' base");
                break;
            case DomainFunction function:
                foreach (var parameter in function.Parameters)
                    context.SetMetadata(parameter, new FunctionParameterUsage());
                break;
            case InvocationResult.Member resultMember:
                ResolveTypeReference(context, resultMember.Type, resultMember, $"Result member '{resultMember.Name}'",
                    allowView: true);
                break;
            case Relationship relationship:
                ValidateRelationship(context, relationship, context.GetTypeLookup()?.Domain);
                break;
            case CreateEntityInstance createEntityInstance:
                ValidateCreateEntity(context, createEntityInstance);
                break;
            case Entity entity:
                PublishOwnerIndex(context, entity);
                break;
        }

        this.AnalyzeChildren(context, node);
    }

    private static void PublishCatalog(AnalysisContext context, Domain domain) {
        var types = domain.Types
            .GroupBy(static type => type.Name, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Last(), StringComparer.Ordinal);
        foreach (var contract in domain.ImportedContracts) {
            foreach (var vt in contract.Types)
                types[vt.Name] = vt;
            foreach (var enumType in contract.Enums)
                types.TryAdd(enumType.Name, enumType);
            foreach (var entityKey in contract.EntityKeys) {
                var reference = entityKey.ToReferenceValueType();
                types.TryAdd(reference.Name, reference);
            }
        }

        var typeLookup = new DomainTypeLookupMetadata(
            domain,
            types,
            new HashSet<Entity>(domain.Types.OfType<Entity>(), ReferenceEqualityComparer.Instance));
        var relationships = new RelationshipLookupMetadata(BuildRelationshipLookup(context, domain));

        var actionsByEntity = new Dictionary<string, ActionResolutionMetadata>(StringComparer.Ordinal);
        foreach (var entity in typeLookup.Entities)
            actionsByEntity[entity.Name] = BuildActionResolution(entity);

        var index = BuildMutationTargetIndex(domain, typeLookup, relationships);

        context.SetModuleMetadata(typeLookup);
        context.SetModuleMetadata(relationships);
        context.SetMetadata(domain, new DomainCatalogMetadata(
            Domain: domain,
            Types: typeLookup,
            Relationships: relationships,
            Index: index,
            ActionsByEntityName: actionsByEntity));
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, Relationship>> BuildRelationshipLookup(
        AnalysisContext context, Domain domain) {
        var bySource = new Dictionary<string, IReadOnlyDictionary<string, Relationship>>(StringComparer.Ordinal);
        foreach (var entity in domain.Types.OfType<Entity>()) {
            var byNav = new Dictionary<string, Relationship>(StringComparer.Ordinal);
            foreach (var rel in entity.Navigations) {
                if (!byNav.TryAdd(rel.Name, rel)) {
                    context.ReportError(
                        rel,
                        $"Relationship '{rel.Name}' is declared more than once on source entity " +
                        $"'{entity.Name}'. Relationship names must be unique within their source entity.",
                        DomainModelDiagnosticCodes.SemanticReferenceResolution);
                }
            }
            bySource[entity.Name] = byNav;
        }
        return bySource;
    }

    private static ActionResolutionMetadata BuildActionResolution(Entity entity) {
        var entityActions = entity.Actions
            .GroupBy(a => a.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

        var stageActions = new Dictionary<string, IReadOnlyDictionary<string, Action>>(StringComparer.Ordinal);
        foreach (var stage in entity.Stages) {
            stageActions[stage.Name] = stage.Actions
                .GroupBy(a => a.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        }

        return new ActionResolutionMetadata(entityActions, stageActions);
    }

    private static MutationTargetIndexMetadata BuildMutationTargetIndex(
        Domain domain,
        DomainTypeLookupMetadata types,
        RelationshipLookupMetadata relationships) {
        var entitiesByName = types.Entities
            .GroupBy(e => e.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

        var stagesByEntity = new Dictionary<string, IReadOnlyDictionary<string, Stage>>(StringComparer.Ordinal);
        var actionsByEntity = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<Action>>>(StringComparer.Ordinal);
        var entityPoliciesByEntity = new Dictionary<string, IReadOnlyDictionary<string, Policy>>(StringComparer.Ordinal);
        var stagePoliciesByEntity = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, Policy>>>(StringComparer.Ordinal);
        var actionPoliciesByEntity = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, Policy>>>(StringComparer.Ordinal);

        foreach (var entity in entitiesByName.Values) {
            stagesByEntity[entity.Name] = entity.Stages
                .GroupBy(s => s.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

            var actionLookup = new Dictionary<string, IReadOnlyList<Action>>(StringComparer.Ordinal);
            foreach (var action in entity.Actions.GroupBy(a => a.Name, StringComparer.Ordinal))
                actionLookup[action.Key] = action.ToList();
            foreach (var stage in entity.Stages) {
                foreach (var action in stage.Actions.GroupBy(a => a.Name, StringComparer.Ordinal)) {
                    if (!actionLookup.TryGetValue(action.Key, out var existing)) {
                        actionLookup[action.Key] = action.ToList();
                        continue;
                    }
                    actionLookup[action.Key] = [.. existing, .. action];
                }
            }
            actionsByEntity[entity.Name] = actionLookup;

            entityPoliciesByEntity[entity.Name] = entity.Policies
                .GroupBy(p => p.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

            var stagePolicyLookup = new Dictionary<string, IReadOnlyDictionary<string, Policy>>(StringComparer.Ordinal);
            var actionPolicyLookup = new Dictionary<string, IReadOnlyDictionary<string, Policy>>(StringComparer.Ordinal);
            foreach (var stage in entity.Stages) {
                stagePolicyLookup[stage.Name] = stage.Policies
                    .GroupBy(p => p.Name, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
                foreach (var action in stage.Actions) {
                    actionPolicyLookup[action.Name] = action.Policies
                        .Where(p => !p.IsInlineGuard)
                        .GroupBy(p => p.Name, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
                }
            }
            foreach (var action in entity.Actions) {
                actionPolicyLookup[action.Name] = action.Policies
                    .Where(p => !p.IsInlineGuard)
                    .GroupBy(p => p.Name, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
            }
            stagePoliciesByEntity[entity.Name] = stagePolicyLookup;
            actionPoliciesByEntity[entity.Name] = actionPolicyLookup;
        }

        return new MutationTargetIndexMetadata(
            TypesByName: types.Types,
            EntitiesByName: entitiesByName,
            RelationshipsByName: relationships.BySourceEntity,
            StagesByEntity: stagesByEntity,
            ActionsByEntity: actionsByEntity,
            EntityPoliciesByEntity: entityPoliciesByEntity,
            StagePoliciesByEntity: stagePoliciesByEntity,
            ActionPoliciesByEntity: actionPoliciesByEntity);
    }

    private static void PublishOwnerIndex(AnalysisContext context, Entity entity) {
        foreach (var action in entity.Actions)
            context.SetMetadata(action, new OwnerEntityMetadata(entity));
        foreach (var stage in entity.Stages) {
            context.SetMetadata(stage, new OwnerEntityMetadata(entity));
            foreach (var action in stage.Actions)
                context.SetMetadata(action, new OwnerEntityMetadata(entity));
        }
    }

    /// <summary>
    /// A <see cref="DomainFunction"/> parameter resolves its type through the <see cref="Property"/>
    /// arm. This marker relabels that finding; it never suppresses it.
    /// </summary>
    private sealed record FunctionParameterUsage : IAnalysisMetadata;

    /// <summary>
    /// The noun a type-reference finding names: a function parameter or a property (#478).
    /// </summary>
    private static string UsageLabel(AnalysisContext context, Property property) =>
        context.GetMetadata<FunctionParameterUsage>(property) is not null
            ? $"Function parameter '{property.Name}'"
            : $"Property '{property.Name}'";

    private static void ResolveTypeReference(
        AnalysisContext context,
        DomainTypeReference typeReference,
        Node reportNode,
        string usage,
        bool allowView = false) {
        ArgumentNullException.ThrowIfNull(typeReference);
        if (typeReference.Issue is not null)
            return;

        var lookup = context.GetTypeLookup();
        if (lookup is null)
            return;

        if (allowView && typeReference.ReferenceOwner is null
            && lookup.Domain.Views.Any(view => string.Equals(view.Name, typeReference.TypeName, StringComparison.Ordinal)))
            return;

        if (!lookup.Types.TryGetValue(typeReference.TypeName, out var type)) {
            if (FindImportedEntity(lookup.Domain, typeReference.TypeName) is { } imported) {
                var hint = imported.Key is { KeyFields.Count: > 0 } key
                    ? $"use '{key.ReferenceTypeName}' in a payload or action parameter, store the underlying key scalar, and access the imported entity directly (invoke rel.Action(...) or read rel.Field / rel.Policy through a cross-domain relationship or the reference parameter)"
                    : "it has no key schema, so no reference payload type is exported; store its key scalar and access the imported entity directly through a cross-domain relationship or reference parameter";
                context.ReportError(
                    reportNode,
                    $"{usage} names imported entity '{typeReference.TypeName}' from contract '{imported.Contract}' " +
                    $"as a type. Cross-domain entities are read-only references: {hint}.",
                    DomainModelDiagnosticCodes.ImportedEntityReadOnlyReference);
                return;
            }
            context.ReportError(
                reportNode,
                $"{usage} references unknown type '{typeReference.TypeName}'.",
                DomainModelDiagnosticCodes.SemanticReferenceResolution);
            return;
        }

        context.SetMetadata(typeReference, new ResolvedTypeReferenceMetadata(type));
    }

    private static (string Contract, ContractEntityKey? Key)? FindImportedEntity(Domain domain, string typeName) {
        foreach (var contract in domain.ImportedContracts) {
            var key = contract.EntityKeys.FirstOrDefault(candidate =>
                string.Equals(candidate.Entity, typeName, StringComparison.Ordinal));
            if (key is not null)
                return (contract.Name, key);
            if (contract.Entities.Contains(typeName, StringComparer.Ordinal))
                return (contract.Name, null);
        }
        return null;
    }

    private static void ValidateRelationship(
        AnalysisContext context, Relationship relationship, Domain? domain) {
        ValidateRelationshipEndpoint(context, relationship.Source, relationship, relationship.Name, "source");
        if (domain is not null && IsImportedKeyedEntity(domain, relationship.Target.TypeName))
            return;
        ValidateRelationshipEndpoint(context, relationship.Target, relationship, relationship.Name, "target");
    }

    private static bool IsImportedKeyedEntity(Domain domain, string typeName) =>
        domain.ImportedContracts.Any(contract =>
            contract.EntityKeys.Any(key => string.Equals(key.Entity, typeName, StringComparison.Ordinal)));

    private static void ValidateRelationshipEndpoint(
        AnalysisContext context,
        DomainTypeReference endpoint,
        Relationship relationship,
        string relationshipName,
        string endpointKind) {
        ArgumentNullException.ThrowIfNull(endpoint);

        ResolveTypeReference(context, endpoint, relationship, $"Relationship '{relationshipName}' {endpointKind}");

        if (context.GetMetadata<ResolvedTypeReferenceMetadata>(endpoint) is not ResolvedTypeReferenceMetadata resolved)
            return;

        if (resolved.Type is Entity)
            return;

        context.ReportError(
            relationship,
            $"Relationship '{relationshipName}' {endpointKind} '{endpoint.TypeName}' must resolve to an entity.",
            DomainModelDiagnosticCodes.SemanticTypeCompatibility);
    }

    private static void ValidateCreateEntity(AnalysisContext context, CreateEntityInstance createEntityInstance) {
        ResolveTypeReference(context, createEntityInstance.Type, createEntityInstance, "CreateEntityInstance");

        if (context.GetMetadata<ResolvedTypeReferenceMetadata>(createEntityInstance.Type) is not ResolvedTypeReferenceMetadata resolved)
            return;

        if (resolved.Type is Entity or ValueType)
            return;

        context.ReportError(
            createEntityInstance,
            $"CreateEntityInstance type '{createEntityInstance.Type.TypeName}' must resolve to an Entity or ValueType.",
            DomainModelDiagnosticCodes.SemanticTypeCompatibility);
    }
}