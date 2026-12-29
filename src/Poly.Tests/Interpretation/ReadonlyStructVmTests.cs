using Poly.Extensions.CSharp;
using Poly.Grammar;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Wave 12 review finding F2: readonly struct declarations must execute with value
/// semantics on the VM (zeroed default state and field-wise equality/hash), and mutable
/// structs fail closed with a positioned reader error.
/// </summary>
public class ReadonlyStructVmTests {
    private const string StructTypes =
        "public readonly struct S { public long X { get; } public string N { get; } public S(long x) { this.X = x; this.N = \"a\"; } } "
        + "public readonly struct Inner { public long V { get; } public Inner(long v) { this.V = v; } } "
        + "public readonly struct Outer { public Inner I { get; } public Outer(long v) { this.I = new Inner(v); } } "
        + "public class Box { public Box() { } public S Field; public Inner InnerField; } ";

    private static string Program(string body) =>
        $"{StructTypes} public class H {{ public H() {{ }} {body} }} new H().M();";

    private static async Task AssertRun(string body, string expected) {
        var result = CSharpScript.Run(Program(body));
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo(expected);
    }

    private static GrammarException ReadFailsPositioned(string text) {
        var error = Assert.Throws<FormatException>(() => CSharpLanguage.Read(text));
        var grammar = error as GrammarException
            ?? throw new InvalidOperationException($"Expected a positioned GrammarException, got {error.GetType().Name}.");
        if (grammar.Line <= 0 || grammar.Column <= 0)
            throw new InvalidOperationException($"Expected a positioned error, got '{grammar.Message}'.");
        return grammar;
    }

    [Test]
    public async Task ReadonlyStruct_DefaultLocal_ReadsZero() {
        await AssertRun("public long M() { S s = default(S); return s.X; }", "0");
        await AssertRun("public long M() { S s = default; return s.X; }", "0");
        await AssertRun("public long M() => default(S).X;", "0");
        await AssertRun("public long M() { var s = new S(); return s.X; }", "0");
        await AssertRun("public long M() { S s = new(); return s.X; }", "0");
    }

    [Test]
    public async Task ReadonlyStruct_EqualsSameFields_IsTrue() {
        await AssertRun("public bool M() => new S(1).Equals(new S(1));", "true");
        await AssertRun("public bool M() => new S(1).Equals(new S(2));", "false");
        await AssertRun("public bool M() => default(S).Equals(default(S));", "true");
        await AssertRun("public bool M() { S a = new S(1); S b = new S(1); object o = a; object p = b; return o.Equals(p); }", "true");
        await AssertRun("public bool M() { S a = new S(1); S b = new S(1); return object.Equals(a, b); }", "true");
        await AssertRun("public bool M() { S a = new S(1); S b = new S(1); return object.Equals((object)a, (object)b); }", "true");
        await AssertRun("public bool M() => new S(1).Equals(null);", "false");
        await AssertRun("public bool M() => object.Equals(null, new S(1));", "false");
        await AssertRun("public bool M() => object.Equals(new S(1), null);", "false");
        await AssertRun("public bool M() => object.Equals(null, null);", "true");
        await AssertRun("public bool M() => new S(1).Equals(\"x\");", "false");
        await AssertRun("public bool M() => new S(1).Equals(new Inner(1));", "false");
    }

    [Test]
    public async Task ReadonlyStruct_GetHashCode_SameFieldsMatch() {
        await AssertRun("public bool M() => new S(1).GetHashCode() == new S(1).GetHashCode();", "true");
        await AssertRun("public bool M() => default(S).GetHashCode() == default(S).GetHashCode();", "true");
        await AssertRun("public bool M() { S a = new S(1); object o = a; return o.GetHashCode() == a.GetHashCode(); }", "true");
    }

    [Test]
    public async Task ReadonlyStruct_FieldDefaults_AreZeroed() {
        await AssertRun("public long M() => new Box().Field.X;", "0");
        await AssertRun("public long M() => new Box().InnerField.V;", "0");
        await AssertRun("public bool M() => new Box().Field.Equals(default(S));", "true");
        await AssertRun("public long M() => default(Outer).I.V;", "0");
    }

    [Test]
    public async Task ReadonlyStruct_NestedEquality_ComparesFieldWise() {
        await AssertRun("public bool M() => new Outer(1).Equals(new Outer(1));", "true");
        await AssertRun("public bool M() => new Outer(1).Equals(new Outer(2));", "false");
    }

    [Test]
    public async Task ReadonlyStruct_OverridesDispatchThroughObject() {
        const string types =
            "public readonly struct O { public long X { get; } public O(long x) { this.X = x; } "
            + "public override bool Equals(object obj) => true; public override int GetHashCode() => 42; } ";
        var direct = CSharpScript.Run(types
            + "public class H { public H() { } public bool M() => new O(1).Equals(new O(2)) && new O(1).GetHashCode() == 42; } new H().M();");
        await Assert.That(direct.Success).IsTrue().Because(string.Join("; ", direct.Diagnostics));
        await Assert.That(direct.Value).IsEqualTo("true");
        var boxed = CSharpScript.Run(types
            + "public class H { public H() { } public bool M() { object o = new O(1); return o.Equals(new O(2)) && o.GetHashCode() == 42; } } new H().M();");
        await Assert.That(boxed.Success).IsTrue().Because(string.Join("; ", boxed.Diagnostics));
        await Assert.That(boxed.Value).IsEqualTo("true");
    }

    [Test]
    public async Task ReadonlyStruct_SnapshotShape_ConstructsAndReadsFields() {
        const string types =
            "internal readonly struct __S { internal __S(long p0, string p1) { this.F0 = p0; this.F1 = p1; } "
            + "public long F0 { get; } public string F1 { get; } } ";
        var constructed = CSharpScript.Run(types
            + "public class H { public H() { } public long M() { var s = new __S(7, \"x\"); return s.F0 + s.F1.Length; } } new H().M();");
        await Assert.That(constructed.Success).IsTrue().Because(string.Join("; ", constructed.Diagnostics));
        await Assert.That(constructed.Value).IsEqualTo("8");
        var zeroed = CSharpScript.Run(types
            + "public class H { public H() { } public long M() { __S s = default(__S); return s.F0; } } new H().M();");
        await Assert.That(zeroed.Success).IsTrue().Because(string.Join("; ", zeroed.Diagnostics));
        await Assert.That(zeroed.Value).IsEqualTo("0");
    }

    [Test]
    public async Task ReadonlyRecordStruct_DefaultEqualityHashAndProperties() {
        const string types =
            "public readonly record struct P(long X); "
            + "public readonly record struct Q(long X, string S); ";
        static async Task Run(string body, string expected) {
            var result = CSharpScript.Run(types
                + $"public class H {{ public H() {{ }} {body} }} new H().M();");
            await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
            await Assert.That(result.Value).IsEqualTo(expected);
        }
        await Run("public long M() { P p = default(P); return p.X; }", "0");
        await Run("public long M() => default(P).X + new P(3).X;", "3");
        await Run("public bool M() => new Q(3, \"a\").S == \"a\";", "true");
        await Run("public bool M() => new P(1).Equals(new P(1));", "true");
        await Run("public bool M() => new P(1).Equals(new P(2));", "false");
        await Run("public bool M() => default(P).Equals(default(P));", "true");
        await Run("public bool M() => object.Equals(new P(1), new P(1));", "true");
        await Run("public bool M() => new P(1) == new P(1) && new P(1) != new P(2);", "true");
        await Run("public bool M() => new P(1).GetHashCode() == new P(1).GetHashCode();", "true");
        await Run("public bool M() => default(P).GetHashCode() == default(P).GetHashCode();", "true");
    }

    [Test]
    public async Task MutableStruct_FailsClosedPositioned() {
        ReadFailsPositioned("public struct S { public long X { get; } public S(long x) { this.X = x; } }");
        ReadFailsPositioned("internal struct S { public readonly long X; }");
        ReadFailsPositioned("public readonly struct S { public long X; public S(long x) { this.X = x; } }");
        ReadFailsPositioned("public readonly struct S { public long X { get; set; } public S(long x) { this.X = x; } }");
        ReadFailsPositioned("public record struct Point(long X);");
    }
}
