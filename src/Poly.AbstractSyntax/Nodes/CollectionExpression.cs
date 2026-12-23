namespace Poly.AbstractSyntax.Nodes;

/// <summary>One element of a <see cref="CollectionExpression"/>: a value, or a spread
/// (<c>.. value</c>) whose sequence elements are read in order.</summary>
/// <param name="Value">The element expression or spread source.</param>
/// <param name="IsSpread">True when the element is written <c>.. value</c>.</param>
public sealed record CollectionElement(Node Value, bool IsSpread = false);

/// <summary>Represents a C# collection expression such as <c>[1, 2]</c> or <c>[.. source, 3]</c>.
/// Its type and element type come from the expected target type; the elements are converted to
/// the target's element type by shared analysis.</summary>
/// <param name="Elements">The value and spread elements in source order.</param>
public sealed record CollectionExpression(IReadOnlyList<CollectionElement> Elements) : Expression {
    public override IEnumerable<Node> Children => Elements.Select(static element => element.Value);

    public override string ToString() =>
        $"[{string.Join(", ", Elements.Select(static element => element.IsSpread ? $".. {element.Value}" : element.Value.ToString()))}]";
}
