namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// The shape every two-operand expression shares: a left and a right operand, in that child
/// order. It carries structure only. What an operator means (short-circuiting, overflow,
/// which operator is chosen) stays with each concrete kind, so a consumer reads operands
/// through this type but decides meaning per kind.
/// </summary>
public closed record BinaryOperation(Node LeftHandValue, Node RightHandValue) : Expression {
    /// <inheritdoc />
    public override IEnumerable<Node> Children => [LeftHandValue, RightHandValue];
}