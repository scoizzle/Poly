using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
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
    IReadOnlyList<(Node Node, ITypeMember Member)> members) : INodeAnalyzer {
    public const string Id = "RoslynBinder";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        foreach (var (member, resolved) in members)
            context.SetResolvedMember(member, resolved);
        foreach (var (typed, type) in types)
            context.SetResolvedType(typed, type);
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
        string document, SyntaxTree tree, CSharpCompilation compilation, bool includeExplicit, CancellationToken cancellationToken) {
        var model = compilation.GetSemanticModel(tree);
        var types = new RoslynTypeSystem(compilation);
        var lowering = new RoslynLowering(document, tree, model, compilation, types, cancellationToken);
        var lowered = lowering.Lower();
        // Local wiring until Poly.Extensions.Ingestion's shared post-lowering seam lands; see the reported gap.
        var analyzer = new AnalyzerBuilder()
            .AddAnalyzer(new RoslynBinder(lowered.Types, lowered.Members))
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
            facts.Add(ConversionFactAdapter.From(
                conversion, analysis.TypeSystem, RoslynCSharpFrontEnd.LanguageName, site.Span, site.Name, site.Member));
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

internal static class RoslynFactReconciler {
    public static (List<ConversionFact> Facts, List<ConversionFact> TreeDerived, List<RoslynGap> Gaps) Reconcile(
        string document, IReadOnlyList<ConversionFact> walked, RoslynTreeDocument tree) {
        var remaining = tree.TreeFacts.ToList();
        var facts = new List<ConversionFact>(walked.Count);
        var treeDerived = new List<ConversionFact>();
        var gaps = new List<RoslynGap>(tree.Gaps);
        var gapKeys = new HashSet<(string Construct, string Code, SourceSpan? Span, string? Member)>();
        foreach (var gap in tree.Gaps)
            gapKeys.Add((gap.Construct, gap.Code, gap.Span, gap.Member));
        foreach (var fact in walked) {
            var index = remaining.FindIndex(candidate => SameFact(candidate, fact));
            if (index >= 0) {
                var candidate = remaining[index];
                remaining.RemoveAt(index);
                facts.Add(candidate);
                treeDerived.Add(candidate);
                continue;
            }
            facts.Add(fact);
            RecordGap($"walker-fallback:{fact.Site}:{fact.Kind}:{fact.Category ?? "none"}", "walker-fallback", fact.Span, fact.Member);
        }
        foreach (var extra in remaining)
            RecordGap($"tree-only:{extra.Site}:{extra.Kind}:{extra.Category ?? "none"}", "tree-only", extra.Span, extra.Member);
        return (facts, treeDerived, gaps);

        void RecordGap(string construct, string code, SourceSpan span, string? member) {
            if (!gapKeys.Add((construct, code, span, member)))
                return;
            gaps.Add(new RoslynGap(construct, code, document, span, member));
        }
    }

    private static bool SameFact(ConversionFact left, ConversionFact right) =>
        left.Language == right.Language
        && left.Span == right.Span
        && left.SourceType == right.SourceType
        && left.TargetType == right.TargetType
        && left.Kind == right.Kind
        && left.IsImplicit == right.IsImplicit
        && left.Site == right.Site
        && left.InnerKind == right.InnerKind
        && left.Category == right.Category
        && left.Traits == right.Traits
        && left.Method == right.Method
        && left.Member == right.Member
        && left.Constant == right.Constant;
}
