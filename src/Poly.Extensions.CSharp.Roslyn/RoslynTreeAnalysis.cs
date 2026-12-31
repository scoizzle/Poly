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
    IReadOnlyList<(Node Node, object? Value)> constants,
    IReadOnlyList<Node>? checkedArithmetic = null,
    IReadOnlyList<Node>? writtenVariables = null) : INodeAnalyzer {
    public const string Id = "RoslynBinder";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        foreach (var (member, resolved) in members)
            context.SetResolvedMember(member, resolved);
        foreach (var (typed, type) in types)
            context.SetResolvedType(typed, type);
        foreach (var (constantNode, constant) in constants)
            context.SetMetadata(constantNode, new ConstantValueMetadata(constant));
        if (checkedArithmetic is not null) {
            foreach (var checkedNode in checkedArithmetic)
                context.SetMetadata(checkedNode, CheckedArithmeticMetadata.Instance);
        }
        if (writtenVariables is not null) {
            foreach (var writtenNode in writtenVariables)
                context.SetMetadata(writtenNode, WrittenVariableMetadata.Instance);
        }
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
    internal required IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite> Sites { get; init; }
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
