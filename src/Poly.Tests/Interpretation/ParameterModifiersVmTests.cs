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
                [new Parameter("value", TypeReference.To(typeof(int))) { Modifier = ParameterModifier.Out }], new Block([]));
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

    [Test]
    public async Task ExtensionMethod_ThisParameter_RoundTripsAndCompiles() {
        const string source = """
            public static class Ext
            {
                public static int Identity(this int value) => value;
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var method = unit.Types.Single(t => t.Name == "Ext").Methods!.Single();
        await Assert.That(method.Parameters![0].Modifier).IsEqualTo(ParameterModifier.This);
        var printed = CSharpLanguage.Write(unit);
        await Assert.That(printed).Contains("this int value");
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("ExtensionThisPrinted", [("Ext.cs", printed)]);
        await Assert.That(diagnostics).IsEmpty().Because(string.Join("\n", diagnostics));
    }

    // ── refused modifiers fail closed at the reader ──────────────────────

    public static IEnumerable<(string Label, string ParameterSource, string? ArgumentSource)> RefusedModifiers() {
        yield return ("ref",
            "public class C { void M(ref int x) { } }",
            "public class C { void M(int x) { F(ref x); } }");
        yield return ("in",
            "public class C { void M(in int x) { } }",
            "public class C { void M(int x) { F(in x); } }");
        yield return ("ref readonly",
            "public class C { void M(ref readonly int x) { } }",
            "public class C { void M(int x) { F(ref readonly x); } }");
        yield return ("scoped",
            "public class C { void M(scoped int x) { } }",
            "public class C { void M(int x) { F(scoped x); } }");
        yield return ("this",
            "public class C { void M(this int x) { } }",
            null);
        foreach (var (label, source) in new[] {
            ("this-not-first", "public static class C { public static int M(int a, this int b) { return b; } }"),
            ("this-non-static-class", "public class C { public static int M(this int x) { return x; } }"),
            ("this-local-function", "public class C { public void M() { static int F(this int x) => x; } }"),
        })
            yield return (label, source, null);
    }

    [Test]
    [MethodDataSource(nameof(RefusedModifiers))]
    public async Task RefusedModifier_Parameter_ReaderFailClosedPositioned(
        string label, string parameterSource, string? argumentSource) {
        _ = label;
        _ = argumentSource;
        var readerError = Assert.Throws<FormatException>(() => CSharpLanguage.Read(parameterSource));
        await Assert.That(readerError).IsTypeOf<GrammarException>();
        var grammar = (GrammarException)readerError!;
        await Assert.That(grammar.Line).IsGreaterThan(0);
        await Assert.That(grammar.Column).IsGreaterThan(0);
    }

    [Test]
    [MethodDataSource(nameof(RefusedModifiers))]
    public async Task RefusedModifier_Argument_ReaderFailClosedPositioned(
        string label, string parameterSource, string? argumentSource) {
        _ = label;
        _ = parameterSource;
        if (argumentSource is null)
            return;
        var readerError = Assert.Throws<FormatException>(() => CSharpLanguage.Read(argumentSource));
        await Assert.That(readerError).IsTypeOf<GrammarException>();
        var grammar = (GrammarException)readerError!;
        await Assert.That(grammar.Line).IsGreaterThan(0);
        await Assert.That(grammar.Column).IsGreaterThan(0);
    }

    // ── review round 1 red tests ─────────────────────────────────────────

    [Test]
    public async Task Record_OmittedOptionalArgument_StoresEveryPositionalValue() {
        const string source = """
            public record P(int X, int Y = 5);
            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    var p = new P(1);
                    return p.X.ToString() + ":" + p.Y.ToString();
                }
            }
            """;
        await AssertBothSides(source, "1:5");
    }

    [Test]
    public async Task Out_CalleeWritesThenThrows_CallerSeesTheWrite() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public void SetThenThrow(out int value)
                {
                    value = 7;
                    throw new System.InvalidOperationException();
                }

                public static string Run()
                {
                    var ops = new Ops();
                    var x = 1;
                    try
                    {
                        ops.SetThenThrow(out x);
                    }
                    catch (System.InvalidOperationException)
                    {
                    }
                    return x.ToString();
                }
            }
            """;
        await AssertBothSides(source, "7");
    }

    [Test]
    public async Task Out_SameVariableToTwoOutParameters_LastCalleeWriteWins() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public void Two(out int a, out int b)
                {
                    b = 2;
                    a = 1;
                }

                public static string Run()
                {
                    var ops = new Ops();
                    var x = 0;
                    ops.Two(out x, out x);
                    return x.ToString();
                }
            }
            """;
        await AssertBothSides(source, "1");
    }

    [Test]
    public async Task Out_GenericTypeParameterBoundToInt_CallerSeesTheValue() {
        const string source = """
            public class Box<T>
            {
                public T Item;

                public Box(T item)
                {
                    this.Item = item;
                }

                public bool TryGet(out T value)
                {
                    value = this.Item;
                    return true;
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    var box = new Box<int>(41);
                    box.TryGet(out var v);
                    var w = v + 1;
                    return w.ToString();
                }
            }
            """;
        await AssertBothSides(source, "42");
    }

    [Test]
    public async Task Out_GenericTypeParameterBoundToDouble_CallerSeesTheValue() {
        const string source = """
            public class Box<T>
            {
                public T Item;

                public Box(T item)
                {
                    this.Item = item;
                }

                public bool TryGet(out T value)
                {
                    value = this.Item;
                    return true;
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    var box = new Box<double>(1.5);
                    box.TryGet(out var v);
                    var ok = v == 1.5;
                    return ok.ToString();
                }
            }
            """;
        await AssertBothSides(source, "True");
    }

    [Test]
    public async Task Params_ExpandedIdentityConversion_BeatsNormalFormBoxing() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(object o) => "object";

                public string M(params int[] xs) => "params";

                public static string Run()
                {
                    var ops = new Ops();
                    return ops.M(1);
                }
            }
            """;
        await AssertBothSides(source, "params");
    }

    [Test]
    public async Task Params_AmbiguousExpandedCandidates_IsCS0121AtCall() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(int a, params object[] xs) => "A";

                public string M(object a, params int[] xs) => "B";

                public static long Run()
                {
                    var ops = new Ops();
                    return ops.M(1, 2).Length;
                }
            }
            """;
        var errors = Errors(source);
        var diagnostic = errors.Single(d => d.Code == "CS0121");
        await Assert.That(diagnostic.Node).IsTypeOf<Invoke>();
        await Assert.That(((Invoke)diagnostic.Node!).Arguments.Length).IsEqualTo(2);
    }

    [Test]
    public async Task Params_BothExpandedWithDefaults_DifferentDeclaredCounts_IsCS0121AtCall() {
        // Roslyn reports CS0121: neither expanded candidate is better when both substitute defaults.
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(int a, int b = 0, params int[] r) => "A";

                public string M(int a, int b = 0, int c = 0, params int[] r) => "B";

                public static long Run()
                {
                    var ops = new Ops();
                    return ops.M(1).Length;
                }
            }
            """;
        var errors = Errors(source);
        var diagnostic = errors.Single(d => d.Code == "CS0121");
        await Assert.That(diagnostic.Node).IsTypeOf<Invoke>();
    }

    [Test]
    public async Task Params_ExpandedWithDefault_AgainstNoDefaultExpanded_PicksNoDefault() {
        // Roslyn resolves this call to M(int, params int[]): it needs no default argument.
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(int a, int b = 0, params int[] r) => "A";

                public string M(int a, params int[] r) => "B";

                public static string Run()
                {
                    var ops = new Ops();
                    return ops.M(1);
                }
            }
            """;
        await AssertBothSides(source, "B");
    }

    [Test]
    public async Task OutParameter_ReadBeforeAssignment_IsCS0269() {
        const string source = """
            public class Ops
            {
                public static int Bad(out int value)
                {
                    var seen = value;
                    value = 1;
                    return seen;
                }

                public static long Run() => 0;
            }
            """;
        await Assert.That(Errors(source).Any(d => d.Code == "CS0269")).IsTrue();
    }

    [Test]
    public async Task OutParameter_AssignedOnlyInShortCircuitOperand_IsCS0177() {
        foreach (var expression in new[] { "flag && this.Inner(out value)", "flag ? this.Inner(out value) : false" }) {
            var source = "public class Ops\n{\n    public Ops()\n    {\n    }\n\n    public bool Inner(out int v)\n    {\n        v = 1;\n        return true;\n    }\n\n    public bool Bad(bool flag, out int value)\n    {\n        var ok = " + expression + ";\n        return ok;\n    }\n\n    public static long Run() => 0;\n}";
            await Assert.That(Errors(source).Any(d => d.Code == "CS0177")).IsTrue().Because(expression);
        }
    }

    [Test]
    public async Task OutParameter_GotoPastAssignment_IsCS0177() {
        const string source = """
            public class Ops
            {
                public static void Bad(bool flag, out int value)
                {
                    if (flag)
                    {
                        goto done;
                    }
                    value = 1;
                    done:
                    return;
                }

                public static long Run() => 0;
            }
            """;
        await Assert.That(Errors(source).Any(d => d.Code == "CS0177")).IsTrue();
    }

    // ── valid C# that must run and accepted definite-assignment shapes ───

    [Test]
    public async Task Out_Discard_RunsOnBothSides() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public bool G(out int v)
                {
                    v = 1;
                    return true;
                }

                public static string Run()
                {
                    var o = new Ops();
                    return o.G(out _).ToString();
                }
            }
            """;
        await AssertBothSides(source, "True");
    }

    [Test]
    public async Task Out_Constructor_RunsOnBothSides() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public Ops(out int v)
                {
                    v = 3;
                }

                public static string Run()
                {
                    var o = new Ops();
                    var p = new Ops(out var v);
                    var w = v + 1;
                    return w.ToString();
                }
            }
            """;
        await AssertBothSides(source, "4");
    }

    [Test]
    public async Task Params_OptionalFixedWithEmptyParams_RunsOnBothSides() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(int a = 1, params int[] xs) => a.ToString() + ":" + xs.Length.ToString();

                public static string Run()
                {
                    var o = new Ops();
                    return o.M() + "|" + o.M(2) + "|" + o.M(2, 3, 4);
                }
            }
            """;
        await AssertBothSides(source, "1:0|2:0|2:2");
    }

    [Test]
    public async Task Out_VariableCapturedByLambda_SharesTheCell() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public bool G(out int x)
                {
                    x = 3;
                    return true;
                }

                public static string Run()
                {
                    var o = new Ops();
                    o.G(out var x);
                    var read = () => x;
                    var write = () => { x = 5; };
                    write();
                    return read().ToString();
                }
            }
            """;
        await AssertBothSides(source, "5");
    }

    [Test]
    public async Task Out_ValidThrowOnlyLoopBreakAndFinallyAssignment_NoCS0177() {
        foreach (var source in new[] {
            "public class Ops { public void M(out int x) => throw new System.Exception(); public static long Run() => 0; }",
            "public class Ops { public void M(out int x) { while (true) { x = 1; break; } } public static long Run() => 0; }",
            "public class Ops { public void M(out int x) { try { return; } finally { x = 1; } } public static long Run() => 0; }",
        }) {
            await Assert.That(Errors(source).Any(d => d.Code == "CS0177")).IsFalse().Because(source);
        }

        const string loopSource = """
            public class Ops
            {
                public Ops()
                {
                }

                public int M(out int x)
                {
                    while (true)
                    {
                        x = 1;
                        break;
                    }
                    return x;
                }

                public static string Run()
                {
                    var o = new Ops();
                    var r = o.M(out var v);
                    return r.ToString() + ":" + v.ToString();
                }
            }
            """;
        await AssertBothSides(loopSource, "1:1");

        const string finallySource = """
            public class Ops
            {
                public Ops()
                {
                }

                public int M(out int x)
                {
                    try
                    {
                        return 7;
                    }
                    finally
                    {
                        x = 9;
                    }
                }

                public static string Run()
                {
                    var o = new Ops();
                    var r = o.M(out var v);
                    return r.ToString() + ":" + v.ToString();
                }
            }
            """;
        await AssertBothSides(finallySource, "7:9");
    }

    // ── review round 2 red tests ─────────────────────────────────────────

    [Test]
    public async Task Out_GenericOutVarInsideGenericBody_ValueTypeArgument_ReturnsValue() {
        const string source = """
            public class Box<T>
            {
                public T Item;

                public Box(T item)
                {
                    this.Item = item;
                }

                public bool TryGet(out T value)
                {
                    value = this.Item;
                    return true;
                }

                public T ViaOutVar()
                {
                    this.TryGet(out var tmp);
                    return tmp;
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    var box = new Box<int>(41);
                    var v = box.ViaOutVar();
                    var w = v + 1;
                    return w.ToString();
                }
            }
            """;
        await AssertBothSides(source, "42");
    }

    [Test]
    public async Task Out_GenericOutVarInsideGenericBody_LongStringAndTypedDeclaration() {
        const string source = """
            public class Box<T>
            {
                public T Item;

                public Box(T item)
                {
                    this.Item = item;
                }

                public bool TryGet(out T value)
                {
                    value = this.Item;
                    return true;
                }

                public T ViaOutVar()
                {
                    this.TryGet(out var tmp);
                    return tmp;
                }

                public T ViaTypedOutVar()
                {
                    this.TryGet(out T tmp);
                    return tmp;
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    var boxLong = new Box<long>(41L);
                    var v = boxLong.ViaOutVar();
                    var w = v + 1;
                    var boxString = new Box<string>("hi");
                    var s = boxString.ViaOutVar();
                    var boxTyped = new Box<long>(7L);
                    var t = boxTyped.ViaTypedOutVar();
                    var boxTypedString = new Box<string>("ok");
                    var u = boxTypedString.ViaTypedOutVar();
                    return w.ToString() + "|" + s + "|" + t.ToString() + "|" + u;
                }
            }
            """;
        await AssertBothSides(source, "42|hi|7|ok");
    }

    [Test]
    public async Task Params_ImplicitNumericNormalForm_BeatsExpandedObject() {
        const string methodSource = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(long a) => "long";

                public string M(params object[] xs) => "params";

                public static string Run()
                {
                    var ops = new Ops();
                    return ops.M(1);
                }
            }
            """;
        await AssertBothSides(methodSource, "long");

        const string constructorSource = """
            public class C
            {
                public string S;

                public C(long a)
                {
                    this.S = "long";
                }

                public C(params object[] xs)
                {
                    this.S = "params";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    return new C(1).S;
                }
            }
            """;
        await AssertBothSides(constructorSource, "long");

        const string methodDouble = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(double a) => "double";

                public string M(params object[] xs) => "params";

                public static string Run()
                {
                    var ops = new Ops();
                    return ops.M(1);
                }
            }
            """;
        await AssertBothSides(methodDouble, "double");

        const string constructorDouble = """
            public class C
            {
                public string S;

                public C(double a)
                {
                    this.S = "double";
                }

                public C(params object[] xs)
                {
                    this.S = "params";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    return new C(1).S;
                }
            }
            """;
        await AssertBothSides(constructorDouble, "double");
    }

    [Test]
    public async Task Params_ExpandedImplicitNumeric_BeatsNormalFormBoxing() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(object a) => "object";

                public string M(params long[] xs) => "params";

                public static string Run()
                {
                    var ops = new Ops();
                    return ops.M(1);
                }
            }
            """;
        await AssertBothSides(source, "params");
    }

    [Test]
    public async Task OutParameter_BackwardGotoToUnassignedReturn_IsCS0177() {
        const string source = """
            public class Ops
            {
                public static int Bad(bool flag, out int value)
                {
                    goto second;
                    first:
                    return 0;
                    second:
                    if (flag)
                    {
                        goto first;
                    }
                    value = 1;
                    return 1;
                }

                public static long Run() => 0;
            }
            """;
        await Assert.That(Errors(source).Any(d => d.Code == "CS0177")).IsTrue();
    }

    [Test]
    public async Task Params_MoreDeclaredParameters_BeatsFewerExpanded() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(int a, params int[] xs) => "first";

                public string M(params int[] xs) => "second";

                public static string Run()
                {
                    var ops = new Ops();
                    return ops.M(1, 2);
                }
            }
            """;
        await AssertBothSides(source, "first");
    }

    [Test]
    public async Task Params_InterfaceElement_BeatsObjectElement() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(params object[] xs) => "object";

                public string M(params System.IComparable[] xs) => "comparable";

                public static string Run()
                {
                    var ops = new Ops();
                    return ops.M("a");
                }
            }
            """;
        await AssertBothSides(source, "comparable");
    }

    [Test]
    public async Task Params_LongElement_BeatsDoubleElement() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(params long[] xs) => "long";

                public string M(params double[] xs) => "double";

                public static string Run()
                {
                    var ops = new Ops();
                    return ops.M(1, 2);
                }
            }
            """;
        await AssertBothSides(source, "long");
    }

    [Test]
    public async Task Params_NullStringVsObjectArray_IsCS0121AtCall() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(string s) => "string";

                public string M(params object[] xs) => "params";

                public static string Run()
                {
                    var ops = new Ops();
                    return ops.M(null);
                }
            }
            """;
        var errors = Errors(source);
        var diagnostic = errors.Single(d => d.Code == "CS0121");
        await Assert.That(diagnostic.Node).IsTypeOf<Invoke>();
        await Assert.That(((Invoke)diagnostic.Node!).Arguments.Length).IsEqualTo(1);
    }

    [Test]
    public async Task Out_ForEverLoopWithAssignmentAndBreak_AcceptedAndRuns() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public int M(out int x)
                {
                    for (;;)
                    {
                        x = 1;
                        break;
                    }
                    return x;
                }

                public static string Run()
                {
                    var o = new Ops();
                    var r = o.M(out var v);
                    return r.ToString() + ":" + v.ToString();
                }
            }
            """;
        await Assert.That(Errors(source).Any(d => d.Code == "CS0177")).IsFalse();
        await AssertBothSides(source, "1:1");
    }

    [Test]
    public async Task OutParameter_LambdaReadOrWrite_IsCS1628AtLambda() {
        const string readSource = """
            public class Ops
            {
                public Ops()
                {
                }

                public void M(out int x)
                {
                    x = 0;
                    var read = () => { var y = x; };
                    read();
                }

                public static long Run() => 0;
            }
            """;
        var read = Errors(readSource).Single(d => d.Code == "CS1628");
        await Assert.That(read.Node).IsTypeOf<Lambda>();

        const string writeSource = """
            public class Ops
            {
                public Ops()
                {
                }

                public void M(out int x)
                {
                    x = 0;
                    var write = () => { x = 5; };
                    write();
                }

                public static long Run() => 0;
            }
            """;
        var write = Errors(writeSource).Single(d => d.Code == "CS1628");
        await Assert.That(write.Node).IsTypeOf<Lambda>();
    }

    [Test]
    public async Task Params_NoDefaultArguments_BeatsDefaultArguments_Method() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(int a) => "one";

                public string M(int a, int b = 0) => "two";

                public string M(params string[] xs) => "params";

                public static string Run()
                {
                    var ops = new Ops();
                    return ops.M(1);
                }
            }
            """;
        await AssertBothSides(source, "one");
    }

    [Test]
    public async Task Params_NoDefaultArguments_BeatsDefaultArguments_Constructor() {
        const string source = """
            public class C
            {
                public string S;

                public C(int a)
                {
                    this.S = "one";
                }

                public C(int a, int b = 0)
                {
                    this.S = "two";
                }

                public C(params string[] xs)
                {
                    this.S = "params";
                }
            }

            public class Ops
            {
                public Ops()
                {
                }

                public static string Run()
                {
                    return new C(1).S;
                }
            }
            """;
        await AssertBothSides(source, "one");
    }

    [Test]
    public async Task Params_BothExpanded_DefaultArgumentUse_OutranksMoreDeclaredParameters() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(int a, int b = 0, params int[] xs) => "three";

                public string M(int a, params int[] xs) => "two";

                public static string Run()
                {
                    var ops = new Ops();
                    return ops.M(1);
                }
            }
            """;
        await AssertBothSides(source, "two");
    }

    [Test]
    public async Task Params_BothExpanded_EnoughArguments_MoreDeclaredParametersWins() {
        const string source = """
            public class Ops
            {
                public Ops()
                {
                }

                public string M(int a, int b = 0, params int[] xs) => "three";

                public string M(int a, params int[] xs) => "two";

                public static string Run()
                {
                    var ops = new Ops();
                    return ops.M(1, 2, 3);
                }
            }
            """;
        await AssertBothSides(source, "three");
    }
}
