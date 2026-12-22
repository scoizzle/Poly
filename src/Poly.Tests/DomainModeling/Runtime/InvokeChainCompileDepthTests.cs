using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Dsl;
using Poly.Interpretation.Vm.Abi;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Runtime;

/// <summary>
/// #1115 structural compile-depth guard: deferred ABI compilation drains invoked callee bodies from
/// one outermost worklist, so compiling a 1,000-link chain nests callable body compiles at most two
/// deep instead of once per link. No wall clock is involved.
/// </summary>
public class InvokeChainCompileDepthTests {
    private static string Chain(int links) {
        var actions = new List<string>(links);
        for (var i = 1; i < links; i++)
            actions.Add($"  A{i}: action {{ invoke A{i + 1} }}");
        actions.Add($"  A{links}: action {{ assign N to 1 }}");
        return "domain Chain\nA: entity {\n  N: Number default(0)\n" + string.Join("\n", actions) + "\n}\n";
    }

    [Test]
    public async Task InvokeChain_1000Links_CompilesAtConstantNestedDepth() {
        var changes = new PolyDslParser(Chain(1_000)).Parse();
        var domain = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .Apply(changes).Root;
        var executor = ModuleExec.For(domain);
        var created = executor.Create("A", new Dictionary<string, object?>());
        await Assert.That(created.Succeeded).IsTrue();

        AbiEmitter.ResetCallableCompileDepth();
        var outcome = executor.Invoke(created.Instance!, "A1");

        // The counted limit is kept intact until the analysis-time bound (TS-13), so the chain may
        // refuse with the typed depth stop; what matters is that compilation never recursed per link.
        if (!outcome.Succeeded)
            await Assert.That(outcome.DepthStop).IsEqualTo(ModuleDepthStop.InvokeChainTooDeep);
        await Assert.That(AbiEmitter.PeakCallableCompileDepth).IsGreaterThanOrEqualTo(1);
        await Assert.That(AbiEmitter.PeakCallableCompileDepth).IsLessThanOrEqualTo(2);
    }
}
