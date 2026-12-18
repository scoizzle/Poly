namespace Poly.AbstractSyntax.Nodes;

public sealed record BitwiseAnd(Node LeftHandValue, Node RightHandValue) : BinaryOperation(LeftHandValue, RightHandValue) {
    public override string ToString() => $"({LeftHandValue} & {RightHandValue})";

}