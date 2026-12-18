namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// Represents an modulo operation between two values.
/// </summary>
/// <remarks>
/// Compiles to <see cref="Expr.Modulo"/> which performs numeric modulo.
/// Corresponds to the <c>%</c> operator in C#.
/// Type information is resolved by semantic analysis middleware.
/// </remarks>
public sealed record Modulo : BinaryOperation {
    public Modulo(Node leftHandValue, Node rightHandValue)
        : base(
            leftHandValue ?? throw new ArgumentNullException(nameof(leftHandValue)),
            rightHandValue ?? throw new ArgumentNullException(nameof(rightHandValue))) {
    }

    /// <inheritdoc />
    public override string ToString() => $"({LeftHandValue} % {RightHandValue})";
}