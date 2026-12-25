namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #607: <c>create in X</c> inside <c>for v in X</c> iterates the collection snapshot rather than the
/// live collection, so the loop terminates cleanly and adds exactly one entity per visited element.
/// The snapshot-iteration semantics are accepted on both hosts; <c>Count</c> records the resulting
/// collection size so the test observes it rather than only agreeing on a hang-free outcome.
/// </summary>
public class IteratedCollectionSnapshotParityTests {
    private const string Dsl = """
        domain Edge

        Inv: entity {
          Qty: Number default(0)
          lines: many Ln
          Open: stage {
            Grow: action { for l in lines { create in lines { Qty: 1 } } }
            Count: action { assign Qty to count lines }
          }
        }

        Ln: entity { Qty: Number default(0) }
        """;

    [Test]
    public async Task Grow_WhenCreateInIteratedCollection_AgreesOnSnapshotCount() {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityIteratedCollectionSnapshot")
            .AssertAgree(side => {
                var inv = side.Create("Inv");
                var line = side.Create("Ln");
                side.Use(inv);
                side.Link("lines", line);
                side.Invoke("Grow");
                side.Invoke("Count");
            });

        var grow = outcomes[4];
        await Assert.That(grow.Success).IsTrue().Because(grow.Message ?? "");
        await Assert.That(grow.ExceptionType).IsNull();
        await Assert.That(grow.State["lines"]).IsEqualTo("2");

        var count = outcomes[5];
        await Assert.That(count.Success).IsTrue().Because(count.Message ?? "");
        await Assert.That(count.ExceptionType).IsNull();
        await Assert.That(count.State["Qty"]).IsEqualTo("2");
        await Assert.That(count.State["Stage"]).IsEqualTo("Open");
        await Assert.That(outcomes.All(outcome => outcome.ExceptionType is null)).IsTrue();
    }
}
