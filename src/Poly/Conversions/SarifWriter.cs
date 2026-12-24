using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

using Poly.Extensions.Ingestion;

namespace Poly.Hosting.Conversions;

/// <summary>The one SARIF 2.1.0 writer shared by <c>poly conversions</c> and <c>poly analyze</c>.</summary>
internal static class SarifWriter {
    private const string SourceRoot = "SRCROOT";

    private static readonly JsonSerializerOptions _sarif = new(ConversionReport.JsonOptions) {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Writes one run: rules by id, result objects supplied by the caller, and a notification per coverage entry.</summary>
    internal static string Write(
        string root, string producer, IReadOnlyList<string> rules, IEnumerable<object> results,
        IEnumerable<CoverageLedgerEntry> coverage) {
        var run = new {
            tool = new {
                driver = new {
                    name = "poly",
                    rules = rules.Select(static id => new { id }),
                    properties = new { producer },
                },
            },
            invocations = new[] {
                new {
                    executionSuccessful = true,
                    toolExecutionNotifications = coverage.Select(static entry => new {
                        descriptor = new { id = entry.Code },
                        level = entry.Kind == CoverageEntryKind.Excluded ? "note" : "warning",
                        message = Message($"{entry.Kind}: {entry.Construct}"),
                        locations = entry.Document is { } document ? new[] { Location(document, entry.Span, entry.Member) } : null,
                    }),
                },
            },
            originalUriBaseIds = new Dictionary<string, object> { [SourceRoot] = new { uri = BaseUri(root) } },
            columnKind = "utf16CodeUnits",
            results,
        };
        return new JsonObject {
            ["$schema"] = "https://json.schemastore.org/sarif-2.1.0.json",
            ["version"] = "2.1.0",
            ["runs"] = new JsonArray(JsonSerializer.SerializeToNode(run, _sarif)),
        }.ToJsonString(_sarif) + "\n";
    }

    /// <summary>A SARIF message can embed links and placeholders; a name from the source must be neither.</summary>
    internal static object Message(string text) => new {
        text = Printable(text).Replace("](", "\\](", StringComparison.Ordinal).Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal),
    };

    internal static object Location(string document, SourceSpan? span, string? member) => new {
        physicalLocation = new {
            artifactLocation = new { uri = string.Join('/', document.Split('/').Select(Uri.EscapeDataString)), uriBaseId = SourceRoot },
            region = RegionOf(span),
        },
        logicalLocations = member is null ? null : new[] { new { fullyQualifiedName = member } },
    };

    /// <summary>A related provider location: relative to the consumer package root when possible, otherwise its absolute path.</summary>
    internal static object RelatedLocation(FailureProviderReference provider, string consumerRoot) {
        ArgumentNullException.ThrowIfNull(provider);
        string? uri = null;
        if (provider.Document is { } document) {
            var full = Path.GetFullPath(Path.Combine(provider.Root, document));
            var relative = Path.GetRelativePath(consumerRoot, full);
            uri = string.Join('/', relative.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));
        }
        return new {
            physicalLocation = uri is null ? null : new {
                artifactLocation = new { uri, uriBaseId = SourceRoot },
                region = RegionOf(provider.Span),
            },
            logicalLocations = new[] { new { fullyQualifiedName = provider.Member } },
        };
    }

    /// <summary>A related contract-field location: relative to the consumer package root when possible, otherwise its absolute path.</summary>
    internal static object RelatedLocation(DataContractReference reference, string consumerRoot) {
        ArgumentNullException.ThrowIfNull(reference);
        string? uri = null;
        if (reference.Document is { } document) {
            var full = Path.GetFullPath(Path.Combine(reference.Root, document));
            var relative = Path.GetRelativePath(consumerRoot, full);
            uri = string.Join('/', relative.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));
        }
        return new {
            physicalLocation = uri is null ? null : new {
                artifactLocation = new { uri, uriBaseId = SourceRoot },
                region = RegionOf(reference.Span),
            },
            logicalLocations = new[] { new { fullyQualifiedName = reference.Member ?? reference.Identity } },
        };
    }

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

    private static string Printable(string line) => line.Any(IsControl)
        ? string.Concat(line.Select(static character => IsControl(character) ? $"\\u{(int)character:X4}" : character.ToString()))
        : line;

    private static bool IsControl(char character) => char.IsControl(character) || character is '\u2028' or '\u2029';
}
