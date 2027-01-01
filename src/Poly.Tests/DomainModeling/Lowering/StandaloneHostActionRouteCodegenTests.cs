using System.Text.Json;

using Poly.Compilation;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// The standalone per-domain host emits appsettings beside Program.cs and its action route uses
/// one route-ordered handler load: missing-record 404 precedes invalid-input validation without a
/// second endpoint SELECT.
/// </summary>
public sealed class StandaloneHostActionRouteCodegenTests {
    private const string Fixture = """
        domain ActionRouteCodegen
        uses sqlite
        uses http

        Window: public value {
          Start: Number range(0, 10)
        }

        Ledger: public entity key(Code) {
          Code: Text unique length(1, 16)
          status: Text default("open")
          Post: public action (window: Window)
            require status is "open"
          {
            assign status to "closed"
          }
        }
        """;

    private static HostCompilation.CompileResult Compile(string source) {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(source, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(result.Errors is null ? "compile failed" : string.Join("; ", result.Errors));
        return result;
    }

    private static string MethodSource(string source, string signature, string nextSignature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Could not locate {signature}.");
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        return source[start..(end < 0 ? source.Length : end)];
    }

    [Test]
    public async Task StandaloneHost_EmitsAppSettingsWithTemplateLogLevels_AndNoAddFilter() {
        var result = Compile(Fixture);
        var program = result.Files!.Single(file => file.FileName == "Program.cs").Source;
        var settings = result.Files!.Where(file => file.FileName == "appsettings.json").ToList();
        await Assert.That(settings.Count).IsEqualTo(1);
        await Assert.That(program).DoesNotContain("AddFilter");

        using var document = JsonDocument.Parse(settings[0].Source);
        var levels = document.RootElement.GetProperty("Logging").GetProperty("LogLevel");
        await Assert.That(levels.GetProperty("Default").GetString()).IsEqualTo("Information");
        await Assert.That(levels.GetProperty("Microsoft.AspNetCore").GetString()).IsEqualTo("Warning");
        await Assert.That(levels.GetProperty("Microsoft.EntityFrameworkCore.Database.Command").GetString()).IsEqualTo("Warning");
    }

    [Test]
    public async Task ActionRoute_LoadsOnceBeforeValidation_AndEndpointHasNoPreload() {
        var result = Compile(Fixture);
        var program = result.Files!.Single(file => file.FileName == "Program.cs").Source;
        var handlers = result.Files!.Single(file => file.FileName == "ActionRouteCodegenHandlers.cs").Source;
        var route = MethodSource(program, "app.MapPost(\"/api/ledgers/{code}/post\"", "\n});");

        await Assert.That(route).Contains("await actions.HttpRoutePostAsync(code, dto.Window)");
        await Assert.That(route).DoesNotContain("db.Ledgers");
        await Assert.That(route).Contains("result.Error!.Kind == DomainFailureKind.MissingTarget");
        await Assert.That(route).Contains("result.Error!.Code == \"actionroutecodegen.ledger_not_found\"");

        var routeHandler = MethodSource(handlers, "HttpRoutePostAsync(string code", "\n    }\n");
        var load = routeHandler.IndexOf("_db.Ledgers.SingleOrDefaultAsync", StringComparison.Ordinal);
        var validation = routeHandler.IndexOf("Ledger.__ValidatePost(", StringComparison.Ordinal);
        await Assert.That(load).IsGreaterThanOrEqualTo(0);
        await Assert.That(validation).IsGreaterThan(load);
        await Assert.That(routeHandler.Split("_db.Ledgers.SingleOrDefaultAsync").Length - 1).IsEqualTo(1);
        await Assert.That(routeHandler).Contains(
            "DomainFailure.MissingTarget(\"Ledger not found\", null, null, \"actionroutecodegen.ledger_not_found\")");
    }
}
