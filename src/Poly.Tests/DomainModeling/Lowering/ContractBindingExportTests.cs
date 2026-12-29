using static Poly.Tests.TestHelpers.ContractContributions;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #421: operation <c>bind</c> has been removed. Every bound export form reports
/// <c>DMCON029</c> pointing at direct cross-domain access instead of erasing the call.
/// </summary>
public class ContractBindingExportTests {
    private const string BoundOrder = """
        domain Shop

        Order: entity {
          Number: Text unique
          Pay: action (request: ChargeRequest) {
          }
          Refund: action (request: ChargeRequest) {
          }
        }

        Billing: contract internal billing v1 {
          ChargeRequest: value {
            Amount: Number
            Currency: Text
          }
          Charge: outbound operation ChargeRequest
        }

        ChargeOrder: bind Billing Charge to Pay request
        """;

    [Test]
    public async Task BoundAction_Export_ErasesSiblingBind() {
        var (_, _, analysis) = AnalyzeUnchecked(BoundOrder);

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
    }

    [Test]
    public async Task BoundAction_Export_TwoBindingsSameEndpoint_EraseWithoutSharedType() {
        var (_, _, analysis) = AnalyzeUnchecked(BoundOrder + "\nRefundOrder: bind Billing Charge to Refund request\n");

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics, count: 2);
    }

    [Test]
    public async Task BoundAction_Export_ErasedBindLeavesTheLocalActionMethod() {
        var (domain, _, analysis) = AnalyzeUnchecked(BoundOrder);

        await OperationBindRemoval.AssertRemoved(analysis.Diagnostics);
        var order = domain.Types.OfType<Poly.DomainModeling.Ontology.Entity>().Single(entity => entity.Name == "Order");
        await Assert.That(order.Actions.Any(action => action.Name == "Pay")).IsTrue();
    }
}
