using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.CSharp;
using Poly.Extensions.Dsl;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1497: <c>prefixed("…")</c> mints a fresh unique identity at create on both hosts (VM and
/// printed C#), never asks the caller for it, and surfaces it on the created instance.
/// </summary>
public class PrefixedIdMintingParityTests {
    private const string Dsl = """
        domain Mint
        uses persistence

        Item: entity key(Id) {
          Id: Text unique prefixed("item_")
          Label: Text
        }

        Box: entity {
          items: many Item
          Add: action (label: Text) -> Item {
            create in items { Label: label }
          }
        }
        """;

    [Test]
    public async Task CreateAndCreateIn_MintDistinctPrefixedIds_OnBothHosts() {
        var scenario = ParityScenario.FromDsl(Dsl, "PrefixedIdMint");
        var (simulate, printed) = scenario.Run(side => {
            side.Create("Item", ("Label", "one"));
            side.Create("Item", ("Label", "two"));
            var box = side.Create("Box");
            side.Invoke("Add", ("label", "child-one"));
            side.UseLinked("items", 0);
            side.Use(box);
            side.Invoke("Add", ("label", "child-two"));
            side.UseLinked("items", 1);
        });

        // The minted values are random per run, so every other field must agree.
        var differences = ParityScenario.Differences(simulate, printed)
            .Where(d => !d.Contains("'Id' differs", StringComparison.Ordinal))
            .ToList();
        await Assert.That(differences).IsEmpty();

        // 0 create Item one, 1 create Item two, 2 create Box, 3 invoke Add, 4 items[0],
        // 5 use Box, 6 invoke Add, 7 items[1].
        foreach (var outcomes in new[] { simulate, printed }) {
            await Assert.That(outcomes[0].Success).IsTrue();
            await Assert.That(outcomes[1].Success).IsTrue();
            await Assert.That(outcomes[3].Success).IsTrue();
            await Assert.That(outcomes[6].Success).IsTrue();

            var first = outcomes[0].State["Id"]!;
            var second = outcomes[1].State["Id"]!;
            var firstChild = outcomes[4].State["Id"]!;
            var secondChild = outcomes[7].State["Id"]!;

            foreach (var id in new[] { first, second, firstChild, secondChild }) {
                await Assert.That(id.StartsWith("item_", StringComparison.Ordinal)).IsTrue();
                await Assert.That(id.Length).IsEqualTo("item_".Length + 32);
                var minted = Guid.ParseExact(id["item_".Length..], "N");
                await Assert.That(minted.ToString("N")[12]).IsEqualTo('7');
            }
            await Assert.That(first).IsNotEqualTo(second);
            await Assert.That(firstChild).IsNotEqualTo(secondChild);
            await Assert.That(new[] { first, second, firstChild, secondChild }.Distinct(StringComparer.Ordinal).Count())
                .IsEqualTo(4);
        }
    }

    [Test]
    public async Task Simulator_CreateSupplyingGeneratedProperty_RefusesAsTypedArgumentFailure() {
        const string Dsl = """
            domain Mint
            uses persistence
            Item: entity {
              Id: Text prefixed("item_")
              Label: Text
            }
            """;
        var (_, _, exec) = EvolvedDomain.Executable(Dsl);

        var outcome = exec.Create("Item", new Dictionary<string, object?> {
            ["Id"] = "item_supplied",
            ["Label"] = "a",
        });

        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Failure?.Kind).IsEqualTo(FailureKind.Argument);
    }

    [Test]
    public async Task Export_GeneratedIdentity_CompilesCleanWithNoCallerParameter() {
        var session = ParitySessions.Create(["persistence"]);
        var changes = new PolyDslParser(Dsl, session).Parse();
        var evolved = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(changes, session: session);
        await Assert.That(evolved.Succeeded).IsTrue();
        var cs = new CSharpGenerator().Generate(session.Lower(evolved.Root!, evolved.Analysis.RequireClean()));

        var errors = ExportedCSharp.CompileWithWarningsAsErrors("PrefixedIdMintWarnings",
            [("Mint.cs", "#nullable enable\n" + ExportedCSharp.MissingPolyRuntimeUsings(cs) + cs)]);
        await Assert.That(string.Join("\n", errors.Select(e => e.ToString()))).IsEqualTo("");
        await Assert.That(cs).Contains("Guid.CreateVersion7().ToString(\"N\")");
        await Assert.That(cs).DoesNotContain("Guid.NewGuid");
    }

    [Test]
    public async Task Export_DefaultGuidMintedId_UsesCreateVersion7() {
        const string dsl = """
            domain MintGuid
            uses persistence

            Token: entity key(Id) {
              Id: Uuid unique default(Guid)
              Label: Text
            }
            """;
        var session = ParitySessions.Create(["persistence"]);
        var changes = new PolyDslParser(dsl, session).Parse();
        var evolved = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(changes, session: session);
        await Assert.That(evolved.Succeeded).IsTrue();
        var cs = new CSharpGenerator().Generate(session.Lower(evolved.Root!, evolved.Analysis.RequireClean()));

        await Assert.That(cs).Contains("Guid.CreateVersion7()");
        await Assert.That(cs).DoesNotContain("Guid.NewGuid");
        var errors = ExportedCSharp.CompileWithWarningsAsErrors("MintGuidWarnings",
            [("MintGuid.cs", "#nullable enable\n" + ExportedCSharp.MissingPolyRuntimeUsings(cs) + cs)]);
        await Assert.That(string.Join("\n", errors.Select(e => e.ToString()))).IsEqualTo("");
    }

    [Test]
    public async Task Simulator_DefaultGuidMintedId_IsVersion7_MatchingPrintedHost() {
        const string dsl = """
            domain MintGuidHostParity
            uses persistence

            Token: entity key(Id) {
              Id: Uuid unique default(Guid)
              Label: Text
            }
            """;
        var scenario = ParityScenario.FromDsl(dsl, "MintGuidHostParity");
        var (simulate, printed) = scenario.Run(side => {
            side.Create("Token", ("Label", "one"));
            side.Create("Token", ("Label", "two"));
        });

        foreach (var outcomes in new[] { simulate, printed }) {
            foreach (var outcome in outcomes) {
                await Assert.That(outcome.Success).IsTrue();
                var id = Guid.Parse(outcome.State["Id"]!);
                await Assert.That(id.ToString("N")[12]).IsEqualTo('7');
            }
        }
        await Assert.That(simulate[0].State["Id"]).IsNotEqualTo(simulate[1].State["Id"]);
    }
}
