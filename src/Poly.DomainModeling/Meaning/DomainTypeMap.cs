namespace Poly.DomainModeling.Meaning;

/// <summary>
/// The domain language's word → neutral domain-word map (the neutral prelude vocabulary).
/// Core defaults bind aliases to their canonical neutral domain words; language libraries
/// override a word with its canonical neutral domain word (temporal Date/Time/DateTime/
/// Duration). A target type system spells a bound prelude definition; this map carries no
/// storage (SQL) or CLR slot: storage overrides live in <c>Poly.Extensions.Storage</c> and
/// the CLR prelude lookup is a vocabulary question.
/// </summary>
public sealed class DomainTypeMap {
    private readonly Dictionary<string, string> _overrides = new(StringComparer.OrdinalIgnoreCase);
    private bool _temporal;

    public DomainTypeMap() {
    }

    private DomainTypeMap(DomainTypeMap source) {
        foreach (var pair in source._overrides)
            _overrides[pair.Key] = pair.Value;
        _temporal = source._temporal;
    }

    /// <summary>True when the temporal language words (Date, Time, Duration, Timestamp) are bound.</summary>
    public bool IncludesTemporalMappings => _temporal;

    /// <summary>Records that the temporal language words are bound to their neutral temporal words.</summary>
    internal void MarkTemporal() => _temporal = true;

    /// <summary>Looks up the neutral domain word for a domain word (override or core default).</summary>
    public string Resolve(string domainType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        return _overrides.TryGetValue(domainType, out var word)
            ? word
            : DefaultWord(domainType);
    }

    private static string DefaultWord(string domainType) => domainType switch {
        "Text" or "String" => "Text",
        "Number" or "Int" or "Int64" => "Number",
        "Boolean" or "Bool" => "Boolean",
        "Decimal" => "Decimal",
        "Float" or "Double" => "Float",
        "Guid" or "Uuid" => "Uuid",
        "Binary" => "Binary",
        _ => domainType,
    };

    /// <summary>Registers a per-word neutral domain word. Last call wins.</summary>
    public void Override(string domainType, string targetType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetType);
        _overrides[domainType] = targetType;
    }

    /// <summary>
    /// The target's spelling of the prelude definition a domain word binds, or null when the word
    /// binds no prelude definition or the target spells none. The word's neutral spelling is this
    /// map's answer; how a target writes it is the target's.
    /// </summary>
    public string? TargetSpelling(string domainType, Poly.Introspection.ITypeSystem target) {
        ArgumentException.ThrowIfNullOrWhiteSpace(domainType);
        ArgumentNullException.ThrowIfNull(target);
        var definition = DomainTypeSystem.Bind(this, target, domainType);
        return definition is null ? null : target.Spell(definition);
    }

    public DomainTypeMap Clone() => new(this);
}
