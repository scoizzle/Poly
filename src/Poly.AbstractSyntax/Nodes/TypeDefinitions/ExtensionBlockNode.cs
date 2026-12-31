namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// AST node representing a C# <c>extension</c> block inside a top-level non-generic static class.
/// The receiver type is the extended type; <see cref="ReceiverName"/> names the receiver parameter
/// for instance members and is null for a static-only block. Members are methods (including operators
/// and conversions) and properties (including indexers).
/// </summary>
/// <param name="ReceiverType">The extended receiver type.</param>
/// <param name="ReceiverName">The receiver parameter name, or null for a static-only block.</param>
/// <param name="GenericParameters">Optional type parameters on the extension block.</param>
/// <param name="Methods">Method and operator members declared by the block.</param>
/// <param name="Properties">Property and indexer members declared by the block.</param>
public sealed record ExtensionBlockNode(
    Node ReceiverType,
    string? ReceiverName = null,
    IReadOnlyList<Parameter>? GenericParameters = null,
    IReadOnlyList<MethodDefinitionNode>? Methods = null,
    IReadOnlyList<PropertyDefinitionNode>? Properties = null
) : Node {

    /// <summary>Attributes applied to the extension block.</summary>
    public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];

    /// <summary>The members in source declaration order, when the reader recorded it.</summary>
    public IReadOnlyList<Node>? DeclarationOrder { get; init; }

    /// <summary>True when the writer separates body members with a blank line.</summary>
    public bool BlankLineBetweenMembers { get; init; }

    public override IEnumerable<Node> Children {
        get {
            yield return ReceiverType;
            foreach (var attribute in Attributes)
                yield return attribute;
            if (GenericParameters is not null)
                foreach (var parameter in GenericParameters)
                    yield return parameter;
            if (DeclarationOrder is { Count: > 0 } order) {
                foreach (var member in order)
                    yield return member;
            }
            else {
                foreach (var method in Methods ?? [])
                    yield return method;
                foreach (var property in Properties ?? [])
                    yield return property;
            }
        }
    }

    public override string ToString() =>
        $"extension{(GenericParameters is { Count: > 0 } ? "<...>" : "")}({ReceiverType}{(ReceiverName is null ? "" : " " + ReceiverName)})";
}
