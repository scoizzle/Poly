using System.Text;
using System.Text.Json;

using Poly.Interpretation.Contracts;

namespace Poly.Extensions.Ingestion;

/// <summary>A malformed or contradictory explicit data-contract map; the caller reports it as bad input.</summary>
public sealed class DataContractMapException(string message) : Exception(message);

/// <summary>One explicit edge of a data-contract map: a C# property and its Oracle column and/or PL/SQL targets.</summary>
public sealed record DataContractMapEdge(string CSharp, string? Column, IReadOnlyList<string> PlSql) {
    public string CSharp { get; } = Required(CSharp, nameof(CSharp));
    public string? Column { get; } = Column is null ? null : Required(Column, nameof(Column));
    public IReadOnlyList<string> PlSql { get; } = CopyPlSql(PlSql);

    private static string Required(string? value, string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        return value;
    }

    private static IReadOnlyList<string> CopyPlSql(IReadOnlyList<string>? items) {
        ArgumentNullException.ThrowIfNull(items);
        var copy = new string[items.Count];
        for (var i = 0; i < items.Count; i++)
            copy[i] = Required(items[i], nameof(PlSql));
        return copy;
    }
}

/// <summary>
/// The explicit data-contract map: a strict, bounded JSON document mapping C# property identities to
/// Oracle <c>[OWNER.]TABLE.COLUMN</c> identities and/or PL/SQL declaration identities.
/// </summary>
public sealed class DataContractMap {
    private const int MaxBytes = 1024 * 1024;

    private DataContractMap(IReadOnlyList<DataContractMapEdge> edges) {
        Edges = edges;
        var columns = new List<ContractFieldMap>();
        var plsql = new List<ContractFieldMap>();
        foreach (var edge in edges) {
            if (edge.Column is not null)
                columns.Add(new ContractFieldMap(edge.Column, edge.CSharp));
            foreach (var target in edge.PlSql)
                plsql.Add(new ContractFieldMap(target, edge.CSharp));
        }
        ColumnFieldMaps = columns;
        PlSqlFieldMaps = plsql;
    }

    public IReadOnlyList<DataContractMapEdge> Edges { get; }
    internal IReadOnlyList<ContractFieldMap> ColumnFieldMaps { get; }
    internal IReadOnlyList<ContractFieldMap> PlSqlFieldMaps { get; }

    public static DataContractMap Parse(string json) {
        ArgumentNullException.ThrowIfNull(json);
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes)
            throw new DataContractMapException($"the data-contract map is larger than {MaxBytes} UTF-8 bytes.");
        JsonDocument document;
        try {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException exception) {
            throw new DataContractMapException($"the data-contract map is not valid JSON: {exception.Message}");
        }
        using (document) {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new DataContractMapException("the data-contract map must be a JSON object with version and contracts.");
            var rootProperties = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject()) {
                if (!rootProperties.Add(property.Name) || property.Name is not ("version" or "contracts"))
                    throw new DataContractMapException(
                        $"the data-contract map has an unknown or repeated property '{property.Name}'; only version and contracts are allowed.");
            }
            if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var versionNumber) || versionNumber != 1)
                throw new DataContractMapException("the data-contract map version must be the number 1.");
            if (!root.TryGetProperty("contracts", out var contracts) || contracts.ValueKind != JsonValueKind.Array)
                throw new DataContractMapException("the data-contract map needs a contracts array.");

            var edges = new List<DataContractMapEdge>();
            var csharpIdentities = new HashSet<string>(StringComparer.Ordinal);
            var exactEdges = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var item in contracts.EnumerateArray()) {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new DataContractMapException($"data-contract map contract {index} must be an object.");
                string? csharp = null, column = null;
                List<string>? plsql = null;
                var fields = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in item.EnumerateObject()) {
                    if (!fields.Add(property.Name)
                        || property.Name is not ("csharp" or "column" or "plsql"))
                        throw new DataContractMapException(
                            $"data-contract map contract {index} has an unknown or repeated property '{property.Name}'.");
                    switch (property.Name) {
                        case "csharp":
                            csharp = ReadString(property.Value, $"contract {index} property 'csharp'");
                            break;
                        case "column":
                            column = ReadString(property.Value, $"contract {index} property 'column'");
                            break;
                        default:
                            plsql = ReadPlSql(property.Value, index);
                            break;
                    }
                }
                if (csharp is null)
                    throw new DataContractMapException($"data-contract map contract {index} must name csharp.");
                if (column is null && plsql is null)
                    throw new DataContractMapException(
                        $"data-contract map contract {index} must name a column or a plsql target.");
                var csharpIdentity = ValidateCSharp(csharp, index);
                if (!csharpIdentities.Add(csharpIdentity))
                    throw new DataContractMapException(
                        $"data-contract map contract {index} repeats csharp '{csharpIdentity}'.");
                var normalizedColumn = column is null ? null : ValidateColumn(column, index);
                var normalizedPlsql = plsql?.Select((target, targetIndex) =>
                    ValidatePlSql(target, index, targetIndex)).ToList();
                if (normalizedPlsql is not null && normalizedPlsql.Count == 0)
                    throw new DataContractMapException(
                        $"data-contract map contract {index} must name at least one plsql target when plsql is present.");

                var targets = new HashSet<string>(StringComparer.Ordinal);
                if (normalizedColumn is not null && !targets.Add(normalizedColumn))
                    throw new DataContractMapException(
                        $"data-contract map contract {index} repeats target '{normalizedColumn}'.");
                if (normalizedPlsql is not null) {
                    foreach (var target in normalizedPlsql) {
                        if (!targets.Add(target))
                            throw new DataContractMapException(
                                $"data-contract map contract {index} repeats target '{target}'.");
                    }
                }

                var exactKey = string.Join("\u001f", csharpIdentity, normalizedColumn ?? "",
                    normalizedPlsql is null ? "" : string.Join(",", normalizedPlsql));
                if (!exactEdges.Add(exactKey))
                    throw new DataContractMapException($"data-contract map contract {index} repeats an earlier edge.");

                edges.Add(new DataContractMapEdge(csharpIdentity, normalizedColumn, normalizedPlsql ?? []));
                index++;
            }
            return new DataContractMap(edges);
        }
    }

    /// <summary>The explicit map edges as shared field maps, remote target first and local C# identity second.</summary>
    public IReadOnlyList<ContractFieldMap> ToFieldMaps() {
        var maps = new List<ContractFieldMap>();
        foreach (var edge in Edges) {
            if (edge.Column is not null)
                maps.Add(new ContractFieldMap(edge.Column, edge.CSharp));
            foreach (var target in edge.PlSql)
                maps.Add(new ContractFieldMap(target, edge.CSharp));
        }
        return maps;
    }

    /// <summary>True when <paramref name="remoteIdentity"/> is a column target of this map.</summary>
    public bool IsColumnTarget(string remoteIdentity) {
        ArgumentNullException.ThrowIfNull(remoteIdentity);
        return Edges.Any(edge => edge.Column is not null
            && string.Equals(edge.Column, remoteIdentity, StringComparison.Ordinal));
    }

    private static string? ReadString(JsonElement value, string where) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text
            ? text : throw new DataContractMapException($"the data-contract map {where} must be a string.");

    private static List<string> ReadPlSql(JsonElement value, int index) {
        if (value.ValueKind != JsonValueKind.Array)
            throw new DataContractMapException(
                $"data-contract map contract {index} property 'plsql' must be an array of strings.");
        var targets = new List<string>();
        foreach (var entry in value.EnumerateArray()) {
            if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { } text)
                throw new DataContractMapException(
                    $"data-contract map contract {index} property 'plsql' must contain only strings.");
            targets.Add(text);
        }
        if (targets.Count == 0)
            throw new DataContractMapException(
                $"data-contract map contract {index} property 'plsql' must not be empty.");
        return targets;
    }

    private static string ValidateCSharp(string identity, int index) {
        var segments = identity.Split('.');
        if (segments.Length < 2 || segments.Any(static segment => !IsIdentifier(segment, allowDollarHash: false)))
            throw new DataContractMapException(
                $"data-contract map contract {index} csharp identity '{identity}' is not a dotted C# identifier with at least two segments.");
        return identity;
    }

    private static string ValidateColumn(string identity, int index) {
        var segments = identity.Split('.');
        if (segments.Length is not (2 or 3)
            || segments.Any(static segment => !IsIdentifier(segment, allowDollarHash: true)))
            throw new DataContractMapException(
                $"data-contract map contract {index} column target '{identity}' is not a two- or three-segment Oracle table column identity.");
        return NormalizeSegments(segments);
    }

    private static string ValidatePlSql(string identity, int index, int targetIndex) {
        var segments = identity.Split('.');
        if (segments.Length < 1
            || segments.Any(static segment => !IsIdentifier(segment, allowDollarHash: true)))
            throw new DataContractMapException(
                $"data-contract map contract {index} plsql target {targetIndex} ('{identity}') is not a dotted PL/SQL identifier.");
        return NormalizeSegments(segments);
    }

    private static string NormalizeSegments(string[] segments) =>
        string.Join('.', segments.Select(static segment => segment.ToUpperInvariant()));

    private static bool IsIdentifier(string segment, bool allowDollarHash) {
        if (segment.Length == 0)
            return false;
        if (!IsIdentifierStart(segment[0]))
            return false;
        for (var i = 1; i < segment.Length; i++) {
            var ch = segment[i];
            if (IsIdentifierStart(ch) || char.IsAsciiDigit(ch))
                continue;
            if (allowDollarHash && ch is '$' or '#')
                continue;
            return false;
        }
        return true;
    }

    private static bool IsIdentifierStart(char ch) =>
        ch == '_' || char.IsAsciiLetter(ch);
}
