using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Ontology;
using Poly.Interpretation;

using AccessModifier = Poly.Introspection.AccessModifier;
using Syntactic = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

namespace Poly.DomainModeling.Lowering;

// Notify dispatch: subscriber registration, registry fields, and cascade-depth guards.
public sealed partial class DomainModuleLowering {
    /// <summary>
    /// Appends subscription registration statements to the constructor body.
    /// For each subscription on this entity's stage, emits code that registers
    /// this instance as a subscriber on each related target entity.
    /// </summary>
    private static void AddSubscriberRegistrationNodes(
        List<SubscriptionInfo>? subscriberSubs,
        List<Node> bodyNodes,
        INodeMetadataProvider? metadata = null) {
        if (subscriberSubs is { Count: > 0 }) {
            foreach (var group in subscriberSubs
                         .Where(info => SubscriptionUsesRegistry(info, metadata))
                         .GroupBy(s => s.Relationship.Name)) {
                var rel = group.First().Relationship;
                var pascalNavName = ToPascalCase(rel.Name);
                var isMany = rel.Cardinality is RelationshipCardinality.OneToMany
                             or RelationshipCardinality.ManyToMany;

                // Multiple subscriptions on the same relation+stage (any/all/Each) share
                // ONE registry list on the target — register once per stage, or the
                // subscriber is added N times and each handler fires N times.
                var perStage = group.GroupBy(s => s.StageName).Select(g => g.First());

                if (isMany) {
                    foreach (var info in perStage) {
                        var subVarName = "target";
                        bodyNodes.Add(new ForEachLoop(
                            new Variable(subVarName),
                            new Member(new ThisReference(), pascalNavName),
                            new Block([
                                new Invoke(
                                    new Member(
                                        new Variable(subVarName),
                                        SubscriberRegisterMethodName(info)),
                                    [new ThisReference()])
                            ])
                        ));
                    }
                }
                else {
                    // A singular navigation is optional (unlinked until a later link),
                    // so every per-stage registration shares ONE null guard: dereferencing
                    // this.{Nav} in the constructor would NRE when the target is absent.
                    var registrations = new List<Node>();
                    foreach (var info in perStage) {
                        registrations.Add(new Invoke(
                            new Member(
                                new Member(new ThisReference(), pascalNavName),
                                SubscriberRegisterMethodName(info)),
                            [new ThisReference()]));
                    }
                    bodyNodes.Add(new IfStatement(
                        new NotEqual(
                            new Member(new ThisReference(), pascalNavName),
                            new Constant(null!)),
                        new Block(registrations)));
                }
            }
        }
    }

    /// <summary>
    /// The target's navigation back to the subscriber for notify-time resolution. The create/attach
    /// pairing rule covers paired singular/collection links; a many-to-many pair has two collection ends
    /// and pairs through the declared <c>via</c> or the one navigation pointing back.
    /// </summary>
    internal static Relationship? SubscriptionInverse(Entity source, Relationship relationship, Entity target,
        INodeMetadataProvider? metadata = null) {
        if (CreateInWiring.Inverse(source, relationship, target) is { } paired)
            return IsNavigationEmitted(metadata, target, paired) ? paired : null;
        if (!CreateInWiring.IsCollection(relationship))
            return null;
        var self = string.Equals(source.Name, target.Name, StringComparison.Ordinal);
        var candidates = target.Navigations
            .Where(n => !ReferenceEquals(n, relationship)
                && string.Equals(n.Target.TypeName, source.Name, StringComparison.Ordinal)
                && CreateInWiring.IsCollection(n))
            .Where(n => !self
                || string.Equals(relationship.Inverse, n.Name, StringComparison.Ordinal)
                || string.Equals(n.Inverse, relationship.Name, StringComparison.Ordinal))
            .ToList();
        Relationship? resolved;
        if (relationship.Inverse is { Length: > 0 } declared)
            resolved = candidates.FirstOrDefault(n => string.Equals(n.Name, declared, StringComparison.Ordinal));
        else {
            var declaring = candidates.Where(n => string.Equals(n.Inverse, relationship.Name, StringComparison.Ordinal)).ToList();
            resolved = declaring.Count == 1 ? declaring[0] : candidates.Count == 1 ? candidates[0] : null;
        }
        return resolved is not null && IsNavigationEmitted(metadata, target, resolved) ? resolved : null;
    }

    /// <summary>
    /// True when the target's <c>Notify{Stage}Subscribers</c> resolves this subscription
    /// through a registry field and <c>InitializeSubscriptions</c> must register it. When the
    /// relationship has a paired inverse navigation on the target, notify-time resolution
    /// walks that navigation (<c>this.Document</c>), so the registry field, register method
    /// and registration walk are dead and are not emitted.
    /// </summary>
    private static bool SubscriptionUsesRegistry(SubscriptionInfo info, INodeMetadataProvider? metadata = null) =>
        SubscriptionInverse(info.SourceEntity, info.Relationship, info.TargetEntity, metadata) is null;

    /// <summary>Printed notify-cascade bound. Nested calls past this return a typed Cascade failure instead of overflowing the stack.</summary>
    private const int MaxNotifyDepth = 16;

    /// <summary>
    /// Nested <c>Notify{Stage}Subscribers</c> calls past <see cref="MaxNotifyDepth"/> return a typed
    /// <see cref="FailureKind.Cascade"/> failure instead of overflowing the stack; <c>EnterNotifyCascade</c>
    /// returns <c>-1</c> when the bound is reached and the caller returns the failure before entering the
    /// try/finally. <c>EnterNotifyCascade</c> returns the depth it entered at and
    /// <c>ExitNotifyCascade</c> assigns that depth back (L-03c, F2): a rollback inside the cascade restores the depth
    /// the action started with, and a relative decrement in the unwinding <c>finally</c> would then leave it one below.
    /// </summary>
    private static void AddNotifyCascadeDepthGuard(
        Entity entity, List<FieldDefinitionNode> fields, List<MethodDefinitionNode> methods) {
        fields.Add(new FieldDefinitionNode(
            "_notifyDepth",
            TypeReference.To(typeof(int)),
            AccessModifier: AccessModifier.Private));
        var depth = new Member(new ThisReference(), "_notifyDepth");
        methods.Add(new MethodDefinitionNode(
            "EnterNotifyCascade",
            TypeReference.To(typeof(int)),
            Body: new Block([
                new IfStatement(
                    new GreaterThanOrEqual(
                        new Member(new ThisReference(), "_notifyDepth"),
                        new Constant(MaxNotifyDepth)),
                    new Block([new Return(new Constant(-1))])),
                new Assignment(depth, new Syntactic.Add(depth, new Constant(1))),
                new Return(new Syntactic.Subtract(depth, new Constant(1)))
            ]),
            AccessModifier: AccessModifier.Private));
        var entered = new Parameter("depth", TypeReference.To(typeof(int)));
        methods.Add(new MethodDefinitionNode(
            "ExitNotifyCascade",
            new TypeReference("void"),
            Parameters: [entered],
            Body: new Block([new Assignment(depth, entered)]),
            AccessModifier: AccessModifier.Private));
    }

    /// <summary>
    /// Target entity: one registry field + register method per (relationship, stage,
    /// subscriber) triple, and one <c>Notify{Stage}Subscribers</c> per watched stage
    /// that fans out every registry for that stage through the cascade-depth guard.
    /// </summary>
    private static void AddSubscriptionRegistry(
        List<SubscriptionInfo>? targetSubs, string? stageEnumTypeName,
        IReadOnlyDictionary<SubscriptionInfo, string>? handlerNames,
        List<FieldDefinitionNode> fields, List<MethodDefinitionNode> methods,
        bool defersCreationNotifications, Domain domain, Entity entity,
        INodeMetadataProvider? metadata = null,
        LoweringProvenance? provenance = null) {
        // ── Target entity: subscription registry ──────────────────
        // One registry field + register method per (relationship, stage, subscriber)
        // triple; the notify method calls EVERY subscription's handler for that
        // triple — a subscriber may declare any/all/Each (or multiple Each) reactions
        // on the same relation+stage, each with a quantifier-disambiguated handler name.
        if (targetSubs is { Count: > 0 }) {
            var groups = targetSubs
                .GroupBy(i => (i.StageName, i.SourceEntity.Name, i.Relationship.Name))
                .Select(g => g.ToList())
                .ToList();
            foreach (var infos in groups.Where(infos => SubscriptionUsesRegistry(infos[0], metadata))) {
                var srcType = new NamedTypeReference(infos[0].SourceEntity.Name);
                var fieldName = SubscriberRegistryFieldName(infos[0]);
                var paramName = "subscriber";

                fields.Add(new FieldDefinitionNode(
                    fieldName,
                    new OptionalTypeReference(
                        new NamedTypeReference("List",
                            TypeArguments: [srcType])),
                    AccessModifier: AccessModifier.Private
                ));

                var fieldAcc = new Member(new ThisReference(), fieldName);
                // Idempotent registration: a create-in child is already linked by
                // the store under simulate, and printed hosts may attach twice.
                // ReferenceEquals keeps distinct-but-equal records from deduping.
                // The body must use this parameter, not a same-named copy: a copy
                // has no type, so the VM cannot place the argument. The registry is the target's state, so it is
                // touched first (L-03c): a subscriber created in the action registers on an existing target.
                var existing = new Variable("__existing");
                var subscriber = new Parameter(paramName, srcType);
                var registerBody = new Block([
                    new IfStatement(
                        new Equal(fieldAcc, new Constant(null)),
                        new Block([
                            new Assignment(fieldAcc,
                                new New(
                                    new NamedTypeReference("List",
                                        TypeArguments: [srcType])))
                        ])),
                    new ForEachLoop(
                        existing,
                        fieldAcc,
                        new IfStatement(
                            new Invoke(
                                new Member(TypeReference.To(typeof(object)), "ReferenceEquals"),
                                [existing, subscriber]),
                            new Block([new Return(null)]))),
                    new Invoke(
                        new Member(fieldAcc, "Add"),
                        [subscriber])
                ]);
                var registerMethodName = SubscriberRegisterMethodName(infos[0]);
                methods.Add(new MethodDefinitionNode(
                    registerMethodName,
                    new TypeReference("void"),
                    Parameters: [subscriber],
                    Body: registerBody,
                    AccessModifier: AccessModifier.Internal
                ));
                var registerPath = TargetSubscriptionPath(domain, entity, infos[0].StageName);
                var registerLocation = LoweringSourceLocations.FirstEffect(infos[0].Subscription.Effects);
                provenance?.AddMethod(entity.Name, registerMethodName, registerPath, registerLocation);
                provenance?.AnchorSubtree(registerBody, registerPath, registerLocation);
            }

            // One Notify{Stage}Subscribers per watched stage, fanning out every
            // (source, relationship, stage) registry. Two subscribers on the same
            // target stage (Student + Section on Enrollment.Dropped) used to emit
            // duplicate _droppedSubscribers / NotifyDroppedSubscribers members.
            var replayStages = new List<(string Stage, bool NeedsPrevious)>();
            foreach (var stageGroup in groups.GroupBy(infos => infos[0].StageName)) {
                // Nullable: a create-in lands the child in its initial stage with no prior
                // stage, so the caller passes null. `when all` guards read it as
                // "transitioned from" and a fresh entry must not match.
                var needsPrevious = stageGroup.Any(infos => infos.Any(NeedsAllPreviousStage));
                var notifyPrevious = new Parameter(
                    "__previousStage",
                    new OptionalTypeReference(new NamedTypeReference(stageEnumTypeName!)));
                var notifyNodes = new List<Node>();
                var names = new LocalNames();
                if (defersCreationNotifications) {
                    // #630: a create-time entry raises this before its creator has linked the child.
                    notifyNodes.Add(DeferredStageNotificationCheck(stageGroup.Key));
                    replayStages.Add((stageGroup.Key, needsPrevious));
                }
                foreach (var infos in stageGroup) {
                    var fieldName = SubscriberRegistryFieldName(infos[0]);
                    var handlerLocals = new List<Node>();
                    List<Node> HandlerCalls(Node subscriber) {
                        var calls = new List<Node>();
                        foreach (var info in infos) {
                            var args = new List<Node>();
                            if (HasPeerBinding(info))
                                args.Add(new ThisReference());
                            if (NeedsAllPreviousStage(info))
                                args.Add(notifyPrevious);
                            // The first failing handler stops the fan-out and its result is the dispatcher's.
                            var handlerResult = names.Next("handlerResult");
                            handlerLocals.Add(handlerResult);
                            calls.Add(new Assignment(handlerResult, new Invoke(
                                new Member(subscriber, handlerNames![info]),
                                [.. args])));
                            calls.Add(new IfStatement(
                                new Syntactic.Not(new Member(handlerResult, "IsSuccess")),
                                new Block([new Return(handlerResult)])));
                        }
                        return calls;
                    }

                    // #1556: when the target has an inverse navigation back to the subscriber, resolve the
                    // subscriber(s) from that navigation at notify time. A no-tracking or detached EF load
                    // never runs the tracked hook that fills the registry, but relationship fixup still fills
                    // the inverse navigation. A one-way relationship has no inverse to walk, so it keeps the
                    // tracked registry path restored by InitializeSubscriptions.
                    var inverse = SubscriptionInverse(infos[0].SourceEntity, infos[0].Relationship, entity, metadata);
                    if (inverse is not null) {
                        var inverseMember = new Member(new ThisReference(), ToPascalCase(inverse.Name));
                        if (CreateInWiring.IsCollection(inverse)) {
                            var loopVariable = names.Next("sub");
                            notifyNodes.Add(new ForEachLoop(
                                loopVariable,
                                inverseMember,
                                new Block(HandlerCalls(loopVariable), handlerLocals)));
                        }
                        else {
                            var subscriber = names.Next("subscriber");
                            notifyNodes.Add(new IfStatement(
                                new IsPattern(inverseMember, new PropertyPattern(null, subscriber.Name, [])),
                                new Block(HandlerCalls(subscriber), handlerLocals)));
                        }
                        continue;
                    }
                    var registryLoopVariable = names.Next("sub");
                    notifyNodes.Add(new IfStatement(
                        new NotEqual(
                            new Member(new ThisReference(), fieldName),
                            new Constant(null)),
                        new ForEachLoop(
                            registryLoopVariable,
                            new Member(new ThisReference(), fieldName),
                            new Block(HandlerCalls(registryLoopVariable), handlerLocals))));
                }
                // `__depth` is reserved, so no handler local or parameter can collide with it.
                var depth = new Variable("__depth");
                var notifyName = $"Notify{stageGroup.Key}Subscribers";
                var notifyPath = TargetSubscriptionPath(domain, entity, stageGroup.Key);
                var notifyLocation = LoweringSourceLocations.FirstEffect(stageGroup.First()[0].Subscription.Effects);
                var cascadeMessage = $"Subscription cascade on entity '{entity.Name}' exceeded max depth ({MaxNotifyDepth}) "
                    + $"while notifying '{stageGroup.Key}'; subscription cycle limit reached.";
                var notifyBody = new Block([
                    new Assignment(depth, new Invoke(
                        new Member(new ThisReference(), "EnterNotifyCascade"))),
                    new IfStatement(
                        new LessThan(depth, new Constant(0)),
                        new Block([FailureLowering.Return(
                            new NamedTypeReference("DomainResult"),
                            new FailureLowering.Spec(FailureKind.Cascade, new Constant(cascadeMessage), notifyPath,
                                Code: FailureCodes.At(domain.Name, notifyPath, FailureKind.Cascade)))])),
                    new TryCatchFinally(
                        notifyNodes.Count == 1 ? notifyNodes[0] : new Block(notifyNodes),
                        FinallyBlock: new Invoke(
                            new Member(new ThisReference(), "ExitNotifyCascade"), depth)),
                    DomainResultSuccess()
                ], [depth]);
                methods.Add(new MethodDefinitionNode(
                    notifyName,
                    new NamedTypeReference("DomainResult"),
                    Parameters: needsPrevious ? [notifyPrevious] : null,
                    Body: notifyBody,
                    AccessModifier: AccessModifier.Internal
                ));
                provenance?.AddMethod(entity.Name, notifyName, notifyPath, notifyLocation);
                provenance?.AnchorSubtree(notifyBody, notifyPath, notifyLocation);
            }
            if (defersCreationNotifications)
                AddDeferredStageNotifications(replayStages, stageEnumTypeName!, fields, methods, domain, entity, provenance);
        }
    }

    private static string TargetSubscriptionPath(Domain domain, Entity entity, string stageName) =>
        entity.Stages.FirstOrDefault(stage => string.Equals(stage.Name, stageName, StringComparison.Ordinal)) is { } stage
            ? LoweringSourceLocations.Path(domain, stage)
            : LoweringSourceLocations.Path(domain, entity);

    /// <summary>
    /// <c>InitializeSubscriptions</c> — the one registration path: <c>Create</c> calls it after the initial entry, so all
    /// state is set and a failed entry registers nothing, and the host calls it after a load (#560) so persisted
    /// subscriptions are restored. Internal, not private: the generated host is another type in the same assembly.
    /// </summary>
    private static void AddSubscriptionInitializer(
        List<SubscriptionInfo>? subscriberSubs, List<MethodDefinitionNode> methods,
        Domain domain, Entity entity, INodeMetadataProvider? metadata = null,
        LoweringProvenance? provenance = null) {
        // ── InitializeSubscriptions — for post-load subscription wiring ──
        if (subscriberSubs is { Count: > 0 }) {
            var initBody = new List<Node>();
            AddSubscriberRegistrationNodes(subscriberSubs, initBody, metadata);
            if (initBody.Count > 0) {
                var body = new Block(initBody);
                methods.Add(new MethodDefinitionNode(
                    "InitializeSubscriptions",
                    new TypeReference("void"),
                    Body: body,
                    AccessModifier: DomainAccess.ForDomainHook(domain)
                ));
                var path = LoweringSourceLocations.Path(domain, entity);
                var location = LoweringSourceLocations.Own(entity);
                provenance?.AddMethod(entity.Name, "InitializeSubscriptions", path, location);
                provenance?.AnchorSubtree(body, path, location);
            }
        }
    }
}