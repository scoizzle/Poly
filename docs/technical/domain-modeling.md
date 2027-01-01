# Domain Modeling — Technical Deep Dive

**Two subsystems:** V2 (`Poly/Data/Modeling/`, ~56,667 lines) and V3 (`Poly/DomainModeling/`, ~36,030 lines)

## Qualification Standard

Throughout this document, "dead code" means a value or method that is **computed or defined but the result is never consumed by any code path**. If the code is part of a coherent, self-contained system that produces a data model, and the unused parts are simply parts of that model that no current consumer queries, it is considered **dormant infrastructure** — not dead code — and is kept.

## Context

Per `docs/decisions/2026-05-31-immutable-core-domain-modeling.md`, V3 is the strategic target (immutable records, evolution layer), V2 is the production surface (mutable graph, MCP server). V2 has 43 external consumers (MCP, benchmarks, 32 test files). V3 has 4 external consumers (all test files).

No changes were made to the domain modeling subsystems. All review items were determined to be dormant infrastructure within coherent systems under active migration.

## Reviewed Items

### 3 unregistered V3 analyzers (~300 lines) — DELETED (Replaced)

**What they were:** `SemanticCoherenceAnalyzer.cs`, `IdempotencySafetyAnalyzer.cs`, `AuthoringSuggestionGenerator.cs` existed in `Poly/DomainModeling/Analysis/` but were never registered in `DomainModelAnalyzer.BuildPipeline()`.

**What replaced them:** `AuthoringSuggestionAnalyzer.cs` — a single, registered analyzer producing three kinds of authoring hints (missing stages, missing actions, missing policies). Wired into the pipeline at `UseDomainModelAnalysisPipeline()` after subscription analyzers. Uses `DomainModelDiagnosticCodes.AuthoringSuggestion` ("DMAS001") for its hints, exposed via MCP `get_domain_suggestions`.

### V3 Builders (9 files, ~600 lines) — KEEP

**What they are:** Fluent builder API for constructing V3 domain models.

**Why keep:** The builders ARE the primary construction API for V3. They're the equivalent of V2's `DomainMutationCommand` system, but for initial construction rather than mutation. Single consumer today because V3 itself has a single consumer — once V2 is migrated, they become the primary path.

### V2→V3 type gaps — ARCHITECTURAL, NOT SIMPLIFIABLE

`Actor`, `Rule` system, `ActionTrigger`, `EventSubscriptionAudience` exist in V2. Actor v1 is being implemented for V3 in [#1504](https://github.com/scoizzle/Poly/issues/1504) (decided syntax and semantics in the [actor ADR amendment](../decisions/2026-11-11-actor-principal-and-policy-evaluation.md)): slice 1 ships actor declarations and `ActorMetadata`; slice 2 the `Principal` support type, entry-point threading, actor resolution and storage contract; slice 3 the `actor` expression root (`actor`, `actor.Id`, `actor.<Member>`, `actor has role "X"`), identity comparison by actor key and the D7 `Unauthenticated`/`Forbidden` failure kinds; slice 4 navigation stamping `assign Reviewer to actor`, the scalar-stamp warning, read-only claim properties and the stored-row upsert keyed by the shared principal key; slice 5 qualified actor policies (`require Actor.Policy`/`require not Actor.Policy`) and the platform-neutral principal-only/resource-based classification with generated ASP.NET Core authorization definitions and handlers; slice 6a generated Identity storage (`ApplicationUser : IdentityUser<string>` with one shared-key one-to-one FK table per stored actor type), JwtBearer host auth from deploy config with an overridable principal mapper, route `RequireAuthorization`, D7 ProblemDetails 401/403 codes and concurrent-first-use stored-row upsert retry; slice 6b SignalR hub auth (hub/subscribe/presence `require Actor.Policy` principal-only policies, `MapHub` authorization with D7 connect codes, per-call `IAuthorizationService` checks before group/presence mutation, principal-derived presence identity, hub-path-scoped `access_token` query JWT handling, and hub auth metadata in `operations.json`/`x-poly-hubs`/typed client); in an actor-entity policy `this` is the target record (the resource) and `actor` is the caller, not aliases; a policy reading `this` is resource-dependent and cannot be a qualified require target, while a policy reading only `actor` stays principal-only. The other gaps have no V3 plan. Porting them is additive work, not simplification.

### V3 evolution layer — DORMANT INFRASTRUCTURE

~2,000 lines, 66 `DomainChange` subtypes, working applicator. Zero production consumers. Part of the V3 data model under active Phase 1 development. Removing it now and rebuilding later is lost effort.

### 66 > 42 mutation tax — OBSERVATION

V3 has 66 `DomainChange` subtypes vs V2's 42 `DomainMutationIntent` subtypes. One of V3's stated goals was reducing mutation surface. This warrants architectural review but isn't a simplification opportunity — you can't remove V3 change types without breaking the evolution layer.
