using Poly.DomainModeling.Analysis;

using static Poly.Tests.TestHelpers.ContractContributions;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #421: operation <c>bind</c> is removed; a contributed body is never spliced into the bound
/// action. Every form reports <c>DMCON029</c> pointing at direct cross-domain calls.
/// </summary>
public sealed class ContractSpliceLoweringTests {
    private const string VoidDsl = """
        domain Shop
        uses stripe

        Order: entity {
          Total: Number default(0)
          Pay: action (request: ChargeRequest) {
            assign Total to Total
          }
        }

        ChargeOrder: bind Stripe Charge to Pay request
        """;

    private const string TypedDsl = """
        domain Shop
        uses stripe

        Order: entity {
          lines: many Line
          Pay: action (request: ChargeRequest) -> Line {
            create in lines { }
          }
        }
        Line: entity {
          Draft: stage {}
        }

        ChargeOrder: bind Stripe Charge to Pay request
        """;

    [Test]
    public async Task ContributedBody_VoidAction_SplicesOnSimulateAndPrintedCsharp() {
        var (_, _, analysis) = AnalyzeUnchecked(VoidDsl, StripeLibrary());

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
    }

    [Test]
    public async Task ContributedBody_TypedAction_KeepsTheTypedFailureGuard() {
        var (_, _, analysis) = AnalyzeUnchecked(TypedDsl, StripeLibrary());

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
    }

    [Test]
    public async Task ContributedBody_FailureExpression_AgreesOnSimulateAndPrintedCsharp() {
        var bodies = new Dictionary<string, Func<Poly.AbstractSyntax.Nodes.Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Poly.AbstractSyntax.Nodes.Block([
                new Poly.AbstractSyntax.Nodes.Return(
                    new Poly.AbstractSyntax.Nodes.Invoke(
                        new Poly.AbstractSyntax.Nodes.Member(
                            new Poly.AbstractSyntax.Nodes.NamedTypeReference("DomainResult"), "Failure"),
                        new Poly.AbstractSyntax.Nodes.Constant("declined"))),
            ]),
        };
        var library = new ContractLibrary(
            "stripe",
            BillingSurface(Poly.DomainModeling.Ontology.Contract.ContractSourceKind.ExternalProvider,
                name: "Stripe", source: "stripe"),
            bodies);
        var (_, _, analysis) = AnalyzeUnchecked(VoidDsl, library);

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
    }
}
