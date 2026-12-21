namespace Poly.Extensions.Storage.MySql;

/// <summary>
/// Applies MySQL vendor defaults to explicit domain input builders.
///
/// Type maps follow MySQL conventions / EF Core MySQL provider defaults:
/// <c>Text</c> → <c>longtext</c>, <c>Number</c> → <c>bigint</c>,
/// <c>Boolean</c> → <c>tinyint(1)</c>, <c>DateTime</c> → <c>datetime(6)</c>,
/// etc.
///
/// Load via <c>builder.Load(new MySqlLibrary())</c>.
/// </summary>
public static class MySqlDefaults {
    /// <summary>MySQL's dialect facts: backtick identifiers, LENGTH/CHAR_LENGTH checks, schema-scoped
    /// table-qualified constraint names, and unbounded text/blob not indexable as unique keys.</summary>
    public static StorageDialect Dialect { get; } = new("mysql") {
        IdentifierQuoter = static name => "`" + name.Replace("`", "``", StringComparison.Ordinal) + "`",
        LengthAtLeastSql = static (column, min) => $"LENGTH({column}) >= {min}",
        LengthAtMostSql = static (column, max) => $"CHAR_LENGTH({column}) <= {max}",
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

    private static bool IsUnbounded(string columnType) =>
        string.Equals(columnType, "longtext", StringComparison.OrdinalIgnoreCase)
        || string.Equals(columnType, "mediumtext", StringComparison.OrdinalIgnoreCase)
        || string.Equals(columnType, "text", StringComparison.OrdinalIgnoreCase)
        || string.Equals(columnType, "tinytext", StringComparison.OrdinalIgnoreCase)
        || string.Equals(columnType, "blob", StringComparison.OrdinalIgnoreCase)
        || string.Equals(columnType, "mediumblob", StringComparison.OrdinalIgnoreCase)
        || string.Equals(columnType, "longblob", StringComparison.OrdinalIgnoreCase)
        || string.Equals(columnType, "tinyblob", StringComparison.OrdinalIgnoreCase);

    public static void ApplyTypeMaps(TypeMappingRegistry registry) {
        ArgumentNullException.ThrowIfNull(registry);

        registry.OverrideSqlColumnType("Text", "longtext");
        registry.OverrideSqlColumnType("String", "longtext");

        registry.OverrideSqlColumnType("Number", "bigint");
        registry.OverrideSqlColumnType("Int", "bigint");
        registry.OverrideSqlColumnType("Int64", "bigint");
        registry.OverrideSqlColumnType("Int32", "int");

        registry.OverrideSqlColumnType("Boolean", "tinyint(1)");
        registry.OverrideSqlColumnType("Bool", "tinyint(1)");

        registry.OverrideSqlColumnType("DateTime", "datetime(6)");
        registry.OverrideSqlColumnType("Timestamp", "datetime(6)");
        registry.OverrideSqlColumnType("Date", "date");
        registry.OverrideSqlColumnType("DateOnly", "date");
        registry.OverrideSqlColumnType("Time", "time");
        registry.OverrideSqlColumnType("TimeOnly", "time");
        // MySQL time(6) spans only about ±838 hours; store the full .NET TimeSpan range as ticks.
        registry.OverrideSqlColumnType("Duration", "bigint");
        registry.OverrideSqlColumnType("TimeSpan", "bigint");

        // Domain Float is a 64-bit IEEE double; MySQL float is only 32-bit.
        registry.OverrideSqlColumnType("Float", "double");
        registry.OverrideSqlColumnType("Double", "double");

        registry.OverrideSqlColumnType("Decimal", "decimal(65,30)");

        registry.OverrideSqlColumnType("Guid", "char(36)");
        registry.OverrideSqlColumnType("Uuid", "char(36)");

        registry.OverrideSqlColumnType("Binary", "blob");

        registry.MarkComplete();
    }
}