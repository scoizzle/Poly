using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Hosting.Conversions;

internal static partial class ConversionReport {
    private const string SourceRoot = "SRCROOT";

    private static readonly JsonSerializerOptions _sarif = new(JsonOptions) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>SARIF 2.1.0: a result for each matched conversion, and a tool notification for each coverage entry.</summary>
    internal static string Sarif(ConversionAnswer answer) {
        var (result, matched) = answer;
        List<string> rules = [.. matched.Select(static fact => fact.Category ?? Uncategorized).Distinct().Order(StringComparer.Ordinal)];
        var run = new {
            tool = new {
                driver = new {
                    name = "poly",
                    rules = rules.Select(static id => new { id }),
                    properties = new { producer = result.Producer },
                },
            },
            invocations = new[] {
                new {
                    executionSuccessful = true,
                    toolExecutionNotifications = result.Coverage.Entries.Select(static entry => new {
                        descriptor = new { id = entry.Code },
                        level = entry.Kind == CoverageEntryKind.Excluded ? "note" : "warning",
                        message = Message($"{entry.Kind}: {entry.Construct}"),
                        locations = entry.Document is { } document ? new[] { Location(document, entry.Span, entry.Member) } : null,
                    }),
                },
            },
            originalUriBaseIds = new Dictionary<string, object> { [SourceRoot] = new { uri = BaseUri(result.Package.Root) } },
            columnKind = "utf16CodeUnits",
            results = matched.Select(fact => new {
                ruleId = fact.Category ?? Uncategorized,
                ruleIndex = rules.BinarySearch(fact.Category ?? Uncategorized, StringComparer.Ordinal),
                level = fact.Site == PredicateColumn || fact.Traits.HasFlag(ConversionTraits.MayFail) ? "warning" : "note",
                message = Message($"{(fact.IsImplicit ? "Implicit" : "Explicit")} conversion from {fact.SourceType} to {fact.TargetType} ({fact.Site})"),
                locations = new[] { Location(fact.Span.Document, fact.Span, fact.Member) },
                partialFingerprints = new Dictionary<string, string> { ["conversionId/v1"] = fact.Id },
                properties = new { site = fact.Site, traits = TraitsOf(fact) },
            }),
        };
        return new JsonObject {
            ["$schema"] = "https://json.schemastore.org/sarif-2.1.0.json",
            ["version"] = "2.1.0",
            ["runs"] = new JsonArray(JsonSerializer.SerializeToNode(run, _sarif)),
        }.ToJsonString(_sarif) + "\n";
    }

    /// <summary>A SARIF message can embed links and placeholders; a name from the source must be neither.</summary>
    private static object Message(string text) => new {
        text = Printable(text).Replace("](", "\\](", StringComparison.Ordinal).Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal),
    };

    private static object Location(string document, SourceSpan? span, string? member) => new {
        physicalLocation = new {
            artifactLocation = new { uri = string.Join('/', document.Split('/').Select(Uri.EscapeDataString)), uriBaseId = SourceRoot },
            region = RegionOf(span),
        },
        logicalLocations = member is null ? null : new[] { new { fullyQualifiedName = member } },
    };

    private static object? RegionOf(SourceSpan? span) => span switch {
        null => null,
        SourceRange range => new { byteOffset = range.Offset, byteLength = range.Length },
        _ => new { startLine = span.Line, startColumn = span.Column, endLine = span.EndLine, endColumn = span.EndColumn },
    };

    /// <summary>The root as a <c>file</c> URI that ends in a slash, which SARIF needs of a base. Not by <see cref="Uri"/>, which
    /// takes a directory named <c>%41</c> for one that is already escaped.</summary>
    private static string BaseUri(string root) {
        var path = Path.TrimEndingDirectorySeparator(root).Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/');
        var drive = Path.GetPathRoot(root)!.Contains(':', StringComparison.Ordinal);
        var escaped = string.Join('/', path.Split('/').Select((segment, i) => drive && i == 0 ? segment : Uri.EscapeDataString(segment)));
        return (drive ? "file:///" : path.StartsWith("//", StringComparison.Ordinal) ? "file:" : "file://") + escaped + "/";
    }
}
