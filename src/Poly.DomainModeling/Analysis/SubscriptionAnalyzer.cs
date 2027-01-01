using Poly.DomainModeling.Ontology;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Ontology.Effects;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Lint-only: unified subscription contract, causality, and replay diagnostics.
/// Writes no metadata others read. Depends on Semantic (type lookup) and Capability
/// (transition targets for causality filtering).
/// </summary>
internal sealed class SubscriptionAnalyzer : INodeAnalyzer {
    public const string Id = "DomainSubscriptionAnalyzer";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(DirectRelationshipMetadata), typeof(DomainCatalogMetadata), typeof(DomainTypeLookupMetadata), typeof(RelationshipLookupMetadata), typeof(ActionCapabilityMetadata)];
    public IReadOnlyList<Type> Produces => [];
    // DomainTypeLookupMetadata (Semantic) + ActionCapabilityMetadata (Capability)
    // for causality edges filtered to transitions that can produce cycles.

    public void Analyze(AnalysisContext context, Node node) {

        if (node is Domain domain) {
            ValidateDomain(context, domain);
            return;
        }

        this.AnalyzeChildren(context, node);
    }

    /// <summary>
    /// Catalog relationship bag (same instance as the default alias).
    /// </summary>
    private static RelationshipLookupMetadata? ResolveRelationshipLookup(AnalysisContext context, Domain domain) =>
        context.GetRelationshipLookup(domain) ?? context.GetRelationshipLookup();

    private static void ValidateDomain(AnalysisContext context, Domain domain) {
        var lookup = context.GetTypeLookup(domain);
        if (lookup is null) return;

        foreach (var entity in lookup.Entities) {
            // Entity-level when is always-active (entity-level dispatch); same contract + binding
            // validation as stage-scoped (including optional peer binder).
            CheckDuplicateHandlers(context, domain, lookup, entity, entity.Subscriptions, "entity-level dispatch");
            foreach (var entitySub in entity.Subscriptions) {
                ValidateSubscription(context, entitySub, entity, domain, lookup);
            }

            foreach (var stage in entity.Stages) {
                CheckDuplicateHandlers(context, domain, lookup, entity, stage.Subscriptions, $"stage '{stage.Name}'");

                foreach (var subscription in stage.Subscriptions) {
                    ValidateSubscription(context, subscription, entity, domain, lookup);
                    // ── Replay-safety check (folded from SubscriptionReplaySafetyAnalyzer — D2.5) ──
                    var hasNonIdempotent = EffectHelpers.FlattenEffects(subscription.Effects).Any(static e =>
                        e is CreateEntityInstance or StageTransitionEffect);
                    if (hasNonIdempotent) {
                        context.ReportHint(
                            subscription,
                            $"Stage subscription (when {subscription.RelationshipName} -> {string.Join("/", subscription.StageNames)}) " +
                            $"has idempotency risk under replay because it performs create, transition, or link effects.",
                            DomainModelDiagnosticCodes.SubscriptionIdempotencyReplay);
                    }
                }
            }
        }

        // ── Causality cycle detection (restored full version — D2′.2) ──
        // Build edge graph where E₁ → E₂ exists only when E₂ has at least one action
        // that transitions to a stage E₁'s subscription watches (avoids false positives).
        // amu-w1-3: name resolve via catalog/RLM lookup (no per-subscription scan).
        var relLookup = ResolveRelationshipLookup(context, domain);
        var edges = new List<(string FromEntity, string ToEntity, string StageName)>();
        foreach (var entity in lookup.Entities) {
            foreach (var stage in entity.Stages) {
                foreach (var sub in stage.Subscriptions) {
                    if (relLookup is null
                        || !relLookup.TryGetRelationship(entity.Name, sub.RelationshipName, out var relationship))
                        continue;
                    var targetType = lookup.Types.GetValueOrDefault(relationship.Target.TypeName);
                    if (targetType is not Entity targetEntity) continue;
                    foreach (var sn in sub.StageNames) {
                        // Filter: only add edge if target entity has an action that
                        // transitions to the watched stage (capability-aware).
                        if (TargetHasTransitionTo(targetEntity, sn, context)) {
                            edges.Add((entity.Name, targetEntity.Name, sn));
                        }
                    }
                }
            }
        }

        // DFS cycle detection over the filtered edge graph
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (from, to, _) in edges) {
            if (!adjacency.TryGetValue(from, out var list))
                adjacency[from] = list = new();
            if (!list.Contains(to, StringComparer.Ordinal))
                list.Add(to);
        }

        foreach (var (from, _) in adjacency) {
            var cycle = DfsDetectCycle(from, adjacency, new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal));
            if (cycle is not null) {
                var key = string.Join("→", cycle);
                if (reported.Add(key)) {
                    context.ReportWarning(domain,
                        $"Stage-subscription cycle detected: {string.Join(" → ", cycle)}. " +
                        "This may produce infinite loops at runtime if both sides transition to the subscribed stages.",
                        DomainModelDiagnosticCodes.SubscriptionCausalityCycle);
                }
            }
        }
    }

    /// <summary>Returns true if <paramref name="entity"/> has an action that transitions to <paramref name="stageName"/>.</summary>
    private static bool TargetHasTransitionTo(Entity entity, string stageName, AnalysisContext context) {
        foreach (var action in entity.Actions) {
            var cap = context.GetMetadata<ActionCapabilityMetadata>(action);
            if (cap is not null) {
                if (cap.View.TransitionTargets.Any(s => string.Equals(s.Name, stageName, StringComparison.Ordinal)))
                    return true;
            }
            else {
                // Fallback: scan effects directly
                foreach (var effect in action.Effects)
                    if (EffectWalksToStage(effect, stageName)) return true;
            }
        }
        foreach (var stage in entity.Stages)
            foreach (var action in stage.Actions) {
                var cap = context.GetMetadata<ActionCapabilityMetadata>(action);
                if (cap is not null) {
                    if (cap.View.TransitionTargets.Any(s => string.Equals(s.Name, stageName, StringComparison.Ordinal)))
                        return true;
                }
                else {
                    foreach (var effect in action.Effects)
                        if (EffectWalksToStage(effect, stageName)) return true;
                }
            }
        return false;
    }

    private static bool EffectWalksToStage(Effect effect, string stageName) {
        if (effect is StageTransitionEffect ste && string.Equals(ste.TargetStage.StageName, stageName, StringComparison.Ordinal))
            return true;
        if (effect is CompositeEffect ce)
            return ce.Effects.Any(e => EffectWalksToStage(e, stageName));
        if (effect is ForEachEffect fe)
            return fe.Body.Any(e => EffectWalksToStage(e, stageName));
        if (effect is ConditionalEffect cond)
            return cond.ThenEffects.Any(e => EffectWalksToStage(e, stageName))
                || (cond.ElseEffects?.Any(e => EffectWalksToStage(e, stageName)) ?? false);
        return false;
    }

    /// <summary>DFS cycle detection. Returns the cycle path if found, null otherwise.</summary>
    private static List<string>? DfsDetectCycle(string start, Dictionary<string, List<string>> adj,
        HashSet<string> visiting, HashSet<string> visited) {
        if (visiting.Contains(start))
            return [start]; // back edge found
        if (visited.Contains(start))
            return null;
        visiting.Add(start);
        if (adj.TryGetValue(start, out var neighbors)) {
            foreach (var next in neighbors) {
                var sub = DfsDetectCycle(next, adj, visiting, visited);
                if (sub is not null) {
                    if (sub.Count > 0 && sub[0] != start)
                        sub.Insert(0, start);
                    visiting.Remove(start);
                    visited.Add(start);
                    return sub;
                }
            }
        }
        visiting.Remove(start);
        visited.Add(start);
        return null;
    }

    private static void ValidateSubscription(
        AnalysisContext context,
        StageSubscription subscription,
        Entity entity,
        Domain domain,
        DomainTypeLookupMetadata lookup) {

        ReportReservedPeerBinder(context, subscription, entity, domain);

        // ── Empty/blank checks ──────────────────────────────────
        if (string.IsNullOrWhiteSpace(subscription.RelationshipName)) {
            context.ReportError(
                subscription,
                "Stage subscription has an empty or missing relationship name.",
                DomainModelDiagnosticCodes.SubscriptionContractMismatch);
            return;
        }

        if (subscription.StageNames.Count == 0) {
            context.ReportError(
                subscription,
                "Stage subscription must target at least one stage name.",
                DomainModelDiagnosticCodes.SubscriptionContractMismatch);
            return;
        }

        foreach (var sn in subscription.StageNames) {
            if (string.IsNullOrWhiteSpace(sn)) {
                context.ReportError(
                    subscription,
                    "Stage subscription contains an empty stage name.",
                    DomainModelDiagnosticCodes.SubscriptionContractMismatch);
            }
        }

        if (!Enum.IsDefined(subscription.Quantifier)) {
            context.ReportError(
                subscription,
                $"Stage subscription has an undefined quantifier '{subscription.Quantifier}'.",
                DomainModelDiagnosticCodes.SubscriptionContractMismatch);
        }

        // ── Relationship resolution ──────────────────────────────
        var relationship = entity.Navigations.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, subscription.RelationshipName, StringComparison.Ordinal));

        if (relationship is null) {
            context.ReportError(
                subscription,
                $"Stage subscription references relationship '{subscription.RelationshipName}' which is not found " +
                $"on entity '{entity.Name}'.",
                DomainModelDiagnosticCodes.SubscriptionContractMismatch);
            return;
        }

        if (!SubscriptionPlanFacts.TryResolveRelationship(
                domain, entity, subscription.RelationshipName, context, out var relation)) {
            if (relation is not null && !string.IsNullOrWhiteSpace(relation.Error)) {
                context.ReportError(
                    subscription,
                    relation.Error,
                    DomainModelDiagnosticCodes.SubscriptionContractMismatch);
            }
            else {
                context.ReportError(
                    subscription,
                    $"Stage subscription targets entity '{relationship.Target.TypeName}' via relationship " +
                    $"'{subscription.RelationshipName}', but that entity does not exist in the domain.",
                    DomainModelDiagnosticCodes.SubscriptionContractMismatch);
            }
            return;
        }

        // ── Observable resolution: each name is a stage entry on the relationship target ──
        var resolvedStages = new List<string>();
        foreach (var observableName in subscription.StageNames.Distinct(StringComparer.Ordinal)) {
            if (string.IsNullOrWhiteSpace(observableName))
                continue;
            var resolved = SubscriptionPlanFacts.ResolveObservable(domain, relation, observableName);
            switch (resolved.Status) {
                case SubscriptionObservableStatus.Resolved:
                    resolvedStages.Add(observableName);
                    break;
                case SubscriptionObservableStatus.ActionNotSupported: {
                        var suggested = SubscriptionPlanFacts.SuggestStage(relation, observableName);
                        context.ReportError(
                            subscription,
                            $"Subscription observable '{observableName}' on target entity '{relation.ProducerEntityName}' " +
                            $"via relationship '{subscription.RelationshipName}' is an action, not a stage. " +
                            "Action-completion subscriptions are not supported; subscriptions target stage entry. " +
                            $"Model the lifecycle with a stage (e.g. '{suggested}') and transition into it from action " +
                            $"'{observableName}', then subscribe with 'when {subscription.RelationshipName} {suggested}'.",
                            DomainModelDiagnosticCodes.SubscriptionActionObservableNotSupported);
                        break;
                    }
                case SubscriptionObservableStatus.WrongEntity:
                    context.ReportError(
                        subscription,
                        $"Subscription observable '{observableName}' does not exist on target entity " +
                        $"'{relation.ProducerEntityName}' via relationship '{subscription.RelationshipName}'; " +
                        $"it exists on entity '{resolved.WrongEntityName}'. Watch the entity the relationship actually reaches.",
                        DomainModelDiagnosticCodes.SubscriptionObservableWrongEntity);
                    break;
                default:
                    if (!relation.IsCrossDomain && relation.LocalTarget is { } localTarget
                        && relation.ActionNames.Count == 0) {
                        var localStages = localTarget.Stages.Select(s => s.Name).ToList();
                        var localStageHint = localStages.Count == 0
                            ? "The target entity declares no stages."
                            : $"Available stages: {string.Join(", ", localStages)}";
                        context.ReportError(
                            subscription,
                            $"Stage subscription references stage '{observableName}' on entity '{localTarget.Name}' " +
                            $"via relationship '{subscription.RelationshipName}', but that stage does not exist on the target entity. " +
                            localStageHint,
                            DomainModelDiagnosticCodes.SubscriptionContractMismatch);
                    }
                    else {
                        var available = relation.StageNames.Distinct(StringComparer.Ordinal).ToList();
                        var stageHint = available.Count == 0
                            ? "The target entity declares no stages."
                            : $"Available stages: {string.Join(", ", available)}";
                        context.ReportError(
                            subscription,
                            $"Subscription observable '{observableName}' does not exist on target entity " +
                            $"'{relation.ProducerEntityName}' via relationship '{subscription.RelationshipName}'. " +
                            stageHint,
                            DomainModelDiagnosticCodes.SubscriptionObservableNotFound);
                    }
                    break;
            }
        }

        // ── Never-entered stages (#616): syntactic, not reachability ──
        // Only local target entities carry transition information; a missing observable is already
        // reported above.
        if (relation.LocalTarget is { } targetEntity && resolvedStages.Count > 0) {
            var initialName = targetEntity.InitialStage?.Name;
            var neverEntered = resolvedStages
                .Where(n => !string.Equals(n, initialName, StringComparison.Ordinal)
                    && !EntityStructureAnalyzer.TransitionsTo(targetEntity, n))
                .ToList();
            if (neverEntered.Count > 0) {
                var names = string.Join(", ", neverEntered.Select(n => $"'{n}'"));
                context.ReportWarning(
                    subscription,
                    $"Stage subscription '{subscription.RelationshipName}' watches {names} on entity " +
                    $"'{targetEntity.Name}', but nothing transitions into {(neverEntered.Count == 1 ? "that stage" : "those stages")} " +
                    $"and {(neverEntered.Count == 1 ? "it is not" : "none is")} the initial stage ('{initialName}') — " +
                    $"the handler can never fire for {names}.",
                    DomainModelDiagnosticCodes.SubscriptionToNeverEnteredStage);
            }
        }

        // ── Quantifier vs cardinality (fail-closed: reject, don't warn) ──
        bool isSingularFromSource = relationship.Cardinality is RelationshipCardinality.OneToOne
                                                         or RelationshipCardinality.ManyToOne;
        if (subscription.Quantifier != StageSubscriptionQuantifier.Each && isSingularFromSource) {
            context.ReportError(
                subscription,
                $"Stage subscription uses quantifier '{subscription.Quantifier}' on one-to-one relationship " +
                $"'{subscription.RelationshipName}'. '{subscription.Quantifier}' is meaningless on singular " +
                "relationships — omit it (Each) or change relationship cardinality.",
                DomainModelDiagnosticCodes.SubscriptionContractMismatch);
        }

        // ── Validate that subscription effect expressions reference known properties ──
        var subscriberRelNames = new HashSet<string>(
            entity.Navigations.Select(n => n.Name),
            StringComparer.Ordinal);
        ValidateSubscriptionEffectBindings(context, subscription, entity, relation, subscriberRelNames);
    }

    /// <summary>
    /// A peer binder prints as the generated handler's parameter, so a binder of a name the handler body calls from
    /// expression position shadows it (<see cref="ReservedNames.TryReservedAsPeerBinder"/>): the same
    /// <see cref="DomainModelDiagnosticCodes.ReservedMemberName"/> rule as an action parameter.
    /// </summary>
    private static void ReportReservedPeerBinder(AnalysisContext context, StageSubscription subscription, Entity entity, Domain domain) {
        if (subscription.PeerBinding is not { Length: > 0 } binder
            || !ReservedNames.TryReservedAsPeerBinder(binder, domain, context.TypeSystem, out var row))
            return;
        var handler = $"Peer binder '{binder}' of the 'when {subscription.RelationshipName} " +
            $"{string.Join(", ", subscription.StageNames)}' handler on entity '{entity.Name}'";
        context.ReportError(
            subscription,
            ReservedNames.IsGeneratedMemberName(binder) || ReservedNames.IsStageEnumRow(row)
                ? $"{handler}: {row.Reason}; rename it."
                : $"{handler} would shadow the generated C# type '{row.Name}' that Emit calls from the generated " +
                "handler body; rename it.",
            DomainModelDiagnosticCodes.ReservedMemberName);
    }

    private static void ValidateSubscriptionEffectBindings(
        AnalysisContext context,
        StageSubscription subscription,
        Entity subscriberEntity,
        SubscriptionRelationshipResolution relation,
        HashSet<string> subscriberRelNames) {
        if (subscription.Effects.Count == 0) return;

        var subscriberProps = PropertyNames(context, subscriberEntity);
        var targetProps = relation.LocalTarget is { } localTarget
            ? PropertyNames(context, localTarget)
            : new HashSet<string>(relation.FieldNames, StringComparer.Ordinal);
        var targetEntityName = relation.ProducerEntityName;
        var peerBinding = subscription.PeerBinding;
        // #509: a bare name can be an enum member used as a value, not a property read.
        var enumValues = EnumValues.Of(context);

        foreach (var effect in subscription.Effects) {
            var flags = new SubBindingFlags();
            CollectPropertyAccesses(effect, subscriberEntity, peerBinding, subscriberRelNames, flags, enumValues,
                targetEntityName, subscriberEntity.Name);

            if (flags.UsesPeerAsValue) {
                context.ReportError(
                    subscription,
                    "Subscription effects cannot use the peer binder as a whole entity. " +
                    "Only carried scalar peer fields are supported (for example 'when Rel Stage as p { assign x to p Field }').",
                    DomainModelDiagnosticCodes.SubscriptionEffectBinding);
            }

            if (flags.UnboundPeerRoot is { Length: > 0 }) {
                var binderHint = peerBinding is { Length: > 0 }
                    ? $"It is not peer binder '{peerBinding}' and not a subscriber relationship. " +
                      "Use the binder name for peer fields, or a real relationship for subscriber navigation."
                    : "No peer binder was declared. Use 'when Rel Stage as name { … name Prop … }' " +
                      "to read the transitioned peer, or a real relationship name for subscriber navigation.";
                context.ReportError(
                    subscription,
                    $"Subscription effect path-prefix root '{flags.UnboundPeerRoot}' is invalid. {binderHint}",
                    DomainModelDiagnosticCodes.SubscriptionEffectBinding);
            }

            if (flags.NestedPeerPath) {
                context.ReportError(
                    subscription,
                    "Nested path-prefix under the peer binder is not supported. " +
                    "Only scalar peer properties are allowed (e.g. 'order Code').",
                    DomainModelDiagnosticCodes.SubscriptionEffectBinding);
            }

            foreach (var propName in flags.SubscriberRefs) {
                // A navigation is a subscriber member too: 'assign owner to actor' stamps it (#1504 slice 7).
                if (!subscriberProps.Contains(propName) && !subscriberRelNames.Contains(propName)) {
                    context.ReportWarning(
                        subscription,
                        $"Subscription effect references property '{propName}' on subscriber entity " +
                        $"'{subscriberEntity.Name}', but that property does not exist. " +
                        Available(subscriberProps),
                        DomainModelDiagnosticCodes.SubscriptionEffectBinding);
                }
            }

            if (peerBinding is { Length: > 0 }) {
                foreach (var propName in flags.PeerRefs) {
                    if (!targetProps.Contains(propName)) {
                        context.ReportWarning(
                            subscription,
                            $"Subscription effect references peer property '{propName}' via binder " +
                            $"'{peerBinding}' on target entity '{targetEntityName}', but that property " +
                            $"does not exist. " +
                            Available(targetProps),
                            DomainModelDiagnosticCodes.SubscriptionEffectBinding);
                    }
                }
            }
        }
    }

    private static HashSet<string> PropertyNames(AnalysisContext context, Entity entity) {
        var domain = context.GetTypeLookup()?.Domain;
        var properties = domain is not null
            ? DirectRelationshipFacts.GetProperties(domain, entity, context)
            : entity.Properties;
        return new HashSet<string>(properties.Select(p => p.Name), StringComparer.Ordinal);
    }

    private static string Available(HashSet<string> props) =>
        props.Count == 0
            ? "The entity declares no properties."
            : $"Available: {string.Join(", ", props)}.";

    private sealed class SubBindingFlags {
        public HashSet<string> SubscriberRefs { get; } = new(StringComparer.Ordinal);
        public HashSet<string> PeerRefs { get; } = new(StringComparer.Ordinal);
        public string? UnboundPeerRoot;
        public bool NestedPeerPath;
        public bool UsesPeerAsValue;
    }

    /// <summary>
    /// #509: the bare names that are enum members used as values — the same rule
    /// <c>ExpressionTypeAnalyzer</c> applies to a name with no property behind it: a member of the
    /// hinted enum (the initializer's target property's type), else of the one enum declaring it.
    /// A name two enums declare and nothing hints is left unresolved.
    /// </summary>
    private sealed class EnumValues(DomainTypeLookupMetadata lookup, AnalysisContext context) {
        private readonly IReadOnlyDictionary<string, EnumType> _enums = DomainEnums.ByName(lookup.Domain);

        public static EnumValues? Of(AnalysisContext context) =>
            context.GetTypeLookup() is { } lookup ? new EnumValues(lookup, context) : null;

        /// <summary>The declared type name of <paramref name="propertyName"/> on <paramref name="entityTypeName"/>.</summary>
        public string? DeclaredTypeOf(string? entityTypeName, string propertyName) =>
            entityTypeName is not null
            && lookup.Types.TryGetValue(entityTypeName, out var type)
            && type is Entity entity
            && DirectRelationshipFacts.TryGetProperty(lookup.Domain, entity, propertyName, context, out var property)
                ? property.Type.TypeName
                : null;

        public string? RelationshipTargetTypeOf(string entityTypeName, string relationshipName) =>
            lookup.Types.TryGetValue(entityTypeName, out var type) && type is Entity entity
                ? entity.Navigations.FirstOrDefault(n =>
                    string.Equals(n.Name, relationshipName, StringComparison.Ordinal))?.Target.TypeName
                : null;

        public bool IsValue(string name, string? hintedEnumTypeName) =>
            (hintedEnumTypeName is not null
                && _enums.TryGetValue(hintedEnumTypeName, out var hinted)
                && hinted.MemberNames.Contains(name, StringComparer.Ordinal))
            || _enums.Values.Count(e => e.MemberNames.Contains(name, StringComparer.Ordinal)) == 1;
    }

    private static void CollectPropertyAccesses(
        Effect effect,
        Entity subscriberEntity,
        string? peerBinding,
        HashSet<string> subscriberRelNames,
        SubBindingFlags flags,
        EnumValues? enumValues,
        string? peerEntityTypeName,
        string subscriberEntityTypeName) {
        switch (effect) {
            case AssignEffect ae:
                // EffectAnalyzer reports every assign target other than a bare property
                // (a peer or relationship path, an owned field), so only a bare one is read here.
                if (ae.Target is PropertyAccess)
                    CollectFromExpression(ae.Target, peerBinding, subscriberRelNames, flags, enumValues,
                        subscriberEntityTypeName, peerEntityTypeName);
                CollectFromExpression(ae.Value, peerBinding, subscriberRelNames, flags, enumValues,
                    subscriberEntityTypeName, peerEntityTypeName);
                break;
            case StageTransitionEffect:
                break;
            case CreateEntityInstance cei:
                foreach (var init in cei.Initializers)
                    CollectFromExpression(init.Expression, peerBinding, subscriberRelNames, flags, enumValues,
                        subscriberEntityTypeName, peerEntityTypeName,
                        enumValues?.DeclaredTypeOf(cei.Type.TypeName, init.PropertyName));
                break;
            case CreateEntityInRelationshipEffect cir: {
                    var createdTypeName = subscriberEntity.Navigations
                        .FirstOrDefault(n => string.Equals(n.Name, cir.RelationshipName, StringComparison.Ordinal))
                        ?.Target.TypeName;
                    foreach (var init in cir.Initializers)
                        CollectFromExpression(init.Expression, peerBinding, subscriberRelNames, flags, enumValues,
                            subscriberEntityTypeName, peerEntityTypeName,
                            enumValues?.DeclaredTypeOf(createdTypeName, init.PropertyName));
                    break;
                }
            case InvokeActionEffect iae:
                foreach (var binding in iae.ParameterBindings)
                    CollectFromExpression(binding.Expression, peerBinding, subscriberRelNames, flags, enumValues,
                        subscriberEntityTypeName, peerEntityTypeName);
                break;
            case ConditionalEffect ce:
                CollectFromExpression(ce.Condition, peerBinding, subscriberRelNames, flags, enumValues,
                    subscriberEntityTypeName, peerEntityTypeName);
                foreach (var e in ce.ThenEffects)
                    CollectPropertyAccesses(e, subscriberEntity, peerBinding, subscriberRelNames, flags, enumValues,
                        peerEntityTypeName, subscriberEntityTypeName);
                if (ce.ElseEffects is not null)
                    foreach (var e in ce.ElseEffects)
                        CollectPropertyAccesses(e, subscriberEntity, peerBinding, subscriberRelNames, flags, enumValues,
                            peerEntityTypeName, subscriberEntityTypeName);
                break;
            case CompositeEffect ce:
                foreach (var e in ce.Effects)
                    CollectPropertyAccesses(e, subscriberEntity, peerBinding, subscriberRelNames, flags, enumValues,
                        peerEntityTypeName, subscriberEntityTypeName);
                break;
            case ForEachEffect fe:
                if (fe.Where is not null)
                    CollectFromExpression(fe.Where, peerBinding, subscriberRelNames, flags, enumValues,
                        subscriberEntityTypeName, peerEntityTypeName);
                foreach (var e in fe.Body)
                    CollectPropertyAccesses(e, subscriberEntity, peerBinding, subscriberRelNames, flags, enumValues,
                        peerEntityTypeName, subscriberEntityTypeName);
                break;
        }
    }

    private static void CollectFromExpression(
        DomainExpression expr,
        string? peerBinding,
        HashSet<string> subscriberRelNames,
        SubBindingFlags flags,
        EnumValues? enumValues,
        string subscriberEntityTypeName,
        string? peerEntityTypeName,
        string? enumHint = null) {
        switch (expr) {
            case ParameterAccess parameter:
                if (peerBinding is { Length: > 0 }
                    && string.Equals(parameter.Name, peerBinding, StringComparison.Ordinal)) {
                    flags.UsesPeerAsValue = true;
                    break;
                }
                break;
            case PropertyAccess pa:
                if (peerBinding is { Length: > 0 }
                    && string.Equals(pa.Name, peerBinding, StringComparison.Ordinal)) {
                    // A bare peer binder is the peer instance itself, which is not a carried scalar field.
                    flags.UsesPeerAsValue = true;
                    break;
                }
                if (enumValues?.IsValue(pa.Name, enumHint) != true) {
                    flags.SubscriberRefs.Add(pa.Name);
                }
                break;
            case MemberAccess ma: {
                    var rootName = MemberAccessRootName(ma);
                    if (peerBinding is { Length: > 0 }
                        && string.Equals(rootName, peerBinding, StringComparison.Ordinal)) {
                        if (ma.Target is PropertyAccess or ParameterAccess)
                            flags.PeerRefs.Add(ma.MemberName);
                        else
                            flags.NestedPeerPath = true;
                        return;
                    }
                    if (rootName is not null && subscriberRelNames.Contains(rootName))
                        return;
                    if (ma.Target is DomainExpression memberTarget)
                        CollectFromExpression(memberTarget, peerBinding, subscriberRelNames, flags, enumValues,
                            subscriberEntityTypeName, peerEntityTypeName, enumHint);
                    return;
                }
            case RelationshipNavigation rn:
                if (peerBinding is { Length: > 0 }
                    && string.Equals(rn.RelationshipName, peerBinding, StringComparison.Ordinal)) {
                    if (rn.TargetProperty is RelationshipNavigation)
                        flags.NestedPeerPath = true;
                    else if (rn.TargetProperty is PropertyAccess peerPa)
                        flags.PeerRefs.Add(peerPa.Name);
                    else if (rn.TargetProperty is MemberAccess peerMember) {
                        if (peerMember.Target is PropertyAccess or ParameterAccess)
                            flags.PeerRefs.Add(peerMember.MemberName);
                        else
                            flags.NestedPeerPath = true;
                    }
                    else if (rn.TargetProperty is Comparison peerCmp && peerCmp.Left is PropertyAccess peerLeft) {
                        // `p payloadKind is Replace`: the peer property is the path leaf; the
                        // right operand resolves on the peer entity first, then the subscriber.
                        flags.PeerRefs.Add(peerLeft.Name);
                        CollectPathComparisonRight(peerCmp.Right, peerBinding, subscriberRelNames, flags, enumValues,
                            subscriberEntityTypeName, peerEntityTypeName, peerEntityTypeName,
                            enumValues?.DeclaredTypeOf(peerEntityTypeName, peerLeft.Name));
                    }
                    else {
                        // Comparisons under peer root still need leaf props; nested rel is rejected above.
                        CollectPeerScalars(rn.TargetProperty, flags);
                        if (EffectAnalyzer.EnumerateRelationshipNavigations(rn.TargetProperty).Any())
                            flags.NestedPeerPath = true;
                    }
                    return;
                }

                if (!subscriberRelNames.Contains(rn.RelationshipName)) {
                    // Not a subscriber relationship and not the peer binder → unbound peer-like root (F1).
                    flags.UnboundPeerRoot ??= rn.RelationshipName;
                    return;
                }

                // Real subscriber relationship path-prefix (a read): walk its inner properties.
                if (rn.TargetProperty is Comparison relCmp && relCmp.Left is PropertyAccess relLeft) {
                    // The left property belongs to the related entity; the right operand is in
                    // the subscriber scope, with an enum hint from the related property.
                    var relTargetType = enumValues?.RelationshipTargetTypeOf(subscriberEntityTypeName, rn.RelationshipName);
                    CollectPathComparisonRight(relCmp.Right, peerBinding, subscriberRelNames, flags, enumValues,
                        subscriberEntityTypeName, peerEntityTypeName, relTargetType,
                        enumValues?.DeclaredTypeOf(relTargetType, relLeft.Name));
                    return;
                }
                CollectFromExpression(rn.TargetProperty, peerBinding, subscriberRelNames, flags, enumValues,
                    subscriberEntityTypeName, peerEntityTypeName);
                return;
        }

        foreach (var child in expr.Children.OfType<DomainExpression>())
            CollectFromExpression(child, peerBinding, subscriberRelNames, flags, enumValues,
                subscriberEntityTypeName, peerEntityTypeName, enumHint);
    }

    /// <summary>
    /// The right operand of a path-prefix comparison resolves in the caller/subscriber scope when it
    /// declares the name, and otherwise in the related (peer/target) entity's scope.
    /// </summary>
    private static void CollectPathComparisonRight(
        DomainExpression rhs,
        string? peerBinding,
        HashSet<string> subscriberRelNames,
        SubBindingFlags flags,
        EnumValues? enumValues,
        string subscriberEntityTypeName,
        string? peerEntityTypeName,
        string? targetEntityTypeName,
        string? enumHint) {
        static bool SubscriberDeclares(DomainExpression candidate, string subscriber, string? peerBinding, EnumValues? values) =>
            candidate switch {
                PropertyAccess pa => values?.DeclaredTypeOf(subscriber, pa.Name) is not null,
                RelationshipNavigation rn => peerBinding is not null
                    && string.Equals(rn.RelationshipName, peerBinding, StringComparison.Ordinal),
                Literal => false,
                _ => candidate.Children.OfType<DomainExpression>()
                    .Any(child => SubscriberDeclares(child, subscriber, peerBinding, values)),
            };
        if (!SubscriberDeclares(rhs, subscriberEntityTypeName, peerBinding, enumValues) && targetEntityTypeName is not null) {
            if (rhs is PropertyAccess targetProperty
                && enumValues?.DeclaredTypeOf(targetEntityTypeName, targetProperty.Name) is not null) {
                if (string.Equals(targetEntityTypeName, peerEntityTypeName, StringComparison.Ordinal))
                    flags.PeerRefs.Add(targetProperty.Name);
                return;
            }
            if (rhs is RelationshipNavigation targetNav
                && enumValues?.RelationshipTargetTypeOf(targetEntityTypeName, targetNav.RelationshipName) is not null)
                return;
        }
        CollectFromExpression(rhs, peerBinding, subscriberRelNames, flags, enumValues,
            subscriberEntityTypeName, peerEntityTypeName, enumHint);
    }

    private static string? MemberAccessRootName(DomainExpression expr) => expr switch {
        PropertyAccess property => property.Name,
        ParameterAccess parameter => parameter.Name,
        MemberAccess member => MemberAccessRootName(member.Target),
        _ => null,
    };

    private static void CollectPeerScalars(DomainExpression expr, SubBindingFlags flags) {
        switch (expr) {
            case PropertyAccess pa:
                flags.PeerRefs.Add(pa.Name);
                break;
            default:
                foreach (var child in expr.Children.OfType<DomainExpression>())
                    CollectPeerScalars(child, flags);
                break;
        }
    }

    /// <summary>
    /// #615: handlers sharing a key in one scope all run, in declaration order (Q11); nothing is
    /// removed. One warning per group, on the second declaration. The key is intentionally
    /// stage-order-insensitive, unlike <c>RemoveStageSubscriptionChange.SemanticMatch</c>.
    /// The same key at entity level and inside a stage is not a duplicate: Q11 orders
    /// entity-level before stage-scoped, which presupposes both placements coexisting.
    /// </summary>
    private static void CheckDuplicateHandlers(
        AnalysisContext context, Domain domain, DomainTypeLookupMetadata lookup, Entity entity,
        IReadOnlyList<StageSubscription> subscriptions, string scope) {
        if (subscriptions.Count < 2) return;
        // A subscription that fails any DMSS003 check is skipped: nothing runs, so "both run"
        // would be noise on a domain that fails analysis. The one exception is an unavailable
        // relationship lookup (ResolveRelationshipLookup returns null): skipped silently,
        // unreachable in practice and fail-closed here.
        var resolvable = subscriptions.Where(sub => Resolves(context, domain, lookup, entity, sub)).ToList();
        foreach (var group in resolvable.GroupBy(SubscriptionPlanFacts.HandlerKey, StringComparer.Ordinal)) {
            var members = group.ToList();
            if (members.Count < 2) continue;
            var handlers = members.Count == 2 ? "Both run" : $"All {members.Count} handlers run";
            context.ReportWarning(
                members[1],
                $"Duplicate 'when' handlers in {scope} of entity '{entity.Name}': " +
                $"{SubscriptionKey(members[0])} is declared {members.Count} times. " +
                $"{handlers}, in declaration order — nothing is removed.",
                DomainModelDiagnosticCodes.SubscriptionDuplicateHandler);

            foreach (var identical in members.GroupBy(SubscriptionPlanFacts.StructuralKey, StringComparer.Ordinal)) {
                var same = identical.ToList();
                if (same.Count < 2) continue;
                context.ReportError(
                    same[1],
                    $"Duplicate 'when' handler in {scope} of entity '{entity.Name}' repeats " +
                    $"{SubscriptionKey(same[0])} with structurally identical effects. " +
                    "Remove the duplicate or change one handler's effects.",
                    DomainModelDiagnosticCodes.SubscriptionDuplicateObservable);
            }
        }
    }

    private static bool Resolves(
        AnalysisContext context, Domain domain, DomainTypeLookupMetadata lookup, Entity entity, StageSubscription sub) {
        if (string.IsNullOrWhiteSpace(sub.RelationshipName) || sub.StageNames.Count == 0
            || sub.StageNames.Any(string.IsNullOrWhiteSpace) || !Enum.IsDefined(sub.Quantifier))
            return false;
        if (!SubscriptionPlanFacts.TryResolveRelationship(domain, entity, sub.RelationshipName, context, out var relation))
            return false;
        if (sub.Quantifier != StageSubscriptionQuantifier.Each
            && relation.Relationship.Cardinality is RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne)
            return false;
        return sub.StageNames.All(name =>
            SubscriptionPlanFacts.ResolveObservable(domain, relation, name).Status
                == SubscriptionObservableStatus.Resolved);
    }

    private static string SubscriptionKey(StageSubscription sub) =>
        $"{sub.RelationshipName} -> {string.Join("/", sub.StageNames)} ({sub.Quantifier}" +
        (sub.PeerBinding is { Length: > 0 } ? $", as {sub.PeerBinding}" : "") + ")";
}