using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.ConstantFolding;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>
/// Stamps the types and members the Roslyn lowering found into the shared analysis metadata. Names, overloads and the
/// bound operation decide which nodes a construct becomes, so they are resolved while the tree is built and only
/// recorded here; the shared conversion pass then reads those facts and classifies every site.
/// </summary>
internal sealed class RoslynBinder(
    IReadOnlyList<(Node Node, ITypeDefinition Type)> types,
    IReadOnlyList<(Node Node, ITypeMember Member)> members,
    IReadOnlyList<(Node Node, object? Value)> constants) : INodeAnalyzer {
    public const string Id = "RoslynBinder";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        foreach (var (member, resolved) in members)
            context.SetResolvedMember(member, resolved);
        foreach (var (typed, type) in types)
            context.SetResolvedType(typed, type);
        foreach (var (constantNode, constant) in constants)
            context.SetMetadata(constantNode, new ConstantValueMetadata(constant));
    }
}

internal sealed class RoslynTreeDocument {
    public required string Document { get; init; }
    public required CompilationUnitNode Root { get; init; }
    public required IReadOnlyList<RoslynGap> Gaps { get; init; }
    public required AnalysisResult Analysis { get; init; }
    public required IReadOnlyList<ConversionFact> TreeFacts { get; init; }
}

internal sealed class RoslynTreeReport {
    public List<RoslynTreeDocument> Documents { get; } = [];
    public List<ConversionFact> TreeDerivedFacts { get; } = [];
    public List<RoslynGap> Gaps { get; } = [];
}

internal static class RoslynTreeAnalyzer {
    public static RoslynTreeDocument Analyze(
        string document, SyntaxTree tree, CSharpCompilation compilation, bool includeExplicit,
        IReadOnlySet<string>? errorMembers, CancellationToken cancellationToken) {
        var model = compilation.GetSemanticModel(tree);
        var types = new RoslynTypeSystem(compilation);
        var lowering = new RoslynLowering(document, tree, model, compilation, types, cancellationToken);
        var lowered = lowering.Lower();
        // Local wiring until Poly.Extensions.Ingestion's shared post-lowering seam lands.
        var analyzer = new AnalyzerBuilder()
            .AddAnalyzer(new RoslynBinder(lowered.Types, lowered.Members, lowered.Constants))
            .UseConversionMetadata()
            .Build();
        var analysis = analyzer.Analyze(
            lowered.Root,
            settings: AnalysisSettings.Default.With<ITypeSystem>(types));
        var facts = new List<ConversionFact>();
        var gaps = lowered.Gaps.ToList();
        foreach (var conversion in analysis.GetConversions()) {
            cancellationToken.ThrowIfCancellationRequested();
            if (!conversion.IsImplicit && !includeExplicit)
                continue;
            if (!lowered.Sites.TryGetValue((conversion.Node.Id, conversion.IsImplicit), out var site)) {
                var location = conversion.Span ?? conversion.Node.Location;
                gaps.Add(new RoslynGap(
                    $"conversion-node:{conversion.Node.GetType().Name}", "tree-unsited", document,
                    location is { } located
                        ? new SourceSpan(document, located.Line, located.Column, located.EndLine, located.EndColumn)
                        : null,
                    null));
                continue;
            }
            var fact = ConversionFactAdapter.From(
                conversion, analysis.TypeSystem, RoslynCSharpFrontEnd.LanguageName, site.Span, site.Name, site.Member);
            if (site.Member is not null && errorMembers?.Contains(site.Member) == true)
                fact = new ConversionFact(fact.Language, fact.Span, fact.SourceType, fact.TargetType, fact.Kind,
                    fact.IsImplicit, fact.Site, fact.InnerKind, fact.Category,
                    fact.Traits | ConversionTraits.UnsoundRegion, fact.Method, fact.Member, fact.Constant, fact.Occurrence);
            facts.Add(fact);
        }
        return new RoslynTreeDocument {
            Document = document,
            Root = lowered.Root,
            Gaps = gaps,
            Analysis = analysis,
            TreeFacts = facts,
        };
    }
}
