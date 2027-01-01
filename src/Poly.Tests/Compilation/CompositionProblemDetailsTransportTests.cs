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
        var result = (IResult)transport.GetMethod("FromDomainFailure")!.Invoke(null, [failure, null, null])!;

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
}
