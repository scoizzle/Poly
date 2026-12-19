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

    /// <summary>True when the parameter is declared <c>params</c> (trailing arguments pack into its array).</summary>
    public bool IsParams { get; init; }

    /// <summary>The modifier read from source. The supported spellings <c>out</c> and <c>params</c>
    /// are also carried by <see cref="IsOut"/> and <see cref="IsParams"/>; this field carries the
    /// refused spellings so the reader and VM can fail closed.</summary>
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
            sb.Append(Modifier == ParameterModifier.RefReadonly ? "ref readonly " : Modifier.ToString().ToLowerInvariant() + " ");
        else if (IsOut) sb.Append("out ");
        else if (IsParams) sb.Append("params ");
        sb.Append(TypeReference != null ? $"{TypeReference} " : "");
        sb.Append(Name);
        if (DefaultValue != null) {
            sb.Append($" = {DefaultValue}");
        }
        return sb.ToString();
    }

}