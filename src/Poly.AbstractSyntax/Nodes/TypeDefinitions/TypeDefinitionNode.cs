namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// AST node representing a type definition with its members.
/// This is a structural representation - semantic meaning (ITypeDefinition)
/// is extracted by analysis passes.
/// </summary>
/// <param name="Name">The simple name of the type.</param>
/// <param name="Namespace">Optional namespace qualification.</param>
/// <param name="Constructors">Constructor definitions for the type.</param>
/// <param name="Properties">Property definitions for the type.</param>
/// <param name="Methods">Method definitions for the type.</param>
/// <param name="Fields">Field definitions for the type.</param>
/// <param name="BaseType">Optional base type reference.</param>
/// <param name="Interfaces">Interface types this type implements.</param>
/// <param name="GenericParameters">Generic type parameters for generic types.</param>
/// <param name="PrimaryConstructorParameters">Optional primary-constructor parameters for positional type declarations.</param>
/// <param name="Form">The form the declaration is written in.</param>
/// <param name="Semantics">The intended mutability and equality semantics for the type.</param>
public sealed record TypeDefinitionNode(
    string Name,
    string? Namespace = null,
    IReadOnlyList<ConstructorDefinitionNode>? Constructors = null,
    IReadOnlyList<PropertyDefinitionNode>? Properties = null,
    IReadOnlyList<MethodDefinitionNode>? Methods = null,
    IReadOnlyList<FieldDefinitionNode>? Fields = null,
    Node? BaseType = null,
    IReadOnlyList<Node>? Interfaces = null,
    IReadOnlyList<Parameter>? GenericParameters = null,
    IReadOnlyList<Parameter>? PrimaryConstructorParameters = null,
    TypeDeclarationForm Form = TypeDeclarationForm.Class,
    AccessModifier AccessModifier = AccessModifier.Public,
    TypeDefinitionSemantics? Semantics = null
) : Node {

    /// <summary>
    /// Gets the fully qualified name combining Namespace and Name.
    /// </summary>
    public string FullName => Namespace != null ? $"{Namespace}.{Name}" : Name;

    /// <summary>
    /// Attributes applied to this type (e.g. <c>[Serializable]</c>, <c>[Key]</c>).
    /// </summary>
    public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];

    /// <summary>True when the declaration carries <c>sealed</c>.</summary>
    public bool IsSealed { get; init; }

    /// <summary>True when a <see cref="TypeDeclarationForm.Record"/> is a <c>readonly record struct</c>.</summary>
    public bool IsRecordStruct { get; init; }

    /// <summary>True when the declaration carries <c>static</c> (a static class: no instances, no derivation).</summary>
    public bool IsStatic { get; init; }

    /// <summary>Types declared nested inside this type declaration (e.g. a private snapshot record).</summary>
    public IReadOnlyList<TypeDefinitionNode>? NestedTypes { get; init; }

    /// <summary>Extension blocks declared inside this type (only valid in a top-level non-generic static class).</summary>
    public IReadOnlyList<ExtensionBlockNode>? Extensions { get; init; }

    /// <summary>The members in source declaration order, when the reader recorded it (interleaves fields and properties).</summary>
    public IReadOnlyList<Node>? DeclarationOrder { get; init; }

    /// <summary>True when the writer separates body members with a blank line (readable hand-written style).</summary>
    public bool BlankLineBetweenMembers { get; init; }

    public TypeDefinitionSemantics EffectiveSemantics => Semantics ?? TypeDefinitionSemantics.MutableReference;

    /// <summary>
    /// Gets all member definition nodes.
    /// </summary>
    public IEnumerable<Node> Members => [.. Constructors ?? [], .. Properties ?? [], .. Methods ?? [], .. Fields ?? []];

    public override IEnumerable<Node> Children {
        get {
            if (BaseType is not null)
                yield return BaseType;
            foreach (var a in Attributes) yield return a;
            if (GenericParameters != null)
                foreach (var g in GenericParameters) yield return g;
            if (Interfaces != null)
                foreach (var i in Interfaces) yield return i;
            if (PrimaryConstructorParameters != null)
                foreach (var p in PrimaryConstructorParameters) yield return p;
            if (Fields != null)
                foreach (var f in Fields) yield return f;
            if (Constructors != null)
                foreach (var constructor in Constructors) yield return constructor;
            if (Properties != null)
                foreach (var p in Properties) yield return p;
            if (Methods != null)
                foreach (var m in Methods) yield return m;
            if (Extensions != null)
                foreach (var extension in Extensions) yield return extension;
        }
    }

    public override string ToString() => FullName;
}