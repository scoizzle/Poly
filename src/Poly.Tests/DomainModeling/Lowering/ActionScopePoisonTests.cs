using System.Reflection;

using Poly.DomainModeling.Runtime;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// A failing nested action is a savepoint: it restores only its own mutations, leaves the outer
/// <c>ActionScope</c> open and usable, and the outer token can still commit or roll back the whole frame.
/// </summary>
public class ActionScopePoisonTests {
    private const string Dsl = """
        domain Atomic
        Doc: entity {
          Title: Text default("v1")
          Rev: Number default(0)
          Gate: policy { Rev < 1 }
          Rename(text: Text): action {
            assign Title to text
          }
          Apply(text: Text): action require Gate {
            assign Title to text
            assign Rev to Rev + 1
          }
        }
        """;

    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static Exception Unwrap(Exception exception) =>
        exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;

    private static object InvokeAction(object instance, string action, params object?[] args) =>
        instance.GetType().GetMethod(action, AnyInstance)!.Invoke(instance, args)!;

    private static bool IsSuccess(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess", AnyInstance)!.GetValue(result)!;

    private static object? Read(object instance, string property) =>
        instance.GetType().GetProperty(property, AnyInstance)!.GetValue(instance);

    private static Exception? Capture(Action operation) {
        try {
            operation();
            return null;
        }
        catch (Exception exception) {
            return Unwrap(exception);
        }
    }

    [Test]
    public async Task Printed_NestedFailureRollsBackOnlyNested_OuterContinuesAndRollsBack() {
        var module = PrintedModule.For(Dsl);
        var assembly = module.Assembly.Value;
        var doc = ExportedCSharp.CreateEntity(assembly, "Doc");

        var root = PrintedSupport.ActionScopeCall(assembly, "Begin")!;
        await Assert.That(IsSuccess(InvokeAction(doc, "Apply", "v2"))).IsTrue();
        await Assert.That(Read(doc, "Title")).IsEqualTo("v2");
        await Assert.That(Read(doc, "Rev")).IsEqualTo(1L);

        await Assert.That(IsSuccess(InvokeAction(doc, "Rename", "v2b"))).IsTrue();
        await Assert.That(IsSuccess(InvokeAction(doc, "Apply", "never"))).IsFalse();
        await Assert.That(Read(doc, "Title")).IsEqualTo("v2b");
        await Assert.That(Read(doc, "Rev")).IsEqualTo(1L);
        await Assert.That(PrintedSupport.HasOpenScope(assembly)).IsTrue();

        await Assert.That(IsSuccess(InvokeAction(doc, "Rename", "v3"))).IsTrue();
        await Assert.That(Read(doc, "Title")).IsEqualTo("v3");

        PrintedSupport.ActionScopeCall(assembly, "Rollback", root);
        await Assert.That(PrintedSupport.HasOpenScope(assembly)).IsFalse();
        await Assert.That(Read(doc, "Title")).IsEqualTo("v1");
        await Assert.That(Read(doc, "Rev")).IsEqualTo(0L);

        await Assert.That(IsSuccess(InvokeAction(doc, "Apply", "v3"))).IsTrue();
        await Assert.That(Read(doc, "Title")).IsEqualTo("v3");
        await Assert.That(Read(doc, "Rev")).IsEqualTo(1L);
        await Assert.That(PrintedSupport.HasOpenScope(assembly)).IsFalse();
    }

    [Test]
    public async Task Simulator_NestedFailureRollsBackOnlyNested_OuterContinuesAndRollsBack() {
        var (_, _, exec) = EvolvedDomain.Executable(Dsl);
        var doc = exec.Create("Doc", new Dictionary<string, object?>()).Instance!;
        static object? BagValue(ModuleInstance instance, string key) =>
            instance.Bag.TryGetValue(key, out var value) ? value : null;

        var root = exec.BeginActionScope();
        var ok = ModuleScopeOnly.Invoke(exec, doc, "Apply", new Dictionary<string, object?> { ["text"] = "v2" });
        await Assert.That(ok.IsSuccess).IsTrue();
        await Assert.That(BagValue(doc, "Title")).IsEqualTo("v2");
        await Assert.That(Convert.ToInt64(BagValue(doc, "Rev") ?? 0L)).IsEqualTo(1L);

        var renamed = ModuleScopeOnly.Invoke(exec, doc, "Rename", new Dictionary<string, object?> { ["text"] = "v2b" });
        await Assert.That(renamed.IsSuccess).IsTrue();
        var bad = ModuleScopeOnly.Invoke(exec, doc, "Apply", new Dictionary<string, object?> { ["text"] = "never" });
        await Assert.That(bad.IsSuccess).IsFalse();
        await Assert.That(BagValue(doc, "Title")).IsEqualTo("v2b");
        await Assert.That(Convert.ToInt64(BagValue(doc, "Rev") ?? 0L)).IsEqualTo(1L);
        await Assert.That(exec.ActionScopeHasOpenScope).IsTrue();

        var next = ModuleScopeOnly.Invoke(exec, doc, "Rename", new Dictionary<string, object?> { ["text"] = "v3" });
        await Assert.That(next.IsSuccess).IsTrue();
        await Assert.That(BagValue(doc, "Title")).IsEqualTo("v3");

        exec.RollbackActionScope(root);
        await Assert.That(exec.ActionScopeHasOpenScope).IsFalse();
        await Assert.That(BagValue(doc, "Title")).IsEqualTo("v1");
        await Assert.That(Convert.ToInt64(BagValue(doc, "Rev") ?? 0L)).IsEqualTo(0L);

        var fresh = ModuleScopeOnly.Invoke(exec, doc, "Apply", new Dictionary<string, object?> { ["text"] = "v3" });
        await Assert.That(fresh.IsSuccess).IsTrue();
        await Assert.That(BagValue(doc, "Title")).IsEqualTo("v3");
        await Assert.That(Convert.ToInt64(BagValue(doc, "Rev") ?? 0L)).IsEqualTo(1L);
        await Assert.That(exec.ActionScopeHasOpenScope).IsFalse();
    }
}
