using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation.Vm.Abi;

/// <summary>
/// Boundary conversion regressions (#1220, #1221, #1222, #1225): every call,
/// return, member write and closed generic argument converts through
/// the one conversion rule table and agrees with the C# compiled by Roslyn.</summary>
public class ConversionBoundaryVmTests {
    private const string Program = """
        public class Ops { public Ops() { } public static int Run() { BODY } }
        """;
    private const string Types = """
        public interface IGet { double Get(); }
        public class Getter : IGet { public Getter() { } public double Get() { return 5; } }
        public class P {
            public double D; public float F; public double PD { get; set; } public double Prop => 5;
            public P() { } public P(double d) { this.D = d; }
            public double GetLit() { return 5; } public float GetFloat() { return 5; } public decimal GetDecimal() { return 5; } public int ReadD() { return (int)(this.D * 2); }
        }
        public class Box<T> { public Box() { } public T Echo(T v) => v; }
        public class Ob<T> { public Ob() { } public object Obj(T v) { return v; } public object Arrow(T v) => v; }
        public class Om<T> { public T Value; public Om() { } public object Obj() { return this.Value; } }
        public class D {
            public string S; public int I; public string PS { get; set; }
            public D() { }
            public string RetBang() { return default!; }
            public string ExprBang() => default!;
            public string GetBang => default!;
            public int? CondNull(bool b) { return b ? null : 5; }
            public int? Nested1(bool b, bool c) { return b ? null : c ? null : 7; }
            public int? Nested2(bool b, bool c) { return b ? (c ? null : 7) : 8; }
            public long? LongNull(bool b) { return b ? null : 5; }
            public System.IComparable Cmp(bool b) => b ? null : 5;
            public System.ValueType Vt(bool b) { return b ? null : 5; }
            public System.IComparable CmpGet => this.I == 0 ? null : 5;
            public int? Bang(bool b) { return (b ? null : 5)!; }
            public object Obj(bool b) => b ? null : 5;
            public int? ConstNull() { return false ? 5 : null; }
            public int? ConstNullGet => true ? null : 5;
            public long? ConstLongGet => true ? null : 5;
            public int? ConstInt() => true ? null : 5;
            public object ConstObj() => false ? 5 : null;
            public int? NI; public int? PNI { get; set; } public System.DayOfWeek? NE; public object ObjField;
            public int TakeN(int? x) => x ?? -1;
            public object RetObj(bool b) => b ? 5 : null;
            public System.IComparable RetCmp(bool b) { return b ? 5 : null; }
            public object RetDay(bool b) => b ? System.DayOfWeek.Monday : null;
        }
        public class AsyncHost {
            public AsyncHost() { }
            public async System.Threading.Tasks.Task<double> AD(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; } public async System.Threading.Tasks.Task<int?> AI(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; }
            public async System.Threading.Tasks.Task<long> AL(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; } public async System.Threading.Tasks.ValueTask<double> VD(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; }
            public async System.Threading.Tasks.Task<int?> CondNull(bool b) { await System.Threading.Tasks.Task.CompletedTask; return b ? null : 5; }
            public async System.Threading.Tasks.Task<int?> ArrowNull(bool b) => b ? null : 5;
            public async System.Threading.Tasks.Task<System.DayOfWeek?> DayNull(bool b) { await System.Threading.Tasks.Task.CompletedTask; return b ? null : System.DayOfWeek.Monday; }
        }
        public class GetterP { public int x = 3; public GetterP() { } public long P => this.x; }
        public class Li { public int Q; public Li() { } }
        public class Ord {
            public List<Li> _lines; public Ord() { this._lines = new List<Li>(); } public IReadOnlyList<Li> Lines => new List<Li>(this._lines);
            public IReadOnlyList<Li> Raw => this._lines; public IList<Li> RawI => this._lines;
            public void Add(int q) { var x = new Li(); x.Q = q; this._lines.Add(x); }
        }
        """;
    private const string ErasedBox = """
        public class ErasedBox<T> { public ErasedBox() { } public int Get(object o) { return o; } }
        """;
    private const string LeakTypes = """
        public class L {
            public L() { }
            public int? LeakLocal(bool b) { int y = (b ? null : 5) ?? 0; return y; }
            public int? LeakReturn(bool b) { return (b ? null : 5) ?? 9; }
            public int? LeakVar(bool b) { var x = b ? null : 5; return x ?? 0; }
        }
        """;
    private static string With(string body) => Program.Replace("BODY", body);
    private static string Typed(string body) => Types + "\n" + With(body);
    private static object? RunVm(string source) {
        var unit = CSharpScript.ReadUnit(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length > 0) throw new InvalidOperationException(string.Join("; ", errors.Select(d => d.Message)));
        var run = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Run");
        using var execution = CSharpInterpreter.Execute(CSharpInterpreter.Compile(run.Body!, analysis, CompilationMode.Normal));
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

    [Test]
    // #1220: lambda call boundaries convert arguments. One inline-callee row stays on the inline path;
    // the other shapes store the lambda in a typed delegate first.
    [Arguments("return ((double p) => (int)(p * 2))(5);", 10L)]
    [Arguments("System.Func<float, int> f = (float p) => (int)(p * 2); return f(5);", 10L)]
    [Arguments("System.Func<decimal, int> f = (decimal p) => (int)(p * 2); return f(5);", 10L)]
    [Arguments("return ((int? p) => p ?? -9)(5);", 5L)]
    [Arguments("return ((object o) => o == null ? 1 : 0)(5);", 0L)]
    [Arguments("System.Func<int?, int> f = (int? p) => (int)(p ?? -9); return f(5);", 5L)]
    [Arguments("System.Func<object, int> f = (object o) => o == null ? 1 : 0; return f(5);", 0L)]
    [Arguments("var f = (int? p) => p ?? -9; return f(5);", 5L)]
    // #1221: declared returns convert from the expression type to the declared type.
    [Arguments("var p = new P(); return (int)(p.GetLit() * 2);", 10L)]
    [Arguments("var p = new P(); return (int)(p.GetFloat() * 2);", 10L)]
    [Arguments("var p = new P(); return (int)(p.GetDecimal() * 2);", 10L)]
    [Arguments("var p = new P(); return (int)(p.Prop * 2);", 10L)]
    [Arguments("IGet g = new Getter(); return (int)(g.Get() * 2);", 10L)]
    // #1222: member writes decode the assigned word by the source's analysis type.
    [Arguments("var p = new P(); p.D = 2.5; return (int)(p.D * 2);", 5L)]
    [Arguments("var p = new P(); p.F = 2.5f; return (int)(p.F * 2);", 5L)]
    [Arguments("var p = new P(1.5); return p.ReadD();", 3L)]
    [Arguments("var p = new P(); p.PD = 2.5; return (int)(p.PD * 2);", 5L)]
    // #1225: closed generic method arguments convert to the substituted parameter type.
    [Arguments("var b = new Box<double>(); return (int)(b.Echo(2) * 2);", 4L)]
    [Arguments("var b = new Box<long>(); return (int)b.Echo(2);", 2L)]
    [Arguments("var b = new Box<float>(); return (int)b.Echo(2);", 2L)]
    // #1284 review: async returns and erased generic owner returns.
    [Arguments("var h = new AsyncHost(); return (int)(h.AD(5).Result * 2);", 10L)]
    [Arguments("var h = new AsyncHost(); return h.AI(5).Result ?? -1;", 5L)]
    [Arguments("var h = new AsyncHost(); return (int)h.AL(5).Result;", 5L)]
    [Arguments("var h = new AsyncHost(); return (int)(h.VD(5).Result * 2);", 10L)]
    [Arguments("return (int)new Ob<int>().Obj(5);", 5L)]
    [Arguments("return new Ob<int>().Obj(5) == null ? 0 : 1;", 1L)]
    [Arguments("return new Ob<int>().Arrow(5) == null ? 0 : 1;", 1L)]
    [Arguments("return (string)new Ob<string>().Obj(\"s\") == \"s\" ? 1 : 0;", 1L)]
    [Arguments("var o = new Om<int>(); o.Value = 5; return (int)o.Obj();", 5L)]
    // #1284 review: untyped default remains master's raw word at returns and member writes,
    // and a null conditional arm against a value-type arm takes the target type's nullable lift.
    [Arguments("return default!;", 0L)]
    [Arguments("return (default)!;", 0L)]
    [Arguments("return new D().RetBang() == null ? 1 : 0;", 1L)]
    [Arguments("return new D().ExprBang() == null ? 1 : 0;", 1L)]
    [Arguments("return new D().GetBang == null ? 1 : 0;", 1L)]
    [Arguments("var d = new D(); d.S = \"x\"; d.S = default!; return d.S == null ? 1 : 0;", 1L)]
    [Arguments("var d = new D(); d.I = 4; d.I = default!; return d.I;", 0L)]
    [Arguments("var d = new D(); d.PS = \"x\"; d.PS = default!; return d.PS == null ? 1 : 0;", 1L)]
    [Arguments("return new D().CondNull(false) ?? -1;", 5L)]
    [Arguments("return new D().CondNull(true) ?? -1;", -1L)]
    [Arguments("bool b = false; int? n = b ? null : 5; return n ?? -1;", 5L)]
    [Arguments("var h = new AsyncHost(); return h.CondNull(true).Result ?? -1;", -1L)]
    [Arguments("var h = new AsyncHost(); return h.CondNull(false).Result ?? -1;", 5L)]
    [Arguments("var h = new AsyncHost(); return h.ArrowNull(true).Result ?? -1;", -1L)]
    [Arguments("var h = new AsyncHost(); return h.ArrowNull(false).Result ?? -1;", 5L)]
    [Arguments("var h = new AsyncHost(); return h.DayNull(true).Result == null ? -1 : 0;", -1L)]
    [Arguments("var h = new AsyncHost(); return h.DayNull(false).Result == System.DayOfWeek.Monday ? 1 : 0;", 1L)]
    [Arguments("return new D().Nested1(true, false) ?? -1;", -1L)]
    [Arguments("return new D().Nested1(false, true) ?? -1;", -1L)]
    [Arguments("return new D().Nested1(false, false) ?? -1;", 7L)]
    [Arguments("return new D().Nested2(true, true) ?? -1;", -1L)]
    [Arguments("return new D().Nested2(true, false) ?? -1;", 7L)]
    [Arguments("return new D().Nested2(false, true) ?? -1;", 8L)]
    [Arguments("return (int)(new D().LongNull(true) ?? -1);", -1L)]
    [Arguments("return (int)(new D().LongNull(false) ?? -1);", 5L)]
    [Arguments("return new D().Cmp(true) == null ? 1 : 0;", 1L)]
    [Arguments("return new D().Cmp(false).CompareTo(5);", 0L)]
    [Arguments("return (int)new D().Vt(false);", 5L)]
    [Arguments("return new D().Vt(true) == null ? 1 : 0;", 1L)]
    [Arguments("return new D().CmpGet == null ? 1 : 0;", 1L)]
    [Arguments("var h = new D(); h.I = 1; return h.CmpGet.CompareTo(5);", 0L)]
    [Arguments("return new D().Bang(false) ?? -1;", 5L)]
    [Arguments("return new D().Bang(true) ?? -1;", -1L)]
    [Arguments("return new D().Obj(true) == null ? 1 : 0;", 1L)]
    [Arguments("return new D().Obj(false) == null ? 0 : 1;", 1L)]
    [Arguments("return new D().ConstNull() ?? -1;", -1L)]
    [Arguments("return new D().ConstNullGet ?? -1;", -1L)]
    [Arguments("return (int)(new D().ConstLongGet ?? -1);", -1L)]
    [Arguments("return new D().ConstInt() ?? -1;", -1L)]
    [Arguments("object o = false ? 5 : null; return o == null ? -1 : (int)o;", -1L)]
    [Arguments("var o = new D().ConstObj(); return o == null ? -1 : (int)o;", -1L)]
    [Arguments("int? n = true ? null : (int?)5; return n == null ? -1 : (int)n;", -1L)]
    [Arguments("return new D().TakeN(true ? null : 5);", -1L)]
    [Arguments("var b = new Box<int?>(); return b.Echo(true ? null : 5) ?? -1;", -1L)]
    [Arguments("var h = new D(); h.ObjField = 3; h.ObjField = true ? null : 5; return h.ObjField == null ? 1 : 0;", 1L)]
    [Arguments("var o = new D().RetObj(false); return o == null ? -1 : (int)o;", -1L)]
    [Arguments("return (int)new D().RetObj(true);", 5L)]
    [Arguments("return new D().RetCmp(false) == null ? -1 : 0;", -1L)]
    [Arguments("var o = new D().RetDay(false); return o == null ? -1 : 1;", -1L)]
    // Getters and their field/list backing shapes.
    [Arguments("var p = new GetterP(); return (int)p.P;", 3L)]
    [Arguments("var o = new Ord(); o.Add(3); o.Add(4); return o.Lines.Count;", 2L)]
    [Arguments("var o = new Ord(); o.Add(3); o.Add(4); return o.Raw.Count;", 2L)]
    [Arguments("var o = new Ord(); o.Add(3); o.Add(4); return o.RawI.Count;", 2L)]
    public async Task ConversionBoundary_MatchesCSharp(string body, long expected) =>
        await AssertBothSides(Typed(body), expected);

    [Test]
    [Arguments("int? n = false ? 5 : null; return n == null ? -1 : (int)n;")]
    [Arguments("int? n = true ? null : 5; return n == null ? -1 : (int)n;")]
    [Arguments("long? n = true ? null : 5; return (int)(n ?? -1);")]
    public async Task ConstantCondition_NullableLocal_DoesNotThrow(string body) =>
        await Assert.That(RunVm(Typed(body))).IsNotNull();

    [Test]
    [Arguments("var h = new D(); h.NI = 3; h.NI = true ? null : 5; return h.NI ?? -1;")]
    [Arguments("var h = new D(); h.PNI = 3; h.PNI = true ? null : 5; return h.PNI ?? -1;")]
    [Arguments("var h = new D(); h.NE = System.DayOfWeek.Monday; h.NE = true ? null : System.DayOfWeek.Friday; return h.NE == null ? 1 : 0;")]
    [Arguments("var h = new D(); h.ObjField = 3; h.ObjField = true ? null : 5; return h.ObjField == null ? 1 : 0;")]
    public async Task ConstantNullArm_OutsideReturnSlot_DoesNotThrow(string body) =>
        await Assert.That(RunVm(Typed(body))).IsNotNull();

    [Test]
    [Arguments("return new L().LeakLocal(true) ?? -1;")]
    [Arguments("return new L().LeakReturn(true) ?? -1;")]
    [Arguments("return new L().LeakVar(true) ?? -1;")]
    public async Task NullArmConditional_OutsideReturnSlot_FailsClosed(string body) {
        var unit = CSharpScript.ReadUnit(LeakTypes + "\n" + With(body));
        var analysis = CSharpInterpreter.Analyze(unit);
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();
        var run = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Run");
        var thrown = Assert.Throws<VmCompileRejectedException>(
            () => CSharpInterpreter.Compile(run.Body!, analysis, CompilationMode.Normal));
        await Assert.That(thrown.At).IsNotNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailClosed_WithPosition(bool erasedGenericOwner) {
        VmCompileRejectedException thrown;
        if (!erasedGenericOwner) {
            var method = new MethodDefinitionNode("M", TypeReference.To<bool>(), Body: new Return(new Constant("text")));
            var type = new TypeDefinitionNode("C", "Sample",
                Constructors: [new ConstructorDefinitionNode([], new Block([]))], Methods: [method]);
            var context = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
            new TypeDefinitionNodeAnalyzer().Analyze(context, type);
            var root = new Invoke(new Member(new New(new NamedTypeReference("C", "Sample")), "M"));
            thrown = Assert.Throws<VmCompileRejectedException>(() => CSharpInterpreter.Compile(root, context.Declarations()));
        }
        else {
            var unit = CSharpScript.ReadUnit(Types + "\n" + ErasedBox + "\n" + With("return new ErasedBox<object>().Get(5);"));
            var analysis = CSharpInterpreter.Analyze(unit);
            await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();
            var run = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Run");
            thrown = Assert.Throws<VmCompileRejectedException>(
                () => CSharpInterpreter.Compile(run.Body!, analysis, CompilationMode.Normal));
        }
        await Assert.That(thrown.At).IsNotNull();
    }
}
