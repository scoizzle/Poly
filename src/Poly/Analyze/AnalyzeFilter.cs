using System.IO.Enumeration;

using Poly.Extensions.Ingestion;
using Poly.Hosting.Conversions;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Contracts;

namespace Poly.Hosting.Analyze;

/// <summary>Which analysis findings are listed. It never changes what the coverage says.</summary>
internal sealed record AnalyzeFilter {
    internal IReadOnlyList<string> FactKinds { get; init; } = [];
    internal IReadOnlyList<string> Kinds { get; init; } = [];
    internal IReadOnlyList<string> Sites { get; init; } = [];
    internal IReadOnlyList<string> Categories { get; init; } = [];
    internal IReadOnlyList<string> Traits { get; init; } = [];
    internal IReadOnlyList<string> Severities { get; init; } = [];
    internal IReadOnlyList<string> Members { get; init; } = [];
    internal IReadOnlyList<string> Paths { get; init; } = [];
    internal IReadOnlyList<string> Consumers { get; init; } = [];
    internal IReadOnlyList<string> Providers { get; init; } = [];
    internal IReadOnlyList<string> Dimensions { get; init; } = [];
    internal IReadOnlyList<string> Tables { get; init; } = [];
    internal IReadOnlyList<string> Columns { get; init; } = [];
    internal bool BoundaryOnly { get; init; }

    internal bool ImplicitOnly { get; init; }
    internal bool Lossy { get; init; }
    internal string? From { get; init; }
    internal string? To { get; init; }

    internal static IReadOnlyList<string> TraitNames { get; } =
        [.. Enum.GetNames<ConversionTraits>().Where(static name => name != nameof(ConversionTraits.None))
            .Concat(Enum.GetNames<FailurePathTraits>().Where(static name => name != nameof(FailurePathTraits.None)))
            .Distinct(StringComparer.Ordinal)];

    internal static IReadOnlyList<string> KindNames { get; } =
        [.. Enum.GetNames<ConversionKind>().Concat(Enum.GetNames<FailurePathKind>())
            .Concat(Enum.GetNames<ContractFieldDifferenceKind>()).Distinct(StringComparer.Ordinal)];

    internal static IReadOnlyList<string> FactKindNames { get; } =
        [AnalysisFactKinds.Conversion, AnalysisFactKinds.FailurePath, AnalysisFactKinds.DataContract];
    internal static IReadOnlyList<string> SeverityNames { get; } = ["warning", "hint", "information"];
    internal static IReadOnlyList<string> DimensionNames { get; } = [.. Enum.GetNames<ContractFieldDimension>()];

    private static readonly HashSet<string> ConversionKinds = new(
        Enum.GetNames<ConversionKind>(), StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ConversionTraitNames = new(
        Enum.GetNames<ConversionTraits>().Where(static name => name != nameof(ConversionTraits.None)),
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ConversionSiteNames = new(StringComparer.Ordinal) {
        ConversionSites.Assignment, ConversionSites.Argument, ConversionSites.Return,
        ConversionSites.Operand, ConversionSites.Initializer, ConversionSites.ForEach, ConversionSites.Cast,
        "out-argument", "sql-into", "sql-set", "sql-insert-value",
        "sql-predicate-column", "sql-predicate-value",
    };

    internal static string? ParseFactKind(string text) =>
        FactKindNames.FirstOrDefault(name => name.Equals(text, StringComparison.OrdinalIgnoreCase));

    internal static string? ParseKind(string text) =>
        KindNames.FirstOrDefault(name => name.Equals(text, StringComparison.OrdinalIgnoreCase));

    internal static string? ParseTrait(string text) =>
        TraitNames.FirstOrDefault(name => name.Equals(text.Replace("-", ""), StringComparison.OrdinalIgnoreCase));

    internal static string? ParseSeverity(string text) =>
        SeverityNames.FirstOrDefault(name => name.Equals(text, StringComparison.OrdinalIgnoreCase));

    internal static string? ParseDimension(string text) =>
        DimensionNames.FirstOrDefault(name => name.Equals(text, StringComparison.OrdinalIgnoreCase));

    /// <summary>True when the caller chose conversions specifically, so only conversion findings can match.</summary>
    internal bool ConversionOnly => ImplicitOnly || Lossy || From is not null || To is not null;

    private bool IsConversionShaped => ConversionOnly
        || (Kinds.Count > 0 && Kinds.All(ConversionKinds.Contains))
        || (Traits.Count > 0 && Traits.All(ConversionTraitNames.Contains))
        || (Sites.Count > 0 && Sites.All(ConversionSiteNames.Contains));

    /// <summary>True when the query asks only for conversions (explicit fact=conversion or conversion-shaped filters).</summary>
    internal bool RequestsOnlyConversions => FactKinds.Count == 0
        ? IsConversionShaped
        : FactKinds.All(static kind => kind == AnalysisFactKinds.Conversion);

    internal bool Matches(AnalysisFinding finding) {
        if (FactKinds.Count > 0 && !FactKinds.Contains(finding.FactKind, StringComparer.Ordinal))
            return false;
        if (ConversionOnly && finding.FactKind != AnalysisFactKinds.Conversion)
            return false;
        var isBoundary = finding.FactKind == AnalysisFactKinds.FailurePath
            && finding.Kind == nameof(FailurePathKind.BoundaryReachability);
        if (BoundaryOnly && !isBoundary)
            return false;
        if (Consumers.Count > 0 && (!isBoundary
            || (finding.Member is not { } member
                || !Consumers.Any(consumer => member == consumer
                    || member.StartsWith(consumer + "(", StringComparison.Ordinal)))
                && (finding.Crossing?.Boundary is null || !Consumers.Contains(finding.Crossing.Boundary, StringComparer.Ordinal))))
            return false;
        if (Providers.Count > 0 && (!isBoundary
            || (finding.Crossing?.Callee is null || !Providers.Contains(finding.Crossing.Callee, StringComparer.Ordinal))
                && (finding.Provider?.Member is null || !Providers.Contains(finding.Provider.Member, StringComparer.Ordinal))))
            return false;
        if (Kinds.Count > 0 && !Kinds.Any(kind => kind.Equals(finding.Kind, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (Sites.Count > 0 && !Sites.Contains(finding.Site, StringComparer.Ordinal))
            return false;
        if (Categories.Count > 0 && !Categories.Any(category => finding.Category is { } actual
            && (actual == category || actual.StartsWith(category + ".", StringComparison.Ordinal))))
            return false;
        if (Traits.Any(trait => !finding.Traits.Any(actual => actual.Equals(trait, StringComparison.OrdinalIgnoreCase))))
            return false;
        if (Severities.Count > 0 && !Severities.Contains(finding.Severity, StringComparer.Ordinal))
            return false;
        if (Members.Count > 0 && (finding.Member is null || !Members.Contains(finding.Member, StringComparer.Ordinal)))
            return false;
        if (Paths.Count > 0 && !Paths.Any(path => MatchesPath(finding.Span.Document, path)))
            return false;
        if (Dimensions.Count > 0 || Tables.Count > 0 || Columns.Count > 0) {
            if (finding.FactKind != AnalysisFactKinds.DataContract)
                return false;
            if (Dimensions.Count > 0 && (finding.ContractDimension is not { } dimension
                || !Dimensions.Any(value => value.Equals(dimension.ToString(), StringComparison.OrdinalIgnoreCase))))
                return false;
            var column = finding.ContractRemote?.Origin.Column ?? finding.ContractLocal?.Origin.Column;
            if (Tables.Count > 0 && (column is null || !Tables.Any(value => MatchesTable(column, value))))
                return false;
            if (Columns.Count > 0 && (column is null
                || !Columns.Any(value => value.Equals(column.Column, StringComparison.OrdinalIgnoreCase))))
                return false;
        }
        if (finding.FactKind != AnalysisFactKinds.Conversion)
            return true;
        if (ImplicitOnly && finding.IsImplicit != true)
            return false;
        if (Lossy && !finding.Traits.Contains("Lossy", StringComparer.Ordinal))
            return false;
        if (From is not null && (finding.SourceType is null || !ConversionFilter.IsType(finding.Language, finding.SourceType, From)))
            return false;
        if (To is not null && (finding.TargetType is null || !ConversionFilter.IsType(finding.Language, finding.TargetType, To)))
            return false;
        return true;
    }

    private static bool MatchesTable(ContractColumnRef column, string table) {
        var qualified = column.Owner is null ? column.Table : $"{column.Owner}.{column.Table}";
        return table.Equals(column.Table, StringComparison.OrdinalIgnoreCase)
            || table.Equals(qualified, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesPath(string document, string pattern) {
        var normalizedDocument = document.Replace('\\', '/');
        var normalizedPattern = pattern.Replace('\\', '/');
        while (normalizedPattern.StartsWith("./", StringComparison.Ordinal))
            normalizedPattern = normalizedPattern[2..];
        if (normalizedPattern.Length == 0)
            return true;
        if (normalizedDocument.Equals(normalizedPattern, StringComparison.OrdinalIgnoreCase))
            return true;
        var prefix = normalizedPattern.EndsWith('/') ? normalizedPattern : normalizedPattern + "/";
        if (normalizedDocument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return true;
        if (normalizedPattern.IndexOfAny(['*', '?']) >= 0) {
            if (FileSystemName.MatchesSimpleExpression(normalizedPattern, normalizedDocument, ignoreCase: true))
                return true;
            var fileName = normalizedDocument[(normalizedDocument.LastIndexOf('/') + 1)..];
            if (FileSystemName.MatchesSimpleExpression(normalizedPattern, fileName, ignoreCase: true))
                return true;
        }
        return false;
    }
}
