using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Closed-owner propagation checks for round 15.</summary>
public class RecordReviewRound15FollowupTests {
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
    public async Task GenericInterfaceDispatch_ConcreteAndDefault_ReturnSeven() {
        await Assert.That(Run("""
            public interface I<T> { long M(); }
            public class Box<T> : I<T> { public Box() { } public long M() => 7; }
            public class H { public H() { } public long M() { I<long> i = new Box<long>(); return i.M(); } }
            new H().M();
            """)).IsEqualTo("7");
        await Assert.That(Run("""
            public interface I<T> { long Seven(); long M() => this.Seven(); }
            public class Box<T> : I<T> { public Box() { } public long Seven() => 7; }
            public class H { public H() { } public long M() { I<long> i = new Box<long>(); return i.M(); } }
            new H().M();
            """)).IsEqualTo("7");
    }

    [Test]
    public async Task GenericToStringOverride_EveryConversionSite_PrintsB() =>
        await Assert.That(Run("""
            public class Box<T> { public Box() { } public override string ToString() { return this.Name(); } public string Name() { return "B"; } }
            public class H { public H() { } public string M() { var b = new Box<long>(); return b.ToString() + "|" + b + "|" + $"{b}" + "|" + string.Concat("", b); } }
            new H().M();
            """))
            .IsEqualTo("B|B|B|B");

    [Test]
    public async Task GenericStaticInitializer_UsesItsClosedOwner() =>
        await Assert.That(Run("""
            public class Box<T> { public static long C = Box<T>.Make(); public static long Make() => 7; }
            public class H { public H() { } public long M() => Box<long>.C; }
            new H().M();
            """))
            .IsEqualTo("7");
}
