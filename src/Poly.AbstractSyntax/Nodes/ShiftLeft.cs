namespace Poly.AbstractSyntax.Nodes;

public sealed record ShiftLeft(Node LeftHandValue, Node RightHandValue) : BinaryOperation(LeftHandValue, RightHandValue) {
    public override string ToString() => $"({LeftHandValue} << {RightHandValue})";

}