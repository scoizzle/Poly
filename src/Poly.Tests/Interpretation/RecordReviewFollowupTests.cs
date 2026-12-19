using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Mermaid;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Follow-up coverage for the #1202 review: records, DIM dispatch and fail-closed shapes.</summary>
public class RecordReviewFollowupTests {
    private static string Run(string types, string body) =>
        CSharpScript.Run($"{types} public class H {{ public H() {{ }} {body} }} new H().M();") is { Success: true } r
            ? r.Value! : "FAILED";

    private static async Task FailsToCompile(string snippet) {
        await Assert.That(() => CSharpInterpreter.Compile(CSharpScript.ReadProgram(snippet)))
            .Throws<VmCompileRejectedException>();
    }

    [Test]
    public async Task OutArgument_DeconstructWithoutOut_FailsClosed() {
        var result = CSharpScript.Run("""
            public sealed record P(long X, long Y);
            public class H { public H() { } public long M() { var p = new P(1, 2); long x; p.Deconstruct(x); return x; } }
            new H().M();
            """);
        await Assert.That(result.Success).IsFalse();
    }

    [Test]
    public async Task OutArgument_DeconstructSecondArgumentNotOut_FailsClosed() {
        var result = CSharpScript.Run("""
            public sealed record P(long X, long Y);
            public class H { public H() { } public long M() { var p = new P(1, 2); p.Deconstruct(out var x, 2L); return x; } }
            new H().M();
            """);
        await Assert.That(result.Success).IsFalse();
    }

    [Test]
    public async Task With_NullTarget_ThrowsNullReference() {
        var result = CSharpScript.Run("""
            public record A(long X);
            public class H { public H() { } public A M() { A a = null; return a with { X = 1 }; } }
            new H().M();
            """);
        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Diagnostics.Any(d => d.Contains("NullReferenceException"))).IsTrue();
    }

    [Test]
    public async Task ObjectTypedRecord_ToStringAndEquals_FailClosedTyped() {
        foreach (var body in new[] {
            "public string M() { object o = new A(1); return o.ToString(); }",
            "public bool M() { object o = new A(1); return o.Equals(new A(1)); }",
        }) {
            var result = CSharpScript.Run($"public record A(long X); public class H {{ public H() {{ }} {body} }} new H().M();");
            await Assert.That(result.Success).IsFalse();
            await Assert.That(result.Diagnostics.Any(d => d.Contains("InvalidOperationException") && !d.Contains("NullReference"))).IsTrue();
        }
    }

    [Test]
    public async Task GenericRecord_ReadFromCSharpText_Runs() {
        var value = Run("public record Box<T>(T V);",
            "public string M() { var b = new Box<long>(5); var c = b with { V = 6 }; return b.V + \":\" + c.V + \":\" + c.ToString(); }");
        await Assert.That(value).IsEqualTo("\"5:6:Box { V = 6 }\"");
    }

    [Test]
    public async Task Dim_TwoIndependentInterfaces_CastSelectsEachDefault() {
        const string types = """
            public interface I1 { long Tag() => 1; }
            public interface I2 { long Tag() => 2; }
            public class C : I1, I2 { public C() { } }
            """;
        await Assert.That(Run(types, "public long M() { I1 i = new C(); return i.Tag(); }")).IsEqualTo("1");
        await Assert.That(Run(types, "public long M() { I2 i = new C(); return i.Tag(); }")).IsEqualTo("2");
    }

    [Test]
    public async Task Dim_ConcreteImplementation_DoesNotComeFromDerivedHidingMethod() {
        const string types = """
            public interface I1 { long Tag(); }
            public class B : I1 { public B() { } public long Tag() => 10; }
            public class C : B { public C() { } public long Tag() => 20; }
            """;
        await Assert.That(Run(types, "public long M() { I1 i = new C(); return i.Tag(); }")).IsEqualTo("10");
    }

    [Test]
    public async Task Dim_Property_DoesNotReimplementInheritedInterface() {
        const string types = """
            public interface I1 { long Tag => 1; }
            public class B : I1 { public B() { } }
            public class C : B { public C() { } public long Tag => 20; }
            """;
        await Assert.That(Run(types, "public long M() { I1 i = new C(); return i.Tag; }")).IsEqualTo("1");
    }

    [Test]
    public async Task Dim_Property_ConcreteImplementation_IgnoresDerivedHidingProperty() {
        const string types = """
            public interface I1 { long Tag => 0; }
            public class B : I1 { public B() { } public long Tag => 10; }
            public class C : B { public C() { } public long Tag => 20; }
            """;
        await Assert.That(Run(types, "public long M() { I1 i = new C(); return i.Tag; }")).IsEqualTo("10");
    }

    [Test]
    public async Task Writer_WithExpression_IsIdempotentAndReaderRejectsUnparenthesizedMember() {
        const string source = "public class C { public C() { } public long G(A a) => (a with { X = 1 }).X; }";
        var printed = CSharpLanguage.Write(CSharpLanguage.Read(source));
        await Assert.That(printed).Contains("(a with { X = 1 }).X");
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
        await Assert.That(() => CSharpLanguage.Read("public class C { public C() { } public long G(A a) => a with { X = 1 }.X; }"))
            .Throws<FormatException>();
    }

    [Test]
    public async Task With_Contextual_WorksAsVariableParameterAndMemberName() {
        await Assert.That(Run("", "public long M() { var with = 3; return with; }")).IsEqualTo("3");
        await Assert.That(Run("", "public long F(long with) => with; public long M() => this.F(4);")).IsEqualTo("4");
        await Assert.That(Run("", "public long with; public long M() { this.with = 5; return this.with; }")).IsEqualTo("5");
    }

    [Test]
    public async Task NestedRecord_ComputedProperty_IsPrintedByPrintMembers() {
        var value = Run("public record In(long V) { public long W => this.V + 1; } public record Out(In I);",
            "public string M() { return new Out(new In(3)).ToString(); }");
        await Assert.That(value).IsEqualTo("\"Out { I = In { V = 3, W = 4 } }\"");
    }

    [Test]
    public async Task NestedNonRecordSyntaxClass_ToString_FailsClosed() {
        await FailsToCompile("""
            public class Plain { }
            public record Out(Plain P);
            public class H { public H() { } public string M() { return new Out(new Plain()).ToString(); } }
            new H().M();
            """);
    }

    [Test]
    public async Task InvalidForms_AreRejected() {
        await FailsToCompile("""
            public record A(long X) { public bool Equals(object o) => true; }
            public class H { public H() { } }
            new H();
            """);
        await FailsToCompile("""
            public class A { public A() { } public sealed long F() => 1; }
            public class H { public H() { } }
            new H();
            """);
        await FailsToCompile("""
            public sealed interface I { }
            public class H { public H() { } }
            new H();
            """);
        await FailsToCompile("""
            public static sealed class C { }
            public class H { public H() { } }
            new H();
            """);
        await FailsToCompile("""
            public interface I1 { long Tag(); }
            public interface I2 { long Tag() => 2; }
            public class C : I1, I2 { public C() { } }
            public class H { public H() { } }
            new H();
            """);
    }

    [Test]
    public async Task Mermaid_WithExpression_ListsTargetAndAssignments() {
        var unit = CSharpLanguage.Read("public class C { public C() { } public A M(A a) => a with { X = 1 }; }");
        var body = ((Poly.AbstractSyntax.Nodes.TypeDefinitionNode)unit.Types[0])
            .Methods!.Single(m => m.Name == "M").Body!;
        var mermaid = new MermaidAstGenerator().Generate(body);
        await Assert.That(mermaid).Contains("WithExpression");
        await Assert.That(mermaid).Contains("set:X#0");
    }
}
