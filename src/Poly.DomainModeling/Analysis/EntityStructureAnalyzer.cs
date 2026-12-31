using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Pre-computes <see cref="EntityStructureMetadata"/> for every entity in the domain.
///
/// This pass runs during the analysis pipeline so lowering passes (StorageAnalyzer,
/// AggregateAnalyzer) can consume the results without re-scanning properties and
/// constraints. The metadata captures entity-local structural properties:
/// root detection, key structure, soft-delete, and stage tracking.
///
/// Cross-entity parent resolution (aggregate ownership) remains in the lowering
/// layer because it depends on <see cref="EffectTopology"/>.
/// </summary>
internal sealed class EntityStructureAnalyzer : INodeAnalyzer {
    public const string Id = "DomainEntityStructureAnalyzer";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(DomainCatalogMetadata), typeof(DomainTypeLookupMetadata), typeof(DirectRelationshipMetadata)];
    public IReadOnlyList<Type> Produces => [typeof(EntityStructureMetadata)];

    public void Analyze(AnalysisContext context, Node node) {

        if (node is Domain domain) {
            AnalyzeDomain(context, domain);
            return;
        }

        this.AnalyzeChildren(context, node);
    }

    private static void AnalyzeDomain(AnalysisContext context, Domain domain) {
        var lookup = context.GetTypeLookup(domain);
        if (lookup is null) return;

        foreach (var entity in lookup.Entities) {
            var metadata = ComputeStructure(entity, domain, lookup, context);
            context.SetMetadata(entity, metadata);
        }
    }

    private static EntityStructureMetadata ComputeStructure(
        Entity entity, Domain domain, DomainTypeLookupMetadata lookup, AnalysisContext context) {
        var effectiveProperties = DirectRelationshipFacts.GetProperties(domain, entity, context);

        // ── Natural key detection ──────────────────────────────
        var uniqueProp = effectiveProperties.FirstOrDefault(p =>
            p.Constraints.Any(c => c is UniqueConstraint));
        var hasNaturalKey = uniqueProp is not null;
        var keyPropName = uniqueProp?.Name;

        // ── Root detection ────────────────────────────────────
        // An entity is a root unless something owns it: a required reference to
        // another entity (a singular nav to its owner, or an entity-typed property),
        // or another entity's `owned` nav (which makes that target a child).
        var isRoot = !HasRequiredEntityRef(entity, domain, lookup) && !IsOwnedTarget(entity, domain);

        // ── Stage tracking ────────────────────────────────────
        // A single stage with no entry/exit, no stage policy, and no transition
        // into it is implicit: the lifecycle is constant and the printed type
        // needs no stage enum or CurrentStage field (G21).
        var hasStages = entity.Stages.Count > 0 && !IsImplicitStage(entity, domain);
        string? stageEnumTypeName = null;
        IReadOnlyDictionary<string, Stage>? stageByName = null;
        if (hasStages) {
            stageEnumTypeName = StageEnumTypeNameFor(entity, domain);
            stageByName = entity.Stages.ToDictionary(s => s.Name, StringComparer.Ordinal);
        }

        var assignOnlyPropertyNames = ComputeAssignOnlyPropertyNames(entity);
        var entryAssignedPropertyNames = ComputeEntryAssignedPropertyNames(entity);
        var createSlots = ComputeCreateSlots(entity, domain, entryAssignedPropertyNames,
            RuntimeAnalysisCache.BoundSession(domain)?.Options.WorkspaceDomainApi == true, context);
        var requiredPropertyNames = ComputeRequiredPropertyNames(entity, domain, context);

        // ── Lifecycle detection ────────────────────────────────
        // A property whose type is a domain enum whose member-name set is exactly
        // equal (ordinal, same count) to the entity's stage-name set is the lifecycle
        // property. Exactly one candidate → that property; zero → none; more than
        // one → throw (fail closed, never guess).
        string? lifecyclePropertyName = null;
        string? lifecycleEnumTypeName = null;
        if (hasStages) {
            var stageNames = entity.Stages.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
            var candidates = new List<(string Property, string Enum)>();
            foreach (var prop in effectiveProperties) {
                if (!lookup.Types.TryGetValue(prop.Type.TypeName, out var resolved)
                    || resolved is not EnumType enumType)
                    continue;
                if (enumType.MemberNames.Count != stageNames.Count)
                    continue;
                if (!enumType.MemberNames.All(stageNames.Contains))
                    continue;
                candidates.Add((prop.Name, enumType.Name));
            }
            if (candidates.Count > 1) {
                throw new InvalidOperationException(
                    $"Entity '{entity.Name}' has multiple lifecycle-enum candidate properties " +
                    $"({string.Join(", ", candidates.Select(c => $"'{c.Property}'"))}); cannot infer the lifecycle property.");
            }
            if (candidates.Count == 1) {
                lifecyclePropertyName = candidates[0].Property;
                lifecycleEnumTypeName = candidates[0].Enum;
            }
        }

        // ── Enum-typed property map (property name → enum type name) ──
        Dictionary<string, string>? enumPropertyNames = null;
        foreach (var prop in effectiveProperties) {
            if (lookup.Types.TryGetValue(prop.Type.TypeName, out var resolved)
                && resolved is EnumType) {
                (enumPropertyNames ??= new Dictionary<string, string>(StringComparer.Ordinal))[prop.Name] = prop.Type.TypeName;
            }
        }

        var actorStorage = entity.Actor?.ClassifyStorage(
            entity,
            ActorMetadata.IsReferencedAsEntity(entity, domain) || ActorUsedAsEntity(entity, context));

        return new EntityStructureMetadata(
            isRoot, hasNaturalKey, keyPropName,
            hasStages, stageEnumTypeName, stageByName, createSlots,
            requiredPropertyNames, enumPropertyNames, entryAssignedPropertyNames,
            lifecyclePropertyName, lifecycleEnumTypeName, assignOnlyPropertyNames,
            GuardClosedProperties.Compute(entity, domain, context).Closed,
            entity.KeyProperties ?? [],
            actorStorage
        );
    }

    /// <summary>
    /// True when an analyzed expression references <paramref name="actor"/> as an entity (a bare
    /// <c>actor</c> or a non-claim actor member read), which makes a key-and-claims actor a
    /// principal-snapshot stored row (#1504 D3/identity storage rule).
    /// </summary>
    private static bool ActorUsedAsEntity(Entity actor, AnalysisContext context) {
        var found = false;
        void Visit(Node node) {
            if (found)
                return;
            if (node is DomainExpression expression) {
                if (context.GetMetadata<ActorReferenceMetadata>(expression) is { } reference
                    && string.Equals(reference.ActorEntityName, actor.Name, StringComparison.Ordinal)) {
                    found = true;
                    return;
                }
                if (context.GetMetadata<ActorMemberMetadata>(expression) is { RequiresResolvedActor: true } member
                    && string.Equals(member.ActorEntityName, actor.Name, StringComparison.Ordinal)) {
                    found = true;
                    return;
                }
            }
            foreach (var child in node.Children)
                Visit(child);
        }
        if (context.GetTypeLookup()?.Domain is { } domain)
            Visit(domain);
        return found;
    }

    /// <summary>
    /// The one requiredness rule: a property is required at create unless it carries
    /// <c>optional</c>. <c>default(...)</c> supplies a value when omitted, and the first
    /// stage's entry effects initialize their targets — both are create exceptions, not
    /// different requiredness.
    /// </summary>
    internal static bool IsRequired(Property property) =>
        !property.Constraints.Any(static c => c is OptionalConstraint);

    internal static IReadOnlySet<string> ComputeRequiredPropertyNames(
        Entity entity, Domain? domain = null, INodeMetadataProvider? analysis = null) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var properties = domain is not null
            ? DirectRelationshipFacts.GetProperties(domain, entity, analysis)
            : entity.Properties;
        foreach (var prop in properties) {
            if (IsRequired(prop))
                names.Add(prop.Name);
        }
        return names;
    }

    /// <summary>
    /// Names of entity properties assigned by the initial stage's entry effects. The
    /// exported constructor runs those effects after setting CurrentStage, so these
    /// props are body-initialized — never ctor params (a param would be dead + written
    /// twice, e.g. StartedAt). Published on <see cref="EntityStructureMetadata.EntryAssignedPropertyNames"/>
    /// so the exporter's ctor emission and this signature stay in lockstep.
    /// Definitely assigned: top-level <c>OnEntry</c> assigns only. The may-assign create-time set
    /// (conditional, loop, exit, hop, invoked action) is <c>StageEntryFacts.EntryAssignedProperties</c>,
    /// which only fail-closed checks may read (<c>DMEFF019</c>).
    /// </summary>
    internal static IReadOnlySet<string> ComputeEntryAssignedPropertyNames(Entity entity) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (entity.Stages.Count > 0) {
            foreach (var effect in entity.InitialStage!.OnEntryEffects) {
                if (effect is AssignEffect ae && ae.Target is PropertyAccess pa)
                    names.Add(pa.Name);
            }
        }
        return names;
    }

    /// <summary>Also reused by key analysis (#405) to mean "assigned by any effect at all" for immutability, not only constructor ordering.</summary>
    internal static IReadOnlySet<string> ComputeAssignOnlyPropertyNames(Entity entity) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Walk(IEnumerable<Effect> effects) {
            foreach (var effect in effects) {
                switch (effect) {
                    case AssignEffect { Target: PropertyAccess property }:
                        names.Add(property.Name);
                        break;
                    case CompositeEffect composite:
                        Walk(composite.Effects);
                        break;
                    case ForEachEffect forEach:
                        Walk(forEach.Body);
                        break;
                    case ConditionalEffect conditional:
                        Walk(conditional.ThenEffects);
                        if (conditional.ElseEffects is not null)
                            Walk(conditional.ElseEffects);
                        break;
                }
            }
        }
        foreach (var action in entity.Actions)
            Walk(action.Effects);
        foreach (var stage in entity.Stages) {
            foreach (var action in stage.Actions)
                Walk(action.Effects);
            Walk(stage.OnEntryEffects);
            Walk(stage.OnExitEffects);
            foreach (var subscription in stage.Subscriptions)
                Walk(subscription.Effects);
        }
        foreach (var subscription in entity.Subscriptions)
            Walk(subscription.Effects);
        return names;
    }

    /// <summary>
    /// The generated stage enum's type name for <paramref name="entity"/> (<c>{Entity}Stage</c>, or a declared enum of
    /// that name), or null when the entity has no generated enum (no stages, or only an implicit stage). The one function
    /// the emitter and the reserved-name rule both use.
    /// </summary>
    internal static string? StageEnumTypeNameFor(Entity entity, Domain domain) =>
        entity.Stages.Count > 0 && !IsImplicitStage(entity, domain)
            ? domain.Types.OfType<EnumType>().FirstOrDefault(e => e.Name == StageEnumName.Default(entity.Name))?.Name
                ?? StageEnumName.Default(entity.Name)
            : null;

    /// <summary>
    /// True when the entity has exactly one stage that is not observable: no
    /// entry/exit effects, no stage policies, and no effect transitions into it.
    /// Such a stage is constant, so the printer omits the stage enum and
    /// <c>CurrentStage</c>; stage-scoped actions become entity-level.
    /// </summary>
    internal static bool IsImplicitStage(Entity entity, Domain? domain = null) {
        if (entity.Stages.Count != 1)
            return false;
        var stage = entity.InitialStage!;
        if (stage.OnEntryEffects.Count > 0
            || stage.OnExitEffects.Count > 0
            || stage.Policies.Count > 0
            || stage.Subscriptions.Count > 0)
            return false;
        if (domain is not null && IsWatchedStage(entity, stage.Name, domain))
            return false;
        return !TransitionsTo(entity, stage.Name);
    }

    /// <summary>True when any subscription in the domain watches <paramref name="stageName"/> on <paramref name="entity"/>.</summary>
    private static bool IsWatchedStage(Entity entity, string stageName, Domain domain) {
        foreach (var source in domain.Types.OfType<Entity>()) {
            var subscriptions = source.Subscriptions
                .Concat(source.Stages.SelectMany(s => s.Subscriptions));
            foreach (var subscription in subscriptions) {
                if (!subscription.StageNames.Contains(stageName, StringComparer.Ordinal))
                    continue;
                var target = source.Navigations.FirstOrDefault(n =>
                    string.Equals(n.Name, subscription.RelationshipName, StringComparison.Ordinal));
                if (target is not null
                    && string.Equals(target.Target.TypeName, entity.Name, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when anything in <paramref name="entity"/> transitions into <paramref name="stageName"/>:
    /// entity and stage actions, entity and stage subscriptions, entry and exit effects, through
    /// nested composite, conditional and for-each effects. Also read by
    /// <c>SubscriptionAnalyzer</c> for DMSS007. <c>SubscriptionAnalyzer.TargetHasTransitionTo</c> is a
    /// narrower, actions-only walk for causality edges and must not be used for that.
    /// </summary>
    internal static bool TransitionsTo(Entity entity, string stageName) {
        static bool In(IEnumerable<Effect> effects, string target) =>
            effects.Any(effect => effect switch {
                StageTransitionEffect transition =>
                    string.Equals(transition.TargetStage.StageName, target, StringComparison.Ordinal),
                CompositeEffect composite => In(composite.Effects, target),
                ForEachEffect forEach => In(forEach.Body, target),
                ConditionalEffect conditional =>
                    In(conditional.ThenEffects, target)
                    || (conditional.ElseEffects is not null && In(conditional.ElseEffects, target)),
                _ => false
            });

        return entity.Actions.Any(a => In(a.Effects, stageName))
            || entity.Subscriptions.Any(s => In(s.Effects, stageName))
            || entity.Stages.Any(stage =>
                stage.Actions.Any(a => In(a.Effects, stageName))
                || In(stage.OnEntryEffects, stageName)
                || In(stage.OnExitEffects, stageName)
                || stage.Subscriptions.Any(s => In(s.Effects, stageName)));
    }

    /// <summary>
    /// The entity's <c>Create</c> slots in member declaration order: every property that is not
    /// definitely entry-assigned (the constructor's entry effects initialize those) and is not
    /// action-derived (assigned only by effects, with no declared create default), and every
    /// singular navigation. Collection navigations are owned by create-in actions (#526), so the
    /// public factory starts them empty instead of accepting unvalidated children.
    /// </summary>
    private static IReadOnlyList<CreateSlot> ComputeCreateSlots(
        Entity entity, Domain domain, IReadOnlySet<string> entryAssigned, bool workspaceApi,
        INodeMetadataProvider? analysis) {
        var actionAssigned = ComputeActionAssignedPropertyNames(entity);
        var slots = new List<CreateSlot>();
        foreach (var member in EntityDeclarationOrder.Members(entity)) {
            switch (member.Node) {
                case Property prop when workspaceApi
                    && !entryAssigned.Contains(prop.Name)
                    && !IsPrefixed(prop)
                    && actionAssigned.Contains(prop.Name)
                    && prop.Constraints.OfType<DefaultValueConstraint>().FirstOrDefault() is { } actionDefault:
                    // Workspace action-derived state is never a public create input (#1596). The declared
                    // default is the constructed initial value, applied without a caller parameter.
                    slots.Add(new CreateSlot(
                        prop.Name, CreateSlotKind.ActionInitialized, prop.Type, CreateSlotShape.Scalar,
                        actionDefault));
                    break;
                case Property prop when !entryAssigned.Contains(prop.Name)
                    && !IsActionDerived(prop, actionAssigned, workspaceApi):
                    slots.Add(new CreateSlot(
                        prop.Name, SlotKindFor(prop), prop.Type, CreateSlotShape.Scalar,
                        prop.Constraints.OfType<DefaultValueConstraint>().FirstOrDefault()));
                    break;
                case Relationship rel: {
                        if (DirectRelationshipFacts.TryGetDerivedProperty(domain, rel, analysis, out var derived)) {
                            if (!entryAssigned.Contains(derived.Name)
                                && !IsActionDerived(derived, actionAssigned, workspaceApi)) {
                                slots.Add(new CreateSlot(
                                    derived.Name, SlotKindFor(derived), derived.Type, CreateSlotShape.Scalar));
                            }
                            break;
                        }
                        if (DirectRelationshipFacts.IsCrossDomain(domain, rel))
                            break;
                        var isMany = rel.Cardinality is RelationshipCardinality.OneToMany
                            or RelationshipCardinality.ManyToMany;
                        if (isMany)
                            break;
                        slots.Add(new CreateSlot(
                            rel.Name, SlotKindFor(rel), rel.Target,
                            CreateSlotShape.Reference,
                            IsSelfNavigation: string.Equals(rel.Target.TypeName, entity.Name, StringComparison.Ordinal)));
                        break;
                    }
            }
        }
        return slots;
    }

    /// <summary>Any property assigned by the entity's own actions is action-derived state: it is never
    /// a public create input (#526, #1596), whether or not it declares a <c>default(...)</c>. Shared by
    /// slot selection, simulator create validation, and initializer fail-closed validation.</summary>
    internal static bool IsActionDerived(Entity entity, Property property, Domain domain) =>
        IsActionDerived(property, ComputeActionAssignedPropertyNames(entity),
            RuntimeAnalysisCache.BoundSession(domain)?.Options.WorkspaceDomainApi == true);

    private static bool IsActionDerived(Property property, IReadOnlySet<string> actionAssigned, bool workspaceApi) =>
        !IsPrefixed(property)
        && actionAssigned.Contains(property.Name)
        && (workspaceApi
            ? property.Constraints.Any(static c => c is DefaultValueConstraint) || !IsRequired(property)
            : !IsRequired(property) && !property.Constraints.Any(static c => c is DefaultValueConstraint));

    internal static bool IsActionAssigned(Entity entity, string propertyName) =>
        ComputeActionAssignedPropertyNames(entity).Contains(propertyName);

    private static bool IsPrefixed(Property property) =>
        property.Constraints.Any(static c => c is PrefixedConstraint);

    /// <summary>Properties assigned by entity or stage action effects (not subscriptions or entry/exit blocks).</summary>
    internal static IReadOnlySet<string> ComputeActionAssignedPropertyNames(Entity entity) {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Walk(IEnumerable<Effect> effects) {
            foreach (var effect in effects) {
                switch (effect) {
                    case AssignEffect { Target: PropertyAccess property }:
                        names.Add(property.Name);
                        break;
                    case CompositeEffect composite:
                        Walk(composite.Effects);
                        break;
                    case ForEachEffect forEach:
                        Walk(forEach.Body);
                        break;
                    case ConditionalEffect conditional:
                        Walk(conditional.ThenEffects);
                        if (conditional.ElseEffects is not null)
                            Walk(conditional.ElseEffects);
                        break;
                }
            }
        }
        foreach (var action in entity.Actions)
            Walk(action.Effects);
        foreach (var stage in entity.Stages)
            foreach (var action in stage.Actions)
                Walk(action.Effects);
        return names;
    }

    /// <summary>
    /// A property's create slot kind: a <c>default(...)</c> makes it Defaulted (with or without
    /// <c>optional</c>); otherwise a required property is Required and an optional one Optional.
    /// </summary>
    internal static CreateSlotKind SlotKindFor(Property property) =>
        property.Constraints.Any(static c => c is PrefixedConstraint) ? CreateSlotKind.Generated
        : property.Constraints.Any(static c => c is DefaultValueConstraint) ? CreateSlotKind.Defaulted
        : IsRequired(property) ? CreateSlotKind.Required
        : CreateSlotKind.Optional;

    /// <summary>
    /// A navigation's create slot kind: the one place it is decided. A required to-one
    /// (<see cref="Relationship.IsRequiredToOne"/>) is Required; every other navigation is
    /// Optional. The create guard (<c>ConstraintCheckWriter.RequiredSlotCheck</c>) takes any shape.
    /// </summary>
    internal static CreateSlotKind SlotKindFor(Relationship navigation) {
        ArgumentNullException.ThrowIfNull(navigation);
        return navigation.IsRequiredToOne() ? CreateSlotKind.Required : CreateSlotKind.Optional;
    }

    /// <summary>
    /// Determines if an entity has a required entity reference in its
    /// constructor params (either as a property or an outgoing singular nav).
    /// </summary>
    private static bool HasRequiredEntityRef(Entity entity, Domain domain, DomainTypeLookupMetadata lookup) {
        var requiredProps = ComputeRequiredPropertyNames(entity, domain);
        if (DirectRelationshipFacts.GetProperties(domain, entity).Any(p =>
            requiredProps.Contains(p.Name) &&
            !p.Constraints.Any(c => c is DefaultValueConstraint) &&
            lookup.Types.TryGetValue(p.Type.TypeName, out var type) && type is Entity))
            return true;

        // A required to-one names an owner of this entity. An `owned` nav declares this entity
        // the owner of the target, and an `optional` one may stay unset, so neither does. A bare
        // self-navigation is refused (DMREL006), so it does not decide root-ness either.
        foreach (var rel in entity.Navigations) {
            if (DirectRelationshipFacts.IsCrossDomain(domain, rel))
                continue;
            if (rel.IsRequiredToOne()
                && !string.Equals(rel.Target.TypeName, entity.Name, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// True when another entity declares an <c>owned</c> nav to this one — the target
    /// of an owned relationship is a child, never a root.
    /// </summary>
    private static bool IsOwnedTarget(Entity entity, Domain domain) {
        foreach (var other in domain.Types.OfType<Entity>()) {
            if (string.Equals(other.Name, entity.Name, StringComparison.Ordinal))
                continue;
            foreach (var rel in other.Navigations) {
                if (rel.SourceOwnsTarget
                    && string.Equals(rel.Target.TypeName, entity.Name, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }
}