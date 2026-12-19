using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>Round-2 review repros for slice 16b2: each expected value is Roslyn's for the same C#.</summary>
public class RecordReviewRound2ReproTests {
    private static void CompileAnalysed(string snippet) {
        var unit = CSharpScript.ReadUnit(snippet);
        var node = CSharpScript.ProgramBlock(unit);
        Interpreter.Compile(node, Interpreter.Analyze(unit, CSharpTypeSystem.Shared), CompilationMode.Normal);
    }

    private static string Run(string types, string body) =>
        CSharpScript.Run($"{types} public class H {{ public H() {{ }} {body} }} new H().M();") is { Success: true } r
            ? r.Value! : "FAILED";

    private const string AB = "public record A { public long X { get; init; } } public record B : A { public long Y { get; init; } }";

    [Test]
    public async Task Record_ToString_ThroughBaseTypedReceiver_UsesRuntimeType() =>
        await Assert.That(Run(AB, "public string M() { var b = new B() with { X = 1, Y = 2 }; A a = b; return a.ToString(); }"))
            .IsEqualTo("\"B { X = 1, Y = 2 }\"");

    [Test]
    public async Task Record_DerivedUserToString_ThroughBaseTypedReceiver_Runs() =>
        await Assert.That(Run("public record A { public long X { get; init; } } public record B : A { public override string ToString() => \"Bee\"; }",
            "public string M() { A a = new B(); return a.ToString(); }")).IsEqualTo("\"Bee\"");

    [Test]
    public async Task Record_NestedMember_PrintsItsRuntimeRecordType() =>
        await Assert.That(Run("public record In { public long V { get; init; } } public record In2 : In { public long U { get; init; } } public record Out(In I);",
            "public string M() { In i = new In2() with { V = 1, U = 2 }; return new Out(i).ToString(); }"))
            .IsEqualTo("\"Out { I = In2 { V = 1, U = 2 } }\"");

    [Test]
    public async Task Record_UnsetValueProperty_PrintsDefault() =>
        await Assert.That(Run("public record A { public long X { get; init; } public bool F { get; init; } }",
            "public string M() => new A().ToString();")).IsEqualTo("\"A { X = 0, F = False }\"");

    [Test]
    public async Task Record_UnsetValueProperty_EqualsExplicitDefault() =>
        await Assert.That(Run("public record A { public long X { get; init; } }",
            "public bool M() => new A() == (new A() with { X = 0 });")).IsEqualTo("true");

    [Test]
    public async Task Record_StringFormat_FailsClosed() =>
        await Assert.That(() => CompileAnalysed("""
            public record A(long X);
            public class H { public H() { } public string M() { var a = new A(1); return string.Format("{0}", a); } }
            new H().M();
            """)).Throws<VmCompileRejectedException>();

    [Test]
    public async Task Record_ObjectEquals_FailsClosed() =>
        await Assert.That(() => CompileAnalysed("""
            public record A(long X);
            public class H { public H() { } public bool M() => object.Equals(new A(1), new A(1)); }
            new H().M();
            """)).Throws<VmCompileRejectedException>();

    [Test]
    public async Task Record_DerivedWith_RunsBaseUserCopyConstructor() =>
        await Assert.That(Run("public record A { public long X { get; init; } public A() { } protected A(A o) { this.X = 100; } } public record B : A { public long Y { get; init; } }",
            "public string M() { var b = new B() with { X = 1, Y = 2 }; var c = b with { }; return c.ToString(); }"))
            .IsEqualTo("\"B { X = 100, Y = 2 }\"");

    // Runs on master 5a4e8ab4 and answers false there.
    [Test]
    public async Task GenericClass_IsDifferentClosedType_IsFalse() =>
        await Assert.That(Run("public class Box<T> { public Box() { } }",
            "public bool M() { object a = new Box<long>(); return a is Box<string>; }")).IsEqualTo("false");

    // C#-reader enum shape (int-typed const fields). Master runs this and answers "2"; C# answers "Green".
    [Test]
    public async Task EnumConst_ToString_DoesNotCrash() {
        var color = new TypeDefinitionNode("Color", "Sample", Form: TypeDeclarationForm.Enum,
            Fields: [new FieldDefinitionNode("Red", TypeReference.To(typeof(int)), new Constant(1), IsStatic: true, IsConst: true),
                     new FieldDefinitionNode("Green", TypeReference.To(typeof(int)), new Constant(2), IsStatic: true, IsConst: true)]);
        var ctx = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        new TypeDefinitionNodeAnalyzer().Analyze(ctx, color);
        var source = ctx.GetMetadata<AstTypeRegistry>(default)!;
        var program = new Invoke(new Member(new Member(new NamedTypeReference("Color", "Sample"), "Green"), "ToString"));
        await Assert.That(() => {
            using var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));
            return r.GetValue<string>();
        }).ThrowsNothing();
    }
}
