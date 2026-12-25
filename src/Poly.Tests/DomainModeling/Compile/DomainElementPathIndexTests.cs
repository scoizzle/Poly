using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.Extensions.Product;
using Poly.Tests.DomainModeling.Lowering;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// <see cref="DomainElementPath.Index"/> answers for every node what <see cref="DomainElementPath.Resolve"/> answers
/// with a walk per node. Both are kept: Resolve stops at the node for a single lookup and the index serves a batch, so
/// this pins that the two walks agree, over every node of every lowerable golden domain.
/// </summary>
public class DomainElementPathIndexTests {
    [Test]
    public async Task Index_EveryNodeOfEveryGoldenDomain_MatchesResolve() {
        var compiler = new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds));
        var mismatches = new List<string>();
        var checkedNodes = 0;
        foreach (var golden in GoldenDomains.Lowerable) {
            if (compiler.Analyze(golden.Poly, golden.Path).Domain is not { } domain) {
                mismatches.Add($"{golden.Name}: no analyzed domain");
                continue;
            }
            var paths = DomainElementPath.Index(domain);
            foreach (var node in ActionScopeTouchShapeTests.PreOrder(domain)) {
                checkedNodes++;
                var expected = DomainElementPath.Resolve(domain, node);
                var actual = paths.Resolve(node);
                if (!string.Equals(expected, actual, StringComparison.Ordinal))
                    mismatches.Add($"{golden.Name}: {node.GetType().Name} {expected} != {actual}");
            }
        }

        await Assert.That(checkedNodes).IsGreaterThan(0);
        await Assert.That(mismatches).IsEmpty();
    }
}
