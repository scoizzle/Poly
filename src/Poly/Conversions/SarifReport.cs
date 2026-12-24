using System.Text.Json.Serialization;

using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Hosting.Conversions;

internal static partial class ConversionReport {
    /// <summary>SARIF 2.1.0: a result for each matched conversion, and a tool notification for each coverage entry.</summary>
    internal static string Sarif(ConversionAnswer answer) {
        var (result, matched) = answer;
        List<string> rules = [.. matched.Select(static fact => fact.Category ?? Uncategorized).Distinct().Order(StringComparer.Ordinal)];
        var results = matched.Select(fact => (object)new {
            ruleId = fact.Category ?? Uncategorized,
            ruleIndex = rules.BinarySearch(fact.Category ?? Uncategorized, StringComparer.Ordinal),
            level = fact.Site == PredicateColumn || fact.Traits.HasFlag(ConversionTraits.MayFail) ? "warning" : "note",
            message = SarifWriter.Message($"{(fact.IsImplicit ? "Implicit" : "Explicit")} conversion from {fact.SourceType} to {fact.TargetType} ({fact.Site})"),
            locations = new[] { SarifWriter.Location(fact.Span.Document, fact.Span, fact.Member) },
            partialFingerprints = new Dictionary<string, string> { ["conversionId/v1"] = fact.Id },
            properties = new { site = fact.Site, traits = TraitsOf(fact) },
        });
        return SarifWriter.Write(result.Package.Root, result.Producer, rules, results, result.Coverage.Entries);
    }
}
