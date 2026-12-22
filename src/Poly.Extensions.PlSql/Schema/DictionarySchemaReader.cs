using System.Collections.Immutable;
using System.Globalization;

using Poly.Extensions.PlSql.Binding;
using Poly.Extensions.PlSql.Syntax;

namespace Poly.Extensions.PlSql.Schema;

/// <summary>A row of an ALL_TAB_COLUMNS export: its line and its values by column name in any case. An empty value is null, as
/// it is in Oracle.</summary>
internal sealed record DictionaryRow(int Line, IReadOnlyDictionary<string, string?> Values);

/// <summary>
/// Builds tables from the rows of an ALL_TAB_COLUMNS export, whatever its format. NULLABLE and COLUMN_ID may be missing; the
/// columns are then in the order of the rows. Names are as the dictionary holds them, so they are already folded.
/// </summary>
internal sealed class DictionarySchemaReader(string path, OracleLengthSemantics session) {
    private static readonly string[] Required = [
        "OWNER", "TABLE_NAME", "COLUMN_NAME", "DATA_TYPE", "DATA_LENGTH", "DATA_PRECISION", "DATA_SCALE", "CHAR_LENGTH", "CHAR_USED",
    ];

    public static bool IsRead(string column) =>
        Required.Contains(column, StringComparer.OrdinalIgnoreCase) || column.Equals("NULLABLE", StringComparison.OrdinalIgnoreCase)
        || column.Equals("COLUMN_ID", StringComparison.OrdinalIgnoreCase);

    /// <summary>Refuses a header, or a row that names its own columns, that lacks a required column.</summary>
    public static void RequireColumns(string path, int line, IReadOnlyDictionary<string, string?> columns) {
        if (Required.FirstOrDefault(name => !columns.ContainsKey(name)) is { } missing)
            throw new SchemaFileException(path, line, $"the column {missing} is missing");
    }

    /// <summary>The tables in the order of their first row, whose line stands beside each.</summary>
    public IEnumerable<(SchemaTable Table, int Line)> Tables(IEnumerable<DictionaryRow> rows, CancellationToken cancellationToken) {
        var tables = new Dictionary<(string Owner, string Name), (int Line, bool HasPositions, OrderedDictionary<string, SchemaColumn> Columns)>();
        foreach (var row in rows) {
            cancellationToken.ThrowIfCancellationRequested();
            RequireColumns(path, row.Line, row.Values);
            var key = (Name(row, "OWNER"), Name(row, "TABLE_NAME"));
            var hasPosition = row.Values.ContainsKey("COLUMN_ID");
            if (!tables.TryGetValue(key, out var table))
                tables.Add(key, table = (row.Line, hasPosition, new(StringComparer.Ordinal)));
            if (table.HasPositions != hasPosition)
                throw Malformed(row, "only some rows of the table have a COLUMN_ID");
            var column = ColumnOf(row);
            if (!table.Columns.TryGetValue(column.Name, out var known))
                table.Columns.Add(column.Name, hasPosition ? column : column with { Position = table.Columns.Count + 1 });
            else if (known != (hasPosition ? column : column with { Position = known.Position }))
                throw Malformed(row, $"the column {column.Name} is defined twice");
        }
        foreach (var (key, table) in tables) {
            // An export of some versions numbers past dropped columns, so only the order counts.
            var positions = table.Columns.Values.Select(static column => column.Position).OfType<int>().Order().ToList();
            if (positions.Distinct().Count() != positions.Count)
                throw new SchemaFileException(path, table.Line, $"two columns of table {key.Name} have one COLUMN_ID");
            yield return (new(key.Owner, key.Name, [.. table.Columns.Values.Select(column =>
                column.Position is { } position ? column with { Position = positions.BinarySearch(position) + 1 } : column)]), table.Line);
        }
    }

    private SchemaFileException Malformed(DictionaryRow row, string reason) => new(path, row.Line, reason);

    private string Name(DictionaryRow row, string column) => row.Values[column] ?? throw Malformed(row, $"{column} has no value");

    private int? Integer(DictionaryRow row, string column) =>
        row.Values.GetValueOrDefault(column) is not { } text ? null
        : int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value
        : throw Malformed(row, $"{column} is not an integer");

    private int? Integer(DictionaryRow row, string column, int low, int high) =>
        Integer(row, column) is not { } value ? null : value >= low && value <= high ? value : throw Malformed(row, $"{column} is out of range");

    private SchemaColumn ColumnOf(DictionaryRow row) => new(Name(row, "COLUMN_NAME"), TypeOf(row),
        row.Values.GetValueOrDefault("NULLABLE")?.ToUpperInvariant() switch {
            null => null,
            "Y" => true,
            "N" => false,
            _ => throw Malformed(row, "NULLABLE is not Y or N"),
        },
        Integer(row, "COLUMN_ID", 1, int.MaxValue));

    private OracleType? TypeOf(DictionaryRow row) {
        var length = Integer(row, "DATA_LENGTH", 0, int.MaxValue);
        var characters = Integer(row, "CHAR_LENGTH", 0, int.MaxValue);
        var precision = Integer(row, "DATA_PRECISION");
        var scale = Integer(row, "DATA_SCALE");
        var unit = row.Values["CHAR_USED"]?.ToUpperInvariant();
        if (unit is not (null or "B" or "C"))
            throw Malformed(row, "CHAR_USED is not B or C");
        if (SchemaColumnTypes.Read(Name(row, "DATA_TYPE")) is not { } reference)
            return null;
        // The dictionary states these sizes in columns of their own.
        if (reference is PlSqlNamedType { Name.Parts: [{ Folded: var word and ("VARCHAR2" or "CHAR" or "NVARCHAR2" or "NCHAR" or "RAW" or "NUMBER") }], Constraint: var constraint }) {
            return constraint is not null ? null : word switch {
                "VARCHAR2" => Text(OracleCharacterKind.Varchar2),
                "CHAR" => Text(OracleCharacterKind.Char),
                "NVARCHAR2" => National(OracleCharacterKind.NVarchar2),
                "NCHAR" => National(OracleCharacterKind.NChar),
                "RAW" => Size(length, "DATA_LENGTH") is { } bytes ? new OracleRawType(bytes) : null,
                "NUMBER" => Decimal(),
                _ => throw new UnreachableException(),
            };
        }
        return SchemaColumnTypes.Resolve(reference, session, OracleLengthSemantics.Session);

        OracleCharacterType? Text(OracleCharacterKind kind) {
            var (size, semantics) = unit switch {
                "B" => (Size(length, "DATA_LENGTH"), OracleLengthSemantics.Byte),
                "C" => (Size(characters, "CHAR_LENGTH"), OracleLengthSemantics.Char),
                _ => throw Malformed(row, "a character column has no CHAR_USED"),
            };
            return size is { } known ? new(kind, known, new PlSqlPredefinedTypes(session, static _ => null).InSession(semantics)) : null;
        }

        OracleCharacterType? National(OracleCharacterKind kind) => Size(characters, "CHAR_LENGTH") is { } size ? new(kind, size) : null;

        // A view's column can have length 0, as that of NULL has, and then no value says what it holds.
        int? Size(int? stated, string column) => stated switch {
            0 => null,
            <= OracleType.MaxLength => stated,
            _ => throw Malformed(row, $"{column} is not a length"),
        };

        OracleNumberType Decimal() {
            if (precision is < 1 or > OracleNumberType.MaxPrecision || scale is < -84 or > 127)
                throw Malformed(row, "DATA_PRECISION or DATA_SCALE is out of range");
            // INTEGER is NUMBER(*,0), and * is the largest precision.
            return precision is null && scale is null ? new() : new(precision ?? OracleNumberType.MaxPrecision, scale ?? 0);
        }
    }
}
