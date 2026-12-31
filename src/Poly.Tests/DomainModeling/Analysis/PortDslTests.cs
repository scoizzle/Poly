using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Dsl;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Slice 7b (#1826 / #1868): in-process port declarations, round-trip printing, composition-only
/// validation, scalar path bindings, local value request/result types and duplicate route refusal.
/// </summary>
public sealed class PortDslTests {
    private const string Bff = """
        domain Bff
        uses http

        CheckRequest: public value {
          text: Text length(1, 20)
        }

        CheckResult: public value {
          ok: Boolean
        }

        PolyEngine: public port {
          Check: POST "/api/engine/check" (request: CheckRequest) -> CheckResult
          GetCheck: POST "/api/projects/{projectId}/check" (projectId: Text, request: CheckRequest) -> CheckResult
        }
        """;

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Analyze([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static CompileResult File(WorkspaceCompileResult result, string name) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == name);

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    private static IReadOnlyList<string> ErrorCodes(WorkspaceCompileResult result) =>
        [.. File(result, "bff.poly").Diagnostics.Where(diagnostic => diagnostic.IsError).Select(diagnostic => diagnostic.Code)];

    [Test]
    public async Task Port_RoundTripsModelAndPrinter() {
        var analyzed = Compile(("bff.poly", Bff));
        await Assert.That(analyzed.Succeeded).IsTrue().Because(Diagnostics(analyzed));
        var domain = File(analyzed, "bff.poly").Domain!;
        await Assert.That(domain.Ports.Count).IsEqualTo(1);
        var port = domain.Ports.Single();
        await Assert.That(port.Name).IsEqualTo("PolyEngine");
        await Assert.That(port.Visibility).IsEqualTo(Visibility.Public);
        await Assert.That(port.Operations.Select(operation => operation.Name).ToList())
            .IsEquivalentTo(new[] { "Check", "GetCheck" });
        await Assert.That(port.Operations[1].Parameters.Select(parameter => parameter.Name).ToList())
            .IsEquivalentTo(new[] { "projectId", "request" });
        await Assert.That(port.Operations[1].ResultType.TypeName).IsEqualTo("CheckResult");

        var printed = new DomainDslPrinter().Print(domain);
        await Assert.That(printed).Contains("PolyEngine: public port {");
        await Assert.That(printed).Contains("  Check: POST \"/api/engine/check\" (request: CheckRequest) -> CheckResult");
        await Assert.That(printed).Contains(
            "  GetCheck: POST \"/api/projects/{projectId}/check\" (projectId: Text, request: CheckRequest) -> CheckResult");
        var reparsed = Compile(("bff.poly", printed));
        await Assert.That(reparsed.Succeeded).IsTrue().Because(Diagnostics(reparsed));
        var again = File(reparsed, "bff.poly").Domain!.Ports.Single();
        await Assert.That(again.Operations.Count).IsEqualTo(port.Operations.Count);
        await Assert.That(again.Operations[1].Path).IsEqualTo(port.Operations[1].Path);
    }

    [Test]
    public async Task Port_FailClosedStorageMissingHttpAndInvalidShapes() {
        const string storageBff = """
            domain Bff
            uses sqlite
            uses http
            Request: public value { text: Text }
            Result: public value { ok: Boolean }
            Engine: public port {
              Check: POST "/api/check" (request: Request) -> Result
            }
            """;
        var storage = Compile(("bff.poly", storageBff));
        await Assert.That(ErrorCodes(storage)).Contains(DomainModelDiagnosticCodes.PortInvalid);

        const string noHttp = """
            domain Bff
            Request: public value { text: Text }
            Result: public value { ok: Boolean }
            Engine: public port {
              Check: POST "/api/check" (request: Request) -> Result
            }
            """;
        var missingHttp = Compile(("bff.poly", noHttp));
        await Assert.That(ErrorCodes(missingHttp)).Contains(DomainModelDiagnosticCodes.PortInvalid);

        const string badShape = """
            domain Bff
            uses http
            Request: public value { text: Text }
            Result: public value { ok: Boolean }
            Engine: public port {
              Check: POST "/api/check/{missing}" (projectId: Text, request: Request, other: Result) -> Request
            }
            """;
        var bad = Compile(("bff.poly", badShape));
        var codes = ErrorCodes(bad);
        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.PortInvalidParameter);
        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.PortUnsupportedType);
    }

    [Test]
    public async Task Port_DuplicateRouteAcrossDomains_IsRefused() {
        const string alpha = """
            domain Alpha
            uses http
            Request: public value { text: Text }
            Result: public value { ok: Boolean }
            Engine: public port {
              Check: POST "/api/engine/check" (request: Request) -> Result
            }
            """;
        const string beta = """
            domain Beta
            uses http
            Request: public value { text: Text }
            Result: public value { ok: Boolean }
            Engine2: public port {
              Check: POST "/api/engine/check" (request: Request) -> Result
            }
            """;
        var compiled = Compile(("alpha.poly", alpha), ("beta.poly", beta));
        await Assert.That(compiled.Succeeded).IsFalse();
        await Assert.That(compiled.Diagnostics.Count(diagnostic => diagnostic.Code == "DSL0004")).IsEqualTo(2);
    }

    [Test]
    public async Task Port_ContractManifestOpenApiAndClient_CarryModeledOperation() {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("bff.poly", Bff)]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var operationsText = plan.Files.Single(file => file.RelativePath == "ApiContract/operations.json").Text;
        using var operations = System.Text.Json.JsonDocument.Parse(operationsText);
        var operation = operations.RootElement.GetProperty("operations").EnumerateArray()
            .Single(candidate => candidate.GetProperty("path").GetString() == "/api/projects/{projectId}/check");
        await Assert.That(operation.GetProperty("method").GetString()).IsEqualTo("POST");
        await Assert.That(operation.GetProperty("request").GetString()).IsEqualTo("CheckRequest");
        await Assert.That(operation.GetProperty("response").GetString()).IsEqualTo("CheckResult");
        await Assert.That(operation.GetProperty("pathParameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString()!).ToList())
            .IsEquivalentTo(new[] { "projectId" });
        var client = plan.Files.Single(file => file.RelativePath == "ApiClient/ApiClient.g.cs").Text;
        await Assert.That(client).Contains("CheckRequest request");
        await Assert.That(client).Contains("CheckResult");
    }

    [Test]
    public async Task Port_DuplicatePortNamesAcrossDomainsAndUnsupportedConstraint_FailClosed() {
        const string alpha = """
            domain Alpha
            uses http
            Request: public value { text: Text }
            Result: public value { ok: Boolean }
            Engine: public port {
              Check: POST "/api/alpha/check" (request: Request) -> Result
            }
            """;
        const string beta = """
            domain Beta
            uses http
            Request: public value { text: Text }
            Result: public value { ok: Boolean }
            Engine: public port {
              Check: POST "/api/beta/check" (request: Request) -> Result
            }
            """;
        var duplicate = Compile(("alpha.poly", alpha), ("beta.poly", beta));
        await Assert.That(duplicate.Succeeded).IsFalse();
        await Assert.That(duplicate.Diagnostics.Count(diagnostic => diagnostic.Code == "DSL0004")).IsEqualTo(2);

        const string unsupported = """
            domain Bff
            uses http
            Request: public value {
              code: Text equals("A")
            }
            Result: public value { ok: Boolean }
            Engine: public port {
              Check: POST "/api/check" (request: Request) -> Result
            }
            """;
        var refused = Compile(("bff.poly", unsupported));
        await Assert.That(ErrorCodes(refused)).Contains(DomainModelDiagnosticCodes.PortUnsupportedConstraint);
    }

    [Test]
    public async Task Port_PatternUsesSharedEndAnchor_AndNamedPortTypeStillParses() {
        const string Bff = """
            domain Bff
            uses http
            Request: public value {
              text: Text pattern("^[A-Z]+")
            }
            Result: public value { ok: Boolean }
            Engine: public port {
              Check: POST "/api/check" (request: Request) -> Result
            }
            port: public Text
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("bff.poly", Bff)]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var ports = plan.Files.Single(file => file.RelativePath == "Host/CompositionPorts.cs").Text;
        await Assert.That(ports).Contains("^[A-Z]+");
        var host = plan.Files.Single(file => file.RelativePath == "Host/CompositionHost.cs").Text;
        await Assert.That(host).Contains("CheckAsync(request!, ct");
    }
}
