using System.ComponentModel;
using System.Reflection;

using Poly.Mcp.Surface;

namespace Poly.Tests.Mcp;

/// <summary>
/// The <c>poly_simulate</c> step contract (#536, #609). Every op's key set is published — in the
/// tool description an agent reads first and in the guide — and a key outside that set is a failed
/// step naming the valid ones, never a silent no-op or a misleading "Missing argument".
/// </summary>
public class SimulateStepContractTests {
    private const string Probe = """
        domain StepProbe
        A: entity {
          Total: Number default(0)
          Add: action (n: Number) { assign Total to Total + n }
        }
        """;

    private static (PolySurfaceHarness Harness, string Workspace) Workspace() {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("StepProbe");
        var defined = harness.Define(workspace, Probe);
        if (!defined.Success)
            throw new InvalidOperationException(defined.Summary);
        return (harness, workspace);
    }

    /// <summary>#536: the documented key is <c>args</c>; <c>arguments</c> is a caller error on that step.</summary>
    [Test]
    public async Task Invoke_UnknownArgsKey_IsAFailedStepNamingArgs() {
        var (harness, workspace) = Workspace();

        var run = harness.Simulate(workspace, """
            [{"op":"create","entity":"A","properties":{},"as":"a"},
             {"op":"invoke","instanceId":"a","action":"Add","arguments":{"n":5}}]
            """);

        await Assert.That(run.Step(0).Ok).IsTrue().Because(run.Step(0).Summary);
        await Assert.That(run.Step(1).Ok).IsFalse();
        await Assert.That(run.Step(1).Summary).Contains("'arguments'");
        await Assert.That(run.Step(1).Summary).Contains("args");
        await Assert.That(run.Step(1).Summary).DoesNotContain("Missing argument");
    }

    /// <summary>#536: a misspelled key on create or get used to be dropped and the scenario still "succeeded".</summary>
    [Test]
    public async Task UnknownKeyOnCreateOrGet_IsAFailedStep_NotASilentSuccess() {
        var (harness, workspace) = Workspace();

        var createTypo = harness.Simulate(workspace, """
            [{"op":"create","entity":"A","properties":{},"bogusfield":1}]
            """);
        await Assert.That(createTypo.Step(0).Ok).IsFalse();
        await Assert.That(createTypo.Step(0).Summary).Contains("'bogusfield'");
        await Assert.That(createTypo.Step(0).Summary).Contains("entity");
        await Assert.That(createTypo.Step(0).Summary).Contains("properties");

        var created = harness.Create(workspace, "A");
        await Assert.That(created.Ok).IsTrue().Because(created.Summary);
        var getTypo = harness.Simulate(workspace, $$"""
            [{"op":"get","instanceId":"{{created.InstanceId}}","zzz":1}]
            """);
        await Assert.That(getTypo.Step(0).Ok).IsFalse();
        await Assert.That(getTypo.Step(0).Summary).Contains("'zzz'");
        await Assert.That(getTypo.Step(0).Summary).Contains("instanceId");
    }

    private const string WorkspaceProbe = """
        domain StepProbeWs
        A: entity {
          Id: Text
          Total: Number default(0)
          Add: action (n: Number) { assign Total to Total + n }
        }
        """;

    private static (PolySurfaceHarness Harness, string Workspace) WorkspaceSimulator() {
        var dir = Poly.Tests.Hosting.HostingTestSupport.TempDir();
        File.WriteAllText(Path.Combine(dir, "step_probe.poly"), WorkspaceProbe);
        var harness = PolySurfaceHarness.New();
        var opened = harness.DefineImplicit(path: dir);
        if (!opened.Success || opened.Workspace is null)
            throw new InvalidOperationException(opened.Summary);
        return (harness, opened.Workspace);
    }

    [Test]
    public async Task WorkspaceSimulate_NonStringOp_IsAFailedStepWithTrace() {
        var (harness, workspace) = WorkspaceSimulator();

        var run = harness.Simulate(workspace, """
            [{"op":"create","domain":"stepprobews","entity":"A","properties":{"Id":"a1"},"as":"a"},
             {"op":123},
             {"op":"list","domain":"stepprobews","entity":"A"}]
            """, stopOnError: false);

        await Assert.That(run.Success).IsTrue().Because(run.Summary);
        await Assert.That(run.Steps.Count).IsEqualTo(3);
        await Assert.That(run.Step(0).Ok).IsTrue().Because(run.Step(0).Summary);
        await Assert.That(run.Step(1).Ok).IsFalse();
        await Assert.That(run.Step(1).Summary).IsNotEmpty();
        await Assert.That(run.Step(2).Ok).IsTrue().Because(run.Step(2).Summary);
    }

    [Test]
    public async Task WorkspaceSimulate_NonStringAs_IsAFailedStepWithTrace() {
        var (harness, workspace) = WorkspaceSimulator();

        var run = harness.Simulate(workspace, """
            [{"op":"create","domain":"stepprobews","entity":"A","properties":{"Id":"a1"},"as":7},
             {"op":"list","domain":"stepprobews","entity":"A"}]
            """, stopOnError: false);

        await Assert.That(run.Success).IsTrue().Because(run.Summary);
        await Assert.That(run.Steps.Count).IsEqualTo(2);
        await Assert.That(run.Step(0).Ok).IsFalse();
        await Assert.That(run.Step(0).Summary).IsNotEmpty();
        await Assert.That(run.Step(1).Ok).IsTrue().Because(run.Step(1).Summary);
    }

    /// <summary>#609: the description points to the step reference resource, which names every op and field.</summary>
    [Test]
    public async Task ToolDescription_PointsToTheStepReferenceWhichNamesEveryOpAndItsFields() {
        var description = typeof(PolySurfaceTools)
            .GetMethod(nameof(PolySurfaceTools.Simulate))!
            .GetCustomAttribute<DescriptionAttribute>()!
            .Description;
        await Assert.That(description).Contains("poly://guide/simulate");
        var reference = PolyGuide.Text("simulate");
        await Assert.That(reference).IsNotNull();

        foreach (var fragment in new[] {
            "create", "entity", "properties", "as",
            "link", "sourceInstanceId", "relationship", "targetInstanceId",
            "unlink",
            "invoke", "instanceId", "action", "args",
            "evaluate", "policy",
            "get",
            "list",
        })
            await Assert.That(reference!).Contains(fragment);
    }

    /// <summary>#609: the same contract has a guide section, reachable by number or title.</summary>
    [Test]
    public async Task Guide_HasASimulateSection_ListingEveryOpAndItsFields() {
        var harness = PolySurfaceHarness.New();
        var byTitle = harness.Guide("Simulating a scenario");
        await Assert.That(byTitle.Success).IsTrue().Because(byTitle.Summary);

        var text = byTitle.Data!["guide"]!.GetValue<string>();
        foreach (var fragment in new[] {
            "create", "properties",
            "link", "sourceInstanceId", "targetInstanceId", "relationship",
            "invoke", "action", "args",
            "evaluate", "policy",
            "instanceId",
        })
            await Assert.That(text).Contains(fragment);
    }
}