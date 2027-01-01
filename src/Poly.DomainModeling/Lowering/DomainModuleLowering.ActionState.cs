using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Meaning;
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

    internal static string ActionStateTypeName(string entityName, int planIndex) =>
        planIndex == 0 ? $"__{entityName}ActionState" : $"__{entityName}ActionState_{planIndex}";
    internal static string ActionStateCaptureMethodName(int planIndex) =>
        planIndex == 0 ? CaptureActionStateMethodName : $"{CaptureActionStateMethodName}_{planIndex}";
    internal static string ActionStateRestoreMethodName(int planIndex) =>
        planIndex == 0 ? RestoreActionStateMethodName : $"{RestoreActionStateMethodName}_{planIndex}";

    internal static bool IsActionStateTypeName(string entityName, string typeName) {
        var prefix = $"__{entityName}ActionState";
        if (!typeName.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        if (typeName.Length == prefix.Length)
            return true;
        if (typeName[prefix.Length] != '_' || typeName.Length == prefix.Length + 1)
            return false;
        for (var i = prefix.Length + 1; i < typeName.Length; i++) {
            if (typeName[i] is < '0' or > '9')
                return false;
        }
        return true;
    }

    private enum ActionStateSlotKind {
        Scalar,
        List,
        Set,
        ListCopy,
    }

    /// <summary>One typed slot in an entity's action-state snapshot. List slots hold their element count and
    /// restore only the trailing append; ListCopy slots hold a full list copy for lists whose elements can be
    /// removed or replaced (actor stamp inverses); set slots hold a copy of the set.</summary>
    private sealed record ActionStateSlot(
        string Name,
        Node Type,
        ActionStateSlotKind Kind,
        bool Optional,
        Node? ElementType,
        Node? SetType,
        Node SnapshotType);

    private sealed record LoweredRollbackArguments(
        List<Node> Prelude, List<Variable> Locals, List<Node> Values);

    private static Dictionary<string, string> BuildRollbackParameterEntityTypes(
        IEnumerable<ActionPlanParameter> freeParameters,
        string? binderName, string? binderEntityName, Domain domain) {
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        if (binderName is not null && binderEntityName is not null)
            types[binderName] = binderEntityName;
        foreach (var parameter in freeParameters) {
            if (domain.Types.OfType<Entity>().Any(entity =>
                    string.Equals(entity.Name, parameter.Type.TypeName, StringComparison.Ordinal)))
                types[parameter.Name] = parameter.Type.TypeName;
        }
        return types;
    }

    /// <summary>
    /// Lowers the caller-scope argument expressions passed to a nested capture method. Bindings that name
    /// the current collection binder evaluate against the snapshot loop's candidate variable; every other
    /// name resolves against the capturing action's parameters and <c>this</c>.
    /// </summary>
    private static LoweredRollbackArguments LowerNestedRollbackArguments(
        ActionWriteTarget target,
        Node? candidate,
        Entity owner,
        IReadOnlyList<ActionPlanParameter> ownerFreeParameters,
        Domain domain,
        INodeMetadataProvider analysis,
        Node? subject = null) {
        subject ??= new ThisReference();
        var prelude = new List<Node>();
        var locals = new List<Variable>();
        var values = new List<Node>();
        var nestedPlan = TargetPlan(target);
        if (nestedPlan.FreeParameters.Count == 0)
            return new(prelude, locals, values);
        if (target.NestedArguments is not { Count: > 0 } bindings)
            throw new InvalidOperationException(
                $"Cannot emit action-state rollback for entity '{owner.Name}': nested rollback target "
                + $"'{target.Key}' has no argument bindings.");
        var byName = bindings.ToDictionary(binding => binding.ParameterName, StringComparer.Ordinal);
        var actionParameterNames = ownerFreeParameters
            .Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var parameter in nestedPlan.FreeParameters) {
            if (!byName.TryGetValue(parameter.Name, out var binding)) {
                throw new InvalidOperationException(
                    $"Cannot emit action-state rollback for entity '{owner.Name}': nested rollback target "
                    + $"'{target.Key}' is missing argument binding '{parameter.Name}'.");
            }
            var parameters = new Dictionary<string, Node>(StringComparer.Ordinal);
            string? binderEntityName = null;
            if (binding.BinderName is { Length: > 0 } binder) {
                if (!target.IsCollection || candidate is null) {
                    throw new InvalidOperationException(
                        $"Cannot emit action-state rollback for entity '{owner.Name}': nested rollback target "
                        + $"'{target.Key}' binds parameter '{parameter.Name}' to loop binder '{binder}' outside a collection snapshot.");
                }
                parameters[binder] = candidate;
                binderEntityName = target.EntityName;
            }
            var context = new LoweringContext(
                subject,
                analysis,
                domain,
                Parameters: parameters,
                ActionParameterNames: actionParameterNames,
                EnumPropertyNames: GetEnumPropertyNames(owner, domain, analysis),
                PropertyTypeResolver: EffectLoweringPass.BuildPropertyTypeResolver(owner, domain, analysis),
                SourceEntityName: owner.Name) {
                ParameterEntityTypes = BuildRollbackParameterEntityTypes(
                    ownerFreeParameters, binding.BinderName, binderEntityName, domain),
            };
            var lowered = new DomainExpressionLoweringPass(context)
                .LowerExpression(binding.Expression, subject);
            prelude.AddRange(lowered.Statements);
            locals.AddRange(lowered.Variables);
            values.Add(lowered.Value);
        }
        return new(prelude, locals, values);
    }

    /// <summary>
    /// Emits the private per-entity state capture/restore pair and its typed snapshot class for entities that
    /// can be the target of an action rollback. A snapshot carries one typed property per auto-property and
    /// field in declaration order: scalars are copied directly (no boxing), lists capture their full member
    /// array and restore by clearing and refilling the same list instance, and sets copy their entries and
    /// recreate the set value. Deep plans also carry their related targets' references and typed snapshots
    /// so a parent action restores entities mutated by an invoked child action. Cached read-only navigation
    /// views are derived and not captured. An unsupported mutable collection shape fails closed instead of
    /// emitting an unsound snapshot.
    /// </summary>
    private static List<TypeDefinitionNode> AddActionStateMembers(
        Entity entity, List<PropertyDefinitionNode> props, List<FieldDefinitionNode> fields,
        List<MethodDefinitionNode> methods, ActionRollbackCatalog catalog,
        Domain domain, INodeMetadataProvider analysis) {
        var slots = new List<ActionStateSlot>();
        foreach (var prop in props.Where(p =>
                     p.Setter is not null && p.Getter?.Body is null && !p.IsStatic))
            slots.Add(ClassifyActionStateSlot(entity, prop.Name, prop.MemberType));
        foreach (var field in fields.Where(static f => !f.IsStatic && !f.IsConst && !IsCachedNavigationView(f)))
            slots.Add(ClassifyActionStateSlot(
                entity, field.Name, field.MemberType,
                fullListSnapshot: IsActorStampInverseField(entity, field.Name, domain)));

        var snapshotTypes = new List<TypeDefinitionNode>();
        var plans = catalog.PlansFor(entity.Name);
        for (var planIndex = 0; planIndex < plans.Count; planIndex++) {
            var plan = plans[planIndex];
            var planSet = new HashSet<string>(plan.SelfSlots, StringComparer.Ordinal);
            var selected = slots.Where(slot => planSet.Contains(slot.Name)).ToList();
            if (selected.Count != planSet.Count) {
                var known = slots.Select(slot => slot.Name).ToHashSet(StringComparer.Ordinal);
                var missing = planSet.First(name => !known.Contains(name));
                throw new InvalidOperationException(
                    $"Action-state plan for entity '{entity.Name}' names unknown slot '{missing}'.");
            }
            var snapshotTypeName = ActionStateTypeName(entity.Name, planIndex);
            var snapshotTypeRef = new NamedTypeReference(snapshotTypeName);
            var snapshotProperties = new List<PropertyDefinitionNode>();
            var constructorParameters = new List<Parameter>();
            var constructorBody = new List<Node>();
            var captureArguments = new List<Node>();
            var restoreBody = new List<Node>();
            var restoreLocals = new List<Node>();

            void AddField(string propertyName, Node type, Node value) {
                var parameterIndex = constructorParameters.Count;
                snapshotProperties.Add(new PropertyDefinitionNode(
                    propertyName, type,
                    Getter: new PropertyGetterDefinitionNode(),
                    Setter: new PropertySetterDefinitionNode(AccessModifier: AccessModifier.Private)));
                constructorParameters.Add(new Parameter($"p{parameterIndex}", type));
                constructorBody.Add(new Assignment(
                    new Member(new ThisReference(), propertyName), new Variable($"p{parameterIndex}")));
                captureArguments.Add(value);
            }

            for (var i = 0; i < selected.Count; i++) {
                var slot = selected[i];
                var propertyName = $"F{i}";
                AddField(propertyName, slot.SnapshotType, CaptureSlotExpression(slot));
                restoreBody.AddRange(RestoreSlotStatements(entity, slot, propertyName, i, restoreLocals));
            }

            var captureNodes = new List<Node>();
            var captureLocals = new List<Node>();
            var nestedRestore = new List<Node>();
            if (plan.Targets.Count > 0) {
                for (var id = 0; id < plan.Targets.Count; id++) {
                    var target = plan.Targets[id];
                    var targetPlan = TargetPlan(target);
                    var targetPlanIndex = catalog.PlanIndex(target.EntityName, targetPlan);
                    var targetSnapshotType = new NamedTypeReference(
                        ActionStateTypeName(target.EntityName, targetPlanIndex));
                    if (!target.IsCollection) {
                        var targetVar = new Variable($"__savedTarget{id}");
                        var stateVar = new Variable($"__savedTargetState{id}") {
                            DeclaredType = targetSnapshotType,
                        };
                        captureLocals.Add(targetVar);
                        captureLocals.Add(stateVar);
                        captureNodes.Add(new Assignment(targetVar, target.Expression));
                        captureNodes.Add(new Assignment(stateVar, new NullForgiving(new Default(targetSnapshotType))));
                        var nestedArgs = LowerNestedRollbackArguments(
                            target, candidate: null, entity, plan.FreeParameters, domain, analysis);
                        captureNodes.AddRange(nestedArgs.Prelude);
                        captureLocals.AddRange(nestedArgs.Locals);
                        captureNodes.Add(new IfStatement(
                            new NotEqual(targetVar, new Constant(null)),
                            new Block([new Assignment(stateVar,
                                new Invoke(new Member(targetVar, ActionStateCaptureMethodName(targetPlanIndex)),
                                    [.. nestedArgs.Values]))])));
                        AddField($"T{id}",
                            new OptionalTypeReference(new NamedTypeReference(target.EntityName)), targetVar);
                        AddField($"S{id}", targetSnapshotType, stateVar);
                        nestedRestore.Add(new IfStatement(
                            new NotEqual(new Member(new Variable("state"), $"T{id}"), new Constant(null)),
                            new Block([new Invoke(
                                new Member(new Member(new Variable("state"), $"T{id}"), ActionStateRestoreMethodName(targetPlanIndex)),
                                new Member(new Variable("state"), $"S{id}"))])));
                        continue;
                    }

                    var elementType = new NamedTypeReference(target.EntityName);
                    var targetsArrayType = new CollectionTypeReference(elementType, CollectionKind.Array);
                    var statesArrayType = new CollectionTypeReference(targetSnapshotType, CollectionKind.Array);
                    var targetsVar = new Variable($"__savedTargets{id}") { DeclaredType = targetsArrayType };
                    var statesVar = new Variable($"__savedTargetStates{id}") { DeclaredType = statesArrayType };
                    var countVar = new Variable($"__savedCount{id}") { DeclaredType = TypeReference.To(typeof(int)) };
                    var restoreIndex = new Variable($"__restoreIndex{id}") { DeclaredType = TypeReference.To(typeof(int)) };
                    var collectionVar = new Variable($"__savedCollection{id}");
                    captureLocals.Add(collectionVar);
                    captureLocals.Add(targetsVar);
                    captureLocals.Add(statesVar);
                    captureLocals.Add(countVar);
                    captureNodes.Add(new Assignment(collectionVar, target.Expression));
                    captureNodes.Add(new Assignment(countVar, new Constant(0)));
                    Node CountExpression() => target.Nullable
                        ? new Syntactic.Conditional(
                            new Equal(collectionVar, new Constant(null)),
                            new Constant(0),
                            new Member(collectionVar, "Count"))
                        : new Member(collectionVar, "Count");
                    captureNodes.Add(new Assignment(targetsVar, new NewArray(elementType, CountExpression())));
                    captureNodes.Add(new Assignment(statesVar, new NewArray(targetSnapshotType, CountExpression())));
                    var candidate = new Variable($"__savedTarget{id}");
                    var targetEntity = envEntity(domain, target.EntityName);
                    var filter = BuildCaptureFilterCondition(
                        target.Filter, candidate, entity, targetEntity, plan.FreeParameters, domain, analysis);
                    var loopNodes = new List<Node>();
                    var loopLocals = new List<Variable>();
                    if (target.Filter is not AlwaysCaptureFilter) {
                        loopNodes.AddRange(filter.Prelude);
                        loopLocals.AddRange(filter.Locals);
                        loopNodes.Add(new IfStatement(
                            new Syntactic.Not(filter.Condition),
                            new Block([new ContinueStatement()])));
                    }
                    var collectionArgs = LowerNestedRollbackArguments(
                        target, candidate, entity, plan.FreeParameters, domain, analysis);
                    loopNodes.AddRange(collectionArgs.Prelude);
                    loopLocals.AddRange(collectionArgs.Locals);
                    loopNodes.Add(new Assignment(new IndexAccess(targetsVar, countVar), candidate));
                    loopNodes.Add(new Assignment(
                        new IndexAccess(statesVar, countVar),
                        new Invoke(new Member(candidate, ActionStateCaptureMethodName(targetPlanIndex)),
                            [.. collectionArgs.Values])));
                    loopNodes.Add(new Assignment(countVar, new Syntactic.Add(countVar, new Constant(1))));
                    var loop = new ForEachLoop(candidate, collectionVar, new Block(loopNodes, loopLocals));
                    captureNodes.Add(target.Nullable
                        ? new IfStatement(
                            new NotEqual(collectionVar, new Constant(null)),
                            new Block([loop]))
                        : loop);
                    AddField($"T{id}", targetsArrayType, targetsVar);
                    AddField($"S{id}", statesArrayType, statesVar);
                    AddField($"N{id}", TypeReference.To(typeof(int)), countVar);
                    restoreLocals.Add(restoreIndex);
                    nestedRestore.Add(new Assignment(restoreIndex, new Constant(0)));
                    nestedRestore.Add(new WhileLoop(
                        new LessThan(restoreIndex, new Member(new Variable("state"), $"N{id}")),
                        new Block([
                            new Invoke(
                                new Member(
                                    new IndexAccess(new Member(new Variable("state"), $"T{id}"), restoreIndex),
                                    ActionStateRestoreMethodName(targetPlanIndex)),
                                new IndexAccess(new Member(new Variable("state"), $"S{id}"), restoreIndex)),
                            new Assignment(restoreIndex, new Syntactic.Add(restoreIndex, new Constant(1))),
                        ])));
                }
            }

            var captureReturn = new Return(new New(snapshotTypeRef, [.. captureArguments]));
            var captureParameters = plan.FreeParameters.Count == 0
                ? null
                : plan.FreeParameters
                    .Select(parameter => new Parameter(
                        parameter.Name, MapDomainTypeRef(parameter.Type, domain, analysis)))
                    .ToList();
            var captureMethod = plan.Targets.Count == 0
                ? new MethodDefinitionNode(
                    ActionStateCaptureMethodName(planIndex), snapshotTypeRef,
                    Parameters: captureParameters,
                    Body: new Block([captureReturn]),
                    AccessModifier: AccessModifier.Internal)
                : new MethodDefinitionNode(
                    ActionStateCaptureMethodName(planIndex), snapshotTypeRef,
                    Parameters: captureParameters,
                    Body: new Block([.. captureNodes, captureReturn], captureLocals),
                    AccessModifier: AccessModifier.Internal);
            methods.Add(captureMethod);
            methods.Add(new MethodDefinitionNode(
                ActionStateRestoreMethodName(planIndex), new TypeReference("void"),
                [new Parameter("state", snapshotTypeRef)],
                new Block([.. nestedRestore, .. restoreBody], restoreLocals), AccessModifier: AccessModifier.Internal));

            snapshotTypes.Add(new TypeDefinitionNode(
                snapshotTypeName,
                Constructors: [new ConstructorDefinitionNode(
                    constructorParameters, new Block(constructorBody), AccessModifier: AccessModifier.Internal)],
                Properties: snapshotProperties,
                AccessModifier: AccessModifier.Internal) {
                IsSealed = true,
            });
        }
        return snapshotTypes;
    }

    private static Node Field(string name) => new Member(new ThisReference(), name);

    private static Node SnapshotSlot(string fieldName) =>
        new Member(new Variable("state"), fieldName);

    private static ActionStateSlot ClassifyActionStateSlot(
        Entity entity, string name, Node type, bool fullListSnapshot = false) {
        var optional = type is OptionalTypeReference;
        var inner = type is OptionalTypeReference opt ? opt.InnerType : type;
        if (TryListElement(inner, out var element)) {
            if (fullListSnapshot)
                return new ActionStateSlot(name, type, ActionStateSlotKind.ListCopy, optional, element, null, type);
            Node snapshotType = TypeReference.To(typeof(int));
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
                new TypeCast(new Constant(null), slot.SnapshotType),
                new Member(new NullForgiving(member), "Count")),
            ActionStateSlotKind.List =>
                new Member(member, "Count"),
            ActionStateSlotKind.ListCopy when slot.Optional => new Syntactic.Conditional(
                new Equal(member, new Constant(null)),
                new Constant(null),
                new New(slot.SnapshotType, new NullForgiving(member))),
            ActionStateSlotKind.ListCopy =>
                new New(slot.SnapshotType, member),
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
                var savedCount = slot.Optional ? new Member(saved, "Value") : saved;
                var overflow = new IfStatement(
                    new Equal(savedCount, new Constant(0)),
                    new Block([ClearStateList(member)]),
                    new Block([
                        new WhileLoop(
                            new GreaterThan(StateListCount(member), savedCount),
                            new Block([
                                new Invoke(
                                    new Member(
                                        new TypeCast(member, TypeReference.To(typeof(System.Collections.IList))),
                                        "RemoveAt"),
                                    new Syntactic.Subtract(StateListCount(member), new Constant(1)))
                            ]))
                    ]));
                if (slot.Optional) {
                    yield return new IfStatement(
                        new Equal(saved, new Constant(null)),
                        new Assignment(member, new Constant(null)),
                        new Block([
                            new IfStatement(
                                new Equal(member, new Constant(null)),
                                new Assignment(member, new New(listType))),
                            overflow,
                        ]));
                }
                else {
                    yield return overflow;
                }
                break;
            }
            case ActionStateSlotKind.ListCopy: {
                var listType = new NamedTypeReference("List", TypeArguments: [slot.ElementType!]);
                yield return new Assignment(member, slot.Optional
                    ? new Syntactic.Conditional(
                        new Equal(saved, new Constant(null)),
                        new Constant(null),
                        new New(listType, new NullForgiving(saved)))
                    : new New(listType, saved));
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
        new Invoke(
            new Member(
                new TypeCast(list, TypeReference.To(typeof(System.Collections.IList))),
                "Clear"));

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
        var hooks = SubscriptionHooksForAction(SubscriptionHooksForEntity(domain, entity), [action]);
        return ActionRequiresStateRollback(entity, action, hooks.Count > 0);
    }

    private static bool ActionRequiresStateRollback(
        Entity entity, Action action, bool hasActionHooks, INodeMetadataProvider? analysis = null) {
        // A hook dispatch bumps the aggregate event version and can fail at the handler, so it needs restore.
        if (hasActionHooks)
            return true;
        if (IsReadOnlyAction(action))
            return false;
        if (entity.Stages.Any(stage => stage.Policies.Count > 0))
            return true;
        if (analysis?.GetMetadata<ActionPostconditionMetadata>(action) is { } postcondition
            && postcondition.Postconditions.Any(condition => condition.Hoisted is null))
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
        var hooks = SubscriptionHooksForEntity(domain, entity);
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
        DomainExpression expression, Entity owner, Action? action, Domain domain, Node? subject = null,
        Func<Relationship, Node?>? navigationTarget = null) {
        subject ??= new ThisReference();
        var parameters = action?.Parameters ?? [];
        switch (expression) {
            case PropertyAccess access: {
                    var navigation = owner.Navigations.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, access.Name, StringComparison.Ordinal));
                    var parameter = parameters.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, access.Name, StringComparison.Ordinal));
                    if (navigation is not null)
                        return parameter is null ? NavigationTarget(navigation, subject, navigationTarget) : null;
                    if (parameter is not null && FindEntity(domain, parameter.Type.TypeName) is { } parameterEntity)
                        return ParameterTarget(parameter.Name, parameterEntity.Name);
                    return null;
                }
            case ParameterAccess access: {
                    var parameter = parameters.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, access.Name, StringComparison.Ordinal));
                    if (parameter is not null && FindEntity(domain, parameter.Type.TypeName) is { } parameterEntity)
                        return ParameterTarget(parameter.Name, parameterEntity.Name);
                    return null;
                }
            case RelationshipNavigation navigation:
                return ResolveNavigationPath(navigation, owner, action, domain, subject, navigationTarget);
            default:
                return null;
        }
    }

    private static EntityExpressionTarget? NavigationTarget(
        Relationship navigation, Node subject, Func<Relationship, Node?>? navigationTarget = null) {
        var expression = navigationTarget is null
            ? new Member(subject, ToPascalCase(navigation.Name))
            : navigationTarget(navigation);
        if (expression is null)
            return null;
        var isCollection = navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
        return new EntityExpressionTarget(
            isCollection ? $"coll:{navigation.Name}" : $"nav:{navigation.Name}",
            expression,
            navigation.Target.TypeName,
            IsCollection: isCollection,
            Nullable: !isCollection && !navigation.IsRequiredToOne());
    }

    private static EntityExpressionTarget ParameterTarget(string name, string entityName) =>
        new($"param:{name}", new Parameter(name), entityName, IsCollection: false, Nullable: true);

    private static EntityExpressionTarget? ResolveNavigationPath(
        RelationshipNavigation path, Entity owner, Action? action, Domain domain, Node subject,
        Func<Relationship, Node?>? navigationTarget = null) {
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
            current = navigationTarget is null
                ? new Member(subject, ToPascalCase(rootNavigation.Name))
                : navigationTarget(rootNavigation)
                    ?? throw new InvalidOperationException(
                        $"Cannot resolve rollback navigation '{rootNavigation.Name}' in a mapped create scope.");
            keyPrefix = "nav";
            segments = [rootNavigation.Name];
            mayBeNull = !rootNavigation.IsRequiredToOne();
        }
        else {
            var parameters = action?.Parameters ?? [];
            var parameter = parameters.FirstOrDefault(candidate =>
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

    /// <summary>A caller-supplied argument for a nested capture method's free action parameter.</summary>
    private sealed record RollbackArgumentBinding(
        string ParameterName, DomainExpression Expression, string? BinderName);

    /// <summary>A loop binder's target entity and, when the loop walks an owner navigation, the collection
    /// expression a loop-dependent entity argument can be captured across.</summary>
    private sealed record RollbackLoopBinder(
        Entity Entity, Relationship? Navigation, Node? CollectionExpression);

    /// <summary>The collection a loop iterates, used to widen a loop-dependent entity argument target.</summary>
    private sealed record LoopCollectionTarget(string Key, Node Expression, string EntityName);

    /// <summary>One invoke edge in an action's body that supplies arguments to an invoked action.</summary>
    private sealed record NestedInvocationEdge(
        string ActionName, Action? Action, string? BinderName, IReadOnlyList<PropertyBinding> Bindings);

    /// <summary>An action parameter a rollback plan's capture expressions depend on.</summary>
    private sealed record ActionPlanParameter(string Name, DomainTypeReference Type);

    private sealed record ActionWriteTarget(
        string Key,
        Node Expression,
        string EntityName,
        bool IsCollection,
        bool Nullable,
        IReadOnlyList<string> Slots,
        RollbackCaptureFilter Filter,
        ActionWritePlan? NestedPlan = null,
        IReadOnlyList<RollbackArgumentBinding>? NestedArguments = null);

    private sealed record ActionWritePlan(
        IReadOnlyList<string> SelfSlots,
        IReadOnlyList<ActionWriteTarget> Targets) {
        public IReadOnlyList<ActionPlanParameter> FreeParameters { get; init; } = [];
        public static ActionWritePlan SelfOnly(IReadOnlyList<string> slots) => new(slots, []);
    }

    private abstract record RollbackCaptureFilter;
    private sealed record AlwaysCaptureFilter : RollbackCaptureFilter {
        public static readonly AlwaysCaptureFilter Instance = new();
    }
    private sealed record StageCaptureFilter(string EntityName, string StageName) : RollbackCaptureFilter;
    private sealed record PolicyCaptureFilter(string PolicyName) : RollbackCaptureFilter;
    private sealed record WhereCaptureFilter(
        DomainExpression Expression, string BinderName, string EntityName) : RollbackCaptureFilter;
    private sealed record OrCaptureFilter(IReadOnlyList<RollbackCaptureFilter> Filters) : RollbackCaptureFilter;

    private sealed class TargetAccumulator(
        string key, Node expression, string entityName, bool isCollection, bool nullable,
        RollbackCaptureFilter filter) {
        public string Key { get; } = key;
        public Node Expression { get; } = expression;
        public string EntityName { get; } = entityName;
        public bool IsCollection { get; } = isCollection;
        public bool Nullable { get; } = nullable;
        public HashSet<string> Slots { get; } = new(StringComparer.Ordinal);
        public RollbackCaptureFilter Filter { get; set; } = filter;
        public List<ActionWritePlan> NestedPlans { get; } = [];
        public List<RollbackArgumentBinding> NestedArguments { get; } = [];

        public ActionWriteTarget Build() {
            ActionWritePlan? nestedPlan = null;
            if (NestedPlans.Count == 1 && SameSlots(NestedPlans[0]))
                nestedPlan = NestedPlans[0];
            else if (NestedPlans.Count > 0)
                nestedPlan = MergeWritePlans(NestedPlans);
            return new(
                Key,
                Expression,
                EntityName,
                IsCollection,
                Nullable,
                Slots.OrderBy(slot => slot, StringComparer.Ordinal).ToList(),
                Filter,
                nestedPlan,
                MergeNestedArgumentBindings(nestedPlan, NestedArguments));
        }

        private bool SameSlots(ActionWritePlan plan) =>
            plan.SelfSlots.Count == Slots.Count
            && plan.SelfSlots.All(Slots.Contains);
    }

    private static IReadOnlyList<RollbackArgumentBinding>? MergeNestedArgumentBindings(
        ActionWritePlan? nestedPlan, IReadOnlyList<RollbackArgumentBinding> bindings) {
        if (nestedPlan is null || nestedPlan.FreeParameters.Count == 0)
            return null;
        var byName = new Dictionary<string, RollbackArgumentBinding>(StringComparer.Ordinal);
        foreach (var binding in bindings) {
            if (!byName.TryGetValue(binding.ParameterName, out var existing)) {
                byName[binding.ParameterName] = binding;
                continue;
            }
            if (!string.Equals(
                    StructuralExpressionPrinter.PrintExpression(existing.Expression),
                    StructuralExpressionPrinter.PrintExpression(binding.Expression),
                    StringComparison.Ordinal)
                || !string.Equals(existing.BinderName, binding.BinderName, StringComparison.Ordinal)) {
                throw new InvalidOperationException(
                    $"Cannot emit action-state rollback: nested rollback target binds parameter "
                    + $"'{binding.ParameterName}' to conflicting arguments.");
            }
        }
        var ordered = new List<RollbackArgumentBinding>(nestedPlan.FreeParameters.Count);
        foreach (var parameter in nestedPlan.FreeParameters) {
            if (!byName.TryGetValue(parameter.Name, out var binding)) {
                throw new InvalidOperationException(
                    $"Cannot emit action-state rollback: nested rollback plan requires parameter "
                    + $"'{parameter.Name}' but no argument binding is available.");
            }
            ordered.Add(binding);
        }
        return ordered;
    }

    private sealed class ActionRollbackCatalog {
        private readonly Dictionary<string, Dictionary<string, ActionWritePlan>> _registered =
            new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ActionWritePlan>> _plans = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, int>> _indices = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Entity, string Action), ActionWritePlan> _actionPlans = [];
        private readonly Dictionary<(string Entity, string Relationship), ActionWritePlan> _createNavPlans = [];

        public ActionWritePlan? CreateNavPlan(string entityName, string relationshipName) =>
            _createNavPlans.TryGetValue((entityName, relationshipName), out var plan) ? plan : null;

        public void AddCreateNavPlan(string entityName, string relationshipName, ActionWritePlan plan) =>
            _createNavPlans[(entityName, relationshipName)] = plan;

        public RollbackPlanEnvironment Environment { get; }
        public ActionRollbackCatalog(RollbackPlanEnvironment environment) => Environment = environment;

        public ActionRollbackPlan? CreateRollbackPlan(
            Entity entity, Node subject, Domain domain, INodeMetadataProvider analysis) {
            var writePlan = Environment.CreateWritePlan(entity, subject);
            if (writePlan.Targets.Count == 0)
                return null;
            var plan = BuildActionRollbackPlan(entity, writePlan, domain, analysis, this, subject);
            return plan.Locals.Count == 0 ? null : plan;
        }

        public void AddActionPlan(string entityName, string actionName, ActionWritePlan plan) =>
            _actionPlans[(entityName, actionName)] = plan;

        public void RegisterPlan(string entityName, ActionWritePlan plan) {
            if (plan.SelfSlots.Count == 0 && plan.Targets.Count == 0)
                return;
            if (!_registered.TryGetValue(entityName, out var entityPlans))
                _registered[entityName] = entityPlans = new(StringComparer.Ordinal);
            entityPlans[PlanKey(plan)] = plan;
        }

        public void Seal() {
            foreach (var (entityName, entries) in _registered) {
                var plans = new List<ActionWritePlan>();
                var indices = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var key in entries.Keys.OrderBy(key => key, StringComparer.Ordinal)) {
                    indices[key] = plans.Count;
                    plans.Add(entries[key]);
                }
                _plans[entityName] = plans;
                _indices[entityName] = indices;
            }
        }

        public IReadOnlyList<ActionWritePlan> PlansFor(string entityName) =>
            _plans.TryGetValue(entityName, out var plans) ? plans : [];

        public int PlanIndex(string entityName, ActionWritePlan plan) {
            var key = PlanKey(plan);
            if (_indices.TryGetValue(entityName, out var indices) && indices.TryGetValue(key, out var index))
                return index;
            throw new InvalidOperationException(
                $"Missing action-state snapshot plan for entity '{entityName}' with slots [{string.Join(", ", plan.SelfSlots)}].");
        }

        public ActionWritePlan ActionPlan(string entityName, string actionName) {
            if (_actionPlans.TryGetValue((entityName, actionName), out var plan))
                return plan;
            throw new InvalidOperationException(
                $"Missing action-state rollback plan for action '{entityName}.{actionName}'.");
        }
    }

    private static string PlanKey(ActionWritePlan root) {
        // Iterative so a deep nested rollback plan cannot overflow the stack.
        var keys = new Dictionary<ActionWritePlan, string>(
            System.Collections.Generic.ReferenceEqualityComparer.Instance);
        var pending = new Stack<(ActionWritePlan Plan, bool Expanded)>();
        pending.Push((root, false));
        while (pending.Count > 0) {
            var (plan, expanded) = pending.Pop();
            if (keys.ContainsKey(plan))
                continue;
            if (!expanded) {
                pending.Push((plan, true));
                foreach (var target in plan.Targets) {
                    if (target.NestedPlan is { } nested && !keys.ContainsKey(nested))
                        pending.Push((nested, false));
                }
                continue;
            }
            keys[plan] = BuildPlanKey(plan, keys);
        }
        return keys[root];
    }

    private static string BuildPlanKey(
        ActionWritePlan plan, Dictionary<ActionWritePlan, string> keys) {
        var slots = plan.SelfSlots.Distinct(StringComparer.Ordinal)
            .OrderBy(slot => slot, StringComparer.Ordinal);
        var builder = new System.Text.StringBuilder(string.Join("\u001f", slots));
        if (plan.FreeParameters.Count > 0) {
            builder.Append('\u001c').Append(string.Join("\u001f",
                plan.FreeParameters
                    .OrderBy(parameter => parameter.Name, StringComparer.Ordinal)
                    .Select(parameter => parameter.Name + ":" + parameter.Type.TypeName)));
        }
        foreach (var target in plan.Targets) {
            var nested = target.NestedPlan;
            var nestedKey = nested is not null
                ? keys[nested]
                : string.Join("\u001f", target.Slots.Distinct(StringComparer.Ordinal)
                    .OrderBy(slot => slot, StringComparer.Ordinal));
            builder.Append("\u001e").Append(target.Key)
                .Append('\u001d').Append(target.EntityName)
                .Append('\u001d').Append(target.IsCollection ? '1' : '0')
                .Append('\u001d').Append(target.Nullable ? '1' : '0')
                .Append('\u001d').Append(FilterKey(target.Filter))
                .Append('\u001d').Append(nestedKey);
            if (target.NestedArguments is { Count: > 0 } arguments) {
                builder.Append('\u001b');
                foreach (var argument in arguments) {
                    builder.Append(argument.ParameterName)
                        .Append('=')
                        .Append(StructuralExpressionPrinter.PrintExpression(argument.Expression))
                        .Append('@')
                        .Append(argument.BinderName ?? "")
                        .Append('\u001f');
                }
            }
        }
        return builder.ToString();
    }

    private static string FilterKey(RollbackCaptureFilter filter) => filter switch {
        AlwaysCaptureFilter => "always",
        StageCaptureFilter stage => "stage:" + stage.EntityName + ":" + stage.StageName,
        PolicyCaptureFilter policy => "policy:" + policy.PolicyName,
        WhereCaptureFilter where => "where:" + where.EntityName + ":" + where.BinderName + ":" +
            StructuralExpressionPrinter.PrintExpression(where.Expression),
        OrCaptureFilter or => "or(" + string.Join("|", or.Filters.Select(FilterKey)) + ")",
        _ => filter.GetType().Name,
    };

    private static ActionWritePlan TargetPlan(ActionWriteTarget target) =>
        target.NestedPlan ?? ActionWritePlan.SelfOnly(target.Slots);

    private static ActionWritePlan MergeWritePlans(IEnumerable<ActionWritePlan> plans) {
        var self = new HashSet<string>(StringComparer.Ordinal);
        var freeParameters = new Dictionary<string, DomainTypeReference>(StringComparer.Ordinal);
        var targets = new Dictionary<string, TargetAccumulator>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var plan in plans) {
            self.UnionWith(plan.SelfSlots);
            foreach (var parameter in plan.FreeParameters) {
                if (freeParameters.TryGetValue(parameter.Name, out var existing)
                    && !string.Equals(existing.TypeName, parameter.Type.TypeName, StringComparison.Ordinal)) {
                    throw new InvalidOperationException(
                        $"Cannot emit action-state rollback: parameter '{parameter.Name}' has conflicting types.");
                }
                freeParameters[parameter.Name] = parameter.Type;
            }
            foreach (var target in plan.Targets) {
                if (!targets.TryGetValue(target.Key, out var accumulator)) {
                    accumulator = new TargetAccumulator(
                        target.Key, target.Expression, target.EntityName, target.IsCollection,
                        target.Nullable, target.Filter);
                    targets[target.Key] = accumulator;
                    order.Add(target.Key);
                }
                else {
                    accumulator.Filter = RollbackWriteCollector.MergeFilters(accumulator.Filter, target.Filter);
                }
                accumulator.Slots.UnionWith(target.Slots);
                if (target.NestedPlan is not null)
                    accumulator.NestedPlans.Add(target.NestedPlan);
                if (target.NestedArguments is not null)
                    accumulator.NestedArguments.AddRange(target.NestedArguments);
            }
        }
        var mergedTargets = new List<ActionWriteTarget>();
        foreach (var key in order)
            mergedTargets.Add(targets[key].Build());
        return new ActionWritePlan(
            self.OrderBy(slot => slot, StringComparer.Ordinal).ToList(),
            mergedTargets) {
            FreeParameters = freeParameters
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new ActionPlanParameter(pair.Key, pair.Value))
                .ToList(),
        };
    }

    private sealed class RollbackPlanEnvironment {
        private readonly Dictionary<string, Entity> _entities;
        private readonly Dictionary<string, List<SubscriptionInfo>> _targetSubs = new(StringComparer.Ordinal);
        private readonly Dictionary<SubscriptionDispatchPlanEntry, ActionWritePlan> _subscriptionPlans =
            new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        private readonly HashSet<SubscriptionDispatchPlanEntry> _computingSubscriptions =
            new(System.Collections.Generic.ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(string Entity, string Action), ActionPlanResult> _actionPlans = [];
        private Dictionary<(string Entity, string Action), ActionPlanResult>? _passPlans;
        private Dictionary<(string Entity, string Action), ActionPlanResult>? _previousPlans;
        private HashSet<(string Entity, string Action)>? _activeActionKeys;
        private bool _actionCycleCutUsed;

        public sealed record ActionPlanResult(ActionWritePlan Plan, IReadOnlySet<string> Stages);

        private sealed class ActionPlanPendingException((string Entity, string Action) key) : Exception {
            public (string Entity, string Action) Key { get; } = key;
        }

        public Domain Domain { get; }
        public INodeMetadataProvider Analysis { get; }

        public RollbackPlanEnvironment(Domain domain, INodeMetadataProvider analysis) {
            Domain = domain;
            Analysis = analysis;
            _entities = domain.Types.OfType<Entity>()
                .ToDictionary(entity => entity.Name, StringComparer.Ordinal);
            foreach (var entity in domain.Types.OfType<Entity>()) {
                var subList = new List<SubscriptionInfo>();
                var entityPlan = analysis.GetMetadata<SubscriptionDispatchPlanMetadata>(entity);
                if (entityPlan is null && (entity.Subscriptions.Count > 0
                    || entity.Stages.Any(stage => stage.Subscriptions.Count > 0))) {
                    throw new InvalidOperationException(
                        $"Subscription dispatch plan metadata is missing for entity '{entity.Name}'.");
                }
                if (entityPlan is not null)
                    CollectSubscriptionInfo(entityPlan, entity, null, _entities, subList, _targetSubs);
                foreach (var stage in entity.Stages) {
                    var stagePlan = analysis.GetMetadata<SubscriptionDispatchPlanMetadata>(stage);
                    if (stagePlan is null && stage.Subscriptions.Count > 0) {
                        throw new InvalidOperationException(
                            $"Subscription dispatch plan metadata is missing for stage '{stage.Name}' on entity '{entity.Name}'.");
                    }
                    if (stagePlan is not null)
                        CollectSubscriptionInfo(stagePlan, entity, stage.Name, _entities, subList, _targetSubs);
                }
            }
        }

        public Entity FindEntity(string name) =>
            _entities.TryGetValue(name, out var entity)
                ? entity
                : throw new InvalidOperationException($"Unknown entity '{name}' while planning action rollback.");

        public IReadOnlyList<SubscriptionInfo> TargetSubs(string entityName) =>
            _targetSubs.TryGetValue(entityName, out var subs) ? subs : [];

        public IReadOnlyList<SubscriptionInfo> SourceSubs(string entityName) {
            var seen = new HashSet<SubscriptionInfo>(System.Collections.Generic.ReferenceEqualityComparer.Instance);
            var result = new List<SubscriptionInfo>();
            foreach (var info in _targetSubs.Values.SelectMany(subs => subs)) {
                if (string.Equals(info.SourceEntity.Name, entityName, StringComparison.Ordinal) && seen.Add(info))
                    result.Add(info);
            }
            return result;
        }

        public ActionWritePlan CreateWritePlan(Entity entity, Node subject) {
            var collector = new RollbackWriteCollector(this, entity, captureRelatedTargets: true, subject);
            if (entity.InitialStage is { OnEntryEffects.Count: > 0 } initial)
                collector.CollectEffectList(initial.OnEntryEffects, action: null, binders: null);
            collector.CollectCreateFactoryTargets(entity);
            return collector.BuildPlan(includeSelf: false);
        }

        private static bool CreateNavHasParameter(CreateSlot slot, string filledName) =>
            slot.Kind != CreateSlotKind.Generated
            && !(slot is { IsSelfNavigation: true, Shape: not CreateSlotShape.Scalar })
            && !string.Equals(slot.Name, filledName, StringComparison.Ordinal)
            && slot.Shape != CreateSlotShape.Collection;

        public ActionWritePlan CreateNavWritePlan(Entity owner, Relationship rel, Entity target) {
            var collector = new RollbackWriteCollector(this, owner, captureRelatedTargets: true);
            if (IsNavigationEmitted(Analysis, owner, rel)) {
                var slot = rel.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany
                    ? "_" + DomainTypeMapping.ToCamelCase(ToPascalCase(rel.Name))
                    : ToPascalCase(rel.Name);
                collector.AddSelfSlot(slot);
            }
            var filledName = CreateInWiring.FilledNavigationName(Analysis, owner.Name, rel.Name) ?? "";
            var targetSlots = Analysis.GetStructure(target)?.CreateSlots ?? [];
            var bindings = new List<Poly.DomainModeling.Ontology.Effects.PropertyBinding>();
            var parameterProperties = new List<Property>();
            foreach (var slot in targetSlots) {
                var navigation = target.Navigations.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, slot.Name, StringComparison.Ordinal));
                if (navigation is null)
                    continue;
                if (string.Equals(slot.Name, filledName, StringComparison.Ordinal)) {
                    foreach (var info in SourceSubs(target.Name)) {
                        if (SubscriptionUsesRegistry(info, Analysis)
                            && string.Equals(info.Relationship.Name, filledName, StringComparison.Ordinal))
                            collector.AddSelfSlot(SubscriberRegistryFieldName(info));
                    }
                    continue;
                }
                if (!CreateNavHasParameter(slot, filledName))
                    continue;
                var camel = DomainTypeMapping.ToCamelCase(slot.Name);
                bindings.Add(new Poly.DomainModeling.Ontology.Effects.PropertyBinding(
                    slot.Name, new Poly.DomainModeling.Ontology.ParameterAccess(camel)));
                parameterProperties.Add(new Property(
                    camel, new Poly.DomainModeling.Ontology.DomainTypeReference(slot.Type.TypeName), []));
                if (slot.Shape != CreateSlotShape.Reference)
                    continue;
                var peer = FindEntity(navigation.Target.TypeName);
                var inverse = CreateInWiring.Inverse(target, navigation, peer);
                if (inverse is null || !IsNavigationEmitted(Analysis, peer, inverse))
                    continue;
                var inverseSlot = CreateInWiring.IsCollection(inverse)
                    ? "_" + DomainTypeMapping.ToCamelCase(ToPascalCase(inverse.Name))
                    : ToPascalCase(inverse.Name);
                collector.AddTarget(
                    "create-nav-param:" + slot.Name,
                    new Parameter(camel),
                    peer.Name,
                    isCollection: false,
                    nullable: slot.Kind != CreateSlotKind.Required,
                    [inverseSlot],
                    AlwaysCaptureFilter.Instance);
            }
            var syntheticAction = new Action(
                "CreateNav", Poly.DomainModeling.Ontology.Effects.InvocationResult.Void,
                parameterProperties, [], []);
            collector.CollectCreatedSubscriptions(target.Name, bindings, syntheticAction);
            if (target.InitialStage is { OnEntryEffects.Count: > 0 } initial) {
                var entryCollector = new RollbackWriteCollector(
                    this, target, captureRelatedTargets: true,
                    localSubscriberEntityName: owner.Name,
                    navigationTarget: navigation => {
                        if (string.Equals(navigation.Name, filledName, StringComparison.Ordinal))
                            return new ThisReference();
                        var slot = targetSlots.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, navigation.Name, StringComparison.Ordinal));
                        return slot is not null && CreateNavHasParameter(slot, filledName ?? "")
                            ? new Parameter(DomainTypeMapping.ToCamelCase(slot.Name))
                            : null;
                    });
                entryCollector.CollectEffectList(initial.OnEntryEffects, action: null, binders: null);
                collector.MergePlanTargets(entryCollector.BuildPlan(includeSelf: false));
            }
            if (target.InitialStage is { } initialStage) {
                foreach (var info in TargetSubs(target.Name)) {
                    if (!string.Equals(info.StageName, initialStage.Name, StringComparison.Ordinal)
                        || !string.Equals(info.SourceEntity.Name, owner.Name, StringComparison.Ordinal)
                        || !string.Equals(info.Relationship.Name, rel.Name, StringComparison.Ordinal))
                        continue;
                    collector.CollectSubscriptionTargets(info);
                }
            }
            return collector.BuildPlan();
        }

        public IReadOnlyList<Action> ActionsNamed(Entity entity, string actionName) {
            var actions = entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))
                .Where(action => string.Equals(action.Name, actionName, StringComparison.Ordinal))
                .ToList();
            if (actions.Count == 0)
                throw new InvalidOperationException(
                    $"Action '{entity.Name}.{actionName}' was not found while planning action rollback.");
            return actions;
        }

        /// <summary>
        /// Builds an action's rollback plan and every nested plan it depends on. Dependencies are resolved
        /// on an explicit stack so a long acyclic invoke chain does not recurse through the CLR stack. A cycle
        /// is cut at the back-edge to the ancestor plan's own slots; the planning pass repeats until every
        /// plan in the cycle is stable, so the cut keeps all state the ancestor subtree already captures.
        /// </summary>
        public ActionPlanResult ActionPlanFor(string entityName, string actionName) {
            var root = (Entity: entityName, Action: actionName);
            if (_actionPlans.TryGetValue(root, out var cached))
                return cached;
            var previous = new Dictionary<(string Entity, string Action), ActionPlanResult>();
            var savedPass = _passPlans;
            var savedPrevious = _previousPlans;
            var savedActive = _activeActionKeys;
            var savedCut = _actionCycleCutUsed;
            try {
                for (var pass = 0; ; pass++) {
                    if (pass > 0)
                        _subscriptionPlans.Clear();
                    var passPlans = new Dictionary<(string Entity, string Action), ActionPlanResult>();
                    var active = new List<(string Entity, string Action)> { root };
                    var activeSet = new HashSet<(string Entity, string Action)> { root };
                    _passPlans = passPlans;
                    _previousPlans = previous;
                    _activeActionKeys = activeSet;
                    _actionCycleCutUsed = false;
                    while (active.Count > 0) {
                        var key = active[^1];
                        try {
                            var entity = FindEntity(key.Entity);
                            var collector = new RollbackWriteCollector(this, entity, captureRelatedTargets: true);
                            collector.CollectActionByName(key.Action);
                            passPlans[key] = new ActionPlanResult(collector.BuildPlan(), collector.ReachedStages);
                            active.RemoveAt(active.Count - 1);
                            activeSet.Remove(key);
                        }
                        catch (ActionPlanPendingException pending) {
                            if (passPlans.ContainsKey(pending.Key) || _actionPlans.ContainsKey(pending.Key))
                                continue;
                            if (!activeSet.Add(pending.Key))
                                throw new InvalidOperationException(
                                    $"Recursive action rollback plan for action '{pending.Key.Entity}.{pending.Key.Action}'.");
                            active.Add(pending.Key);
                        }
                        catch {
                            active.Clear();
                            activeSet.Clear();
                            throw;
                        }
                    }
                    if (!_actionCycleCutUsed || PlansStable(passPlans, previous)) {
                        foreach (var pair in passPlans)
                            _actionPlans[pair.Key] = pair.Value;
                        return _actionPlans[root];
                    }
                    if (pass >= 64)
                        throw new InvalidOperationException(
                            $"Action rollback plan for '{root.Entity}.{root.Action}' did not converge.");
                    previous = passPlans;
                }
            }
            finally {
                _passPlans = savedPass;
                _previousPlans = savedPrevious;
                _activeActionKeys = savedActive;
                _actionCycleCutUsed = savedCut;
            }
        }

        private static bool PlansStable(
            Dictionary<(string Entity, string Action), ActionPlanResult> current,
            Dictionary<(string Entity, string Action), ActionPlanResult> previous) {
            if (current.Count != previous.Count)
                return false;
            foreach (var pair in current) {
                if (!previous.TryGetValue(pair.Key, out var prior))
                    return false;
                if (!string.Equals(
                        PlanKey(pair.Value.Plan), PlanKey(prior.Plan), StringComparison.Ordinal)
                    || !pair.Value.Stages.SetEquals(prior.Stages))
                    return false;
            }
            return true;
        }

        /// <summary>The cached pass or final plan, or a pending signal the planner frame resolves and retries on.</summary>
        public ActionPlanResult RequireActionPlan(string entityName, string actionName) {
            var key = (entityName, actionName);
            if (_passPlans is not null && _passPlans.TryGetValue(key, out var passPlan))
                return passPlan;
            if (_activeActionKeys is not null && _activeActionKeys.Contains(key)) {
                _actionCycleCutUsed = true;
                if (_previousPlans is not null && _previousPlans.TryGetValue(key, out var previous))
                    return new ActionPlanResult(
                        ActionWritePlan.SelfOnly(previous.Plan.SelfSlots), previous.Stages);
                return new ActionPlanResult(
                    ActionWritePlan.SelfOnly([]), new HashSet<string>(StringComparer.Ordinal));
            }
            if (_actionPlans.TryGetValue(key, out var cached))
                return cached;
            if (_passPlans is null)
                return ActionPlanFor(entityName, actionName);
            throw new ActionPlanPendingException(key);
        }

        public ActionPlanResult RequireActionPlans(string entityName, IReadOnlyList<string> actionNames) {
            var plans = new List<ActionWritePlan>();
            var stages = new HashSet<string>(StringComparer.Ordinal);
            foreach (var actionName in actionNames) {
                var result = RequireActionPlan(entityName, actionName);
                plans.Add(result.Plan);
                stages.UnionWith(result.Stages);
            }
            return new ActionPlanResult(MergeWritePlans(plans), stages);
        }

        public ActionWritePlan SubscriptionWritePlan(SubscriptionInfo info) {
            var entry = info.Subscription;
            if (_subscriptionPlans.TryGetValue(entry, out var cached))
                return cached;
            if (!_computingSubscriptions.Add(entry))
                return ActionWritePlan.SelfOnly([]);
            try {
                var collector = new RollbackWriteCollector(this, info.SourceEntity, captureRelatedTargets: true);
                collector.CollectEffectList(entry.Effects, action: null, binders: null);
                var plan = collector.BuildPlan();
                _subscriptionPlans[entry] = plan;
                return plan;
            }
            finally {
                _computingSubscriptions.Remove(entry);
            }
        }

        public IReadOnlySet<string> SubscriptionSelfSlots(SubscriptionInfo info) =>
            SubscriptionWritePlan(info).SelfSlots.ToHashSet(StringComparer.Ordinal);
    }

    private sealed class RollbackWriteCollector {
        private readonly RollbackPlanEnvironment _env;
        private readonly Entity _owner;
        private readonly bool _captureRelatedTargets;
        private readonly HashSet<string> _selfSlots = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TargetAccumulator> _targets = new(StringComparer.Ordinal);
        private readonly List<string> _targetOrder = [];
        private readonly HashSet<string> _visitedActions = new(StringComparer.Ordinal);
        private readonly HashSet<string> _visitedStageEffects = new(StringComparer.Ordinal);
        private readonly HashSet<string> _reachedStages = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DomainTypeReference> _freeParameters = new(StringComparer.Ordinal);
        private readonly HashSet<string> _activeCreatedEntryWrites;
        private readonly Stack<CollectWork> _work = new();

        private abstract record CollectWork;
        private sealed record ActionWork(string ActionName) : CollectWork;
        private sealed record EffectWork(
            Poly.DomainModeling.Ontology.Effect Effect, Action? Action,
            IReadOnlyDictionary<string, RollbackLoopBinder>? Binders) : CollectWork;
        private sealed record StageEffectsWork(
            string Kind, Stage Stage, IReadOnlyList<Poly.DomainModeling.Ontology.Effect> Effects,
            Action? Action) : CollectWork;
        private sealed record StageSubscribersWork(string StageName) : CollectWork;

        private readonly Node _subject;
        private readonly Func<Relationship, Node?>? _navigationTarget;
        private readonly string? _localSubscriberEntityName;

        public RollbackWriteCollector(
            RollbackPlanEnvironment env, Entity owner, bool captureRelatedTargets, Node? subject = null,
            Func<Relationship, Node?>? navigationTarget = null, string? localSubscriberEntityName = null,
            HashSet<string>? activeCreatedEntryWrites = null) {
            _env = env;
            _owner = owner;
            _captureRelatedTargets = captureRelatedTargets;
            _subject = subject ?? new ThisReference();
            _navigationTarget = navigationTarget;
            _localSubscriberEntityName = localSubscriberEntityName;
            _activeCreatedEntryWrites = activeCreatedEntryWrites ?? new HashSet<string>(StringComparer.Ordinal);
        }

        private Node? TargetExpression(Relationship navigation) =>
            _navigationTarget is null
                ? new Member(_subject, ToPascalCase(navigation.Name))
                : _navigationTarget(navigation);

        public void AddSelfSlot(string slot) => _selfSlots.Add(slot);

        public void MergePlanTargets(ActionWritePlan plan) => AddPlanTargets(plan);

        public void CollectSubscriptionTargets(SubscriptionInfo info) => AddSubscriptionHandlerSlots(info);

        public void CollectCreateFactoryTargets(Entity created) {
            var esm = _env.Analysis.GetStructure(created);
            if (esm is null)
                return;
            foreach (var slot in esm.CreateSlots) {
                var navigation = created.Navigations.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, slot.Name, StringComparison.Ordinal));
                if (navigation is null)
                    continue;
                var parameter = new Parameter(DomainTypeMapping.ToCamelCase(slot.Name));
                if (slot.Shape == CreateSlotShape.Reference) {
                    var peer = _env.FindEntity(navigation.Target.TypeName);
                    var inverse = CreateInWiring.Inverse(created, navigation, peer);
                    if (inverse is null || !IsNavigationEmitted(_env.Analysis, peer, inverse))
                        continue;
                    var inverseSlot = CreateInWiring.IsCollection(inverse)
                        ? "_" + DomainTypeMapping.ToCamelCase(ToPascalCase(inverse.Name))
                        : ToPascalCase(inverse.Name);
                    AddTarget(
                        "create-param:" + slot.Name,
                        parameter,
                        peer.Name,
                        isCollection: false,
                        nullable: slot.Kind != CreateSlotKind.Required,
                        [inverseSlot],
                        AlwaysCaptureFilter.Instance);
                }
                else if (slot.Shape == CreateSlotShape.Collection) {
                    if (!_env.Domain.Types.OfType<Entity>().Any(candidate =>
                            string.Equals(candidate.Name, slot.Type.TypeName, StringComparison.Ordinal)))
                        continue;
                    var element = _env.FindEntity(slot.Type.TypeName);
                    var inverse = CreateInWiring.Inverse(created, navigation, element);
                    if (inverse is null || CreateInWiring.IsCollection(inverse)
                        || !IsNavigationEmitted(_env.Analysis, element, inverse))
                        continue;
                    var inverseSlot = ToPascalCase(inverse.Name);
                    AddTarget(
                        "create-coll:" + slot.Name,
                        parameter,
                        element.Name,
                        isCollection: true,
                        nullable: slot.Kind != CreateSlotKind.Required,
                        [inverseSlot],
                        AlwaysCaptureFilter.Instance);
                }
            }
            foreach (var info in _env.SourceSubs(created.Name)) {
                if (!SubscriptionUsesRegistry(info, _env.Analysis))
                    continue;
                var relationship = info.Relationship;
                var isCollection = relationship.Cardinality is RelationshipCardinality.OneToMany
                    or RelationshipCardinality.ManyToMany;
                var expression = new Member(_subject, ToPascalCase(relationship.Name));
                AddTarget(
                    (isCollection ? "coll:" : "nav:") + relationship.Name,
                    expression,
                    info.TargetEntity.Name,
                    isCollection,
                    nullable: !isCollection && !relationship.IsRequiredToOne(),
                    [SubscriberRegistryFieldName(info)],
                    AlwaysCaptureFilter.Instance);
            }
        }

        public IReadOnlySet<string> SelfSlots => _selfSlots;
        public IReadOnlySet<string> ReachedStages => _reachedStages;

        private void AddFreeParameter(Property parameter) {
            if (_freeParameters.TryGetValue(parameter.Name, out var existing)) {
                if (!string.Equals(existing.TypeName, parameter.Type.TypeName, StringComparison.Ordinal)) {
                    throw new InvalidOperationException(
                        $"Cannot emit action-state rollback for entity '{_owner.Name}': parameter "
                        + $"'{parameter.Name}' has conflicting types across invoked actions.");
                }
                return;
            }
            _freeParameters[parameter.Name] = parameter.Type;
        }

        private void RecordNodeParameters(Node node, Action? action) {
            if (action is null || action.Parameters.Count == 0)
                return;
            var names = new HashSet<string>(StringComparer.Ordinal);
            CollectParameterNames(node, names);
            foreach (var parameter in action.Parameters) {
                if (names.Contains(parameter.Name))
                    AddFreeParameter(parameter);
            }
        }

        private void RecordExpressionParameters(
            DomainExpression expression, Action? action, string? binderName) {
            if (action is null || action.Parameters.Count == 0)
                return;
            var byName = action.Parameters.ToDictionary(parameter => parameter.Name, StringComparer.Ordinal);
            void Visit(DomainExpression current) {
                switch (current) {
                    case PropertyAccess access
                        when !string.Equals(access.Name, binderName, StringComparison.Ordinal)
                            && byName.TryGetValue(access.Name, out var property):
                        AddFreeParameter(property);
                        break;
                    case ParameterAccess access
                        when !string.Equals(access.Name, binderName, StringComparison.Ordinal)
                            && byName.TryGetValue(access.Name, out var property):
                        AddFreeParameter(property);
                        break;
                    case RelationshipNavigation navigation
                        when !string.Equals(navigation.RelationshipName, binderName, StringComparison.Ordinal)
                            && byName.TryGetValue(navigation.RelationshipName, out var property):
                        AddFreeParameter(property);
                        break;
                }
                foreach (var child in current.Children.OfType<DomainExpression>())
                    Visit(child);
            }
            Visit(expression);
        }

        private static bool ReferencesAnyBinder(DomainExpression expression, IEnumerable<string> binderNames) {
            var names = binderNames.ToHashSet(StringComparer.Ordinal);
            bool Visit(DomainExpression current) {
                var named = current switch {
                    PropertyAccess access => access.Name,
                    ParameterAccess access => access.Name,
                    RelationshipNavigation navigation => navigation.RelationshipName,
                    _ => null,
                };
                if (named is not null && names.Contains(named))
                    return true;
                return current.Children.OfType<DomainExpression>().Any(Visit);
            }
            return Visit(expression);
        }

        private static HashSet<string> LoopDependentParameterNames(
            IReadOnlyList<PropertyBinding> bindings,
            IReadOnlyDictionary<string, RollbackLoopBinder>? binders) {
            var result = new HashSet<string>(StringComparer.Ordinal);
            if (binders is not { Count: > 0 })
                return result;
            foreach (var binding in bindings) {
                if (ReferencesAnyBinder(binding.Expression, binders.Keys))
                    result.Add(binding.PropertyName);
            }
            return result;
        }

        private static Dictionary<string, LoopCollectionTarget> LoopDependentCollectionTargets(
            IReadOnlyList<PropertyBinding> bindings,
            IReadOnlyDictionary<string, RollbackLoopBinder>? binders) {
            var result = new Dictionary<string, LoopCollectionTarget>(StringComparer.Ordinal);
            if (binders is not { Count: > 0 })
                return result;
            foreach (var binding in bindings) {
                var binderName = DirectBinderReference(binding.Expression, binders.Keys);
                if (binderName is null)
                    continue;
                var binder = binders[binderName];
                if (binder.Navigation is null || binder.CollectionExpression is null)
                    continue;
                result[binding.PropertyName] = new LoopCollectionTarget(
                    "coll:" + binder.Navigation.Name,
                    binder.CollectionExpression,
                    binder.Entity.Name);
            }
            return result;
        }

        private static string? DirectBinderReference(
            DomainExpression expression, IEnumerable<string> binderNames) {
            var name = expression switch {
                PropertyAccess access => access.Name,
                ParameterAccess access => access.Name,
                RelationshipNavigation { TargetProperty: null } navigation => navigation.RelationshipName,
                _ => null,
            };
            if (name is null)
                return null;
            return binderNames.Contains(name, StringComparer.Ordinal) ? name : null;
        }

        private static bool ExpressionReferencesAnyParameter(
            DomainExpression expression, IReadOnlySet<string> parameterNames) {
            bool Visit(DomainExpression current) {
                var named = current switch {
                    PropertyAccess access => access.Name,
                    ParameterAccess access => access.Name,
                    RelationshipNavigation navigation => navigation.RelationshipName,
                    _ => null,
                };
                if (named is not null && parameterNames.Contains(named))
                    return true;
                return current.Children.OfType<DomainExpression>().Any(Visit);
            }
            return Visit(expression);
        }

        private static void CollectExpressionParameterNames(
            DomainExpression expression, ISet<string> into) {
            void Visit(DomainExpression current) {
                var named = current switch {
                    PropertyAccess access => access.Name,
                    ParameterAccess access => access.Name,
                    RelationshipNavigation navigation => navigation.RelationshipName,
                    _ => null,
                };
                if (named is not null)
                    into.Add(named);
                foreach (var child in current.Children.OfType<DomainExpression>())
                    Visit(child);
            }
            Visit(expression);
        }

        private static bool NodeReferencesParameter(Node node, IReadOnlySet<string> parameterNames) {
            if (node is Parameter parameter && parameterNames.Contains(parameter.Name))
                return true;
            return node.Children.Any(child => NodeReferencesParameter(child, parameterNames));
        }

        private static void CollectNodeParameterNames(Node node, ISet<string> into) {
            if (node is Parameter parameter) {
                into.Add(parameter.Name);
                return;
            }
            foreach (var child in node.Children)
                CollectNodeParameterNames(child, into);
        }

        private static void CollectFilterParameterNames(RollbackCaptureFilter filter, ISet<string> into) {
            switch (filter) {
                case WhereCaptureFilter where:
                    CollectExpressionParameterNames(where.Expression, into);
                    break;
                case OrCaptureFilter or:
                    foreach (var part in or.Filters)
                        CollectFilterParameterNames(part, into);
                    break;
            }
        }

        private static RollbackCaptureFilter WidenFilterForParameters(
            RollbackCaptureFilter filter, IReadOnlySet<string> parameterNames) {
            switch (filter) {
                case WhereCaptureFilter where
                    when ExpressionReferencesAnyParameter(where.Expression, parameterNames):
                    return AlwaysCaptureFilter.Instance;
                case OrCaptureFilter or: {
                        var parts = new List<RollbackCaptureFilter>();
                        foreach (var part in or.Filters) {
                            var widened = WidenFilterForParameters(part, parameterNames);
                            if (widened is AlwaysCaptureFilter)
                                return AlwaysCaptureFilter.Instance;
                            if (widened is OrCaptureFilter nested)
                                parts.AddRange(nested.Filters);
                            else
                                parts.Add(widened);
                        }
                        return parts.Count == 1 ? parts[0] : new OrCaptureFilter(parts);
                    }
                default:
                    return filter;
            }
        }

        /// <summary>
        /// Removes capture-filter dependencies on parameters whose value varies per loop iteration. A capture
        /// snapshot is taken once before the action body, so every such filter is widened to capture the whole
        /// collection; a loop-dependent target expression cannot be resolved to one target and fails closed.
        /// </summary>
        private static ActionWritePlan WidenLoopDependentPlan(
            ActionWritePlan plan,
            IReadOnlySet<string> loopDependentParameters,
            IReadOnlyDictionary<string, LoopCollectionTarget>? collectionTargets = null) {
            if (loopDependentParameters.Count == 0)
                return plan;
            var targets = new List<ActionWriteTarget>();
            foreach (var target in plan.Targets) {
                var filter = WidenFilterForParameters(target.Filter, loopDependentParameters);
                var nested = target.NestedPlan;
                var nestedArguments = target.NestedArguments;
                if (nested is not null) {
                    var nestedLoopDependent = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var parameter in nested.FreeParameters) {
                        var binding = nestedArguments?.FirstOrDefault(candidate =>
                            string.Equals(candidate.ParameterName, parameter.Name, StringComparison.Ordinal));
                        if (binding is null
                            || ExpressionReferencesAnyParameter(binding.Expression, loopDependentParameters)) {
                            nestedLoopDependent.Add(parameter.Name);
                        }
                    }
                    if (nestedLoopDependent.Count > 0) {
                        nested = WidenLoopDependentPlan(nested, nestedLoopDependent);
                        if (nestedArguments is not null) {
                            var remaining = nested.FreeParameters
                                .Select(parameter => parameter.Name)
                                .ToHashSet(StringComparer.Ordinal);
                            nestedArguments = nestedArguments
                                .Where(binding => remaining.Contains(binding.ParameterName))
                                .ToList();
                            if (nestedArguments.Count == 0)
                                nestedArguments = null;
                        }
                    }
                }
                if (NodeReferencesParameter(target.Expression, loopDependentParameters)) {
                    var parameterName = target.Expression is Parameter parameter
                        ? parameter.Name
                        : null;
                    if (parameterName is not null
                        && collectionTargets is not null
                        && collectionTargets.TryGetValue(parameterName, out var collection)
                        && string.Equals(collection.EntityName, target.EntityName, StringComparison.Ordinal)
                        && loopDependentParameters.Contains(parameterName)) {
                        targets.Add(target with {
                            Key = collection.Key,
                            Expression = collection.Expression,
                            IsCollection = true,
                            Nullable = false,
                            Filter = AlwaysCaptureFilter.Instance,
                            NestedPlan = nested,
                            NestedArguments = nestedArguments,
                        });
                        continue;
                    }
                    throw new InvalidOperationException(
                        $"Cannot emit action-state rollback: a rollback target expression depends on "
                        + "loop-dependent parameter state and cannot be captured soundly.");
                }
                targets.Add(target with {
                    Filter = filter,
                    NestedPlan = nested,
                    NestedArguments = nestedArguments,
                });
            }
            var referenced = new HashSet<string>(StringComparer.Ordinal);
            foreach (var target in targets) {
                CollectNodeParameterNames(target.Expression, referenced);
                CollectFilterParameterNames(target.Filter, referenced);
                if (target.NestedArguments is not { Count: > 0 } arguments)
                    continue;
                foreach (var argument in arguments)
                    CollectExpressionParameterNames(argument.Expression, referenced);
            }
            foreach (var parameter in loopDependentParameters) {
                if (referenced.Contains(parameter)) {
                    throw new InvalidOperationException(
                        $"Cannot emit action-state rollback: parameter '{parameter}' is bound to loop-dependent "
                        + "state and is still read by the rollback target plan.");
                }
            }
            return plan with {
                Targets = targets,
                FreeParameters = plan.FreeParameters
                    .Where(parameter => !loopDependentParameters.Contains(parameter.Name))
                    .ToList(),
            };
        }

        private List<RollbackArgumentBinding> BindNestedArguments(
            ActionWritePlan nestedPlan,
            IReadOnlyList<NestedInvocationEdge> edges) {
            var result = new List<RollbackArgumentBinding>();
            if (nestedPlan.FreeParameters.Count == 0)
                return result;
            foreach (var parameter in nestedPlan.FreeParameters) {
                RollbackArgumentBinding? chosen = null;
                Action? chosenAction = null;
                foreach (var edge in edges) {
                    foreach (var binding in edge.Bindings) {
                        if (!string.Equals(binding.PropertyName, parameter.Name, StringComparison.Ordinal))
                            continue;
                        var candidate = new RollbackArgumentBinding(
                            parameter.Name, binding.Expression, edge.BinderName);
                        if (chosen is not null) {
                            if (!string.Equals(
                                    StructuralExpressionPrinter.PrintExpression(chosen.Expression),
                                    StructuralExpressionPrinter.PrintExpression(candidate.Expression),
                                    StringComparison.Ordinal)
                                || !string.Equals(chosen.BinderName, candidate.BinderName, StringComparison.Ordinal)) {
                                throw new InvalidOperationException(
                                    $"Cannot emit action-state rollback for entity '{_owner.Name}': invoked parameter "
                                    + $"'{parameter.Name}' is bound to conflicting arguments in one action.");
                            }
                            continue;
                        }
                        chosen = candidate;
                        chosenAction = edge.Action;
                    }
                }
                if (chosen is null) {
                    throw new InvalidOperationException(
                        $"Cannot emit action-state rollback for entity '{_owner.Name}': no argument binding is "
                        + $"available for invoked parameter '{parameter.Name}'.");
                }
                RecordExpressionParameters(chosen.Expression, chosenAction, chosen.BinderName);
                result.Add(chosen);
            }
            return result;
        }

        private void AddPlanTargets(ActionWritePlan plan) {
            foreach (var target in plan.Targets) {
                AddTarget(
                    target.Key,
                    target.Expression,
                    target.EntityName,
                    target.IsCollection,
                    target.Nullable,
                    target.Slots,
                    target.Filter,
                    target.NestedPlan,
                    target.NestedArguments);
            }
        }

        private void AddSubscriptionHandlerSlots(SubscriptionInfo info) {
            var plan = _env.SubscriptionWritePlan(info);
            _selfSlots.UnionWith(plan.SelfSlots);
            AddPlanTargets(plan);
        }

        public void CollectActionByName(string actionName) {
            _work.Push(new ActionWork(actionName));
            DrainWork();
        }

        public void CollectEffectList(
            IReadOnlyList<Poly.DomainModeling.Ontology.Effect> effects,
            Action? action,
            IReadOnlyDictionary<string, RollbackLoopBinder>? binders) {
            PushEffects(effects, action, binders);
            DrainWork();
        }

        private void PushEffects(
            IReadOnlyList<Poly.DomainModeling.Ontology.Effect> effects,
            Action? action,
            IReadOnlyDictionary<string, RollbackLoopBinder>? binders) {
            for (var i = effects.Count - 1; i >= 0; i--)
                _work.Push(new EffectWork(effects[i], action, binders));
        }

        private void DrainWork() {
            while (_work.TryPop(out var work)) {
                switch (work) {
                    case ActionWork actionWork:
                        CollectAction(actionWork.ActionName);
                        break;
                    case EffectWork effectWork:
                        CollectEffect(effectWork.Effect, effectWork.Action, effectWork.Binders);
                        break;
                    case StageEffectsWork stageWork:
                        if (stageWork.Effects.Count == 0)
                            break;
                        if (!_visitedStageEffects.Add(
                                $"{_owner.Name}\u001f{stageWork.Kind}\u001f{stageWork.Stage.Name}"))
                            break;
                        PushEffects(stageWork.Effects, stageWork.Action, binders: null);
                        break;
                    case StageSubscribersWork subscribersWork:
                        CollectStageSubscribers(subscribersWork.StageName);
                        break;
                }
            }
        }

        private void CollectAction(string actionName) {
            var visitKey = _owner.Name + "\u001f" + actionName;
            if (!_visitedActions.Add(visitKey))
                return;
            var variants = _env.ActionsNamed(_owner, actionName);
            var hooks = SubscriptionHooksForAction(SubscriptionHooksForEntity(_env.Domain, _owner), variants);
            if (hooks.Count > 0)
                _selfSlots.Add(SubscriptionVersionNames.FieldName(_owner));
            var effects = new List<(Poly.DomainModeling.Ontology.Effect Effect, Action Variant)>();
            foreach (var variant in variants)
                foreach (var effect in variant.Effects)
                    effects.Add((effect, variant));
            for (var i = effects.Count - 1; i >= 0; i--)
                _work.Push(new EffectWork(effects[i].Effect, effects[i].Variant, Binders: null));
        }

        private void CollectEffect(
            Poly.DomainModeling.Ontology.Effect effect,
            Action? action,
            IReadOnlyDictionary<string, RollbackLoopBinder>? binders) {
            switch (effect) {
                case CompositeEffect composite:
                    PushEffects(composite.Effects, action, binders);
                    break;
                case ConditionalEffect conditional:
                    if (conditional.ElseEffects is { Count: > 0 } otherwise)
                        PushEffects(otherwise, action, binders);
                    PushEffects(conditional.ThenEffects, action, binders);
                    break;
                case AssignEffect assign:
                    CollectAssignedSlot(assign, action);
                    break;
                case StageTransitionEffect transition:
                    CollectStageTransition(transition.TargetStage.StageName, action);
                    break;
                case CreateEntityInstance create:
                    if (create.RelationshipName is { Length: > 0 } relationshipName) {
                        var relationship = _owner.Navigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, relationshipName, StringComparison.Ordinal))
                            ?? throw new InvalidOperationException(
                                $"Create on '{_owner.Name}' names unknown relationship '{relationshipName}'.");
                        AddRelationshipWrite(relationship);
                    }
                    if (_captureRelatedTargets) {
                        CollectCreatePeers(create.Type.TypeName, create.Initializers, action);
                        CollectCreatedSubscriptions(create.Type.TypeName, create.Initializers, action);
                    }
                    break;
                case CreateEntityInRelationshipEffect createIn: {
                        var relationship = _owner.Navigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, createIn.RelationshipName, StringComparison.Ordinal))
                            ?? throw new InvalidOperationException(
                                $"Create-in on '{_owner.Name}' names unknown relationship '{createIn.RelationshipName}'.");
                        AddRelationshipWrite(relationship);
                        var createdTarget = _env.FindEntity(relationship.Target.TypeName);
                        if (_captureRelatedTargets) {
                            CollectCreatePeers(relationship.Target.TypeName, createIn.Initializers, action);
                            CollectCreatedSubscriptions(relationship.Target.TypeName, createIn.Initializers, action);
                        }
                        CollectCreatedEntryWrites(createdTarget, relationship, createIn.Initializers, action);
                        if (createdTarget.InitialStage is { } initialStage) {
                            foreach (var info in _env.TargetSubs(createdTarget.Name)) {
                                if (!string.Equals(info.StageName, initialStage.Name, StringComparison.Ordinal)
                                    || !string.Equals(info.SourceEntity.Name, _owner.Name, StringComparison.Ordinal)
                                    || !string.Equals(info.Relationship.Name, relationship.Name, StringComparison.Ordinal))
                                    continue;
                                AddSubscriptionHandlerSlots(info);
                            }
                        }
                        break;
                    }
                case LinkEffect:
                    throw new InvalidOperationException(
                        $"Cannot emit action-state rollback for entity '{_owner.Name}': link can remove or reorder a collection and cannot be restored soundly.");
                case UnlinkEffect:
                    throw new InvalidOperationException(
                        $"Cannot emit action-state rollback for entity '{_owner.Name}': unlink can remove or reorder a collection and cannot be restored soundly.");
                case InvokeActionEffect invoke: {
                        if (_env.Analysis.GetMetadata<CrossDomainInvokeMetadata>(invoke) is not null)
                            break;
                        if (invoke.TargetRelationship is null) {
                            var selfPlanResult = _env.RequireActionPlan(_owner.Name, invoke.ActionName);
                            var selfPlan = selfPlanResult.Plan;
                            if (selfPlan.FreeParameters.Count == 0) {
                                _work.Push(new ActionWork(invoke.ActionName));
                                break;
                            }
                            var selfLoopDependent = LoopDependentParameterNames(invoke.ParameterBindings, binders);
                            var effectiveSelfPlan = WidenLoopDependentPlan(
                                selfPlan,
                                selfLoopDependent,
                                LoopDependentCollectionTargets(invoke.ParameterBindings, binders));
                            var selfArgs = BindNestedArguments(effectiveSelfPlan,
                                [new NestedInvocationEdge(invoke.ActionName, action, null, invoke.ParameterBindings)]);
                            AddTarget(
                                "self:" + invoke.ActionName,
                                _subject,
                                _owner.Name,
                                isCollection: false,
                                nullable: false,
                                effectiveSelfPlan.SelfSlots,
                                AlwaysCaptureFilter.Instance,
                                effectiveSelfPlan,
                                selfArgs,
                                action);
                            _reachedStages.UnionWith(selfPlanResult.Stages);
                            break;
                        }
                        if (binders is not null && binders.ContainsKey(invoke.TargetRelationship))
                            break;
                        var navigation = _owner.Navigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, invoke.TargetRelationship, StringComparison.Ordinal));
                        if (navigation is null) {
                            if (!_captureRelatedTargets)
                                break;
                            throw new InvalidOperationException(
                                $"Invoke on '{_owner.Name}' names unknown relationship '{invoke.TargetRelationship}'.");
                        }
                        var targetEntity = _env.FindEntity(navigation.Target.TypeName);
                        var targetPlan = _env.RequireActionPlan(targetEntity.Name, invoke.ActionName);
                        var target = targetPlan.Plan;
                        var targetLoopDependent = LoopDependentParameterNames(invoke.ParameterBindings, binders);
                        var effectiveTarget = WidenLoopDependentPlan(
                            target,
                            targetLoopDependent,
                            LoopDependentCollectionTargets(invoke.ParameterBindings, binders));
                        var targetArgs = BindNestedArguments(effectiveTarget,
                            [new NestedInvocationEdge(invoke.ActionName, action, null, invoke.ParameterBindings)]);
                        if (_captureRelatedTargets && (effectiveTarget.SelfSlots.Count > 0 || effectiveTarget.Targets.Count > 0)) {
                            var invocationTarget = TargetExpression(navigation);
                            if (invocationTarget is not null)
                                AddTarget(
                                    $"nav:{navigation.Name}",
                                    invocationTarget,
                                    targetEntity.Name,
                                    isCollection: false,
                                    nullable: !navigation.IsRequiredToOne(),
                                    effectiveTarget.SelfSlots,
                                    AlwaysCaptureFilter.Instance,
                                    effectiveTarget,
                                    targetArgs,
                                    action);
                        }
                        AddOwnerSubscriptionsTriggeredBy(targetEntity, targetPlan.Stages);
                        break;
                    }
                case ForEachInvokeEffect forEachInvoke: {
                        var navigation = _owner.Navigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, forEachInvoke.RelationshipName, StringComparison.Ordinal))
                            ?? throw new InvalidOperationException(
                                $"For-each invoke on '{_owner.Name}' names unknown relationship '{forEachInvoke.RelationshipName}'.");
                        var targetEntity = _env.FindEntity(navigation.Target.TypeName);
                        var targetPlan = _env.RequireActionPlan(targetEntity.Name, forEachInvoke.ActionName);
                        var target = targetPlan.Plan;
                        var targetArgs = BindNestedArguments(target,
                            [
                                new NestedInvocationEdge(
                                    forEachInvoke.ActionName, action, forEachInvoke.BinderName,
                                    forEachInvoke.ParameterBindings)
                            ]);
                        var filter = forEachInvoke.Predicate switch {
                            null => (RollbackCaptureFilter)AlwaysCaptureFilter.Instance,
                            ForEachStageMembership membership => new StageCaptureFilter(targetEntity.Name, membership.StageName),
                            ForEachNamedPolicy policy => new PolicyCaptureFilter(policy.PolicyName),
                            _ => throw new NotSupportedException(
                                $"Unsupported ForEachInvoke predicate '{forEachInvoke.Predicate.GetType().Name}'."),
                        };
                        if (_captureRelatedTargets && (target.SelfSlots.Count > 0 || target.Targets.Count > 0)) {
                            var loopTarget = TargetExpression(navigation);
                            if (loopTarget is not null)
                                AddTarget(
                                    $"coll:{navigation.Name}",
                                    loopTarget,
                                    targetEntity.Name,
                                    isCollection: true,
                                    nullable: false,
                                    target.SelfSlots,
                                    filter,
                                    target,
                                    targetArgs,
                                    action);
                        }
                        AddOwnerSubscriptionsTriggeredBy(targetEntity, targetPlan.Stages);
                        break;
                    }
                case ForEachEffect loop: {
                        var navigation = _owner.Navigations.FirstOrDefault(candidate =>
                            string.Equals(candidate.Name, loop.RelationshipName, StringComparison.Ordinal))
                            ?? throw new InvalidOperationException(
                                $"For-each on '{_owner.Name}' names unknown relationship '{loop.RelationshipName}'.");
                        var targetEntity = _env.FindEntity(navigation.Target.TypeName);
                        var invocations = new List<NestedInvocationEdge>();
                        CollectBinderInvocations(loop.Body, loop.BinderName, invocations, action);
                        if (invocations.Count > 0) {
                            var invokedActions = invocations.Select(edge => edge.ActionName)
                                .Distinct(StringComparer.Ordinal).ToList();
                            var targetPlanResult = _env.RequireActionPlans(targetEntity.Name, invokedActions);
                            var targetPlan = targetPlanResult.Plan;
                            var loopDependent = new HashSet<string>(StringComparer.Ordinal);
                            var collectionTargets = new Dictionary<string, LoopCollectionTarget>(StringComparer.Ordinal);
                            if (binders is { Count: > 0 }) {
                                foreach (var edge in invocations) {
                                    foreach (var binding in edge.Bindings) {
                                        if (ReferencesAnyBinder(binding.Expression, binders.Keys))
                                            loopDependent.Add(binding.PropertyName);
                                    }
                                    foreach (var pair in LoopDependentCollectionTargets(edge.Bindings, binders))
                                        collectionTargets[pair.Key] = pair.Value;
                                }
                            }
                            var effectiveTargetPlan = WidenLoopDependentPlan(
                                targetPlan, loopDependent, collectionTargets);
                            var targetArgs = BindNestedArguments(effectiveTargetPlan, invocations);
                            if (loop.Where is not null)
                                RecordExpressionParameters(loop.Where, action, loop.BinderName);
                            var filter = loop.Where is null
                                ? (RollbackCaptureFilter)AlwaysCaptureFilter.Instance
                                : new WhereCaptureFilter(loop.Where, loop.BinderName, targetEntity.Name);
                            if (_captureRelatedTargets && (effectiveTargetPlan.SelfSlots.Count > 0 || effectiveTargetPlan.Targets.Count > 0)) {
                                var loopTarget = TargetExpression(navigation);
                                if (loopTarget is not null)
                                    AddTarget(
                                        $"coll:{navigation.Name}",
                                        loopTarget,
                                        targetEntity.Name,
                                        isCollection: true,
                                        nullable: false,
                                        effectiveTargetPlan.SelfSlots,
                                        filter,
                                        effectiveTargetPlan,
                                        targetArgs,
                                        action);
                            }
                            AddOwnerSubscriptionsTriggeredBy(targetEntity, targetPlanResult.Stages);
                        }
                        var innerBinders = binders is null
                            ? new Dictionary<string, RollbackLoopBinder>(StringComparer.Ordinal)
                            : new Dictionary<string, RollbackLoopBinder>(binders, StringComparer.Ordinal);
                        innerBinders[loop.BinderName] = new RollbackLoopBinder(
                            targetEntity,
                            navigation,
                            TargetExpression(navigation));
                        PushEffects(loop.Body, action, innerBinders);
                        break;
                    }
                default:
                    throw new InvalidOperationException(
                        $"Unsupported effect '{effect.GetType().Name}' while planning action rollback for '{_owner.Name}'.");
            }
        }

        private void CollectAssignedSlot(AssignEffect assign, Action? action) {
            if (assign.Target is not PropertyAccess target) {
                throw new InvalidOperationException(
                    $"Assign target on '{_owner.Name}' is not a plain property and cannot be restored soundly.");
            }
            var property = _owner.Properties.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, target.Name, StringComparison.Ordinal));
            if (property is not null) {
                if (IsUnsupportedMutableCollectionShapeName(property.Type.TypeName)) {
                    throw new InvalidOperationException(
                        $"Cannot emit action-state rollback for entity '{_owner.Name}' property '{property.Name}': "
                        + "assigning a collection cannot be restored soundly.");
                }
                _selfSlots.Add(property.Name);
                return;
            }
            if (FindActorStampNavigation(_owner, _env.Domain, target.Name) is { } navigation) {
                CollectActorStampWrites(navigation);
                return;
            }
            if (string.Equals(target.Name, "CurrentStage", StringComparison.Ordinal) && _owner.Stages.Count > 0) {
                _selfSlots.Add("CurrentStage");
                return;
            }
            throw new InvalidOperationException(
                $"Assign target '{target.Name}' on entity '{_owner.Name}' cannot be restored soundly.");
        }

        /// <summary>
        /// An actor navigation stamp (#1504 D5) writes the source's stamp reference, the old and new
        /// actor rows' paired inverse, and for a singular inverse the prior source that pointed at the
        /// new actor. Capture all of them so a failed action restores the aggregate and both actor rows.
        /// </summary>
        private void CollectActorStampWrites(Relationship navigation) {
            var stampProperty = ToPascalCase(navigation.Name);
            _selfSlots.Add(stampProperty);
            var actorEntity = _env.FindEntity(navigation.Target.TypeName);
            var inverse = ActorStampFacts.Inverse(_owner, navigation, _env.Domain);
            if (inverse is null)
                return;
            var inverseIsCollection = CreateInWiring.IsCollection(inverse);
            var inverseSlot = inverseIsCollection
                ? "_" + DomainTypeMapping.ToCamelCase(ToPascalCase(inverse.Name))
                : ToPascalCase(inverse.Name);
            var actorParameter = new Parameter(ActorRuntimeNames.ActorParameter(actorEntity.Name));
            var oldActor = new Member(_subject, stampProperty);
            AddTarget(
                "stamp-new-actor:" + navigation.Name,
                actorParameter,
                actorEntity.Name,
                isCollection: false,
                nullable: true,
                [inverseSlot],
                AlwaysCaptureFilter.Instance);
            AddTarget(
                "stamp-old-actor:" + navigation.Name,
                oldActor,
                actorEntity.Name,
                isCollection: false,
                nullable: true,
                [inverseSlot],
                AlwaysCaptureFilter.Instance);
            if (inverseIsCollection)
                return;
            var inverseProperty = ToPascalCase(inverse.Name);
            Node priorSource = new Syntactic.Conditional(
                new Equal(actorParameter, new Constant(null)),
                new Constant(null),
                new Member(new NullForgiving(actorParameter), inverseProperty));
            AddTarget(
                "stamp-prior-source:" + navigation.Name,
                priorSource,
                _owner.Name,
                isCollection: false,
                nullable: true,
                [stampProperty],
                AlwaysCaptureFilter.Instance);
        }

        private static bool IsUnsupportedMutableCollectionShapeName(string typeName) =>
            typeName is "List" or "HashSet" or "IList" or "ICollection" or "ISet" or "Dictionary"
                or "System.Collections.Generic.List" or "System.Collections.Generic.HashSet"
                or "System.Collections.Generic.IList" or "System.Collections.Generic.ICollection"
                or "System.Collections.Generic.ISet" or "System.Collections.Generic.Dictionary";

        private void AddRelationshipWrite(Relationship navigation) {
            if (!IsNavigationEmitted(_env.Analysis, _owner, navigation))
                return;
            if (navigation.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany)
                _selfSlots.Add("_" + DomainTypeMapping.ToCamelCase(ToPascalCase(navigation.Name)));
            else
                _selfSlots.Add(ToPascalCase(navigation.Name));
        }

        private void CollectCreatePeers(
            string createdTypeName,
            IReadOnlyList<Poly.DomainModeling.Ontology.Effects.PropertyBinding> initializers,
            Action? action) {
            var created = _env.FindEntity(createdTypeName);
            foreach (var initializer in initializers) {
                var navigation = created.Navigations.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, initializer.PropertyName, StringComparison.Ordinal));
                if (navigation is null)
                    continue;
                var peer = _env.FindEntity(navigation.Target.TypeName);
                var inverse = CreateInWiring.Inverse(created, navigation, peer);
                if (inverse is null || !IsNavigationEmitted(_env.Analysis, peer, inverse))
                    continue;
                var isCollection = navigation.Cardinality is RelationshipCardinality.OneToMany
                    or RelationshipCardinality.ManyToMany;
                if (isCollection && CreateInWiring.IsCollection(inverse))
                    continue;
                var target = ResolveEntityExpression(
                    initializer.Expression, _owner, action, _env.Domain, _subject, _navigationTarget);
                if (target is null
                    || target.IsCollection != isCollection
                    || !string.Equals(target.EntityName, peer.Name, StringComparison.Ordinal))
                    continue;
                var slot = CreateInWiring.IsCollection(inverse)
                    ? "_" + DomainTypeMapping.ToCamelCase(ToPascalCase(inverse.Name))
                    : ToPascalCase(inverse.Name);
                AddTarget(
                    target.Key,
                    target.Expression,
                    peer.Name,
                    target.IsCollection,
                    target.Nullable,
                    [slot],
                    AlwaysCaptureFilter.Instance,
                    sourceAction: action);
            }
        }

        public void CollectCreatedSubscriptions(
            string createdTypeName,
            IReadOnlyList<Poly.DomainModeling.Ontology.Effects.PropertyBinding> initializers,
            Action? action) {
            var created = _env.FindEntity(createdTypeName);
            foreach (var info in _env.SourceSubs(created.Name)) {
                if (!SubscriptionUsesRegistry(info, _env.Analysis))
                    continue;
                var relationship = info.Relationship;
                var initializer = initializers.FirstOrDefault(binding =>
                    string.Equals(binding.PropertyName, relationship.Name, StringComparison.Ordinal));
                if (initializer is null)
                    continue;
                var target = ResolveEntityExpression(
                    initializer.Expression, _owner, action, _env.Domain, _subject, _navigationTarget);
                if (target is null
                    || !string.Equals(target.EntityName, info.TargetEntity.Name, StringComparison.Ordinal))
                    continue;
                AddTarget(
                    $"subreg:{info.TargetEntity.Name}:{relationship.Name}:{SubscriberRegistryFieldName(info)}",
                    target.Expression,
                    info.TargetEntity.Name,
                    target.IsCollection,
                    target.Nullable,
                    [SubscriberRegistryFieldName(info)],
                    AlwaysCaptureFilter.Instance,
                    sourceAction: action);
            }
        }

        private void CollectCreatedEntryWrites(
            Entity created,
            Relationship ownerNavigation,
            IReadOnlyList<Poly.DomainModeling.Ontology.Effects.PropertyBinding> initializers,
            Action? action) {
            if (created.InitialStage is not { OnEntryEffects.Count: > 0 } initial)
                return;
            var entryKey = $"{_owner.Name}\u001f{ownerNavigation.Name}\u001f{created.Name}";
            if (!_activeCreatedEntryWrites.Add(entryKey))
                return;
            try {
                var filled = CreateInWiring.FilledNavigation(_owner, ownerNavigation, created);
                var entryCollector = new RollbackWriteCollector(
                    _env, created, captureRelatedTargets: true,
                    localSubscriberEntityName: _owner.Name,
                    navigationTarget: navigation => {
                        if (filled is not null
                            && string.Equals(navigation.Name, filled.Name, StringComparison.Ordinal))
                            return new ThisReference();
                        var initializer = initializers.FirstOrDefault(binding =>
                            string.Equals(binding.PropertyName, navigation.Name, StringComparison.Ordinal));
                        if (initializer is null)
                            return null;
                        return ResolveEntityExpression(
                            initializer.Expression, _owner, action, _env.Domain, _subject, _navigationTarget)?.Expression;
                    },
                    activeCreatedEntryWrites: _activeCreatedEntryWrites);
                entryCollector.CollectEffectList(initial.OnEntryEffects, action: null, binders: null);
                var entryPlan = entryCollector.BuildPlan(includeSelf: false);
                foreach (var target in entryPlan.Targets) {
                    if (target.Expression is ThisReference
                        && string.Equals(target.EntityName, _owner.Name, StringComparison.Ordinal)) {
                        _selfSlots.UnionWith(target.Slots);
                        if (target.NestedPlan is { } nested)
                            AddPlanTargets(nested);
                        continue;
                    }
                    if (!_captureRelatedTargets)
                        continue;
                    AddTarget(
                        target.Key,
                        target.Expression,
                        target.EntityName,
                        target.IsCollection,
                        target.Nullable,
                        target.Slots,
                        target.Filter,
                        target.NestedPlan,
                        target.NestedArguments);
                }
            }
            finally {
                _activeCreatedEntryWrites.Remove(entryKey);
            }
        }

        private void CollectStageTransition(string stageName, Action? action) {
            if (_owner.Stages.Count > 0)
                _selfSlots.Add("CurrentStage");
            var esm = _env.Analysis.GetStructure(_owner);
            if (esm?.LifecyclePropertyName is { } lifecycle
                && _owner.Properties.Any(property => string.Equals(property.Name, lifecycle, StringComparison.Ordinal))) {
                _selfSlots.Add(lifecycle);
            }
            if (EffectHelpers.HasAutomaticTransitions(_owner))
                _selfSlots.Add("_automaticStageChain");
            _reachedStages.Add(stageName);
            var targetSubs = _env.TargetSubs(_owner.Name);
            var watched = targetSubs.Any(info =>
                string.Equals(info.StageName, stageName, StringComparison.Ordinal));
            if (watched) {
                _selfSlots.Add("_notifyDepth");
                var notifyStages = targetSubs.Select(info => info.StageName)
                    .ToHashSet(StringComparer.Ordinal);
                if (esm is not null && DefersCreationNotifications(_owner, esm, notifyStages)) {
                    _selfSlots.Add(PendingStageNotificationsFieldName);
                    _selfSlots.Add(DeferringStageNotificationsFieldName);
                }
            }

            _work.Push(new StageSubscribersWork(stageName));
            var targetStage = _owner.Stages.FirstOrDefault(stage =>
                string.Equals(stage.Name, stageName, StringComparison.Ordinal));
            for (var i = _owner.Stages.Count - 1; i >= 0; i--) {
                var sourceStage = _owner.Stages[i];
                _work.Push(new StageEffectsWork(
                    "exit", sourceStage, sourceStage.OnExitEffects, action));
            }
            if (targetStage is not null)
                _work.Push(new StageEffectsWork(
                    "entry", targetStage, targetStage.OnEntryEffects, action));
        }

        private void CollectStageSubscribers(string stageName) {
            foreach (var info in _env.TargetSubs(_owner.Name).Where(info =>
                         string.Equals(info.StageName, stageName, StringComparison.Ordinal))) {
                var plan = _env.SubscriptionWritePlan(info);
                if (info.SourceEntity.Name == _owner.Name) {
                    _selfSlots.UnionWith(plan.SelfSlots);
                    AddPlanTargets(plan);
                    continue;
                }
                if (_localSubscriberEntityName is not null
                    && string.Equals(info.SourceEntity.Name, _localSubscriberEntityName, StringComparison.Ordinal)) {
                    AddTarget(
                        "self:" + info.SourceEntity.Name,
                        new ThisReference(),
                        info.SourceEntity.Name,
                        isCollection: false,
                        nullable: false,
                        plan.SelfSlots,
                        AlwaysCaptureFilter.Instance,
                        plan);
                    continue;
                }
                if (!_captureRelatedTargets || (plan.SelfSlots.Count == 0 && plan.Targets.Count == 0))
                    continue;
                var inverse = SubscriptionInverse(info.SourceEntity, info.Relationship, _owner, _env.Analysis);
                if (inverse is not null) {
                    var isCollection = inverse.Cardinality is RelationshipCardinality.OneToMany
                        or RelationshipCardinality.ManyToMany;
                    var subscriberTarget = TargetExpression(inverse);
                    if (subscriberTarget is not null)
                        AddTarget(
                            (isCollection ? "coll:" : "nav:") + inverse.Name,
                            subscriberTarget,
                            info.SourceEntity.Name,
                            isCollection,
                            nullable: !isCollection && !inverse.IsRequiredToOne(),
                            plan.SelfSlots,
                            AlwaysCaptureFilter.Instance,
                            plan);
                }
                else {
                    var fieldName = SubscriberRegistryFieldName(info);
                    AddTarget(
                        "reg:" + fieldName,
                        new Member(_subject, fieldName),
                        info.SourceEntity.Name,
                        isCollection: true,
                        nullable: true,
                        plan.SelfSlots,
                        AlwaysCaptureFilter.Instance,
                        plan);
                }
            }
        }

        private void AddOwnerSubscriptionsTriggeredBy(Entity targetEntity, IReadOnlySet<string> stages) {
            if (stages.Count == 0)
                return;
            foreach (var info in _env.TargetSubs(targetEntity.Name)) {
                if (!string.Equals(info.SourceEntity.Name, _owner.Name, StringComparison.Ordinal))
                    continue;
                if (!stages.Contains(info.StageName))
                    continue;
                AddSubscriptionHandlerSlots(info);
            }
        }

        public void AddTarget(
            string key,
            Node expression,
            string entityName,
            bool isCollection,
            bool nullable,
            IEnumerable<string> slots,
            RollbackCaptureFilter filter,
            ActionWritePlan? nestedPlan = null,
            IReadOnlyList<RollbackArgumentBinding>? nestedArguments = null,
            Action? sourceAction = null) {
            RecordNodeParameters(expression, sourceAction);
            if (!_targets.TryGetValue(key, out var target)) {
                target = new TargetAccumulator(key, expression, entityName, isCollection, nullable, filter);
                _targets[key] = target;
                _targetOrder.Add(key);
            }
            else {
                if (!string.Equals(target.EntityName, entityName, StringComparison.Ordinal)
                    || target.IsCollection != isCollection)
                    throw new InvalidOperationException(
                        $"Rollback target '{key}' on '{_owner.Name}' resolved inconsistently.");
                target.Filter = MergeFilters(target.Filter, filter);
            }
            target.Slots.UnionWith(slots);
            if (nestedPlan is not null)
                target.NestedPlans.Add(nestedPlan);
            if (nestedArguments is { Count: > 0 })
                target.NestedArguments.AddRange(nestedArguments);
        }

        internal static RollbackCaptureFilter MergeFilters(
            RollbackCaptureFilter left, RollbackCaptureFilter right) {
            if (left is AlwaysCaptureFilter || right is AlwaysCaptureFilter)
                return AlwaysCaptureFilter.Instance;
            var filters = new List<RollbackCaptureFilter>();
            AddFilterParts(left, filters);
            AddFilterParts(right, filters);
            var distinct = new List<RollbackCaptureFilter>();
            foreach (var filter in filters) {
                if (!distinct.Contains(filter))
                    distinct.Add(filter);
            }
            return distinct.Count == 1 ? distinct[0] : new OrCaptureFilter(distinct);
        }

        private static void AddFilterParts(
            RollbackCaptureFilter filter, List<RollbackCaptureFilter> into) {
            if (filter is OrCaptureFilter or) {
                foreach (var part in or.Filters)
                    AddFilterParts(part, into);
            }
            else {
                into.Add(filter);
            }
        }

        private static void CollectBinderInvocations(
            IReadOnlyList<Poly.DomainModeling.Ontology.Effect> effects,
            string binderName,
            List<NestedInvocationEdge> into,
            Action? action) {
            foreach (var effect in effects) {
                switch (effect) {
                    case InvokeActionEffect invoke
                        when string.Equals(invoke.TargetRelationship, binderName, StringComparison.Ordinal):
                        into.Add(new NestedInvocationEdge(
                            invoke.ActionName, action, binderName, invoke.ParameterBindings));
                        break;
                    case CompositeEffect composite:
                        CollectBinderInvocations(composite.Effects, binderName, into, action);
                        break;
                    case ConditionalEffect conditional:
                        CollectBinderInvocations(conditional.ThenEffects, binderName, into, action);
                        if (conditional.ElseEffects is { Count: > 0 } otherwise)
                            CollectBinderInvocations(otherwise, binderName, into, action);
                        break;
                    case ForEachEffect loop:
                        CollectBinderInvocations(loop.Body, binderName, into, action);
                        break;
                }
            }
        }

        public ActionWritePlan BuildPlan(bool includeSelf = true) {
            var self = includeSelf
                ? _selfSlots.OrderBy(slot => slot, StringComparer.Ordinal).ToList()
                : [];
            var targets = new List<ActionWriteTarget>();
            foreach (var key in _targetOrder)
                targets.Add(_targets[key].Build());
            var plan = new ActionWritePlan(self, targets) {
                FreeParameters = _freeParameters
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new ActionPlanParameter(pair.Key, pair.Value))
                    .ToList(),
            };
            return NormalizeRollbackPlan(plan, _owner, _env);
        }

        private static ActionWritePlan NormalizeRollbackPlan(
            ActionWritePlan plan, Entity owner, RollbackPlanEnvironment env) {
            var writtenNames = new HashSet<string>(StringComparer.Ordinal);
            var stageWrites = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            CollectRollbackWrites(plan, owner, env, "root", writtenNames, stageWrites);
            return NormalizeRollbackPlan(plan, owner, env, "root", writtenNames, stageWrites);
        }

        private static void AddWrittenSlot(ISet<string> names, string slot) {
            names.Add(slot);
            if (slot.StartsWith("_", StringComparison.Ordinal) && slot.Length > 1)
                names.Add(slot[1..]);
        }

        private static void RecordStageWrite(
            Dictionary<string, HashSet<string>> stageWrites, string entityName, string path) {
            if (!stageWrites.TryGetValue(entityName, out var paths))
                stageWrites[entityName] = paths = new HashSet<string>(StringComparer.Ordinal);
            paths.Add(path);
        }

        private static void CollectRollbackWrites(
            ActionWritePlan plan,
            Entity owner,
            RollbackPlanEnvironment env,
            string path,
            ISet<string> writtenNames,
            Dictionary<string, HashSet<string>> stageWrites) {
            foreach (var slot in plan.SelfSlots) {
                AddWrittenSlot(writtenNames, slot);
                if (string.Equals(slot, "CurrentStage", StringComparison.Ordinal))
                    RecordStageWrite(stageWrites, owner.Name, path);
            }
            for (var i = 0; i < plan.Targets.Count; i++) {
                var target = plan.Targets[i];
                var targetPath = path + "." + i;
                if (target.NestedPlan is { } nested) {
                    CollectRollbackWrites(
                        nested, env.FindEntity(target.EntityName), env, targetPath, writtenNames, stageWrites);
                    continue;
                }
                foreach (var slot in target.Slots) {
                    AddWrittenSlot(writtenNames, slot);
                    if (string.Equals(slot, "CurrentStage", StringComparison.Ordinal))
                        RecordStageWrite(stageWrites, target.EntityName, targetPath);
                }
            }
        }

        private static bool StageFilterIsSafe(
            string entityName,
            string allowedPath,
            IReadOnlyDictionary<string, HashSet<string>> stageWrites) {
            if (!stageWrites.TryGetValue(entityName, out var paths))
                return true;
            return paths.All(path => string.Equals(path, allowedPath, StringComparison.Ordinal));
        }

        private static RollbackCaptureFilter NormalizeFilter(
            RollbackCaptureFilter filter,
            string allowedPath,
            IReadOnlySet<string> writtenNames,
            IReadOnlyDictionary<string, HashSet<string>> stageWrites) {
            switch (filter) {
                case AlwaysCaptureFilter:
                    return filter;
                case PolicyCaptureFilter:
                    // A policy can read mutable candidate or owner state; snapshot the whole collection.
                    return AlwaysCaptureFilter.Instance;
                case StageCaptureFilter stage:
                    return StageFilterIsSafe(stage.EntityName, allowedPath, stageWrites)
                        ? filter
                        : AlwaysCaptureFilter.Instance;
                case WhereCaptureFilter where: {
                        var names = new HashSet<string>(StringComparer.Ordinal);
                        CollectExpressionParameterNames(where.Expression, names);
                        return names.Any(writtenNames.Contains) ? AlwaysCaptureFilter.Instance : filter;
                    }
                case OrCaptureFilter or: {
                        var parts = new List<RollbackCaptureFilter>();
                        foreach (var part in or.Filters) {
                            var normalized = NormalizeFilter(part, allowedPath, writtenNames, stageWrites);
                            if (normalized is AlwaysCaptureFilter)
                                return AlwaysCaptureFilter.Instance;
                            if (normalized is OrCaptureFilter nested)
                                parts.AddRange(nested.Filters);
                            else
                                parts.Add(normalized);
                        }
                        return parts.Count == 1 ? parts[0] : new OrCaptureFilter(parts);
                    }
                default:
                    throw new InvalidOperationException(
                        $"Unsupported rollback capture filter '{filter.GetType().Name}'.");
            }
        }

        private static ActionWritePlan NormalizeRollbackPlan(
            ActionWritePlan plan,
            Entity owner,
            RollbackPlanEnvironment env,
            string path,
            IReadOnlySet<string> writtenNames,
            IReadOnlyDictionary<string, HashSet<string>> stageWrites) {
            var targets = new List<ActionWriteTarget>();
            for (var i = 0; i < plan.Targets.Count; i++) {
                var target = plan.Targets[i];
                var targetPath = path + "." + i;
                var filter = NormalizeFilter(target.Filter, targetPath, writtenNames, stageWrites);
                var nested = target.NestedPlan is { } nestedPlan
                    ? NormalizeRollbackPlan(
                        nestedPlan,
                        env.FindEntity(target.EntityName),
                        env,
                        targetPath,
                        writtenNames,
                        stageWrites)
                    : null;
                targets.Add(target with { Filter = filter, NestedPlan = nested });
            }
            return plan with { Targets = targets };
        }
    }

    private static ActionRollbackCatalog BuildActionRollbackCatalog(
        Domain domain, INodeMetadataProvider analysis) {
        var env = new RollbackPlanEnvironment(domain, analysis);
        var catalog = new ActionRollbackCatalog(env);
        foreach (var entity in domain.Types.OfType<Entity>()) {
            var variants = entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions)).ToList();
            foreach (var group in variants.GroupBy(action => action.Name, StringComparer.Ordinal)) {
                var groupVariants = group.ToList();
                if (!ActionGroupRequiresStateRollback(entity, groupVariants, domain, analysis))
                    continue;
                var plan = env.ActionPlanFor(entity.Name, group.Key).Plan;
                catalog.AddActionPlan(entity.Name, group.Key, plan);
                catalog.RegisterPlan(entity.Name, ActionWritePlan.SelfOnly(plan.SelfSlots));
                foreach (var target in plan.Targets)
                    RegisterTargetPlan(catalog, target);
            }
            var createPlan = env.CreateWritePlan(entity, new Variable("__created"));
            foreach (var target in createPlan.Targets)
                RegisterTargetPlan(catalog, target);
            foreach (var rel in entity.Navigations) {
                if (!EffectHelpers.CreatesIn(entity, rel.Name))
                    continue;
                var targetEntity = domain.Types.OfType<Entity>().FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, rel.Target.TypeName, StringComparison.Ordinal));
                if (targetEntity is null)
                    continue;
                var navPlan = env.CreateNavWritePlan(entity, rel, targetEntity);
                if (navPlan.SelfSlots.Count == 0 && navPlan.Targets.Count == 0)
                    continue;
                catalog.AddCreateNavPlan(entity.Name, rel.Name, navPlan);
                catalog.RegisterPlan(entity.Name, ActionWritePlan.SelfOnly(navPlan.SelfSlots));
                foreach (var target in navPlan.Targets)
                    RegisterTargetPlan(catalog, target);
            }
        }
        catalog.Seal();
        return catalog;
    }

    private static void RegisterTargetPlan(ActionRollbackCatalog catalog, ActionWriteTarget target) {
        var pending = new Stack<ActionWriteTarget>();
        pending.Push(target);
        while (pending.Count > 0) {
            var current = pending.Pop();
            var plan = TargetPlan(current);
            catalog.RegisterPlan(current.EntityName, plan);
            foreach (var nested in plan.Targets)
                pending.Push(nested);
        }
    }

    private static bool ActionGroupRequiresStateRollback(
        Entity entity, IReadOnlyList<Action> variants, Domain domain, INodeMetadataProvider analysis) {
        var hooks = SubscriptionHooksForAction(SubscriptionHooksForEntity(domain, entity), variants);
        return variants.Any(variant => ActionRequiresStateRollback(entity, variant, hooks.Count > 0, analysis));
    }

    private sealed record RollbackFilterCondition(
        Node Condition, List<Node> Prelude, List<Variable> Locals);

    private static RollbackFilterCondition BuildCaptureFilterCondition(
        RollbackCaptureFilter filter,
        Variable candidate,
        Entity owner,
        Entity target,
        IReadOnlyList<ActionPlanParameter> freeParameters,
        Domain domain,
        INodeMetadataProvider analysis,
        Node? subject = null) {
        subject ??= new ThisReference();
        switch (filter) {
            case AlwaysCaptureFilter:
                return new RollbackFilterCondition(new Constant(true), [], []);
            case StageCaptureFilter stage: {
                    var enumName = analysis.GetStructure(target)?.StageEnumTypeName
                        ?? StageEnumName.Of(analysis.GetStructure(target), target.Name);
                    return new RollbackFilterCondition(
                        new Equal(
                            new Member(candidate, "CurrentStage"),
                            new Member(new NamedTypeReference(enumName), stage.StageName)),
                        [], []);
                }
            case PolicyCaptureFilter policy:
                return new RollbackFilterCondition(
                    new Invoke(new Member(candidate, policy.PolicyName)), [], []);
            case WhereCaptureFilter where: {
                    var parameters = new Dictionary<string, Node>(StringComparer.Ordinal) {
                        [where.BinderName] = candidate,
                    };
                    var actionParameterNames = freeParameters
                        .Select(parameter => parameter.Name)
                        .ToHashSet(StringComparer.Ordinal);
                    var context = new LoweringContext(
                        subject,
                        analysis,
                        domain,
                        Parameters: parameters,
                        ActionParameterNames: actionParameterNames,
                        EnumPropertyNames: GetEnumPropertyNames(owner, domain, analysis),
                        PropertyTypeResolver: EffectLoweringPass.BuildPropertyTypeResolver(owner, domain, analysis),
                        SourceEntityName: owner.Name) {
                        ParameterEntityTypes = BuildRollbackParameterEntityTypes(
                            freeParameters, where.BinderName, target.Name, domain),
                    };
                    var lowered = new DomainExpressionLoweringPass(context)
                        .LowerCondition(where.Expression, subject);
                    return new RollbackFilterCondition(
                        lowered.Value,
                        [.. lowered.Statements],
                        [.. lowered.Variables]);
                }
            case OrCaptureFilter or: {
                    var prelude = new List<Node>();
                    var locals = new List<Variable>();
                    Node? condition = null;
                    foreach (var part in or.Filters) {
                        var lowered = BuildCaptureFilterCondition(
                            part, candidate, owner, target, freeParameters, domain, analysis, subject);
                        prelude.AddRange(lowered.Prelude);
                        locals.AddRange(lowered.Locals);
                        condition = condition is null
                            ? lowered.Condition
                            : new Syntactic.Or(condition, lowered.Condition);
                    }
                    return new RollbackFilterCondition(
                        condition ?? new Constant(true), prelude, locals);
                }
            default:
                throw new InvalidOperationException(
                    $"Unsupported rollback capture filter '{filter.GetType().Name}'.");
        }
    }

    /// <summary>
    /// Builds the selective capture/restore statements for an action wrapper. Only the slots the action's
    /// transitive effects can write are captured: scalars assigned, collections appended, list counts for
    /// append-only restore, and related targets the action invokes or notifies. Guard-rejected calls capture
    /// nothing because validation runs before these statements.
    /// </summary>
    private static ActionRollbackPlan BuildActionRollbackPlan(
        Entity entity,
        IReadOnlyList<Action> actions,
        Domain domain,
        INodeMetadataProvider analysis,
        ActionRollbackCatalog catalog) =>
        BuildActionRollbackPlan(entity, catalog.ActionPlan(entity.Name, actions[0].Name), domain, analysis, catalog);

    private static ActionRollbackPlan BuildActionRollbackPlan(
        Entity entity,
        ActionWritePlan writePlan,
        Domain domain,
        INodeMetadataProvider analysis,
        ActionRollbackCatalog catalog,
        Node? subject = null) {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(catalog);
        subject ??= new ThisReference();
        var locals = new List<Node>();
        var capture = new List<Node>();
        var restore = new List<Node>();
        var index = 0;

        int selfPlanIndex = -1;
        Variable? thisState = null;
        if (writePlan.SelfSlots.Count > 0) {
            selfPlanIndex = catalog.PlanIndex(entity.Name, ActionWritePlan.SelfOnly(writePlan.SelfSlots));
            thisState = new Variable("__savedThisState");
            locals.Add(thisState);
            capture.Add(new Assignment(
                thisState,
                new Invoke(new Member(subject, ActionStateCaptureMethodName(selfPlanIndex)))));
        }

        foreach (var target in writePlan.Targets) {
            var id = index++;
            var planIndex = catalog.PlanIndex(target.EntityName, TargetPlan(target));
            var snapshotType = new NamedTypeReference(ActionStateTypeName(target.EntityName, planIndex));
            if (!target.IsCollection) {
                var targetVar = new Variable($"__savedTarget{id}");
                var stateVar = new Variable($"__savedTargetState{id}") {
                    DeclaredType = snapshotType,
                };
                locals.Add(targetVar);
                locals.Add(stateVar);
                capture.Add(new Assignment(targetVar, target.Expression));
                if (target.Nullable)
                    capture.Add(new Assignment(stateVar, new NullForgiving(new Default(snapshotType))));
                var nestedArgs = LowerNestedRollbackArguments(
                    target, candidate: null, entity, writePlan.FreeParameters, domain, analysis, subject);
                locals.AddRange(nestedArgs.Locals);
                var captureInvoke = new Assignment(stateVar,
                    new Invoke(new Member(targetVar, ActionStateCaptureMethodName(planIndex)),
                        [.. nestedArgs.Values]));
                var restoreInvoke = new Invoke(
                    new Member(targetVar, ActionStateRestoreMethodName(planIndex)), stateVar);
                if (target.Nullable) {
                    capture.Add(new IfStatement(
                        new NotEqual(targetVar, new Constant(null)),
                        new Block([.. nestedArgs.Prelude, captureInvoke])));
                    restore.Add(new IfStatement(
                        new NotEqual(targetVar, new Constant(null)),
                        new Block([restoreInvoke])));
                }
                else {
                    capture.AddRange(nestedArgs.Prelude);
                    capture.Add(captureInvoke);
                    restore.Add(restoreInvoke);
                }
                continue;
            }

            var elementType = new NamedTypeReference(target.EntityName);
            var targetsArrayType = new CollectionTypeReference(elementType, CollectionKind.Array);
            var statesArrayType = new CollectionTypeReference(snapshotType, CollectionKind.Array);
            var targetsVar = new Variable($"__savedTargets{id}") { DeclaredType = targetsArrayType };
            var statesVar = new Variable($"__savedTargetStates{id}") { DeclaredType = statesArrayType };
            var countVar = new Variable($"__savedCount{id}") { DeclaredType = TypeReference.To(typeof(int)) };
            var restoreIndex = new Variable($"__restoreIndex{id}") { DeclaredType = TypeReference.To(typeof(int)) };
            var collectionVar = new Variable($"__savedCollection{id}");
            locals.Add(collectionVar);
            locals.Add(targetsVar);
            locals.Add(statesVar);
            locals.Add(countVar);
            locals.Add(restoreIndex);
            capture.Add(new Assignment(collectionVar, target.Expression));
            capture.Add(new Assignment(countVar, new Constant(0)));
            Node CountExpression() => target.Nullable
                ? new Syntactic.Conditional(
                    new Equal(collectionVar, new Constant(null)),
                    new Constant(0),
                    new Member(collectionVar, "Count"))
                : new Member(collectionVar, "Count");
            capture.Add(new Assignment(targetsVar, new NewArray(elementType, CountExpression())));
            capture.Add(new Assignment(statesVar, new NewArray(snapshotType, CountExpression())));

            var candidate = new Variable($"__savedTarget{id}");
            var filter = BuildCaptureFilterCondition(
                target.Filter, candidate,
                entity, envEntity(domain, target.EntityName), writePlan.FreeParameters, domain, analysis, subject);
            var loopNodes = new List<Node>();
            var loopLocals = new List<Variable>();
            if (target.Filter is not AlwaysCaptureFilter) {
                loopNodes.AddRange(filter.Prelude);
                loopLocals.AddRange(filter.Locals);
                loopNodes.Add(new IfStatement(
                    new Syntactic.Not(filter.Condition),
                    new Block([new ContinueStatement()])));
            }
            var collectionArgs = LowerNestedRollbackArguments(
                target, candidate, entity, writePlan.FreeParameters, domain, analysis, subject);
            loopNodes.AddRange(collectionArgs.Prelude);
            loopLocals.AddRange(collectionArgs.Locals);
            loopNodes.Add(new Assignment(
                new IndexAccess(targetsVar, countVar), candidate));
            loopNodes.Add(new Assignment(
                new IndexAccess(statesVar, countVar),
                new Invoke(new Member(candidate, ActionStateCaptureMethodName(planIndex)),
                    [.. collectionArgs.Values])));
            loopNodes.Add(new Assignment(countVar, new Syntactic.Add(countVar, new Constant(1))));
            var loop = new ForEachLoop(candidate, collectionVar, new Block(loopNodes, loopLocals));

            if (target.Nullable) {
                capture.Add(new IfStatement(
                    new NotEqual(collectionVar, new Constant(null)),
                    new Block([loop])));
            }
            else {
                capture.Add(loop);
            }

            restore.Add(new Assignment(restoreIndex, new Constant(0)));
            restore.Add(new WhileLoop(
                new LessThan(restoreIndex, countVar),
                new Block([
                    new Invoke(
                        new Member(
                            new IndexAccess(targetsVar, restoreIndex), ActionStateRestoreMethodName(planIndex)),
                        new IndexAccess(statesVar, restoreIndex)),
                    new Assignment(restoreIndex, new Syntactic.Add(restoreIndex, new Constant(1)))
                ])));
        }

        if (thisState is not null) {
            restore.Add(new Invoke(
                new Member(subject, ActionStateRestoreMethodName(selfPlanIndex)), thisState));
        }
        return new ActionRollbackPlan(locals, capture, restore);
    }

    private static Entity envEntity(Domain domain, string entityName) =>
        domain.Types.OfType<Entity>().FirstOrDefault(entity =>
            string.Equals(entity.Name, entityName, StringComparison.Ordinal))
        ?? throw new InvalidOperationException($"Unknown rollback target entity '{entityName}'.");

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
