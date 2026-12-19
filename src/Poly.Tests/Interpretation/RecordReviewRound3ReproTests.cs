using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-3 review repros for slice 16b2: each expected value is Roslyn's for the same C#.
/// Record-flow cases accept either Roslyn's value or the owner-ruled compile-time refusal.</summary>
public class RecordReviewRound3ReproTests {
    private const string Refused = "REFUSED";

    private static string Source(string types, string body) =>
        $"using System; using System.Text; using System.Collections.Generic; {types} public class H {{ public H() {{ }} {body} }} new H().M();";

    private static string Run(string types, string body) =>
        CSharpScript.Run(Source(types, body)) is { Success: true } r ? r.Value! : "FAILED";

    private static void RunExecuting(string types, string body) {
        var unit = CSharpScript.ReadUnit(Source(types, body));
        var node = CSharpScript.ProgramBlock(unit);
        var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
        var program = Interpreter.Compile(node, analysis, CompilationMode.Normal);
        using var exec = Interpreter.Execute(program, state => { });
    }

    private static string RunOrRefused(string types, string body) {
        try {
            var unit = CSharpScript.ReadUnit(Source(types, body));
            Interpreter.Compile(CSharpScript.ProgramBlock(unit), Interpreter.Analyze(unit, CSharpTypeSystem.Shared), CompilationMode.Normal);
        }
        catch (VmCompileRejectedException) {
            return Refused;
        }
        return Run(types, body);
    }

    private const string A1 = "public record A(long X);";

    // Copy constructors

    [Test]
    public async Task Record_UserCopyCtorCallingBase_CopiesBaseMembers() =>
        await Assert.That(Run("public record A { public long X { get; init; } } public record B : A { public long Y { get; init; } public B() { } protected B(B o) : base(o) { this.Y = 200; } }",
            "public string M() { var b = new B() with { X = 1, Y = 2 }; return (b with { }).ToString(); }"))
            .IsEqualTo("\"B { X = 1, Y = 200 }\"");

    [Test]
    public async Task Record_ThreeLevelUserCopyCtors_ChainThroughBase() =>
        await Assert.That(Run("public record A { public long X { get; init; } public A() { } protected A(A o) { this.X = o.X + 100; } } public record B : A { public long Y { get; init; } public B() { } protected B(B o) : base(o) { this.Y = o.Y + 200; } } public record C : B { public long Z { get; init; } public C() { } protected C(C o) : base(o) { this.Z = o.Z + 300; } }",
            "public string M() { var c = new C() with { X = 1, Y = 2, Z = 3 }; return (c with { }).ToString(); }"))
            .IsEqualTo("\"C { X = 101, Y = 202, Z = 303 }\"");

    [Test]
    public async Task Record_WithThroughBaseReceiver_BaseUserCopyCtor_KeepsRuntimeType() =>
        await Assert.That(Run("public record A { public long X { get; init; } public A() { } protected A(A o) { this.X = 100; } } public record B : A { public long Y { get; init; } }",
            "public string M() { A a = new B() with { X = 1, Y = 2 }; return (a with { }).ToString(); }"))
            .IsEqualTo("\"B { X = 100, Y = 2 }\"");

    [Test]
    public async Task Record_WithThroughBaseReceiver_RunsDerivedUserCopyCtor() =>
        await Assert.That(Run("public record A { public long X { get; init; } } public record B : A { public long Y { get; init; } public B() { } protected B(B o) : base(o) { this.Y = 200; } }",
            "public string M() { A a = new B() with { X = 1, Y = 2 }; return (a with { }).ToString(); }"))
            .IsEqualTo("\"B { X = 1, Y = 200 }\"");

    // Closed generic identity against the enclosing type's own parameter

    [Test]
    public async Task GenericClass_IsOwnTypeParameterInstance_FailsClosed() =>
        await Assert.That(RunOrRefused("public class Box<T> { public Box() { } public bool Same(object o) => o is Box<T>; }",
            "public bool M() => new Box<long>().Same(new Box<long>());")).IsEqualTo(Refused);

    [Test]
    public async Task GenericRecord_IsOwnTypeParameterInstance_FailsClosed() =>
        await Assert.That(RunOrRefused("public record Pair<T>(T A) { public bool Same(object o) => o is Pair<T>; }",
            "public bool M() => new Pair<long>(1).Same(new Pair<long>(2));")).IsEqualTo(Refused);

    // The compile route RunOrRefused uses accepts a plain record program (so a refusal below is meaningful).
    [Test]
    public async Task Control_PlainRecordProgram_IsNotRefused() =>
        await Assert.That(RunOrRefused(A1, "public string M() { var a = new A(1); return a.ToString(); }"))
            .IsEqualTo("\"A { X = 1 }\"");

    // Builder's item-5 snippet through the analysed compile route: still refused.
    [Test]
    public async Task Record_StringFormat_RecordTyped_IsRefused() =>
        await Assert.That(RunOrRefused(A1, "public string M() { var a = new A(1); return string.Format(\"{0}\", a); }"))
            .IsEqualTo(Refused);

    [Test]
    public async Task Record_ObjectEquals_RecordTyped_IsRefused() =>
        await Assert.That(RunOrRefused(A1, "public bool M() => object.Equals(new A(1), new A(1));"))
            .IsEqualTo(Refused);

    // Records reaching CLR code: refused at compile time, or Roslyn's answer

    [Test]
    public async Task Record_ThroughObjectLocal_StringFormat() =>
        await Assert.That(() => RunExecuting(A1, "public string M() { object o = new A(1); return string.Format(\"{0}\", o); }"))
            .Throws<RecordClrBoundaryException>();

    [Test]
    public async Task Record_ThroughObjectLocal_ObjectEquals() =>
        await Assert.That(() => RunExecuting(A1, "public bool M() { object o = new A(1); object p = new A(1); return object.Equals(o, p); }"))
            .Throws<RecordClrBoundaryException>();

    [Test]
    public async Task Record_ThroughObjectLocal_HashSetOfObject() =>
        await Assert.That(() => RunExecuting(A1, "public long M() { object o = new A(1); object p = new A(1); var h = new HashSet<object>(); h.Add(o); h.Add(p); return h.Count; }"))
            .Throws<RecordClrBoundaryException>();

    [Test]
    public async Task Record_ThroughObjectLocal_StringConcat() =>
        await Assert.That(RunOrRefused(A1, "public string M() { object o = new A(1); return \"x\" + o; }"))
            .IsEqualTo("\"xA { X = 1 }\"").Or.IsEqualTo(Refused);

    [Test]
    public async Task Record_ThroughObjectParameter_StringFormat() =>
        await Assert.That(() => RunExecuting(A1, "public string M() => this.F(new A(1)); public string F(object o) => string.Format(\"{0}\", o);"))
            .Throws<RecordClrBoundaryException>();

    [Test]
    public async Task Record_HashSetOfRecord_Add() =>
        await Assert.That(RunOrRefused(A1, "public string M() { var h = new HashSet<A>(); h.Add(new A(1)); h.Add(new A(1)); var sb = new StringBuilder(); foreach (var x in h) sb.Append(x); return sb.ToString(); }"))
            .IsEqualTo("\"A { X = 1 }\"").Or.IsEqualTo(Refused);

    [Test]
    public async Task Record_InKeyValuePair_ToString() =>
        await Assert.That(RunOrRefused(A1, "public string M() => new KeyValuePair<long, A>(1, new A(1)).ToString();"))
            .IsEqualTo("\"[1, A { X = 1 }]\"").Or.IsEqualTo(Refused);

    [Test]
    public async Task Record_InTuple_Equals() =>
        await Assert.That(RunOrRefused(A1, "public bool M() => new Tuple<A>(new A(1)).Equals(new Tuple<A>(new A(1)));"))
            .IsEqualTo("true").Or.IsEqualTo(Refused);
}
