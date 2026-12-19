using System.Reflection;
using Poly.DomainModeling.Analysis;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// Printed C# carries the single-source <c>Poly.Runtime</c> result family as its own
/// <c>Poly.Runtime.cs</c> unit (slice 16d), so the result a printed method returns is a type
/// of the emitted assembly. A failed result's <c>Value</c> throws while its <c>ToString</c>
/// does not (#538/#554).
/// </summary>
public sealed class DomainResultValueTests {
    const string Dsl = """
        domain Spot
        Item: entity { Name: Text Qty: Number range(1, 10) }
        """;

    [Test]
    public async Task ItemCreate_FailedResult_IsTheRuntimeType_AndValueThrows() {
        var (domain, analysis, session) = SliceCProducerLoopCatalogTests.Evolve(Dsl);
        var files = session.Emit(domain, analysis.RequireClean());
        var asm = ExportedCSharp.CompileAndLoad(files, "DomainResultValue");
        var item = asm.GetType("Spot.Item")!;

        var failed = ExportedCSharp.InvokeCreate(item, ("Name", "n"), ("Qty", 99L));

        // (a) The result is the emitted assembly's own Poly.Runtime source type (the CLR assembly is retired in 16e).
        await Assert.That(failed.GetType().FullName).StartsWith("Poly.Runtime.DomainResult`1[");
        await Assert.That(failed.GetType().Assembly).IsSameReferenceAs(asm);
        await Assert.That(failed.GetType().GetProperty("Error")!.PropertyType.FullName)
            .IsEqualTo("Poly.Runtime.DomainFailure");
        await Assert.That(IsSuccess(failed)).IsFalse();

        // (b) Reading Value on a failure throws the runtime message.
        var thrown = await Assert.That(() => Value(failed)).Throws<TargetInvocationException>();
        await Assert.That(thrown!.InnerException).IsAssignableTo<InvalidOperationException>();
        await Assert.That(thrown.InnerException!.Message).IsEqualTo("A failed DomainResult has no Value.");

        // (c) #538/#554: a failed result's text must not read Value.
        await Assert.That(() => failed.ToString()).ThrowsNothing();
        await Assert.That(failed.ToString()).Contains("Error");

        // (d) A successful result still carries its value.
        var succeeded = ExportedCSharp.InvokeCreate(item, ("Name", "n"), ("Qty", 5L));
        await Assert.That(IsSuccess(succeeded)).IsTrue();
        await Assert.That(Value(succeeded)).IsNotNull();
    }

    [Test]
    public async Task EntryConstraintFailure_InPrintedCode_IsAReturnedFailureNotAThrow() {
        // L-04a: the initial entry runs in Create, which returns its failure, so printed code throws nothing for a
        // domain failure and defines no exception type of its own. (It once threw the runtime ConstraintFailureException
        // out of a void constructor; that type now only comes from the VM's 'X is not set' throw, R-07.)
        var (domain, analysis, session) = SliceCProducerLoopCatalogTests.Evolve("""
            domain Lab
            Widget: entity {
              Score: Number range(1, 10) default(5)
              Bump: Number default(100)
              Draft: stage {
                entry { assign Score to Bump }
              }
            }
            """);
        var files = session.Emit(domain, analysis.RequireClean());
        var asm = ExportedCSharp.CompileAndLoad(files, "ConstraintFailure");
        var widget = asm.GetType("Lab.Widget")!;

        var failed = ExportedCSharp.InvokeCreate(widget, ("bump", 100L));

        await Assert.That(IsSuccess(failed)).IsFalse();
        await Assert.That(failed.GetType().GetProperty("ErrorMessage", PrintedMembers.Any)!.GetValue(failed) as string)
            .IsEqualTo("'Score' must be <= 10.");
        await Assert.That(asm.GetTypes().Any(t => t.Name == "ConstraintFailureException")).IsFalse();
    }

    static bool IsSuccess(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess", PrintedMembers.Any)!.GetValue(result)!;

    static object? Value(object result) =>
        result.GetType().GetProperty("Value", PrintedMembers.Any)!.GetValue(result);
}