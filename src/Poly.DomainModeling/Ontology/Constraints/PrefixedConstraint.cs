namespace Poly.DomainModeling.Ontology.Constraints;

/// <summary>
/// A generated Text identity with a declared prefix: minted once at create as
/// <c>prefix + Guid.CreateVersion7().ToString("N")</c>, never supplied by the caller.
/// </summary>
public sealed record PrefixedConstraint(string Prefix) : Constraint;
