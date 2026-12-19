namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// The modifier written before a parameter. The exported subset supports <c>none</c>,
/// <c>out</c> and <c>params</c>; every other C# modifier is refused by the reader with a
/// positioned error and has no AST shape.
/// </summary>
public enum ParameterModifier {
    None,
    Out,
    Params,
}
