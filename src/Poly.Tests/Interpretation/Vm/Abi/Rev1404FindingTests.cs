using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation.Vm.Abi;

public class Rev1404FindingTests {
    private const string Types = """
        public class H {
            public H() { }
            public int L(long x, params int[] r) => 1; public int L(System.UIntPtr x, params int[] r) => 2;
            public int N(System.IntPtr x, params int[] r) => 1; public int N(System.UIntPtr x, params int[] r) => 2;
            public int P(long? x, params int[] r) => 1; public int P(System.UIntPtr? x, params int[] r) => 2;
            public int Q(System.IntPtr? x, params int[] r) => 1; public int Q(System.UIntPtr? x, params int[] r) => 2;
        }
        public class C {
            public int V;
            public C(long x, params int[] r) { this.V = 1; } public C(System.UIntPtr x, params int[] r) { this.V = 2; }
        }
        """;

    private static string Source(string body) =>
        Types + "\npublic class Ops { public Ops() { } public static int Run() { " + body + " } }";

    private static object? RunVm(string source) {
        var unit = CSharpScript.ReadUnit(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length > 0) throw new InvalidOperationException(string.Join("; ", errors.Select(d => d.Message)));
        var run = unit.Types.SelectMany(t => t.Methods ?? []).Single(m => m.Name == "Run");
        using var execution = CSharpInterpreter.Execute(CSharpInterpreter.Compile(run.Body!, analysis, CompilationMode.Normal));
        return execution.Result.Value;
    }

    private static async Task AssertMatchesRoslyn(string body, long expected) {
        var source = Source(body);
        var assembly = ExportedCSharp.CompileAndLoad(source, "Rev" + Guid.NewGuid().ToString("N"));
        var method = assembly.GetType("Ops")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        await Assert.That(Convert.ToInt64(method.Invoke(null, null))).IsEqualTo(expected).Because("Roslyn");
        await Assert.That(Convert.ToInt64(RunVm(source))).IsEqualTo(expected).Because("VM");
    }

    // F2
    [Test]
    [Arguments("return new H().L(5);")]
    [Arguments("return new H().N(5);")]
    [Arguments("return new H().P(5);")]
    [Arguments("return new H().Q(5);")]
    [Arguments("return new C(5).V;")]
    public async Task ConstantInt_SignedVersusNUIntParamsOverloads_PicksSigned(string body) =>
        await AssertMatchesRoslyn(body, 1);

    // F3
    [Test]
    [Arguments("System.UIntPtr? n = null; System.UIntPtr m = n ?? 5; return (int)m;")]
    [Arguments("System.UIntPtr? n = null; n ??= 5; return (int)n.Value;")]
    [Arguments("bool b = false; System.UIntPtr? n = b ? null : 5; return (int)n.Value;")]
    public async Task ConstantInt_InNullableNUIntCoalesceOrConditional_Runs(string body) =>
        await AssertMatchesRoslyn(body, 5);

    // control
    [Test]
    [Arguments("ulong? n = null; ulong m = n ?? 5; return (int)m;")]
    [Arguments("ulong? n = null; n ??= 5; return (int)n.Value;")]
    [Arguments("bool b = false; ulong? n = b ? null : 5; return (int)n.Value;")]
    [Arguments("System.IntPtr? n = null; System.IntPtr m = n ?? 5; return (int)m;")]
    [Arguments("bool b = false; System.IntPtr? n = b ? null : 5; return (int)n.Value;")]
    [Arguments("uint? n = null; uint m = n ?? 5; return (int)m;")]
    [Arguments("uint c = 5; System.UIntPtr? n = null; System.UIntPtr m = n ?? c; return (int)m;")]
    public async Task Control(string body) => await AssertMatchesRoslyn(body, 5);

    [Test]
    [Arguments("bool b = true; ulong n = b ? 5 : 6; return (int)n;")]
    public async Task ControlConditionalAccepted(string body) => await Assert.That(Convert.ToInt64(RunVm(Source(body)))).IsEqualTo(5);
}
