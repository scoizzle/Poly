using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Effective resolved type facts for a property, action parameter, result member or
/// named constrained type. <see cref="Constraints"/> are the effective constraints after
/// normalization; <see cref="NamedType"/> / reference names preserve the authored provenance.
/// </summary>
public sealed record EffectiveTypeMetadata(
    string TypeName,
    IReadOnlyList<Constraint> Constraints,
    string? NamedType = null,
    string? ReferenceOwner = null,
    string? ReferenceMember = null) : IAnalysisMetadata;

/// <summary>
/// Reports normalization-recorded type-reference issues (DMTYPE001/2/3/5) at their owning
/// node, validates named constrained type declaration facets (DMTYPE004), and publishes
/// <see cref="EffectiveTypeMetadata"/> for consumers such as code generation.
/// </summary>
internal sealed class DomainTypeReferenceAnalyzer : INodeAnalyzer {
    public const string Id = "DomainTypeReferenceAnalyzer";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [];
    public IReadOnlyList<Type> Produces => [typeof(EffectiveTypeMetadata)];

    public void Analyze(AnalysisContext context, Node node) {
        switch (node) {
            case Property property:
                ReportIssue(context, property, property.Type);
                Publish(context, property, property.Type, property.Constraints);
                break;
            case NamedConstrainedType named:
                ReportIssue(context, named, named.BaseType);
                foreach (var invalid in named.Constraints.Where(static c => !IsValueFacet(c))) {
                    context.ReportError(
                        named,
                        $"Named type '{named.Name}' cannot declare {DescribeFacet(invalid)}; named constrained types accept only value facets (length, range, pattern, equals).",
                        DomainModelDiagnosticCodes.InvalidTypeFacet);
                }
                break;
            case InvocationResult.Member member:
                ReportIssue(context, member, member.Type);
                Publish(context, member, member.Type, member.Constraints);
                break;
            case DomainFunction function:
                ReportIssue(context, function, function.ReturnType);
                break;
        }

        this.AnalyzeChildren(context, node);
    }

    private static void ReportIssue(AnalysisContext context, Node owner, DomainTypeReference reference) {
        if (reference.Issue is not { } issue)
            return;
        context.ReportError(owner, issue.Message, issue.Code);
    }

    private static void Publish(AnalysisContext context, Node node, DomainTypeReference reference, IReadOnlyList<Constraint> constraints) {
        context.SetMetadata(node, new EffectiveTypeMetadata(
            reference.TypeName,
            constraints,
            reference.NamedType,
            reference.ReferenceOwner,
            reference.ReferenceMember));
    }

    private static bool IsValueFacet(Constraint constraint) =>
        constraint is LengthConstraint or RangeConstraint or PatternConstraint or EqualityConstraint;

    private static string DescribeFacet(Constraint constraint) => constraint switch {
        OptionalConstraint => "'optional'",
        UniqueConstraint => "'unique'",
        PrefixedConstraint => "'prefixed(...)'",
        DefaultValueConstraint => "'default(...)'",
        _ => $"'{constraint.GetType().Name}'",
    };
}
