namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1496: an action-local <c>require</c> guard reads action parameters. The shared lowered tree runs on
/// both the interpreter and the printed C#, refuses with a typed Policy failure, and rolls back state.
/// </summary>
public sealed class ActionParameterGuardParityTests {
    private const string Dsl = """
        domain Authoring
        AuthorKind: enum { Human, Bot }
        Draft: entity {
          Revision: Number default(0)
          Reason: Text default("")
          ApprovedBy: AuthorKind default(Bot)
          Accept(expectedRevision: Number): action require expectedRevision == Revision {
            assign Revision to Revision + 1
          }
          Reject(reason: Text): action require Length(reason) > 0 {
            assign Reason to reason
          }
          Approve(authorKind: AuthorKind): action require authorKind is Human {
            assign ApprovedBy to authorKind
          }
        }
        """;

    [Test]
    public async Task GuardsReadActionParameters_AgreeAcrossHosts_AndRollBackOnFailure() {
        var outcomes = await ParityScenario.FromDsl(Dsl, "ParityActionParameterGuards").AssertAgree(side => {
            side.Create("Draft");
            side.Invoke("Accept", ("expectedRevision", 0L));
            side.Invoke("Accept", ("expectedRevision", 0L));
            side.Invoke("Accept", ("expectedRevision", 1L));
            side.Invoke("Reject", ("reason", ""));
            side.Invoke("Reject", ("reason", "missing"));
            side.Invoke("Approve", ("authorKind", "Human"));
            side.Invoke("Approve", ("authorKind", "Bot"));
        });

        await Assert.That(string.Join(",", outcomes.Select(o => o.Success)))
            .IsEqualTo("True,True,False,True,False,True,True,False");
        await Assert.That(outcomes[2].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[2].FailurePath).IsEqualTo("Draft.Accept");
        await Assert.That(outcomes[2].State["Revision"]).IsEqualTo("1");
        await Assert.That(outcomes[4].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[4].FailurePath).IsEqualTo("Draft.Reject");
        await Assert.That(outcomes[4].State["Reason"]).IsEqualTo("");
        await Assert.That(outcomes[5].State["Reason"]).IsEqualTo("missing");
        await Assert.That(outcomes[6].State["ApprovedBy"]).IsEqualTo("Human");
        await Assert.That(outcomes[7].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[7].FailurePath).IsEqualTo("Draft.Approve");
        await Assert.That(outcomes[7].State["ApprovedBy"]).IsEqualTo("Human");
    }

    [Test]
    public async Task MultipleQuantifierGuards_ShareOneLocalNameScope() {
        const string dsl = """
            domain GuardLocals
            Line: entity { Qty: Number }
            Order: entity {
              Last: Number default(0)
              Lines: many Line
              Add(qty: Number): action { create in Lines { Qty: qty } }
              Check(min: Number, max: Number): action
                require count Lines where Qty > min > 0
                require sum Lines Qty < max
              { assign Last to min }
            }
            """;

        var outcomes = await ParityScenario.FromDsl(dsl, "ParityActionGuardLocals").AssertAgree(side => {
            side.Create("Order");
            side.Invoke("Add", ("qty", 1L));
            side.Invoke("Add", ("qty", 2L));
            side.Invoke("Check", ("min", 1L), ("max", 10L));
            side.Invoke("Check", ("min", 5L), ("max", 10L));
            side.Invoke("Check", ("min", 0L), ("max", 2L));
        });

        await Assert.That(string.Join(",", outcomes.Select(o => o.Success)))
            .IsEqualTo("True,True,True,True,False,False");
        await Assert.That(outcomes[4].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[5].FailureKind).IsEqualTo("Policy");
        await Assert.That(outcomes[4].State["Last"]).IsEqualTo("1");
    }
}
