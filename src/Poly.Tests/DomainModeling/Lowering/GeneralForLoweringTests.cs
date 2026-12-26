using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>#409 slice 6: the general <c>for</c> lowers to a loop; it never lowers to nothing.</summary>
public class GeneralForLoweringTests {
    private static EffectLoweringPass Pass() =>
        new(new Entity("Source", [], Actions: [], [], []), LoweringFixtures.MinimalContext(new Parameter("entity")));

    [Test]
    public async Task GeneralFor_Route_LowersToForEachLoop() {
        var effect = new ForEachEffect("line", "lines", null, []);

        var node = Pass().TryLowerVmNode(effect);

        var nodes = ((Block)node).Nodes;
        await Assert.That(nodes.Count).IsEqualTo(2);
        await Assert.That(nodes[0] is Invoke { Delegate: Member { MemberName: "RequireCollection" } }).IsTrue();
        await Assert.That(nodes[1]).IsTypeOf<ForEachLoop>();
    }
}