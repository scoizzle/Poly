namespace Poly.DomainModeling.Analysis;

internal static class DomainModelDiagnosticCodes {
    /// <summary>
    /// A named constrained type or property reference does not target a valid scalar/enum
    /// property or named type (unknown owner/property, navigation/collection/entity/value-object
    /// property, or an unknown named type base).
    /// </summary>
    public const string InvalidTypeReference = "DMTYPE001";

    /// <summary>A cyclic named-type or property-reference chain, reported with its path.</summary>
    public const string TypeReferenceCycle = "DMTYPE002";

    /// <summary>
    /// The inherited and local value constraints of a named type or property reference have a
    /// provably empty intersection.
    /// </summary>
    public const string UnsatisfiableTypeConstraints = "DMTYPE003";

    /// <summary>
    /// A named constrained type declaration uses a slot or lifecycle facet (<c>optional</c>,
    /// <c>unique</c>, <c>prefixed</c>, <c>default</c>) where only value facets are legal.
    /// </summary>
    public const string InvalidTypeFacet = "DMTYPE004";

    /// <summary>
    /// A cross-domain property reference names a non-public, unexported or missing producer
    /// field, or an imported field carries no exported value facts.
    /// </summary>
    public const string UnexportedContractTypeReference = "DMTYPE005";

    public const string StructuralDuplicate = "DMSTR001";
    public const string StructuralCycle = "DMSTR002";
    public const string StructuralOwnership = "DMSTR003";
    /// <summary>
    /// A user-declared type reuses a name lowering emits at module scope:
    /// <c>{Entity}Stage</c> for an entity whose stage enum is generated (not an implicit
    /// single stage), <c>DomainResult</c> / <c>DomainResult&lt;T&gt;</c>,
    /// <c>ConstraintFailureException</c>, or the <c>System</c> namespace the generated C#
    /// imports.
    /// </summary>
    public const string ReservedGeneratedName = "DMSTR004";
    /// <summary>
    /// A collection navigation's generated C# member name (PascalCase of the nav) equals
    /// the name of the entity type it points at, and lowering emits a create-in factory
    /// for that nav. The collection member's type (<c>IReadOnlyList&lt;T&gt;</c>) differs
    /// from its name, so C#'s Color Color rule does not apply, and the unqualified
    /// <c>{Type}.Create(...)</c> factory call binds to the member — the generated host
    /// does not compile. Singular navs are exempt (their member type is the target type).
    /// </summary>
    public const string NavigationShadowsEntityType = "DMSTR005";

    /// <summary>
    /// An entity property is typed as a domain <c>value</c> type. A value type is a
    /// contract payload / action parameter with no storage representation, so a stored
    /// column for it cannot be mapped (the host throws on first use).
    /// </summary>
    public const string StoredValueTypeProperty = "DMSTR006";

    /// <summary>
    /// An entity's key designation (<c>Entity.KeyProperties</c>, #405) is malformed: it names no
    /// member, or a member that is optional, assigned by an effect (not immutable), a collection
    /// navigation, or a navigation whose target entity has no key. A duplicate member is
    /// <see cref="StructuralDuplicate"/> and a navigation-key cycle is <see cref="StructuralCycle"/>.
    /// </summary>
    public const string InvalidKeyDesignation = "DMSTR007";

    /// <summary>
    /// An entity's <c>initial(Stage)</c> designation (#675) names no stage of that entity, or the
    /// entity declares none. <see cref="Ontology.Entity.InitialStage"/> falls back to the first
    /// declared stage so create still works; this is the error that says the designation is wrong.
    /// </summary>
    public const string InvalidInitialStageDesignation = "DMINI001";

    /// <summary>
    /// Two members of one entity share a generated identifier: the C# member name (a
    /// property and a navigation are PascalCased, an action and a policy keep theirs) or the
    /// constructor-parameter name (<c>ToCamelCase</c>). The two names differ
    /// but the emitter derives one identifier for both (CS0102/CS0100).
    /// </summary>
    public const string GeneratedIdentifierCollision = "DMSTR008";

    /// <summary>
    /// A member's generated identity is a name the exporter reserves on the entity (the
    /// <c>Create</c> factory, <c>CurrentStage</c>, <c>EnsureUnique</c>, a navigation's
    /// <c>Create{Name}</c>/<c>Attach{Name}</c>/member/field, the automatic-transition guard,
    /// the <c>{Entity}Stage</c> enum) or the entity's own name (CS0542). On an enum it is a
    /// name C# reserves on every enum member list: <c>value__</c>, the backing field, which is
    /// CS0076 (S-02, #530). The enum's own name is not reserved — an enum member is a value,
    /// not a nested member, so <c>E: enum { E }</c> compiles. An action parameter named like a
    /// generated reference (<c>Poly</c>, <c>System</c>) shadows it inside the method body and is
    /// reported under this code too.
    /// </summary>
    public const string ReservedMemberName = "DMSTR009";

    /// <summary>
    /// An entity type is the target of two or more owner navigations (S-12, #585): an owned
    /// target has exactly one owner navigation. Two <c>owned</c> navigations to one type —
    /// on different entities or on one — leave the single-owner rule unlowerable. Keep one
    /// <c>owned</c> and make the other a plain reference. A self-owning navigation is one
    /// edge and is legal.
    /// </summary>
    public const string OwnedTargetMultipleOwners = "DMSTR010";

    /// <summary>
    /// A value type used as an action payload (an action parameter, or a contract payload bound to
    /// one) contains itself, directly or through other value types: <c>Link { Next: Link }</c>, or
    /// <c>A { B: B }</c> with <c>B { A: A }</c>. The payload's member constraints are checked
    /// recursively, so the walk never terminates and Lower cannot produce a sound guard. An error,
    /// positioned on the parameter; the fix is to break the cycle.
    /// </summary>
    public const string SelfContainingValuePayload = "DMSTR011";

    /// <summary>
    /// A workspace non-root entity has no reachable public creation path: its only factory is the
    /// internal child factory that attaches it into an owning parent collection, and no action
    /// reachable from a root creates it. A warning positioned on the entity; add a creating action
    /// on the owning aggregate or make the entity a root.
    /// </summary>
    public const string UncreatableEntity = "DMSTR012";

    /// <summary>
    /// A workspace entity policy has a construction-invariant shape and reads a navigation Create
    /// cannot soundly enforce: a cross-entity path beyond a constructor-supplied to-one reference, or
    /// a collection/quantifier, owned access or parameter read through a navigation. An error positioned
    /// on the policy; express the invariant over constructor inputs or keep the policy as an action predicate.
    /// </summary>
    public const string UnsupportedConstructionInvariant = "DMSTR013";

    /// <summary>
    /// An entity's actor metadata (<see cref="Ontology.ActorMetadata"/>, #1504) is malformed: the
    /// principal key is missing, not an own property, optional, prefixed, non-Text, or assigned by an
    /// effect; or a claim is blank, repeated, the key, not an own property, or prefixed.
    /// </summary>
    public const string InvalidActorMetadata = "DMSTR014";

    // Named read-only views (#1826 / #1865).

    /// <summary>A view name is declared more than once or collides with another domain-level name.</summary>
    public const string ViewDuplicateName = "DMVIEW001";

    /// <summary>A view declares the same parameter name more than once.</summary>
    public const string ViewDuplicateParameter = "DMVIEW002";

    /// <summary>A view member (parameter, source, field) name collides or is declared twice.</summary>
    public const string ViewDuplicateMember = "DMVIEW003";

    /// <summary>A view route path is missing, malformed, or its placeholders do not match the parameters.</summary>
    public const string ViewInvalidRoute = "DMVIEW004";

    /// <summary>A view source entity is not an imported public keyed entity.</summary>
    public const string ViewUnknownSource = "DMVIEW005";

    /// <summary>A view source names an imported entity whose key is composite; slice 2 supports one key column.</summary>
    public const string ViewCompositeKey = "DMVIEW006";

    /// <summary>A view source names a key field that is not the imported entity's single key field.</summary>
    public const string ViewInvalidKeyField = "DMVIEW007";

    /// <summary>A view source's parameter type does not match the imported entity's key field type.</summary>
    public const string ViewKeyTypeMismatch = "DMVIEW008";

    /// <summary>A view field reads a source or member the imported surface does not export.</summary>
    public const string ViewUnknownField = "DMVIEW009";

    /// <summary>A view's <c>notFoundNull</c> code is present but blank.</summary>
    public const string ViewInvalidNotFoundNull = "DMVIEW010";

    /// <summary>A view source names a parameter the view does not declare.</summary>
    public const string ViewUnknownParameter = "DMVIEW011";

    /// <summary>A view is declared in a domain that loads storage or a storage vendor; views cannot persist.</summary>
    public const string ViewStorageUnsupported = "DMVIEW012";

    /// <summary>A view failure mapping has an invalid code, status, alias, or duplicate mapping.</summary>
    public const string ViewInvalidFailure = "DMVIEW013";

    // Composition action routes (#1826 / #1862).

    /// <summary>A routed action is declared in a domain that loads storage or a storage vendor.</summary>
    public const string ActionRouteStorageUnsupported = "DMACT001";

    /// <summary>An action route path is missing, malformed, duplicated, or its placeholders do not bind its parameters.</summary>
    public const string ActionRouteInvalidRoute = "DMACT002";

    /// <summary>A routed action names a response or stage shape a composition action route cannot serve.</summary>
    public const string ActionRouteUnsupportedShape = "DMACT003";

    /// <summary>A routed action has more than one request body parameter or a non-payload request type.</summary>
    public const string ActionRouteRequestUnsupported = "DMACT004";

    /// <summary>A routed action's response view parameters do not match its route bindings.</summary>
    public const string ActionRouteViewMismatch = "DMACT005";

    /// <summary>A composition action declares a route without the domain opting into <c>uses http</c>.</summary>
    public const string ActionRouteHttpRequired = "DMACT006";

    /// <summary>An action route failure mapping has an invalid code, status, alias, or duplicate mapping.</summary>
    public const string ActionRouteInvalidFailure = "DMACT007";

    // Failure messages (#1982).

    /// <summary>A catalog tail names a key (or, code-keyed, a failure code) with no locale entry, or a culture entry has no locale entry.</summary>
    public const string FailureMessageMissingKey = "DMMSG001";

    /// <summary>One message key is declared twice in the same culture, within a catalog or across catalogs.</summary>
    public const string FailureMessageDuplicateKey = "DMMSG002";

    /// <summary>A culture entry uses a placeholder its locale entry does not capture.</summary>
    public const string FailureMessagePlaceholderMismatch = "DMMSG003";

    /// <summary>A catalog entry no guard or policy raises (warning).</summary>
    public const string FailureMessageUnusedEntry = "DMMSG004";

    /// <summary>A message placeholder is not a scalar value (a collection, an entity, a value type or Binary).</summary>
    public const string FailureMessagePlaceholderNotInterpolable = "DMMSG005";

    /// <summary>A catalog is named like a type, property, navigation or parameter, so an <c>or</c> tail would be ambiguous.</summary>
    public const string FailureMessageCatalogNameCollision = "DMMSG006";

    // Realtime hubs (#1826 / #1867).

    /// <summary>A hub declaration is malformed, duplicated, persistent, missing http, or names an invalid group/method.</summary>
    public const string HubInvalid = "DMHUB001";

    /// <summary>A hub statement names a group the hub does not declare.</summary>
    public const string HubUnknownGroup = "DMHUB002";

    /// <summary>A notice's <c>after</c> clause names no routed action on the composition domain.</summary>
    public const string HubUnknownAction = "DMHUB003";

    /// <summary>A hub field cannot bind to the notice action's inputs or response view, or its group key type disagrees.</summary>
    public const string HubUnknownField = "DMHUB004";

    /// <summary>A presence declaration does not have the key field plus Text actorName and Boolean proposing.</summary>
    public const string HubPresenceShape = "DMHUB005";

    /// <summary>A hub require names an unknown, non-actor or non-principal-only policy, or repeats one.</summary>
    public const string HubInvalidPolicy = "DMHUB006";

    // In-process port operations (#1826 / #1868).

    /// <summary>A port declaration is malformed, duplicated, persistent, missing http, or names an invalid operation/route.</summary>
    public const string PortInvalid = "DMPORT001";

    /// <summary>A port operation parameter/path binding is duplicated, undeclared, or has an unsupported type.</summary>
    public const string PortInvalidParameter = "DMPORT002";

    /// <summary>A port operation request body or result must be a local value type, and at most one request body is allowed.</summary>
    public const string PortUnsupportedType = "DMPORT003";

    /// <summary>A port request body field uses a constraint the modeled port validator cannot check faithfully.</summary>
    public const string PortUnsupportedConstraint = "DMPORT004";

    // Modeled idempotent seeds (#1826 / #1868).

    /// <summary>A seed declaration is malformed, duplicated, non-persistent, or has an invalid natural key/name.</summary>
    public const string SeedInvalid = "DMSEED001";

    /// <summary>A seed record/field names an unknown entity, non-create field, or duplicate field.</summary>
    public const string SeedUnknownEntityOrField = "DMSEED002";

    /// <summary>A seed value or natural key does not match its create slot type, or a required slot is missing.</summary>
    public const string SeedValueMismatch = "DMSEED003";

    /// <summary>Seed records have a duplicate natural key, a broken reference, or a reference cycle.</summary>
    public const string SeedDependency = "DMSEED004";

    public const string SemanticTypeCompatibility = "DMSEM003";
    public const string SemanticConstraintMismatch = "DMSEM004";
    public const string SemanticReferenceResolution = "DMSEM005";

    /// <summary>
    /// The analyzer cannot determine the type of an expression a consumer needs (T-05b): an unknown name with no
    /// other diagnostic, a path the type model cannot follow, an operator with no definition for its operands, a
    /// declared type the model cannot represent. Reported only when no other error explains the same expression.
    /// </summary>
    public const string SemanticUntypedExpression = "DMSEM006";

    /// <summary>
    /// An action-local <c>require</c> guard reads a name that is both a parameter of the action and a member
    /// (property or navigation) of its entity. Lowering would silently pick the parameter, so the ambiguity is
    /// refused with a positioned error; rename the parameter or the entity member.
    /// </summary>
    public const string AmbiguousGuardName = "DMSEM007";

    /// <summary>
    /// A named policy reaches itself through policy references (directly, through other policies, or
    /// across a to-one navigation path). Recursive policy references are refused fail-closed, so a
    /// path hop back to an enclosing policy is refused statically even though a finite linked chain
    /// could terminate; break the reference chain.
    /// </summary>
    public const string PolicyReferenceCycle = "DMSEM008";

    /// <summary>A comparison has the same expression on both sides (<c>x == x</c>), so its verdict is constant.</summary>
    public const string SelfComparison = "DMSEM009";

    /// <summary>
    /// An integral division is stored into a Decimal (T-07a, #657): the quotient truncates before it widens, so
    /// <c>assign D to 7 / 2</c> stores 3. A warning; give one operand a Decimal to divide exactly.
    /// </summary>
    public const string NumericIntegerDivisionIntoDecimal = "DMNUM001";

    /// <summary>
    /// #502: numeric division or modulo by zero. A literal zero divisor is an error; a divisor whose
    /// interval can include zero is a warning unless a declared range or guard proves it nonzero.
    /// </summary>
    public const string DivisionByZero = "DMNUM002";

    // #406 function calls (DMFUN): a declared function is callable from a domain expression.

    /// <summary>A call names a function the domain does not declare.</summary>
    public const string FunctionUnknown = "DMFUN001";
    /// <summary>A call passes a different number of arguments than the function declares.</summary>
    public const string FunctionArity = "DMFUN002";
    /// <summary>A call argument's type is not assignable to the declared parameter type.</summary>
    public const string FunctionArgumentType = "DMFUN003";
    /// <summary>
    /// A function reaches itself through calls (directly or through other functions). v1 rejects
    /// recursion (#406): a body is one expression with no base-case control flow, so every
    /// recursive function would diverge, and lowering would inline without end.
    /// </summary>
    public const string FunctionRecursion = "DMFUN004";
    /// <summary>
    /// A function body names something other than its parameters (an entity property, a
    /// relationship, a quantifier, a clock). Functions are pure: they have no subject entity.
    /// </summary>
    public const string FunctionImpureBody = "DMFUN005";
    /// <summary>A function body's type is not assignable to the declared return type.</summary>
    public const string FunctionReturnType = "DMFUN006";
    /// <summary>Two functions declare the same name.</summary>
    public const string FunctionDuplicate = "DMFUN007";
    /// <summary>A call sits where lowering cannot place it (a property default).</summary>
    public const string FunctionCallPosition = "DMFUN008";

    public const string EffectBinding = "DMEFF001";
    public const string EffectUnsatisfiedRequirement = "DMEFF002";
    public const string EffectPrePostCondition = "DMEFF003";
    public const string EffectUnusedParameter = "DMEFF004";

    public const string ConstraintSatisfiability = "DMCS001";
    public const string ConstraintFixedPoint = "DMCS002";
    public const string ConstraintUndecided = "DMCS003";

    public const string ContractIntegration = "DMCON001";

    /// <summary>
    /// A <see cref="DiagnosticAllowance"/> that acknowledged no analysis diagnostic this analysis
    /// emitted (wrong code or path, the finding stopped firing, or no non-blank provenance ids).
    /// An error, and not itself acknowledgeable.
    /// </summary>
    public const string UnusedDiagnosticAllowance = "DMALW001";

    /// <summary>
    /// A public member's exported signature names a type that is internal to the declaring
    /// domain. The exported contract must be closed (decision 12, #417): mark the named type
    /// <c>public</c> rather than adding an exception.
    /// </summary>
    public const string PublicSurfaceNotClosed = "DMCON002";

    /// <summary>
    /// A public action sits on an internal entity. A public entity exports its name and
    /// its public actions (#418, decision 13), so a public action must be reachable
    /// through public; the export never projects an action through an internal owner.
    /// </summary>
    public const string PublicMemberOnInternalOwner = "DMCON003";

    /// <summary>
    /// A <c>uses</c> id loaded a package that declares host targets, and the host target is
    /// absent or not among them (spike #413 decisions 3 and 7, #424). The target is a host fact:
    /// <c>uses posix</c> imports the package and never chooses the OS. The fix is to pass the
    /// host target (or load the package for it), not to change the <c>uses</c> line.
    /// </summary>
    public const string PlatformTargetMismatch = "DMCON004";

    /// <summary>
    /// A bind names an imported contract that is not registered in the domain (no <c>uses</c> or
    /// contract block seeded it). Split from <see cref="ContractIntegration"/> by #422 so the
    /// unresolved-reference case is acknowledgeable as a tolerance fact without covering the
    /// package-metadata, payload-type, and signature errors that share the old code.
    /// </summary>
    public const string ContractReferenceUnresolved = "DMCON005";

    // #420 takes 010-013 after #424's 004; #422 takes 005; 006-009 stay free.

    /// <summary>
    /// A <c>uses</c> pin does not match the loaded surface: the author pinned a version the
    /// package does not publish, or a fingerprint the current export does not compute.
    /// </summary>
    public const string ContractPinMismatch = "DMCON010";

    /// <summary>
    /// A bind named the original action and more than one exported endpoint accepted the
    /// parameter type; the unique most-constrained payload was chosen. Advisory: names the
    /// choice so a reviewer sees it.
    /// </summary>
    public const string ContractOverloadSelected = "DMCON011";

    /// <summary>
    /// A bind named the original action and several exported endpoints accepted the parameter
    /// type, but none was more constrained than the others. Naming one exported endpoint is
    /// the only sound fix.
    /// </summary>
    public const string ContractOverloadAmbiguous = "DMCON012";

    /// <summary>
    /// A bind names an endpoint the loaded contract does not have (or an original action no
    /// exported endpoint carries).
    /// </summary>
    public const string ContractEndpointNotOnSurface = "DMCON013";

    /// <summary>
    /// #425: the caller's argument is provably disjoint from a public payload constraint or a
    /// readable public precondition, or the contributed body provably writes a payload member
    /// outside a declared constraint or nulls a required one. An error: Lower refuses.
    /// </summary>
    public const string ContractBoundaryViolation = "DMCON014";

    /// <summary>
    /// #425: a boundary obligation the merge cannot decide, or one not readable from the
    /// argument, or a contributed-body write or payload escape the walk cannot decide (a surface-only
    /// contribution has no body and is silent). A warning: Lower is not
    /// blocked, and an allowance is not a way to clear it (#422 owns tolerance).
    /// </summary>
    public const string ContractBoundaryUnknown = "DMCON015";

    /// <summary>
    /// #426: an expression call that names an imported contract endpoint. Slice 1 only resolves
    /// and records it; nothing lowers it yet, so analysis rejects it in every position (shipped
    /// is a subset of lowerable). An error, reported once per call node.
    /// </summary>
    public const string ContractCallNotLowerable = "DMCON016";

    /// <summary>
    /// #602: two bind declarations reuse one name. Diagnostics and binding facts are keyed by
    /// bind name, so the duplicate makes them ambiguous and the printer emits both. An error,
    /// positioned on the second declaration, naming the first.
    /// </summary>
    public const string ContractBindDuplicateName = "DMCON017";

    /// <summary>
    /// #603: two binds target the same action. An action takes one bind, so the second is
    /// refused instead of silently dropped. An error, positioned on the second declaration,
    /// naming both binds.
    /// </summary>
    public const string ContractBindActionAlreadyBound = "DMCON018";

    /// <summary>
    /// #604 L-22: a public entity has a property typed as an entity that is internal to the declaring
    /// domain (reachable only through the model API; the DSL reads such a member as a navigation). Persistence
    /// ignores the property, so demoting it would lose data: mark the target <c>public</c>. A navigation to an
    /// internal entity is legal since L-22b (it prints <c>internal</c> and the pack maps it explicitly), except a
    /// many-to-many one (model API only), which fails closed under this code until row L-22d maps it.
    /// An error positioned on the property or the navigation, not acknowledgeable.
    /// </summary>
    public const string PublicEntityPropertyTypedInternalEntity = "DMCON019";

    /// <summary>
    /// #1518 v1.2: a type reference names another domain's entity directly. Cross-domain entities
    /// are key-based read-only references: use the exported <c>&lt;Entity&gt;Ref</c> payload type or
    /// the underlying key scalar, never a sibling entity type, navigation, or mutation.
    /// </summary>
    public const string ImportedEntityReadOnlyReference = "DMCON020";

    /// <summary>
    /// #1518 v1.3: a contract event declaration names an observable that does not exist on its
    /// entity, is ambiguous between a stage and an action, or is not public/reachable. Fail closed:
    /// the producer exports no event endpoint.
    /// </summary>
    public const string ContractEventObservable = "DMCON022";

    /// <summary>
    /// #1518 v1.3: a contract event declaration's payload is not a public closed value type on
    /// the producer surface (it names no local value type, the type is internal, or a field carries
    /// an entity/imported/non-public type). Event payloads are producer-owned value types.
    /// </summary>
    public const string ContractEventPayload = "DMCON023";

    /// <summary>
    /// #1518 v1.3: a contract event declaration's name duplicates another declared event or a
    /// public action's exported operation endpoint name on the producer surface.
    /// </summary>
    public const string ContractEventDuplicate = "DMCON024";

    /// <summary>
    /// #1615: a contract event's producer entity has neither a <c>key(...)</c> designation nor
    /// an <c>Id</c> property, so the event's aggregate id (part of its deterministic idempotency
    /// key) would be empty and every instance would share the same key. Fail closed: declare a key
    /// or an Id property on the producer entity.
    /// </summary>
    public const string ContractEventProducerKey = "DMCON025";

    /// <summary>
    /// A stateful contract-event handler has no direct relationship to the event's producer entity:
    /// its entity declares no singular navigation to the imported public keyed producer entity from the
    /// bound contract (or the producer has no key schema). Fail closed: declare exactly one such
    /// navigation from which Poly derives the key property <c>&lt;relationshipName&gt;&lt;KeyFieldName&gt;</c>.
    /// Stateless handlers need no direct relationship.
    /// </summary>
    public const string ContractEventReceiverUnidentified = "DMCON026";

    /// <summary>
    /// A contract-event handler's direct relationship is ambiguous or malformed: more than one
    /// relationship targets the producer entity, the navigation is owned or a collection, the producer
    /// key is not a single Text/String field, or an explicit property collides with the derived key
    /// property name. Fail closed.
    /// </summary>
    public const string ContractEventReceiverBinding = "DMCON027";

    /// <summary>
    /// Direct cross-domain access through a relationship or <c>&lt;Entity&gt;Ref</c> parameter
    /// names a root, action, field, or policy the imported entity's surface does not export, or
    /// uses an unsupported shape (a nested hop beyond one member read).
    /// </summary>
    public const string CrossDomainAccess = "DMCON028";

    /// <summary>
    /// Cross-domain operation <c>bind</c> declarations were removed; use a direct relationship or
    /// <c>&lt;Entity&gt;Ref</c> action parameter and invoke/read the imported public surface directly.
    /// Event <c>bind</c> declarations remain accepted.
    /// </summary>
    public const string ContractOperationBindRemoved = "DMCON029";

    /// <summary>
    /// #684 C-05: a constraint no loaded library compiles. <c>unique</c> is the one
    /// shipped record: its guard is the storage port, so a document that lists
    /// <c>uses</c> without <c>persistence</c> or a vendor library would have it
    /// silently dropped. Positioned on the constrained <see cref="Property"/> or
    /// <see cref="DomainType"/>; an error, and Lower refuses it.
    /// </summary>
    public const string ConstraintNoCompiler = "DMLIB001";

    // Stage-subscription diagnostics (replaced retired DMEV* event codes)
    public const string SubscriptionCausalityCycle = "DMSS001";
    public const string SubscriptionIdempotencyReplay = "DMSS002";
    public const string SubscriptionContractMismatch = "DMSS003";
    /// Subscription effect binding: subscriber props, peer binder path-prefix, legacy event ban.
    public const string SubscriptionEffectBinding = "DMSS004";
    /// <summary>
    /// #615: two <c>when</c>s in one scope (entity level, or one stage) share a semantic key
    /// (relationship, quantifier, peer binder, stage set). Nothing is removed: both handlers
    /// run, in declaration order. A warning, not an error (Q11).
    /// </summary>
    public const string SubscriptionDuplicateHandler = "DMSS006";
    /// <summary>
    /// #616: a <c>when</c> names a stage on the target entity that nothing transitions into and
    /// that is not the initial stage (Q21), so the handler can never fire. Syntactic, not
    /// reachability: no transition into the stage at all. Positioned on the <c>when</c>, not the
    /// stage declaration, so a stage nobody watches stays silent.
    /// </summary>
    public const string SubscriptionToNeverEnteredStage = "DMSS007";
    /// <summary>
    /// A subscription observable name does not resolve to any stage on the relationship
    /// target entity.
    /// </summary>
    public const string SubscriptionObservableNotFound = "DMSS009";
    /// <summary>
    /// A subscription observable name exists on a different entity than the relationship target,
    /// so the relation does not carry the state the subscription claims to watch.
    /// </summary>
    public const string SubscriptionObservableWrongEntity = "DMSS010";
    /// <summary>
    /// Two subscriptions in one receiver scope name the same relationship/observable and have
    /// structurally identical effects; duplicate delivery is refused.
    /// </summary>
    public const string SubscriptionDuplicateObservable = "DMSS011";
    /// <summary>
    /// A subscription cycle is provably non-terminating: every trigger is unconditional, no stage
    /// transition changes stage membership along the cycle, and no write can disable the next
    /// trigger. Refused at analysis so it never compiles to a runtime backstop failure.
    /// </summary>
    public const string SubscriptionNonTerminatingCycle = "DMSS012";
    /// <summary>
    /// A subscription commit group crosses a storage boundary: the producer's contract is an
    /// external provider, or producer and consumer use different concrete storage vendors, so the
    /// subscription cannot commit atomically with the producer in one transaction.
    /// </summary>
    public const string SubscriptionStorageBoundary = "DMSS013";
    /// <summary>
    /// A boundary subscription crosses a spanning invariant: a producer commit-time guarantee
    /// (producer action transitioning into the subscribed stage, destination-stage policy/require,
    /// entity policy/constraint, or required relationship) depends on state the subscriber writes
    /// in the later outbox transaction. The
    /// boundary route cannot evaluate that guarantee in the producer's commit, so analysis refuses it.
    /// </summary>
    public const string SubscriptionSpanningInvariantConflict = "DMSS014";
    /// <summary>
    /// A subscription names an action on the relationship target entity instead of a stage.
    /// Subscriptions observe stage entry only; the action completion is refused with a suggestion
    /// to model the lifecycle as a stage the action transitions into.
    /// </summary>
    public const string SubscriptionActionObservableNotSupported = "DMSS015";

    // Visibility boundaries and transport gating (#1911).

    /// <summary>A transport surface names a declaration that is not <c>public</c>.</summary>
    public const string VisibilityTransportExposure = "DMVIS003";

    /// <summary>A visibility mark is not supported on this declaration (seed, function or actor).</summary>
    public const string VisibilityUnsupported = "DMVIS004";

    // General system diagnostics
    public const string RuleCoverage = "DMSYS001";

    // Authoring suggestions (advisory hints)
    public const string AuthoringSuggestion = "DMAS001";
    public const string EntityLevelAction = "DMAS002";

    /// Path-prefix on 'many' cardinality relationship (use collection quantifiers instead).
    public const string RelationshipNavigationCardinality = "DMREL001";

    /// A collection relationship that a subscription, a <c>for</c> loop, or an expression
    /// reader (a <c>count</c>/<c>any</c>/<c>all</c>/<c>none</c>/<c>sum</c> quantifier or a
    /// <c>Rel exists</c> test) reads while nothing in the domain writes it — no <c>create in</c>
    /// for it and it is not the target's aggregate parent relationship — so the published
    /// dispatch plan cannot fire, the loop matches nothing, and the expression reads an empty
    /// set. Only an explicit link (or a host) can populate it.
    public const string UnwrittenRelationship = "DMREL002";

    /// <summary>
    /// A navigation's <c>via</c> clause names something the target entity does not
    /// declare as a navigation. A property of that name does not pair: the clause
    /// names the navigation that points back.
    /// </summary>
    public const string InverseUnknown = "DMREL003";

    /// <summary>
    /// Two sides of a <c>via</c> pairing contradict each other: the named navigation
    /// points elsewhere, declares a different inverse, is the navigation itself, is
    /// owned on both ends, pairs an owned navigation with a collection inverse (S-12), or
    /// two navigations on one entity claim the same undeclared inverse.
    /// </summary>
    public const string InverseContradictory = "DMREL004";

    /// <summary>
    /// Two or more navigations from one entity to the same target (same cardinality
    /// class) with a navigation on the target pointing back, and no side declaring
    /// <c>via</c>. The pairing is undeclared and ambiguous — declare <c>via</c>.
    /// </summary>
    public const string InverseAmbiguous = "DMREL005";

    /// <summary>
    /// A required to-one navigation to the entity itself, or a cycle of required to-ones across
    /// entities (L-15a): no instance could ever be created first. Mark one side <c>optional</c>;
    /// an <c>owned</c> navigation breaks the cycle.
    /// </summary>
    public const string RequiredToOneCycle = "DMREL006";

    /// Invoke quantifier/filter/relationship shape is invalid
    /// (e.g. any/all without a collection relationship, where on singular/self).
    public const string EffectInvokeShape = "DMEFF007";

    /// Assigned value violates property constraints (range, length, pattern, enum, required).
    public const string EffectConstraintViolation = "DMEFF008";

    /// Action declares <c>-&gt; T</c> but no create/create-in produces entity type T.
    public const string EffectReturnWithoutProducer = "DMEFF009";

    /// Action declares <c>-&gt; T</c> but its final statement does not produce T —
    /// the create/create-in yielding the return value must be the last statement
    /// (or every branch of a final conditional must produce it).
    public const string EffectReturnNotProducedByFinalStatement = "DMEFF010";

    /// A create / create-in does not provide a value for every <c>required</c>
    /// property of the created entity (auto-wired back-reference nav excluded).
    public const string CreateMissingRequiredProperty = "DMEFF011";

    /// M1: a mutation targets another entity's state. Only the owning entity's named
    /// behavior (actions; entry, exit and when blocks per V4) may mutate it; change
    /// another entity by invoking one of its actions.
    public const string EffectCrossEntityMutation = "DMEFF012";

    /// <summary>
    /// An entity's automatic transition graph (entry + exit, including nested in <c>if</c>)
    /// has a cycle where every edge is unconditional — no real guard, or a guard Analyze
    /// can prove is always true. Guarded cycles are allowed; the runtime loop guard is the
    /// backstop when a guard never becomes false.
    /// </summary>
    public const string UnconditionalAutomaticTransitionCycle = "DMEFF013";

    /// <summary>
    /// A copy whose source may carry null (an optional property or an optional parameter) writes a
    /// required target, and no provable guard clears it (#444). In the tree it sits on the assign;
    /// an <see cref="ObservedFlow"/> has no guard site, so it sits on the target property. An
    /// error that no <see cref="DiagnosticAllowance"/> acknowledges.
    /// </summary>
    public const string ObservedFlowNullability = "DMEFF014";

    /// <summary>
    /// An action assigns a value that may be null to a property a stage <c>require</c> proves present
    /// (#444). The stage invariant holds only if no action that can run in the stage can null it.
    /// </summary>
    public const string StagePresenceInvalidated = "DMEFF015";

    /// <summary>
    /// The general <c>for x in Rel [where cond] { … }</c> effect (#409) parses and prints but its
    /// effect legality (slice 5) and lowering (slice 6) are not shipped; Analyze rejects it so
    /// nothing unlowerable ships. An error.
    /// </summary>
    public const string EffectForNotLowerable = "DMEFF016";

    /// <summary>
    /// A transition in a stage's exit block targets a stage that can differ from the target of a hop
    /// that leaves the same stage. The hop assigns <c>CurrentStage</c> after the inlined exit block,
    /// so the exit-block target is overridden. The shipped shape is the same target on both. An error
    /// that no <see cref="DiagnosticAllowance"/> acknowledges.
    /// </summary>
    public const string ExitBlockTransitionTargetOverridden = "DMEFF017";

    /// <summary>
    /// A stage's exit block holds <c>invoke</c>, <c>create</c>, <c>create in</c> or
    /// <c>for … invoke</c>, which the guide's effect table makes action-only. The exit block inlines
    /// into every hop that leaves the stage, so a callee or a create could transition the instance
    /// behind <see cref="ExitBlockTransitionTargetOverridden"/>. An error that no
    /// <see cref="DiagnosticAllowance"/> acknowledges.
    /// </summary>
    public const string ExitBlockEffectNotSupported = "DMEFF018";

    /// <summary>
    /// A <c>create</c> or <c>create in</c> initializer supplies a property the new instance's entry
    /// chain may assign (conditionally, in a loop, through a hop or an invoked action). The entry
    /// chain overwrites the supplied value, so it can never reach the object. Omit the property
    /// (give it <c>default(...)</c> or mark it <c>optional</c> if it must be omittable). An error
    /// that no <see cref="DiagnosticAllowance"/> acknowledges.
    /// </summary>
    public const string CreateSuppliesEntryAssignedProperty = "DMEFF019";

    /// <summary>
    /// <c>link Rel to binder</c> and <c>unlink Rel from binder</c> (#407, F-16) parse, print and
    /// pass every legality check, but no lowering exists yet (L-13); Analyze rejects each use so
    /// nothing unlowerable ships. An error that no <see cref="DiagnosticAllowance"/> acknowledges.
    /// L-13 deletes this code.
    /// </summary>
    public const string EffectLinkNotLowerable = "DMEFF020";

    /// <summary>
    /// A recursive invoke cycle (#535, #1101): an action that can reach itself through invokes — guarded or not,
    /// on one entity or across a relationship, or through a transition into a stage whose entry (or out of one
    /// whose exit) invokes it. The printed C# has no invoke depth guard, so a recursion that runs deep overflows
    /// the process while the simulator fails cleanly; the cycle is refused at define so every host agrees (owner
    /// ruling 2026-11-23). A cycle of transitions alone is <see cref="UnconditionalAutomaticTransitionCycle"/>'s.
    /// An error.
    /// </summary>
    public const string InvokeCycle = "DMEFF021";

    /// <summary>
    /// An action <c>require</c> that the earlier requires (or the source stage's <c>require</c>s) already make
    /// always true, so it checks nothing at entry (Wave 4). A warning. When the action's effects can make it false,
    /// the action enforces it on the state its effects leave instead (hoisted to entry with the effects substituted
    /// where the body is straight-line, else re-checked after the effects), so both hosts refuse that post-state.
    /// </summary>
    public const string VacuousRequire = "DMEFF022";

    /// <summary>
    /// An action provably leaves its entity in a stage whose <c>require</c> its effects make false — the
    /// destination of an unconditional transition, or the stage it stays in (Wave 4). The action can never succeed.
    /// An error.
    /// </summary>
    public const string StageInvariantViolated = "DMEFF023";

    /// <summary>
    /// An action transitions into a stage whose <c>require</c> its effects write in a way analysis cannot follow (a
    /// branch, an invoke, a create), so nothing establishes it (Wave 4). A destination require that the action's
    /// straight-line assigns express over the pre-state is its implicit post-condition and draws no finding. A
    /// warning: the lowered body re-checks the destination stage's requires after the effects and fails with a
    /// Policy failure, so the transition is guarded at runtime.
    /// </summary>
    public const string UnguardedStageTransition = "DMEFF024";

    /// <summary>
    /// A scalar effect assigns an actor stamp (<c>assign ReviewerId to actor.Id</c>) instead of
    /// navigating to the actor entity (#1504 D5). Navigation stamping is the idiom: its typed
    /// foreign key, inverse and shared-key stored row replace the loose scalar id. A warning; the
    /// effect stays supported and the message names the navigation form as the fix-it.
    /// </summary>
    public const string ActorScalarStamp = "DMEFF025";

    /// <summary>
    /// A domain effect writes an actor's <c>claim</c> property (#1504, interim pending #1936).
    /// Claim properties mirror the host principal and are read-only to domain logic until the
    /// owner decides otherwise; the stored snapshot is refreshed from the principal on upsert.
    /// An error.
    /// </summary>
    public const string ActorClaimReadOnly = "DMEFF026";

    /// <summary>
    /// A <c>match</c> arm condition (#409) is not Boolean. An error.
    /// </summary>
    public const string MatchConditionNotBoolean = "DMMAT001";

    /// <summary>
    /// The value types of a <c>match</c> do not unify: an arm (or the <c>else</c>) has a type
    /// incompatible with the other arms. An error.
    /// </summary>
    public const string MatchArmTypeMismatch = "DMMAT002";

    /// <summary>
    /// Two arms of a <c>match</c> have the same condition, so the later arm is unreachable. An error.
    /// </summary>
    public const string MatchDuplicateCondition = "DMMAT003";

    /// <summary>
    /// A bare name in a <c>match</c> condition or value resolves to no property, parameter, enum
    /// member or library identifier. An error.
    /// </summary>
    public const string MatchUnresolvedName = "DMMAT004";

    /// <summary>
    /// A <see cref="DiagnosticAllowance"/> names a <see cref="ObservedFlowNullability"/> finding. That
    /// finding cannot be acknowledged; only a provable guard clears it. An error.
    /// </summary>
    public const string UnacknowledgeableAllowance = "DMALW002";

    // ── Aggregate / ownership diagnostics (APM Phase B) ────────

    // DMAGG001 removed — the aggregate now promotes a parentless entity to a root, so
    // "non-root with no aggregate parent" cannot exist. It was a false-positive machine
    // (fixed for grandchildren, then for singular-only chains: research/2026-10-10-analysis-review.md D2).

    // DMAGG002 removed — AggregateAnalyzer reads IsRoot from EntityStructureMetadata,
    // so the two can never conflict in the pipeline. Add back if a real conflict signal
    // emerges (e.g. structural heuristic vs aggregate topology with create-in override).

    // ── Cross-reference / cycle diagnostics (APM Phase B) ──────

    /// Cross-entity dependency cycle detected (relationships + subscriptions).
    public const string DependencyCycle = "DMDEP001";

    /// <summary>
    /// Two or more different entity types own each other in a cycle through <c>owned</c>
    /// navigations (V-14, #586): <c>A.b: owned B</c> with <c>B.a: owned A</c>, or a longer
    /// ring. Nothing in the ring is the root, so no member can ever be disposed of. A single
    /// entity owning itself (<c>Node.children: many owned Node</c>) is a tree and is legal
    /// (OQ-14). One error per cycle, on the navigation that closes it. Allocated to the V
    /// block of the g.6 table.
    /// </summary>
    public const string OwnershipCycle = "DMDEP002";

    // ── Behavior / action diagnostics (APM Phase B) ────────────

    /// Action has no require gates and no parameters — unconditionally invocable.
    public const string UnconditionalAction = "DMBEH001";
}