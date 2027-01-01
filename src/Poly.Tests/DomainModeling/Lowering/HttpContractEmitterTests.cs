using System.Text.Json;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

public sealed class HttpContractEmitterTests {
    private const string Billing = """
        domain Billing

        Meter: public enum { Documents, Writes }

        UsageCharge: public value {
          Meter: Meter
          Quantity: Number
        }

        Entitlement: public entity key(Id) {
          Id: Text
          Limit: Number default(0)
          View: public action (request: UsageCharge) { assign Limit to request.Quantity }
          Bump: public action { assign Limit to Limit + 1 }
        }
        """;

    private const string Orders = """
        domain Orders
        uses sqlite
        uses http
        uses billing

        Order: public entity key(Id) {
          Id: Text
          Label: Text
          entitlement: Entitlement optional
          lines: many Line
          Counter: Number default(0)
          Record: public action (charge: UsageCharge) { assign Counter to charge.Quantity }
          Freeze: public action { assign Label to "frozen" }
          AddLine: public action (q: Number) -> Line { create in lines { Qty: q } }
        }

        Line: public entity key(Id) {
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
            var expectedStatus = route.Kind == ApiRouteKind.Create ? 201
                : route.Kind == ApiRouteKind.Action && operation.Response is null ? 204
                : 200;
            await Assert.That(operation.SuccessStatus).IsEqualTo(expectedStatus);
        }

        var list = model.Operations.Single(operation => operation.OperationId == "OrdersListOrdersAsync");
        await Assert.That(list.Path).IsEqualTo("/api/orders");
        await Assert.That(list.Response).IsEqualTo("IReadOnlyList<OrderReadDto>");

        var detail = model.Operations.Single(operation => operation.OperationId == "OrdersGetOrderAsync");
        await Assert.That(detail.Path).IsEqualTo("/api/orders/{id}");
        await Assert.That(detail.Response).IsEqualTo("OrderReadDto?");
        await Assert.That(detail.NotFoundNullCode).IsEqualTo("orders.order_not_found");
        await Assert.That(detail.PathParameters.Single().Name).IsEqualTo("id");
        await Assert.That(detail.PathParameters.Single().Type).IsEqualTo("string");

        var create = model.Operations.Single(operation => operation.OperationId == "OrdersCreateOrderAsync");
        await Assert.That(create.Method).IsEqualTo("POST");
        await Assert.That(create.Request).IsEqualTo("OrderDto");
        await Assert.That(create.Response).IsEqualTo("Order");
        await Assert.That(create.SuccessStatus).IsEqualTo(201);

        var childList = model.Operations.Single(operation => operation.OperationId == "OrdersListOrderLinesAsync");
        await Assert.That(childList.Path).IsEqualTo("/api/orders/{id}/lines");
        await Assert.That(childList.Response).IsEqualTo("IReadOnlyList<LineReadDto>");

        var childDetail = model.Operations.Single(operation => operation.OperationId == "OrdersGetOrderLineAsync");
        await Assert.That(childDetail.Response).IsEqualTo("LineReadDto?");
        await Assert.That(childDetail.NotFoundNullCode).IsEqualTo("orders.line_not_found");

        var record = model.Operations.Single(operation => operation.OperationId == "OrdersOrderRecordAsync");
        await Assert.That(record.Request).IsEqualTo("RecordDto");
        await Assert.That(record.Response).IsNull();

        var freeze = model.Operations.Single(operation => operation.OperationId == "OrdersOrderFreezeAsync");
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
            .IsEquivalentTo(["type", "title", "status", "detail", "instance", "code", "alias", "elementPath", "guard", "messageKey", "arguments"]);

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
        var createCodes = model.Operations.Single(operation => operation.OperationId == "OrdersCreateOrderAsync").FailureCodes;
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
            operation.GetProperty("operationId").GetString() == "OrdersGetOrderAsync");
        await Assert.That(detailJson.GetProperty("notFoundNull").GetString()).IsEqualTo("orders.order_not_found");
        await Assert.That(detailJson.GetProperty("errors").GetProperty("404").GetString()).IsEqualTo("Problem");
        await Assert.That(detailJson.GetProperty("failureCodes").EnumerateArray()
            .Select(item => item.GetString()!).ToList()).Contains("orders.order_not_found");
        var recordJson = manifestOperations.Single(operation =>
            operation.GetProperty("operationId").GetString() == "OrdersOrderRecordAsync");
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

            Entitlement: public entity key(Id) {
              Id: Text
            }
            """;
        const string orders = """
            domain Orders
            uses sqlite
            uses http
            uses billing

            Order: public entity key(Id) {
              Id: Text
              Active: stage {
                Charge: public action (entitlement: EntitlementRef) { transition to Archived }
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

            Draft: public entity key(Id) {
              Id: Text
              Revision: Number default(0)
              Ok: Boolean default(false)
              IsOk: policy { Ok is true }
              Accept: public action (expected: Number)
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
        var accept = model.Operations.Single(operation => operation.OperationId == "AuditDraftAcceptAsync");
        await Assert.That(accept.FailureCodes).Contains("Audit.Draft.Accept.IsOk");
        await Assert.That(accept.FailureCodes).Contains("Audit.Draft.Accept.Stale");
        await Assert.That(accept.FailureCodes).Contains("Audit.Draft.Id.Required");

        var files = HttpContractEmitter.Plan([model]);
        using var manifest = JsonDocument.Parse(FileText(files, HttpContractEmitter.OperationsPath));
        var manifestAccept = manifest.RootElement.GetProperty("operations").EnumerateArray()
            .Single(operation => operation.GetProperty("operationId").GetString() == "AuditDraftAcceptAsync");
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

            Entry: public entity key(Id) {
              Id: Text
              Value: Number default(0)
              Safe: policy { Value + 1 > 0 }
              Check: public action (value: Number)
                require Safe
              { assign Value to value }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("ledger.poly", ledger)]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(string.Join("; ",
            compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var model = HttpContractModel.FromCatalog(compiled.Documents.Single().Catalog!, "Ledger")!;
        var check = model.Operations.Single(operation => operation.OperationId == "LedgerEntryCheckAsync");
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
        await Assert.That(client).Contains("public async global::System.Threading.Tasks.Task<OrderReadDto?> OrdersGetOrderAsync(string id, global::System.Threading.CancellationToken cancellationToken = default)");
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

            ProjectName: public Text length(1, 20)

            Project: public entity key(Id) {
              Id: Text unique
              Name: ProjectName
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("named.poly", named)]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(string.Join("; ",
            compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var model = HttpContractModel.FromCatalog(compiled.Documents.Single().Catalog!, "Named")!;
        var create = model.Operations.Single(operation => operation.OperationId == "NamedCreateProjectAsync");
        await Assert.That(create.Response).IsEqualTo("ProjectReadDto");
    }

    [Test]
    public async Task NamedConstrainedEntityProperty_UsesScalarInManifestOpenApiAndClient() {
        const string named = """
            domain NamedProperty
            uses sqlite
            uses http

            Sku: public Text length(2, 12) pattern("^[A-Z0-9-]+$")

            Item: public entity key(Id) {
              Id: Text
              Sku: Sku
              Alt: Sku optional
              Label: Text
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("namedproperty.poly", named)]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(string.Join("; ",
            compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var model = HttpContractModel.FromCatalog(compiled.Documents.Single().Catalog!, "NamedProperty")!;
        var item = model.Types.Single(type => type.Name == "Item");
        await Assert.That(item.Properties.Single(property => property.Name == "sku").Type).IsEqualTo("string");
        await Assert.That(item.Properties.Single(property => property.Name == "alt").Type).IsEqualTo("string?");

        var files = HttpContractEmitter.Plan([model]);
        using var manifest = JsonDocument.Parse(FileText(files, HttpContractEmitter.OperationsPath));
        var manifestItem = manifest.RootElement.GetProperty("types").EnumerateArray()
            .Single(type => type.GetProperty("name").GetString() == "Item");
        var manifestSku = manifestItem.GetProperty("properties").EnumerateArray()
            .Single(property => property.GetProperty("name").GetString() == "sku");
        await Assert.That(manifestSku.GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(manifestSku.GetProperty("constraints").GetProperty("maxLength").GetInt32()).IsEqualTo(12);

        using var openApi = JsonDocument.Parse(FileText(files, HttpContractEmitter.OpenApiPath));
        var openApiSku = openApi.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty("Item").GetProperty("properties").GetProperty("sku");
        await Assert.That(openApiSku.GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(openApiSku.GetProperty("pattern").GetString()).IsEqualTo("^[A-Z0-9-]+$");

        var contracts = FileText(files, HttpContractEmitter.ContractsPath);
        var client = FileText(files, HttpContractEmitter.ClientPath);
        await Assert.That(contracts).Contains("public string Sku { get; init; }");
        await Assert.That(contracts).Contains("public string? Alt { get; init; }");
        await Assert.That(contracts).DoesNotContain("public Sku Sku");
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("NamedPropertyClient", [
            ("ApiContracts.g.cs", contracts),
            ("ApiClient.g.cs", client),
        ]);
        await Assert.That(string.Join("\n", diagnostics.Select(diagnostic => diagnostic.ToString()))).IsEqualTo("");
    }

    [Test]
    public async Task FrameworkNamedDomainTypes_ClientResolvesClientsTypesAndCompiles() {
        const string todo = """
            domain Todo
            uses sqlite
            uses http

            Task: public entity key(Id) {
              Id: Text
              State: Text
              Done: public action { assign State to "done" }
            }

            PolyApiClient: public entity key(Id) {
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

    [Test]
    public async Task VoidAction_Declares204Bodyless_AndHostReturnsNoContent() {
        var compiled = Compile();
        var orders = Document(compiled, "orders.poly");
        var model = HttpContractModel.FromCatalog(orders.Catalog!, "Orders")!;

        var freeze = model.Operations.Single(operation => operation.OperationId == "OrdersOrderFreezeAsync");
        await Assert.That(freeze.SuccessStatus).IsEqualTo(204);
        await Assert.That(freeze.Response).IsNull();
        var record = model.Operations.Single(operation => operation.OperationId == "OrdersOrderRecordAsync");
        await Assert.That(record.SuccessStatus).IsEqualTo(204);
        var addLine = model.Operations.Single(operation => operation.OperationId == "OrdersOrderAddLineAsync");
        await Assert.That(addLine.SuccessStatus).IsEqualTo(200);
        await Assert.That(addLine.Response).IsEqualTo("Line");

        var program = orders.Files.Single(file => file.FileName == "Program.cs").Source;
        await Assert.That(program).Contains("return Results.NoContent();");
        await Assert.That(program).DoesNotContain("Results.Ok(\"ok\")");

        var files = HttpContractEmitter.Plan([model]);
        using var manifest = JsonDocument.Parse(FileText(files, HttpContractEmitter.OperationsPath));
        var freezeJson = manifest.RootElement.GetProperty("operations").EnumerateArray()
            .Single(operation => operation.GetProperty("operationId").GetString() == "OrdersOrderFreezeAsync");
        await Assert.That(freezeJson.GetProperty("successStatus").GetInt32()).IsEqualTo(204);
        await Assert.That(freezeJson.TryGetProperty("response", out _)).IsFalse();

        using var openApi = JsonDocument.Parse(FileText(files, HttpContractEmitter.OpenApiPath));
        var postFreeze = openApi.RootElement.GetProperty("paths").GetProperty("/api/orders/{id}/freeze").GetProperty("post");
        var responses = postFreeze.GetProperty("responses");
        await Assert.That(responses.TryGetProperty("204", out var noContent)).IsTrue();
        await Assert.That(noContent.TryGetProperty("content", out _)).IsFalse();
        await Assert.That(responses.TryGetProperty("200", out _)).IsFalse();

        var client = FileText(files, HttpContractEmitter.ClientPath);
        await Assert.That(client).Contains("public async global::System.Threading.Tasks.Task OrdersOrderFreezeAsync(");
    }

    [Test]
    public async Task ConstraintsDefaultsAndNotFoundNull_CarryIntoManifestAndOpenApi() {
        const string dsl = """
            domain Catalog
            uses sqlite
            uses http

            Tier: public enum { Basic, Pro }

            Item: public entity key(Id) {
              Id: Text length(3, 12) pattern("^[A-Z]+$")
              Name: Text length(2, 40)
              Code: Text pattern("^[A-Z]{2}-[0-9]+$")
              Quantity: Number default(0) range(0, 500)
              Price: Decimal default(1.5) range(0, 999)
              Active: Boolean default(true)
              Note: Text default("none")
              Tier: Text default("tier")
              Level: Tier default(Basic)
              Freeze: public action { assign Name to "frozen" }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("catalog.poly", dsl)]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(string.Join("; ",
            compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var model = HttpContractModel.FromCatalog(compiled.Documents.Single().Catalog!, "Catalog")!;
        var files = HttpContractEmitter.Plan([model]);

        using var manifest = JsonDocument.Parse(FileText(files, HttpContractEmitter.OperationsPath));
        var manifestRoot = manifest.RootElement;
        var itemJson = manifestRoot.GetProperty("types").EnumerateArray()
            .Single(type => type.GetProperty("name").GetString() == "Item");
        var itemProperties = itemJson.GetProperty("properties").EnumerateArray()
            .ToDictionary(property => property.GetProperty("name").GetString()!, property => property);
        await Assert.That(itemProperties["name"].GetProperty("constraints").GetProperty("minLength").GetInt32()).IsEqualTo(2);
        await Assert.That(itemProperties["name"].GetProperty("constraints").GetProperty("maxLength").GetInt32()).IsEqualTo(40);
        await Assert.That(itemProperties["code"].GetProperty("constraints").GetProperty("pattern").GetString())
            .IsEqualTo("^[A-Z]{2}-[0-9]+$");
        await Assert.That(itemProperties["quantity"].GetProperty("constraints").GetProperty("minimum").GetInt64()).IsEqualTo(0);
        await Assert.That(itemProperties["quantity"].GetProperty("constraints").GetProperty("maximum").GetInt64()).IsEqualTo(500);
        await Assert.That(itemProperties["price"].GetProperty("constraints").GetProperty("maximum").GetDecimal()).IsEqualTo(999m);

        var quantityDefault = itemProperties["quantity"].GetProperty("default");
        var priceDefault = itemProperties["price"].GetProperty("default");
        await Assert.That(quantityDefault.ValueKind).IsEqualTo(JsonValueKind.Number);
        await Assert.That(quantityDefault.GetRawText()).IsEqualTo("0");
        await Assert.That(priceDefault.ValueKind).IsEqualTo(JsonValueKind.Number);
        await Assert.That(priceDefault.GetRawText()).IsEqualTo("1.5");
        await Assert.That(itemProperties["active"].GetProperty("default").GetBoolean()).IsTrue();
        await Assert.That(itemProperties["note"].GetProperty("default").GetString()).IsEqualTo("none");
        await Assert.That(itemProperties["tier"].GetProperty("default").GetString()).IsEqualTo("tier");
        await Assert.That(itemProperties["level"].GetProperty("default").GetString()).IsEqualTo("Basic");

        var detailJson = manifestRoot.GetProperty("operations").EnumerateArray()
            .Single(operation => operation.TryGetProperty("notFoundNull", out _));
        var notFoundNull = detailJson.GetProperty("notFoundNull").GetString()!;
        await Assert.That(notFoundNull).IsEqualTo("catalog.item_not_found");
        var pathParameter = detailJson.GetProperty("pathParameters").EnumerateArray().Single();
        await Assert.That(pathParameter.GetProperty("constraints").GetProperty("minLength").GetInt32()).IsEqualTo(3);
        await Assert.That(pathParameter.GetProperty("constraints").GetProperty("maxLength").GetInt32()).IsEqualTo(12);
        await Assert.That(pathParameter.GetProperty("constraints").GetProperty("pattern").GetString()).IsEqualTo("^[A-Z]+$");

        using var openApi = JsonDocument.Parse(FileText(files, HttpContractEmitter.OpenApiPath));
        var schemas = openApi.RootElement.GetProperty("components").GetProperty("schemas");
        var itemSchema = schemas.GetProperty("Item").GetProperty("properties");
        await Assert.That(itemSchema.GetProperty("name").GetProperty("minLength").GetInt32()).IsEqualTo(2);
        await Assert.That(itemSchema.GetProperty("name").GetProperty("maxLength").GetInt32()).IsEqualTo(40);
        await Assert.That(itemSchema.GetProperty("code").GetProperty("pattern").GetString())
            .IsEqualTo("^[A-Z]{2}-[0-9]+$");
        await Assert.That(itemSchema.GetProperty("quantity").GetProperty("minimum").GetInt64()).IsEqualTo(0);
        await Assert.That(itemSchema.GetProperty("quantity").GetProperty("maximum").GetInt64()).IsEqualTo(500);
        await Assert.That(itemSchema.GetProperty("quantity").GetProperty("default").GetInt64()).IsEqualTo(0);
        await Assert.That(itemSchema.GetProperty("price").GetProperty("default").GetDecimal()).IsEqualTo(1.5m);
        await Assert.That(itemSchema.GetProperty("note").GetProperty("default").GetString()).IsEqualTo("none");
        await Assert.That(itemSchema.GetProperty("tier").GetProperty("default").GetString()).IsEqualTo("tier");
        await Assert.That(itemSchema.GetProperty("level").GetProperty("default").GetString()).IsEqualTo("Basic");
        var readRequired = schemas.GetProperty("ItemReadDto").GetProperty("required").EnumerateArray()
            .Select(name => name.GetString()!).ToList();
        foreach (var expected in new[] { "id", "name", "code", "quantity", "price", "active", "note", "tier", "level" })
            await Assert.That(readRequired).Contains(expected);

        var createDtoSchema = schemas.GetProperty("ItemDto").GetProperty("properties");
        var nullableName = createDtoSchema.GetProperty("name");
        await Assert.That(nullableName.GetProperty("type").EnumerateArray().Select(value => value.GetString()!).ToList())
            .IsEquivalentTo(["string", "null"]);
        await Assert.That(nullableName.TryGetProperty("anyOf", out _)).IsFalse();
        await Assert.That(nullableName.GetProperty("minLength").GetInt32()).IsEqualTo(2);
        await Assert.That(nullableName.GetProperty("maxLength").GetInt32()).IsEqualTo(40);

        var detailOperation = openApi.RootElement.GetProperty("paths")
            .EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject()
                .Where(method => method.Value.ValueKind == JsonValueKind.Object
                    && method.Value.TryGetProperty("operationId", out var id)
                    && id.GetString() == detailJson.GetProperty("operationId").GetString())
                .Select(method => method.Value))
            .Single();
        await Assert.That(detailOperation.GetProperty("x-poly-notFoundNull").GetString()).IsEqualTo(notFoundNull);
        var parameterSchema = detailOperation.GetProperty("parameters").EnumerateArray().Single()
            .GetProperty("schema");
        await Assert.That(parameterSchema.GetProperty("minLength").GetInt32()).IsEqualTo(3);
        await Assert.That(parameterSchema.GetProperty("maxLength").GetInt32()).IsEqualTo(12);
        await Assert.That(parameterSchema.GetProperty("pattern").GetString()).IsEqualTo("^[A-Z]+$");

        var contracts = FileText(files, HttpContractEmitter.ContractsPath);
        var client = FileText(files, HttpContractEmitter.ClientPath);
        await Assert.That(contracts).Contains("public decimal? Price { get; init; } = 1.5m;");
        await Assert.That(contracts).Contains("public long? Quantity { get; init; } = 0;");
        await Assert.That(contracts).Contains("public string? Note { get; init; } = \"none\";");
        await Assert.That(contracts).Contains("public string? Tier { get; init; } = \"tier\";");
        await Assert.That(contracts).Contains("public Tier? Level { get; init; } = global::Poly.Generated.Client.Tier.Basic;");
        await Assert.That(contracts).Contains("public bool? Active { get; init; } = true;");
        await Assert.That(contracts).DoesNotContain("public long Quantity { get; init; } = 0;");
        await Assert.That(contracts).DoesNotContain("public decimal Price { get; init; } = 1.5m;");
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("CatalogContractClient", [
            ("ApiContracts.g.cs", contracts),
            ("ApiClient.g.cs", client),
        ]);
        await Assert.That(string.Join("\n", diagnostics.Select(diagnostic => diagnostic.ToString()))).IsEqualTo("");

        var problems = OpenApi31Problems(openApi.RootElement);
        await Assert.That(string.Join("\n", problems)).IsEqualTo("");
    }

    [Test]
    public async Task NestedReadDtoNavigation_IsNullableInGeneratedHostManifestOpenApiAndClient() {
        var compiled = Compile();
        var orders = Document(compiled, "orders.poly");
        var model = HttpContractModel.FromCatalog(orders.Catalog!, "Orders")!;

        var lineReadDto = model.Types.Single(type => type.Name == "LineReadDto");
        var orderProperty = lineReadDto.Properties.Single(property => property.Name == "order");
        await Assert.That(orderProperty.Type).IsEqualTo("OrderReadDto?");

        var files = HttpContractEmitter.Plan([model]);
        using var manifest = JsonDocument.Parse(FileText(files, HttpContractEmitter.OperationsPath));
        var manifestLine = manifest.RootElement.GetProperty("types").EnumerateArray()
            .Single(type => type.GetProperty("name").GetString() == "LineReadDto");
        var manifestOrder = manifestLine.GetProperty("properties").EnumerateArray()
            .Single(property => property.GetProperty("name").GetString() == "order");
        await Assert.That(manifestOrder.GetProperty("type").GetString()).IsEqualTo("OrderReadDto?");

        using var openApi = JsonDocument.Parse(FileText(files, HttpContractEmitter.OpenApiPath));
        var lineSchema = openApi.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("LineReadDto");
        var orderSchema = lineSchema.GetProperty("properties").GetProperty("order");
        var alternatives = orderSchema.GetProperty("anyOf").EnumerateArray().ToList();
        await Assert.That(alternatives.Any(schema =>
            schema.TryGetProperty("type", out var type) && type.GetString() == "null")).IsTrue();
        await Assert.That(alternatives.Any(schema =>
            schema.TryGetProperty("$ref", out var reference)
            && reference.GetString() == "#/components/schemas/OrderReadDto")).IsTrue();
        await Assert.That(lineSchema.TryGetProperty("required", out var required)).IsTrue();
        var requiredNames = required.EnumerateArray().Select(name => name.GetString()!).ToList();
        await Assert.That(requiredNames.Contains("order")).IsFalse();
        await Assert.That(requiredNames).IsEquivalentTo(["id", "qty"]);

        var contracts = FileText(files, HttpContractEmitter.ContractsPath);
        await Assert.That(contracts).Contains("public OrderReadDto? Order { get; init; }");
        var generatedDtos = orders.Files.Single(file => file.FileName.EndsWith("Dtos.cs", StringComparison.Ordinal)).Source;
        await Assert.That(generatedDtos).Contains("public LineReadDto(string id, long qty, OrderReadDto? order)");
    }

    private static IReadOnlyList<string> OpenApi31Problems(JsonElement root) {
        var problems = new List<string>();
        var allowedTypes = new HashSet<string>(StringComparer.Ordinal) {
            "string", "number", "integer", "boolean", "array", "object", "null",
        };
        if (root.ValueKind != JsonValueKind.Object) {
            problems.Add("document is not an object");
            return problems;
        }
        if (!root.TryGetProperty("openapi", out var version)
            || version.ValueKind != JsonValueKind.String
            || !version.GetString()!.StartsWith("3.1.", StringComparison.Ordinal))
            problems.Add("openapi version is not 3.1.x");
        if (!root.TryGetProperty("info", out var info)
            || info.ValueKind != JsonValueKind.Object
            || !info.TryGetProperty("title", out _) || !info.TryGetProperty("version", out _))
            problems.Add("info does not carry title and version");
        var schemaRefs = new List<string>();
        void WalkSchema(JsonElement schema, string location) {
            if (schema.ValueKind != JsonValueKind.Object) {
                problems.Add($"{location}: schema is not an object");
                return;
            }
            if (schema.TryGetProperty("$ref", out var reference)) {
                if (reference.ValueKind != JsonValueKind.String
                    || !reference.GetString()!.StartsWith("#/components/schemas/", StringComparison.Ordinal))
                    problems.Add($"{location}: invalid $ref");
                else
                    schemaRefs.Add(reference.GetString()!);
                return;
            }
            if (schema.TryGetProperty("type", out var type)) {
                if (type.ValueKind == JsonValueKind.String) {
                    if (!allowedTypes.Contains(type.GetString()!))
                        problems.Add($"{location}: invalid type '{type.GetString()}'");
                }
                else if (type.ValueKind == JsonValueKind.Array) {
                    var values = type.EnumerateArray().Select(item => item.GetString()).ToList();
                    if (values.Count == 0 || values.Any(value => value is null || !allowedTypes.Contains(value))
                        || values.Distinct(StringComparer.Ordinal).Count() != values.Count)
                        problems.Add($"{location}: invalid type array");
                }
                else {
                    problems.Add($"{location}: type is neither string nor array");
                }
            }
            if (schema.TryGetProperty("items", out var items))
                WalkSchema(items, location + ".items");
            if (schema.TryGetProperty("properties", out var properties)) {
                if (properties.ValueKind != JsonValueKind.Object) problems.Add($"{location}: properties is not an object");
                else {
                    foreach (var property in properties.EnumerateObject())
                        WalkSchema(property.Value, location + ".properties." + property.Name);
                }
            }
            if (schema.TryGetProperty("required", out var required)) {
                if (required.ValueKind != JsonValueKind.Array
                    || required.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
                    problems.Add($"{location}: required is not a string array");
            }
            foreach (var keyword in new[] { "minLength", "maxLength" }) {
                if (schema.TryGetProperty(keyword, out var bound)
                    && (bound.ValueKind != JsonValueKind.Number || !bound.TryGetInt32(out var number) || number < 0))
                    problems.Add($"{location}: invalid {keyword}");
            }
            foreach (var keyword in new[] { "minimum", "maximum" }) {
                if (schema.TryGetProperty(keyword, out var bound) && bound.ValueKind != JsonValueKind.Number)
                    problems.Add($"{location}: invalid {keyword}");
            }
            if (schema.TryGetProperty("pattern", out var pattern) && pattern.ValueKind != JsonValueKind.String)
                problems.Add($"{location}: invalid pattern");
            foreach (var keyword in new[] { "anyOf", "oneOf" }) {
                if (!schema.TryGetProperty(keyword, out var alternatives))
                    continue;
                if (alternatives.ValueKind != JsonValueKind.Array || alternatives.GetArrayLength() == 0) {
                    problems.Add($"{location}: invalid {keyword}");
                    continue;
                }
                var index = 0;
                foreach (var alternative in alternatives.EnumerateArray())
                    WalkSchema(alternative, $"{location}.{keyword}[{index++}]");
            }
        }

        var operationIds = new HashSet<string>(StringComparer.Ordinal);
        if (!root.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Object) {
            problems.Add("paths is not an object");
        }
        else {
            foreach (var path in paths.EnumerateObject()) {
                if (!path.Name.StartsWith('/')) problems.Add($"path '{path.Name}' does not start with '/'");
                if (path.Value.ValueKind != JsonValueKind.Object) {
                    problems.Add($"path '{path.Name}' is not an object");
                    continue;
                }
                foreach (var method in path.Value.EnumerateObject()) {
                    if (method.Name is not ("get" or "put" or "post" or "delete" or "patch" or "head" or "options" or "trace"))
                        continue;
                    var location = $"{method.Name} {path.Name}";
                    var operation = method.Value;
                    if (!operation.TryGetProperty("operationId", out var operationId)
                        || operationId.ValueKind != JsonValueKind.String
                        || string.IsNullOrEmpty(operationId.GetString()))
                        problems.Add($"{location}: missing operationId");
                    else if (!operationIds.Add(operationId.GetString()!))
                        problems.Add($"{location}: duplicate operationId");
                    if (!operation.TryGetProperty("responses", out var responses)
                        || responses.ValueKind != JsonValueKind.Object
                        || !responses.EnumerateObject().Any())
                        problems.Add($"{location}: missing responses");
                    else {
                        foreach (var response in responses.EnumerateObject()) {
                            if (response.Name != "default"
                                && (response.Name.Length != 3 || !response.Name.All(char.IsDigit)))
                                problems.Add($"{location}: invalid response key '{response.Name}'");
                            if (response.Value.ValueKind != JsonValueKind.Object
                                || !response.Value.TryGetProperty("description", out var description)
                                || description.ValueKind != JsonValueKind.String)
                                problems.Add($"{location}: response '{response.Name}' lacks description");
                            if (response.Value.TryGetProperty("content", out var content)) {
                                if (content.ValueKind != JsonValueKind.Object)
                                    problems.Add($"{location}: response '{response.Name}' content is not an object");
                                else {
                                    foreach (var media in content.EnumerateObject()) {
                                        if (!media.Value.TryGetProperty("schema", out var mediaSchema))
                                            problems.Add($"{location}: media '{media.Name}' lacks schema");
                                        else
                                            WalkSchema(mediaSchema, $"{location}.{response.Name}.{media.Name}");
                                    }
                                }
                            }
                        }
                    }
                    if (operation.TryGetProperty("requestBody", out var requestBody)
                        && requestBody.TryGetProperty("content", out var requestContent)) {
                        foreach (var media in requestContent.EnumerateObject()) {
                            if (!media.Value.TryGetProperty("schema", out var requestSchema))
                                problems.Add($"{location}: request media '{media.Name}' lacks schema");
                            else
                                WalkSchema(requestSchema, $"{location}.requestBody.{media.Name}");
                        }
                    }
                }
            }
        }
        JsonElement schemas = default;
        if (!root.TryGetProperty("components", out var components)
            || !components.TryGetProperty("schemas", out schemas)
            || schemas.ValueKind != JsonValueKind.Object) {
            problems.Add("components.schemas is not an object");
        }
        else {
            foreach (var schema in schemas.EnumerateObject())
                WalkSchema(schema.Value, "components.schemas." + schema.Name);
        }
        foreach (var reference in schemaRefs.Distinct(StringComparer.Ordinal)) {
            var name = reference["#/components/schemas/".Length..];
            if (schemas.ValueKind != JsonValueKind.Object || !schemas.TryGetProperty(name, out _))
                problems.Add($"unresolved schema reference '{reference}'");
        }
        return problems;
    }
}