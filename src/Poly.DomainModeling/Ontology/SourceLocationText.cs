using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Ontology;

/// <summary>
/// The diagnostic text for a front end's <see cref="Node.Location"/>. Core analysis and lowering read a
/// location only to place or name a finding; an AST built by another front end, or by hand, carries none.
/// </summary>
internal static class SourceLocationText {
    /// <summary>The diagnostic suffix <c> (line L, col C)</c>, or empty when the location is absent or unplaced.</summary>
    internal static string Suffix(this SourceLocation? location) =>
        location is { Line: > 0 } placed ? $" (line {placed.Line}, col {placed.Column})" : "";
}
