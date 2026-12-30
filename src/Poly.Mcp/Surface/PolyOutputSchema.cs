using System.Text.Json;

namespace Poly.Mcp.Surface;

/// <summary>
/// Published output schemas for the core outcome tools. Each declares the shared envelope,
/// the tool's own <c>data</c> shape (success and refusal), <c>findings</c>, <c>next</c> and
/// <c>state</c>, kept compact because it counts toward the <c>tools/list</c> budget.
/// </summary>
internal static class PolyOutputSchema {
    private const string EnvelopeStart = """
        {"type":"object","properties":{
          "ok":{"type":"boolean"},
          "summary":{"type":"string"},
          "findings":{"type":"array","items":{"type":"object"}},
          "next":{"type":"array","items":{"type":"string"}},
          "state":{"type":["object","null"],"properties":{"workspace":{"type":"string"},"model":{"type":"string"},"revision":{"type":"integer"},"entities":{"type":"integer"},"instances":{"type":"integer"}}},
          "errorCode":{"type":"string"},
          "data":
        """;

    private const string EnvelopeEnd = """
        },
        "required":["ok","summary","findings","next"]}
        """;

    private const string DefineData = """
        {"type":["object","null"],"properties":{
          "domainName":{"type":"string"},"valid":{"type":"boolean"},"entityCount":{"type":"integer"},
          "relationshipCount":{"type":"integer"},"errorCount":{"type":"integer"},"warningCount":{"type":"integer"},
          "hintCount":{"type":"integer"},"applied":{"type":"boolean"},"spliced":{"type":["string","null"]},
          "instancesCleared":{"type":"integer"},"failedLine":{"type":"integer"},"diagnostics":{"type":"integer"},
          "workspace":{"type":"string"},"domains":{"type":"array","items":{"type":"string"}},"primary":{"type":"string"}}}
        """;

    private const string CheckData = """
        {"type":["object","null"],"properties":{
          "verdict":{"type":"string","enum":["proven","violated","unknown"]},"reason":{"type":["string","null"]},
          "result":{"type":"boolean"},"select":{"type":["string","null"]},"errorCount":{"type":"integer"},
          "warningCount":{"type":"integer"},"hintCount":{"type":"integer"},"hints":{"type":"array","items":{"type":"object"}},
          "unverifiedFindings":{"type":"integer"},"findingsTotal":{"type":"integer"},"truncated":{"type":"boolean"},
          "witness":{"type":["array","null"],"items":{"type":"object"}}}}
        """;

    private const string InspectData = """
        {"type":["object","null"],"description":"Overview, element or refusal detail (reason, candidates, matches).",
         "properties":{"description":{"type":"string"},"path":{"type":"string"},"kind":{"type":"string"},
         "reason":{"type":"string"},"candidates":{"type":"array","items":{"type":"string"}},
         "matches":{"type":"array","items":{"type":"string"}},"partial":{"type":"boolean"}},
         "additionalProperties":true}
        """;

    private const string ExportData = """
        {"type":["object","null"],"properties":{
          "format":{"type":"string"},"bytes":{"type":"integer"},"content":{"type":"string"},"path":{"type":"string"},
          "sha256":{"type":"string"},"omitted":{"type":"array","items":{"type":"string"}},
          "omittedFiles":{"type":"array","items":{"type":"string"}},"directory":{"type":"string"},
          "hasHost":{"type":"boolean"},"command":{"type":"string"},"files":{"type":"array","items":{"type":"string"}},
          "removed":{"type":"array","items":{"type":"string"}}}}
        """;

    private const string SimulateData = """
        {"type":["object","null"],"properties":{
          "trace":{"type":"array","items":{"type":"object"}},
          "count":{"type":"integer"},"failedAt":{"type":["integer","null"]},"domains":{"type":"array","items":{"type":"string"}}}}
        """;

    public static JsonElement For(string tool) {
        var data = tool switch {
            "poly_define" => DefineData,
            "poly_check" => CheckData,
            "poly_inspect" => InspectData,
            "poly_export" => ExportData,
            "poly_simulate" => SimulateData,
            _ => throw new InvalidOperationException($"No output schema is published for tool '{tool}'."),
        };
        return JsonDocument.Parse($"{EnvelopeStart}{data}{EnvelopeEnd}").RootElement.Clone();
    }
}
