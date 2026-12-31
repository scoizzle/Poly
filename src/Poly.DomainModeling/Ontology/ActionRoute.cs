namespace Poly.DomainModeling.Ontology;

/// <summary>Explicit HTTP method and path metadata for a composition action route.</summary>
public sealed record ActionRoute(string Method, string Path);
