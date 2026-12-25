using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Tests.Ingestion;

public class RoslynTreeLoweringTests {
    private static (IngestResult Result, RoslynTreeReport Report) Read(string source, bool includeExplicit = true) {
        using var package = new RoslynPackage(("A.cs", source));
        var request = new SourcePackageRequest(
            "Demo", package.Root, package.Documents, references: RoslynPackage.Core,
            options: new Dictionary<string, string> {
                [RoslynCSharpFrontEnd.IncludeExplicitOption] = includeExplicit ? "true" : "false",
            });
        return new RoslynCSharpFrontEnd().IngestWithTreeReport(request);
    }

    private static IEnumerable<Node> Descendants(Node node) {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Descendants(child))
                yield return descendant;
    }

    private static string Describe(ConversionFact fact) =>
        $"{fact.SourceType} -> {fact.TargetType}: {fact.Kind}"
        + (fact.InnerKind is ConversionKind.None ? "" : $"/{fact.InnerKind}")
        + $" {fact.Category} return {(fact.IsImplicit ? "implicit" : "explicit")}";

    [Test]
    public async Task Lowering_RealDocument_ProducesPolyNodeTreeWithLocationsAndTypes() {
        const string source = """
            class C {
                long M(int x) {
                    long y = x;
                    if (y > 0) { return x; }
                    return y;
                }
            }
            """;
        var (_, report) = Read(source);
        var lowered = report.Documents.Single(static document => document.Document == "A.cs");
        await Assert.That(lowered.Root).IsTypeOf<CompilationUnitNode>();
        var type = lowered.Root.Types.Single();
        await Assert.That(type.Name).IsEqualTo("C");
        var method = type.Methods!.Single();
        await Assert.That(method.Name).IsEqualTo("M");
        await Assert.That(method.Body).IsTypeOf<Block>();

        var nodes = Descendants(lowered.Root).ToArray();
        await Assert.That(nodes.OfType<Assignment>().Any()).IsTrue();
        await Assert.That(nodes.OfType<IfStatement>().Any()).IsTrue();
        await Assert.That(nodes.OfType<Return>().Count()).IsEqualTo(2);
        await Assert.That(nodes.All(static node => node.Location is not null)).IsTrue();
        // The shared post-lowering seam ran the conversion pass over the lowered tree and stamped resolved types.
        await Assert.That(lowered.TreeResult.Conversions.Any(static fact =>
            fact.SourceType == "int" && fact.TargetType == "long" && fact.Site == "initializer")).IsTrue();
        await Assert.That(lowered.TreeResult.Conversions.Any(static fact =>
            fact.SourceType == "int" && fact.TargetType == "long" && fact.Site == "return")).IsTrue();
    }

    [Test]
    public async Task Lowering_UnsupportedConstructs_AreListedAsGaps() {
        const string source = """
            class C {
                string P => "x";
                int[] A() => [1];
            }
            """;
        var (result, report) = Read(source);
        var lowered = report.Documents.Single(static document => document.Document == "A.cs");
        var gaps = lowered.Gaps.Select(static gap => $"{gap.Construct} {gap.Code}").ToArray();
        await Assert.That(gaps.Any(static gap => gap.Contains("PropertyDeclaration", StringComparison.Ordinal))).IsTrue();
        await Assert.That(gaps.Any(static gap => gap.Contains("CollectionExpression", StringComparison.Ordinal))).IsTrue();
        // Unsupported constructs do not invent or remove public facts/coverage: the existing walker answer stands.
        await Assert.That(result.Coverage.IsComplete).IsTrue();
        await Assert.That(result.Conversions.Select(static fact => (fact.SourceType, fact.TargetType, fact.Site)))
            .IsEquivalentTo([("collection expression", "int[]", "return")]);
    }

    [Test]
    public async Task SharedAnalysis_OnLoweredTree_FindsExpectedConversions() {
        const string source = "class C { long M(int x) => x; }";
        var (_, report) = Read(source);
        var lowered = report.Documents.Single(static document => document.Document == "A.cs");
        var conversions = lowered.TreeResult.Conversions;
        await Assert.That(conversions.Count).IsGreaterThan(0);
        var conversion = conversions.Single(static item => item.SourceType == "int" && item.TargetType == "long");
        await Assert.That(conversion.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(conversion.Category).IsEqualTo("csharp.numeric.widening");
        await Assert.That(conversion.IsImplicit).IsTrue();
        await Assert.That(lowered.TreeFacts.Any(static fact => fact.SourceType == "int" && fact.TargetType == "long")).IsTrue();
    }

    [Test]
    public async Task RepresentativeFacts_FromTreeAnalysis_MatchExistingOutputAndArePinned() {
        const string source = "class C { long M(int x) => x; byte N() => 5; object O(int x) => x; }";
        var (result, report) = Read(source);
        var facts = result.Conversions.ToArray();
        await Assert.That(string.Join("\n", facts.Select(static fact => Describe(fact)).Order(StringComparer.Ordinal)))
            .IsEqualTo(string.Join("\n", new[] {
                "int -> long: Numeric csharp.numeric.widening return implicit",
                "int -> byte: Numeric csharp.numeric.constant return implicit",
                "int -> object: ReferenceOrBoxing csharp.boxing return implicit",
            }.Order(StringComparer.Ordinal)));
        await Assert.That(report.TreeDerivedFacts.Count).IsEqualTo(3)
            .Because("every representative conversion is produced by the shared conversion pass on the lowered tree");
        await Assert.That(report.TreeDerivedFacts.Select(static fact => fact.Id).Order(StringComparer.Ordinal)
            .SequenceEqual(facts.Select(static fact => fact.Id).Order(StringComparer.Ordinal))).IsTrue();
    }
}
