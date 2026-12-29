namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #830: a subscription handler that needs the storage port lowers, and both hosts run it. The port reaches the
/// handler through the dispatcher's registry loop, whose element is a loop variable: the contributed-parameter pass
/// resolved only <c>this</c> and type-name receivers, so it could not thread the port into <c>sub.Handler(…)</c>.
/// </summary>
public class SubscriptionStoragePortTests {
    // The issue's reproduction: the handler assigns a `unique` property, so the storage library contributes an
    // IStoragePort parameter to the handler and every caller up to the host.
    private const string UniqueAssignInHandler = """
        domain P
        uses persistence
        Owner: entity {
          Code: Text unique default("c")
          items: many Item
          Add: action (n: Text) { create in items { Name: n } }
          when items Done { assign Code to "x" }
        }
        Item: entity {
          Name: Text
          Open: stage { Finish: action { transition to Done } }
          Done: stage { }
        }
        """;

    [Test]
    public async Task SubscriptionHandler_ThatAssignsAUniqueProperty_RunsOnBothHosts() {
        object? owner = null;
        var outcomes = await ParityScenario.FromDsl(UniqueAssignInHandler, "SubscriptionStoragePort")
            .AssertAgree(side => {
                owner = side.Create("Owner");
                side.Invoke("Add", ("n", "i"));
                side.UseLinked("items");
                side.Invoke("Finish");
                side.Use(owner);
            });

        await Assert.That(outcomes[3].Success).IsTrue().Because(outcomes[3].Message ?? "");
        await Assert.That(outcomes[4].State["Code"]).IsEqualTo("x");
    }

    // The same obligation one call deeper: the handler invokes an action that assigns the unique property, so the
    // port is threaded through the handler, the dispatcher's loop and the invoker.
    private const string UniqueAssignBehindInvoke = """
        domain Q
        uses persistence
        Owner: entity {
          Code: Text unique default("c")
          items: many Item
          Bump: action { assign Code to "y" }
          Add: action (n: Text) { create in items { Name: n } }
          when items Done { invoke Bump }
        }
        Item: entity {
          Name: Text
          Open: stage { Finish: action { transition to Done } }
          Done: stage { }
        }
        """;

    // #1572: the singular inverse navigation resolves the subscriber via IsPattern (`this.Document is { } sub`).
    // The handler needs the storage port, so the pattern-bound variable's type must resolve for threading.
    private const string SingularInverseUniqueAssignInHandler = """
        domain S
        uses persistence
        Document: entity {
          Revision: Number default(1)
          proposals: many Proposal
          receipts: many Receipt
          Propose: action (note: Text) -> Proposal { create in proposals { Note: note } }
          AddReceipt: action { create in receipts { Code: "r" } }
          when proposals Accepted as p {
            invoke AddReceipt
            assign Revision to Revision + 1
          }
        }
        Proposal: entity {
          Note: Text optional
          document: Document
          Open: stage { Accept: action { transition to Accepted } }
          Accepted: stage { }
        }
        Receipt: entity { Code: Text unique default("r") }
        """;

    [Test]
    public async Task SingularInverseNotify_HandlerWithContributedPort_RunsOnBothHosts() {
        object? document = null;
        var outcomes = await ParityScenario.FromDsl(SingularInverseUniqueAssignInHandler, "SingularInverseStoragePort")
            .AssertAgree(side => {
                document = side.Create("Document");
                side.Invoke("Propose", ("note", "n"));
                side.UseLinked("proposals");
                side.Invoke("Accept");
                side.Use(document);
            });

        await Assert.That(outcomes[3].Success).IsTrue().Because(outcomes[3].Message ?? "");
        await Assert.That(outcomes[4].State["Revision"]).IsEqualTo("2");
    }

    // #1572: the inverse collection is a navigation property, not a backing List field; the foreach dispatch must
    // resolve its element type through the property's declared IReadOnlyList<T> type for the handler's port.
    private const string CollectionInverseUniqueAssignInHandler = """
        domain C
        uses persistence
        Document: entity {
          proposals: many Proposal
          HasProposals: policy { count proposals >= 0 }
          Add: action (note: Text) -> Proposal { create in proposals { Note: note } }
          Open: stage { Close: action { transition to Closed } }
          Closed: stage { }
        }
        Proposal: entity {
          Count: Number default(0)
          Note: Text optional
          receipts: many Receipt
          AddReceipt: action {
            create in receipts { Code: "r" }
            assign Count to Count + 1
          }
          document: Document via proposals
          when document Closed {
            invoke AddReceipt
            assign Note to "closed"
          }
        }
        Receipt: entity { Code: Text unique default("r") }
        """;

    [Test]
    public async Task CollectionInverseNotify_HandlerWithContributedPort_RunsOnBothHosts() {
        object? document = null;
        var outcomes = await ParityScenario.FromDsl(CollectionInverseUniqueAssignInHandler, "CollectionInverseStoragePort")
            .AssertAgree(side => {
                document = side.Create("Document");
                side.Invoke("Add", ("note", "open"));
                side.Invoke("Close");
                side.UseLinked("proposals");
                side.Use(document);
            });

        await Assert.That(outcomes[2].Success).IsTrue().Because(outcomes[2].Message ?? "");
        await Assert.That(outcomes[3].State["Count"]).IsEqualTo("1");
        await Assert.That(outcomes[3].State["Note"]).IsEqualTo("closed");
        await Assert.That(outcomes[4].Success).IsTrue();
    }

    [Test]
    public async Task SubscriptionHandler_ThatInvokesAnActionAssigningAUniqueProperty_RunsOnBothHosts() {
        object? owner = null;
        var outcomes = await ParityScenario.FromDsl(UniqueAssignBehindInvoke, "SubscriptionStoragePortInvoke")
            .AssertAgree(side => {
                owner = side.Create("Owner");
                side.Invoke("Add", ("n", "i"));
                side.UseLinked("items");
                side.Invoke("Finish");
                side.Use(owner);
            });

        await Assert.That(outcomes[3].Success).IsTrue().Because(outcomes[3].Message ?? "");
        await Assert.That(outcomes[4].State["Code"]).IsEqualTo("y");
    }
}