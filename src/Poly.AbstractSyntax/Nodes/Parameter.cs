namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// Represents a parameter in an interpretation tree that will become a lambda parameter.
/// </summary>
/// <remarks>
/// Parameters are structural syntax nodes representing formal arguments to operations or functions.
/// Type information and semantic resolution are determined by analysis passes specific to each interpretation context.
/// </remarks>
public sealed record Parameter(string Name, Node? TypeReference = null, Node? DefaultValue = null) : Expression {
    /// <summary>The modifier the parameter is declared with: <c>none</c>, <c>out</c> or <c>params</c>.</summary>
    public ParameterModifier Modifier { get; init; } = ParameterModifier.None;

    /// <summary>Attributes applied to this parameter.</summary>
    public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];

    public override IEnumerable<Node> Children {
        get {
            foreach (var attribute in Attributes)
                yield return attribute;
            foreach (var child in Present(TypeReference, DefaultValue))
                yield return child;
        }
    }

    /// <inheritdoc />
    public override string ToString() {
        StringBuilder sb = new();
        foreach (var attribute in Attributes)
            sb.Append(attribute).Append(' ');
        if (Modifier != ParameterModifier.None)
            sb.Append(Modifier.ToString().ToLowerInvariant() + " ");
        sb.Append(TypeReference != null ? $"{TypeReference} " : "");
        sb.Append(Name);
        if (DefaultValue != null) {
            sb.Append($" = {DefaultValue}");
        }
        return sb.ToString();
    }

}