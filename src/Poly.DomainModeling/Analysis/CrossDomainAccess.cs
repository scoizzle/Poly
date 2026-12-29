using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Analysis;

/// <summary>How a direct cross-domain access reaches its imported target.</summary>
public enum CrossDomainAccessSourceKind {
    Relationship,
    RefParameter,
}

/// <summary>
/// A resolved direct cross-domain access target: an imported public keyed entity reached either
/// through a singular direct relationship on the caller entity or through a caller action
/// parameter typed as the imported entity's <c>&lt;Entity&gt;Ref</c> reference payload.
/// </summary>
public sealed record CrossDomainAccessTarget(
    string Entity,
    ImportedContract Contract,
    ContractEntityKey Key,
    ContractEntitySurface? Surface,
    CrossDomainAccessSourceKind SourceKind,
    string? RelationshipName,
    string? DerivedKeyPropertyName,
    string? RefParameterName,
    IReadOnlyList<ContractKeyField> KeyFields);

/// <summary>Result of resolving a root name against a caller entity/action scope.</summary>
public enum CrossDomainRootStatus {
    /// <summary>The root is not a cross-domain target (a local relationship/parameter or unknown name).</summary>
    NotCrossDomain,
    /// <summary>The root resolves to a direct cross-domain target with an exported entity surface.</summary>
    Resolved,
    /// <summary>The root names an imported entity target, but it is keyless or exports no surface.</summary>
    UnsupportedImportedTarget,
    /// <summary>The root names no local relationship or action parameter.</summary>
    Missing,
}

/// <summary>Metadata for one validated cross-domain <c>invoke</c>, stamped on the effect node.</summary>
public sealed record CrossDomainInvokeMetadata(
    CrossDomainAccessTarget Target,
    ContractEntityAction Action) : IAnalysisMetadata;

/// <summary>
/// Metadata for one validated cross-domain member read (<c>rel.Field</c>, <c>rel.Field</c> path form,
/// or <c>rel.Policy</c>), stamped on the AST expression node.
/// </summary>
public sealed record CrossDomainMemberReadMetadata(
    CrossDomainAccessTarget Target,
    ContractEntityField? Field,
    string? PolicyName) : IAnalysisMetadata;

/// <summary>
/// Shared resolution facts for direct cross-domain access: relationship and <c>&lt;Entity&gt;Ref</c>
/// parameter roots, public actions, public fields, and entity-level policies. Analysis uses these
/// to validate and stamp metadata; lowering and codegen read the same resolved target.
/// </summary>
public static class CrossDomainAccess {
    /// <summary>Resolves the imported contract/key/surface a cross-domain relationship targets.</summary>
    public static bool TryResolveRelationshipTarget(
        Domain domain,
        Relationship relationship,
        out ImportedContract contract,
        out ContractEntityKey key,
        out ContractEntitySurface? surface) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(relationship);
        if (!DirectRelationshipFacts.TryResolveTarget(domain, relationship, out contract, out key)) {
            contract = null!;
            key = null!;
            surface = null;
            return false;
        }
        surface = FindSurface(contract, key.Entity);
        return true;
    }

    /// <summary>Resolves the target of an action parameter typed as an imported <c>&lt;Entity&gt;Ref</c>.</summary>
    public static bool TryResolveRefParameterTarget(
        Domain domain,
        Action callerAction,
        string parameterName,
        out ImportedContract contract,
        out ContractEntityKey key,
        out ContractEntitySurface? surface) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(callerAction);
        ArgumentNullException.ThrowIfNull(parameterName);
        var parameter = callerAction.Parameters.FirstOrDefault(p =>
            string.Equals(p.Name, parameterName, StringComparison.Ordinal));
        if (parameter is null) {
            contract = null!;
            key = null!;
            surface = null;
            return false;
        }
        return TryResolveRefType(domain, parameter.Type.TypeName, out contract, out key, out surface);
    }

    /// <summary>Resolves an imported <c>&lt;Entity&gt;Ref</c> type name to its contract entity key and surface.</summary>
    public static bool TryResolveRefType(
        Domain domain,
        string parameterTypeName,
        out ImportedContract contract,
        out ContractEntityKey key,
        out ContractEntitySurface? surface) {
        ArgumentNullException.ThrowIfNull(domain);
        foreach (var candidate in domain.ImportedContracts) {
            var entityKey = candidate.EntityKeys.FirstOrDefault(candidateKey =>
                string.Equals(candidateKey.ReferenceTypeName, parameterTypeName, StringComparison.Ordinal));
            if (entityKey is not null) {
                contract = candidate;
                key = entityKey;
                surface = FindSurface(candidate, entityKey.Entity);
                return true;
            }
        }
        contract = null!;
        key = null!;
        surface = null;
        return false;
    }

    /// <summary>
    /// Resolves the cross-domain target named by <paramref name="rootName"/> on
    /// <paramref name="callerEntity"/>: first a direct relationship of that name, otherwise an
    /// action parameter typed as an imported <c>&lt;Entity&gt;Ref</c>.
    /// </summary>
    public static bool TryResolveTarget(
        Domain domain,
        Entity callerEntity,
        Action? callerAction,
        string rootName,
        out CrossDomainAccessTarget target,
        out string? error) {
        var parameterTypes = callerAction is not null && callerAction.Parameters.Count > 0
            ? callerAction.Parameters.ToDictionary(p => p.Name, p => p.Type.TypeName, StringComparer.Ordinal)
            : null;
        var status = ResolveRoot(domain, callerEntity, parameterTypes, rootName, out target!, out error);
        if (status is CrossDomainRootStatus.Resolved)
            return true;
        target = null!;
        return false;
    }

    /// <summary>
    /// Resolves a root name to a cross-domain target using an action-parameter type map, surfacing
    /// why a non-local root failed so callers can keep local diagnostics for non-cross-domain names.
    /// </summary>
    public static CrossDomainRootStatus ResolveRoot(
        Domain domain,
        Entity callerEntity,
        IReadOnlyDictionary<string, string>? parameterTypes,
        string rootName,
        out CrossDomainAccessTarget target,
        out string? error) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(callerEntity);
        ArgumentNullException.ThrowIfNull(rootName);
        target = null!;
        error = null;

        var relationship = callerEntity.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, rootName, StringComparison.Ordinal));
        if (relationship is not null) {
            if (DirectRelationshipFacts.TryResolveTarget(domain, relationship, out var contract, out var key)) {
                var surface = FindSurface(contract, key.Entity);
                if (surface is null) {
                    error = $"Relationship '{relationship.Name}' on entity '{callerEntity.Name}' targets imported entity '{key.Entity}' from contract '{contract.Name}', which exports no direct-call entity surface for '{key.Entity}'.";
                    return CrossDomainRootStatus.UnsupportedImportedTarget;
                }
                target = new CrossDomainAccessTarget(
                    key.Entity,
                    contract,
                    key,
                    surface,
                    CrossDomainAccessSourceKind.Relationship,
                    relationship.Name,
                    RelationshipDerivedKeyName(relationship, key),
                    null,
                    key.KeyFields);
                return CrossDomainRootStatus.Resolved;
            }
            if (FindImportedEntity(domain, relationship.Target.TypeName, out var imported, out var importedKey)) {
                error = importedKey is null
                    ? $"Relationship '{relationship.Name}' on entity '{callerEntity.Name}' targets imported entity '{relationship.Target.TypeName}' from contract '{imported!.Name}', which has no key(...) schema; direct cross-domain access requires a public keyed imported entity."
                    : $"Relationship '{relationship.Name}' on entity '{callerEntity.Name}' targets imported entity '{relationship.Target.TypeName}' from contract '{imported!.Name}', which exports no direct-call entity surface.";
                return CrossDomainRootStatus.UnsupportedImportedTarget;
            }
            return CrossDomainRootStatus.NotCrossDomain;
        }

        if (parameterTypes is not null
            && parameterTypes.TryGetValue(rootName, out var parameterType)
            && TryResolveRefType(domain, parameterType, out var refContract, out var refKey, out var refSurface)) {
            if (refSurface is null) {
                error = $"Parameter '{rootName}' is typed '{parameterType}', the reference type for imported entity '{refKey.Entity}' from contract '{refContract.Name}', which exports no direct-call entity surface.";
                return CrossDomainRootStatus.UnsupportedImportedTarget;
            }
            target = new CrossDomainAccessTarget(
                refKey.Entity,
                refContract,
                refKey,
                refSurface,
                CrossDomainAccessSourceKind.RefParameter,
                null,
                null,
                rootName,
                refKey.KeyFields);
            return CrossDomainRootStatus.Resolved;
        }

        if (parameterTypes is not null && parameterTypes.ContainsKey(rootName))
            return CrossDomainRootStatus.NotCrossDomain;

        error = $"Cross-domain access root '{rootName}' on entity '{callerEntity.Name}' is not a cross-domain relationship or an action parameter of type '<Entity>Ref'. Declare a singular cross-domain relationship to the imported public keyed entity, or accept the target as an <Entity>Ref action parameter.";
        return CrossDomainRootStatus.Missing;
    }

    /// <summary>Resolves a public action on the target's exported entity surface.</summary>
    public static bool TryResolvePublicAction(
        CrossDomainAccessTarget target,
        string actionName,
        out ContractEntityAction action,
        out string? error) {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Surface is null) {
            action = null!;
            error = $"Imported entity '{target.Entity}' from contract '{target.Contract.Name}' exports no direct-call surface; cannot invoke '{actionName}'.";
            return false;
        }
        var found = target.Surface.Actions.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, actionName, StringComparison.Ordinal));
        if (found is null) {
            action = null!;
            error = $"Action '{actionName}' is not a public action of imported entity '{target.Entity}' from contract '{target.Contract.Name}'.";
            return false;
        }
        action = found;
        error = null;
        return true;
    }

    /// <summary>Resolves a readable public field on the target entity surface.</summary>
    public static bool TryResolveField(
        CrossDomainAccessTarget target,
        string fieldName,
        out ContractEntityField field) {
        ArgumentNullException.ThrowIfNull(target);
        var found = target.Surface?.Fields.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, fieldName, StringComparison.Ordinal));
        if (found is null) {
            field = null!;
            return false;
        }
        field = found;
        return true;
    }

    /// <summary>Resolves an entity-level public policy name on the target entity surface.</summary>
    public static bool TryResolvePolicy(
        CrossDomainAccessTarget target,
        string policyName,
        out string policy) {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Surface is not null
            && target.Surface.Policies.Contains(policyName, StringComparer.Ordinal)) {
            policy = policyName;
            return true;
        }
        policy = null!;
        return false;
    }

    /// <summary>
    /// Resolves a single member read against the target surface: a public field wins, otherwise
    /// an entity-level public policy. Fails with a clear message for a missing/internal member.
    /// </summary>
    public static bool TryResolveMemberRead(
        CrossDomainAccessTarget target,
        string memberName,
        out ContractEntityField? field,
        out string? policy,
        out string? error) {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Surface is null) {
            field = null;
            policy = null;
            error = $"Imported entity '{target.Entity}' from contract '{target.Contract.Name}' exports no direct-call surface; cannot read '{memberName}'.";
            return false;
        }
        if (TryResolveField(target, memberName, out var foundField)) {
            field = foundField;
            policy = null;
            error = null;
            return true;
        }
        if (TryResolvePolicy(target, memberName, out var foundPolicy)) {
            field = null;
            policy = foundPolicy;
            error = null;
            return true;
        }
        field = null;
        policy = null;
        error = $"'{memberName}' is not a public field or policy of imported entity '{target.Entity}' from contract '{target.Contract.Name}'.";
        return false;
    }

    private static ContractEntitySurface? FindSurface(ImportedContract contract, string entity) =>
        contract.EntitySurfaces.FirstOrDefault(surface =>
            string.Equals(surface.Entity, entity, StringComparison.Ordinal));

    private static string? RelationshipDerivedKeyName(Relationship relationship, ContractEntityKey key) =>
        key.KeyFields.Count == 1 ? DirectRelationshipFacts.DerivedPropertyName(relationship, key.KeyFields[0]) : null;

    private static bool FindImportedEntity(
        Domain domain,
        string typeName,
        out ImportedContract? contract,
        out ContractEntityKey? key) {
        foreach (var candidate in domain.ImportedContracts) {
            var entityKey = candidate.EntityKeys.FirstOrDefault(candidateKey =>
                string.Equals(candidateKey.Entity, typeName, StringComparison.Ordinal));
            if (entityKey is not null) {
                contract = candidate;
                key = entityKey;
                return true;
            }
            if (candidate.Entities.Contains(typeName, StringComparer.Ordinal)) {
                contract = candidate;
                key = null;
                return true;
            }
        }
        contract = null;
        key = null;
        return false;
    }
}
