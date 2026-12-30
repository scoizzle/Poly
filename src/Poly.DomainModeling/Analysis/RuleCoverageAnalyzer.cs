using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Analysis;

/// <summary>Lint-only: rule coverage hints; writes no metadata others read.</summary>
internal sealed class RuleCoverageAnalyzer : INodeAnalyzer {
    public const string Id = "DomainRuleCoverageAnalyzer";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(RequiredPropertiesMetadata)];
    public IReadOnlyList<Type> Produces => [];
    // Reads RequiredPropertiesMetadata published by RequiredPropertiesPass.
    public void Analyze(AnalysisContext context, Node node) {

        if (node is Domain domain) {
            ValidateDomain(context, domain);
            return;
        }

        this.AnalyzeChildren(context, node);
    }

    private static void ValidateDomain(AnalysisContext context, Domain domain) {
        DomainAnalysis.ForEachEntity(domain, entity => {
            var requiredMeta = context.GetMetadata<RequiredPropertiesMetadata>(entity);
            if (requiredMeta is null || requiredMeta.RequiredProperties.Count == 0) return;

            foreach (var action in entity.Actions) {
                ValidateAction(context, action, requiredMeta.RequiredProperties);
            }
        });
    }

    private static void ValidateAction(AnalysisContext context, Action action, IReadOnlyList<Property> requiredProperties) {
        // Transition PRESENCE is a raw effect-walk check, not the capability's
        // TransitionTargets: that view only holds targets that resolved via the
        // catalog, so a transition to a nonexistent stage would be silently skipped.
        // (Invalid targets are EffectAnalyzer's error domain; we just don't drop
        // the coverage check for them.)
        var hasStageTransition = EffectHelpers.FlattenEffects(action.Effects).Any(static e => e is StageTransitionEffect);
        if (!hasStageTransition) return;

        var coveredNames = EffectHelpers.FlattenEffects(action.Effects)
            .OfType<AssignEffect>()
            .Select(static ae => ae.Target)
            .OfType<PropertyAccess>()
            .Select(static pa => pa.Name)
            .ToHashSet(StringComparer.Ordinal);

        var missing = requiredProperties
            .Where(rp => !coveredNames.Contains(rp.Name))
            .ToArray();

        if (missing.Length > 0) {
            context.ReportHint(
                action,
                $"Action '{action.Name}' transitions to a new stage but has coverage gaps: one or more required properties are not assigned in mutation effects.",
                DomainModelDiagnosticCodes.RuleCoverage);
        }
    }
}