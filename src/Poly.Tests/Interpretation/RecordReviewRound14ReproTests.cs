using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-14 review repros for slice 16b2, held to the coordinator's round-13 ruling 2 (generic-class static
/// fields are per closed type) and the standing rule that a program master refused may only start running with
/// Roslyn's value.</summary>
public class RecordReviewRound14ReproTests {
    private const string Refused = "REFUSED";
    private const string Unpositioned = "UNPOSITIONED-REFUSAL";
    private const string Usings = "using System; using System.Text; using System.Collections.Generic; ";

    private static string Outcome(string source) {
        VmProgram program;
        try {
            var unit = CSharpScript.ReadUnit(Usings + source);
            var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
            if (CSharpScript.Errors(analysis).Count > 0)
                return Refused;
            program = Interpreter.Compile(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.Normal);
        }
        catch (VmCompileRejectedException e) {
            return e.At is null ? Unpositioned : Refused;
        }
        try {
            using var exec = Interpreter.Execute(program, _ => { });
            return exec.Result.Value?.ToString() ?? "<null>";
        }
        catch (VmCompileRejectedException e) {
            return e.At is null ? Unpositioned : Refused;
        }
        catch (Exception e) {
            return "EXEC-THROW " + e.GetType().Name;
        }
    }

    private static string Program(string types, string body) =>
        types + " public class H { public H() { } " + body + " } new H().M();";

    // Blocker 1: a static member reached from inside a generic body through the open type (`Box<T>.Inc()` called from
    // an instance or static method of Box<T>) is compiled without a closed owner: the call site passes the open
    // declaring type (AbiEmitter.Invoke.cs:165), so the callee's StaticOwner (AbiEmitter.Static.cs:79) falls back to
    // the open Box<T> slot, one slot shared by every T and separate from the Box<long> slot used from outside.
    // Master refused these programs.

    private const string Box =
        "public class Box<T> { public Box() { } public static long C; "
        + "public static long Inc() { Box<T>.C = Box<T>.C + 1; return Box<T>.C; } "
        + "public long CallInc() => Box<T>.Inc(); "
        + "public static long Twice() { Box<T>.Inc(); return Box<T>.Inc(); } }";

    [Test]
    public async Task StaticCallFromClosedInstanceBody_SharesClosedSlotWithOutsideAccess() =>
        await Assert.That(Outcome(Program(Box, "public long M() { Box<long>.Inc(); return new Box<long>().CallInc(); }")))
            .IsEqualTo("2").Or.IsEqualTo(Refused);

    [Test]
    public async Task StaticCallFromClosedInstanceBody_IsPerClosedType() =>
        await Assert.That(Outcome(Program(Box,
                "public long M() { new Box<long>().CallInc(); new Box<string>().CallInc(); return new Box<long>().CallInc(); }")))
            .IsEqualTo("2").Or.IsEqualTo(Refused);

    [Test]
    public async Task StaticCallFromClosedStaticBody_WritesTheClosedSlot() =>
        await Assert.That(Outcome(Program(Box, "public long M() { Box<long>.Twice(); Box<string>.Twice(); return Box<long>.C; }")))
            .IsEqualTo("2").Or.IsEqualTo(Refused);

    // Blocker 2: a static field of another generic class over the same type parameter (`Other<T>.C` inside Box<T>)
    // keeps the open Other<T> owner (StaticOwner substitutes only when the field's type is the current closed owner),
    // so Box<long> and Box<string> share it and it is separate from Other<long>.C. Master refused these programs.

    private const string Other = "public class Other<T> { public static long C; } ";

    [Test]
    public async Task OtherGenericStaticFromClosedBody_IsPerClosedType() =>
        await Assert.That(Outcome(Program(
                Other + "public class Box<T> { public Box() { } public long Inc() { Other<T>.C = Other<T>.C + 1; return Other<T>.C; } }",
                "public long M() { new Box<long>().Inc(); new Box<string>().Inc(); return new Box<long>().Inc(); }")))
            .IsEqualTo("2").Or.IsEqualTo(Refused);

    [Test]
    public async Task OtherGenericStaticFromClosedBody_SharesSlotWithOutsideAccess() =>
        await Assert.That(Outcome(Program(
                Other + "public class Box<T> { public Box() { } public long Read() => Other<T>.C; }",
                "public long M() { Other<long>.C = 5; return new Box<long>().Read(); }")))
            .IsEqualTo("5").Or.IsEqualTo(Refused);
}
