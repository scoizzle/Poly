namespace Poly.AbstractSyntax.Nodes;

/// <summary>One arm of a <see cref="SwitchExpression"/>. A null <see cref="Pattern"/> is the
/// discard pattern (<c>_</c>), which matches any value.</summary>
/// <param name="Pattern">The constant pattern expression, or null for a discard.</param>
/// <param name="Value">The result expression.</param>
/// <param name="When">An optional guard expression.</param>
public sealed record SwitchExpressionArm(Node? Pattern, Node Value, Node? When = null) {
    public IEnumerable<Node> Children {
        get {
            if (Pattern is not null)
                yield return Pattern;
            if (When is not null)
                yield return When;
            yield return Value;
        }
    }

    public override string ToString() =>
        $"{(Pattern is null ? "_" : Pattern.ToString())}{(When is null ? "" : $" when {When}")} => {Value}";
}

/// <summary>Represents a switch expression <c>value switch { pattern =&gt; result, ... }</c>.
/// Its type is the expected target type when one is supplied and every arm converts to it, or
/// otherwise the arms' common type.</summary>
/// <param name="Value">The governing expression.</param>
/// <param name="Arms">The arms in source order.</param>
public sealed record SwitchExpression(Node Value, IReadOnlyList<SwitchExpressionArm> Arms) : Expression {
    public override IEnumerable<Node> Children => [Value, .. Arms.SelectMany(static arm => arm.Children)];

    public override string ToString() =>
        $"({Value} switch {{ {string.Join(", ", Arms.Select(static arm => arm.ToString()))} }})";
}
