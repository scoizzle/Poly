using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Ontology;

/// <summary>
/// A named function on a <see cref="Domain"/>: parameters, a return type, and a single expression body.
/// </summary>
public sealed record DomainFunction(
    string Name,
    IReadOnlyList<Property> Parameters,
    DomainTypeReference ReturnType,
    DomainExpression Body
) : DomainMember(Name) {
    /// <summary>Functions take no visibility mark; a non-private value is rejected by analysis (D7).</summary>
    public Visibility Visibility { get; init; } = Visibility.Private;
    public sealed override IEnumerable<Node> Children => [.. Parameters, ReturnType, Body];
}