using System.Text.Json;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;

namespace Poly.Tests.Compilation;

/// <summary>
/// Slice 3 (#1826 / #1862): a routed composition action with a PUT route, value request and view
/// response emits one shared-transaction Host handler, a Write contract manifest/OpenAPI/client,
/// and keeps the composition domain project a library.
/// </summary>
public sealed class CompositionActionGenerationTests {
    private const string Authoring = """
        domain Authoring
        uses sqlite

        public entity Document key(Id) {
          Id: Text
          Title: Text length(1, 80)
          public action Rename (title: Text) { assign Title to title }
        }
        """;

    private const string Zeta = """
        domain Zeta
        uses sqlite

        public entity Counter key(Id) {
          Id: Text
          Total: Number default(0)
          public action Bump { assign Total to Total + 1 }
        }
        """;

    private const string Bff = """
        domain Bff
        uses authoring
        uses zeta
        uses http

        public DraftView: view (docId: Document.Id) {
          route GET "/api/documents/{docId}/draft"
          notFoundNull "bff.draft_not_found"
          document: Document where Id == docId
          id: document.Id
          title: document.Title
        }

        public value SaveRequest {
          text: Document.Title
        }

        Ops: entity {
          doc: Document
          counter: Counter
          Save: action (request: SaveRequest) -> DraftView {
            route PUT "/api/documents/{docId}/counters/{counterId}/save"
            invoke doc.Rename(title: request.text)
            invoke counter.Bump
          }
        }
        """;

    private static WorkspaceCompileResult Compile() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("authoring.poly", Authoring),
                new WorkspaceDocument("zeta.poly", Zeta),
                new WorkspaceDocument("bff.poly", Bff),
            ]);

    private static string PlanText(WorkspaceCSharpPlan plan, string relativePath) =>
        plan.Files.SingleOrDefault(file => file.RelativePath == relativePath)?.Text ?? "";

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    [Test]
    public async Task Compile_RoutedCompositionAction_EmitsHostTransactionAndSharedContract() {
        var compiled = Compile();
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var program = PlanText(plan, "Host/Program.cs");
        await Assert.That(program).Contains(
            "MapPut(\"/api/documents/{docId}/counters/{counterId}/save\"");
        await Assert.That(program).Contains("composition.SaveAsync(docId, counterId, request, ct)");
        await Assert.That(program).Contains("if (!result.IsSuccess)");
        await Assert.That(program).Contains("FailureProblem(result.Error!)");
        await Assert.That(program).Contains("AsNoTracking()");
        await Assert.That(program).Contains("AddDbContextFactory<global::Authoring.AuthoringDbContext>");
        await Assert.That(program).Contains("AddDbContextFactory<global::Zeta.ZetaDbContext>");
        await Assert.That(program).Contains("AddTransient<global::Poly.Generated.Host.BffComposition>");

        var composition = PlanText(plan, "Host/WorkspaceComposition.cs");
        await Assert.That(composition).Contains("WorkspaceTransactionScope.Enter");
        await Assert.That(composition).Contains("BeginTransactionAsync");
        await Assert.That(composition).Contains("CommitAsync");
        await Assert.That(composition).Contains("RollbackQuietlyAsync");
        await Assert.That(composition).Contains("var __created =");
        await Assert.That(composition).Contains("if (!__created.IsSuccess)");
        await Assert.That(composition).Contains("return DomainResult.Failure(__created.Error!);");

        var operationsText = PlanText(plan, "ApiContract/operations.json");
        using var operations = JsonDocument.Parse(operationsText);
        var put = operations.RootElement.GetProperty("operations").EnumerateArray()
            .Single(operation => operation.GetProperty("method").GetString() == "PUT"
                && operation.GetProperty("path").GetString()
                    == "/api/documents/{docId}/counters/{counterId}/save");
        var operationId = put.GetProperty("operationId").GetString();
        await Assert.That(operationId).IsNotNull();
        await Assert.That(put.GetProperty("request").GetString()).IsEqualTo("SaveRequest");
        await Assert.That(put.GetProperty("response").GetString()).IsEqualTo("DraftView?");
        await Assert.That(put.GetProperty("successStatus").GetInt32()).IsEqualTo(200);
        await Assert.That(put.GetProperty("pathParameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString()!).ToList())
            .IsEquivalentTo(new[] { "docId", "counterId" });

        var saveRequestType = operations.RootElement.GetProperty("types").EnumerateArray()
            .Single(type => type.GetProperty("name").GetString() == "SaveRequest");
        var textProperty = saveRequestType.GetProperty("properties").EnumerateArray()
            .Single(property => property.GetProperty("name").GetString() == "text");
        await Assert.That(textProperty.GetProperty("type").GetString()).IsEqualTo("string");
        var constraints = textProperty.GetProperty("constraints");
        await Assert.That(constraints.GetProperty("minLength").GetInt32()).IsEqualTo(1);
        await Assert.That(constraints.GetProperty("maxLength").GetInt32()).IsEqualTo(80);

        using var openApi = JsonDocument.Parse(PlanText(plan, "ApiContract/openapi.json"));
        var pathItem = openApi.RootElement.GetProperty("paths")
            .GetProperty("/api/documents/{docId}/counters/{counterId}/save")
            .GetProperty("put");
        await Assert.That(pathItem.GetProperty("operationId").GetString()).IsEqualTo(operationId);
        var requestSchema = pathItem.GetProperty("requestBody").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");
        await Assert.That(requestSchema.GetProperty("$ref").GetString())
            .IsEqualTo("#/components/schemas/SaveRequest");
        var responseSchema = pathItem.GetProperty("responses").GetProperty("200")
            .GetProperty("content").GetProperty("application/json").GetProperty("schema");
        await Assert.That(responseSchema.TryGetProperty("anyOf", out _)).IsTrue();
        var saveSchema = openApi.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty("SaveRequest");
        await Assert.That(saveSchema.GetProperty("properties").GetProperty("text")
            .GetProperty("minLength").GetInt32()).IsEqualTo(1);

        var client = PlanText(plan, "ApiClient/ApiClient.g.cs");
        await Assert.That(client).Contains(operationId!);
        await Assert.That(client).Contains("global::System.Net.Http.HttpMethod.Put");
        await Assert.That(client).Contains("SaveRequest request");
        var contracts = PlanText(plan, "ApiClient/ApiContracts.g.cs");
        await Assert.That(contracts).Contains("public sealed record SaveRequest");
        await Assert.That(contracts).Contains("public sealed record DraftView");

        var bff = compiled.Documents.Single(document =>
            string.Equals(document.DomainName, "Bff", StringComparison.Ordinal));
        var planned = ProjectOutput.Plan(bff, HostingTestSupport.TempDir());
        var output = planned switch {
            ProjectOutput plannedOutput => plannedOutput,
            ProjectOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
            _ => throw new InvalidOperationException("Unexpected output plan."),
        };
        await Assert.That(output.HasHost).IsFalse();
        await Assert.That(output.Command).StartsWith("dotnet build");
    }

    [Test]
    public async Task Compile_EnumPathParameterAndDerivedKeyConstraints_AreInSharedContract() {
        const string boundedAuthoring = """
            domain Authoring
            uses sqlite

            public enum Mode { Fast, Safe }

            public entity Document key(Id) {
              Id: Text length(1, 8)
              Title: Text
            }
            """;
        const string enumBff = """
            domain Bff
            uses authoring
            uses http

            Ops: entity {
              doc: Document
              Touch: action (mode: Mode, title: Document.Title) {
                route POST "/api/documents/{docId}/{mode}"
              }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("authoring.poly", boundedAuthoring),
                new WorkspaceDocument("bff.poly", enumBff),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        using var operations = JsonDocument.Parse(PlanText(plan, "ApiContract/operations.json"));
        await Assert.That(operations.RootElement.GetProperty("types").EnumerateArray()
            .Any(type => type.GetProperty("name").GetString() == "Mode"
                && type.GetProperty("kind").GetString() == "enum")).IsTrue();
        var operation = operations.RootElement.GetProperty("operations").EnumerateArray()
            .Single(candidate => candidate.GetProperty("method").GetString() == "POST");
        var docId = operation.GetProperty("pathParameters").EnumerateArray()
            .Single(parameter => parameter.GetProperty("name").GetString() == "docId");
        await Assert.That(docId.GetProperty("constraints").GetProperty("maxLength").GetInt32()).IsEqualTo(8);
        await Assert.That(PlanText(plan, "ApiClient/ApiContracts.g.cs")).Contains("public enum Mode");
        await Assert.That(PlanText(plan, "ApiClient/ApiClient.g.cs")).Contains("Mode mode");
    }
}
