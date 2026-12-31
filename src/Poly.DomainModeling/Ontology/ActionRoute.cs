namespace Poly.DomainModeling.Ontology;

/// <summary>Explicit HTTP method, path and modeled failure contract for a composition action route.</summary>
public sealed record ActionRoute(
    string Method,
    string Path,
    IReadOnlyList<FailureContractEntry>? Failures = null);
