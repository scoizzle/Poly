using System.Reflection;

using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Issue #1210: C# member lookup reduces applicable candidate methods to the most
/// derived declaring types (§12.8.10.2), so a derived-class applicable overload
/// beats a base-class overload even when the base overload converts better.
/// </summary>
public class DerivedOverloadResolutionVmTests {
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
        var assembly = ExportedCSharp.CompileAndLoad(printed, "DerivedOverloadPrinted");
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

    private static async Task AssertVm(string source, object? expected) {
        var vm = RunVm(source);
        await Assert.That(vm).IsEqualTo(expected).Because("VM");
    }

    [Test]
    public async Task DerivedObjectOverload_ApplicableForInt_BeatsBaseIntOverload_OnBothSides() {
        const string source = """
            public class B
            {
                public B()
                {
                }
                public string M(int x)
                {
                    return "B.M(int)";
                }
            }

            public class D : B
            {
                public D()
                {
                }
                public string M(object x)
                {
                    return "D.M(object)";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    return new D().M(1);
                }
            }
            """;
        await AssertBothSides(source, "D.M(object)");
    }

    [Test]
    public async Task OverrideOfGrandparentMethod_ThroughClassThatDoesNotRedeclareIt_IsAttributedToGrandparent_OnVm() {
        // Roslyn, with A's methods virtual: new D().M(1) binds A.M(int).
        const string source = """
            public class A
            {
                public A() { }
                public string M(int x) { return "A.M(int)"; }
                public string M(long x) { return "A.M(long)"; }
            }
            public class B : A
            {
                public B() { }
            }
            public class D : B
            {
                public D() { }
                public override string M(long x) { return "D.M(long)"; }
            }
            public class Ops
            {
                public Ops() { }
                public static string Run() { return new D().M(1); }
            }
            """;
        await AssertVm(source, "A.M(int)");
    }

    [Test]
    public async Task OverrideChainDeeperThan64Levels_IsAttributedToOriginalDeclaration_OnVm() {
        // Roslyn, with L0's methods virtual: new L65().M(1) binds L0.M(int) at any depth.
        var source = new System.Text.StringBuilder();
        source.AppendLine("public class L0 { public L0() { } public string M(int x) { return \"L0.M(int)\"; } public string M(long x) { return \"L0.M(long)\"; } }");
        for (var i = 1; i <= 65; i++)
            source.AppendLine($"public class L{i} : L{i - 1} {{ public L{i}() {{ }} public override string M(long x) {{ return \"L{i}.M(long)\"; }} }}");
        source.AppendLine("public class Ops { public Ops() { } public static string Run() { return new L65().M(1); } }");
        await AssertVm(source.ToString(), "L0.M(int)");
    }

    [Test]
    public async Task OverrideChain_EachOverrideAttributedToItsOriginalDeclaration_OnVm() {
        // Roslyn, with A's methods virtual: new D().M(1) binds B's override of A.M(int).
        const string source = """
            public class A
            {
                public A() { }
                public string M(int x) { return "A.M(int)"; }
                public string M(long x) { return "A.M(long)"; }
            }
            public class B : A
            {
                public B() { }
                public override string M(int x) { return "B.M(int)"; }
            }
            public class D : B
            {
                public D() { }
                public override string M(long x) { return "D.M(long)"; }
            }
            public class Ops
            {
                public Ops() { }
                public static string Run() { return new D().M(1); }
            }
            """;
        await AssertVm(source, "B.M(int)");
    }

    [Test]
    public async Task DerivedOverride_AttributedToBaseDeclaringType_AndDerivedObjectOverloadWins_OnVm() {
        // The Poly C# reader has no `virtual` modifier, so the printed side cannot be
        // compiled by Roslyn for this shape; the expected binding was verified against
        // Roslyn with B.M(int) virtual (D.M(object) wins).
        const string source = """
            public class B
            {
                public B()
                {
                }
                public string M(int x)
                {
                    return "B.M(int)";
                }
            }

            public class D : B
            {
                public D()
                {
                }
                public override string M(int x)
                {
                    return "D.M(int)";
                }

                public string M(object x)
                {
                    return "D.M(object)";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    return new D().M(1);
                }
            }
            """;
        await AssertVm(source, "D.M(object)");
    }

    [Test]
    public async Task DerivedSameSignatureMethod_HidesBaseMethod_ForDerivedReceiver_OnBothSides() {
        const string source = """
            public class B
            {
                public B()
                {
                }
                public string M(int x)
                {
                    return "B.M(int)";
                }
            }

            public class D : B
            {
                public D()
                {
                }
                public string M(int x)
                {
                    return "D.M(int)";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    return new D().M(1);
                }
            }
            """;
        await AssertBothSides(source, "D.M(int)");
    }

    [Test]
    public async Task BaseTypedReceiver_BindsBaseMethod_NotDerivedApplicableOverload_OnBothSides() {
        const string source = """
            public class B
            {
                public B()
                {
                }
                public string M(int x)
                {
                    return "B.M(int)";
                }
            }

            public class D : B
            {
                public D()
                {
                }
                public string M(object x)
                {
                    return "D.M(object)";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    B b = new D();
                    return b.M(1);
                }
            }
            """;
        await AssertBothSides(source, "B.M(int)");
    }

    [Test]
    public async Task BaseTypedReceiver_HidingSameSignature_BindsBaseMethod_OnBothSides() {
        const string source = """
            public class B
            {
                public B()
                {
                }
                public string M(int x)
                {
                    return "B.M(int)";
                }
            }

            public class D : B
            {
                public D()
                {
                }
                public string M(int x)
                {
                    return "D.M(int)";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    B b = new D();
                    return b.M(1);
                }
            }
            """;
        await AssertBothSides(source, "B.M(int)");
    }

    [Test]
    public async Task DerivedNotApplicable_FallsBackToBaseOverload_OnBothSides() {
        const string source = """
            public class B
            {
                public B()
                {
                }
                public string M(int x)
                {
                    return "B.M(int)";
                }
            }

            public class D : B
            {
                public D()
                {
                }
                public string M(string x)
                {
                    return "D.M(string)";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    var d = new D();
                    return string.Concat(d.M(1), "|", d.M("s"));
                }
            }
            """;
        await AssertBothSides(source, "B.M(int)|D.M(string)");
    }

    [Test]
    public async Task MultiLevel_MiddleDerivedApplicableBeatsBase_OnBothSides() {
        const string source = """
            public class A
            {
                public A()
                {
                }
                public string M(int x)
                {
                    return "A.M(int)";
                }
            }

            public class B : A
            {
                public B()
                {
                }
                public string M(object x)
                {
                    return "B.M(object)";
                }
            }

            public class D : B
            {
                public D()
                {
                }
                public string M(string x)
                {
                    return "D.M(string)";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    return new D().M(1);
                }
            }
            """;
        await AssertBothSides(source, "B.M(object)");
    }

    [Test]
    public async Task GenericBase_SubstitutedParameterOverload_BeatenByDerivedApplicable_OnBothSides() {
        const string source = """
            public class B<T>
            {
                public B()
                {
                }
                public string M(T x)
                {
                    return "B<T>.M(T)";
                }
            }

            public class D : B<int>
            {
                public D()
                {
                }
                public string M(object x)
                {
                    return "D.M(object)";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    return new D().M(1);
                }
            }
            """;
        await AssertBothSides(source, "D.M(object)");
    }

    [Test]
    public async Task GenericBase_WhenDerivedNotApplicable_UsesSubstitutedBaseOverload_OnBothSides() {
        const string source = """
            public class B<T>
            {
                public B()
                {
                }
                public string M(T x)
                {
                    return "B<T>.M(T)";
                }
            }

            public class D : B<int>
            {
                public D()
                {
                }
                public string M(string x)
                {
                    return "D.M(string)";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    return new D().M(1);
                }
            }
            """;
        await AssertBothSides(source, "B<T>.M(T)");
    }

    [Test]
    public async Task DerivedParams_ApplicableExpanded_BeatsBaseExactOverload_OnBothSides() {
        const string source = """
            public class B
            {
                public B()
                {
                }
                public string M(int x)
                {
                    return "B.M(int)";
                }
            }

            public class D : B
            {
                public D()
                {
                }
                public string M(params int[] xs)
                {
                    return "D.M(params int[])";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    return new D().M(1);
                }
            }
            """;
        await AssertBothSides(source, "D.M(params int[])");
    }

    [Test]
    public async Task BaseParams_FallsBackWhenDerivedOverloadNotApplicable_OnBothSides() {
        const string source = """
            public class B
            {
                public B()
                {
                }
                public string M(params int[] xs)
                {
                    return "B.M(params int[])";
                }
            }

            public class D : B
            {
                public D()
                {
                }
                public string M(int x)
                {
                    return "D.M(int)";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    var d = new D();
                    return string.Concat(d.M(1), "|", d.M(1, 2));
                }
            }
            """;
        await AssertBothSides(source, "D.M(int)|B.M(params int[])");
    }

    [Test]
    public async Task DerivedOptionalParameter_Applicable_BeatsBaseExactOverload_OnBothSides() {
        const string source = """
            public class B
            {
                public B()
                {
                }
                public string M(int x)
                {
                    return "B.M(int)";
                }
            }

            public class D : B
            {
                public D()
                {
                }
                public string M(long x, int y = 0)
                {
                    return "D.M(long, int = 0)";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    return new D().M(1);
                }
            }
            """;
        await AssertBothSides(source, "D.M(long, int = 0)");
    }

}