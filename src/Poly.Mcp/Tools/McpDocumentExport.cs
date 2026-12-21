using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Queries;
using Poly.Mcp.Sessions;

namespace Poly.Mcp.Tools;

/// <summary>
/// The one MCP door to document exports: produce the domain's catalog through the same
/// fail-closed gate <c>poly build</c> uses and read the named document artifact's text.
/// The MCP tools format their payloads from this text; they never call an exporter directly.
/// </summary>
internal static class McpDocumentExport {
    public static string? Produce(
        McpSessionState state, string sessionId, string type, out DomainToolResponse? failure) {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        failure = null;

        (DomainSession Session, Poly.AbstractSyntax.Analysis.AnalysisResult Analysis) execution;
        try {
            // BOUNDARY: the execution compilation runs the domain's own libraries, so a refusal
            // is reported to the caller with the execution analysis's diagnostics.
            execution = state.Execution;
        }
        catch (Exception ex) {
            failure = ExportFailure(state, sessionId, ex.Message);
            return null;
        }

        var produced = PolyCompiler.Produce(execution.Session, state.Domain, execution.Analysis, "<workspace>");
        if (!produced.Succeeded) {
            var reasons = produced.Diagnostics.Where(d => d.IsError).Select(d => d.Message).ToList();
            failure = new DomainToolResponse(
                Success: false,
                Message: $"Domain export failed: {(reasons.Count > 0 ? reasons[0] : "the domain was refused")}",
                SessionId: sessionId,
                Revision: state.Revision,
                Data: new { error = reasons.FirstOrDefault() },
                Diagnostics: reasons.Take(3).ToList() is { Count: > 0 } top ? top : null,
                Affordances: ["get_domain_analysis", "validate_dsl"]);
            return null;
        }

        var artifact = DocumentExportArtifact.Find(produced.Catalog!, state.Domain.Name, type);
        if (artifact is null) {
            var message = $"The catalog produced no '{type}' document artifact for '{state.Domain.Name}'.";
            failure = new DomainToolResponse(
                Success: false,
                Message: $"Domain export failed: {message}",
                SessionId: sessionId,
                Revision: state.Revision,
                Data: new { error = message },
                Affordances: ["get_domain_analysis", "export_dsl"]);
            return null;
        }
        return DocumentExportArtifact.Text(artifact);
    }

    private static DomainToolResponse ExportFailure(McpSessionState state, string sessionId, string message) {
        var diagnostics = state.ExecutionAnalysisIfCreated?.Diagnostics
            .Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
            .Select(d => d.Message)
            .Take(3)
            .ToList();
        return new DomainToolResponse(
            Success: false,
            Message: $"Domain export failed: {message}",
            SessionId: sessionId,
            Data: new { error = message },
            Diagnostics: diagnostics is { Count: > 0 } ? diagnostics : null,
            Affordances: []);
    }
}
