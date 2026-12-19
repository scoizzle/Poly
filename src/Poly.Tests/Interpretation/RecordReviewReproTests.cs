using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Review repros for slice 16b2: each value is what Roslyn returns for the same C#.</summary>
public class RecordReviewReproTests {
    private static string Run(string types, string body) =>
        CSharpScript.Run($"{types} public class H {{ public H() {{ }} {body} }} new H().M();") is { Success: true } r
            ? r.Value! : "FAILED";

    [Test]
    public async Task Record_PositionalNew_InExpressionPosition_IsTheInstance() =>
        await Assert.That(Run("public record A(long X);", "public bool M() => new A(1) == new A(2);")).IsEqualTo("false");

    [Test]
    public async Task Record_PositionalNew_AsConstructorArgument_IsStored() =>
        await Assert.That(Run("public record In(long V); public record Out(In I);",
            "public bool M() { var o = new Out(new In(3)); return o.I == null; }")).IsEqualTo("false");

    [Test]
    public async Task With_InExpressionPosition_IsTheClone() =>
        await Assert.That(Run("public record A(long X);",
            "public bool M() { var a = new A(1); return (a with { X = 1 }) == a; }")).IsEqualTo("true");

    [Test]
    public async Task Record_DoublePositionalParameter_KeepsItsValue() =>
        await Assert.That(Run("public record A(double D);",
            "public bool M() { var a = new A(1.5); return a.D == 1.5; }")).IsEqualTo("true");

    [Test]
    public async Task Record_BaseRecordMembers_TakePartInEquality() =>
        await Assert.That(Run("public record A { public long X { get; init; } } public record B : A { public long Y { get; init; } }",
            "public bool M() { var b = new B(); return (b with { X = 1, Y = 2 }) == (b with { X = 3, Y = 2 }); }")).IsEqualTo("false");

    [Test]
    public async Task Record_SealedToStringInBase_IsNotResynthesized() =>
        await Assert.That(Run("public record A { public sealed override string ToString() => \"A!\"; } public record B : A;",
            "public string M() { var b = new B(); return b.ToString(); }")).IsEqualTo("\"A!\"");

    [Test]
    public async Task Record_NestedRecordUserToString_IsUsedByPrintMembers() =>
        await Assert.That(Run("public record In(long V) { public override string ToString() => \"IN\"; } public record Out(In I);",
            "public string M() { var i = new In(3); var o = new Out(i); return o.ToString(); }")).IsEqualTo("\"Out { I = IN }\"");

    [Test]
    public async Task Record_InterpolatedHole_UsesRecordToString() =>
        await Assert.That(Run("public record A(long X);",
            "public string M() { var a = new A(1); return $\"{a}\"; }")).IsEqualTo("\"A { X = 1 }\"");

    [Test]
    public async Task Record_PrintMembers_FollowsDeclarationOrder() =>
        await Assert.That(Run("public record A { public long P { get; init; } public long F; }",
            "public string M() { var a = new A(); var b = a with { P = 1, F = 2 }; return b.ToString(); }")).IsEqualTo("\"A { P = 1, F = 2 }\"");

    [Test]
    public async Task Record_UserCopyConstructor_RunsOrFailsClosed() {
        var value = Run("public record A(long X) { protected A(A o) { } }",
            "public long M() { var a = new A(5); var b = a with { }; return b.X; }");
        await Assert.That(value is "0" or "FAILED").IsTrue();
    }

    [Test]
    public async Task Dim_DerivedClassMethod_DoesNotReimplementInheritedInterface() =>
        await Assert.That(Run("public interface I1 { long Tag() => 1; } public class B : I1 { public B() { } } public class C : B { public C() { } public long Tag() => 20; }",
            "public long M() { I1 i = new C(); return i.Tag(); }")).IsEqualTo("1");

    [Test]
    public async Task Writer_WithExpressionAsMemberReceiver_IsParenthesized() {
        var printed = CSharpLanguage.Write(CSharpLanguage.Read("public class C { public C() { } public long G(A a) => (a with { X = 1 }).X; }"));
        await Assert.That(printed).Contains("(a with { X = 1 }).X");
    }

    [Test]
    public async Task OutArgument_ToClrMethod_FailsClosedWithCompileReject() =>
        await Assert.That(() => CSharpInterpreter.Compile(CSharpScript.ReadProgram("long.TryParse(\"7\", out var v); v;")))
            .Throws<VmCompileRejectedException>();
}
