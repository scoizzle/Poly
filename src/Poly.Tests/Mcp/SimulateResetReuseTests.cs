namespace Poly.Tests.Mcp;

/// <summary>
/// Slice 2: reset clears every instance and reserved key while keeping the executor's analysis
/// and compiled action bodies. The next scenario runs on a clean state without lowering,
/// analyzing or compiling the action body again.
/// </summary>
public sealed class SimulateResetReuseTests {
    private const string Doc = """
        domain ResetReuse
        Metric: entity {
          Key: Text unique
          Value: Number default(0)
          Inc: action { assign Value to Value + 1 }
        }
        """;

    [Test]
    public async Task Simulate_Reset_ClearsAllInstanceState_AndKeepsExecutorAndCompiledBodies() {
        var h = PolySurfaceHarness.New();
        var ws = h.Open("ResetReuse");
        await Assert.That(h.Define(ws, Doc).Success).IsTrue();

        var first = h.Create(ws, "Metric", """{"Key":"K"}""");
        await Assert.That(first.Ok).IsTrue().Because(first.Summary);
        var oldId = first.InstanceId;
        await Assert.That(h.Invoke(ws, oldId, "Inc").Ok).IsTrue();
        await Assert.That(h.Get(ws, oldId).Property("Value")).IsEqualTo("1");

        await Assert.That(h.Store.TryGet(ws, out var before)).IsTrue();
        var executor = before.ExecutorIfCreated;
        await Assert.That(executor).IsNotNull();
        var body = executor!.CompiledBodyFor("Metric", "Inc");
        await Assert.That(body).IsNotNull();
        var compiles = executor.CompileCount;
        await Assert.That(compiles).IsGreaterThan(0);

        var resetted = h.Simulate(ws,
            """
            [{"op":"list","entity":"Metric"},
             {"op":"create","entity":"Metric","properties":{"Key":"K"},"as":"m"},
             {"op":"invoke","instanceId":"m","action":"Inc"},
             {"op":"get","instanceId":"m"}]
            """,
            reset: true);
        await Assert.That(resetted.Success).IsTrue().Because(resetted.Summary);
        await Assert.That(resetted.Step(0).Ok).IsTrue();
        await Assert.That(resetted.Step(0).Data!["count"]!.GetValue<int>()).IsEqualTo(0)
            .Because("reset cleared every existing instance");
        await Assert.That(resetted.Step(1).Ok).IsTrue()
            .Because("the unique key reserved by the old instance was cleared with it: " + resetted.Step(1).Summary);
        await Assert.That(resetted.Step(2).Ok).IsTrue().Because(resetted.Step(2).Summary);
        await Assert.That(resetted.Step(3).Property("Value")).IsEqualTo("1")
            .Because("the fresh instance starts from default(0), not the old instance's value");
        var newId = resetted.Step(1).InstanceId;
        await Assert.That(newId).IsNotEqualTo(oldId);

        var oldLookup = h.Get(ws, oldId);
        await Assert.That(oldLookup.Ok).IsFalse()
            .Because("an instance from before the reset is gone");

        await Assert.That(h.Store.TryGet(ws, out var after)).IsTrue();
        await Assert.That(ReferenceEquals(after.ExecutorIfCreated, executor)).IsTrue()
            .Because("reset keeps the executor's analysis and compiled bodies");
        await Assert.That(after.ExecutorIfCreated!.CompileCount).IsEqualTo(compiles)
            .Because("the action body was not compiled again after reset");
        await Assert.That(ReferenceEquals(after.ExecutorIfCreated.CompiledBodyFor("Metric", "Inc"), body)).IsTrue();
        await Assert.That(after.InstanceMap.Count).IsEqualTo(1);
    }
}
