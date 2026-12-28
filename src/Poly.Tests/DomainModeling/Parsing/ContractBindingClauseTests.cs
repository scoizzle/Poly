using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Dsl;
using Poly.Grammar;

namespace Poly.Tests.DomainModeling.Parsing;

/// <summary>
/// Explicit event receiver clauses on <c>bind</c>: the optional <c>where Property == param.field</c>
/// clause and the trailing <c>broadcast</c> keyword print canonically and round-trip, and malformed
/// clauses are positioned grammar errors.
/// </summary>
public sealed class ContractBindingClauseTests {
    private const string BaseDocument = """
        domain D

        C: contract internal src v1 {
          P: value {
            slot: Text
            note: Text
          }
          E: outbound event P
        }

        Feed: entity {
          slot: Text
          note: Text default("")
          Go: action (request: P) {
            assign note to request.note
          }
        }

        """;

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
    public async Task Print_BindingWithWhere_RoundTripsCanonically() {
        const string poly = BaseDocument +
            "Observe: bind C E to Go request where slot == request.slot\n";

        var (root, text) = PrintRoundTrip(poly);
        await Assert.That(text).Contains("Observe: bind C E to Go request where slot == request.slot");
        var binding = root.ContractBindings.Single();
        await Assert.That(binding.ReceiverProperty).IsEqualTo("slot");
        await Assert.That(binding.ReceiverPayloadField).IsEqualTo("slot");
        await Assert.That(binding.Broadcast).IsFalse();

        var (_, reprinted) = PrintRoundTrip(text);
        await Assert.That(reprinted).IsEqualTo(text);
    }

    [Test]
    public async Task Print_BindingWithBroadcast_RoundTripsCanonically() {
        const string poly = BaseDocument +
            "Observe: bind C E to Go request broadcast\n";

        var (root, text) = PrintRoundTrip(poly);
        await Assert.That(text).Contains("Observe: bind C E to Go request broadcast");
        var binding = root.ContractBindings.Single();
        await Assert.That(binding.Broadcast).IsTrue();
        await Assert.That(binding.ReceiverProperty).IsNull();

        var (_, reprinted) = PrintRoundTrip(text);
        await Assert.That(reprinted).IsEqualTo(text);
    }

    [Test]
    public async Task Outline_BindingSpan_IncludesWhereAndBroadcastClauses() {
        const string whereDoc = "domain D\nB: bind C E to Go request where slot == request.slot\nX: entity { N: Text }\n";
        var whereOutline = DslOutline.Build(whereDoc);
        var whereBind = whereOutline.Roots.Single(node => node.Kind == "bind");
        await Assert.That(whereDoc[whereBind.StartOffset..whereBind.EndOffset])
            .IsEqualTo("B: bind C E to Go request where slot == request.slot");

        const string broadcastDoc = "domain D\nB: bind C E to Go request broadcast\nX: entity { N: Text }\n";
        var broadcastOutline = DslOutline.Build(broadcastDoc);
        var broadcastBind = broadcastOutline.Roots.Single(node => node.Kind == "bind");
        await Assert.That(broadcastDoc[broadcastBind.StartOffset..broadcastBind.EndOffset])
            .IsEqualTo("B: bind C E to Go request broadcast");
    }

    [Test]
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
    public async Task Parse_MalformedReceiverClause_IsPositionedGrammarError(string bindLine) {
        var doc = "domain D\n" + bindLine + "\n";
        var error = Assert.Throws<GrammarException>(() => new PolyDslParser(doc).Parse());
        await Assert.That(error).IsNotNull();
        await Assert.That(error!.Line).IsGreaterThan(0);
        await Assert.That(error.Column).IsGreaterThan(0);
    }

    [Test]
    public async Task Parse_WhereWithWrongPayloadParameter_IsPositionedAtTheParameter() {
        const string bindLine = "B: bind C E to Go request where slot == other.slot";
        var error = Assert.Throws<GrammarException>(() => new PolyDslParser("domain D\n" + bindLine + "\n").Parse());
        await Assert.That(error).IsNotNull();
        await Assert.That(error!.Line).IsEqualTo(2);
        await Assert.That(error.Column).IsEqualTo(bindLine.IndexOf("other", StringComparison.Ordinal) + 1);
    }

    [Test]
    public async Task Parse_BindFollowedByDeclarationNamedWhere_IsNotAReceiverClause_AndRoundTrips() {
        const string poly = StatelessBindingDocument +
            "Observe: bind C E to Handle request\n" +
            "where: entity {\n" +
            "  N: Text\n" +
            "}\n";
        var (root, text) = PrintRoundTrip(poly);
        var binding = root.ContractBindings.Single();
        await Assert.That(binding.ReceiverProperty).IsNull();
        await Assert.That(binding.ReceiverPayloadField).IsNull();
        await Assert.That(binding.Broadcast).IsFalse();
        await Assert.That(root.Types.OfType<Entity>().Any(entity => entity.Name == "where")).IsTrue();
        await Assert.That(text).Contains("where: entity");

        var (_, reprinted) = PrintRoundTrip(text);
        await Assert.That(reprinted).IsEqualTo(text);
    }

    [Test]
    public async Task Parse_BindFollowedByEnumNamedBroadcast_IsNotAReceiverClause_AndRoundTrips() {
        const string poly = StatelessBindingDocument +
            "Observe: bind C E to Handle request\n" +
            "broadcast: enum { Low, High }\n";
        var (root, text) = PrintRoundTrip(poly);
        var binding = root.ContractBindings.Single();
        await Assert.That(binding.ReceiverProperty).IsNull();
        await Assert.That(binding.ReceiverPayloadField).IsNull();
        await Assert.That(binding.Broadcast).IsFalse();
        await Assert.That(root.Types.OfType<EnumType>().Any(enumType => enumType.Name == "broadcast")).IsTrue();
        await Assert.That(text).Contains("broadcast: enum");

        var (_, reprinted) = PrintRoundTrip(text);
        await Assert.That(reprinted).IsEqualTo(text);
    }
}
