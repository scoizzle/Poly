using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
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

    private readonly record struct ActionStateSlot(string Name, Node Type);

    /// <summary>
    /// Emits the private per-entity state capture/restore pair for entities that can be the target of an
    /// action rollback. A slice captures one slot per auto-property and field in declaration order: a list is
    /// captured as a count and restored by trimming or clearing/refilling, so its identity survives. The
    /// cached read-only navigation views are derived from the backing list and are not captured.
    /// </summary>
    private static void AddActionStateMembers(
        Entity entity, List<PropertyDefinitionNode> props, List<FieldDefinitionNode> fields, List<MethodDefinitionNode> methods) {
        var objectType = TypeReference.To(typeof(object));
        var optionalObject = new OptionalTypeReference(objectType);
        var navigationNames = entity.Navigations.Select(navigation => navigation.Name).ToHashSet(StringComparer.Ordinal);
        var slots = new List<ActionStateSlot>();
        foreach (var prop in props.Where(p =>
                     p.Setter is not null && p.Getter?.Body is null && !p.IsStatic
                     && !navigationNames.Contains(p.Name)))
            slots.Add(new ActionStateSlot(prop.Name, prop.MemberType));
        foreach (var field in fields.Where(static f => !f.IsStatic && !f.IsConst && !IsCachedNavigationView(f)))
            slots.Add(new ActionStateSlot(field.Name, field.MemberType));

        static Node Field(string name) => new Member(new ThisReference(), name);
        static Node ListCount(string name) =>
            new Member(new TypeCast(Field(name), TypeReference.To(typeof(System.Collections.IList))), "Count");

        var capture = new Variable("__capturedSlots");
        var captureBody = new List<Node> {
            new Assignment(capture, new NewArray(optionalObject, new Constant(slots.Count)))
        };
        var stateParameter = new Parameter("state", objectType);
        var saved = new Variable("__savedSlots");
        var restoreBody = new List<Node> {
            new Assignment(saved, new TypeCast(stateParameter, new CollectionTypeReference(optionalObject, CollectionKind.Array)))
        };
        var restoreLocals = new List<Node> { saved };

        for (var i = 0; i < slots.Count; i++) {
            var (name, type) = slots[i];
            Node Slot(Variable array) => new IndexAccess(array, new Constant(i));
            Node SavedValue() => new NullForgiving(Slot(saved));

            switch (ListElement(type, out var optionalList)) {
                case { } element when optionalList: {
                        var listType = new NamedTypeReference("List", TypeArguments: [element]);
                        var savedCount = new Variable($"__savedCount{i}") { DeclaredType = TypeReference.To(typeof(int)) };
                        restoreLocals.Add(savedCount);
                        captureBody.Add(new Assignment(Slot(capture), new Syntactic.Conditional(
                            new Equal(Field(name), new Constant(null)),
                            new Constant(-1),
                            ListCount(name))));
                        restoreBody.Add(new Assignment(savedCount, new TypeCast(SavedValue(), TypeReference.To(typeof(int)))));
                        restoreBody.Add(new IfStatement(
                            new Equal(savedCount, new Constant(-1)),
                            new Assignment(Field(name), new Constant(null)),
                            new Block(
                                new IfStatement(
                                    new Equal(Field(name), new Constant(null)),
                                    new Assignment(Field(name), new New(listType))),
                                TrimToCount(Field(name), savedCount))));
                        break;
                    }
                case { } element: {
                        var savedCount = new Variable($"__savedCount{i}") { DeclaredType = TypeReference.To(typeof(int)) };
                        restoreLocals.Add(savedCount);
                        captureBody.Add(new Assignment(Slot(capture), ListCount(name)));
                        restoreBody.Add(new Assignment(savedCount, new TypeCast(SavedValue(), TypeReference.To(typeof(int)))));
                        restoreBody.Add(TrimToCount(Field(name), savedCount));
                        break;
                    }
                default: {
                        if (IsOptionalSet(type, out var setType)) {
                            var enumerable = new NamedTypeReference(
                                "IEnumerable", TypeArguments: [TypeReference.To(typeof(string))]);
                            captureBody.Add(new Assignment(Slot(capture), new Syntactic.Conditional(
                                new Equal(Field(name), new Constant(null)),
                                new Constant(null),
                                new New(setType, Field(name)))));
                            restoreBody.Add(new Assignment(Field(name), new Syntactic.Conditional(
                                new Equal(Slot(saved), new Constant(null)),
                                new Constant(null),
                                new New(setType, new TypeCast(SavedValue(), enumerable)))));
                            break;
                        }

                        captureBody.Add(new Assignment(Slot(capture), Field(name)));
                        restoreBody.Add(new Assignment(Field(name), new TypeCast(SavedValue(), type)));
                        break;
                    }
            }
        }

        captureBody.Add(new Return(capture));
        methods.Add(new MethodDefinitionNode(
            CaptureActionStateMethodName, objectType, Body: new Block(captureBody, [capture]),
            AccessModifier: AccessModifier.Internal));
        methods.Add(new MethodDefinitionNode(
            RestoreActionStateMethodName, new TypeReference("void"), [stateParameter],
            new Block(restoreBody, restoreLocals), AccessModifier: AccessModifier.Internal));
    }

    private static bool IsCachedNavigationView(FieldDefinitionNode field) =>
        field.Name.EndsWith("View", StringComparison.Ordinal)
        && field.MemberType is OptionalTypeReference { InnerType: NamedTypeReference { TypeName: "IReadOnlyList" } };

    private static Node StateListCount(Node list) =>
        new Member(new TypeCast(list, TypeReference.To(typeof(System.Collections.IList))), "Count");

    private static Node TrimToCount(Node list, Variable savedCount) =>
        new WhileLoop(
            new GreaterThan(StateListCount(list), savedCount),
            new Invoke(
                new Member(
                    new TypeCast(list, TypeReference.To(typeof(System.Collections.IList))),
                    "RemoveAt"),
                new Syntactic.Subtract(StateListCount(list), new Constant(1))));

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

    /// <summary>True when the action's wrapper needs state capture/restore on failure.</summary>
    internal static bool ActionRequiresStateRollback(Entity entity, Action action, Domain domain) {
        var hasContractEvents = ContractEventHooks(domain, entity).Count > 0;
        return ActionRequiresStateRollback(entity, action, hasContractEvents);
    }

    private static bool ActionRequiresStateRollback(Entity entity, Action action, bool hasContractEvents) {
        if (hasContractEvents)
            return true;
        if (IsReadOnlyAction(action))
            return false;
        if (entity.Stages.Any(stage => stage.Policies.Count > 0))
            return true;
        // A single assign evaluates its guards before writing; a failed assign leaves nothing behind.
        if (action.Effects.Count == 1 && action.Effects[0] is Poly.DomainModeling.Ontology.Effects.AssignEffect)
            return false;
        return true;
    }

    internal static bool EntityHasRollbackAction(Entity entity, Domain domain) {
        var hasContractEvents = ContractEventHooks(domain, entity).Count > 0;
        return entity.Actions.Any(action => ActionRequiresStateRollback(entity, action, hasContractEvents))
            || entity.Stages.Any(stage => stage.Actions.Any(action =>
                ActionRequiresStateRollback(entity, action, hasContractEvents)));
    }

    internal sealed record ActionRollbackPlan(
        List<Node> Locals, List<Node> Capture, List<Node> Restore);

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

        foreach (var action in actions) {
            foreach (var parameter in action.Parameters) {
                if (!entityNames.Contains(parameter.Type.TypeName))
                    continue;
                AddTarget(new RelatedSnapshotTarget(
                    $"param:{parameter.Name}",
                    new Parameter(parameter.Name),
                    parameter.Type.TypeName,
                    IsCollection: false,
                    Nullable: true));
            }
        }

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
        foreach (var action in actions)
            foreach (var parameter in action.Parameters)
                if (domain.Types.OfType<Entity>().Any(candidate =>
                        string.Equals(candidate.Name, parameter.Type.TypeName, StringComparison.Ordinal)))
                    yield return parameter.Type.TypeName;
        foreach (var target in BuildRelatedSnapshotTargets(entity, actions, targetSubs, domain))
            yield return target.EntityName;
    }

    /// <summary>
    /// Builds the targeted capture/restore statements for an action wrapper. It snapshots this entity and the
    /// related aggregate objects the action can reach or mutate: entity parameters, notification subscribers
    /// (inverse navigations and registry lists) when the action reaches a watched stage, and invoked target
    /// entities/collections.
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
            if (!target.IsCollection) {
                var targetVar = new Variable($"__savedTarget{id}");
                var stateVar = new Variable($"__savedTargetState{id}") {
                    DeclaredType = TypeReference.To(typeof(object)),
                };
                locals.Add(targetVar);
                locals.Add(stateVar);
                capture.Add(new Assignment(targetVar, target.Expression));
                capture.Add(new Assignment(stateVar, new NullForgiving(new Constant(null))));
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
            var itemVar = new Variable($"__savedItem{id}");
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
                new OptionalTypeReference(TypeReference.To(typeof(object))),
                new Member(targetsVar, "Count"))));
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
                        new NullForgiving(new IndexAccess(statesVar, restoreIndex))),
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
                case Poly.DomainModeling.Ontology.Effects.CompositeEffect composite:
                    CollectInvokedRelationships(composite.Effects, invoked, forEach);
                    break;
                case Poly.DomainModeling.Ontology.Effects.ConditionalEffect conditional:
                    CollectInvokedRelationships(conditional.ThenEffects, invoked, forEach);
                    if (conditional.ElseEffects is { Count: > 0 } otherwise)
                        CollectInvokedRelationships(otherwise, invoked, forEach);
                    break;
                case Poly.DomainModeling.Ontology.Effects.ForEachEffect loop:
                    CollectInvokedRelationships(loop.Body, invoked, forEach);
                    break;
            }
        }
    }
}
