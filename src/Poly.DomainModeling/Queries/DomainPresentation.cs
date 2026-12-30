using System.Globalization;

using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;

namespace Poly.DomainModeling.Queries;

/// <summary>
/// Fact formatting shared by the human-facing projections (Markdown report and HTML docs).
/// One place decides requiredness and constraint text so the two documents cannot drift.
/// </summary>
public static class DomainPresentation {
    /// <summary>
    /// The DSL create rule: required unless <c>optional</c>, a <c>default</c> supplies
    /// the value, or the initial stage's entry effect initializes it.
    /// </summary>
    internal static bool IsRequired(Property property, IReadOnlySet<string>? entryAssigned) =>
        !property.Constraints.OfType<OptionalConstraint>().Any()
        && !property.Constraints.OfType<DefaultValueConstraint>().Any()
        && (entryAssigned is null || !entryAssigned.Contains(property.Name));

    /// <summary>The authored type spelling of a type reference: a named constrained type use or
    /// <c>Owner.Property</c> reference when authored, otherwise the canonical type name.</summary>
    public static string TypeReference(DomainTypeReference reference) {
        ArgumentNullException.ThrowIfNull(reference);
        if (reference.NamedType is { } named)
            return named;
        if (reference.ReferenceOwner is { } owner && reference.ReferenceMember is { } member)
            return $"{owner}.{member}";
        return reference.TypeName;
    }

    /// <summary>The property's constraints as DSL text, or null when it has none.</summary>
    public static string? Constraints(Property property) {
        ArgumentNullException.ThrowIfNull(property);
        if (property.Constraints.Count == 0)
            return null;

        return string.Join(", ", property.Constraints.Select(constraint => constraint switch {
            RangeConstraint range => $"range({Bound(range.Minimum)}, {Bound(range.Maximum)})",
            LengthConstraint length => $"length({length.MinLength}, {length.MaxLength})",
            PatternConstraint pattern => $"pattern(\"{StructuralExpressionPrinter.EscapeStringLiteral(pattern.Pattern)}\")",
            DefaultValueConstraint defaultValue => $"default({Expression(defaultValue.Expression)})",
            PrefixedConstraint prefixed => $"prefixed(\"{StructuralExpressionPrinter.EscapeStringLiteral(prefixed.Prefix)}\")",
            UniqueConstraint => "unique",
            OptionalConstraint => "optional",
            RequiredConstraint => "required",
            EqualityConstraint equality => $"equals({LiteralValue(equality.ExpectedValue)})",
            RelationalConstraint => nameof(RelationalConstraint),
        }));
    }

    internal static string Expression(DomainExpression expression) => expression switch {
        Literal literal => LiteralValue(literal.Value),
        PropertyAccess access => access.Name,
        _ => "…",
    };

    internal static string LiteralValue(object? value) => value switch {
        null => "null",
        bool flag => flag ? "true" : "false",
        string text => $"\"{StructuralExpressionPrinter.EscapeStringLiteral(text)}\"",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    private static string Bound(object? value) =>
        value is null ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

    internal static string Cardinality(RelationshipCardinality cardinality) => cardinality switch {
        RelationshipCardinality.OneToOne => "one to one",
        RelationshipCardinality.OneToMany => "one to many",
        RelationshipCardinality.ManyToOne => "many to one",
        RelationshipCardinality.ManyToMany => "many to many",
        _ => cardinality.ToString(),
    };
}