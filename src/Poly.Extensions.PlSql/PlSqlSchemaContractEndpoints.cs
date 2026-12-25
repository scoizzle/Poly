using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Schema;
using Poly.Interpretation.Contracts;

namespace Poly.Extensions.PlSql;

/// <summary>
/// Projects the Oracle schema files a C# package carries through the shared request path to neutral contract-field
/// facts. DDL, dictionary and JSON schema files are read by the PL/SQL schema reader only.
/// </summary>
public static class PlSqlSchemaContractEndpoints {
    /// <summary>Reads schema files into contract-field facts, one per decided column.</summary>
    public static IReadOnlyList<ContractFieldFact> Read(
        IReadOnlyList<string> schemaFiles, string? lengthSemantics, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(schemaFiles);
        var session = ParseLengthSemantics(lengthSemantics);
        var schema = PlSqlPackageFrontEnd.ReadSchemaFiles(schemaFiles, session, cancellationToken);
        return SchemaFacts(schema, session);
    }

    internal static List<ContractFieldFact> SchemaFacts(SchemaCatalog schema, OracleLengthSemantics session) {
        var facts = new List<ContractFieldFact>();
        foreach (var table in schema.Tables) {
            var tableIdentity = table.Owner is null ? table.Name : $"{table.Owner}.{table.Name}";
            foreach (var column in table.Columns) {
                var identity = $"{tableIdentity}.{column.Name}";
                var type = column.Type is { } oracle ? OracleContractFieldMapping.Normalize(oracle, session) : null;
                var (scalar, bounds, supported, gap) = OracleContractFieldMapping.Map(type);
                var nullability = column.Nullable switch {
                    true => ContractNullability.Nullable,
                    false => ContractNullability.NotNull,
                    null => ContractNullability.Unknown,
                };
                var columnRef = new ContractColumnRef(table.Owner, table.Name, column.Name);
                var origin = new ContractFieldOrigin(
                    ContractFieldRole.Column, identity, identity, identity, columnRef, null, false);
                var field = new ContractField(column.Name, scalar, bounds, nullability, origin);
                facts.Add(new ContractFieldFact("plsql", null, field, supported, gap));
            }
        }
        return facts;
    }

    private static OracleLengthSemantics ParseLengthSemantics(string? lengthSemantics) {
        if (lengthSemantics is null)
            return OracleLengthSemantics.Byte;
        return lengthSemantics.ToUpperInvariant() switch {
            "BYTE" => OracleLengthSemantics.Byte,
            "CHAR" => OracleLengthSemantics.Char,
            _ => throw new ArgumentException(
                $"'{lengthSemantics}' is not a length semantics: read 'byte' or 'char'.", nameof(lengthSemantics)),
        };
    }
}
