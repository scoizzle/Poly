using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Interpretation;

using AccessModifier = Poly.Introspection.AccessModifier;
using Syntactic = Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// Create: the static Create factory, create-in factory methods, and create-time constraint guards.
public sealed partial class DomainModuleLowering {
    /// <summary>
    /// Generates a <c>Create{NavName}(args)</c> method on the source entity
    /// that constructs the target entity, adds it to the collection field,
    /// and wires subscription registration.
    ///
    /// The method parameters correspond to the target entity's constructor
    /// parameters (regular properties + singular nav properties), minus
    /// the back-reference to the source entity which is auto-wired as <c>this</c>.
    ///
    /// For DSL <c>create in loans { book: book }</c> with no extra wiring, this produces:
    /// <code>
    /// internal DomainResult&lt;Loan&gt; CreateLoans(Book book, string status, ...);
    /// </code>
    /// returning the target factory result directly. When post-create linking or
    /// notifications are needed, the child result is checked, wired, then returned as-is.
    /// </summary>
    private static void AddCreateSingularNavMethod(
        Entity entity,
        Relationship rel,
        Domain domain,
        List<SubscriptionInfo>? subscriberSubs,
        List<MethodDefinitionNode> methods,
        INodeMetadataProvider metadata,
        ActionRollbackCatalog? rollbackCatalog = null) =>
        AddCreateNavMethod(entity, rel, domain, subscriberSubs, fieldName: null, methods, metadata, rollbackCatalog);

    private static void AddCreateNavMethod(
        Entity entity,
        Relationship rel,
        Domain domain,
        List<SubscriptionInfo>? subscriberSubs,
        string? fieldName,
        List<MethodDefinitionNode> methods,
        INodeMetadataProvider metadata,
        ActionRollbackCatalog? rollbackCatalog = null) {
        ArgumentNullException.ThrowIfNull(metadata);

        var pascalName = ToPascalCase(rel.Name);
        var sourceNavEmitted = IsNavigationEmitted(metadata, entity, rel);
        var relIsCollection = rel.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;
        var targetTypeName = rel.Target.TypeName;
        var targetType = new NamedTypeReference(targetTypeName);
        var lookup = metadata.GetTypeLookup(domain)
            ?? throw new InvalidOperationException(
                "Domain catalog type lookup is required for CreateNav export.");
        if (!lookup.Types.TryGetValue(targetTypeName, out var resolvedType)
            || resolvedType is not Entity targetEntity)
            return;

        var methodName = $"Create{pascalName}";
        var navRollbackWritePlan = rollbackCatalog?.CreateNavPlan(entity.Name, rel.Name);
        var navRollback = navRollbackWritePlan is not null
            ? BuildActionRollbackPlan(entity, navRollbackWritePlan, domain, metadata, rollbackCatalog!)
            : null;
        if (navRollback is { Locals.Count: 0 })
            navRollback = null;
        var targetHasActionState = CreateSlotsOf(targetEntity, metadata)
            .Any(slot => slot.Kind == CreateSlotKind.ActionInitialized);
        var targetFactory = targetHasActionState ? ActionStateCreateMethodName : "Create";
        var targetBody = targetFactory;

        // One argument per target Create slot, in the target's slot order (the
        // published CreateSlots). Every slot the caller supplies is a `T? x = default`
        // parameter of this method, so omitting one passes null and the target's
        // Create decides: Required fails, Defaulted takes its default.
        var methodParams = new List<Parameter>();
        var createArgs = new List<Node>();

        // The navigation `create in` fills with the source (the published
        // CreateInFilledNavigation fact): wired with `this`, excluded from the factory
        // signature. Self-relationship slots are filled here too.
        var filledName = CreateInWiring.FilledNavigationName(metadata, entity.Name, rel.Name);

        foreach (var slot in OrderedCreateSlots(CreateSlotsOf(targetEntity, metadata))) {
            if (slot.Kind == CreateSlotKind.Generated)
                continue;
            if (slot is { IsSelfNavigation: true, Shape: not CreateSlotShape.Scalar }) {
                // Self-rel slot. A self collection (including `rel` when it is a
                // collection) starts empty; a singular self-nav wires `this` only as
                // the peer of a collection create-in (the fact); every other self singular is null.
                if (slot.Shape == CreateSlotShape.Collection) {
                    createArgs.Add(new New(
                        new NamedTypeReference("List",
                            TypeArguments: [new NamedTypeReference(slot.Type.TypeName)])));
                    continue;
                }
                createArgs.Add(string.Equals(slot.Name, filledName, StringComparison.Ordinal)
                    ? new ThisReference()
                    : TypedNull(slot.Type.TypeName));
                continue;
            }

            if (string.Equals(slot.Name, filledName, StringComparison.Ordinal)) {
                createArgs.Add(new ThisReference());
                continue;
            }

            if (slot.Shape == CreateSlotShape.Collection) {
                // Collection nav: the CreateNav factory starts every child with an empty collection.
                createArgs.Add(new New(
                    new NamedTypeReference("List",
                        TypeArguments: [new NamedTypeReference(slot.Type.TypeName)])));
                continue;
            }

            // Same node in the signature and the Create call. A second untyped
            // Parameter does not resolve, so the VM cannot tell scalar from reference.
            var param = CreateSlotParameter(slot, domain, metadata);
            methodParams.Add(param);
            createArgs.Add(param);
        }

        var bodyNodes = new List<Node>();
        var localResult = new Variable($"__{DomainTypeMapping.ToCamelCase(targetTypeName)}Result");
        var local = new Variable($"__{DomainTypeMapping.ToCamelCase(targetTypeName)}");
        var locals = new List<Node> { localResult, local };
        var createResultType = new NamedTypeReference("DomainResult", TypeArguments: [targetType]);

        bodyNodes.Add(new Assignment(localResult,
            new Invoke(
                new Member(targetType, targetBody),
                [.. createArgs])));

        bodyNodes.Add(new IfStatement(
            new Syntactic.Not(
                new Member(localResult, "IsSuccess")),
            new Block([
                FailureLowering.Propagate(createResultType, localResult)
            ])));

        bodyNodes.Add(new Assignment(local, new Member(localResult, "Value")));

        // Target.Create already Attaches via singular nav args (including auto-wired
        // `this` back-ref): peer collections + WhenEach* registries. Do not duplicate
        // _field.Add / Register* / peer Attach when Create wired this collection. Use the
        // factory's own pairing rule (CreateInWiring.Inverse), so an ambiguous pair skips
        // both the factory attach and this Add, never one of them.
        var filledNav = filledName is null
            ? null
            : targetEntity.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, filledName, StringComparison.Ordinal));
        var filledSlotPresent = filledName is not null
            && CreateSlotsOf(targetEntity, metadata).Any(slot =>
                slot.Shape == CreateSlotShape.Reference
                && string.Equals(slot.Name, filledName, StringComparison.Ordinal));
        var wiredInverse = filledNav is null
            ? null
            : CreateInWiring.Inverse(targetEntity, filledNav, entity);
        var createWiredThisCollection = fieldName is not null
            && filledSlotPresent
            && wiredInverse is not null
            && string.Equals(wiredInverse.Name, rel.Name, StringComparison.Ordinal)
            && IsNavigationEmitted(metadata, entity, wiredInverse);

        var hasPostCreateWiring = false;
        if (!createWiredThisCollection) {
            if (fieldName is not null) {
                hasPostCreateWiring = true;
                bodyNodes.Add(new Invoke(
                    new Member(
                        new Member(new ThisReference(), fieldName), "Add"),
                    [local]));
                // A collection create-in over a two-collection (many-to-many) pair wires the child's
                // inverse collection too, so notify-time resolution and EF see the same graph (#1556/#560).
                var inverseCollection = FindInverseCollectionInfo(targetEntity, entity.Name, rel).Unique;
                if (inverseCollection is not null && IsNavigationEmitted(metadata, targetEntity, inverseCollection)) {
                    hasPostCreateWiring = true;
                    var attachCall = new Invoke(
                        new Member(local, $"Attach{ToPascalCase(inverseCollection.Name)}"),
                        [new ThisReference()]);
                    if (AttachReturnsResult(inverseCollection, entity.Name, domain, metadata)) {
                        var attach = new Variable("__attach");
                        locals.Add(attach);
                        bodyNodes.Add(new Assignment(attach, attachCall));
                        bodyNodes.Add(new IfStatement(
                            new Syntactic.Not(new Member(attach, "IsSuccess")),
                            new Block([FailureLowering.Propagate(createResultType, attach)])));
                    }
                    else {
                        bodyNodes.Add(attachCall);
                    }
                }
            }
            else {
                if (!relIsCollection && sourceNavEmitted) {
                    hasPostCreateWiring = true;
                    bodyNodes.Add(new Assignment(
                        new Member(new ThisReference(), pascalName),
                        local));
                }

                // A singular create-in links `this` into the target's paired collection
                // (e.g. local.AttachItems(this)); ambiguous/no pair is a no-op. The attach returns a
                // result (an owned part may name another owner, #585), so a refusal fails the create-in.
                var inverse = FindInverseCollectionInfo(targetEntity, entity.Name, rel).Unique;
                if (inverse is not null && IsNavigationEmitted(metadata, targetEntity, inverse)) {
                    hasPostCreateWiring = true;
                    var attachCall = new Invoke(
                        new Member(local, $"Attach{ToPascalCase(inverse.Name)}"),
                        [new ThisReference()]);
                    if (AttachReturnsResult(inverse, entity.Name, domain, metadata)) {
                        var attach = new Variable("__attach");
                        locals.Add(attach);
                        bodyNodes.Add(new Assignment(attach, attachCall));
                        bodyNodes.Add(new IfStatement(
                            new Syntactic.Not(new Member(attach, "IsSuccess")),
                            new Block([FailureLowering.Propagate(createResultType, attach)])));
                    }
                    else {
                        bodyNodes.Add(attachCall);
                    }
                }
            }

            // Subscription registration when Create did not Attach this relation.
            if (subscriberSubs is { Count: > 0 }) {
                foreach (var info in subscriberSubs
                    .Where(i => SubscriptionUsesRegistry(i, metadata)
                        && string.Equals(i.Relationship.Name, rel.Name, StringComparison.Ordinal))
                    .GroupBy(s => s.StageName)
                    .Select(g => g.First())) {
                    hasPostCreateWiring = true;
                    bodyNodes.Add(new Invoke(
                        new Member(
                            local,
                            SubscriberRegisterMethodName(info)),
                        [new ThisReference()]));
                }
            }
        }

        // A create-in lands the child in its initial stage. When a subscription watches
        // that stage, no transition occurs, so no previousStage notify runs. One call
        // here covers both wired and unwired cases.
        Variable? notifyResult = null;
        if (metadata.GetStructure(targetEntity)?.HasStages == true) {
            var initialStage = targetEntity.InitialStage!.Name;
            if (subscriberSubs is { Count: > 0 }
                && subscriberSubs.Any(i =>
                    string.Equals(i.Relationship.Name, rel.Name, StringComparison.Ordinal)
                    && string.Equals(i.StageName, initialStage, StringComparison.Ordinal))) {
                var needsPrevious = StageGroupNeedsPrevious(targetEntity, initialStage, domain);
                // A handler failure fails the create-in: the dispatcher returns it, this method returns it
                // as its own result with no caller prefix (the child's failure above is passed the same way).
                // `__notify` is reserved; FreshLocal moves it off the instance local if the target is named Notify.
                notifyResult = FreshLocal("__notify", [localResult, local]);
                locals.Add(notifyResult);
                hasPostCreateWiring = true;
                bodyNodes.Add(new Assignment(notifyResult, new Invoke(
                    new Member(local, $"Notify{initialStage}Subscribers"),
                    needsPrevious ? [new Constant(null)] : [])));
                bodyNodes.Add(new IfStatement(
                    new Syntactic.Not(new Member(notifyResult, "IsSuccess")),
                    new Block([FailureLowering.Propagate(createResultType, notifyResult)])));
            }

            // #630: the child's initial entry ran before this collection link and these registrations, so the
            // transitions it raised were recorded on the child instead of delivered. Replay them now, in entry
            // order, after the initial stage's own notification (the child entered it first). This relationship
            // is one this create-in registers, so the target wrote its record and its replay
            // (DefersCreationNotifications).
            if (metadata.GetStructure(targetEntity) is { HasStages: true }
                && targetEntity.InitialStage is { OnEntryEffects.Count: > 0 }
                && subscriberSubs is { Count: > 0 }
                && subscriberSubs.Any(i => string.Equals(i.Relationship.Name, rel.Name, StringComparison.Ordinal))) {
                if (notifyResult is null) {
                    notifyResult = new Variable("__notify");
                    locals.Add(notifyResult);
                }
                hasPostCreateWiring = true;
                bodyNodes.Add(new Assignment(notifyResult, new Invoke(
                    new Member(local, ReplayStageNotificationsMethodName))));
                bodyNodes.Add(new IfStatement(
                    new Syntactic.Not(new Member(notifyResult, "IsSuccess")),
                    new Block([FailureLowering.Propagate(createResultType, notifyResult)])));
            }
        }

        // With no wiring beyond the child factory call, return its result directly:
        // internal DomainResult<T> Create{Nav}(...) => Target.Create(...);
        if (!hasPostCreateWiring) {
            AddScopedActionMethods(methods, methodName,
                createResultType,
                methodParams,
                new Block([new Return(new Invoke(new Member(targetType, targetBody), [.. createArgs]))]),
                AccessModifier.Internal,
                rollback: navRollback);
            return;
        }

        // After linking/notifying succeeded, the child factory's result is still the success carrying the child.
        bodyNodes.Add(new Return(localResult));

        // Scoped like an action (L-04b): a bare call whose child handler fails after the child joined this collection
        // rolls the child back out.
        AddScopedActionMethods(methods, methodName,
            createResultType,
            methodParams,
            new Block(bodyNodes, locals),
            AccessModifier.Internal,
            rollback: navRollback);
    }

    /// <summary>
    /// Public parameters of <c>Create{Nav}</c>: the target's create slots the method
    /// asks the caller for, in slot order. Self-navigations, the auto-wired peer and
    /// collections are filled inside the method.
    /// </summary>
    internal static List<CreateSlot> CreateNavParameters(
        Entity source, string relationshipName, Entity target, INodeMetadataProvider analysis) {
        var slots = new List<CreateSlot>();
        var filledName = CreateInWiring.FilledNavigationName(analysis, source.Name, relationshipName);
        foreach (var slot in OrderedCreateSlots(CreateSlotsOf(target, analysis))) {
            if (slot.Kind == CreateSlotKind.Generated)
                continue;
            if (slot is { IsSelfNavigation: true, Shape: not CreateSlotShape.Scalar })
                continue;
            if (string.Equals(slot.Name, filledName, StringComparison.Ordinal))
                continue;
            if (slot.Shape == CreateSlotShape.Collection)
                continue;
            slots.Add(slot);
        }
        return slots;
    }

    /// <summary>
    /// The entity's published <see cref="EntityStructureMetadata.CreateSlots"/>. A missing
    /// bag is a lowering fault: it throws rather than recomputing the signature.
    /// </summary>
    internal static IReadOnlyList<CreateSlot> CreateSlotsOf(Entity entity, INodeMetadataProvider analysis) =>
        RequireStructure(entity, analysis).CreateSlots;

    /// <summary>
    /// Create factory parameters and their positional call arguments: every required slot precedes the
    /// optional/defaulted ones (C# optional parameters must trail), preserving declaration order within each group.
    /// </summary>
    internal static IReadOnlyList<CreateSlot> OrderedCreateSlots(IEnumerable<CreateSlot> slots) =>
        [.. slots.OrderBy(slot => slot.Kind == CreateSlotKind.Required ? 0 : 1)];

    /// <summary>
    /// The published structure bag for <paramref name="entity"/>. A missing bag is a
    /// lowering fault: it throws rather than recomputing requiredness or entry assignment.
    /// </summary>
    internal static EntityStructureMetadata RequireStructure(
        Entity entity,
        INodeMetadataProvider analysis) =>
        analysis.GetStructure(entity)
        ?? throw new InvalidOperationException(
            $"EntityStructureMetadata is required for lowering entity '{entity.Name}'; analysis published none.");

    /// <summary>
    /// The value type a slot holds once its guard and default have run: the property's
    /// mapped type, a navigation's target type, or <c>IEnumerable&lt;T&gt;</c> for a collection.
    /// </summary>
    private static Node SlotValueType(CreateSlot slot, Domain domain, INodeMetadataProvider metadata) =>
        slot.Shape == CreateSlotShape.Collection
            ? new NamedTypeReference("IEnumerable", TypeArguments: [new NamedTypeReference(slot.Type.TypeName)])
            : MapDomainTypeRef(slot.Type, domain, metadata);

    /// <summary>A <c>Create</c> (or <c>Create{Nav}</c>) parameter: a required slot is non-nullable with no
    /// default (where no default exists); an optional or defaulted slot stays <c>T? x = default</c>.</summary>
    internal static Parameter CreateSlotParameter(CreateSlot slot, Domain domain, INodeMetadataProvider metadata) {
        var type = SlotValueType(slot, domain, metadata);
        if (slot.Kind == CreateSlotKind.Required)
            return new(DomainTypeMapping.ToCamelCase(slot.Name), type);
        return new(DomainTypeMapping.ToCamelCase(slot.Name), new OptionalTypeReference(type),
            DefaultValue: new Syntactic.Default());
    }

    /// <summary>
    /// The reserved local a Required or Defaulted slot's value lives in once its guard
    /// and default have run. <c>__</c> is a reserved prefix, so it cannot shadow a parameter.
    /// </summary>
    internal static string EffectiveLocalName(string slotName) => "__" + DomainTypeMapping.ToCamelCase(slotName);

    /// <summary>
    /// A lowered local's variable, moved off the names <paramref name="taken"/> already holds in the method. An
    /// effective-value local is <see cref="EffectiveLocalName"/> of a slot, so a property named <c>Created</c> owns
    /// <c>__created</c> in the bare <c>Create</c>: the instance local takes <c>__created_2</c> beside it. Parameters
    /// need no entry here — author names may not begin <c>__</c> (DMSTR009), so they never reach this space.
    /// </summary>
    private static Variable FreshLocal(string name, IEnumerable<Node> taken) {
        var used = new HashSet<string>(taken.OfType<Variable>().Select(static variable => variable.Name), StringComparer.Ordinal);
        var candidate = name;
        for (var suffix = 2; !used.Add(candidate); suffix++)
            candidate = $"{name}_{suffix}";
        return new Variable(candidate);
    }

    /// <summary>
    /// The node a create-time check reads for <paramref name="property"/> in the lowered
    /// <c>Create</c>: the effective-value local for a Required or Defaulted property, the
    /// nullable parameter itself for an Optional one.
    /// </summary>
    public static Node CreateValueOf(Property property, Parameter parameter) =>
        EntityStructureAnalyzer.SlotKindFor(property) is CreateSlotKind.Optional or CreateSlotKind.Required
            ? parameter
            : new Variable(EffectiveLocalName(property.Name));

    /// <summary>True when a runtime null can reach the slot parameter: every reference-shaped slot,
    /// but not a non-nullable CLR value type or enum (whose null test would be an always-false guard).</summary>
    private static bool SlotCanBeNull(CreateSlot slot, Domain domain, INodeMetadataProvider analysis) =>
        slot.Shape == CreateSlotShape.Collection
        || (!RuntimeAnalysisCache.IsNonNullableValueType(domain, slot.Type.TypeName)
            && !TryResolveEnumType(domain, analysis, slot.Type.TypeName, out _));

    /// <summary>
    /// True when the slot's C# type is a value type (a number, Boolean, a temporal type,
    /// a Guid or an enum), whose <c>T?</c> is <c>Nullable&lt;T&gt;</c> and hands off by cast.
    /// </summary>
    private static bool HoldsClrValueType(CreateSlot slot, Domain domain) =>
        slot.Shape == CreateSlotShape.Scalar
        && (DomainEnums.ByName(domain).ContainsKey(slot.Type.TypeName)
            || RuntimeAnalysisCache.IsNonNullableValueType(domain, slot.Type.TypeName));

    /// <summary>
    /// The slot's value once it is known non-null: <c>(T)x</c> for a value type, <c>x</c>
    /// itself for a reference (Text, a domain value type, a navigation, a collection).
    /// No <c>??</c> on a value type: the VM's coalesce cannot produce a <c>bool</c>.
    /// </summary>
    private static Node HandOff(CreateSlot slot, Parameter parameter, Node valueType, Domain domain) =>
        HoldsClrValueType(slot, domain) && parameter.TypeReference is OptionalTypeReference
            ? new TypeCast(parameter, valueType)
            : parameter;

    /// <summary>
    /// A Defaulted slot's authored default, lowered: a runtime value (<c>now</c>, <c>today</c>,
    /// <c>guid</c>) or a constant (a literal or an enum member).
    /// </summary>
    private static Node LoweredDefault(CreateSlot slot, Property prop, Domain domain, INodeMetadataProvider metadata) =>
        EffectLoweringPass.LowerDefaultExpression(
            slot.Default!.Expression,
            new NamedTypeReference(prop.Type.TypeName),
            RuntimeAnalysisCache.MeaningFor(domain),
            RuntimeAnalysisCache.FormsFor(domain))
        ?? LowerDefaultConstantNode(slot.Default, prop, domain, metadata)
        ?? throw new NotSupportedException(
            $"default(...) on property '{prop.Name}' cannot be lowered.");

    /// <summary>
    /// Null <c>IEnumerable&lt;T&gt;?</c> for an omitted collection create argument.
    /// The printed constructor already coalesces that null into an empty list.
    /// A synthetic <c>new List&lt;T&gt;()</c> is a different collection instance the
    /// VM cannot assign or construct.
    /// </summary>
    internal static Node NullCollectionNode(string elementTypeName) =>
        new TypeCast(
            new Constant(null),
            new OptionalTypeReference(
                new NamedTypeReference("IEnumerable",
                    TypeArguments: [new NamedTypeReference(elementTypeName)])));

    /// <summary>
    /// One slot of the lowered <c>Create</c>, in declaration order: a Required slot's
    /// null guard (<see cref="ConstraintCheckWriter.RequiredSlotCheck"/>), the effective
    /// value local of a Required or Defaulted slot (<c>(T)x</c> or <c>x</c> for Required,
    /// <c>x == null ? d : (T)x</c> or <c>x == null ? d : x</c> for Defaulted), then that slot's
    /// constraint checks on the effective value. Per slot, so the first declared violation,
    /// missing or invalid, is the one the caller sees. Returns the value the constructor takes.
    /// </summary>
    private static Node AppendCreateSlot(
        Entity entity, Domain domain, INodeMetadataProvider analysis,
        CreateSlot slot, Parameter parameter, List<Node> checks, List<Node> locals) {
        var resultType = new NamedTypeReference("DomainResult",
            TypeArguments: [new NamedTypeReference(entity.Name)]);
        Node Guard(ConstraintCheckWriter.Check check) =>
            BuiltinConstraintCompiler.Claims(check.Kind)
                ? BuiltinConstraintCompiler.CreateGuard(entity.Name, slot.Name, check, domain.Name)
                : new IfStatement(
                    check.GuardedCondition,
                    new Block([FailureLowering.Return(
                        resultType, ConstraintCheckWriter.FailureSpec(check, entity.Name, slot.Name, domain.Name))]));

        Property? prop = null;
        if (slot.Shape == CreateSlotShape.Scalar
            && !DirectRelationshipFacts.TryGetProperty(domain, entity, slot.Name, analysis, out prop))
            throw new InvalidOperationException(
                $"Create slot '{entity.Name}.{slot.Name}' has no matching entity property.");
        if (slot.Shape == CreateSlotShape.Collection)
            checks.Add(NullElementGuard(entity, domain, slot));
        Node value = parameter;
        if (slot.Kind == CreateSlotKind.Required
            && (parameter.TypeReference is OptionalTypeReference || SlotCanBeNull(slot, domain, analysis)))
            checks.Add(Guard(ConstraintCheckWriter.RequiredSlotCheck(slot, parameter)));
        if (slot.Kind == CreateSlotKind.Defaulted) {
            var local = new Variable(EffectiveLocalName(slot.Name));
            locals.Add(local);
            checks.Add(new Assignment(local,
                new Syntactic.Coalesce(parameter, LoweredDefault(slot, prop!, domain, analysis))));
            value = local;
        }
        if (prop is null)
            return value;

        foreach (var check in BuiltinConstraintCompiler.Checks(
                     entity, prop, domain, analysis,
                     ConstraintCheckWriter.ConstraintCheckStyle.Create,
                     value, nullableValue: slot.Kind == CreateSlotKind.Optional, includeRequired: false))
            checks.Add(Guard(check));
        return value;
    }

    /// <summary>
    /// A generated identity slot: the factory mints <c>prefix + Guid.CreateVersion7().ToString("N")</c>
    /// into the effective-value local before construction and checks the property's other
    /// value constraints on it. The value is not a caller parameter.
    /// </summary>
    private static Node AppendGeneratedSlot(
        Entity entity, Domain domain, INodeMetadataProvider analysis,
        CreateSlot slot, List<Node> checks, List<Node> locals) {
        if (!DirectRelationshipFacts.TryGetProperty(domain, entity, slot.Name, analysis, out var prop))
            throw new InvalidOperationException(
                $"Generated create slot '{entity.Name}.{slot.Name}' has no matching entity property.");
        var prefix = prop.Constraints.OfType<PrefixedConstraint>().FirstOrDefault()?.Prefix
            ?? throw new InvalidOperationException(
                $"Generated create slot '{entity.Name}.{slot.Name}' has no PrefixedConstraint.");
        var local = new Variable(EffectiveLocalName(slot.Name));
        locals.Add(local);
        checks.Add(new Assignment(local, MintPrefixedId(prefix)));

        var resultType = new NamedTypeReference("DomainResult",
            TypeArguments: [new NamedTypeReference(entity.Name)]);
        Node Guard(ConstraintCheckWriter.Check check) =>
            BuiltinConstraintCompiler.Claims(check.Kind)
                ? BuiltinConstraintCompiler.CreateGuard(entity.Name, slot.Name, check, domain.Name)
                : new IfStatement(
                    check.GuardedCondition,
                    new Block([FailureLowering.Return(
                        resultType, ConstraintCheckWriter.FailureSpec(check, entity.Name, slot.Name, domain.Name))]));
        foreach (var check in BuiltinConstraintCompiler.Checks(
                     entity, prop, domain, analysis,
                     ConstraintCheckWriter.ConstraintCheckStyle.Create,
                     local, nullableValue: false, includeRequired: false))
            checks.Add(Guard(check));
        return local;
    }

    /// <summary>The create-time mint expression: <c>string.Concat(prefix, Guid.CreateVersion7().ToString("N"))</c>.</summary>
    private static Node MintPrefixedId(string prefix) =>
        new Invoke(
            new Member(TypeReference.To<string>(), "Concat"),
            new Constant(prefix),
            new Invoke(
                new Member(
                    new Invoke(new Member(TypeReference.To<Guid>(), "CreateVersion7")), "ToString"),
                new Constant("N")));

    /// <summary>
    /// An action-initialized slot (#1596): the property is not a caller parameter; the factory evaluates its
    /// authored <c>default(...)</c> as the constructed initial value and checks the property's own constraints
    /// on it, exactly as a defaulted caller slot does.
    /// </summary>
    private static Node AppendActionInitializedSlot(
        Entity entity, Domain domain, INodeMetadataProvider analysis,
        CreateSlot slot, List<Node> checks, List<Node> locals) {
        if (!DirectRelationshipFacts.TryGetProperty(domain, entity, slot.Name, analysis, out var prop))
            throw new InvalidOperationException(
                $"Action-initialized create slot '{entity.Name}.{slot.Name}' has no matching entity property.");
        var local = new Variable(EffectiveLocalName(slot.Name));
        locals.Add(local);
        var defaultValue = LoweredDefault(slot, prop, domain, analysis);
        checks.Add(new Assignment(local, defaultValue));

        var resultType = new NamedTypeReference("DomainResult",
            TypeArguments: [new NamedTypeReference(entity.Name)]);
        Node Guard(ConstraintCheckWriter.Check check) =>
            BuiltinConstraintCompiler.Claims(check.Kind)
                ? BuiltinConstraintCompiler.CreateGuard(entity.Name, slot.Name, check, domain.Name)
                : new IfStatement(
                    check.GuardedCondition,
                    new Block([FailureLowering.Return(
                        resultType, ConstraintCheckWriter.FailureSpec(check, entity.Name, slot.Name, domain.Name))]));
        foreach (var check in BuiltinConstraintCompiler.Checks(
                     entity, prop, domain, analysis,
                     ConstraintCheckWriter.ConstraintCheckStyle.Create,
                     local, nullableValue: false, includeRequired: false,
                     skipEnumMemberCheck: IsKnownEnumMember(domain, analysis, prop, defaultValue)))
            checks.Add(Guard(check));
        return local;
    }

    /// <summary>
    /// A <c>many</c> create argument's elements (#564): a null element is refused as <c>Required</c> on the collection, so a
    /// policy that counts the collection cannot be satisfied by a null and no null reaches the stored list, where the next
    /// read of an element would throw. It runs in the lowered <c>Create</c>, so the printed class and the interpreter refuse
    /// the same call; an omitted collection is null itself and is skipped (the constructor coalesces it to an empty list).
    /// </summary>
    private static Node NullElementGuard(Entity entity, Domain domain, CreateSlot slot) {
        var resultType = new NamedTypeReference("DomainResult",
            TypeArguments: [new NamedTypeReference(entity.Name)]);
        var collection = new Variable(DomainTypeMapping.ToCamelCase(slot.Name));
        var element = new Variable($"__{DomainTypeMapping.ToCamelCase(slot.Name)}Element");
        var refusal = new IfStatement(
            new Equal(element, new Constant(null)),
            new Block([FailureLowering.Return(resultType, new FailureLowering.Spec(
                FailureKind.Required,
                new Constant($"'{slot.Name}' contains a null element."),
                $"{entity.Name}.{slot.Name}",
                Code: FailureCodes.At(domain.Name, $"{entity.Name}.{slot.Name}", FailureKind.Required)))]));
        return new IfStatement(
            new NotEqual(collection, new Constant(null)),
            new Block([new ForEachLoop(element, collection, new Block([refusal]))]));
    }

    /// <summary>
    /// The private constructor's parameter for a slot: the value type for a Required or
    /// Defaulted slot, which <c>Create</c> has made non-null, and <c>T?</c> otherwise.
    /// </summary>
    private static Parameter ConstructorParameter(CreateSlot slot, Domain domain, INodeMetadataProvider metadata) {
        var type = SlotValueType(slot, domain, metadata);
        var optional = slot.Kind == CreateSlotKind.Optional
            || slot.Shape == CreateSlotShape.Collection;
        return new Parameter(DomainTypeMapping.ToCamelCase(slot.Name),
            optional ? new OptionalTypeReference(type) : type);
    }

    /// <summary>The constructor's assignment of one slot: a property, a singular navigation, or a collection field.</summary>
    private static Node ConstructorAssignment(CreateSlot slot, Parameter parameter, Domain domain) {
        switch (slot.Shape) {
            case CreateSlotShape.Collection: {
                    var listType = new NamedTypeReference("List",
                        TypeArguments: [new NamedTypeReference(slot.Type.TypeName)]);
                    return new Assignment(
                        new Member(new ThisReference(), $"_{parameter.Name}"),
                        new New(listType, [new Syntactic.Coalesce(parameter, new New(listType))]));
                }
            case CreateSlotShape.Reference:
                return new Assignment(new Member(new ThisReference(), ToPascalCase(slot.Name)), parameter);
            default: {
                    // #1644: a DateTime assigned by the create factory is normalized to its UTC instant.
                    var value = DateTimeNormalization.IsDateTimeType(slot.Type.TypeName)
                        ? DateTimeNormalization.ToUtc(parameter)
                        : (Node)parameter;
                    if (ConstraintRules.IsLocalNamedType(domain, slot.Type)
                        && slot.Kind != CreateSlotKind.Optional) {
                        var named = new NamedTypeReference(slot.Type.NamedType!);
                        value = new New(named, [value]);
                    }
                    return new Assignment(new Member(new ThisReference(), slot.Name), value);
                }
        }
    }

    /// <summary>
    /// The private result-returning method <c>Create</c> calls after <c>new</c> to run the initial stage's entry
    /// effects. <c>__</c> is a reserved prefix, so no member can collide with it.
    /// </summary>
    internal const string EnterInitialStageMethodName = "__EnterInitialStage";

    /// <summary>The internal factory a declared action calls when the target has action-initialized
    /// state (#1596); the public <c>Create</c> never accepts those slots.</summary>
    internal const string ActionStateCreateMethodName = "CreateWithState";

    /// <summary>
    /// Emits the private constructor (assignments and the initial stage only) and the public static <c>Create</c>
    /// factory: constraint guards, <c>new</c>, the initial entry (<see cref="EnterInitialStageMethodName"/>),
    /// subscription registration and the unique-inverse attach calls. Returns the constructors to publish.
    /// </summary>
    private static List<ConstructorDefinitionNode>? AddCreateFactory(
        Entity entity, Domain domain, INodeMetadataProvider metadata,
        EntityStructureMetadata esm, string? stageEnumTypeName,
        IReadOnlySet<string>? postTransitionNotifyStages,
        IReadOnlySet<string>? previousStageNotifyStages,
        List<SubscriptionInfo>? subscriberSubs,
        List<MethodDefinitionNode> methods,
        LoweringProvenance? provenance = null,
        bool actionStateFactory = false,
        IReadOnlyList<SubscriptionHook>? subscriptionHooks = null,
        ActionRollbackCatalog? rollbackCatalog = null) {
        var entityPath = LoweringSourceLocations.Path(domain, entity);
        var entityLocation = LoweringSourceLocations.Own(entity);
        // ── Private constructor + public static Create factory ─────
        // #630: one fact, read here (the entry's record window) and by AddSubscriptionRegistry (the record, its
        // queue and the replay): this entity is a watched subscription target, so a create-time entry notifies.
        var defersCreationNotifications = DefersCreationNotifications(entity, esm, postTransitionNotifyStages);
        // Every entity publishes Create, including one with no slots, so
        // a type-name call resolves. No slots and no stages still emit a
        // single private parameterless constructor (CS0111).
        List<ConstructorDefinitionNode>? ctors = null;
        // One loop over the published slots, in declaration order: the Create
        // parameter (`T? x = default`), the constructor parameter and assignment,
        // and the slot's guard, effective value and checks.
        var createParams = new List<Parameter>();
        var createParamKinds = new List<(Parameter Parameter, CreateSlotKind Kind)>();
        var ctorParams = new List<Parameter>();
        var ctorArgs = new List<Node>();
        var constraintChecks = new List<Node>();
        var slotLocals = new List<Node>();
        // Collection navigations are not create slots (#526): the constructor still starts each backing
        // list empty so the VM and EF materialization observe the same non-null navigation.
        var bodyNodes = new List<Node>();
        var collectionInits = new List<Node>();
        foreach (var rel in entity.Navigations.Where(rel =>
                     rel.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany
                     && IsNavigationEmitted(metadata, entity, rel))) {
            var pascalName = ToPascalCase(rel.Name);
            var fieldName = $"_{DomainTypeMapping.ToCamelCase(pascalName)}";
            var listType = new NamedTypeReference("List",
                TypeArguments: [new NamedTypeReference(rel.Target.TypeName)]);
            var init = new Assignment(
                new Member(new ThisReference(), fieldName), new New(listType));
            bodyNodes.Add(init);
            collectionInits.Add(init);
        }
        foreach (var slot in esm.CreateSlots) {
            if (slot.Kind == CreateSlotKind.Generated) {
                var generatedParam = ConstructorParameter(slot, domain, metadata);
                ctorParams.Add(generatedParam);
                bodyNodes.Add(ConstructorAssignment(slot, generatedParam, domain));
                ctorArgs.Add(AppendGeneratedSlot(entity, domain, metadata, slot, constraintChecks, slotLocals));
                continue;
            }
            if (slot.Kind == CreateSlotKind.ActionInitialized) {
                var initializedParam = ConstructorParameter(slot, domain, metadata);
                ctorParams.Add(initializedParam);
                bodyNodes.Add(ConstructorAssignment(slot, initializedParam, domain));
                if (actionStateFactory) {
                    var actionParameter = CreateSlotParameter(slot, domain, metadata);
                    createParams.Add(actionParameter);
                    createParamKinds.Add((actionParameter, slot.Kind));
                    var effectiveSlot = slot with { Kind = CreateSlotKind.Defaulted };
                    ctorArgs.Add(AppendCreateSlot(entity, domain, metadata, effectiveSlot,
                        actionParameter, constraintChecks, slotLocals));
                }
                else {
                    ctorArgs.Add(AppendActionInitializedSlot(entity, domain, metadata, slot, constraintChecks, slotLocals));
                }
                continue;
            }
            var parameter = CreateSlotParameter(slot, domain, metadata);
            createParams.Add(parameter);
            createParamKinds.Add((parameter, slot.Kind));
            var slotNav = slot.Shape == CreateSlotShape.Reference
                ? entity.Navigations.FirstOrDefault(nav =>
                    string.Equals(nav.Name, slot.Name, StringComparison.Ordinal))
                : null;
            var slotNavEmitted = slotNav is null || IsNavigationEmitted(metadata, entity, slotNav);
            if (!slotNavEmitted) {
                // The reference member is dropped (parent collection or child edge links instead);
                // the internal factory keeps the parameter for its required guard and inverse wiring.
                _ = AppendCreateSlot(entity, domain, metadata, slot, parameter, constraintChecks, slotLocals);
                continue;
            }
            var ctorParam = ConstructorParameter(slot, domain, metadata);
            ctorParams.Add(ctorParam);
            bodyNodes.Add(ConstructorAssignment(slot, ctorParam, domain));
            ctorArgs.Add(AppendCreateSlot(entity, domain, metadata, slot, parameter, constraintChecks, slotLocals));
        }

        if (createParamKinds.Count > 0)
            createParams = [.. createParamKinds
                .OrderBy(entry => entry.Kind == CreateSlotKind.Required ? 0 : 1)
                .Select(entry => entry.Parameter)];

        MethodDefinitionNode? entryMethod = null;
        if (esm.HasStages) {
            var initialStage = entity.InitialStage!;
            bodyNodes.Add(new Assignment(
                new Member(new ThisReference(), "CurrentStage"),
                new Member(
                    new NamedTypeReference(stageEnumTypeName!),
                    initialStage.Name)));
            // A lifecycle property whose enum member names equal the stage names tracks the stage.
            // A constructor can be handed a seeded lifecycle value (CreateWithState / a create-in
            // initializer); derive CurrentStage from it so the seeded state is not left inconsistent
            // with the initial stage.
            if (esm.LifecyclePropertyName is { } lifecycleProperty
                && esm.LifecycleEnumTypeName is { } lifecycleEnum) {
                foreach (var stage in entity.Stages.Where(stage =>
                             !string.Equals(stage.Name, initialStage.Name, StringComparison.Ordinal))) {
                    bodyNodes.Add(new IfStatement(
                        new Equal(
                            new Member(new ThisReference(), lifecycleProperty),
                            new Member(new NamedTypeReference(lifecycleEnum), stage.Name)),
                        new Assignment(
                            new Member(new ThisReference(), "CurrentStage"),
                            new Member(new NamedTypeReference(stageEnumTypeName!), stage.Name))));
                }
            }

            // Entry effects (e.g. "entry { assign CheckedOutAt to now }" on Loan.Active) initialize the new
            // instance, so they run after `new` and before the instance is attached anywhere.
            if (initialStage.OnEntryEffects.Count > 0) {
                var entryCtx = new LoweringContext(
                    new ThisReference(),
                    Analysis: metadata,
                    Domain: domain,
                    StageEnumTypeName: stageEnumTypeName,
                    EnumPropertyNames: esm.EnumPropertyNames,
                    LifecyclePropertyName: esm.LifecyclePropertyName,
                    LifecycleEnumTypeName: esm.LifecycleEnumTypeName,
                    PostTransitionNotifyStages: postTransitionNotifyStages,
                    PreviousStageNotifyStages: previousStageNotifyStages,
                    SourceStageName: initialStage.Name,
                    ActionResultType: new NamedTypeReference("DomainResult"));
                var entryPass = new EffectLoweringPass(entity, entryCtx);
                var entryNodes = new List<Node>();
                entryPass.AppendInlinedStageEffects(initialStage.OnEntryEffects, entryNodes);
                if (entryNodes.Count > 0) {
                    var entryBody = new List<Node>();
                    Node effects = new Block(entryNodes);
                    if (defersCreationNotifications) {
                        // #630: the window in which a watched stage's notify is recorded instead of delivered. The
                        // create-in that made this instance links it and replays the record; `finally` closes the
                        // window even when an effect returns early, so a later transition on a failed instance is
                        // never recorded (the instance is discarded either way).
                        var deferring = new Member(new ThisReference(), DeferringStageNotificationsFieldName);
                        entryBody.Add(new Assignment(deferring, new Constant(true)));
                        effects = new TryCatchFinally(new Block(entryNodes),
                            FinallyBlock: new Assignment(deferring, new Constant(false)));
                    }
                    entryBody.Add(effects);
                    entryMethod = new MethodDefinitionNode(
                        EnterInitialStageMethodName,
                        new NamedTypeReference("DomainResult"),
                        Body: WithSuccessTail(new Block(entryBody)),
                        AccessModifier: AccessModifier.Private);
                    methods.Add(entryMethod);
                    var entryPath = LoweringSourceLocations.Path(domain, initialStage);
                    var entryLocation = LoweringSourceLocations.FirstEffect(initialStage.OnEntryEffects);
                    provenance?.AddMethod(entity.Name, EnterInitialStageMethodName, entryPath, entryLocation);
                    provenance?.AnchorSubtree(entryMethod.Body, entryPath, entryLocation);
                }
            }
        }

        // Private parameterless constructor only when a library published the neutral
        // materialization fact (EF materialization). Collection fields carry their list
        // initializer here for the VM; CSharpEmit prints it as a field initializer.
        var needsParameterlessConstructor = metadata.GetMetadata<ParameterlessConstructorMetadata>(domain) is not null;
        if (ctorParams.Count > 0 && needsParameterlessConstructor) {
            ctors = [new ConstructorDefinitionNode(
                Parameters: null,
                Body: collectionInits.Count > 0 ? new Block(collectionInits) : null,
                AccessModifier: AccessModifier.Private
            )];
        }
        else {
            ctors = [];
        }
        ctors = [.. ctors, new ConstructorDefinitionNode(
            Parameters: ctorParams,
            Body: bodyNodes.Count > 0 ? new Block(bodyNodes) : null,
            AccessModifier: AccessModifier.Private
        )];

        // public static DomainResult<EntityName> Create(args...)
        var createResultType = new NamedTypeReference("DomainResult",
            TypeArguments: [new NamedTypeReference(entity.Name)]);

        // Construct, then Success. Create is the unique-inverse attach source
        // (Attach* when count==1); CreateNav/BindCreate defer Add/Register when
        // that attach ran. Ambiguous peer collections (count>1) skip Attach —
        // same as the inverse-link rule — so named create-in can
        // fallback-_field.Add. OneToOne (no collection inverse) leaves the
        // ctor to-one only. Null peer is a no-op.
        var createSuccessNodes = new List<Node>();
        createSuccessNodes.AddRange(constraintChecks);
        var createdLocal = FreshLocal("__created", slotLocals);
        var createLocals = new List<Node>(slotLocals) { createdLocal };
        var createBodyLocalStart = createLocals.Count;
        var createdValue = new New(
            new NamedTypeReference(entity.Name),
            ctorArgs.ToArray());
        var createdAssignment = new Assignment(createdLocal, createdValue);
        createSuccessNodes.Add(createdAssignment);

        // The initial entry runs before the instance is attached or registered anywhere, and its failure is returned
        // as-is: a failed create leaves the instance in no collection and no registry. `__entry` is reserved, and
        // FreshLocal moves it off a property named Entry, whose effective value is `__entry`.
        if (entryMethod is not null) {
            var entryResult = FreshLocal("__entry", createLocals);
            createLocals.Add(entryResult);
            createSuccessNodes.Add(new Assignment(entryResult, new Invoke(new Member(createdLocal, EnterInitialStageMethodName))));
            createSuccessNodes.Add(new IfStatement(
                new Syntactic.Not(new Member(entryResult, "IsSuccess")),
                new Block([FailureLowering.Propagate(createResultType, entryResult)])));
        }

        // #576: a stage `require` is an invariant, so the new instance is judged by the stage it lands in. After the
        // initial values and the initial stage's entry (which may transition), that stage's requirements are checked
        // on the created instance; the failure rolls the create back, so nothing is registered, attached or notified.
        if (esm.HasStages) {
            createSuccessNodes.AddRange(StagePolicyGuards(
                action: null, entity, policyStageName: null, stageEnumTypeName,
                subject: createdLocal,
                messageSuffix: stage => $" It would leave stage '{stage.Name}' invalid.",
                resultType: createResultType,
                failureReturn: spec => FailureLowering.Return(createResultType, spec),
                domain, metadata));
        }

        // #1596: entity construction invariants hold on every new instance, after the initial values and the
        // initial stage's entry (which may have supplied action-derived state) and before any subscription or
        // parent link is written. Classification predicates and collection aggregates stay predicates.
        var effectiveProperties = DirectRelationshipFacts.GetProperties(domain, entity, metadata);
        foreach (var policy in entity.Policies.Where(policy =>
                     DomainAccess.WorkspaceDomainApi(domain)
                     && IsConstructionInvariant(entity, esm, policy, effectiveProperties))) {
            createSuccessNodes.Add(PolicyGuardBlock(
                createdLocal, policy.Name, negated: false,
                $"{entity.Name}.Create",
                $"'{entity.Name}.Create' blocked by policy '{policy.Name}'.",
                createResultType,
                spec => FailureLowering.Return(createResultType, spec),
                IsInfalliblePolicy(entity, policy, domain, metadata),
                usesActor: ActorExpressionFacts.UsesActor(policy.Expression, metadata),
                authored: code => AuthoredMessageFor(policy, null, code, domain,
                    EntityMessageArgumentLowering(entity, domain, metadata, createdLocal))));
        }

        // Creating an entity in a subscribed initial stage fires the create-time subscription hook
        // after the new row is valid and still in its initial stage, with version 0.
        var createHooks = subscriptionHooks is null ? [] : SubscriptionHooksForCreate(subscriptionHooks, entity);
        if (createHooks.Count > 0) {
            var createDispatch = BuildCreateSubscriptionDispatch(
                domain, entity, createHooks, createdLocal, createResultType, stageEnumTypeName, metadata, methods);
            createSuccessNodes.AddRange(createDispatch.Success);
            createLocals.AddRange(createDispatch.Locals);
        }

        // InitializeSubscriptions registers the new instance in its peers' registries, so it runs after the entry
        // (a failed entry must leave no registry entry in a peer) and after all state, including collections passed
        // from data-store materialization, is set.
        if (subscriberSubs is { Count: > 0 }
            && subscriberSubs.Any(info => SubscriptionUsesRegistry(info, metadata))) {
            createSuccessNodes.Add(new Invoke(new Member(createdLocal, "InitializeSubscriptions")));
        }
        var lookup = metadata.GetTypeLookup(domain);
        foreach (var navParam in esm.CreateSlots.Where(s => s.Shape == CreateSlotShape.Reference)) {
            var paramName = DomainTypeMapping.ToCamelCase(navParam.Name);
            // The signature parameter, not a same-named copy. A copy has no
            // type, so the VM reads an empty slot and skips Attach.
            var paramRef = createParams.FirstOrDefault(p =>
                string.Equals(p.Name, paramName, StringComparison.Ordinal));
            if (paramRef is null)
                continue;
            var peerTypeName = navParam.Type.TypeName;
            Entity? peerEntity = null;
            if (lookup is not null
                && lookup.Types.TryGetValue(peerTypeName, out var resolvedPeer)
                && resolvedPeer is Entity pe)
                peerEntity = pe;
            else
                peerEntity = domain.Types.OfType<Entity>()
                    .FirstOrDefault(e => string.Equals(e.Name, peerTypeName, StringComparison.Ordinal));

            // The navigation's paired inverse on the peer (CreateInWiring.Inverse), collection or
            // singular: the factory wires the other side of every supplied argument (#587). No pair
            // (or an ambiguous one) leaves the ctor's to-one only.
            var navRel = entity.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, navParam.Name, StringComparison.Ordinal));
            var inverse = navRel is not null && peerEntity is not null
                ? CreateInWiring.Inverse(entity, navRel, peerEntity)
                : null;

            if (inverse is null || peerEntity is null || !IsNavigationEmitted(metadata, peerEntity, inverse))
                continue;

            var needsNullGuard = navParam.Kind == CreateSlotKind.Optional;
            var attachInvoke = new Invoke(
                new Member(paramRef, $"Attach{ToPascalCase(inverse.Name)}"),
                [createdLocal]);
            // A singular inverse's attach only sets the peer's to-one and returns nothing (#587).
            if (!CreateInWiring.IsCollection(inverse)) {
                createSuccessNodes.Add(needsNullGuard
                    ? new IfStatement(
                        new NotEqual(paramRef, new Constant(null)),
                        new Block([attachInvoke]))
                    : attachInvoke);
                continue;
            }

            // An owned part's collection attach can refuse when the child already names another owner
            // (#585); an infallible attach returns Success and its check is omitted. The local lives in
            // the guard's block: its first assignment types it.
            if (AttachReturnsResult(inverse, entity.Name, domain, metadata)) {
                var attach = new Variable("__attach");
                var check = new Block([
                    new Assignment(attach, attachInvoke),
                    new IfStatement(
                        new Syntactic.Not(new Member(attach, "IsSuccess")),
                        new Block([FailureLowering.Propagate(createResultType, attach)]))
                ], [attach]);
                createSuccessNodes.Add(needsNullGuard
                    ? new IfStatement(new NotEqual(paramRef, new Constant(null)), check)
                    : check);
            }
            else {
                createSuccessNodes.Add(needsNullGuard
                    ? new IfStatement(
                        new NotEqual(paramRef, new Constant(null)),
                        new Block([attachInvoke]))
                    : attachInvoke);
            }
        }

        // A supplied collection argument wires the other side of the pair too (#572): the
        // factory's collection field holding the children is only half of it. Each child's
        // paired to-one (CreateInWiring.Inverse) is set through its own Attach; a child already
        // bound to another owner is refused, never silently re-pointed, so the previous owner's
        // collection cannot keep a child it no longer owns.
        foreach (var collectionSlot in esm.CreateSlots.Where(s => s.Shape == CreateSlotShape.Collection)) {
            var paramName = DomainTypeMapping.ToCamelCase(collectionSlot.Name);
            // The signature parameter, not a same-named copy (the reference loop's reason).
            var paramRef = createParams.FirstOrDefault(p =>
                string.Equals(p.Name, paramName, StringComparison.Ordinal));
            if (paramRef is null)
                continue;
            Entity? elementEntity = null;
            if (lookup is not null
                && lookup.Types.TryGetValue(collectionSlot.Type.TypeName, out var resolvedElement)
                && resolvedElement is Entity re)
                elementEntity = re;
            else
                elementEntity = domain.Types.OfType<Entity>()
                    .FirstOrDefault(e => string.Equals(e.Name, collectionSlot.Type.TypeName, StringComparison.Ordinal));
            var collectionNav = entity.Navigations.FirstOrDefault(n =>
                string.Equals(n.Name, collectionSlot.Name, StringComparison.Ordinal));
            if (elementEntity is null || collectionNav is null)
                continue;

            // Only a singular inverse is the factory's to set: a collection inverse is the other
            // collection of a many-to-many, and each side is linked where the caller links it.
            var childInverse = CreateInWiring.Inverse(entity, collectionNav, elementEntity);
            if (childInverse is null || CreateInWiring.IsCollection(childInverse)
                || !IsNavigationEmitted(metadata, elementEntity, childInverse))
                continue;

            var child = new Variable("__child");
            createSuccessNodes.Add(new IfStatement(
                new NotEqual(paramRef, new Constant(null)),
                new Block([
                    new ForEachLoop(child, paramRef, new Block([
                        new IfStatement(
                            childInverse.IsRequiredToOne()
                                ? new NotEqual(new Member(child, ToPascalCase(childInverse.Name)), createdLocal)
                                : new Syntactic.And(
                                    new NotEqual(new Member(child, ToPascalCase(childInverse.Name)), new Constant(null)),
                                    new NotEqual(new Member(child, ToPascalCase(childInverse.Name)), createdLocal)),
                            new Block([
                                FailureLowering.Return(createResultType, new FailureLowering.Spec(
                                    FailureKind.Link,
                                    new Constant(Relationship.InverseOwnerViolationMessage(
                                        collectionNav.Name, childInverse.Name)),
                                    $"{entity.Name}.{collectionNav.Name}",
                                    Code: FailureCodes.At(domain.Name, $"{entity.Name}.{collectionNav.Name}", FailureKind.Link)))
                            ])),
                        new Invoke(
                            new Member(child, $"Attach{ToPascalCase(childInverse.Name)}"),
                            [createdLocal])
                    ]))
                ])));
        }

        var createRollback = rollbackCatalog?.CreateRollbackPlan(entity, createdLocal, domain, metadata);
        var createdReferenced = createRollback is not null
            || createSuccessNodes.Any(node =>
                !ReferenceEquals(node, createdAssignment) && ReferencesVariable(node, createdLocal.Name));
        if (!createdReferenced) {
            createSuccessNodes.Remove(createdAssignment);
            createLocals.RemoveAll(local => local is Variable variable
                && string.Equals(variable.Name, createdLocal.Name, StringComparison.Ordinal));
        }
        createSuccessNodes.Add(new Return(
            new Invoke(
                new Member(createResultType, "Success"),
                [createdReferenced ? createdLocal : createdValue])));
        if (createRollback is not null) {
            var createdIndex = createSuccessNodes.FindIndex(node => ReferenceEquals(node, createdAssignment));
            if (createdIndex < 0 || createSuccessNodes[^1] is not Return successReturn)
                throw new InvalidOperationException(
                    $"Cannot emit create rollback for entity '{entity.Name}': the factory body has an unexpected shape.");
            var prefix = createSuccessNodes.GetRange(0, createdIndex + 1);
            var remaining = createSuccessNodes.GetRange(createdIndex + 1, createSuccessNodes.Count - createdIndex - 1);
            remaining.RemoveAt(remaining.Count - 1);
            var succeeded = new Variable("__succeeded");
            remaining.Add(new Assignment(succeeded, new Constant(true)));
            remaining.Add(successReturn);
            var wrapper = new List<Node>(prefix);
            wrapper.AddRange(createRollback.Capture);
            wrapper.Add(new Assignment(succeeded, new Constant(false)));
            var bodyLocals = createLocals.GetRange(createBodyLocalStart, createLocals.Count - createBodyLocalStart);
            createLocals.RemoveRange(createBodyLocalStart, createLocals.Count - createBodyLocalStart);
            wrapper.Add(new TryCatchFinally(
                new Block(remaining, bodyLocals),
                FinallyBlock: new Block([
                    new IfStatement(
                        new Poly.AbstractSyntax.Nodes.Not(succeeded),
                        new Block([.. createRollback.Restore]))
                ])));
            createSuccessNodes = wrapper;
            createLocals.AddRange(createRollback.Locals);
            createLocals.Add(succeeded);
        }

        // #1596: a child whose factory attaches the new row into an owning parent's collection is reachable
        // only through the parent's internal Create{Nav} (called from declared actions), never from a public
        // caller that would skip the owning aggregate's guards and bookkeeping.
        var createsIntoParentCollection = CreatesIntoParentCollection(entity, domain, metadata);
        var factoryName = actionStateFactory ? ActionStateCreateMethodName : "Create";
        var createAccess = actionStateFactory
            ? AccessModifier.Internal
            : createsIntoParentCollection
                ? AccessModifier.Internal
                : DomainAccess.Demote(
                    AccessModifier.Public, domain,
                    [.. createParams.Select(p => p.TypeReference), createResultType]);
        AddScopedActionMethods(methods, factoryName, createResultType, createParams,
            new Block(createSuccessNodes, createLocals),
            createAccess,
            staticReceiver: new NamedTypeReference(entity.Name));
        provenance?.AddMethod(entity.Name, factoryName, entityPath, entityLocation);
        provenance?.AnchorNodes(createSuccessNodes, entityPath, entityLocation);

        if (!actionStateFactory
            && DomainAccess.WorkspaceDomainApi(domain)
            && esm.CreateSlots.Any(slot => slot.Kind == CreateSlotKind.ActionInitialized)
            && ActionStateFactoryNeeded(entity, domain)) {
            _ = AddCreateFactory(entity, domain, metadata, esm, stageEnumTypeName,
                postTransitionNotifyStages, previousStageNotifyStages, subscriberSubs, methods,
                provenance, actionStateFactory: true, subscriptionHooks: subscriptionHooks,
                rollbackCatalog: rollbackCatalog);
        }

        return ctors;
    }

    /// <summary>
    /// True when some effect in the domain creates <paramref name="entity"/> by type or through a
    /// relationship, so the internal action-state factory has a caller. A workspace entity with
    /// action-initialized state that no action creates emits only the public factory.
    /// </summary>
    private static bool ActionStateFactoryNeeded(Entity entity, Domain domain) {
        static bool Targets(Effect effect, Domain domain, string entityName) {
            if (effect is CreateEntityInstance create)
                return string.Equals(create.Type.TypeName, entityName, StringComparison.Ordinal);
            if (effect is CreateEntityInRelationshipEffect createIn) {
                if (createIn.ResolvedTargetType is { } resolved
                    && string.Equals(resolved.TypeName, entityName, StringComparison.Ordinal))
                    return true;
                foreach (var source in domain.Types.OfType<Entity>()) {
                    var nav = source.Navigations.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, createIn.RelationshipName, StringComparison.Ordinal));
                    if (nav is not null && string.Equals(nav.Target.TypeName, entityName, StringComparison.Ordinal))
                        return true;
                }
            }
            return false;
        }

        foreach (var source in domain.Types.OfType<Entity>()) {
            var all = new List<Effect>();
            foreach (var action in source.Actions)
                all.AddRange(action.Effects);
            all.AddRange(source.Subscriptions.SelectMany(subscription => subscription.Effects));
            foreach (var stage in source.Stages) {
                all.AddRange(stage.OnEntryEffects);
                all.AddRange(stage.OnExitEffects);
                foreach (var action in stage.Actions)
                    all.AddRange(action.Effects);
                all.AddRange(stage.Subscriptions.SelectMany(subscription => subscription.Effects));
            }
            foreach (var flat in EffectHelpers.FlattenEffects(all)) {
                if (Targets(flat, domain, entity.Name))
                    return true;
            }
        }
        return false;
    }
    private static bool ReferencesVariable(Node? node, string name) {
        if (node is null)
            return false;
        if (node is Variable variable)
            return string.Equals(variable.Name, name, StringComparison.Ordinal);
        foreach (var child in node.Children)
            if (child is Node nested && ReferencesVariable(nested, name))
                return true;
        return false;
    }

    /// <summary>A lowered expression already fixed to a declared member of the property's enum.</summary>
    private static bool IsKnownEnumMember(
        Domain domain, INodeMetadataProvider analysis, Property prop, Node value) =>
        DomainModuleLowering.TryResolveEnumType(domain, analysis, prop.Type.TypeName, out var enumType)
        && enumType is not null
        && value is Member { MemberName: var memberName, Value: NamedTypeReference typeRef }
        && string.Equals(typeRef.TypeName, enumType.Name, StringComparison.Ordinal)
        && enumType.MemberNames.Contains(memberName, StringComparer.Ordinal);

    internal static bool CreatesIntoParentCollection(Entity entity, Domain domain, INodeMetadataProvider metadata) =>
        EntityStructureFacts.CreatesIntoParentCollection(entity, domain, metadata);

    /// <summary>
    /// A workspace construction invariant (#1596/#1649) is an entity policy over the instance's own
    /// scalar fields and inputs, optionally reading a constructor-supplied to-one reference through
    /// one hop, in one of the shapes that constrains construction rather than classifying a runtime
    /// predicate: a relation, a value-shape constraint through a pure function such as <c>Length</c>,
    /// an implication guarded by a state flag, or a conjunction of own-field predicates. The shared
    /// classifier (<see cref="ConstructionInvariantFacts"/>) is read by lowering and analysis:
    /// classification predicates and collection aggregates stay predicates, while a construction-
    /// invariant shape reading an unsupported form fails closed at analysis (#1649).
    /// </summary>
    internal static bool IsConstructionInvariant(
        Entity entity, EntityStructureMetadata structure, Policy policy,
        IReadOnlyList<Property> effectiveProperties) =>
        ConstructionInvariantFacts.Classify(entity, structure, policy, effectiveProperties).IsInvariant;

}