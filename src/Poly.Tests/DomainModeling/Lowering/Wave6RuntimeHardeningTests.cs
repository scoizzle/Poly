using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.CSharp;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Wave 6B runtime hardening: required reference arguments fail closed as Required (never an NRE),
/// required root inputs are non-nullable with no default, non-nullable value parameters carry no
/// always-false null guard, required navigation attach guards are not redundant, and append-only
/// collection snapshots use a count watermark instead of copying the whole list.
/// </summary>
public sealed class Wave6RuntimeHardeningTests {
    private const string GuardDsl = """
        domain Guard
        Doc: entity {
          Title: Text default("v1")
          Count: Number default(0)
          Rename(text: Text): action require Length(text) > 0 {
            assign Title to text
            assign Count to Count + 1
          }
        }
        Owner: entity {
          Name: Text
          Age: Number
          items: many Item
          Add: action (nickname: Text) {
            create in items { Code: nickname }
          }
        }
        Item: entity {
          Code: Text length(1, 1)
          owner: Owner
        }
        """;

    private const string SnapshotDsl = """
        domain Logging
        AuditLog: entity {
          entries: many Entry
          Record: action (documentRef: Text) {
            create in entries { Document: documentRef }
          }
        }
        Entry: entity {
          Document: Text
        }
        """;

    private static readonly BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static (string Cs, Assembly Assembly) Print(string dsl, string name) {
        var module = PrintedModule.For(dsl);
        return (module.Cs, module.Assembly.Value);
    }

    private static Exception Unwrap(Exception exception) =>
        exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;

    private static (bool Success, string? Kind, string? Message) InvokeResult(object instance, string action, params object?[] args) {
        try {
            var result = instance.GetType().GetMethod(action, AnyInstance)!.Invoke(instance, args)!;
            var success = (bool)result.GetType().GetProperty("IsSuccess", AnyInstance)!.GetValue(result)!;
            var error = result.GetType().GetProperty("Error", AnyInstance)!.GetValue(result);
            return (success,
                error?.GetType().GetProperty("Kind", AnyInstance)?.GetValue(error)?.ToString(),
                error?.GetType().GetProperty("Message", AnyInstance)?.GetValue(error)?.ToString());
        }
        catch (TargetInvocationException ex) when (ex.InnerException is { } inner) {
            throw new Exception($"unexpected exception: {inner.GetType().Name}: {inner.Message}", inner);
        }
    }

    private static object? Read(object instance, string property) =>
        instance.GetType().GetProperty(property, AnyInstance)!.GetValue(instance);

    [Test]
    public async Task RequiredReferenceActionArgument_Null_ReturnsRequiredFailure_OnBothHosts() {
        var (domain, _, exec) = EvolvedDomain.Executable(GuardDsl);
        var doc = exec.Create("Doc", new Dictionary<string, object?>()).Instance!;
        var simulated = exec.Invoke(doc, "Rename", new Dictionary<string, object?> { ["text"] = null });
        await Assert.That(simulated.Succeeded).IsFalse();
        await Assert.That(simulated.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(simulated.Failure.Message).Contains("'text' is required.");
        await Assert.That(doc.Bag["Title"]).IsEqualTo("v1");
        await Assert.That(doc.Bag["Count"]).IsEqualTo(0L);

        var (cs, assembly) = Print(GuardDsl, "Wave6NullAction");
        await Assert.That(cs).Contains("DomainResult Rename(string text)");
        var printed = ExportedCSharp.CreateEntity(assembly, "Doc");
        var printedResult = InvokeResult(printed, "Rename", new object?[] { null });
        await Assert.That(printedResult.Success).IsFalse();
        await Assert.That(printedResult.Kind).IsEqualTo("Required");
        await Assert.That(printedResult.Message).Contains("'text' is required.");
        await Assert.That(Read(printed, "Title")).IsEqualTo("v1");
        await Assert.That(Read(printed, "Count")).IsEqualTo(0L);
        // The entry guard proved text non-null, so the assign did not repeat an always-false null test.
        await Assert.That(Regex.Matches(cs, Regex.Escape("text == null")).Count).IsEqualTo(1);
    }

    [Test]
    public async Task RequiredRootCreate_NonNullableSignature_AndNullReferenceReturnsRequired_NotNRE() {
        var (domain, analysis) = EvolvedDomain.FromDsl(GuardDsl);
        var source = new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        await Assert.That(source).Contains("Create(string name, long age)");
        await Assert.That(source).DoesNotContain("string? name = default");
        await Assert.That(source).DoesNotContain("long? age = default");
        await Assert.That(source).DoesNotContain("if (age == null)");
        await Assert.That(source).Contains("'Code' must be at least 1 character.");
        await Assert.That(source).Contains("'Code' must be at most 1 character.");

        var (_, assembly) = Print(GuardDsl, "Wave6NullCreate");
        var ownerType = assembly.GetType("Owner")!;
        var create = ownerType.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic)
            .Single(method => method.Name == "Create");
        var nullArguments = create.GetParameters().Select(parameter =>
            parameter.Name == "age" ? (object?)1L : null).ToArray();
        var result = create.Invoke(null, nullArguments)!;
        await Assert.That((bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!).IsFalse();
        var error = result.GetType().GetProperty("Error")!.GetValue(result)!;
        await Assert.That(error.GetType().GetProperty("Kind")!.GetValue(error)!.ToString()).IsEqualTo("Required");
        await Assert.That(error.GetType().GetProperty("Message")!.GetValue(error)!.ToString()).Contains("'Name' is required.");

        var (simDomain, _, exec) = EvolvedDomain.Executable(GuardDsl);
        var simulated = exec.Create("Owner", new Dictionary<string, object?>());
        await Assert.That(simulated.Succeeded).IsFalse();
        await Assert.That(simulated.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(simulated.Failure.Message).Contains("'Name' is required.");
        _ = simDomain;
    }

    [Test]
    public async Task RequiredNavigationOwnerGuard_HasNoRedundantNullTest() {
        var (_, assembly) = Print(GuardDsl, "Wave6OwnerGuard");
        _ = assembly;
        var (domain, analysis) = EvolvedDomain.FromDsl("""
            domain Links
            Owner: entity {
              items: many owned Item
              Add: action { create in items { } }
            }
            Item: entity {
              owner: Owner
            }
            """);
        var source = new CSharpGenerator().Generate(DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        // The owner navigation is required/non-nullable, so comparing it to this needs no `!= null` conjunct.
        await Assert.That(source).Contains("!= this");
        await Assert.That(source).DoesNotContain("child.Owner != null");
    }

    [Test]
    public async Task AppendOnlySnapshot_UsesCountWatermark_AndRestoresOnlyAppendedTail() {
        var (cs, assembly) = Print(SnapshotDsl, "Wave6Snapshot");
        var log = ExportedCSharp.CreateEntity(assembly, "AuditLog");
        await Assert.That(cs).Contains("__state[0] = ((System.Collections.IList)this._entries).Count;");
        await Assert.That(cs).DoesNotContain("__state[0] = new List<Entry>(this._entries)");
        await Assert.That(cs).Contains("while (((System.Collections.IList)this._entries).Count > __saved0Count)");
        await Assert.That(cs).Contains("((System.Collections.IList)this._entries).RemoveAt(((System.Collections.IList)this._entries).Count - 1)");

        var backingField = log.GetType().GetField("_entries", AnyInstance)!;
        var list = backingField.GetValue(log)!;
        var record = log.GetType().GetMethod("Record", AnyInstance)!;
        record.Invoke(log, ["d1"]);
        record.Invoke(log, ["d2"]);
        var before = ((IList)list).Cast<object?>().ToList();
        var snapshot = PrintedSupport.SnapshotEntity(log);
        record.Invoke(log, ["d3"]);
        record.Invoke(log, ["d4"]);
        await Assert.That(((IList)list).Count).IsEqualTo(4);
        PrintedSupport.RestoreEntity(log, snapshot);
        await Assert.That(((IList)list).Count).IsEqualTo(2);
        await Assert.That(ReferenceEquals(backingField.GetValue(log), list)).IsTrue();
        await Assert.That(((IList)list).Cast<object?>().SequenceEqual(before)).IsTrue();
    }
}
