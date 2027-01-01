using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;

using Syntactic = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;
using Poly.DomainModeling.Meaning;

using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Lowering;

/// <summary>
/// Produces Syntax AST <see cref="TypeDefinitionNode"/> trees from a
/// <see cref="Domain"/>, suitable for C# code generation via
/// prints through <c>Poly.Extensions.CSharp.CSharpWriter</c>.
///
/// Each entity becomes a class with properties, navigation properties (as
/// <c>IReadOnlyList&lt;T&gt;</c> for collections), lifecycle stages (as enum +
/// <c>CurrentStage</c> field), actions (as void methods), and policies (as
/// bool methods). Constructor parameters are auto-generated for every property.
///
/// Stage subscriptions (<c>when RelName Stage</c>) generate cross-entity notification:
/// the subscriber entity declares a <c>When{Target}{Stage}</c> handler method
/// (peer parameter when <c>when … as name</c>; <c>when all</c> also takes the
/// transitioning record's previous stage), and the target entity emits a
/// subscriber list + notify call after each stage transition
/// (<c>sub.When…(previousStage)</c>, <c>sub.When…(this)</c>, or both).
/// </summary>
public sealed partial class DomainModuleLowering {
    private static Node StageEnumMember(string enumName, string stageName) =>
        new Member(new NamedTypeReference(enumName), stageName);

    private static Node EqualToStage(Node currentStage, string enumName, string stageName) =>
        new Equal(currentStage, StageEnumMember(enumName, stageName));

    private static Node NotEqualToStage(Node currentStage, string enumName, string stageName) =>
        new NotEqual(currentStage, StageEnumMember(enumName, stageName));

    private static Node InWatchedStages(Node currentStage, string enumName, IEnumerable<string> stageNames) {
        Node? acc = null;
        foreach (var stageName in stageNames) {
            var eq = EqualToStage(currentStage, enumName, stageName);
            acc = acc is null ? eq : new Syntactic.Or(acc, eq);
        }
        return acc!;
    }

    private static Node NotInWatchedStages(Node currentStage, string enumName, IEnumerable<string> stageNames) {
        Node? acc = null;
        foreach (var stageName in stageNames) {
            var neq = NotEqualToStage(currentStage, enumName, stageName);
            acc = acc is null ? neq : new Syntactic.And(acc, neq);
        }
        return acc!;
    }

    // ── Per-entity builder ──────────────────────────────────────

    internal static IReadOnlyList<TypeDefinitionNode> BuildTypeDefsForEntity(
        Entity entity,
        Domain domain,
        IReadOnlyList<Relationship> domainRelationships,
        IReadOnlyDictionary<string, Entity> entityLookup,
        INodeMetadataProvider metadata,
        List<SubscriptionInfo>? targetSubs = null,
        List<SubscriptionInfo>? subscriberSubs = null,
        IReadOnlyDictionary<SubscriptionInfo, string>? handlerNames = null,
        Dictionary<(string Entity, string Policy), Node>? policyBodies = null,
        Dictionary<SubscriptionDispatchPlanEntry, Dictionary<string, Node>>? subscriptionBodies = null,
        LoweringProvenance? provenance = null) {

        ArgumentNullException.ThrowIfNull(metadata);
        provenance?.AddType(entity.Name, LoweringSourceLocations.Path(domain, entity), LoweringSourceLocations.Own(entity));

        var esm = metadata.GetStructure(entity)
            ?? throw new InvalidOperationException(
                $"EntityStructureMetadata is required for entity '{entity.Name}'.");

        var typeDefs = new List<TypeDefinitionNode>();
        var props = new List<PropertyDefinitionNode>();
        var methods = new List<MethodDefinitionNode>();
        var fields = new List<FieldDefinitionNode>();

        // Stage enum name — the published fact (EntityStructureMetadata.StageEnumTypeName)
        // is the single source; fall back to the derivation only when the bag is absent.
        var stageEnumTypeName = esm.HasStages
            ? StageEnumName.Of(esm, entity.Name)
            : null;
        if (stageEnumTypeName is not null)
            provenance?.AddType(stageEnumTypeName, LoweringSourceLocations.Path(domain, entity), LoweringSourceLocations.Own(entity));

        // ── Properties ────────────────────────────────────────────
        AddEntityProperties(entity, domain, metadata, esm, props);

        // ── Relationships ─────────────────────────────────────────
        var rollbackCatalog = BuildActionRollbackCatalog(domain, metadata);
        AddNavigationMembers(entity, domain, domainRelationships, metadata, subscriberSubs,
            props, fields, methods, rollbackCatalog: rollbackCatalog);
        AddActorStampMethods(entity, domain, domainRelationships, methods);
        AddActorInverseMethods(entity, domain, domainRelationships, methods);
        AddActorRowMethods(entity, domain, metadata, esm, methods);
        if (NeedsCreatedChildCapture(entity, metadata.GetModuleMetadata<NavigationPlanMetadata>()))
            AddCreatedChildCaptureMembers(fields, methods);
        var subscriptionHooks = SubscriptionHooksForEntity(domain, entity);
        if (subscriptionHooks.Count > 0)
            fields.Add(new FieldDefinitionNode(
                SubscriptionVersionNames.FieldName(entity),
                TypeReference.To(typeof(long)),
                AccessModifier: AccessModifier.Private));

        // Watched stages get Notify{Stage}Subscribers; EffectLoweringPass captures
        // the previous stage only when a when-all handler reads it.
        IReadOnlySet<string>? postTransitionNotifyStages = null;
        IReadOnlySet<string>? previousStageNotifyStages = null;
        if (targetSubs is { Count: > 0 }) {
            postTransitionNotifyStages = targetSubs
                .Select(s => s.StageName)
                .ToHashSet(StringComparer.Ordinal);
            previousStageNotifyStages = targetSubs
                .Where(NeedsAllPreviousStage)
                .Select(s => s.StageName)
                .ToHashSet(StringComparer.Ordinal);
        }

        // ── Actions as void methods ───────────────────────────────
        // Same action name on multiple stages is one C# method that dispatches on
        // CurrentStage. Emitting one method per stage produced illegal duplicate members
        // (FieldService WorkOrder.Cancel on Draft/Scheduled/Blocked).
        var quantifierHelpers = new QuantifierHelperSink();
        AddActionMethods(entity, methods, stageEnumTypeName, postTransitionNotifyStages,
            previousStageNotifyStages, domain, metadata, provenance,
            quantifierHelpers, targetSubs, subscriptionHooks, typeDefs, rollbackCatalog);

        // ── Policies as bool methods ──────────────────────────────
        AddPolicyMethods(entity, domain, metadata, methods, policyBodies, provenance, quantifierHelpers);
        methods.AddRange(quantifierHelpers.Methods);

        // ── Notify dispatch and handlers ──────────────────────────
        var defersCreationNotifications = DefersCreationNotifications(entity, esm, postTransitionNotifyStages);
        AddSubscriptionRegistry(targetSubs, stageEnumTypeName, handlerNames, fields, methods,
            defersCreationNotifications, domain, entity, metadata, provenance);
        AddSubscriptionHandlers(entity, domain, metadata, esm, subscriberSubs, handlerNames,
            postTransitionNotifyStages, previousStageNotifyStages, stageEnumTypeName,
            subscriptionBodies, methods, provenance);
        AddSubscriptionPlanHandlers(entity, domain, metadata, esm, stageEnumTypeName,
            postTransitionNotifyStages, previousStageNotifyStages, methods, provenance);

        // ── Stage enum + CurrentStage property ────────────────────
        AddStageMembers(domain, entity, esm, stageEnumTypeName, typeDefs, props);

        // ── Private constructor + public static Create factory ─────
        var ctors = AddCreateFactory(entity, domain, metadata, esm, stageEnumTypeName,
            postTransitionNotifyStages, previousStageNotifyStages, subscriberSubs, methods, provenance,
            subscriptionHooks: subscriptionHooks, rollbackCatalog: rollbackCatalog);

        // Generated C# fans out via Notify{Stage}Subscribers; do not emit a
        // no-op Notify(string) (Fleet dogfood).

        // ── InitializeSubscriptions — for post-load subscription wiring ──
        AddSubscriptionInitializer(subscriberSubs, methods, domain, entity, metadata, provenance);

        if (DirectRelationshipFacts.GetProperties(domain, entity, metadata).Any(p => p.Constraints.OfType<UniqueConstraint>().Any())) {
            methods.Add(EnsureUniqueAssignMethod(entity, domain, metadata));
        }

        AddAutomaticTransitionLoopGuard(entity, fields, methods);
        if (targetSubs is { Count: > 0 })
            AddNotifyCascadeDepthGuard(entity, fields, methods);
        var actionStateTypes = rollbackCatalog.PlansFor(entity.Name).Count > 0
            ? AddActionStateMembers(entity, props, fields, methods, rollbackCatalog, domain, metadata)
            : [];

        typeDefs.Add(new TypeDefinitionNode(
            entity.Name,
            Constructors: ctors,
            Properties: props.Count > 0 ? props : null,
            Methods: methods.Count > 0 ? methods : null,
            Fields: fields.Count > 0 ? fields : null,
            AccessModifier: DomainAccess.ForEntity(domain, entity),
            Semantics: Syntactic.TypeDefinitionSemantics.MutableReference
        ));
        typeDefs.AddRange(actionStateTypes);

        return typeDefs;
    }

    /// <summary>
    /// True when a named policy's boolean expression cannot fail (no arithmetic overflow or
    /// divide-by-zero, and no reference to a fallible policy). Such a policy is safe to call
    /// through its boolean method inside another expression, which lets composite policies lower
    /// to one readable expression instead of a temp-variable guard chain (#1582).
    /// </summary>
    internal static bool IsInfalliblePolicy(
        Entity owner, Policy policy, Domain domain, INodeMetadataProvider analysis,
        HashSet<Policy>? visiting = null) {
        visiting ??= new HashSet<Policy>(Poly.Interpretation.ReferenceEqualityComparer.Instance);
        if (!visiting.Add(policy))
            return false;
        try {
            return IsInfallibleExpression(policy.Expression, domain, analysis, visiting);
        }
        finally {
            visiting.Remove(policy);
        }
    }

    private static bool IsInfallibleExpression(
        DomainExpression expression, Domain domain, INodeMetadataProvider analysis, HashSet<Policy> visiting) {
        if (ActorExpressionFacts.ContainsActorNode(expression))
            return false;
        if (analysis.GetMetadata<CrossDomainMemberReadMetadata>(expression) is not null)
            return false;
        if (expression is Poly.DomainModeling.Ontology.Add
            or Poly.DomainModeling.Ontology.Subtract
            or Poly.DomainModeling.Ontology.Multiply
            or Poly.DomainModeling.Ontology.Divide
            or Poly.DomainModeling.Ontology.Modulo
            or Poly.DomainModeling.Ontology.Negate)
            return false;
        if (expression is PropertyAccess reference
            && analysis.GetMetadata<PolicyReferenceMetadata>(reference) is { } policyReference)
            return IsInfalliblePolicy(policyReference.Owner, policyReference.Policy, domain, analysis, visiting);
        if (expression is FunctionCall call) {
            if (BuiltinFunctions.Find(domain, call.Name) is null)
                return false;
        }
        foreach (var child in expression.Children) {
            if (child is DomainExpression nested
                && !IsInfallibleExpression(nested, domain, analysis, visiting))
                return false;
        }
        return true;
    }

    // ── Type mapping ────────────────────────────────────────────

    internal static Node MapDomainTypeRef(DomainTypeReference domainType,
        Domain domain, INodeMetadataProvider analysis) {
        var typeName = domainType.TypeName;

        // Enum types and entity references both emit NamedTypeReference(typeName):
        // the catalog is the single source of truth and no tree scan is performed (amu-w3-1).
        if (RuntimeAnalysisCache.ResolveClrType(domain, typeName) is { } ground)
            return TypeReference.To(ground);
        return new NamedTypeReference(typeName);
    }

    /// <summary>
    /// The CLR type of a stored/member slot: a locally declared named constrained type emits its
    /// generated value-object record struct; every other slot keeps the canonical base scalar.
    /// Action parameters, results, Create factory parameters and host DTOs stay on the base scalar.
    /// </summary>
    internal static Node MapMemberTypeRef(Property property,
        Domain domain, INodeMetadataProvider analysis) =>
        ConstraintRules.IsNamedStructMember(domain, property)
            ? new NamedTypeReference(property.Type.NamedType!)
            : MapDomainTypeRef(property.Type, domain, analysis);

    internal static TypeDefinitionNode BuildNamedConstrainedTypeDef(
        NamedConstrainedType named, Domain domain, INodeMetadataProvider metadata) {
        var baseType = MapDomainTypeRef(new DomainTypeReference(named.BaseType.TypeName), domain, metadata);
        return new TypeDefinitionNode(
            named.Name,
            PrimaryConstructorParameters: [new Parameter("Value", baseType)],
            Form: TypeDeclarationForm.Record,
            Semantics: TypeDefinitionSemantics.ImmutableValue,
            AccessModifier: DomainAccess.ForNamed(domain, named)
        ) {
            IsRecordStruct = true,
        };
    }

    internal static bool TryResolveEnumType(Domain domain, INodeMetadataProvider analysis, string typeName, out EnumType? enumType) {
        enumType = null;

        // Catalog only: fail closed (no domain tree rescan).
        var lookup = analysis.GetTypeLookup(domain);
        if (lookup is not null
            && lookup.Types.TryGetValue(typeName, out var resolvedType)
            && resolvedType is EnumType resolvedEnum) {
            enumType = resolvedEnum;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Builds a map from property name → enum type name for all properties of
    /// <paramref name="entity"/> whose type resolves to an <see cref="EnumType"/>.
    /// Used by the expression lowering pass to emit qualified enum member access.
    /// Catalog-only.
    /// </summary>
    /// <summary>
    /// Returns the entity's enum-typed property map (property name → enum type name),
    /// preferring the published <see cref="EntityStructureMetadata.EnumPropertyNames"/>
    /// bag and falling back to the catalog type lookup when the bag is absent.
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? GetEnumPropertyNames(
        Entity entity, Domain domain, INodeMetadataProvider analysis) {
        if (analysis.GetStructure(entity) is { EnumPropertyNames: not null } esm)
            return esm.EnumPropertyNames;
        return BuildEnumPropertyNames(entity, domain, analysis);
    }

    internal static Dictionary<string, string>? BuildEnumPropertyNames(
        Entity entity, Domain domain, INodeMetadataProvider analysis) {
        Dictionary<string, string>? map = null;
        var types = (analysis.GetTypeLookup(domain)
            ?? throw new InvalidOperationException(
                "Domain catalog type lookup is required for enum property mapping.")).Types;

        foreach (var prop in DirectRelationshipFacts.GetProperties(domain, entity, analysis)) {
            if (types.TryGetValue(prop.Type.TypeName, out var resolved)
                && resolved is EnumType) {
                (map ??= new(StringComparer.Ordinal))[prop.Name] = prop.Type.TypeName;
            }
        }
        return map;
    }

    /// <summary>The enum-typed action parameter map (parameter name → enum type name), or null when none.</summary>
    internal static Dictionary<string, string>? GetEnumParameterNames(
        Ontology.Action action, Domain domain, INodeMetadataProvider analysis) {
        var types = analysis.GetTypeLookup(domain)?.Types;
        if (types is null)
            return null;
        Dictionary<string, string>? map = null;
        foreach (var parameter in action.Parameters) {
            if (types.TryGetValue(parameter.Type.TypeName, out var resolved) && resolved is EnumType)
                (map ??= new(StringComparer.Ordinal))[parameter.Name] = parameter.Type.TypeName;
        }
        return map;
    }

    // ── String helpers ──────────────────────────────────────────

    internal static string ToPascalCase(string name) => DomainTypeMapping.ToPascalCase(name);

    /// <summary>The C# member name a DSL property or value member prints as (PascalCase).</summary>
    internal static string PropertyMemberName(string name) => DomainTypeMapping.ToPascalCase(name);

    /// <summary>The camelCase parameter name generated for an event payload field.</summary>
    internal static string EventParameterName(string name) => DomainTypeMapping.ToCamelCase(name);

    /// <summary>True when an action has no effect that can mutate state. Read-only query actions
    /// need no handler save or persistence boundary.</summary>
    internal static bool IsReadOnlyAction(Action action) =>
        ReadOnlyEffectClassifier.IsReadOnly(action.Effects);
}