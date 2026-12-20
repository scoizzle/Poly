namespace Poly.AbstractSyntax;

/// <summary>
/// The 1-based source line and column a front end read a node from. Carried as data on
/// <see cref="Node.Location"/>; it names where a node came from and never changes what it means.
/// </summary>
public readonly record struct SourceLocation(int Line, int Column);
