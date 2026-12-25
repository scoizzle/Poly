using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.Extensions.Dsl;

namespace Poly.Tests.DomainModeling.Parsing;

public class PrefixedIdParsingTests {
    private static (Domain Domain, AnalysisResult Analysis, DomainSession Session) Parse(string poly) {
        var uses = DslSyntaxTree.Parse(poly).Uses;
        var session = ParitySessions.Create(uses);
        var changes = new PolyDslParser(poly, session).Parse();
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(changes, session: session);
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ", result.Analysis.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => d.Message)));
        return (result.Root!, result.Analysis, session);
    }

    [Test]
    public async Task Prefixed_Constraint_ParsesAndPrintsCanonically() {
        const string Poly = """
            domain Ids
            uses persistence

            Item: entity key(Id) {
              Id: Text unique prefixed("prop_")
              Label: Text
            }
            """;

        var (domain, _, session) = Parse(Poly);
        var item = domain.Types.OfType<Entity>().Single(e => e.Name == "Item");
        var id = item.Properties.Single(p => p.Name == "Id");
        await Assert.That(id.Constraints.OfType<PrefixedConstraint>().Single().Prefix).IsEqualTo("prop_");
        await Assert.That(id.Constraints.OfType<UniqueConstraint>().Any()).IsTrue();

        var printed = new DomainDslPrinter(session).Print(domain);
        await Assert.That(printed).Contains("Id: Text unique prefixed(\"prop_\")");

        var reparsed = Parse(printed);
        var reparsedId = reparsed.Domain.Types.OfType<Entity>().Single(e => e.Name == "Item")
            .Properties.Single(p => p.Name == "Id");
        await Assert.That(reparsedId.Constraints.OfType<PrefixedConstraint>().Single().Prefix).IsEqualTo("prop_");
        await Assert.That(new DomainDslPrinter(session).Print(reparsed.Domain)).IsEqualTo(printed);
    }

    [Test]
    public async Task Prefixed_Constraint_PrefixEscapesRoundTrip() {
        const string Poly = """
            domain Ids
            uses persistence

            Item: entity {
              Id: Text prefixed("a\"b\\")
            }
            """;

        var (domain, _, session) = Parse(Poly);
        var printed = new DomainDslPrinter(session).Print(domain);
        var reparsed = Parse(printed);
        var prefix = reparsed.Domain.Types.OfType<Entity>().Single().Properties.Single()
            .Constraints.OfType<PrefixedConstraint>().Single().Prefix;
        await Assert.That(prefix).IsEqualTo("a\"b\\");
    }

    [Test]
    public async Task Prefixed_EmptyPrefix_IsAPositionedParseError() {
        const string Poly = """
            domain Ids
            Item: entity {
              Id: Text prefixed("")
            }
            """;

        await Assert.That(() => new PolyDslParser(Poly).Parse()).Throws<FormatException>();
    }
}
