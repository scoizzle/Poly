using Poly.Compilation;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// #1324: a produce run returns its own files, catalog and reports. Two overlapping
/// <see cref="PolyCompiler.Produce"/> calls on one session must not swap findings through
/// <see cref="Poly.DomainModeling.Compile.DomainSession.ArtifactCatalog"/>.
/// </summary>
public sealed class ProduceConcurrentTests {
    private const string Clean = """
        domain Clean
        uses temporal
        Item: entity {
          Name: Text
        }
        """;

    private const string Refused = """
        domain Refused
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

    [Test]
    public async Task ConcurrentProduce_CleanAndVmRefused_EachResultCarriesOnlyItsOwnFindings() {
        var compiler = Compiler();
        var clean = compiler.Analyze(Clean, "clean.poly");
        var refused = compiler.Analyze(Refused, "refused.poly");

        await Assert.That(clean.Succeeded).IsTrue().Because(string.Join("; ", clean.Diagnostics.Select(d => d.Message)));
        await Assert.That(refused.Succeeded).IsTrue().Because(string.Join("; ", refused.Diagnostics.Select(d => d.Message)));
        await Assert.That(ReferenceEquals(clean.Session, refused.Session)).IsTrue();

        for (var attempt = 0; attempt < 5; attempt++) {
            var results = await Task.WhenAll(
                Task.Run(() => PolyCompiler.Produce(clean.Session!, clean.Domain!, clean.Analysis!, "clean.poly")),
                Task.Run(() => PolyCompiler.Produce(refused.Session!, refused.Domain!, refused.Analysis!, "refused.poly")));

            var cleanResult = results.Single(r => r.File == "clean.poly");
            var refusedResult = results.Single(r => r.File == "refused.poly");

            await Assert.That(cleanResult.Succeeded).IsTrue()
                .Because(string.Join("; ", cleanResult.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
            await Assert.That(cleanResult.Diagnostics.Any(d => d.IsError)).IsFalse();
            await Assert.That(cleanResult.Catalog).IsNotNull();
            await Assert.That(cleanResult.Catalog!).IsNotSameReferenceAs(refusedResult.Catalog);

            await Assert.That(refusedResult.Succeeded).IsFalse();
            var vmError = refusedResult.Diagnostics.First(d => d.IsError);
            await Assert.That(vmError.IsError).IsTrue();
            await Assert.That(cleanResult.Diagnostics.Any(d => d.IsError)).IsFalse();
            await Assert.That(refusedResult.Diagnostics.Any(d => d.Message.Contains("Clean", StringComparison.Ordinal))).IsFalse();
        }
    }
}
