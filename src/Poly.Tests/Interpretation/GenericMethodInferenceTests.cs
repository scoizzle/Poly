using System.Reflection;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Interpretation;
using Poly.Interpretation.Vm;
using Poly.Tests.Ingestion;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Generic method type-argument inference through the shared analysis pass: inferred and explicit calls bind,
/// execute on the VM, and print as valid C# that agrees with the VM. Inference failures fail closed with a
/// positioned diagnostic, and the Roslyn front end lowers the same source to the shared tree shape.
/// </summary>
public class GenericMethodInferenceTests {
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

    private static (object? Value, string Printed) RunPrinted(string source) {
        var unit = CSharpLanguage.Read(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length > 0)
            throw new InvalidOperationException(string.Join("; ", errors.Select(d => d.Message)));
        var printed = new CSharpWriter(analysis).Write(unit);
        var assembly = ExportedCSharp.CompileAndLoad(printed, "GenericMethodPrinted" + Guid.NewGuid().ToString("N"));
        var type = assembly.GetType("Ops") ?? throw new InvalidOperationException("Ops type is missing.\n" + printed);
        var method = type.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("Ops.Run is missing.\n" + printed);
        try {
            return (method.Invoke(null, null), printed);
        }
        catch (TargetInvocationException exception) {
            throw exception.InnerException!;
        }
    }

    private static async Task AssertBothSides(string source, object expected) {
        var vm = RunVm(source);
        var (printed, _) = RunPrinted(source);
        await Assert.That(Convert.ToInt64(vm)).IsEqualTo(Convert.ToInt64(expected)).Because("VM");
        await Assert.That(Convert.ToInt64(printed)).IsEqualTo(Convert.ToInt64(expected)).Because("printed C#");
    }

    private static IReadOnlyList<Diagnostic> Errors(string source) =>
        [.. CSharpInterpreter.Analyze(CSharpLanguage.Read(source)).Diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)];

    private const string InferenceShapes = """
        public class Box<T>
        {
            public T Value;
            public Box(T v) { this.Value = v; }
            public T Get() => this.Value;
            public TOut Project<TOut>(TOut v) => v;
        }

        public class Host
        {
            public Host() { }
            public T Id<T>(T v) => v;
            public TSecond Second<TFirst, TSecond>(TFirst a, TSecond b) => b;
            public int Count<T>(T[] items) => items.Length;
            public Box<T> Wrap<T>(T value) => new Box<T>(value);
            public T Unbox<T>(Box<T> box) => box.Get();
            public int Size<T>(System.Collections.Generic.List<T> items) => items.Count;
        }

        public class Ops
        {
            public Ops() { }
            public static int Run()
            {
                var h = new Host();
                var a = h.Id<int>(5);
                var b = h.Id(7);
                var s = h.Second(1, 3);
                var arr = new int[3];
                arr[0] = 1;
                arr[1] = 2;
                arr[2] = 4;
                var n = h.Count(arr);
                var w = h.Wrap(9).Get();
                var u = h.Unbox(new Box<int>(8));
                var list = new System.Collections.Generic.List<int>();
                list.Add(6);
                var size = h.Size(list);
                var box = new Box<int>(1);
                var p = box.Project(6);
                return a + b + s + n + w + u + size + p;
            }
        }
        """;

    [Test]
    public async Task InferredCalls_ExplicitAndGenericShapes_RunOnBothSides() =>
        await AssertBothSides(InferenceShapes, 5 + 7 + 3 + 3 + 9 + 8 + 1 + 6);

    [Test]
    public async Task ParamsGenericMethod_InferredExpansionRunsOnBothSides() {
        const string source = """
            public class Host
            {
                public Host() { }
                public T First<T>(params T[] items) => items[0];
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var h = new Host();
                    return h.First(4, 5);
                }
            }
            """;
        await AssertBothSides(source, 4);
    }

    [Test]
    public async Task MultipleArgumentBounds_ChooseBestCommonType() {
        const string source = """
            public class Host
            {
                public Host() { }
                public T Pick<T>(T left, T right) => right;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var h = new Host();
                    var wider = h.Pick(1, 2L);
                    return (int)wider;
                }
            }
            """;
        await AssertBothSides(source, 2);
    }

    [Test]
    public async Task NullableGenericArguments_InferThroughGenericType() {
        const string source = """
            public class Box<T>
            {
                public T Value;
                public Box(T v) { this.Value = v; }
                public T Get() => this.Value;
            }

            public class Host
            {
                public Host() { }
                public T Unbox<T>(Box<T> box) => box.Get();
                public T Choose<T>(T value, T fallback) => value;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var h = new Host();
                    var boxed = new Box<int?>(4);
                    var fromBox = h.Unbox(boxed);
                    int? maybe = 5;
                    var chosen = h.Choose(maybe, 6);
                    return fromBox.GetValueOrDefault() + chosen.GetValueOrDefault();
                }
            }
            """;
        await AssertBothSides(source, 9);
    }

    [Test]
    public async Task ExplicitTypeArguments_ArePreservedWhileInferredCallOmitsThem() {
        const string source = """
            public class Host
            {
                public Host() { }
                public T Id<T>(T v) => v;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var h = new Host();
                    var a = h.Id<int>(5);
                    var b = h.Id(7);
                    return a + b;
                }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var analysis = CSharpInterpreter.Analyze(unit);
        var printed = new CSharpWriter(analysis).Write(unit);
        await Assert.That(Errors(source)).IsEmpty();
        await Assert.That(printed).Contains("h.Id<int>(5)");
        await Assert.That(printed).Contains("h.Id(7)");
        await Assert.That(printed).DoesNotContain("h.Id<int>(7)");
    }

    [Test]
    public async Task InferenceFailures_ArePositionedErrorDiagnostics() {
        const string source = """
            public class Host
            {
                public Host() { }
                public T Make<T>() => default(T);
                public T Choose<T>(T a, T b) => a;
                public T Id<T>(T v) => v;
            }

            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var h = new Host();
                    var a = h.Make();
                    var b = h.Choose(1, "x");
                    var c = h.Id<int, string>(1);
                    return 0;
                }
            }
            """;
        var errors = Errors(source);
        await Assert.That(errors.Count).IsEqualTo(3);
        await Assert.That(errors.Select(static error => error.Code ?? "").ToArray())
            .IsEquivalentTo(new[] { "CS0411", "CS0411", "CS0305" });
        foreach (var error in errors) {
            var location = error.Node.Location;
            await Assert.That(location.HasValue).IsTrue();
            await Assert.That(location!.Value.Line).IsGreaterThan(0);
            await Assert.That(location.Value.Column).IsGreaterThan(0);
        }
        await Assert.That(errors[0].Message).Contains("could not be inferred");
        await Assert.That(errors[1].Message).Contains("conflicting");
        await Assert.That(errors[2].Message).Contains("type parameter");
    }

    [Test]
    public async Task ClrGenericMethodInference_RunsOnBothSides() {
        const string source = """
            public class Ops
            {
                public Ops() { }
                public static int Run()
                {
                    var list = new System.Collections.Generic.List<int>();
                    list.Add(4);
                    list.Add(5);
                    var first = System.Linq.Enumerable.First(list);
                    var count = System.Linq.Enumerable.Count(list);
                    return first + count;
                }
            }
            """;
        await AssertBothSides(source, 4 + 2);
    }

    [Test]
    public async Task RoslynFrontEnd_LowersInferredAndGenericDeclarationsConsistently() {
        const string source = """
            class C {
                static T Id<T>(T v) => v;
                long M(int x) => Id(x);
                int N() => Id(1);
                int P() => Id<int>(2);
            }
            """;
        using var package = new RoslynPackage(("A.cs", source));
        var request = new SourcePackageRequest(
            "Demo", package.Root, package.Documents, references: RoslynPackage.Core,
            options: new Dictionary<string, string> {
                [RoslynCSharpFrontEnd.IncludeExplicitOption] = "true",
            });
        var (result, report) = new RoslynCSharpFrontEnd().IngestWithTreeReport(request);
        await Assert.That(result.Coverage.Entries.Where(static entry => entry.Kind is CoverageEntryKind.DocumentHasErrors)).IsEmpty();
        var conversions = result.Conversions.ToArray();
        await Assert.That(conversions.Any(static fact => fact.SourceType == "int" && fact.TargetType == "long" && fact.Site == "return")).IsTrue();
        var document = report.Documents.Single();
        var method = document.Root.Types.Single().Methods!.Single(static m => m.Name == "Id");
        await Assert.That(method.GenericParameters?.Count).IsEqualTo(1);
        var explicitInvoke = Descendants(document.Root.Types.Single().Methods!.Single(static m => m.Name == "P").Body!)
            .OfType<Invoke>().Single();
        await Assert.That(explicitInvoke.TypeArguments.Count).IsEqualTo(1);
    }

    private static IEnumerable<Node> Descendants(Node node) {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Descendants(child))
                yield return descendant;
    }
}
