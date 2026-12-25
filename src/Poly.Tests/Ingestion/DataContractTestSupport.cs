using Poly.Extensions.Ingestion;
using Poly.Interpretation.Contracts;

using AnalysisFinding = Poly.Extensions.Ingestion.AnalysisFinding;

namespace Poly.Tests.Ingestion;

internal static class DataContractFixtures {
    public static ContractScalar CSharp(string name, ContractScalarFamily family) => new("csharp", name, family);
    public static ContractScalar Oracle(string name, ContractScalarFamily family) => new("oracle", name, family);

    public static ContractField Property(
        string identity, ContractScalar type, ContractBounds? bounds = null,
        ContractNullability nullability = ContractNullability.Unknown, string? name = null, string? member = null) {
        var dot = identity.LastIndexOf('.');
        return new ContractField(
            name ?? identity[(dot + 1)..], type, bounds ?? new ContractBounds(), nullability,
            new ContractFieldOrigin(
                ContractFieldRole.Property, identity, dot > 0 ? identity[..dot] : null, member ?? identity));
    }

    public static ContractField Column(
        string? owner, string table, string column, ContractScalar type, ContractBounds? bounds = null,
        ContractNullability nullability = ContractNullability.Unknown, string? name = null) {
        var identity = owner is null ? $"{table}.{column}" : $"{owner}.{table}.{column}";
        return new ContractField(
            name ?? column, type, bounds ?? new ContractBounds(), nullability,
            new ContractFieldOrigin(
                ContractFieldRole.Column, identity, identity, identity,
                new ContractColumnRef(owner, table, column)));
    }

    public static ContractField Anchored(
        string identity, string name, ContractScalar type, ContractBounds? bounds,
        ContractNullability nullability, ContractColumnRef column, string anchorReference,
        bool explicitNotNull, ContractFieldRole role = ContractFieldRole.Variable) {
        var dot = identity.LastIndexOf('.');
        return new ContractField(
            name, type, bounds ?? new ContractBounds(), nullability,
            new ContractFieldOrigin(
                role, identity, dot > 0 ? identity[..dot] : null, identity, column, anchorReference, explicitNotNull));
    }

    public static ContractFieldFact FieldFact(ContractField field, SourceSpan? span, string language = "csharp",
        bool supported = true, string? gapCode = null, int occurrence = 0) =>
        new(language, span, field, supported, gapCode, occurrence);

    public static SourcePackage Package(string language, string root = "/work", string? revision = null,
        params string[] documents) =>
        new("Demo", language, root, revision,
            documents.Select(static path => new SourceDocument(path, new string('a', 64))));

    public static IngestResult Result(
        SourcePackage package, IEnumerable<ContractFieldFact>? contractFields = null,
        IEnumerable<DataContractFact>? dataContracts = null, IEnumerable<AnalysisFinding>? findings = null) =>
        new(package, "test@1", [], CoverageLedger.Complete, contractFields: contractFields, dataContracts: dataContracts,
            findings: findings);
}
