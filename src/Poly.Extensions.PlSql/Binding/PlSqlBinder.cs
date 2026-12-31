using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

namespace Poly.Extensions.PlSql.Binding;

/// <summary>
/// Stamps the types and members the lowering found. Names, overloads and named arguments decide which node a call becomes,
/// so they are resolved while the nodes are built and only recorded here; the shared conversion pass then reads these facts.
/// </summary>
internal sealed class PlSqlBinder(
    IReadOnlyList<(Node Node, ITypeDefinition Type)> types,
    IReadOnlyList<(Node Node, ITypeMember Member)> members,
    IReadOnlyList<(Node Node, IAnalysisMetadata Metadata)>? facts = null) : INodeAnalyzer {
    public const string Id = "PlSqlBinder";
    public string PassName => Id;

    public void Analyze(AnalysisContext context, Node node) {
        foreach (var (member, resolved) in members)
            context.SetResolvedMember(member, resolved);
        foreach (var (typed, type) in types)
            context.SetResolvedType(typed, type);
        foreach (var (factNode, fact) in facts ?? []) {
            switch (fact) {
                case ValueNullabilityMetadata nullability:
                    context.SetMetadata(factNode, nullability);
                    break;
                case PredicateContextMetadata predicate:
                    context.SetMetadata(factNode, predicate);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown PL/SQL analysis fact '{fact.GetType().Name}'.");
            }
        }
    }
}
