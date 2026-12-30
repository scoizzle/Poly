using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Ontology;

/// <summary>
/// A named piece of data belonging to a <see cref="DomainType"/> (Entity, ValueType, etc.).
/// </summary>
public sealed record Property(
    string Name,
    DomainTypeReference Type,
    IReadOnlyList<Constraint> Constraints
) : DomainMember(Name) {
    /// <summary>Property-level facets (column, json, pii, …).</summary>
    public IReadOnlyList<Facet> Facets { get; init; } = [];

    /// <summary>
    /// The authored local constraints for a property whose type is a named constrained type
    /// or a property reference. When non-null, <see cref="Constraints"/> holds the effective
    /// constraints (inherited value facets intersected with these local constraints).
    /// </summary>
    public IReadOnlyList<Constraint>? DeclaredConstraints { get; init; }

    public sealed override IEnumerable<Node> Children => [.. Constraints, .. Facets];
}
