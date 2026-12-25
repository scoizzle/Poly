using System.Text.RegularExpressions;

using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Hosting.Conversions;

/// <summary>Which conversions are listed. It never changes what the coverage says.</summary>
internal sealed partial record ConversionFilter {
    internal bool ImplicitOnly { get; init; }
    internal IReadOnlyList<string> Categories { get; init; } = [];
    internal ConversionTraits Traits { get; init; }
    internal IReadOnlyList<string> Sites { get; init; } = [];
    /// <summary>A type's whole spelling, or its family.</summary>
    internal string? From { get; init; }
    internal string? To { get; init; }

    /// <summary>True when the caller chose conversions by what they are, so none of them is noise.</summary>
    internal bool AsksByName => Categories.Count > 0 || Sites.Count > 0 || Traits != ConversionTraits.None;

    internal static IReadOnlyList<string> TraitNames { get; } =
        [.. Enum.GetNames<ConversionTraits>().Where(static name => name != nameof(ConversionTraits.None))];

    internal static ConversionTraits? ParseTrait(string text) =>
        TraitNames.FirstOrDefault(name => name.Equals(text.Replace("-", ""), StringComparison.OrdinalIgnoreCase)) is { } name
            ? Enum.Parse<ConversionTraits>(name)
            : null;

    internal bool Matches(ConversionFact fact) =>
        (!ImplicitOnly || fact.IsImplicit)
        && (fact.Traits & Traits) == Traits
        && (Categories.Count == 0 || Categories.Any(category => fact.Category is { } actual
            && (actual == category || actual.StartsWith(category + ".", StringComparison.Ordinal))))
        && (Sites.Count == 0 || Sites.Contains(fact.Site, StringComparer.Ordinal))
        && (From is null || IsType(fact.Language, fact.SourceType, From))
        && (To is null || IsType(fact.Language, fact.TargetType, To));

    internal static bool IsType(string language, string spelling, string asked) {
        // PL/SQL's type names have no case.
        var comparison = language == PackageInput.PlSql ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return spelling.Equals(asked, comparison) || FamilyOf(language, spelling).Equals(asked, comparison);
    }

    /// <summary>The type without what constrains or constructs it: <c>VARCHAR2</c> of <c>VARCHAR2(10) NOT NULL</c>,
    /// <c>TIMESTAMP WITH TIME ZONE</c> of <c>TIMESTAMP(3) WITH TIME ZONE</c>, <c>List</c> of <c>List&lt;int&gt;</c>.</summary>
    private static string FamilyOf(string language, string spelling) =>
        language == PackageInput.PlSql ? OracleConstraint.Replace(spelling, "")
        : spelling.EndsWith('>') && spelling.IndexOf('<') is > 0 and var arguments ? spelling[..arguments]
        : spelling;

    [GeneratedRegex(@"\([^)]*\)| RANGE \S+| NOT NULL$", RegexOptions.CultureInvariant)]
    private static partial Regex OracleConstraint { get; }
}
