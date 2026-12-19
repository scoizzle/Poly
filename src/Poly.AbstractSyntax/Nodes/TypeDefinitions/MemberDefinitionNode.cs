namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// Base AST node for type member definitions (properties, methods, fields).
/// </summary>
/// <param name="Name">The name of the member.</param>
/// <param name="MemberType">The type of the member (property type, return type, field type).</param>
/// <param name="IsStatic">Whether this is a static member.</param>
/// <param name="AccessModifier">The access modifier for this member.</param>
public closed record MemberDefinitionNode(
    string Name,
    Node MemberType,
    bool IsStatic = false,
    AccessModifier AccessModifier = AccessModifier.Public
) : Node {

    /// <summary>True when the member carries <c>sealed</c> (an interface member's default body that always runs).</summary>
    public bool IsSealed { get; init; }

    public override IEnumerable<Node> Children => [MemberType];

    public override string ToString() => $"{MemberType} {Name}";
}