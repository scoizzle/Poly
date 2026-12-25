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
    public IReadOnlyList<FailurePathFact> TreeFailures { get; set; } = [];
    public IReadOnlyList<AnalysisFinding> TreeFindings { get; set; } = [];
    public IReadOnlyList<BoundaryCandidateFact> BoundaryCandidates { get; set; } = [];
    internal required IReadOnlyDictionary<(NodeId Node, bool IsImplicit), RoslynSite> Sites { get; init; }
    internal required IReadOnlySet<string>? ErrorMembers { get; init; }
}

internal sealed class RoslynTreeReport {
    public List<RoslynTreeDocument> Documents { get; } = [];
    public List<ConversionFact> TreeDerivedFacts { get; } = [];
    public List<FailurePathFact> TreeDerivedFailures { get; } = [];
    public List<AnalysisFinding> TreeDerivedFindings { get; } = [];
    public List<BoundaryCandidateFact> BoundaryCandidates { get; } = [];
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
        // The shared post-lowering seam: the binder publishes resolved facts, then the shared passes read them.
        var analysis = SharedPackageAnalysis.Analyze(
            lowered.Root, types, new RoslynBinder(lowered.Types, lowered.Members, lowered.Constants));
        var facts = new List<ConversionFact>();
        var failures = new List<FailurePathFact>();
        var findings = new List<AnalysisFinding>();
        var conversionDiagnostics = new Dictionary<NodeId, Queue<Poly.AbstractSyntax.Analysis.Diagnostic>>();
        foreach (var diagnostic in analysis.Diagnostics.Where(static item => item.Code == "CNV0001")) {
            var key = diagnostic.Node.Id;
            if (!conversionDiagnostics.TryGetValue(key, out var queue))
                conversionDiagnostics[key] = queue = new();
            queue.Enqueue(diagnostic);
        }
        Poly.AbstractSyntax.Analysis.Diagnostic? TakeConversionDiagnostic(Node node) {
            var effective = analysis.GetEffectiveNode(node);
            foreach (var candidate in new[] { node.Id, effective.Id }.Distinct()) {
                if (conversionDiagnostics.TryGetValue(candidate, out var queue) && queue.Count > 0)
                    return queue.Dequeue();
            }
            return null;
        }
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
            if (TakeConversionDiagnostic(conversion.Node) is { } diagnostic)
                findings.Add(AnalysisFinding.ForConversion(fact, diagnostic.Code ?? "CNV0001",
                    SeverityText(diagnostic.Severity), diagnostic.Message));
        }
        foreach (var failure in analysis.GetFailurePaths()) {
            cancellationToken.ThrowIfCancellationRequested();
            if (!lowered.Sites.TryGetValue((failure.Node.Id, true), out var site)) {
                var location = failure.Node.Location;
                gaps.Add(new RoslynGap(
                    $"failure-node:{failure.Node.GetType().Name}", "tree-unsited", document,
                    location is { } located
                        ? new SourceSpan(document, located.Line, located.Column, located.EndLine, located.EndColumn)
                        : null,
                    null));
                continue;
            }
            var fact = FailurePathFactAdapter.From(failure, RoslynCSharpFrontEnd.LanguageName, site.Span, site.Member);
            if (site.Member is not null && errorMembers?.Contains(site.Member) == true) {
                fact = new FailurePathFact(fact.Language, fact.Span, fact.Member, fact.Kind, fact.Site, fact.Category,
                    fact.Handler, fact.Propagation, fact.Crossing, fact.Traits | FailurePathTraits.UnsoundRegion,
                    fact.Code, fact.Severity, fact.Message, fact.Transaction, fact.Occurrence);
            }
            failures.Add(fact);
            findings.Add(AnalysisFinding.ForFailure(fact));
        }
        var boundaryCandidates = new List<BoundaryCandidateFact>();
        foreach (var candidate in analysis.GetBoundaryCandidates()) {
            cancellationToken.ThrowIfCancellationRequested();
            if (!lowered.Sites.TryGetValue((candidate.Node.Id, true), out var site)) {
                var location = candidate.Node.Location;
                gaps.Add(new RoslynGap(
                    $"boundary-node:{candidate.Node.GetType().Name}", "tree-unsited", document,
                    location is { } located
                        ? new SourceSpan(document, located.Line, located.Column, located.EndLine, located.EndColumn)
                        : null,
                    candidate.Member));
                continue;
            }
            var callableId = candidate.Caller?.Id
                ?? new FailureCallable(RoslynCSharpFrontEnd.LanguageName, candidate.Member, []).Id;
            boundaryCandidates.Add(new BoundaryCandidateFact(
                RoslynCSharpFrontEnd.LanguageName, site.Span, candidate.Site, site.Member ?? candidate.Member,
                callableId, candidate.SinkKind, candidate.CommandKind, candidate.CommandText,
                candidate.SinkArgumentCount, candidate.Awaited, candidate.Returned, candidate.DiscardedTask,
                candidate.AsyncVoidEnclosing, candidate.CatchContext, candidate.Handler));
        }
        return new RoslynTreeDocument {
            Document = document,
            Root = lowered.Root,
            Gaps = gaps,
            Analysis = analysis,
            TreeFacts = facts,
            TreeFailures = failures,
            TreeFindings = findings,
            BoundaryCandidates = boundaryCandidates,
            Sites = lowered.Sites,
            ErrorMembers = errorMembers,
        };
    }

    private static string SeverityText(Poly.AbstractSyntax.Analysis.DiagnosticSeverity severity) => severity switch {
        Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Error => "error",
        Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Warning => "warning",
        Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Information => "information",
        Poly.AbstractSyntax.Analysis.DiagnosticSeverity.Hint => "hint",
        _ => throw new ArgumentOutOfRangeException(nameof(severity), severity, "Unknown diagnostic severity."),
    };
}
