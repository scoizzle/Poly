# Poly.DomainModeling

Immutable domain facts, evolution, analysis, and lower-to-AST. Product surface is `.poly`.

**Platform map:** [`docs/CORE.md`](../../docs/CORE.md).  
**Metadata and artifacts:** [`docs/plans/archive/completed-2026-08-late/domainmodeling-metadata-artifact-catalog-2026-08-15.md`](https://github.com/scoizzle/Poly/blob/067bde75f69646fdf134f7c53ffdf62b463f24fd/docs/plans/archive/completed-2026-08-late/domainmodeling-metadata-artifact-catalog-2026-08-15.md).

## Three nouns

1. **Domain** — facts only (types, navs, contracts, `uses` ids). It does not load libraries.
2. **Catalog** (`LibraryCatalog`) — which libraries this process knows (`temporal`, `storage`, `sqlite`, …).
3. **Session** (`DomainSession`) — this unit’s concept bindings: meaning, folds, type maps, artifacts. Poly’s spell is closed.

`.poly` is one language. `uses foo` loads Foo’s concepts (what `Now` or `column` means), not a dialect. Some libraries **bind product doors** (REST) or projections (SQL); they do not give the Domain a `Main`. MCP holds a `DomainSession` and is the **interactive harness** (simulate with supplied context). Another Poly domain is `ImportedContract`, not a library id.

## How you enter

One door per job. Do not add a fourth assembler.

| You have | Call | Do not |
|----------|------|--------|
| A `Domain` | `DomainSession.Open(domain)` | Re-open from ids beside the domain |
| `.poly` text | `DomainSession.ForSource(DslFrontEnd.Instance, poly, seed, catalog)` then `new PolyDslParser(poly, session)` | A parameterless parser |
| Analysis | `session.Analyze(domain)` | `DomainModelAnalyzer.Analyze` (tests/runtime leftovers only) |
| Mutation | `new DomainEvolution(domain).Apply(changes, session)` | Apply without a session when maps matter |
| CLI emit | `session.Emit` (entity C#) then bag-gated DbContext/HTTP | `GenerateAllFiles` / inventing files without analysis bags |

A library is `Id` + `Register`. The product library slot is `AddAnalyzer` (`INodeAnalyzer`); `uses` means those passes run on `session.Analyze`. Duplicate ids fail closed. Agent lock: [`docs/decisions/2026-08-15-domain-library-extensions-mcp-harness.md`](../../docs/decisions/2026-08-15-domain-library-extensions-mcp-harness.md).

## Quick start

```csharp
using Poly.DomainModeling.Bootstrap;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Packs;

Domain domain = DomainFactory.Create("Orders"); // temporal primitives; no uses temporal
var session = DomainSession.Open(domain);

var result = new DomainEvolution(domain).Evolve()
    .AddEntity("Order")
    .AddPropertyToEntity("Order", new Property("Status", new DomainTypeReference("Text"), []))
    .Apply(session: session);

if (result.Succeeded)
    domain = result.Root;
```

### Query

```csharp
using Poly.DomainModeling.Queries;

var overview = DomainQueries.Overview(domain);
var entity = DomainQueries.GetEntity(domain, "Order");
```

### Rules

1. Every `Apply()` returns a new `Domain`. The original is untouched.
2. Evolution is gated by domain analysis. Failure rolls back.
3. MCP owns the tool conversation (`Poly.Mcp`). `DomainSession` is the loaded-library context, not the MCP session.
4. Prefer `DomainSemanticLookupExtensions` over tree scans. Runtime requires `DomainCatalogMetadata`.
5. C# / program Syntax IR is produced at export (`DomainProgramProjection.ToSyntax`), not mid-pipeline — a **module** of types and operations, not a process.
6. Shipped DSL/effects must lower to a complete operation AST. Do not add `Comment` / `EffectExecutor` / consumer lowering flags as product meaning.
7. Product hosts (REST, …) are opt-in libraries. Core does not emit `Program.cs`.

### Analysis pipeline

```text
Shape → Catalog → Gates / facts → Coupling → Hints
                     │
                     ▼
              DomainCatalogMetadata — later passes read this
Registration order is the schedule. Libraries fill ExpressionMeaning (inference, checks, lowering, defaults); core gates and lowering read it.
Libraries append flags after this list (not mid-list passes). Persistence libraries append StoragePass. They seed primitives via `IDomainLibrary.PrimitiveSeeds`.
```

## Directory overview

The `.poly` text front end (tokens, grammar, parser/printer, outline and edit) is the `Poly.Extensions.Dsl` extension module above DomainModeling; DomainModeling names no DSL types and analysis/lowering use the neutral `StructuralExpressionPrinter` and read positions from the optional `Node.Location`. `DomainSession`/`PolyCompiler` reach the front end through `IFrontEnd`; `AnnotationRegistry`/`ExpressionFormRegistry` stay the neutral registries with front-end state attached through `IRegistryExtension`.

Layout matches [`docs/plans/archive/completed-2026-08-late/domainmodeling-target-architecture-2026-08-16.md`](https://github.com/scoizzle/Poly/blob/067bde75f69646fdf134f7c53ffdf62b463f24fd/docs/plans/archive/completed-2026-08-late/domainmodeling-target-architecture-2026-08-16.md). Namespaces follow folders: facts in `Ontology` (and `Ontology.Contract` / `Constraints` / `Effects` / `Bootstrap`), walkers in `Dispatch`, instances in `Runtime`. Do not `global using` `Ontology` in the core `Poly` assembly — `Action`/`Add`/`ValueType`/`PrimitiveType` collide with `System` and `Poly.AbstractSyntax.Nodes`. Sibling folders use explicit usings plus aliases.

| Directory | Purpose |
|-----------|---------|
| `Ontology/` | Facts: Domain, Entity, effects, constraints, contracts, `Bootstrap/` |
| `Dispatch/` | Closed-world walkers (`DomainExpressionDispatch`, `EffectDispatch`) |
| `Compile/` | `DomainSession`, `SessionBuilder`, catalog, library + artifact contracts |
| `Language/` | Moved to `src/Poly.Extensions.Dsl/` (the `.poly` front end; implements `IFrontEnd`) |
| `Meaning/` | Folds, forms, print maps, `ExpressionMeaning`, annotations, neutral `DomainTypeMap` |
| `Analysis/` | Domain analyzers on the shared Analysis substrate |
| `Lowering/` | DomainExpression → AST, C# export |
| `Runtime/` | `ModuleInstanceExecutor` — interpreter host over the module dictionary |
| `Evolution/` | `DomainEvolution`, `DomainChange` |
| `Queries/` | MCP/query projections |
| `Libraries/` | In-assembly language seeds (`Temporal/`); generic storage lives in `src/Poly.Extensions.Storage/` |
| `ContractFill/` | Another Domain → `ImportedContract` (not session load) |
| `Constraints/` | Constraint types |
| `Effects/` | Effect types |

## Decisions

- [docs/decisions/2026-08-15-domain-library-extensions-mcp-harness.md](../../docs/decisions/2026-08-15-domain-library-extensions-mcp-harness.md)
- [docs/decisions/2026-08-14-domain-libraries.md](../../docs/decisions/2026-08-14-domain-libraries.md)
- [docs/decisions/2026-05-31-immutable-core-domain-modeling.md](../../docs/decisions/2026-05-31-immutable-core-domain-modeling.md)
