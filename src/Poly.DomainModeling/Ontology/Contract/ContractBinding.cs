using Poly.Interpretation.Contracts;

namespace Poly.DomainModeling.Ontology.Contract;

public sealed record ContractBinding(
    string Name,
    string ContractName,
    string EndpointName,
    string ActionName,
    string LocalParameterName,
    IReadOnlyList<ContractFieldMap> FieldMaps,
    string? ReceiverProperty = null,
    string? ReceiverPayloadField = null,
    bool Broadcast = false
) : DomainMember(Name);