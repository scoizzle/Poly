using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// #1230 Part B: a domain-shape refusal during contributor emission is a typed <see cref="ArtifactRefusal"/>
/// registered as an artifact, surfaced by the compiler as a positioned <c>DSL0004</c> at the entity's
/// property path with no files, and observed as failure by both the compiler facade and the DSL facade.
/// </summary>
public class ContributorRefusalPlacementTests {
    private const string BinaryKey = """
        domain Bin
        uses sqlite
        uses http
        A: entity {
          B: Binary unique
        }
        """;

    [Test]
    public async Task BinaryRouteKey_CompileFailsWithPlacedTypedRefusalAtPropertyPath() {
        var result = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(BinaryKey, "binunique.poly");

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Files).IsEmpty();
        var error = result.Diagnostics.Single(d => d.IsError && d.Code == DiagnosticCodes.Refused);
        await Assert.That(error.Placed).IsTrue();
        await Assert.That(error.Path).IsEqualTo("Bin/A/B");
        await Assert.That(error.Line).IsEqualTo(5);
        await Assert.That(error.Column).IsEqualTo(3);

        var artifact = result.Catalog!.Artifacts.Single(a => a.Descriptor.Id.Type == ArtifactRefusal.ArtifactType);
        await Assert.That(artifact.Payload).IsTypeOf<ArtifactRefusal>();
        var refusal = (ArtifactRefusal)artifact.Payload!;
        await Assert.That(refusal.ElementPath).IsEqualTo("Bin/A/B");
    }

    [Test]
    public async Task BinaryRouteKey_DslCompilerFacade_ObservesRefusalAsFailure() {
        var result = new Poly.DslCompiler.DslCompiler(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .Compile(BinaryKey, Poly.DslCompiler.CompileMode.All, Poly.DslCompiler.DbmsPack.Sqlite);

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Files).IsNull();
        await Assert.That(result.Errors).IsNotNull();
        await Assert.That(result.Errors!.Any(e => e.Contains("'A'", StringComparison.Ordinal) && e.Contains("'B'", StringComparison.Ordinal))).IsTrue();
    }
}
