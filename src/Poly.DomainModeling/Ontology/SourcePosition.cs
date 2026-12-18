namespace Poly.DomainModeling.Ontology;

/// <summary>
/// Optional 1-based source position a front end supplies for a domain AST node. Core analysis and
/// lowering read it only to place or name a finding; an AST built by another front end, or by hand,
/// carries none (<see cref="Of"/> returns null for a missing position).
/// </summary>
public readonly record struct SourcePosition(int Line, int Column) {
    /// <summary>The position when it is placed (line 1 or later), else null.</summary>
    public static SourcePosition? Of(int line, int column) =>
        line > 0 ? new SourcePosition(line, column) : null;

    /// <summary>True when the position is placed.</summary>
    public bool IsPlaced => Line > 0;

    /// <summary>The diagnostic suffix <c> (line L, col C)</c>, or empty when unplaced.</summary>
    internal string Suffix => IsPlaced ? $" (line {Line}, col {Column})" : "";
}
