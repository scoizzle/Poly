using System.Text.Json;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

public sealed class HttpContractEmitterTests {
    private const string Billing = """
        domain Billing

        public enum Meter { Documents, Writes }

        public value UsageCharge {
          Meter: Meter
          Quantity: Number
        }

        public entity Entitlement key(Id) {
          Id: Text
          Limit: Number default(0)
          public action View (request: UsageCharge) { assign Limit to request.Quantity }
          public action Bump { assign Limit to Limit + 1 }
        }
        """;

    private const string Orders = """
        domain Orders
        uses sqlite
        uses http
        uses billing

        Order: entity key(Id) {
          Id: Text
          Label: Text
          entitlement: Entitlement optional
          lines: many Line
          Counter: Number default(0)
          Record: action (charge: UsageCharge) { assign Counter to charge.Quantity }
          Freeze: action { assign Label to "frozen" }
          AddLine: action (q: Number) -> Line { create in lines { Qty: q } }
        }

        Line: entity key(Id) {
          Id: Text unique prefixed("line_")
          Qty: Number
          order: Order
        }
        """;

    private static WorkspaceCompileResult Compile() {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("billing.poly", Billing),
                new WorkspaceDocument("orders.poly", Orders),
            ]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled;
    }

    private static CompileResult Document(WorkspaceCompileResult compiled, string fileName) =>
        compiled.Documents.Single(document => Path.GetFileName(document.File) == fileName);

    private static string FileText(IReadOnlyList<HttpContractFile> files, string relativePath) =>
        files.Single(file => file.RelativePath == relativePath).Text;

    [Test]
    public async Task Catalog_OnlyHttpDomainHasContractArtifact() {
        var compiled = Compile();
        var billing = Document(compiled, "billing.poly");
        var orders = Document(compiled, "orders.poly");

        await Assert.That(HttpContractModel.FromCatalog(billing.Catalog!, "Billing")).IsNull();
        var model = HttpContractModel.FromCatalog(orders.Catalog!, "Orders");
        await Assert.That(model).IsNotNull();
        await Assert.That(model!.Domain).IsEqualTo("Orders");
        await Assert.That(model.Operations.Count).IsGreaterThan(0);
        await Assert.That(orders.Catalog!.Artifacts.Any(artifact =>
            artifact.Descriptor.Id.Type == HttpContractModel.ArtifactType
            && artifact.Descriptor.Id.Path == "Orders/http-contract")).IsTrue();
    }

    [Test]
    public async Task Contract_MatchesRoutesAndHostDetailNotFoundCode() {
        var compiled = Compile();
        var orders = Document(compiled, "orders.poly");
        var domain = orders.Domain!;
        var analysis = orders.Analysis!;
        var catalog = orders.Catalog!;
        var generator = new MinimalApiGenerator(
            domain, analysis, DerivedDomainModels.Require(domain, analysis), "sqlite", catalog.Index);
        var model = HttpContractModel.FromCatalog(catalog, "Orders")!;
        var routes = generator.Routes;

        await Assert.That(model.Operations.Count).IsEqualTo(routes.Count);
        for (var i = 0; i < routes.Count; i++) {
            var route = routes[i];
            var operation = model.Operations[i];
            await Assert.That(operation.Method).IsEqualTo(route.Method);
            await Assert.That(operation.Path).IsEqualTo(route.Template);
            await Assert.That(operation.Request).IsEqualTo(route.RequestDto);
            await Assert.That(operation.PathParameters.Select(parameter => parameter.Name).ToList())
                .IsEquivalentTo(route.RouteParameters);
            await Assert.That(operation.SuccessStatus).IsEqualTo(route.Kind == ApiRouteKind.Create ? 201 : 200);
        }

        var list = model.Operations.Single(operation => operation.OperationId == "ListOrdersAsync");
        await Assert.That(list.Path).IsEqualTo("/api/orders");
        await Assert.That(list.Response).IsEqualTo("IReadOnlyList<OrderReadDto>");

        var detail = model.Operations.Single(operation => operation.OperationId == "GetOrderAsync");
        await Assert.That(detail.Path).IsEqualTo("/api/orders/{id}");
        await Assert.That(detail.Response).IsEqualTo("OrderReadDto?");
        await Assert.That(detail.NotFoundNullCode).IsEqualTo("orders.order_not_found");
        await Assert.That(detail.PathParameters.Single().Name).IsEqualTo("id");
        await Assert.That(detail.PathParameters.Single().Type).IsEqualTo("string");

        var create = model.Operations.Single(operation => operation.OperationId == "CreateOrderAsync");
        await Assert.That(create.Method).IsEqualTo("POST");
        await Assert.That(create.Request).IsEqualTo("OrderDto");
        await Assert.That(create.Response).IsEqualTo("Order");
        await Assert.That(create.SuccessStatus).IsEqualTo(201);

        var childList = model.Operations.Single(operation => operation.OperationId == "ListOrderLinesAsync");
        await Assert.That(childList.Path).IsEqualTo("/api/orders/{id}/lines");
        await Assert.That(childList.Response).IsEqualTo("IReadOnlyList<LineReadDto>");

        var childDetail = model.Operations.Single(operation => operation.OperationId == "GetOrderLineAsync");
        await Assert.That(childDetail.Response).IsEqualTo("LineReadDto?");
        await Assert.That(childDetail.NotFoundNullCode).IsEqualTo("orders.line_not_found");

        var record = model.Operations.Single(operation => operation.OperationId == "RecordAsync");
        await Assert.That(record.Request).IsEqualTo("RecordDto");
        await Assert.That(record.Response).IsNull();

        var freeze = model.Operations.Single(operation => operation.OperationId == "FreezeAsync");
        await Assert.That(freeze.Request).IsNull();
        await Assert.That(freeze.Response).IsNull();

        var typeNames = model.Types.Select(type => type.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var expected in new[] {
                     "OrderReadDto", "LineReadDto", "OrderDto", "RecordDto", "Order", "Line", "Meter", "UsageCharge", "Problem",
                 })
            await Assert.That(typeNames.Contains(expected)).IsTrue().Because($"missing type {expected}");

        var importedEnum = model.Types.Single(type => type.Name == "Meter");
        await Assert.That(importedEnum.Domain).IsEqualTo("Billing");
        await Assert.That(importedEnum.Kind).IsEqualTo(HttpContractTypeKind.Enum);
        await Assert.That(importedEnum.Members).IsEquivalentTo(["Documents", "Writes"]);

        var importedValue = model.Types.Single(type => type.Name == "UsageCharge");
        await Assert.That(importedValue.Domain).IsEqualTo("Billing");
        await Assert.That(importedValue.Kind).IsEqualTo(HttpContractTypeKind.Record);
        await Assert.That(importedValue.Properties.Select(property => property.Name).ToList())
            .IsEquivalentTo(["meter", "quantity"]);

        var problem = model.Types.Single(type => type.Name == "Problem");
        await Assert.That(problem.Properties.Select(property => property.Name).ToList())
            .IsEquivalentTo(["type", "title", "status", "detail", "instance", "code", "elementPath", "guard"]);

        var order = model.Types.Single(type => type.Name == "Order");
        var orderPropertyNames = order.Properties.Select(property => property.Name).ToList();
        // Entity contract types mirror the printed entity's public properties: internal navigations are not on the wire.
        await Assert.That(orderPropertyNames).IsEquivalentTo(["id", "label", "entitlementId", "counter"]);
        await Assert.That(orderPropertyNames.Contains("lines")).IsFalse();
        await Assert.That(order.Properties.Single(property => property.Name == "entitlementId").Type)
            .IsEqualTo("string?");

        var program = orders.Files.Single(file => file.FileName == "Program.cs").Source;
        await Assert.That(program).Contains("StatusProblem(404, \"Not Found\", null, \"orders.order_not_found\")");
        await Assert.That(program).Contains("StatusProblem(404, \"Not Found\", null, \"orders.line_not_found\")");
        await Assert.That(program).Contains("static IResult StatusProblem(int status, string title, string? detail = null, string? code = null)");
        await Assert.That(program).Contains("extensions[\"code\"] = code;");
        await Assert.That(program).Contains("extensions[\"code\"] = failure.Code;");
        var createCodes = model.Operations.Single(operation => operation.OperationId == "CreateOrderAsync").FailureCodes;
        await Assert.That(createCodes).Contains("Orders.Order.Label.Required");
    }

    [Test]
    public async Task Emitter_IsDeterministicAndMatchesOpenApiToManifest() {
        var compiled = Compile();
        var orders = Document(compiled, "orders.poly");
        var model = HttpContractModel.FromCatalog(orders.Catalog!, "Orders")!;

        var first = HttpContractEmitter.Plan([model]);
        var second = HttpContractEmitter.Plan([model]);
        await Assert.That(first.Select(file => file.RelativePath).ToList()).IsEquivalentTo([
            HttpContractEmitter.OperationsPath,
            HttpContractEmitter.OpenApiPath,
            HttpContractEmitter.ProjectPath,
            HttpContractEmitter.ContractsPath,
            HttpContractEmitter.ClientPath,
        ]);
        await Assert.That(HttpContractEmitter.Plan([])).IsEmpty();
        for (var i = 0; i < first.Count; i++)
            await Assert.That(second[i].Text).IsEqualTo(first[i].Text);

        var manifestText = FileText(first, HttpContractEmitter.OperationsPath);
        using var manifest = JsonDocument.Parse(manifestText);
        var manifestRoot = manifest.RootElement;
        await Assert.That(manifestRoot.GetProperty("version").GetInt32()).IsEqualTo(1);
        await Assert.That(manifestRoot.GetProperty("namespace").GetString()).IsEqualTo("Poly.Generated.Client");
        var manifestTypes = manifestRoot.GetProperty("types").EnumerateArray().ToList();
        await Assert.That(manifestTypes.Any(type =>
            type.GetProperty("name").GetString() == "Problem"
            && type.GetProperty("properties").EnumerateArray().Any(property =>
                property.GetProperty("name").GetString() == "code"))).IsTrue();
        var manifestOperations = manifestRoot.GetProperty("operations").EnumerateArray().ToList();
        await Assert.That(manifestOperations.Count).IsEqualTo(model.Operations.Count);
        var detailJson = manifestOperations.Single(operation =>
            operation.GetProperty("operationId").GetString() == "GetOrderAsync");
        await Assert.That(detailJson.GetProperty("notFoundNull").GetString()).IsEqualTo("orders.order_not_found");
        await Assert.That(detailJson.GetProperty("errors").GetProperty("404").GetString()).IsEqualTo("Problem");
        await Assert.That(detailJson.GetProperty("failureCodes").EnumerateArray()
            .Select(item => item.GetString()!).ToList()).Contains("orders.order_not_found");
        var recordJson = manifestOperations.Single(operation =>
            operation.GetProperty("operationId").GetString() == "RecordAsync");
        var recordCodes = recordJson.GetProperty("failureCodes").EnumerateArray()
            .Select(item => item.GetString()!).ToList();
        await Assert.That(recordCodes).Contains("Conflict");
        await Assert.That(recordCodes).Contains("Orders.Order.Record.charge.Required");
        await Assert.That(recordCodes).DoesNotContain("Orders.Order.Record.Policy");
        await Assert.That(detailJson.TryGetProperty("request", out _)).IsFalse();

        var openApiText = FileText(first, HttpContractEmitter.OpenApiPath);
        using var openApi = JsonDocument.Parse(openApiText);
        var openApiRoot = openApi.RootElement;
        await Assert.That(openApiRoot.GetProperty("openapi").GetString()).IsEqualTo("3.1.0");
        await Assert.That(openApiRoot.GetProperty("info").GetProperty("title").GetString()).IsEqualTo("Poly Generated API");
        var paths = openApiRoot.GetProperty("paths");
        foreach (var operation in manifestOperations) {
            var path = operation.GetProperty("path").GetString()!;
            var method = operation.GetProperty("method").GetString()!.ToLowerInvariant();
            await Assert.That(paths.TryGetProperty(path, out var pathElement)).IsTrue();
            await Assert.That(pathElement.TryGetProperty(method, out var operationElement)).IsTrue();
            await Assert.That(operationElement.GetProperty("operationId").GetString())
                .IsEqualTo(operation.GetProperty("operationId").GetString());
            await Assert.That(operationElement.GetProperty("x-poly-failure-codes").EnumerateArray()
                .Select(item => item.GetString()!).ToList()).IsEquivalentTo(
                    operation.GetProperty("failureCodes").EnumerateArray().Select(item => item.GetString()!).ToList());
            var responses = operationElement.GetProperty("responses");
            await Assert.That(responses.TryGetProperty(
                operation.GetProperty("successStatus").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture),
                out _)).IsTrue();
            foreach (var error in new[] { "400", "401", "403", "404", "409", "422" }) {
                await Assert.That(responses.TryGetProperty(error, out var errorResponse)).IsTrue();
                await Assert.That(errorResponse.GetProperty("content").GetProperty("application/problem+json")
                    .GetProperty("schema").GetProperty("$ref").GetString())
                    .IsEqualTo("#/components/schemas/Problem");
            }
        }
        var schemas = openApiRoot.GetProperty("components").GetProperty("schemas");
        foreach (var type in manifestTypes)
            await Assert.That(schemas.TryGetProperty(type.GetProperty("name").GetString()!, out _)).IsTrue();
        var orderSchema = schemas.GetProperty("Order").GetProperty("properties");
        await Assert.That(orderSchema.TryGetProperty("entitlementId", out _)).IsTrue();
        await Assert.That(orderSchema.TryGetProperty("counter", out _)).IsTrue();
        await Assert.That(orderSchema.TryGetProperty("lines", out _)).IsFalse();
        await Assert.That(schemas.GetProperty("Meter").GetProperty("enum").GetArrayLength()).IsEqualTo(2);
    }

    [Test]
    public async Task EmittedContract_IncludesImportedEntityRefsAndStages() {
        const string billing = """
            domain Billing

            public entity Entitlement key(Id) {
              Id: Text
            }
            """;
        const string orders = """
            domain Orders
            uses sqlite
            uses http
            uses billing

            Order: entity key(Id) {
              Id: Text
              Active: stage {
                Charge: action (entitlement: EntitlementRef) { transition to Archived }
              }
              Archived: stage {}
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("billing.poly", billing),
                new WorkspaceDocument("orders.poly", orders),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(string.Join("; ",
            compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var model = HttpContractModel.FromCatalog(
            compiled.Documents.Single(document => Path.GetFileName(document.File) == "orders.poly").Catalog!,
            "Orders")!;
        var files = HttpContractEmitter.Plan([model]);
        using var manifest = JsonDocument.Parse(FileText(files, HttpContractEmitter.OperationsPath));
        var types = manifest.RootElement.GetProperty("types").EnumerateArray()
            .ToDictionary(type => type.GetProperty("name").GetString()!, type => type);
        await Assert.That(types.ContainsKey("EntitlementRef")).IsTrue();
        await Assert.That(types["EntitlementRef"].GetProperty("properties").EnumerateArray()
            .Any(property => property.GetProperty("name").GetString() == "id")).IsTrue();
        await Assert.That(types.ContainsKey("OrderStage")).IsTrue();
        await Assert.That(types["OrderStage"].GetProperty("members").EnumerateArray()
            .Select(member => member.GetString()!).ToList()).IsEquivalentTo(["Active", "Archived"]);

        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("GeneratedApiClientWithRefs", [
            ("ApiContracts.g.cs", FileText(files, HttpContractEmitter.ContractsPath)),
            ("ApiClient.g.cs", FileText(files, HttpContractEmitter.ClientPath)),
        ]);
        await Assert.That(string.Join("\n", diagnostics.Select(diagnostic => diagnostic.ToString()))).IsEqualTo("");
    }

    [Test]
    public async Task OperationManifest_DeclaresModelDerivedFailureCodesForPoliciesAndGuards() {
        const string audit = """
            domain Audit
            uses sqlite
            uses http

            Draft: entity key(Id) {
              Id: Text
              Revision: Number default(0)
              Ok: Boolean default(false)
              IsOk: policy { Ok is true }
              Accept: action (expected: Number)
                require IsOk
                require Stale: expected == Revision
              { assign Revision to expected }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("audit.poly", audit)]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(string.Join("; ",
            compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var model = HttpContractModel.FromCatalog(compiled.Documents.Single().Catalog!, "Audit")!;
        var accept = model.Operations.Single(operation => operation.OperationId == "AcceptAsync");
        await Assert.That(accept.FailureCodes).Contains("Audit.Draft.Accept.IsOk");
        await Assert.That(accept.FailureCodes).Contains("Audit.Draft.Accept.Stale");
        await Assert.That(accept.FailureCodes).Contains("Audit.Draft.Id.Required");

        var files = HttpContractEmitter.Plan([model]);
        using var manifest = JsonDocument.Parse(FileText(files, HttpContractEmitter.OperationsPath));
        var manifestAccept = manifest.RootElement.GetProperty("operations").EnumerateArray()
            .Single(operation => operation.GetProperty("operationId").GetString() == "AcceptAsync");
        await Assert.That(manifestAccept.GetProperty("failureCodes").EnumerateArray()
            .Select(item => item.GetString()!).ToList()).IsEquivalentTo(accept.FailureCodes.ToList());

        using var openApi = JsonDocument.Parse(FileText(files, HttpContractEmitter.OpenApiPath));
        var openApiAccept = openApi.RootElement.GetProperty("paths").GetProperty("/api/drafts/{id}/accept")
            .GetProperty("post");
        await Assert.That(openApiAccept.GetProperty("x-poly-failure-codes").EnumerateArray()
            .Select(item => item.GetString()!).ToList()).IsEquivalentTo(accept.FailureCodes.ToList());
    }

    [Test]
    public async Task OperationFailureCodes_IncludePolicyArithmeticAndEntityConstraints() {
        const string ledger = """
            domain Ledger
            uses sqlite
            uses http

            Entry: entity key(Id) {
              Id: Text
              Value: Number default(0)
              Safe: policy { Value + 1 > 0 }
              Check: action (value: Number)
                require Safe
              { assign Value to value }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("ledger.poly", ledger)]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(string.Join("; ",
            compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var model = HttpContractModel.FromCatalog(compiled.Documents.Single().Catalog!, "Ledger")!;
        var check = model.Operations.Single(operation => operation.OperationId == "CheckAsync");
        await Assert.That(check.FailureCodes).Contains("Ledger.Entry.Safe.Arithmetic");
        await Assert.That(check.FailureCodes).Contains("Ledger.Entry.Check.Safe");
        await Assert.That(check.FailureCodes).Contains("Ledger.Entry.Id.Required");
        await Assert.That(check.FailureCodes).DoesNotContain("Ledger.Entry.Safe.Safe.Arithmetic");
        await Assert.That(check.FailureCodes).Contains("Conflict");
    }

    [Test]
    public async Task EmittedClient_CompilesWithWarningsAsErrors() {
        var compiled = Compile();
        var orders = Document(compiled, "orders.poly");
        var model = HttpContractModel.FromCatalog(orders.Catalog!, "Orders")!;
        var files = HttpContractEmitter.Plan([model]);
        var contracts = FileText(files, HttpContractEmitter.ContractsPath);
        var client = FileText(files, HttpContractEmitter.ClientPath);

        await Assert.That(contracts).Contains("// <auto-generated/>");
        await Assert.That(contracts).Contains("public enum Meter");
        await Assert.That(contracts).Contains("public sealed record Problem");
        await Assert.That(contracts).Contains("public sealed class PolyApiException : global::System.Exception");
        await Assert.That(client).Contains("public sealed class PolyApiClient");
        await Assert.That(client).Contains("public async global::System.Threading.Tasks.Task<OrderReadDto?> GetOrderAsync(string id, global::System.Threading.CancellationToken cancellationToken = default)");
        await Assert.That(client).Contains("global::System.Net.HttpStatusCode.NotFound");
        await Assert.That(client).Contains("orders.order_not_found");
        await Assert.That(client).Contains("new global::System.Text.Json.Serialization.JsonStringEnumConverter()");
        await Assert.That(contracts).Contains("public string? Code { get; }");
        await Assert.That(contracts).Contains("Code = problem?.Code;");

        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("GeneratedApiClient", [
            ("ApiContracts.g.cs", contracts),
            ("ApiClient.g.cs", client),
        ]);
        await Assert.That(string.Join("\n", diagnostics.Select(diagnostic => diagnostic.ToString()))).IsEqualTo("");
    }

    [Test]
    public async Task CreateResponse_UsesReadDtoWhenEntityHasNamedStructProperty() {
        const string named = """
            domain Named
            uses sqlite
            uses http

            ProjectName: Text length(1, 20)

            Project: entity key(Id) {
              Id: Text unique
              Name: ProjectName
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("named.poly", named)]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(string.Join("; ",
            compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var model = HttpContractModel.FromCatalog(compiled.Documents.Single().Catalog!, "Named")!;
        var create = model.Operations.Single(operation => operation.OperationId == "CreateProjectAsync");
        await Assert.That(create.Response).IsEqualTo("ProjectReadDto");
    }

    [Test]
    public async Task FrameworkNamedDomainTypes_ClientResolvesClientsTypesAndCompiles() {
        const string todo = """
            domain Todo
            uses sqlite
            uses http

            Task: entity key(Id) {
              Id: Text
              State: Text
              Done: action { assign State to "done" }
            }

            PolyApiClient: entity key(Id) {
              Id: Text
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("todo.poly", todo)]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(string.Join("; ",
            compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var model = HttpContractModel.FromCatalog(compiled.Documents.Single().Catalog!, "Todo")!;
        var files = HttpContractEmitter.Plan([model]);
        var client = FileText(files, HttpContractEmitter.ClientPath);
        var contracts = FileText(files, HttpContractEmitter.ContractsPath);

        await Assert.That(client).Contains("global::System.Threading.Tasks.Task");
        await Assert.That(contracts).Contains("public sealed record TodoPolyApiClient");
        await Assert.That(contracts).Contains("global::System.Exception");
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("FrameworkNamedClient", [
            ("ApiContracts.g.cs", contracts),
            ("ApiClient.g.cs", client),
        ]);
        await Assert.That(string.Join("\n", diagnostics.Select(diagnostic => diagnostic.ToString()))).IsEqualTo("");
    }
}