using System.Globalization;
using System.Reflection;
using System.Text.Json;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>#1982: authored failure messages and catalogs travel through operations.json, OpenAPI and the typed client.</summary>
public sealed class FailureMessageContractTests {
    private const string Orders = """
        domain Orders
        uses sqlite
        uses http

        Order: public entity key(Id) {
          Id: Text
          Code: Text default("A-1")
          Amount: Number default(0)
          Held: Boolean default(false)
          NotHeld: policy { Held is false } or "Order is on hold"
          Pay: public action (amount: Number)
            require InvalidAmount: amount > 0 or "Amount must be positive, got {amount}"
            require Held: Held is false or Messages.orders.notReady
          { assign Amount to amount }
        }

        Messages: messages {
          locale "en"
          orders.notReady: "Order has nothing to pay"
          orders.amount: "Amount must be positive, got {amount:number(2)}"
          title Forbidden: "Not allowed"
          culture "fr" {
            orders.notReady: "La commande n'a rien à payer"
          }
        }
        """;

    private const string PlainOrders = """
        domain PlainOrders
        uses sqlite
        uses http

        Order: public entity key(Id) {
          Id: Text
          Amount: Number default(0)
          Pay: public action (amount: Number)
            require amount > 0
          { assign Amount to amount }
        }
        """;

    private const string Authoring = """
        domain Authoring
        uses sqlite

        Document: internal entity key(Id) {
          Id: Text
          Title: Text
          Rename: internal action (title: Text) { assign Title to title }
        }
        """;

    private const string Bff = """
        domain Bff
        uses authoring
        uses http

        Ops: public entity {
          doc: Document
          Save: public action (request: Text) {
            route PUT "/api/documents/{docId}"
            failure Conflict status 409 or "Save conflict; retry"
            invoke doc.Rename(title: request)
          }
        }
        """;

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled;
    }

    private static string FileText(IReadOnlyList<HttpContractFile> files, string relativePath) =>
        files.Single(file => file.RelativePath == relativePath).Text;

    private static HttpContractModel Model(WorkspaceCompileResult compiled, string file, string domain) =>
        HttpContractModel.FromCatalog(
            compiled.Documents.Single(document => Path.GetFileName(document.File) == file).Catalog!, domain)!;

    [Test]
    public async Task Messages_CarryThroughManifestOpenApiAndTypedClient() {
        var model = Model(Compile(("orders.poly", Orders)), "orders.poly", "Orders");

        await Assert.That(model.Messages.HasContent).IsTrue();
        await Assert.That(model.Messages.Authored.Select(message => message.Code).ToList())
            .Contains("Orders.Order.Pay.InvalidAmount");
        await Assert.That(model.Messages.Authored.Single(message => message.Code == "Orders.Order.Pay.InvalidAmount").Template)
            .IsEqualTo("Amount must be positive, got {amount}");
        await Assert.That(model.Messages.Templates["en"]["orders.notReady"]).IsEqualTo("Order has nothing to pay");
        await Assert.That(model.Messages.Templates["en"]["orders.amount"]).IsEqualTo("Amount must be positive, got {amount:number(2)}");
        await Assert.That(model.Messages.Templates["fr"]["orders.notReady"]).IsEqualTo("La commande n'a rien à payer");
        await Assert.That(model.Messages.Titles["en"]["Forbidden"]).IsEqualTo("Not allowed");
        await Assert.That(model.Messages.DefaultLocales).IsEquivalentTo(["en"]);

        var files = HttpContractEmitter.Plan([model]);
        using var manifest = JsonDocument.Parse(FileText(files, HttpContractEmitter.OperationsPath));
        var messages = manifest.RootElement.GetProperty("messages");
        var authored = messages.GetProperty("authored").EnumerateArray()
            .Single(message => message.GetProperty("code").GetString() == "Orders.Order.Pay.InvalidAmount");
        await Assert.That(authored.GetProperty("template").GetString())
            .IsEqualTo("Amount must be positive, got {amount}");
        await Assert.That(messages.GetProperty("templates").GetProperty("en")
            .GetProperty("orders.amount").GetString()).IsEqualTo("Amount must be positive, got {amount:number(2)}");
        await Assert.That(messages.GetProperty("templates").GetProperty("fr")
            .GetProperty("orders.notReady").GetString()).IsEqualTo("La commande n'a rien à payer");
        await Assert.That(messages.GetProperty("titles").GetProperty("en")
            .GetProperty("Forbidden").GetString()).IsEqualTo("Not allowed");

        using var openApi = JsonDocument.Parse(FileText(files, HttpContractEmitter.OpenApiPath));
        var openApiMessages = openApi.RootElement.GetProperty("x-poly-messages");
        await Assert.That(openApiMessages.GetProperty("templates").GetProperty("fr")
            .GetProperty("orders.notReady").GetString()).IsEqualTo("La commande n'a rien à payer");
        await Assert.That(openApiMessages.GetProperty("titles").GetProperty("en")
            .GetProperty("Forbidden").GetString()).IsEqualTo("Not allowed");

        var contracts = FileText(files, HttpContractEmitter.ContractsPath);
        var client = FileText(files, HttpContractEmitter.ClientPath);
        await Assert.That(contracts).Contains("public string? MessageKey { get; }");
        await Assert.That(contracts).Contains("public string Localize(global::System.Globalization.CultureInfo culture)");
        await Assert.That(client).Contains("public static class PolyApiMessages");
        await Assert.That(client).Contains("public static string? Template(string keyOrCode, string culture)");
        await Assert.That(client).Contains("public static string? Title(string kind, string culture)");
        await Assert.That(client).Contains("record FailureMessageArgument");
        await Assert.That(client).Contains("static class FailureMessageFormat");
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("MessagesApiClient", [
            ("ApiContracts.g.cs", contracts),
            ("ApiClient.g.cs", client),
        ]);
        await Assert.That(string.Join("\n", diagnostics.Select(diagnostic => diagnostic.ToString()))).IsEqualTo("");
    }

    [Test]
    public async Task PolyApiMessages_FallsBackFromExactCultureToParentToLocale_AndLocalizeFormats() {
        var model = Model(Compile(("orders.poly", Orders)), "orders.poly", "Orders");
        var files = HttpContractEmitter.Plan([model]);
        var assembly = ExportedCSharp.CompileAndLoad([
            ("ApiContracts.g.cs", FileText(files, HttpContractEmitter.ContractsPath)),
            ("ApiClient.g.cs", FileText(files, HttpContractEmitter.ClientPath)),
        ], "MessagesClientRuntime");
        var messagesType = assembly.GetType("Poly.Generated.Client.PolyApiMessages")!;
        var template = messagesType.GetMethod("Template", BindingFlags.Public | BindingFlags.Static)!;
        var title = messagesType.GetMethod("Title", BindingFlags.Public | BindingFlags.Static)!;

        await Assert.That((string?)template.Invoke(null, ["orders.notReady", "fr"])).IsEqualTo("La commande n'a rien à payer");
        await Assert.That((string?)template.Invoke(null, ["orders.notReady", "fr-CA"])).IsEqualTo("La commande n'a rien à payer");
        await Assert.That((string?)template.Invoke(null, ["orders.notReady", "de-DE"])).IsEqualTo("Order has nothing to pay");
        await Assert.That((string?)title.Invoke(null, ["Forbidden", "fr-CA"])).IsEqualTo("Not allowed");

        var problemType = assembly.GetType("Poly.Generated.Client.Problem")!;
        var exceptionType = assembly.GetType("Poly.Generated.Client.PolyApiException")!;
        var localize = exceptionType.GetMethod("Localize", BindingFlags.Public | BindingFlags.Instance)!;

        object MakeException(string code, string? messageKey, string? detail, Dictionary<string, object?>? arguments) {
            var problem = Activator.CreateInstance(problemType)!;
            problemType.GetProperty("Code")!.SetValue(problem, code);
            problemType.GetProperty("MessageKey")!.SetValue(problem, messageKey);
            problemType.GetProperty("Detail")!.SetValue(problem, detail);
            problemType.GetProperty("Arguments")!.SetValue(problem, arguments);
            return Activator.CreateInstance(exceptionType, [409, problem])!;
        }

        var french = MakeException("Orders.Order.Pay.Held", "orders.notReady", "fallback", null);
        await Assert.That((string)localize.Invoke(french, [CultureInfo.GetCultureInfo("fr-CA")])!)
            .IsEqualTo("La commande n'a rien à payer");

        var formatted = MakeException("Orders.Order.Pay.InvalidAmount", "orders.amount", "fallback",
            new Dictionary<string, object?> { ["amount"] = JsonDocument.Parse("12.345").RootElement.Clone() });
        await Assert.That((string)localize.Invoke(formatted, [CultureInfo.GetCultureInfo("en-US")])!)
            .IsEqualTo("Amount must be positive, got 12.35");

        var fallback = MakeException("Orders.Order.Unknown", null, "raw detail", null);
        await Assert.That((string)localize.Invoke(fallback, [CultureInfo.InvariantCulture])!)
            .IsEqualTo("raw detail");
    }

    [Test]
    public async Task CompositionRouteFailureOverride_CarriesMessageInManifestAndOpenApi() {
        var compiled = Compile(("authoring.poly", Authoring), ("bff.poly", Bff));
        var model = Model(compiled, "bff.poly", "Bff");
        var files = HttpContractEmitter.Plan([model]);
        var routeOverride = "Save conflict; retry";

        using var manifest = JsonDocument.Parse(FileText(files, HttpContractEmitter.OperationsPath));
        var operation = manifest.RootElement.GetProperty("operations").EnumerateArray()
            .Single(candidate => candidate.GetProperty("path").GetString() == "/api/documents/{docId}");
        var failure = operation.GetProperty("failures").EnumerateArray()
            .Single(entry => entry.GetProperty("code").GetString() == "Conflict");
        await Assert.That(failure.GetProperty("status").GetInt32()).IsEqualTo(409);
        await Assert.That(failure.GetProperty("message").GetString()).IsEqualTo(routeOverride);

        using var openApi = JsonDocument.Parse(FileText(files, HttpContractEmitter.OpenApiPath));
        var openApiFailure = openApi.RootElement.GetProperty("paths")
            .GetProperty("/api/documents/{docId}").GetProperty("put")
            .GetProperty("x-poly-failures").EnumerateArray()
            .Single(entry => entry.GetProperty("code").GetString() == "Conflict");
        await Assert.That(openApiFailure.GetProperty("message").GetString()).IsEqualTo(routeOverride);

        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("CompositionRouteClient", [
            ("ApiContracts.g.cs", FileText(files, HttpContractEmitter.ContractsPath)),
            ("ApiClient.g.cs", FileText(files, HttpContractEmitter.ClientPath)),
        ]);
        await Assert.That(string.Join("\n", diagnostics.Select(diagnostic => diagnostic.ToString()))).IsEqualTo("");
    }

    [Test]
    public async Task DomainWithoutMessages_EmitsNoMessagesOrPolyApiMessages() {
        var model = Model(Compile(("plain.poly", PlainOrders)), "plain.poly", "PlainOrders");
        await Assert.That(model.Messages.HasContent).IsFalse();
        var files = HttpContractEmitter.Plan([model]);

        using var manifest = JsonDocument.Parse(FileText(files, HttpContractEmitter.OperationsPath));
        await Assert.That(manifest.RootElement.TryGetProperty("messages", out _)).IsFalse();
        using var openApi = JsonDocument.Parse(FileText(files, HttpContractEmitter.OpenApiPath));
        await Assert.That(openApi.RootElement.TryGetProperty("x-poly-messages", out _)).IsFalse();

        var contracts = FileText(files, HttpContractEmitter.ContractsPath);
        var client = FileText(files, HttpContractEmitter.ClientPath);
        await Assert.That(contracts).DoesNotContain("Localize(");
        await Assert.That(client).DoesNotContain("PolyApiMessages");
        await Assert.That(client).DoesNotContain("FailureMessageFormat");
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("PlainApiClient", [
            ("ApiContracts.g.cs", contracts),
            ("ApiClient.g.cs", client),
        ]);
        await Assert.That(string.Join("\n", diagnostics.Select(diagnostic => diagnostic.ToString()))).IsEqualTo("");
    }
}
