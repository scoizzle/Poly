using System.Text.Json;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;

namespace Poly.Tests.Compilation;

/// <summary>
/// Slice 7b (#1826 / #1868): an in-process port emits a typed interface, fallback implementation,
/// modeled request validation, generated host routes and the shared HTTP contract.
/// </summary>
public sealed class CompositionPortGenerationTests {
    private const string Bff = """
        domain Bff
        uses http

        CheckRequest: public value {
          text: Text length(1, 20)
          count: Number range(0, 5)
        }

        CheckResult: public value {
          ok: Boolean
          domainName: Text
        }

        PolyEngine: public port {
          Check: POST "/api/engine/check" (request: CheckRequest) -> CheckResult
          GetCheck: POST "/api/projects/{projectId}/check" (projectId: Text, request: CheckRequest) -> CheckResult
        }
        """;

    private static WorkspaceCompileResult Compile() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("bff.poly", Bff)]);

    private static string PlanText(WorkspaceCSharpPlan plan, string relativePath) =>
        plan.Files.SingleOrDefault(file => file.RelativePath == relativePath)?.Text ?? "";

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    [Test]
    public async Task Port_EmitsTypedInterfaceFallbackValidationHostRoutesAndContract() {
        var compiled = Compile();
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);

        var ports = PlanText(plan, "Host/CompositionPorts.cs");
        await Assert.That(ports).Contains("public interface IPolyEnginePort");
        await Assert.That(ports).Contains("global::System.Threading.Tasks.Task<global::Poly.Runtime.DomainResult<global::Bff.CheckResult>> CheckAsync(");
        await Assert.That(ports).Contains("GetCheckAsync(string projectId, global::Bff.CheckRequest request");
        await Assert.That(ports).Contains("internal sealed class UnavailablePolyEnginePort : IPolyEnginePort");
        await Assert.That(ports).Contains("global::Poly.Runtime.DomainFailure.MissingHandler(");
        await Assert.That(ports).Contains("Bff.PolyEngine.Check.MissingHandler");
        await Assert.That(ports).Contains("internal static class PolyEnginePortValidation");
        await Assert.That(ports).Contains("request.Text.Length < 1 || request.Text.Length > 20");
        await Assert.That(ports).Contains("request.Count < 0L");
        await Assert.That(ports).Contains("Bff.PolyEngine.Check.text.Length");
        await Assert.That(ports).Contains("Bff.PolyEngine.Check.count.Range");

        var host = PlanText(plan, "Host/CompositionHost.cs");
        await Assert.That(host).Contains(
            "AddSingleton<global::Poly.Generated.Host.IPolyEnginePort, global::Poly.Generated.Host.UnavailablePolyEnginePort>");
        await Assert.That(host).Contains(
            "app.MapPost(\"/api/engine/check\", async ([global::Microsoft.AspNetCore.Mvc.FromBody] global::Bff.CheckRequest? request");
        await Assert.That(host).Contains(
            "app.MapPost(\"/api/projects/{projectId}/check\", async (string projectId, [global::Microsoft.AspNetCore.Mvc.FromBody] global::Bff.CheckRequest? request");
        await Assert.That(host).Contains("PolyEnginePortValidation.ValidateCheck(request)");
        await Assert.That(host).Contains("global::Poly.Generated.Host.ProblemDetailsTransport.FromDomainFailure");
        await Assert.That(host).Contains("port.CheckAsync(request!, ct");
        await Assert.That(host).Contains("port.GetCheckAsync(projectId, request!, ct");
        await Assert.That(host).Contains("return Results.Ok(result.Value);");
        await Assert.That(host).Contains("configureServices?.Invoke(builder.Services);");

        var program = PlanText(plan, "Host/Program.cs");
        await Assert.That(program).Contains("CompositionHost.Run(args);");

        using var operations = JsonDocument.Parse(PlanText(plan, "ApiContract/operations.json"));
        var operation = operations.RootElement.GetProperty("operations").EnumerateArray()
            .Single(candidate => candidate.GetProperty("path").GetString() == "/api/projects/{projectId}/check");
        await Assert.That(operation.GetProperty("method").GetString()).IsEqualTo("POST");
        await Assert.That(operation.GetProperty("request").GetString()).IsEqualTo("CheckRequest");
        await Assert.That(operation.GetProperty("response").GetString()).IsEqualTo("CheckResult");
        var failureCodes = operation.GetProperty("failureCodes").EnumerateArray()
            .Select(code => code.GetString()!).ToList();
        await Assert.That(failureCodes).Contains("Bff.PolyEngine.GetCheck.MissingHandler");
        await Assert.That(failureCodes).Contains("Bff.PolyEngine.GetCheck.Required");
        await Assert.That(failureCodes).Contains("Bff.PolyEngine.GetCheck.text.Length");
        await Assert.That(failureCodes).Contains("Bff.PolyEngine.GetCheck.count.Range");
        var operationId = operation.GetProperty("operationId").GetString();
        await Assert.That(operationId).IsNotNull();
        using var openApi = JsonDocument.Parse(PlanText(plan, "ApiContract/openapi.json"));
        await Assert.That(openApi.RootElement.GetProperty("paths").TryGetProperty(
            "/api/projects/{projectId}/check", out _)).IsTrue();
        var client = PlanText(plan, "ApiClient/ApiClient.g.cs");
        await Assert.That(client).Contains(operationId!);
        await Assert.That(client).Contains("CheckRequest request");
        await Assert.That(client).Contains("CheckResult");
    }
}
