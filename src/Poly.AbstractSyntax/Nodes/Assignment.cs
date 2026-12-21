namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// Represents an assignment operation that assigns a value to a destination.
/// </summary>
/// <remarks>
/// The destination must be an assignable expression (variable, parameter, member, etc.).
/// Type information is resolved by semantic analysis passes (INodeAnalyzer implementations).
/// </remarks>
public sealed record Assignment(Node Destination, Node Value) : Expression {
    /// <summary>The reader desugared a compound assignment; the §12.21.4 conversion applies when the right operand converts implicitly or the operator is a shift.</summary>
    public bool IsCompound { get; init; }

    public override IEnumerable<Node> Children => [Value, Destination];

    /// <inheritdoc />
    public override string ToString() => $"{Destination} = {Value}";

}