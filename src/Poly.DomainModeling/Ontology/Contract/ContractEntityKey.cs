using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Ontology.Contract;

/// <summary>One key property on a producer entity's exported read-only reference surface.</summary>
public sealed record ContractKeyField(string Name, string TypeName) {
    /// <summary>The producer key field's minimum length when it declares a bounded <c>length(...)</c>.</summary>
    public int? MinLength { get; init; }

    /// <summary>The producer key field's maximum length when it declares a bounded <c>length(...)</c>.</summary>
    public int? MaxLength { get; init; }
}

/// <summary>
/// The key-based identity of one public producer entity on an <see cref="ImportedContract"/>.
/// It is read-only surface: key names and types only — never properties, stages, state, or a
/// mutable handle. The consumer may name <see cref="ReferenceTypeName"/> in a payload or action
/// parameter, or store the underlying key scalar, but never a sibling entity.
/// </summary>
public sealed record ContractEntityKey(string Entity, IReadOnlyList<ContractKeyField> KeyFields) {
    /// <summary>The consumer-visible reference type name for this imported entity (<c>DocumentRef</c>).</summary>
    public string ReferenceTypeName => Entity + "Ref";

    /// <summary>The key schema as a payload-only value record for the consumer's type catalog and lowered module.</summary>
    public ValueType ToReferenceValueType() {
        if (KeyFields.Count == 0)
            throw new InvalidOperationException(
                $"Contract entity '{Entity}' has no key schema and cannot produce a reference type.");
        return new ValueType(
        ReferenceTypeName,
            [.. KeyFields.Select(field => new Property(field.Name, new DomainTypeReference(field.TypeName), []))],
            []) {
            Visibility = Visibility.Public,
        };
    }
}
