using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Interpretation;

using Syntactic = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using AccessModifier = Poly.Introspection.AccessModifier;
using Action = Poly.DomainModeling.Ontology.Action;

namespace Poly.DomainModeling.Lowering;

// Action-state rollback: per-entity state capture/restore and the targeted snapshots an action wrapper takes
// so a failed action leaves the aggregate exactly as it was, matching the simulator's transaction rollback.
public sealed partial class DomainModuleLowering {
    internal const string CaptureActionStateMethodName = "CaptureActionState";
    internal const string RestoreActionStateMethodName = "RestoreActionState";

    internal static string ActionStateTypeName(string entityName) => $"__{entityName}ActionState";

    private enum ActionStateSlotKind {
        Scalar,
        List,
        Set,
    }

    /// <summary>One typed slot in an entity's action-state snapshot. List slots hold a full element copy so
    /// restore can undo removals and reordering as well as trailing appends; set slots hold a copy of the set.</summary>
    private sealed record ActionStateSlot(
        string Name,
        Node Type,
        ActionStateSlotKind Kind,
        bool Optional,
        Node? ElementType,
        Node? SetType,
        Node SnapshotType);

    /// <summary>
    /// Emits the private per-entity state capture/restore pair and its typed snapshot class for entities that
    /// can be the target of an action rollback. A snapshot carries one typed property per auto-property and
    /// field in declaration order: scalars are copied directly (no boxing), lists capture their full member
    /// array and restore by clearing and refilling the same list instance, and sets copy their entries and
    /// recreate the set value. Cached read-only navigation views are derived and not captured. An unsupported
    /// mutable collection shape fails closed instead of emitting an unsound snapshot.
    /// </summary>
    private static TypeDefinitionNode AddActionStateMembers(
        Entity entity, List<PropertyDefinitionNode> props, List<FieldDefinitionNode> fields, List<MethodDefinitionNode> methods) {
        var slots = new List<ActionStateSlot>();
        foreach (var prop in props.Where(p =>
                     p.Setter is not null && p.Getter?.Body is null && !p.IsStatic))
            slots.Add(ClassifyActionStateSlot(entity, prop.Name, prop.MemberType));
        foreach (var field in fields.Where(static f => !f.IsStatic && !f.IsConst && !IsCachedNavigationView(f)))
            slots.Add(ClassifyActionStateSlot(entity, field.Name, field.MemberType));

        var snapshotTypeName = ActionStateTypeName(entity.Name);
        var snapshotTypeRef = new NamedTypeReference(snapshotTypeName);
        var snapshotProperties = new List<PropertyDefinitionNode>();
        var constructorParameters = new List<Parameter>();
        var constructorBody = new List<Node>();
        var captureArguments = new List<Node>();
        var restoreBody = new List<Node>();
        var restoreLocals = new List<Node>();

        for (var i = 0; i < slots.Count; i++) {
            var slot = slots[i];
            var propertyName = $"F{i}";
            snapshotProperties.Add(new PropertyDefinitionNode(
                propertyName, slot.SnapshotType,
                Getter: new PropertyGetterDefinitionNode(),
                Setter: new PropertySetterDefinitionNode(AccessModifier: AccessModifier.Private)));
            constructorParameters.Add(new Parameter($"p{i}", slot.SnapshotType));
            constructorBody.Add(new Assignment(
                new Member(new ThisReference(), propertyName), new Variable($"p{i}")));
            captureArguments.Add(CaptureSlotExpression(slot));
            restoreBody.AddRange(RestoreSlotStatements(entity, slot, propertyName, i, restoreLocals));
        }

        methods.Add(new MethodDefinitionNode(
            CaptureActionStateMethodName, snapshotTypeRef,
            Body: new Block([new Return(new New(snapshotTypeRef, [.. captureArguments]))]),
            AccessModifier: AccessModifier.Internal));
        methods.Add(new MethodDefinitionNode(
            RestoreActionStateMethodName, new TypeReference("void"),
            [new Parameter("state", snapshotTypeRef)],
            new Block(restoreBody, restoreLocals), AccessModifier: AccessModifier.Internal));

        return new TypeDefinitionNode(
            snapshotTypeName,
            Constructors: [new ConstructorDefinitionNode(
                constructorParameters, new Block(constructorBody), AccessModifier: AccessModifier.Internal)],
            Properties: snapshotProperties,
            AccessModifier: AccessModifier.Internal) {
            IsSealed = true,
        };
    }

    private static Node Field(string name) => new Member(new ThisReference(), name);

    private static Node SnapshotSlot(string fieldName) =>
        new Member(new Variable("state"), fieldName);

    private static ActionStateSlot ClassifyActionStateSlot(Entity entity, string name, Node type) {
        var optional = type is OptionalTypeReference;
        var inner = type is OptionalTypeReference opt ? opt.InnerType : type;
        if (TryListElement(inner, out var element)) {
            Node snapshotType = new CollectionTypeReference(element, CollectionKind.Array);
            if (optional)
                snapshotType = new OptionalTypeReference(snapshotType);
            return new ActionStateSlot(name, type, ActionStateSlotKind.List, optional, element, null, snapshotType);
        }
        if (TrySetType(inner, out var setType)) {
            return new ActionStateSlot(name, type, ActionStateSlotKind.Set, optional, null, setType, type);
        }
        if (IsUnsupportedMutableCollectionShape(inner)) {
            throw new InvalidOperationException(
                $"Cannot emit action-state rollback for entity '{entity.Name}' member '{name}': "
                + "its collection shape cannot be restored soundly.");
        }
        return new ActionStateSlot(name, type, ActionStateSlotKind.Scalar, optional, null, null, type);
    }

    private static bool IsCachedNavigationView(FieldDefinitionNode field) =>
        field.Name.EndsWith("View", StringComparison.Ordinal)
        && field.MemberType is OptionalTypeReference { InnerType: NamedTypeReference { TypeName: "IReadOnlyList" } };

    private static Node CaptureSlotExpression(ActionStateSlot slot) {
        var member = Field(slot.Name);
        return slot.Kind switch {
            ActionStateSlotKind.List when slot.Optional => new Syntactic.Conditional(
                new Equal(member, new Constant(null)),
                new Constant(null),
                new Invoke(new Member(new NullForgiving(member), "ToArray"))),
            ActionStateSlotKind.List =>
                new Invoke(new Member(member, "ToArray")),
            ActionStateSlotKind.Set when slot.Optional => new Syntactic.Conditional(
                new Equal(member, new Constant(null)),
                new Constant(null),
                new New(slot.SetType!, member)),
            ActionStateSlotKind.Set =>
                new New(slot.SetType!, member),
            _ => member,
        };
    }

    private static IEnumerable<Node> RestoreSlotStatements(
        Entity entity, ActionStateSlot slot, string fieldName, int slotIndex, List<Node> restoreLocals) {
        var member = Field(slot.Name);
        var saved = SnapshotSlot(fieldName);
        switch (slot.Kind) {
            case ActionStateSlotKind.List: {
                var listType = new NamedTypeReference("List", TypeArguments: [slot.ElementType!]);
                var restoreIndex = new Variable($"__restoreIndex{slotIndex}") {
                    DeclaredType = TypeReference.To(typeof(int)),
                };
                restoreLocals.Add(restoreIndex);
                Node savedElementSource = slot.Optional ? new NullForgiving(saved) : saved;
                var refill = new List<Node> {
                    new Assignment(restoreIndex, new Constant(0)),
                    new WhileLoop(
                        new LessThan(restoreIndex, new Member(savedElementSource, "Length")),
                        new Block([
                            new Invoke(
                                new Member(member, "Add"),
                                new IndexAccess(savedElementSource, restoreIndex)),
                            new Assignment(restoreIndex, new Syntactic.Add(restoreIndex, new Constant(1))),
                        ])),
                };
                if (slot.Optional) {
                    yield return new IfStatement(
                        new Equal(saved, new Constant(null)),
                        new Assignment(member, new Constant(null)),
                        new Block([
                            new IfStatement(
                                new Equal(member, new Constant(null)),
                                new Assignment(member, new New(listType))),
                            ClearStateList(member),
                            .. refill,
                        ]));
                }
                else {
                    yield return ClearStateList(member);
                    foreach (var node in refill)
                        yield return node;
                }
                break;
            }
            case ActionStateSlotKind.Set: {
                if (slot.Optional) {
                    yield return new Assignment(member, new Syntactic.Conditional(
                        new Equal(saved, new Constant(null)),
                        new Constant(null),
                        new New(slot.SetType!, new NullForgiving(saved))));
                }
                else {
                    yield return new Assignment(member, new New(slot.SetType!, saved));
                }
                break;
            }
            default:
                yield return new Assignment(member, saved);
                break;
        }
    }

    private static Node StateListCount(Node list) =>
        new Member(new TypeCast(list, TypeReference.To(typeof(System.Collections.IList))), "Count");

    private static Node ClearStateList(Node list) =>
        new WhileLoop(
            new GreaterThan(StateListCount(list), new Constant(0)),
            new Invoke(
                new Member(
                    new TypeCast(list, TypeReference.To(typeof(System.Collections.IList))),
                    "RemoveAt"),
                new Syntactic.Subtract(StateListCount(list), new Constant(1))));

    private static bool TryListElement(Node type, out Node element) {
        if (type is NamedTypeReference { TypeArguments: [var candidate] } named
            && named.TypeName is "List" or "System.Collections.Generic.List") {
            element = candidate;
            return true;
        }
        element = null!;
        return false;
    }

    private static bool TrySetType(Node type, out NamedTypeReference setType) {
        if (type is NamedTypeReference { TypeName: "HashSet" or "System.Collections.Generic.HashSet" } set
            && set.TypeArguments is { Count: > 0 }) {
            setType = set;
            return true;
        }
        setType = null!;
        return false;
    }

    private static bool IsUnsupportedMutableCollectionShape(Node type) =>
        type is CollectionTypeReference
        || type is NamedTypeReference named
            && named.TypeName is "IList" or "ICollection" or "ISet" or "Dictionary"
                or "System.Collections.Generic.IList" or "System.Collections.Generic.ICollection"
                or "System.Collections.Generic.ISet" or "System.Collections.Generic.Dictionary";

    /// <summary>True when the action's wrapper needs state capture/restore on failure.</summary>
    internal static bool ActionRequiresStateRollback(Entity entity, Action action, Domain domain) {
        var hooks = HooksForAction(ContractEventHooks(domain, entity), action);
        return ActionRequiresStateRollback(entity, action, hooks.Count > 0);
    }

    private static bool ActionRequiresStateRollback(Entity entity, Action action, bool hasActionHooks) {
        // A hook dispatch bumps the aggregate event version and can fail at the handler, so it needs restore.
        if (hasActionHooks)
            return true;
        if (IsReadOnlyAction(action))
            return false;
        if (entity.Stages.Any(stage => stage.Policies.Count > 0))
            return true;
        // A single assign evaluates its guards before writing; a failed assign leaves nothing behind.
        if (action.Effects.Count == 1 && action.Effects[0] is AssignEffect)
            return false;
        return !AllEffectsArePostMutationInfallible(entity, action.Effects);
    }

    /// <summary>True when the effects are a flat sequence of own scalar assigns and every assign after the
    /// first (which can fail only before its own write) is a statically infallible literal write.</summary>
    private static bool AllEffectsArePostMutationInfallible(
        Entity entity, IReadOnlyList<Poly.DomainModeling.Ontology.Effect> effects) {
        var index = 0;
        foreach (var effect in FlattenCompositeEffects(effects)) {
            if (effect is not AssignEffect assign)
                return false;
            // The first assign cannot leave state behind when it fails: its guards run before its write.
            if (index > 0 && !IsInfallibleAssign(entity, assign))
                return false;
            index++;
        }
        return index > 0;
    }

    private static IEnumerable<Poly.DomainModeling.Ontology.Effect> FlattenCompositeEffects(
        IReadOnlyList<Poly.DomainModeling.Ontology.Effect> effects) {
        foreach (var effect in effects) {
            if (effect is CompositeEffect composite) {
                foreach (var nested in FlattenCompositeEffects(composite.Effects))
                    yield return nested;
            }
            else {
                yield return effect;
            }
        }
    }

    private static bool IsInfallibleAssign(Entity entity, AssignEffect assign) {
        if (assign.Target is not PropertyAccess target)
            return false;
        var property = entity.Properties.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, target.Name, StringComparison.Ordinal));
        if (property is null)
            return false;
        if (property.Constraints.Any(static constraint => constraint is UniqueConstraint))
            return false;
        if (assign.Value is not Literal literal)
            return false;
        return literal.Value is not null || !EntityStructureAnalyzer.IsRequired(property);
    }

    internal static bool EntityHasRollbackAction(Entity entity, Domain domain) {
        var hooks = ContractEventHooks(domain, entity);
        return entity.Actions.Any(action => ActionRequiresStateRollback(entity, action, hooks.Count > 0))
            || entity.Stages.Any(stage => stage.Actions.Any(action =>
                ActionRequiresStateRollback(entity, action, hooks.Count > 0)));
    }

    internal sealed record ActionRollbackPlan(
        List<Node> Locals, List<Node> Capture, List<Node> Restore) {
        public List<Node> Guards { get; init; } = [];
        public List<Node> GuardLocals { get; init; } = [];
    }

    private sealed record RelatedSnapshotTarget(
        string Key, Node Expression, string EntityName, bool IsCollection, bool Nullable);

    private sealed record EntityExpressionTarget(
        string Key, Node Expression, string EntityName, bool IsCollection, bool Nullable);

    private static List<RelatedSnapshotTarget> BuildRelatedSnapshotTargets(
        Entity entity,
        IReadOnlyList<Action> actions,
        IReadOnlyList<SubscriptionInfo>? targetSubs,
        Domain domain) {
        var entityNames = domain.Types.OfType<Entity>()
            .Select(candidate => candidate.Name)
            .ToHashSet(StringComparer.Ordinal);
        var targets = new List<RelatedSnapshotTarget>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        void AddTarget(RelatedSnapshotTarget target) {
            if (!entityNames.Contains(target.EntityName) || !seenKeys.Add(target.Key))
                return;
            targets.Add(target);
        }

        void AddNavigation(Relationship navigation) {
            var isCollection = navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
            AddTarget(new RelatedSnapshotTarget(
                isCollection ? $"coll:{navigation.Name}" : $"nav:{navigation.Name}",
                new Member(new ThisReference(), ToPascalCase(navigation.Name)),
                navigation.Target.TypeName,
                IsCollection: isCollection,
                Nullable: !isCollection && navigation.Cardinality is not RelationshipCardinality.OneToOne));
        }

        // Entity-typed action parameters are read-only unless an effect wires them into a created/linked peer;
        // those peer mutations are collected below from the create/link expressions, so no blanket parameter
        // snapshot is taken here.

        if (targetSubs is { Count: > 0 } && actions.Any(action => EffectsHaveStageTransition(action.Effects))) {
            foreach (var subscription in targetSubs) {
                if (!actions.Any(action => ActionReachesStage(action, subscription.StageName)))
                    continue;
                var inverse = SubscriptionInverse(subscription.SourceEntity, subscription.Relationship, entity);
                if (inverse is not null) {
                    AddNavigation(inverse);
                    continue;
                }
                if (!SubscriptionUsesRegistry(subscription))
                    continue;
                var fieldName = SubscriberRegistryFieldName(subscription);
                AddTarget(new RelatedSnapshotTarget(
                    $"reg:{fieldName}",
                    new Member(new ThisReference(), fieldName),
                    subscription.SourceEntity.Name,
                    IsCollection: true,
                    Nullable: true));
            }
        }

        var invokedRelationships = new HashSet<string>(StringComparer.Ordinal);
        var forEachRelationships = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in actions)
            CollectInvokedRelationships(action.Effects, invokedRelationships, forEachRelationships);
        foreach (var relationshipName in invokedRelationships) {
            var navigation = entity.Navigations.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal));
            if (navigation is not null)
                AddNavigation(navigation);
        }
        foreach (var relationshipName in forEachRelationships) {
            var navigation = entity.Navigations.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal));
            if (navigation is null
                || navigation.Cardinality is not (RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany))
                continue;
            AddTarget(new RelatedSnapshotTarget(
                $"coll:{navigation.Name}",
                new Member(new ThisReference(), ToPascalCase(navigation.Name)),
                navigation.Target.TypeName,
                IsCollection: true,
                Nullable: false));
        }
        foreach (var action in actions) {
            var peerTargets = new List<EntityExpressionTarget>();
            CollectPeerSnapshotTargets(entity, action, domain, peerTargets);
            foreach (var peer in peerTargets)
                AddTarget(new RelatedSnapshotTarget(
                    peer.Key, peer.Expression, peer.EntityName, peer.IsCollection, peer.Nullable));
        }
        return targets;
    }

    /// <summary>
    /// Collects the related entities an action's create/create-in reference initializers (and link targets)
    /// can mutate through their inverse navigation. A created child's factory attaches a supplied reference
    /// to its paired inverse on the peer; the peer is often an expression on <c>this</c> or an action
    /// parameter, not one of the navigations the caller invoked or a parameter snapshot already has.
    /// </summary>
    private static void CollectPeerSnapshotTargets(
        Entity owner, Action action, Domain domain, List<EntityExpressionTarget> targets) =>
        CollectPeerSnapshotTargets(owner, action, domain, action.Effects, targets);

    private static void CollectPeerSnapshotTargets(
        Entity owner,
        Action action,
        Domain domain,
        IReadOnlyList<Poly.DomainModeling.Ontology.Effect> effects,
        List<EntityExpressionTarget> targets) {
        foreach (var effect in effects) {
            switch (effect) {
                case Poly.DomainModeling.Ontology.Effects.CreateEntityInstance create:
                    CollectCreatePeerTargets(owner, action, domain, create.Type.TypeName,
                        create.Initializers, targets);
                    break;
                case Poly.DomainModeling.Ontology.Effects.CreateEntityInRelationshipEffect createIn:
                    var relationship = owner.Navigations.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, createIn.RelationshipName, StringComparison.Ordinal));
                    if (relationship is not null)
                        CollectCreatePeerTargets(owner, action, domain, relationship.Target.TypeName,
                            createIn.Initializers, targets);
                    break;
                case Poly.DomainModeling.Ontology.Effects.LinkEffect link:
                    var linked = owner.Navigations.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, link.RelationshipName, StringComparison.Ordinal));
                    var linkedPeer = linked is null ? null : FindEntity(domain, linked.Target.TypeName);
                    if (linked is not null && linkedPeer is not null
                        && CreateInWiring.Inverse(owner, linked, linkedPeer) is not null
                        && ResolveEntityExpression(link.Target, owner, action, domain) is { } linkTarget
                        && !linkTarget.IsCollection)
                        targets.Add(linkTarget);
                    break;
                case Poly.DomainModeling.Ontology.Effects.CompositeEffect composite:
                    CollectPeerSnapshotTargets(owner, action, domain, composite.Effects, targets);
                    break;
                case Poly.DomainModeling.Ontology.Effects.ConditionalEffect conditional:
                    CollectPeerSnapshotTargets(owner, action, domain, conditional.ThenEffects, targets);
                    if (conditional.ElseEffects is { Count: > 0 } otherwise)
                        CollectPeerSnapshotTargets(owner, action, domain, otherwise, targets);
                    break;
                case Poly.DomainModeling.Ontology.Effects.ForEachEffect loop:
                    CollectPeerSnapshotTargets(owner, action, domain, loop.Body, targets);
                    break;
            }
        }
    }

    private static void CollectCreatePeerTargets(
        Entity owner,
        Action action,
        Domain domain,
        string createdTypeName,
        IReadOnlyList<Poly.DomainModeling.Ontology.Effects.PropertyBinding> initializers,
        List<EntityExpressionTarget> targets) {
        var created = FindEntity(domain, createdTypeName);
        if (created is null)
            return;
        foreach (var initializer in initializers) {
            var navigation = created.Navigations.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, initializer.PropertyName, StringComparison.Ordinal));
            if (navigation is null)
                continue;
            var peer = FindEntity(domain, navigation.Target.TypeName);
            if (peer is null)
                continue;
            // The factory only wires an inverse the pairing rule resolves; reuse that fact.
            var inverse = CreateInWiring.Inverse(created, navigation, peer);
            if (inverse is null)
                continue;
            var isCollection = navigation.Cardinality is RelationshipCardinality.OneToMany
                or RelationshipCardinality.ManyToMany;
            if (isCollection && CreateInWiring.IsCollection(inverse))
                continue;
            var target = ResolveEntityExpression(initializer.Expression, owner, action, domain);
            if (target is null
                || target.IsCollection != isCollection
                || !string.Equals(target.EntityName, peer.Name, StringComparison.Ordinal))
                continue;
            targets.Add(target);
        }
    }

    private static Entity? FindEntity(Domain domain, string typeName) =>
        domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, typeName, StringComparison.Ordinal));

    /// <summary>
    /// Resolves an entity-valued effect expression into a snapshot expression the action wrapper can evaluate
    /// before the body runs: a direct navigation or action parameter, or a path of to-one navigations. Returns
    /// null for non-entity or unsupported shapes; the analyzer already refuses those initializers.
    /// </summary>
    private static EntityExpressionTarget? ResolveEntityExpression(
        DomainExpression expression, Entity owner, Action action, Domain domain) {
        switch (expression) {
            case PropertyAccess access: {
                    var navigation = owner.Navigations.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, access.Name, StringComparison.Ordinal));
                    var parameter = action.Parameters.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, access.Name, StringComparison.Ordinal));
                    if (navigation is not null)
                        return parameter is null ? NavigationTarget(navigation) : null;
                    if (parameter is not null && FindEntity(domain, parameter.Type.TypeName) is { } parameterEntity)
                        return ParameterTarget(parameter.Name, parameterEntity.Name);
                    return null;
                }
            case ParameterAccess access: {
                    var parameter = action.Parameters.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, access.Name, StringComparison.Ordinal));
                    if (parameter is not null && FindEntity(domain, parameter.Type.TypeName) is { } parameterEntity)
                        return ParameterTarget(parameter.Name, parameterEntity.Name);
                    return null;
                }
            case RelationshipNavigation navigation:
                return ResolveNavigationPath(navigation, owner, action, domain);
            default:
                return null;
        }
    }

    private static EntityExpressionTarget NavigationTarget(Relationship navigation) {
        var isCollection = navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
        return new EntityExpressionTarget(
            isCollection ? $"coll:{navigation.Name}" : $"nav:{navigation.Name}",
            new Member(new ThisReference(), ToPascalCase(navigation.Name)),
            navigation.Target.TypeName,
            IsCollection: isCollection,
            Nullable: !isCollection && navigation.Cardinality is not RelationshipCardinality.OneToOne);
    }

    private static EntityExpressionTarget ParameterTarget(string name, string entityName) =>
        new($"param:{name}", new Parameter(name), entityName, IsCollection: false, Nullable: true);

    private static EntityExpressionTarget? ResolveNavigationPath(
        RelationshipNavigation path, Entity owner, Action action, Domain domain) {
        string keyPrefix;
        List<string> segments;
        Node current;
        Entity? currentEntity;
        var mayBeNull = false;
        var rootNavigation = owner.Navigations.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, path.RelationshipName, StringComparison.Ordinal)
            && candidate.Cardinality is RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne);
        if (rootNavigation is not null) {
            currentEntity = FindEntity(domain, rootNavigation.Target.TypeName);
            if (currentEntity is null)
                return null;
            current = new Member(new ThisReference(), ToPascalCase(rootNavigation.Name));
            keyPrefix = "nav";
            segments = [rootNavigation.Name];
            mayBeNull = !rootNavigation.IsRequiredToOne();
        }
        else {
            var parameter = action.Parameters.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, path.RelationshipName, StringComparison.Ordinal));
            if (parameter is null || FindEntity(domain, parameter.Type.TypeName) is not { } parameterEntity)
                return null;
            currentEntity = parameterEntity;
            current = new Parameter(parameter.Name);
            keyPrefix = "param";
            segments = [parameter.Name];
            mayBeNull = true;
        }
        var hop = path.TargetProperty;
        while (hop is RelationshipNavigation nested) {
            var next = currentEntity.Navigations.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, nested.RelationshipName, StringComparison.Ordinal)
                && candidate.Cardinality is RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne);
            if (next is null || FindEntity(domain, next.Target.TypeName) is not { } nextEntity)
                return null;
            current = ExtendPath(current, next.Name, mayBeNull);
            mayBeNull |= !next.IsRequiredToOne();
            currentEntity = nextEntity;
            segments.Add(nested.RelationshipName);
            hop = nested.TargetProperty;
        }
        if (hop is not PropertyAccess leaf)
            return null;
        var leafNavigation = currentEntity.Navigations.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, leaf.Name, StringComparison.Ordinal)
            && candidate.Cardinality is RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne);
        if (leafNavigation is null)
            return null;
        current = ExtendPath(current, leafNavigation.Name, mayBeNull);
        segments.Add(leaf.Name);
        return new EntityExpressionTarget(
            $"{keyPrefix}:{string.Join("/", segments)}",
            current,
            leafNavigation.Target.TypeName,
            IsCollection: false,
            Nullable: !leafNavigation.IsRequiredToOne());
    }

    private static Node ExtendPath(Node parent, string navigationName, bool parentMayBeNull) {
        if (!parentMayBeNull)
            return new Member(parent, ToPascalCase(navigationName));
        return new Syntactic.Conditional(
            new NotEqual(parent, new Constant(null)),
            new Member(new NullForgiving(parent), ToPascalCase(navigationName)),
            new Constant(null));
    }

    internal static IEnumerable<string> RelatedSnapshotEntityNames(
        Entity entity,
        IReadOnlyList<Action> actions,
        IReadOnlyList<SubscriptionInfo>? targetSubs,
        Domain domain) {
        foreach (var target in BuildRelatedSnapshotTargets(entity, actions, targetSubs, domain))
            yield return target.EntityName;
    }

    /// <summary>
    /// Builds the targeted capture/restore statements for an action wrapper. It snapshots this entity and the
    /// related aggregate objects the action can mutate: invoked target entities/collections, notification
    /// subscribers (inverse navigations and registry lists) when the action reaches a watched stage, and
    /// created/linked peers. Read-only action parameters are not captured.
    /// </summary>
    private static ActionRollbackPlan BuildActionRollbackPlan(
        Entity entity,
        IReadOnlyList<Action> actions,
        IReadOnlyList<SubscriptionInfo>? targetSubs,
        Domain domain) {
        ArgumentNullException.ThrowIfNull(domain);
        var locals = new List<Node>();
        var capture = new List<Node>();
        var restore = new List<Node>();
        var index = 0;

        var thisState = new Variable("__savedThisState");
        locals.Add(thisState);
        capture.Add(new Assignment(thisState, new Invoke(new Member(new ThisReference(), CaptureActionStateMethodName))));

        var targets = BuildRelatedSnapshotTargets(entity, actions, targetSubs, domain);
        foreach (var target in targets) {
            var id = index++;
            var snapshotType = new NamedTypeReference(ActionStateTypeName(target.EntityName));
            if (!target.IsCollection) {
                var targetVar = new Variable($"__savedTarget{id}");
                var stateVar = new Variable($"__savedTargetState{id}") {
                    DeclaredType = snapshotType,
                };
                locals.Add(targetVar);
                locals.Add(stateVar);
                capture.Add(new Assignment(targetVar, target.Expression));
                capture.Add(new Assignment(stateVar, new NullForgiving(new Default(snapshotType))));
                capture.Add(new IfStatement(
                    new NotEqual(targetVar, new Constant(null)),
                    new Block([new Assignment(stateVar,
                        new Invoke(new Member(targetVar, CaptureActionStateMethodName)))])));
                restore.Add(new IfStatement(
                    new NotEqual(targetVar, new Constant(null)),
                    new Block([new Invoke(new Member(targetVar, RestoreActionStateMethodName), stateVar)])));
                continue;
            }

            var elementType = new NamedTypeReference(target.EntityName);
            var listType = new NamedTypeReference("List", TypeArguments: [elementType]);
            // A nullable collection target is assigned in both branches of the capture if/else;
            // declaring its local nullable keeps the emitted default initialization warning-free.
            var targetsVar = new Variable($"__savedTargets{id}") {
                DeclaredType = target.Nullable ? new OptionalTypeReference(listType) : listType,
            };
            var statesVar = new Variable($"__savedTargetStates{id}");
            var fillIndex = new Variable($"__savedIndex{id}") { DeclaredType = TypeReference.To(typeof(int)) };
            locals.Add(targetsVar);
            locals.Add(statesVar);
            locals.Add(fillIndex);
            if (target.Nullable) {
                var collectionVar = new Variable($"__savedCollection{id}");
                locals.Add(collectionVar);
                capture.Add(new Assignment(collectionVar, target.Expression));
                capture.Add(new IfStatement(
                    new NotEqual(collectionVar, new Constant(null)),
                    new Block([new Assignment(targetsVar, new New(listType, collectionVar))]),
                    new Block([new Assignment(targetsVar, new New(listType))])));
            }
            else {
                capture.Add(new Assignment(targetsVar, new New(listType, target.Expression)));
            }
            capture.Add(new Assignment(statesVar, new NewArray(
                snapshotType, new Member(targetsVar, "Count"))));
            capture.Add(new Assignment(fillIndex, new Constant(0)));
            capture.Add(new WhileLoop(
                new LessThan(fillIndex, new Member(targetsVar, "Count")),
                new Block([
                    new Assignment(
                        new IndexAccess(statesVar, fillIndex),
                        new Invoke(new Member(
                            new IndexAccess(targetsVar, fillIndex), CaptureActionStateMethodName))),
                    new Assignment(fillIndex, new Syntactic.Add(fillIndex, new Constant(1)))
                ])));

            var restoreIndex = new Variable($"__restoreIndex{id}") { DeclaredType = TypeReference.To(typeof(int)) };
            locals.Add(restoreIndex);
            restore.Add(new Assignment(restoreIndex, new Constant(0)));
            restore.Add(new WhileLoop(
                new LessThan(restoreIndex, new Member(targetsVar, "Count")),
                new Block([
                    new Invoke(
                        new Member(new IndexAccess(targetsVar, restoreIndex), RestoreActionStateMethodName),
                        new IndexAccess(statesVar, restoreIndex)),
                    new Assignment(restoreIndex, new Syntactic.Add(restoreIndex, new Constant(1)))
                ])));
        }

        restore.Add(new Invoke(new Member(new ThisReference(), RestoreActionStateMethodName), thisState));
        return new ActionRollbackPlan(locals, capture, restore);
    }

    private static bool EffectsHaveStageTransition(IReadOnlyList<Poly.DomainModeling.Ontology.Effect> effects) {
        foreach (var effect in effects) {
            switch (effect) {
                case Poly.DomainModeling.Ontology.Effects.StageTransitionEffect:
                    return true;
                case Poly.DomainModeling.Ontology.Effects.CompositeEffect composite
                    when EffectsHaveStageTransition(composite.Effects):
                    return true;
                case Poly.DomainModeling.Ontology.Effects.ConditionalEffect conditional
                    when EffectsHaveStageTransition(conditional.ThenEffects)
                        || (conditional.ElseEffects is { Count: > 0 } otherwise
                            && EffectsHaveStageTransition(otherwise)):
                    return true;
                case Poly.DomainModeling.Ontology.Effects.ForEachEffect loop
                    when EffectsHaveStageTransition(loop.Body):
                    return true;
            }
        }
        return false;
    }

    private static void CollectInvokedRelationships(
        IReadOnlyList<Poly.DomainModeling.Ontology.Effect> effects,
        HashSet<string> invoked, HashSet<string> forEach) {
        foreach (var effect in effects) {
            switch (effect) {
                case Poly.DomainModeling.Ontology.Effects.InvokeActionEffect { TargetRelationship: { } relationship }:
                    invoked.Add(relationship);
                    break;
                case Poly.DomainModeling.Ontology.Effects.ForEachInvokeEffect invoke:
                    forEach.Add(invoke.RelationshipName);
                    break;
                case Poly.DomainModeling.Ontology.Effects.ForEachEffect loop:
                    if (BodyInvokesBinder(loop.Body, loop.BinderName))
                        forEach.Add(loop.RelationshipName);
                    CollectInvokedRelationships(loop.Body, invoked, forEach);
                    break;
                case Poly.DomainModeling.Ontology.Effects.CompositeEffect composite:
                    CollectInvokedRelationships(composite.Effects, invoked, forEach);
                    break;
                case Poly.DomainModeling.Ontology.Effects.ConditionalEffect conditional:
                    CollectInvokedRelationships(conditional.ThenEffects, invoked, forEach);
                    if (conditional.ElseEffects is { Count: > 0 } otherwise)
                        CollectInvokedRelationships(otherwise, invoked, forEach);
                    break;
            }
        }
    }

    private static bool BodyInvokesBinder(
        IReadOnlyList<Poly.DomainModeling.Ontology.Effect> effects, string binderName) {
        foreach (var effect in effects) {
            switch (effect) {
                case Poly.DomainModeling.Ontology.Effects.InvokeActionEffect invoke
                    when string.Equals(invoke.TargetRelationship, binderName, StringComparison.Ordinal):
                    return true;
                case Poly.DomainModeling.Ontology.Effects.CompositeEffect composite
                    when BodyInvokesBinder(composite.Effects, binderName):
                    return true;
                case Poly.DomainModeling.Ontology.Effects.ConditionalEffect conditional
                    when BodyInvokesBinder(conditional.ThenEffects, binderName)
                        || (conditional.ElseEffects is { Count: > 0 } otherwise
                            && BodyInvokesBinder(otherwise, binderName)):
                    return true;
                case Poly.DomainModeling.Ontology.Effects.ForEachEffect loop
                    when BodyInvokesBinder(loop.Body, binderName):
                    return true;
            }
        }
        return false;
    }
}
