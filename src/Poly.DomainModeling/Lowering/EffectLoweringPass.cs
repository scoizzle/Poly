using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Dispatch;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Interpretation;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// Lowers domain <see cref="Effect"/> types to Syntax AST nodes for VM
/// execution via <see cref="Interpreter.Compile"/>. Composes with
/// <see cref="DomainExpressionLoweringPass"/> for expression-heavy effects
/// like <see cref="AssignEffect"/> and <see cref="ConditionalEffect"/>.
///
/// <para>By-type create lowers to <c>Type.Create(args…)</c>. Create-in lowers
/// to <c>this.Create{Nav}(args…)</c>, which links the child. A failed create
/// returns the caller's <c>DomainResult</c>. StageTransition and invoke are
/// the same Syntax on both paths.</para>
///
/// <para>Lowering reads the pre-computed <see cref="IAnalysisMetadata"/> that
/// <see cref="LoweringContext"/> requires instead of re-scanning domain collections;
/// only a bag a pass did not publish for a node falls back to a computed value.
/// The emitted tree is generic
/// Syntax (Store calls, Assignment, …); it does not carry bag types.</para>
/// </summary>
public sealed partial class EffectLoweringPass : EffectDispatch<Node> {
    private readonly Entity _entity;
    private readonly Domain _domain;
    private readonly DomainExpressionLoweringPass _expressionPass;
    private readonly INodeMetadataProvider _analysis;
    private readonly string? _stageEnumTypeName;
    private readonly IReadOnlySet<string>? _postTransitionNotifyStages;
    private readonly IReadOnlySet<string>? _previousStageNotifyStages;
    private string? _sourceStageName;
    private readonly string? _lifecyclePropertyName;
    private readonly string? _lifecycleEnumTypeName;
    private readonly IReadOnlySet<string>? _lifecycleAssignedStages;
    private readonly LoweringContext _context;
    /// <summary>Entity has entry/exit transitions: emit the shared loop-guard Note.</summary>
    private readonly bool _emitAutomaticStageGuard;
    private readonly LocalNames _names;
    /// <summary>Stages whose exit is already being inlined — nested transitions must not re-enter.</summary>
    private readonly HashSet<string> _exitsInlining = new(StringComparer.Ordinal);
    /// <summary>True while inlining a hop's source exit block: a nested hop to the same target is redundant.</summary>
    private bool _inSourceExitInline;
    /// <summary>The enclosing hop's target while <see cref="_inSourceExitInline"/> is set.</summary>
    private string? _enclosingHopTarget;
    /// <summary>Stages whose entry is already being inlined — nested transitions must not re-enter.</summary>
    private readonly HashSet<string> _entriesInlining = new(StringComparer.Ordinal);
    /// <summary>True for action bodies: required to-one navigations read by an effect are guarded right before
    /// that effect (or inside the branch/iteration that reads them), never hoisted out of untaken control flow.</summary>
    private readonly bool _trackRequiredNavigations;
    private HashSet<string> _guardedRequiredNavigations = new(StringComparer.Ordinal);

    /// <summary>Pre-computed analysis metadata provider, when available.</summary>
    public INodeMetadataProvider Analysis => _analysis;

    /// <summary>
    /// Creates a pass for <paramref name="entity"/>. The effect's entity always sets
    /// <see cref="LoweringContext.SourceEntityName"/>, overriding any value in
    /// <paramref name="context"/>.
    /// </summary>
    public EffectLoweringPass(Entity entity, LoweringContext context) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(context.Analysis);
        ArgumentNullException.ThrowIfNull(context.Domain);
        // Every body an effect lowers into returns a DomainResult (an action, a handler, the initial entry), so a
        // failure is always a returned value. A void body has no failure channel: an `invoke` there is CS0127 (#825).
        if (context.ActionResultType is null)
            throw new InvalidOperationException(
                $"Cannot lower effects for entity '{entity.Name}': LoweringContext.ActionResultType is required; "
                + "every lowered body returns a DomainResult, a void body has no failure channel.");
        _entity = entity;
        _context = (context.Names is null ? context with { Names = new LocalNames() } : context)
            with { SourceEntityName = entity.Name };
        _names = _context.Names!;
        _trackRequiredNavigations = context.HoistedRequiredNavigations is not null;
        if (context.HoistedRequiredNavigations is not null)
            _guardedRequiredNavigations.UnionWith(context.HoistedRequiredNavigations);
        _domain = context.Domain;
        _analysis = context.Analysis;
        _stageEnumTypeName = context.StageEnumTypeName;
        _postTransitionNotifyStages = context.PostTransitionNotifyStages;
        _previousStageNotifyStages = context.PreviousStageNotifyStages;
        _sourceStageName = context.SourceStageName;
        _lifecyclePropertyName = context.LifecyclePropertyName;
        _lifecycleEnumTypeName = context.LifecycleEnumTypeName;
        _lifecycleAssignedStages = context.LifecycleAssignedStages;
        _emitAutomaticStageGuard = EffectHelpers.HasAutomaticTransitions(entity);
        IReadOnlyDictionary<string, Node>? parameters = context.Parameters;
        if (context.ActionParameterNames is { Count: > 0 }) {
            var merged = parameters is null
                ? new Dictionary<string, Node>(StringComparer.Ordinal)
                : new Dictionary<string, Node>(parameters, StringComparer.Ordinal);
            foreach (var name in context.ActionParameterNames) {
                if (!merged.ContainsKey(name))
                    merged[name] = new Parameter(name);
            }
            parameters = merged;
        }
        _expressionPass = new DomainExpressionLoweringPass(_context with {
            Parameters = parameters,
            NavigationNameResolver = context.NavigationNameResolver ?? BuildNavigationNameResolver(entity, _domain, _analysis),
            IsCollectionNavigation = context.IsCollectionNavigation
                ?? BuildIsCollectionNavigation(entity, _domain, _analysis),
            PropertyTypeResolver = context.PropertyTypeResolver ?? BuildPropertyTypeResolver(entity, _domain, _analysis)
        });
        Subject = context.Subject;
    }

    /// <summary>
    /// Builds the default DSL-nav-name → generated-member-name resolver for the
    /// entity: relationship navigation names (source-side) pascal-case to the
    /// exporter's property naming (<c>compilations</c> → <c>Compilations</c>);
    /// plain properties keep their DSL name. Analysis metadata is primary;
    /// falls back to the domain relationship list. Identity when no context.
    /// </summary>
    internal static Func<string, string> BuildNavigationNameResolver(
        Entity entity, Domain domain, INodeMetadataProvider analysis) {
        var rlm = analysis.GetRelationshipLookup(domain);
        if (rlm is not null) {
            return name => rlm.TryGetRelationship(entity.Name, name, out var rel)
                    ? DomainModuleLowering.ToPascalCase(name)
                    : name;
        }
        var sourceNavs = entity.Navigations
            .Select(r => r.Name)
            .ToHashSet(StringComparer.Ordinal);
        return name => sourceNavs.Contains(name)
            ? DomainModuleLowering.ToPascalCase(name)
            : name;
    }

    /// <summary>
    /// Builds the default "is this DSL nav name a collection relationship on the
    /// current entity" predicate, mirroring <see cref="BuildNavigationNameResolver"/>
    /// (analysis metadata primary; domain relationship list fallback; false when
    /// unknown). Used to lower <c>Rel exists</c> on <c>many</c> navs to a
    /// <c>.Count != 0</c> check in the export.
    /// </summary>
    internal static Func<string, bool> BuildIsCollectionNavigation(
        Entity entity, Domain domain, INodeMetadataProvider analysis) {
        var rlm = analysis.GetRelationshipLookup(domain);
        if (rlm is not null) {
            return name => rlm.TryGetRelationship(entity.Name, name, out var rel)
                && rel.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
        }
        var navCardinalities = entity.Navigations
            .GroupBy(r => r.Name)
            .ToDictionary(g => g.Key, g => g.First().Cardinality, StringComparer.Ordinal);
        return name => navCardinalities.TryGetValue(name, out var card)
            && card is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
    }

    /// <summary>
    /// Builds the default property-name → domain-type-name resolver for date-arithmetic
    /// lowering (entity.Properties primary; null when unknown).
    /// </summary>
    internal static Func<string, string?> BuildPropertyTypeResolver(
        Entity entity, Domain domain, INodeMetadataProvider analysis) {
        var byName = DirectRelationshipFacts.GetProperties(domain, entity, analysis).ToDictionary(
            p => p.Name, p => p.Type.TypeName, StringComparer.Ordinal);
        foreach (var action in entity.Actions)
            foreach (var p in action.Parameters)
                byName.TryAdd(p.Name, p.Type.TypeName);
        foreach (var stage in entity.Stages)
            foreach (var action in stage.Actions)
                foreach (var p in action.Parameters)
                    byName.TryAdd(p.Name, p.Type.TypeName);
        return name => byName.TryGetValue(name, out var typeName) ? typeName : null;
    }

    /// <summary>The Syntax AST node representing the current entity instance.</summary>
    public Node Subject { get; }

    /// <summary>
    /// Lowers <paramref name="effect"/> to a Syntax AST node suitable for VM
    /// compilation. Every effect kind has a lowering or throws; there is no silent null default.
    /// </summary>
    public Node TryLowerVmNode(Effect effect) => Route(effect);

    // Fail closed until L-13 lowers link/unlink.
    protected override Node Link(LinkEffect e) =>
        throw new InvalidOperationException($"Cannot lower effect '{CallerPath ?? _entity.Name}: {DescribeEffect(e)}': link is not lowerable yet (L-13).");

    protected override Node Unlink(UnlinkEffect e) =>
        throw new InvalidOperationException($"Cannot lower effect '{CallerPath ?? _entity.Name}: {DescribeEffect(e)}': unlink is not lowerable yet (L-13).");

    /// <summary>
    /// The action body. Create-in is <c>this.Create{Nav}</c>. Constraint probes
    /// are not prefixed.
    /// </summary>
    internal Node LowerActionBody(IReadOnlyList<Effect> effects) =>
        TryLowerVmNode(new CompositeEffect(effects));

    /// <summary>
    /// Lowers <paramref name="effect"/> and gives the statements it produced the effect's source
    /// location, so a traced simulation names the operation line. A block's own statements take it,
    /// since a composite flattens the block; a statement a nested effect already placed keeps its own.
    /// </summary>
    private Node RoutePlaced(Effect effect) {
        var lowered = Route(effect);
        if (effect.Location is not { } location)
            return lowered;
        return lowered is Block block
            ? new Block(block.Nodes.Select(node => Place(node, location)), block.Variables) {
                Id = block.Id,
                Location = block.Location,
            }
            : Place(lowered, location);
    }

    private static Node Place(Node node, SourceLocation location) =>
        node.Location is not null || node is Variable or Parameter
            ? node
            : node with { Id = node.Id, Location = location };

    // Loop binder name → loop variable, for `invoke binder.Action` inside a general `for` body.
    private IReadOnlyDictionary<string, Node>? _loopBinders;

    /// <summary>
    /// OnEntry/OnExit effects lower into <paramref name="bodySink"/>. Create
    /// effects lower as one composite so nested structure stays intact.
    /// </summary>
    internal void AppendInlinedStageEffects(IReadOnlyList<Effect> effects, List<Node> bodySink) {
        if (effects.Count == 0)
            return;
        if (HasCreate(effects)) {
            bodySink.Add(TryLowerVmNode(new CompositeEffect(effects)));
            return;
        }
        foreach (var effect in effects) {
            var lowered = RoutePlaced(effect);
            if (lowered is not Block { Nodes.Count: 0 })
                bodySink.Add(lowered);
        }
    }

    private static bool HasCreate(IReadOnlyList<Effect> effects) =>
        effects.Any(ContainsCreateEffect);

    private static bool ContainsCreateEffect(Effect effect) => effect switch {
        CreateEntityInstance cei => true,
        CreateEntityInRelationshipEffect => true,
        CompositeEffect c => c.Effects.Any(ContainsCreateEffect),
        ConditionalEffect c => c.ThenEffects.Any(ContainsCreateEffect)
            || (c.ElseEffects?.Any(ContainsCreateEffect) ?? false),
        _ => false
    };

    /// <summary>
    /// Failure for assign guards: <c>return DomainResult.Failure(DomainFailure.&lt;Kind&gt;(…))</c>. Every lowered
    /// body returns a result, so the failure is always returned.
    /// </summary>
    private Node AssignConstraintFailure(FailureLowering.Spec spec) =>
        FailureLowering.Return(CallerResultType, spec);

    /// <summary>
    /// Rewrap nested Failure as the caller's <c>DomainResult</c> /
    /// <c>DomainResult&lt;T&gt;</c> — same shape as create-in. Returning the callee
    /// result object is CS0029 when the caller is a different DomainResult arity.
    /// </summary>
    private Node CallerResultType => _context.ActionResultType!;

    /// <summary>
    /// The path a callee's failure gains at this caller: <c>Entity.Action</c> for an action, and null for a body
    /// that is not an action (a subscription handler, the initial entry), which is fan-out, not a caller of its own:
    /// it passes the failure through, like the notify dispatcher.
    /// </summary>
    private string? CallerPath =>
        _context.ActionName is { } action ? $"{_entity.Name}.{action}" : null;

    /// <summary>A callee's failure rewrapped as the caller's, prefixed with <see cref="CallerPath"/> when there is one.</summary>
    private Return ReturnCallerFailureFrom(Node resultVar) =>
        FailureLowering.Propagate(CallerResultType, resultVar, CallerPath);

    /// <summary>
    /// The entity's own guard method (<c>EnsureUnique</c>) is not a callee: its failure already
    /// names its entity, so it passes through with no caller prefix, which keeps the path the same
    /// whether or not the storage library rewrites the guard.
    /// </summary>
    private Return ReturnOwnGuardFailureFrom(Node resultVar) =>
        FailureLowering.Propagate(CallerResultType, resultVar);

    // ── Runtime default expression helpers ─────────────────

    internal static Node? LowerDefaultExpression(
        DomainExpression expr,
        Node? typeHint = null,
        ExpressionMeaning? meaning = null,
        ExpressionFormRegistry? forms = null) {
        var targetName = typeHint is NamedTypeReference ntr ? ntr.TypeName : null;
        if (expr is PropertyAccess pa && forms is not null && forms.TryRewriteIdent(pa.Name, out var claimed))
            expr = claimed;
        if ((meaning ?? ExpressionMeaning.Empty).Defaults.TryResolve(expr, targetName, out _, out var export))
            return export;
        if (expr is not PropertyAccess guid) return null;
        return guid.Name switch {
            "Guid" => targetName is "Text" or "String"
                ? new Invoke(new Member(
                    new Invoke(new Member(TypeReference.To<Guid>(), "CreateVersion7")), "ToString"))
                : new Invoke(new Member(TypeReference.To<Guid>(), "CreateVersion7")),
            _ => null,
        };
    }

    /// <summary>Adds a lowered node to a list. Flattens Block children, keeping declarations.</summary>
    private static void CollectNode(List<Node> nodes, List<Node> variables, Node? lowered) {
        if (lowered is null) return;
        if (lowered is Block b) {
            nodes.AddRange(b.Nodes);
            variables.AddRange(b.Variables);
        }
        else
            nodes.Add(lowered);
    }

    /// <summary>
    /// Required to-one navigation guards for the expressions of one non-control effect, emitted at that
    /// effect's position. Control-flow effects emit their own guards inside the condition/branch/loop.
    /// </summary>
    private List<Node> RequiredNavigationGuardNodesForEffect(Effect effect) {
        if (!_trackRequiredNavigations)
            return [];
        var expressions = new List<DomainExpression>();
        switch (effect) {
            case AssignEffect assign:
                expressions.Add(assign.Target);
                expressions.Add(assign.Value);
                break;
            case CreateEntityInstance create:
                foreach (var binding in create.Initializers)
                    expressions.Add(binding.Expression);
                break;
            case CreateEntityInRelationshipEffect createIn:
                foreach (var binding in createIn.Initializers)
                    expressions.Add(binding.Expression);
                break;
            case InvokeActionEffect invoke:
                foreach (var binding in invoke.ParameterBindings)
                    expressions.Add(binding.Expression);
                break;
            case LinkEffect link:
                expressions.Add(link.Target);
                break;
            case UnlinkEffect unlink:
                expressions.Add(unlink.Target);
                break;
        }
        return RequiredNavigationGuardNodesForExpressions(expressions);
    }

    private List<Node> RequiredNavigationGuardNodesForExpressions(IEnumerable<DomainExpression> expressions) {
        if (!_trackRequiredNavigations)
            return [];
        var names = new HashSet<string>(StringComparer.Ordinal);
        var visitedPolicies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var expression in expressions) {
            DomainModuleLowering.CollectRequiredNavigationNames(
                expression, _context.ActionParameterNames, _entity, _analysis, names, visitedPolicies);
        }
        var guards = new List<Node>();
        foreach (var name in names) {
            if (_guardedRequiredNavigations.Contains(name))
                continue;
            var navigation = DomainModuleLowering.RequiredToOneNavigation(_entity, name);
            if (navigation is null)
                continue;
            _guardedRequiredNavigations.Add(name);
            guards.Add(DomainModuleLowering.RequiredNavigationGuardNode(
                _context.ActionName ?? throw new InvalidOperationException(
                    $"Required navigation guard for '{_entity.Name}.{name}' needs an action name."),
                _entity, navigation,
                spec => FailureLowering.Return(CallerResultType, spec)));
        }
        return guards;
    }

    /// <summary>
    /// Returns a human-readable description of why <paramref name="effect"/>
    /// cannot be lowered, including effect-specific detail like action names.
    /// </summary>
    private static string DescribeEffect(Effect effect) => effect switch {
        InvokeActionEffect i when i.TargetRelationship is null => $"invoke {i.ActionName}",
        InvokeActionEffect i => $"invoke {i.TargetRelationship}.{i.ActionName}",
        ForEachInvokeEffect efe => $"for {efe.RelationshipName}.{efe.ActionName}",
        StageTransitionEffect s => $"transition to {s.TargetStage.StageName} (StageTransitionEffect)",
        CreateEntityInstance cei => $"create {cei.Type.TypeName}",
        CreateEntityInRelationshipEffect cr => $"create in {cr.RelationshipName}",
        LinkEffect l => $"link {l.RelationshipName} to {DescribeTarget(l.Target)}",
        UnlinkEffect u => $"unlink {u.RelationshipName} from {DescribeTarget(u.Target)}",
        _ => $"Cannot lower: {effect.GetType().Name}"
    };

    private static string DescribeTarget(DomainExpression target) =>
        target is PropertyAccess { Name: var name } ? name : "<expression>";
}