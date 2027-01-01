using System.Text.Json.Nodes;

using Poly.Tests.TestHelpers;

namespace Poly.Tests.Mcp;

/// <summary>
/// #1232: MCP runtime tools project the module's typed failure shape
/// <c>{kind, elementPath, guard, message}</c> for invoke, create, link and unlink.
/// </summary>
public class RuntimeFailureProjectionTests {
    private const string Dsl = """
        domain FailureProbe
        Item: entity {
          N: Number range(0, 10) default(0)
          Set: action (x: Number) { assign N to x }
        }
        Owner: entity {
          Name: Text
          item: Item optional
        }
        """;

    private static (PolySurfaceHarness Harness, string Workspace) Workspace() {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open();
        var defined = harness.Define(workspace, Dsl);
        if (!defined.Success)
            throw new InvalidOperationException($"define failed: {defined.Summary}");
        return (harness, workspace);
    }

    private static JsonObject FailureOf(JsonNode? data, string? container = null) {
        var node = container is null ? data : data?[container];
        var failure = node?["failure"] as JsonObject;
        if (failure is null)
            throw new InvalidOperationException($"No failure projection in {data?.ToJsonString() ?? "(null)"}.");
        return failure;
    }

    private static async Task AssertFailureShape(
        JsonObject failure, string kind, string elementPath, string? guard = null) {
        await Assert.That(failure["kind"]?.GetValue<string>()).IsEqualTo(kind);
        await Assert.That(failure["elementPath"]?.GetValue<string>()).IsEqualTo(elementPath);
        await Assert.That(failure.ContainsKey("guard")).IsTrue();
        await Assert.That(failure["guard"]?.GetValue<string>()).IsEqualTo(guard);
        var message = failure["message"]?.GetValue<string>();
        await Assert.That(message).IsNotNull();
        await Assert.That(message!).IsNotEmpty();
    }

    [Test]
    public async Task Invoke_RangeFailure_ExposesKindPathGuardAndPreservedMessage() {
        var (h, ws) = Workspace();
        var item = h.Create(ws, "Item", """{"N":1}""");
        await Assert.That(item.Ok).IsTrue().Because(item.Summary);

        var step = h.Invoke(ws, item.InstanceId, "Set", """{"x":11}""");

        await Assert.That(step.Ok).IsFalse();
        var result = step.Result;
        await Assert.That(result.Succeeded).IsFalse();
        var failure = FailureOf(step.Data, "invokeActionResult");
        await AssertFailureShape(failure, "Range", "Item.N");
        await Assert.That(failure["message"]?.GetValue<string>()).IsEqualTo(result.ErrorMessage);
    }

    [Test]
    public async Task Create_RangeFailure_ExposesFailureShapeWithGuardNull() {
        var (h, ws) = Workspace();

        var step = h.Create(ws, "Item", """{"N":11}""");

        await Assert.That(step.Ok).IsFalse();
        await AssertFailureShape(FailureOf(step.Data), "Range", "Item.N");
    }

    [Test]
    public async Task Link_ExecutorFailure_ExposesFailureShapeWithGuardNull() {
        var (h, ws) = Workspace();
        var owner = h.Create(ws, "Owner", """{"Name":"O"}""");
        var first = h.Create(ws, "Item", """{"N":1}""");
        var second = h.Create(ws, "Item", """{"N":2}""");
        var linked = h.Link(ws, owner.InstanceId, "item", first.InstanceId);
        await Assert.That(linked.Ok).IsTrue().Because(linked.Summary);

        var step = h.Link(ws, owner.InstanceId, "item", second.InstanceId);

        await Assert.That(step.Ok).IsFalse();
        await AssertFailureShape(FailureOf(step.Data), "Link", "Owner.item");
    }

    private const string Authored = """
        domain AuthoredProbe
        Order: entity {
          Code: Text default("A-1")
          Amount: Number default(0)
          Pay: action (amount: Number)
            require InvalidAmount: amount > 0 or "Amount must be positive, got {amount}"
          {
            assign Amount to amount
          }
          Ship: action require Ready: Amount > 0 or Messages.orders.notReady { assign Amount to 0 }
        }

        Messages: messages {
          locale "en"
          orders.notReady: "Order {Code} has nothing to ship"
        }
        """;

    /// <summary>#1982: an authored message's default template and catalog key reach the MCP
    /// failure projection, so an agent sees what a host would localize.</summary>
    [Test]
    public async Task Invoke_AuthoredMessage_ExposesTemplateAndCatalogKey() {
        var harness = PolySurfaceHarness.New();
        var ws = harness.Open();
        var defined = harness.Define(ws, Authored);
        await Assert.That(defined.Success).IsTrue().Because(defined.Summary);
        var order = harness.Create(ws, "Order", "{}");

        var pay = FailureOf(harness.Invoke(ws, order.InstanceId, "Pay", """{"amount":-5}""").Data, "invokeActionResult");
        var ship = FailureOf(harness.Invoke(ws, order.InstanceId, "Ship", "{}").Data, "invokeActionResult");

        await Assert.That(pay["code"]?.GetValue<string>()).IsEqualTo("AuthoredProbe.Order.Pay.InvalidAmount");
        await Assert.That(pay["messageTemplate"]?.GetValue<string>()).IsEqualTo("Amount must be positive, got {amount}");
        await Assert.That(pay["messageKey"]?.GetValue<string>()).IsNull();
        await Assert.That(ship["messageKey"]?.GetValue<string>()).IsEqualTo("orders.notReady");
        await Assert.That(ship["messageTemplate"]?.GetValue<string>()).IsEqualTo("Order {Code} has nothing to ship");
    }
}
