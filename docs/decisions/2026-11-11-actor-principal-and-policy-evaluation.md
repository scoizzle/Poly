# ADR: Actor, principal, and library-provided policy evaluation (#408)

## Status

**Accepted** — owner ruling 2026-11-11 (F-24 / SD12), transcribed. The
[ruling comment](https://github.com/scoizzle/Poly/issues/408#issuecomment-6813173307) on #408 accepts
F-24's four recommendations as binding for F-24, R-09, F-25 and F-26. This file records the ruling and
adds no decision of its own. Slice F-24, theme F ([#690](https://github.com/scoizzle/Poly/issues/690)),
epic [#677](https://github.com/scoizzle/Poly/issues/677).

**Amended 2026-12-31** — owner decisions on native actor v1
([#1504](https://github.com/scoizzle/Poly/issues/1504)): the old D3 evaluator contract and old D4
`policy external` / `uses auth` are deferred out of v1; old D1 (host-supplied principal) and old D2
(`ActorMetadata`) remain as amended by the D1–D8 and Identity decisions in the 2026-12-31 amendment
below. The shipped surface changes nothing yet: the amendment is a plan and the slices that implement
it are listed in #1504.

## Context

#408 defers four decisions to an ADR: the principal contract, `ActorMetadata` contents, the evaluator
call site, and whether `policy external` exists. Until they are fixed, R-09 (the `Poly.Runtime` host
contract), F-25 (actor metadata) and F-26 (evaluation) would each implement a different shape.

On `origin/master` `32d6ecb8`:

- `actor` is refused as an unsupported keyword (`Poly/DomainModeling/Language/DomainResolver.cs:251`),
  the DSL guide says to use `entity` instead (`Poly.Mcp/Docs/poly-dsl-guide.md:1256`), and no
  `ActorMetadata` type exists.
- `require` resolves only against policies defined in the same entity body
  (`ResolvePendingRequires`, `Poly/DomainModeling/Language/DomainResolver.Entities.cs:229-264`). There is
  no `policy external`, no auth library, and no host principal.
- `Policy` carries a non-nullable expression (`Poly/DomainModeling/Ontology/Policy.cs:8-13`), and the only
  evaluation path is the lowered module's own body
  (`Poly/DomainModeling/Runtime/ModuleInstanceExecutor.cs:127`).
- `Poly.Runtime` ships the storage port and the failure contract (`Poly.Runtime/Poly.Runtime.csproj`),
  but neither `Principal` nor an evaluator.

The four rulings below are the owner's. The rejected alternatives record what was considered and what it
would have cost; they are not an invitation to re-open.

## Decision

### D1 — The principal is host-supplied and library-typed

**Ruling.** The principal is supplied by the host and typed by a library. It is not a domain type, not a
contract `value`, and not a DSL term. It is contributed once as
`ContributedParameter("principal", <Poly.Runtime type>, ThreadToCallers: true)` through
`MethodContribution`: core inserts the parameter into every caller in library-id order, before the
method's first optional parameter, so no library walks callers
(`Poly/DomainModeling/Compile/MethodContribution.cs:5-11`).

The type is `Principal` in `Poly.Runtime` (R-09), with members `Id`, `Roles` and `Claims`. It is in
namespace `Poly.Runtime`, like the R-02 types (`DomainFailure`, `DomainResult`). Only the moved
`ConstraintFailureException` keeps `Poly.DomainModeling.Runtime`, until R-07, because the emitted
C# surface derives names from the full name; `IStoragePort` moved to `Poly.Runtime` in R-05. Additive members need no new ADR.
Every host entry point that can invoke a guarded action or evaluate a policy carries it:
`ModuleInstanceExecutor.Create` (`Poly/DomainModeling/Runtime/ModuleInstanceExecutor.Create.cs:12`),
`.Invoke` (`…/ModuleInstanceExecutor.Invoke.cs:12`), `.EvaluatePolicy`
(`…/ModuleInstanceExecutor.cs:127`), MCP `RuntimeTool.CreateInstance`
(`Poly.Mcp/Tools/RuntimeTool.cs:180`), `RuntimeTool.InvokeAction` (`:576`),
`DomainTools.EvaluatePolicy` (`Poly.Mcp/Tools/DomainTools.cs:1361`), and the surface `evaluate` call site
(`Poly.Mcp/Surface/PolySurfaceTools.cs:495`).

Fail closed: if `uses auth` is absent, an external policy is a positioned error that names `auth`. If
`uses auth` is present and the host supplies no principal, the evaluator receives null and must deny. An
evaluator that is absent at runtime is impossible — analysis refused it — and is never treated as allow.

**Rejected.** (a) A domain `value` type: every auth domain authors it and claims become domain surface,
a second source of truth next to the IdP; cost is re-typing the principal per domain with no runtime
check of its shape. (b) A contract `value` payload: one bind per action, and the evaluator becomes an
endpoint splice (F-18) instead of one host call; cost is a per-action bind and two divergent policy
paths. (c) Claims as action parameters: the principal becomes authorable domain data a policy can read;
cost is that a caller can forge claims in the domain language and deny-by-default is lost.

**Consumer.** R-09 fixes `Principal` and the request type in `Poly.Runtime`; F-26 threads the parameter
through the host entry points above. **Constrains today:** `MethodContribution.cs:11`;
`ModuleInstanceExecutor.cs:127`; `RuntimeTool.cs:180,:576`; `DomainTools.cs:1361`;
`PolySurfaceTools.cs:495`; `DomainResolver.cs:251`; guide:1256.

### D2 — `ActorMetadata` is an ontology record on an entity

**Ruling.** An actor is a specialised entity, as decided on 2026-11-06; that is recorded here, not
re-opened. `ActorMetadata(string PrincipalKeyProperty, IReadOnlyList<string> ClaimProperties)` is exposed
as `Entity.Actor : ActorMetadata?`. Like `Entity.KeyProperties`
(`Poly/DomainModeling/Ontology/Entity.cs:40-51`), it is metadata over existing members, not a syntax
node: it gets no `NodeFacts` row and no `CompileNodeInner` arm — neither `Entity` nor `Policy` has one
today (`Poly/Interpretation/NodeFacts.cs`).

`PrincipalKeyProperty` names one of the entity's own required properties; a navigation or optional
property is a positioned error. `ClaimProperties` names entity properties that mirror host claims and may
be empty. There is **no roles list**: roles are principal state, and a stored copy is a second source of
truth that drifts from the IdP. An actor record is not a principal record (it may be an IdP projection),
adds no inheritance and no new dispatch arm. It is an entity for every other purpose — it may declare
properties, policies, actions and stages; with no stages it has no stage gates.

**Rejected.** Claims supplied only by the evaluator: invisible to export and storage, so every consumer
re-derives them; cost is an unprintable, unstorable claim shape. A `roles` member on the metadata: a
second source of truth that drifts from the IdP. A `Facets` string: core meaning gets a typed property,
not a free-form annotation; cost is stringly-typed semantics every consumer must parse.

**Consumer.** F-25 declares `ActorMetadata`, the `Entity.Actor` slot, parsing/printing and analysis.
**Constrains today:** `Entity.cs:53-54` (`Children`, which today has no `Actor`).

### D3 — One synchronous evaluator call in the lowered policy body

**Ruling.** `IPolicyEvaluator.Evaluate(PolicyRequest)` with
`PolicyRequest(Principal, string Entity, object Instance, string Policy, IReadOnlyList<object?> Arguments)`,
in `Poly.Runtime` (R-09), synchronous, returning `DomainResult<bool>`. `Success(true)` allows and
`Success(false)` denies. `Failure` means it cannot decide, and the guard wraps that as `Policy`
(`Poly.Runtime/DomainFailureKind.cs:35`).

The call site is the lowered module's policy body, so the simulator and printed C# share one shape: the
VM's `ModuleInstanceExecutor.EvaluatePolicy`
(`Poly/DomainModeling/Runtime/ModuleInstanceExecutor.cs:127`) and the generated
`AddPolicyMethods`/`AddPolicyMethod`
(`Poly/DomainModeling/Lowering/DomainModuleLowering.Invariants.cs:58,:69-82`), reached from the guard by
the `this.Name()` call (`Poly/DomainModeling/Lowering/DomainModuleLowering.Actions.Guards.cs:24`).

**Rejected.** An async interface now: the runtime cannot await until F-31/F-32, so lowering would carry a
suspension point it cannot execute; cost is a second policy path. Per-policy adapter methods: a
registration per name, against "the evaluator is replaceable"; cost is host wiring per policy and a
name-typo difference in allow/deny. Returning `bool`: loses cannot-decide; cost is that a broken
evaluator is indistinguishable from a denial.

**Recorded supersession.** F-31/F-32's awaited host effect replaces this synchronous member. If that
slice lands first, this ADR is amended before code, not after.

**Consumer.** R-09 fixes the interface; F-26 wires the call site. **Constrains today:**
`ModuleInstanceExecutor.cs:127`; `DomainModuleLowering.Invariants.cs:58,:69-82`;
`DomainModuleLowering.Actions.Guards.cs:24`; `DomainFailureKind.cs:35`.

### D4 — `policy external` exists

**Ruling.** Yes. `Name: policy external` has no body, the printer emits it, and `policy { }` stays a
parse error — never "external". `Policy` gains an explicit body union,
`Policy(string Name, PolicyBody Body)` with `InlineBody(DomainExpression) | ExternalBody()`, and never a
nullable expression: a null body as meaning is the frozen core's null-lower hazard
(`Poly/DomainModeling/Ontology/Policy.cs:8-13` is today's non-nullable shape).

**Rejected.** A body-less `policy`: indistinguishable from a truncated document, and there is nothing to
print. A facet or annotation (`@external`): core meaning gets a typed property; cost is a second reading
of the same declaration. Inferring external from "no body plus an evaluator loaded": the same source
would mean different things per `uses`, and a typo silently becomes a host call. Reusing
`SessionBuilder.AddContract` (`Poly/DomainModeling/Compile/SessionBuilder.cs:211`): an evaluator call is
not an endpoint bind; cost is contract payload and exposure rules leaking into policy evaluation.

**Consumer.** F-25 (parser, ontology, lowering), F-26 (evaluation and the analysis migration).
**Constrains today:** `Policy.cs:8-13`; `DomainResolver.cs:24`; `DomainResolver.Entities.cs:229-264`;
`NameScopes.cs:93`; `DomainModuleLowering.Invariants.cs:85-88`.

## Consequences

- **D4's five consequences hold as stated.** (1) *Identity*: an inline body keeps expression instance
  identity — `ReferenceEquals(existing.Expression, policy.Expression)`
  (`Poly/DomainModeling/Analysis/NameScopes.cs:93`, `…/Lowering/DomainModuleLowering.Invariants.cs:85-88`)
  — while external policies dedupe by name only. (2) *Negation moves to lowering*: the parser today
  resolves `require not X` into `DomainExpression.Not(expr)`
  (`DomainResolver.Entities.cs:237-239`; stage requires `:259-261`); with the union, `not` wraps the
  policy-method call so it composes with both bodies, `_entityPolicies`
  (`DomainResolver.cs:24`, today `Dictionary<string, DomainExpression>`) becomes
  `Dictionary<string, PolicyBody>`, and `ResolvePendingRequires` (`Entities.cs:229-264`) keeps its key.
  (3) *Opaque analysis*: an external policy has no property walk, no constraint inference and no guard
  proof, and fails closed — it never clears a diagnostic. Today that is 25 `policy.Expression` reads and
  9 `new Policy(` sites under `Poly/` (e.g. `Analysis/PolicyConstraintAnalyzer.cs:30-47`,
  `Analysis/ExpressionTypeAnalyzer.cs:157-168`, `Analysis/ProvableGuards.cs:464`) plus 84 test sites;
  F-25/F-26 migrate them mechanically, each site choosing skip or walk. (4) *Parameterised*: an external
  policy may take parameters (Q18/F-09); `args` are the values the inline body would read, and a stage
  `require` of a parameterised policy stays F-09's positioned error. (5) *Library-error placement*:
  without `uses auth` the error is raised at the declaration and names `uses auth` (Q8), not at each use.
- The synchronous evaluator is a scheduled supersession: F-31/F-32's awaited host effect replaces it.
- `actor` stops being an unsupported-keyword error only when F-25 ships. Until then
  `DomainResolver.cs:251` and the guide's "use `entity`" row (guide:1256) stay truthful, and F-24 edits
  neither.
- No auth semantics enter the frozen core. Core contributes a parameter and types the request; allow,
  deny, claims and roles stay host state. `uses auth` stays opt-in, and a session without it cannot reach
  the evaluator at all.
- No new domain surface: no keyword, no value type, no contract payload. A policy reads only what it
  could read before, and the principal is not authorable.
- Principal threading is invasive: every entry point named in D1 and every C# adapter gains a parameter.
  F-26 budgets the simulator and MCP paths; transport-level RBAC stays out of #408's scope.
- `Policy` construction widens (nine production sites, 84 test sites). The union is compile-enforced, so
  no site is silently wrong, but F-25/F-26 are wide mechanical changes.
- Nothing here changes `docs/CORE.md`, `AGENTS.md`, the DSL guide, `NodeFacts`, corpus or golden output;
  those move with F-25/F-26 when the behaviour lands.

## Non-goals

- No `actor` parsing, printing, analysis or lowering — F-25.
- No `Principal`/`IPolicyEvaluator` code, evaluator registration or dependency injection — R-09.
- No `uses auth`, no auth library, no transport RBAC.
- No `policy external` parser, ontology or analysis work — F-25/F-26.
- No changes to `docs/CORE.md`, `AGENTS.md`, `Poly.Mcp/Docs/poly-dsl-guide.md`, `NodeFacts`, corpus or
  golden output.
- No design of F-25/F-26 internals beyond the shapes named above.

## Amendment 2026-12-31: Native actor v1 and ASP.NET Core Identity (#1504)

**Implemented status (Slices 1–6b).** Slices 1–6b are implemented, including generated HTTP host
Identity storage (`ApplicationUser : IdentityUser<string>`, one shared-key one-to-one FK table per
stored actor type), JwtBearer configured from deploy config with an overridable principal mapper,
route `RequireAuthorization`, D7 ProblemDetails 401/403 result handling carrying model codes, and
first-use stored-row upsert with concurrent unique-violation retry inside the action transaction.
Sign-in remains external only (no `MapIdentityApi`, passwords or Identity UI). SignalR hub auth
(Slice 6b) is implemented: hubs, subscribe/unsubscribe methods and presence statements carry
`require Actor.Policy` principal-only actor policies; `MapHub` requires authorization with D7 401/403
ProblemDetails codes; hub methods and presence operations authorize through the same named ASP.NET
Core policies via `IAuthorizationService` before mutating group/presence state (denial throws a
`HubException` carrying the D7 status/kind/model code and mutates nothing); principal-derived presence
`actorName` (the mapped principal's subject id) replaces the client parameter; a hub-level head
declares at most one `require` while method/presence statements may list several; JwtBearer reads
`access_token` from the query string only for actor-backed hub paths; and hub auth metadata
(`requiresAuthentication`, `policies`, `failureCodes`, `unauthenticatedCode`, `forbiddenCode`) is
carried in `operations.json`, OpenAPI `x-poly-hubs` and the typed client.

**Slice 7 is implemented (2027-01-01).** `actor` reads the operation's principal in create
initializers, stage entry and exit effects and subscription handlers, on the VM, the printed C# and
the generated host. Each body reads the principal of the operation that runs it: a create reads the
creating request's principal, an entry or exit effect the principal of the action whose transition
runs it, and a subscription handler the principal of the producer operation whose stage entry fires
it, because same-domain and in-process cross-domain delivery run synchronously in that operation.
The principal threads through the contributed `__principal` seam (the generated create route maps it
through 6a's principal mapper; a cross-domain subscription hook carries it to the consumer handler
only when the handler reads `actor`). With no principal — seeding, startup, or a call without one —
the body refuses with D7 `Unauthenticated` and the whole operation rolls back, on both hosts; it
never reads a silent null. Analysis refuses the two places that can never have a principal: a
boundary (outbox) subscription whose handler reads `actor` (`DMSS016`), because the relay delivers
it later with no operation, and a modeled `seed` record whose create reads `actor` (`DMSEED005`), including by firing an
in-process subscription that does. A stage entry that fires a principal-carrying cross-domain hook
reads `actor` itself, so the principal follows every in-process hop — a subscriber whose own stage
entry fires another, and a direct cross-domain call whose producer action fires a subscription back
in the caller's domain; the workspace compiler re-runs analysis with the composed principal-carrying
hooks until that set is stable (#1985).
Function bodies and property defaults still refuse `actor`: they have no operation.

Owner decisions recorded from
[#1504 decisions](https://github.com/scoizzle/Poly/issues/1504#issuecomment-8262741534),
[Identity direction](https://github.com/scoizzle/Poly/issues/1504#issuecomment-8262874034), and
[Identity decisions](https://github.com/scoizzle/Poly/issues/1504#issuecomment-8262977758); revised
2026-12-31 1:21 PM CT (Identity (a) shared-key link) and 1:25 PM CT (platform-neutral actor semantics
with a target lowering layer). This amendment records the decided native-actor v1 model; the slices in the
#1504 body implemented it in order, from the DSL declaration in Slice 1 to actor in every
operation body in Slice 7.

### What stays, what is deferred

- **Old D1 stands as amended.** The principal is host-supplied and typed in `Poly.Runtime` with a
  subject id, roles and claims. v1 is single-issuer (one configured authority), so `Principal` keeps
  `(Id, Roles, Claims)` and the subject id is unique under that issuer; multi-issuer support adds an
  `Issuer` dimension later. `Poly.Runtime` is not a project or package (see
  [`2026-12-17-module-split.md`](2026-12-17-module-split.md)): `Principal` is generated into each app's
  `<app>/Poly.Runtime.cs` from `RuntimeSupport` as BCL-only source, analyzed in both the VM and the
  printed C# host. Host entry points (`Create`/`Invoke`/`EvaluatePolicy`, MCP and simulator) accept an
  optional `Principal?`; existing calls stay unchanged when it is omitted.
- **Old D2 stands as amended.** An actor is an ordinary entity with `Entity.Actor : ActorMetadata?`
  (`PrincipalKeyProperty`, `ClaimProperties`), metadata over existing members, no `NodeFacts` row and
  no lowering arm. No roles list is stored in metadata: roles and claims are host principal state. An
  actor may have stages or none; there is no inheritance.
- **Old D3 and old D4 are deferred out of native-actor v1.** `IPolicyEvaluator`, `PolicyRequest`, the
  evaluator call-site contract, `policy external`, the `Policy` body union / `ExternalBody`, `uses auth`,
  evaluator registration and any external auth-engine evaluation (including parameterised external
  policies) are not part of v1. `Policy` stays `Policy(string Name, DomainExpression Expression)` and
  inline only. Mailbox, supervision, message ordering, actor scheduling/concurrency and
  actor-to-actor messaging remain outside this workstream.

### Layer 1 — Platform-neutral actor semantics

The actor model is defined here in platform-neutral terms. Target-specific types and middleware belong
only in the target lowering layer below.

- **D1 = C (final) — actor declaration syntax and metadata; exact spelling proposed.** The declared
  head is noun-first (`Employee: actor { ... }`) and the metadata is body statements (`key` and
  `claim` facts inside the actor body), with no header `key(...)`, `claims(...)` or `principal(...)`
  clause. The proposed spelling, still pending owner confirmation on #1504, puts one property per line
  with the modifier on the property statement: `Email: Text key` and `Department: Text claim`.
  `key` and `claim` are property modifiers inside the actor body. Exactly one own required,
  non-optional, non-prefixed `Text` property carries `key` (`PrincipalKeyProperty`); zero or more own
  properties carry `claim` (`ClaimProperties`), distinct, not the key, non-prefixed. Claim
  properties are read-only to domain effects (positioned error `DMEFF026`): owner ruling 2027-01-01
  on [#1936](https://github.com/scoizzle/Poly/issues/1936), "We're not the claim issuer most
  likely", so the external issuer stays the only writer and a stored claim snapshot is refreshed
  only from the principal on upsert. No `roles(...)`
  clause and no visibility marker (`public`/`internal` on an actor is a positioned error under D2).
  Any number of actor types is allowed. `actor` is a reserved expression root and cannot name a
  property, member or action parameter.
- **D2 = B — actors are always host-internal (final).** Actors are never exported or exposed over
  HTTP/OpenAPI/SignalR/client or any other transport contract. They leave `ContractEntitySurface` and
  `ContractSurfaceFingerprint`; contract projections carry no actor rows. A visibility marker on an
  actor declaration is a positioned error. Qualified actor references in public actions are exempt
  from visibility closure because the policy stays server-side; no actor HTTP CRUD, OpenAPI operation,
  client type or transport metadata is generated. Domain inspect and the DSL printer still show actor
  metadata in the domain itself.
- **Principal — host-supplied identity.** The principal carries a subject id, issuer, roles and claims.
  It is supplied by the host, is not authorable domain data, and is never a domain value, contract
  payload or DSL term. Actors resolve from the principal; a missing principal never grants actor
  access and fails closed before any effect mutates. The principal type and its member names are
  target-runtime support; the neutral model names only the concepts (subject id, issuer, roles,
  claims).
- **D3 = A — actor identity, storage modes and resolution (final).** An actor is an entity whose key
  equals the authenticated user's id (subject id). Any number of actor entity types is allowed. The
  type of `actor` is inferred from context (qualified policy target, typed comparison or navigation
  assignment, or the unique actor declaring a referenced member); ambiguous context is a positioned
  analysis error. There are three storage modes:
  - **principal-only** — only key and claim metadata, identity from the principal with no row lookup;
  - **profile** — declares profile fields and gets a generated stored row;
  - **principal-snapshot** — referenced as an entity without a declared profile, gets an
    auto-generated minimal row (user id plus key and claim snapshot) upserted inside the action
    transaction the first time that principal acts.

  Stored/profile and principal-snapshot actors resolve by the actor's `PrincipalKeyProperty` against
  the authenticated user id (ordinal comparison; zero or more than one match fails closed, never
  first-match), with a host-overridable resolver. Each stored actor type has its own table, so one
  user can be several actor types. Claim reads may fall back to the principal's claims; bare `actor`
  and actor-record property reads require a resolved/stored actor. Cross-domain calls and transport
  handlers use the same resolver. Principal-only actors never referenced as entities store nothing.
- **D4 = A — `actor` expression semantics (final).** `actor` is always the resolved actor entity
  reference, with identity compared by actor key (never object reference); ordering on actor
  references is an analysis error. `actor.Id` is the principal subject id (`Text`, independent of any
  entity property named `Id`) and stays readable, but is not the stamping idiom. `actor.<Member>`
  reads a `claim` member from the principal's claims first and falls back to the stored actor row
  property; other members read the actor record property. `actor has role "X"` reads roles from the
  principal. `actor.Id` and claim reads may evaluate from the principal alone; bare `actor` and
  entity-property reads require a resolved/stored actor.
  **Owner ruling 2026-12-31 8:14 PM CT — `this` and `actor` are not aliases.** In a policy declared
  on an actor entity, `this` (an unqualified property or member read) is the record being acted on
  — the resource — and `actor` is the caller, exactly as on every other entity. They are never
  aliases. A policy that reads `this` is resource-dependent and lowers to a resource-based
  `AuthorizationHandler<TRequirement, TEntity>` with the target record as the resource; a policy
  that reads only `actor` (roles, claims, `actor.Id`) stays principal-only. Canonical self-or-admin:
  `Employee: actor { Id: Text key; CanEdit: policy { actor.Id == Id or actor has role "Admin" } }`
  allows editing one's own record, denies another's record unless the caller has role `Admin`, and
  fails closed 401 `Unauthenticated` when no principal is supplied. A qualified `require Actor.Policy`
  has only the caller actor at its call site and no target record, so analysis refuses a qualified
  reference to a policy that reads `this`; it may target only policies that read `actor` without
  reading `this`. A policy on an actor entity that never reads `actor` is an ordinary entity policy,
  not an actor authorization policy.
- **D5 = A — policies, guards, effects and entity-reference stamping.** v1 covers entity/action/stage
  policies, action/stage `require` guards, action effects and `evaluate_policy`/simulator, including
  scalar audit stamps (`assign ReviewedById to actor.Id`) and navigation stamping
  `assign Reviewer to actor` for a to-one non-collection navigation whose target is an actor entity
  (inverse maintained, rollback on failure, real foreign key to the actor entity). Owned or
  collection targets and non-actor right-hand sides are rejected. Create initializers, entry/exit
  effects and subscription handlers read `actor` too (Slice 7): each reads the principal of the
  operation that runs it, and refuses `Unauthenticated` without one. Navigation stamping is Slice 4 and folds into #407 `link` if that lands first, never two
  spellings. Poly strongly prefers entity references over scalar stamps: scalar `actor.Id` stamps
  remain supported but emit a warning-level diagnostic with a fix-it suggesting the navigation form.
  Qualified inline actor policies are written `require Employee.Warehouse` (and `require not
  Employee.Warehouse`) against an entity-level inline policy on an actor entity; there is no
  inheritance and no fallback to a local policy of the same name.
- **D6 (platform-neutral half) — named actor policies have two classes.** Each named actor policy is
  **principal-only** (roles, claims, subject id; evaluable before entity load at the transport
  boundary) or **resource-based** (reads entity state or stored actor-row state; evaluated after
  load, inside the transaction). There is one policy definition per policy: enforcement at the
  transport boundary and enforcement inside the domain (hubs, cross-domain calls, simulator) call the
  same policy evaluation, and hosts can override or extend the policy definition. Target binding is
  Layer 2, not model meaning.
- **D7 = A — 401 `Unauthenticated` and 403 `Forbidden`, deny when actor is used.** Add distinct auth
  failure kinds/rows with model-derived codes: no principal where an actor policy is required → 401
  `Unauthenticated` with the guard/policy-derived code; an authenticated principal denied by an actor
  policy or qualified actor `require` → 403 `Forbidden` with the named policy code. Ordinary non-actor
  domain policies stay 422 `Policy`. Codes propagate through `DomainFailure.Code`, Problem
  `code`/`alias`, manifest/OpenAPI `failureCodes`/`x-poly-failure-codes` and `PolyApiException.Code`,
  never by matching message or guard text. Routes and hubs that reference `actor` require
  authentication; public routes/hubs with no actor reference remain anonymous-allowed. There is no
  explicit `anonymous` syntax in v1.
- **External sign-in only.** Sign-in is always handled by an external identity provider. Poly does not
  generate password sign-in or a built-in identity/password API, and no secrets or identity-provider
  configuration are stored in the model. Users are created or linked from external logins; profile
  rows and principal-snapshot rows are upserted from the external principal.

### Layer 2 — .NET/ASP.NET Core lowering

This layer binds the neutral semantics to ASP.NET Core and is the only place target names may appear.

- **Shared-key Identity lowering (Identity (a), revised 2026-12-31 1:21 PM CT).** Poly generates one
  `ApplicationUser : IdentityUser<TKey>` that owns identity concerns only: the user row, external
  logins and claims. Each stored actor type is its own entity whose primary key is also a one-to-one
  foreign key to `ApplicationUser` (`Employee.Id == ApplicationUser.Id`). One user can be several
  actor types (such as Employee and Customer) with one login. Domain entities carry no Identity
  columns. Each actor type gets its own table, so the multi-stored-actor TPH question is resolved and
  removed. Actor resolution is a primary-key join with no extra round trip. Navigation stamping
  (`assign Reviewer to actor`) is still a real foreign key to the actor entity. Principal-snapshot
  rows for reference-only actors are keyed the same way (shared primary key and foreign key to
  `ApplicationUser`).
- **Authorization lowering (D6).** Named DSL actor policies lower to real ASP.NET Core authorization
  policies:
  - principal-only policies (roles, claims, `actor.Id`) become `AddAuthorization(o => o.AddPolicy(...))`
    plus `.RequireAuthorization("Domain.Policy")` on routes and hubs that `require` them;
  - resource-based policies (entity-state reads) become `AuthorizationHandler<TRequirement, TEntity>`
    checks run through `IAuthorizationService` after load, inside the transaction;
  - domain-side enforcement (hubs, cross-domain calls, simulator) calls the same
    `IAuthorizationService`/policy definition;
  - challenge and forbid produce 401/403, and a custom `IAuthorizationMiddlewareResultHandler` emits
    the D7 ProblemDetails codes; hosts can override or extend generated policies.
- **Token acquisition and external sign-in (Identity (b), (d)).** Principal-only services use generated
  JwtBearer driven by deploy config (`authority`, `audience`, `issuer`) with an overridable
  `ClaimsPrincipal` → `Principal` mapper; OIDC is also approved. No `MapIdentityApi` and no password
  sign-in are generated; users are created or linked from external logins (`AspNetUserLogins`) and
  profile/principal-snapshot rows are upserted from the external principal.
- **Approved packages (Identity (c)).** `Microsoft.AspNetCore.Identity.EntityFrameworkCore`,
  `Microsoft.AspNetCore.Authentication.JwtBearer` and `Microsoft.AspNetCore.Authentication.OpenIdConnect`.
  ASP.NET Core Authorization and core Identity remain in the shared framework. These are the only
  approved package additions; no other new package or runtime package is approved.
- **D8 = A — test principals and in-process test authentication.** Tests construct
  `Poly.Runtime.Principal` directly with deterministic in-memory actors seeded through generated
  factories/seeds; VM simulator and printed C# parity tests pass the same `Principal` and resolved
  actors on both hosts. Generated HTTP/hub integration tests inject a test-only in-process
  authentication handler (header/claims → `ClaimsPrincipal`) through
  `CompositionHost.Build(..., configureServices)`; no real tokens, IdP or local token signer.
- **Host entry points.** `Principal` is generated into `<app>/Poly.Runtime.cs` from `RuntimeSupport`
  and `Create`/`Invoke`/`EvaluatePolicy` plus MCP/simulator entry points accept an optional
  `Principal?`; contributed parameters thread the principal and resolved actor through callers
  without ambient statics.

### Mapping notes for future targets

Illustrative only: these are how the neutral concepts could land, without committing to any target.

| Neutral concept | Node/TypeScript | Python/FastAPI | Go |
|---|---|---|---|
| Principal extraction | Request/session auth middleware maps to the runtime principal | FastAPI dependency maps auth state to the principal | HTTP middleware maps auth state to the principal |
| Principal-only policy | Route middleware or guard before the handler | Route dependency before the handler | Middleware before the handler |
| Resource-based policy | In-handler/service check on the loaded entity inside the transaction | In-handler dependency/service check inside the transaction | Handler/service check inside the transaction |
| Domain enforcement | Service/domain guard calls the same policy evaluation | Domain service calls the same policy evaluation | Domain service calls the same policy evaluation |
| 401/403 failures | Auth middleware/response writer with model-derived failure codes | Exception handler/response mapping with model-derived failure codes | Middleware/handler response with model-derived failure codes |
| Actor storage and sign-in | External identity provider plus shared-key user and actor tables | External identity provider plus shared-key user and actor tables | External identity provider plus shared-key user and actor tables |

### No target-specific names in model surfaces

No target-specific names — `IdentityUser`, `ApplicationUser`, `AuthorizationHandler`,
`IAuthorizationService`, `AddPolicy`, `RequireAuthorization`, `JwtBearer`, `OIDC`, `ProblemDetails`,
`ClaimsPrincipal` or any equivalent — may appear in the DSL, IR or contract surface. They live only in
target lowering and host adapters. The DSL, IR and contracts carry only the neutral concepts above.

## Related links

- [#408](https://github.com/scoizzle/Poly/issues/408) — actor, authorization, and library-provided policy
  evaluation, and the [owner ruling](https://github.com/scoizzle/Poly/issues/408#issuecomment-6813173307)
  transcribed here.
- [#677](https://github.com/scoizzle/Poly/issues/677) — swarm remediation build order.
- [#690](https://github.com/scoizzle/Poly/issues/690) — theme F, which carries F-24, F-25 and F-26.
- [#659](https://github.com/scoizzle/Poly/issues/659) — the owner-rulings record this decision joins.
- R-09 (theme R) is the provider of D1/D3; F-25 and F-26 are the consumers (see each ruling).
