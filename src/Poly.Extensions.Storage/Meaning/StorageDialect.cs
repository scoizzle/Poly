using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology.Constraints;

namespace Poly.Extensions.Storage;

/// <summary>How a dialect expresses C# ordinal string equality in SQL (#1718).</summary>
public enum StorageStringEqualityPushdown {
    /// <summary>The provider is unknown or cannot promise ordinal equality, so do not push string comparisons.</summary>
    None = 0,
    /// <summary>A binary collation on both operands matches ordinal comparison.</summary>
    BinaryCollation = 1,
    /// <summary>A binary collation plus a length guard matches ordinal comparison (SQL Server pads spaces).</summary>
    BinaryCollationWithLengthGuard = 2,
}

/// <summary>
/// One storage pack's SQL dialect facts: identifier quoting, length and range CHECK
/// expressions, constraint naming, unique-key indexability and type-value encodings.
/// Product prints these facts; it never matches a vendor's SQL type names.
/// </summary>
public sealed class StorageDialect {
    private static readonly HashSet<string> NumericDomainTypes = new(StringComparer.Ordinal) {
        "Number", "Int", "Int64", "Int32", "Float", "Float32", "Double", "Decimal", "Boolean", "Bool",
    };

    /// <summary>Creates a dialect record named for the pack (<c>sqlite</c>, <c>sqlserver</c>, …).</summary>
    public StorageDialect(string name) {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
    }

    /// <summary>The dialect id (the pack's library id).</summary>
    public string Name { get; }

    /// <summary>Quotes an identifier for this dialect.</summary>
    public Func<string, string> IdentifierQuoter { get; init; } =
        static name => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>The SQL predicate for a minimum string length, given the quoted column.</summary>
    public Func<string, int, string> LengthAtLeastSql { get; init; } =
        static (column, min) => $"length(CAST({column} AS BLOB)) >= {min}";

    /// <summary>The SQL predicate for a maximum string length, given the quoted column.</summary>
    public Func<string, int, string> LengthAtMostSql { get; init; } =
        static (column, max) => $"length({column}) <= {max}";

    /// <summary>True when this dialect stores the column's numeric value as text and its range CHECK
    /// compares <c>CAST(column AS REAL)</c>; a dialect that cannot express the numeric comparison refuses.</summary>
    public Func<StorageColumn, bool> StoresNumberAsText { get; init; } =
        static column => string.Equals(column.DomainType, "Decimal", StringComparison.Ordinal)
            && string.Equals(column.ColumnType, "TEXT", StringComparison.OrdinalIgnoreCase);

    /// <summary>False when a text-stored numeric column cannot get a sound range CHECK on this dialect.</summary>
    public bool TextStoredNumberIsComparable { get; init; } = true;

    /// <summary>True when a unique column of this final shape can be a unique index key on this dialect.</summary>
    public Func<StorageColumn, bool> UniqueKeyIndexable { get; init; } = static _ => true;

    /// <summary>The constraint name this dialect gives a column CHECK; SQL Server and MySQL name
    /// constraints per schema, so they include the table name.</summary>
    public Func<string, string, string?, string> ConstraintNameFor { get; init; } =
        static (table, column, suffix) => $"CK_{table}_{column}{suffix}";

    /// <summary>True when a Duration column is stored as ticks and needs the EF value converter.</summary>
    public Func<StorageColumn, bool> DurationStoresTicks { get; init; } =
        static column => string.Equals(column.ClrTypeName, "TimeSpan", StringComparison.Ordinal)
            && string.Equals(column.ColumnType, "bigint", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for provider-neutral persistence (<c>uses persistence</c> without a vendor library):
    /// the DbContext omits dialect-specific column types and CHECK constraints, leaving the schema to the
    /// host's EF provider. A vendor library supplies the concrete dialect.</summary>
    public bool IsProviderNeutral { get; init; }

    /// <summary>How provider-sensitive ordinal string equality (#1718) can be promised in SQL.
    /// <see cref="StorageStringEqualityPushdown.None"/> means the database collation is unknown or cannot
    /// match C# ordinal equality, so a pushed predicate would be unsound.</summary>
    public StorageStringEqualityPushdown StringEqualityPushdown { get; init; } = StorageStringEqualityPushdown.None;

    /// <summary>The binary collation a pushed string comparison pins, when one is available.</summary>
    public string? OrdinalStringCollation { get; init; }

    /// <summary>True when the dialect can compute C# UTF-16 <c>string.Length</c> in SQL exactly.
    /// Unknown providers and dialects whose length counts code points or bytes leave this false.</summary>
    public bool SupportsUtf16StringLengthSql { get; init; }

    /// <summary>True when <c>DataLength</c> for this text column counts UTF-16 bytes exactly, so half of
    /// it is C# <c>string.Length</c> and equal <c>DataLength</c> is a sound length guard. Dialects whose
    /// default text type is Unicode nvarchar/nchar but that also accept byte-counted varchar/char/text
    /// columns override this; an unknown declared column type stays false (fail closed).</summary>
    public Func<StorageColumn, bool> ColumnSupportsUtf16StringLengthSql { get; init; } = static _ => false;

    /// <summary>True when this dialect and this text column can promise UTF-16 DataLength semantics.</summary>
    public bool SupportsUtf16StringLengthSqlFor(StorageColumn column) {
        ArgumentNullException.ThrowIfNull(column);
        return SupportsUtf16StringLengthSql && ColumnSupportsUtf16StringLengthSql(column);
    }

    /// <summary>True when a pushed string predicate can promise C# ordinal semantics on this provider.</summary>
    public bool SupportsProviderSensitiveStringSql =>
        StringEqualityPushdown is not StorageStringEqualityPushdown.None;

    /// <summary>The provider-neutral dialect for generic persistence and tests.</summary>
    public static StorageDialect Generic { get; } = new("generic") { IsProviderNeutral = true };

    /// <summary>Quotes <paramref name="identifier"/> for this dialect.</summary>
    public string QuoteIdentifier(string identifier) {
        ArgumentNullException.ThrowIfNull(identifier);
        return IdentifierQuoter(identifier);
    }

    /// <summary>The CHECK predicate for a declared length constraint, or null when it states nothing.</summary>
    public string? LengthCheckSql(StorageColumn column, LengthConstraint length) {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(length);
        if (!string.Equals(column.ClrTypeName, "string", StringComparison.Ordinal))
            return null;
        var name = QuoteIdentifier(column.ColumnName);
        var parts = new List<string>();
        if (length.MinLength > 0)
            parts.Add(LengthAtLeastSql(name, length.MinLength));
        if (length.MaxLength < int.MaxValue)
            parts.Add(LengthAtMostSql(name, length.MaxLength));
        return parts.Count == 0 ? null : string.Join(" AND ", parts);
    }

    /// <summary>The CHECK predicate for a verified value range.</summary>
    public string RangeCheckSql(StorageColumn column, ValueRange range) {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentNullException.ThrowIfNull(range);
        var name = QuoteIdentifier(column.ColumnName);
        var text = StoresNumberAsText(column);
        if (text && !TextStoredNumberIsComparable)
            throw new NotSupportedException(
                $"Dialect '{Name}' cannot express a sound range CHECK for numeric column '{column.ColumnName}' stored as '{column.ColumnType}'.");
        var value = text ? $"CAST({name} AS REAL)" : name;
        string Bound(decimal bound) => text ? FormatRealBound(bound) : FormatBound(bound);
        var parts = new List<string>();
        if (range.Min is not null) parts.Add($"{value} >= {Bound(range.Min.Value)}");
        if (range.Max is not null) parts.Add($"{value} <= {Bound(range.Max.Value)}");
        return string.Join(" AND ", parts);
    }

    /// <summary>The table-scoped or schema-scoped constraint name for a column CHECK.</summary>
    public string ConstraintName(string tableName, string columnName, string? suffix = null) {
        ArgumentNullException.ThrowIfNull(tableName);
        ArgumentNullException.ThrowIfNull(columnName);
        return ConstraintNameFor(tableName, columnName, suffix);
    }

    /// <summary>True when this dialect can index the final unique column shape.</summary>
    public bool IsUniqueKeyIndexable(StorageColumn column) {
        ArgumentNullException.ThrowIfNull(column);
        return UniqueKeyIndexable(column);
    }

    /// <summary>True when this dialect stores Duration as bigint ticks with a value converter.</summary>
    public bool UsesTicksForDuration(StorageColumn column) {
        ArgumentNullException.ThrowIfNull(column);
        return DurationStoresTicks(column);
    }

    /// <summary>Formats a numeric CHECK bound with the declared scale intact.</summary>
    public static string FormatBound(decimal value) =>
        value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Formats a numeric CHECK bound as a REAL literal (SQLite text-stored decimal CHECK).</summary>
    public static string FormatRealBound(decimal value) {
        var text = FormatBound(value);
        return text.Contains('.') ? text : text + ".0";
    }

    /// <summary>True when a numeric domain type is stored in a textual SQL column type.</summary>
    public static bool IsTextStoredNumeric(StorageColumn column) =>
        NumericDomainTypes.Contains(column.DomainType) && IsTextSqlType(column.ColumnType);

    private static bool IsTextSqlType(string columnType) {
        foreach (var prefix in new[] { "nvar", "var", "nchar", "char", "text", "ntext", "longtext", "mediumtext", "tinytext" }) {
            if (columnType.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
