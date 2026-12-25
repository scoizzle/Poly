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

    private static void CompileAnalysed(string snippet) {
        var unit = CSharpScript.ReadUnit(snippet);
        var node = CSharpScript.ProgramBlock(unit);
        Interpreter.Compile(node, Interpreter.Analyze(unit, CSharpTypeSystem.Shared), CompilationMode.Normal);
    }

    private static async Task FailsToCompile(string snippet) {
        await Assert.That(() => CompileAnalysed(snippet))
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
    public async Task ObjectTypedRecord_ToStringUsesRuntimeToString_EqualsFailsClosedTyped() {
        await Assert.That(Run("public record A(long X);",
            "public string M() { object o = new A(1); return o.ToString(); }")).IsEqualTo("\"A { X = 1 }\"");
        var result = CSharpScript.Run("using System; public record A(long X); public class H { public H() { } public bool M() { object o = new A(1); object p = new A(1); return o.Equals(p); } } new H().M();");
        await Assert.That(result.Success).IsFalse();
        await Assert.That(string.Join("|", result.Diagnostics)).Contains("RecordClrBoundaryException");
        var hash = CSharpScript.Run("using System; public record A(long X); public class H { public H() { } public long M() { object o = new A(1); return o.GetHashCode(); } } new H().M();");
        await Assert.That(hash.Success).IsFalse();
        await Assert.That(string.Join("|", hash.Diagnostics)).Contains("RecordClrBoundaryException");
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
    public async Task NestedNonRecordSyntaxClass_ToString_PrintsTypeName() =>
        await Assert.That(Run("public class Plain { public Plain() { } } public record Out(Plain P);",
            "public string M() { return new Out(new Plain()).ToString(); }"))
            .IsEqualTo("\"Out { P = Plain }\"");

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

    [Test]
    public async Task SealedInterface_IsRejectedWithPositionedError() {
        var error = Assert.Throws<FormatException>(() => CSharpLanguage.Read("public sealed interface I { }"));
        await Assert.That(error.Message).Contains("CS0106");
        await Assert.That(error.Message).Contains("line 1");
    }

    [Test]
    public async Task GenericListOfRecord_Add_Indexer_Foreach_Works() {
        var value = Run("public record A(long X);",
            "public long M() { var list = new List<A>(); list.Add(new A(2)); list.Add(new A(3)); long s = 0; foreach (var a in list) s = s + a.X; return s + list[1].X + list.Count; }");
        await Assert.That(value).IsEqualTo("10");
    }

    [Test]
    public async Task Record_UserCopyConstructor_AssignsSomeMembers_MatchesRoslyn() {
        var value = Run("public record A { public long X { get; init; } public long Y { get; init; } public A() { } protected A(A o) { this.X = 7; } }",
            "public string M() { var a = new A(); var b = a with { Y = 2 }; var c = a with { }; return b.ToString() + \"|\" + c.ToString(); }");
        await Assert.That(value).IsEqualTo("\"A { X = 7, Y = 2 }|A { X = 7, Y = 0 }\"");
    }

    [Test]
    public async Task EnumConst_Addition_IsInteger() {
        var color = new Poly.AbstractSyntax.Nodes.TypeDefinitionNode("Color", "Sample",
            Form: Poly.AbstractSyntax.Nodes.TypeDeclarationForm.Enum,
            Fields: [
                new Poly.AbstractSyntax.Nodes.FieldDefinitionNode("Red", Poly.Interpretation.TypeReferenceExtensions.To<int>(), new Poly.AbstractSyntax.Nodes.Constant(1), IsStatic: true, IsConst: true),
                new Poly.AbstractSyntax.Nodes.FieldDefinitionNode("Green", Poly.Interpretation.TypeReferenceExtensions.To<int>(), new Poly.AbstractSyntax.Nodes.Constant(2), IsStatic: true, IsConst: true),
            ]);
        var ctx = Poly.AbstractSyntax.Analysis.AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        new Poly.AbstractSyntax.Analysis.TypeDefinitionNodeAnalyzer().Analyze(ctx, color);
        var source = ctx.GetState<Poly.AbstractSyntax.Analysis.AstTypeRegistry>()!;
        var program = new Poly.AbstractSyntax.Nodes.Add(
            new Poly.AbstractSyntax.Nodes.Member(new Poly.AbstractSyntax.Nodes.NamedTypeReference("Color", "Sample"), "Green"),
            new Poly.AbstractSyntax.Nodes.Constant(1L));
        using var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));
        await Assert.That(r.GetValue<long>()).IsEqualTo(3L);
    }

    [Test]
    public async Task Record_GenericListContains_FailsClosed() =>
        await Assert.That(() => CompileAnalysed("""
            public record A(long X);
            public class H { public H() { } public bool M() { var list = new List<A>(); list.Add(new A(1)); return list.Contains(new A(1)); } }
            new H().M();
            """)).Throws<VmCompileRejectedException>();

    [Test]
    public async Task Record_ConvertToString_FailsClosed() =>
        await Assert.That(() => CompileAnalysed("""
            public record A(long X);
            public class H { public H() { } public string M() => Convert.ToString(new A(1)); }
            new H().M();
            """)).Throws<VmCompileRejectedException>();

    [Test]
    public async Task ObjectReferenceEquals_WithRecords_IsAllowed() =>
        await Assert.That(Run("public record A(long X);",
            "public bool M() => object.ReferenceEquals(new A(1), new A(1));")).IsEqualTo("false");

    [Test]
    public async Task GenericClass_DifferentClosedType_AsAndCastThrow() {
        const string types = "public class Box<T> { public Box() { } }";
        await Assert.That(Run(types,
            "public bool M() { object a = new Box<long>(); return (a as Box<string>) == null; }")).IsEqualTo("true");
        await Assert.That(Run(types,
            "public bool M() { object a = new Box<long>(); try { var b = (Box<string>)a; return true; } catch (InvalidCastException) { return false; } }"))
            .IsEqualTo("false");
    }

    [Test]
    public async Task EnumConst_ToString_ReturnsMasterIntegerString() {
        var color = new Poly.AbstractSyntax.Nodes.TypeDefinitionNode("Color", "Sample",
            Form: Poly.AbstractSyntax.Nodes.TypeDeclarationForm.Enum,
            Fields: [
                new Poly.AbstractSyntax.Nodes.FieldDefinitionNode("Red", Poly.Interpretation.TypeReferenceExtensions.To<int>(), new Poly.AbstractSyntax.Nodes.Constant(1), IsStatic: true, IsConst: true),
                new Poly.AbstractSyntax.Nodes.FieldDefinitionNode("Green", Poly.Interpretation.TypeReferenceExtensions.To<int>(), new Poly.AbstractSyntax.Nodes.Constant(2), IsStatic: true, IsConst: true),
            ]);
        var ctx = Poly.AbstractSyntax.Analysis.AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        new Poly.AbstractSyntax.Analysis.TypeDefinitionNodeAnalyzer().Analyze(ctx, color);
        var source = ctx.GetState<Poly.AbstractSyntax.Analysis.AstTypeRegistry>()!;
        var program = new Poly.AbstractSyntax.Nodes.Invoke(
            new Poly.AbstractSyntax.Nodes.Member(
                new Poly.AbstractSyntax.Nodes.Member(new Poly.AbstractSyntax.Nodes.NamedTypeReference("Color", "Sample"), "Green"),
                "ToString"));
        using var r = CSharpInterpreter.Execute(CSharpInterpreter.Compile(program, source));
        await Assert.That(r.GetValue<string>()).IsEqualTo("2");
    }

    [Test]
    public async Task Record_ListIndexOf_FailsClosed() =>
        await Assert.That(() => CompileAnalysed("""
            public record A(long X);
            public class H { public H() { } public bool M() { var list = new List<A>(); list.Add(new A(1)); return list.IndexOf(new A(1)) >= 0; } }
            new H().M();
            """)).Throws<VmCompileRejectedException>();

    [Test]
    public async Task Record_HashSetAdd_FailsClosed() =>
        await Assert.That(() => CompileAnalysed("""
            public record A(long X);
            public class H { public H() { } public bool M() { var hs = new HashSet<A>(); return hs.Add(new A(1)); } }
            new H().M();
            """)).Throws<VmCompileRejectedException>();

    [Test]
    public async Task Record_EqualityComparer_FailsClosed() =>
        await Assert.That(() => CompileAnalysed("""
            public record A(long X);
            public class H { public H() { } public bool M() => EqualityComparer<A>.Default.Equals(new A(1), new A(1)); }
            new H().M();
            """)).Throws<VmCompileRejectedException>();

    [Test]
    public async Task Record_NonGenericObjectParameter_FailsClosed() =>
        await Assert.That(() => CompileAnalysed("""
            public record A(long X);
            public class H { public H() { } public void M() { System.Console.WriteLine(new A(1)); } }
            new H().M();
            """)).Throws<VmCompileRejectedException>();

    [Test]
    public async Task Record_EnumerableDistinct_FailsClosed() =>
        await Assert.That(() => CompileAnalysed("""
            public record A(long X);
            public class H { public H() { } public long M() { var xs = new List<A>(); xs.Add(new A(1)); return xs.Distinct().Count(); } }
            new H().M();
            """)).Throws<VmCompileRejectedException>();

    [Test]
    public async Task Record_DictionaryKey_FailsClosed() =>
        await Assert.That(() => CompileAnalysed("""
            public record A(long X);
            public class H { public H() { } public bool M() { var d = new Dictionary<A, long>(); d.Add(new A(1), 2); return d.ContainsKey(new A(1)); } }
            new H().M();
            """)).Throws<VmCompileRejectedException>();

    [Test]
    public async Task List_LongElementType_IndexGetSetCountForeach() =>
        await Assert.That(Run("", "public long M() { var l = new List<long>(); l.Add(1); l.Add(2); l[0] = 5; long s = 0; foreach (var x in l) s = s + x; return s + l[1] + l.Count; }")).IsEqualTo("11");

    [Test]
    public async Task List_StringElementType_IndexGetSetCountForeach() =>
        await Assert.That(Run("", "public string M() { var l = new List<string>(); l.Add(\"a\"); l.Add(\"b\"); l[0] = \"c\"; string s = \"\"; foreach (var x in l) s = s + x; return s + l[1] + l.Count; }")).IsEqualTo("\"cbb2\"");

    [Test]
    public async Task List_ObjectElementType_IndexGetSetCountForeach() =>
        await Assert.That(Run("", "public string M() { var l = new List<object>(); l.Add(\"a\"); l.Add(2L); l[0] = \"c\"; string s = \"\"; foreach (var x in l) s = s + x; return s + l[1] + l.Count; }")).IsEqualTo("\"c222\"");

    [Test]
    public async Task List_SyntaxElementType_IndexGetSetForeach() {
        await Assert.That(Run("public record A(long X);", "public long M() { var l = new List<A>(); l.Add(new A(1)); l.Add(new A(2)); l[0] = new A(5); long s = 0; foreach (var x in l) s = s + x.X; return s + l[1].X + l.Count; }")).IsEqualTo("11");
    }

    [Test]
    public async Task Record_ImplementsInterface_DefaultMemberThroughInterface() {
        const string types = "public interface ITag { long Tag() => 7; } public record R(long X) : ITag;";
        await Assert.That(Run(types, "public long M() { ITag t = new R(1); return t.Tag(); }")).IsEqualTo("7");
    }

    [Test]
    public async Task Record_BaseRecordAndInterface_DefaultMemberThroughInterface() {
        const string types = "public interface ITag { long Tag() => 7; } public record A { public long X { get; init; } } public record R : A, ITag { public long Y { get; init; } }";
        await Assert.That(Run(types, "public long M() { ITag t = new R() with { X = 1, Y = 2 }; return t.Tag() + ((R)t).X + ((R)t).Y; }")).IsEqualTo("10");
    }

    [Test]
    public async Task Record_UserCopyCtor_ThreeLevelOnlyDerivedUser() =>
        await Assert.That(Run("public record A { public long X { get; init; } } public record B : A { public long Y { get; init; } } public record C : B { public long Z { get; init; } public C() { } protected C(C o) : base(o) { this.Z = o.Z + 300; } }",
            "public string M() { var c = new C() with { X = 1, Y = 2, Z = 3 }; return (c with { }).ToString(); }"))
            .IsEqualTo("\"C { X = 1, Y = 2, Z = 303 }\"");

    [Test]
    public async Task Record_WithThroughBaseReceiver_ThreeLevel_RuntimeType() =>
        await Assert.That(Run("public record A { public long X { get; init; } } public record B : A { public long Y { get; init; } public B() { } protected B(B o) : base(o) { this.Y = o.Y + 200; } } public record C : B { public long Z { get; init; } }",
            "public string M() { A a = new C() with { X = 1, Y = 2, Z = 3 }; return (a with { }).ToString(); }"))
            .IsEqualTo("\"C { X = 1, Y = 202, Z = 3 }\"");

    [Test]
    public async Task Record_ListOfObject_HoldingRecord_AddIndexForeachInterpolation() =>
        await Assert.That(Run("public record A(long X);",
            "public string M() { var l = new List<object>(); l.Add(new A(1)); l.Add(new A(2)); object first = l[0]; string s = \"\"; foreach (var x in l) s = s + $\"[{x}]\"; return $\"{first}|{s}\"; }"))
            .IsEqualTo("\"A { X = 1 }|[A { X = 1 }][A { X = 2 }]\"");

    [Test]
    public async Task Record_ObjectField_StringConversion_UsesRuntimeToString() =>
        await Assert.That(Run("public record A(long X);",
            "public object F; public string M() { this.F = new A(1); string a = this.F.ToString(); string b = $\"{this.F}\"; string c = \"x\" + this.F; return a + \"|\" + b + \"|\" + c; }"))
            .IsEqualTo("\"A { X = 1 }|A { X = 1 }|xA { X = 1 }\"");

    [Test]
    public async Task Record_ThroughObject_DisallowedClrBoundary_ThrowsTypedException() {
        var result = CSharpScript.Run("using System; public record A(long X); public class H { public H() { } public bool M() { object o = new A(1); return new Tuple<object>(o) != null; } } new H().M();");
        await Assert.That(result.Success).IsFalse();
        await Assert.That(string.Join("|", result.Diagnostics)).Contains("RecordClrBoundaryException");
        await Assert.That(string.Join("|", result.Diagnostics)).Contains("A");
    }

    [Test]
    public async Task ObjectLocal_NonRecord_DisallowedBoundaries_BehaveAsMaster() {
        await Assert.That(Run("public class P { public P() { } }",
            "public bool M() { object o = 42L; return string.Format(\"{0}\", o) == \"42\" && new Tuple<object>(o) != null; }")).IsEqualTo("true");
        await Assert.That(Run("public class P { public P() { } }",
            "public bool M() { object o = new P(); return object.ReferenceEquals(new Tuple<object>(o).Item1, o); }")).IsEqualTo("true");
    }

    [Test]
    public async Task Record_ImplementsInterface_PropertyAndDefaultMethod() {
        const string types = "public interface ICheck { long Value { get; } long Tag() => 9; } public record R(long Value) : ICheck;";
        await Assert.That(Run(types, "public long M() { ICheck c = new R(3); return c.Value + c.Tag(); }")).IsEqualTo("12");
    }

    [Test]
    public async Task ListOfObject_RecordElement_IndexReturnsSameInstance() =>
        await Assert.That(Run("public record A(long X);",
            "public bool M() { object a = new A(1); var l = new List<object>(); l.Add(a); return object.ReferenceEquals(l[0], a); }")).IsEqualTo("true");

    [Test]
    public async Task Record_SupportCode_ListCopyAddToArrayForeachAndAppend() =>
        await Assert.That(Run("using System.Text; public record A(long X);",
            "public string M() { var src = new List<A>(); src.Add(new A(1)); src.Add(new A(2)); var copy = new List<A>(src); var arr = copy.ToArray(); var sb = new StringBuilder(); foreach (var x in copy) sb.Append(x); return copy.Count + \"|\" + arr.Length + \"|\" + sb.ToString(); }"))
            .IsEqualTo("\"2|2|A { X = 1 }A { X = 2 }\"");

    [Test]
    public async Task SyntaxArray_Record_LengthIndexSetForeachMember() =>
        await Assert.That(Run("public record A(long X);",
            "public long M() { var a = new A[2]; a[0] = new A(1); a[1] = new A(2); long s = 0; foreach (var x in a) s = s + x.X; a[0] = new A(5); return a.Length + s + a[0].X; }"))
            .IsEqualTo("10");

    [Test]
    public async Task SyntaxArray_Class_LengthIndexSetForeachMember() =>
        await Assert.That(Run("public class C { public C() { } public long V = 2; }",
            "public long M() { var a = new C[2]; a[0] = new C(); a[1] = new C(); long s = 0; foreach (var x in a) s = s + x.V; a[0] = new C(); return a.Length + s + a[0].V; }"))
            .IsEqualTo("8");

    [Test]
    public async Task SyntaxArray_ToArray_Record_MemberAndLength() =>
        await Assert.That(Run("public record A(long X);",
            "public long M() { var l = new List<A>(); l.Add(new A(3)); var a = l.ToArray(); return a.Length + a[0].X; }"))
            .IsEqualTo("4");

    [Test]
    public async Task SyntaxArray_Parameter_Record_IndexAndLength() =>
        await Assert.That(Run("public record A(long X);",
            "public long Sum(A[] arr) => arr.Length + arr[0].X; public long M() { var a = new A[1]; a[0] = new A(7); return this.Sum(a); }"))
            .IsEqualTo("8");

    private static string A1Types() => "public record A(long X);";

    private static void RunThrowing(string types, string body) {
        var unit = CSharpScript.ReadUnit($"{types} public class H {{ public H() {{ }} {body} }} new H().M();");
        var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
        var program = Interpreter.Compile(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.Normal);
        using var exec = Interpreter.Execute(program, _ => { });
    }

    [Test]
    public async Task Record_InsideListOfObject_SetEquals_ThrowsBoundary() =>
        await Assert.That(() => RunThrowing(A1Types(), "public bool M() { var h = new HashSet<object>(); var l = new List<object>(); l.Add(new A(1)); return h.SetEquals(l); }"))
            .Throws<RecordClrBoundaryException>();

    [Test]
    public async Task ListOfObject_OfLongs_HashSetConstructor_BehavesAsMaster() =>
        await Assert.That(Run("", "public long M() { var l = new List<object>(); l.Add(1L); l.Add(2L); return new HashSet<object>(l).Count; }")).IsEqualTo("2");

    [Test]
    public async Task ListOfObject_CopyConstructor_HoldingRecord_IsAllowed() =>
        await Assert.That(Run("public record A(long X);",
            "public long M() { var l = new List<object>(); l.Add(new A(1)); var c = new List<object>(l); return c.Count + ((A)c[0]).X; }")).IsEqualTo("2");

    [Test]
    public async Task Record_StaticallyTypedRecordList_HashSetConstructor_FailsClosed() =>
        await FailsToCompile("""
            using System.Collections.Generic;
            public record A(long X);
            public class H { public H() { } public long M() { var l = new List<A>(); l.Add(new A(1)); return new HashSet<object>(l).Count; } }
            new H().M();
            """);

    [Test]
    public async Task Record_PrintMembers_NonSealedWithoutVirtual_IsRefused() {
        var error = Assert.Throws<FormatException>(() => CSharpLanguage.Read(
            "using System.Text; public record A(long X) { protected bool PrintMembers(StringBuilder b) => true; }"));
        await Assert.That(error.Message).Contains("CS8872");
    }

    [Test]
    public async Task StringFormat_RecordObject_ThrowsBoundary() =>
        await Assert.That(() => RunThrowing(A1Types(), "public string M() => string.Format(\"{0}\", (object)new A(1));"))
            .Throws<RecordClrBoundaryException>();

    [Test]
    public async Task Record_InObjectArray_StringConcat_DoesNotMutateArray() =>
        await Assert.That(Run("public record A(long X);",
            "public string M() { var a = new object[1]; a[0] = new A(1); var s = string.Concat(a); return s + \"|\" + (a[0] is A); }"))
            .IsEqualTo("\"A { X = 1 }|True\"");

    [Test]
    public async Task SyntaxArray_ObjectTyped_StringFormatConcatInterpolation() {
        const string types = "public record A(long X);";
        await Assert.That(Run(types, "public string M() { A[] xs = new A[1]; object o = xs; return string.Format(\"{0}\", o); }"))
            .IsEqualTo("\"A[]\"");
        await Assert.That(Run(types, "public string M() { A[] xs = new A[1]; object o = xs; return $\"{o}\"; }"))
            .IsEqualTo("\"A[]\"");
        await Assert.That(Run(types, "public string M() { A[] xs = new A[1]; object o = xs; return string.Concat(o); }"))
            .IsEqualTo("\"A[]\"");
    }

    [Test]
    public async Task SyntaxList_ObjectTyped_StringFormatConcatInterpolation() {
        const string types = "public record A(long X);";
        const string expected = "\"System.Collections.Generic.List`1[A]\"";
        await Assert.That(Run(types, "public string M() { List<A> xs = new List<A>(); object o = xs; return string.Format(\"{0}\", o); }")).IsEqualTo(expected);
        await Assert.That(Run(types, "public string M() { List<A> xs = new List<A>(); object o = xs; return $\"{o}\"; }")).IsEqualTo(expected);
        await Assert.That(Run(types, "public string M() { List<A> xs = new List<A>(); object o = xs; return string.Concat(o); }")).IsEqualTo(expected);
    }

    [Test]
    public async Task SyntaxArray_FromToArray_ObjectTyped_Interpolation() =>
        await Assert.That(Run("public record A(long X);",
            "public string M() { var l = new List<A>(); l.Add(new A(1)); object o = l.ToArray(); return $\"{o}\"; }"))
            .IsEqualTo("\"A[]\"");

    [Test]
    public async Task Record_HoldingNestedSyntaxCollection_ToString() =>
        await Assert.That(Run("public record A(long X); public record R(List<A[]> Xs);",
            "public string M() => new R(new List<A[]>()).ToString();"))
            .IsEqualTo("\"R { Xs = System.Collections.Generic.List`1[A[]] }\"");

    [Test]
    public async Task Record_InEnumerableObject_StringConcat() =>
        await Assert.That(Run("public record A(long X);",
            "public string M() { var l = new List<object>(); l.Add(new A(1)); IEnumerable<object> e = l; return string.Concat(e); }"))
            .IsEqualTo("\"A { X = 1 }\"");

    [Test]
    public async Task FileScopedNamespace_PropagatesToTypesAndRecordFormatsQualified() {
        const string source = """
            using System;
            namespace Foo;
            public record A(long X);
            public record R(A[] Xs);
            public class H { public H() { } public string M() { var xs = new A[1]; return new R(xs).ToString(); } }
            new H().M();
            """;
        var unit = CSharpLanguage.Read(source);
        await Assert.That(unit.Namespace).IsEqualTo("Foo");
        await Assert.That(unit.Types.All(t => t.Namespace == "Foo")).IsTrue();
        var text = CSharpLanguage.Write(unit);
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(text))).IsEqualTo(text);
        var result = CSharpScript.Run(source);
        await Assert.That(result.Success).IsTrue();
        await Assert.That(result.Value?.ToString()).IsEqualTo("\"R { Xs = Foo.A[] }\"");
    }

    [Test]
    public async Task StringConcat_FourArguments_SyntaxClass_PrintsTypeName() =>
        await Assert.That(Run("public class C { public C() { } }",
            "public string M() => string.Concat(\"a\", \"b\", \"c\", new C());"))
            .IsEqualTo("\"abcC\"");

    [Test]
    public async Task StringConcat_FourArguments_SyntaxClassWithToStringOverride_PrintsOverride() =>
        await Assert.That(Run("public class C { public C() { } public override string ToString() => \"K\"; }",
            "public string M() => string.Concat(\"a\", \"b\", \"c\", new C());"))
            .IsEqualTo("\"abcK\"");

    [Test]
    public async Task StringConcat_FiveSyntaxClasses_PrintTypeNames() =>
        await Assert.That(Run("public class C { public C() { } }",
            "public string M() => string.Concat(new C(), new C(), new C(), new C(), new C());"))
            .IsEqualTo("\"CCCCC\"");

    [Test]
    public async Task StringConcat_FiveStrings_PrintsJoinedString() =>
        await Assert.That(Run("", "public string M() => string.Concat(\"a\", \"b\", \"c\", \"d\", \"e\");"))
            .IsEqualTo("\"abcde\"");

    [Test]
    public async Task StringFormat_PlainSyntaxClass_DoesNotAddNewRefusal() {
        var result = CSharpScript.Run("public class C { public C() { } } public class H { public H() { } public string M() => string.Format(\"{0}\", new C()); } new H().M();");
        await Assert.That(result.Success).IsTrue();
    }

    [Test]
    public async Task StringConcat_SingleCharArray_PrintsRoslynValue() =>
        await Assert.That(Run("",
            "public string M() { var a = new char[2]; a[0] = 'p'; a[1] = 'q'; return string.Concat(a); }"))
            .IsEqualTo("\"pq\"");

    [Test]
    public async Task StringConcat_FourCharArrays_PrintsRoslynValue() =>
        await Assert.That(Run("",
            "public string M() { var a = new char[2]; a[0] = 'p'; a[1] = 'q'; return string.Concat(a, a, a, a); }"))
            .IsEqualTo("\"pqpqpqpq\"");

    [Test]
    public async Task ClassWithOverrideCallingBaseToString_PrintsRoslynValue() =>
        await Assert.That(Run("public class Z { public Z() { } public override string ToString() => \"[\" + base.ToString() + \"]\"; }",
            "public string M() => \"a\" + new Z();"))
            .IsEqualTo("\"a[Z]\"");

    [Test]
    public async Task ClassWithUncompilableOverride_IsPositionedRefusal() {
        var unit = CSharpScript.ReadUnit(
            "public class Z { public Z() { } public override string ToString() { var f = (long x) => x + 1; return \"z\"; } } "
            + "public class H { public H() { } public string M() => \"a\" + new Z(); } new H().M();");
        var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
        var program = Interpreter.Compile(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.Normal);
        VmCompileRejectedException? rejected = null;
        try {
            using var exec = Interpreter.Execute(program, _ => { });
        }
        catch (VmCompileRejectedException ex) {
            rejected = ex;
        }
        await Assert.That(rejected).IsNotNull();
        await Assert.That(rejected!.At).IsNotNull();
    }

    [Test]
    public async Task OpenGenericClassConstruction_IsPositionedCompileRefusal() {
        VmCompileRejectedException? rejected = null;
        try {
            CompileAnalysed("""
                public class Box<T> { public Box() { } }
                public class W<T> { public W() { } public object F() => new Box<T>(); }
                new W<long>().F();
                """);
        }
        catch (VmCompileRejectedException e) {
            rejected = e;
        }
        await Assert.That(rejected).IsNotNull();
        await Assert.That(rejected!.At).IsNotNull();
    }

    [Test]
    public async Task StringConcat_MoreThanThreeArguments_PrintsRoslynValue() =>
        await Assert.That(Run("public record A(long X);",
            "public string M() { var xs = new A[1]; return string.Concat(\"a\", \"b\", \"c\", xs); }"))
            .IsEqualTo("\"abcA[]\"");

    [Test]
    public async Task OpenGenericClassArray_InGenericClassMethod_PrintsMasterRuntimeType() =>
        await Assert.That(Run("public class Box<T> { public Box() { } } public class W<T> { public W() { } public string F() { var a = new Box<T>[1]; object o = a; return \"x\" + o; } }",
            "public string M() => new W<long>().F();"))
            .IsEqualTo("\"xSystem.Object[]\"");

    [Test]
    public async Task OpenGenericRecordArray_InGenericMethod_PrintsMasterRuntimeType() =>
        await Assert.That(Run("public record Box<T>(T V); public class G { public G() { } public string F<T>() { object o = new Box<T>[1]; return \"x\" + o; } }",
            "public string M() { var g = new G(); return g.F<long>(); }"))
            .IsEqualTo("\"xSystem.Object[]\"");

    [Test]
    public async Task StringConcat_SingleCollectionArgument_JoinsElements() =>
        await Assert.That(Run("", "public string M() { var a = new long[2]; a[0] = 1; a[1] = 2; return string.Concat(a); }"))
            .IsEqualTo("\"12\"");

    [Test]
    public async Task StringConcat_ObjectParamsWithCollectionElement_PrintsTypeName() =>
        await Assert.That(Run("", "public string M() { var a = new long[1]; var o = new object[1]; o[0] = a; return string.Concat(o); }"))
            .IsEqualTo("\"System.Int64[]\"");

    [Test]
    public async Task StringConcat_TwoCollections_PrintsTypeNames() =>
        await Assert.That(Run("", "public string M() { var a = new long[1]; return string.Concat(a, a); }"))
            .IsEqualTo("\"System.Int64[]System.Int64[]\"");

    [Test]
    public async Task Record_HoldingGenericSyntaxCollection_PrintsClosedGenericTypeName() {
        var result = CSharpScript.Run("""
            using System.Collections.Generic;
            public record A(long X);
            public record Box<T>(T V);
            public record R(List<Box<A>> Xs);
            public class H { public H() { } public string M() => new R(new List<Box<A>>()).ToString(); }
            new H().M();
            """);
        await Assert.That(result.Success).IsTrue();
        await Assert.That(result.Value?.ToString()).IsEqualTo("\"R { Xs = System.Collections.Generic.List`1[Box`1[A]] }\"");
    }
}