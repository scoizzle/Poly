using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Compile;

namespace Poly.DomainModeling.Libraries.Temporal;

/// <summary>Legacy bag type; vocab presence is session Meaning / loaded ids, not analysis.</summary>
public sealed record TemporalVocabularyMetadata : IAnalysisMetadata;

/// <summary>
/// Temporal concepts: Date/Time/DateTime/Duration catalog types (seeded when this
/// library is loaded), clocks, and duration units on existing expression shapes.
/// Product sessions load it implicitly at Load; an explicit <c>uses temporal</c>
/// still resolves. Meaning is session-scoped.
/// </summary>
public sealed class TemporalLibrary : IDomainLibrary {
    public string Id => "temporal";

    public IReadOnlyList<(string Name, PrimitiveSemantics Semantics)> PrimitiveSeeds =>
        TemporalTypeCatalog.Definitions;

    public void Register(SessionBuilder builder) {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ExpressionForms.MarkTemporalVocabularyLoaded();
        builder.ExpressionForms.RegisterIdent("Now", static () => new Now());
        builder.ExpressionForms.RegisterIdent("Today", static () => new Today());
        builder.ExpressionForms.RegisterDurationClaim(ClaimDuration);
        TemporalMeaning.Register(builder.Meaning);
        TemporalTypeMaps.Apply(builder.TypeMaps);
    }

    private static DomainExpression ClaimDuration(long amount, string unit) {
        if (!DurationUnits.TryGetUnit(unit, out var parsed))
            throw new FormatException($"Unknown duration unit '{unit}'.");
        return new Duration(amount, parsed);
    }
}