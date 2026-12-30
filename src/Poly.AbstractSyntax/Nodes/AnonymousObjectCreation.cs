namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// One named member of an <see cref="AnonymousObjectCreation"/>: <c>Name = Value</c>.
/// </summary>
public sealed record AnonymousObjectMember(string Name, Node Value);

/// <summary>
/// Represents an anonymous object creation expression <c>new { Name = value, ... }</c>.
/// </summary>
/// <param name="Members">The named member assignments, in source order.</param>
public sealed record AnonymousObjectCreation(IReadOnlyList<AnonymousObjectMember> Members) : Expression {
    public override IEnumerable<Node> Children => Members.Select(static member => member.Value);

    public override string ToString() =>
        $"new {{ {string.Join(", ", Members.Select(static member => $"{member.Name} = {member.Value}"))} }}";
}
