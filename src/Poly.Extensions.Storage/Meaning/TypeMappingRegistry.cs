using Poly.DomainModeling.Meaning;

namespace Poly.Extensions.Storage;

/// <summary>
/// Storage's type-map registry: generic SQL column types plus pack overrides over the neutral
/// domain word map. SQL defaults stay vendor-neutral (varchar, bigint, boolean, …); temporal
/// words add their SQL defaults when the temporal language is loaded; vendor libraries register
/// per-key SQL / CLR overrides (last wins). Raises no edge back into DomainModeling.
/// </summary>
public sealed class TypeMappingRegistry : ICloneable {
    private readonly Dictionary<string, string> _sqlOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _clrOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly DomainTypeMap _words;

    public TypeMappingRegistry(DomainTypeMap? words = null) {
        _words = words ?? new DomainTypeMap();
    }

    private TypeMappingRegistry(TypeMappingRegistry source) {
        _words = source._words.Clone();
        foreach (var pair in source._sqlOverrides)
            _sqlOverrides[pair.Key] = pair.Value;
        foreach (var pair in source._clrOverrides)
            _clrOverrides[pair.Key] = pair.Value;
    }

    public bool HasOverrides => _sqlOverrides.Count > 0 || _clrOverrides.Count > 0;

    /// <summary>The neutral domain word spelling map this registry projects over.</summary>
    public DomainTypeMap Words => _words;

    /// <summary>Looks up the SQL column type for a domain type (override or generic default).</summary>
    public string ToSqlColumnType(string domainType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        if (_sqlOverrides.TryGetValue(domainType, out var sqlType))
            return sqlType;
        if (_words.IncludesTemporalMappings && TemporalSqlDefaults(domainType) is { } temporal)
            return temporal;
        return GenericSqlDefault(domainType);
    }

    /// <summary>Looks up the CLR type name for a domain type (override or neutral word spelling).</summary>
    public string ToClrTypeName(string domainType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        return _clrOverrides.TryGetValue(domainType, out var clrType)
            ? clrType
            : _words.Resolve(domainType);
    }

    /// <summary>Registers a per-key override for SQL column types. Last call wins.</summary>
    public void OverrideSqlColumnType(string domainType, string sqlColumnType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        ArgumentException.ThrowIfNullOrWhiteSpace(sqlColumnType);
        _sqlOverrides[domainType] = sqlColumnType;
    }

    /// <summary>Registers a per-key override for CLR type names. Last call wins.</summary>
    public void OverrideClrTypeName(string domainType, string clrTypeName) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        ArgumentException.ThrowIfNullOrWhiteSpace(clrTypeName);
        _clrOverrides[domainType] = clrTypeName;
    }

    public TypeMappingRegistry Clone() => new(this);

    object ICloneable.Clone() => Clone();

    /// <summary>Generic SQL default for a domain type (D3, vendor-neutral).</summary>
    private static string GenericSqlDefault(string domainType) => domainType switch {
        "Text" or "String" => "varchar",
        "Number" or "Int" or "Int64" => "bigint",
        "Int32" => "integer",
        "Boolean" or "Bool" => "boolean",
        "Decimal" => "decimal",
        "Float" or "Double" => "double precision",
        "Guid" or "Uuid" => "uuid",
        "Binary" => "binary",
        _ => "varchar",
    };

    /// <summary>SQL defaults for temporal words when the temporal language is loaded.</summary>
    private static string? TemporalSqlDefaults(string domainType) => domainType switch {
        "DateTime" or "Timestamp" => "timestamp",
        "Date" or "DateOnly" => "date",
        "Time" or "TimeOnly" => "time",
        "Duration" or "TimeSpan" => "interval",
        _ => null,
    };

    /// <summary>True when the CLR type is a non-nullable value type in C#.</summary>
    public static bool IsNonNullableClrValueType(string clrTypeName) => clrTypeName is
        "int" or "long" or "double" or "decimal" or "float" or "bool"
        or "DateTime" or "DateOnly" or "TimeOnly" or "TimeSpan" or "Guid";

    /// <summary>Static default member on a CLR value type (MinValue / Empty / Zero).</summary>
    public static bool TryDefaultMember(string clrTypeName, out string typeName, out string memberName) {
        switch (clrTypeName) {
            case "DateTime":
                typeName = "DateTime";
                memberName = "MinValue";
                return true;
            case "DateOnly":
                typeName = "DateOnly";
                memberName = "MinValue";
                return true;
            case "TimeOnly":
                typeName = "TimeOnly";
                memberName = "MinValue";
                return true;
            case "TimeSpan":
                typeName = "TimeSpan";
                memberName = "Zero";
                return true;
            case "Guid":
                typeName = "Guid";
                memberName = "Empty";
                return true;
            default:
                typeName = "";
                memberName = "";
                return false;
        }
    }
}
