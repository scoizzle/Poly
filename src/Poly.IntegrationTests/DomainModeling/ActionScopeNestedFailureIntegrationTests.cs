using System.Collections;
using System.Reflection;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// #1544 end to end through generated C#: a failing nested action restores the caller's whole
/// frame but leaves it ambient and poisoned. Later actions must not open and commit a fresh root;
/// the root token completes the frame and only then does a fresh action run.
/// </summary>
public class ActionScopeNestedFailureIntegrationTests {
    private const string Dsl = """
        domain Atomic
        Doc: entity {
          Title: Text default("v1")
          Rev: Number default(0)
          Gate: policy { Rev < 1 }
          Apply(text: Text): action require Gate {
            assign Title to text
            assign Rev to Rev + 1
          }
        }
        """;

    private const string HandlerDsl = """
        domain AtomicHandler
        Owner: entity {
          Count: Number default(0)
          Flag: Text default("")
          items: many Item
          Never: policy { Count > 100 }
          Y: action require Never { assign Count to Count + 1 }
          Add: action { create in items { } }
          Run: action { for i in items { invoke i.Finish } }
          Mark: action { assign Flag to "ok" }
          when items Done { invoke Y }
        }
        Item: entity {
          owner: Owner via items
          Open: stage { Finish: action { transition to Done } }
          Done: stage { }
        }
        """;

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static Exception Unwrap(Exception exception) =>
        exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;

    private static object InvokeAction(object instance, string action, params object?[] args) =>
        instance.GetType().GetMethod(action, Any)!.Invoke(instance, args)!;

    private static bool IsSuccess(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess", Any)!.GetValue(result)!;

    private static object? Read(object instance, string property) =>
        instance.GetType().GetProperty(property, Any)!.GetValue(instance);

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
    public async Task Printed_NestedFailurePoisonsRoot_LaterActionThrows_AndRootRollbackRecovers() {
        var module = PrintedModule.For(Dsl);
        var assembly = module.Assembly.Value;
        var doc = ExportedCSharp.CreateEntity(assembly, "Doc");

        var root = PrintedSupport.ActionScopeCall(assembly, "Begin")!;
        await Assert.That(IsSuccess(InvokeAction(doc, "Apply", "v2"))).IsTrue();
        await Assert.That(Read(doc, "Title")).IsEqualTo("v2");
        await Assert.That(Read(doc, "Rev")).IsEqualTo(1L);

        await Assert.That(IsSuccess(InvokeAction(doc, "Apply", "never"))).IsFalse();
        await Assert.That(Read(doc, "Title")).IsEqualTo("v1");
        await Assert.That(Read(doc, "Rev")).IsEqualTo(0L);
        await Assert.That(PrintedSupport.HasOpenScope(assembly)).IsFalse();

        var blocked = Capture(() => InvokeAction(doc, "Apply", "v3"));
        await Assert.That(blocked).IsNotNull();
        await Assert.That(blocked!.GetType().Name).IsEqualTo("InvalidOperationException");
        await Assert.That(Read(doc, "Title")).IsEqualTo("v1");
        await Assert.That(Read(doc, "Rev")).IsEqualTo(0L);
        await Assert.That(PrintedSupport.HasOpenScope(assembly)).IsFalse();

        PrintedSupport.ActionScopeCall(assembly, "Rollback", root);
        await Assert.That(PrintedSupport.HasOpenScope(assembly)).IsFalse();

        await Assert.That(IsSuccess(InvokeAction(doc, "Apply", "v3"))).IsTrue();
        await Assert.That(Read(doc, "Title")).IsEqualTo("v3");
        await Assert.That(Read(doc, "Rev")).IsEqualTo(1L);
        await Assert.That(PrintedSupport.HasOpenScope(assembly)).IsFalse();
    }

    [Test]
    public async Task Printed_HandlerFailurePoisonsRoot_LaterActionThrows_AndRootRollbackRecovers() {
        var module = PrintedModule.For(HandlerDsl);
        var assembly = module.Assembly.Value;
        var owner = ExportedCSharp.CreateEntity(assembly, "Owner");
        await Assert.That(IsSuccess(InvokeAction(owner, "Add"))).IsTrue();
        await Assert.That(((ICollection)Read(owner, "Items")!).Count).IsEqualTo(1);

        var root = PrintedSupport.ActionScopeCall(assembly, "Begin")!;
        await Assert.That(IsSuccess(InvokeAction(owner, "Run"))).IsFalse();
        await Assert.That(Read(owner, "Count")).IsEqualTo(0L);
        await Assert.That(Read(owner, "Flag")).IsEqualTo("");
        await Assert.That(PrintedSupport.HasOpenScope(assembly)).IsFalse();

        var blocked = Capture(() => InvokeAction(owner, "Mark"));
        await Assert.That(blocked).IsNotNull();
        await Assert.That(blocked!.GetType().Name).IsEqualTo("InvalidOperationException");
        await Assert.That(Read(owner, "Flag")).IsEqualTo("");
        await Assert.That(PrintedSupport.HasOpenScope(assembly)).IsFalse();

        PrintedSupport.ActionScopeCall(assembly, "Rollback", root);
        await Assert.That(PrintedSupport.HasOpenScope(assembly)).IsFalse();

        await Assert.That(IsSuccess(InvokeAction(owner, "Mark"))).IsTrue();
        await Assert.That(Read(owner, "Flag")).IsEqualTo("ok");
        await Assert.That(PrintedSupport.HasOpenScope(assembly)).IsFalse();
    }
}
