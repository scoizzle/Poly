namespace Poly.AbstractSyntax.Nodes;

/// <summary>Represents a target-typed <c>new(...)</c> expression. The created type is supplied by
/// the expected type of the consumer slot; semantic analysis resolves it there and binds the
/// constructor.</summary>
/// <param name="Arguments">The constructor arguments.</param>
public sealed record TargetTypedNew(params Node[] Arguments) : Expression {
    public override IEnumerable<Node> Children => Arguments;

    public override string ToString() => $"new({string.Join(", ", Arguments)})";
}
