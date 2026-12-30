using Poly.Interpretation.Contracts;

namespace Poly.DomainModeling.Ontology.Contract;

/// <summary>
/// One public named constrained scalar type on an imported contract surface. Carries the
/// canonical base scalar/enum type name and the effective field facts (length, range,
/// pattern, equals, nullability) needed to reconstruct its constraints in a consumer.
/// </summary>
public sealed record ContractNamedType(
    string Name,
    string BaseTypeName,
    ContractField Field);
