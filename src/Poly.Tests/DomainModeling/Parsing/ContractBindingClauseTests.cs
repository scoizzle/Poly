using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Dsl;
using Poly.Grammar;

namespace Poly.Tests.DomainModeling.Parsing;

/// <summary>
/// A <c>bind</c> has no trailing receiver clause: it prints canonically as
/// <c>Name: bind Contract Endpoint to Action param</c> and round-trips. The superseded
/// <c>where</c> / <c>broadcast</c> trailing words are no longer accepted clauses.
/// </summary>
public sealed class ContractBindingClauseTests {
    private const string StatelessBindingDocument = """
        domain D

        C: contract internal src v1 {
          P: value {
            slot: Text
          }
          E: outbound event P
        }

        Feed: entity {
          slot: Text
          Handle: action (request: P) {
          }
        }

        """;

    private static (Domain Root, string Text) PrintRoundTrip(string poly) {
        var session = DomainSession.Create(DslSyntaxTree.Parse(poly).Uses, SessionOptions.Bare(TestCatalogs.Core));
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
            .ApplyAndAnalyze(new PolyDslParser(poly, session).Parse(), session: session);
        if (!result.Succeeded)
            throw new InvalidOperationException(result.FailureSummary);
        return (result.Root!, new DomainDslPrinter(session).Print(result.Root!));
    }

    [Test]
    public async Task Print_BindingWithoutClause_RoundTripsCanonically() {
        const string poly = StatelessBindingDocument +
            "Observe: bind C E to Handle request\n";

        var (root, text) = PrintRoundTrip(poly);
        await Assert.That(text).Contains("Observe: bind C E to Handle request\n");
        await Assert.That(text).DoesNotContain("where");
        await Assert.That(text).DoesNotContain("broadcast");
        await Assert.That(root.ContractBindings.Single().LocalParameterName).IsEqualTo("request");

        var (_, reprinted) = PrintRoundTrip(text);
        await Assert.That(reprinted).IsEqualTo(text);
    }

    [Test]
    public async Task Outline_BindingSpan_IsTheBindLineWithoutClause() {
        const string doc = "domain D\nB: bind C E to Go request\nX: entity { N: Text }\n";
        var outline = DslOutline.Build(doc);
        var bind = outline.Roots.Single(node => node.Kind == "bind");
        await Assert.That(doc[bind.StartOffset..bind.EndOffset])
            .IsEqualTo("B: bind C E to Go request");
    }

    [Test]
    [Arguments("B: bind C E to Go request where slot == request.slot")]
    [Arguments("B: bind C E to Go request where")]
    [Arguments("B: bind C E to Go request where slot request.slot")]
    [Arguments("B: bind C E to Go request where slot = request.slot")]
    [Arguments("B: bind C E to Go request where slot == request")]
    [Arguments("B: bind C E to Go request where slot == request.")]
    [Arguments("B: bind C E to Go request where == request.slot")]
    [Arguments("B: bind C E to Go request where slot == other.slot")]
    [Arguments("B: bind C E to Go request where slot == request.slot where slot == request.slot")]
    [Arguments("B: bind C E to Go request where slot == request.slot broadcast")]
    [Arguments("B: bind C E to Go request broadcast where slot == request.slot")]
    [Arguments("B: bind C E to Go request broadcast broadcast")]
    [Arguments("B: bind C E to Go request broadcast")]
    public async Task Parse_TrailingReceiverClause_IsPositionedGrammarError(string bindLine) {
        var doc = "domain D\n" + bindLine + "\n";
        var error = Assert.Throws<GrammarException>(() => new PolyDslParser(doc).Parse());
        await Assert.That(error).IsNotNull();
        await Assert.That(error!.Line).IsGreaterThan(0);
        await Assert.That(error.Column).IsGreaterThan(0);
    }

    [Test]
    public async Task Parse_BindFollowedByDeclarationNamedWhere_IsNotAClause_AndRoundTrips() {
        const string poly = StatelessBindingDocument +
            "Observe: bind C E to Handle request\n" +
            "where: entity {\n" +
            "  N: Text\n" +
            "}\n";
        var (root, text) = PrintRoundTrip(poly);
        var binding = root.ContractBindings.Single();
        await Assert.That(binding.LocalParameterName).IsEqualTo("request");
        await Assert.That(root.Types.OfType<Entity>().Any(entity => entity.Name == "where")).IsTrue();
        await Assert.That(text).Contains("where: entity");

        var (_, reprinted) = PrintRoundTrip(text);
        await Assert.That(reprinted).IsEqualTo(text);
    }

    [Test]
    public async Task Parse_BindFollowedByEnumNamedBroadcast_IsNotAClause_AndRoundTrips() {
        const string poly = StatelessBindingDocument +
            "Observe: bind C E to Handle request\n" +
            "broadcast: enum { Low, High }\n";
        var (root, text) = PrintRoundTrip(poly);
        var binding = root.ContractBindings.Single();
        await Assert.That(binding.LocalParameterName).IsEqualTo("request");
        await Assert.That(root.Types.OfType<EnumType>().Any(enumType => enumType.Name == "broadcast")).IsTrue();
        await Assert.That(text).Contains("broadcast: enum");

        var (_, reprinted) = PrintRoundTrip(text);
        await Assert.That(reprinted).IsEqualTo(text);
    }
}
