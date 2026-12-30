using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Ontology;

/// <summary>
/// A resolution problem recorded on an authored <see cref="DomainTypeReference"/> during
/// normalization. Analysis reports it once; it is not a thrown error.
/// </summary>
public sealed record TypeResolutionIssue(string Code, string Message);

/// <summary>
/// A reference to a domain type by name (used before full resolution by analyzers).
/// A reference may also carry the authored form: a named constrained type use
/// (<see cref="NamedType"/>) or a property reference (<see cref="ReferenceOwner"/>.<see cref="ReferenceMember"/>).
/// After normalization <see cref="TypeName"/> is always the canonical base scalar/enum type name;
/// the authored names remain for printing and provenance, and <see cref="Issue"/> records a
/// resolution diagnostic that analysis reports at the owning node.
/// </summary>
public sealed record DomainTypeReference(string TypeName) : DomainObject {
    /// <summary>The authored named constrained type name, when used as one.</summary>
    public string? NamedType { get; init; }

    /// <summary>The authored owner entity of a property reference (<c>Owner.Property</c>).</summary>
    public string? ReferenceOwner { get; init; }

    /// <summary>The authored member of a property reference (<c>Owner.Property</c>).</summary>
    public string? ReferenceMember { get; init; }

    /// <summary>A resolution diagnostic recorded during normalization, reported by analysis.</summary>
    public TypeResolutionIssue? Issue { get; init; }

    /// <summary>True when this reference was authored as a property reference.</summary>
    public bool IsPropertyReference => ReferenceOwner is not null;
}

/// <summary>
/// Base type for all named types in the domain model (Entity, ValueType, PrimitiveType, EnumType, NamedConstrainedType).
/// </summary>
public abstract record DomainType(
    string Name,
    IReadOnlyList<Property> Properties,
    IReadOnlyList<Constraint> Constraints
) : DomainMember(Name) {
    /// <summary>Type-level facets (table, schema, …).</summary>
    public IReadOnlyList<Facet> Facets { get; init; } = [];

    public override IEnumerable<Node> Children => [.. Properties, .. Constraints, .. Facets];
}

/// <summary>
/// A named constrained scalar type (<c>ProjectName: Text length(1, 256)</c>).
/// It is a nominal declaration over a base scalar/enum type (or another named type or
/// property reference) with value facets (length, range, pattern, equals). Its
/// <see cref="Constraints"/> are the declared local constraints; uses on properties and
/// parameters store the effective constraints after normalization.
/// </summary>
public sealed record NamedConstrainedType(
    string Name,
    DomainTypeReference BaseType,
    IReadOnlyList<Constraint> Constraints,
    Visibility Visibility = Visibility.Internal
) : DomainType(Name, [], Constraints) {
    public override IEnumerable<Node> Children => [BaseType, .. base.Children];
}
