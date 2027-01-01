using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Ontology;

/// <summary>
/// A named failure-message catalog (#1982): <c>Messages: messages { locale "en" … }</c>. Its entries are
/// templates per culture; the catalog never names a file format. The default culture is
/// <see cref="Locale"/>; other cultures fall back to their parent culture, then to it.
/// </summary>
public sealed record MessageCatalog(string Name, string Locale, IReadOnlyList<MessageCatalogEntry> Entries) {
    /// <summary>Where the declaration head was written, for positioned diagnostics.</summary>
    public SourceLocation? Location { get; init; }

    /// <summary>The cultures that have at least one entry, the locale first, then in authored order.</summary>
    public IEnumerable<string> Cultures =>
        new[] { Locale }.Concat(Entries.Select(entry => entry.Culture ?? Locale))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    public bool Equals(MessageCatalog? other) =>
        other is not null
        && string.Equals(Name, other.Name, StringComparison.Ordinal)
        && string.Equals(Locale, other.Locale, StringComparison.Ordinal)
        && Entries.SequenceEqual(other.Entries);

    public override int GetHashCode() => HashCode.Combine(Name, Locale, Entries.Count);
}

/// <summary>
/// One catalog entry: a message template for <see cref="Key"/> (a dotted key or failure code), or, when
/// <see cref="Title"/> is set, the ProblemDetails title for that failure kind. A null
/// <see cref="Culture"/> is the catalog's locale.
/// </summary>
public sealed record MessageCatalogEntry(string? Culture, string Key, MessageTemplate Template, bool Title = false) {
    /// <summary>Where the entry key was written, for positioned diagnostics.</summary>
    public SourceLocation? Location { get; init; }

    public bool Equals(MessageCatalogEntry? other) =>
        other is not null
        && string.Equals(Culture, other.Culture, StringComparison.Ordinal)
        && string.Equals(Key, other.Key, StringComparison.Ordinal)
        && Template.Equals(other.Template)
        && Title == other.Title;

    public override int GetHashCode() => HashCode.Combine(Culture, Key, Template, Title);
}
