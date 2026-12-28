using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// The one rule for a cross-domain direct relationship: a local entity declares a singular,
/// non-owned navigation to an imported public keyed producer entity and stores the producer key
/// in an explicit companion scalar property named <c>&lt;relationshipName&gt;&lt;KeyFieldName&gt;</c>
/// (for example <c>draft: DecompositionRun optional</c> with <c>draftId: Text</c> for key <c>Id</c>).
/// Ordinary storage and lowering ignore the navigation; the companion scalar is the stored column.
/// </summary>
public static class DirectRelationshipFacts {
    /// <summary>True when <paramref name="relationship"/> targets an imported public keyed entity.</summary>
    public static bool IsCrossDomain(Domain domain, Relationship relationship) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(relationship);
        return TryResolveTarget(domain, relationship, out _, out _);
    }

    /// <summary>
    /// Resolves the imported contract and keyed entity a cross-domain navigation targets. False
    /// when the target is not an imported public entity with a <c>key(...)</c> schema.
    /// </summary>
    public static bool TryResolveTarget(
        Domain domain,
        Relationship relationship,
        out ImportedContract contract,
        out ContractEntityKey key) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(relationship);
        foreach (var candidate in domain.ImportedContracts) {
            var entityKey = candidate.EntityKeys.FirstOrDefault(key =>
                string.Equals(key.Entity, relationship.Target.TypeName, StringComparison.Ordinal));
            if (entityKey is not null) {
                contract = candidate;
                key = entityKey;
                return true;
            }
        }
        contract = null!;
        key = null!;
        return false;
    }

    /// <summary>
    /// Resolves the explicit companion scalar property storing the producer key for a direct
    /// relationship (<c>&lt;relationshipName&gt;&lt;KeyFieldName&gt;</c> in exact spelling).
    /// </summary>
    public static bool TryResolveCompanionProperty(
        Domain domain,
        Relationship relationship,
        out Property property,
        out ContractKeyField keyField) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(relationship);
        property = null!;
        keyField = null!;
        if (!TryResolveTarget(domain, relationship, out _, out var key) || key.KeyFields.Count != 1)
            return false;
        keyField = key.KeyFields[0];
        var source = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
            string.Equals(entity.Name, relationship.Source.TypeName, StringComparison.Ordinal));
        if (source is null)
            return false;
        var name = CompanionPropertyName(relationship, keyField);
        property = source.Properties.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, name, StringComparison.Ordinal))!;
        return property is not null;
    }

    internal static string CompanionPropertyName(Relationship relationship, ContractKeyField keyField) =>
        relationship.Name + keyField.Name;

    internal static bool IsSupportedKeyType(string typeName) =>
        string.Equals(typeName, "Text", StringComparison.Ordinal)
        || string.Equals(typeName, "String", StringComparison.Ordinal);

    internal static bool KeyTypesMatch(string left, string right) =>
        NormalizeKeyType(left) == NormalizeKeyType(right);

    private static string NormalizeKeyType(string typeName) =>
        string.Equals(typeName, "String", StringComparison.Ordinal) ? "Text" : typeName;

    internal static bool IsScalarProperty(Domain domain, Entity entity, Property property) {
        if (entity.Navigations.Any(navigation =>
                string.Equals(navigation.Name, property.Name, StringComparison.Ordinal)))
            return false;
        if (domain.Types.OfType<ValueType>().Any(valueType =>
                string.Equals(valueType.Name, property.Type.TypeName, StringComparison.Ordinal)))
            return false;
        if (domain.Types.OfType<Entity>().Any(candidate =>
                string.Equals(candidate.Name, property.Type.TypeName, StringComparison.Ordinal)))
            return false;
        return true;
    }

    /// <summary>
    /// Validates a cross-domain navigation as a direct relationship and resolves its companion
    /// scalar. Returns false with a clear message when the shape, key schema, or companion
    /// property fails closed.
    /// </summary>
    internal static bool TryValidate(
        Domain domain,
        Relationship relationship,
        out ImportedContract contract,
        out ContractEntityKey key,
        out ContractKeyField keyField,
        out Property companion,
        out string? error) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(relationship);
        keyField = null!;
        companion = null!;
        error = null;
        if (!TryResolveTarget(domain, relationship, out contract, out key)) {
            error = $"Relationship '{relationship.Name}' does not target an imported public keyed entity.";
            return false;
        }
        if (relationship.SourceOwnsTarget) {
            error = $"Direct relationship '{relationship.Name}' on entity '{relationship.Source.TypeName}' targets imported entity '{key.Entity}' from contract '{contract.Name}' and cannot be owned; a cross-domain entity is a read-only reference.";
            return false;
        }
        if (relationship.Cardinality is not (RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne)) {
            error = $"Direct relationship '{relationship.Name}' on entity '{relationship.Source.TypeName}' targets imported entity '{key.Entity}' from contract '{contract.Name}' and must be singular (one or many-to-one), not a collection.";
            return false;
        }
        if (key.KeyFields.Count != 1) {
            error = $"Direct relationship '{relationship.Name}' targets imported entity '{key.Entity}' from contract '{contract.Name}' whose key(...) has {key.KeyFields.Count} fields; a direct relationship requires exactly one key field.";
            return false;
        }
        keyField = key.KeyFields[0];
        if (!IsSupportedKeyType(keyField.TypeName)) {
            error = $"Direct relationship '{relationship.Name}' targets imported entity '{key.Entity}' from contract '{contract.Name}' with key field '{keyField.Name}' of type '{keyField.TypeName}'; only Text/String keys are supported.";
            return false;
        }
        var source = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
            string.Equals(entity.Name, relationship.Source.TypeName, StringComparison.Ordinal));
        if (source is null) {
            error = $"Direct relationship '{relationship.Name}' has an unknown source entity '{relationship.Source.TypeName}'.";
            return false;
        }
        var companionName = CompanionPropertyName(relationship, keyField);
        var property = source.Properties.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, companionName, StringComparison.Ordinal));
        if (property is null) {
            error = $"Direct relationship '{relationship.Name}' on entity '{source.Name}' requires companion scalar property '{companionName}' storing producer key '{keyField.Name}' of '{key.Entity}'.";
            return false;
        }
        if (!IsScalarProperty(domain, source, property)) {
            error = $"Direct relationship '{relationship.Name}' on entity '{source.Name}' requires companion property '{companionName}' to be a scalar property, not a navigation, value type, or entity.";
            return false;
        }
        if (!KeyTypesMatch(property.Type.TypeName, keyField.TypeName)) {
            error = $"Direct relationship '{relationship.Name}' on entity '{source.Name}' requires companion property '{companionName}' to have type '{keyField.TypeName}' matching producer key '{key.Entity}.{keyField.Name}', but it is '{property.Type.TypeName}'.";
            return false;
        }
        companion = property;
        return true;
    }
}
