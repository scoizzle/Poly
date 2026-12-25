using System.Reflection;

using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Vm;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Interpretation;

/// <summary>
/// End-to-end overload-resolution invariants through the C# reader, analyzer, VM and printed C#
/// (whenever the printed subset can express the shape). The focused scorer tests stay in
/// <c>OverloadScoringTests</c>; these drive every affected path through the user surfaces.
/// </summary>
public class OverloadResolutionIntegrationVmTests {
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
        var assembly = ExportedCSharp.CompileAndLoad(printed, "OverloadIntegration" + Guid.NewGuid().ToString("N"));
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

    private static async Task AssertBothSides(string source, object? expected) {
        var vm = RunVm(source);
        var printed = RunPrinted(source);
        await Assert.That(vm).IsEqualTo(expected).Because("VM");
        await Assert.That(printed).IsEqualTo(expected).Because("printed C#");
    }

    [Test]
    public async Task BetterConversionTarget_AndNullableBoxing_RunOnBothSides() {
        const string source = """
            public class Host
            {
                public Host()
                {
                }

                public string M(uint? x) => "uint?";
                public string M(long x) => "long";
                public string N(int? x) => "int?";
                public string N(System.IComparable x) => "IComparable";
                public string S(long? x) => "long?";
                public string S(ulong? x) => "ulong?";
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    byte b = 7;
                    int i = 7;
                    uint u = 7U;
                    var host = new Host();
                    return host.M(b) + "|" + host.N(i) + "|" + host.S(u);
                }
            }
            """;
        await AssertBothSides(source, "long|int?|long?");
    }

    [Test]
    public async Task ClrAccessibility_OpenGenerics_ByRefNull_AndNullableBoxing_RunOnBothSides() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    System.ArgumentNullException.ThrowIfNull(0);
                    byte b = 0;
                    System.ArgumentNullException.ThrowIfNull(b);
                    var line = new System.Text.StringBuilder();
                    line.AppendLine(null);
                    var seconds = (long)System.TimeSpan.FromMicroseconds(5000000UL).TotalSeconds;
                    return line.Length.ToString() + "|" + seconds.ToString();
                }
            }
            """;
        await AssertBothSides(source, "1|5");
    }

    [Test]
    public async Task ParamsConstructors_WithNullLiteralsAndConstantTies_RunOnBothSides() {
        const string source = """
            public class P
            {
                public int V;
                public P(string s, params int[] r) { this.V = r.Length; }
            }

            public class O
            {
                public int V;
                public O(params object[] r) { this.V = r.Length; }
            }

            public class LongOverObject
            {
                public int V;
                public LongOverObject(string s, object o) { this.V = 1; }
                public LongOverObject(string s, long l) { this.V = 2; }
            }

            public class StringOverObject
            {
                public int V;
                public StringOverObject(object o) { this.V = 1; }
                public StringOverObject(string s) { this.V = 2; }
            }

            public record R(string S, params int[] N);

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    return new P(null, 1, 2).V.ToString() + "|" + new P(null).V.ToString()
                        + "|" + new O(null, 1).V.ToString()
                        + "|" + new LongOverObject(null, 5).V.ToString()
                        + "|" + new StringOverObject(null).V.ToString()
                        + "|" + new R(null, 1, 2).N.Length.ToString();
                }
            }
            """;
        await AssertBothSides(source, "2|0|2|2|2|2");
    }

    [Test]
    public async Task IndexerOverloads_TieBreakAndNullableBoxing_ResolveAndPrint() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    var signed = new Poly.Tests.Interpretation.SignedNullableIndexerHost();
                    byte b = 7;
                    var nullable = new Poly.Tests.Interpretation.NullableComparableIndexerHost();
                    int i = 7;
                    return signed[b] + "|" + nullable[i];
                }
            }
            """;
        var unit = CSharpScript.ReadUnit(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        await Assert.That(errors).IsEmpty().Because(string.Join(" | ", errors.Select(d => d.Message)));
        var accesses = Walk(unit).OfType<IndexAccess>().ToArray();
        await Assert.That(accesses.Length).IsEqualTo(2);
        var signedParameter = (analysis.GetResolvedMember(accesses[0]) as ITypeProperty)?.Parameters.Single()
            .ParameterTypeDefinition.GetRuntimeType();
        var nullableParameter = (analysis.GetResolvedMember(accesses[1]) as ITypeProperty)?.Parameters.Single()
            .ParameterTypeDefinition.GetRuntimeType();
        await Assert.That(signedParameter).IsEqualTo(typeof(long));
        await Assert.That(nullableParameter).IsEqualTo(typeof(int?));
        // The VM has no custom CLR indexer read path; the printed C# still compiles and runs.
        await Assert.That(RunPrinted(source)).IsEqualTo("long|int?");
    }

    private static IEnumerable<Node> Walk(Node root) => root.Children.SelectMany(Walk).Prepend(root);

    [Test]
    public async Task ModuleOverloads_WithConstantCandidate_RunOnBothSides() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(ulong x) => "ulong";
                public string M(decimal x) => "decimal";

                public static string Run() => new Ops().M(5);
            }
            """;
        await AssertBothSides(source, "ulong");
    }

    [Test]
    public async Task AmbiguousClrIndexer_ReportsPositionedCS0121() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public static long Run()
                {
                    long x = 7;
                    var host = new Poly.Tests.Interpretation.AmbiguousIndexerHost();
                    return host[x].Length;
                }
            }
            """;
        var unit = CSharpScript.ReadUnit(source);
        var errors = CSharpInterpreter.Analyze(unit).Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        await Assert.That(errors.Length).IsEqualTo(1)
            .Because(string.Join(" | ", errors.Select(d => $"{d.Code}:{d.Message}")));
        await Assert.That(errors[0].Code).IsEqualTo("CS0121");
        await Assert.That(errors[0].Node).IsTypeOf<IndexAccess>();
    }

    [Test]
    public async Task NullLiteralPointerAndObjectOverloads_ReportPositionedCS0121_NeverRawException() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public static long Run()
                {
                    System.ArgumentNullException.ThrowIfNull(null);
                    return 0;
                }
            }

            new Ops().Run();
            """;
        var unit = CSharpScript.ReadUnit(source);
        var errors = CSharpInterpreter.Analyze(unit).Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        await Assert.That(errors.Length).IsEqualTo(1)
            .Because(string.Join(" | ", errors.Select(d => $"{d.Code}:{d.Message}")));
        await Assert.That(errors[0].Code).IsEqualTo("CS0121");
        await Assert.That(errors[0].Node).IsTypeOf<Invoke>();
        var run = CSharpScript.Run(source);
        await Assert.That(run.Success).IsFalse();
        await Assert.That(run.Diagnostics.Any(d => d.Contains("CS0121", StringComparison.Ordinal))).IsTrue()
            .Because(string.Join(" | ", run.Diagnostics));
        await Assert.That(run.Diagnostics.Any(d => d.Contains("ArgumentException", StringComparison.Ordinal))).IsFalse()
            .Because(string.Join(" | ", run.Diagnostics));
    }
}

public sealed class SignedNullableIndexerHost {
    public string this[uint? x] => "uint?";
    public string this[long x] => "long";
}

public sealed class NullableComparableIndexerHost {
    public string this[int? x] => "int?";
    public string this[System.IComparable x] => "IComparable";
}

public sealed class AmbiguousIndexerHost {
    public string this[decimal x] => "decimal";
    public string this[double x] => "double";
}
