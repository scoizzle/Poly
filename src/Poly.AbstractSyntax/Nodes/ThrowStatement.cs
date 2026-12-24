namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// Represents a throw statement that raises an exception.
/// </summary>
/// <remarks>
/// Immediately terminates normal execution and transfers control to exception handling.
/// The exception expression provides the error information to propagate to callers or exception handlers.
/// </remarks>
public sealed record ThrowStatement(Node Exception) : Statement {
    /// <summary>True for a bare <c>throw;</c> (a rethrow of the active catch's exception), false for a throw of an expression.</summary>
    public bool IsRethrow { get; init; }

    /// <summary>The thrown expression before any lowering conversion wrapper, when the front end states it separately.</summary>
    public Node? Operand { get; init; }

    public override IEnumerable<Node> Children => [Exception];

    /// <inheritdoc />
    public override string ToString() => IsRethrow ? "throw;" : $"throw {Exception};";

}