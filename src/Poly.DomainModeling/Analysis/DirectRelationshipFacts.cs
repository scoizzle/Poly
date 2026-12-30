using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Contract;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// One derived key property published for a cross-domain direct relationship: the synthesized
/// required scalar property stored for the relationship, together with the producer contract,
/// keyed entity and key field it mirrors.
/// </summary>
internal sealed record DerivedRelationshipKey(
    Relationship Relationship,
    Property Property,
    ImportedContract Contract,
    ContractEntityKey Key,
    ContractKeyField KeyField);

/// <summary>
/// Shared analysis metadata for one entity's cross-domain direct relationships: each valid
/// relationship maps to the key property Poly derives for it. An invalid, owned, collection or
/// colliding relationship publishes no entry. Always published on every entity (possibly empty).
/// </summary>
public sealed record DirectRelationshipMetadata : IAnalysisMetadata {
    internal DirectRelationshipMetadata(IReadOnlyList<DerivedRelationshipKey> derived) => Derived = derived;

    internal IReadOnlyList<DerivedRelationshipKey> Derived { get; init; }

    internal DerivedRelationshipKey? Find(Relationship relationship) {
        foreach (var entry in Derived) {
            if (ReferenceEquals(entry.Relationship, relationship))
                return entry;
        }
        foreach (var entry in Derived) {
            if (string.Equals(entry.Relationship.Name, relationship.Name, StringComparison.Ordinal))
                return entry;
        }
        return null;
    }
}

/// <summary>
/// The one rule for a cross-domain direct relationship: a local entity declares a singular,
/// non-owned navigation to an imported public keyed producer entity with one Text/String key
/// field, and Poly derives the stored required scalar key property named
/// <c>&lt;relationshipName&gt;&lt;KeyFieldName&gt;</c> (for example <c>draft: DecompositionRun optional</c>
/// derives <c>draftId: Text</c> for key <c>Id</c>). Ordinary storage and lowering ignore the
/// navigation; the derived scalar is the stored column. Compilation metadata only: the derived
/// property is never added to <see cref="Entity.Properties"/>.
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
    /// The entity's effective properties in declaration order: authored properties plus each
    /// cross-domain direct relationship's derived key property inserted at the relationship's
    /// member position. A relationship with no valid derived key contributes nothing.
    /// </summary>
    public static IReadOnlyList<Property> GetProperties(
        Domain domain,
        Entity entity,
        INodeMetadataProvider? analysis = null) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(entity);
        var metadata = MetadataFor(domain, entity, analysis);
        var properties = new List<Property>();
        foreach (var member in EntityDeclarationOrder.Members(entity)) {
            switch (member.Node) {
                case Property property:
                    properties.Add(property);
                    break;
                case Relationship relationship:
                    if (metadata is not null) {
                        if (metadata.Find(relationship) is { } entry)
                            properties.Add(entry.Property);
                    }
                    else if (TryDerive(domain, entity, relationship, out var derived)) {
                        properties.Add(derived.Property);
                    }
                    break;
            }
        }
        return properties;
    }

    /// <summary>
    /// Resolves the derived key property for a direct relationship. False for a non-direct,
    /// invalid, owned, collection or colliding relationship.
    /// </summary>
    public static bool TryGetDerivedProperty(
        Domain domain,
        Relationship relationship,
        INodeMetadataProvider? analysis,
        out Property property) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(relationship);
        if (TryResolveDerivedKey(domain, relationship, analysis, out var key)) {
            property = key.Property;
            return true;
        }
        property = null!;
        return false;
    }

    /// <summary>Effective property lookup by exact ordinal name.</summary>
    public static bool TryGetProperty(
        Domain domain,
        Entity entity,
        string name,
        INodeMetadataProvider? analysis,
        out Property property) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(name);
        foreach (var candidate in GetProperties(domain, entity, analysis)) {
            if (string.Equals(candidate.Name, name, StringComparison.Ordinal)) {
                property = candidate;
                return true;
            }
        }
        property = null!;
        return false;
    }

    internal static bool TryResolveDerivedKey(
        Domain domain,
        Relationship relationship,
        INodeMetadataProvider? analysis,
        out DerivedRelationshipKey key) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(relationship);
        var source = FindSourceEntity(domain, relationship);
        if (source is not null) {
            if (MetadataFor(domain, source, analysis) is { } metadata) {
                var entry = metadata.Find(relationship);
                if (entry is not null) {
                    key = entry;
                    return true;
                }
                key = null!;
                return false;
            }
            if (TryDerive(domain, source, relationship, out key))
                return true;
        }
        key = null!;
        return false;
    }

    internal static string DerivedPropertyName(Relationship relationship, ContractKeyField keyField) =>
        relationship.Name + keyField.Name;

    /// <summary>
    /// Builds the stored scalar property for one direct relationship, mirroring the producer key
    /// field's type and bounded Text/String length onto the derived property. A required
    /// relationship derives a required key; an optional relationship derives a nullable optional key.
    /// </summary>
    internal static Property DerivedProperty(Relationship relationship, ContractKeyField keyField) {
        var constraints = new List<Constraint>();
        if (keyField.MaxLength is { } max)
            constraints.Add(new LengthConstraint(keyField.MinLength ?? 0, max));
        if (relationship.IsOptional)
            constraints.Add(new OptionalConstraint());
        return new Property(
            DerivedPropertyName(relationship, keyField),
            new DomainTypeReference(keyField.TypeName),
            constraints) {
            Location = relationship.Location,
        };
    }

    internal static bool IsSupportedKeyType(string typeName) =>
        string.Equals(typeName, "Text", StringComparison.Ordinal)
        || string.Equals(typeName, "String", StringComparison.Ordinal);

    /// <summary>
    /// Validates a cross-domain navigation's shape and key schema. True with the contract, key
    /// entity and unique Text/String key field when it can derive a key property; false with a
    /// clear message otherwise. Does not check for a colliding declared property.
    /// </summary>
    internal static bool TryValidateShape(
        Domain domain,
        Relationship relationship,
        out ImportedContract contract,
        out ContractEntityKey key,
        out ContractKeyField keyField,
        out string? error) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(relationship);
        keyField = null!;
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
        if (FindSourceEntity(domain, relationship) is null) {
            error = $"Direct relationship '{relationship.Name}' has an unknown source entity '{relationship.Source.TypeName}'.";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Explains why a direct relationship did not derive a key property: shared shape errors,
    /// or a collision with an authored property carrying the derived name.
    /// </summary>
    internal static string ExplainMissingDerivedKey(Domain domain, Relationship relationship) {
        if (!TryValidateShape(domain, relationship, out var contract, out var key, out var keyField, out var error))
            return error!;
        var source = FindSourceEntity(domain, relationship)!;
        var derivedName = DerivedPropertyName(relationship, keyField);
        if (source.Properties.Any(candidate => string.Equals(candidate.Name, derivedName, StringComparison.Ordinal))) {
            return $"Direct relationship '{relationship.Name}' on entity '{source.Name}' derives key property '{derivedName}' from producer key '{key.Entity}.{keyField.Name}', but entity '{source.Name}' already declares a property named '{derivedName}'. Remove the explicit property; the relationship derives the key.";
        }
        return $"Direct relationship '{relationship.Name}' on entity '{source.Name}' cannot derive a key property for producer entity '{key.Entity}' from contract '{contract.Name}'.";
    }

    private static DirectRelationshipMetadata? MetadataFor(
        Domain domain, Entity entity, INodeMetadataProvider? analysis) {
        if (analysis is null)
            return null;
        var metadata = analysis.GetMetadata<DirectRelationshipMetadata>(entity);
        if (metadata is not null)
            return metadata;
        // A provider may hold metadata by an equal entity node from another snapshot.
        foreach (var candidate in domain.Types.OfType<Entity>()) {
            if (!ReferenceEquals(candidate, entity)
                && string.Equals(candidate.Name, entity.Name, StringComparison.Ordinal)
                && analysis.GetMetadata<DirectRelationshipMetadata>(candidate) is { } byName)
                return byName;
        }
        return null;
    }

    private static bool TryDerive(
        Domain domain,
        Entity entity,
        Relationship relationship,
        out DerivedRelationshipKey key) {
        key = null!;
        if (!TryResolveTarget(domain, relationship, out var contract, out var entityKey))
            return false;
        if (relationship.SourceOwnsTarget
            || relationship.Cardinality is not (RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne))
            return false;
        if (entityKey.KeyFields.Count != 1)
            return false;
        var keyField = entityKey.KeyFields[0];
        if (!IsSupportedKeyType(keyField.TypeName))
            return false;
        if (!string.Equals(entity.Name, relationship.Source.TypeName, StringComparison.Ordinal))
            return false;
        var derivedName = DerivedPropertyName(relationship, keyField);
        if (entity.Properties.Any(candidate => string.Equals(candidate.Name, derivedName, StringComparison.Ordinal)))
            return false;
        var property = DerivedProperty(relationship, keyField);
        key = new DerivedRelationshipKey(relationship, property, contract, entityKey, keyField);
        return true;
    }

    private static Entity? FindSourceEntity(Domain domain, Relationship relationship) =>
        domain.Types.OfType<Entity>().FirstOrDefault(entity =>
            string.Equals(entity.Name, relationship.Source.TypeName, StringComparison.Ordinal));
}
