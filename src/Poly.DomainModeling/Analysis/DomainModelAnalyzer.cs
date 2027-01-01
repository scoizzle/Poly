using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Compatibility door for tests. Product analyze is <see cref="DomainSession.Analyze"/>,
/// which binds the authoring session. This analyzes with the session bound to the
/// domain, or, when none is bound, a session loaded from the core catalog for the
/// domain's <c>uses</c> ids (an id the core catalog does not know throws).
/// </summary>
public static class DomainModelAnalyzer {
    /// <summary>
    /// Core's analysis passes in registration order: the schedule. The session
    /// owns them via <see cref="Compile.CoreLibrary"/>; libraries append flags
    /// after this list.
    /// </summary>
    internal static IReadOnlyList<INodeAnalyzer> CorePasses(
        ExpressionMeaning? meaning = null,
        ExpressionFormRegistry? forms = null) => [
        new DirectRelationshipAnalyzer(),
        new StructuralDomainAnalyzer(),
        new InitialStageAnalyzer(),
        new DomainCatalogPass(),
        new DomainTypeReferenceAnalyzer(),
        new NavigationReadAnalyzer(),
        new ConstraintCoveragePass(),
        new ExpressionTypeAnalyzer(meaning, forms),
        new PolicyConstraintAnalyzer(),
        new ConstraintQualityAnalyzer(),
        new ContractIntegrationAnalyzer(),
        new ViewAnalyzer(),
        new RequiredPropertiesPass(),
        new ConstraintPropagationAnalyzer(),
        new EffectFactsPass(),
        new EffectInvariantAnalyzer(),
        new NumericDivisionAnalyzer(),
        new EntityStructureAnalyzer(),
        new ActorPolicyAuthorizationAnalyzer(),
        new VisibilityAnalyzer(),
        new ActionRouteAnalyzer(),
        new FailureMessageAnalyzer(),
        new HubAnalyzer(),
        new PortAnalyzer(),
        new SeedAnalyzer(),
        new ConstructionInvariantAnalyzer(),
        new ActionParameterEnvelopePass(),
        new EffectAnalyzer(),
        new ImplicitPostconditionAnalyzer(),
        new CapabilityAnalyzer(),
        new BehaviorPass(),
        new SubscriptionAnalyzer(),
        new UntypedExpressionPass(),
        new EffectTopologyPass(),
        new OwnershipAggregatePass(),
        new RuntimeContractAnalyzer(),
        new CommitGroupPlanPass(),
        new ActionEntryPlanPass(),
        new ActionReadPlanPass(),
        new EntityCreationReachabilityAnalyzer(),
        new RuleCoverageAnalyzer(),
        new CrossReferencePass(),
        new UnwrittenRelationshipPass(),
        new AuthoringSuggestionAnalyzer(),
    ];

    public static AnalysisResult Analyze(Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        return RuntimeAnalysisCache.Session(domain).Analyze(domain);
    }

    /// <summary>
    /// Analyzes <paramref name="domain"/> and requires a product catalog for
    /// non-failed trees. Prefer for runtime/export entrypoints that cannot proceed
    /// without <see cref="DomainCatalogMetadata"/>.
    /// </summary>
    public static AnalysisResult AnalyzeRequiringCatalog(Domain domain) {
        var analysis = Analyze(domain);
        RequireCatalog(analysis, domain);
        return analysis;
    }

    /// <summary>
    /// Fail closed when a successful analysis is missing <see cref="DomainCatalogMetadata"/>.
    /// Analyses that already have errors may omit the catalog; callers inspect diagnostics.
    /// </summary>
    public static void RequireCatalog(AnalysisResult analysis, Domain domain) {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(domain);
        // PR 68: HasStructuralFailure collapsed into HasErrors — same early-return.
        if (analysis.HasErrors)
            return;
        if (analysis.GetCatalog(domain) is null)
            throw new InvalidOperationException(
                $"Domain analysis for '{domain.Name}' did not produce {nameof(DomainCatalogMetadata)}.");
    }

}

public static class DomainModelAnalysisBuilderExtensions {
    extension(AnalyzerBuilder builder) {
        public AnalyzerBuilder UseDomainModelAnalysisPipeline(
            ExpressionMeaning? meaning = null,
            ExpressionFormRegistry? forms = null) {
            // Registration order is the schedule. Waves are comments, not a scheduler.
            foreach (var pass in DomainModelAnalyzer.CorePasses(meaning, forms))
                builder.AddAnalyzer(pass);
            return builder;
        }
    }
}