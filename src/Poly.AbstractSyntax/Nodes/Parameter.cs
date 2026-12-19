namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// Represents a parameter in an interpretation tree that will become a lambda parameter.
/// </summary>
/// <remarks>
/// Parameters are structural syntax nodes representing formal arguments to operations or functions.
/// Type information and semantic resolution are determined by analysis passes specific to each interpretation context.
/// </remarks>
public sealed record Parameter(string Name, Node? TypeReference = null, Node? DefaultValue = null) : Expression {
    /// <summary>True when the parameter is declared <c>out</c> (the caller's variable receives the value).</summary>
    public bool IsOut { get; init; }

    public override IEnumerable<Node> Children => Present(TypeReference, DefaultValue);

    /// <inheritdoc />
    public override string ToString() {
        StringBuilder sb = new();
        if (IsOut) sb.Append("out ");
        sb.Append(TypeReference != null ? $"{TypeReference} " : "");
        sb.Append(Name);
        if (DefaultValue != null) {
            sb.Append($" = {DefaultValue}");
        }
        return sb.ToString();
    }

}