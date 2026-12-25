using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-12 focused coverage for base members, lazy record helpers, fallback text and + chains.</summary>
public class RecordReviewRound12FollowupTests {
    private const string Usings = "using System; using System.Text; using System.Collections.Generic; ";
    private const string MasterBagText = "System.Collections.Generic.Dictionary`2[System.String,System.Object]";

    private static string Run(string source) {
        var unit = CSharpScript.ReadUnit(Usings + source);
        var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
        if (CSharpScript.Errors(analysis).Count > 0)
            throw new VmCompileRejectedException("analysis error", at: unit);
        var program = Interpreter.Compile(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.Normal);
        using var exec = Interpreter.Execute(program, _ => { });
        return exec.Result.Value?.ToString() ?? "<null>";
    }

    private static string Program(string types, string body) =>
        types + " public class H { public H() { } " + body + " } new H().M();";

    [Test]
    public async Task BaseMembers_ReadWriteAndOverloads() =>
        await Assert.That(Run(Program(
                "public class B { public B() { } public long V = 1; public long F() => 2; public string F(string s) => \"B\" + s; } "
                + "public class D : B { public D() { } public long M() { long a = base.F(); string b = base.F(\"x\"); long v = base.V; base.V = 5; return base.V + v + a + b.Length; } }",
                "public long M() => new D().M();")))
            .IsEqualTo("10");

    [Test]
    public async Task ClassBaseToString_ChainsCallAncestorOverrides() =>
        await Assert.That(Run(Program(
                "public class A { public A() { } public override string ToString() => \"A!\"; } "
                + "public class B : A { public B() { } public override string ToString() => \"B[\" + base.ToString() + \"]\"; } "
                + "public class C : B { public C() { } public override string ToString() => \"C[\" + base.ToString() + \"]\"; }",
                "public string M() => \"a\" + new C();")))
            .IsEqualTo("aC[B[A!]]");

    [Test]
    public async Task RecordsHeldThroughObject_UseLazyHelper() {
        await Assert.That(Run(Program(
                "public record A(long X) { public override string ToString() => \"AA\"; }",
                "public string M() { object o = new A(1); return $\"{o}\" + \"|\" + string.Concat(o); }")))
            .IsEqualTo("AA|AA");
        await Assert.That(Run(Program("public record R(long N);",
                "public string M() { object o = new R(1); return $\"{o}\" + \"|\" + o.ToString(); }")))
            .IsEqualTo("R { N = 1 }|R { N = 1 }");
    }

    [Test]
    public async Task UncompilableRecordOverride_RefusesPositionedAtAllSites() {
        const string types = "public record Z(long X) { public override string ToString() { var f = (long x) => x + 1; return \"n\" + f(1); } }";
        static VmCompileRejectedException Refused(Func<string> run) {
            try {
                run();
            }
            catch (VmCompileRejectedException rejected) {
                return rejected;
            }
            throw new InvalidOperationException("the refused override fell back instead of refusing.");
        }
        var refusals = new[] {
            Refused(() => Run(Program(types, "public string M() { Z z = new Z(1); return \"a\" + z; }"))),
            Refused(() => Run(Program(types, "public string M() { object z = new Z(1); return \"a\" + z; }"))),
            Refused(() => Run(Program(types, "public string M() { Z z = new Z(1); return z.ToString(); }"))),
            Refused(() => Run(Program(types, "public string M() { Z z = new Z(1); return $\"a{z}\"; }"))),
        };
        foreach (var rejected in refusals) {
            await Assert.That(rejected.At).IsNotNull();
            await Assert.That(rejected.Reason).IsNotEmpty();
        }
    }

    [Test]
    public async Task PlusChains_StringAndNumericSemantics() {
        await Assert.That(Run(Program("public record R(long N);", "public string M() => \"a\" + new R(1) + \"b\";")))
            .IsEqualTo("aR { N = 1 }b");
        await Assert.That(Run(Program("public record R(long N);", "public string M() { var r = new R(1); return r + \"|\" + new R(2); }")))
            .IsEqualTo("R { N = 1 }|R { N = 2 }");
        await Assert.That(Run(Program("public class C { public C() { } public override string ToString() => \"K\"; }",
                "public string M() => \"\" + new C() + new C();"))).IsEqualTo("KK");
        await Assert.That(Run(Program("", "public string M() { long a = 1 + 2; long b = a + 3; return a + \":\" + b; }")))
            .IsEqualTo("3:6");
        await Assert.That(Run(Program("", "public string M() => 1 + 2 + \"a\";"))).IsEqualTo("3a");
        await Assert.That(Run(Program("", "public string M() => \"a\" + 1 + 2;"))).IsEqualTo("a12");
    }

    [Test]
    public async Task BareBase_AsReturnOrArgument_IsPositionedRefusal() {
        const string types = "public class B { public B() { } } public class D : B { public D() { } public object G() => base; }";
        VmCompileRejectedException? rejected = null;
        try {
            _ = Run(Program(types, "public string M() => \"\" + new D().G();"));
        }
        catch (VmCompileRejectedException e) {
            rejected = e;
        }
        await Assert.That(rejected).IsNotNull();
        await Assert.That(rejected!.At).IsNotNull();
    }
}
