namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>Slice 2: ModuleInstanceExecutor.Reset clears instances and storage keys but keeps compiled bodies.</summary>
public sealed class ModuleInstanceExecutorResetTests {
    private const string Dsl = """
        domain ResetDirect
        Widget: entity {
          Code: Text unique
          Value: Number default(0)
          Inc: action { assign Value to Value + 1 }
          Relabel: action (code: Text) { assign Code to code }
        }
        """;

    private static Dictionary<string, object?> Values(params (string Key, object? Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    [Test]
    public async Task Reset_ClearsInstancesAndKeys_KeepsCompiledActionBodies() {
        var domain = StorageDomain.Lowered(Dsl);
        var executor = new ModuleInstanceExecutor(domain);
        var created = executor.Create("Widget", Values(("Code", "A")));
        await Assert.That(created.Succeeded).IsTrue();
        var widget = created.Instance!;
        var relabel = executor.Invoke(widget, "Relabel", Values(("code", "B")));
        await Assert.That(relabel.Succeeded).IsTrue().Because(relabel.Error ?? "");
        var body = executor.CompiledBodyFor("Widget", "Relabel");
        var compiles = executor.CompileCount;
        await Assert.That(body).IsNotNull();
        await Assert.That(executor.Port.Exists("ResetDirect.Widget", "Code", "B")).IsTrue();

        executor.Reset();

        await Assert.That(executor.Instances).IsEmpty();
        await Assert.That(executor.TryGet(widget.Id, out _)).IsFalse();
        await Assert.That(executor.Port.Exists("ResetDirect.Widget", "Code", "B")).IsFalse()
            .Because("reset clears the storage port keys along with the instances");
        var again = executor.Create("Widget", Values(("Code", "A")));
        await Assert.That(again.Succeeded).IsTrue().Because(again.Error ?? "");
        var reused = executor.Invoke(again.Instance!, "Relabel", Values(("code", "C")));
        await Assert.That(reused.Succeeded).IsTrue().Because(reused.Error ?? "");
        await Assert.That(executor.CompileCount).IsEqualTo(compiles)
            .Because("reset keeps the compiled action bodies");
        await Assert.That(ReferenceEquals(executor.CompiledBodyFor("Widget", "Relabel"), body)).IsTrue();
    }
}
