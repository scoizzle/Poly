using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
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
    private const string WideProgram = """
        public class Ops { public Ops() { } public static long Run() { BODY } }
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
        public class Sw {
            public sbyte SB; public byte B; public short S; public ushort US; public uint U; public ulong UL;
            public sbyte? SBN; public byte? BN; public short? SN; public ushort? USN; public uint? UN; public ulong? ULN;
            public System.DayOfWeek E; public System.DayOfWeek? NE; public float Fl; public double Dbl;
            public Sw() { }
            public sbyte RSb() => 5; public byte RB() => 7; public short RS() => 5; public ushort RUs() => 5;
            public uint RU() => 5; public ulong RUl() => 5; public sbyte? RSbN() => 5; public byte? RBN() => 7;
            public short? RSN() => 5; public ushort? RUsN() => 5; public uint? RUN() => 5; public ulong? RUlN() => 5;
            public byte Fold() => 2 + 3;
            public System.DayOfWeek E0() => 0; public System.DayOfWeek? EN0() => 0;
            public ushort CU() => 'a'; public int CI() => 'a'; public long CL() => 'a'; public float CF() => 'a'; public double CD() => 'a';
            public ushort? CUN() => 'a'; public int? CIN() => 'a'; public long? CLN() => 'a'; public float? CFN() => 'a'; public double? CDN() => 'a';
            public ulong L2U() => 5L;
            public double DInt() => 5; public float FInt() => 5; public double DFloat() => 1.5f; public float? FN() => 1.5f; public double? DN() => 1.5f;
            public int TakeS(short s) => s; public int TakeUS(ushort s) => s; public int TakeU(uint s) => (int)s;
            public int TakeM(System.DayOfWeek m) => (int)m; public int TakeMN(System.DayOfWeek? m) => m.HasValue ? (int)m.Value : -1;
            public short? TakeN(short? s) => s;
        }
        public class ConstHost {
            public ConstHost() { }
            public short ConstReturn() { const int c = 5; return c; }
        }
        public class K {
            public short F; public uint U; public ulong UL; public byte B; public short PS { get; set; }
            public K() { }
            public short S() { return 5; }
            public byte By() => 7;
            public uint Ui() => 5;
            public short? NS() { return 5; }
            public int TakeB(byte b) => b;
            public short Prop => 5;
            public short? CastNull() => true ? (short?)null : 5;
            public async System.Threading.Tasks.Task<short> AS() { await System.Threading.Tasks.Task.CompletedTask; return 5; }
            public async System.Threading.Tasks.Task<short?> ANull() { await System.Threading.Tasks.Task.CompletedTask; return true ? null : 5; }
            public async System.Threading.Tasks.Task<short?> AValue() { await System.Threading.Tasks.Task.CompletedTask; return false ? 5 : null; }
        }
        public class Gk<T> { public T V; public Gk() { } }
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
    private const string AlternateTypes = """
        public class KAlt {
            public KAlt() { }
            public byte Pick(bool b) => b ? 1 : 2;
            public byte? CastNullFalse() => false ? (byte?)null : 7;
            public short? ValueFirst() => false ? 5 : null;
            public byte? ByteValueFirst() => false ? 7 : null;
        }
        """;
    private const string OpTypes = """
        public class Wrap { public int V; public Wrap() { } public Wrap(int v) { this.V = v; } public static short op_Implicit(Wrap w) => (short)w.V; }
        public class Target { public int V; public Target() { } public Target(int v) { this.V = v; } public static Target op_Implicit(int v) => new Target(v); }
        public class OpHolder {
            public short S; public Target T;
            public OpHolder() { }
            public short RetShort() => new Wrap(5);
            public Target RetTarget() => 5;
            public int TakeS(short s) => s;
            public int TakeT(Target t) => t.V;
        }
        public class OpAsync {
            public OpAsync() { }
            public async System.Threading.Tasks.Task<short> AWS() { await System.Threading.Tasks.Task.CompletedTask; return new Wrap(5); }
        }
        public class Box<T> { public Box() { } public T Echo(T v) => v; }
        public class Ob<T> { public Ob() { } public object Obj(T v) { return v; } }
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
    private static string WideTyped(string body) => ReviewTypes + "\n" + WideProgram.Replace("BODY", body);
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

    public sealed record BoundaryRow(string Body, long Expected);

    public static readonly BoundaryRow[] BoundaryRows = [
        // #1220: lambda call boundaries convert arguments. One inline-callee row stays on the inline path;
        // the other shapes store the lambda in a typed delegate first.
        new("return ((double p) => (int)(p * 2))(5);", 10L),
        new("return ((int? p) => p ?? -9)(5);", 5L),
        new("return ((object o) => o == null ? 1 : 0)(5);", 0L),
        // #1221: declared returns convert from the expression type to the declared type.
        new("var p = new P(); return (int)(p.GetLit() * 2);", 10L),
        new("var p = new P(); return (int)(p.GetFloat() * 2);", 10L),
        new("var p = new P(); return (int)(p.GetDecimal() * 2);", 10L),
        new("var p = new P(); return (int)(p.Prop * 2);", 10L),
        new("IGet g = new Getter(); return (int)(g.Get() * 2);", 10L),
        // #1222: member writes decode the assigned word by the source's analysis type.
        new("var p = new P(); p.D = 2.5; return (int)(p.D * 2);", 5L),
        new("var p = new P(); p.F = 2.5f; return (int)(p.F * 2);", 5L),
        new("var p = new P(1.5); return p.ReadD();", 3L),
        new("var p = new P(); p.PD = 2.5; return (int)(p.PD * 2);", 5L),
        // #1225: closed generic method arguments convert to the substituted parameter type.
        new("var b = new Box<double>(); return (int)(b.Echo(2) * 2);", 4L),
        new("var b = new Box<long>(); return (int)b.Echo(2);", 2L),
        new("var b = new Box<float>(); return (int)b.Echo(2);", 2L),
        // #1284 review: async returns and erased generic owner returns.
        new("var h = new AsyncHost(); return (int)(h.AD(5).Result * 2);", 10L),
        new("var h = new AsyncHost(); return h.AI(5).Result ?? -1;", 5L),
        new("var h = new AsyncHost(); return (int)h.AL(5).Result;", 5L),
        new("var h = new AsyncHost(); return (int)(h.VD(5).Result * 2);", 10L),
        new("return (int)new Ob<int>().Obj(5);", 5L),
        new("return new Ob<int>().Obj(5) == null ? 0 : 1;", 1L),
        new("return new Ob<int>().Arrow(5) == null ? 0 : 1;", 1L),
        new("return (string)new Ob<string>().Obj(\"s\") == \"s\" ? 1 : 0;", 1L),
        new("var o = new Om<int>(); o.Value = 5; return (int)o.Obj();", 5L),
        // #1284 review: untyped default remains master's raw word at returns and member writes,
        // and a null conditional arm against a value-type arm takes the target type's nullable lift.
        new("return default!;", 0L),
        new("return (default)!;", 0L),
        new("return new D().RetBang() == null ? 1 : 0;", 1L),
        new("return new D().ExprBang() == null ? 1 : 0;", 1L),
        new("return new D().GetBang == null ? 1 : 0;", 1L),
        new("var d = new D(); d.S = \"x\"; d.S = default!; return d.S == null ? 1 : 0;", 1L),
        new("var d = new D(); d.I = 4; d.I = default!; return d.I;", 0L),
        new("var d = new D(); d.PS = \"x\"; d.PS = default!; return d.PS == null ? 1 : 0;", 1L),
        new("return new D().CondNull(false) ?? -1;", 5L),
        new("return new D().CondNull(true) ?? -1;", -1L),
        new("bool b = false; int? n = b ? null : 5; return n ?? -1;", 5L),
        new("var h = new AsyncHost(); return h.CondNull(true).Result ?? -1;", -1L),
        new("var h = new AsyncHost(); return h.CondNull(false).Result ?? -1;", 5L),
        new("var h = new AsyncHost(); return h.ArrowNull(true).Result ?? -1;", -1L),
        new("var h = new AsyncHost(); return h.ArrowNull(false).Result ?? -1;", 5L),
        new("var h = new AsyncHost(); return h.DayNull(true).Result == null ? -1 : 0;", -1L),
        new("var h = new AsyncHost(); return h.DayNull(false).Result == System.DayOfWeek.Monday ? 1 : 0;", 1L),
        new("return new D().Nested1(true, false) ?? -1;", -1L),
        new("return new D().Nested1(false, true) ?? -1;", -1L),
        new("return new D().Nested1(false, false) ?? -1;", 7L),
        new("return new D().Nested2(true, true) ?? -1;", -1L),
        new("return new D().Nested2(true, false) ?? -1;", 7L),
        new("return new D().Nested2(false, true) ?? -1;", 8L),
        new("return (int)(new D().LongNull(true) ?? -1);", -1L),
        new("return (int)(new D().LongNull(false) ?? -1);", 5L),
        new("return new D().Cmp(true) == null ? 1 : 0;", 1L),
        new("return new D().Cmp(false).CompareTo(5);", 0L),
        new("return (int)new D().Vt(false);", 5L),
        new("return new D().Vt(true) == null ? 1 : 0;", 1L),
        new("return new D().CmpGet == null ? 1 : 0;", 1L),
        new("var h = new D(); h.I = 1; return h.CmpGet.CompareTo(5);", 0L),
        new("return new D().Bang(false) ?? -1;", 5L),
        new("return new D().Bang(true) ?? -1;", -1L),
        new("return new D().Obj(true) == null ? 1 : 0;", 1L),
        new("return new D().Obj(false) == null ? 0 : 1;", 1L),
        new("return new D().ConstNull() ?? -1;", -1L),
        new("return new D().ConstNullGet ?? -1;", -1L),
        new("return (int)(new D().ConstLongGet ?? -1);", -1L),
        new("return new D().ConstInt() ?? -1;", -1L),
        new("object o = false ? 5 : null; return o == null ? -1 : (int)o;", -1L),
        new("var o = new D().ConstObj(); return o == null ? -1 : (int)o;", -1L),
        new("int? n = true ? null : (int?)5; return n == null ? -1 : (int)n;", -1L),
        new("return new D().TakeN(true ? null : 5);", -1L),
        new("var b = new Box<int?>(); return b.Echo(true ? null : 5) ?? -1;", -1L),
        new("var h = new D(); h.ObjField = 3; h.ObjField = true ? null : 5; return h.ObjField == null ? 1 : 0;", 1L),
        new("return new K().S();", 5L),
        new("return new K().By();", 7L),
        new("return (int)new K().Ui();", 5L),
        new("return new K().NS() ?? -1;", 5L),
        new("return new K().Prop;", 5L),
        new("return new K().AS().Result;", 5L),
        new("return new K().CastNull() ?? -1;", -1L),
        new("return new K().ANull().Result ?? -1;", -1L),
        new("return new K().AValue().Result ?? -1;", -1L),
        new("var k = new K(); k.F = 5; return k.F;", 5L),
        new("var k = new K(); k.U = 5; return (int)k.U;", 5L),
        new("var k = new K(); k.UL = 5; return (int)k.UL;", 5L),
        new("var k = new K(); k.B = 7; return k.B;", 7L),
        new("var k = new K(); k.PS = 5; return k.PS;", 5L),
        new("var g = new Gk<short>(); g.V = 5; return g.V;", 5L),
        new("return new Sw().RSb();", 5L),
        new("return new Sw().RB();", 7L),
        new("return new Sw().RS();", 5L),
        new("return new Sw().RUs();", 5L),
        new("return (int)new Sw().RU();", 5L),
        new("return (int)new Sw().RUl();", 5L),
        new("return new Sw().RSbN() ?? -1;", 5L),
        new("return new Sw().RBN() ?? -1;", 7L),
        new("return new Sw().RSN() ?? -1;", 5L),
        new("return new Sw().RUsN() ?? -1;", 5L),
        new("var v = new Sw().RUN(); return v.HasValue ? (int)v.Value : -1;", 5L),
        new("var v = new Sw().RUlN(); return v.HasValue ? (int)v.Value : -1;", 5L),
        new("return new Sw().Fold();", 5L),
        new("return (int)new Sw().E0();", 0L),
        new("var v = new Sw().EN0(); return v.HasValue ? (int)v.Value : -1;", 0L),
        new("return new Sw().CU();", 97L),
        new("return new Sw().CI();", 97L),
        new("return (int)new Sw().CL();", 97L),
        new("return (int)new Sw().CF();", 97L),
        new("return (int)new Sw().CD();", 97L),
        new("return new Sw().CUN() ?? -1;", 97L),
        new("return new Sw().CIN() ?? -1;", 97L),
        new("return (int)(new Sw().CLN() ?? -1);", 97L),
        new("return (int)(new Sw().CFN() ?? -1);", 97L),
        new("return (int)(new Sw().CDN() ?? -1);", 97L),
        new("return (int)new Sw().L2U();", 5L),
        new("return (int)new Sw().DInt();", 5L),
        new("return (int)new Sw().FInt();", 5L),
        new("return (int)(new Sw().DFloat() * 2);", 3L),
        new("return (int)(new Sw().FN() ?? -1);", 1L),
        new("return (int)(new Sw().DN() ?? -1);", 1L),
        new("var s = new Sw(); s.SB = 5; return s.SB;", 5L),
        new("var s = new Sw(); s.B = 7; return s.B;", 7L),
        new("var s = new Sw(); s.S = 5; return s.S;", 5L),
        new("var s = new Sw(); s.US = 5; return s.US;", 5L),
        new("var s = new Sw(); s.SB = -5; return s.SB;", -5L),
        new("var s = new Sw(); s.S = -5; return s.S;", -5L),
        new("var s = new Sw(); s.U = 5; return (int)s.U;", 5L),
        new("var s = new Sw(); s.UL = 5; return (int)s.UL;", 5L),
        new("var s = new Sw(); s.SBN = 5; return s.SBN ?? -1;", 5L),
        new("var s = new Sw(); s.BN = 7; return s.BN ?? -1;", 7L),
        new("var s = new Sw(); s.SN = 5; return s.SN ?? -1;", 5L),
        new("var s = new Sw(); s.USN = 5; return s.USN ?? -1;", 5L),
        new("var s = new Sw(); s.UN = 5; var v = s.UN; return v.HasValue ? (int)v.Value : -1;", 5L),
        new("var s = new Sw(); s.ULN = 5; var v = s.ULN; return v.HasValue ? (int)v.Value : -1;", 5L),
        new("var s = new Sw(); s.E = 0; return (int)s.E;", 0L),
        new("var s = new Sw(); s.NE = 0; var v = s.NE; return v.HasValue ? (int)v.Value : -1;", 0L),
        new("var s = new Sw(); s.B = 2 + 3; return s.B;", 5L),
        new("var o = new D().RetObj(false); return o == null ? -1 : (int)o;", -1L),
        new("return (int)new D().RetObj(true);", 5L),
        new("return new D().RetCmp(false) == null ? -1 : 0;", -1L),
        new("var o = new D().RetDay(false); return o == null ? -1 : 1;", -1L),
        // Getters and their field/list backing shapes.
        new("var p = new GetterP(); return (int)p.P;", 3L),
        new("var o = new Ord(); o.Add(3); o.Add(4); return o.Lines.Count;", 2L),
        new("var o = new Ord(); o.Add(3); o.Add(4); return o.Raw.Count;", 2L),
        new("var o = new Ord(); o.Add(3); o.Add(4); return o.RawI.Count;", 2L),
        // Constant-expression conversions accept literals and real const locals/fields, never mutable locals.
        new("const int c = 5; short s = c; return s;", 5L),
        new("return new ConstHost().ConstReturn();", 5L),
        new("System.UIntPtr n = 5; return (int)n;", 5L),
        new("System.UIntPtr? n = 5; return n.HasValue ? (int)n.Value : -1;", 5L),
        new("byte? b = (byte?)5; return b ?? -1;", 5L),
    ];

    [Test]
    public Task ConversionBoundary_MatchesCSharp() =>
        RunBoundaryCases("conversion-boundary", Types, BoundaryRows, Typed);

    async Task RunBoundaryCases(
        string suite, string types, BoundaryRow[] rows, Func<string, string> fallbackSource,
        string usings = "", bool useWriter = true) {
        ConversionBatch? batch = null;
        try {
            batch = ConversionBatch.Create(usings + types, rows, useWriter);
        }
        catch (Exception) {
            batch = null;
        }

        var cases = rows.Select((row, index) => new TestCase(
            $"boundary/{index}/{StableId(row.Body)}",
            row.Body,
            $"printed C# and VM both return {row.Expected}",
            () => {
                if (batch is null) {
                    try {
                        var source = usings + fallbackSource(row.Body);
                        long printed;
                        if (useWriter) {
                            printed = Convert.ToInt64(RunPrinted(source));
                        }
                        else {
                            var assembly = ExportedCSharp.CompileAndLoad(source, "BoundaryFallback" + StableId(row.Body));
                            var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
                            printed = Convert.ToInt64(method.Invoke(null, null));
                        }
                        var vm = Convert.ToInt64(RunVm(source));
                        var problems = new List<string>();
                        if (printed != row.Expected) problems.Add($"printed={printed}, expected={row.Expected}");
                        if (vm != row.Expected) problems.Add($"vm={vm}, expected={row.Expected}");
                        return problems.Count == 0
                            ? CaseObservation.Pass($"printed={printed} vm={vm}")
                            : CaseObservation.Fail(string.Join("; ", problems), problems);
                    }
                    catch (Exception exception) {
                        return CaseObservation.Fail(
                            $"{exception.GetType().Name}: {exception.Message}",
                            [$"single-row fallback after batch failure: {exception}"]);
                    }
                }

                var (printedValue, vmValue, fault) = batch.Evaluate(index);
                if (fault is not null)
                    return CaseObservation.Fail(fault, [fault]);
                var differences = new List<string>();
                if (printedValue != row.Expected) differences.Add($"printed={printedValue}, expected={row.Expected}");
                if (vmValue != row.Expected) differences.Add($"vm={vmValue}, expected={row.Expected}");
                return differences.Count == 0
                    ? CaseObservation.Pass($"printed={printedValue} vm={vmValue}")
                    : CaseObservation.Fail(string.Join("; ", differences), differences);
            })).ToList();

        await CaseRunner.RunAsync(suite, cases, expectedCount: rows.Length);
    }

    static string StableId(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..12];

    sealed class ConversionBatch {
        readonly Assembly _assembly;
        readonly CompilationUnitNode _vmUnit;
        readonly AnalysisResult _vmAnalysis;

        ConversionBatch(Assembly assembly, CompilationUnitNode vmUnit, AnalysisResult vmAnalysis) {
            _assembly = assembly;
            _vmUnit = vmUnit;
            _vmAnalysis = vmAnalysis;
        }

        public static ConversionBatch Create(string types, IReadOnlyList<BoundaryRow> rows, bool useWriter) {
            var combined = types + "\n" + string.Join("\n", rows.Select((row, i) =>
                $"public class BatchOps{i} {{ public BatchOps{i}() {{ }} public static long Run() {{ {row.Body} }} }}"));
            string printed;
            if (useWriter) {
                var printedUnit = CSharpLanguage.Read(combined);
                var printedAnalysis = CSharpInterpreter.Analyze(printedUnit);
                var printedErrors = printedAnalysis.Diagnostics
                    .Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
                if (printedErrors.Length > 0)
                    throw new InvalidOperationException(string.Join("; ", printedErrors.Select(d => d.Message)));
                printed = new CSharpWriter(printedAnalysis).Write(printedUnit);
            }
            else {
                printed = combined;
            }
            var assembly = ExportedCSharp.CompileAndLoad(printed, "ConversionBoundaryBatch");

            var vmUnit = CSharpScript.ReadUnit(combined);
            var vmAnalysis = CSharpInterpreter.Analyze(vmUnit);
            var vmErrors = vmAnalysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            if (vmErrors.Length > 0)
                throw new InvalidOperationException(string.Join("; ", vmErrors.Select(d => d.Message)));
            return new(assembly, vmUnit, vmAnalysis);
        }

        public (long? Printed, long? Vm, string? Fault) Evaluate(int index) {
            long printed;
            try {
                var type = _assembly.GetType($"BatchOps{index}")
                    ?? throw new InvalidOperationException($"No compiled type BatchOps{index}.");
                var method = type.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)
                    ?? throw new InvalidOperationException($"No compiled method BatchOps{index}.Run.");
                try {
                    printed = Convert.ToInt64(method.Invoke(null, null));
                }
                catch (TargetInvocationException exception) when (exception.InnerException is { } inner) {
                    throw new InvalidOperationException($"{inner.GetType().Name}: {inner.Message}", inner);
                }
            }
            catch (Exception exception) {
                return (null, null, $"printed threw {exception.GetType().Name}: {exception.Message}");
            }

            try {
                var type = _vmUnit.Types.Single(t => t.Name == $"BatchOps{index}");
                var run = type.Methods!.Single(m => m.Name == "Run");
                var program = CSharpInterpreter.Compile(run.Body!, _vmAnalysis, CompilationMode.Normal);
                using var execution = CSharpInterpreter.Execute(program);
                return (printed, Convert.ToInt64(execution.Result.Value), null);
            }
            catch (Exception exception) {
                return (printed, null, $"VM threw {exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    [Test]
    [Arguments("int? n = false ? 5 : null; return n == null ? -1 : (int)n;")]
    [Arguments("int? n = true ? null : 5; return n == null ? -1 : (int)n;")]
    [Arguments("long? n = true ? null : 5; return (int)(n ?? -1);")]
    public async Task ConstantCondition_NullableLocal_DoesNotThrow(string body) =>
        await Assert.That(RunVm(Typed(body))).IsNotNull();

    private const string NegativeReturnTypes = """
        public class Bad { public Bad() { } public byte Neg() => -1; public byte Over() => 256; }
        """;

    private static async Task AssertFailsClosed(string source) {
        var unit = CSharpScript.ReadUnit(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        if (analysis.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return;
        var run = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Run");
        var thrown = Assert.Throws<VmCompileRejectedException>(
            () => CSharpInterpreter.Compile(run.Body!, analysis, CompilationMode.Normal));
        await Assert.That(thrown.At).IsNotNull();
    }

    [Test]
    [Arguments("var k = new K(); k.B = -1; return k.B;")]
    [Arguments("var k = new K(); k.F = 40000; return k.F;")]
    [Arguments("System.Func<byte, int> f = (byte x) => (int)x; return f(-1);")]
    [Arguments("System.Func<short, int> f = (short x) => (int)x; return f(40000);")]
    [Arguments("return new K().TakeB(-1);")]
    [Arguments("System.UIntPtr n = -1; return (int)n;")]
    [Arguments("System.UIntPtr? n = -1; return n.HasValue ? (int)n.Value : -1;")]
    public async Task ConstantConversion_OutOfRange_FailsClosed(string body) =>
        await AssertFailsClosed(Typed(body));

    [Test]
    [Arguments("return new Bad().Neg();")]
    [Arguments("return new Bad().Over();")]
    public async Task ConstantConversion_OutOfRangeReturn_FailsClosed(string body) =>
        await AssertFailsClosed(NegativeReturnTypes + "\n" + With(body));

    [Test]
    [Arguments("return new OpHolder().RetShort();", 5L)]
    [Arguments("return new OpHolder().RetTarget().V;", 5L)]
    [Arguments("var h = new OpHolder(); h.S = new Wrap(5); return h.S;", 5L)]
    [Arguments("var h = new OpHolder(); h.T = 5; return h.T.V;", 5L)]
    [Arguments("return new OpHolder().TakeS(new Wrap(5));", 5L)]
    [Arguments("return new OpHolder().TakeT(5);", 5L)]
    [Arguments("return new Box<short>().Echo(new Wrap(5));", 5L)]
    [Arguments("return (short)new Ob<short>().Obj(new Wrap(5));", 5L)]
    [Arguments("var h = new OpAsync(); return h.AWS().Result;", 5L)]
    public async Task DeclaredOperatorBoundary_MatchesCSharp(string body, long expected) {
        var source = OpTypes + "\n" + With(body);
        var csharpSource = source
            .Replace("public static short op_Implicit(Wrap w)", "public static implicit operator short(Wrap w)")
            .Replace("public static Target op_Implicit(int v)", "public static implicit operator Target(int v)");
        var assembly = ExportedCSharp.CompileAndLoad(csharpSource, "Operator" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        await Assert.That(Convert.ToInt64(method.Invoke(null, null))).IsEqualTo(expected).Because("Roslyn");
        await Assert.That(Convert.ToInt64(RunVm(source))).IsEqualTo(expected).Because("VM");
    }

    [Test]
    [Arguments("return new KAlt().Pick(true);", 1L)]
    [Arguments("return new KAlt().CastNullFalse() ?? 255;", 7L)]
    public async Task ConstantCondition_AlternateShapes_MatchMaster(string body, long expected) =>
        await Assert.That(Convert.ToInt64(RunVm(AlternateTypes + "\n" + With(body)))).IsEqualTo(expected);

    private const string NonConstTypes = """
        public class NonConstHost {
            public int Field = 5;
            public NonConstHost() { }
            public short R() { int x = 5; return x; }
        }
        """;

    private const string ChainedConstTypes = """
        public class ChainHost { public byte B; public ChainHost() { } }
        public class ConstFieldHost<T> { public const int C = 5; public ConstFieldHost() { } }
        """;

    private const string ReviewTypes = """
        public class Q {
            public byte B; public short S; public int? NI; public byte? NB; public byte PB { get; set; }
            public string Str; public char Ch; public uint UI; public uint? NUI; public uint? PUI; public bool Flag;
            public int X; public int I; public long L; public short? NS; public short PS { get; set; } public double Dbl;
            public decimal Dec;
            public Q() { }
            public uint RetUI() => 4000000000;
            public int TakeB(byte b) => b;
            public int Pick(ushort x) => 1; public int Pick(short x) => 2;
            public short FromConst() { const int a = 2; const int b = a * 3; return b; }
            public byte Alias() { const int a = 5; const int j = a; return j; }
            public byte CastInit() { const int k = (int)5L; return k; }
            public byte InMethod() { var q = new Q(); q.B = 250; q.B += 10; return q.B; }
        }
        public class G<T> { public G() { } public T Echo(T v) => v; }
        public class GP<T> { public T P { get; set; } public GP() { } }
        """;

    [Test]
    [Arguments("const int a = 5; const int b = a; var h = new ChainHost(); h.B = b; return h.B;", 5L)]
    [Arguments("const int a = 5; const int b = a + 1; short s = b; return s;", 6L)]
    [Arguments("const int c = ConstFieldHost<int>.C; var h = new ChainHost(); h.B = c; return h.B;", 5L)]
    public async Task ChainedConst_MatchesRoslyn(string body, long expected) {
        var source = ChainedConstTypes + "\n" + With(body);
        var assembly = ExportedCSharp.CompileAndLoad(source, "Chain" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        await Assert.That(Convert.ToInt64(method.Invoke(null, null))).IsEqualTo(expected).Because("Roslyn");
        await Assert.That(Convert.ToInt64(RunVm(source))).IsEqualTo(expected).Because("VM");
    }

    [Test]
    [Arguments("const int c = 5; c = 40000; var k = new K(); k.B = c; return k.B;")]
    public async Task ReassignedConstLocal_IsNotConstant_FailsClosed(string body) =>
        await AssertTypeRefusalAtPosition(Typed(body));

    [Test]
    [Arguments("var k = new K(); const int c = 5; k.F = c; return k.F;", 5L)]
    public async Task ConstantConversion_ConstLocal_MatchesCSharp(string body, long expected) =>
        await AssertBothSides(Typed(body), expected);

    [Test]
    [Arguments("return new NonConstHost().R();")]
    [Arguments("var k = new K(); int x = 5; k.F = x; return k.F;")]
    [Arguments("var k = new K(); int x = 5; return new Sw().TakeS(x);")]
    [Arguments("var k = new K(); k.F = new NonConstHost().Field; return k.F;")]
    public async Task NonConstLocalOrField_IsNotAConstant_FailsClosed(string body) =>
        await AssertFailsClosed(NonConstTypes + "\n" + Typed(body));

    [Test]
    [Arguments("byte b = -1; return b;")]
    [Arguments("byte b = 256; return b;")]
    [Arguments("int x = 5; short s = x; return s;")]
    [Arguments("const long k = -1; ulong u = k; return (long)u;")]
    public async Task TypedDeclaration_ImplicitOnlyConversion_FailsClosedAtDeclaration(string body) =>
        await AssertTypeRefusalAtPosition(Typed(body));

    [Test]
    [Arguments("byte b = 7; return b;", 7L)]
    [Arguments("int x = 5; long y = x; return y;", 5L)]
    [Arguments("const int c = 5; short s = c; return s;", 5L)]
    [Arguments("double d = 5; return (int)d;", 5L)]
    public async Task TypedDeclaration_ImplicitConversion_Runs(string body, long expected) =>
        await Assert.That(Convert.ToInt64(RunVm(Typed(body)))).IsEqualTo(expected);

    [Test]
    [Arguments("return new KAlt().ValueFirst() ?? -1;")]
    [Arguments("return new KAlt().ByteValueFirst() ?? 255;")]
    public async Task ValueFirstNarrowNullable_DoesNotThrow(string body) =>
        await Assert.That(RunVm(AlternateTypes + "\n" + With(body))).IsNotNull();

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

    [Test]
    [Arguments("return new Q().TakeB(1);")]
    [Arguments("int r = new Q().TakeB(7); return r;")]
    [Arguments("return new Q().Pick(1);")]
    [Arguments("return (int)new G<uint>().Echo(5);")]
    public async Task ModuleMethod_IntConstantIntoNarrowParameter_IsRefused(string body) =>
        await AssertNoMatchingMemberRefusal(ReviewTypes + "\n" + With(body));

    [Test]
    [Arguments("return new Sw().TakeS(5);")]
    [Arguments("return new Sw().TakeUS(5);")]
    [Arguments("return new Sw().TakeU(5);")]
    [Arguments("return new Sw().TakeM(0);")]
    [Arguments("return new Sw().TakeMN(0);")]
    [Arguments("return new Sw().TakeN(5) ?? -1;")]
    public async Task ModuleMethod_ModuleConstantIntoNarrowParameter_IsRefused(string body) =>
        await AssertNoMatchingMemberRefusal(Typed(body));

    [Test]
    [Arguments("var q = new Q(); q.NI = 3; q.NI = false ? null : 5; return q.NI ?? -1;", 5L)]
    public async Task NullArmConditional_MemberWrite_MatchesCSharp(string body, long expected) {
        var source = ReviewTypes + "\n" + With(body);
        var assembly = ExportedCSharp.CompileAndLoad(source, "ReviewCond" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        await Assert.That(Convert.ToInt64(method.Invoke(null, null))).IsEqualTo(expected).Because("Roslyn");
        await Assert.That(Convert.ToInt64(RunVm(source))).IsEqualTo(expected).Because("VM");
    }

    [Test]
    [Arguments("return new Q().FromConst();", 6L)]
    [Arguments("return new Q().Alias();", 5L)]
    [Arguments("return new Q().CastInit();", 5L)]
    [Arguments("const int a = 2; const int b = a + 1; var q = new Q(); q.B = b; return q.B;", 3L)]
    [Arguments("const int n = (int)1.5; var q = new Q(); q.B = n; return q.B;", 1L)]
    [Arguments("const int n = (int)3.9; var q = new Q(); q.B = n; return q.B;", 3L)]
    [Arguments("const int n = (int)(1 + 2); var q = new Q(); q.B = n; return q.B;", 3L)]
    public async Task ConstLocalInitializer_MatchesRoslyn(string body, long expected) {
        var source = ReviewTypes + "\n" + With(body);
        var assembly = ExportedCSharp.CompileAndLoad(source, "Review" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        await Assert.That(Convert.ToInt64(method.Invoke(null, null))).IsEqualTo(expected).Because("Roslyn");
        await Assert.That(Convert.ToInt64(RunVm(source))).IsEqualTo(expected).Because("VM");
    }

    [Test]
    [Arguments("const int k = 3; k = 300; return new Q().TakeB(k);")]
    public async Task AssignmentToConstLocal_IsRefused(string body) =>
        await AssertRefusalAtOwnPosition(ReviewTypes + "\n" + With(body));

    [Test]
    [Arguments("var q = new Q(); q.B = 250; q.B += 10; return q.B;", 4L)]
    [Arguments("var q = new Q(); q.S = 1; q.S -= 3; return q.S;", -2L)]
    [Arguments("var q = new Q(); q.B = 1; q.B |= 4; return q.B;", 5L)]
    [Arguments("var q = new Q(); q.NB = 250; q.NB += 10; return q.NB ?? -1;", 4L)]
    [Arguments("var q = new Q(); q.NB = null; q.NB += 1; return q.NB ?? -1;", -1L)]
    [Arguments("var q = new Q(); q.PB = 250; q.PB += 10; return q.PB;", 4L)]
    [Arguments("var q = new Q(); q.Dbl = 1; q.Dbl += 1; return (int)q.Dbl;", 2L)]
    [Arguments("var g = new GP<byte>(); g.P = 250; g.P += 10; return g.P;", 4L)]
    [Arguments("var q = new Q(); q.B = 1; q.B <<= 3; return q.B;", 8L)]
    [Arguments("return new Q().InMethod();", 4L)]
    [Arguments("var q = new Q(); byte[] arr = new byte[4]; arr[0] = 7; int p = 0; int k = 0; int i = 0; while (i < 1) { q.B += arr[p + k]; i = i + 1; } return q.B;", 7L)]
    [Arguments("var q = new Q(); q.Str = \"a\"; q.Str += 5; return q.Str.Length;", 2L)]
    [Arguments("var q = new Q(); q.Str = \"a\"; q.X = 7; q.Str += q.X; return q.Str.Length;", 2L)]
    [Arguments("var g = new GP<string>(); g.P = \"a\"; g.P += 1; return g.P.Length;", 2L)]
    [Arguments("var q = new Q(); q.Ch = 'a'; q.Ch += 'b'; return (int)q.Ch;", 195L)]
    [Arguments("var q = new Q(); q.NB = 4; q.B = q.NB ?? 0; return q.B;", 4L)]
    [Arguments("var q = new Q(); q.NS = 4; q.S = q.NS ?? -1; return q.S;", 4L)]
    [Arguments("var q = new Q(); q.NUI = 4; q.UI = q.NUI ?? 0; return (int)q.UI;", 4L)]
    [Arguments("var q = new Q(); q.Dec = 1m; q.Dec += 2; return (int)q.Dec;", 3L)]
    public async Task CompoundMemberWrite_MatchesCSharp(string body, long expected) {
        var source = ReviewTypes + "\n" + With(body);
        var assembly = ExportedCSharp.CompileAndLoad(source, "ReviewCompound" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        await Assert.That(Convert.ToInt64(method.Invoke(null, null))).IsEqualTo(expected).Because("Roslyn");
        await Assert.That(Convert.ToInt64(RunVm(source))).IsEqualTo(expected).Because("VM");
    }

    [Test]
    [Arguments("byte b = 250; b += 10; return b;", 4L)]
    [Arguments("short s = 1; s -= 3; return s;", -2L)]
    [Arguments("char c = 'a'; c += 'b'; return (int)c;", 195L)]
    [Arguments("byte? nb = 250; nb += 10; return nb ?? -1;", 4L)]
    [Arguments("var a = new byte[1]; a[0] = 250; a[0] += 10; return a[0];", 4L)]
    [Arguments("byte[] a = new byte[1]; a[0] = 250; a[0] += 10; return a[0];", 4L)]
    public async Task CompoundLocalOrIndexWrite_MatchesCSharp(string body, long expected) =>
        await AssertSourceAndVm(With(body), expected);

    [Test]
    [Arguments("byte b = 250; b += 300; return b;")]
    [Arguments("byte b = 250; b += 1.5; return b;")]
    [Arguments("byte b = 250; int x = 10; b += x; return b;")]
    [Arguments("var a = new byte[1]; a[0] = 250; a[0] += 300; return a[0];")]
    [Arguments("byte[] a = new byte[1]; a[0] = 250; a[0] += 1.5; return a[0];")]
    public async Task CompoundLocalOrIndexWrite_InvalidResultConversion_IsRefused(string body) =>
        await AssertTypeRefusalAtPosition(With(body));

    [Test]
    public async Task CompoundParameterWrite_MatchesCSharp() {
        const string Types = """
            public class CompoundParameterHost {
                public CompoundParameterHost() { }
                public byte Add(byte b) { b += 10; return b; }
            }
            """;
        var source = Types + "\n"
            + With("byte b = 250; return new CompoundParameterHost().Add(b);");
        await AssertSourceAndVm(source, 4L);
    }

    [Test]
    public async Task CompoundParameterWrite_InvalidResultConversion_IsRefused() {
        const string Types = """
            public class CompoundParameterHost {
                public CompoundParameterHost() { }
                public byte Add(byte b) { b += 300; return b; }
            }
            """;
        var source = Types + "\n"
            + With("byte b = 250; return new CompoundParameterHost().Add(b);");
        var unit = CSharpScript.ReadUnit(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        await Assert.That(errors.Length).IsEqualTo(1);
        await Assert.That(errors[0].Code).IsEqualTo(SyntaxTypeCompatibilityAnalyzer.DiagnosticCode);
        await Assert.That(errors[0].Node.Location).IsNotNull();
        var add = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Add");
        var rejected = Assert.Throws<VmCompileRejectedException>(
            () => CSharpInterpreter.Compile(add.Body!, analysis, CompilationMode.Normal));
        await Assert.That(rejected!.Code).IsEqualTo(SyntaxTypeCompatibilityAnalyzer.DiagnosticCode);
        await Assert.That(rejected.At).IsNotNull();
        await Assert.That(rejected.At!.Location).IsNotNull();
    }

    [Test]
    [Arguments("var q = new Q(); q.B = 250; q.B = q.B + 10; return q.B;")]
    [Arguments("var q = new Q(); q.PB = 250; q.PB = q.PB + 10; return q.PB;")]
    public async Task PlainMemberWrite_WithOperatorResult_IsRefused(string body) =>
        await AssertTypeRefusalAtPosition(ReviewTypes + "\n" + With(body));

    [Test]
    [Arguments("var q = new Q(); q.B = 250; q.B += 1.5; return q.B;")]
    [Arguments("var q = new Q(); q.B += 300; return q.B;")]
    [Arguments("var q = new Q(); q.X = 3; q.B += q.X; return q.B;")]
    [Arguments("var q = new Q(); q.NI = 1; q.NI += 1.5; return q.NI ?? -1;")]
    [Arguments("var q = new Q(); q.NS = 1; q.NS += 1.5; return q.NS ?? -1;")]
    [Arguments("var q = new Q(); q.I = 1; q.I += 1.5; return q.I;")]
    [Arguments("var q = new Q(); q.L = 1; q.L += 1.5; return (int)q.L;")]
    [Arguments("var q = new Q(); q.PS = 1; q.PS += 1.5; return q.PS;")]
    public async Task CompoundMemberWrite_InvalidResultConversion_IsRefused(string body) =>
        await AssertTypeRefusalAtPosition(ReviewTypes + "\n" + With(body));

    [Test]
    public async Task CompoundMemberWrite_HandBuiltMismatchedLeftMember_IsRefused() {
        var unit = CSharpScript.ReadUnit(ReviewTypes + "\n" + With("var q = new Q(); q.B = 1; q.B += 10; return q.B;"));
        var containingType = unit.Types.Single(t => t.Methods?.Any(m => m.Name == "Run") == true);
        var run = containingType.Methods!.Single(m => m.Name == "Run");
        var block = (Block)run.Body!;
        var index = block.Nodes.Select((node, index) => (node, index))
            .Single(item => item.node is Assignment { IsCompound: true }).index;
        var original = (Assignment)block.Nodes[index];
        var destination = (Member)original.Destination;
        var rebuilt = original with {
            Value = new Add(new Member(destination.Value, "X"), new Constant(1)),
            IsCompound = true,
        };
        var rewrittenBlock = new Block(
            [.. block.Nodes.Select((node, i) => i == index ? rebuilt : node)], block.Variables) {
            Location = block.Location,
        };
        var rewrittenRun = run with { Body = rewrittenBlock };
        var rewrittenType = containingType with {
            Methods = [.. containingType.Methods!.Select(m => ReferenceEquals(m, run) ? rewrittenRun : m)],
        };
        var rewrittenUnit = unit with {
            Types = [.. unit.Types.Select(t => ReferenceEquals(t, containingType) ? rewrittenType : t)],
        };
        var analysis = CSharpInterpreter.Analyze(rewrittenUnit);
        var error = analysis.Diagnostics.Single(d =>
            d.Severity == DiagnosticSeverity.Error
            && d.Code == SyntaxTypeCompatibilityAnalyzer.DiagnosticCode);
        await Assert.That(error.Node.Location).IsNotNull();
        var rejected = Assert.Throws<VmCompileRejectedException>(
            () => CSharpInterpreter.Compile(rewrittenRun.Body!, analysis, CompilationMode.Normal));
        await Assert.That(rejected!.Code).IsEqualTo(SyntaxTypeCompatibilityAnalyzer.DiagnosticCode);
        await Assert.That(rejected.At).IsNotNull();
        await Assert.That(rejected.At!.Location).IsNotNull();
    }

    private static async Task AssertNoMatchingMemberRefusal(string source) =>
        await AssertRefusalAtOwnPosition(source);

    /// <summary>Nested expressions carry their own reader Location, not just the enclosing statement's.</summary>
    private static async Task AssertRefusalAtOwnPosition(string source) {
        var unit = CSharpScript.ReadUnit(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        await Assert.That(errors.Any(d => d.Code == SyntaxTypeCompatibilityAnalyzer.DiagnosticCode)).IsTrue();
        await Assert.That(errors.First(d => d.Code == SyntaxTypeCompatibilityAnalyzer.DiagnosticCode).Node.Location).IsNotNull();
        var run = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Run");
        var rejected = Assert.Throws<VmCompileRejectedException>(
            () => CSharpInterpreter.Compile(run.Body!, analysis, CompilationMode.Normal));
        await Assert.That(rejected!.Code).IsEqualTo(SyntaxTypeCompatibilityAnalyzer.DiagnosticCode);
        await Assert.That(rejected.At).IsNotNull();
        await Assert.That(rejected.At!.Location).IsNotNull();
    }

    [Test]
    [Arguments("var q = new Q(); q.NI = 5; return q.NI ?? q.I;", 5L)]
    [Arguments("var q = new Q(); q.NB = 5; q.B = 7; return q.NB ?? q.B;", 5L)]
    [Arguments("var q = new Q(); q.NB = null; q.B = 7; return q.NB ?? q.B;", 7L)]
    [Arguments("var q = new Q(); q.Str = \"a\"; return (q.Str ?? \"b\").Length;", 1L)]
    [Arguments("var q = new Q(); q.Str = null; return (q.Str ?? \"b\").Length;", 1L)]
    [Arguments("var q = new Q(); q.NB = null; q.I = q.NB ?? 300; return q.I;", 300L)]
    [Arguments("var q = new Q(); q.NB = null; q.X = 300; q.I = q.NB ?? q.X; return q.I;", 300L)]
    public async Task CoalesceTyping_MatchesCSharp(string body, long expected) {
        var source = ReviewTypes + "\n" + With(body);
        var assembly = ExportedCSharp.CompileAndLoad(source, "ReviewCoalesce" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        await Assert.That(Convert.ToInt64(method.Invoke(null, null))).IsEqualTo(expected).Because("Roslyn");
        await Assert.That(Convert.ToInt64(RunVm(source))).IsEqualTo(expected).Because("VM");
    }

    [Test]
    [Arguments("var q = new Q(); q.UI = 4000000000; return q.UI;", 4000000000L)]
    [Arguments("var q = new Q(); q.PUI = 2147483648; return q.PUI ?? 0;", 2147483648L)]
    [Arguments("return new Q().RetUI();", 4000000000L)]
    [Arguments("var q = new Q(); q.NB = null; q.UI = q.NB ?? 4000000000; return q.UI;", 4000000000L)]
    public async Task DecimalUnsuffixedLiteral_MatchesCSharp(string body, long expected) {
        var source = WideTyped(body);
        var assembly = ExportedCSharp.CompileAndLoad(source, "ReviewLiteral" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        await Assert.That(Convert.ToInt64(method.Invoke(null, null))).IsEqualTo(expected).Because("Roslyn");
        await Assert.That(Convert.ToInt64(RunVm(source))).IsEqualTo(expected).Because("VM");
    }

    [Test]
    [Arguments("var q = new Q(); const int k = 3; q.NB = null; q.B = q.NB ?? k; return q.B;", 3L)]
    [Arguments("var q = new Q(); const int k = 1 + 2; q.NB = null; q.B = q.NB ?? k; return q.B;", 3L)]
    [Arguments("var q = new Q(); const int k = 3; q.S = q.NS ?? k; return q.S;", 3L)]
    [Arguments("const int k = 7; byte? nb = 200; var x = nb ?? k; return x.GetType() == typeof(byte) ? 1 : 0;", 1L)]
    public async Task CoalesceConstLocal_MatchesCSharp(string body, long expected) {
        var source = ReviewTypes + "\n" + With(body);
        var assembly = ExportedCSharp.CompileAndLoad(source, "ReviewConstCoalesce" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        await Assert.That(Convert.ToInt64(method.Invoke(null, null))).IsEqualTo(expected).Because("Roslyn");
        await Assert.That(Convert.ToInt64(RunVm(source))).IsEqualTo(expected).Because("VM");
    }

    [Test]
    public async Task CompoundWrite_UnresolvedRightOperand_KeepsResolverDiagnostics() {
        var source = ReviewTypes + "\n" + With("var q = new Q(); q.I += q.Nope; return q.I;");
        var unit = CSharpScript.ReadUnit(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        await Assert.That(errors.Length).IsEqualTo(3);
        await Assert.That(errors.Any(d => d.Code == SyntaxTypeCompatibilityAnalyzer.DiagnosticCode)).IsFalse();
    }

    [Test]
    [Arguments("var q = new Q(); q.NB = null; q.B = q.NB ?? 300; return q.B;")]
    public async Task CoalesceIntFallback_IntoByteMember_IsRefused(string body) =>
        await AssertTypeRefusalAtPosition(ReviewTypes + "\n" + With(body));

    [Test]
    [Arguments("var q = new Q(); q.NB = null; return q.NB ?? -1;", "NB")]
    [Arguments("var q = new Q(); q.S = null; return q.S + 1;", "S")]
    [Arguments("var q = new Q(); q.I = default!; return q.I;", "I")]
    public async Task HandBuiltIsCompound_NonBinaryAssignment_IsRefused(string body, string memberName) =>
        await AssertHandBuiltAssignmentRefused(body,
            assignment => assignment.Destination is Member member && member.MemberName == memberName,
            assignment => assignment with { IsCompound = true });

    [Test]
    [Arguments("equal")]
    [Arguments("less-than")]
    [Arguments("coalesce")]
    [Arguments("logical-and")]
    public async Task HandBuiltIsCompound_NonCompoundAssignableOperator_IsRefused(string kind) {
        var body = kind switch {
            "equal" => "var q = new Q(); q.B = 1; q.B += 1; return q.B;",
            "less-than" => "var q = new Q(); q.I = 1; q.I += 1; return q.I;",
            "coalesce" => "var q = new Q(); q.NI = 1; q.NI += 1; return q.NI ?? -1;",
            "logical-and" => "var q = new Q(); q.Flag = true; q.Flag |= false; return q.Flag ? 1 : 0;",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        await AssertHandBuiltAssignmentRefused(body,
            assignment => assignment.IsCompound,
            assignment => assignment with {
                Value = kind switch {
                    "equal" => new Equal(assignment.Destination, assignment.Destination),
                    "less-than" => new LessThan(assignment.Destination, assignment.Destination),
                    "coalesce" => new Coalesce(assignment.Destination, new Constant(5)),
                    _ => new And(assignment.Destination, new Constant(false)),
                },
            });
    }

    [Test]
    [Arguments("var a = Math.Abs(3000000000); return a.GetType() == typeof(long) ? 1 : 0;", 1L)]
    [Arguments("var m = Math.Max(3000000000, 5000000000); return m.GetType() == typeof(long) ? 1 : 0;", 1L)]
    [Arguments("var a = Math.Abs(-5); return a.GetType() == typeof(int) ? 1 : 0;", 1L)]
    [Arguments("var m = Math.Max(1, 2); return m.GetType() == typeof(int) ? 1 : 0;", 1L)]
    [Arguments("var m = Math.Max(1L, 2); return m.GetType() == typeof(long) ? 1 : 0;", 1L)]
    [Arguments("var m = Math.Max(1.5, 2); return m.GetType() == typeof(double) ? 1 : 0;", 1L)]
    [Arguments("var a = Math.Abs(3000000000u); return a.GetType() == typeof(long) ? 1 : 0;", 1L)]
    public async Task NumericOverloadTarget_MatchesCSharp(string body, long expected) =>
        await AssertSourceAndVm(ReviewTypes + "\n" + With(body), expected);

    [Test]
    [Arguments("return Math.Max(3000000000, 1);", 3000000000L)]
    [Arguments("return Math.Min(3000000000, 1);", 1L)]
    public async Task NumericOverloadValue_MatchesCSharp(string body, long expected) =>
        await AssertSourceAndVm(WideTyped(body), expected);

    public static readonly BoundaryRow[] UIntLiteralArithmeticRows = [
        new("var x = 3000000000; return x + 1;", 3000000001L),
        new("var x = 3000000000; return x - 1;", 2999999999L),
        new("var x = 3000000000; return x * 2;", 1705032704L),
        new("var x = 3000000000; var r = x + (-1); return r.GetType() == typeof(long) ? 1 : 0;", 1L),
        new("var x = 3000000000; int i = 1; var r = x + i; return r.GetType() == typeof(long) ? 1 : 0;", 1L),
        new("uint u = 4000000000; return (long)(u + 300000000);", 5032704L),
        new("ulong y = 10; return (long)(y + 1);", 11L),
        new("var x = 3000000000; return x == 1 ? 1 : 0;", 0L),
        new("var x = 3000000000; return x > 1 ? 1 : 0;", 1L),
        new("var x = 3000000000; var a = x & 1; return a.GetType() == typeof(uint) ? 1 : 0;", 1L),
        new("var x = 3000000000; return (long)(x << 1);", 1705032704L),
        new("var x = 3000000000; x = x + 1; return (int)(x - 3000000000);", 1L),
        new("var x = 3000000000; x += 1; return (int)(x - 3000000000);", 1L),
        new("uint u = 4000000000; var r = u + (int)300000000; return r > 4294967295L ? 1 : 0;", 0L),
        new("uint u = 4000000000; return u + (int)300000000;", 5032704L),
        new("uint u = 1; var r = u + int.MaxValue; return r.GetType() == typeof(uint) ? 1 : 0;", 1L),
        new("uint u = 4294967295; return (long)(u + (int)1);", 0L),
        new("uint u = 4294967295; var r = u + (int)1; return r.GetType() == typeof(uint) ? 1 : 0;", 1L),
        new("uint u = 4294967295; return (long)(u + (int)(1 + 0));", 0L),
        new("uint u = 4294967295; return (long)(u + (int)5L);", 4L),
        new("return (int)1.9;", 1L),
        new("uint u = 4294967295; var r = u + (int)System.DayOfWeek.Monday; return r - 1u;", 4294967295L),
        new("uint u = 4294967295; return (long)(u + (int)System.DayOfWeek.Monday);", 0L),
        new("uint u = 1; var r = u + (int)System.DayOfWeek.Monday; return r.GetType() == typeof(uint) ? 1 : 0;", 1L),
        new("uint u = 4294967295; return (long)(u + (Int32)1);", 0L),
        new("uint u = 4294967295; return (long)(u + (int)(System.DayOfWeek)1);", 0L),
    ];

    [Test]
    public Task UIntLiteralArithmetic_MatchesCSharp() =>
        RunBoundaryCases(
            "uint-literal-arithmetic",
            ReviewTypes,
            UIntLiteralArithmeticRows,
            body => ReviewTypes + "\n" + WideProgram.Replace("BODY", body),
            usings: "using System;\n",
            useWriter: false);

    private const string ReturnConversionProbeTypes = """
        public class ReturnMoney { public int V; public ReturnMoney() { }
          public static ReturnMoney op_Implicit(int v) { var m = new ReturnMoney(); m.V = v; return m; } }
        public class ReturnHost { public ReturnHost() { } public ReturnMoney R(int x) { return x; } }
        """;

    [Test]
    public async Task ReturnConversionReplacement_DoesNotCarryStaleSideEffectSummary() {
        // Guards the public GetMetadata<SideEffectMetadata>(GetEffectiveNode(...)) answer, not internal-only state.
        var unit = CSharpScript.ReadUnit(ReturnConversionProbeTypes);
        var analysis = CSharpInterpreter.Analyze(unit);
        var method = unit.Types.Single(t => t.Name == "ReturnHost").Methods!.Single(m => m.Name == "R");
        var ret = FindReturn(method.Body!);
        await Assert.That(ret).IsNotNull();
        var effective = analysis.GetEffectiveNode(ret!);
        await Assert.That(effective).IsNotSameReferenceAs(ret!);
        var metadata = analysis.GetMetadata<SideEffectMetadata>(effective);
        var acceptable = metadata is null
            || (metadata.Effects & (NodeEffect.External | NodeEffect.Throws)) == (NodeEffect.External | NodeEffect.Throws);
        await Assert.That(acceptable).IsTrue();

        static Return? FindReturn(Node node) {
            if (node is Return ret)
                return ret;
            foreach (var child in node.Children) {
                if (child is not null && FindReturn(child) is { } found)
                    return found;
            }
            return null;
        }
    }

    private const string StoredLambdaHardConditionTypes = """
        public class Cell { public int V; public Cell() { this.V = 1; } }
        """;

    [Test]
    [Arguments("var apply = (System.Func<int, int> h) => { var k = h; return k(3); }; return apply((int x) => x + 1);", 4L)]
    [Arguments("var apply = (System.Func<int, int> h) => { var k = (int y) => y; k = h; return k(3); }; return apply((int x) => x + 1);", 4L)]
    [Arguments("var apply = (System.Func<int, int> h) => { var k = h; k = (int y) => y * 10; return k(3); }; return apply((int x) => x + 1);", 30L)]
    [Arguments("var apply = (System.Func<Cell, int> h) => { var k = h; return k(new Cell()); }; return apply((Cell c) => c.V + 1);", 2L)]
    [Arguments("var apply = (System.Func<int> h) => { var k = h; return k(); }; return apply(() => 9);", 9L)]
    [Arguments("var outer = (System.Func<int, int> h) => { var inner = (int y) => { var k = h; return k(y); }; return inner(3); }; return outer((int x) => x + 1);", 4L)]
    [Arguments("var f = (int x) => x + 1; var g = f; f = g; return f(2);", 3L)]
    [Arguments("var f = (int x) => x + 1; var g = (int x) => x * 2; var t = f; f = g; g = t; return f(2);", 4L)]
    [Arguments("var f = (int x) => x + 1; var g = f; var h = g; f = h; return f(2);", 3L)]
    [Arguments("var mk = (int a) => (int b) => a + b; var g = mk(1); var h = g; g = h; return g(2);", 3L)]
    public async Task StoredLambdaHardCondition_MatchesCSharp(string body, long expected) =>
        await AssertSourceAndVm(StoredLambdaHardConditionTypes + "\n" + With(body), expected);

    private const string ParamsConversionTypes = """
        public class Money { public int V; public Money() { } public static Money op_Implicit(int v) { var m = new Money(); m.V = v; return m; } }
        public class Calc { public Calc() { } public int Pm(Money m, params int[] xs) { return m.V + xs.Length; } }
        """;

    [Test]
    [Arguments("return new Calc().Pm(5, 1, 2);", 7L)]
    [Arguments("return new Calc().Pm(5);", 5L)]
    public async Task ParamsCall_FixedUserImplicitConversion_MatchesCSharp(string body, long expected) {
        var source = ParamsConversionTypes + "\n" + With(body);
        var roslynSource = source.Replace(
            "public static Money op_Implicit(int v)",
            "public static implicit operator Money(int v)", StringComparison.Ordinal);
        await AssertSourceAndVm(source, expected, roslynSource);
    }

    private const string UserOperatorCompoundTypes = """
        public class OpOther { public int V; public OpOther() { this.V = 9; } }
        public class OpMu { public int V; public OpMu() { this.V = 5; }
          public static OpOther op_BitwiseOr(OpMu a, OpMu b) { return new OpOther(); }
          public static OpMu op_Explicit(OpOther o) { return new OpMu(); } }
        public class OpHost { public OpMu M; public OpHost() { } }
        """;

    private const string UserOperatorShiftTypes = """
        public class OpByteOther { public int V; public OpByteOther() { this.V = 9; } }
        public class OpShiftMu { public int V; public OpShiftMu() { this.V = 5; }
          public static byte op_LeftShift(OpShiftMu a, int b) { return 7; }
          public static OpShiftMu op_Explicit(byte o) { return new OpShiftMu(); } }
        public class OpShiftHost { public OpShiftMu M; public OpShiftHost() { } }
        """;

    private const string UserOperatorSameType = """
        public class OpSame { public int V; public OpSame() { this.V = 5; }
          public static OpSame op_BitwiseOr(OpSame a, OpSame b) { var r = new OpSame(); r.V = a.V | b.V; return r; } }
        public class OpSameHost { public OpSame M; public OpSameHost() { } }
        """;

    [Test]
    public async Task UserOperatorCompound_ExplicitOnlyResult_IsRefusedAtOwnPosition() =>
        await AssertTypeRefusalAtPosition(UserOperatorCompoundTypes + "\n"
            + With("var h = new OpHost(); h.M = new OpMu(); h.M |= h.M; return h.M.V;"));

    [Test]
    public async Task UserOperatorShiftCompound_ExplicitOnlyByteResult_IsRefusedAtOwnPosition() =>
        await AssertTypeRefusalAtPosition(UserOperatorShiftTypes + "\n"
            + With("var h = new OpShiftHost(); h.M = new OpShiftMu(); h.M <<= 1; return h.M.V;"));

    [Test]
    public async Task UserOperatorCompound_SameTypeResult_MatchesCSharp() {
        var source = UserOperatorSameType + "\n"
            + With("var h = new OpSameHost(); h.M = new OpSame(); h.M.V = 5; h.M |= h.M; return h.M.V;");
        var roslynSource = source.Replace(
            "public static OpSame op_BitwiseOr(OpSame a, OpSame b)",
            "public static OpSame operator |(OpSame a, OpSame b)", StringComparison.Ordinal);
        await AssertSourceAndVm(source, 5L, roslynSource);
    }

    [Test]
    public async Task HandBuiltIsCompound_UnresolvedOperatorResult_IsRefused() =>
        await AssertHandBuiltAssignmentRefused("var q = new Q(); q.B = 1; q.B += 1; return q.B;",
            assignment => assignment.IsCompound,
            assignment => assignment with { Value = new Add(assignment.Destination, new Constant(null)) });

    private static async Task AssertHandBuiltAssignmentRefused(
        string body, Func<Assignment, bool> matches, Func<Assignment, Assignment> rebuild) {
        var unit = CSharpScript.ReadUnit(ReviewTypes + "\n" + With(body));
        var containingType = unit.Types.Single(t => t.Methods?.Any(m => m.Name == "Run") == true);
        var run = containingType.Methods!.Single(m => m.Name == "Run");
        var block = (Block)run.Body!;
        var target = block.Nodes.Select((node, index) => (node, index))
            .Single(item => item.node is Assignment assignment && matches(assignment));
        var original = (Assignment)target.node;
        var rebuilt = rebuild(original);
        var rewrittenBlock = new Block(
            [.. block.Nodes.Select((node, i) => i == target.index ? rebuilt : node)], block.Variables) {
            Location = block.Location,
        };
        var rewrittenRun = run with { Body = rewrittenBlock };
        var rewrittenType = containingType with {
            Methods = [.. containingType.Methods!.Select(m => ReferenceEquals(m, run) ? rewrittenRun : m)],
        };
        var rewrittenUnit = unit with {
            Types = [.. unit.Types.Select(t => ReferenceEquals(t, containingType) ? rewrittenType : t)],
        };
        var analysis = CSharpInterpreter.Analyze(rewrittenUnit);
        var error = analysis.Diagnostics.Single(d =>
            d.Severity == DiagnosticSeverity.Error
            && d.Code == SyntaxTypeCompatibilityAnalyzer.DiagnosticCode);
        await Assert.That(error.Node.Location).IsNotNull();
        var rejected = Assert.Throws<VmCompileRejectedException>(
            () => CSharpInterpreter.Compile(rewrittenRun.Body!, analysis, CompilationMode.Normal));
        await Assert.That(rejected!.Code).IsEqualTo(SyntaxTypeCompatibilityAnalyzer.DiagnosticCode);
        await Assert.That(rejected.At).IsNotNull();
        await Assert.That(rejected.At!.Location).IsNotNull();
    }

    private static async Task AssertRootReturnMatchesRoslyn(string returnType, string body) {
        var source = $"using System;\npublic class RootReturnOps {{ public RootReturnOps() {{ }} public static {returnType} Run() {{ {body} }} }}\n"
            + "public class Xd { public Xd() { } public decimal N() { return 5; } }";
        var assembly = ExportedCSharp.CompileAndLoad(source, "RootReturn" + Guid.NewGuid().ToString("N"));
        var roslyn = assembly.GetType("RootReturnOps")!.GetMethod("Run")!.Invoke(null, null);
        var unit = CSharpScript.ReadUnit(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var run = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Run");
        using var execution = CSharpInterpreter.Execute(CSharpInterpreter.Compile(run.Body!, analysis, CompilationMode.Normal));
        await Assert.That(Convert.ToDecimal(execution.Result.Value)).IsEqualTo(Convert.ToDecimal(roslyn)).Because("VM == Roslyn");
    }

    [Test]
    [Arguments("decimal", "return 5;")]
    [Arguments("decimal", "int i = 5; return i;")]
    [Arguments("decimal", "var f = (int x) => x; return f(5);")]
    [Arguments("decimal", "return new Xd().N();")]
    [Arguments("double", "return 5;")]
    [Arguments("long", "return 5;")]
    [Arguments("int?", "return 5;")]
    public async Task RootDeclaredReturn_MatchesRoslyn(string returnType, string body) =>
        await AssertRootReturnMatchesRoslyn(returnType, body);

    private static async Task AssertSourceAndVm(string source, long expected, string? roslynSource = null) {
        const string Usings = "using System;\n";
        var vmSource = Usings + source;
        var compileSource = Usings + (roslynSource ?? source);
        var assembly = ExportedCSharp.CompileAndLoad(compileSource, "Round12" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        await Assert.That(Convert.ToInt64(method.Invoke(null, null))).IsEqualTo(expected).Because("Roslyn");
        await Assert.That(Convert.ToInt64(RunVm(vmSource))).IsEqualTo(expected).Because("VM");
    }

    private static async Task AssertTypeRefusalAtPosition(string source) {
        var unit = CSharpScript.ReadUnit(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        await Assert.That(errors.Length).IsEqualTo(1);
        await Assert.That(errors[0].Code).IsEqualTo(SyntaxTypeCompatibilityAnalyzer.DiagnosticCode);
        await Assert.That(errors[0].Node.Location).IsNotNull();
        var run = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Run");
        var rejected = Assert.Throws<VmCompileRejectedException>(
            () => CSharpInterpreter.Compile(run.Body!, analysis, CompilationMode.Normal));
        await Assert.That(rejected!.Code).IsEqualTo(SyntaxTypeCompatibilityAnalyzer.DiagnosticCode);
        await Assert.That(rejected.At).IsNotNull();
        await Assert.That(rejected.At!.Location).IsNotNull();
    }

}
