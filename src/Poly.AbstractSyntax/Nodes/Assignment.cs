namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// Represents an assignment operation that assigns a value to a destination.
/// </summary>
/// <remarks>
/// The destination must be an assignable expression (variable, parameter, member, etc.).
/// Type information is resolved by semantic analysis passes (INodeAnalyzer implementations).
/// </remarks>
public sealed record Assignment(Node Destination, Node Value) : Expression {
    /// <summary>C#'s §12.21.4 compound-assignment conversion, honoured on member destinations only: if the operator result converts implicitly to the member it is a plain write; otherwise, for a predefined operator whose result converts explicitly to the member and whose right operand converts implicitly (constant-aware) or is a shift count, the explicit result conversion applies; otherwise the member compound write is refused. The operator set is Add, Subtract, Multiply, Divide, Modulo, bitwise And/Or/Xor and ShiftLeft (the C# reader does not read <c>&gt;&gt;=</c>). Compound writes to locals, parameters and indexers are not checked here (tracked by #1293).</summary>
    public bool IsCompound { get; init; }

    public override IEnumerable<Node> Children => [Value, Destination];

    /// <inheritdoc />
    public override string ToString() => $"{Destination} = {Value}";

}