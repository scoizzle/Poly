using Poly.DomainModeling.Ontology;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;
using Poly.DomainModeling.Meaning;

namespace Poly.DomainModeling.Analysis;

/// <summary>Lint-only: tree-shape diagnostics; writes no metadata others read.</summary>
internal sealed class StructuralDomainAnalyzer : INodeAnalyzer {
    public const string Id = "DomainStructuralDomainAnalyzer";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [typeof(DirectRelationshipMetadata)];
    public IReadOnlyList<Type> Produces => [];

    public void Analyze(AnalysisContext context, Node node) {
        switch (node) {
            case Domain domain:
                AnalyzeDomain(context, domain);
                break;
            case Entity entity:
                AnalyzeEntity(context, entity);
                break;
            case Stage stage:
                AnalyzeStage(context, stage);
                break;

            case Action action:
                AnalyzeAction(context, action);
                break;
            case EnumType enumType:
                AnalyzeEnum(context, enumType);
                break;
            case Relationship relationship:
                AnalyzeRelationship(context, relationship);
                break;
            case DomainExpression:
                // Expressions are walked via AnalyzeChildren. No special structural rules yet.
                break;
        }

        this.AnalyzeChildren(context, node);
    }

    private static void AnalyzeDomain(AnalysisContext context, Domain domain) {
        // Type names remain domain-global (entities, enums, primitives).
        ReportDuplicateNames(context, domain.Types.Cast<DomainMember>(), "domain", domain.Name);

        // A parameter named exactly like a generated stage enum type shadows it where the body reads the enum. The
        // domain is in hand here, before the type lookup exists, so this is the one place the rule runs for parameters.
        foreach (var entity in domain.Types.OfType<Entity>())
            DomainAnalysis.ForEachAction(entity, action => {
                foreach (var parameter in action.Parameters) {
                    if (ReservedNames.TryReservedAsActionParameter(parameter.Name, action, domain, context.TypeSystem, out var row)
                        && ReservedNames.IsStageEnumRow(row))
                        context.ReportError(
                            parameter,
                            $"Parameter '{parameter.Name}' of action '{action.Name}': {row.Reason}; rename it.",
                            DomainModelDiagnosticCodes.ReservedMemberName);
                }
            });

        // S-17 (#797): a stage name becomes a member of the generated {Entity}Stage enum, so the
        // enum-scope reserved names apply wherever that enum is generated.
        foreach (var entity in domain.Types.OfType<Entity>()) {
            if (!ReservedNames.HasStages(entity, domain))
                continue;
            foreach (var stage in entity.Stages) {
                if (!ReservedNames.TryReservedAsStageName(stage.Name, out var row))
                    continue;
                context.ReportError(
                    stage,
                    $"Stage '{stage.Name}' on entity '{entity.Name}' becomes a member of the generated " +
                    $"stage enum '{StageEnumName.Default(entity.Name)}', where it collides with {row.Reason}; rename it.",
                    DomainModelDiagnosticCodes.ReservedMemberName);
            }
        }

        // Relationship names must not collide with type names (DSL/export ambiguity).
        var typeNames = domain.Types.Cast<DomainMember>()
            .GroupBy(static t => t.Name, StringComparer.Ordinal)
            .Select(static g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var nav in domain.Types.OfType<Entity>().SelectMany(e => e.Navigations)) {
            if (typeNames.Contains(nav.Name)) {
                context.ReportError(
                    nav,
                    $"Relationship name '{nav.Name}' collides with a type of the same name.",
                    DomainModelDiagnosticCodes.StructuralDuplicate);
            }
            // P7-4: `any`/`all`/`none`/`count` are consumed as quantifier keywords in
            // expression reads — a nav by that name would be silently unreadable.
            if (IsReservedExpressionWord(nav.Name)) {
                context.ReportError(
                    nav,
                    $"Relationship name '{nav.Name}' is reserved (used by expression quantifiers) " +
                    "and cannot be read in policies, subscriptions, or invoke bindings. " +
                    "Rename the relationship.",
                    DomainModelDiagnosticCodes.StructuralDuplicate);
            }
        }

        // S11: a collection nav whose generated member name (PascalCase) equals its
        // target type name shadows that type once the create-in factory exists.
        ReportNavigationNameShadowing(context, domain);

        // N4: names lowering emits at module scope must not be user types.
        // The printed C# imports Poly.Runtime (DomainResult) and System; a user type of one of
        // those names shadows the import.
        ReportReservedGeneratedNames(context, domain);

        // S-01: one generated C# namespace per entity — cross-list names, one identifier,
        // reservations. Runs at the domain node because the stage rows depend on the
        // domain-wide implicit-stage test.
        foreach (var entity in domain.Types.OfType<Entity>())
            ReportMemberScopes(context, entity, domain);

        // S-11 (Q10): `via` names the inverse navigation; a declaration that lowering
        // cannot honour is an analysis error.
        ReportInverseDeclarations(context, domain);

        // S-12 (#585): an owned target has exactly one owner navigation.
        ReportOwnedTargetOwners(context, domain);

        // L-15a: a required to-one to itself, or a cycle of them, admits no first instance.
        ReportRequiredToOneCycles(context, domain);

        ReportStoredValueTypeProperties(context, domain);

        // F3: a self-containing value type used as an action payload cannot lower its recursive guards.
        ReportSelfContainingValuePayloads(context, domain);

        ReportKeyDesignations(context, domain);

        ReportActorMetadata(context, domain);
        ReportActorExpressionRules(context, domain);
        ReportQualifiedActorPolicies(context, domain);
    }

    /// <summary>
    /// #1504 slice 5: a qualified policy reference <c>Employee.Warehouse</c> must target an actor
    /// entity's entity-level inline policy; unknown entities, non-actor targets and stage/action
    /// scoped policies fail closed with a positioned diagnostic.
    /// </summary>
    private static void ReportQualifiedActorPolicies(AnalysisContext context, Domain domain) {
        var entities = domain.Types.OfType<Entity>()
            .GroupBy(entity => entity.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var visited = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        foreach (var entity in entities.Values) {
            foreach (var policy in entity.Policies
                .Concat(entity.Stages.SelectMany(stage => stage.Policies))
                .Concat(entity.Actions.SelectMany(action => action.Policies))
                .Concat(entity.Stages.SelectMany(stage => stage.Actions).SelectMany(action => action.Policies))) {
                foreach (var reference in QualifiedReferences(policy.Expression)) {
                    if (!visited.Add(reference))
                        continue;
                    if (!entities.TryGetValue(reference.EntityName, out var target)) {
                        context.ReportError(reference,
                            $"Qualified policy '{reference.EntityName}.{reference.PolicyName}' names entity '{reference.EntityName}', which is not declared in domain '{domain.Name}'.",
                            DomainModelDiagnosticCodes.SemanticReferenceResolution);
                        continue;
                    }
                    if (target.Actor is null) {
                        context.ReportError(reference,
                            $"Qualified policy '{reference.EntityName}.{reference.PolicyName}' must target an actor entity; '{target.Name}' is not an actor.",
                            DomainModelDiagnosticCodes.SemanticReferenceResolution);
                        continue;
                    }
                    if (!target.Policies.Any(candidate => !candidate.IsInlineGuard
                            && string.Equals(candidate.Name, reference.PolicyName, StringComparison.Ordinal))) {
                        var scoped = target.Stages.SelectMany(stage => stage.Policies)
                            .Concat(target.Actions.SelectMany(action => action.Policies))
                            .Concat(target.Stages.SelectMany(stage => stage.Actions).SelectMany(action => action.Policies))
                            .Any(candidate => string.Equals(candidate.Name, reference.PolicyName, StringComparison.Ordinal));
                        context.ReportError(reference, scoped
                            ? $"Qualified policy '{reference.EntityName}.{reference.PolicyName}' must name an entity-level inline policy on actor '{target.Name}'; '{reference.PolicyName}' is stage- or action-scoped."
                            : $"Actor '{target.Name}' declares no entity-level inline policy '{reference.PolicyName}'.",
                            DomainModelDiagnosticCodes.SemanticReferenceResolution);
                    }
                }
            }
        }
    }

    private static IEnumerable<QualifiedPolicyReference> QualifiedReferences(DomainExpression expression) {
        if (expression is QualifiedPolicyReference reference) {
            yield return reference;
            yield break;
        }
        foreach (var child in expression.Children.OfType<DomainExpression>())
            foreach (var nested in QualifiedReferences(child))
                yield return nested;
    }

    /// <summary>
    /// #1504: the reserved <c>actor</c> root cannot name a property, navigation or action parameter,
    /// and v1 allows it only in policies, action/stage require guards and action effects (never in
    /// create initializers, stage entry/exit effects, subscription handlers or function bodies; Slice 7).
    /// </summary>
    private static void ReportActorExpressionRules(AnalysisContext context, Domain domain) {
        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var property in entity.Properties)
                if (string.Equals(property.Name, "actor", StringComparison.Ordinal))
                    context.ReportError(property,
                        $"Property '{property.Name}' on entity '{entity.Name}' is reserved: 'actor' is the actor expression root.",
                        DomainModelDiagnosticCodes.ReservedMemberName);
            foreach (var navigation in entity.Navigations)
                if (string.Equals(navigation.Name, "actor", StringComparison.Ordinal))
                    context.ReportError(navigation,
                        $"Relationship '{navigation.Name}' on entity '{entity.Name}' is reserved: 'actor' is the actor expression root.",
                        DomainModelDiagnosticCodes.ReservedMemberName);
            foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(static stage => stage.Actions))) {
                foreach (var parameter in action.Parameters)
                    if (string.Equals(parameter.Name, "actor", StringComparison.Ordinal))
                        context.ReportError(parameter,
                            $"Parameter '{parameter.Name}' of action '{action.Name}' is reserved: 'actor' is the actor expression root.",
                            DomainModelDiagnosticCodes.ReservedMemberName);
                foreach (var effect in action.Effects)
                    ReportActorInForbiddenContext(context, effect, forbiddenAll: false);
            }
            foreach (var stage in entity.Stages) {
                foreach (var effect in stage.OnEntryEffects.Concat(stage.OnExitEffects))
                    ReportActorInForbiddenContext(context, effect, forbiddenAll: true);
                foreach (var subscription in stage.Subscriptions)
                    foreach (var effect in subscription.Effects)
                        ReportActorInForbiddenContext(context, effect, forbiddenAll: true);
            }
            foreach (var subscription in entity.Subscriptions)
                foreach (var effect in subscription.Effects)
                    ReportActorInForbiddenContext(context, effect, forbiddenAll: true);
            foreach (var property in entity.Properties)
                foreach (var constraint in property.Constraints.OfType<DefaultValueConstraint>())
                    ReportActorUsage(context, constraint.Expression, "a property default");
            foreach (var stage in entity.Stages)
                foreach (var action in stage.Actions)
                    foreach (var effect in action.Effects)
                        ReportActorBinders(context, effect);
            foreach (var action in entity.Actions)
                foreach (var effect in action.Effects)
                    ReportActorBinders(context, effect);
            foreach (var stage in entity.Stages) {
                foreach (var effect in stage.OnEntryEffects.Concat(stage.OnExitEffects))
                    ReportActorBinders(context, effect);
                foreach (var subscription in stage.Subscriptions) {
                    if (string.Equals(subscription.PeerBinding, "actor", StringComparison.Ordinal))
                        context.ReportError(subscription,
                            "Subscription binder 'actor' is reserved: 'actor' is the actor expression root.",
                            DomainModelDiagnosticCodes.ReservedMemberName);
                    foreach (var effect in subscription.Effects)
                        ReportActorBinders(context, effect);
                }
            }
            foreach (var subscription in entity.Subscriptions) {
                if (string.Equals(subscription.PeerBinding, "actor", StringComparison.Ordinal))
                    context.ReportError(subscription,
                        "Subscription binder 'actor' is reserved: 'actor' is the actor expression root.",
                        DomainModelDiagnosticCodes.ReservedMemberName);
                foreach (var effect in subscription.Effects)
                    ReportActorBinders(context, effect);
            }
        }
        foreach (var function in domain.Functions) {
            foreach (var parameter in function.Parameters)
                if (string.Equals(parameter.Name, "actor", StringComparison.Ordinal))
                    context.ReportError(parameter,
                        "Function parameter 'actor' is reserved: 'actor' is the actor expression root.",
                        DomainModelDiagnosticCodes.ReservedMemberName);
            ReportActorUsage(context, function.Body, "a function body");
        }
        foreach (var view in domain.Views) {
            if (view.Parameters.Any(static parameter => string.Equals(parameter.Name, "actor", StringComparison.Ordinal)))
                context.ReportError(domain,
                    $"View '{view.Name}' parameter 'actor' is reserved: 'actor' is the actor expression root.",
                    DomainModelDiagnosticCodes.ReservedMemberName);
        }
        foreach (var enumType in domain.Types.OfType<EnumType>())
            if (enumType.MemberNames.Contains("actor", StringComparer.Ordinal))
                context.ReportError(enumType,
                    $"Enum member 'actor' on '{enumType.Name}' is reserved: 'actor' is the actor expression root.",
                    DomainModelDiagnosticCodes.ReservedMemberName);
    }

    private static void ReportActorBinders(AnalysisContext context, Effect effect) {
        switch (effect) {
            case ForEachEffect forEach:
                if (string.Equals(forEach.BinderName, "actor", StringComparison.Ordinal))
                    context.ReportError(forEach,
                        "Loop binder 'actor' is reserved: 'actor' is the actor expression root.",
                        DomainModelDiagnosticCodes.ReservedMemberName);
                foreach (var sub in forEach.Body)
                    ReportActorBinders(context, sub);
                break;
            case ForEachInvokeEffect forEachInvoke:
                if (string.Equals(forEachInvoke.BinderName, "actor", StringComparison.Ordinal))
                    context.ReportError(forEachInvoke,
                        "Loop binder 'actor' is reserved: 'actor' is the actor expression root.",
                        DomainModelDiagnosticCodes.ReservedMemberName);
                break;
            case CompositeEffect composite:
                foreach (var sub in composite.Effects)
                    ReportActorBinders(context, sub);
                break;
            case ConditionalEffect conditional:
                foreach (var sub in conditional.ThenEffects)
                    ReportActorBinders(context, sub);
                if (conditional.ElseEffects is not null)
                    foreach (var sub in conditional.ElseEffects)
                        ReportActorBinders(context, sub);
                break;
        }
    }

    private static void ReportActorInForbiddenContext(AnalysisContext context, Effect effect, bool forbiddenAll) {
        switch (effect) {
            case AssignEffect assign:
                if (forbiddenAll) {
                    ReportActorUsage(context, assign.Target, "a stage entry/exit or subscription effect");
                    ReportActorUsage(context, assign.Value, "a stage entry/exit or subscription effect");
                }
                break;
            case CreateEntityInstance create:
                foreach (var init in create.Initializers)
                    ReportActorUsage(context, init.Expression, "a create initializer (deferred to Slice 7)");
                break;
            case CreateEntityInRelationshipEffect createIn:
                foreach (var init in createIn.Initializers)
                    ReportActorUsage(context, init.Expression, "a create initializer (deferred to Slice 7)");
                break;
            case CompositeEffect composite:
                foreach (var sub in composite.Effects)
                    ReportActorInForbiddenContext(context, sub, forbiddenAll);
                break;
            case ConditionalEffect conditional:
                foreach (var sub in conditional.ThenEffects)
                    ReportActorInForbiddenContext(context, sub, forbiddenAll);
                if (conditional.ElseEffects is not null)
                    foreach (var sub in conditional.ElseEffects)
                        ReportActorInForbiddenContext(context, sub, forbiddenAll);
                break;
            case ForEachEffect forEach:
                foreach (var sub in forEach.Body)
                    ReportActorInForbiddenContext(context, sub, forbiddenAll);
                break;
            case InvokeActionEffect:
            case ForEachInvokeEffect:
                break;
        }
    }

    private static void ReportActorUsage(AnalysisContext context, DomainExpression expression, string contextName) {
        if (expression is ActorReference or ActorHasRole
            || (expression is MemberAccess member && ContainsActorRoot(member)))
            context.ReportError(expression,
                $"'actor' is not available in {contextName} in actor v1; use it in a policy, action/stage require guard or action effect.",
                DomainModelDiagnosticCodes.SemanticReferenceResolution);
        foreach (var child in expression.Children.OfType<DomainExpression>())
            ReportActorUsage(context, child, contextName);
    }

    private static bool ContainsActorRoot(DomainExpression expression) => expression switch {
        ActorReference => true,
        MemberAccess member => ContainsActorRoot(member.Target),
        _ => false,
    };

    /// <summary>
    /// #1504: actor metadata is validated over the entity's own properties. The principal key must
    /// be the one own required, non-prefixed Text property and cannot be assigned by any effect;
    /// each claim must be a distinct own property that is not the key and not prefixed.
    /// </summary>
    private static void ReportActorMetadata(AnalysisContext context, Domain domain) {
        foreach (var entity in domain.Types.OfType<Entity>()) {
            if (entity.Actor is not { } actor)
                continue;

            var keyName = actor.PrincipalKeyProperty;
            if (string.IsNullOrWhiteSpace(keyName)) {
                ReportInvalidActor(context, entity,
                    $"Actor '{entity.Name}' must declare exactly one key property; mark a required Text property with 'key'.");
            }
            else {
                if (entity.KeyProperties.Count > 0
                    && !(entity.KeyProperties.Count == 1
                        && string.Equals(entity.KeyProperties[0], keyName, StringComparison.Ordinal))) {
                    ReportInvalidActor(context, entity,
                        $"Actor '{entity.Name}' key designation conflicts with its actor key '{keyName}'.");
                }
                var key = entity.Properties.FirstOrDefault(p =>
                    string.Equals(p.Name, keyName, StringComparison.Ordinal));
                if (key is null) {
                    ReportInvalidActor(context, entity,
                        $"Actor '{entity.Name}' key '{keyName}' is not an own property of the entity.");
                }
                else {
                    if (!EntityStructureAnalyzer.IsRequired(key))
                        ReportInvalidActor(context, key,
                            $"Actor '{entity.Name}' key property '{keyName}' is optional; the principal key must be required.");
                    if (key.Constraints.Any(static c => c is PrefixedConstraint))
                        ReportInvalidActor(context, key,
                            $"Actor '{entity.Name}' key property '{keyName}' is 'prefixed(...)'; the principal key comes from the principal and cannot be minted.");
                    if (key.Constraints.Any(static c => c is DefaultValueConstraint))
                        ReportInvalidActor(context, key,
                            $"Actor '{entity.Name}' key property '{keyName}' has a default; the principal key comes from the principal.");
                    if (!IsTextProperty(domain, key))
                        ReportInvalidActor(context, key,
                            $"Actor '{entity.Name}' key property '{keyName}' must be Text.");
                    if (EntityStructureAnalyzer.ComputeAssignOnlyPropertyNames(entity).Contains(keyName))
                        ReportInvalidActor(context, key,
                            $"Actor '{entity.Name}' key property '{keyName}' is assigned by an effect; the principal key is immutable.");
                }
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var claimName in actor.ClaimProperties) {
                if (string.IsNullOrWhiteSpace(claimName)) {
                    ReportInvalidActor(context, entity, $"Actor '{entity.Name}' claim names a blank property.");
                    continue;
                }
                if (!seen.Add(claimName)) {
                    ReportInvalidActor(context, entity,
                        $"Actor '{entity.Name}' claim '{claimName}' is listed more than once.");
                    continue;
                }
                if (string.Equals(claimName, keyName, StringComparison.Ordinal)) {
                    ReportInvalidActor(context, entity,
                        $"Actor '{entity.Name}' claim '{claimName}' cannot also be the principal key.");
                    continue;
                }
                var claim = entity.Properties.FirstOrDefault(p =>
                    string.Equals(p.Name, claimName, StringComparison.Ordinal));
                if (claim is null) {
                    ReportInvalidActor(context, entity,
                        $"Actor '{entity.Name}' claim '{claimName}' is not an own property of the entity.");
                    continue;
                }
                if (claim.Constraints.Any(static c => c is PrefixedConstraint))
                    ReportInvalidActor(context, claim,
                        $"Actor '{entity.Name}' claim property '{claimName}' is 'prefixed(...)'; a claim mirrors host claims and cannot be minted.");
            }
        }
    }

    private static void ReportInvalidActor(AnalysisContext context, Node node, string message) =>
        context.ReportError(node, message, DomainModelDiagnosticCodes.InvalidActorMetadata);

    private static bool IsTextProperty(Domain domain, Property property) {
        var typeName = property.Type.TypeName;
        if (property.Type.NamedType is { } namedName
            && domain.Types.OfType<NamedConstrainedType>().FirstOrDefault(n =>
                string.Equals(n.Name, namedName, StringComparison.Ordinal)) is { } named) {
            typeName = DomainTypeReferenceResolver.EffectiveNamedType(domain, named).BaseTypeName;
        }
        if (string.Equals(typeName, "Text", StringComparison.Ordinal))
            return true;
        return domain.Types.Any(t =>
            string.Equals(t.Name, typeName, StringComparison.Ordinal)
            && t is PrimitiveType { Semantics: PrimitiveSemantics.Text });
    }

    /// <summary>
    /// #405: an entity's <see cref="Entity.KeyProperties"/> is a designation over its own members, so
    /// names are scoped to that entity (two entities may each key on <c>Code</c>). A malformed
    /// designation fails closed: a repeated member is <see cref="DomainModelDiagnosticCodes.StructuralDuplicate"/>,
    /// a navigation-key cycle is <see cref="DomainModelDiagnosticCodes.StructuralCycle"/>, and any other
    /// violation of the admission rules is <see cref="DomainModelDiagnosticCodes.InvalidKeyDesignation"/>.
    /// </summary>
    private static void ReportKeyDesignations(AnalysisContext context, Domain domain) {
        var entities = domain.Types.OfType<Entity>()
            .GroupBy(static e => e.Name, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.Ordinal);

        foreach (var entity in domain.Types.OfType<Entity>()) {
            if (entity.Actor is not null || KeyOf(entity).Count == 0)
                continue;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            // Reused to mean "assigned by any effect", not only constructor ordering.
            var assigned = EntityStructureAnalyzer.ComputeAssignOnlyPropertyNames(entity);
            foreach (var member in KeyOf(entity)) {
                if (string.IsNullOrWhiteSpace(member)) {
                    ReportInvalidKey(context, entity, $"Entity '{entity.Name}' key names a blank member.");
                    continue;
                }
                if (!seen.Add(member)) {
                    context.ReportError(
                        entity,
                        $"Duplicate member name '{member}' in key of entity '{entity.Name}'.",
                        DomainModelDiagnosticCodes.StructuralDuplicate);
                    continue;
                }

                Property? property = null;
                if (DirectRelationshipFacts.TryGetProperty(domain, entity, member, context, out var foundProperty))
                    property = foundProperty;
                if (property is not null) {
                    if (!EntityStructureAnalyzer.IsRequired(property))
                        ReportInvalidKey(context, entity,
                            $"Entity '{entity.Name}' key member '{member}' is optional; a key member must be required.");
                    else if (assigned.Contains(member))
                        ReportInvalidKey(context, entity,
                            $"Entity '{entity.Name}' key member '{member}' is assigned by an effect; a key member must be immutable.");
                    continue;
                }

                var nav = entity.Navigations.FirstOrDefault(n =>
                    !DirectRelationshipFacts.IsCrossDomain(domain, n)
                    && string.Equals(n.Name, member, StringComparison.Ordinal));
                if (nav is null) {
                    ReportInvalidKey(context, entity,
                        $"Entity '{entity.Name}' key names '{member}', which is not a property or navigation of the entity.");
                    continue;
                }
                if (nav.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany) {
                    ReportInvalidKey(context, entity,
                        $"Entity '{entity.Name}' key member '{member}' is a collection navigation; a key navigation must be singular.");
                    continue;
                }
                // #677 ruling D: a key over a navigation is accepted and unenforced (its foreign-key
                // shape is not decided), so it is refused until it is.
                ReportInvalidKey(context, entity,
                    $"Entity '{entity.Name}' key member '{member}' is a navigation; a key over a navigation is not supported yet. "
                    + "Key the entity on its own properties.");
            }

            if (ReachesViaKeyNavigation(context, domain, entity, entity, entities, new HashSet<string>(StringComparer.Ordinal))) {
                context.ReportError(
                    entity,
                    $"Entity '{entity.Name}' key resolves through singular navigations back to itself; a key cannot be cyclic.",
                    DomainModelDiagnosticCodes.StructuralCycle);
            }
        }
    }

    /// <summary>
    /// L-15a: <c>DMREL006</c>. A required to-one (<see cref="Relationship.IsRequiredToOne"/>) must
    /// be bound when its entity is created, so a required to-one to the entity itself, or a cycle of
    /// required to-ones across entities, means no instance could ever be created first. One report
    /// per self-navigation, and one per cycle the walk closes (entities in declaration order), on the
    /// navigation that closes it. <c>owned</c> and <c>optional</c> navigations are not edges.
    /// </summary>
    private static void ReportRequiredToOneCycles(AnalysisContext context, Domain domain) {
        var entities = domain.Types.OfType<Entity>()
            .GroupBy(static e => e.Name, StringComparer.Ordinal)
            .Where(static g => g.Count() == 1)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.Ordinal);

        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var nav in entity.Navigations) {
                if (DirectRelationshipFacts.IsCrossDomain(domain, nav))
                    continue;
                if (nav.IsRequiredToOne() && string.Equals(nav.Target.TypeName, entity.Name, StringComparison.Ordinal))
                    context.ReportError(
                        nav,
                        $"Navigation '{entity.Name}.{nav.Name}' is a required to-one to its own entity: no " +
                        $"'{entity.Name}' could ever be created first. Declare it optional: " +
                        $"'{nav.Name}: {entity.Name} optional'.",
                        DomainModelDiagnosticCodes.RequiredToOneCycle);
            }
        }

        var state = new Dictionary<string, bool>(StringComparer.Ordinal); // false: on the path; true: done
        var path = new List<string>();
        void Walk(Entity entity) {
            state[entity.Name] = false;
            path.Add(entity.Name);
            foreach (var nav in entity.Navigations) {
                if (DirectRelationshipFacts.IsCrossDomain(domain, nav))
                    continue;
                if (!nav.IsRequiredToOne()
                    || string.Equals(nav.Target.TypeName, entity.Name, StringComparison.Ordinal)
                    || !entities.TryGetValue(nav.Target.TypeName, out var target))
                    continue;
                if (!state.TryGetValue(target.Name, out var done)) {
                    Walk(target);
                    continue;
                }
                if (done)
                    continue;
                var cycle = path.Skip(path.IndexOf(target.Name)).Append(target.Name);
                context.ReportError(
                    nav,
                    $"Required to-one navigations form a cycle ({string.Join(" -> ", cycle)}): no instance " +
                    $"of any of them could ever be created first. Mark one side optional, e.g. " +
                    $"'{nav.Name}: {target.Name} optional'.",
                    DomainModelDiagnosticCodes.RequiredToOneCycle);
            }
            path.RemoveAt(path.Count - 1);
            state[entity.Name] = true;
        }
        foreach (var entity in domain.Types.OfType<Entity>())
            if (entities.TryGetValue(entity.Name, out var unique) && ReferenceEquals(unique, entity)
                && !state.ContainsKey(entity.Name))
                Walk(entity);
    }

    /// <summary>Null-tolerant read of the key designation, matching <see cref="EntityStructureMetadata.Id"/>.</summary>
    private static IReadOnlyList<string> KeyOf(Entity entity) => entity.KeyProperties ?? [];

    private static void ReportInvalidKey(AnalysisContext context, Entity entity, string message) =>
        context.ReportError(entity, message, DomainModelDiagnosticCodes.InvalidKeyDesignation);

    /// <summary>True when following key-member singular navigations from <paramref name="from"/> reaches <paramref name="goal"/>.</summary>
    private static bool ReachesViaKeyNavigation(
        AnalysisContext context, Domain domain, Entity goal, Entity from,
        IReadOnlyDictionary<string, Entity> entities, HashSet<string> visited) {
        foreach (var member in KeyOf(from)) {
            if (DirectRelationshipFacts.TryGetProperty(domain, from, member, context, out _))
                continue;
            var nav = from.Navigations.FirstOrDefault(n => string.Equals(n.Name, member, StringComparison.Ordinal));
            if (nav is null || nav.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany)
                continue;
            if (!entities.TryGetValue(nav.Target.TypeName, out var target))
                continue;
            if (ReferenceEquals(target, goal))
                return true;
            if (visited.Add(target.Name) && ReachesViaKeyNavigation(context, domain, goal, target, entities, visited))
                return true;
        }
        return false;
    }

    /// <summary>
    /// S-11 (Q10): <c>via</c> names the navigation on the other side that points back.
    /// F-15 records it verbatim; this is its first reader. A declaration lowering cannot
    /// honour fails closed here rather than producing a wrong module:
    /// <list type="bullet">
    /// <item><c>DMREL003</c> — the named member is not a navigation of the target entity
    /// (a property of that name does not pair).</item>
    /// <item><c>DMREL004</c> — the two sides contradict: the named navigation points
    /// elsewhere, declares a different inverse, is the navigation itself, both ends are
    /// owned, or two navigations on one entity claim the same undeclared inverse.</item>
    /// </list>
    /// One-sided <c>via</c> is legal: the sides are independent (Q10), so a navigation
    /// that names nothing back is clean.
    /// </summary>
    private static void ReportInverseDeclarations(AnalysisContext context, Domain domain) {
        // A duplicated or absent target type already failed admission (DMSTR001); skip
        // the pair rather than cascade.
        var entities = domain.Types.OfType<Entity>()
            .GroupBy(static e => e.Name, StringComparer.Ordinal)
            .Where(static g => g.Count() == 1)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.Ordinal);

        // At most one DMREL004 per unordered pair: both ends of a both-owned pairing
        // would otherwise report, once from each side.
        var reportedPairs = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var nav in entity.Navigations) {
                if (DirectRelationshipFacts.IsCrossDomain(domain, nav))
                    continue;
                ReportDeclaredInverse(context, entities, entity, nav, reportedPairs);
            }
            ReportDuplicateViaClaims(context, domain, entities, entity);
        }

        // D4 (Q10): an undeclared pairing with more than one candidate is ambiguous —
        // lowering has one peer per side, so the module it would produce is a guess.
        ReportAmbiguousUndeclaredPairs(context, domain, entities);
    }

    /// <summary>
    /// An unordered entity pair (self-pairs included) is ambiguous per cardinality class:
    /// when one side has two or more navigations of the same class to the other, a
    /// navigation back that pairs with that class exists, and no side declares <c>via</c>
    /// for that class. A declared pairing suppresses only the class it belongs to. Two
    /// owned candidates are S-12's <c>DMSTR010</c> shape, so they are not reported here;
    /// one owned candidate is. Mixed cardinality is not an ambiguity (a singular and a
    /// collection are different candidates).
    /// </summary>
    private static void ReportAmbiguousUndeclaredPairs(
        AnalysisContext context,
        Domain domain,
        IReadOnlyDictionary<string, Entity> entities) {
        var reported = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entity in domain.Types.OfType<Entity>()) {
            var byTarget = new Dictionary<string, List<Relationship>>(StringComparer.Ordinal);
            var targetOrder = new List<string>();
            foreach (var nav in entity.Navigations) {
                if (DirectRelationshipFacts.IsCrossDomain(domain, nav))
                    continue;
                if (!byTarget.TryGetValue(nav.Target.TypeName, out var navs)) {
                    navs = [];
                    byTarget[nav.Target.TypeName] = navs;
                    targetOrder.Add(nav.Target.TypeName);
                }
                navs.Add(nav);
            }

            foreach (var targetName in targetOrder) {
                if (!entities.TryGetValue(targetName, out var target))
                    continue;

                var classes = SharedCardinalityClasses(byTarget[targetName]);
                foreach (var candidates in classes) {
                    // One report per unordered pair, on the navigation that points back.
                    var pairKey = PairKey(entity.Name, target.Name);
                    if (reported.Contains(pairKey))
                        break;

                    var reverse = ReverseNavigations(entity, target, candidates);
                    if (reverse.Count == 0)
                        continue;

                    // A declared side speaks for its own class: the navigations of this
                    // class that declare an inverse, or a navigation back that declares
                    // into this class. Another class's `via` says nothing about this one.
                    if (candidates.Any(static n => n.Inverse is { Length: > 0 }))
                        continue;
                    if (reverse.Any(n => DeclaresInto(n, candidates)))
                        continue;

                    // S-12's DMSTR010 owns the two-owner shape.
                    if (candidates.Count(static n => n.SourceOwnsTarget) >= 2)
                        continue;

                    reported.Add(pairKey);
                    context.ReportError(
                        reverse[0],
                        $"Navigations {Names(candidates)} on entity '{entity.Name}' all target entity " +
                        $"'{target.Name}', and '{target.Name}.{reverse[0].Name}' points back, but no side " +
                        "declares 'via': the inverse pairing is ambiguous. Declare 'via <name>' on the " +
                        "navigations that pair.",
                        DomainModelDiagnosticCodes.InverseAmbiguous);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Cardinality classes (singular versus collection) with two or more navigations, in
    /// declaration order. Class is the lowering's own classing
    /// (<c>CreateInWiring.FilledNavigation</c>, <c>FindInverseCollectionInfo</c>).
    /// </summary>
    private static List<List<Relationship>> SharedCardinalityClasses(IReadOnlyList<Relationship> navs) {
        var classes = new List<(bool IsCollection, List<Relationship> Navs)>();
        foreach (var nav in navs) {
            var isCollection = nav.Cardinality is RelationshipCardinality.OneToMany
                or RelationshipCardinality.ManyToMany;
            var index = classes.FindIndex(c => c.IsCollection == isCollection);
            if (index < 0) {
                classes.Add((isCollection, [nav]));
                continue;
            }
            classes[index].Navs.Add(nav);
        }

        var shared = new List<List<Relationship>>();
        foreach (var (_, group) in classes) {
            if (group.Count >= 2)
                shared.Add(group);
        }
        return shared;
    }

    /// <summary>True when <paramref name="nav"/> declares its inverse into <paramref name="candidates"/>.</summary>
    private static bool DeclaresInto(Relationship nav, IReadOnlyCollection<Relationship> candidates) =>
        nav.Inverse is { Length: > 0 } declared
        && candidates.Any(c => string.Equals(c.Name, declared, StringComparison.Ordinal));

    /// <summary>
    /// Navigations on <paramref name="target"/> that point back, are not candidates, and
    /// either declare no inverse or declare into this class. A navigation that declares
    /// its inverse into another class speaks for that class only.
    /// </summary>
    private static List<Relationship> ReverseNavigations(
        Entity source,
        Entity target,
        IReadOnlyCollection<Relationship> candidates) {
        var reverse = new List<Relationship>();
        foreach (var nav in target.Navigations) {
            if (candidates.Contains(nav))
                continue;
            if (!string.Equals(nav.Target.TypeName, source.Name, StringComparison.Ordinal))
                continue;
            if (nav.Inverse is { Length: > 0 } && !DeclaresInto(nav, candidates))
                continue;
            reverse.Add(nav);
        }
        return reverse;
    }

    private static string Names(IEnumerable<Relationship> navs) =>
        string.Join(", ", navs.Select(static n => $"'{n.Name}'"));

    /// <summary>
    /// Two navigations on one entity naming the same <c>via</c> name a target navigation
    /// that declares no inverse of its own: at most one may claim it. The second claim
    /// cannot be honoured — lowering has one peer per side — so it is
    /// <c>DMREL004</c> on the later-declared navigation. When the peer does declare an
    /// inverse, the reciprocal rules above decide (it names one of the two, and the
    /// other contradicts it).
    /// </summary>
    private static void ReportDuplicateViaClaims(
        AnalysisContext context,
        Domain domain,
        IReadOnlyDictionary<string, Entity> entities,
        Entity entity) {
        Dictionary<string, Relationship>? claimed = null;
        foreach (var nav in entity.Navigations) {
            if (DirectRelationshipFacts.IsCrossDomain(domain, nav))
                continue;
            if (nav.Inverse is not { Length: > 0 } inverseName)
                continue;
            if (!entities.TryGetValue(nav.Target.TypeName, out var target))
                continue;
            var peer = target.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, inverseName, StringComparison.Ordinal));
            if (peer is null || peer.Inverse is { Length: > 0 })
                continue;

            claimed ??= new Dictionary<string, Relationship>(StringComparer.Ordinal);
            var key = $"{target.Name}\u0000{inverseName}";
            if (claimed.TryAdd(key, nav))
                continue;
            ReportContradictory(
                context, nav,
                $"Navigations '{entity.Name}.{claimed[key].Name}' and '{entity.Name}.{nav.Name}' both " +
                $"declare 'via {inverseName}', and '{target.Name}.{inverseName}' declares no inverse; " +
                "two navigations cannot claim the same undeclared inverse.");
        }
    }

    private static void ReportDeclaredInverse(
        AnalysisContext context,
        IReadOnlyDictionary<string, Entity> entities,
        Entity source,
        Relationship nav,
        HashSet<string> reportedPairs) {
        if (nav.Inverse is not { Length: > 0 } inverseName)
            return;
        if (!entities.TryGetValue(nav.Target.TypeName, out var target))
            return;

        var peer = target.Navigations.FirstOrDefault(n =>
            string.Equals(n.Name, inverseName, StringComparison.Ordinal));
        if (peer is null) {
            context.ReportError(
                nav,
                $"Navigation '{nav.Name}' on entity '{source.Name}' declares 'via {inverseName}', " +
                $"but entity '{target.Name}' has no navigation named '{inverseName}'. " +
                "'via' must name the navigation on the target entity that points back.",
                DomainModelDiagnosticCodes.InverseUnknown);
            return;
        }

        var selfPair = string.Equals(target.Name, source.Name, StringComparison.Ordinal);
        if (selfPair && string.Equals(peer.Name, nav.Name, StringComparison.Ordinal)) {
            ReportContradictory(
                context, nav,
                $"Navigation '{nav.Name}' on entity '{source.Name}' declares 'via {inverseName}', " +
                "which is the navigation itself; a navigation cannot be its own inverse.");
            return;
        }

        if (!string.Equals(peer.Target.TypeName, source.Name, StringComparison.Ordinal)) {
            ReportContradictory(
                context, nav,
                $"Navigation '{nav.Name}' on entity '{source.Name}' declares 'via {inverseName}', " +
                $"but '{target.Name}.{inverseName}' targets entity '{peer.Target.TypeName}', " +
                $"not '{source.Name}'; the pair contradicts.");
            return;
        }

        if (peer.Inverse is { Length: > 0 } peerInverse
            && !string.Equals(peerInverse, nav.Name, StringComparison.Ordinal)) {
            ReportContradictory(
                context, nav,
                $"Navigation '{nav.Name}' on entity '{source.Name}' declares 'via {inverseName}', " +
                $"but '{target.Name}.{inverseName}' declares 'via {peerInverse}', " +
                $"not 'via {nav.Name}'; the two sides contradict.");
            return;
        }

        // S-12: an owned target has one owner, so the plain side of an owned/plain pairing
        // cannot be a collection (it would be owned by many).
        if (nav.SourceOwnsTarget != peer.SourceOwnsTarget) {
            var plain = nav.SourceOwnsTarget ? peer : nav;
            if (plain.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany
                && reportedPairs.Add(PairKey($"{source.Name}.{nav.Name}", $"{target.Name}.{peer.Name}")))
                ReportContradictory(
                    context, nav,
                    $"Navigations '{source.Name}.{nav.Name}' and '{target.Name}.{inverseName}' are paired by 'via', " +
                    "one is owned and the other is a collection; an owned entity has one owner, so its inverse must be singular.");
            return;
        }

        if (!nav.SourceOwnsTarget)
            return;

        // Both ends own the target: exactly one side may. One report per navigation
        // pair — two distinct owned pairings between the same two entities are two
        // contradictions — on the navigation checked first in declaration order, so the
        // reverse side does not report the same pairing again.
        var pairKey = PairKey($"{source.Name}.{nav.Name}", $"{target.Name}.{peer.Name}");
        if (!reportedPairs.Add(pairKey))
            return;
        ReportContradictory(
            context, nav,
            $"Navigations '{source.Name}.{nav.Name}' and '{target.Name}.{inverseName}' are paired " +
            "by 'via' and both are owned; exactly one side may own the target.");
    }

    /// <summary>
    /// S-12 (#585): two or more <c>owned</c> navigations to one entity type leave the
    /// single-owner rule unlowerable. One <see cref="DomainModelDiagnosticCodes.OwnedTargetMultipleOwners"/>
    /// per target, on the second owner navigation in declaration order, naming all of them.
    /// </summary>
    private static void ReportOwnedTargetOwners(AnalysisContext context, Domain domain) {
        foreach (var group in OwnershipAggregatePass.OwnedEdges(domain)
                     .GroupBy(static e => e.Nav.Target.TypeName, StringComparer.Ordinal)) {
            var owners = group.ToList();
            if (owners.Count < 2)
                continue;
            var names = string.Join(", ", owners.Select(static o => $"'{o.Source.Name}.{o.Nav.Name}'"));
            context.ReportError(
                owners[1].Nav,
                $"Entity '{group.Key}' is owned by more than one navigation ({names}); an owned entity has exactly one owner. " +
                "Keep one navigation 'owned' and make the others plain references.",
                DomainModelDiagnosticCodes.OwnedTargetMultipleOwners);
        }
    }

    private static void ReportContradictory(AnalysisContext context, Relationship nav, string message) =>
        context.ReportError(nav, message, DomainModelDiagnosticCodes.InverseContradictory);

    /// <summary>Order-independent key for an unordered pair of names.</summary>
    private static string PairKey(string left, string right) =>
        string.CompareOrdinal(left, right) <= 0
            ? $"{left}\u0000{right}"
            : $"{right}\u0000{left}";

    /// <summary>
    /// A domain <c>value</c> type is a contract payload / action parameter — it has no
    /// identity or storage representation. A property typed as one projects as an
    /// unmappable EF column (the generated context builds; the host throws on first
    /// use) and breaks the VM's create-in path. Reject it at analysis: the stored shape
    /// is a nested entity, or the value travels as an action parameter.
    /// </summary>
    private static void ReportStoredValueTypeProperties(AnalysisContext context, Domain domain) {
        var valueTypeNames = domain.Types.OfType<ValueType>()
            .Select(static t => t.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (valueTypeNames.Count == 0)
            return;

        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var prop in DirectRelationshipFacts.GetProperties(domain, entity, context)) {
                if (!valueTypeNames.Contains(prop.Type.TypeName))
                    continue;
                context.ReportError(
                    prop,
                    $"Entity '{entity.Name}' property '{prop.Name}' is typed as value type '{prop.Type.TypeName}'. " +
                    "A value type is a contract payload or action parameter and has no storage representation. " +
                    $"Declare a nested entity for stored state, or pass '{prop.Type.TypeName}' as an action parameter.",
                    DomainModelDiagnosticCodes.StoredValueTypeProperty);
            }
        }
    }

    /// <summary>
    /// F3: a value type used as an action payload (an action parameter, or a contract payload
    /// bound to one) whose containment reaches itself, directly or through other value types.
    /// Lower's payload guard walk (<c>ValuePayloadGuardWriter</c>) recurses member by member, so
    /// a cycle never terminates and Lower throws after a clean analyze. Fail closed here, on the
    /// parameter, naming the cycle and the fix.
    /// </summary>
    private static void ReportSelfContainingValuePayloads(AnalysisContext context, Domain domain) {
        var valueTypes = new Dictionary<string, ValueType>(StringComparer.Ordinal);
        foreach (var valueType in domain.Types.OfType<ValueType>())
            valueTypes.TryAdd(valueType.Name, valueType);
        foreach (var contract in domain.ImportedContracts)
            foreach (var valueType in contract.Types)
                valueTypes.TryAdd(valueType.Name, valueType);
        if (valueTypes.Count == 0)
            return;

        foreach (var entity in domain.Types.OfType<Entity>())
            DomainAnalysis.ForEachAction(entity, action => {
                foreach (var parameter in action.Parameters) {
                    if (!valueTypes.TryGetValue(parameter.Type.TypeName, out var payload))
                        continue;
                    if (FindContainmentCycle(payload, valueTypes) is not { } cycle)
                        continue;
                    context.ReportError(
                        parameter,
                        $"Action parameter '{parameter.Name}' of action '{action.Name}' has value type " +
                        $"'{payload.Name}', which contains itself ({FormatCycle(cycle)}). The payload's " +
                        "member constraints are checked recursively, so a self-containing value type cannot " +
                        "be lowered soundly. Break the cycle: remove the member that points back to a value " +
                        "type already in the cycle.",
                        DomainModelDiagnosticCodes.SelfContainingValuePayload);
                }
            });
    }

    /// <summary>
    /// The first containment cycle reachable from <paramref name="root"/>, as a name path that
    /// starts and ends at the repeated type (<c>Link -&gt; Link</c>, <c>A -&gt; B -&gt; A</c>), or
    /// <c>null</c> when the walk is acyclic.
    /// </summary>
    private static IReadOnlyList<string>? FindContainmentCycle(
        ValueType root, IReadOnlyDictionary<string, ValueType> valueTypes) {
        var path = new List<string>();
        var onPath = new HashSet<string>(StringComparer.Ordinal);

        IReadOnlyList<string>? Walk(ValueType type) {
            if (!onPath.Add(type.Name)) {
                var start = path.IndexOf(type.Name);
                return [.. path.GetRange(start, path.Count - start), type.Name];
            }
            path.Add(type.Name);
            foreach (var property in type.Properties) {
                if (valueTypes.TryGetValue(property.Type.TypeName, out var next) && Walk(next) is { } cycle)
                    return cycle;
            }
            path.RemoveAt(path.Count - 1);
            onPath.Remove(type.Name);
            return null;
        }

        return Walk(root);
    }

    private static string FormatCycle(IReadOnlyList<string> cycle) =>
        string.Join(" -> ", cycle.Select(static name => $"'{name}'"));

    /// <summary>
    /// S11: lowering names a nav's C# member <c>PascalCase(nav.Name)</c>; the create-in
    /// factory emits <c>{TargetType}.Create(...)</c> in an expression position inside the
    /// owning class, so when member and target type share a name the call can bind to the
    /// member and the host fails (CS1061, or a confusing other-overload CS7036).
    ///
    /// Two measured qualifiers keep this off working domains:
    /// <list type="bullet">
    /// <item>A <b>singular</b> nav is exempt: its property type is the target type itself
    /// (<c>Folio? Folio</c>), so C#'s "Color Color" rule resolves <c>Folio.Create</c> to
    /// the type. Maintained probes rely on this (<c>Reservation.folio</c>, <c>Contact.account</c>,
    /// <c>Customer.address</c>). A <b>collection</b> nav's property type is
    /// <c>IReadOnlyList&lt;T&gt;</c>, so the rule does not apply and the member wins.</item>
    /// <item>No factory, no break: without a create-in for the nav the class never
    /// references the target type by simple name in an expression position, and this
    /// shape is everywhere in maintained probes.</item>
    /// </list>
    /// </summary>
    private static void ReportNavigationNameShadowing(AnalysisContext context, Domain domain) {
        foreach (var entity in domain.Types.OfType<Entity>()) {
            foreach (var nav in entity.Navigations) {
                if (nav.Cardinality is not (RelationshipCardinality.OneToMany
                    or RelationshipCardinality.ManyToMany))
                    continue;
                var targetTypeName = nav.Target.TypeName;
                // The exact-name form is already the `StructuralDuplicate` rule above.
                if (string.Equals(nav.Name, targetTypeName, StringComparison.Ordinal))
                    continue;
                var generatedMemberName = DomainTypeMapping.ToPascalCase(nav.Name);
                if (!string.Equals(generatedMemberName, targetTypeName, StringComparison.Ordinal))
                    continue;
                if (!EffectHelpers.CreatesIn(entity, nav.Name))
                    continue;
                context.ReportError(
                    nav,
                    $"Navigation '{nav.Name}' on entity '{entity.Name}' generates member '{generatedMemberName}', " +
                    $"which shadows entity type '{targetTypeName}': the create-in factory's " +
                    $"'{targetTypeName}.Create(...)' binds to the member, so the generated host does not compile. " +
                    $"Rename the navigation, or qualify the generated factory (e.g. 'global::{targetTypeName}.Create').",
                    DomainModelDiagnosticCodes.NavigationShadowsEntityType);
            }
        }
    }

    /// <summary>
    /// N4 + S-01: names lowering emits at module scope must not be user types. The rows come
    /// from <see cref="ReservedNames"/> — <c>DomainResult</c> (the <c>Poly.Runtime</c> type the
    /// printed C# imports), <c>Poly</c> and <c>System</c> (the imported namespaces) — plus
    /// <c>{Entity}Stage</c> for
    /// every entity whose stage enum the emitter actually generates (not an implicit single
    /// stage). A user type of an imported name shadows the import.
    /// </summary>
    private static void ReportReservedGeneratedNames(AnalysisContext context, Domain domain) {
        foreach (var type in domain.Types) {
            foreach (var row in ReservedNames.AllFor(context.TypeSystem)) {
                if (row.Kind is not (ReservedKind.GeneratedType or ReservedKind.Namespace))
                    continue;
                if (!string.Equals(type.Name, row.Name, StringComparison.Ordinal))
                    continue;
                context.ReportError(
                    type,
                    $"Type '{type.Name}' {row.Reason}; rename it.",
                    DomainModelDiagnosticCodes.ReservedGeneratedName);
            }
        }

        foreach (var entity in domain.Types.OfType<Entity>()) {
            if (!ReservedNames.HasStages(entity, domain))
                continue;
            var stageEnumName = StageEnumName.Default(entity.Name);
            foreach (var type in domain.Types) {
                if (ReferenceEquals(type, entity))
                    continue;
                if (!string.Equals(type.Name, stageEnumName, StringComparison.Ordinal))
                    continue;
                context.ReportError(
                    type,
                    $"Type '{stageEnumName}' collides with the stage enum generated for entity '{entity.Name}'; rename it.",
                    DomainModelDiagnosticCodes.ReservedGeneratedName);
            }
        }
    }

    private static bool IsReservedExpressionWord(string name) =>
        string.Equals(name, "any", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "all", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "none", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "count", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// S-01 (#528 #519): the members of one entity share one generated C# type, so their
    /// generated identifiers are one namespace. Reports only what the legacy per-list rules do
    /// not: a name two lists both declare (<see cref="DomainModelDiagnosticCodes.StructuralDuplicate"/>,
    /// except action↔policy and policy↔policy, which <see cref="ReportPolicyNameClashes"/> owns),
    /// two names that derive one identifier (<see cref="DomainModelDiagnosticCodes.GeneratedIdentifierCollision"/>),
    /// and an identity the exporter already generates (<see cref="DomainModelDiagnosticCodes.ReservedMemberName"/>).
    /// One node reports once per pass, in that priority order.
    /// </summary>
    private static void ReportMemberScopes(AnalysisContext context, Entity entity, Domain domain) {
        var scope = NameScopes.ForEntity(entity, DirectRelationshipFacts.GetProperties(domain, entity, context));
        if (scope.Count == 0)
            return;

        // Reference identity: two distinct nodes may hold equal values.
        var reported = new List<DomainMember>();
        bool AlreadyReported(DomainMember node) => reported.Any(r => ReferenceEquals(r, node));

        foreach (var group in scope.GroupBy(static entry => entry.Name, StringComparer.Ordinal)) {
            if (group.Select(static entry => entry.Kind).Distinct().Count() < 2)
                continue;
            var hasAction = group.Any(static entry => entry.Kind == MemberKind.Action);
            var firstPolicy = group.FirstOrDefault(static entry => entry.Kind == MemberKind.Policy);
            var first = group.First();
            foreach (var entry in group.Skip(1)) {
                // Same-list duplicates are DMSTR001 from ReportDuplicateNames: one error per node.
                if (entry.Kind == first.Kind)
                    continue;
                // Action↔policy and policy↔policy are legacy-owned by ReportPolicyNameClashes,
                // which reports the policy node. Scope the carve-out to that entry so a
                // property↔action pair in the same group is still attributed.
                if (entry.Kind == MemberKind.Policy
                    && (hasAction || !ReferenceEquals(entry, firstPolicy)))
                    continue;
                if (AlreadyReported(entry.Node))
                    continue;
                reported.Add(entry.Node);
                context.ReportError(
                    entry.Node,
                    $"Name collision: {DescribeKind(entry.Kind)} and {DescribeKind(first.Kind)} are both " +
                    $"named '{entry.Name}' on entity '{entity.Name}'.",
                    DomainModelDiagnosticCodes.StructuralDuplicate);
            }
        }

        foreach (var group in scope.GroupBy(static entry => entry.MemberIdentity, StringComparer.Ordinal))
            ReportIdentityCollision(context, entity, group, "C# member",
                static entry => entry.MemberIdentity, reported, AlreadyReported);
        foreach (var group in scope
            .Where(static entry => entry.ParameterIdentity is not null)
            .GroupBy(static entry => entry.ParameterIdentity!, StringComparer.Ordinal))
            ReportIdentityCollision(context, entity, group, "constructor parameter",
                static entry => entry.ParameterIdentity!, reported, AlreadyReported);

        foreach (var entry in scope) {
            if (AlreadyReported(entry.Node))
                continue;
            if (!ReservedNames.TryReserved(entry.MemberIdentity, entity, domain, context.TypeSystem, out var row))
                continue;
            reported.Add(entry.Node);
            context.ReportError(
                entry.Node,
                ReservedNames.IsGeneratedMemberName(entry.MemberIdentity)
                    ? $"Member '{entry.MemberIdentity}' on entity '{entity.Name}': {row.Reason}; rename it."
                    : row.Kind switch {
                        ReservedKind.Language =>
                            $"Member '{entry.MemberIdentity}' on entity '{entity.Name}' would take the enclosing " +
                            "type's name (CS0542); rename it.",
                        ReservedKind.GeneratedReference =>
                            $"Member '{entry.MemberIdentity}' on entity '{entity.Name}' would shadow the generated " +
                            $"C# type '{row.Name}' that Emit calls from a generated member body; rename it.",
                        _ =>
                            $"Member '{entry.MemberIdentity}' on entity '{entity.Name}' collides with the C# member " +
                            $"'{row.Name}' that Emit generates; rename it.",
                    },
                DomainModelDiagnosticCodes.ReservedMemberName);
        }
    }

    /// <summary>DMSTR008: two distinct member names derive one generated identifier.</summary>
    private static void ReportIdentityCollision(
        AnalysisContext context, Entity entity, IEnumerable<ScopeEntry> group, string surface,
        Func<ScopeEntry, string> identityOf, List<DomainMember> reported,
        Func<DomainMember, bool> alreadyReported) {
        var entries = group.ToList();
        if (entries.Select(static entry => entry.Name).Distinct(StringComparer.Ordinal).Count() < 2)
            return;
        var first = entries[0];
        var identity = identityOf(first);
        foreach (var entry in entries.Skip(1)) {
            if (alreadyReported(entry.Node))
                continue;
            reported.Add(entry.Node);
            context.ReportError(
                entry.Node,
                $"Members '{first.Name}' and '{entry.Name}' on entity '{entity.Name}' generate the same " +
                $"{surface} '{identity}'; rename one.",
                DomainModelDiagnosticCodes.GeneratedIdentifierCollision);
        }
    }

    private static string DescribeKind(MemberKind kind) => kind switch {
        MemberKind.Property => "a property",
        MemberKind.Navigation => "a navigation",
        MemberKind.Action => "an action",
        _ => "a policy",
    };

    private static void AnalyzeEntity(AnalysisContext context, Entity entity) {
        ReportDuplicateNames(context, entity.Properties, "entity", entity.Name);
        ReportDuplicateNames(context, entity.Actions, "entity", entity.Name);
        ReportDuplicateNames(context, entity.Policies, "entity", entity.Name);
        ReportDuplicateNames(context, entity.Stages, "entity", entity.Name);
        ReportDuplicateNames(context, entity.Navigations, "entity", entity.Name);

        // Same-name actions across stages are supported (resolved by current stage) —
        // do not reject. Policy names are one flat method namespace on the entity.
        ReportPolicyNameClashes(context, entity);
    }

    /// <summary>
    /// Policy methods are unqualified on the entity type, next to the action methods.
    /// A policy named like an action is a collision; a second definition of the same
    /// name is a redefinition. A stage or action policy whose expression is the same
    /// instance as an earlier definition is a use (<c>require</c>), not a definition.
    /// A <c>not_</c> policy is that use negated. Any other policy defines the name.
    /// </summary>
    private static void ReportPolicyNameClashes(AnalysisContext context, Entity entity) {
        var actions = entity.Actions.Concat(entity.Stages.SelectMany(s => s.Actions)).ToList();
        var actionNames = new HashSet<string>(actions.Select(a => a.Name), StringComparer.Ordinal);
        var defined = new Dictionary<string, Policy>(StringComparer.Ordinal);
        void Define(Policy policy) {
            if (actionNames.Contains(policy.Name)) {
                context.ReportError(
                    policy,
                    $"Name collision: an action and a policy are both named '{policy.Name}' on entity '{entity.Name}'.",
                    DomainModelDiagnosticCodes.StructuralDuplicate);
            }
            if (!defined.TryAdd(policy.Name, policy)) {
                context.ReportError(
                    policy,
                    $"Policy '{policy.Name}' is already defined on entity '{entity.Name}'.",
                    DomainModelDiagnosticCodes.StructuralDuplicate);
            }
        }

        bool IsUse(Policy policy) =>
            policy.IsInlineGuard
            || PolicyNegation.IsMarker(policy.Name)
            || (defined.TryGetValue(policy.Name, out var existing)
                && ReferenceEquals(existing.Expression, policy.Expression));

        foreach (var policy in entity.Policies)
            Define(policy);
        foreach (var stage in entity.Stages)
            foreach (var policy in stage.Policies)
                if (!IsUse(policy))
                    Define(policy);
        foreach (var action in actions)
            foreach (var policy in action.Policies)
                if (!IsUse(policy))
                    Define(policy);
    }

    private static void AnalyzeStage(AnalysisContext context, Stage stage) {
        ReportDuplicateNames(context, stage.Actions, "stage", stage.Name);
        ReportDuplicateNames(context, stage.Policies, "stage", stage.Name);

        // OnEntry / OnExit effects are walked via Children.
        // Future structural rules can go here.
    }

    private static void AnalyzeAction(AnalysisContext context, Action action) {
        ReportDuplicateNames(context, action.Parameters, "action", action.Name);
        foreach (var parameter in action.Parameters) {
            if (!ReservedNames.TryReservedAsActionParameter(parameter.Name, action, null, context.TypeSystem, out var row))
                continue;
            context.ReportError(
                parameter,
                ReservedNames.IsGeneratedMemberName(parameter.Name)
                    ? $"Parameter '{parameter.Name}' of action '{action.Name}': {row.Reason}; rename it."
                    : $"Parameter '{parameter.Name}' of action '{action.Name}' would shadow the generated " +
                    $"C# type '{row.Name}' that Emit calls from a generated member body; rename it.",
                DomainModelDiagnosticCodes.ReservedMemberName);
        }
        ReportDuplicateNames(context, action.Result.Members, "action result", action.Name);
        ReportDuplicateNames(context, action.Policies, "action", action.Name);
    }

    /// <summary>
    /// S-02 (#520 #530): an enum's member list is one generated C# scope. A repeated member is
    /// <see cref="DomainModelDiagnosticCodes.StructuralDuplicate"/> on the enum node — members
    /// are strings (<c>EnumType.MemberNames</c>), so there is no member node and the message
    /// carries the name and both 1-based positions — and a name C# reserves on an enum is
    /// <see cref="DomainModelDiagnosticCodes.ReservedMemberName"/>.
    /// Duplicates first (H2): a repeated name belongs to its duplicate group, so the reserved
    /// check skips it and reports every other name once, at its first occurrence.
    /// </summary>
    private static void AnalyzeEnum(AnalysisContext context, EnumType enumType) {
        var scope = NameScopes.EnumScope(enumType);
        if (scope.Count == 0)
            return;

        var repeated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in scope.GroupBy(static entry => entry.Name, StringComparer.Ordinal)) {
            var entries = group.ToList();
            if (entries.Count < 2)
                continue;
            repeated.Add(entries[0].Name);
            var first = entries[0];
            foreach (var entry in entries.Skip(1)) {
                context.ReportError(
                    enumType,
                    $"Duplicate member name '{entry.Name}' in enum '{enumType.Name}' " +
                    $"(member {first.Index} and member {entry.Index}).",
                    DomainModelDiagnosticCodes.StructuralDuplicate);
            }
        }

        foreach (var entry in scope) {
            if (repeated.Contains(entry.Name))
                continue;
            if (!ReservedNames.TryReserved(entry.Name, enumType, out var row))
                continue;
            context.ReportError(
                enumType,
                $"Member '{entry.Name}' in enum '{enumType.Name}' collides with a name C# " +
                $"reserves on every enum ({row.Reason}); rename it.",
                DomainModelDiagnosticCodes.ReservedMemberName);
        }
    }

    private static void AnalyzeRelationship(AnalysisContext context, Relationship relationship) {
        ReportDuplicateNames(context, relationship.Properties, "relationship", relationship.Name);
        ValidateOwnershipCardinality(context, relationship);
    }

    private static void ValidateOwnershipCardinality(AnalysisContext context, Relationship relationship) {
        if (!relationship.SourceOwnsTarget) return;

        if (relationship.Cardinality is RelationshipCardinality.ManyToOne or RelationshipCardinality.ManyToMany) {
            context.ReportError(
                relationship,
                $"Ownership relationship '{relationship.Name}' must be one-to-one or one-to-many.",
                DomainModelDiagnosticCodes.StructuralOwnership);
        }
    }

    private static void ReportDuplicateNames<TNode>(AnalysisContext context, IEnumerable<TNode> nodes, string ownerType, string ownerName)
        where TNode : DomainMember {
        foreach (var group in nodes.GroupBy(static node => node.Name, StringComparer.Ordinal).Where(static group => group.Count() > 1)) {
            foreach (var duplicate in group.Skip(1)) {
                context.ReportError(
                    duplicate,
                    $"Duplicate member name '{duplicate.Name}' in {ownerType} '{ownerName}'.",
                    DomainModelDiagnosticCodes.StructuralDuplicate);
            }
        }
    }

    private static void ReportDuplicateNames(AnalysisContext context, IEnumerable<InvocationResult.Member> nodes, string ownerType, string ownerName) {
        foreach (var group in nodes.GroupBy(static node => node.Name, StringComparer.Ordinal).Where(static group => group.Count() > 1)) {
            foreach (var duplicate in group.Skip(1)) {
                context.ReportError(
                    duplicate,
                    $"Duplicate member name '{duplicate.Name}' in {ownerType} '{ownerName}'.",
                    DomainModelDiagnosticCodes.StructuralDuplicate);
            }
        }
    }
}