namespace Poly.DomainModeling.Ontology;

/// <summary>Whether a seed field value is a literal or a reference to another seeded record.</summary>
public enum SeedValueKind {
    Literal,
    Reference,
}

/// <summary>One seed field value: a primitive literal or a reference to a seeded record's natural key.</summary>
public sealed record SeedValue(
    SeedValueKind Kind,
    object? Literal = null,
    string? ReferenceEntity = null,
    IReadOnlyList<object>? ReferenceKey = null);

/// <summary>One field of a seed record.</summary>
public sealed record SeedField(string Name, SeedValue Value);

/// <summary>One seeded entity record: target entity, natural-key fields, and field values.</summary>
public sealed record SeedRecord(
    string Entity,
    IReadOnlyList<string> NaturalKey,
    IReadOnlyList<SeedField> Fields);

/// <summary>A modeled idempotent seed block: records applied in dependency order by natural key.</summary>
public sealed record DomainSeed(
    string Name,
    IReadOnlyList<SeedRecord> Records) {
    /// <summary>Seeds take no visibility mark; a non-private value is rejected by analysis (D7).</summary>
    public Visibility Visibility { get; init; } = Visibility.Private;
}
