using System.Text.Json;

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using Poly.Diagnostics;

namespace Poly.Mcp.Surface;

/// <summary>
/// Outermost tool filter: one independent root activity per MCP tool call, named
/// <c>mcp.&lt;tool&gt;</c>, with the tool name, workspace and result counts as tags. Failures
/// (protocol errors and tool envelopes with <c>ok=false</c>) mark the root as an error.
/// </summary>
internal static class TracingCallToolFilter {
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) {
        return async ValueTask<CallToolResult> (context, cancellationToken) => {
            var tool = (context.MatchedPrimitive as McpServerTool)?.ProtocolTool.Name ?? "unknown";
            using var root = PolyTracing.StartRoot("mcp.", tool, "tool.name", tool);
            var span = root.Activity;
            if (span is not null
                && context.Params?.Arguments is { } arguments
                && arguments.TryGetValue("workspace", out var workspace)
                && workspace.ValueKind == JsonValueKind.String
                && workspace.GetString() is { Length: > 0 } workspaceId)
                span.SetTag("workspace", workspaceId);
            try {
                var result = await next(context, cancellationToken).ConfigureAwait(false);
                if (span is not null)
                    TagResult(span, result);
                return result;
            }
            catch (Exception ex) {
                PolyTracing.RecordException(span, ex);
                throw;
            }
        };
    }

    private static void TagResult(System.Diagnostics.Activity span, CallToolResult result) {
        var isError = result.IsError == true;
        span.SetTag("is_error", isError);
        var failed = isError;
        string? errorCodeText = null;
        if (result.StructuredContent is { ValueKind: JsonValueKind.Object } envelope) {
            if (envelope.TryGetProperty("ok", out var ok) && ok.ValueKind is JsonValueKind.True or JsonValueKind.False) {
                var succeeded = ok.GetBoolean();
                span.SetTag("ok", succeeded);
                failed |= !succeeded;
            }
            if (envelope.TryGetProperty("errorCode", out var code) && code.ValueKind == JsonValueKind.String) {
                errorCodeText = code.GetString();
                span.SetTag("error_code", errorCodeText);
            }
            if (envelope.TryGetProperty("findings", out var findings) && findings.ValueKind == JsonValueKind.Array)
                span.SetTag("findings", findings.GetArrayLength());
            if (envelope.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                TagData(span, data);
        }
        if (failed)
            PolyTracing.RecordError(span, errorCodeText is { Length: > 0 } ? errorCodeText : "tool call failed");
    }

    private static void TagData(System.Diagnostics.Activity span, JsonElement data) {
        if (data.TryGetProperty("trace", out var trace) && trace.ValueKind == JsonValueKind.Array)
            span.SetTag("steps", trace.GetArrayLength());
        if (data.TryGetProperty("count", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var countValue))
            span.SetTag("count", countValue);
        if (data.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String)
            span.SetTag("format", format.GetString());
        if (data.TryGetProperty("bytes", out var bytes) && bytes.ValueKind == JsonValueKind.Number && bytes.TryGetInt32(out var byteCount))
            span.SetTag("bytes", byteCount);
    }
}
