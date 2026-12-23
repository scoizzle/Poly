using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Tests.Interpretation;

public class TargetTypingTests {
    private static string Run(string source) {
        var result = CSharpScript.Run(source);
        if (!result.Success)
            throw new InvalidOperationException(string.Join("; ", result.Diagnostics));
        return result.Value ?? "";
    }

    private static AnalysisResult Analyze(string source) =>
        CSharpInterpreter.Analyze(CSharpLanguage.Read(source));

    private static IEnumerable<Node> Walk(Node node) {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Walk(child))
                yield return descendant;
    }

    [Test]
    public async Task TargetTypedNew_DeclarationAssignmentArgumentReturnConditionalAndCoalesce() {
        const string source = """
            class Box {
                public long Value;
                public Box() { this.Value = 1; }
                public Box(long value) { this.Value = value; }
            }
            class Use {
                public Use() { }
                public long Consume(Box box) => box.Value;
                public Box Return() => new();
                public long Run() {
                    Box declared = new();
                    Box assigned = null;
                    assigned = new();
                    Box argument = new();
                    Box conditional = true ? new() : new(5);
                    Box missing = null;
                    Box coalesce = missing ?? new(7);
                    return declared.Value + assigned.Value + this.Consume(argument) + this.Return().Value
                        + conditional.Value + coalesce.Value;
                }
            }
            new Use().Run()
            """;
        await Assert.That(Run(source)).IsEqualTo("12");
    }

    [Test]
    public async Task CollectionExpression_ArrayElementsSpreadAndConversionsExecute() {
        await Assert.That(Run("long[] a = [1, 2, 3]; a[0] + a[1] + a[2]")).IsEqualTo("6");
        await Assert.That(Run("long[] a = [1L, 2L]; long[] b = [.. a, 3L]; b[0] + b[1] + b[2]")).IsEqualTo("6");
        await Assert.That(Run("long[] empty = []; empty.Length")).IsEqualTo("0");
        await Assert.That(Run("List<long> xs = [1, 2, 3]; long sum = 0; foreach (var x in xs) sum = sum + x; sum")).IsEqualTo("6");
        await Assert.That(Run("long[][] x = [[1L, 2L], [3L]]; x[0][1] + x[1][0]")).IsEqualTo("5");
        await Assert.That(Run("IEnumerable<long> xs = [1L, 2L]; long sum = 0; foreach (var x in xs) sum = sum + x; sum")).IsEqualTo("3");
        await Assert.That(Run("System.Collections.Generic.List<long> xs = new(); xs.Add(4L); xs[0]")).IsEqualTo("4");
    }

    [Test]
    public async Task CollectionExpression_ElementsRecordImplicitConversions() {
        var analysis = Analyze("class C { long[] M() => [1, 2]; }");
        await Assert.That(analysis.HasErrors).IsFalse();
        var method = CSharpLanguage.Read("class C { long[] M() => [1, 2]; }").Types.Single().Methods!.Single();
        var collection = Walk(method.Body!).OfType<CollectionExpression>().Single();
        var conversions = analysis.GetConversions()
            .Where(static c => c.IsImplicit && c.SourceType.FullName == "System.Int32"
                && c.TargetType.FullName == "System.Int64")
            .ToArray();
        await Assert.That(conversions.Length).IsEqualTo(2);
        await Assert.That(collection.Elements.Count).IsEqualTo(2);
    }

    [Test]
    public async Task CollectionExpression_NoTarget_FailsClosed() {
        var analysis = Analyze("class C { void M() { var x = [1, 2]; } }");
        await Assert.That(analysis.Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error)).IsTrue();
    }

    [Test]
    public async Task SwitchExpression_ArmsExecuteAndTargetTypeConversionsRecord() {
        await Assert.That(Run("bool b = true; long x = b switch { true => 1, _ => 2 }; x")).IsEqualTo("1");
        await Assert.That(Run("long n = 2L; n switch { 1L => 10L, 2L when n > 0 => 20L, _ => 30L };")).IsEqualTo("20");
        await Assert.That(Run("long n = 9L; n switch { 1L => 10, _ => 30 };")).IsEqualTo("30");
        await Assert.That(Run("bool flag = true; long n = 1L; n switch { 1L when flag => 10L, _ => 20L };")).IsEqualTo("10");

        const string source = "class C { long M(bool b) => b switch { true => 1, _ => 2L }; }";
        var analysis = Analyze(source);
        await Assert.That(analysis.HasErrors).IsFalse();
        var conversions = analysis.GetConversions()
            .Where(static c => c.IsImplicit && c.SourceType.FullName == "System.Int32"
                && c.TargetType.FullName == "System.Int64")
            .ToArray();
        await Assert.That(conversions.Length).IsEqualTo(1);
    }

    [Test]
    public async Task SwitchExpression_TargetTypedArms_ConvertToExpectedType() {
        var result = CSharpScript.Run("bool b = true; int x = 4; object o = b switch { true => x, _ => \"no\" }; o is int");
        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo("true");

        const string source = "class C { object M(bool b, int x) => b switch { true => x, _ => \"x\" }; }";
        var analysis = Analyze(source);
        await Assert.That(analysis.HasErrors).IsFalse();
        var boxing = analysis.GetConversions()
            .Count(static c => c.IsImplicit && c.SourceType.FullName == "System.Int32"
                && c.TargetType.FullName == "System.Object");
        await Assert.That(boxing).IsEqualTo(1);
    }

    [Test]
    public async Task SwitchExpression_NonExhaustive_FailsClosedWithDiagnostic() {
        var analysis = Analyze("class C { long M(long x) => x switch { 1L => 2L }; }");
        await Assert.That(analysis.HasErrors).IsTrue();
        await Assert.That(analysis.Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error
            && d.Message.Contains("not exhaustive", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task SwitchExpression_UnsupportedPatternAndNonBooleanGuard_FailClosed() {
        var pattern = Analyze("class C { long M(long x) => x switch { int => 1L, _ => 2L }; }");
        await Assert.That(pattern.HasErrors).IsTrue();
        await Assert.That(pattern.Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error
            && d.Message.Contains("unsupported switch expression pattern", StringComparison.Ordinal))).IsTrue();

        var guard = Analyze("class C { long M(long x) => x switch { 1L when x + 1 => 1L, _ => 2L }; }");
        await Assert.That(guard.HasErrors).IsTrue();
        await Assert.That(guard.Diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error
            && d.Message.Contains("guard requires a Boolean", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Writer_RoundTripsNewFormsAndKeepsKinds() {
        const string source = """
            class C {
                Box M() => new();
                long[] A() => [1, 2];
                long[] B(long[] xs) => [.. xs, 3];
                long S(bool b) => b switch { true => 1, _ => 2 };
            }
            class Box {
                public long Value;
                public Box() { Value = 1; }
            }
            """;
        var unit = CSharpLanguage.Read(source);
        var printed = CSharpLanguage.Write(unit);
        var reread = CSharpLanguage.Read(printed);
        await Assert.That(CSharpLanguage.Write(reread)).IsEqualTo(printed);
        var nodes = Walk(reread).ToArray();
        await Assert.That(nodes.OfType<CollectionExpression>().Count()).IsEqualTo(2);
        await Assert.That(nodes.OfType<SwitchExpression>().Count()).IsEqualTo(1);
        await Assert.That(nodes.OfType<TargetTypedNew>().Count()).IsEqualTo(1);
    }
}
