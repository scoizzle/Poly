namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1514: inline Boolean property and action-parameter guards run on the interpreter and the printed C#,
/// refuse with a typed Policy failure, and roll back state.
/// </summary>
public sealed class BooleanRequireGuardParityTests {
    private const string Dsl = """
        domain RequireGuardsParity
        Item: entity {
          Flag: Boolean default(false)
          Ready: Boolean default(false)
          Activate: action require not Flag { assign Flag to true }
          Deactivate: action require Flag { assign Flag to false }
          Allow: action (allowed: Boolean) require allowed { assign Ready to true }
          Skip: action (dryRun: Boolean) require not dryRun { assign Ready to false }
        }
        """;

    [Test]
    public async Task BooleanPropertyAndParameterGuards_AgreeAcrossHosts_AndRollBackOnFailure() {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityBooleanRequireGuards").AssertAgree(side => {
            side.Create("Item");
            side.Invoke("Deactivate");
            side.Invoke("Activate");
            side.Invoke("Activate");
            side.Invoke("Deactivate");
            side.Invoke("Allow", ("allowed", false));
            side.Invoke("Allow", ("allowed", true));
            side.Invoke("Skip", ("dryRun", true));
            side.Invoke("Skip", ("dryRun", false));
        });

        await Assert.That(string.Join(",", outcomes.Select(o => o.Success)))
            .IsEqualTo("True,False,True,False,True,False,True,False,True");
        await Assert.That(outcomes[1].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[1].FailurePath).IsEqualTo("Item.Deactivate");
        await Assert.That(outcomes[1].State["Flag"]).IsEqualTo("False");
        await Assert.That(outcomes[2].State["Flag"]).IsEqualTo("True");
        await Assert.That(outcomes[3].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[3].FailurePath).IsEqualTo("Item.Activate");
        await Assert.That(outcomes[3].State["Flag"]).IsEqualTo("True");
        await Assert.That(outcomes[4].State["Flag"]).IsEqualTo("False");
        await Assert.That(outcomes[5].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[5].FailurePath).IsEqualTo("Item.Allow");
        await Assert.That(outcomes[5].State["Ready"]).IsEqualTo("False");
        await Assert.That(outcomes[6].State["Ready"]).IsEqualTo("True");
        await Assert.That(outcomes[7].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[7].FailurePath).IsEqualTo("Item.Skip");
        await Assert.That(outcomes[7].State["Ready"]).IsEqualTo("True");
        await Assert.That(outcomes[8].State["Ready"]).IsEqualTo("False");
    }
}
