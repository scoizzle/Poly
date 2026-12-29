using Poly.DomainModeling.Lowering;
using System.Collections;
using System.Reflection;

using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.Grammar;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// L-03c (#683; #565, #567, #568): a failed action leaves no trace on either host. The module touches every entity at
/// the entry of each mutator (the action wrapper, a handler, <c>Attach*</c>, <c>Register*Subscriber</c>), so its action
/// scope restores the action's own writes, a callee's writes on another entity, a handler's writes on the subscriber,
/// and a child left in a peer's collection or registry.
/// </summary>
/// <remarks>
/// Every row runs one scenario twice on one compiled module. Each run asserts three things about the failing step,
/// which is the scenario's last: the two hosts agree on every step, including the whole instance graph
/// (<see cref="GraphState"/>); on each host the graph after the failed step equals the graph before it, rendered against
/// the table taken before it, so a child the step left behind shows as an orphan; and the second run is the scope-only
/// oracle, where the simulator runs the failing step with no executor transaction
/// (<see cref="ParitySide.InvokeScopeOnly"/>), so only the module's action scope can restore what it touched.
/// </remarks>
public class AtomicityParityTests {
    private static (string Cs, Assembly Assembly) Print(string dsl, string assemblyName) {
        var module = PrintedModule.For(dsl);
        return (module.Cs, module.Assembly.Value);
    }

    internal delegate void Steps(ParitySide side, Action<string, (string Name, object? Value)[]> fail);

    /// <summary>The failure outcome parity assertions. Earlier steps compare whole outcomes; on the failing
    /// final step the simulator still rolls its bag back, while the printed plain POCO keeps in-memory partial
    /// mutations (the caller discards its scoped DbContext, proven in HandlerUnitOfWorkIntegrationTests).</summary>
    internal static async Task<(IReadOnlyList<ParityOutcome> Simulate, IReadOnlyList<ParityOutcome> Printed)> AssertRollsBack(
        string dsl, string assemblyName, Steps steps) {
        var scenario = ParityScenario.FromDsl(dsl, assemblyName, recordGraph: true);
        var run = scenario.Run(side => steps(side, (action, args) => side.Invoke(action, args)));
        var last = run.Simulate.Count - 1;
        var differences = string.Join("\n", ParityScenario.DifferenceSet(run.Simulate, run.Printed)
            .Where(difference => !(difference.Index == last
                && (difference.Field == "graph" || difference.Field.StartsWith("state:", StringComparison.Ordinal))))
            .Select(difference => difference.ToString()));
        await Assert.That(differences.Length == 0).IsTrue()
            .Because($"the hosts agree on failure outcomes and earlier steps:\n{differences}");
        foreach (var (host, outcomes) in new[] { ("simulate", run.Simulate), ("printed", run.Printed) }) {
            var failed = outcomes[^1];
            await Assert.That(failed.Success).IsFalse().Because($"{host}: the last step is the failing one");
        }
        var simulatedFailed = run.Simulate[^1];
        await Assert.That(simulatedFailed.GraphAfter == simulatedFailed.GraphBefore).IsTrue()
            .Because($"simulate: the failed step '{simulatedFailed.Step}' left no trace:\nbefore:\n{simulatedFailed.GraphBefore}after:\n{simulatedFailed.GraphAfter}");
        return run;
    }

    // ── the row's two reds ──────────────────────────────────────────────

    private const string SettleDsl = """
        domain Library
        MemberStatus: enum { Active, Suspended }

        Member: entity {
          Status: MemberStatus default(Active)
          FineBalance: Number range(0, 100000) default(0)
          Settle: action (amount: Number) {
            assign Status to Suspended
            assign FineBalance to (FineBalance - amount)
          }
        }
        """;

    // #565, verbatim.
    [Test]
    public async Task MultiAssign_WhenLaterAssignBreaksRange_LeavesStateUnchanged() {
        var (simulate, _) = await AssertRollsBack(SettleDsl, "AtomicitySettle", (side, fail) => {
            side.Create("Member");
            fail("Settle", [("amount", 10L)]);
        });

        await Assert.That(simulate[^1].FailureKind).IsEqualTo("Range");
        await Assert.That(simulate[^1].State["Status"]).IsEqualTo("Active");
    }

    private const string PractDsl = """
        domain Min2

        Pract: entity {
          Name: Text length(1, 80)
          Booked: Number default(0) range(0, 2)
          appts: many Appt
          Book: action (key: Text) {
            create in appts { Key: key }
            assign Booked to Booked + 1
          }
        }

        Appt: entity {
          Key: Text
        }
        """;

    // #568, verbatim: the third Book fails and leaves two appointments.
    [Test]
    public async Task CreateIn_WhenLaterAssignFails_DoesNotAppendChild() {
        var (simulate, _) = await AssertRollsBack(PractDsl, "AtomicityPract", (side, fail) => {
            side.Create("Pract", ("Name", "Dr"));
            side.Invoke("Book", ("key", "k0"));
            side.Invoke("Book", ("key", "k1"));
            fail("Book", [("key", "k2")]);
        });

        await Assert.That(simulate[^1].State["appts"]).IsEqualTo("2");
        await Assert.That(simulate[^1].State["Booked"]).IsEqualTo("2");
    }

    // ── #567 ───────────────────────────────────────────────────────────

    // #567's one DSL, verbatim: the child create is validated last, after the two assigns.
    private const string AcctDsl = """
        domain AuditA
        Acct: entity {
          Balance: Decimal range(-5000, 100)
          Count: Number range(0, 1) default(0)
          entries: many owned Entry
          Open: stage {
            Dep: action (amount: Decimal) {
              assign Balance to Balance + amount
              assign Count to Count + 1
              create in entries { Amount: amount }
            }
          }
        }
        Entry: entity { Amount: Decimal range(0.01, 100) }
        """;

    [Test]
    public async Task Dep_WhenTheChildCreateFailsLast_LeavesBalanceAndCount() {
        var (simulate, _) = await AssertRollsBack(AcctDsl, "AtomicityDep", (side, fail) => {
            side.Create("Acct", ("Balance", 10m));
            fail("Dep", [("amount", -5m)]);
        });

        await Assert.That(simulate[^1].State["Balance"]).IsEqualTo("10");
        await Assert.That(simulate[^1].State["Count"]).IsEqualTo("0");
        await Assert.That(simulate[^1].State["entries"]).IsEqualTo("0");
    }

    // #567's bank cases are described in prose only; these DSLs are reconstructed from it.
    private const string BankDsl = """
        domain Bank
        Account: entity {
          Balance: Decimal range(0, 100000)
          accruals: many Accrual
          Open: stage {
            Withdraw: action (amount: Decimal) { assign Balance to Balance - amount }
            Deposit: action (amount: Decimal) { assign Balance to Balance + amount }
            Freeze: action { transition to Frozen }
            Accrue: action (amount: Decimal) {
              create in accruals { Amount: amount }
              assign Balance to Balance + amount
            }
          }
          Frozen: stage { }
        }
        Accrual: entity { Amount: Decimal }
        Transfer: entity {
          Amount: Decimal
          source: Account
          target: Account optional
          Pending: stage {
            Settle: action {
              invoke source.Withdraw(amount: Amount)
              invoke target.Deposit(amount: Amount)
              transition to Done
            }
          }
          Done: stage { }
        }
        Customer: entity {
          Name: Text
          accounts: many Account
          FreezeAll: action { for accounts as a invoke a.Freeze }
        }
        """;

    // Reconstructed: Settle to a frozen target debits the source on the generated C# today.
    [Test]
    public async Task Settle_WhenTheTargetIsFrozen_RestoresTheDebitedSource() {
        var (simulate, _) = await AssertRollsBack(BankDsl, "AtomicitySettleFrozen", (side, fail) => {
            var source = side.Create("Account", ("Balance", 1000m));
            var target = side.Create("Account", ("Balance", 0m));
            side.Use(target);
            side.Invoke("Freeze");
            side.Create("Transfer", ("Amount", 100m), ("source", source), ("target", target));
            fail("Settle", []);
        });

        await Assert.That(simulate[^1].FailureKind).IsEqualTo("Stage");
        await Assert.That(simulate[^1].State["Stage"]).IsEqualTo("Pending");
    }

    // Reconstructed: Settle with no target debits the source, then fails on the missing link.
    [Test]
    public async Task Settle_WhenTheTargetIsMissing_RestoresTheDebitedSource() {
        await AssertRollsBack(BankDsl, "AtomicitySettleNull", (side, fail) => {
            var source = side.Create("Account", ("Balance", 1000m));
            side.Create("Transfer", ("Amount", 100m), ("source", source));
            fail("Settle", []);
        });
    }

    // Reconstructed: FreezeAll over [Open, Frozen] freezes the first account, then fails on the second.
    [Test]
    public async Task FreezeAll_WhenTheSecondAccountIsFrozen_RestoresTheFirst() {
        await AssertRollsBack(BankDsl, "AtomicityFreezeAll", (side, fail) => {
            var open = side.Create("Account", ("Balance", 1m));
            var frozen = side.Create("Account", ("Balance", 1m));
            side.Use(frozen);
            side.Invoke("Freeze");
            side.Create("Customer", ("Name", "c"), ("accounts", new[] { open!, frozen! }));
            fail("FreezeAll", []);
        });
    }

    // Reconstructed: Accrue creates the accrual before the balance range check.
    [Test]
    public async Task Accrue_WhenTheBalanceBreaksItsRange_DropsTheAccrual() {
        var (simulate, _) = await AssertRollsBack(BankDsl, "AtomicityAccrue", (side, fail) => {
            side.Create("Account", ("Balance", 99990m));
            fail("Accrue", [("amount", 20m)]);
        });

        await Assert.That(simulate[^1].State["accruals"]).IsEqualTo("0");
    }

    // ── A2: callees on other entities ──────────────────────────────────

    private const string CalleeDsl = """
        domain Calls
        Kid: entity {
          N: Number default(0)
          Bump: action { assign N to N + 1 }
          Open: stage { Finish: action { transition to Done } }
          Done: stage { }
        }
        Holder: entity {
          Count: Number range(0, 5) default(0)
          child: Kid
          kids: many Kid
          Run: action (n: Number) {
            invoke child.Bump
            assign Count to n
          }
          FinishAll: action { for k in kids { invoke k.Finish } }
        }
        """;

    [Test]
    public async Task Invoke_WhenTheCalleeSucceedsAndTheCallerFailsAfter_RestoresTheCallee() {
        await AssertRollsBack(CalleeDsl, "AtomicityCallee", (side, fail) => {
            var kid = side.Create("Kid");
            side.Create("Holder", ("child", kid));
            fail("Run", [("n", 9L)]);
        });
    }

    [Test]
    public async Task ForInvoke_WhenTheSecondRecordFails_RestoresTheFirst() {
        await AssertRollsBack(CalleeDsl, "AtomicityForInvoke", (side, fail) => {
            var first = side.Create("Kid");
            var second = side.Create("Kid");
            side.Use(second);
            side.Invoke("Finish");
            side.Create("Holder", ("child", first), ("kids", new[] { first!, second! }));
            fail("FinishAll", []);
        });
    }

    // ── handlers ──────────────────────────────────────────────────────

    private const string HandlerDsl = """
        domain H
        Owner: entity {
          Count: Number default(0)
          Flag: Text default("")
          Seen: Number range(0, 10) default(0)
          items: many Item
          Never: policy { Count > 100 }
          Y: action require Never { assign Count to Count + 1 }
          when items Done { assign Flag to "first" }
          when items Done { invoke Y }
          when items Shut { assign Seen to Seen - 1 }
        }
        Item: entity {
          N: Number range(0, 0) default(0)
          Open: stage {
            Finish: action { transition to Done }
            FinishThenBreak: action (n: Number) {
              transition to Gone
              assign N to n
            }
            Close: action { transition to Shut }
          }
          Done: stage { }
          Gone: stage { }
          Shut: stage { }
        }
        Watcher: entity {
          Flag: Text default("")
          items: many Item
          when items Gone { assign Flag to "seen" }
        }
        """;

    // G3: the first handler's write on the subscriber is restored when the second handler fails.
    [Test]
    public async Task Handler_WhenALaterHandlerFails_RestoresTheEarlierHandlersWrite() {
        await AssertRollsBack(HandlerDsl, "AtomicityHandlerPair", (side, fail) => {
            var item = side.Create("Item");
            side.Create("Owner", ("items", new[] { item! }));
            side.Use(item);
            fail("Finish", []);
        });
    }

    // Amendment 4: the handler succeeds, then a later effect of the action that fired it fails.
    [Test]
    public async Task Handler_WhenItSucceedsAndALaterOuterEffectFails_RestoresTheHandlersWrite() {
        await AssertRollsBack(HandlerDsl, "AtomicityHandlerThenOuter", (side, fail) => {
            var item = side.Create("Item");
            side.Create("Watcher", ("items", new[] { item! }));
            side.Use(item);
            fail("FinishThenBreak", [("n", 1L)]);
        });
    }

    // Amendment 4: a handler's assign-range failure after the transition that fired it. L-04a: the handler RETURNS the
    // typed failure (it threw before), the notify site returns it to the wrapper, and the wrapper rolls the transition back.
    [Test]
    public async Task Handler_WhenItsAssignBreaksARangeAfterTheTransition_RestoresTheTransition() {
        var (simulate, printed) = await AssertRollsBack(HandlerDsl, "AtomicityHandlerRange", (side, fail) => {
            var item = side.Create("Item");
            side.Create("Owner", ("items", new[] { item! }));
            side.Use(item);
            fail("Close", []);
        });

        foreach (var outcome in new[] { simulate[^1], printed[^1] }) {
            await Assert.That(outcome.ExceptionType).IsNull();
            await Assert.That(outcome.FailureKind).IsEqualTo("Range");
            await Assert.That(outcome.Message!).Contains("'Seen' must be >= 0");
        }
    }

    // G5, the #818 repro: the nested wrapper of the failing callee rolls the frame back mid-cascade, then the cascade
    // unwinds. The child's _notifyDepth is in the graph, so it must come back to 0, not -1.

    [Test]
    public async Task NotifyDepth_WhenANestedWrapperRollsBackMidCascade_ComesBackToZero() {
        var (_, printed) = await AssertRollsBack(DomainModelingParityCases.CascadeRollback.Dsl, "AtomicityDepth", (side, fail) => {
            side.Create("Owner");
            side.Invoke("Add");
            fail("Run", []);
        });

        // A depth at its default (0) is not rendered; the -1 a relative exit leaves would be.
        await Assert.That(printed[^1].GraphBefore!).DoesNotContain("_notifyDepth");
        await Assert.That(printed[^1].GraphAfter!).DoesNotContain("_notifyDepth");
    }

    // A typed failure: the subscription cascade overflows its depth guard and returns a Cascade failure on both hosts.
    // The failure unwinds through every wrapper's finally, so the whole cascade is rolled back (the cascade-overflow seed, #599).
    private const string OverflowDsl = """
        domain Cycle

        Left: entity {
          Name: Text
          Hops: Number default(0)
          rights: many Right
          A: stage { when rights X, Y { assign Hops to Hops + 1 transition to B } }
          B: stage { when rights X, Y { assign Hops to Hops + 1 transition to A } }
        }

        Right: entity {
          Name: Text
          Hops: Number default(0)
          lefts: many Left
          X: stage {
            Poke: action { transition to Y }
            when lefts A, B { assign Hops to Hops + 1 transition to Y }
          }
          Y: stage { when lefts A, B { assign Hops to Hops + 1 transition to X } }
        }
        """;

    [Test]
    public async Task CascadeOverflow_WhenTheDepthGuardExceeds_RollsTheWholeCascadeBack() {
        var (simulate, printed) = await AssertRollsBack(OverflowDsl, "AtomicityOverflow", (side, fail) => {
            var left = side.Create("Left", ("Name", "L"));
            var right = side.Create("Right", ("Name", "R"));
            side.Use(left);
            side.Link("rights", right);
            side.Use(right);
            side.Link("lefts", left);
            fail("Poke", []);
        });

        foreach (var outcome in new[] { simulate[^1], printed[^1] }) {
            await Assert.That(outcome.ExceptionType).IsNull();
            await Assert.That(outcome.FailureKind).IsEqualTo("Cascade");
            await Assert.That(outcome.Message!).Contains("exceeded max depth");
            await Assert.That(outcome.Message!).Contains("subscription cycle limit");
        }
    }

    // ── stage, peers and registries ───────────────────────────────────

    // A4: the source stage's exit, the target stage's entry and CurrentStage are all restored.
    private const string StageDsl = """
        domain St
        Item: entity {
          K: Number default(0)
          M: Number default(0)
          N: Number range(0, 0) default(0)
          A: stage {
            exit { assign K to 1 }
            Go: action (n: Number) {
              transition to B
              assign N to n
            }
          }
          B: stage { entry { assign M to 5 } }
        }
        """;

    [Test]
    public async Task Transition_WhenALaterAssignFails_RestoresExitEntryAndStage() {
        var (simulate, _) = await AssertRollsBack(StageDsl, "AtomicityStage", (side, fail) => {
            side.Create("Item");
            fail("Go", [("n", 1L)]);
        });

        await Assert.That(simulate[^1].State["Stage"]).IsEqualTo("A");
        await Assert.That(simulate[^1].State["K"]).IsEqualTo("0");
        await Assert.That(simulate[^1].State["M"]).IsEqualTo("0");
    }

    // G4 (the L-03a review's item 1): a create-in whose child names an existing peer. The child's factory attaches it to
    // the peer's collection; the owner's later failure must take it out again, or the peer keeps an orphan.
    private const string PeerDsl = """
        domain Peers
        Shelf: entity {
          Label: Text
          books: many Book
          HasRoom: action require count books < 10 { }
        }
        Book: entity {
          Code: Text
          shelf: Shelf
          owner: Owner optional
        }
        Owner: entity {
          Count: Number range(0, 5) default(0)
          books: many Book
          Add: action (s: Shelf, code: Text, n: Number) {
            create in books { shelf: s Code: code }
            assign Count to n
          }
          Make: action (s: Shelf, code: Text, n: Number) {
            create Book { shelf: s Code: code }
            assign Count to n
          }
        }
        """;

    [Test]
    public async Task CreateIn_WhenTheChildNamesAnExistingPeer_TakesTheChildOutOfThePeer() {
        await AssertRollsBack(PeerDsl, "AtomicityPeerCreateIn", (side, fail) => {
            var shelf = side.Create("Shelf", ("Label", "s"));
            side.Create("Owner");
            fail("Add", [("s", shelf), ("code", "c"), ("n", 9L)]);
        });
    }

    // The dropped-collection shape keeps working: without a read on Shelf.books, the peer has no collection
    // member to clean up, and the failed action still leaves no trace.
    private const string DroppedPeerDsl = """
        domain PeersDropped
        Shelf: entity {
          Label: Text
          books: many Book
        }
        Book: entity {
          Code: Text
          shelf: Shelf
          owner: Owner optional
        }
        Owner: entity {
          Count: Number range(0, 5) default(0)
          books: many Book
          Add: action (s: Shelf, code: Text, n: Number) {
            create in books { shelf: s Code: code }
            assign Count to n
          }
        }
        """;

    [Test]
    public async Task CreateIn_WithDroppedPeerCollection_StillRollsBack() {
        var (_, assembly) = Print(DroppedPeerDsl, "AtomicityPeerDroppedPrint");
        await Assert.That(assembly.GetType("Shelf")!.GetProperty("Books", PrintedMembers.Any)).IsNull();
        await AssertRollsBack(DroppedPeerDsl, "AtomicityPeerDroppedRollback", (side, fail) => {
            var shelf = side.Create("Shelf", ("Label", "s"));
            side.Create("Owner");
            fail("Add", [("s", shelf), ("code", "c"), ("n", 9L)]);
        });
    }

    // A4: a by-type create whose child names an existing peer.
    [Test]
    public async Task CreateByType_WhenTheChildNamesAnExistingPeer_TakesTheChildOutOfThePeer() {
        await AssertRollsBack(PeerDsl, "AtomicityPeerCreate", (side, fail) => {
            var shelf = side.Create("Shelf", ("Label", "s"));
            side.Create("Owner");
            fail("Make", [("s", shelf), ("code", "c"), ("n", 9L)]);
        });
    }

    // F4: a create-in whose reference initializer names the source's own navigation (featured Book) appends the new
    // child to the featured Book's inverse collection too. The failing Lend must restore the Book's collection, not
    // only the source's.
    private const string RollbackLinkDsl = """
        domain RollbackLink
        Book: entity {
          title: Text default("t")
          loans: many Loan
          HasRoom: action require count loans < 10 { }
        }
        Loan: entity {
          book: Book
          library: Library
        }
        Library: entity {
          lendCount: Number range(0, 1) default(0)
          featured: Book
          loans: many Loan
          Lend: action () {
            create in loans { book: featured }
            assign lendCount to lendCount + 1
          }
        }
        """;

    // The same shape without the Book.loans read: the inverse collection is dropped.
    private const string DroppedRollbackLinkDsl = """
        domain RollbackLinkDropped
        Book: entity {
          title: Text default("t")
          loans: many Loan
        }
        Loan: entity {
          book: Book
          library: Library
        }
        Library: entity {
          lendCount: Number range(0, 1) default(0)
          featured: Book
          loans: many Loan
          Lend: action () {
            create in loans { book: featured }
            assign lendCount to lendCount + 1
          }
        }
        """;

    [Test]
    public async Task RollbackLink_WhenLendBreaksLendCountRange_SimulatorRestoresAndPlainActionRetainsPhantomLoan() {
        var (simulate, printed) = await AssertRollsBack(RollbackLinkDsl, "AtomicityRollbackLink", (side, fail) => {
            var book = side.Create("Book");
            side.Create("Library", ("featured", book));
            side.Invoke("Lend");
            fail("Lend", []);
        });

        foreach (var (host, outcome) in new[] { ("simulate", simulate[^1]), ("printed", printed[^1]) }) {
            await Assert.That(outcome.FailureKind).IsEqualTo("Range").Because(host);
        }
        await Assert.That(simulate[^1].GraphAfter == simulate[^1].GraphBefore).IsTrue()
            .Because($"simulate: the failed Lend left the Book or Library dirty:\nbefore:\n{simulate[^1].GraphBefore}after:\n{simulate[^1].GraphAfter}");
        // Plain generated action: the in-memory mutation remains for the caller to discard with its DbContext.
        await Assert.That(printed[^1].GraphAfter == printed[^1].GraphBefore).IsFalse()
            .Because("plain action keeps its in-memory create-in until the caller discards the scoped DbContext");
        await Assert.That(printed[^1].GraphAfter).Contains(GraphState.Orphan);
        await Assert.That(printed[^1].GraphParity).IsNotEqualTo(simulate[^1].GraphParity);
        await Assert.That(simulate[^1].State["lendCount"]).IsEqualTo("1");
        await Assert.That(printed[^1].State["lendCount"]).IsEqualTo("1");
    }

    [Test]
    public async Task RollbackLink_FailedLend_KeepsBookLoansAndLeavesPhantomLoanOnGeneratedCSharp() {
        var (_, assembly) = Print(RollbackLinkDsl, "AtomicityRollbackLinkDirect");
        var book = ExportedCSharp.CreateEntity(assembly, "Book");
        var library = ExportedCSharp.CreateEntity(assembly, "Library", ("featured", book));
        var lend = library.GetType().GetMethods(PrintedMembers.Any).Single(m => m.Name == "Lend");
        IList LibraryLoans() => (IList)library.GetType().GetProperty("Loans", PrintedMembers.Any)!.GetValue(library)!;
        IList BookLoans() => (IList)book.GetType().GetProperty("Loans", PrintedMembers.Any)!.GetValue(book)!;

        var first = lend.Invoke(library, [])!;
        await Assert.That((bool)first.GetType().GetProperty("IsSuccess")!.GetValue(first)!).IsTrue();
        await Assert.That(LibraryLoans().Count).IsEqualTo(1).Because("a successful Lend appends to Library.loans");
        await Assert.That(BookLoans().Count).IsEqualTo(1).Because("the featured Book keeps its own loans collection");

        var second = lend.Invoke(library, [])!;
        await Assert.That((bool)second.GetType().GetProperty("IsSuccess")!.GetValue(second)!).IsFalse();
        await Assert.That(LibraryLoans().Count).IsEqualTo(2)
            .Because("the plain action keeps its in-memory create-in until the caller discards the scoped DbContext");
        await Assert.That(BookLoans().Count).IsEqualTo(2)
            .Because("the plain action also keeps the child in the featured Book's canonical collection");
    }

    [Test]
    public async Task RollbackLink_FailedLend_WithDroppedBookLoans_LeavesUnreadBookLoansDroppedAndLibraryLoansAppendedOnGeneratedCSharp() {
        var (_, assembly) = Print(DroppedRollbackLinkDsl, "AtomicityRollbackLinkDroppedDirect");
        var book = ExportedCSharp.CreateEntity(assembly, "Book");
        var library = ExportedCSharp.CreateEntity(assembly, "Library", ("featured", book));
        var lend = library.GetType().GetMethods(PrintedMembers.Any).Single(m => m.Name == "Lend");
        IList LibraryLoans() => (IList)library.GetType().GetProperty("Loans", PrintedMembers.Any)!.GetValue(library)!;

        await Assert.That(book.GetType().GetProperty("Loans", PrintedMembers.Any)).IsNull();
        var first = lend.Invoke(library, [])!;
        await Assert.That((bool)first.GetType().GetProperty("IsSuccess")!.GetValue(first)!).IsTrue();
        await Assert.That(LibraryLoans().Count).IsEqualTo(1).Because("a successful Lend appends to Library.loans");

        var second = lend.Invoke(library, [])!;
        await Assert.That((bool)second.GetType().GetProperty("IsSuccess")!.GetValue(second)!).IsFalse();
        await Assert.That(LibraryLoans().Count).IsEqualTo(2)
            .Because("the plain action keeps its in-memory create-in until the caller discards the scoped DbContext");
    }

    // A4: the new child subscribes to an existing entity, which records it in a subscriber registry; the later failure
    // must take the registry entry out again.
    private const string RegistryDsl = """
        domain Reg
        Thing: entity {
          Open: stage { Close: action { transition to Shut } }
          Shut: stage { }
        }
        Watcher: entity {
          Flag: Text default("")
          thing: Thing
          owner: Owner
          when thing Shut { assign Flag to "shut" }
        }
        Owner: entity {
          Count: Number range(0, 5) default(0)
          watchers: many Watcher
          Watch: action (t: Thing, n: Number) {
            create in watchers { thing: t }
            assign Count to n
          }
        }
        """;

    [Test]
    public async Task CreateIn_WhenTheChildSubscribesToAnExistingEntity_TakesItOutOfTheRegistry() {
        await AssertRollsBack(RegistryDsl, "AtomicityRegistry", (side, fail) => {
            var thing = side.Create("Thing");
            side.Create("Owner");
            fail("Watch", [("t", thing), ("n", 9L)]);
        });
    }

    // ── success characterisation: what a successful action leaves is unchanged by the slice ──

    // Literal graphs, recorded on master before the Touch emission: a successful multi-assign, create-in, transition
    // with a handler, invoke chain, for-invoke and by-type create with an attach.
    [Test]
    public async Task SuccessfulActions_LeaveTheRecordedGraphOnBothHosts() {
        var problems = new List<string>();
        Task Graph(string dsl, string name, Action<ParitySide> steps, string expected) {
            var (simulate, printed) = ParityScenario.FromDsl(dsl, name, recordGraph: true).Run(steps);
            var differences = string.Join("\n", ParityScenario.Differences(simulate, printed));
            if (differences.Length > 0)
                problems.Add($"{name}: the hosts differ:\n{differences}");
            if (!simulate[^1].Success)
                problems.Add($"{name}: the last step failed: {simulate[^1].Message}");
            if (simulate[^1].GraphParity != expected)
                problems.Add($"{name}: graph is\n{simulate[^1].GraphParity}");
            return Task.CompletedTask;
        }

        await Graph(SettleDsl, "AtomicityPinSettle", side => {
            side.Create("Member", ("FineBalance", 50L));
            side.Invoke("Settle", ("amount", 10L));
        }, "#0 {FineBalance=40; Status=\"Suspended\"}\n");
        await Graph(PractDsl, "AtomicityPinPract", side => {
            side.Create("Pract", ("Name", "Dr"));
            side.Invoke("Book", ("key", "k0"));
        }, "#0 {Booked=1; Name=\"Dr\"; _appts=[#1]}\n#1 {Key=\"k0\"}\n");
        await Graph(HandlerDsl, "AtomicityPinHandler", side => {
            var item = side.Create("Item");
            side.Create("Watcher", ("items", new[] { item! }));
            side.Use(item);
            side.Invoke("FinishThenBreak", ("n", 0L));
        }, "#0 {CurrentStage=\"Gone\"; _watcherItemsGoneSubscribers=[#1]}\n#1 {Flag=\"seen\"; _items=[#0]}\n");
        await Graph(CalleeDsl, "AtomicityPinCallee", side => {
            var kid = side.Create("Kid");
            side.Create("Holder", ("child", kid));
            side.Invoke("Run", ("n", 2L));
        }, "#0 {CurrentStage=\"Open\"; N=1}\n#1 {Child=#0; Count=2}\n");
        await Graph(BankDsl, "AtomicityPinFor", side => {
            var a = side.Create("Account", ("Balance", 1m));
            var b = side.Create("Account", ("Balance", 2m));
            side.Create("Customer", ("Name", "c"), ("accounts", new[] { a!, b! }));
            side.Invoke("FreezeAll");
        }, "#0 {Balance=1; CurrentStage=\"Frozen\"}\n#1 {Balance=2; CurrentStage=\"Frozen\"}\n#2 {Name=\"c\"; _accounts=[#0,#1]}\n");
        await Graph(PeerDsl, "AtomicityPinPeer", side => {
            var shelf = side.Create("Shelf", ("Label", "s"));
            side.Create("Owner");
            side.Invoke("Make", ("s", shelf), ("code", "c"), ("n", 1L));
        }, "#0 {Label=\"s\"; _books=[#2]}\n#1 {Count=1}\n#2 {Code=\"c\"}\n");

        await Assert.That(problems.Count == 0).IsTrue().Because(string.Join("\n", problems));
    }

    // ── rejections (amendment 10) ─────────────────────────────────────

    private static IReadOnlyList<string> ErrorCodes(string dsl) {
        var changes = new PolyDslParser(dsl).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(changes);
        return [.. result.Analysis.Diagnostics
            .Where(d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
            .Select(d => d.Code ?? "")];
    }

    // A cross-entity assign needs no rollback of its own: the DSL cannot write another entity's state, so a callee's
    // state only changes through the callee's own action, whose wrapper touches it. A path target does not parse
    // (positioned); an API-built one is the analyzer's EffectCrossEntityMutation (CrossEntityMutationAnalysisTests).
    [Test]
    public async Task CrossEntityAssign_IsRejected() {
        GrammarException? rejected = null;
        try {
            ErrorCodes("""
                domain X
                Kid: entity { N: Number default(0) }
                Holder: entity {
                  child: Kid
                  Run: action { assign child N to 1 }
                }
                """);
        }
        catch (GrammarException ex) {
            rejected = ex;
        }
        await Assert.That(rejected).IsNotNull();
        await Assert.That(rejected!.Message).Contains("line 5");
    }

    // An invoke on a many-navigation receiver is rejected: a fan-out goes through `for`, whose callee wrappers touch
    // each record.
    [Test]
    public async Task InvokeOnAManyNavigation_IsRejected() {
        var codes = ErrorCodes("""
            domain X
            Kid: entity { N: Number default(0) Bump: action { assign N to N + 1 } }
            Holder: entity {
              kids: many Kid
              Run: action { invoke kids.Bump }
            }
            """);
        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.EffectInvokeShape);
    }

    // ── the pinned residual: unique-key reservations (G6, X-04) ───────

    private const string UniqueDsl = """
        domain U
        Tag: entity {
          Code: Text unique
          N: Number range(0, 0) default(0)
          Rename: action (code: Text, n: Number) {
            assign Code to code
            assign N to n
          }
        }
        """;

    // Plain generated action: create emits no unique probe, and the assign-time unique-port probe plus first
    // assignment stay in memory when the later range assignment fails; the caller discards the scoped context.
    [Test]
    public async Task Unique_WhenLaterAssignFails_ReturnsFailure_AndLeavesPlainMutation() {
        var (_, assembly) = Print(UniqueDsl, "AtomicityUnique");
        var port = new RecordingStoragePort();
        var type = assembly.GetType("Tag")!;
        var tag = Unwrap(ExportedCSharp.InvokeCreate(type, ("code", "old")));
        var rename = type.GetMethods(PrintedMembers.Any).Single(m => m.Name == "Rename");
        await Assert.That(port.ExistsCalls).IsEmpty();

        var result = rename.Invoke(tag, [.. rename.GetParameters()
            .Select(p => p.ParameterType.FullName == "Poly.Runtime.IStoragePort"
                ? PrintedSupport.AdaptPort(assembly, port)
                : p.ParameterType == typeof(long) ? 1L : (object)"new")])!;

        await Assert.That((bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!).IsFalse();
        await Assert.That(result.GetType().GetProperty("Error")!.GetValue(result)!.GetType()
            .GetProperty("Kind")!.GetValue(result.GetType().GetProperty("Error")!.GetValue(result)!)!.ToString())
            .IsEqualTo("Range");
        // The plain action keeps the earlier unique assignment in memory; the caller discards the context.
        await Assert.That(type.GetProperty("Code", PrintedMembers.Any)!.GetValue(tag)).IsEqualTo("new");
        await Assert.That(port.ExistsCalls).Contains(("U.Tag", "Code", "new"));
        await Assert.That(port.HoldsKey("U.Tag", "Code", "old")).IsFalse();
        await Assert.That(port.HoldsKey("U.Tag", "Code", "new")).IsFalse();
    }

    private static object Unwrap(object result) =>
        result.GetType().GetProperty("Value")!.GetValue(result)!;

    // ── L-04a: the initial stage's entry runs in Create, which returns its failure ────────────

    private static readonly string EntryRangeDsl = InitialEntryDomains.Dsl("assign Score to Cap");

    // The row's red test (#683 L-04): a range broken by the initial entry's assign is a returned, typed failure on both
    // hosts. It used to throw ConstraintFailureException out of the constructor, which the harness records without a
    // failure kind.
    [Test]
    public async Task Create_WhenInitialEntryEffectBreaksRange_ReturnsFailureNotException() {
        var scenario = ParityScenario.FromDsl(EntryRangeDsl, "AtomicityEntryRange", recordGraph: true);

        var (simulate, printed) = scenario.Run(side => side.Create("Kid"));

        await Assert.That(ParityScenario.Differences(simulate, printed)).IsEmpty();
        foreach (var outcome in new[] { simulate[^1], printed[^1] }) {
            await Assert.That(outcome.Success).IsFalse();
            await Assert.That(outcome.ExceptionType).IsNull();
            await Assert.That(outcome.FailureKind).IsEqualTo("Range");
            await Assert.That(outcome.FailurePath).IsEqualTo("Kid.Score");
            await Assert.That(outcome.Message!).Contains("'Score' must be <= 10");
            await Assert.That(outcome.GraphAfter == outcome.GraphBefore).IsTrue();
        }
    }

    // The same entry reached through the holder's create-in: the failure reaches Make with its path prefix, the action
    // rolls back, and the next action on the holder commits.
    [Test]
    public async Task Make_WhenTheKidsEntryAssignBreaksRange_RollsBackAndReturnsTheFailure() {
        var (simulate, printed) = await AssertRollsBack(EntryRangeDsl, "AtomicityEntryRangeMake", (side, fail) => {
            side.Create("Holder");
            fail("Make", []);
        });

        foreach (var outcome in new[] { simulate[^1], printed[^1] }) {
            await Assert.That(outcome.ExceptionType).IsNull();
            await Assert.That(outcome.FailureKind).IsEqualTo("Range");
            await Assert.That(outcome.FailurePath).IsEqualTo("Holder.Make.Kid.Score");
            await Assert.That(outcome.State["kids"]).IsEqualTo("0");
        }
    }

    // ── a bare Create{Nav} (L-03c nit 1) ──────────────────────────────

    private const string BareCreateNavDsl = """
        domain Bare
        Owner: entity {
          Count: Number default(0)
          items: many Item
          Never: policy { Count > 100 }
          Y: action require Never { assign Count to Count + 1 }
          Add: action { create in items { } }
          when items Open { invoke Y }
        }
        Item: entity {
          owner: Owner via items
          Open: stage { }
        }
        """;

    // Host code calling `Owner.CreateItems()` has no action rollback: the child's initial-stage handler fails after the
    // child was added to the owner's collection, and the generated factory keeps it in memory for the caller to discard
    // with its scoped DbContext. The simulator has no bare `Create{Nav}` door, so its half is the same document's `Add`
    // action (a `create in items`), which the executor's transaction rolls back.
    [Test]
    public async Task BareCreateNav_WhenTheChildsHandlerFails_SimulatorRestoresAndPlainActionKeepsChild() {
        var (_, assembly) = Print(BareCreateNavDsl, "AtomicityBareCreateNav");
        var owner = ExportedCSharp.CreateEntity(assembly, "Owner");
        var create = owner.GetType().GetMethods(PrintedMembers.Any).Single(m => m.Name == "CreateItems");

        var result = create.Invoke(owner, [])!;

        await Assert.That((bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!).IsFalse();
        // A bare Create{Nav} factory has no action rollback; its caller discards the scoped context on failure.
        var items = (IList)owner.GetType().GetProperty("Items", PrintedMembers.Any)!.GetValue(owner)!;
        await Assert.That(items.Count).IsEqualTo(1);

        var (simulate, printed) = await AssertRollsBack(BareCreateNavDsl, "AtomicityBareCreateNavAdd", (side, fail) => {
            side.Create("Owner");
            fail("Add", []);
        });
        await Assert.That(simulate[^1].State["items"]).IsEqualTo("0");
        await Assert.That(printed[^1].State["items"]).IsEqualTo("1");
    }

    // ── F3 probe (X-04's territory): an entry that ASSIGNS a unique property, then fails ──────────

    private const string EntryAssignsUniqueDsl = """
        domain EntryAssignsUnique
        uses persistence
        Kid: entity {
          Code: Text unique
          Cap: Number default(100)
          Score: Number range(0, 10) default(0)
          Start: stage { entry { assign Code to "x" assign Score to Cap } }
        }
        """;

    // F3 result: neither host gets as far as a failed create. Lowering refuses the shape (fail closed): on master the
    // storage library refused "Assign of unique property on 'Kid' constructor is not the EnsureUnique-then-assign shape";
    // now it cannot thread the storage port into `created.__EnterInitialStage()` (a call through a variable, not `this`
    // or a type name). So the question "is the key held after the failed create" has no answer yet. Owner X-04 (the
    // storage journal) with L-13: when lowering accepts a unique assign in an initial entry, this row becomes the probe.
    [Test]
    public async Task Create_WhenTheInitialEntryAssignsAUniqueProperty_LoweringRefusesIt_UntilX04() {
        var thrown = Assert.Throws<InvalidOperationException>(() =>
            ParityScenario.FromDsl(EntryAssignsUniqueDsl, "AtomicityEntryAssignsUnique", recordGraph: true));

        await Assert.That(thrown!.Message).Contains("'__EnterInitialStage'");
    }

    // A bare `Create{Nav}` that succeeds commits its root scope: the child is still in the collection afterwards. A wrapper
    // that skipped `Commit` would roll back in its `finally` (the child's `Attach` touched the owner) and take it out.
    // (The test above pins the other half: inside an open scope `Create` joins it and leaves the commit to the root.)
    [Test]
    public async Task BareCreateNav_WhenTheChildSucceeds_CommitsItsRootScope() {
        var (_, assembly) = Print(BareCreateNavDsl.Replace("Never: policy { Count > 100 }", "Never: policy { Count >= 0 }"), "AtomicityBareCreateNavCommit");
        var owner = ExportedCSharp.CreateEntity(assembly, "Owner");
        var create = owner.GetType().GetMethods(PrintedMembers.Any).Single(m => m.Name == "CreateItems");

        var result = create.Invoke(owner, [])!;

        await Assert.That((bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!).IsTrue();
        var items = (IList)owner.GetType().GetProperty("Items", PrintedMembers.Any)!.GetValue(owner)!;
        await Assert.That(items.Count).IsEqualTo(1).Because("a committed root scope keeps the child");
    }

    // A bare `Create` whose initial entry fails returns the typed failure; create accepts no storage port and
    // emits no probe/record or action scope, and the next create with the same code succeeds cleanly.
    [Test]
    public async Task Create_WhenTheEntryFails_LeavesNoPortProbeAndNextCreateSucceeds() {
        var (cs, assembly) = Print(EntryUniqueDsl, "AtomicityCreateThrows");
        var type = assembly.GetType("Kid")!;
        var create = type.GetMethods(PrintedMembers.Any)
            .Single(m => m.Name == "Create" && m.IsStatic);
        await Assert.That(create.GetParameters().Any(p =>
            string.Equals(p.ParameterType.FullName, "Poly.Runtime.IStoragePort", StringComparison.Ordinal))).IsFalse()
            .Because("create emits no unique probe, so it accepts no storage port");
        await Assert.That(cs).DoesNotContain("ExistsWithCode");
        await Assert.That(cs).DoesNotContain("ActionScope");
        await Assert.That(cs).DoesNotContain("__Snapshot");
        await Assert.That(cs).DoesNotContain("Record(");

        var failed = ExportedCSharp.InvokeCreate(type, ("code", "k"));
        await Assert.That((bool)failed.GetType().GetProperty("IsSuccess")!.GetValue(failed)!).IsFalse();
        var error = failed.GetType().GetProperty("Error")!.GetValue(failed)!;
        await Assert.That(error.GetType().GetProperty("Kind")!.GetValue(error)!.ToString()).IsEqualTo("Range");

        var next = ExportedCSharp.InvokeCreate(type, ("code", "k"), ("cap", 5L));
        await Assert.That((bool)next.GetType().GetProperty("IsSuccess")!.GetValue(next)!).IsTrue();

        var (_, _, exec) = EvolvedDomain.Executable(EntryUniqueDsl);
        var simulatedFailure = exec.Create("Kid", new Dictionary<string, object?> { ["Code"] = "k" });
        await Assert.That(simulatedFailure.Succeeded).IsFalse();
        await Assert.That(simulatedFailure.Failure!.Kind).IsEqualTo(FailureKind.Range);
        var simulatedNext = exec.Create("Kid", new Dictionary<string, object?> { ["Code"] = "k", ["Cap"] = 5L });
        await Assert.That(simulatedNext.Succeeded).IsTrue();
    }

    // ── a unique key a failed create reserved (X-04) ──────────────────

    private const string EntryUniqueDsl = """
        domain EntryUnique
        Kid: entity {
          Code: Text unique
          Cap: Number default(100)
          Score: Number range(0, 10) default(0)
          Start: stage { entry { assign Score to Cap } }
        }
        """;

    // Create emits no unique probe or record, and a failed entry leaves no reserved key or state behind: the same
    // code succeeds on the next create on both hosts. The database unique index / simulator commit check owns save.
    [Test]
    public async Task Create_WhenTheEntryFails_ReservesNoUniqueKey() {
        var (cs, assembly) = Print(EntryUniqueDsl, "AtomicityEntryUnique");
        var type = assembly.GetType("Kid")!;
        await Assert.That(cs).DoesNotContain("ExistsWithCode");
        await Assert.That(cs).DoesNotContain("Record(");
        await Assert.That(type.GetMethods(PrintedMembers.Any)
            .Single(m => m.Name == "Create" && m.IsStatic)
            .GetParameters().Any(p =>
                string.Equals(p.ParameterType.FullName, "Poly.Runtime.IStoragePort", StringComparison.Ordinal))).IsFalse();

        var failed = ExportedCSharp.InvokeCreate(type, ("code", "k"));
        var succeeded = ExportedCSharp.InvokeCreate(type, ("code", "k"), ("cap", 5L));

        await Assert.That((bool)failed.GetType().GetProperty("IsSuccess")!.GetValue(failed)!).IsFalse();
        await Assert.That((bool)succeeded.GetType().GetProperty("IsSuccess")!.GetValue(succeeded)!).IsTrue();
    }

    // ── the factory records what it created (F3, amendment 8) ─────────

    private const string CreatedDsl = """
        domain C
        Item: entity { Code: Text }
        """;

    // ── the oracle itself: an orphan cannot hide (amendment 3) ────────

    [Test]
    public async Task GraphState_WhenAChildIsLeftInACollection_RendersAnOrphanOnBothReaders() {
        var (_, assembly) = Print(PractDsl, "AtomicityOrphan");
        var pract = ExportedCSharp.CreateEntity(assembly, "Pract", ("name", "Dr"));
        var table = GraphState.Table(GraphState.PrintedReader.Instance, [pract]);
        var before = GraphState.Render(GraphState.PrintedReader.Instance, table);
        var appts = (IList)pract.GetType().GetField("_appts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pract)!;
        appts.Add(ExportedCSharp.CreateEntity(assembly, "Appt", ("key", "k")));

        var after = GraphState.Render(GraphState.PrintedReader.Instance, table);

        await Assert.That(after).Contains(GraphState.Orphan);
        await Assert.That(after).IsNotEqualTo(before);

        var bag = new Dictionary<string, object?> { ["Name"] = "Dr", ["_appts"] = new List<object?>() };
        var bagTable = GraphState.Table(GraphState.BagReader.Instance, [bag]);
        var bagBefore = GraphState.Render(GraphState.BagReader.Instance, bagTable);
        ((List<object?>)bag["_appts"]!).Add(new Dictionary<string, object?> { ["Key"] = "k" });
        var bagAfter = GraphState.Render(GraphState.BagReader.Instance, bagTable);

        await Assert.That(bagAfter).Contains(GraphState.Orphan);
        await Assert.That(bagAfter).IsNotEqualTo(bagBefore);
    }
}