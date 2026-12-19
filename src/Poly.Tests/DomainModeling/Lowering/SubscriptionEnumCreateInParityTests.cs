namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #509: a subscription's <c>create in fines { Why: Late }</c> reads <c>Late</c> as an enum member
/// (a value), not as a property of the subscriber, and both hosts run it to the same created Fine.
/// </summary>
public class SubscriptionEnumCreateInParityTests {
    [Test]
    public async Task SubscriptionCreateIn_WhenEnumMemberInitializer_SimAndCSharpAgree() {
        var parityCase = DomainModelingParityCases.SubscriptionEnumCreateIn;
        var outcomes = await parityCase.Scenario().AssertAgree(parityCase.Steps);

        await Assert.That(outcomes[3].Success).IsTrue()
            .Because($"the transition failed: {outcomes[3].ExceptionType} {outcomes[3].Message}");
        await Assert.That(outcomes[5].State["Why"]).IsEqualTo("Late");
    }
}
