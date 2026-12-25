using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1520: an enum action parameter in an <c>if</c> condition resolves bare enum members
/// (<c>is</c>, <c>==</c>, <c>!=</c>) and lowers to qualified enum member access on both hosts.
/// A Text literal compared with the enum parameter is refused at analysis with the type-compatibility
/// diagnostic instead of lowering to invalid C#.
/// </summary>
public class EnumActionParameterConditionTests {
    private static string Dsl(string condition) => $$"""
        domain Test
        Color: enum { Red, Green }
        Item: entity key(Id) {
          Id: Text unique prefixed("item_")
          Fl: Boolean default(false)
          Check: action (shade: Color) {
            if ({{condition}}) { assign Fl to true }
          }
        }
        """;

    [Test]
    [Arguments("shade is Red")]
    [Arguments("shade == Red")]
    [Arguments("shade != Green")]
    public async Task EnumParameterComparison_CheckSimulateAndPrintedCSharpAgree(string condition) {
        var dsl = Dsl(condition);
        var gate = GateParity.Check(dsl,
            SimStep.Create("Item", alias: "i"),
            SimStep.Invoke("i", "Check", """{"shade":"Red"}"""));
        await Assert.That(gate.Holds).IsTrue().Because(gate.ToString());

        var (simulate, printed) = ParityScenario.FromDsl(
            dsl, "EnumParamCondition" + condition.GetHashCode(StringComparison.Ordinal)).Run(side => {
                side.Create("Item");
                side.Invoke("Check", ("shade", "Red"));
                side.Create("Item");
                side.Invoke("Check", ("shade", "Green"));
            });
        var differences = ParityScenario.Differences(simulate, printed)
            .Where(d => !d.Contains("'Id' differs", StringComparison.Ordinal))
            .ToList();
        await Assert.That(differences).IsEmpty();
        var outcomes = simulate;

        await Assert.That(outcomes[1].Success).IsTrue()
            .Because($"{outcomes[1].ExceptionType} {outcomes[1].Message}");
        await Assert.That(outcomes[1].State["Fl"]).IsEqualTo("True");
        await Assert.That(outcomes[3].Success).IsTrue()
            .Because($"{outcomes[3].ExceptionType} {outcomes[3].Message}");
        await Assert.That(outcomes[3].State["Fl"]).IsEqualTo("False");
    }

    [Test]
    [Arguments("shade is \"Red\"")]
    [Arguments("shade == \"Red\"")]
    [Arguments("shade != \"Green\"")]
    public async Task EnumParameterComparedToTextLiteral_IsRejectedAtAnalysis(string condition) {
        var errors = EvolvedDomain.ErrorsOf(Dsl(condition));

        await Assert.That(errors.Any(d =>
            d.Code == DomainModelDiagnosticCodes.SemanticTypeCompatibility
            && d.Message.Contains("comparison between incompatible types 'enum Color' and 'Text'", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task EnumParameterInInlineRequire_TextLiteralStillLowersToQualifiedMember() {
        const string dsl = """
            domain G
            AuthorKind: enum { Human, Bot }
            Draft: entity {
              ApprovedBy: AuthorKind default(Bot)
              Approve(authorKind: AuthorKind): action require authorKind is "Human" {
                assign ApprovedBy to authorKind
              }
            }
            """;
        var gate = GateParity.Check(dsl,
            SimStep.Create("Draft", alias: "d"),
            SimStep.Invoke("d", "Approve", """{"authorKind":"Human"}"""));
        await Assert.That(gate.Holds).IsTrue().Because(gate.ToString());

        var (simulate, printed) = ParityScenario.FromDsl(dsl, "EnumParamInlineRequireText").Run(side => {
            side.Create("Draft");
            side.Invoke("Approve", ("authorKind", "Human"));
            side.Invoke("Approve", ("authorKind", "Bot"));
        });
        await Assert.That(ParityScenario.Differences(simulate, printed)).IsEmpty();
        await Assert.That(simulate[1].Success).IsTrue();
        await Assert.That(simulate[2].Success).IsFalse();
        await Assert.That(simulate[2].FailureKind).IsEqualTo("Policy");
    }

    [Test]
    public async Task EnumParameterComparedToTextLiteral_PolyCheckExitsNonZero() {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = Poly.Hosting.PolyApp.Run(["check"], new StringReader(Dsl("shade is \"Red\"")), true, stdout, stderr);

        await Assert.That(exit).IsNotEqualTo(0);
        await Assert.That(stdout.ToString() + stderr.ToString()).Contains("DMSEM003");
    }
}
