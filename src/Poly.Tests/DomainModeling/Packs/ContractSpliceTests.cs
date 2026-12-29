using Poly.DomainModeling.Analysis;
using Poly.Extensions.CSharp;

using static Poly.Tests.TestHelpers.ContractContributions;

namespace Poly.Tests.DomainModeling.Packs;

/// <summary>
/// #421: operation <c>bind</c> has been removed and reports <c>DMCON029</c> pointing at the
/// direct cross-domain form. A contributed body is never spliced, and no adapter is emitted.
/// </summary>
public sealed class ContractSpliceTests {
    private const string SiblingDsl = """
        domain Shop
        uses billing

        Order: entity {
          Open: stage {
            Pay: action (request: ChargeRequest) { transition to Done }
          }
          Done: stage { }
        }

        ChargeOrder: bind Billing Charge to Pay request
        """;

    private const string ExternalDsl = """
        domain Shop
        uses stripe

        Order: entity {
          Open: stage {
            Pay: action (request: ChargeRequest) { transition to Done }
          }
          Done: stage { }
        }

        ChargeOrder: bind Stripe Charge to Pay request
        """;

    private static ContractLibrary Billing() =>
        new("billing", BillingSurface());

    private static ContractLibrary Stripe(
        ContractSourceKind kind = ContractSourceKind.ExternalProvider,
        IReadOnlyDictionary<string, Func<Block>>? bodies = null) =>
        new(
            "stripe",
            BillingSurface(kind, name: "Stripe", source: "stripe"),
            bodies ?? new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
                ["Charge"] = TraceBody("Stripe.Charge"),
            });

    [Test]
    public async Task Bind_SurfaceOnlySibling_ErasesAdapterAndRunsLocalAction() {
        var (_, _, analysis) = AnalyzeUnchecked(SiblingDsl, Billing());

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
    }

    [Test]
    public async Task Bind_ContributedBody_SplicesAtTheBind() {
        var (_, _, analysis) = AnalyzeUnchecked(ExternalDsl, Stripe());

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
    }

    [Test]
    public async Task Bind_ExternalWithoutBody_FailsClosed() {
        const string poly = """
            domain Shop

            Order: entity {
              Pay: action (request: ChargeRequest) { }
            }

            Stripe: contract external stripe v1 {
              ChargeRequest: value { Amount: Number }
              Charge: outbound operation ChargeRequest
            }

            ChargeOrder: bind Stripe Charge to Pay request
            """;
        var (_, _, analysis) = AnalyzeUnchecked(poly);

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
    }

    [Test]
    public async Task Bind_BodyWithoutFinalReturn_FailsClosed() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([
                new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"), []),
            ]),
        };
        var (_, _, analysis) = AnalyzeUnchecked(ExternalDsl, Stripe(bodies: bodies));

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
    }

    [Test]
    public async Task Bind_BodyWithEarlyReturn_FailsClosed() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([
                new IfStatement(
                    new Constant(true),
                    new Block([new Return(new Constant(1))])),
                new Return(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"), [])),
            ]),
        };
        var (_, _, analysis) = AnalyzeUnchecked(ExternalDsl, Stripe(bodies: bodies));

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
    }

    [Test]
    public async Task Bind_BodyLocals_AreSplicedIntoTheMethod() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block(
                [
                    new Assignment(
                        new Variable("amount"),
                        new Member(new Parameter("request"), "Amount")),
                    new Return(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"), [])),
                ],
                [new Variable("amount")]),
        };
        var (domain, session, analysis) = AnalyzeUnchecked(ExternalDsl, Stripe(bodies: bodies));

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
        await Assert.That(() => session.Lower(domain, analysis.RequireClean()))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Bind_BodyFactoryReusedAcrossTwoBinds_FailsClosed() {
        var shared = new Block([
            new Return(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"), [])),
        ]);
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => shared,
        };
        const string poly = """
            domain Shop
            uses stripe

            Order: entity {
              Pay: action (request: ChargeRequest) { }
              Refund: action (request: ChargeRequest) { }
            }

            ChargeOrder: bind Stripe Charge to Pay request
            RefundOrder: bind Stripe Charge to Refund request
            """;
        var (_, _, analysis) = AnalyzeUnchecked(poly, Stripe(bodies: bodies));

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics, count: 2);
    }

    [Test]
    public async Task Bind_TwoActionsSameEndpoint_SpliceAndExecute() {
        const string poly = """
            domain Shop
            uses stripe

            Order: entity {
              Pay: action (request: ChargeRequest) { }
              Refund: action (request: ChargeRequest) { }
            }

            ChargeOrder: bind Stripe Charge to Pay request
            RefundOrder: bind Stripe Charge to Refund request
            """;
        var (_, _, analysis) = AnalyzeUnchecked(poly, Stripe());

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics, count: 2);
    }

    [Test]
    public async Task Bind_KeepsAclValueType() {
        var (domain, _, analysis) = AnalyzeUnchecked(SiblingDsl, Billing());

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
        await Assert.That(domain.ImportedContracts.Single().Types.Any(t => t.Name == "ChargeRequest")).IsTrue();
    }

    [Test]
    public async Task Bind_BodyLocalNamedLikeParameter_FailsClosed() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block(
                [new Return(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"), []))],
                [new Variable("request")]),
        };
        var (_, _, analysis) = AnalyzeUnchecked(ExternalDsl, Stripe(bodies: bodies));

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
    }

    [Test]
    public async Task Bind_BodyFinalExpressionNotDomainResult_FailsEmit() {
        var bodies = new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
            ["Charge"] = () => new Block([new Return(new Constant(1))]),
        };
        var (domain, session, analysis) = AnalyzeUnchecked(ExternalDsl, Stripe(bodies: bodies));

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
        await Assert.That(() => session.Emit(domain, analysis.RequireClean()))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Bind_BodyReadsRequestButLocalParameterHasAnotherName_FailsClosed() {
        const string poly = """
            domain Shop
            uses stripe

            Order: entity {
              Pay: action (payload: ChargeRequest) { }
            }

            ChargeOrder: bind Stripe Charge to Pay payload
            """;
        var (_, _, analysis) = AnalyzeUnchecked(poly, Stripe());

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
    }
}
