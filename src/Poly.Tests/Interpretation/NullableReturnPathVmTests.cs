using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Grammar;
using Poly.Interpretation;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Generic classes closed over nullable value types and reference types: the VM and
/// the printed C# must agree on field reads/writes, method results, and nullable
/// operations (#1209). Shapes the VM cannot run soundly fail closed with a position.
/// </summary>
public class NullableReturnPathVmTests {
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
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length > 0)
            throw new InvalidOperationException(string.Join("; ", errors.Select(d => d.Message)));
        var printed = new CSharpWriter(analysis).Write(unit);
        var assembly = ExportedCSharp.CompileAndLoad(printed, "NullableGenericPrinted");
        var type = assembly.GetType("Ops") ?? throw new InvalidOperationException("Ops type is missing.");
        var method = type.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("Ops.Run is missing.");
        try {
            return method.Invoke(null, null);
        }
        catch (TargetInvocationException exception) {
            throw exception.InnerException!;
        }
    }

    private static object? NormalizeIntegral(object? value) => value switch {
        sbyte v => (long)v,
        byte v => (long)v,
        short v => (long)v,
        ushort v => (long)v,
        int v => (long)v,
        uint v => (long)v,
        long v => v,
        ulong v => (long)v,
        _ => value
    };

    private static async Task AssertBothSides(string source, object? expected) {
        var vm = NormalizeIntegral(RunVm(source));
        var printed = NormalizeIntegral(RunPrinted(source));
        var wanted = NormalizeIntegral(expected);
        await Assert.That(vm).IsEqualTo(wanted).Because("VM");
        await Assert.That(printed).IsEqualTo(wanted).Because("printed C#");
    }

    private static IReadOnlyList<Diagnostic> Errors(string source) {
        var unit = CSharpLanguage.Read(source);
        return [.. CSharpInterpreter.Analyze(unit).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)];
    }


    private const string Padding = """
                var x0 = (int?)100; var x1 = (int?)101; var x2 = (int?)102;
                var x3 = (int?)103; var x4 = (int?)104; var x5 = (int?)105;
                var x6 = (int?)106; var x7 = (int?)107; var x8 = (int?)108;
        """;

    [Test]
    public async Task NullableComputedProperty_ReadThroughLocal_MatchesCSharp() {
        var source = """
            public class P
            {
                public P() { }
                public int? Prop => 7;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    var n = new P();
                    var p = n.Prop;
                    return p ?? 0;
                }
            }
            """;
        await AssertBothSides(source, 7);
    }

    [Test]
    public async Task NullableInterfaceMethod_ResultThroughLocal_MatchesCSharp() {
        var source = """
            public interface IG
            {
                int? Get();
            }

            public class G : IG
            {
                public G() { }
                public int? Get() { return 7; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    IG g = new G();
                    var p = g.Get();
                    return p ?? 0;
                }
            }
            """;
        await AssertBothSides(source, 7);
    }

    [Test]
    public async Task NullableMethod_InterfaceCallBeforeDirectCall_DirectResultMatchesCSharp() {
        var source = """
            public interface IG
            {
                int? Get();
            }

            public class G : IG
            {
                public G() { }
                public int? Get() { return 7; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    IG g = new G();
                    var a = g.Get();
                    var d = new G();
                    var b = d.Get();
                    return b ?? 0;
                }
            }
            """;
        await AssertBothSides(source, 7);
    }

    [Test]
    public async Task NullableComputedProperty_PlusOneInLocal_MatchesCSharp() {
        var source = """
            public class P
            {
                public P() { }
                public int? Prop => 7;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    var n = new P();
                    var p = n.Prop + 1;
                    return p ?? 0;
                }
            }
            """;
        await AssertBothSides(source, 8);
    }

    [Test]
    public async Task NonGenericNullablePropertyInGenericClass_MatchesCSharp() {
        var source = """
            public class GB<T>
            {
                public GB() { }
                public int? Count => 7;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    var b = new GB<string>();
                    var c = b.Count;
                    return c ?? 0;
                }
            }
            """;
        await AssertBothSides(source, 7);
    }

    [Test]
    public async Task NullableMethod_DirectCallBeforeInterfaceCall_BothMatchCSharp() {
        var source = """
            public interface IG
            {
                int? Get();
            }

            public class G : IG
            {
                public G() { }
                public int? Get() { return 7; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    IG g = new G();
                    var d = new G();
                    var b = d.Get();
                    var a = g.Get();
                    return (b ?? 0) + (a ?? 0);
                }
            }
            """;
        await AssertBothSides(source, 14);
    }


    [Test]
    public async Task GenericInterfaceOverNullable_NonGenericImplementerLiteral_MatchesCSharp() {
        var source = """
            public interface IGet<T>
            {
                T Get();
            }

            public class GI : IGet<int?>
            {
                public GI() { }
                public int? Get() { return 7; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    IGet<int?> g = new GI();
                    var v = g.Get();
                    return v ?? 0;
                }
            }
            """;
        await AssertBothSides(source, 7);
    }

    [Test]
    public async Task GenericInterfaceOverNullableDouble_NonGenericImplementerLiteral_MatchesCSharp() {
        var source = """
            public interface IGet<T>
            {
                T Get();
            }

            public class GD : IGet<double?>
            {
                public GD() { }
                public double? Get() { return 3.5; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    IGet<double?> g = new GD();
                    var v = g.Get();
                    return (int)((v ?? 0.0) * 2);
                }
            }
            """;
        await AssertBothSides(source, 7);
    }

    [Test]
    public async Task GenericInterfaceOverNullable_NonGenericImplementer_PlusOneMatchesCSharp() {
        var source = """
            public interface IGet<T>
            {
                T Get();
            }

            public class GI : IGet<int?>
            {
                public GI() { }
                public int? Get() { return 7; }
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
            """ + Padding + """
                    IGet<int?> g = new GI();
                    var v = g.Get();
                    return (v ?? 0) + 1;
                }
            }
            """;
        await AssertBothSides(source, 8);
    }

}
