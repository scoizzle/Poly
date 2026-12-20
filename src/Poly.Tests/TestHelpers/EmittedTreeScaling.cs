using System.Linq.Expressions;

using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;
using Poly.Interpretation.Vm.Abi;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// Shared structural size guards for the parallel compile regression tests: generate the C# source, build its
/// emitted VM expression tree, and count expression nodes so a linear output proves the guard without wall clock time.
/// </summary>
internal static class EmittedTreeScaling {
    public static string Classes(int count) => string.Concat(Enumerable.Range(0, count).Select(i =>
        $"public class C{i} {{ public C{i}() {{ }} public override string ToString() => \"k{i}\"; }} "));

    public static string Records(int count) =>
        string.Concat(Enumerable.Range(0, count).Select(i => $"public record R{i}(long X); "));

    public static string DerivedRecords(string header, int count) =>
        header + string.Concat(Enumerable.Range(0, count).Select(i => $"public record D{i} : A {{ }} "));

    public static string InlineLambda(string method) =>
        "(" + method.Replace("public string M()", "() =>") + new string([')', '(', ')', ';']);

    public static int EmittedNodeCount(string usings, string source) {
        var unit = CSharpScript.ReadUnit(usings + source);
        var analysis = Interpreter.Analyze(unit, CSharpTypeSystem.Shared);
        if (CSharpScript.Errors(analysis).Count > 0)
            throw new VmCompileRejectedException("analysis error");
        var built = AbiEmitter.Build(CSharpScript.ProgramBlock(unit), analysis, CompilationMode.NoDebug);
        var counter = new NodeCounter();
        counter.Visit(built.Expression);
        return counter.Count;
    }

    private sealed class NodeCounter : ExpressionVisitor {
        public int Count { get; private set; }

        public override Expression? Visit(Expression? node) {
            if (node is not null) Count++;
            return base.Visit(node);
        }
    }
}
