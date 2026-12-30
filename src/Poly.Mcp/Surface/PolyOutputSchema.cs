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
          "findings":{"type":"array"},
          "next":{"type":"array"},
          "state":{"type":["object","null"]},
          "errorCode":{"type":"string"},
          "data":
        """;
    private const string EnvelopeEnd = """
        },
        "required":["ok","summary"]}
        """;

    private const string DefineData = """
        {"type":["object","null"],"properties":{
          "domainName":{"type":"string"},"valid":{"type":"boolean"},"entityCount":{"type":"integer"},
          "relationshipCount":{"type":"integer"},"errorCount":{"type":"integer"},"warningCount":{"type":"integer"},
          "hintCount":{"type":"integer"},"applied":{"type":"array","items":{"type":"object"}},"spliced":{"type":["string","null"]},
          "instancesCleared":{"type":"integer"},"failedLine":{"type":"integer"},"diagnostics":{"type":"integer"},
          "workspace":{"type":"string"},"domains":{"type":"array"},"primary":{"type":"string"}}}
        """;

    private const string CheckData = """
        {"type":["object","null"],"properties":{
          "verdict":{"type":"string","enum":["proven","violated","unknown"]},"reason":{"type":["string","null"]},
          "result":{"type":"boolean"},"select":{"type":["string","null"]},"errorCount":{"type":"integer"},
          "warningCount":{"type":"integer"},"hintCount":{"type":"integer"},"hints":{"type":"array"},
          "unverifiedFindings":{"type":"integer"},"findingsTotal":{"type":"integer"},"truncated":{"type":"boolean"},
          "witness":{"type":["array","null"]}}}
        """;

    private const string InspectData = """
        {"type":["object","null"],"description":"Overview, element or refusal detail; detail=full adds actionWrites, commitGroups and sqlGuardRefusals.",
         "properties":{"description":{"type":"string"},"path":{"type":"string"},"kind":{"type":"string"},
         "reason":{"type":"string"},"candidates":{"type":"array"},
         "matches":{"type":"array"},"partial":{"type":"boolean"},
         "actionWrites":{"type":"array"},"commitGroups":{"type":"array"},
         "sqlGuardRefusals":{"type":"array"}},
         "additionalProperties":true}
        """;

    private const string ExportData = """
        {"type":["object","null"],"properties":{
          "format":{"type":"string"},"bytes":{"type":"integer"},"content":{"type":"string"},"path":{"type":"string"},
          "sha256":{"type":"string"},"omitted":{"type":"array"},
          "omittedFiles":{"type":"array"},"directory":{"type":"string"},
          "hasHost":{"type":"boolean"},"command":{"type":"string"},"files":{"type":"array"},
          "removed":{"type":"array"}}}
        """;

    private const string SimulateData = """
        {"type":["object","null"],"properties":{
          "trace":{"type":"array"},
          "count":{"type":"integer"},"failedAt":{"type":["integer","null"]},"domains":{"type":"array"}}}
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
