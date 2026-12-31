using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;

using ValueType = Poly.DomainModeling.Ontology.ValueType;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Evolution;

/// <summary>
/// Mutates an immutable domain. <see cref="Apply"/> applies a batch and does not analyze.
/// <see cref="ApplyAndAnalyze"/> is the analysis gate: on failure the proposal is discarded
/// and the original root is returned. There is no transaction; immutability is the rollback.
/// </summary>
public sealed class DomainEvolution {
    private readonly Domain _current;
    private readonly LibraryCatalog? _catalog;

    public DomainEvolution(Domain current) {
        _current = current ?? throw new ArgumentNullException(nameof(current));
    }

    /// <summary>An evolution whose unbound-session analyses resolve libraries over <paramref name="catalog"/>.</summary>
    public DomainEvolution(LibraryCatalog catalog, Domain current) {
        ArgumentNullException.ThrowIfNull(catalog);
        _current = current ?? throw new ArgumentNullException(nameof(current));
        _catalog = catalog;
    }

    public Domain Current => _current;

    /// <summary>
    /// Applies a batch of changes and does not analyze. Mutation errors reject the
    /// proposal and return the original root. A supplied <paramref name="priorAnalysis"/>
    /// is used only when it already carries a mutation index; a missing index does not
    /// analyze the seed. <paramref name="session"/> is checked for extension ids and is
    /// not an analysis pipeline.
    /// </summary>
    public MutationResult Apply(
        IReadOnlyList<DomainChange> changes,
        AnalysisResult? priorAnalysis = null,
        DomainSession? session = null) {
        var start = DateTime.UtcNow;
        var (proposed, _, mutationErrors) = ApplyChanges(
            _current, changes, priorAnalysis?.GetMutationIndex(_current), session);
        EnsureSessionLoaded(proposed, session);

        var rejected = mutationErrors.Count > 0;
        var trace = BuildMutationTrace(changes, rejected, DateTime.UtcNow - start, mutationErrors.Count);
        if (!rejected) {
            if (session is not null)
                RuntimeAnalysisCache.Bind(proposed, session);
            else if (_catalog is not null)
                RuntimeAnalysisCache.Bind(proposed, RuntimeAnalysisCache.Session(proposed, _catalog));
        }
        return rejected
            ? MutationResult.Rejected(_current, trace, mutationErrors)
            : MutationResult.Applied(proposed, trace);
    }

    /// <summary>
    /// Applies a batch, analyzes the proposal, and returns either that proposal and its
    /// analysis or the original root when analysis or mutation failed.
    /// <paramref name="session"/> supplies the pipeline; when null, the domain's existing
    /// compilation session is reused (<see cref="RuntimeAnalysisCache.Session"/>), or an equivalent
    /// one is opened from its extensions if it has never been bound.
    /// A prior analysis that already carries the mutation index is used as-is.
    /// Otherwise an empty seed is not analyzed, and a non-empty seed is analyzed
    /// once for that index. The proposal is always analyzed.
    /// </summary>
    public EvolutionResult ApplyAndAnalyze(
        IReadOnlyList<DomainChange> changes,
        AnalysisResult? priorAnalysis = null,
        DomainSession? session = null) {
        var start = DateTime.UtcNow;

        var mutationIndex = ResolveMutationTargetIndex(priorAnalysis, session);

        var (proposed, _, mutationErrors) = ApplyChanges(_current, changes, mutationIndex, session);

        EnsureSessionLoaded(proposed, session);

        var analysis = ResolveSession(proposed, session).Analyze(proposed);

        var rejected = analysis.HasErrors || mutationErrors.Count > 0;
        var duration = DateTime.UtcNow - start;
        var trace = BuildTrace(changes, rejected, analysis, duration, mutationErrors.Count);

        if (rejected)
            return EvolutionResult.RolledBack(_current, analysis, trace, mutationErrors);

        return EvolutionResult.Success(proposed, analysis, trace);
    }

    /// <summary>
    /// Starts a fluent evolution builder for ergonomic batch construction.
    /// All changes collected through the builder still go through the single
    /// analysis gate when the final Apply() is called.
    /// </summary>
    public EvolutionBuilder Evolve() => new(this, _current);

    private (Domain Domain, IReadOnlyList<Node> ModifiedNodes, IReadOnlyList<string> Errors) ApplyChanges(
        Domain current,
        IReadOnlyList<DomainChange> changes,
        MutationTargetIndexMetadata? mutationIndex,
        DomainSession? session = null) {
        if (changes.Count == 0)
            return (current, [], []);

        var context = new DomainMutationContext(current, mutationIndex, session);

        foreach (var change in changes) {
            change.ApplyTo(context);
        }

        var domain = context.ToDomain();
        if (context.Errors.Count == 0)
            domain = DomainTypeReferenceResolver.Resolve(domain);
        return (domain, context.ModifiedNodes, context.Errors);
    }

    private MutationTargetIndexMetadata? ResolveMutationTargetIndex(
        AnalysisResult? priorAnalysis,
        DomainSession? session) {
        var index = priorAnalysis?.GetMutationIndex(_current);
        if (index is not null)
            return index;

        // An empty seed has no mutation targets, so no seed analysis runs.
        if (_current.Types.Count == 0)
            return null;

        var currentAnalysis = ResolveSession(_current, session).Analyze(_current);
        return currentAnalysis.GetMutationIndex(_current)
            ?? throw new InvalidOperationException(
                $"Domain analysis did not produce catalog mutation-target index for mutation-target resolution.");
    }

    /// <summary>
    /// The caller's session, or the one that already compiled this domain. A fresh
    /// `ForExtensions` here would be a different session object over a domain that may already have
    /// a module, which `RuntimeAnalysisCache.Bind` refuses (#398).
    /// </summary>
    private DomainSession ResolveSession(Domain domain, DomainSession? session) =>
        session ?? RuntimeAnalysisCache.Session(domain, _catalog);

    // The passed session is the link of this compile. A uses id it did not
    // load is an unresolved import, not a successful analysis.
    private static void EnsureSessionLoaded(Domain proposed, DomainSession? session) {
        if (session is null)
            return;

        foreach (var id in proposed.Extensions) {
            if (!session.Extensions.Contains(id, StringComparer.Ordinal))
                throw new InvalidOperationException(
                    $"Domain depends on extension '{id}' but the analysis session has not loaded it.");
        }
    }

    private static EvolutionTrace BuildMutationTrace(
        IReadOnlyList<DomainChange> changes,
        bool proposalRejected,
        TimeSpan duration,
        int mutationErrorCount) {
        var steps = changes
            .Select(c => new EvolutionStep(c.GetDescription()))
            .ToList();

        return new EvolutionTrace(
            steps,
            RolledBack: proposalRejected,
            Duration: duration,
            ErrorCount: mutationErrorCount,
            WarningCount: 0);
    }

    private EvolutionTrace BuildTrace(
        IReadOnlyList<DomainChange> changes,
        bool proposalRejected,
        AnalysisResult analysis,
        TimeSpan duration,
        int mutationErrorCount) {
        var steps = changes
            .Select(c => new EvolutionStep(c.GetDescription()))
            .ToList();

        return new EvolutionTrace(
            steps,
            RolledBack: proposalRejected,
            Duration: duration,
            ErrorCount: mutationErrorCount
                + analysis.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error),
            WarningCount: analysis.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning));
    }
}

/// <summary>
/// Lightweight fluent builder for accumulating changes before a single analysis-gated Apply.
/// This is the primary ergonomic surface for agents and future UI-driven evolution.
/// </summary>
public sealed class EvolutionBuilder {
    private readonly DomainEvolution _evolution;
    private readonly Domain _startingRoot;
    private readonly List<DomainChange> _changes = new();

    internal EvolutionBuilder(DomainEvolution evolution, Domain startingRoot) {
        _evolution = evolution;
        _startingRoot = startingRoot;
    }

    public EvolutionBuilder Apply(DomainChange change) {
        ArgumentNullException.ThrowIfNull(change);
        _changes.Add(change);
        return this;
    }

    // --- Minimal fluent helpers for the most common operations (MVP surface) ---

    public EvolutionBuilder AddEntity(string name) =>
        Apply(new AddEntityChange(name, []));

    public EvolutionBuilder AddValueType(string name) =>
        Apply(new AddValueTypeChange(name, []));

    public EvolutionBuilder AddValueType(string name, params Property[] properties) =>
        Apply(new AddValueTypeChange(name, properties));

    public EvolutionBuilder RemoveValueType(string name) =>
        Apply(new RemoveValueTypeChange(name));

    public EvolutionBuilder AddNamedConstrainedType(
        string name,
        DomainTypeReference baseType,
        IReadOnlyList<Constraint> constraints,
        Visibility visibility = Visibility.Private) =>
        Apply(new AddNamedConstrainedTypeChange(name, baseType, constraints, visibility));

    public EvolutionBuilder AddImportedContract(
        string name, ContractSourceKind sourceKind, string sourceIdentifier, string version) =>
        Apply(new AddImportedContractChange(name, sourceKind, sourceIdentifier, version));

    public EvolutionBuilder AddContractEndpoint(string contractName, ContractEndpoint endpoint) =>
        Apply(new AddContractEndpointChange(contractName, endpoint));

    public EvolutionBuilder AddContractValueType(string contractName, ValueType valueType) =>
        Apply(new AddContractValueTypeChange(contractName, valueType));

    public EvolutionBuilder AddPrimitiveType(string name, PrimitiveSemantics semantics) =>
        Apply(new AddPrimitiveTypeChange(name, semantics, []));

    public EvolutionBuilder RemovePrimitiveType(string name) =>
        Apply(new RemovePrimitiveTypeChange(name));

    public EvolutionBuilder AddPropertyToEntity(string entityName, Property property) =>
        Apply(new AddPropertyToEntityChange(entityName, property));

    public EvolutionBuilder AddStage(string entityName, string name) =>
        Apply(new AddStageChange(entityName, name));

    // Stage hierarchy (parent/child) is not supported in the current DSL surface.

    public EvolutionBuilder AddStage(
        string entityName,
        string name,
        DomainExpression? guard = null,
        Effect[]? onEntryEffects = null,
        Effect[]? onExitEffects = null) {
        var b = AddStage(entityName, name);

        if (guard != null) {
            b = b.AddStageGuard(entityName, name, $"Guard_{name}", guard);
        }

        if (onEntryEffects != null) {
            foreach (var e in onEntryEffects)
                b = b.AddOnEntryEffect(entityName, name, e);
        }

        if (onExitEffects != null) {
            foreach (var e in onExitEffects)
                b = b.AddOnExitEffect(entityName, name, e);
        }

        return b;
    }

    public EvolutionBuilder AddAction(string entityName, string name) =>
        Apply(new AddActionChange(entityName, name));

    public EvolutionBuilder AddActionToStage(string entityName, string stageName, string name) =>
        Apply(new AddActionToStageChange(entityName, stageName, name));

    public EvolutionBuilder AddParameterToAction(string entityName, string actionName, Property parameter) =>
        Apply(new AddParameterToActionChange(entityName, actionName, parameter));

    public EvolutionBuilder AddActionWithParameters(string entityName, string name, params Property[] parameters) {
        var builder = AddAction(entityName, name);
        foreach (var p in parameters) {
            builder = builder.AddParameterToAction(entityName, name, p);
        }
        return builder;
    }

    public EvolutionBuilder AddActionWithResult(string entityName, string name, InvocationResult result) =>
        SetActionResult(entityName, name, result);

    public EvolutionBuilder AddAction(string entityName, string name, InvocationResult result, params Property[] parameters) {
        var b = AddAction(entityName, name);
        foreach (var p in parameters)
            b = b.AddParameterToAction(entityName, name, p);
        return b.SetActionResult(entityName, name, result);
    }

    /// <summary>
    /// Creates an action with parameters, result, and effects in one call. This is the most ergonomic way to define rich actions.
    /// </summary>
    public EvolutionBuilder AddAction(
        string entityName,
        string name,
        InvocationResult? result = null,
        Property[]? parameters = null,
        Effect[]? effects = null) {
        var b = AddAction(entityName, name);

        if (parameters != null) {
            foreach (var p in parameters)
                b = b.AddParameterToAction(entityName, name, p);
        }

        if (result != null) {
            b = b.SetActionResult(entityName, name, result);
        }

        if (effects != null) {
            foreach (var e in effects)
                b = b.AddEffectToAction(entityName, name, e);
        }

        return b;
    }



    /// <summary>
    /// Adds an effect to an action. <paramref name="stageName"/> targets one stage's action
    /// when several stages share the name.
    /// </summary>
    public EvolutionBuilder AddEffectToAction(
        string entityName, string actionName, Effect effect, string? stageName = null) =>
        Apply(new AddEffectToActionChange(entityName, actionName, effect, stageName));

    /// <summary>
    /// Adds a CreateEntityInstance effect with property bindings. This is the common pattern for creating owned documents.
    /// </summary>
    public EvolutionBuilder AddCreateEffect(
        string entityName,
        string actionName,
        string typeName,
        params (string propertyName, DomainExpression expression)[] bindings) {
        var initializers = bindings
            .Select(b => new PropertyBinding(b.propertyName, b.expression))
            .ToList();

        var effect = new CreateEntityInstance(new DomainTypeReference(typeName), initializers);
        return AddEffectToAction(entityName, actionName, effect);
    }

    /// <summary>
    /// Adds a simple CreateEntityInstance effect with no initializers.
    /// </summary>
    public EvolutionBuilder AddCreateEffect(string entityName, string actionName, string typeName) =>
        AddEffectToAction(entityName, actionName, new CreateEntityInstance(new DomainTypeReference(typeName)));

    /// <summary>
    /// Adds a StageTransitionEffect to an action.
    /// </summary>
    public EvolutionBuilder AddStageTransitionEffect(string entityName, string actionName, string targetStageName) =>
        AddEffectToAction(entityName, actionName, new StageTransitionEffect(new StageReference(targetStageName)));

    public EvolutionBuilder AddPolicyToEntity(string entityName, Policy policy) =>
        Apply(new AddPolicyToEntityChange(entityName, policy));

    public EvolutionBuilder AddPolicyToEntity(string entityName, string policyName, DomainExpression expression) =>
        AddPolicyToEntity(entityName, new Policy(policyName, expression));

    public EvolutionBuilder AddPolicyToStage(string entityName, string stageName, Policy policy) =>
        Apply(new AddPolicyToStageChange(entityName, stageName, policy));

    public EvolutionBuilder AddPolicyToStage(string entityName, string stageName, string policyName, DomainExpression expression) =>
        AddPolicyToStage(entityName, stageName, new Policy(policyName, expression));

    public EvolutionBuilder AddPolicyToAction(string entityName, string actionName, Policy policy) =>
        Apply(new AddPolicyToActionChange(entityName, actionName, policy));

    public EvolutionBuilder AddPolicyToAction(string entityName, string actionName, string policyName, DomainExpression expression) =>
        AddPolicyToAction(entityName, actionName, new Policy(policyName, expression));

    // Convenience for common "add action with effect" pattern
    public EvolutionBuilder AddActionWithEffect(string entityName, string actionName, Effect effect) =>
        AddAction(entityName, actionName)
            .AddEffectToAction(entityName, actionName, effect);

    /// <summary>
    /// Adds a named stage guard (policy). Use this for important invariants.
    /// For quick unnamed guards, prefer AddPolicyToStage with an explicit name.
    /// </summary>
    public EvolutionBuilder AddStageGuard(string entityName, string stageName, string guardName, DomainExpression expression) =>
        AddPolicyToStage(entityName, stageName, guardName, expression);

    public EvolutionBuilder AddOnEntryEffect(string entityName, string stageName, Effect effect) =>
        Apply(new AddOnEntryEffectToStageChange(entityName, stageName, effect));

    public EvolutionBuilder AddOnExitEffect(string entityName, string stageName, Effect effect) =>
        Apply(new AddOnExitEffectToStageChange(entityName, stageName, effect));

    public EvolutionBuilder AddRelationship(
        string name,
        string sourceEntityName,
        string targetEntityName,
        RelationshipCardinality cardinality,
        bool sourceOwnsTarget = false,
        bool isOptional = false) =>
        Apply(new AddRelationshipChange(
            name,
            new DomainTypeReference(sourceEntityName),
            new DomainTypeReference(targetEntityName),
            cardinality,
            [],
            sourceOwnsTarget,
            IsOptional: isOptional));

    public EvolutionBuilder RemoveRelationship(string sourceEntityName, string name) =>
        Apply(new RemoveRelationshipChange(sourceEntityName, name));

    public EvolutionBuilder AddPropertyToRelationship(string sourceEntityName, string relationshipName, Property property) =>
        Apply(new AddPropertyToRelationshipChange(sourceEntityName, relationshipName, property));

    public EvolutionBuilder RemovePropertyFromRelationship(string sourceEntityName, string relationshipName, string propertyName) =>
        Apply(new RemovePropertyFromRelationshipChange(sourceEntityName, relationshipName, propertyName));

    public EvolutionBuilder AddConstraintToProperty(string entityName, string propertyName, Constraint constraint) =>
        Apply(new AddConstraintToPropertyChange(entityName, propertyName, constraint));

    public EvolutionBuilder RemoveConstraintFromProperty(string entityName, string propertyName, Constraint constraint) =>
        Apply(new RemoveConstraintFromPropertyChange(entityName, propertyName, constraint));

    public EvolutionBuilder SetDomainName(string name) =>
        Apply(new SetDomainNameChange(name));

    public EvolutionBuilder AddDomainExtension(string extensionId) =>
        Apply(new AddDomainLibraryChange(extensionId));

    public EvolutionBuilder AddConstraintToDomainType(string typeName, Constraint constraint) =>
        Apply(new AddConstraintToDomainTypeChange(typeName, constraint));

    public EvolutionBuilder RemoveConstraintFromDomainType(string typeName, Constraint constraint) =>
        Apply(new RemoveConstraintFromDomainTypeChange(typeName, constraint));

    // ── Facets ──────────────────────────────────────────────────────────────

    /// <summary>Adds a facet to a property on an entity.</summary>
    public EvolutionBuilder AddFacetToProperty(string entityName, string propertyName, Facet facet) =>
        Apply(new AddFacetToPropertyChange(entityName, propertyName, facet));

    /// <summary>Adds a facet to a DomainType (Entity, ValueType, PrimitiveType, EnumType).</summary>
    public EvolutionBuilder AddFacetToDomainType(string typeName, Facet facet) =>
        Apply(new AddFacetToDomainTypeChange(typeName, facet));

    public EvolutionBuilder ChangePropertyType(string entityName, string propertyName, DomainTypeReference newType) =>
        Apply(new ChangePropertyTypeChange(entityName, propertyName, newType));

    public EvolutionBuilder SetRelationshipShape(string sourceEntityName, string relationshipName,
        DomainTypeReference? newSource = null,
        DomainTypeReference? newTarget = null,
        RelationshipCardinality? newCardinality = null) =>
        Apply(new SetRelationshipShapeChange(sourceEntityName, relationshipName, newSource, newTarget, newCardinality));

    public EvolutionBuilder SetPrimitiveSemantics(string typeName, PrimitiveSemantics semantics) =>
        Apply(new SetPrimitiveSemanticsChange(typeName, semantics));

    public EvolutionBuilder RemoveParameterFromAction(string entityName, string actionName, string parameterName) =>
        Apply(new RemoveParameterFromActionChange(entityName, actionName, parameterName));

    public EvolutionBuilder RemoveEffectFromAction(string entityName, string actionName, Effect effect) =>
        Apply(new RemoveEffectFromActionChange(entityName, actionName, effect));

    public EvolutionBuilder RemoveOnEntryEffectFromStage(string entityName, string stageName, Effect effect) =>
        Apply(new RemoveOnEntryEffectFromStageChange(entityName, stageName, effect));

    public EvolutionBuilder RemoveOnExitEffectFromStage(string entityName, string stageName, Effect effect) =>
        Apply(new RemoveOnExitEffectFromStageChange(entityName, stageName, effect));

    /// <summary>
    /// Adds a stage subscription to a stage on an entity.
    /// </summary>
    public EvolutionBuilder AddStageSubscription(string entityName, string stageName, StageSubscription subscription) =>
        Apply(new AddStageSubscriptionChange(entityName, stageName, subscription));

    /// <summary>
    /// Removes a stage subscription from a stage on an entity.
    /// </summary>
    public EvolutionBuilder RemoveStageSubscription(string entityName, string stageName, StageSubscription subscription) =>
        Apply(new RemoveStageSubscriptionChange(entityName, stageName, subscription));

    /// <summary>
    /// Adds a subscription to a stage using a builder configuration delegate.
    /// The builder does not accept bindings yet — the Configure overload will be added in Phase 1b.
    /// </summary>
    public EvolutionBuilder AddStageSubscription(string entityName, string stageName,
        string relationshipName, string targetStageName, StageSubscriptionQuantifier quantifier,
        IReadOnlyList<Effect> effects) =>
        AddStageSubscription(entityName, stageName,
            new StageSubscription(relationshipName, targetStageName, quantifier, effects));

    /// <summary>
    /// Convenience: adds a subscription with <see cref="StageSubscriptionQuantifier.Each"/> and a single target stage.
    /// </summary>
    public EvolutionBuilder AddStageSubscription(string entityName, string stageName,
        string relationshipName, string targetStageName,
        IReadOnlyList<Effect> effects) =>
        AddStageSubscription(entityName, stageName,
            new StageSubscription(relationshipName, targetStageName, effects));

    // ── Entity-level subscriptions ────────────────────────────────────────────

    /// <summary>
    /// Adds an entity-level subscription (fires regardless of the entity's current stage).
    /// </summary>
    public EvolutionBuilder AddEntitySubscription(string entityName, StageSubscription subscription) =>
        Apply(new AddEntitySubscriptionChange(entityName, subscription));

    /// <summary>
    /// Adds an entity-level subscription with explicit quantifier.
    /// </summary>
    public EvolutionBuilder AddEntitySubscription(string entityName,
        string relName, string targetStage, StageSubscriptionQuantifier quantifier, params Effect[] effects) =>
        AddEntitySubscription(entityName,
            new StageSubscription(relName, [targetStage], quantifier, effects));

    /// <summary>
    /// Adds an entity-level subscription with <see cref="StageSubscriptionQuantifier.Each"/>.
    /// </summary>
    public EvolutionBuilder AddEntitySubscription(string entityName,
        string relName, string targetStage, params Effect[] effects) =>
        AddEntitySubscription(entityName,
            new StageSubscription(relName, [targetStage], StageSubscriptionQuantifier.Each, effects));

    public EvolutionBuilder SetActionResult(string entityName, string actionName, InvocationResult result) =>
        Apply(new SetActionResultChange(entityName, actionName, result));

    public EvolutionBuilder SetActionRoute(string entityName, string actionName, ActionRoute route) =>
        Apply(new SetActionRouteChange(entityName, actionName, route));

    // --- Remove methods for completeness of the public API ---

    public EvolutionBuilder RemoveEntity(string name) =>
        Apply(new RemoveEntityChange(name));

    public EvolutionBuilder RemovePropertyFromEntity(string entityName, string propertyName) =>
        Apply(new RemovePropertyFromEntityChange(entityName, propertyName));

    public EvolutionBuilder RemoveStage(string entityName, string name) =>
        Apply(new RemoveStageChange(entityName, name));

    public EvolutionBuilder RemoveAction(string entityName, string name) =>
        Apply(new RemoveActionChange(entityName, name));

    public EvolutionBuilder RemoveActionFromStage(string entityName, string stageName, string name) =>
        Apply(new RemoveActionFromStageChange(entityName, stageName, name));

    public EvolutionBuilder RemovePolicyFromEntity(string entityName, string policyName) =>
        Apply(new RemovePolicyFromEntityChange(entityName, policyName)); // Note: will need to add the change type if not present

    public EvolutionBuilder RemovePolicyFromStage(string entityName, string stageName, string policyName) =>
        Apply(new RemovePolicyFromStageChange(entityName, stageName, policyName));

    public EvolutionBuilder RemovePolicyFromAction(string entityName, string actionName, string policyName) =>
        Apply(new RemovePolicyFromActionChange(entityName, actionName, policyName));

    // --- Enum type builder methods ---

    public EvolutionBuilder AddEnumType(string name, params string[] memberNames) =>
        Apply(new AddEnumTypeChange(name, memberNames));

    public EvolutionBuilder AddFunction(
        string name,
        IReadOnlyList<Property> parameters,
        DomainTypeReference returnType,
        DomainExpression body,
        Visibility visibility = Visibility.Private) =>
        Apply(new AddFunctionChange(name, parameters, returnType, body) { Visibility = visibility });

    public EvolutionBuilder AddView(DomainView view) =>
        Apply(new AddViewChange(view));

    public EvolutionBuilder RemoveView(string name) =>
        Apply(new RemoveViewChange(name));

    /// <summary>Adds a realtime hub declaration.</summary>
    public EvolutionBuilder AddHub(DomainHub hub) =>
        Apply(new AddHubChange(hub));

    /// <summary>Removes a realtime hub declaration by name.</summary>
    public EvolutionBuilder RemoveHub(string name) =>
        Apply(new RemoveHubChange(name));

    /// <summary>Adds an in-process port declaration.</summary>
    public EvolutionBuilder AddPort(DomainPort port) =>
        Apply(new AddPortChange(port));

    /// <summary>Removes an in-process port declaration by name.</summary>
    public EvolutionBuilder RemovePort(string name) =>
        Apply(new RemovePortChange(name));

    /// <summary>Adds a modeled seed block.</summary>
    public EvolutionBuilder AddSeed(DomainSeed seed) =>
        Apply(new AddSeedChange(seed));

    /// <summary>Removes a modeled seed block by name.</summary>
    public EvolutionBuilder RemoveSeed(string name) =>
        Apply(new RemoveSeedChange(name));

    // --- Relationship stage/policy builder methods ---

    public EvolutionBuilder AddStageToRelationship(string sourceEntityName, string relationshipName, string stageName) {
        return Apply(new AddStageToRelationshipChange(sourceEntityName, relationshipName, new Stage(stageName, [], [], [], [])));
    }

    public EvolutionBuilder RemoveStageFromRelationship(string sourceEntityName, string relationshipName, string stageName) =>
        Apply(new RemoveStageFromRelationshipChange(sourceEntityName, relationshipName, stageName));

    public EvolutionBuilder AddPolicyToRelationship(string sourceEntityName, string relationshipName, Policy policy) =>
        Apply(new AddPolicyToRelationshipChange(sourceEntityName, relationshipName, policy));

    public EvolutionBuilder AddPolicyToRelationship(string sourceEntityName, string relationshipName, string policyName, DomainExpression expression) =>
        AddPolicyToRelationship(sourceEntityName, relationshipName, new Policy(policyName, expression));

    public EvolutionBuilder RemovePolicyFromRelationship(string sourceEntityName, string relationshipName, string policyName) =>
        Apply(new RemovePolicyFromRelationshipChange(sourceEntityName, relationshipName, policyName));

    /// <summary>
    /// Executes the accumulated changes through the analysis gate.
    /// Returns either a successful EvolutionResult with the new root,
    /// or a rejected proposal result (WasRolledBack = true) with the original root + diagnostics + trace.
    /// </summary>
    public EvolutionResult Apply(AnalysisResult? priorAnalysis = null, DomainSession? session = null)
        => _evolution.ApplyAndAnalyze(_changes, priorAnalysis, session);
}
