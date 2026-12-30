using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>Generated handlers and commit support emit PolyRuntimeTracing spans; no user text is tagged.</summary>
public sealed class GeneratedTracingCodegenTests {
    private const string Fixture = """
        domain Shop
        uses sqlite

        Item: entity key(Id) {
          Id: Text
          Name: Text
          Draft: stage {
            Publish: action { transition to Active }
          }
          Active: stage { }
          Rename: action (name: Text) { assign Name to name }
        }

        Run: entity key(Id) {
          Id: Text
          Title: Text
          Open: stage {
            Publish: action { transition to Done }
          }
          Done: stage { }
        }

        Tracker: entity key(Id) {
          Id: Text
          run: Run optional
          seen: Boolean default(false)
          when run Done { assign seen to true }
        }
        """;

    private static string RenderHandlers(string poly, string dbContext = "ShopDbContext") {
        var compiled = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(poly, "Fixture.poly");
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(diagnostic => diagnostic.IsError).Select(diagnostic => diagnostic.Message)));
        var domain = compiled.Domain!;
        var analysis = compiled.Analysis!;
        var storage = analysis.GetMetadata<StorageMappingMetadata>(domain)!.Storage;
        var behavior = BehaviorMetadata.From(domain, analysis);
        var aggregate = analysis.GetMetadata<OwnershipAggregateMetadata>(domain)!.Aggregate;
        return new MinimalApiGenerator(domain, analysis, storage, behavior, aggregate).RenderHandlers(dbContext);
    }

    private static IEnumerable<MethodDeclarationSyntax> Methods(string handlers, string name) =>
        CSharpSyntaxTree.ParseText(handlers).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Where(method => string.Equals(method.Identifier.ValueText, name, StringComparison.Ordinal));

    private static MethodDeclarationSyntax ApplyMethod(string handlers) =>
        CSharpSyntaxTree.ParseText(handlers).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText.StartsWith("Apply", StringComparison.Ordinal)
                && method.Identifier.ValueText.EndsWith("Async", StringComparison.Ordinal));

    private static IEnumerable<ReturnStatementSyntax> OuterReturns(MethodDeclarationSyntax method) =>
        method.DescendantNodes().OfType<ReturnStatementSyntax>()
            .Where(ret => !ret.Ancestors().TakeWhile(ancestor => ancestor != method)
                .Any(ancestor => ancestor is LambdaExpressionSyntax));

    private static async Task AssertWrappedReturns(MethodDeclarationSyntax method) {
        var text = method.ToString();
        await Assert.That(text).Contains("using var __activity = PolyRuntimeTracing.");
        await Assert.That(text.Split("using var __activity").Length - 1).IsEqualTo(1);
        await Assert.That(text).DoesNotContain("catch (");
        await Assert.That(text).DoesNotContain("PolyRuntimeTracing.Complete(__activity");
        foreach (var ret in OuterReturns(method)) {
            await Assert.That(ret.Expression?.ToString() ?? "").StartsWith("__activity.Complete(");
        }
    }

    [Test]
    public async Task CreateAndActionHandlers_StartActionSpansAndCompleteEveryReturn() {
        var handlers = RenderHandlers(Fixture);
        var create = Methods(handlers, "CreateAsync").Single(method =>
            method.Ancestors().OfType<ClassDeclarationSyntax>().Single().Identifier.ValueText == "ItemActions");
        await Assert.That(create.ToString()).Contains(
            """PolyRuntimeTracing.StartAction("Shop", "Item", "Create", ct)""");
        await AssertWrappedReturns(create);

        var publish = Methods(handlers, "PublishAsync").Single(method =>
            method.Ancestors().OfType<ClassDeclarationSyntax>().Single().Identifier.ValueText == "ItemActions");
        await Assert.That(publish.ToString()).Contains(
            """PolyRuntimeTracing.StartAction("Shop", "Item", "Publish", ct)""");
        await AssertWrappedReturns(publish);

        var rename = Methods(handlers, "RenameAsync").Single(method =>
            method.Ancestors().OfType<ClassDeclarationSyntax>().Single().Identifier.ValueText == "ItemActions");
        await Assert.That(rename.ToString()).Contains(
            """PolyRuntimeTracing.StartAction("Shop", "Item", "Rename", ct)""");
        await AssertWrappedReturns(rename);

        // The missing-row return is an early failure path and must still complete the span.
        var failureReturn = OuterReturns(publish)
            .Single(ret => (ret.Expression?.ToString() ?? "").Contains("DomainFailure.MissingTarget"));
        await Assert.That(failureReturn.Expression!.ToString())
            .StartsWith("__activity.Complete(DomainResult.Failure(DomainFailure.MissingTarget(")
            .Because("early failure returns must carry the outcome to __activity.Complete");
    }

    [Test]
    public async Task SubscriptionHandler_StartsSubscriptionSpanAndCompletesReturns() {
        var handlers = RenderHandlers(Fixture);
        var apply = ApplyMethod(handlers);
        var text = apply.ToString();
        await Assert.That(text).Contains("""PolyRuntimeTracing.StartSubscription("Shop", "Tracker", "sub:""");
        await Assert.That(text).Contains("using var __activity = PolyRuntimeTracing.StartSubscription(");
        await Assert.That(text).DoesNotContain("catch (");
        await Assert.That(text).DoesNotContain("PolyRuntimeTracing.Complete(__activity");
        await Assert.That(OuterReturns(apply).Any()).IsTrue();
        foreach (var ret in OuterReturns(apply))
            await Assert.That(ret.Expression?.ToString() ?? "").StartsWith("__activity.Complete(");
    }

    [Test]
    public async Task HandlerSupportSaveMethods_TraceCommitSpansAndCompleteReturn() {
        var handlers = RenderHandlers(Fixture);
        var root = CSharpSyntaxTree.ParseText(handlers).GetRoot();
        var support = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(type => type.Identifier.ValueText == "ShopHandlerSupport");
        var saveAsync = support.Members.OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "SaveAsync");
        var save = support.Members.OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Save");

        foreach (var method in new[] { saveAsync, save }) {
            var text = method.ToString();
            await Assert.That(text).Contains("""PolyRuntimeTracing.StartCommit("Shop", entity""");
            await Assert.That(text).Contains("using var __activity = PolyRuntimeTracing.StartCommit(");
            await Assert.That(text.Split("using var __activity").Length - 1).IsEqualTo(1);
            await Assert.That(text).Contains("return __activity.Complete(");
            await Assert.That(text).DoesNotContain("catch (");
            await Assert.That(text).DoesNotContain("PolyRuntimeTracing.Complete(__activity");
        }
        await Assert.That(saveAsync.ToString()).Contains("""PolyRuntimeTracing.StartCommit("Shop", entity, ct)""");
        await Assert.That(save.ToString()).Contains("""PolyRuntimeTracing.StartCommit("Shop", entity)""");
        var saveAsyncText = saveAsync.ToString();
        await Assert.That(saveAsync.Modifiers.Any(SyntaxKind.AsyncKeyword)).IsTrue();
        await Assert.That(saveAsyncText).Contains("await PolyRuntimeStorage.SaveAsync(");
        await Assert.That(saveAsyncText).Contains("ConfigureAwait(false)");
        await Assert.That(saveAsyncText.Split("PolyRuntimeStorage.SaveAsync(", StringSplitOptions.None).Length - 1)
            .IsEqualTo(1);
        await Assert.That(save.ToString().Split("PolyRuntimeStorage.Save(", StringSplitOptions.None).Length - 1)
            .IsEqualTo(1);
        await Assert.That(handlers.Split("SaveChanges", StringSplitOptions.None).Length - 1).IsEqualTo(0);
    }

    [Test]
    public async Task GeneratedTracing_UsesOnlyBuiltInActivityApiWithoutPackages() {
        var handlers = RenderHandlers(Fixture);
        await Assert.That(handlers).DoesNotContain("OpenTelemetry");
        await Assert.That(handlers).DoesNotContain("PackageReference");
        await Assert.That(handlers).DoesNotContain("ActivitySource");
        var runtime = Poly.Extensions.CSharp.CSharpEmit.RuntimeSource();
        await Assert.That(runtime).DoesNotContain("PackageReference");
        await Assert.That(runtime).DoesNotContain("using OpenTelemetry");
        await Assert.That(runtime).DoesNotContain("OpenTelemetry.");
    }
}