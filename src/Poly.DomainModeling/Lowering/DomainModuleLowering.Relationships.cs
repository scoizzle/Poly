using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Meaning;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.Interpretation;

using AccessModifier = Poly.Introspection.AccessModifier;
using Syntactic = Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.AbstractSyntax;

namespace Poly.DomainModeling.Lowering;

// Relationships: navigation shape, inverse resolution, and attach (link) methods.
public sealed partial class DomainModuleLowering {
    /// <summary>True when the navigation member is emitted (public or internal write-only).</summary>
    internal static bool IsNavigationEmitted(INodeMetadataProvider? metadata, Entity entity, Relationship rel) =>
        metadata?.GetModuleMetadata<NavigationPlanMetadata>() is not { } plan
        || plan.IsEmitted(entity.Name, rel.Name);

    /// <summary>True when the navigation is read publicly and keeps its public Attach helper.</summary>
    internal static bool IsNavigationUsed(INodeMetadataProvider? metadata, Entity entity, Relationship rel) =>
        metadata?.GetModuleMetadata<NavigationPlanMetadata>() is not { } plan
        || plan.IsUsed(entity.Name, rel.Name);

    /// <summary>
    /// Inverse of a create-in to-one initializer: add an already-constructed child
    /// to this collection and register this entity's subscriptions on it. It touches <c>this</c> first (L-03c): the
    /// peer it runs on may be an entity the action never touched otherwise. The child's paired to-one is set too
    /// (#572): the collection holding the child and the child's own navigation are the two sides of one pair.
    /// An owned part has one owner (#585): when the child names its owner
    /// (<paramref name="ownerNav"/>), a child already owned by another instance is refused with a
    /// <c>Link</c> failure instead of being held by two owners. The result is returned, so the
    /// caller propagates it.
    /// </summary>
    private static void AddAttachNavMethod(
        Entity entity,
        Relationship rel,
        Domain domain,
        INodeMetadataProvider? metadata,
        List<SubscriptionInfo>? subscriberSubs,
        string fieldName,
        Relationship? ownerNav,
        List<MethodDefinitionNode> methods) {
        var targetType = new NamedTypeReference(rel.Target.TypeName);
        var child = new Parameter("child", targetType);
        var targetEntity0 = domain.Types.OfType<Entity>()
            .FirstOrDefault(e => string.Equals(e.Name, rel.Target.TypeName, StringComparison.Ordinal));
        if (ownerNav is not null && targetEntity0 is not null && !IsNavigationEmitted(metadata, targetEntity0, ownerNav))
            ownerNav = null;
        var returnsResult = AttachReturnsResult(rel, rel.Target.TypeName, domain, metadata);
        var resultType = new NamedTypeReference("DomainResult");
        var body = new List<Node>();
        if (returnsResult && ownerNav is not null) {
            var owner = new Member(child, ToPascalCase(ownerNav.Name));
            Node ownerConflict = ownerNav.IsRequiredToOne()
                ? new NotEqual(owner, new ThisReference())
                : new Syntactic.And(
                    new NotEqual(owner, new Constant(null)),
                    new NotEqual(owner, new ThisReference()));
            body.Add(new IfStatement(
                ownerConflict,
                new Block([FailureLowering.Return(resultType, new FailureLowering.Spec(
                    FailureKind.Link,
                    new Constant(Relationship.OwnerViolationMessage(
                        rel.Name, rel.Target.TypeName, entity.Name)),
                    $"{entity.Name}.{rel.Name}",
                    Code: FailureCodes.At(domain.Name, $"{entity.Name}.{rel.Name}", FailureKind.Link)))])));
        }
        body.Add(new Invoke(
            new Member(new Member(new ThisReference(), fieldName), "Add"),
            [child]));
        var targetEntity = domain.Types.OfType<Entity>()
            .FirstOrDefault(e => string.Equals(e.Name, rel.Target.TypeName, StringComparison.Ordinal));
        var paired = targetEntity is null ? null : CreateInWiring.Inverse(entity, rel, targetEntity);
        if (paired is not null && !CreateInWiring.IsCollection(paired)
            && targetEntity is not null
            && IsNavigationEmitted(metadata, targetEntity, paired)) {
            body.Add(new Invoke(
                new Member(child, $"Attach{ToPascalCase(paired.Name)}"),
                [new ThisReference()]));
        }
        if (subscriberSubs is { Count: > 0 }) {
            foreach (var info in subscriberSubs
                .Where(i => SubscriptionUsesRegistry(i, metadata)
                    && string.Equals(i.Relationship.Name, rel.Name, StringComparison.Ordinal))
                .GroupBy(s => s.StageName)
                .Select(g => g.First())) {
                body.Add(new Invoke(
                    new Member(child, SubscriberRegisterMethodName(info)),
                    [new ThisReference()]));
            }
        }
        if (returnsResult)
            body.Add(DomainResultSuccess());
        methods.Add(new MethodDefinitionNode(
            $"Attach{ToPascalCase(rel.Name)}",
            returnsResult ? resultType : new TypeReference("void"),
            Parameters: [child],
            Body: new Block(body),
            AccessModifier: AccessModifier.Internal
        ));
    }

    /// <summary>
    /// The singular inverse of a collection navigation: <c>Attach{Nav}(child)</c> assigns the peer's
    /// to-one navigation and registers this entity's subscriptions on the child. The collection form
    /// above adds to the field; both are the wiring a factory calls for a supplied create argument
    /// (#572, #587).
    /// </summary>
    private static void AddAttachSingularNavMethod(
        Entity entity,
        Relationship rel,
        INodeMetadataProvider? metadata,
        List<SubscriptionInfo>? subscriberSubs,
        List<MethodDefinitionNode> methods) {
        var targetType = new NamedTypeReference(rel.Target.TypeName);
        var child = new Parameter("child", targetType);
        var body = new List<Node> {
            new Assignment(new Member(new ThisReference(), ToPascalCase(rel.Name)), child)
        };
        if (subscriberSubs is { Count: > 0 }) {
            foreach (var info in subscriberSubs
                .Where(i => SubscriptionUsesRegistry(i, metadata)
                    && string.Equals(i.Relationship.Name, rel.Name, StringComparison.Ordinal))
                .GroupBy(s => s.StageName)
                .Select(g => g.First())) {
                body.Add(new Invoke(
                    new Member(child, SubscriberRegisterMethodName(info)),
                    [new ThisReference()]));
            }
        }
        methods.Add(new MethodDefinitionNode(
            $"Attach{ToPascalCase(rel.Name)}",
            new TypeReference("void"),
            Parameters: [child],
            Body: new Block(body),
            AccessModifier: AccessModifier.Internal
        ));
    }

    /// <summary>
    /// The singular navigation on <paramref name="childEntity"/> that names the owner of the part
    /// <paramref name="owned"/>'s target: the one <c>via</c> declares, the one that declares
    /// <c>via</c> back, or the only singular navigation pointing back. Null when the part names no
    /// owner at all — then nothing records who owns it and neither host can refuse a second one.
    /// The emitted <c>Attach{Nav}</c> and the host's link door read this one answer (#585).
    /// </summary>
    internal static Relationship? OwnerNavigationOf(Entity childEntity, Relationship owned,
        INodeMetadataProvider? metadata = null) {
        static bool IsSingular(Relationship nav) =>
            nav.Cardinality is RelationshipCardinality.OneToOne or RelationshipCardinality.ManyToOne;

        var pointingBack = childEntity.Navigations
            .Where(nav => IsSingular(nav)
                && string.Equals(nav.Target.TypeName, owned.Source.TypeName, StringComparison.Ordinal)
                && !ReferenceEquals(nav, owned)
                && (metadata is null || IsNavigationEmitted(metadata, childEntity, nav)))
            .ToList();
        if (owned.Inverse is { Length: > 0 } declared)
            return pointingBack.FirstOrDefault(nav => string.Equals(nav.Name, declared, StringComparison.Ordinal));
        var declaring = pointingBack
            .Where(nav => string.Equals(nav.Inverse, owned.Name, StringComparison.Ordinal))
            .ToList();
        if (declaring.Count == 1)
            return declaring[0];
        return pointingBack.Count == 1 ? pointingBack[0] : null;
    }

    /// <summary>
    /// True when the collection <c>Attach{Nav}</c> emitted for <paramref name="rel"/> can refuse with a
    /// <c>Link</c> failure (an owned part whose peer to-one already names another owner, #585). An
    /// infallible attach is emitted as <c>void</c> and its call site emits no dead check.
    /// </summary>
    internal static bool AttachReturnsResult(Relationship rel, string childEntityName, Domain domain,
        INodeMetadataProvider? metadata = null) {
        if (!rel.SourceOwnsTarget)
            return false;
        var child = domain.Types.OfType<Entity>().FirstOrDefault(e =>
            string.Equals(e.Name, childEntityName, StringComparison.Ordinal));
        return child is not null && OwnerNavigationOf(child, rel, metadata) is not null;
    }

    /// <summary>
    /// The collection on <paramref name="peerEntity"/> that pairs with <paramref name="argument"/>: the one
    /// its <c>via</c> names, or the one that declares <c>via</c> back. With neither declaration the pairing is
    /// the only collection of the child's type, and on a self-relationship — where every navigation targets
    /// the child's type — only when nothing else points back: two candidates are ambiguous and nothing pairs.
    /// A target type is not a declaration, so the fallback never guesses past a second candidate (#584).
    /// <c>Unique</c> is set only for a determined answer, and the lowered module this emits is the one body
    /// both hosts run, so the interpreter and the printed C# pair a create argument the same way.
    /// </summary>
    internal static (Relationship? Unique, int Count) FindInverseCollectionInfo(
        Entity peerEntity, string childEntityName, Relationship? argument = null) {
        static bool IsCollection(Relationship nav) =>
            nav.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany;

        var pointingBack = peerEntity.Navigations
            .Where(nav => string.Equals(nav.Target.TypeName, childEntityName, StringComparison.Ordinal))
            .ToList();
        var candidates = pointingBack
            .Where(IsCollection)
            .Where(nav => argument is null || !ReferenceEquals(nav, argument))
            .ToList();

        if (argument is not null) {
            if (argument.Inverse is { Length: > 0 } declared) {
                var named = candidates.FirstOrDefault(nav => string.Equals(nav.Name, declared, StringComparison.Ordinal));
                return named is null ? (null, candidates.Count) : (named, 1);
            }
            var declaring = candidates
                .Where(nav => string.Equals(nav.Inverse, argument.Name, StringComparison.Ordinal))
                .ToList();
            if (declaring.Count == 1)
                return (declaring[0], 1);
        }

        var self = string.Equals(peerEntity.Name, childEntityName, StringComparison.Ordinal);
        if (self && pointingBack.Count > 1)
            return (null, candidates.Count);
        return candidates.Count == 1 ? (candidates[0], 1) : (null, candidates.Count);
    }

    /// <summary>The source collection of a create-in is dropped from the entity and its action does not
    /// return the created target: the child must still reach an EF host's unit of work, so the action
    /// records it on the entity and the generated handler attaches it to its DbSet.</summary>
    public static bool CapturesCreatedChild(Entity entity, Relationship relationship,
        NavigationPlanMetadata? plan) =>
        relationship.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany
        && !((plan ?? new NavigationPlanMetadata([])).IsEmitted(entity.Name, relationship.Name))
        && CreateInNeedsCapture(entity, relationship);

    public static bool NeedsCreatedChildCapture(Entity entity, NavigationPlanMetadata? plan) =>
        plan is not null && entity.Navigations.Any(rel => CapturesCreatedChild(entity, rel, plan));

    private static bool CreateInNeedsCapture(Entity entity, Relationship relationship) {
        var target = relationship.Target.TypeName;
        static bool HasCreateIn(IEnumerable<Effect> effects, string name) =>
            EffectHelpers.FlattenEffects(effects).Any(effect =>
                effect is CreateEntityInRelationshipEffect createIn
                && string.Equals(createIn.RelationshipName, name, StringComparison.Ordinal));
        static int CountCreateIn(IEnumerable<Effect> effects, string name) =>
            EffectHelpers.FlattenEffects(effects).Count(effect =>
                effect is CreateEntityInRelationshipEffect createIn
                && string.Equals(createIn.RelationshipName, name, StringComparison.Ordinal));
        foreach (var action in entity.Actions.Concat(entity.Stages.SelectMany(stage => stage.Actions))) {
            var count = CountCreateIn(action.Effects, relationship.Name);
            if (count == 0)
                continue;
            var returnsTarget = action.Result.Members is [{ Type: DomainTypeReference resultType }]
                && string.Equals(resultType.TypeName, target, StringComparison.Ordinal);
            if (count > 1 || !returnsTarget)
                return true;
        }
        foreach (var subscription in entity.Subscriptions)
            if (HasCreateIn(subscription.Effects, relationship.Name))
                return true;
        foreach (var stage in entity.Stages) {
            if (HasCreateIn(stage.OnEntryEffects, relationship.Name)
                || HasCreateIn(stage.OnExitEffects, relationship.Name))
                return true;
            foreach (var subscription in stage.Subscriptions)
                if (HasCreateIn(subscription.Effects, relationship.Name))
                    return true;
        }
        return false;
    }

    private static void AddCreatedChildCaptureMembers(List<FieldDefinitionNode> fields,
        List<MethodDefinitionNode> methods) {
        var objectType = TypeReference.To(typeof(object));
        var listType = new NamedTypeReference("List", TypeArguments: [objectType]);
        var field = new Member(new ThisReference(), "__createdEntities");
        fields.Add(new FieldDefinitionNode(
            "__createdEntities",
            new OptionalTypeReference(listType),
            AccessModifier: AccessModifier.Private));
        methods.Add(new MethodDefinitionNode(
            "__RecordCreated",
            new TypeReference("void"),
            Parameters: [new Parameter("created", objectType)],
            Body: new Block([
                new IfStatement(
                    new Equal(field, new Constant(null!)),
                    new Block([new Assignment(field, new New(listType))])),
                new Invoke(new Member(field, "Add"), new Variable("created")),
            ]),
            AccessModifier: AccessModifier.Internal));
        var taken = new Variable("taken");
        methods.Add(new MethodDefinitionNode(
            "__TakeCreated",
            new NamedTypeReference("IReadOnlyList", TypeArguments: [objectType]),
            Body: new Block([
                new IfStatement(
                    new Equal(field, new Constant(null!)),
                    new Block([new Return(new Invoke(
                        new Member(new NamedTypeReference("System.Array"), "Empty")) {
                            TypeArguments = [objectType]
                        })])),
                new Assignment(taken, field),
                new Assignment(field, new Constant(null!)),
                new Return(taken),
            ], [taken]),
            AccessModifier: AccessModifier.Internal));
    }

    /// <summary>The generated helper that stamps an actor navigation (#1504 D5).</summary>
    internal static string ActorStampMethodName(Relationship relationship) =>
        "__Stamp" + ToPascalCase(relationship.Name);

    /// <summary>True when <paramref name="relationship"/> is a to-one non-owned navigation to an actor entity.</summary>
    internal static bool IsActorStampNavigation(Relationship relationship, Domain domain) =>
        ActorStampFacts.IsStampShape(relationship, domain);

    /// <summary>True when an action actually stamps <paramref name="relationship"/> with <c>assign Nav to actor</c>.</summary>
    internal static bool IsStampedActorNavigation(Relationship relationship, Domain domain) =>
        ActorStampFacts.IsStamped(relationship, domain);

    /// <summary>True when <paramref name="inverse"/> on an actor is the paired inverse of an actor stamp navigation.</summary>
    private static bool IsActorStampInverse(Entity actorEntity, Relationship inverse, Domain domain) {
        if (actorEntity.Actor is null)
            return false;
        foreach (var stamp in domain.Types.OfType<Entity>().SelectMany(entity => entity.Navigations)) {
            if (!string.Equals(stamp.Target.TypeName, actorEntity.Name, StringComparison.Ordinal)
                || !IsStampedActorNavigation(stamp, domain))
                continue;
            var source = domain.Types.OfType<Entity>().FirstOrDefault(entity =>
                string.Equals(entity.Name, stamp.Source.TypeName, StringComparison.Ordinal));
            if (source is not null
                && ActorStampFacts.Inverse(source, stamp, domain) is { } paired
                && ReferenceEquals(paired, inverse))
                return true;
        }
        return false;
    }

    /// <summary>True when <paramref name="fieldName"/> is the collection field of an actor stamp inverse.</summary>
    internal static bool IsActorStampInverseField(Entity entity, string fieldName, Domain domain) {
        foreach (var navigation in entity.Navigations) {
            if (!CreateInWiring.IsCollection(navigation)
                || !string.Equals(
                    "_" + DomainTypeMapping.ToCamelCase(ToPascalCase(navigation.Name)),
                    fieldName,
                    StringComparison.Ordinal))
                continue;
            if (IsActorStampInverse(entity, navigation, domain))
                return true;
        }
        return false;
    }

    /// <summary>True when <paramref name="entity"/> has a stampable actor navigation named <paramref name="name"/>.</summary>
    internal static Relationship? FindActorStampNavigation(Entity entity, Domain domain, string name) =>
        entity.Navigations.FirstOrDefault(rel =>
            string.Equals(rel.Name, name, StringComparison.Ordinal)
            && IsActorStampNavigation(rel, domain));

    private static string ActorInverseAddMethod(Entity source, Relationship relationship) =>
        "__Add" + source.Name + ToPascalCase(relationship.Name);

    private static string ActorInverseRemoveMethod(Entity source, Relationship relationship) =>
        "__Remove" + source.Name + ToPascalCase(relationship.Name);

    private static string ActorInverseSetMethod(Entity source, Relationship relationship) =>
        "__Set" + source.Name + ToPascalCase(relationship.Name);

    /// <summary>
    /// Emits the stamp helpers (#1504 D5): on the source entity <c>__Stamp{Nav}(actor)</c> sets the
    /// navigation and keeps the paired inverse in step; on the target actor entity the inverse
    /// add/remove (collection) or set (singular) helpers do the other half. One body runs on both
    /// the VM and the printed C#.
    /// </summary>
    private static void AddActorStampMethods(
        Entity entity, Domain domain, IReadOnlyList<Relationship> domainRelationships,
        List<MethodDefinitionNode> methods) {
        var entityLookup = domain.Types.OfType<Entity>().ToDictionary(e => e.Name, StringComparer.Ordinal);
        foreach (var rel in domainRelationships) {
            if (!string.Equals(rel.Source.TypeName, entity.Name, StringComparison.Ordinal)
                || !IsStampedActorNavigation(rel, domain)
                || !entityLookup.TryGetValue(rel.Target.TypeName, out var target))
                continue;
            var propertyName = ToPascalCase(rel.Name);
            var actor = new Parameter("actor", new OptionalTypeReference(new NamedTypeReference(target.Name)));
            var old = new Variable("old");
            var variables = new List<Node> { old };
            var inverse = ActorStampFacts.Inverse(entity, rel, domain);
            var inverseIsCollection = inverse is not null && CreateInWiring.IsCollection(inverse);
            var body = new List<Node>();
            body.Add(new Assignment(old, new Member(new ThisReference(), propertyName)));
            body.Add(new IfStatement(
                new Invoke(
                    new Member(TypeReference.To(typeof(object)), "ReferenceEquals"),
                    [old, actor]),
                new Block([new Return(null)])));
            if (inverse is not null) {
                if (inverseIsCollection) {
                    body.Add(new IfStatement(
                        new Syntactic.Not(new Invoke(
                            new Member(TypeReference.To(typeof(object)), "ReferenceEquals"),
                            [old, new Constant(null)])),
                        new Block([new Invoke(
                            new Member(old, ActorInverseRemoveMethod(entity, rel)),
                            [new ThisReference()])])));
                }
                else {
                    // A singular inverse is one-to-one: clear the old actor's back-reference.
                    body.Add(new IfStatement(
                        new Syntactic.Not(new Invoke(
                            new Member(TypeReference.To(typeof(object)), "ReferenceEquals"),
                            [old, new Constant(null)])),
                        new Block([new Invoke(
                            new Member(old, ActorInverseSetMethod(entity, rel)),
                            [new Constant(null!)])])));
                    // The new actor may already point at another source; clear that source's stamp.
                    var prior = new Variable("prior");
                    variables.Add(prior);
                    body.Add(new IfStatement(
                        new Syntactic.Not(new Invoke(
                            new Member(TypeReference.To(typeof(object)), "ReferenceEquals"),
                            [actor, new Constant(null!)])),
                        new Block([
                            new Assignment(prior, new Member(actor, ToPascalCase(inverse.Name))),
                            new IfStatement(
                                new Syntactic.And(
                                    new Syntactic.Not(new Invoke(
                                        new Member(TypeReference.To(typeof(object)), "ReferenceEquals"),
                                        [prior, new Constant(null)])),
                                    new Syntactic.Not(new Invoke(
                                        new Member(TypeReference.To(typeof(object)), "ReferenceEquals"),
                                        [prior, new ThisReference()]))),
                                new Block([new Invoke(
                                    new Member(prior, ActorStampMethodName(rel)),
                                    [new Constant(null!)])])),
                        ])));
                }
            }
            Node assignedActor = rel.IsRequiredToOne() ? new NullForgiving(actor) : actor;
            body.Add(new Assignment(new Member(new ThisReference(), propertyName), assignedActor));
            if (inverse is not null) {
                var add = inverseIsCollection
                    ? ActorInverseAddMethod(entity, rel)
                    : ActorInverseSetMethod(entity, rel);
                body.Add(new IfStatement(
                    new Syntactic.Not(new Invoke(
                        new Member(TypeReference.To(typeof(object)), "ReferenceEquals"),
                        [actor, new Constant(null!)])),
                    new Block([new Invoke(new Member(actor, add), [new ThisReference()])])));
            }
            methods.Add(new MethodDefinitionNode(
                ActorStampMethodName(rel),
                new TypeReference("void"),
                Parameters: [actor],
                Body: new Block(body, variables),
                AccessModifier: AccessModifier.Internal));
        }
    }

    /// <summary>
    /// Emits on the actor target entity the inverse helpers its sources' stamp methods call:
    /// add/remove on a paired collection, or set on a paired singular navigation.
    /// </summary>
    private static void AddActorInverseMethods(
        Entity target, Domain domain, IReadOnlyList<Relationship> domainRelationships,
        List<MethodDefinitionNode> methods) {
        if (target.Actor is null)
            return;
        var entityLookup = domain.Types.OfType<Entity>().ToDictionary(e => e.Name, StringComparer.Ordinal);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stamp in domainRelationships) {
            if (!string.Equals(stamp.Target.TypeName, target.Name, StringComparison.Ordinal)
                || !IsStampedActorNavigation(stamp, domain)
                || !entityLookup.TryGetValue(stamp.Source.TypeName, out var source))
                continue;
            var inverse = ActorStampFacts.Inverse(source, stamp, domain);
            if (inverse is null
                || !emitted.Add(ActorInverseSetMethod(source, stamp) + "|" + CreateInWiring.IsCollection(inverse)))
                continue;
            AddActorInverseMethods(source, stamp, inverse, methods);
        }
    }

    private static void AddActorInverseMethods(
        Entity source, Relationship stamp, Relationship inverse,
        List<MethodDefinitionNode> methods) {
        var sourceType = new NamedTypeReference(source.Name);
        if (CreateInWiring.IsCollection(inverse)) {
            var fieldName = "_" + DomainTypeMapping.ToCamelCase(ToPascalCase(inverse.Name));
            Member Field() => new(new ThisReference(), fieldName);
            var addParam = new Parameter("source", sourceType);
            methods.Add(new MethodDefinitionNode(
                ActorInverseAddMethod(source, stamp),
                new TypeReference("void"),
                Parameters: [addParam],
                Body: new Block([
                    new ForEachLoop(
                        new Variable("existing"),
                        Field(),
                        new IfStatement(
                            new Invoke(
                                new Member(TypeReference.To(typeof(object)), "ReferenceEquals"),
                                [new Variable("existing"), addParam]),
                            new Block([new Return(null)]))),
                    new Invoke(new Member(Field(), "Add"), [addParam]),
                ]),
                AccessModifier: AccessModifier.Internal));

            var removeParam = new Parameter("source", sourceType);
            var kept = new Variable("kept");
            methods.Add(new MethodDefinitionNode(
                ActorInverseRemoveMethod(source, stamp),
                new TypeReference("void"),
                Parameters: [removeParam],
                Body: new Block([
                    new Assignment(kept, new New(new NamedTypeReference("List",
                        TypeArguments: [sourceType]))),
                    new ForEachLoop(
                        new Variable("existing"),
                        Field(),
                        new IfStatement(
                            new Syntactic.Not(new Invoke(
                                new Member(TypeReference.To(typeof(object)), "ReferenceEquals"),
                                [new Variable("existing"), removeParam])),
                            new Block([new Invoke(new Member(kept, "Add"), [new Variable("existing")])]))),
                    new Assignment(Field(), kept),
                ], [kept]),
                AccessModifier: AccessModifier.Internal));
            return;
        }

        var setParam = new Parameter("source", new OptionalTypeReference(sourceType));
        var inverseProperty = ToPascalCase(inverse.Name);
        var value = inverse.IsRequiredToOne()
            ? new NullForgiving(new Variable("source"))
            : (Node)new Variable("source");
        methods.Add(new MethodDefinitionNode(
            ActorInverseSetMethod(source, stamp),
            new TypeReference("void"),
            Parameters: [setParam],
            Body: new Block([
                new Assignment(new Member(new ThisReference(), inverseProperty), value),
            ]),
            AccessModifier: AccessModifier.Internal));
    }

    /// <summary>
    /// Emits the navigation properties (PascalCase; <c>IReadOnlyList</c> for collections)
    /// and the create-in / attach methods that go with a collection navigation.
    /// </summary>
    private static void AddNavigationMembers(
        Entity entity, Domain domain, IReadOnlyList<Relationship> domainRelationships,
        INodeMetadataProvider metadata, List<SubscriptionInfo>? subscriberSubs,
        List<PropertyDefinitionNode> props, List<FieldDefinitionNode> fields,
        List<MethodDefinitionNode> methods,
        ActionRollbackCatalog? rollbackCatalog = null) {
        var navigationPlan = metadata.GetModuleMetadata<NavigationPlanMetadata>();
        // ── Navigation properties (PascalCase; IReadOnlyList for collections) ──
        foreach (var rel in domainRelationships) {
            if (DirectRelationshipFacts.IsCrossDomain(domain, rel))
                continue;
            if (!string.Equals(rel.Source.TypeName, entity.Name, StringComparison.Ordinal))
                continue;

            var isMany = rel.Cardinality is RelationshipCardinality.OneToMany
                         or RelationshipCardinality.ManyToMany;
            var emitted = navigationPlan?.IsEmitted(entity.Name, rel.Name) ?? true;
            var createsIn = EffectHelpers.CreatesIn(entity, rel.Name);
            if (!emitted) {
                if (createsIn && isMany)
                    AddCreateNavMethod(entity, rel, domain, subscriberSubs, fieldName: null, methods, metadata, rollbackCatalog);
                else if (createsIn)
                    AddCreateSingularNavMethod(entity, rel, domain, subscriberSubs, methods, metadata, rollbackCatalog);
                continue;
            }
            var targetType = new NamedTypeReference(rel.Target.TypeName);
            var pascalName = ToPascalCase(rel.Name);
            var paramName = DomainTypeMapping.ToCamelCase(pascalName);
            var isUsed = navigationPlan?.IsUsed(entity.Name, rel.Name) ?? true;
            var isWriteOnly = navigationPlan is not null && !isUsed;
            var navigationAccess = isWriteOnly
                ? AccessModifier.Internal
                : DomainAccess.NavigationAccess(entity, targetType, domain);

            if (isMany) {
                // Collection nav: private field, IEnumerable<T> constructor param,
                // getter-only property. EF passes loaded items in via the constructor.
                var fieldName = $"_{paramName}";
                var listType = new NamedTypeReference("List",
                    TypeArguments: [targetType]);
                var readOnlyType = new NamedTypeReference("IReadOnlyList",
                    TypeArguments: [targetType]);
                var enumerableType = new NamedTypeReference("IEnumerable",
                    TypeArguments: [targetType]);

                fields.Add(new FieldDefinitionNode(
                    fieldName,
                    listType,
                    IsReadOnly: !IsActorStampInverse(entity, rel, domain),
                    AccessModifier: AccessModifier.Private
                ));

                // The getter hands out a copy, never the live List the field holds (#556, #541):
                // a downcast to List<T>/IList<T> would otherwise bypass every generated guard,
                // subscription registration and constraint. The printed C# replaces this copy with
                // one cached read-only view per instance (CSharpEmit), so both hosts stay safe.
                props.Add(new PropertyDefinitionNode(
                    pascalName, readOnlyType,
                    Getter: new PropertyGetterDefinitionNode(
                        Body: new New(
                            listType,
                            [new Member(new ThisReference(), fieldName)])),
                    IsReadOnly: true,
                    AccessModifier: navigationAccess
                ));

                // Create{Nav} is the typed create-in. A relationship with no create-in
                // on this entity does not get a factory (Order.CreateCustomer).
                if (createsIn)
                    AddCreateNavMethod(entity, rel, domain, subscriberSubs, fieldName, methods, metadata, rollbackCatalog);
                var attachChildEntity = domain.Types.OfType<Entity>()
                    .FirstOrDefault(e => string.Equals(e.Name, rel.Target.TypeName, StringComparison.Ordinal));
                var attachInverse = attachChildEntity is null ? null : CreateInWiring.Inverse(entity, rel, attachChildEntity);
                var attachNeedsLink = attachChildEntity is not null && attachInverse is not null
                    && !IsNavigationEmitted(metadata, attachChildEntity, attachInverse);
                if (isUsed || rel.Cardinality == RelationshipCardinality.ManyToMany
                    || (isWriteOnly && (attachNeedsLink || IsActorStampInverse(entity, rel, domain)))) {
                    AddAttachNavMethod(entity, rel, domain, metadata, subscriberSubs, fieldName,
                        attachChildEntity is null ? null : OwnerNavigationOf(attachChildEntity, rel, metadata), methods);
                }
            }
            else {
                // Singular nav: property with private setter (constructor param).
                // A required to-one is created non-null, so it is typed non-nullable with
                // the EF-materialization `null!` initializer; an optional/owned to-one stays
                // nullable because an unlinked hop can be absent (#936, #1600).
                var required = rel.IsRequiredToOne();
                if (createsIn)
                    AddCreateSingularNavMethod(entity, rel, domain, subscriberSubs, methods, metadata, rollbackCatalog);
                var singularTarget = domain.Types.OfType<Entity>()
                    .FirstOrDefault(e => string.Equals(e.Name, rel.Target.TypeName, StringComparison.Ordinal));
                var singularInverse = singularTarget is null ? null : CreateInWiring.Inverse(entity, rel, singularTarget);
                var singularNeedsLink = singularTarget is not null && singularInverse is not null
                    && !CreateInWiring.IsCollection(singularInverse)
                    && !IsNavigationEmitted(metadata, singularTarget, singularInverse);
                if (isUsed || (isWriteOnly && (singularNeedsLink || IsActorStampInverse(entity, rel, domain))))
                    AddAttachSingularNavMethod(entity, rel, metadata, subscriberSubs, methods);
                props.Add(new PropertyDefinitionNode(
                    pascalName, required ? targetType : new OptionalTypeReference(targetType),
                    Getter: new PropertyGetterDefinitionNode(),
                    Setter: new PropertySetterDefinitionNode(
                        AccessModifier: AccessModifier.Private),
                    Initializer: required
                        ? new Syntactic.PropertyInitializerDefinitionNode(
                            new Syntactic.NullForgiving(new Syntactic.Constant(null)))
                        : null,
                    AccessModifier: navigationAccess
                ));
            }
        }
    }
}