namespace Poly.AbstractSyntax.Nodes;

public sealed record ShiftRight(Node LeftHandValue, Node RightHandValue) : BinaryOperation(LeftHandValue, RightHandValue) {
    public override string ToString() => $"({LeftHandValue} >> {RightHandValue})";

}