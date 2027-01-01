using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// #1921 / D7: the composition Host's ProblemDetails transport delegates kind→status to the one
/// shared DomainFailureStatus table (including Unauthenticated→401 and Forbidden→403) and keeps
/// the model-derived failure code in the ProblemDetails body.
/// </summary>
public sealed class CompositionProblemDetailsTransportTests {
    private const string Shop = """
        domain Shop
        uses sqlite

        Item: internal entity key(Id) {
          Id: Text
        }
        """;

    private const string Bff = """
        domain Bff
        uses shop
        uses http

        ItemView: public view (itemId: Item.Id) {
          route GET "/api/items/{itemId}"
          item: Item where Id == itemId
          id: item.Id
        }
        """;

    // A host message provider (#1982) that answers one key asynchronously and defers every other key.
    private const string TestMessageSource = """
        namespace Poly.Tests.Messages;

        public sealed class TestMessageSource : global::Poly.Runtime.IFailureMessageSource
        {
            public async global::System.Threading.Tasks.ValueTask<string?> TryGetTemplateAsync(
                string key, string culture, global::System.Threading.CancellationToken cancellationToken)
            {
                await global::System.Threading.Tasks.Task.Yield();
                return key == "provided" ? "From the provider: {amount}" : null;
            }
        }
        """;

    private static Assembly CompileTransport() {
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("shop.poly", Shop),
                new WorkspaceDocument("bff.poly", Bff),
            ]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        string File(string path) => plan.Files.Single(file => file.RelativePath == path).Text;

        var compilation = CSharpCompilation.Create(
            "CompositionProblemDetailsTransport",
            [
                CSharpSyntaxTree.ParseText(File("Poly.Runtime/Poly.Runtime.cs"), path: "Poly.Runtime.cs"),
                CSharpSyntaxTree.ParseText(File("Poly.Runtime/Poly.Runtime.Http.cs"), path: "Poly.Runtime.Http.cs"),
                CSharpSyntaxTree.ParseText(File("Host/ProblemDetailsTransport.cs"), path: "ProblemDetailsTransport.cs"),
                CSharpSyntaxTree.ParseText(File("Host/FailureProblem.cs"), path: "FailureProblem.cs"),
                CSharpSyntaxTree.ParseText(TestMessageSource, path: "TestMessageSource.cs"),
            ],
            RoslynReferences.Host,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        using var pe = new MemoryStream();
        TestTimingCounters.RecordRoslynEmit();
        var emit = compilation.Emit(pe);
        if (!emit.Success)
            throw new InvalidOperationException(string.Join("\n", emit.Diagnostics
                .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                .Select(d => d.ToString())));
        pe.Position = 0;
        return new AssemblyLoadContext("CompositionProblemDetailsTransport", isCollectible: true).LoadFromStream(pe);
    }

    private static async Task<JsonDocument> ExecuteProblemAsync(
        Assembly assembly, string kind, string code, int expectedStatus, string expectedTitle) {
        var failureType = assembly.GetType("Poly.Runtime.DomainFailure")!;
        var failure = failureType.GetMethod(kind)!.Invoke(null, ["failure detail", "Shop.Item.Id", null, code])!;
        var transport = assembly.GetType("Poly.Generated.Host.ProblemDetailsTransport")!;
        var result = (IResult)transport.GetMethod("FromDomainFailure")!.Invoke(null, [failure, null, null, null])!;

        var context = new DefaultHttpContext {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);

        await Assert.That(context.Response.StatusCode).IsEqualTo(expectedStatus);
        await Assert.That(context.Response.ContentType).IsEqualTo("application/problem+json");
        context.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(context.Response.Body);
        await Assert.That(body.RootElement.GetProperty("title").GetString()).IsEqualTo(expectedTitle);
        await Assert.That(body.RootElement.GetProperty("code").GetString()).IsEqualTo(code);
        await Assert.That(body.RootElement.GetProperty("elementPath").GetString()).IsEqualTo("Shop.Item.Id");
        return JsonDocument.Parse(body.RootElement.GetRawText());
    }

    [Test]
    public async Task D7AuthFailures_MapTo401And403_WithModelFailureCode_AndMissingTargetKeeps404() {
        var assembly = CompileTransport();
        try {
            using var unauthenticated = await ExecuteProblemAsync(
                assembly, "Unauthenticated", "Shop.Item.Cancel.Unauthenticated", 401, "Unauthenticated");
            await Assert.That(unauthenticated.RootElement.GetProperty("status").GetInt32()).IsEqualTo(401);
            using var forbidden = await ExecuteProblemAsync(
                assembly, "Forbidden", "Shop.Item.Cancel.Forbidden", 403, "Forbidden");
            await Assert.That(forbidden.RootElement.GetProperty("status").GetInt32()).IsEqualTo(403);
            using var missing = await ExecuteProblemAsync(
                assembly, "MissingTarget", "Shop.Item.Id.MissingTarget", 404, "Not Found");
            await Assert.That(missing.RootElement.GetProperty("status").GetInt32()).IsEqualTo(404);
        }
        finally {
            RoslynReferences.Unload(assembly);
        }
    }

    private static async Task<JsonElement> ExecuteTemplatedAsync(
        Assembly assembly, string? messageKey, string? routeTemplate, bool withSource, string culture) {
        var failureType = assembly.GetType("Poly.Runtime.DomainFailure")!;
        var argumentType = assembly.GetType("Poly.Runtime.FailureMessageArgument")!;
        var failure = failureType.GetMethod("Policy")!.Invoke(null, ["Amount must be positive", "Shop.Item.Pay", "Positive", "Shop.Item.Pay.Positive"])!;
        var arguments = Array.CreateInstance(argumentType, 1);
        arguments.SetValue(Activator.CreateInstance(argumentType, "amount", (object)1234.5m), 0);
        failure = failureType.GetMethod("Templated")!.Invoke(failure, ["Amount must be positive, got {amount:number(2)}", messageKey, arguments])!;
        var transport = assembly.GetType("Poly.Generated.Host.ProblemDetailsTransport")!;
        var result = (IResult)transport.GetMethod("FromDomainFailure")!.Invoke(null, [failure, null, null, routeTemplate])!;

        var services = new ServiceCollection().AddLogging();
        if (withSource)
            services.AddSingleton(assembly.GetType("Poly.Runtime.IFailureMessageSource")!, assembly.GetType("Poly.Tests.Messages.TestMessageSource")!);
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Response.Body = new MemoryStream();
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
        try {
            await result.ExecuteAsync(context);
        }
        finally {
            System.Globalization.CultureInfo.CurrentUICulture = previous;
        }
        context.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(context.Response.Body);
        await Assert.That(body.RootElement.GetProperty("code").GetString()).IsEqualTo("Shop.Item.Pay.Positive");
        return body.RootElement.Clone();
    }

    [Test]
    public async Task AuthoredMessage_ProviderThenRouteOverrideThenInlineTemplate_InTheRequestCulture() {
        var assembly = CompileTransport();
        try {
            var inline = await ExecuteTemplatedAsync(assembly, null, null, withSource: false, "de-DE");
            await Assert.That(inline.GetProperty("detail").GetString()).IsEqualTo("Amount must be positive, got 1.234,50");
            await Assert.That(inline.GetProperty("arguments").GetProperty("amount").GetDecimal()).IsEqualTo(1234.5m);
            await Assert.That(inline.TryGetProperty("messageKey", out _)).IsFalse();

            var routed = await ExecuteTemplatedAsync(assembly, null, "Routed: {amount}", withSource: true, "en");
            await Assert.That(routed.GetProperty("detail").GetString()).IsEqualTo("Routed: 1234.5");

            var provided = await ExecuteTemplatedAsync(assembly, "provided", "Routed: {amount}", withSource: true, "en");
            await Assert.That(provided.GetProperty("detail").GetString()).IsEqualTo("From the provider: 1234.5");
            await Assert.That(provided.GetProperty("messageKey").GetString()).IsEqualTo("provided");
        }
        finally {
            RoslynReferences.Unload(assembly);
        }
    }
}
