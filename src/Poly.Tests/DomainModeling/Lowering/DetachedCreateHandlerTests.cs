using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1651: an action that returns a by-type (detached) created root entity persists that returned
/// root through the generated handler; attached create-in returns keep saving through the tracked
/// root, and a detached-create shape the handler cannot persist soundly is a positioned refusal.
/// </summary>
public sealed class DetachedCreateHandlerTests {
    private const string DetachedFixture = """
        domain McpTools
        uses sqlite

        ToolDefinition: entity key(Id) {
          Id: Text unique prefixed("tool_")
          name: Text unique
          description: Text length(1, 2048)
          implemented: Boolean default(true)
          exposesTenantArgument: Boolean default(false)

          ClosedSchema: policy { not exposesTenantArgument }
          Available: policy { implemented }

          Define: action (toolName: Text, toolDescription: Text) -> ToolDefinition
            require Available
            require Length(toolDescription) > 0
            require Length(toolDescription) <= 2048
          {
            create ToolDefinition {
              name: toolName
              description: toolDescription
            }
          }
        }
        """;

    private const string AttachedFixture = """
        domain Attached
        uses sqlite

        Owner: entity key(Id) {
          Id: Text unique prefixed("own_")
          Name: Text
          kids: many Kid
          Add: action (label: Text) -> Kid {
            create in kids { Label: label }
          }
        }
        Kid: entity {
          Label: Text
        }
        """;

    private const string UnsupportedDetachedReturnFixture = """
        domain Unsupported
        uses sqlite

        Box: entity {
          Name: Text
          Build: action -> Leaf {
            create Other { Name: "discarded" }
            create Leaf { Name: "returned" }
          }
        }
        Other: entity {
          Name: Text
        }
        Leaf: entity {
          Name: Text
        }
        """;

    private static MinimalApiGenerator GeneratorFor(string poly) {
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
        return new MinimalApiGenerator(domain, analysis, storage, behavior, aggregate);
    }

    private static string MethodText(string handlers, string name) {
        var root = CSharpSyntaxTree.ParseText(handlers).GetRoot();
        return root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == name).ToString();
    }

    [Test]
    public async Task DetachedCreateReturn_HandlerAddsCreatedRootAndSavesByItsKey() {
        var handlers = GeneratorFor(DetachedFixture).RenderHandlers("McpToolsDbContext");
        var define = MethodText(handlers, "DefineAsync");

        await Assert.That(define).Contains("_db.ToolDefinitions.Add(result.Value)");
        await Assert.That(define).Contains("McpToolsHandlerSupport.SaveAsync(_db, \"ToolDefinition\", result.Value.Id, ct)");
        await Assert.That(define).DoesNotContain("SaveAsync(_db, \"ToolDefinition\", id, ct)");
    }

    [Test]
    public async Task AttachedCreateInReturn_HandlerKeepsSavingThroughTrackedRoot() {
        var handlers = GeneratorFor(AttachedFixture).RenderHandlers("AttachedDbContext");
        var add = MethodText(handlers, "AddAsync");

        await Assert.That(add).DoesNotContain(".Add(result.Value)");
        await Assert.That(add).Contains("AttachedHandlerSupport.SaveAsync(_db, \"Owner\", id, ct)");
    }

    [Test]
    public async Task UnsupportedDetachedReturn_HandlerGenerationRefusesWithPositionedTypedRefusal() {
        var result = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(UnsupportedDetachedReturnFixture, "unsupported.poly");

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Files).IsEmpty();
        var error = result.Diagnostics.Single(diagnostic => diagnostic.IsError && diagnostic.Code == DiagnosticCodes.Refused);
        await Assert.That(error.Placed).IsTrue();
        await Assert.That(error.Path).IsEqualTo("Unsupported/Box/Build");
    }
}
