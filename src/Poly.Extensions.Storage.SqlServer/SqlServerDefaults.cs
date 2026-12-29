namespace Poly.Extensions.Storage.SqlServer;

/// <summary>
/// Applies SQL Server vendor defaults to explicit domain input builders.
///
/// Overrides core generic SQL type maps with SQL Server-specific strings:
/// <c>Text</c> → <c>nvarchar(max)</c>, <c>Boolean</c> → <c>bit</c>,
/// <c>DateTime</c> → <c>datetime2</c>, etc. Also registers a storage convention
/// that validates identifier length (max 128 chars) and rejects oversized
/// column/table names.
///
/// Load via <c>builder.Load(new SqlServerLibrary())</c>.
/// </summary>
public static class SqlServerDefaults {
    /// <summary>SQL Server's dialect facts: T-SQL length/cast expressions, schema-scoped table-qualified
    /// constraint names, and unbounded text/binary not indexable as unique keys.</summary>
    public static StorageDialect Dialect { get; } = new("sqlserver") {
        StringEqualityPushdown = StorageStringEqualityPushdown.BinaryCollationWithLengthGuard,
        OrdinalStringCollation = "Latin1_General_100_BIN2",
        SupportsUtf16StringLengthSql = true,
        ColumnSupportsUtf16StringLengthSql = static column => IsUnicodeStringColumnType(column.ColumnType),
        LengthAtLeastSql = static (column, min) => $"DATALENGTH({column}) >= {min}",
        LengthAtMostSql = static (column, max) => $"LEN({column} + N'.') - 1 <= {max}",
        StoresNumberAsText = StorageDialect.IsTextStoredNumeric,
        TextStoredNumberIsComparable = false,
        ConstraintNameFor = static (table, column, suffix) => $"CK_{table}_{column}{suffix}",
        UniqueKeyIndexable = static column => {
            if (!column.IsUnique)
                return true;
            if (column.IsColumnTypeDeclared)
                return !IsUnbounded(column.ColumnType);
            if (column.DomainType is "Text" or "String")
                return column.MaxLength is not null;
            return !IsUnbounded(column.ColumnType);
        },
    };

    // Only SQL Server's n-prefixed character types store UTF-16, so DATALENGTH returns 2*code units.
    // varchar/char/text count bytes (and an unknown declared type is not proven UTF-16): fail closed.
    private static bool IsUnicodeStringColumnType(string columnType) {
        var trimmed = columnType.Trim();
        var paren = trimmed.IndexOf('(');
        var baseName = (paren >= 0 ? trimmed[..paren] : trimmed).Trim();
        return string.Equals(baseName, "nvarchar", StringComparison.OrdinalIgnoreCase)
            || string.Equals(baseName, "nchar", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnbounded(string columnType) =>
        string.Equals(columnType, "nvarchar(max)", StringComparison.OrdinalIgnoreCase)
        || string.Equals(columnType, "varbinary(max)", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Registers SQL Server type-map overrides on the given registry.
    /// </summary>
    public static void ApplyTypeMaps(TypeMappingRegistry registry) {
        ArgumentNullException.ThrowIfNull(registry);

        // Character types: SQL Server uses n-prefixed Unicode by default
        registry.OverrideSqlColumnType("Text", "nvarchar(max)");
        registry.OverrideSqlColumnType("String", "nvarchar(max)");

        // Numeric types
        registry.OverrideSqlColumnType("Number", "bigint");
        registry.OverrideSqlColumnType("Int", "bigint");
        registry.OverrideSqlColumnType("Int64", "bigint");
        registry.OverrideSqlColumnType("Int32", "int");
        registry.OverrideSqlColumnType("Boolean", "bit");
        registry.OverrideSqlColumnType("Bool", "bit");
        // No SQL Server decimal(p, s) holds the whole .NET decimal range losslessly; require an
        // explicit column("NAME", "decimal(p, s)") declaration instead of silently rounding.
        registry.RequireDeclaredSqlColumnType("Decimal");

        // Date/time
        registry.OverrideSqlColumnType("DateTime", "datetime2");
        registry.OverrideSqlColumnType("Timestamp", "datetime2");
        registry.OverrideSqlColumnType("Date", "date");
        registry.OverrideSqlColumnType("DateOnly", "date");
        registry.OverrideSqlColumnType("Time", "time");
        registry.OverrideSqlColumnType("TimeOnly", "time");
        // SQL Server time is 00:00-23:59:59.9999999: map the full .NET TimeSpan range to ticks.
        registry.OverrideSqlColumnType("Duration", "bigint");
        registry.OverrideSqlColumnType("TimeSpan", "bigint");

        // Binary
        registry.OverrideSqlColumnType("Binary", "varbinary(max)");

        // Floating-point
        registry.OverrideSqlColumnType("Float", "float");
        registry.OverrideSqlColumnType("Double", "float");

        // Identifier types
        registry.OverrideSqlColumnType("Guid", "uniqueidentifier");
        registry.OverrideSqlColumnType("Uuid", "uniqueidentifier");

        registry.MarkComplete();
    }
}