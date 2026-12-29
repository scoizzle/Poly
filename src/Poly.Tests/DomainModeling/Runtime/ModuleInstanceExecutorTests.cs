using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Lowering;
using System.Reflection;

using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Mcp.Tools;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// S13.2a (#368): the host seam that runs the lowered module on dictionary
/// instances. Nothing here constructs an instance wrapper or an instance store.
/// </summary>
public sealed class ModuleInstanceExecutorTests {
    [Test]
    public async Task Create_RunsCachedFactory_ReturnsBagAndEntityName() {
        var executor = ExecutorFor("""
            domain Ledger
            Entry: entity { Memo: Text }
            """);

        var created = executor.Create("Entry", Values(("Memo", "first")));

        await Assert.That(created.Succeeded).IsTrue();
        var entry = created.Instance!;
        await Assert.That(entry.EntityName).IsEqualTo("Entry");
        await Assert.That(entry.Bag["Memo"]).IsEqualTo("first");
        await Assert.That(executor.TryGet(entry.Id, out var found)).IsTrue();
        await Assert.That(ReferenceEquals(found, entry)).IsTrue();
    }

    // ── create / storage port ────────────────────────────────────────────────

    private const string Unique = """
        domain Lab
        Widget: entity {
          Code: Text unique
          Hits: Number default(0)
          Relabel: action (code: Text) {
            assign Code to code
          }
        }
        """;

    [Test]
    public async Task Create_DuplicateUnique_FailsThroughSessionPortAndRegistersNothing() {
        var executor = ExecutorFor(Unique);
        var first = executor.Create("Widget", Values(("Code", "A")));
        var second = executor.Create("Widget", Values(("Code", "A")));

        await Assert.That(first.Succeeded).IsTrue();
        await Assert.That(second.Succeeded).IsFalse();
        await Assert.That(second.Failure!.Kind).IsEqualTo(FailureKind.Unique);
        await Assert.That(executor.Instances.Count).IsEqualTo(1);
        await Assert.That(executor.Port.Exists("Lab.Widget", "Code", "A")).IsTrue();
    }

    /// <summary>A unique <c>Number</c> key is the number's text on the port: every create used to
    /// fail with a NullReferenceException, because the VM treated the inline number as a heap
    /// handle when it called <c>ToString</c> (#493).</summary>
    [Test]
    public async Task Create_UniqueNumber_UsesTheNumbersTextAsThePortKey() {
        var executor = ExecutorFor("""
            domain Lab
            Thing: entity {
              K: Number unique
            }
            """);

        var first = executor.Create("Thing", Values(("K", 9L)));
        var second = executor.Create("Thing", Values(("K", 9L)));

        await Assert.That(first.Succeeded).IsTrue();
        await Assert.That(second.Succeeded).IsFalse();
        await Assert.That(second.Failure!.Kind).IsEqualTo(FailureKind.Unique);
        await Assert.That(executor.Port.Exists("Lab.Thing", "K", "9")).IsTrue();
    }

    [Test]
    public async Task Storage_IsScopedToTheExecutor() {
        var domain = StorageDomain.Lowered(Unique);
        var one = new ModuleInstanceExecutor(domain);
        var other = new ModuleInstanceExecutor(domain);

        one.Create("Widget", Values(("Code", "A")));
        var elsewhere = other.Create("Widget", Values(("Code", "A")));

        await Assert.That(elsewhere.Succeeded).IsTrue();
        await Assert.That(ReferenceEquals(one.Port, other.Port)).IsFalse();
    }

    [Test]
    public async Task Invoke_WithStoragePortArgument_AssignsWhenFree() {
        var executor = ExecutorFor(Unique);
        var widget = executor.Create("Widget", Values(("Code", "A"))).Instance!;

        var outcome = executor.Invoke(widget, "Relabel", Values(("code", "B")));

        await Assert.That(outcome.Succeeded).IsTrue();
        await Assert.That(widget.Bag["Code"]).IsEqualTo("B");
        await Assert.That(executor.Port.Exists("Lab.Widget", "Code", "B")).IsTrue();
        await Assert.That(executor.Port.Exists("Lab.Widget", "Code", "A")).IsFalse();
    }

    /// <summary>
    /// X-11 (#793): a parameterised action's bound body must be the same tree on every invoke,
    /// so the executor's compiled-body cache hits. Binding per call built a fresh tree, and the
    /// reference check never matched: every invoke re-analyzed and re-compiled.
    /// </summary>
    [Test]
    public async Task Invoke_ParameterisedAction_CompilesOnceAcrossInvokes() {
        var executor = ExecutorFor(Unique);
        var widget = executor.Create("Widget", Values(("Code", "A"))).Instance!;

        var first = executor.Invoke(widget, "Relabel", Values(("code", "B")));
        await Assert.That(first.Succeeded).IsTrue().Because(first.Error ?? "");
        var body = executor.CompiledBodyFor("Widget", "Relabel");
        await Assert.That(body).IsNotNull();
        var compiles = executor.CompileCount;

        for (var i = 0; i < 3; i++) {
            var again = executor.Invoke(widget, "Relabel", Values(("code", $"C{i}")));
            await Assert.That(again.Succeeded).IsTrue().Because(again.Error ?? "");
        }

        await Assert.That(executor.CompileCount).IsEqualTo(compiles);
        await Assert.That(ReferenceEquals(executor.CompiledBodyFor("Widget", "Relabel"), body)).IsTrue();
        await Assert.That(widget.Bag["Code"]).IsEqualTo("C2");
    }

    [Test]
    public async Task Invoke_UniqueCollision_FailsAndLeavesBagAndPortUnchanged() {
        var executor = ExecutorFor(Unique);
        var a = executor.Create("Widget", Values(("Code", "A"))).Instance!;
        executor.Create("Widget", Values(("Code", "B")));

        var outcome = executor.Invoke(a, "Relabel", Values(("code", "B")));

        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Failure!.Kind).IsEqualTo(FailureKind.Unique);
        await Assert.That(a.Bag["Code"]).IsEqualTo("A");
        await Assert.That(executor.Port.Exists("Lab.Widget", "Code", "A")).IsTrue();
    }

    [Test]
    public async Task SetProperty_ThenModuleAssign_DoesNotLeaveStaleReservation() {
        var executor = ExecutorFor(Unique);
        var w1 = executor.Create("Widget", Values(("Code", "A"))).Instance!;
        var w2 = executor.Create("Widget", Values(("Code", "B"))).Instance!;

        executor.SetProperty(w1, "Code", "C");
        var relabeled = executor.Invoke(w1, "Relabel", Values(("code", "D")));
        var reused = executor.Invoke(w2, "Relabel", Values(("code", "C")));

        await Assert.That(relabeled.Succeeded).IsTrue().Because(relabeled.Error ?? "");
        await Assert.That(reused.Succeeded).IsTrue().Because(reused.Error ?? "");
        await Assert.That(w1.Bag["Code"]).IsEqualTo("D");
        await Assert.That(w2.Bag["Code"]).IsEqualTo("C");
        await Assert.That(executor.Port.Exists("Lab.Widget", "Code", "A")).IsFalse();
        await Assert.That(executor.Port.Exists("Lab.Widget", "Code", "C")).IsTrue();
        await Assert.That(executor.Port.Exists("Lab.Widget", "Code", "D")).IsTrue();
    }

    // ── actions: unknown / missing / coercion ────────────────────────────────

    [Test]
    public async Task Invoke_UnknownAction_AndBadArguments_FailClosed() {
        var executor = ExecutorFor(Unique);
        var widget = executor.Create("Widget", Values(("Code", "A"))).Instance!;

        var unknown = executor.Invoke(widget, "Nope");
        var missing = executor.Invoke(widget, "Relabel");
        var extra = executor.Invoke(widget, "Relabel", Values(("code", "B"), ("bogus", 1L)));
        var internalMethod = executor.Invoke(widget, "EnsureUnique");

        await Assert.That(unknown.Succeeded).IsFalse();
        await Assert.That(unknown.Error).Contains("not found");
        await Assert.That(missing.Error).Contains("Missing argument 'code'");
        await Assert.That(extra.Error).Contains("Unknown argument 'bogus'");
        await Assert.That(internalMethod.Succeeded).IsFalse();
        foreach (var outcome in new[] { unknown, missing, extra }) {
            await Assert.That(outcome.Failure!.Kind).IsEqualTo(FailureKind.Argument);
            await Assert.That(outcome.Failure.Guard).IsNull();
        }
        await Assert.That(unknown.Failure!.ElementPath).IsEqualTo("Widget.Nope");
        await Assert.That(missing.Failure!.ElementPath).IsEqualTo("Widget.Relabel");
        await Assert.That(extra.Failure!.ElementPath).IsEqualTo("Widget.Relabel");
        await Assert.That(widget.Bag["Code"]).IsEqualTo("A");
    }

    private const string Typed = """
        domain Typed
        Booking: entity {
          Title: Text
          Seats: Number
          Fee: Decimal
          Confirmed: Boolean
          Token: Uuid
          Reschedule: action (token: Uuid, seats: Number) {
            assign Token to token
            assign Seats to seats
          }
        }
        """;

    [Test]
    public async Task Create_CoercesJsonIshValues() {
        var executor = ExecutorFor(Typed);

        var outcome = executor.Create("Booking", Values(
            ("title", "Opening"), ("seats", 12m), ("fee", 40L),
            ("confirmed", 1L), ("token", "6f9619ff-8b86-d011-b42d-00c04fc964ff")));

        await Assert.That(outcome.Succeeded).IsTrue();
        var bag = outcome.Instance!.Bag;
        await Assert.That(bag["Seats"]).IsEqualTo(12L);
        await Assert.That(bag["Fee"]).IsEqualTo(40m);
        await Assert.That(bag["Confirmed"] is true).IsTrue();
        await Assert.That(bag["Token"]).IsEqualTo(Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff"));
    }

    [Test]
    [Arguments(9223372036854775808d, 9223372036854774784d, 9223372036854774784L)]
    [Arguments(9223372036854775808f, 9223370937343148032f, 9223370937343148032L)]
    public async Task Create_IntegralFloatingPointAtTwoToThe63_IsRefused_AndLargestRepresentableCoerces(
        object tooLarge, object representable, long expected) {
        var executor = ExecutorFor(Typed);
        Dictionary<string, object?> Booking(object seats) => Values(
            ("title", "x"), ("seats", seats), ("fee", 1m), ("confirmed", true),
            ("token", "6f9619ff-8b86-d011-b42d-00c04fc964ff"));

        await Assert.That(() => executor.Create("Booking", Booking(tooLarge)))
            .Throws<OverflowException>();
        await Assert.That(executor.Instances.Count).IsEqualTo(0);

        var outcome = executor.Create("Booking", Booking(representable));
        await Assert.That(outcome.Succeeded).IsTrue().Because(outcome.Error ?? "");
        await Assert.That(outcome.Instance!.Bag["Seats"]).IsEqualTo(expected);
    }

    [Test]
    public async Task Create_NonIntegralNumber_AndUnknownProperty_FailWithoutRegistering() {
        var executor = ExecutorFor(Typed);

        var fractional = executor.Create("Booking", Values(
            ("title", "x"), ("seats", 1.5m), ("fee", 1m), ("confirmed", true), ("token", "6f9619ff-8b86-d011-b42d-00c04fc964ff")));
        var unknown = executor.Create("Booking", Values(("nope", 1L)));

        await Assert.That(fractional.Succeeded).IsFalse();
        await Assert.That(fractional.Error).Contains("Number is integral");
        await Assert.That(unknown.Succeeded).IsFalse();
        await Assert.That(unknown.Error).Contains("Unknown property 'nope'");
        await Assert.That(executor.Instances.Count).IsEqualTo(0);
    }

    /// <summary>A declared property the initial stage's entry assigns has no Create slot, so the message
    /// names that stage instead of calling the property unknown (#636).</summary>
    [Test]
    public async Task Create_EntryAssignedProperty_NamesWhyItCannotBeSupplied() {
        var executor = ExecutorFor("""
            domain T
            Issue: entity {
              Title: Text length(1, 200)
              Points: Number range(0, 100) default(0)
              Backlog: stage {
                entry { assign Points to 0 }
                Go: action { transition to Todo }
              }
              Todo: stage { }
            }
            """);

        var outcome = executor.Create("Issue", Values(("Title", "T"), ("Points", 7L)));

        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Error).IsNotNull();
        await Assert.That(outcome.Error!).Contains("Property 'Points' for entity 'Issue'");
        await Assert.That(outcome.Error!).Contains("initial stage 'Backlog'");
        await Assert.That(outcome.Error!).Contains("cannot be supplied at create");
        await Assert.That(outcome.Error!).DoesNotContain("Unknown property");
        await Assert.That(executor.Instances.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Invoke_CoercesActionArguments() {
        var executor = ExecutorFor(Typed);
        var booking = executor.Create("Booking", Values(
            ("title", "x"), ("seats", 1L), ("fee", 1m), ("confirmed", false), ("token", "6f9619ff-8b86-d011-b42d-00c04fc964ff"))).Instance!;

        var outcome = executor.Invoke(booking, "Reschedule", Values(("token", "11111111-2222-3333-4444-555555555555"), ("seats", 3m)));

        await Assert.That(outcome.Succeeded).IsTrue();
        await Assert.That(booking.Bag["Token"]).IsEqualTo(Guid.Parse("11111111-2222-3333-4444-555555555555"));
        await Assert.That(booking.Bag["Seats"]).IsEqualTo(3L);

        var bad = executor.Invoke(booking, "Reschedule", Values(("token", "not a guid"), ("seats", 3L)));
        await Assert.That(bad.Succeeded).IsFalse();
        await Assert.That(bad.Error).Contains("expects Guid");
    }

    // ── created children, snapshot / rollback ────────────────────────────────

    private const string Parking = """
        domain Parking
        Permit: entity { Plate: Text unique }
        Lot: entity {
          Issued: Number default(0)
          permits: many Permit
          Issue: action {
            create in permits { Plate: "P1" }
            assign Issued to Issued + 1
          }
          IssueTwice: action {
            create in permits { Plate: "P2" }
            assign Issued to Issued + 1
            create in permits { Plate: "P2" }
          }
        }
        """;

    [Test]
    public async Task Invoke_CreateIn_DetectsAndRegistersCreatedChildren() {
        var executor = ExecutorFor(Parking);
        var lot = executor.Create("Lot", Values()).Instance!;

        var outcome = executor.Invoke(lot, "Issue");

        await Assert.That(outcome.Succeeded).IsTrue();
        await Assert.That(outcome.CreatedChildren.Count).IsEqualTo(1);
        var permit = outcome.CreatedChildren[0];
        await Assert.That(permit.EntityName).IsEqualTo("Permit");
        await Assert.That(permit.Bag["Plate"]).IsEqualTo("P1");
        await Assert.That(executor.TryGet(permit.Id, out var found)).IsTrue();
        await Assert.That(ReferenceEquals(found, permit)).IsTrue();
        await Assert.That(executor.IsLinked("permits", lot, permit)).IsTrue();
        await Assert.That(executor.LinkedTargets("permits", lot).Count).IsEqualTo(1);
        await Assert.That(executor.LinkedSources("permits", permit).Single().Id).IsEqualTo(lot.Id);
        await Assert.That(lot.Bag["Issued"]).IsEqualTo(1L);

        // The registered child is not reported again: the second run's own P1 collides.
        var again = executor.Invoke(lot, "Issue");
        await Assert.That(again.Succeeded).IsFalse();
        await Assert.That(executor.Instances.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Invoke_DiscardedBareCreate_IsStillAdoptedThroughBorn() {
        // Follow-up 3 (R-03a): a bare `create` that is neither linked nor returned reaches the
        // executor only through the heap's born instances, so it must still be registered.
        var executor = ExecutorFor("""
            domain Desk
            Ticket: entity { Subject: Text }
            Desk: entity {
              tickets: many Ticket
              Note: action {
                create Ticket { Subject: "loose" }
              }
            }
            """);
        var desk = executor.Create("Desk", Values()).Instance!;

        var outcome = executor.Invoke(desk, "Note");

        await Assert.That(outcome.Succeeded).IsTrue();
        await Assert.That(executor.Instances.Count).IsEqualTo(2);
        var ticket = executor.Instances.Single(i => i.EntityName == "Ticket");
        await Assert.That(ticket.Bag["Subject"]).IsEqualTo("loose");
        await Assert.That(executor.LinkedTargets("tickets", desk).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Invoke_ActionReturningEntity_ReturnsTheRegisteredChild() {
        var executor = ExecutorFor("""
            domain Desk
            Ticket: entity { Subject: Text }
            Desk: entity {
              tickets: many Ticket
              Open: action (subject: Text) -> Ticket {
                create in tickets { Subject: subject }
              }
            }
            """);
        var desk = executor.Create("Desk", Values()).Instance!;

        var outcome = executor.Invoke(desk, "Open", Values(("subject", "Printer")));

        await Assert.That(outcome.Succeeded).IsTrue();
        await Assert.That(outcome.CreatedChildren.Count).IsEqualTo(1);
        await Assert.That(outcome.Instance).IsNotNull();
        await Assert.That(ReferenceEquals(outcome.Instance, outcome.CreatedChildren[0])).IsTrue();
        await Assert.That(outcome.Instance!.Bag["Subject"]).IsEqualTo("Printer");
    }

    [Test]
    public async Task Invoke_RequiredFailure_ListsTheCurrentStageCopysPolicies() {
        // #945: the module dispatches the stage copy; the action the executor looks up
        // must be that copy, so its policy list is the one the failure reports. A Required
        // failure on a navigation is the one whose guard list reads the looked-up action's
        // policies. Since #936 an unlinked read is absent (so `require not SectionFull` holds),
        // and an invoke through the unlinked link is still Required.
        var executor = ExecutorFor("""
            domain EnrollSlice
            Section: entity {
              SeatsTaken: Number default(0)
              Touch: action { assign SeatsTaken to SeatsTaken + 1 }
            }
            Enrollment: entity {
              section: Section optional
              SectionFull: policy { section SeatsTaken >= 1 }
              Pending: stage {
                Confirm: action require not SectionFull {
                  invoke section.Touch
                  transition to Confirmed
                }
              }
              Confirmed: stage { }
              Confirm: action { }
            }
            """);
        var enrollment = executor.Create("Enrollment", Values()).Instance!;

        var blocked = executor.Invoke(enrollment, "Confirm");

        await Assert.That(blocked.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(blocked.Failure.ElementPath).IsEqualTo("Enrollment.section");
        await Assert.That(string.Join(",", blocked.FailedGuards)).IsEqualTo("not_SectionFull");
    }

    [Test]
    public async Task Invoke_FailureMidAction_RollsBackAssignsChildrenAndPort() {
        var executor = ExecutorFor(Parking);
        var lot = executor.Create("Lot", Values()).Instance!;

        var outcome = executor.Invoke(lot, "IssueTwice");

        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Failure!.Kind).IsEqualTo(FailureKind.Unique);
        await Assert.That(lot.Bag["Issued"]).IsEqualTo(0L);
        await Assert.That(((System.Collections.IList)lot.Bag["_permits"]!).Count).IsEqualTo(0);
        await Assert.That(executor.Instances.Count).IsEqualTo(1);
        await Assert.That(executor.Port.Exists("Parking.Permit", "Plate", "P2")).IsFalse();
    }

    // ── policies ─────────────────────────────────────────────────────────────

    private const string Orders = """
        domain Shop
        Order: entity { Total: Number }
        Customer: entity {
          Name: Text
          orders: many Order
          IsNamed: policy { Name is "Ada" }
          HasBigOrder: policy { any orders where Total > 100 }
        }
        """;

    [Test]
    public async Task EvaluatePolicy_ReadsPropertiesAndLinksFromTheBag() {
        var executor = ExecutorFor(Orders);
        var ada = executor.Create("Customer", Values(("Name", "Ada"))).Instance!;
        var bob = executor.Create("Customer", Values(("Name", "Bob"))).Instance!;
        var small = executor.Create("Order", Values(("Total", 5L))).Instance!;
        var big = executor.Create("Order", Values(("Total", 500L))).Instance!;

        await Assert.That(executor.EvaluatePolicy(ada, "IsNamed")).IsTrue();
        await Assert.That(executor.EvaluatePolicy(bob, "IsNamed")).IsFalse();
        await Assert.That(executor.EvaluatePolicy(ada, "HasBigOrder")).IsFalse();

        executor.Link("orders", ada, small);
        await Assert.That(executor.EvaluatePolicy(ada, "HasBigOrder")).IsFalse();
        executor.Link("orders", ada, big);
        await Assert.That(executor.EvaluatePolicy(ada, "HasBigOrder")).IsTrue();
        executor.Unlink("orders", ada, big);
        await Assert.That(executor.EvaluatePolicy(ada, "HasBigOrder")).IsFalse();
    }

    [Test]
    public async Task EvaluatePolicy_UnknownPolicy_FailsClosed() {
        var executor = ExecutorFor(Orders);
        var ada = executor.Create("Customer", Values(("Name", "Ada"))).Instance!;

        await Assert.That(() => executor.EvaluatePolicy(ada, "Missing"))
            .Throws<InvalidOperationException>();
    }

    // ── link / unlink ────────────────────────────────────────────────────────

    [Test]
    public async Task Link_Unlink_ToMany_IsIdempotentAndWritesTheCollectionField() {
        var executor = ExecutorFor(Orders);
        var ada = executor.Create("Customer", Values(("Name", "Ada"))).Instance!;
        var order = executor.Create("Order", Values(("Total", 5L))).Instance!;

        await Assert.That(executor.Link("orders", ada, order).Succeeded).IsTrue();
        await Assert.That(executor.Link("orders", ada, order).Succeeded).IsTrue();
        await Assert.That(((System.Collections.IList)ada.Bag["_orders"]!).Count).IsEqualTo(1);
        await Assert.That(executor.IsLinked("orders", ada, order)).IsTrue();

        await Assert.That(executor.Unlink("orders", ada, order).Succeeded).IsTrue();
        await Assert.That(executor.Unlink("orders", ada, order).Succeeded).IsTrue();
        await Assert.That(((System.Collections.IList)ada.Bag["_orders"]!).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Link_AlreadyLinkedPair_ReportsAlreadyLinked() {
        var executor = ExecutorFor(Orders);
        var ada = executor.Create("Customer", Values(("Name", "Ada"))).Instance!;
        var order = executor.Create("Order", Values(("Total", 5L))).Instance!;

        var first = executor.Link("orders", ada, order);
        var second = executor.Link("orders", ada, order);

        await Assert.That(first.Succeeded).IsTrue();
        await Assert.That(first.Change).IsEqualTo(LinkChange.Linked);
        await Assert.That(second.Succeeded).IsTrue();
        await Assert.That(second.Change).IsEqualTo(LinkChange.AlreadyLinked);
        await Assert.That(((System.Collections.IList)ada.Bag["_orders"]!).Count).IsEqualTo(1);

        var unlinked = executor.Unlink("orders", ada, order);
        var alreadyUnlinked = executor.Unlink("orders", ada, order);

        await Assert.That(unlinked.Succeeded).IsTrue();
        await Assert.That(unlinked.Change).IsEqualTo(LinkChange.Unlinked);
        await Assert.That(alreadyUnlinked.Succeeded).IsTrue();
        await Assert.That(alreadyUnlinked.Change).IsEqualTo(LinkChange.NotLinked);
        await Assert.That(((System.Collections.IList)ada.Bag["_orders"]!).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Link_UnknownRelationship_AndWrongTarget_Fail() {
        var executor = ExecutorFor(Orders);
        var ada = executor.Create("Customer", Values(("Name", "Ada"))).Instance!;
        var bob = executor.Create("Customer", Values(("Name", "Bob"))).Instance!;

        var unknown = executor.Link("nope", ada, bob);
        var wrong = executor.Link("orders", ada, bob);

        await Assert.That(unknown.Succeeded).IsFalse();
        await Assert.That(unknown.Error).Contains("not found");
        await Assert.That(unknown.Failure!.Kind).IsEqualTo(FailureKind.Argument);
        await Assert.That(unknown.Failure.ElementPath).IsEqualTo("Customer.nope");
        await Assert.That(unknown.Failure.Guard).IsNull();
        await Assert.That(wrong.Succeeded).IsFalse();
        await Assert.That(wrong.Error).Contains("not 'Customer'");
        await Assert.That(wrong.Failure!.Kind).IsEqualTo(FailureKind.Argument);
        await Assert.That(wrong.Failure.ElementPath).IsEqualTo("Customer.orders");
        await Assert.That(wrong.Failure.Guard).IsNull();
    }

    private const string RequiredLinks = """
        domain ReqUnlink
        ReqUnlinkPatron: entity { Name: Text }
        ReqUnlinkLoan: entity {
          Code: Text
          borrower: ReqUnlinkPatron
          reviewer: ReqUnlinkPatron optional
        }
        """;

    [Test]
    public async Task Unlink_RequiredToOne_IsRefused() {
        // L-15a: a required to-one is permanent through the host; an optional one still unlinks.
        var executor = ExecutorFor(RequiredLinks);
        var ada = executor.Create("ReqUnlinkPatron", Values(("Name", "Ada"))).Instance!;
        var loan = executor.Create("ReqUnlinkLoan", Values(("Code", "L1"), ("borrower", ada), ("reviewer", ada))).Instance!;

        var refused = executor.Unlink("borrower", loan, ada);
        await Assert.That(refused.Succeeded).IsFalse();
        await Assert.That(refused.Failure?.Kind).IsEqualTo(FailureKind.Link);
        await Assert.That(refused.Error).IsEqualTo(Relationship.RequiredUnlinkViolationMessage("borrower"));
        await Assert.That(ReferenceEquals(loan.Bag["Borrower"], ada.Bag)).IsTrue();

        await Assert.That(executor.Unlink("reviewer", loan, ada).Succeeded).IsTrue();
        await Assert.That(loan.Bag["Reviewer"]).IsNull();
    }

    private const string RequiredInverse = """
        domain RequiredInverse
        Parent: entity {
          Name: Text
          children: many Child
        }
        Child: entity {
          Name: Text
          parent: Parent via children
        }
        """;

    [Test]
    public async Task Unlink_CollectionWhosePairedInverseIsRequiredToOne_IsRefused() {
        var executor = ExecutorFor(RequiredInverse);
        var parent = executor.Create("Parent", Values(("Name", "p"))).Instance!;
        var child = executor.Create("Child", Values(("Name", "c"), ("parent", parent))).Instance!;
        await Assert.That(ReferenceEquals(child.Bag["Parent"], parent.Bag)).IsTrue();

        var refused = executor.Unlink("children", parent, child);

        await Assert.That(refused.Succeeded).IsFalse();
        await Assert.That(refused.Error).IsEqualTo(Relationship.RequiredUnlinkViolationMessage("parent"));
        await Assert.That(ReferenceEquals(child.Bag["Parent"], parent.Bag)).IsTrue();
    }

    private const string Passports = """
        domain Travel
        Profile: entity { Bio: Text }
        Passport: entity { Number: Text }
        Person: entity {
          Name: Text
          profile: one Profile optional
          passport: owned Passport optional
        }
        """;

    [Test]
    public async Task Link_SecondLinkOnToOneSource_IsRefused() {
        var executor = ExecutorFor(Passports);
        var person = executor.Create("Person", Values(("Name", "Ada"))).Instance!;
        var first = executor.Create("Profile", Values(("Bio", "a"))).Instance!;
        var second = executor.Create("Profile", Values(("Bio", "b"))).Instance!;

        await Assert.That(executor.Link("profile", person, first).Succeeded).IsTrue();
        var refused = executor.Link("profile", person, second);

        await Assert.That(refused.Succeeded).IsFalse();
        await Assert.That(refused.Error).IsEqualTo(Relationship.LinkViolationMessage("profile"));
        await Assert.That(ReferenceEquals(person.Bag["Profile"], first.Bag)).IsTrue();

        await Assert.That(executor.Unlink("profile", person, first).Succeeded).IsTrue();
        await Assert.That(person.Bag["Profile"]).IsNull();
        await Assert.That(executor.Link("profile", person, second).Succeeded).IsTrue();
    }

    private const string Folders = """
        domain Folders
        Entry: entity {
          Name: Text
          children: many owned Entry
          related: many Entry
        }
        """;

    [Test]
    public async Task Link_AnInstanceToItself_OverAnOwnedRelationship_IsRefused() {
        // #1001 (owner ruling): an instance cannot own itself.
        var executor = ExecutorFor(Folders);
        var docs = executor.Create("Entry", Values(("Name", "docs"))).Instance!;

        var refused = executor.Link("children", docs, docs);

        await Assert.That(refused.Succeeded).IsFalse();
        await Assert.That(refused.Error).IsEqualTo(Relationship.SelfOwnLinkViolationMessage("children"));
        await Assert.That(executor.IsLinked("children", docs, docs)).IsFalse();
    }

    [Test]
    public async Task Link_ACycle_AndANonOwningSelfLink_AreAccepted() {
        // #1001 (owner ruling): a cycle is a legitimate data structure; only owning oneself is refused.
        var executor = ExecutorFor(Folders);
        var a = executor.Create("Entry", Values(("Name", "a"))).Instance!;
        var b = executor.Create("Entry", Values(("Name", "b"))).Instance!;

        await Assert.That(executor.Link("children", a, b).Succeeded).IsTrue();
        await Assert.That(executor.Link("children", b, a).Succeeded).IsTrue();
        await Assert.That(executor.Link("related", a, a).Succeeded).IsTrue();
    }

    [Test]
    public async Task Unlink_LastOwnerOfOwnedTarget_IsRefused_ButASecondOwnerMayLeave() {
        var executor = ExecutorFor(Passports);
        var ada = executor.Create("Person", Values(("Name", "Ada"))).Instance!;
        var bob = executor.Create("Person", Values(("Name", "Bob"))).Instance!;
        var passport = executor.Create("Passport", Values(("Number", "N1"))).Instance!;

        executor.Link("passport", ada, passport);
        var refused = executor.Unlink("passport", ada, passport);
        await Assert.That(refused.Succeeded).IsFalse();
        await Assert.That(refused.Error).IsEqualTo(Relationship.UnlinkViolationMessage("passport"));
        await Assert.That(executor.IsLinked("passport", ada, passport)).IsTrue();

        executor.Link("passport", bob, passport);
        await Assert.That(executor.Unlink("passport", ada, passport).Succeeded).IsTrue();
        await Assert.That(executor.Unlink("passport", bob, passport).Succeeded).IsFalse();
    }

    // ── subscriber registry ──────────────────────────────────────────────────

    private const string Watch = """
        domain Watch
        Item: entity {
          Code: Text
          watcher: Watcher via items optional
          Draft: stage {
            Activate: action { transition to Active }
          }
          Active: stage { }
        }
        Watcher: entity {
          Hits: Number default(0)
          items: many Item
          when any items Active {
            assign Hits to Hits + 1
          }
        }
        """;

    [Test]
    public async Task Link_RegistersSubscriber_SoTheModuleNotifyBodyFansOut_UnlinkRemovesIt() {
        var executor = ExecutorFor(Watch);
        var watcher = executor.Create("Watcher", Values()).Instance!;
        var item = executor.Create("Item", Values(("Code", "I1"))).Instance!;
        var other = executor.Create("Item", Values(("Code", "I2"))).Instance!;

        executor.Link("items", watcher, item);
        executor.Link("items", watcher, other);
        executor.Unlink("items", watcher, other);

        await Assert.That(executor.Invoke(item, "Activate").Succeeded).IsTrue();
        await Assert.That(watcher.Bag["Hits"]).IsEqualTo(1L);

        await Assert.That(executor.Invoke(other, "Activate").Succeeded).IsTrue();
        await Assert.That(watcher.Bag["Hits"]).IsEqualTo(1L);
        await Assert.That(other.Bag.ContainsKey("_watcherItemsActiveSubscribers")).IsFalse();
    }

    // ── behaviours ported off the retired DEI suites (S13.4b) ──────────────

    [Test]
    public async Task Invoke_FailingRequire_ReturnsTheGuardNameInFailedGuards() {
        var executor = ExecutorFor("""
            domain Shop
            Person: entity {
              Age: Number
              IsAdult: policy { Age >= 18 }
              Draft: stage { }
              Active: stage { }
              Activate: action require IsAdult { transition to Active }
            }
            """);
        var minor = executor.Create("Person", Values(("Age", 10L))).Instance!;

        var blocked = executor.Invoke(minor, "Activate");

        await Assert.That(blocked.Succeeded).IsFalse();
        await Assert.That(blocked.FailedGuards).Contains("IsAdult");
        await Assert.That(blocked.Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(blocked.Failure.Guard).IsEqualTo("IsAdult");
        await Assert.That(Stage(minor)).IsEqualTo("Draft");
    }

    // ── typed outcome failure (X-01a) ────────────────────────────────────────

    private const string PolicyBlockDsl = """
        domain Shop
        Person: entity {
          Age: Number
          IsAdult: policy { Age >= 18 }
          Draft: stage { }
          Active: stage { }
          Activate: action require IsAdult { transition to Active }
        }
        """;

    private const string SectionDsl = """
        domain EnrollSlice
        Section: entity {
          SeatsTaken: Number default(0)
        }
        Enrollment: entity {
          section: Section optional
          SectionFull: policy { section SeatsTaken >= 1 }
          Pending: stage {
            Confirm: action require not SectionFull {
              transition to Confirmed
            }
          }
          Confirmed: stage { }
        }
        """;

    [Test]
    public async Task Invoke_PolicyBlocked_OutcomeFailureHasGuardKindAndElement() {
        var executor = ExecutorFor(PolicyBlockDsl);
        var minor = executor.Create("Person", Values(("Age", 10L))).Instance!;

        var blocked = executor.Invoke(minor, "Activate");

        await Assert.That(blocked.Succeeded).IsFalse();
        await Assert.That(blocked.Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(blocked.Failure.Guard).IsEqualTo("IsAdult");
        await Assert.That(blocked.Failure.ElementPath).IsEqualTo("Person.Activate");
        await Assert.That(Stage(minor)).IsEqualTo("Draft");
    }

    [Test]
    public async Task Create_DuplicateUnique_OutcomeFailureHasUniqueKindAndElementPath() {
        var executor = ExecutorFor(Unique);
        executor.Create("Widget", Values(("Code", "A")));
        var second = executor.Create("Widget", Values(("Code", "A")));

        await Assert.That(second.Succeeded).IsFalse();
        await Assert.That(second.Failure!.Kind).IsEqualTo(FailureKind.Unique);
        await Assert.That(second.Failure.ElementPath).IsEqualTo("Widget.Code");
        await Assert.That(executor.Instances.Count).IsEqualTo(1);
        await Assert.That(executor.Port.Exists("Lab.Widget", "Code", "A")).IsTrue();
    }

    [Test]
    public async Task Invoke_RequireNotOverUnlinkedHop_Runs() {
        // #936: `not (absent >= 1)` is true, so the unlinked hop no longer refuses the action.
        var executor = ExecutorFor(SectionDsl);
        var enrollment = executor.Create("Enrollment", Values()).Instance!;

        var result = executor.Invoke(enrollment, "Confirm");

        await Assert.That(result.Succeeded).IsTrue().Because(result.Error ?? "");
        await Assert.That(ModuleReads.Stage(enrollment)).IsEqualTo("Confirmed");
    }

    [Test]
    public async Task Invoke_RequireNot_PolicyBlocked_FailureGuardIsTheRealPolicyName() {
        var executor = ExecutorFor(SectionDsl);
        var section = executor.Create("Section", Values()).Instance!;
        var enrollment = executor.Create("Enrollment", Values()).Instance!;
        executor.Link("section", enrollment, section);
        section.Bag["SeatsTaken"] = 1L;

        var blocked = executor.Invoke(enrollment, "Confirm");

        await Assert.That(blocked.Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(blocked.Failure.Guard).IsEqualTo("SectionFull");
        await Assert.That(string.Join(",", blocked.FailedGuards)).IsEqualTo("SectionFull");
    }

    [Test]
    public async Task Invoke_StageGateFailure_FailedGuardsIsEmpty() {
        var executor = ExecutorFor("""
            domain Gate
            Item: entity {
              Draft: stage { Go: action { transition to Done } }
              Done: stage { }
            }
            """);
        var item = executor.Create("Item", Values()).Instance!;
        await Assert.That(executor.Invoke(item, "Go").Succeeded).IsTrue();

        var again = executor.Invoke(item, "Go");

        await Assert.That(again.Succeeded).IsFalse();
        await Assert.That(again.Failure!.Kind).IsEqualTo(FailureKind.Stage);
        await Assert.That(again.Failure.Guard).IsNotNull();
        await Assert.That(again.FailedGuards.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Invoke_MultiHopPathPrefix_SecondHopUnlinked_ListsActionPolicies() {
        var executor = ExecutorFor("""
            domain IssueSlice
            Engineer: entity { team: Team optional }
            Team: entity { TeamName: Text }
            Issue: entity {
              reporter: Engineer optional
              FromBlueTeam: policy { reporter team TeamName is "Blue" }
              Open: stage {
                Escalate: action require FromBlueTeam { transition to Closed }
              }
              Closed: stage { }
            }
            """);
        var engineer = executor.Create("Engineer", Values()).Instance!;
        var issue = executor.Create("Issue", Values()).Instance!;
        executor.Link("reporter", issue, engineer);

        var blocked = executor.Invoke(issue, "Escalate");

        await Assert.That(blocked.Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(blocked.Failure.ElementPath).IsEqualTo("Issue.Escalate");
        await Assert.That(blocked.Failure.Guard).IsEqualTo("FromBlueTeam");
        await Assert.That(blocked.FailedGuards).Contains("FromBlueTeam");
    }

    private const string InvokeUnlinkedGuardedDsl = """
        domain Lab
        Child: entity { Poke: action { } }
        Parent: entity {
          Armed: Boolean default(true)
          Ready: policy { Armed is true }
          kid: Child optional
          Go: action require Ready { invoke kid.Poke }
        }
        """;

    [Test]
    public async Task Invoke_InvokeUnlinked_FailedGuardsListsTheActionPolicies() {
        var executor = ExecutorFor(InvokeUnlinkedGuardedDsl);
        var parent = executor.Create("Parent", Values()).Instance!;

        var blocked = executor.Invoke(parent, "Go");

        await Assert.That(blocked.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(blocked.Failure.ElementPath).IsEqualTo("Parent.kid");
        await Assert.That(blocked.Failure.Guard).IsNull();
        await Assert.That(string.Join(",", blocked.FailedGuards)).IsEqualTo("Ready");
    }

    private const string RewrappedRequiredDsl = """
        domain Lab
        Owner: entity { Flag: Boolean default(true) }
        Child: entity {
          owner: Owner optional
          OwnerFlagged: policy { owner Flag is true }
          Poke: action require OwnerFlagged { }
        }
        Parent: entity {
          Armed: Boolean default(true)
          Ready: policy { Armed is true }
          kid: Child optional
          AddKid: action { create in kid { } }
          Go: action require Ready { invoke kid.Poke }
        }
        """;

    /// <summary>
    /// X-01b ruling (a): a callee's path-prefix <c>Required</c>, rewrapped through <c>At</c> into a path
    /// of more than two segments, projects <c>[]</c>. The caller's policies did not fail; the old text
    /// parser listed them only because the callee's message contained the linked-target phrase.
    /// </summary>
    [Test]
    public async Task Invoke_RewrappedCalleeRequired_ProjectsNoGuards() {
        var executor = ExecutorFor(RewrappedRequiredDsl);
        var parent = executor.Create("Parent", Values()).Instance!;
        await Assert.That(executor.Invoke(parent, "AddKid").Succeeded).IsTrue();

        var blocked = executor.Invoke(parent, "Go");

        await Assert.That(blocked.Succeeded).IsFalse();
        await Assert.That(blocked.Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(blocked.Failure.ElementPath).IsEqualTo("Parent.Go.Child.Poke");
        await Assert.That(blocked.Failure.Guard).IsEqualTo("OwnerFlagged");
        await Assert.That(blocked.FailedGuards.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Invoke_PolicyFailureWithoutGuard_ProjectsNoGuards() {
        var domain = StorageDomain.Lowered(PolicyBlockDsl);
        var executor = new ModuleInstanceExecutor(domain);
        var person = executor.Create("Person", Values(("Age", 30L))).Instance!;
        ReplaceBody(domain, "Person", "Activate", FailureBody("Policy", "blocked", "Person.Activate"));

        var blocked = executor.Invoke(person, "Activate");

        await Assert.That(blocked.Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(blocked.Failure.Guard).IsNull();
        await Assert.That(blocked.FailedGuards.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Invoke_RequiredOutsideANavigationPath_ProjectsNoGuards() {
        var domain = StorageDomain.Lowered(PolicyBlockDsl);
        var executor = new ModuleInstanceExecutor(domain);
        var person = executor.Create("Person", Values(("Age", 30L))).Instance!;
        ReplaceBody(domain, "Person", "Activate", FailureBody("Required", "'Age' is required.", "Person.Age"));

        var blocked = executor.Invoke(person, "Activate");

        await Assert.That(blocked.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(blocked.Failure.ElementPath).IsEqualTo("Person.Age");
        await Assert.That(blocked.FailedGuards.Count).IsEqualTo(0);
    }

    /// <summary>A lowered failure body over the module's own <c>Poly.Runtime.DomainResult</c> support types.</summary>
    private static Node FailureBody(string kind, string message, string path) =>
        new Return(new Invoke(
            new Member(new NamedTypeReference("DomainResult"), "Failure"),
            new Invoke(
                new Member(new TypeReference("Poly.Runtime.DomainFailure"), kind),
                new Constant(message),
                new Constant(path))));

    /// <summary>Swaps one module method's body in the domain's cached module, the seam a fixed typed failure needs.</summary>
    private static void ReplaceBody(Domain domain, string entity, string method, Node body) {
        RuntimeAnalysisCache.TryGetModule(domain, out var module);
        RuntimeAnalysisCache.ReplaceModule(domain, [.. module.Select(t => t.Name != entity ? t : t with {
            Methods = [.. t.Methods!.Select(m => m.Name == method ? m with { Body = body } : m)],
        })]);
    }

    private const string OwnedKidDsl = """
        domain Lab
        Child: entity { Name: Text }
        Parent: entity { kid: owned Child optional }
        """;

    [Test]
    public async Task Link_SecondOwnerOfOwnedTarget_FailureIsLinkKindWithTheEntityPath() {
        var executor = ExecutorFor(OwnedKidDsl);
        var parent = executor.Create("Parent", Values()).Instance!;
        var first = executor.Create("Child", Values(("Name", "a"))).Instance!;
        var second = executor.Create("Child", Values(("Name", "b"))).Instance!;
        await Assert.That(executor.Link("kid", parent, first).Succeeded).IsTrue();

        var refused = executor.Link("kid", parent, second);

        await Assert.That(refused.Succeeded).IsFalse();
        await Assert.That(refused.Failure!.Kind).IsEqualTo(FailureKind.Link);
        await Assert.That(refused.Failure.ElementPath).IsEqualTo("Parent.kid");
        await Assert.That(refused.Failure.Guard).IsNull();
        await Assert.That(refused.Error).IsEqualTo(Relationship.LinkViolationMessage("kid"));
    }

    [Test]
    public async Task Unlink_LastOwnerOfOwnedTarget_FailureIsLinkKindWithTheEntityPath() {
        var executor = ExecutorFor(OwnedKidDsl);
        var parent = executor.Create("Parent", Values()).Instance!;
        var kid = executor.Create("Child", Values(("Name", "a"))).Instance!;
        await Assert.That(executor.Link("kid", parent, kid).Succeeded).IsTrue();

        var refused = executor.Unlink("kid", parent, kid);

        await Assert.That(refused.Succeeded).IsFalse();
        await Assert.That(refused.Failure!.Kind).IsEqualTo(FailureKind.Link);
        await Assert.That(refused.Failure.ElementPath).IsEqualTo("Parent.kid");
        await Assert.That(refused.Failure.Guard).IsNull();
        await Assert.That(refused.Error).IsEqualTo(Relationship.UnlinkViolationMessage("kid"));
    }

    [Test]
    public async Task Invoke_AutomaticStageReentry_ThrowsAlreadyEnteredInThisChain() {
        // The module bounds automatic transitions with a per-trigger set, not
        // DomainEntityInstance.MaxTransitionDepth or its depth message.
        var executor = ExecutorFor("""
            domain Loop
            Item: entity {
              Flag: Boolean default(true)
              Draft: stage {
                Go: action { transition to A }
              }
              A: stage {
                entry { if (Flag is true) { transition to B } }
              }
              B: stage {
                entry { if (Flag is true) { transition to A } }
              }
            }
            """);
        var item = executor.Create("Item", Values()).Instance!;

        var thrown = await Assert.That(() => executor.Invoke(item, "Go"))
            .Throws<InvalidOperationException>();

        await Assert.That(thrown!.Message).Contains("already entered in this chain");
        await Assert.That(thrown.Message).Contains("A");
        await Assert.That(Stage(item)).IsEqualTo("Draft");
    }

    [Test]
    public async Task Invoke_NotifyCascade_ExceedsMaxDepth_ReturnsCascadeFailure() {
        var executor = ExecutorFor("""
            domain Cycle
            A: entity {
              Draft: stage { }
              Active: stage { }
              Go: action { transition to Active }
              seesB: one B via seesA optional
              when seesB Active { transition to Active }
            }
            B: entity {
              Draft: stage { }
              Active: stage { }
              seesA: one A optional
              when seesA Active { transition to Active }
            }
            """);
        var a = executor.Create("A", Values()).Instance!;
        var b = executor.Create("B", Values()).Instance!;
        executor.Link("seesB", a, b);
        executor.Link("seesA", b, a);

        var outcome = executor.Invoke(a, "Go");

        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Failure!.Kind).IsEqualTo(FailureKind.Cascade);
        await Assert.That(outcome.Failure.Message).Contains("Subscription cascade");
        await Assert.That(outcome.Failure.Message).Contains("16");
        await Assert.That(outcome.Failure.Message).Contains("subscription cycle limit");
        await Assert.That(Stage(a)).IsEqualTo("Draft");
        await Assert.That(Stage(b)).IsEqualTo("Draft");
    }

    [Test]
    public async Task Invoke_ForEachFailure_RollsBackEarlierTargets() {
        var executor = ExecutorFor("""
            domain Shop
            Line: entity {
              Qty: Number
              IsPositive: policy { Qty > 0 }
              Mark: action (amount: Number) require IsPositive {
                assign Qty to amount
              }
            }
            Order: entity {
              Note: Text optional
              lines: many Line
              Run: action {
                for lines as item invoke item.Mark(amount: 100)
                assign Note to "done"
              }
            }
            """);
        var order = executor.Create("Order", Values()).Instance!;
        var good = executor.Create("Line", Values(("Qty", 5L))).Instance!;
        var bad = executor.Create("Line", Values(("Qty", 0L))).Instance!;
        executor.Link("lines", order, good);
        executor.Link("lines", order, bad);

        var outcome = executor.Invoke(order, "Run");

        await Assert.That(ReferenceEquals(((System.Collections.IList)order.Bag["_lines"]!)[0], good.Bag)).IsTrue();
        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Failure!.Kind).IsEqualTo(FailureKind.Policy);
        await Assert.That(outcome.Failure.Guard).IsEqualTo("IsPositive");
        await Assert.That(good.Bag["Qty"]).IsEqualTo(5L);
        await Assert.That(bad.Bag["Qty"]).IsEqualTo(0L);
        await Assert.That(order.Bag["Note"]).IsNull();
    }

    [Test]
    public async Task Invoke_OnEntryConstraintThrow_RollsBackStageAndSkipsNotify() {
        var executor = ExecutorFor("""
            domain Lab
            Widget: entity {
              Score: Number range(1, 10) default(5)
              Bump: Number default(100)
              watcher: Watcher via widgets optional
              Draft: stage {
                Go: action { transition to Active }
              }
              Active: stage {
                entry { assign Score to Bump }
              }
            }
            Watcher: entity {
              Hits: Number default(0)
              widgets: many Widget
              when widgets Active {
                assign Hits to Hits + 1
              }
            }
            """);
        var widget = executor.Create("Widget", Values()).Instance!;
        var watcher = executor.Create("Watcher", Values()).Instance!;
        executor.Link("widgets", watcher, widget);

        // Inlined into an action, the range check is a DomainResult failure, not a
        // throw. The executor rolls the transition back; the subscriber never runs.
        var outcome = executor.Invoke(widget, "Go");

        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Failure!.Kind).IsEqualTo(FailureKind.Range);
        await Assert.That(outcome.Failure.ElementPath).IsEqualTo("Widget.Score");
        await Assert.That(Stage(widget)).IsEqualTo("Draft");
        await Assert.That(widget.Bag["Score"]).IsEqualTo(5L);
        await Assert.That(watcher.Bag["Hits"]).IsEqualTo(0L);
    }

    [Test]
    public async Task Create_WithEntityIdCollection_ResolvesIdsToBagsAndRegistersSubscribers() {
        var executor = ExecutorFor(Watch);
        var item = executor.Create("Item", Values(("Code", "I1"))).Instance!;

        var watcher = executor.Create("Watcher", Values(("items", new List<object?> { item.Id }))).Instance!;

        await Assert.That(executor.IsLinked("items", watcher, item)).IsTrue();
        executor.Invoke(item, "Activate");
        await Assert.That(watcher.Bag["Hits"]).IsEqualTo(1L);

        var missing = executor.Create("Watcher", Values(("items", new List<object?> { "no-such-id" })));
        await Assert.That(missing.Succeeded).IsFalse();
        await Assert.That(missing.Error).Contains("not found");
    }

    /// <summary>L-08b: on the create door an explicit null is the absence of a value, so a defaulted property takes its default.</summary>
    [Test]
    public async Task Create_ExplicitNullForDefaultedNumber_GetsDefault() {
        var executor = ExecutorFor("""
            domain Shop
            Item: entity {
              Name: Text
              Qty: Number default(5)
            }
            """);

        var outcome = executor.Create("Item", Values(("Name", "a"), ("Qty", null)));

        await Assert.That(outcome.Succeeded).IsTrue().Because(outcome.Error ?? "");
        await Assert.That(outcome.Instance!.Bag["Qty"]).IsEqualTo(5L);
    }

    /// <summary>The issue's second symptom: a <c>create in</c> initializer for a unique Number child, written
    /// as a literal and through a parameter, runs and records the key (#493).</summary>
    [Test]
    public async Task CreateIn_UniqueNumberChild_LiteralAndParameter_RecordsTheKey() {
        var literal = ExecutorFor("""
            domain M
            Visit: entity { K: Number unique }
            Doc: entity {
              Seen: many Visit
              Go: action { create in Seen { K: 1 } }
            }
            """);
        var doc = literal.Create("Doc", Values());
        var literalOutcome = literal.Invoke(doc.Instance!, "Go");

        var parameter = ExecutorFor("""
            domain M
            Visit: entity { K: Number unique }
            Doc: entity {
              Seen: many Visit
              Go: action (n: Number) { create in Seen { K: n } }
            }
            """);
        var doc2 = parameter.Create("Doc", Values());
        var parameterOutcome = parameter.Invoke(doc2.Instance!, "Go", Values(("n", 2L)));

        await Assert.That(literalOutcome.Succeeded).IsTrue().Because(literalOutcome.Error ?? "");
        await Assert.That(literal.Port.Exists("M.Visit", "K", "1")).IsTrue();
        await Assert.That(parameterOutcome.Succeeded).IsTrue().Because(parameterOutcome.Error ?? "");
        await Assert.That(parameter.Port.Exists("M.Visit", "K", "2")).IsTrue();
    }

    private static ModuleInstanceExecutor ExecutorFor(string poly) =>
        new(StorageDomain.Lowered(poly));

    private static Dictionary<string, object?> Values(params (string Name, object? Value)[] values) =>
        values.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);

    private static string? Stage(ModuleInstance instance) =>
        instance.Bag.TryGetValue("CurrentStage", out var stage) && stage is not null
            ? Convert.ToString(stage, System.Globalization.CultureInfo.InvariantCulture)
            : null;

    /// <summary>Analyzed domain with the storage library loaded and the module cached.</summary>


    // A non-port value supplied under the implied storage-port parameter must not reach the VM as the port.
    [Test]
    public async Task Invoke_NonPortValueForImpliedPort_DoesNotReachTheVm() {
        var (_, _, exec) = EvolvedDomain.Executable("""
            domain U
            Tag: entity {
              Code: Text unique
              N: Number default(0)
              Rename: action (code: Text, n: Number) {
                assign Code to code
                assign N to n
              }
            }
            """);
        var tag = exec.Create("Tag", new Dictionary<string, object?> { ["Code"] = "a" });
        await Assert.That(tag.Succeeded).IsTrue();
        Exception? thrown = null;
        Poly.DomainModeling.Runtime.ModuleOutcome? outcome = null;
        try {
            outcome = exec.Invoke(tag.Instance!, "Rename",
                new Dictionary<string, object?> { ["code"] = "b", ["n"] = 1L, ["db"] = "junk" });
        }
        catch (Exception e) { thrown = e; }
        await Assert.That(thrown).IsNull().Because(thrown?.ToString() ?? "");
        await Assert.That(outcome).IsNotNull();
        await Assert.That(outcome!.Succeeded).IsTrue().Because(outcome.Error ?? "");
    }

    [Test]
    public async Task Create_UnknownEntity_FailsWithTypedArgumentAndNullPath() {
        var executor = ExecutorFor("""
            domain M
            Widget: entity { Code: Text }
            """);

        var outcome = executor.Create("NoSuch", Values());

        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Failure!.Kind).IsEqualTo(FailureKind.Argument);
        await Assert.That(outcome.Failure.ElementPath).IsNull();
        await Assert.That(outcome.Failure.Guard).IsNull();
        await Assert.That(outcome.Failure.Message).IsNotEmpty();
    }

    [Test]
    public async Task Create_WrongTypedAndUnknownProperty_FailWithArgumentKindAndPropertyPath() {
        var executor = ExecutorFor("""
            domain M
            Widget: entity { N: Number }
            """);

        var wrongType = executor.Create("Widget", Values(("N", "not-a-number")));
        var unknown = executor.Create("Widget", Values(("N", 1L), ("Bogus", 2L)));

        await Assert.That(wrongType.Succeeded).IsFalse();
        await Assert.That(wrongType.Failure!.Kind).IsEqualTo(FailureKind.Argument);
        await Assert.That(wrongType.Failure.ElementPath).IsEqualTo("Widget.N");
        await Assert.That(unknown.Succeeded).IsFalse();
        await Assert.That(unknown.Failure!.Kind).IsEqualTo(FailureKind.Argument);
        await Assert.That(unknown.Failure.ElementPath).IsEqualTo("Widget.Bogus");
    }

    [Test]
    public async Task Invoke_WrongEntityArgument_FailsWithArgumentKindAndActionPath() {
        var executor = ExecutorFor("""
            domain M
            Child: entity { Name: Text }
            Parent: entity {
              N: Number default(0)
              Take: action (c: Child, n: Number) {
                assign N to n
              }
            }
            """);
        var parent = executor.Create("Parent", Values()).Instance!;

        var outcome = executor.Invoke(parent, "Take", Values(("c", "missing-id"), ("n", 1L)));

        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Failure!.Kind).IsEqualTo(FailureKind.Argument);
        await Assert.That(outcome.Failure.ElementPath).IsEqualTo("Parent.Take");
        await Assert.That(outcome.Failure.Guard).IsNull();
    }

    [Test]
    public async Task Invoke_ForeignInstance_FailsWithTypedArgumentAndNullPath() {
        var domain = StorageDomain.Lowered("""
            domain M
            Widget: entity {
              N: Number default(0)
              Go: action { assign N to N + 1 }
            }
            """);
        var executor = new ModuleInstanceExecutor(domain);
        var other = new ModuleInstanceExecutor(domain);
        var foreign = other.Create("Widget", Values()).Instance!;

        var outcome = executor.Invoke(foreign, "Go");

        await Assert.That(outcome.Succeeded).IsFalse();
        await Assert.That(outcome.Failure!.Kind).IsEqualTo(FailureKind.Argument);
        await Assert.That(outcome.Failure.ElementPath).IsNull();
    }

    [Test]
    public async Task SetPropertyAndTryEvaluatePolicy_ForeignInstance_ThrowPublicArgumentException() {
        var domain = StorageDomain.Lowered("""
            domain M
            Widget: entity {
              N: Number default(1)
              Positive: policy { N > 0 }
            }
            """);
        var executor = new ModuleInstanceExecutor(domain);
        var other = new ModuleInstanceExecutor(domain);
        var foreign = other.Create("Widget", Values()).Instance!;

        var setError = Assert.Throws<ArgumentException>(() => executor.SetProperty(foreign, "N", 2L));
        var tryError = Assert.Throws<ArgumentException>(() => executor.TryEvaluatePolicy(foreign, "Positive"));
        var evaluateError = Assert.Throws<ArgumentException>(() => executor.EvaluatePolicy(foreign, "Positive"));

        await Assert.That(setError).IsTypeOf<ArgumentException>();
        await Assert.That(setError!.ParamName).IsEqualTo("instance");
        await Assert.That(tryError).IsTypeOf<ArgumentException>();
        await Assert.That(tryError!.ParamName).IsEqualTo("instance");
        await Assert.That(evaluateError).IsTypeOf<ArgumentException>();
        await Assert.That(evaluateError!.ParamName).IsEqualTo("instance");
        await Assert.That(setError.GetType().Name).IsNotEqualTo("HostException");
    }

    // A VM support bag (DomainResult {Error}) left on the heap must not be adopted as an instance of an
    // entity that happens to declare a property named like its keys.
    [Test]
    public async Task Invoke_EntityWithErrorProperty_RegistersNoPhantomInstance() {
        var (_, _, exec) = EvolvedDomain.Executable("""
            domain J
            Job: entity {
              Error: Text optional
              N: Number default(0)
              Bump: action { assign N to N + 1 }
            }
            """);
        var job = exec.Create("Job", new Dictionary<string, object?>());
        await Assert.That(job.Succeeded).IsTrue();
        await Assert.That(exec.Instances.Count).IsEqualTo(1);
        var bumped = exec.Invoke(job.Instance!, "Bump", null);
        await Assert.That(bumped.Succeeded).IsTrue();
        await Assert.That(bumped.CreatedChildren.Count).IsEqualTo(0);
        await Assert.That(exec.Instances.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Invoke_EntityWithDomainFailureShape_RegistersNoPhantomInstance() {
        const string dsl = """
            domain J
            Job: entity {
              Kind: Text optional
              Message: Text optional
              ElementPath: Text optional
              Guard: Text optional
              N: Number default(0)
              Bump: action { assign N to N + 1 }
            }
            """;
        var domain = StorageDomain.Lowered(dsl);
        var failure = new Variable("__df");
        ReplaceBody(domain, "Job", "Bump", new Block([
            new Assignment(failure, new Invoke(
                new Member(new TypeReference("Poly.Runtime.DomainFailure"), "Required"),
                new Constant("a message"), new Constant("Job.N"))),
            new Return(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"))),
        ], [failure]));
        var exec = new ModuleInstanceExecutor(domain);
        var job = exec.Create("Job", new Dictionary<string, object?>());
        await Assert.That(job.Succeeded).IsTrue();
        await Assert.That(exec.Instances.Count).IsEqualTo(1);

        var bumped = exec.Invoke(job.Instance!, "Bump", null);

        await Assert.That(bumped.Succeeded).IsTrue();
        await Assert.That(bumped.CreatedChildren.Count).IsEqualTo(0);
        await Assert.That(exec.Instances.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Invoke_EntityWithCreatedInstanceShape_RegistersNoPhantomInstance() {
        const string dsl = """
            domain J
            Job: entity {
              Instance: Text optional
              Entity: Text optional
              kids: many Kid
              Make: action { create in kids { Name: "k" } }
            }
            Kid: entity { Name: Text }
            """;
        var (_, _, exec) = EvolvedDomain.Executable(dsl);
        var job = exec.Create("Job", new Dictionary<string, object?>());
        await Assert.That(job.Succeeded).IsTrue();

        var made = exec.Invoke(job.Instance!, "Make", null);

        await Assert.That(made.Succeeded).IsTrue();
        await Assert.That(made.CreatedChildren.Count).IsEqualTo(1);
        await Assert.That(exec.Instances.Select(i => i.EntityName).Order(StringComparer.Ordinal).ToArray())
            .IsEquivalentTo(["Job", "Kid"]);
    }
}