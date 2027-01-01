using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.DomainModeling.Runtime;

// Stored-actor rows (#1504 D3/D5): a profile or principal-snapshot actor is upserted on first
// use inside the action transaction, and its claim snapshot is refreshed from the principal.
public sealed partial class ModuleInstanceExecutor {
    /// <summary>True when <paramref name="action"/> stamps <paramref name="actorEntityName"/> onto one of its actor navigations.</summary>
    private bool StampsActorNavigation(string entityName, Poly.DomainModeling.Ontology.Action action, string actorEntityName) {
        var entity = RequireEntity(entityName);
        foreach (var effect in Poly.DomainModeling.Analysis.EffectHelpers.FlattenEffects(action.Effects)) {
            if (effect is not Poly.DomainModeling.Ontology.Effects.AssignEffect
                { Target: Poly.DomainModeling.Ontology.PropertyAccess target })
                continue;
            var nav = DomainModuleLowering.FindActorStampNavigation(entity, _domain, target.Name);
            if (nav is not null
                && string.Equals(nav.Target.TypeName, actorEntityName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Resolves the actor for an action evaluation and upserts its stored row when needed. A
    /// principal-only actor never gets a row; a missing stored actor is inserted with the
    /// principal key and claim snapshot; an existing stored row has its claim snapshot refreshed
    /// from the principal claims that are present. Ambiguous and no-principal outcomes pass through.
    /// </summary>
    private ActorResolution ResolveActorForOperation(string actorEntityName) {
        var resolution = ResolveActor(actorEntityName);
        if (_principal is not { } principal || resolution.Status == ActorResolutionStatus.Ambiguous
            || resolution.Status == ActorResolutionStatus.NoPrincipal)
            return resolution;
        var entity = RequireEntity(actorEntityName);
        if (entity.Actor is not { } actor)
            return resolution;
        var mode = _analysis.GetMetadata<EntityStructureMetadata>(entity)?.ActorStorage
            ?? actor.ClassifyStorage(entity, ActorMetadata.IsReferencedAsEntity(entity, _domain));
        if (mode == ActorStorageMode.PrincipalOnly)
            return resolution;

        if (resolution.Status == ActorResolutionStatus.Resolved) {
            RefreshActorClaims(resolution.Instance!, actor, principal);
            return resolution;
        }

        if (!CanCreateStoredActorInstance(entity, actor, principal))
            return resolution;
        _ = CreateStoredActorInstance(entity, actor, principal);
        var after = ResolveActor(actorEntityName);
        if (after.IsResolved)
            RefreshActorClaims(after.Instance!, actor, principal);
        return after;
    }

    private bool CanCreateStoredActorInstance(Entity entity, ActorMetadata actor, Principal principal) {
        foreach (var property in DirectRelationshipFacts.GetProperties(_domain, entity, _analysis)) {
            if (string.Equals(property.Name, actor.PrincipalKeyProperty, StringComparison.Ordinal)
                || !EntityStructureAnalyzer.IsRequired(property))
                continue;
            if (actor.ClaimProperties.Contains(property.Name, StringComparer.Ordinal)) {
                if (principal.Claim(property.Name) is null)
                    return false;
                continue;
            }
            if (!property.Constraints.OfType<DefaultValueConstraint>().Any())
                return false;
        }
        return true;
    }

    private ModuleInstance CreateStoredActorInstance(
        Entity entity, ActorMetadata actor, Principal principal) {
        var effective = DirectRelationshipFacts.GetProperties(_domain, entity, _analysis);
        var members = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in effective) {
            if (string.Equals(property.Name, actor.PrincipalKeyProperty, StringComparison.Ordinal)) {
                members[property.Name] = principal.Id;
                continue;
            }
            if (actor.ClaimProperties.Contains(property.Name, StringComparer.Ordinal)) {
                members[property.Name] = principal.Claim(property.Name);
                continue;
            }
            var defaultConstraint = property.Constraints.OfType<DefaultValueConstraint>().FirstOrDefault();
            members[property.Name] = DefaultPropertyValue(defaultConstraint);
        }
        foreach (var nav in entity.Navigations) {
            if (nav.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany) {
                var field = "_" + DomainTypeMapping.ToCamelCase(DomainTypeMapping.ToPascalCase(nav.Name));
                members[field] = new List<object>();
            }
            else {
                var field = DomainTypeMapping.ToPascalCase(nav.Name);
                members[field] = null;
            }
        }
        if (entity.Stages.Count > 0)
            members["CurrentStage"] = entity.InitialStage?.Name;
        var type = _declarations.GetTypeDefinition(entity.Name) as AstTypeDefinition
            ?? throw new InvalidOperationException($"Type '{entity.Name}' is missing from the module declarations.");
        var bag = SyntaxBagTypes.CreateBag(type, members);
        return Register(entity.Name, bag);
    }

    private static object? DefaultPropertyValue(DefaultValueConstraint? constraint) => constraint?.Expression switch {
        Literal literal => literal.Value,
        PropertyAccess member => member.Name,
        _ => null,
    };

    private static void RefreshActorClaims(ModuleInstance instance, ActorMetadata actor, Principal principal) {
        foreach (var claim in actor.ClaimProperties) {
            if (principal.Claims.TryGetValue(claim, out var value))
                instance.Bag[claim] = value;
        }
    }
}
