using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Constraints;
using Poly.DomainModeling.Meaning;

namespace Poly.DomainModeling.Analysis;

/// <summary>The generated surface a reserved name lands on.</summary>
internal enum ReservedKind {
    /// <summary>
    /// C# itself reserves the name: a member cannot carry its enclosing type's name (CS0542),
    /// and no enum member can be <c>value__</c>, the backing field every enum carries (CS0076).
    /// </summary>
    Language,

    /// <summary>A property, field, or method on the generated entity class.</summary>
    GeneratedMember,

    /// <summary>A top-level type the module emits next to the entity classes.</summary>
    GeneratedType,

    /// <summary>
    /// A type the generated entity class references by its simple name from inside a member
    /// body. A member of that name shadows the type in expression position: <c>AStage.One</c>
    /// then binds the property and fails (CS0117/CS1061/CS0120), while a type reference in a
    /// declaration compiles. This is the distinction round 1 of S-01 missed; the round-2
    /// probes in <c>NameScopeTests</c> pin each row.
    /// </summary>
    GeneratedReference,

    /// <summary>A namespace the generated C# imports.</summary>
    Namespace,
}

/// <summary>
/// One name the C# exporter generates, and the reason it is unavailable to the author.
/// <paramref name="AppliesTo"/> restricts a fixed row to the entities the emitter actually
/// generates it on; null means every entity. <paramref name="AppliesToAction"/> does the same for a
/// <see cref="ReservedKind.GeneratedReference"/> row against an action parameter; null means every action.
/// </summary>
internal sealed record ReservedName(
    string Name,
    ReservedKind Kind,
    string Reason,
    Func<Entity, Domain?, bool>? AppliesTo = null,
    Func<Ontology.Action, bool>? AppliesToAction = null);

/// <summary>
/// The tables of names the generated C# surface reserves (S-01, #528 #519; enum scope S-02,
/// #530). Every row is cited from the emitter that writes it; a name the emitter can generate
/// but these tables do not list is a defect, which
/// <c>NameScopeTests.EmitterParity_EntityMembers_AreReservedOrGap</c> pins.
///
/// <see cref="Fixed"/> holds the entity and module rows, in two scopes.
/// <see cref="ReservedKind.GeneratedType"/> and <see cref="ReservedKind.Namespace"/> are
/// module-scope names, checked against user types. <see cref="ReservedKind.Language"/>,
/// <see cref="ReservedKind.GeneratedMember"/> and <see cref="ReservedKind.GeneratedReference"/>
/// are member-scope names, checked against one entity's members. The round-2 probes
/// (<c>NameScopeTests</c>) split the last kind out of the first: a type a generated body calls
/// by its simple name from expression position is shadowed by a member of that name, while the
/// same type in a declaration is not.
///
/// <see cref="EnumFixed"/> is a <b>separate enum-scope table</b> (S-02): names C# reserves on
/// every enum's member list, checked against one <see cref="EnumType"/> through
/// <see cref="ForEnum"/>. <see cref="ReservedKind.Language"/> covers both surfaces — the
/// enclosing type's name on an entity (CS0542) and <c>value__</c> on an enum (CS0076).
///
/// C# keywords are deliberately absent (OQ-12b, E-10 owns escaping): <c>class</c> and
/// <c>event</c> are authorable and legal.
///
/// Subscription-derived names (handler <c>When…</c>, <c>Notify{Stage}Subscribers</c>,
/// <c>Register…Subscriber</c>, the registry field, <c>InitializeSubscriptions</c>, and the
/// notify cascade depth guard) are a named gap owned by S-05/L-14. <c>IsReservedExpressionWord</c>
/// on <see cref="StructuralDomainAnalyzer"/> stays a second, expression-only list (G-06/G-21).
/// </summary>
internal static class ReservedNames {
    /// <summary>The prefix reserved for generated members and locals (the handler locals <c>__linkedTarget</c>, <c>__linkedMatched</c> and <c>__previousStage</c>, and <c>__EnterInitialStage</c>).</summary>
    internal const string GeneratedMemberPrefix = "__";

    internal const string GeneratedMemberReason = "names beginning `__` are reserved for the generated surface";

    /// <summary>True when <paramref name="identity"/> carries the reserved generated-member prefix (L-03, D4).</summary>
    internal static bool IsGeneratedMemberName(string identity) =>
        identity.StartsWith(GeneratedMemberPrefix, StringComparison.Ordinal);

    private static readonly ReservedName[] Fixed = [
        // Create.cs:558 — every entity publishes the static Create factory.
        new("Create", ReservedKind.GeneratedMember, "the create factory"),
        // Stages.cs:105 — only an entity whose stage enum the emitter actually generates
        // (HasStages = stages exist and the single stage is not implicit).
        new("CurrentStage", ReservedKind.GeneratedMember, "the current-stage property",
            HasStages),
        // Invariants.cs:43 — only an entity with a `unique` property.
        new("EnsureUnique", ReservedKind.GeneratedMember, "the unique-assign invariant",
            static (entity, _) => HasUniqueProperty(entity)),
        // Stages.cs:49,83 with condition Stages.cs:39 — automatic transitions.
        new("NoteAutomaticStage", ReservedKind.GeneratedMember, "the automatic-transition guard",
            static (entity, _) => EffectHelpers.HasAutomaticTransitions(entity)),
        new("ClearAutomaticStageChain", ReservedKind.GeneratedMember, "the automatic-transition guard",
            static (entity, _) => EffectHelpers.HasAutomaticTransitions(entity)),
        // Stages.cs:41 — the chain field the guard nulls.
        new("_automaticStageChain", ReservedKind.GeneratedMember, "the automatic-transition chain field",
            static (entity, _) => EffectHelpers.HasAutomaticTransitions(entity)),
        // ActionState.cs — generated entity action-state rollback capture/restore members.
        new("CaptureActionState", ReservedKind.GeneratedMember, "the action-state rollback capture member"),
        new("RestoreActionState", ReservedKind.GeneratedMember, "the action-state rollback restore member"),
        // The Poly.Runtime result type the generated C# imports. A member of that name is
        // fine on its own; the member-scope row below covers the shapes whose generated
        // bodies call the non-generic form unqualified (probes b and b2).
        new("DomainResult", ReservedKind.GeneratedType,
            "collides with the Poly.Runtime type the generated C# imports"),
        // Invariants.cs:40,51,44 and Actions.cs:60,128 — a void action returns the
        // non-generic DomainResult and calls DomainResult.Success() from its body, and
        // EnsureUnique returns it, so a member of that name shadows the type in expression
        // position (CS1061). Probed: the fix-round-2 table in NameScopeTests. A typed action
        // prints DomainResult<T> only, which binds as a type even beside the member.
        new("DomainResult", ReservedKind.GeneratedReference,
            "shadows the DomainResult type the generated members call",
            static (entity, _) => EmitsUnqualifiedDomainResult(entity),
            static action => action.Result is not { Members.Count: > 0 }),
        // FailureLowering.Call — constraint failures print `Poly.Runtime.DomainFailure.<Kind>(...)`
        // from expression position inside the entity, where a member named Poly wins the name
        // (CS0120). Unconditional like System: the language shrinks by one member name.
        new("Poly", ReservedKind.GeneratedReference,
            "shadows the Poly.Runtime namespace the generated member bodies call"),
    ];

    private static readonly ReservedName GeneratedMemberRow =
        new(GeneratedMemberPrefix, ReservedKind.GeneratedMember, GeneratedMemberReason);

    /// <summary>
    /// Every fixed entity and module row, unfiltered by entity. The enum rows are
    /// <see cref="EnumFixed"/>, reached through <see cref="ForEnum"/>; they must stay out of this
    /// list, because <see cref="TryReserved(string, Entity, Domain?, out ReservedName)"/> maps
    /// <see cref="ReservedKind.Language"/> to the CS0542 (enclosing type) message.
    /// </summary>
    public static IReadOnlyList<ReservedName> All => Fixed;

    /// <summary>The fixed rows plus the target type system's contributed rows, when it has a provider rule.</summary>
    public static IReadOnlyList<ReservedName> AllFor(Poly.Introspection.ITypeSystem? target) =>
        target?.Rule<IReservedNameProvider>() is { } provider
            ? [.. Fixed, .. External(provider)]
            : Fixed;

    private static IEnumerable<ReservedName> External(IReservedNameProvider provider) {
        foreach (var rule in provider.Rows) {
            yield return new ReservedName(rule.Name, KindOf(rule.Surface), rule.Reason);
        }
    }

    private static ReservedKind KindOf(ReservedSurface surface) => surface switch {
        ReservedSurface.Language => ReservedKind.Language,
        ReservedSurface.Member => ReservedKind.GeneratedMember,
        ReservedSurface.Type => ReservedKind.GeneratedType,
        ReservedSurface.Reference => ReservedKind.GeneratedReference,
        ReservedSurface.Namespace => ReservedKind.Namespace,
        _ => throw new InvalidOperationException($"Unknown reserved surface '{surface}'."),
    };

    /// <summary>
    /// The names C# reserves on every enum's member list (S-02, #530). An enum member is a
    /// value, not a nested member, so the enclosing type's name is free — <c>E: enum { E, A }</c>
    /// compiles (the S-02 probe in <c>NameScopeTests</c>), unlike a class member (CS0542). The
    /// one reserved name is <c>value__</c>: every enum type carries that backing field, so a
    /// member of that name is CS0076. Probed. The row is fixed today; the parameter is kept so
    /// per-enum rows can land without a signature change.
    /// </summary>
    public static IReadOnlyList<ReservedName> ForEnum(EnumType enumType) => EnumFixed;

    // Enum-scope rows only. Keep them out of `Fixed`: `All` is the entity/module table, and the
    // entity reserved switch reads `Language` as CS0542, which does not describe CS0076.
    private static readonly ReservedName[] EnumFixed = [
        // CSharpWriter.cs:780-799 prints each member as an enum value; the C# type carries a
        // `value__` instance field of its own, so a member of that name is CS0076.
        new("value__", ReservedKind.Language, "the backing field every enum carries, CS0076"),
    ];

    /// <summary>
    /// True when <paramref name="identity"/> is a name <paramref name="action"/>'s method body calls from
    /// expression position (<c>Poly.Runtime…</c>, <c>System.…</c>, and <c>DomainResult.Success()</c> /
    /// <c>DomainResult.Failure(…)</c> in a void action): a parameter of that name shadows it inside the
    /// body. A <see cref="ReservedKind.GeneratedReference"/> row qualifies for every action unless its
    /// <see cref="ReservedName.AppliesToAction"/> says otherwise: the <c>DomainResult</c> row applies only to an
    /// action with no result members, because a typed action prints <c>DomainResult&lt;T&gt;</c>, which
    /// binds as a type beside the parameter.
    /// </summary>
    public static bool TryReservedAsActionParameter(
        string identity, Ontology.Action action, Domain? domain, Poly.Introspection.ITypeSystem? target, out ReservedName row) =>
        // A stage-dispatched method merged from a void and a typed copy is deliberately over-rejected.
        TryReservedInGeneratedBody(identity, domain, target,
            candidate => candidate.AppliesToAction is null || candidate.AppliesToAction(action), out row);

    /// <summary>
    /// True when <paramref name="identity"/>, as a subscription peer binder (<c>when Rel Stage as name</c>), would
    /// shadow a name the generated handler calls from expression position. The binder prints as the handler's
    /// parameter, and every handler body returns the non-generic <c>DomainResult</c>, so the rows are the
    /// action-parameter rows of a void action: one rule, one list.
    /// The fan-out <c>for Rel as name</c> and general <c>for name in Rel</c> binders need no row: they lower to a
    /// generated <c>target{N}</c> local, never to the authored name.
    /// </summary>
    public static bool TryReservedAsPeerBinder(
        string identity, Domain? domain, Poly.Introspection.ITypeSystem? target, out ReservedName row) =>
        TryReservedInGeneratedBody(identity, domain, target, static _ => true, out row);

    /// <summary>True for a row <see cref="TryReservedAsActionParameter"/> or <see cref="TryReservedAsPeerBinder"/> built for a stage enum.</summary>
    internal static bool IsStageEnumRow(ReservedName row) =>
        row.Reason.StartsWith("the generated stage enum", StringComparison.Ordinal);

    /// <summary>The entity whose generated stage enum type is named <paramref name="identity"/>, else null.</summary>
    private static string? StageEnumOwner(string identity, Domain domain) {
        foreach (var entity in domain.Types.OfType<Entity>())
            if (string.Equals(EntityStructureAnalyzer.StageEnumTypeNameFor(entity, domain), identity, StringComparison.Ordinal))
                return entity.Name;
        return null;
    }

    private static bool TryReservedInGeneratedBody(
        string identity, Domain? domain, Poly.Introspection.ITypeSystem? target,
        Func<ReservedName, bool> applies, out ReservedName row) {
        if (IsGeneratedMemberName(identity)) {
            row = GeneratedMemberRow;
            return true;
        }
        // A parameter or binder named EXACTLY like a generated stage enum type shadows it where an action or handler reads
        // that enum (`ActivityStage.Open`). The set is the domain's: the names the emitter gives, from one function.
        if (domain is not null && StageEnumOwner(identity, domain) is { } owner) {
            row = new ReservedName(identity, ReservedKind.GeneratedReference,
                $"the generated stage enum of entity '{owner}'");
            return true;
        }
        foreach (var candidate in AllFor(target)) {
            if (candidate.Kind != ReservedKind.GeneratedReference)
                continue;
            if (!string.Equals(candidate.Name, identity, StringComparison.Ordinal))
                continue;
            if (!applies(candidate))
                continue;
            row = candidate;
            return true;
        }
        row = null!;
        return false;
    }

    /// <summary>True when <paramref name="identity"/> is reserved on <paramref name="owner"/>.</summary>
    public static bool TryReserved(string identity, EnumType owner, out ReservedName row) =>
        TryReserved(identity, ForEnum(owner), out row);

    /// <summary>
    /// True when a stage name cannot become a member of the generated <c>{Entity}Stage</c> enum
    /// (S-17, #797): a stage name is an enum member, so the enum-scope rows apply.
    /// </summary>
    public static bool TryReservedAsStageName(string identity, out ReservedName row) =>
        TryReserved(identity, EnumFixed, out row);

    private static bool TryReserved(string identity, IReadOnlyList<ReservedName> rows, out ReservedName row) {
        foreach (var candidate in rows) {
            if (!string.Equals(candidate.Name, identity, StringComparison.Ordinal))
                continue;
            row = candidate;
            return true;
        }
        row = null!;
        return false;
    }

    /// <summary>
    /// The rows that apply to <paramref name="entity"/>: the fixed rows its shape triggers,
    /// its own name, its stage enum, and the per-navigation members and factories.
    /// Reconciliation source for the emitter-parity test. <paramref name="domain"/> is
    /// needed to tell an implicit single stage (no enum, no <c>CurrentStage</c>) from a
    /// generated one; null skips the subscription-watch check of that test.
    /// </summary>
    public static IReadOnlyList<ReservedName> ForEntity(
        Entity entity, Domain? domain = null, Poly.Introspection.ITypeSystem? target = null) =>
        [.. Rows(entity, domain, includeNavigationProperty: true, target)];

    /// <summary>
    /// True when <paramref name="identity"/> is reserved on <paramref name="owner"/>. A
    /// <see cref="ReservedKind.Language"/>, <see cref="ReservedKind.GeneratedMember"/> or
    /// <see cref="ReservedKind.GeneratedReference"/> row collides with a member;
    /// <see cref="ReservedKind.GeneratedType"/> and <see cref="ReservedKind.Namespace"/> are
    /// module-scope names, and a member that merely shares one of those compiles. Round-2
    /// probes: a <c>ConstraintFailureException</c> property compiles beside a void action's
    /// create-in and beside a stage-entry assign guard, so it keeps no member row; a
    /// <c>DomainResult</c> property compiles beside a typed action, whose body prints only
    /// <c>DomainResult&lt;T&gt;</c>, but not beside a void action or a unique property. A
    /// navigation's own generated property is not listed here either: it is the member
    /// itself, not a name it can collide with. Its backing collection field is listed.
    /// </summary>
    public static bool TryReserved(
        string identity, Entity owner, Domain? domain, Poly.Introspection.ITypeSystem? target, out ReservedName row) {
        if (IsGeneratedMemberName(identity)) {
            row = GeneratedMemberRow;
            return true;
        }
        foreach (var candidate in Rows(owner, domain, includeNavigationProperty: false, target)) {
            if (candidate.Kind is not (ReservedKind.Language or ReservedKind.GeneratedMember
                or ReservedKind.GeneratedReference))
                continue;
            if (!string.Equals(candidate.Name, identity, StringComparison.Ordinal))
                continue;
            row = candidate;
            return true;
        }
        row = null!;
        return false;
    }

    /// <summary>
    /// The emitter's own condition for <c>CurrentStage</c> and <c>{Entity}Stage</c>
    /// (<c>EntityStructureAnalyzer.cs:63</c>, <c>Stages.cs:100</c>): an implicit single
    /// stage emits neither.
    /// </summary>
    internal static bool HasStages(Entity entity, Domain? domain) =>
        entity.Stages.Count > 0 && !EntityStructureAnalyzer.IsImplicitStage(entity, domain);

    private static bool HasUniqueProperty(Entity entity) =>
        entity.Properties.Any(static prop => prop.Constraints.OfType<UniqueConstraint>().Any());

    /// <summary>
    /// Entity and stage actions with no result members (<c>Actions.cs:60</c>) return the
    /// non-generic <c>DomainResult</c> and call <c>DomainResult.Success()</c> from the body;
    /// <c>EnsureUnique</c> (<c>Invariants.cs:44</c>) returns it too. Those are the only
    /// unqualified references the generated class prints.
    /// </summary>
    private static bool EmitsUnqualifiedDomainResult(Entity entity) =>
        HasUniqueProperty(entity)
        || entity.Actions.Concat(entity.Stages.SelectMany(static stage => stage.Actions))
            .Any(static action => action.Result is not { Members.Count: > 0 });

    private static IEnumerable<ReservedName> Rows(
        Entity entity, Domain? domain, bool includeNavigationProperty, Poly.Introspection.ITypeSystem? target) {
        foreach (var row in AllFor(target)) {
            if (row.AppliesTo is null || row.AppliesTo(entity, domain))
                yield return row;
        }

        // #528: CS0542 — a member cannot be named like its enclosing type.
        yield return new ReservedName(entity.Name, ReservedKind.Language, "the enclosing type's name");

        // Stages.cs:16,102 with EntityStructureMetadata.cs:30. Create.cs prints
        // `this.CurrentStage = {Entity}Stage.<Initial>;` in the constructor's body for every
        // generated stage enum, which is expression position: a member of the enum's name
        // binds instead of the type (probed a).
        if (HasStages(entity, domain))
            yield return new ReservedName(
                StageEnumName.Default(entity.Name), ReservedKind.GeneratedReference,
                "the stage enum generated for this entity");

        // #890: a subscription handler for a peer reads that peer's enum from expression position
        // (`BookStage.Out`), so a member named like ANY generated stage enum of the domain shadows it
        // (CS1061). The action-parameter and peer-binder rules already cover the domain-wide set
        // (StageEnumOwner); this closes the member scope over the same names, from the same function.
        if (domain is not null)
            foreach (var other in domain.Types.OfType<Entity>()) {
                if (ReferenceEquals(other, entity) || !HasStages(other, domain))
                    continue;
                yield return new ReservedName(
                    StageEnumName.Default(other.Name), ReservedKind.GeneratedReference,
                    $"the generated stage enum of entity '{other.Name}'");
            }

        // ActionArgumentValidation.MethodName — shared argument validation emitted for actions
        // with entry guards or leading client-only guards. The `__` prefix already reserves any
        // authored use; the row keeps the emitter-parity table explicit.
        foreach (var actionName in entity.Actions
                     .Concat(entity.Stages.SelectMany(static stage => stage.Actions))
                     .Select(static action => action.Name)
                     .Distinct(StringComparer.Ordinal)) {
            yield return new ReservedName(
                $"__Validate{actionName}", ReservedKind.GeneratedMember,
                "the shared action argument validation method");
        }

        foreach (var nav in entity.Navigations) {
            // Relationships.cs:143,164,184.
            var pascalName = DomainTypeMapping.ToPascalCase(nav.Name);
            // Create.cs:61; the factory exists only for a nav something creates in (Relationships.cs:173,182).
            if (EffectHelpers.CreatesIn(entity, nav.Name))
                yield return new ReservedName($"Create{pascalName}", ReservedKind.GeneratedMember, "the create-in factory");
            // Relationships.cs:39 — every navigation, collection or singular (#572, #587).
            yield return new ReservedName($"Attach{pascalName}", ReservedKind.GeneratedMember, "the attach method");
            if (includeNavigationProperty)
                yield return new ReservedName(pascalName, ReservedKind.GeneratedMember, "the navigation property");
            // Relationships.cs:149 — the backing field is its own member, so it is always checked.
            if (nav.Cardinality is RelationshipCardinality.OneToMany or RelationshipCardinality.ManyToMany) {
                yield return new ReservedName(
                    $"_{DomainTypeMapping.ToCamelCase(pascalName)}", ReservedKind.GeneratedMember,
                    "the navigation collection field");
            }
        }
    }
}