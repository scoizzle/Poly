namespace Poly.AbstractSyntax.Nodes;

public sealed record BitwiseOr(Node LeftHandValue, Node RightHandValue) : BinaryOperation(LeftHandValue, RightHandValue) {
    public override string ToString() => $"({LeftHandValue} | {RightHandValue})";

}