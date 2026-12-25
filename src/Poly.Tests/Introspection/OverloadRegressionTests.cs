using Poly.Extensions.CSharp;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Introspection;

public class OverloadRegressionTests {
    private static ITypeDefinition Clr(Type type) => ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(type);

    // F1
    [Test]
    [Arguments("byte a = 7; new System.Decimal(a)", "7")]
    [Arguments("ushort a = 7; new System.Decimal(a)", "7")]
    [Arguments("char a = 'c'; new System.Decimal(a)", "99")]
    public async Task Constructor_SignedAndUnsignedTargets_BindsSigned_AsCSharp(string source, string expected) {
        var run = CSharpScript.Run(source);
        await Assert.That(run.Success).IsTrue().Because(string.Join(" | ", run.Diagnostics));
        await Assert.That(run.Value).IsEqualTo(expected);
    }

    // F2
    [Test]
    [Arguments("ulong a = 7; System.Math.Max(a, 5)", "7")]
    [Arguments("ulong a = 7; System.Math.Min(5, a)", "5")]
    [Arguments("ulong a = 7; System.Math.Clamp(a, 1, 9)", "7")]
    public async Task Method_ConstantArgumentBesideUInt64_IsNotAmbiguous_AsCSharp(string source, string expected) {
        var run = CSharpScript.Run(source);
        await Assert.That(run.Success).IsTrue().Because(string.Join(" | ", run.Diagnostics));
        await Assert.That(run.Value).IsEqualTo(expected);
    }

    // F3
    [Test]
    [Arguments("long?", "ulong?", "uint")]
    [Arguments("int?", "uint?", "byte")]
    [Arguments("long?", "ulong", "uint")]
    [Arguments("long", "ulong?", "uint")]
    public async Task Method_NullableSignedAndUnsignedTargets_IsNotAmbiguous_AsCSharp(string signed, string unsigned, string argument) {
        var unit = CSharpScript.ReadUnit($$"""
            public class T {
                public T() { }
                public string M({{signed}} x) => "signed";
                public string M({{unsigned}} x) => "unsigned";
                public string Run() { {{argument}} a = 7; return this.M(a); }
            }
            """);
        var errors = CSharpInterpreter.Analyze(unit).Diagnostics
            .Where(static d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
            .Select(static d => $"{d.Code}:{d.Message}").ToArray();
        await Assert.That(errors).IsEmpty();
    }

    // F4
    [Test]
    public async Task StringConcat_ListOfString_StillRuns() {
        var run = CSharpScript.Run("var a = new System.Collections.Generic.List<string>(); a.Add(\"x\"); a.Add(\"y\"); System.String.Concat(a)");
        await Assert.That(run.Success).IsTrue().Because(string.Join(" | ", run.Diagnostics));
        await Assert.That(run.Value).IsEqualTo("\"xy\"");
    }

    // S4: a module overload set with a constant-converted candidate competes as C# does.
    [Test]
    public async Task ConstantArgument_ModuleOverloads_UInt64VersusDecimal_BindsUInt64_AsCSharp() {
        const string source = """
            public class Ops {
                public Ops() { }
                public string M(ulong x) => "ulong";
                public string M(decimal x) => "decimal";
                public string Run() { return this.M(5); }
            }
            new Ops().Run();
            """;
        await Assert.That(CSharpCallOracle.ChosenExpression([typeof(ulong), typeof(decimal)], "5")).IsEqualTo("ulong");
        var run = CSharpScript.Run(source);
        await Assert.That(run.Success).IsTrue().Because(string.Join(" | ", run.Diagnostics));
        await Assert.That(run.Value).IsEqualTo("\"ulong\"");
    }

    [Test]
    public async Task AmbiguousConstructor_ReportsOnlyCS0121() {
        const string source = """
            public class T {
                public T(decimal x) { }
                public T(double x) { }
            }
            public class H {
                public H() { }
                public void Run() { long x = 7; var t = new T(x); }
            }
            """;
        var unit = CSharpScript.ReadUnit(source);
        var errors = CSharpInterpreter.Analyze(unit).Diagnostics
            .Where(static d => d.Severity == Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error)
            .Select(static d => d.Code!).ToArray();
        await Assert.That(errors).IsEquivalentTo(new[] { "CS0121" });
    }

    [Test]
    [Arguments("new H().L(5)", "1")]
    [Arguments("new H().N(5)", "1")]
    public async Task ParamsOverloads_NativeSignedAndUnsigned_WithConstant_BindsSigned(string expression, string expected) {
        const string types = """
            public class H {
                public H() { }
                public int L(long x, params int[] r) => 1;
                public int L(System.UIntPtr x, params int[] r) => 2;
                public int N(System.IntPtr x, params int[] r) => 1;
                public int N(System.UIntPtr x, params int[] r) => 2;
            }
            """;
        var run = CSharpScript.Run(types + "\n" + expression + ";");
        await Assert.That(run.Success).IsTrue().Because(string.Join(" | ", run.Diagnostics));
        await Assert.That(run.Value).IsEqualTo(expected);
    }

    [Test]
    public async Task Constructor_NativeSignedAndUnsigned_WithConstant_BindsSigned() {
        const string source = """
            public class C {
                public int V;
                public C(long x, params int[] r) { this.V = 1; }
                public C(System.UIntPtr x, params int[] r) { this.V = 2; }
            }
            new C(5).V;
            """;
        var run = CSharpScript.Run(source);
        await Assert.That(run.Success).IsTrue().Because(string.Join(" | ", run.Diagnostics));
        await Assert.That(run.Value).IsEqualTo("1");
    }

    // S5: Roslyn oracle grid over signed/unsigned, nullable, constant and constructor targets.
    [Test]
    public async Task SignedUnsignedAndNullableGrid_MatchesRoslyn() {
        (Type[] Parameters, Type Argument, string Expected)[] rows = [
            ([typeof(long), typeof(ulong)], typeof(uint), "long"),
            ([typeof(int), typeof(uint)], typeof(ushort), "int"),
            ([typeof(long?), typeof(ulong?)], typeof(uint), "long?"),
            ([typeof(int?), typeof(uint?)], typeof(byte), "int?"),
            ([typeof(long?), typeof(ulong)], typeof(uint), "long?"),
            ([typeof(long), typeof(ulong?)], typeof(uint), "long"),
        ];
        foreach (var (parameters, argument, expected) in rows) {
            await Assert.That(CSharpCallOracle.Chosen(parameters, argument)).IsEqualTo(expected);
            var comparison = ((ITypeSystem)CSharpTypeSystem.Shared)
                .CompareConversionTargets(Clr(parameters[0]), Clr(parameters[1]));
            await Assert.That(comparison).IsGreaterThan(0)
                .Because($"{parameters[0].Name} is better than {parameters[1].Name} for {argument.Name}");
        }
        foreach (var (signed, unsigned) in new (Type, Type)[] {
            (typeof(nint), typeof(nuint)),
            (typeof(nint?), typeof(nuint?)),
        }) {
            var comparison = ((ITypeSystem)CSharpTypeSystem.Shared)
                .CompareConversionTargets(Clr(signed), Clr(unsigned));
            await Assert.That(comparison).IsGreaterThan(0)
                .Because($"{signed.Name} is better than {unsigned.Name}");
        }
        await Assert.That(CSharpCallOracle.ChosenExpression([typeof(ulong), typeof(decimal)], "5")).IsEqualTo("ulong");
        foreach (var argument in new[] { typeof(byte), typeof(ushort), typeof(char) })
            await Assert.That(CSharpCallOracle.ChosenConstructor(typeof(decimal), argument)).IsEqualTo("int");
    }
}
