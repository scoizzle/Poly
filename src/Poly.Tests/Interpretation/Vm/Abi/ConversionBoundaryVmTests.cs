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
        public class Ops { public Ops() { } public static int Run() { BODY } }
        """;
    private const string Types = """
        public interface IGet { double Get(); }
        public class Getter : IGet { public Getter() { } public double Get() { return 5; } }
        public class P {
            public double D; public float F; public double PD { get; set; } public double Prop => 5;
            public P() { } public P(double d) { this.D = d; }
            public double GetLit() { return 5; } public float GetFloat() { return 5; } public decimal GetDecimal() { return 5; } public int ReadD() { return (int)(this.D * 2); } public int UseDefault() { int? q = default; return q ?? -1; } public int TakeNullable(int? v) { return v ?? -9; }
            public int Choose(bool b) => b ? 5 : default; public int HasValue(int? v) { return v.HasValue ? 1 : 0; } public int IsNull(object? o) { return o == null ? 1 : 0; }
        }
        public class Box<T> { public Box() { } public T Echo(T v) => v; }
        public class Ob<T> { public Ob() { } public object Obj(T v) { return v; } public object Arrow(T v) => v; }
        public class Om<T> { public T Value; public Om() { } public object Obj() { return this.Value; } }
        public class Bx<T> { public Bx() { } public T Def() { return default; } public T DefOf() => default(T); }
        public class Pg<T> { public Pg() { } public T P => default; }
        public class Lr<T> { public Lr() { } public List<T> L() { return default; } public T[] A() { return default; } public T? N() { return default; } }
        public class NgP { public NgP() { } public string S => default; public int I => default; public object O() { return default; } }
        public class Sweep {
            public Sweep() { }
            public int IF = default; public string SR = default;
            public int PI { get; set; } = default; public string PR { get; set; } = default;
            public int GI { get => default; }
            public int Arrow() => default; public string SArrow() => default; public int Block() { return default; }
            public int CondBoth(bool b) => b ? default : default; public int CondTyped(bool b) => b ? default : 5;
            public string CondRef(bool b) => b ? "x" : default; public int Coal(int? x) => x ?? default;
            public void OutParam(out int x) { x = default; } public int UseOut() { this.OutParam(out int x); return x; }
            public int Take(int x) => x; public int UseArg() => this.Take(default);
            public int TakeRef(string s) => s == null ? 1 : 0; public int UseRefArg() => this.TakeRef(default);
        }
        public class SwB { public int V; public SwB(int v) { this.V = v; } }
        public class SwC { public int V; public SwC(int v) { this.V = v; } }
        public record Rw(int X);
        public class SwD : SwB { public SwD() : base(default) { } }
        public class SwG<T> {
            public SwG() { }
            public static T SF = default; public static int SI = default;
            public T TF = default; public List<T> TL = default; public T TP { get; set; } = default; public List<T> LP { get; set; } = default;
            public T Arrow => default; public T Block() { return default; } public T Cond(bool b) => b ? default : default;
            public T Local() { T x = default; return x; } public T Arg() => this.TakeT(default); public T TakeT(T x) => x;
            public T? Opt() => default; public List<T> L() { return default; } public Dictionary<string, T> D() { return default; }
            public void Out(out T x) { x = default; }
        }
        public class AsyncHost {
            public AsyncHost() { }
            public async System.Threading.Tasks.Task<double> AD(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; } public async System.Threading.Tasks.Task<int?> AI(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; }
            public async System.Threading.Tasks.Task<long> AL(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; } public async System.Threading.Tasks.ValueTask<double> VD(int x) { await System.Threading.Tasks.Task.CompletedTask; return x; }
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
    [Arguments("System.Func<long> f = () => { return default; }; System.Func<string> s = () => { return default; }; System.Func<double> d = () => default; return (int)f() + (s() == null ? 10 : 0) + (int)d();", 10L)]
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
    // #1224: target-typed default resolves from the expected type at each consumer site.
    [Arguments("int? q = default; return q ?? -1;", -1L)]
    [Arguments("double? q = default; return q.HasValue ? 1 : 0;", 0L)]
    [Arguments("decimal d = default; return (int)(d + 1m);", 1L)]
    [Arguments("var p = new P(); return p.UseDefault();", -1L)]
    [Arguments("var p = new P(); return p.TakeNullable(default);", -9L)]
    // #1225: closed generic method arguments convert to the substituted parameter type.
    [Arguments("var b = new Box<double>(); return (int)(b.Echo(2) * 2);", 4L)]
    [Arguments("var b = new Box<long>(); return (int)b.Echo(2);", 2L)]
    [Arguments("var b = new Box<float>(); return (int)b.Echo(2);", 2L)]
    // #1284 review: async returns, conditionals/equality/coalesce default, and natural arm types.
    [Arguments("var h = new AsyncHost(); return (int)(h.AD(5).Result * 2);", 10L)]
    [Arguments("var h = new AsyncHost(); return h.AI(5).Result ?? -1;", 5L)]
    [Arguments("var h = new AsyncHost(); return (int)h.AL(5).Result;", 5L)]
    [Arguments("var h = new AsyncHost(); return (int)(h.VD(5).Result * 2);", 10L)]
    [Arguments("bool b = true; int x = b ? 5 : default; return x;", 5L)]
    [Arguments("bool b = true; long x = b ? default : 3; return (int)x;", 0L)]
    [Arguments("var p = new P(); return p.Choose(true);", 5L)]
    [Arguments("int x = 5; return x == default ? 1 : 0;", 0L)]
    [Arguments("string s = \"a\"; return s != default ? 1 : 0;", 1L)]
    [Arguments("int x = 0; if (x == default) { return 1; } return 0;", 1L)]
    [Arguments("int? n = null; int x = n ?? default; return x;", 0L)]
    [Arguments("var f = (int a) => a == default ? 1 : 0; return f(0);", 1L)]
    [Arguments("int? n = null; return n == default ? 1 : 0;", 1L)]
    [Arguments("bool b = false; int? n = b ? 5 : default; return n.HasValue ? 1 : 0;", 1L)]
    [Arguments("bool b = false; int? n = b ? default : 5; return n.HasValue ? 1 : 0;", 1L)]
    [Arguments("bool b = false; object o = b ? 5 : default; return o == null ? 1 : 0;", 0L)]
    [Arguments("bool b = false; var p = new P(); return p.HasValue(b ? 5 : default);", 1L)]
    [Arguments("bool b = false; var p = new P(); return p.IsNull(b ? 5 : default);", 0L)]
    [Arguments("bool b = false; int? n = (int?)(b ? 5 : default); return n.HasValue ? 1 : 0;", 1L)]
    [Arguments("bool b = false; object o = (object)(b ? 5 : default); return o == null ? 1 : 0;", 0L)]
    // Generic owner returns: erased T parameters read as object; T return defaults resolve from the closed type.
    [Arguments("return (int)new Ob<int>().Obj(5);", 5L)]
    [Arguments("return new Ob<int>().Obj(5) == null ? 0 : 1;", 1L)]
    [Arguments("return new Ob<int>().Arrow(5) == null ? 0 : 1;", 1L)]
    [Arguments("return (string)new Ob<string>().Obj(\"s\") == \"s\" ? 1 : 0;", 1L)]
    [Arguments("var o = new Om<int>(); o.Value = 5; return (int)o.Obj();", 5L)]
    [Arguments("return new Bx<string>().Def() == null ? 1 : 0;", 1L)]
    [Arguments("return new Bx<int?>().Def() ?? -1;", -1L)]
    [Arguments("return new Pg<string>().P == null ? 1 : 0;", 1L)]
    [Arguments("return new Pg<int?>().P ?? -1;", -1L)]
    [Arguments("return new Lr<int>().L() == null ? 1 : 0;", 1L)]
    [Arguments("return new Lr<int>().A() == null ? 1 : 0;", 1L)]
    [Arguments("return new Lr<string>().N() == null ? 1 : 0;", 1L)]
    [Arguments("return new NgP().S == null ? 1 : 0;", 1L)]
    [Arguments("return new NgP().I;", 0L)]
    [Arguments("return new NgP().O() == null ? 1 : 0;", 1L)]
    // Sweep: every contextual default site (initializers, expression bodies, arguments, conditionals, equality, coalesce, out, array elements).
    [Arguments("return SwG<int>.SF;", 0L)]
    [Arguments("return SwG<string>.SF == null ? 1 : 0;", 1L)]
    [Arguments("return SwG<int>.SI;", 0L)]
    [Arguments("var s = new Sweep(); return s.IF;", 0L)]
    [Arguments("var s = new Sweep(); return s.SR == null ? 1 : 0;", 1L)]
    [Arguments("var s = new Sweep(); return s.PI;", 0L)]
    [Arguments("var s = new Sweep(); return s.PR == null ? 1 : 0;", 1L)]
    [Arguments("return new Sweep().GI;", 0L)]
    [Arguments("return new Sweep().Arrow();", 0L)]
    [Arguments("return new Sweep().SArrow() == null ? 1 : 0;", 1L)]
    [Arguments("return new Sweep().Block();", 0L)]
    [Arguments("return new Sweep().CondBoth(true);", 0L)]
    [Arguments("return new Sweep().CondTyped(true);", 0L)]
    [Arguments("return new Sweep().CondRef(false) == null ? 1 : 0;", 1L)]
    [Arguments("return new Sweep().Coal(null);", 0L)]
    [Arguments("return new Sweep().UseOut();", 0L)]
    [Arguments("return new Sweep().UseArg();", 0L)]
    [Arguments("return new Sweep().UseRefArg();", 1L)]
    [Arguments("return new SwD().V;", 0L)]
    [Arguments("return new SwC(default).V;", 0L)]
    [Arguments("var r = new Rw(1); var w = r with { X = default }; return w.X;", 0L)]
    [Arguments("return new SwG<string>().TF == null ? 1 : 0;", 1L)]
    [Arguments("return new SwG<int>().TF;", 0L)]
    [Arguments("return new SwG<int>().TL == null ? 1 : 0;", 1L)]
    [Arguments("return new SwG<int>().TP;", 0L)]
    [Arguments("return new SwG<int>().LP == null ? 1 : 0;", 1L)]
    [Arguments("return new SwG<string>().Arrow == null ? 1 : 0;", 1L)]
    [Arguments("return new SwG<int?>().Block() ?? -1;", -1L)]
    [Arguments("return new SwG<int?>().Cond(true) ?? -1;", -1L)]
    [Arguments("return new SwG<string>().Local() == null ? 1 : 0;", 1L)]
    [Arguments("return new SwG<string>().Opt() == null ? 1 : 0;", 1L)]
    [Arguments("return new SwG<int?>().Opt() == null ? 1 : 0;", 1L)]
    [Arguments("return new SwG<string>().Arg() == null ? 1 : 0;", 1L)]
    [Arguments("string x; new SwG<string>().Out(out string x); return x == null ? 1 : 0;", 1L)]
    [Arguments("return new SwG<int>().L() == null ? 1 : 0;", 1L)]
    [Arguments("return new SwG<int>().D() == null ? 1 : 0;", 1L)]
    [Arguments("return new SwG<int?>().TF == null ? 1 : 0;", 1L)]
    [Arguments("return new SwG<int?>().TP == null ? 1 : 0;", 1L)]
    [Arguments("var a = new int[2]; a[0] = default; return a[0];", 0L)]
    [Arguments("var a = new string[2]; a[0] = default; return a[0] == null ? 1 : 0;", 1L)]
    [Arguments("var a = new int[2]; a[0] = 5; return a[default];", 5L)]
    [Arguments("var l = new List<int>(); l.Add(5); return l[default];", 5L)]
    [Arguments("return default == 0 ? 1 : 0;", 1L)]
    [Arguments("return default != 5 ? 1 : 0;", 1L)]
    [Arguments("System.Func<int, int> f = (int b) => b > 0 ? default : 5; return f(1);", 0L)]
    [Arguments("System.Func<int, int> f = (int x) => x; return f(default);", 0L)]
    [Arguments("System.Func<int?, int> f = (int? x) => x ?? default; return f(null);", 0L)]
    // Getters and their field/list backing shapes.
    [Arguments("var p = new GetterP(); return (int)p.P;", 3L)]
    [Arguments("var o = new Ord(); o.Add(3); o.Add(4); return o.Lines.Count;", 2L)]
    [Arguments("var o = new Ord(); o.Add(3); o.Add(4); return o.Raw.Count;", 2L)]
    [Arguments("var o = new Ord(); o.Add(3); o.Add(4); return o.RawI.Count;", 2L)]
    public async Task ConversionBoundary_MatchesCSharp(string body, long expected) =>
        await AssertBothSides(Typed(body), expected);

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

    [Test]
    [Arguments("var f = () => { return default; }; return 0;")]
    public async Task VoidLambdaReturnDefault_FailsClosedWithPosition(string body) {
        var unit = CSharpScript.ReadUnit(Typed(body));
        var analysis = CSharpInterpreter.Analyze(unit);
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();
        var run = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Run");
        var thrown = Assert.Throws<VmCompileRejectedException>(
            () => CSharpInterpreter.Compile(run.Body!, analysis, CompilationMode.Normal));
        await Assert.That(thrown.At).IsNotNull();
    }
}
