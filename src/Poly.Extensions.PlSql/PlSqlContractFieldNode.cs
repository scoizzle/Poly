using Poly.AbstractSyntax;

using Poly.Interpretation.Contracts;

namespace Poly.Extensions.PlSql;

/// <summary>One PL/SQL declaration directly typed with <c>%TYPE</c>, recorded for the shared contract-field pass.</summary>
internal sealed record PlSqlContractFieldNode(
    string Document,
    ContractFieldRole Role,
    string Name,
    string Identity,
    string? Container,
    string? Member,
    ContractColumnRef? Column,
    string? AnchorReference,
    bool ExplicitNotNull) : ExtensionNode {
    public override string ToString() => $"<contract-field {Role} {Identity}>";
}
