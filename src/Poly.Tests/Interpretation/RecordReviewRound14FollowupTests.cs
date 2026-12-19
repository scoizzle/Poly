using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Nested closed-owner substitution coverage for round 14.</summary>
public class RecordReviewRound14FollowupTests {
    private const string Usings = "using System; using System.Text; using System.Collections.Generic; ";

    private static string Run(string source) {
        var unit = CSharpScript.ReadUnit(Usings + source);
        var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
        if (CSharpScript.Errors(analysis).Count > 0)
            throw new VmCompileRejectedException("analysis error", at: unit);
        var program = Interpreter.Compile(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.Normal);
        using var exec = Interpreter.Execute(program, _ => { });
        return exec.Result.Value?.ToString() ?? "<null>";
    }

    [Test]
    public async Task OtherGenericOverListOfOwnerParameter_SharesClosedSlotWithOutsideAccess() =>
        await Assert.That(Run("""
            public class Other<T> { public static long C; }
            public class Box<T> { public Box() { } public long Read() => Other<List<T>>.C; }
            public class H { public H() { } public long M() { Other<List<long>>.C = 7; return new Box<long>().Read(); } }
            new H().M();
            """))
            .IsEqualTo("7");

    [Test]
    public async Task OtherGenericOverNestedOwnerParameter_IsPerClosedType() =>
        await Assert.That(Run("""
            public class Other<T> { public static long C; }
            public class Box<T> { public Box() { } public long Inc() { Other<List<T>>.C = Other<List<T>>.C + 1; return Other<List<T>>.C; } }
            public class H { public H() { } public long M() { new Box<long>().Inc(); new Box<string>().Inc(); return new Box<long>().Inc(); } }
            new H().M();
            """))
            .IsEqualTo("2");
}
