using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation.Vm.Abi;

/// <summary>
/// Boundary conversion regressions (#1220, #1221, #1222, #1224, #1225): every call,
/// return, member write, target-typed default and closed generic argument converts through
/// the one conversion rule table and agrees with the C# compiled by Roslyn.</summary>
public class ConversionBoundaryVmTests {
    private const string Program = """
        public class Ops
        {
            public Ops() { }
            public static int Run()
            {
                BODY
            }
        }
        """;

    private static string With(string body) => Program.Replace("BODY", body);

    private static object? RunVm(string source) {
        var unit = CSharpScript.ReadUnit(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length > 0)
            throw new InvalidOperationException(string.Join("; ", errors.Select(d => d.Message)));
        var run = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Run");
        var program = CSharpInterpreter.Compile(run.Body!, analysis, CompilationMode.Normal);
        using var execution = CSharpInterpreter.Execute(program);
        return execution.Result.Value;
    }

    private static object? RunPrinted(string source) {
        var unit = CSharpLanguage.Read(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var printed = new CSharpWriter(analysis).Write(unit);
        var assembly = ExportedCSharp.CompileAndLoad(printed, "Boundary" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        try { return method.Invoke(null, null); }
        catch (TargetInvocationException exception) { throw exception.InnerException!; }
    }

    private static async Task AssertBothSides(string source, long expected) {
        await Assert.That(Convert.ToInt64(RunPrinted(source))).IsEqualTo(expected).Because("printed C#");
        await Assert.That(Convert.ToInt64(RunVm(source))).IsEqualTo(expected).Because("VM");
    }

    // #1220: inline and stored lambda call boundaries convert arguments to the parameter type.
    [Test]
    public async Task LambdaArgument_IntToDoubleParameter_Converts() =>
        await AssertBothSides(With("return ((double p) => (int)(p * 2))(5);"), 10);

    [Test]
    public async Task LambdaArgument_IntToFloatParameter_Converts() =>
        await AssertBothSides(With("return ((float p) => (int)(p * 2))(5);"), 10);

    [Test]
    public async Task LambdaArgument_IntToDecimalParameter_Converts() =>
        await AssertBothSides(With("return ((decimal p) => (int)(p * 2))(5);"), 10);

    [Test]
    public async Task LambdaArgument_IntToNullableIntParameter_Converts() =>
        await AssertBothSides(With("return ((int? p) => p ?? -9)(5);"), 5);

    [Test]
    public async Task LambdaArgument_IntToObjectParameter_Boxes() =>
        await AssertBothSides(With("return ((object o) => o == null ? 1 : 0)(5);"), 0);

    [Test]
    public async Task StoredLambdaArgument_IntToNullableIntParameter_Converts() =>
        await AssertBothSides(With("var f = (int? p) => p ?? -9; return f(5);"), 5);

    // #1221: declared returns convert from the expression type to the declared type.
    private const string ReturnTypes = """
        public interface IGet
        {
            double Get();
        }
        public class Getter : IGet
        {
            public Getter() { }
            public double Get() { return 5; }
        }
        public class P
        {
            public P() { }
            public double GetLit() { return 5; }
            public float GetFloat() { return 5; }
            public decimal GetDecimal() { return 5; }
            public double Prop => 5;
        }
        """;

    private static string ReturnProgram(string body) =>
        ReturnTypes + "\npublic class Ops\n{\n    public Ops() { }\n    public static int Run()\n    {\n" + body + "\n    }\n}\n";

    [Test]
    public async Task Return_IntToDeclaredDouble_Converts() =>
        await AssertBothSides(ReturnProgram("var p = new P(); return (int)(p.GetLit() * 2);"), 10);

    [Test]
    public async Task Return_IntToDeclaredFloat_Converts() =>
        await AssertBothSides(ReturnProgram("var p = new P(); return (int)(p.GetFloat() * 2);"), 10);

    [Test]
    public async Task Return_IntToDeclaredDecimal_Converts() =>
        await AssertBothSides(ReturnProgram("var p = new P(); return (int)(p.GetDecimal() * 2);"), 10);

    [Test]
    public async Task Return_ComputedPropertyIntToDeclaredDouble_Converts() =>
        await AssertBothSides(ReturnProgram("var p = new P(); return (int)(p.Prop * 2);"), 10);

    [Test]
    public async Task Return_InterfaceDispatchIntToDeclaredDouble_Converts() =>
        await AssertBothSides(ReturnProgram("IGet g = new Getter(); return (int)(g.Get() * 2);"), 10);

    // #1222: member writes decode the assigned word by the source's analysis type.
    private const string MemberTypes = """
        public class P
        {
            public double D;
            public float F;
            public double PD { get; set; }
            public P() { }
            public P(double d) { this.D = d; }
            public int ReadD() { return (int)(this.D * 2); }
        }
        """;

    private static string MemberProgram(string body) =>
        MemberTypes + "\npublic class Ops\n{\n    public Ops() { }\n    public static int Run()\n    {\n" + body + "\n    }\n}\n";

    [Test]
    public async Task MemberWrite_DoubleField_ConvertsAndReadsBack() =>
        await AssertBothSides(MemberProgram("var p = new P(); p.D = 2.5; return (int)(p.D * 2);"), 5);

    [Test]
    public async Task MemberWrite_FloatField_ConvertsAndReadsBack() =>
        await AssertBothSides(MemberProgram("var p = new P(); p.F = 2.5f; return (int)(p.F * 2);"), 5);

    [Test]
    public async Task MemberWrite_ConstructorDoubleField_Converts() =>
        await AssertBothSides(MemberProgram("var p = new P(1.5); return p.ReadD();"), 3);

    [Test]
    public async Task MemberWrite_DoubleProperty_ConvertsAndReadsBack() =>
        await AssertBothSides(MemberProgram("var p = new P(); p.PD = 2.5; return (int)(p.PD * 2);"), 5);

    // #1224: target-typed default resolves from the expected type at each consumer site.
    private const string DefaultTypes = """
        public class P
        {
            public P() { }
            public int UseDefault() { int? q = default; return q ?? -1; }
            public int TakeNullable(int? v) { return v ?? -9; }
            public int Choose(bool b) => b ? 5 : default;
            public int HasValue(int? v) { return v.HasValue ? 1 : 0; }
            public int IsNull(object? o) { return o == null ? 1 : 0; }
        }
        """;

    private static string DefaultProgram(string body) =>
        DefaultTypes + "\npublic class Ops\n{\n    public Ops() { }\n    public static int Run()\n    {\n" + body + "\n    }\n}\n";

    [Test]
    public async Task Default_NullableLocal_IsAbsent() =>
        await AssertBothSides(DefaultProgram("int? q = default; return q ?? -1;"), -1);

    [Test]
    public async Task Default_NullableLocal_HasNoValue() =>
        await AssertBothSides(DefaultProgram("double? q = default; return q.HasValue ? 1 : 0;"), 0);

    [Test]
    public async Task Default_DecimalLocal_IsZero() =>
        await AssertBothSides(DefaultProgram("decimal d = default; return (int)(d + 1m);"), 1);

    [Test]
    public async Task Default_NullableLocalInMethod_IsAbsent() =>
        await AssertBothSides(DefaultProgram("var p = new P(); return p.UseDefault();"), -1);

    [Test]
    public async Task Default_ArgumentToNullableParameter_IsAbsent() =>
        await AssertBothSides(DefaultProgram("var p = new P(); return p.TakeNullable(default);"), -9);

    // #1225: closed generic method arguments convert to the substituted parameter type.
    private const string GenericTypes = """
        public class Box<T>
        {
            public Box() { }
            public T Echo(T v) => v;
        }
        """;

    private static string GenericProgram(string body) =>
        GenericTypes + "\npublic class Ops\n{\n    public Ops() { }\n    public static int Run()\n    {\n" + body + "\n    }\n}\n";

    [Test]
    public async Task ClosedGenericArgument_IntToDouble_Converts() =>
        await AssertBothSides(GenericProgram("var b = new Box<double>(); return (int)(b.Echo(2) * 2);"), 4);

    [Test]
    public async Task ClosedGenericArgument_IntToLong_Converts() =>
        await AssertBothSides(GenericProgram("var b = new Box<long>(); return (int)b.Echo(2);"), 2);

    [Test]
    public async Task ClosedGenericArgument_IntToFloat_Converts() =>
        await AssertBothSides(GenericProgram("var b = new Box<float>(); return (int)b.Echo(2);"), 2);


    [Test]
    public async Task DeclaredReturn_Unconvertible_FailsClosedWithPosition() {
        var method = new MethodDefinitionNode(
            "M", TypeReference.To<bool>(), Body: new Return(new Constant("text")));
        var type = new TypeDefinitionNode(
            "C", "Sample",
            Constructors: [new ConstructorDefinitionNode([], new Block([]))],
            Methods: [method]);
        var context = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        new TypeDefinitionNodeAnalyzer().Analyze(context, type);
        var root = new Invoke(new Member(new New(new NamedTypeReference("C", "Sample")), "M"));
        var thrown = Assert.Throws<VmCompileRejectedException>(
            () => CSharpInterpreter.Compile(root, context.Declarations()));
        await Assert.That(thrown.At).IsNotNull();
    }

    // Cond/default and async return regressions from #1284 review.
    private const string AsyncTypes = """
        public class AsyncHost
        {
            public AsyncHost() { }
            public async System.Threading.Tasks.Task<double> AD(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; }
            public async System.Threading.Tasks.Task<int?> AI(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; }
            public async System.Threading.Tasks.Task<long> AL(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; }
            public async System.Threading.Tasks.ValueTask<double> VD(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; }
        }
        """;

    private static string AsyncProgram(string body) =>
        AsyncTypes + "\npublic class Ops\n{\n    public Ops() { }\n    public static int Run()\n    {\n" + body + "\n    }\n}\n";

    [Test]
    public async Task Async_IntToTaskDouble_ConvertsOnce() =>
        await AssertBothSides(AsyncProgram("var h = new AsyncHost(); return (int)(h.AD(5).Result * 2);"), 10);

    [Test]
    public async Task Async_IntToTaskNullableInt_ConvertsOnce() =>
        await AssertBothSides(AsyncProgram("var h = new AsyncHost(); return h.AI(5).Result ?? -1;"), 5);

    [Test]
    public async Task Async_IntToTaskLong_ConvertsOnce() =>
        await AssertBothSides(AsyncProgram("var h = new AsyncHost(); return (int)h.AL(5).Result;"), 5);

    [Test]
    public async Task Async_IntToValueTaskDouble_ConvertsOnce() =>
        await AssertBothSides(AsyncProgram("var h = new AsyncHost(); return (int)(h.VD(5).Result * 2);"), 10);

    [Test]
    public async Task Default_ConditionalTrueArm_ResolvesFromOtherArm() =>
        await AssertBothSides(DefaultProgram("bool b = true; int x = b ? 5 : default; return x;"), 5);

    [Test]
    public async Task Default_ConditionalFalseArmLong_ResolvesFromOtherArm() =>
        await AssertBothSides(DefaultProgram("bool b = true; long x = b ? default : 3; return (int)x;"), 0);

    [Test]
    public async Task Default_ExpressionBodiedConditional_ResolvesFromOtherArm() =>
        await AssertBothSides(DefaultProgram("var p = new P(); return p.Choose(true);"), 5);

    [Test]
    public async Task Default_EqualityToInt_IsZero() =>
        await AssertBothSides(DefaultProgram("int x = 5; return x == default ? 1 : 0;"), 0);

    [Test]
    public async Task Default_InequalityToString_IsTrue() =>
        await AssertBothSides(DefaultProgram("string s = \"a\"; return s != default ? 1 : 0;"), 1);

    [Test]
    public async Task Default_IfEqualityToInt_IsTrue() =>
        await AssertBothSides(DefaultProgram("int x = 0; if (x == default) { return 1; } return 0;"), 1);

    [Test]
    public async Task Default_CoalesceWithNullableLeft_IsAbsentDefault() =>
        await AssertBothSides(DefaultProgram("int? n = null; int x = n ?? default; return x;"), 0);

    [Test]
    public async Task Default_LambdaEqualityToInt_IsTrue() =>
        await AssertBothSides(DefaultProgram("var f = (int a) => a == default ? 1 : 0; return f(0);"), 1);

    [Test]
    public async Task Default_NullableEqualsDefault_IsTrue() =>
        await AssertBothSides(DefaultProgram("int? n = null; return n == default ? 1 : 0;"), 1);

    private const string ErasedReturnTypes = """
        public class Box<T>
        {
            public Box() { }
            public int Get(object o) { return o; }
        }
        """;

    [Test]
    public async Task ErasedGenericOwner_ObjectReturnToInt_IsRefused() {
        var source = ErasedReturnTypes + "\npublic class Ops\n{\n    public Ops() { }\n    public static int Run()\n    {\n        return new Box<object>().Get(5);\n    }\n}\n";
        var unit = CSharpScript.ReadUnit(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        await Assert.That(errors).IsEmpty();
        var run = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Run");
        var thrown = Assert.Throws<VmCompileRejectedException>(
            () => CSharpInterpreter.Compile(run.Body!, analysis, CompilationMode.Normal));
        await Assert.That(thrown.At).IsNotNull();
    }

    private const string ComputedGetterTypes = """
        public class GetterP
        {
            public int x = 3;
            public GetterP() { }
            public long P => this.x;
        }
        """;

    [Test]
    public async Task ComputedGetter_IntFieldToDeclaredLong_Converts() {
        var source = ComputedGetterTypes + "\npublic class Ops\n{\n    public Ops() { }\n    public static int Run()\n    {\n        var p = new GetterP();\n        return (int)p.P;\n    }\n}\n";
        await AssertBothSides(source, 3);
    }

    private static string Run(string types, string body) =>
        types + "\n" + Program.Replace("BODY", body);

    [Test]
    public async Task Default_NullableTargetConditionalWithTypedArm_UsesNaturalType() =>
        await AssertBothSides(Run("", "bool b = false; int? n = b ? 5 : default; return n.HasValue ? 1 : 0;"), 1);

    [Test]
    public async Task Default_NullableTargetConditionalWithTypedFalseArm_UsesNaturalType() =>
        await AssertBothSides(Run("", "bool b = false; int? n = b ? default : 5; return n.HasValue ? 1 : 0;"), 1);

    [Test]
    public async Task Default_ObjectTargetConditionalWithTypedArm_BoxesZero() =>
        await AssertBothSides(Run("", "bool b = false; object o = b ? 5 : default; return o == null ? 1 : 0;"), 0);

    [Test]
    public async Task Default_NullableTargetConditionalArgument_UsesNaturalType() =>
        await AssertBothSides(DefaultProgram("bool b = false; var p = new P(); return p.HasValue(b ? 5 : default);"), 1);

    [Test]
    public async Task Default_ObjectTargetConditionalArgument_BoxesZero() =>
        await AssertBothSides(DefaultProgram("bool b = false; var p = new P(); return p.IsNull(b ? 5 : default);"), 0);

    [Test]
    public async Task Default_NullableTargetConditionalCast_UsesNaturalType() =>
        await AssertBothSides(Run("", "bool b = false; int? n = (int?)(b ? 5 : default); return n.HasValue ? 1 : 0;"), 1);

    [Test]
    public async Task Default_ObjectTargetConditionalCast_BoxesZero() =>
        await AssertBothSides(Run("", "bool b = false; object o = (object)(b ? 5 : default); return o == null ? 1 : 0;"), 0);

    private const string Nav = """
        public class Li
        {
            public int Q;
            public Li() { }
        }
        public class Ord
        {
            public List<Li> _lines;
            public Ord() { this._lines = new List<Li>(); }
            public IReadOnlyList<Li> Lines => new List<Li>(this._lines);
            public IReadOnlyList<Li> Raw => this._lines;
            public IList<Li> RawI => this._lines;
            public void Add(int q) { var x = new Li(); x.Q = q; this._lines.Add(x); }
        }
        """;

    [Test]
    public async Task Getter_CopyNavigationShape_RunsOnVm() =>
        await AssertBothSides(Run(Nav, "var o = new Ord(); o.Add(3); o.Add(4); return o.Lines.Count;"), 2);

    [Test]
    public async Task Getter_FieldToInterfaceProperty_RunsOnVm() =>
        await AssertBothSides(Run(Nav, "var o = new Ord(); o.Add(3); o.Add(4); return o.Raw.Count;"), 2);

    [Test]
    public async Task Getter_FieldToListInterfaceProperty_RunsOnVm() =>
        await AssertBothSides(Run(Nav, "var o = new Ord(); o.Add(3); o.Add(4); return o.RawI.Count;"), 2);

    [Test]
    public async Task LambdaBody_ReturnDefault_TypesFromItsOwnDelegateReturn() =>
        await AssertBothSides(With("""
            System.Func<long> f = () => { return default; };
            System.Func<string> s = () => { return default; };
            System.Func<double> d = () => default;
            return (int)f() + (s() == null ? 10 : 0) + (int)d();
            """), 10);
}
