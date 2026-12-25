namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// Represents <c>operand is pattern</c> for a general pattern (constant, relational, logical,
/// type/declaration, discard, property or list pattern). Yields Boolean.
/// </summary>
public sealed record IsPattern : Expression {
    public IsPattern(Node operand, Pattern pattern) {
        Operand = operand ?? throw new ArgumentNullException(nameof(operand));
        Pattern = pattern ?? throw new ArgumentNullException(nameof(pattern));
    }

    public Node Operand { get; }
    public Pattern Pattern { get; }
    public override IEnumerable<Node> Children => [Operand, Pattern];
    public override string ToString() => $"({Operand} is {Pattern})";
}
