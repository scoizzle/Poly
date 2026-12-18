namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// Represents a do-while loop statement that repeats a body until a condition becomes false.
/// </summary>
/// <remarks>
/// The body is executed at least once, then repeatedly as long as the condition evaluates to true.
/// Loop statements are executed for side effects rather than producing values.
/// </remarks>
public sealed record DoWhileLoop(Node Body, Node Condition, string? Label = null) : Statement, ILoop {
    public override IEnumerable<Node> Children => [Body, Condition];

    IReadOnlyList<Node> ILoop.Preamble => [];
    Node? ILoop.Precondition => null;
    Node? ILoop.Postcondition => Condition;
    Node? ILoop.BodySuffix => null;

    /// <inheritdoc />
    public override string ToString() => $"do {{ {Body} }} while ({Condition})";

}