using System.Text.Json;
using System.Text.Json.Nodes;

using Poly.Compilation;

namespace Poly.Hosting;

/// <summary>The JSON envelope <c>poly check --format json</c> prints: summary counts and the diagnostics.</summary>
internal static class CheckReport {
    private static readonly JsonSerializerOptions _json = new() {
        WriteIndented = true,
        NewLine = "\n",
    };

    internal static string Json(IReadOnlyList<CompileDiagnostic> diagnostics) {
        var summary = new JsonObject {
            ["total"] = diagnostics.Count,
            ["errors"] = diagnostics.Count(static diagnostic => diagnostic.Severity == Severities.Error),
            ["warnings"] = diagnostics.Count(static diagnostic => diagnostic.Severity == Severities.Warning),
            ["hints"] = diagnostics.Count(static diagnostic => diagnostic.Severity == Severities.Hint),
            ["information"] = diagnostics.Count(static diagnostic => diagnostic.Severity == Severities.Information),
        };
        var report = new JsonObject {
            ["summary"] = summary,
            ["diagnostics"] = DiagnosticFormat.ToJson(diagnostics),
        };
        return report.ToJsonString(_json);
    }
}
