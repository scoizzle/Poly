using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Meaning;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// Shared context for lowering passes. Bundles the subject (current-instance root),
/// analysis metadata, domain and optional parameter map so lowering **passes** consume
/// pre-computed bags instead of re-scanning <see cref="Domain"/> collections.
/// The Syntax they emit does not carry bag types — bags are lowering input only.
///
/// <see cref="Analysis"/> and <see cref="Domain"/> are required: lowering reads
/// <see cref="IAnalysisMetadata"/> via <see cref="INodeMetadataProvider.GetMetadata{T}"/>
/// (typically an <see cref="AnalysisResult"/>). Only a bag a pass did not publish for a
/// node falls back to a computed value; there is no analysis-less lowering.
/// </summary>
/// <param name="Subject">The Syntax AST node representing the current entity instance.</param>
/// <param name="Parameters">
/// Optional map of parameter names to Syntax AST nodes. Used for
/// <c>ParameterAccess</c> and for path-prefix roots that should resolve as
/// parameter subjects (e.g. peer binders in C# subscription handlers:
/// <c>order Code</c> → <c>order.Code</c>, not <c>this.order.Code</c>).
/// </param>
/// <param name="Analysis">
/// Metadata provider with pre-computed analysis bags. Required: lowering uses
/// provider lookups instead of scanning domain collections.</param>
/// <param name="ActionParameterNames">
/// These names are rendered as bare parameters (e.g. <c>maxAmount</c>) instead of
/// <c>this.maxAmount</c>. The instance root is <see cref="Subject"/> — pass
/// <see cref="ThisReference"/> for module method bodies.
/// </param>
/// <param name="Domain">The domain, for cross-entity type resolution. Required.</param>
/// <param name="StageEnumTypeName">
/// Optional stage enum type name for stage transition lowering. Overrides the
/// default <c>{EntityName}Stage</c> derivation — necessary for inherited entities
/// where the stage enum is defined on the root ancestor.
/// </param>
/// <param name="PostTransitionNotifyStages">
/// Optional set of stage names that have subscription notify methods. When a
/// transition targets one of these stages, <see cref="EffectLoweringPass"/>
/// emits <c>Notify{Stage}Subscribers(...)</c> after the assign. The pass builds
/// that invoke; callers only name the watched stages.
/// </param>
/// <param name="PreviousStageNotifyStages">
/// Optional subset of <paramref name="PostTransitionNotifyStages"/> whose
/// <c>when all</c> handlers read the previous stage. The pass captures
/// <c>CurrentStage</c> before the assign and passes it; other notifiers take no
/// argument.
/// </param>
/// <param name="SourceStageName">
/// Optional name of the source stage from which a transition originates.
/// When set, exit effects of the source stage are emitted before the
/// target stage's entry effects.
/// </param>
/// <param name="EnumPropertyNames">
/// Optional map from property name to enum type name. When present, literal
/// comparisons against enum-typed properties emit qualified member access
/// (e.g. <c>PatronStatus.Active</c>) instead of string literals.
/// </param>
/// <param name="LifecyclePropertyName">
/// Optional lifecycle property name — the property whose enum type's member set
/// equals the stage set. A <see cref="EffectLoweringPass"/> that lowers a
/// <c>StageTransitionEffect</c> assigns <c>this.{LifecyclePropertyName}</c> to the
/// target stage's member after setting <c>CurrentStage</c>. Paired with
/// <see cref="LifecycleEnumTypeName"/>; both null or both set.
/// </param>
/// <param name="LifecycleEnumTypeName">
/// Enum type name for <see cref="LifecyclePropertyName"/>; null together with it.
/// </param>
/// <param name="NavigationNameResolver">
/// Optional mapper from a DSL relationship/navigation name to the generated C#
/// member name. The exporter emits pascal-cased nav properties
/// (<c>compilations</c> → <c>Compilations</c>) while DSL expressions use the
/// camelCase name; this resolver is the single source of truth so expression
/// lowering (property reads, <c>Rel exists</c>, path-prefix) and the exporter
/// agree on the member name. Falls back to identity when null.
/// </param>
/// <param name="IsCollectionNavigation">
/// Optional predicate answering whether a DSL relationship/navigation name is a
/// collection (<c>many</c>) on the current subject entity. The C# export uses it
/// to lower <c>Rel exists</c> to a <c>.Count != 0</c> check (runtime store-link
/// presence) instead of a never-null <c>collection != null</c>.
/// </param>
/// <param name="PropertyTypeResolver">
/// Optional mapper from a property name to its domain type name. Used to lower
/// date arithmetic (<c>DueDate + 14</c> → <c>DueDate.AddDays(...)</c>) in every
/// expression context (policies, if conditions, initializers), not just assign.
/// </param>
/// <param name="Names">
/// Shared generator of unique local names for one method. Passes built from
/// this context via <c>with</c> keep the same instance.
/// </param>
/// <param name="SourceEntityName">
/// Entity used to resolve relationship targets and enum literals. At the root
/// this is the source entity. For a path-prefix hop or a quantifier body, only
/// this name and <see cref="EnumPropertyNames"/> switch to the hop or quantifier
/// target. <see cref="PropertyTypeResolver"/>, <see cref="NavigationNameResolver"/>
/// and <see cref="IsCollectionNavigation"/> stay scoped to the source entity, and
/// binder roots (parameter-backed path-prefix roots) keep the source name and
/// enum map. Relationship targets resolve on this entity, then on each nested
/// target. A missing name yields no target (no domain-wide scan).
/// </param>
/// <param name="ActionResultType">
/// The result type the lowered body returns. <see cref="EffectLoweringPass"/> requires it: an action returns its own
/// <c>DomainResult</c> or <c>DomainResult&lt;T&gt;</c>, and a subscription handler and the initial entry return
/// <c>DomainResult</c>, so a failure is always a returned value. A body that is not an action has no
/// <see cref="ActionName"/> and passes a callee's failure through with no path segment of its own.
/// </param>
public sealed record LoweringContext(
    Node Subject,
    INodeMetadataProvider Analysis,
    Domain Domain,
    IReadOnlyDictionary<string, Node>? Parameters = null,
    HashSet<string>? ActionParameterNames = null,
    string? StageEnumTypeName = null,
    IReadOnlySet<string>? PostTransitionNotifyStages = null,
    IReadOnlySet<string>? PreviousStageNotifyStages = null,
    string? SourceStageName = null,
    IReadOnlyDictionary<string, string>? EnumPropertyNames = null,
    string? LifecyclePropertyName = null,
    string? LifecycleEnumTypeName = null,
    string? ActionName = null,
    Func<string, string>? NavigationNameResolver = null,
    Func<string, bool>? IsCollectionNavigation = null,
    Func<string, string?>? PropertyTypeResolver = null,
    Node? ActionResultType = null,
    ExpressionMeaning? Meaning = null,
    ExpressionFormRegistry? Forms = null,
    LocalNames? Names = null,
    string? SourceEntityName = null) {
    /// <summary>
    /// Entity type name for a parameter-backed binder (a subscription peer binder or a
    /// <c>for</c> binder), when known. A path-prefix rooted at such a parameter reads the
    /// binder entity's members and enum types, not the source entity's.
    /// </summary>
    internal IReadOnlyDictionary<string, string>? ParameterEntityTypes { get; init; }

    /// <summary>Enum-typed action parameter map (parameter name → enum type name). Kept separate from the
    /// entity's property map so a hop or quantifier body keeps the action's own enum parameters in scope.</summary>
    internal IReadOnlyDictionary<string, string>? ActionEnumParameterNames { get; init; }

    /// <summary>The entity that declares <see cref="ActionName"/>'s action parameters. A hop or quantifier body
    /// changes <see cref="SourceEntityName"/> to its target entity; action parameter lookup still reads the
    /// declaring entity's action, so a DateTime parameter keeps its instant normalization on both sides (#1581).</summary>
    internal string? ActionEntityName { get; init; }

    /// <summary>Analysis path-root metadata inherited by synthesized lowering nodes (a path comparison's
    /// normalized left path), keyed by the synthesized node. Shared across nested passes.</summary>
    internal Dictionary<Node, PathRootMetadata>? PathMetadataOverrides { get; init; }

    /// <summary>The authored guard text when lowering an inline action guard. An arithmetic failure inside
    /// the guard carries this as <c>DomainFailure.Guard</c>, the same field a policy refusal carries.</summary>
    internal string? ActiveGuard { get; init; }

    /// <summary>The stable guard or policy name for <see cref="ActiveGuard"/> when the model names it;
    /// null for an unnamed inline guard (its code falls back to the failure kind).</summary>
    internal string? ActiveGuardCodeId { get; init; }

    /// <summary>The model path used for failure codes inside a named policy body (the policy's own
    /// <c>Entity.Policy</c> path), so the same policy yields the same code whether lowered as a method
    /// or inlined as an aggregate fact.</summary>
    internal string? ActiveFailureCodePath { get; init; }

    /// <summary>The calling action's <c>Entity.Action</c> element path. Nested target-entity passes keep it,
    /// so a failure location names the action that failed, never the related entity it read through.</summary>
    internal string? ActionPath { get; init; }

    /// <summary>Lifecycle stage values this action already assigns unconditionally at top level, so a
    /// transition to the same stage does not repeat the identical assignment.</summary>
    internal IReadOnlySet<string>? LifecycleAssignedStages { get; init; }

    /// <summary>When set on an entity policy body, filtered quantifiers are emitted as private helper
    /// methods and referenced by a single call, keeping the policy itself one readable expression (#1582).</summary>
    internal QuantifierHelperSink? QuantifierHelpers { get; init; }

    /// <summary>True for a <c>bool</c> policy predicate body, which has no result channel. An arithmetic
    /// failure answers <c>false</c> (the predicate is not satisfied) instead of throwing out of the method.</summary>
    internal bool BoolPredicateFailsClosed { get; init; }
    /// <summary>Constraints the action's inline <c>require</c> guards already prove for its parameters;
    /// an assign of that parameter into a constrained property need not re-check them (#1591).</summary>
    internal IReadOnlyDictionary<string, ParameterGuardFacts>? ParameterGuards { get; init; }

    /// <summary>Required to-one navigations already guarded before an invoke in the action body; the
    /// invoke-site guard is skipped for these so the emitted null check is not duplicated.</summary>
    internal IReadOnlySet<string>? HoistedRequiredNavigations { get; init; }

    /// <summary>The aggregates an action's facts method takes as parameters (<see cref="ActionAggregateFacts"/>),
    /// keyed by the aggregate node (by reference): each lowers to its parameter, and a named policy that reads one
    /// is inlined so the parameter replaces its loaded-collection read.</summary>
    internal IReadOnlyDictionary<DomainExpression, Node>? AggregateFacts { get; init; }

    /// <summary>The named policies being inlined around this pass, so a policy is never inlined into itself.</summary>
    internal IReadOnlySet<string>? InlinedPolicies { get; init; }

    /// <summary>
    /// Peer binder field parameters for subscriber-only subscription lowering: binder name →
    /// (producer field name → carrier parameter node). A read <c>binder field</c> lowers to the
    /// parameter instead of navigating to a producer instance.
    /// </summary>
    internal IReadOnlyDictionary<string, IReadOnlyDictionary<string, Node>>? PeerFieldParameters { get; init; }
}

/// <summary>Collects private helper methods extracted for policy quantifiers.</summary>
internal sealed class QuantifierHelperSink {
    private int _next;
    private readonly Dictionary<string, string> _byShape = new(StringComparer.Ordinal);
    public List<MethodDefinitionNode> Methods { get; } = [];

    /// <summary>Returns the existing helper name for identical <paramref name="shape"/>, or creates it once.</summary>
    public string GetOrAdd(string kind, string relationshipName, string shape, Func<string, MethodDefinitionNode> create) {
        var key = kind + "|" + relationshipName + "|" + shape;
        if (_byShape.TryGetValue(key, out var existing))
            return existing;
        var name = $"__{kind}{DomainTypeMapping.ToPascalCase(relationshipName)}{_next++}";
        _byShape[key] = name;
        Methods.Add(create(name));
        return name;
    }
}
