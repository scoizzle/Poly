namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// Base type for AST nodes that ALWAYS push exactly one value onto the eval stack.
/// Examples: Constant, Add, Conditional, Invoke, Assignment, Member, Lambda.
/// </summary>
public closed record Expression : Node {
}