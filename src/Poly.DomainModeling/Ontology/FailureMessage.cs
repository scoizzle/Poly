using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Ontology;

/// <summary>
/// The message a failing guard or policy shows (#1982), written as its <c>or</c> tail: an inline
/// template (<c>or "Amount must be positive, got {amount}"</c>) or a catalog reference
/// (<c>or Messages</c>, keyed by the failure code, or <c>or Messages.orders.invalidAmount</c>).
/// </summary>
/// <param name="Template">The inline template, or null for a catalog reference.</param>
/// <param name="Catalog">The referenced <see cref="MessageCatalog"/> name, or null for an inline template.</param>
/// <param name="Key">The catalog key, or null to key the catalog by the failure code.</param>
public sealed record FailureMessage(MessageTemplate? Template, string? Catalog = null, string? Key = null) {
    /// <summary>
    /// The values this failure captures, one per distinct placeholder of every template that can render
    /// it (the inline template, or the catalog's entries for its key in every culture), in name order.
    /// Each value is a path expression in the guard's scope, so analysis binds it like the guard itself.
    /// </summary>
    public IReadOnlyList<FailureMessageArgument> Arguments { get; init; } = [];

    /// <summary>Where the <c>or</c> tail was written, for positioned diagnostics.</summary>
    public SourceLocation? Location { get; init; }

    public bool Equals(FailureMessage? other) =>
        other is not null
        && Equals(Template, other.Template)
        && string.Equals(Catalog, other.Catalog, StringComparison.Ordinal)
        && string.Equals(Key, other.Key, StringComparison.Ordinal)
        && Arguments.SequenceEqual(other.Arguments);

    public override int GetHashCode() => HashCode.Combine(Template, Catalog, Key, Arguments.Count);
}

/// <summary>One captured placeholder value: <paramref name="Name"/> is the placeholder path, <paramref name="Value"/>
/// the path expression that reads it.</summary>
public sealed record FailureMessageArgument(string Name, DomainExpression Value);
