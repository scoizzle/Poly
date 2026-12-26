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
        ContractSplicePlan? splice = null,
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
        AddNavigationMembers(entity, domain, domainRelationships, metadata, subscriberSubs,
            props, fields, methods);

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

        var contractEventHooks = ContractEventHooks(domain, entity);

        // ── Actions as void methods ───────────────────────────────
        // Same action name on multiple stages is one C# method that dispatches on
        // CurrentStage. Emitting one method per stage produced illegal duplicate members
        // (FieldService WorkOrder.Cancel on Draft/Scheduled/Blocked).
        var quantifierHelpers = new QuantifierHelperSink();
        AddActionMethods(entity, methods, stageEnumTypeName, postTransitionNotifyStages,
            previousStageNotifyStages, domain, metadata, splice, provenance, contractEventHooks,
            quantifierHelpers);
        AddOperationBindMethods(entity, domain, metadata, methods);

        // ── Policies as bool methods ──────────────────────────────
        AddPolicyMethods(entity, domain, metadata, methods, policyBodies, provenance, quantifierHelpers);
        methods.AddRange(quantifierHelpers.Methods);

        // ── Notify dispatch and handlers ──────────────────────────
        var defersCreationNotifications = DefersCreationNotifications(entity, esm, postTransitionNotifyStages);
        AddSubscriptionRegistry(targetSubs, stageEnumTypeName, handlerNames, fields, methods,
            defersCreationNotifications, domain, entity, provenance);
        AddSubscriptionHandlers(entity, domain, metadata, esm, subscriberSubs, handlerNames,
            postTransitionNotifyStages, previousStageNotifyStages, stageEnumTypeName,
            subscriptionBodies, methods, provenance);

        // ── Stage enum + CurrentStage property ────────────────────
        AddStageMembers(domain, entity, esm, stageEnumTypeName, typeDefs, props);

        // ── Private constructor + public static Create factory ─────
        var ctors = AddCreateFactory(entity, domain, metadata, esm, stageEnumTypeName,
            postTransitionNotifyStages, previousStageNotifyStages, subscriberSubs, methods, provenance);

        // Generated C# fans out via Notify{Stage}Subscribers; do not emit a
        // no-op Notify(string) (Fleet dogfood).

        // ── InitializeSubscriptions — for post-load subscription wiring ──
        AddSubscriptionInitializer(subscriberSubs, methods, domain, entity, provenance);

        if (entity.Properties.Any(p => p.Constraints.OfType<UniqueConstraint>().Any())) {
            methods.Add(EnsureUniqueAssignMethod(entity));
        }

        AddAutomaticTransitionLoopGuard(entity, fields, methods);
        if (targetSubs is { Count: > 0 })
            AddNotifyCascadeDepthGuard(entity, fields, methods);

        AddActionScopeMembers(props, fields, methods);

        typeDefs.Add(new TypeDefinitionNode(
            entity.Name,
            Constructors: ctors,
            Properties: props.Count > 0 ? props : null,
            Methods: methods.Count > 0 ? methods : null,
            Fields: fields.Count > 0 ? fields : null,
            Interfaces: [new NamedTypeReference("Poly.Runtime.IActionScoped")],
            AccessModifier: DomainAccess.ForEntity(domain, entity),
            Semantics: Syntactic.TypeDefinitionSemantics.MutableReference
        ));

        return typeDefs;
    }

    /// <summary>
    /// <c>Poly.Runtime.IActionScoped</c> (L-03, D3: implicit, so the two names sit in the entity's
    /// declaration space under the reserved <c>__</c> prefix). The snapshot is one slot per piece of
    /// instance state, in declaration order: auto properties, then fields. A list is captured as an
    /// array and restored by clear and refill so its identity survives; a nullable list or set is
    /// captured as null or a copy. Neither member calls the storage port.
    /// </summary>
    private static void AddActionScopeMembers(
        List<PropertyDefinitionNode> props, List<FieldDefinitionNode> fields, List<MethodDefinitionNode> methods) {
        var objectType = TypeReference.To(typeof(object));
        var optionalObject = new OptionalTypeReference(objectType);
        var slots = new List<ScopeSlot>();
        foreach (var prop in props.Where(static p => p.Setter is not null && p.Getter?.Body is null && !p.IsStatic))
            slots.Add(new ScopeSlot(prop.Name, prop.MemberType));
        foreach (var field in fields.Where(static f => !f.IsStatic && !f.IsConst))
            slots.Add(new ScopeSlot(field.Name, field.MemberType));

        static Node Field(string name) => new Member(new ThisReference(), name);
        static Node ListCount(string name) =>
            new Member(new TypeCast(Field(name), TypeReference.To(typeof(System.Collections.IList))), "Count");

        var snapshotArray = new Variable("__state");
        var snapshot = new List<Node> {
            new Assignment(snapshotArray, new NewArray(optionalObject, new Constant(slots.Count)))
        };
        var stateParameter = new Parameter("state", objectType);
        var savedArray = new Variable("__saved");
        var restore = new List<Node> {
            new Assignment(savedArray, new TypeCast(stateParameter, new CollectionTypeReference(optionalObject, CollectionKind.Array)))
        };
        var restoreLocals = new List<Node> { savedArray };

        for (var i = 0; i < slots.Count; i++) {
            var (name, type) = slots[i];
            Node Slot(Variable array) => new IndexAccess(array, new Constant(i));
            Node SavedValue() => new NullForgiving(Slot(savedArray));

            switch (ListElement(type, out var optionalList)) {
                case { } element when IsStringListElement(element): {
                        var listType = new NamedTypeReference("List", TypeArguments: [element]);
                        var item = new Variable($"__item{i}");
                        snapshot.Add(new Assignment(Slot(snapshotArray), new Syntactic.Conditional(
                            new Equal(Field(name), new Constant(null)),
                            new Constant(null),
                            new New(listType, Field(name)))));
                        restore.Add(new IfStatement(
                            new Equal(Slot(savedArray), new Constant(null)),
                            new Assignment(Field(name), new Constant(null)),
                            new Block(
                                new IfStatement(
                                    new Equal(Field(name), new Constant(null)),
                                    new Assignment(Field(name), new New(listType))),
                                ClearList(Field(name)),
                                new ForEachLoop(item, new TypeCast(SavedValue(), listType),
                                    new Invoke(new Member(Field(name), "Add"), item)))));
                        break;
                    }
                case { } element when optionalList: {
                        var listType = new NamedTypeReference("List", TypeArguments: [element]);
                        var savedCount = new Variable($"__saved{i}Count") { DeclaredType = TypeReference.To(typeof(int)) };
                        restoreLocals.Add(savedCount);
                        snapshot.Add(new Assignment(Slot(snapshotArray), new Syntactic.Conditional(
                            new Equal(Field(name), new Constant(null)),
                            new Constant(-1),
                            ListCount(name))));
                        restore.Add(new Assignment(savedCount, new TypeCast(SavedValue(), TypeReference.To(typeof(int)))));
                        restore.Add(new IfStatement(
                            new Equal(savedCount, new Constant(-1)),
                            new Assignment(Field(name), new Constant(null)),
                            new Block(
                                new IfStatement(
                                    new Equal(Field(name), new Constant(null)),
                                    new Assignment(Field(name), new New(listType))),
                                new IfStatement(
                                    new Equal(savedCount, new Constant(0)),
                                    ClearList(Field(name)),
                                    new WhileLoop(
                                        new GreaterThan(ListCount(name), savedCount),
                                        new Invoke(
                                            new Member(
                                                new TypeCast(Field(name), TypeReference.To(typeof(System.Collections.IList))),
                                                "RemoveAt"),
                                            new Syntactic.Subtract(ListCount(name), new Constant(1))))))));
                        break;
                    }
                case { } element: {
                        var listType = new NamedTypeReference("List", TypeArguments: [element]);
                        var savedCount = new Variable($"__saved{i}Count") { DeclaredType = TypeReference.To(typeof(int)) };
                        restoreLocals.Add(savedCount);
                        snapshot.Add(new Assignment(Slot(snapshotArray), ListCount(name)));
                        restore.Add(new Assignment(savedCount, new TypeCast(SavedValue(), TypeReference.To(typeof(int)))));
                        restore.Add(new IfStatement(
                            new Equal(savedCount, new Constant(0)),
                            ClearList(Field(name)),
                            new WhileLoop(
                                new GreaterThan(ListCount(name), savedCount),
                                new Invoke(
                                    new Member(
                                        new TypeCast(Field(name), TypeReference.To(typeof(System.Collections.IList))),
                                        "RemoveAt"),
                                    new Syntactic.Subtract(ListCount(name), new Constant(1))))));
                        break;
                    }
                default: {
                        if (IsOptionalSet(type, out var setType)) {
                            var enumerable = new NamedTypeReference(
                                "IEnumerable", TypeArguments: [TypeReference.To(typeof(string))]);
                            snapshot.Add(new Assignment(Slot(snapshotArray), new Syntactic.Conditional(
                                new Equal(Field(name), new Constant(null)),
                                new Constant(null),
                                new New(setType, Field(name)))));
                            restore.Add(new Assignment(Field(name), new Syntactic.Conditional(
                                new Equal(Slot(savedArray), new Constant(null)),
                                new Constant(null),
                                new New(setType, new TypeCast(SavedValue(), enumerable)))));
                            break;
                        }

                        snapshot.Add(new Assignment(Slot(snapshotArray), Field(name)));
                        restore.Add(new Assignment(Field(name), new TypeCast(SavedValue(), type)));
                        break;
                    }
            }
        }

        snapshot.Add(new Return(snapshotArray));
        methods.Add(new MethodDefinitionNode(
            "__Snapshot", objectType, Body: new Block(snapshot, [snapshotArray])));
        methods.Add(new MethodDefinitionNode(
            "__Restore", new TypeReference("void"), [stateParameter], new Block(restore, restoreLocals)));
    }

    /// <summary>The synthetic entity-list type has no <c>Clear</c>; the cast to <c>IList</c> reaches the real one.</summary>
    private static Node ClearList(Node list) =>
        new Invoke(new Member(new TypeCast(list, TypeReference.To(typeof(System.Collections.IList))), "Clear"));

    private static bool IsStringListElement(Node element) => element switch {
        TypeReference { TypeName: "string" or "String" or "System.String" } => true,
        Poly.AbstractSyntax.Nodes.TypeDefinitionReference { TypeDefinition.Name: "String" or "string" } => true,
        NamedTypeReference { TypeName: "string" or "String" or "System.String" } => true,
        _ => false,
    };

    private readonly record struct ScopeSlot(string Name, Node Type);

    /// <summary>The element type when <paramref name="type"/> is <c>List&lt;T&gt;</c> or <c>List&lt;T&gt;?</c>.</summary>
    private static Node? ListElement(Node type, out bool optional) {
        optional = type is OptionalTypeReference;
        var inner = type is OptionalTypeReference opt ? opt.InnerType : type;
        return inner is NamedTypeReference { TypeArguments: [var element] } named
            && named.TypeName is "List" or "System.Collections.Generic.List"
                ? element
                : null;
    }

    private static bool IsOptionalSet(Node type, out NamedTypeReference setType) {
        if (type is OptionalTypeReference { InnerType: NamedTypeReference { TypeName: "HashSet" } set }) {
            setType = set;
            return true;
        }
        setType = null!;
        return false;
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

        foreach (var prop in entity.Properties) {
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
    /// need no action scope, snapshot, or rollback frame.</summary>
    internal static bool IsReadOnlyAction(Action action) =>
        ReadOnlyEffectClassifier.IsReadOnly(action.Effects);
}