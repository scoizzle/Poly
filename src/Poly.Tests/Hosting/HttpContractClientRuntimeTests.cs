using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Hosting;

/// <summary>
/// Runtime behavior of the emitted <c>PolyApiClient</c>: request shape, success deserialization, cancellation
/// propagation, problem+json errors, and the detail-only null-on-404 contract.
/// </summary>
public sealed class HttpContractClientRuntimeTests {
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
          Level: Meter default(Documents)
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

    private sealed record EmittedClient(Assembly Assembly, Type ClientType);

    private const string Bff = """
        domain Bff
        uses billing
        uses http

        EntitlementView: public view (entitlementId: Entitlement.Id) {
          route GET "/api/entitlements/{entitlementId}"
          notFoundNull "bff.entitlement_not_found"
          entitlement: Entitlement where Id == entitlementId
          entitlementKey: entitlement.Id
          limit: entitlement.Limit
        }
        """;

    private static readonly Lazy<EmittedClient> Client = new(CompileEmittedClient);

    private static EmittedClient CompileEmittedClient() {
        var dir = HostingTestSupport.TempDir();
        File.WriteAllText(Path.Combine(dir, "billing.poly"), Billing);
        File.WriteAllText(Path.Combine(dir, "orders.poly"), Orders);
        File.WriteAllText(Path.Combine(dir, "bff.poly"), Bff);
        var outDir = Path.Combine(dir, "out");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(["build", dir, "--out", outDir], TextReader.Null, false, stdout, stderr);
        if (exit != 0)
            throw new InvalidOperationException(stdout.ToString() + stderr.ToString());

        var contracts = File.ReadAllText(Path.Combine(outDir, "ApiClient", "ApiContracts.g.cs"));
        var client = File.ReadAllText(Path.Combine(outDir, "ApiClient", "ApiClient.g.cs"));
        var references = RoslynReferences.Platform
            .Concat([
                RoslynReferences.Of(typeof(HttpClient).Assembly),
                RoslynReferences.Of(typeof(HttpStatusCode).Assembly),
                RoslynReferences.Of(typeof(JsonSerializer).Assembly),
            ])
            .GroupBy(reference => reference.Display, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        var trees = new[] {
            CSharpSyntaxTree.ParseText(contracts, path: "ApiContracts.g.cs"),
            CSharpSyntaxTree.ParseText(client, path: "ApiClient.g.cs"),
        };
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithGeneralDiagnosticOption(ReportDiagnostic.Error);
        var compilation = CSharpCompilation.Create(
            "RuntimeApiClient_" + Guid.NewGuid().ToString("N"), trees, references, options);
        using var pe = new MemoryStream();
        var emit = compilation.Emit(pe);
        if (!emit.Success)
            throw new InvalidOperationException(string.Join("\n", emit.Diagnostics
                .Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                .Select(diagnostic => diagnostic.ToString())));
        var assembly = System.Reflection.Assembly.Load(pe.ToArray());
        var clientType = assembly.GetType("Poly.Generated.Client.PolyApiClient")
            ?? throw new InvalidOperationException("PolyApiClient was not emitted.");
        return new EmittedClient(assembly, clientType);
    }

    private sealed record RecordedRequest(
        string Method, string Path, string? ContentType, string? Body, CancellationToken CancellationToken);

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler {
        public RecordedRequest? Request { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) {
            string? body = null;
            if (request.Content is not null && !cancellationToken.IsCancellationRequested)
                body = await request.Content.ReadAsStringAsync(cancellationToken);
            Request = new RecordedRequest(
                request.Method.Method,
                request.RequestUri!.PathAndQuery,
                request.Content?.Headers.ContentType?.MediaType,
                body,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return await respond(request, cancellationToken);
        }
    }

    private sealed class Harness {
        private readonly EmittedClient _client = Client.Value;
        public RecordingHandler Handler { get; }
        private readonly object _instance;

        public Harness(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) {
            Handler = new RecordingHandler(respond);
            _instance = Activator.CreateInstance(_client.ClientType, [
                new HttpClient(Handler) { BaseAddress = new Uri("http://localhost") },
            ])!;
        }

        public RecordedRequest Request => Handler.Request!;

        public object Contract(string name, params (string Name, object? Value)[] properties) {
            var type = _client.Assembly.GetType("Poly.Generated.Client." + name)
                ?? throw new InvalidOperationException($"Contract type '{name}' was not emitted.");
            var instance = Activator.CreateInstance(type)!;
            foreach (var (propertyName, value) in properties) {
                var property = type.GetProperty(propertyName)
                    ?? throw new InvalidOperationException($"Property '{name}.{propertyName}' was not emitted.");
                property.SetValue(instance, value);
            }
            return instance;
        }

        public object? Property(object? value, string name) =>
            value?.GetType().GetProperty(name)?.GetValue(value);

        public async Task<object?> CallAsync(string methodName, params object?[] arguments) {
            var method = _client.ClientType.GetMethod(methodName)
                ?? throw new InvalidOperationException($"Client method '{methodName}' was not emitted.");
            var task = (Task)method.Invoke(_instance, arguments)!;
            await task;
            return task.GetType().GetProperty("Result")?.GetValue(task);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body, string mediaType = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    private static async Task<Exception> CaptureAsync(Func<Task> action) {
        try {
            await action();
        }
        catch (Exception exception) {
            return exception;
        }
        throw new InvalidOperationException("Expected the client call to throw.");
    }

    [Test]
    public async Task DetailGet_Success_DeserializesCamelCaseJsonAndPassesCancellationToken() {
        var harness = new Harness((_, _) => Task.FromResult(Json(HttpStatusCode.OK,
            """{"id":"ord_1","label":"First","level":"Writes","counter":7}""")));
        using var cts = new CancellationTokenSource();

        var result = await harness.CallAsync("OrdersGetOrderAsync", "ord_1", cts.Token);

        await Assert.That(harness.Request.Method).IsEqualTo("GET");
        await Assert.That(harness.Request.Path).IsEqualTo("/api/orders/ord_1");
        await Assert.That(harness.Request.CancellationToken.CanBeCanceled).IsTrue();
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.GetType().Name).IsEqualTo("OrderReadDto");
        await Assert.That(harness.Property(result, "Id")).IsEqualTo("ord_1");
        await Assert.That(harness.Property(result, "Label")).IsEqualTo("First");
        await Assert.That(harness.Property(result, "Counter")).IsEqualTo(7L);
        await Assert.That(harness.Property(result, "Level")!.ToString()).IsEqualTo("Writes");
    }

    [Test]
    public async Task CancelledToken_PropagatesToHandlerAndEndsWithCancellationException() {
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = new Harness(async (_, token) => {
            entered.TrySetResult(token);
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var cts = new CancellationTokenSource();
        var call = harness.CallAsync("OrdersGetOrderAsync", "ord_1", cts.Token);
        var handlerToken = await entered.Task;
        await Assert.That(handlerToken.CanBeCanceled).IsTrue();

        cts.Cancel();
        var exception = await CaptureAsync(() => call);

        await Assert.That(exception is OperationCanceledException or TaskCanceledException).IsTrue()
            .Because(exception.GetType().FullName ?? exception.GetType().Name);
        await Assert.That(handlerToken.IsCancellationRequested).IsTrue();
    }

    [Test]
    public async Task CreatePost_Success_SendsCamelCaseJsonAndDeserializesCreatedEntity() {
        var harness = new Harness((_, _) => Task.FromResult(Json(HttpStatusCode.Created,
            """{"id":"ord_2","label":"New","level":"Documents","counter":0}""")));
        var request = harness.Contract("OrderDto", ("Label", "New"), ("EntitlementId", "ent_1"));

        var result = await harness.CallAsync("OrdersCreateOrderAsync", request, CancellationToken.None);

        await Assert.That(harness.Request.Method).IsEqualTo("POST");
        await Assert.That(harness.Request.Path).IsEqualTo("/api/orders");
        await Assert.That(harness.Request.ContentType).IsEqualTo("application/json");
        using var body = JsonDocument.Parse(harness.Request.Body!);
        await Assert.That(body.RootElement.GetProperty("label").GetString()).IsEqualTo("New");
        await Assert.That(body.RootElement.GetProperty("entitlementId").GetString()).IsEqualTo("ent_1");
        await Assert.That(body.RootElement.TryGetProperty("Label", out _)).IsFalse();
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.GetType().Name).IsEqualTo("Order");
        await Assert.That(harness.Property(result, "Label")).IsEqualTo("New");
    }

    [Test]
    public async Task VoidAction_NoContent_Succeeds() {
        var harness = new Harness((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));
        var request = harness.Contract("RecordDto", ("Charge", harness.Contract("UsageCharge", ("Meter", Enum.Parse(
            Client.Value.Assembly.GetType("Poly.Generated.Client.Meter")!, "Writes")), ("Quantity", 3L))));

        await harness.CallAsync("OrdersOrderRecordAsync", "ord_1", request, CancellationToken.None);

        await Assert.That(harness.Request.Method).IsEqualTo("POST");
        await Assert.That(harness.Request.Path).IsEqualTo("/api/orders/ord_1/record");
        using var body = JsonDocument.Parse(harness.Request.Body!);
        await Assert.That(body.RootElement.GetProperty("charge").GetProperty("meter").GetString()).IsEqualTo("Writes");
    }

    [Test]
    public async Task NonSuccess400_ThrowsPolyApiExceptionWithProblemDetailAndCode() {
        var harness = new Harness((_, _) => Task.FromResult(Json(HttpStatusCode.BadRequest,
            """{"title":"Bad Request","status":400,"detail":"counter must be positive","code":"orders.invalid" }""",
            "application/problem+json")));

        var exception = await CaptureAsync(() => harness.CallAsync("OrdersGetOrderAsync", "ord_1", CancellationToken.None));

        await Assert.That(exception.GetType().Name).IsEqualTo("PolyApiException");
        await Assert.That(harness.Property(exception, "StatusCode")).IsEqualTo(400);
        var problem = harness.Property(exception, "Problem");
        await Assert.That(problem).IsNotNull();
        await Assert.That(harness.Property(problem, "Detail")).IsEqualTo("counter must be positive");
        await Assert.That(harness.Property(problem, "Code")).IsEqualTo("orders.invalid");
        await Assert.That(harness.Property(exception, "Code")).IsEqualTo("orders.invalid");
    }

    [Test]
    public async Task DetailGet404_WithNotFoundNullCode_ReturnsNull() {
        var harness = new Harness((_, _) => Task.FromResult(Json(HttpStatusCode.NotFound,
            """{"title":"Not Found","status":404,"code":"orders.order_not_found"}""",
            "application/problem+json")));

        var result = await harness.CallAsync("OrdersGetOrderAsync", "missing", CancellationToken.None);

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task DetailGet404_WithDifferentCode_ThrowsPolyApiException() {
        var harness = new Harness((_, _) => Task.FromResult(Json(HttpStatusCode.NotFound,
            """{"title":"Not Found","status":404,"detail":"no such resource","code":"auth/unknown-resource"}""",
            "application/problem+json")));

        var exception = await CaptureAsync(() => harness.CallAsync("OrdersGetOrderAsync", "missing", CancellationToken.None));

        await Assert.That(exception.GetType().Name).IsEqualTo("PolyApiException");
        await Assert.That(harness.Property(exception, "StatusCode")).IsEqualTo(404);
        var problem = harness.Property(exception, "Problem");
        await Assert.That(harness.Property(problem, "Code")).IsEqualTo("auth/unknown-resource");
    }

    [Test]
    public async Task NonDetailRoute404_WithDetailCode_ThrowsPolyApiException() {
        var harness = new Harness((_, _) => Task.FromResult(Json(HttpStatusCode.NotFound,
            """{"title":"Not Found","status":404,"code":"orders.order_not_found"}""",
            "application/problem+json")));

        var exception = await CaptureAsync(() => harness.CallAsync("OrdersListOrdersAsync", CancellationToken.None));

        await Assert.That(exception.GetType().Name).IsEqualTo("PolyApiException");
        await Assert.That(harness.Property(exception, "StatusCode")).IsEqualTo(404);
        var problem = harness.Property(exception, "Problem");
        await Assert.That(harness.Property(problem, "Code")).IsEqualTo("orders.order_not_found");
    }

    [Test]
    public async Task CompositionView404_WithCanonicalCode_ReturnsNullAndCarriesAlias() {
        var harness = new Harness((_, _) => Task.FromResult(Json(HttpStatusCode.NotFound,
            """{"title":"Not Found","status":404,"code":"Bff.EntitlementView.NotFound","alias":"bff.entitlement_not_found"}""",
            "application/problem+json")));

        var result = await harness.CallAsync("BffGetEntitlementViewAsync", "missing", CancellationToken.None);

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task CompositionView404_WithAliasInCodeInsteadOfCanonical_ThrowsWithAlias() {
        var harness = new Harness((_, _) => Task.FromResult(Json(HttpStatusCode.NotFound,
            """{"title":"Not Found","status":404,"code":"bff.entitlement_not_found","alias":"bff.entitlement_not_found"}""",
            "application/problem+json")));

        var exception = await CaptureAsync(() => harness.CallAsync("BffGetEntitlementViewAsync", "missing", CancellationToken.None));

        await Assert.That(exception.GetType().Name).IsEqualTo("PolyApiException");
        await Assert.That(harness.Property(exception, "StatusCode")).IsEqualTo(404);
        var problem = harness.Property(exception, "Problem");
        await Assert.That(harness.Property(problem, "Code")).IsEqualTo("bff.entitlement_not_found");
        await Assert.That(harness.Property(exception, "Alias")).IsEqualTo("bff.entitlement_not_found");
    }

}