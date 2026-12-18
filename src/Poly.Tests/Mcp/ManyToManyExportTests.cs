using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.Mcp;

/// <summary>
/// F33: a ManyToMany relationship has no shipped DSL spelling, so export_dsl fails closed
/// instead of silently printing `many` and degrading the cardinality on round-trip.
/// </summary>
public class ManyToManyExportTests {
    [Test]
    public async Task ExportDsl_WithManyToMany_FailsClosedNamingRelationship() {
        var (sessionId, _) = McpTestTools.Store.Create("MnM");
        await Assert.That(McpTestTools.Surface.Define(sessionId, """
            domain MnM
            Order: entity { }
            Item: entity { }
            """).Success).IsTrue();
        var rel = McpTestTools.Store.Evolve(sessionId, (domain, session, _) =>
            new DomainEvolution(TestCatalogs.Core, domain).Evolve()
                .AddRelationship("OrderItems", "Order", "Item", RelationshipCardinality.ManyToMany)
                .Apply(session: session));
        await Assert.That(rel?.Succeeded).IsTrue();

        var export = McpTestTools.Surface.Export(sessionId, "dsl");
        await Assert.That(export.Success).IsFalse();
        await Assert.That(export.Summary).Contains("OrderItems");
        await Assert.That(export.Summary).Contains("ManyToMany");
    }

    [Test]
    public async Task ExportDsl_WithN1Relationships_StillExports() {
        var (sessionId, _) = McpTestTools.Store.Create("N1");
        await Assert.That(McpTestTools.Surface.Define(sessionId, """
            domain N1
            Item: entity { }
            Order: entity {
              OrderItems: many Item
            }
            """).Success).IsTrue();

        var export = McpTestTools.Surface.Export(sessionId, "dsl");
        await Assert.That(export.Success).IsTrue();
        await Assert.That(export.Content).Contains("OrderItems: many Item");
    }
}