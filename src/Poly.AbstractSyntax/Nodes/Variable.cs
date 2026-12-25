namespace Poly.AbstractSyntax.Nodes;

/// <summary>
/// A named local binding. Same node identity is the slot; live contents are in the VM frame,
/// not on this node. Declare on <see cref="Block.Variables"/> or as a foreach loop variable.
/// User writes are <see cref="Assignment"/>; foreach writes the loop variable.
/// C# declare-only is <c>var x = default(T)</c> (or <c>T x</c>); <c>var x = e</c> is
/// printer fusion of declare plus a direct first assignment, not a third AST form.
/// </summary>
/// <param name="Name">Binding name (shadowing is by nested scope, not by renaming this node).</param>
public sealed record Variable(string Name) : Expression {
    /// <summary>True for a <c>const</c> local declaration.</summary>
    public bool IsConst { get; init; }

    /// <summary>True when this variable is an <c>out</c> argument position.</summary>
    public bool IsOut { get; init; }

    /// <summary>True for an <c>out var</c> declaration (the variable is declared at the call site).</summary>
    public bool OutVar { get; init; }

    /// <summary>The explicit type of an <c>out T x</c> declaration, or null.</summary>
    public Node? OutType { get; init; }

    /// <summary>The declared type of a typed local declaration (<c>T x = e;</c>, <c>T x;</c> or
    /// <c>const T x = e;</c>), or null for <c>var</c> and out declarations.</summary>
    public Node? DeclaredType { get; init; }

    public override IEnumerable<Node> Children => Present(OutType, DeclaredType);

    /// <inheritdoc />
    public override string ToString() => Name;
}