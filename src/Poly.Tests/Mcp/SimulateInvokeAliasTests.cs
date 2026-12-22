namespace Poly.Tests.Mcp;

/// <summary>
/// #500: a simulate step's <c>as</c> alias is the instance handle later steps take. It resolves
/// for an <c>invoke</c>'s entity-typed argument exactly as it does for <c>instanceId</c> — and only
/// for an entity-typed argument, so a Text value that happens to spell an alias keeps its text.
/// </summary>
public class SimulateInvokeAliasTests {
    private const string Cart = """
        domain AliasCart
        Product: entity { Sku: Text }
        Line: entity { product: Product }
        Cart: entity {
          lines: many Line
          Add: action (p: Product) { create in lines { product: p } }
        }
        """;

    private const string Notes = """
        domain AliasScope
        Product: entity { Sku: Text }
        Note: entity {
          Body: Text
          Set: action (text: Text) { assign Body to text }
        }
        """;

    [Test]
    public async Task EntityTypedArgument_TakesAnEarlierCreatesAlias() {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("AliasCart");
        await Assert.That(harness.Define(workspace, Cart).Success).IsTrue();

        var run = harness.Simulate(workspace, """
            [{"op":"create","entity":"Product","properties":{"Sku":"A"},"as":"p"},
             {"op":"create","entity":"Cart","properties":{},"as":"c"},
             {"op":"invoke","instanceId":"c","action":"Add","args":{"p":"p"}}]
            """);

        await Assert.That(run.Step(0).Ok).IsTrue().Because(run.Step(0).Summary);
        await Assert.That(run.Step(1).Ok).IsTrue().Because(run.Step(1).Summary);
        await Assert.That(run.Step(2).Ok).IsTrue().Because(run.Step(2).Summary);
    }

    /// <summary>The alias scope is the entity-typed parameter, not every string that matches an alias.</summary>
    [Test]
    public async Task TextArgument_ThatSpellsAnAlias_KeepsItsText() {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("AliasScope");
        await Assert.That(harness.Define(workspace, Notes).Success).IsTrue();

        var run = harness.Simulate(workspace, """
            [{"op":"create","entity":"Product","properties":{"Sku":"A"},"as":"p"},
             {"op":"create","entity":"Note","properties":{"Body":"x"},"as":"n"},
             {"op":"invoke","instanceId":"n","action":"Set","args":{"text":"p"}},
             {"op":"get","instanceId":"n"}]
            """);

        await Assert.That(run.Step(2).Ok).IsTrue().Because(run.Step(2).Summary);
        await Assert.That(run.Step(3).Property("Body")).IsEqualTo("p");
    }

    private const string Desk = """
        domain AliasDesk
        Ticket: entity {
          Subject: Text length(1, 10)
          Open: stage { Close: action { transition to Closed } }
          Closed: stage { }
        }
        Note: entity { Body: Text }
        Desk: entity {
          Name: Text
          tickets: many Ticket
          notes: many Note
          File: action (subject: Text) -> Ticket {
            create in notes { Body: "filed" }
            create in tickets { Subject: subject }
          }
          Jot: action { create in notes { Body: "jotted" } }
        }
        """;

    private static HarnessResult RunDesk(string steps, bool stopOnError = true) {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("AliasDesk");
        var defined = harness.Define(workspace, Desk);
        if (!defined.Success)
            throw new InvalidOperationException(defined.Summary);
        return harness.Simulate(workspace, steps, stopOnError: stopOnError);
    }

    /// <summary>The action creates two instances; the one it is declared to return is the one <c>as</c> names.</summary>
    [Test]
    public async Task InvokeAlias_NamesTheReturnedInstance() {
        var run = RunDesk("""
            [{"op":"create","entity":"Desk","properties":{"Name":"A"},"as":"d"},
             {"op":"invoke","instanceId":"d","action":"File","args":{"subject":"leak"},"as":"t"},
             {"op":"invoke","instanceId":"t","action":"Close"},
             {"op":"get","instanceId":"t"}]
            """);

        await Assert.That(run.Steps.All(step => step.Ok)).IsTrue().Because(run.Summary);
        await Assert.That(run.Step(3).InstanceId).IsEqualTo(run.Step(1).Result.ReturnInstanceId);
        await Assert.That(run.Step(3).Property("Subject")).IsEqualTo("leak");
        await Assert.That(run.Step(3).Data!["instance"]!["currentStage"]!.GetValue<string>()).IsEqualTo("Closed");
    }

    /// <summary>An action that declares no return names nothing, even when it creates one instance: refused before it runs.</summary>
    [Test]
    public async Task InvokeAlias_OnAnActionWithNoReturn_IsATypedFailureThatRunsNothing() {
        var run = RunDesk("""
            [{"op":"create","entity":"Desk","properties":{"Name":"A"},"as":"d"},
             {"op":"invoke","instanceId":"d","action":"Jot","as":"n"},
             {"op":"list","entity":"Note"}]
            """, stopOnError: false);

        await Assert.That(run.Step(1).Ok).IsFalse();
        var failure = run.Step(1).Data!["invokeActionResult"]!["failure"]!;
        await Assert.That(failure["kind"]!.GetValue<string>()).IsEqualTo("Argument");
        await Assert.That(failure["elementPath"]!.GetValue<string>()).IsEqualTo("Desk.Jot");
        await Assert.That(run.Step(2).Data!["count"]!.GetValue<int>()).IsEqualTo(0);
    }

    /// <summary>A failed invoke keeps its own typed failure and names nothing, so the next step cannot find the alias.</summary>
    [Test]
    public async Task InvokeAlias_WhenTheInvokeFails_IsNotBound() {
        var run = RunDesk("""
            [{"op":"create","entity":"Desk","properties":{"Name":"A"},"as":"d"},
             {"op":"invoke","instanceId":"d","action":"File","args":{"subject":"far too long a subject"},"as":"t"},
             {"op":"get","instanceId":"t"}]
            """, stopOnError: false);

        await Assert.That(run.Step(1).Ok).IsFalse();
        await Assert.That(run.Step(1).Data!["invokeActionResult"]!["failure"]!["kind"]!.GetValue<string>()).IsEqualTo("Length");
        await Assert.That(run.Step(2).Ok).IsFalse();
    }

    /// <summary>An alias of the wrong JSON type fails the step before it creates or invokes anything.</summary>
    [Test]
    public async Task Alias_ThatIsNotText_FailsTheStepBeforeItRuns() {
        var run = RunDesk("""
            [{"op":"create","entity":"Desk","properties":{"Name":"A"},"as":5},
             {"op":"list"}]
            """, stopOnError: false);

        await Assert.That(run.Step(0).Ok).IsFalse();
        await Assert.That(run.Step(1).Data!["count"]!.GetValue<int>()).IsEqualTo(0);
    }

    /// <summary>An alias that was never created stays an instance id, so the missing instance fails closed.</summary>
    [Test]
    public async Task UnknownAlias_StillFailsAsAMissingInstance() {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("AliasMissing");
        await Assert.That(harness.Define(workspace, Cart).Success).IsTrue();

        var run = harness.Simulate(workspace, """
            [{"op":"create","entity":"Cart","properties":{},"as":"c"},
             {"op":"invoke","instanceId":"c","action":"Add","args":{"p":"never-created"}}]
            """);

        await Assert.That(run.Step(1).Ok).IsFalse();
        await Assert.That(run.Step(1).Summary).Contains("not found");
    }
}