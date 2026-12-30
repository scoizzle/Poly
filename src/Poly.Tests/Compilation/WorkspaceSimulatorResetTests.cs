using Poly.Compilation;

namespace Poly.Tests.Compilation;

/// <summary>Slice 2: WorkspaceSimulator.Reset clears every domain's instances while keeping its executor.</summary>
public sealed class WorkspaceSimulatorResetTests {
    private const string Doc = """
        domain ResetWorkspace
        Metric: entity {
          Key: Text unique
          Value: Number default(0)
          Inc: action { assign Value to Value + 1 }
        }
        """;

    [Test]
    public async Task Reset_ClearsInstancesAndKeys_AndKeepsExecutorAndCompiledBodies() {
        var compiled = HostCompilation
            .CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([new WorkspaceDocument("reset.poly", Doc)]);
        await Assert.That(compiled.Succeeded).IsTrue();
        var simulator = new WorkspaceSimulator(compiled);

        var created = simulator.Create("resetworkspace", "Metric", new Dictionary<string, object?> { ["Key"] = "K" });
        await Assert.That(created.Succeeded).IsTrue().Because(created.Message ?? "");
        var oldId = created.InstanceId!;
        var first = simulator.Invoke("resetworkspace", oldId, "Inc");
        await Assert.That(first.Succeeded).IsTrue().Because(first.Message ?? "");
        var executor = simulator.ExecutorIfCreated("resetworkspace");
        await Assert.That(executor).IsNotNull();
        var body = executor!.CompiledBodyFor("Metric", "Inc");
        var compiles = executor.CompileCount;
        await Assert.That(body).IsNotNull();

        simulator.Reset();

        await Assert.That(simulator.Instances("resetworkspace")).IsEmpty();
        await Assert.That(simulator.FindInstance("resetworkspace", oldId)).IsNull();
        var again = simulator.Create("resetworkspace", "Metric", new Dictionary<string, object?> { ["Key"] = "K" });
        await Assert.That(again.Succeeded).IsTrue()
            .Because("the unique key was cleared with the old instance: " + (again.Message ?? ""));
        var second = simulator.Invoke("resetworkspace", again.InstanceId!, "Inc");
        await Assert.That(second.Succeeded).IsTrue().Because(second.Message ?? "");
        await Assert.That(ReferenceEquals(simulator.ExecutorIfCreated("resetworkspace"), executor)).IsTrue();
        await Assert.That(executor.CompileCount).IsEqualTo(compiles);
        await Assert.That(ReferenceEquals(executor.CompiledBodyFor("Metric", "Inc"), body)).IsTrue();
    }
}
