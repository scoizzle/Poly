using System.Globalization;
using System.Text.Json;

using Poly.Mcp.Surface;

namespace Poly.Tests.Mcp;

/// <summary>
/// <see cref="PolySurfaceHarness"/>: the v2 MCP surface in process with typed results. The
/// stdio wire contract is <c>McpProtocolTests</c>' job; the one wire test here pins that the harness
/// decodes the wire envelope into a typed <c>Code</c>.
/// </summary>
public class PolySurfaceHarnessTests {
    private const string SellableShape = """
        domain Catalog
        uses temporal
        uses storage
        uses sqlite
        uses http

        Item: public entity {
          Name: Text
          Qty: Number
          Bump: public action { assign Qty to Qty + 1 }
        }
        """;

    private const string Valid = """
        domain V2
        Product: entity {
          Total: Number range(0, 100)
          Note: Text optional
          Draft: stage { Submit: action { transition to Active } }
          Active: stage {}
        }
        """;

    private const string Invalid = """
        domain V2Bad
        Product: entity {
          Total: Number range(0, 100)
          Raise: action { assign Total to Total + 250 }
        }
        """;

    private const string SellableSteps = """
        [
          {"op":"create","entity":"Item","properties":{"Name":"Widget","Qty":1},"as":"w"},
          {"op":"invoke","instanceId":"w","action":"Bump"},
          {"op":"get","instanceId":"w"}
        ]
        """;

    [Test]
    public async Task Define_Check_Simulate_Export_RoundTrip_OnTheSellableShape() {
        var h = PolySurfaceHarness.New();
        var ws = h.Open("Catalog");

        var define = h.Define(ws, SellableShape);
        await Assert.That(define.Success).IsTrue().Because(define.Summary);
        await Assert.That(define.Code).IsNull();
        await Assert.That(define.Revision).IsEqualTo(1L);

        await Assert.That(h.Store.TryGet(ws, out var state)).IsTrue();
        await Assert.That(state.Domain.Extensions).Contains("sqlite");
        await Assert.That(state.Domain.Extensions).Contains("http");
        await Assert.That(state.Modeling.Extensions).Contains("sqlite");
        await Assert.That(state.Modeling.Extensions).Contains("http");

        var check = h.Check(ws);
        await Assert.That(check.Success).IsTrue().Because(check.Summary);
        await Assert.That(check.Data!["errorCount"]!.GetValue<int>()).IsEqualTo(0);
        await Assert.That(check.Data["verdict"]!.GetValue<string>()).IsEqualTo("proven");

        var simulate = h.Simulate(ws, SellableSteps);
        await Assert.That(simulate.Success).IsTrue().Because(simulate.Summary);
        var trace = simulate.Trace!;
        await Assert.That(trace.Count).IsEqualTo(3);
        var failed = trace.Where(t => t!["ok"]!.GetValue<bool>() is false).Select(t => t!["summary"]!.GetValue<string>()).ToList();
        await Assert.That(failed).IsEmpty().Because(string.Join("; ", failed));
        var qty = trace[2]!["data"]!["instance"]!["properties"]!.AsArray()
            .Single(p => p!["name"]!.GetValue<string>() == "Qty")!["value"]!.GetValue<string>();
        await Assert.That(qty).IsEqualTo("2");

        var dsl = h.Export(ws, "dsl");
        await Assert.That(dsl.Success).IsTrue().Because(dsl.Summary);
        await Assert.That(dsl.Content).Contains("uses storage");
        await Assert.That(dsl.Content).Contains("uses sqlite");
        await Assert.That(dsl.Content).Contains("uses http");

        var csharp = h.Export(ws, "csharp");
        await Assert.That(csharp.Success).IsTrue().Because(csharp.Summary);
        await Assert.That(csharp.Content).IsNotNull();
        await Assert.That(csharp.Content!).Contains("class Item");
    }

    /// <summary>
    /// A csharp export says what the printed module needs to compile (#490): a Poly.Runtime
    /// reference, and no EF Core claim when the export carries no DbContext.
    /// </summary>
    [Test]
    public async Task Export_CSharp_SummaryNamesTheRuntimeDependency() {
        var h = PolySurfaceHarness.New();
        var ws = h.Open("Compiled");

        var define = h.Define(ws, """
            domain Compiled
            uses sqlite

            Widget: entity {
              Name: Text
            }
            """);
        await Assert.That(define.Success).IsTrue().Because(define.Summary);

        var csharp = h.Export(ws, "csharp");
        await Assert.That(csharp.Success).IsTrue().Because(csharp.Summary);
        await Assert.That(csharp.Summary).Contains(Poly.Compilation.CSharpHostDependencies.Requirement(DomainSession.Create([], new SessionOptions(ProductCatalog.Model, []))));
        await Assert.That(csharp.Summary).DoesNotContain("EntityFrameworkCore");
        await Assert.That(csharp.Summary).DoesNotContain("Poly.Runtime");
    }
    [Test]
    public async Task Harness_Edit_RoundTrips() {
        var h = PolySurfaceHarness.New();
        var ws = h.Open("Catalog");
        await Assert.That(h.Define(ws, SellableShape).Success).IsTrue();

        var edited = h.Edit(ws, """[{"op":"add","parent":"Item","dsl":"Amount: Number"}]""");

        await Assert.That(edited.Success).IsTrue().Because(edited.Summary);
        await Assert.That(edited.Revision).IsEqualTo(2L);
        var dsl = h.Export(ws, "dsl");
        await Assert.That(dsl.Content).Contains("Amount: Number");
    }

    [Test]
    public async Task Harness_Inspect_OverviewAndEntity() {
        var h = PolySurfaceHarness.New();
        var ws = h.Open("Catalog");
        await Assert.That(h.Define(ws, SellableShape).Success).IsTrue();

        var overview = h.Inspect(ws);
        var entity = h.Inspect(ws, "Item");

        await Assert.That(overview.Success).IsTrue().Because(overview.Summary);
        await Assert.That(overview.Data!["entityNames"]!.AsArray().Select(n => n!.GetValue<string>())).Contains("Item");
        await Assert.That(entity.Success).IsTrue().Because(entity.Summary);
        await Assert.That(entity.Summary).Contains("Entity 'Item'");
    }

    [Test]
    public async Task Harness_RejectedDefine_ReportsFindings_NotAnException() {
        var h = PolySurfaceHarness.New();
        var ws = h.Open("V2");
        var applied = h.Define(ws, Valid);
        await Assert.That(applied.Success).IsTrue().Because(applied.Summary);

        var rejected = h.Define(ws, Invalid);

        await Assert.That(rejected.Success).IsFalse();
        await Assert.That(rejected.Findings.Any(f => f.Code == "DMEFF008")).IsTrue()
            .Because(string.Join("; ", rejected.Findings.Select(f => f.Code)));
        await Assert.That(rejected.Revision).IsEqualTo(applied.Revision);
    }

    [Test]
    public async Task Define_DryRun_OfAValidDocument_DoesNotApply() {
        var h = PolySurfaceHarness.New();
        var ws = h.Open("V2");

        var dry = h.Define(ws, Valid, apply: false);

        await Assert.That(dry.Success).IsTrue().Because(dry.Summary);
        await Assert.That(dry.Summary).StartsWith("Dry run");
        await Assert.That(dry.Revision).IsEqualTo(0L);
        await Assert.That(h.Inspect(ws).Data!["entityCount"]!.GetValue<int>()).IsEqualTo(0);
    }

    [Test]
    public async Task Define_DryRun_OfAnInvalidDocument_ReportsFindingsAndKeepsRevision() {
        var h = PolySurfaceHarness.New();
        var ws = h.Open("V2");
        await Assert.That(h.Define(ws, Valid).Revision).IsEqualTo(1L);

        var dry = h.Define(ws, Invalid, apply: false);

        await Assert.That(dry.Success).IsFalse();
        await Assert.That(dry.Findings.Any(f => f.Code == "DMEFF008")).IsTrue()
            .Because(string.Join("; ", dry.Findings.Select(f => f.Code)));
        await Assert.That(dry.Revision).IsEqualTo(1L);
    }

    [Test]
    public async Task Define_DryRun_OfAParseError_ReportsAPositionedFinding() {
        var h = PolySurfaceHarness.New();
        var ws = h.Open("V2");

        var dry = h.Define(ws, "domain Broken\nItem: entity {\n  Name Text\n}", apply: false);

        await Assert.That(dry.Success).IsFalse().Because(dry.Summary);
        await Assert.That(dry.Findings).IsNotEmpty().Because(dry.Summary);
        await Assert.That(dry.Findings.Any(f => f.Line is not null)).IsTrue()
            .Because(string.Join("; ", dry.Findings.Select(f => $"{f.Code}@{f.Line}:{f.Column} {f.Message}")));
        await Assert.That(dry.Revision).IsEqualTo(0L);
    }

    [Test]
    public async Task Check_Expression_EvaluatesAgainstBindings() {
        var h = PolySurfaceHarness.New();
        var ws = h.Open("V2");
        await Assert.That(h.Define(ws, Valid).Success).IsTrue();

        var check = h.Check(ws, expression: "Total > 100", bindings: """{"Total":150}""");

        await Assert.That(check.Success).IsTrue().Because(check.Summary);
        await Assert.That(check.Data!["verdict"]!.GetValue<string>()).IsEqualTo("proven");
        await Assert.That(check.Data["result"]!.GetValue<bool>()).IsTrue();
    }

    private const string Orders = """
        domain Stages
        Order: entity {
          Memo: Text
          Draft: stage {
            Cancel: action { transition to Closed }
            Activate: action { transition to Active }
          }
          Active: stage {
            Cancel: action require not Ready { transition to Closed }
          }
          Closed: stage { }
          Ready: policy { Memo is "m" }
        }
        """;

    private static string OpenWith(PolySurfaceHarness h, string name, string poly) {
        var ws = h.Open(name);
        var define = h.Define(ws, poly);
        if (!define.Success)
            throw new InvalidOperationException(define.Summary);
        return ws;
    }

    [Test]
    public async Task Simulate_StopOnErrorFalse_ContinuesPastAFailedStep() {
        var h = PolySurfaceHarness.New();
        var ws = OpenWith(h, "Continue", Orders);
        SimStep[] steps = [
            SimStep.Create("Order", """{"Memo":"m"}""", alias: "o"),
            SimStep.Invoke("o", "NoSuchAction"),
            SimStep.Get("o"),
        ];

        var stopped = h.Simulate(ws, steps, reset: true);
        var continued = h.Simulate(ws, steps, reset: true, stopOnError: false);

        await Assert.That(stopped.Steps.Count).IsEqualTo(2);
        await Assert.That(stopped.Step(1).Ok).IsFalse();
        await Assert.That(continued.Success).IsTrue().Because(continued.Summary);
        await Assert.That(continued.Steps.Count).IsEqualTo(3);
        await Assert.That(continued.Step(1).Ok).IsFalse();
        await Assert.That(continued.Step(2).Ok).IsTrue().Because(continued.Step(2).Summary);
    }


    private const string NumberText = """
        domain NumberText
        Thing: entity {
          Whole: Number optional
          Money: Decimal optional
          Label: Text optional
          Flag: Boolean optional
        }
        """;

    private static string NumberTextWorkspace(string tag) =>
        OpenWith(McpTestTools.Surface, "NumText" + tag + Guid.NewGuid().ToString("N"), NumberText);

    // The v1 tool is the reference on purpose: this parity pin is freed by M-13 (SurfaceParityTests' row).
    [Test]
    [Arguments("Whole", "1.0")]
    [Arguments("Whole", "199.50")]
    [Arguments("Whole", "1")]
    [Arguments("Whole", "1.5")]
    [Arguments("Whole", "1e2")]
    [Arguments("Whole", "1234567890123456789")]
    [Arguments("Whole", "1234567890123456789.0123456789")]
    [Arguments("Whole", "\"1.0\"")]
    [Arguments("Whole", "null")]
    [Arguments("Money", "1.0")]
    [Arguments("Money", "199.50")]
    [Arguments("Money", "1")]
    [Arguments("Money", "1.5")]
    [Arguments("Money", "1e2")]
    [Arguments("Money", "1234567890123456789")]
    [Arguments("Money", "1234567890123456789.0123456789")]
    [Arguments("Money", "\"1.0\"")]
    [Arguments("Money", "null")]
    [Arguments("Label", "\"1.0\"")]
    [Arguments("Label", "null")]
    [Arguments("Flag", "true")]
    [Arguments("Flag", "null")]
    [Arguments("Flag", "\"true\"")]
    public async Task Create_NumberText_ReachesTheRuntimeAsV1DirectCallGivesIt(string property, string literal) {
        var json = "{\"" + property + "\":" + literal + "}";
        var v1Ws = NumberTextWorkspace("A");
        var v2Ws = NumberTextWorkspace("B");

        var v1 = McpTestTools.Runtime.CreateInstance(v1Ws, "Thing", json);
        var v2 = McpTestTools.Surface.Create(v2Ws, "Thing", json);

        await Assert.That(v2.Ok).IsEqualTo(v1.Success).Because($"{json}: v1 '{v1.Message}' vs harness '{v2.Summary}'");
        if (!v1.Success) {
            await Assert.That(v2.Summary).IsEqualTo(v1.Message);
            return;
        }

        var v1Instance = JsonSerializer.SerializeToNode(v1.Data)!["instance"]!;
        var v1Id = v1Instance["instanceId"]!.GetValue<string>();
        await Assert.That(v2.Summary.Replace(v2.InstanceId, "<id>")).IsEqualTo(v1.Message.Replace(v1Id, "<id>"));
        var v1Properties = v1Instance["properties"]!.ToJsonString();
        var v2Properties = v2.Data!["instance"]!["properties"]!.ToJsonString();
        await Assert.That(v2Properties).IsEqualTo(v1Properties);

        McpTestTools.Store.TryGet(v1Ws, out var v1State);
        McpTestTools.Store.TryGet(v2Ws, out var v2State);
        var stored1 = v1State!.InstanceMap[v1Id].TryGetValue(property, out var a) ? a : null;
        var stored2 = v2State!.InstanceMap[v2.InstanceId].TryGetValue(property, out var b) ? b : null;
        await Assert.That(stored2?.GetType()).IsEqualTo(stored1?.GetType());
        await Assert.That(Convert.ToString(stored2, CultureInfo.InvariantCulture))
            .IsEqualTo(Convert.ToString(stored1, CultureInfo.InvariantCulture));
    }
}