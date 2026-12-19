using System.Reflection;

using ParameterModifier = Poly.AbstractSyntax.Nodes.ParameterModifier;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Grammar;
using Poly.Interpretation;
using Poly.Interpretation.Vm;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Slice 16b3: <c>out</c>, <c>params</c> and parameter attributes through the C# reader/writer,
/// analysis and the VM, with the printed C# as the second side.
/// </summary>
public class ParameterModifiersVmTests {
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
        var assembly = ExportedCSharp.CompileAndLoad(printed, "ParameterModifierPrinted");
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

    private static string Printed(string source) {
        var unit = CSharpLanguage.Read(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length > 0)
            throw new InvalidOperationException(string.Join("; ", errors.Select(d => d.Message)));
        return new CSharpWriter(analysis).Write(unit);
    }

    private static async Task AssertBothSides(string source, object? expected) {
        var vm = RunVm(source);
        var printed = RunPrinted(source);
        await Assert.That(vm).IsEqualTo(expected).Because("VM");
        await Assert.That(printed).IsEqualTo(expected).Because("printed C#");
    }

    private static IReadOnlyList<Diagnostic> Errors(string source) {
        var unit = CSharpLanguage.Read(source);
        return [.. CSharpInterpreter.Analyze(unit).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)];
    }

    private static async Task AssertVmPositionedRefusal(Node root) {
        var analysis = CSharpInterpreter.Analyze(root);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        await Assert.That(errors).IsNotEmpty().Because(root.ToString());
        await Assert.That(errors.All(d => d.Node is not null)).IsTrue();
        var exception = Assert.Throws<VmCompileRejectedException>(() => CSharpInterpreter.Compile(root));
        await Assert.That(exception!.At).IsNotNull();
    }

    // ── out: real by-reference semantics on both sides ───────────────────

    private const string OutOps = """
        public class Ops
        {
            public Ops()
            {
            }

            public void SetTo(out int value)
            {
                value = 42;
            }

            public bool TryGet(int seed, out int value)
            {
                value = seed + 1;
                return true;
            }

            public bool AssignThenRead(out int value)
            {
                value = 9;
                return value == 9;
            }

            public long FromExistingLocal()
            {
                var x = 0;
                this.SetTo(out x);
                return x;
            }

            public long FromOutVar()
            {
                this.SetTo(out var x);
                return x;
            }

            public long FromOutTyped()
            {
                this.SetTo(out int x);
                return x;
            }

            public long FromExistingParameter(int p)
            {
                this.SetTo(out p);
                return p;
            }

            public long FromTryGet()
            {
                this.TryGet(5, out var x);
                return x;
            }

            public static string Run()
            {
                var ops = new Ops();
                var ok = ops.AssignThenRead(out var read);
                ops.TryGet(5, out var value);
                return string.Concat(ok, ":", read, ":", value, ":", ops.FromExistingLocal(), ":",
                    ops.FromOutVar(), ":", ops.FromOutTyped(), ":", ops.FromExistingParameter(1), ":", ops.FromTryGet());
            }
        }
        """;

    [Test]
    public async Task Out_WritesCallerLocalAndParameter_AndDeclarationForms_OnBothSides() {
        await AssertBothSides(OutOps, "True:9:6:42:42:42:42:6");
    }

    [Test]
    public async Task Out_DefiniteAssignment_EveryReturnPath_GivesIterativeValues() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public int Pick(bool flag, out int value)
                {
                    if (flag)
                    {
                        value = 1;
                    }
                    else
                    {
                        value = 2;
                    }
                    return value;
                }

                public static string Run()
                {
                    var ops = new Ops();
                    var a = ops.Pick(true, out var x);
                    var b = ops.Pick(false, out var y);
                    return string.Concat(a, ":", x, ":", b, ":", y);
                }
            }
            """;
        await AssertBothSides(source, "1:1:2:2");
    }

    [Test]
    public async Task OutParameter_MissingOnReturnPath_IsPositionedCS0177() {
        const string source = """
            public class Ops
            {
                public static void Bad(bool flag, out int value)
                {
                    if (flag)
                    {
                        value = 1;
                    }
                }

                public static long Run() => 0;
            }
            """;
        var errors = Errors(source);
        var diagnostic = errors.Single(d => d.Code == "CS0177");
        await Assert.That(diagnostic.Node).IsTypeOf<Parameter>();
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Error);
        var unit = CSharpLanguage.Read(source);
        var exception = Assert.Throws<VmCompileRejectedException>(() => CSharpInterpreter.Compile(unit));
        await Assert.That(exception!.At).IsNotNull();
        await Assert.That(exception.Code).IsEqualTo("CS0177");
    }

    [Test]
    public async Task OutParameter_ThrowPath_NeedsNoAssignment() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public void Throws(out int value)
                {
                    throw new System.InvalidOperationException();
                }

                public static string Run()
                {
                    var ops = new Ops();
                    try
                    {
                        ops.Throws(out var x);
                    }
                    catch (System.InvalidOperationException)
                    {
                        return "threw";
                    }
                    return "no";
                }
            }
            """;
        await AssertBothSides(source, "threw");
    }

    [Test]
    public async Task OutToField_OrArrayElement_IsRefusedPositioned() {
        foreach (var source in new[] {
            "public class Ops { long F; void M() { F(out this.F); } long Run() => 0; }",
            "public class Ops { long[] A = new long[1]; void M() { F(out A[0]); } long Run() => 0; }",
        }) {
            var exception = Assert.Throws<FormatException>(() => CSharpLanguage.Read(source));
            await Assert.That(exception).IsTypeOf<GrammarException>();
            var grammar = (GrammarException)exception!;
            await Assert.That(grammar.Line).IsGreaterThan(0);
            await Assert.That(grammar.Column).IsGreaterThan(0);
        }

        var memberTarget = new Invoke(
            new Member(new ThisReference(), "SetTo"),
            new Member(new Variable("f") { IsOut = true }, "X"));
        var indexTarget = new Invoke(
            new Member(new ThisReference(), "SetTo"),
            new IndexAccess(new Variable("a") { IsOut = true }, new Constant(0L)));
        foreach (var argument in new Node[] { memberTarget, indexTarget }) {
            var setTo = new MethodDefinitionNode("SetTo", new TypeReference("void"),
                [new Parameter("value", TypeReference.To(typeof(int))) { IsOut = true }], new Block([]));
            var caller = new MethodDefinitionNode("Run", new TypeReference("void"), [],
                new Block([argument]));
            var type = new TypeDefinitionNode("Ops", "Sample",
                Constructors: [new ConstructorDefinitionNode([], new Block([]))],
                Methods: [setTo, caller]);
            await AssertVmPositionedRefusal(type);
        }
    }

    // ── params ────────────────────────────────────────────────────────────

    [Test]
    public async Task Params_NormalPreferred_ExpandedPacks_ArrayAndNullUseNormal_OnBothSides() {
        const string arrays = """
            public class Ops
            {
                public Ops()
                {
                }

                public string Pick(string a, string b, string c) => "normal:" + a + b + c;

                public string Pick(params object?[] parts) =>
                    parts == null ? "null" : "params:" + parts.Length.ToString();

                public int Sum(params int[] values)
                {
                    var total = 0;
                    foreach (var value in values)
                    {
                        total = total + value;
                    }
                    return total;
                }

                public object?[] ArrayOf(params object?[] parts) => parts;

                public static string Run()
                {
                    var ops = new Ops();
                    var normal = ops.Pick("a", "b", "c");
                    var expanded = ops.Pick("a", "b");
                    var expandedFour = ops.Pick("a", "b", "c", "d");
                    var empty = ops.Pick();
                    var existing = ops.Pick(ops.ArrayOf("x", "y"));
                    var nullForm = ops.Pick(null);
                    var numbers = new int[3];
                    numbers[0] = 1;
                    numbers[1] = 2;
                    numbers[2] = 3;
                    return normal + "|" + expanded + "|" + expandedFour + "|" + empty + "|"
                        + existing + "|" + nullForm + "|" + ops.Sum(1, 2, 3).ToString() + "|"
                        + ops.Sum(numbers).ToString() + "|" + ops.Sum().ToString();
                }
            }
            """;
        await AssertBothSides(arrays, "normal:abc|params:2|params:4|params:0|params:2|null|6|6|0");
        var printed = Printed(arrays);
        await Assert.That(printed).Contains("params object?[] parts");
        await Assert.That(printed).Contains("params int[] values");
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
    }

    [Test]
    public async Task Params_Constructor_ExpandedAndEmpty_OnBothSides() {
        const string source = """
            public class Bag
            {
                public long Count;

                public Bag()
                {
                    this.Count = -1;
                }

                public Bag(params int[] items)
                {
                    this.Count = items.Length;
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    var expanded = new Bag(1, 2, 3);
                    var empty = new Bag();
                    var nums = new int[2];
                    nums[0] = 4;
                    nums[1] = 5;
                    var existing = new Bag(nums);
                    return expanded.Count.ToString() + "|" + empty.Count.ToString() + "|" + existing.Count.ToString();
                }
            }
            """;
        await AssertBothSides(source, "3|-1|2");
    }

    [Test]
    public async Task Params_NotLast_NotArray_OrJagged_AreRefusedPositioned() {
        foreach (var source in new[] {
            "public class Ops { public static void Bad(int a, params int[] rest, int b) { } public static long Run() => 0; }",
            "public class Ops { public static void Bad(params int x) { } public static long Run() => 0; }",
            "public class Ops { public static void Bad(params int[][] x) { } public static long Run() => 0; }",
        }) {
            var errors = Errors(source);
            var diagnostic = errors.Single(d => d.Code == "ParameterModifier");
            await Assert.That(diagnostic.Node).IsTypeOf<Parameter>();
            await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Error);
            var unit = CSharpLanguage.Read(source);
            var exception = Assert.Throws<VmCompileRejectedException>(() => CSharpInterpreter.Compile(unit));
            await Assert.That(exception!.At).IsNotNull();
        }
    }

    // ── parameter attributes ─────────────────────────────────────────────

    [Test]
    public async Task ParameterAttributes_CarriedByAst_Analysis_AndPrintedVerbatim() {
        const string source = """
            using System.Diagnostics.CodeAnalysis;
            public class Ops
            {
                public static bool TryGet([MaybeNullWhen(false)] out string? value)
                {
                    value = null;
                    return false;
                }

                public static bool TryOk([MaybeNullWhen(false)] out string value)
                {
                    value = "ok";
                    return true;
                }

                public static long Run() => 1;
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var ops = unit.Types.Single(t => t.Name == "Ops");
        var tryGet = ops.Methods!.Single(m => m.Name == "TryGet");
        var attribute = tryGet.Parameters![0].Attributes.Single();
        await Assert.That(attribute.Name).IsEqualTo("MaybeNullWhen");
        await Assert.That(attribute.Arguments.Count).IsEqualTo(1);
        var analysis = CSharpInterpreter.Analyze(unit);
        await Assert.That(analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        var printed = new CSharpWriter(analysis).Write(unit);
        await Assert.That(printed).Contains("[MaybeNullWhen(false)] out string? value");
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("ParameterAttributePrinted", [("Ops.cs", printed)]);
        await Assert.That(diagnostics).IsEmpty().Because(string.Join("\n", diagnostics));
    }

    // ── refused modifiers fail closed at reader and VM ───────────────────

    public static IEnumerable<(string Label, ParameterModifier Modifier, string ParameterSource, string ArgumentSource)> RefusedModifiers() {
        yield return ("ref", ParameterModifier.Ref,
            "public class C { void M(ref int x) { } }",
            "public class C { void M(int x) { F(ref x); } }");
        yield return ("in", ParameterModifier.In,
            "public class C { void M(in int x) { } }",
            "public class C { void M(int x) { F(in x); } }");
        yield return ("ref readonly", ParameterModifier.RefReadonly,
            "public class C { void M(ref readonly int x) { } }",
            "public class C { void M(int x) { F(ref readonly x); } }");
        yield return ("scoped", ParameterModifier.Scoped,
            "public class C { void M(scoped int x) { } }",
            "public class C { void M(int x) { F(scoped x); } }");
        yield return ("this", ParameterModifier.This,
            "public class C { void M(this int x) { } }",
            null!);
    }

    [Test]
    [MethodDataSource(nameof(RefusedModifiers))]
    public async Task RefusedModifier_Parameter_ReaderAndVmFailClosedPositioned(
        string label, ParameterModifier modifier, string parameterSource, string argumentSource) {
        _ = label;
        _ = argumentSource;
        var readerError = Assert.Throws<FormatException>(() => CSharpLanguage.Read(parameterSource));
        await Assert.That(readerError).IsTypeOf<GrammarException>();
        var grammar = (GrammarException)readerError!;
        await Assert.That(grammar.Line).IsGreaterThan(0);
        await Assert.That(grammar.Column).IsGreaterThan(0);

        var parameter = new Parameter("x", TypeReference.To(typeof(int))) { Modifier = modifier };
        var type = new TypeDefinitionNode("C", "Sample",
            Constructors: [new ConstructorDefinitionNode([], new Block([]))],
            Methods: [new MethodDefinitionNode("M", new TypeReference("void"), [parameter], new Block([]))]);
        await AssertVmPositionedRefusal(type);
    }

    [Test]
    [MethodDataSource(nameof(RefusedModifiers))]
    public async Task RefusedModifier_Argument_ReaderAndVmFailClosedPositioned(
        string label, ParameterModifier modifier, string parameterSource, string argumentSource) {
        _ = label;
        _ = parameterSource;
        if (argumentSource is not null) {
            var readerError = Assert.Throws<FormatException>(() => CSharpLanguage.Read(argumentSource));
            await Assert.That(readerError).IsTypeOf<GrammarException>();
            var grammar = (GrammarException)readerError!;
            await Assert.That(grammar.Line).IsGreaterThan(0);
            await Assert.That(grammar.Column).IsGreaterThan(0);
        }

        var variable = new Variable("x");
        var argument = new Variable("x") { Modifier = modifier };
        var call = new Invoke(new Member(new ThisReference(), "Target"), argument);
        var target = new MethodDefinitionNode("Target", new TypeReference("void"),
            [new Parameter("v", TypeReference.To(typeof(long)))], new Block([]));
        var caller = new MethodDefinitionNode("Run", new TypeReference("void"), [],
            new Block([new Assignment(variable, new Constant(1L)), call], [variable]));
        var type = new TypeDefinitionNode("C", "Sample",
            Constructors: [new ConstructorDefinitionNode([], new Block([]))],
            Methods: [target, caller]);
        await AssertVmPositionedRefusal(type);
    }
}
