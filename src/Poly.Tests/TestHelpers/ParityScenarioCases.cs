namespace Poly.Tests.TestHelpers;

/// <summary>
/// One named parity scenario: the DSL, the steps and the scenario options, shared by the
/// scenario's own row and the traced parity sweep.
/// </summary>
public sealed record ParityScenarioCase(
    string Name,
    string AssemblyName,
    string Dsl,
    Action<ParitySide> Steps,
    bool RecordGraph = false,
    string[]? RecordedExceptions = null,
    bool RecordPostThrowState = false) {
    public ParityScenario Scenario() =>
        ParityScenario.FromDsl(Dsl, AssemblyName, RecordedExceptions, RecordPostThrowState, RecordGraph);
}

/// <summary>
/// The DomainModeling scenarios extracted from inline test bodies so the traced sweep and the
/// original rows drive the same data. The swept set names the six previously failing traced
/// scenarios (create-in, stage, transition and subscription) plus the sibling stage/create-in
/// parity cases extracted with them.
/// </summary>
public static class DomainModelingParityCases {
    public static ParityScenarioCase CascadeRollback { get; } = new(
        "CascadeRollback", "AtomicityDepth", """
        domain P
        Owner: entity {
          Count: Number default(0)
          Flag: Text default("")
          items: many Item
          Never: policy { Count > 100 }
          Y: action require Never { assign Count to Count + 1 }
          Add: action { create in items { } }
          Run: action { for i in items { invoke i.Finish } }
          when items Done { invoke Y }
          when items Done { assign Flag to "second" }
        }
        Item: entity {
          Open: stage { Finish: action { transition to Done } }
          Done: stage { }
        }
        """,
        side => {
            side.Create("Owner");
            side.Invoke("Add");
            side.Invoke("Run");
        },
        RecordGraph: true);

    public static ParityScenarioCase ForTransitionInBody { get; } = new(
        "ForTransitionInBody", "ForEachHop", """
        domain Loop
        Parent: entity {
          ACount: Number default(0)
          BCount: Number default(0)
          Items: many Item
          A: stage {
            exit { assign ACount to ACount + 1 }
            Spawn: action { create in Items { } }
            Go: action { for i in Items { transition to B } }
          }
          B: stage { exit { assign BCount to BCount + 1 } }
        }
        Item: entity { }
        """,
        side => {
            side.Create("Parent");
            side.Invoke("Spawn");
            side.Invoke("Spawn");
            side.Invoke("Go");
        });

    public static ParityScenarioCase LoopThenTwo { get; } = new(
        "LoopThenTwo", "LoopThenTwo", LoopThenDsl,
        side => {
            side.Create("Parent");
            side.Invoke("Spawn");
            side.Invoke("Spawn");
            side.Invoke("Go");
        });

    public static ParityScenarioCase LoopThenZero { get; } = new(
        "LoopThenZero", "LoopThenZero", LoopThenDsl,
        side => {
            side.Create("Parent");
            side.Invoke("Go");
        });

    public static ParityScenarioCase ForSelfInvokeThenHop { get; } = new(
        "ForSelfInvokeThenHop", "ForInvokeHop", """
        domain LoopInvoke
        Parent: entity {
          ACount: Number default(0)
          BCount: Number default(0)
          Items: many Item
          A: stage {
            exit { assign ACount to ACount + 1 }
            Spawn: action { create in Items { } }
            Step: action { transition to B }
            Go: action {
              for i in Items { invoke Step }
              transition to C
            }
          }
          B: stage { exit { assign BCount to BCount + 1 } }
          C: stage { }
        }
        Item: entity { }
        """,
        side => {
            side.Create("Parent");
            side.Invoke("Spawn");
            side.Invoke("Go");
        });

    public static ParityScenarioCase StageAndActionRequireSamePolicy { get; } = new(
        "StageAndActionRequireSamePolicy", "PolicyGuardEmission", """
        domain C
        Item: entity { }
        Contract: entity {
          Items: many Item
          HasRoom: policy { count Items < 3 }
          Draft: stage require HasRoom {
            Claim: action require HasRoom { create in Items { } }
          }
        }
        """,
        side => {
            side.Create("Contract");
            side.Invoke("Claim");
            side.Invoke("Claim");
            side.Invoke("Claim");
            side.Invoke("Claim");
        },
        RecordGraph: true);

    public static ParityScenarioCase SubscriptionEnumCreateIn { get; } = new(
        "SubscriptionEnumCreateIn", "ParitySubscriptionEnumCreateIn", """
        domain Probe
        Reason: enum { Late, Broken }
        Fine: entity {
          Why: Reason
        }
        Loan: entity {
          Active: stage {
            Slip: action { transition to Done }
          }
          Done: stage { }
        }
        Member: entity {
          fines: many Fine
          loans: many Loan
          Mk: action { create in loans { } }
          when loans Done {
            create in fines { Why: Late }
          }
        }
        """,
        side => {
            var member = side.Create("Member");
            side.Invoke("Mk");
            side.UseLinked("loans");
            side.Invoke("Slip");
            if (side.Outcomes[^1].Success) {
                side.Use(member);
                side.UseLinked("fines");
            }
        });

    public static ParityScenarioCase StageActionDifferentResults { get; } = new(
        "StageActionDifferentResults", "StageDifferentResults", """
        domain Tickets
        Ticket: entity {
          Memo: Text
          Draft: stage {
            Cancel: action -> Receipt { create Receipt { Note: "done" } }
            Activate: action { transition to Active }
          }
          Active: stage { Cancel: action { transition to Closed } }
          Closed: stage { }
        }
        Receipt: entity { Note: Text }
        """,
        side => {
            side.Create("Ticket", ("Memo", "m"));
            side.Invoke("Cancel");
            side.Create("Ticket", ("Memo", "m2"));
            side.Invoke("Activate");
            side.Invoke("Cancel");
        });

    public static ParityScenarioCase CreateEntryNotification { get; } = new(
        "CreateEntryNotification", "ParityCreateEntryNotifiesParent", """
        domain Ordering
        Item: entity {
          Name: Text
          Auto: Number default(0)
          Start: stage { entry { assign Auto to Auto + 1 transition to Ready } }
          Ready: stage { entry { assign Auto to Auto + 10 } }
        }
        Box: entity {
          Label: Text
          Starts: Number default(0)
          Seen: Number default(0)
          Trace: Text default("")
          items: many Item
          Add: action (n: Text) { create in items { Name: n } }
          when items Start { assign Starts to Starts + 1 assign Trace to Trace + "S" }
          when items Ready { assign Seen to Seen + 1 assign Trace to Trace + "R" }
        }
        """,
        side => {
            side.Create("Box", ("Label", "b"));
            side.Invoke("Add", ("n", "x"));
        });

    public static ParityScenarioCase StageRequireAtCreate { get; } = new(
        "StageRequireAtCreate", "ParityStageRequireAtCreate", """
        domain D
        Case: entity {
          Cleared: Boolean default(false)
          NotCleared: policy { Cleared is false }
          Open: stage require NotCleared {
            Clear: action { assign Cleared to true }
            Close: action { transition to Closed }
          }
          Closed: stage { }
        }
        """,
        side => {
            side.Create("Case", ("Cleared", true));
            side.Create("Case", ("Cleared", false));
        });

    private const string LoopThenDsl = """
        domain LoopThen
        Parent: entity {
          ACount: Number default(0)
          BCount: Number default(0)
          Items: many Item
          A: stage {
            exit { assign ACount to ACount + 1 }
            Spawn: action { create in Items { } }
            Go: action {
              for i in Items { transition to B }
              transition to C
            }
          }
          B: stage { exit { assign BCount to BCount + 1 } }
          C: stage { }
        }
        Item: entity { }
        """;

    public static IReadOnlyList<ParityScenarioCase> All { get; } = [
        CascadeRollback,
        ForTransitionInBody,
        LoopThenTwo,
        LoopThenZero,
        ForSelfInvokeThenHop,
        StageAndActionRequireSamePolicy,
        SubscriptionEnumCreateIn,
        StageActionDifferentResults,
        CreateEntryNotification,
        StageRequireAtCreate,
    ];
}
