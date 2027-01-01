using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.Dsl;
using Poly.Grammar;

namespace Poly.Tests.DomainModeling.Parsing;

/// <summary>
/// Replacement diagnostics for the removed top-level <c>bind</c>/<c>event</c> declarations and
/// contract <c>event</c> endpoints. The old tests for bind printing, clauses, splice, export and
/// scope are mapped here: each removed form now fails closed at parse with a positioned message
/// naming the direct-call/subscription replacement.
/// </summary>
public sealed class RemovedBindAndEventSyntaxTests {
    private const string ContractShell = """
        domain D
        C: contract external src v1 {
          P: value { slot: Text }
        }
        Item: entity { slot: Text Handle: action (request: P) { } }
        """;

    [Test]
    public async Task TopLevelBind_IsRefusedWithPositionedRemovedDiagnostic() {
        var ex = Assert.Throws<GrammarException>(() => new PolyDslParser(
            ContractShell + "\nObserve: bind C P to Handle request\n").Parse());
        await Assert.That(ex).IsNotNull();
        await Assert.That(ex!.Message).Contains("bind");
        await Assert.That(ex.Message).Contains("removed");
        await Assert.That(ex.Message).Contains("when");
        await Assert.That(ex.Line).IsEqualTo(6);
        await Assert.That(ex.Column).IsGreaterThan(0);
    }

    [Test]
    public async Task TopLevelBind_TrailingClauseStillFailsClosedAsRemovedBind() {
        foreach (var clause in new[] {
            "where slot == request.slot",
            "broadcast",
            "where slot == request.slot broadcast",
        }) {
            var ex = Assert.Throws<GrammarException>(() => new PolyDslParser(
                "domain D\nObserve: bind C P to Handle request " + clause + "\n").Parse());
            await Assert.That(ex).IsNotNull();
            await Assert.That(ex!.Message).Contains("bind");
            await Assert.That(ex.Message).Contains("removed");
            await Assert.That(ex.Line).IsGreaterThan(0);
        }
    }

    [Test]
    public async Task TopLevelEvent_IsRefusedWithPositionedRemovedDiagnostic() {
        var ex = Assert.Throws<GrammarException>(() => new PolyDslParser("""
            domain D
            Item: entity { Name: Text }
            Bad: event Text on Item.Name
            """).Parse());
        await Assert.That(ex).IsNotNull();
        await Assert.That(ex!.Message).Contains("event");
        await Assert.That(ex.Message).Contains("removed");
        await Assert.That(ex.Message).Contains("when");
        await Assert.That(ex.Line).IsEqualTo(3);
    }

    [Test]
    [Arguments("outbound")]
    [Arguments("inbound")]
    public async Task ContractEventEndpoint_IsRefusedWithPositionedRemovedDiagnostic(string direction) {
        var ex = Assert.Throws<GrammarException>(() => new PolyDslParser($$"""
            domain D
            C: contract external src v1 {
              P: value { slot: Text }
              E: {{direction}} event P
            }
            """).Parse());
        await Assert.That(ex).IsNotNull();
        await Assert.That(ex!.Message).Contains("event");
        await Assert.That(ex.Message).Contains("removed");
        await Assert.That(ex.Message).Contains("operation");
        await Assert.That(ex.Line).IsEqualTo(4);
        await Assert.That(ex.Column).IsGreaterThan(0);
    }

    [Test]
    public async Task BindRemoved_LeavesTheLocalActionMethodIntactWhenNoBindIsPresent() {
        var session = TestCatalogs.Core.Authoring;
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(new PolyDslParser("""
                domain D
                C: contract external src v1 {
                  P: value { slot: Text }
                }
                Item: entity {
                  slot: Text
                  Handle: action (request: P) { }
                }
                """, session).Parse(), session: session);
        await Assert.That(result.Succeeded).IsTrue();
        var item = result.Root!.Types.OfType<Poly.DomainModeling.Ontology.Entity>().Single();
        await Assert.That(item.Actions.Any(action => action.Name == "Handle")).IsTrue();
    }
}
