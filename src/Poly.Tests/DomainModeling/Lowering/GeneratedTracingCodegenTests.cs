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

    private static IEnumerable<ReturnStatementSyntax> OuterReturns(MethodDeclarationSyntax method) =>
        method.DescendantNodes().OfType<ReturnStatementSyntax>()
            .Where(ret => !ret.Ancestors().TakeWhile(ancestor => ancestor != method)
                .Any(ancestor => ancestor is LambdaExpressionSyntax));

    private static async Task<MethodDeclarationSyntax> AssertTracedWrapperAndCore(
        string handlers, string className, string methodName, string startCall) {
        var type = CSharpSyntaxTree.ParseText(handlers).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>()
            .Single(candidate => candidate.Identifier.ValueText == className);
        var methods = type.Members.OfType<MethodDeclarationSyntax>().ToList();
        var wrapper = methods.Single(method => method.Identifier.ValueText == methodName);
        var core = methods.Single(method => method.Identifier.ValueText == methodName + "Core");

        var wrapperText = wrapper.ToString();
        await Assert.That(wrapper.Modifiers.Any(SyntaxKind.AsyncKeyword)).IsFalse();
        await Assert.That(wrapper.AttributeLists.ToString())
            .Contains("System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)");
        await Assert.That(wrapperText).DoesNotContain("__activity");
        await Assert.That(wrapperText).DoesNotContain("using var");
        await Assert.That(wrapperText).DoesNotContain("StartCommit");
        await Assert.That(wrapperText).Contains(startCall);
        await Assert.That(wrapperText).Contains("PolyRuntimeTracing.TraceAsync(");
        await Assert.That(wrapperText).Contains($"this.{methodName}Core(");
        await Assert.That(wrapperText).Contains("PolyRuntimeTracing.IsEnabled()");
        var conditional = ((ParenthesizedExpressionSyntax)wrapper.ExpressionBody!.Expression).Expression as ConditionalExpressionSyntax
            ?? (ConditionalExpressionSyntax)wrapper.ExpressionBody!.Expression;
        await Assert.That(conditional.Condition.ToString()).IsEqualTo("PolyRuntimeTracing.IsEnabled()");
        await Assert.That(conditional.WhenFalse.ToString()).StartsWith($"this.{methodName}Core(");
        await Assert.That(conditional.WhenTrue.ToString()).IsNotEqualTo(conditional.WhenFalse.ToString());
        await Assert.That(conditional.WhenFalse.ToString()).DoesNotContain("PolyRuntimeTracing");
        var wrapperArguments = wrapper.ParameterList.Parameters.Select(parameter => parameter.Identifier.ValueText).ToList();
        await Assert.That(conditional.WhenFalse.ToString())
            .IsEqualTo($"this.{methodName}Core({string.Join(", ", wrapperArguments)})");

        var coreText = core.ToString();
        await Assert.That(core.Modifiers.Any(SyntaxKind.AsyncKeyword)).IsTrue();
        await Assert.That(core.Modifiers.Any(SyntaxKind.PrivateKeyword)).IsTrue();
        await Assert.That(coreText).DoesNotContain("__activity");
        await Assert.That(coreText).DoesNotContain("PolyRuntimeTracing");
        await Assert.That(coreText).DoesNotContain("using var activity");
        await Assert.That(coreText).DoesNotContain("using var __activity");
        await Assert.That(coreText).DoesNotContain("catch (");
        await Assert.That(core.ParameterList.ToString()).IsEqualTo(wrapper.ParameterList.ToString());
        return wrapper;
    }

    [Test]
    public async Task CreateAndActionHandlers_SplitIntoFastPathWrapperAndUnchangedCore() {
        var handlers = RenderHandlers(Fixture);
        await Assert.That(handlers).DoesNotContain("__activity");

        var create = await AssertTracedWrapperAndCore(handlers, "ItemActions", "CreateAsync",
            """PolyRuntimeTracing.StartAction("Shop", "Item", "Create", ct)""");
        await Assert.That(create.ReturnType.ToString()).IsEqualTo("Task<DomainResult<Item>>");

        var publish = await AssertTracedWrapperAndCore(handlers, "ItemActions", "PublishAsync",
            """PolyRuntimeTracing.StartAction("Shop", "Item", "Publish", ct)""");
        var publishCore = CSharpSyntaxTree.ParseText(handlers).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>()
            .Single(type => type.Identifier.ValueText == "ItemActions")
            .Members.OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "PublishAsyncCore");
        var failureReturn = OuterReturns(publishCore)
            .Single(ret => (ret.Expression?.ToString() ?? "").Contains("DomainFailure.MissingTarget"));
        await Assert.That(failureReturn.Expression!.ToString())
            .StartsWith("DomainResult.Failure(DomainFailure.MissingTarget(")
            .Because("the core returns the domain result directly; TraceAsync records the outcome");

        await AssertTracedWrapperAndCore(handlers, "ItemActions", "RenameAsync",
            """PolyRuntimeTracing.StartAction("Shop", "Item", "Rename", ct)""");
        var renameCore = CSharpSyntaxTree.ParseText(handlers).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>()
            .Single(type => type.Identifier.ValueText == "ItemActions")
            .Members.OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "RenameAsyncCore");
        foreach (var ret in OuterReturns(renameCore))
            await Assert.That(ret.Expression?.ToString() ?? "").DoesNotContain("Complete(");
    }

    [Test]
    public async Task SubscriptionHandler_SplitsIntoFastPathWrapperAndUnchangedCore() {
        var handlers = RenderHandlers(Fixture);
        var applyName = CSharpSyntaxTree.ParseText(handlers).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Where(method => method.Identifier.ValueText.StartsWith("Apply", StringComparison.Ordinal)
                && method.Identifier.ValueText.EndsWith("Async", StringComparison.Ordinal))
            .Select(method => method.Identifier.ValueText)
            .Single(name => !name.EndsWith("Core", StringComparison.Ordinal));
        var apply = await AssertTracedWrapperAndCore(handlers, "TrackerActions", applyName,
            """PolyRuntimeTracing.StartSubscription("Shop", "Tracker", "sub:""");
        await Assert.That(apply.ToString()).Contains("""PolyRuntimeTracing.StartSubscription("Shop", "Tracker", "sub:""");
        var core = Methods(handlers, applyName + "Core").Single();
        await Assert.That(OuterReturns(core).Any()).IsTrue();
        foreach (var ret in OuterReturns(core))
            await Assert.That(ret.Expression?.ToString() ?? "").DoesNotContain("Complete(");
    }

    [Test]
    public async Task HandlerSupportSaveMethods_TraceCommitSpansThroughWrapperAndCore() {
        var handlers = RenderHandlers(Fixture);
        var root = CSharpSyntaxTree.ParseText(handlers).GetRoot();
        var support = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(type => type.Identifier.ValueText == "ShopHandlerSupport");
        var saveAsync = support.Members.OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "SaveAsync");
        var saveAsyncCore = support.Members.OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "SaveAsyncCore");
        var save = support.Members.OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Save");

        var saveAsyncText = saveAsync.ToString();
        await Assert.That(saveAsync.Modifiers.Any(SyntaxKind.AsyncKeyword)).IsFalse();
        await Assert.That(saveAsync.Modifiers.Any(SyntaxKind.StaticKeyword)).IsTrue();
        await Assert.That(saveAsyncText).Contains("System.Runtime.CompilerServices.MethodImpl");
        await Assert.That(saveAsyncText).Contains("PolyRuntimeTracing.IsEnabled()");
        await Assert.That(saveAsyncText).Contains("""PolyRuntimeTracing.StartCommit("Shop", entity, ct)""");
        await Assert.That(saveAsyncText).Contains("PolyRuntimeTracing.TraceAsync(");
        await Assert.That(saveAsyncText).Contains("SaveAsyncCore(");
        var conditional = ((ParenthesizedExpressionSyntax)saveAsync.ExpressionBody!.Expression).Expression as ConditionalExpressionSyntax
            ?? (ConditionalExpressionSyntax)saveAsync.ExpressionBody!.Expression;
        await Assert.That(conditional.WhenFalse.ToString()).DoesNotContain("PolyRuntimeTracing");

        var coreText = saveAsyncCore.ToString();
        await Assert.That(saveAsyncCore.Modifiers.Any(SyntaxKind.AsyncKeyword)).IsFalse();
        await Assert.That(saveAsyncCore.Modifiers.Any(SyntaxKind.PrivateKeyword)).IsTrue();
        await Assert.That(saveAsyncCore.Modifiers.Any(SyntaxKind.StaticKeyword)).IsTrue();
        await Assert.That(coreText).Contains("PolyRuntimeStorage.SaveAsync(");
        await Assert.That(coreText).DoesNotContain("await ");
        await Assert.That(coreText).DoesNotContain("PolyRuntimeTracing");
        await Assert.That(saveAsyncCore.ExpressionBody!.Expression.ToString())
            .StartsWith("PolyRuntimeStorage.SaveAsync(");

        var saveText = save.ToString();
        await Assert.That(saveText).Contains("""PolyRuntimeTracing.StartCommit("Shop", entity)""");
        await Assert.That(saveText).Contains("using var activity = PolyRuntimeTracing.StartCommit(");
        await Assert.That(saveText).Contains("return activity.Complete(");
        await Assert.That(saveText).Contains("PolyRuntimeStorage.Save(");
        await Assert.That(saveText).DoesNotContain("__activity");
        await Assert.That(saveText).DoesNotContain("catch (");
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