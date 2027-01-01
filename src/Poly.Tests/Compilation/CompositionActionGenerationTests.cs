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

        Document: internal entity key(Id) {
          Id: Text
          Title: Text length(1, 80)
          Rename: internal action (title: Text) { assign Title to title }
        }
        """;

    private const string Zeta = """
        domain Zeta
        uses sqlite

        Counter: internal entity key(Id) {
          Id: Text
          Total: Number default(0)
          Bump: internal action { assign Total to Total + 1 }
        }
        """;

    private const string Bff = """
        domain Bff
        uses authoring
        uses zeta
        uses http

        DraftView: public view (docId: Document.Id) {
          route GET "/api/documents/{docId}/draft"
          notFoundNull "bff.draft_not_found"
          document: Document where Id == docId
          id: document.Id
          title: document.Title
        }

        SaveRequest: public value {
          text: Document.Title
        }

        Ops: public entity {
          doc: Document
          counter: Counter
          Save: public action (request: SaveRequest) -> DraftView {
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
        await Assert.That(PlanText(plan, "Host/Program.cs"))
            .Contains("global::Poly.Generated.Host.CompositionHost.Run(args);");
        var program = PlanText(plan, "Host/CompositionHost.cs");
        await Assert.That(program).Contains("public static class CompositionHost");
        await Assert.That(program).Contains("global::Microsoft.AspNetCore.Builder.WebApplication Build(");
        await Assert.That(program).Contains("configureServices?.Invoke(builder.Services);");
        await Assert.That(program).Contains(
            "MapPut(\"/api/documents/{docId}/counters/{counterId}/save\"");
        await Assert.That(program).Contains("composition.SaveAsync(docId, counterId, request, ct)");
        await Assert.That(program).Contains("if (!result.IsSuccess)");
        await Assert.That(program).Contains("global::Poly.Generated.Host.ProblemDetailsTransport.FromDomainFailure(result.Error!)");
        await Assert.That(program).Contains("BeginTransactionAsync");
        await Assert.That(program).Contains("WorkspaceTransactionScope.Enter");
        await Assert.That(program).DoesNotContain("RequireAmbientTransaction(");
        await Assert.That(program).Contains("RollbackQuietlyAsync");
        await Assert.That(program).Contains("CommitAsync");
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

            Mode: internal enum { Fast, Safe }

            Document: internal entity key(Id) {
              Id: Text length(1, 8)
              Title: Text
            }
            """;
        const string enumBff = """
            domain Bff
            uses authoring
            uses http

            Ops: public entity {
              doc: Document
              Touch: public action (mode: Mode, title: Document.Title) {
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

    [Test]
    public async Task Compile_ModeledFailureContract_EmitsManifestOpenApiClientAndHostMapping() {
        const string bff = """
            domain Bff
            uses authoring
            uses zeta
            uses http

            DraftView: public view (docId: Document.Id) {
              route GET "/api/documents/{docId}/draft"
              notFoundNull "bff.draft_not_found"
              document: Document where Id == docId
              id: document.Id
              title: document.Title
            }

            SaveRequest: public value {
              text: Document.Title
            }

            Ops: public entity {
              doc: Document
              counter: Counter
              Save: public action (request: SaveRequest) -> DraftView {
                route PUT "/api/documents/{docId}/counters/{counterId}/save"
                failure Zeta.Counter.Id.Required status 422 alias "bff.missing_id"
                failure MissingTarget status 404 alias "bff.not_found"
                invoke doc.Rename(title: request.text)
                invoke counter.Bump
              }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("authoring.poly", Authoring),
                new WorkspaceDocument("zeta.poly", Zeta),
                new WorkspaceDocument("bff.poly", bff),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        using var operations = JsonDocument.Parse(PlanText(plan, "ApiContract/operations.json"));
        var put = operations.RootElement.GetProperty("operations").EnumerateArray()
            .Single(operation => operation.GetProperty("method").GetString() == "PUT");
        var failureCodes = put.GetProperty("failureCodes").EnumerateArray()
            .Select(item => item.GetString()!).ToList();
        await Assert.That(failureCodes).Contains("Zeta.Counter.Id.Required");
        await Assert.That(failureCodes).Contains("MissingTarget");
        await Assert.That(failureCodes).Contains("Bff.DraftView.NotFound");
        var failures = put.GetProperty("failures").EnumerateArray().ToList();
        var modeled = failures.Single(item => item.GetProperty("code").GetString() == "Zeta.Counter.Id.Required");
        await Assert.That(modeled.GetProperty("status").GetInt32()).IsEqualTo(422);
        await Assert.That(modeled.GetProperty("alias").GetString()).IsEqualTo("bff.missing_id");
        var kindMapped = failures.Single(item => item.GetProperty("code").GetString() == "MissingTarget");
        await Assert.That(kindMapped.GetProperty("status").GetInt32()).IsEqualTo(404);
        await Assert.That(kindMapped.GetProperty("alias").GetString()).IsEqualTo("bff.not_found");
        var notFound = failures.Single(item => item.GetProperty("code").GetString() == "Bff.DraftView.NotFound");
        await Assert.That(notFound.GetProperty("status").GetInt32()).IsEqualTo(404);
        await Assert.That(notFound.GetProperty("alias").GetString()).IsEqualTo("bff.draft_not_found");
        await Assert.That(put.GetProperty("notFoundNull").GetString()).IsEqualTo("Bff.DraftView.NotFound");

        using var openApi = JsonDocument.Parse(PlanText(plan, "ApiContract/openapi.json"));
        var putOpenApi = openApi.RootElement.GetProperty("paths")
            .GetProperty("/api/documents/{docId}/counters/{counterId}/save")
            .GetProperty("put");
        await Assert.That(putOpenApi.GetProperty("x-poly-notFoundNull").GetString()).IsEqualTo("Bff.DraftView.NotFound");
        var openApiFailures = putOpenApi.GetProperty("x-poly-failures").EnumerateArray().ToList();
        var openApiModeled = openApiFailures.Single(item => item.GetProperty("code").GetString() == "Zeta.Counter.Id.Required");
        await Assert.That(openApiModeled.GetProperty("status").GetInt32()).IsEqualTo(422);
        await Assert.That(openApiModeled.GetProperty("alias").GetString()).IsEqualTo("bff.missing_id");
        var problemSchema = openApi.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("Problem");
        await Assert.That(problemSchema.GetProperty("properties").TryGetProperty("alias", out _)).IsTrue();

        var contracts = PlanText(plan, "ApiClient/ApiContracts.g.cs");
        await Assert.That(contracts).Contains("public string? Alias { get; }");
        await Assert.That(contracts).Contains("Alias = problem?.Alias;");
        var client = PlanText(plan, "ApiClient/ApiClient.g.cs");
        await Assert.That(client).Contains("Bff.DraftView.NotFound");
        await Assert.That(client).Contains("problem?.Code == \"Bff.DraftView.NotFound\"");
        await Assert.That(client).DoesNotContain("bff.draft_not_found");

        var program = PlanText(plan, "Host/CompositionHost.cs");
        var transport = PlanText(plan, "Host/ProblemDetailsTransport.cs");
        await Assert.That(transport).Contains("public static global::Microsoft.AspNetCore.Http.IResult FromDomainFailure(");
        await Assert.That(transport).Contains("global::Poly.Runtime.DomainFailureStatus.Http(failure.Kind, statusOverride)");
        await Assert.That(transport).Contains("global::Microsoft.AspNetCore.Http.Results.Problem(");
        await Assert.That(program).Contains("case \"Zeta.Counter.Id.Required\":");
        await Assert.That(program).Contains("return global::Poly.Generated.Host.ProblemDetailsTransport.FromDomainFailure(failure, 422, \"bff.missing_id\");");
        await Assert.That(program).Contains("case global::Poly.Runtime.DomainFailureKind.MissingTarget:");
        await Assert.That(program).Contains("return global::Poly.Generated.Host.ProblemDetailsTransport.FromDomainFailure(failure, 404, \"bff.not_found\");");
        await Assert.That(program).DoesNotContain("failure.Message.Contains");
        await Assert.That(program).DoesNotContain("failure.Guard ==");
        await Assert.That(program).DoesNotContain("failure.Guard.Contains");
        await Assert.That(PlanText(plan, "Poly.Runtime/Poly.Runtime.Http.cs"))
            .Contains("public static int Http(DomainFailureKind kind, int? statusOverride)");
    }

    private static string RouteBody(string program, string mapCall) {
        var start = program.IndexOf(mapCall, StringComparison.Ordinal);
        if (start < 0)
            return "";
        var end = program.IndexOf("});", start, StringComparison.Ordinal);
        return end < 0 ? program[start..] : program[start..end];
    }

    private static int Occurrences(string text, string value) {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    [Test]
    public async Task Compile_SingleProducerWriteRoute_ReadsViewThroughTransactionContext() {
        const string bff = """
            domain Bff
            uses authoring
            uses http

            DraftView: public view (docId: Document.Id) {
              route GET "/api/documents/{docId}/draft"
              notFoundNull "bff.draft_not_found"
              document: Document where Id == docId
              id: document.Id
              title: document.Title
            }

            SaveRequest: public value {
              text: Document.Title
            }

            Ops: public entity {
              doc: Document
              Save: public action (request: SaveRequest) -> DraftView {
                route PUT "/api/documents/{docId}/save"
                invoke doc.Rename(title: request.text)
              }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("authoring.poly", Authoring),
                new WorkspaceDocument("bff.poly", bff),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));

        var program = PlanText(WorkspaceCSharpGenerator.Plan(compiled.Documents), "Host/CompositionHost.cs");
        var route = RouteBody(program, "MapPut(\"/api/documents/{docId}/save\"");
        await Assert.That(route).Contains("BeginTransactionAsync");
        await Assert.That(Occurrences(route, "CreateDbContextAsync")).IsEqualTo(1);
        await Assert.That(route).DoesNotContain("RequireAmbientTransaction(");
        await Assert.That(route).Contains("await txDb.Set<global::Authoring.Document>().AsNoTracking()");
    }

    [Test]
    public async Task Compile_TwoProducerWriteRoute_BeginsTransactionOnViewProducerContext() {
        const string bff = """
            domain Bff
            uses authoring
            uses zeta
            uses http

            CounterView: public view (counterId: Counter.Id) {
              route GET "/api/counters/{counterId}"
              notFoundNull "bff.counter_not_found"
              counter: Counter where Id == counterId
              id: counter.Id
              total: counter.Total
            }

            SaveRequest: public value {
              text: Document.Title
            }

            Ops: public entity {
              doc: Document
              counter: Counter
              Save: public action (request: SaveRequest) -> CounterView {
                route PUT "/api/documents/{docId}/counters/{counterId}/save"
                invoke doc.Rename(title: request.text)
                invoke counter.Bump
              }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("authoring.poly", Authoring),
                new WorkspaceDocument("zeta.poly", Zeta),
                new WorkspaceDocument("bff.poly", bff),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));

        var program = PlanText(WorkspaceCSharpGenerator.Plan(compiled.Documents), "Host/CompositionHost.cs");
        var route = RouteBody(program, "MapPut(\"/api/documents/{docId}/counters/{counterId}/save\"");
        await Assert.That(route).Contains("IDbContextFactory<global::Zeta.ZetaDbContext>");
        await Assert.That(route).DoesNotContain("IDbContextFactory<global::Authoring.AuthoringDbContext>");
        await Assert.That(Occurrences(route, "CreateDbContextAsync")).IsEqualTo(1);
        await Assert.That(route).Contains("await using var txDb = await zetaDbContextFactory.CreateDbContextAsync(ct)");
        await Assert.That(route).DoesNotContain("RequireAmbientTransaction(");
        await Assert.That(route).Contains("await txDb.Set<global::Zeta.Counter>().AsNoTracking()");
    }
}
