using System.Collections.Frozen;

namespace Poly.DomainModeling.Meaning;

/// <summary>
/// The domain language's word → target type-spelling map (the neutral prelude vocabulary).
/// Core defaults bind the domain words to the target spellings of the prelude definitions;
/// language libraries override a word with its target spelling (temporal Date/DateTime/
/// Duration). This map carries no storage (SQL) or CLR slot: storage overrides live in
/// <c>Poly.Extensions.Storage</c> and the CLR prelude lookup is a vocabulary question.
/// </summary>
public sealed class DomainTypeMap {
    private readonly Dictionary<string, string> _overrides = new(StringComparer.OrdinalIgnoreCase);

    public DomainTypeMap() {
    }

    private DomainTypeMap(DomainTypeMap source) {
        foreach (var pair in source._overrides)
            _overrides[pair.Key] = pair.Value;
    }

    public bool HasOverrides => _overrides.Count > 0;

    /// <summary>True when the temporal language words (Date, Time, Duration, Timestamp) are bound.</summary>
    public bool IncludesTemporalMappings =>
        string.Equals(Resolve("Date"), "DateOnly", StringComparison.Ordinal)
        && string.Equals(Resolve("Time"), "TimeOnly", StringComparison.Ordinal)
        && string.Equals(Resolve("Duration"), "TimeSpan", StringComparison.Ordinal)
        && string.Equals(Resolve("Timestamp"), "DateTime", StringComparison.Ordinal);

    /// <summary>Looks up the target type spelling for a domain word (override or core default).</summary>
    public string Resolve(string domainType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        return _overrides.TryGetValue(domainType, out var spelling)
            ? spelling
            : DefaultSpelling(domainType);
    }

    private static string DefaultSpelling(string domainType) => domainType switch {
        "Text" or "String" => "string",
        "Number" or "Int" or "Int64" => "long",
        "Int32" => "int",
        "Boolean" or "Bool" => "bool",
        "Decimal" => "decimal",
        "Float" or "Double" => "double",
        "Guid" or "Uuid" => "Guid",
        "Binary" => "byte[]",
        _ => domainType,
    };

    /// <summary>Registers a per-word target spelling. Last call wins.</summary>
    public void Override(string domainType, string targetType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetType);
        _overrides[domainType] = targetType;
    }

    /// <summary>
    /// Maps a target spelling to the CLR type of a prelude definition, when that type is one
    /// the domain prelude holds. The prelude's own ground vocabulary, not a language's keywords:
    /// a name a host could resolve but the prelude does not hold (<c>short</c>, <c>Uri</c>) maps
    /// to nothing.
    /// </summary>
    public static bool TryPreludeType(string spelling, out Type type) =>
        PreludeTypes.TryGetValue(spelling, out type!);

    private static readonly FrozenDictionary<string, Type> PreludeTypes = new Dictionary<string, Type>(StringComparer.Ordinal) {
        ["string"] = typeof(string),
        ["long"] = typeof(long),
        ["int"] = typeof(int),
        ["bool"] = typeof(bool),
        ["decimal"] = typeof(decimal),
        ["float"] = typeof(float),
        ["double"] = typeof(double),
        ["Guid"] = typeof(Guid),
        ["byte[]"] = typeof(byte[]),
        ["DateOnly"] = typeof(DateOnly),
        ["DateTime"] = typeof(DateTime),
        ["TimeOnly"] = typeof(TimeOnly),
        ["TimeSpan"] = typeof(TimeSpan),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public DomainTypeMap Clone() => new(this);
}
