using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.ConstantFolding;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Interpretation.Vm.Abi;

/// <summary>#1291: a const local records the constant with its declared type, decided by resolution.</summary>
public class ConstLocalConstantTests {
    private static string Declarations(string types, string body) =>
        types + "\n" + $$"""
            public class Ops {
                public Ops() { }
                public long Run() { {{body}} }
            }
            """;

    private static string Roslyn(string types, string body) =>
        ConversionDifferential.RunRoslyn(Declarations(types, body), "Ops", "Run", "ConstLocalOracle");

    private static string Vm(string types, string body) =>
        ConversionDifferential.RunVm(Declarations(types, body) + "\nnew Ops().Run();");

    [Test]
    [Arguments("public class ConstReturnHost { public ConstReturnHost() { } public ulong Ret() { const long k = 5; return k; } }", "return (long)new ConstReturnHost().Ret();")]
    [Arguments("public class ConstWriteHost { public ulong U; public ConstWriteHost() { } public void Write() { const long k = 5; this.U = k; } }", "var h = new ConstWriteHost(); h.Write(); return (long)h.U;")]
    [Arguments("", "const long k = 5; return (long)System.Math.Max(k, 0UL);")]
    public async Task ConstLongPositive_IntoUlong_MatchesRoslyn(string types, string body) {
        var roslyn = Roslyn(types, body);
        var vm = Vm(types, body);
        await Assert.That(roslyn).IsEqualTo("value:Int64:5");
        await Assert.That(vm).IsEqualTo("value:Int64:5");
    }

    [Test]
    [Arguments("public class ConstNegReturnHost { public ConstNegReturnHost() { } public ulong Ret() { const long k = -1; return k; } }", "return (long)new ConstNegReturnHost().Ret();")]
    [Arguments("public class ConstNegWriteHost { public ulong U; public ConstNegWriteHost() { } public void Write() { const long k = -1; this.U = k; } }", "var h = new ConstNegWriteHost(); h.Write(); return (long)h.U;")]
    public async Task ConstLongNegative_IntoUlong_IsRefusedMatchingCS0031(string types, string body) {
        var roslyn = Roslyn(types, body);
        var vm = Vm(types, body);
        await Assert.That(roslyn).Contains("CS0031");
        await Assert.That(vm.StartsWith("error:", StringComparison.Ordinal)).IsTrue()
            .Because($"VM outcome: {vm}");
    }

    [Test]
    public async Task ConstLongLocal_Metadata_CarriesDeclaredType() {
        var unit = CSharpScript.ReadUnit("public class C { public C() { } public void M() { const long k = 5; } }");
        var analysis = CSharpInterpreter.Analyze(unit);
        var declarations = Descend(unit).OfType<Variable>()
            .Where(static v => v.IsConst && v.Name == "k")
            .DistinctBy(static v => v.Id)
            .ToArray();
        await Assert.That(declarations.Length).IsEqualTo(1);
        var metadata = analysis.GetMetadata<ConstantValueMetadata>(declarations[0]);
        await Assert.That(metadata).IsNotNull();
        await Assert.That(metadata!.Value).IsEqualTo(5L);
    }

    private static IEnumerable<Node> Descend(Node node) {
        yield return node;
        foreach (var child in node.Children) {
            if (child is null)
                continue;
            foreach (var descendant in Descend(child))
                yield return descendant;
        }
    }
}
