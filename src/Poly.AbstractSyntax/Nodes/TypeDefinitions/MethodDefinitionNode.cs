namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// AST node representing a method definition on a type.
/// </summary>
/// <param name="Name">The method name.</param>
/// <param name="ReturnType">The return type of the method.</param>
/// <param name="Parameters">The method parameters.</param>
/// <param name="Body">Optional method body as an AST node.</param>
/// <param name="IsStatic">Whether this is a static method.</param>
/// <param name="GenericParameters">Generic type parameters for generic methods.</param>
public sealed record MethodDefinitionNode(
    string Name,
    Node ReturnType,
    IReadOnlyList<Parameter>? Parameters = null,
    Node? Body = null,
    bool IsStatic = false,
    bool IsAsync = false,
    bool IsOverride = false,
    IReadOnlyList<Parameter>? GenericParameters = null,
    AccessModifier AccessModifier = AccessModifier.Public
) : MemberDefinitionNode(Name, ReturnType, IsStatic, AccessModifier) {

    /// <summary>
    /// Attributes applied to this method.
    /// </summary>
    public IReadOnlyList<AttributeNode> Attributes { get; init; } = [];

    /// <summary>When set, the method is an explicit interface implementation written <c>Interface.Name</c> with no access modifier.</summary>
    public string? ExplicitInterface { get; init; }

    /// <summary>
    /// The operator this static method defines on its declaring type, or null for an ordinary method. The name does
    /// not make a method an operator: a reader sets this from its language's own operator form.
    /// </summary>
    public Poly.Introspection.OperatorKind? Operator { get; init; }

    /// <summary>
    /// The conversion this static method defines on its declaring type, or null for an ordinary method. The name does
    /// not make a method a conversion: a reader sets this from its language's own conversion form.
    /// </summary>
    public Poly.Introspection.ConversionOperatorKind? Conversion { get; init; }

    public override IEnumerable<Node> Children {
        get {
            yield return ReturnType;
            foreach (var a in Attributes) yield return a;
            if (Parameters != null)
                foreach (var p in Parameters) yield return p;
            if (Body is not null)
                yield return Body;
            if (GenericParameters != null)
                foreach (var g in GenericParameters) yield return g;
        }
    }

    public override string ToString() {
        var staticPrefix = IsStatic ? "static " : "";
        var asyncPrefix = IsAsync ? "async " : "";
        var overridePrefix = IsOverride ? "override " : "";
        var paramList = Parameters != null ? string.Join(", ", Parameters) : "";
        return $"{asyncPrefix}{staticPrefix}{overridePrefix}{ReturnType} {Name}({paramList})";
    }
}