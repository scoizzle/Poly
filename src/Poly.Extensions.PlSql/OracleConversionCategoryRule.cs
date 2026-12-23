using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql;

/// <summary>
/// PL/SQL's name for a conversion and what it can do to a value, from the types alone. It does not state
/// <see cref="ConversionTraits.UnsoundRegion"/>, which only the front end knows.
/// </summary>
public sealed class OracleConversionCategoryRule : IConversionCategoryRule {
    public (string Category, ConversionTraits Traits) Categorize(ConversionMetadata conversion, ITypeSystem system) {
        ArgumentNullException.ThrowIfNull(conversion);
        ArgumentNullException.ThrowIfNull(system);
        var (source, target) = (conversion.SourceType, conversion.TargetType);
        // PL/SQL's NULL literal has no type; its target decides what it holds, and the front end states no fact for it.
        if (source.Namespace is null && source.Name == "null")
            return ("plsql.null", ConversionTraits.None);
        if (system.IsSame(source, target))
            return (OracleConversionCategories.Identity, ConversionTraits.None);
        return OracleConversions.Find(source, target) is { } entry
            ? (entry.Category, entry.Traits)
            : throw new InvalidOperationException($"PL/SQL has no conversion from '{source.Name}' to '{target.Name}'.");
    }
}
