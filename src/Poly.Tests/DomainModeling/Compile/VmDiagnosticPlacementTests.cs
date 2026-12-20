using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// #1230 Part A: a VM-analysis finding from the lowered module is mapped through lowering provenance
/// back to the authored action and statement instead of the domain root at 1:1, and the same finding
/// stays unplaced with the real path when the static Produce door has no source text.
/// </summary>
public class VmDiagnosticPlacementTests {
    private const string Temporal = """
        domain T
        uses temporal
        Item: entity {
          A: Number
          D: Decimal
          Due: Date
          Stamp: DateTime
          Len: Duration
          OutD: Date optional
          OutT: DateTime optional
          R1: action { assign OutD to Due + 3 Days }
          R2: action { assign OutT to Stamp + 3 Hours }
          R3: action { assign OutD to Due + A }
          R4: action { assign OutT to Stamp + A }
          R5: action { assign OutT to Stamp + Len }
          R6: action (s: DateTime, l: Duration) { assign OutT to s + l }
          R7: action (s: Date, n: Number) { assign OutD to s + n }
        }
        """;

    private static PolyCompiler Compiler() =>
        new(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds));

    private static int LineOf(string text, string needle) =>
        Array.FindIndex(text.Split('\n'), line => line.Contains(needle, StringComparison.Ordinal)) + 1;

    private static int ColumnOfActionAssign(string text, string action)
    {
        var line = text.Split('\n').Single(l => l.Contains($"{action}: action", StringComparison.Ordinal));
        return line.IndexOf("assign", StringComparison.Ordinal) + 1;
    }

    [Test]
    public async Task VmTypeCompatibility_IsPlacedOnTheOffendingActionStatement() {
        var result = Compiler().Compile(Temporal, "temporal3.poly");

        await Assert.That(result.Succeeded).IsFalse();
        var error = result.Diagnostics.Single(d => d.Code == "VmTypeCompatibility");
        await Assert.That(error.Placed).IsTrue();
        await Assert.That(error.Path.StartsWith("T/Item/R", StringComparison.Ordinal)).IsTrue();
        await Assert.That(error.Path).IsNotEqualTo("T");
        var action = error.Path.Split('/')[^1];
        await Assert.That(error.Line).IsEqualTo(LineOf(Temporal, $"{action}: action"));
        await Assert.That(error.Column).IsEqualTo(ColumnOfActionAssign(Temporal, action));
        await Assert.That(error.Line).IsNotEqualTo(1);
    }

    [Test]
    public async Task EntityAndCreateAnchors_DoNotBorrowALaterActionStatementLocation() {
        const string dsl = """
            domain T
            A: entity {
              N: Number default(0)
              Go: action {
                assign N to 1
              }
            }
            """;
        var (domain, analysis, session) = SliceCProducerLoopCatalogTests.Evolve(dsl);
        var module = session.Lower(domain, analysis.RequireClean());
        var compiled = session.Compile(domain, analysis.RequireClean());
        var provenance = compiled.LoweringProvenance;

        var entityType = module.Single(type => type.Name == "A");
        await Assert.That(provenance.TryResolve(module, entityType, out var typePath, out var typeLocation)).IsTrue();
        await Assert.That(typePath).IsEqualTo("T/A");
        await Assert.That(typeLocation).IsNull();

        var create = entityType.Methods!.Single(method => method.Name == "Create");
        await Assert.That(provenance.TryResolve(module, create.Body!, out var createPath, out var createLocation)).IsTrue();
        await Assert.That(createPath).IsEqualTo("T/A");
        await Assert.That(createLocation).IsNull();
    }

    [Test]
    public async Task StaticProduce_WithoutSourceText_KeepsRealPathAndStaysUnplaced() {
        var analyzed = Compiler().Analyze(Temporal, "temporal3.poly");
        await Assert.That(analyzed.Succeeded).IsTrue();

        var produced = PolyCompiler.Produce(
            analyzed.Session!, analyzed.Domain!, analyzed.Analysis!, "temporal3.poly");

        await Assert.That(produced.Succeeded).IsFalse();
        var error = produced.Diagnostics.Single(d => d.Code == "VmTypeCompatibility");
        await Assert.That(error.Placed).IsFalse();
        await Assert.That(error.Path.StartsWith("T/Item/R", StringComparison.Ordinal)).IsTrue();
        await Assert.That(error.Path).IsNotEqualTo("T");
    }
}
