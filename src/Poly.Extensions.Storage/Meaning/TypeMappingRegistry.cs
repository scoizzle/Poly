using Poly.DomainModeling.Meaning;
using Poly.Introspection;

namespace Poly.Extensions.Storage;

/// <summary>
/// Storage's type-map registry: generic SQL column types plus pack overrides over the neutral
/// domain word map. SQL defaults stay vendor-neutral (varchar, bigint, boolean, …); temporal
/// words add their SQL defaults when the temporal language is loaded; vendor libraries register
/// per-key SQL / CLR overrides (last wins). Raises no edge back into DomainModeling.
/// </summary>
public sealed class TypeMappingRegistry : ICloneable, IDomainTypeSpelling {
    private readonly Dictionary<string, string> _sqlOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _clrOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _declaredTypeRequired = new(StringComparer.OrdinalIgnoreCase);
    private readonly DomainTypeMap _words;
    private readonly ITypeSystem? _target;
    private bool _complete;

    /// <summary>A registry over the neutral word map; <paramref name="target"/> supplies CLR spellings. A
    /// target that spells no definition, or no target, falls back to the host CLR spellings the neutral word names.</summary>
    public TypeMappingRegistry(DomainTypeMap? words = null, ITypeSystem? target = null) {
        _words = words ?? new DomainTypeMap();
        _target = target;
    }

    private TypeMappingRegistry(TypeMappingRegistry source) {
        _words = source._words.Clone();
        _target = source._target;
        foreach (var pair in source._sqlOverrides)
            _sqlOverrides[pair.Key] = pair.Value;
        foreach (var pair in source._clrOverrides)
            _clrOverrides[pair.Key] = pair.Value;
        foreach (var domainType in source._declaredTypeRequired)
            _declaredTypeRequired.Add(domainType);
        _complete = source._complete;
    }

    public bool HasOverrides => _sqlOverrides.Count > 0 || _clrOverrides.Count > 0;

    /// <summary>The neutral domain word spelling map this registry projects over.</summary>
    public DomainTypeMap Words => _words;

    /// <summary>Looks up the SQL column type for a domain type (override, generic default, or fail closed when the map is complete).</summary>
    public string ToSqlColumnType(string domainType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        if (_sqlOverrides.TryGetValue(domainType, out var sqlType))
            return sqlType;
        if (_declaredTypeRequired.Contains(domainType))
            throw new InvalidOperationException(
                $"The storage type map requires a declared column type for domain type '{domainType}'.");
        if (_complete)
            throw new InvalidOperationException(
                $"The complete storage type map has no SQL column type for domain type '{domainType}'.");
        if (_words.IncludesTemporalMappings && TemporalSqlDefaults(domainType) is { } temporal)
            return temporal;
        return GenericSqlDefault(domainType);
    }

    /// <summary>Looks up the CLR type name for a domain type (override, target spelling, or host fallback).</summary>
    public string ToClrTypeName(string domainType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        if (_clrOverrides.TryGetValue(domainType, out var clrType))
            return clrType;
        if (_target is not null && _words.TargetSpelling(domainType, _target) is { } spelled)
            return spelled;
        return LegacyClrDefault(domainType);
    }

    /// <summary>
    /// The permanent no-target fallback: the host CLR spelling a session with no target type system
    /// keeps for master parity (also used when a target spells no definition). It is a named rule,
    /// not a second spelling table: a target that spells a definition answers before this is reached.
    /// </summary>
    private string LegacyClrDefault(string domainType) {
        var word = _words.Resolve(domainType);
        if (_words.IncludesTemporalMappings) {
            switch (word) {
                case "DateTime": return "DateTime";
                case "Date": return "DateOnly";
                case "Time": return "TimeOnly";
                case "Duration": return "TimeSpan";
            }
        }
        return word switch {
            "Text" => "string",
            "Number" => "long",
            "Int32" => "int",
            "Boolean" => "bool",
            "Decimal" => "decimal",
            "Float" => "double",
            "Uuid" => "Guid",
            "Binary" => "byte[]",
            _ => word,
        };
    }

    /// <summary>Registers a per-key override for SQL column types. Last call wins.</summary>
    public void OverrideSqlColumnType(string domainType, string sqlColumnType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        ArgumentException.ThrowIfNullOrWhiteSpace(sqlColumnType);
        _sqlOverrides[domainType] = sqlColumnType;
    }

    /// <summary>
    /// Marks a domain type as requiring an explicit <c>column("NAME", "TYPE")</c> declaration on this
    /// dialect: no default SQL type holds the primitive's value range losslessly.
    /// </summary>
    public void RequireDeclaredSqlColumnType(string domainType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        _declaredTypeRequired.Add(domainType);
    }

    /// <summary>True when <paramref name="domainType"/> requires a declared column type on this dialect.</summary>
    public bool RequiresDeclaredSqlColumnType(string domainType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        return _declaredTypeRequired.Contains(domainType);
    }

    /// <summary>Registers a per-key override for CLR type names. Last call wins.</summary>
    public void OverrideClrTypeName(string domainType, string clrTypeName) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        ArgumentException.ThrowIfNullOrWhiteSpace(clrTypeName);
        _clrOverrides[domainType] = clrTypeName;
    }

    /// <summary>
    /// Seals the SQL column type map: after this, a domain type with no explicit override fails
    /// closed instead of falling back to generic or temporal SQL defaults. Vendor defaults call it
    /// after registering every word they map.
    /// </summary>
    public void MarkComplete() => _complete = true;

    /// <summary>The host spelling of a domain word for a session whose target spells none (the no-target fallback).</summary>
    string IDomainTypeSpelling.Spell(string domainType) => ToClrTypeName(domainType);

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
