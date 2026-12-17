# ADR: Split Poly into layered class-library modules

**Date:** 2026-12-17  
**Status:** Proposed — waiting for owner approval  
**Deciders:** Scot Murphy  
**Related:** [`AGENTS.md`](../../AGENTS.md) Platform refactor charter · [`docs/CORE.md`](../CORE.md) · [`2026-09-04-frozen-core-pipeline.md`](2026-09-04-frozen-core-pipeline.md) · [`2026-09-05-lowered-module-is-domain-meaning.md`](2026-09-05-lowered-module-is-domain-meaning.md) · `/Users/scoizzle/work/poly-backcast/backcast.md` (2026-12-14)

## Context

Poly's layering is kept in conventions, folders and grep tests. Almost all engine
code lives in one project (`Poly/Poly.csproj`, 605 C# files under `Poly/`), so
folders can reach in any direction and the compiler cannot stop a reverse layer
edge. The 2026-12-14 backcast found a 16-module cycle, 22 two-way namespace
edges and 29 layering violations, most of them cheap to cut. The agreed target
is separate class-library projects with the compiler enforcing the layering,
and one `Poly` executable as the composition root on top.

Owner ruling (Scot, 2026-12-17): Poly has zero consumers, so public APIs,
namespaces, type names and project layout may break freely. The plan optimizes
for the target architecture, not for minimal churn. Every slice must still build
and pass the full test suite on its own, no new package dependencies, no new
features or front ends (leave the seam), no AGENTS.md edits, no merges.

### Baseline (master @ `8323bf18`, 2026-12-17)

- Toolchain: `global.json` pins .NET SDK 10.0.100 (`rollForward: latestMinor`).
  This machine had only SDK 11.0.101; installed SDK 10.0.100 with
  `dotnet-install.sh` into `~/.dotnet`. No NuGet dependency was added.
- `dotnet build` (whole solution): **succeeded, 0 warnings, 0 errors** (exit 0).
- Full suite `dotnet run --project Poly.Tests/Poly.Tests.csproj`:
  **10,801 total, 10,801 succeeded, 0 failed, 0 skipped** (exit 0, 3m 52s).
- Public surfaces today: `.poly` → analysis → generated C# / VM result,
  MCP tools (`Poly.Mcp`) and `polyc` (`build`, `check`, `lsp`, `mcp`).

## Model framing (2026-12-17)

In Poly, a domain model is already an AST with domain invariants: `DomainObject :
Node`, so every domain/ontology node is a `Poly.Ast.Node`, and analysis checks
sane invariants before lowering translates the domain AST into an executable
Syntax AST (`Node` trees the VM interprets and the C# emitter prints).

This framing drives the split:

- `Poly.AbstractSyntax` is the right home for `Node`, node identity/metadata and
  the analysis framework (bags, diagnostics, node replacement); AST + analysis
  in one module is not a convenience, it is the invariant-checking substrate.
- `Poly.DomainModeling` is the domain AST/grammar + its invariant analyzers +
  lowering (`Ontology`, `Language`, `Analysis`, `Lowering`, `Compile`), kept
  together as one platform-neutral module. It is not a runtime or a second
  interpreter; there is no domain runtime type to ship.
- Invariants stay fail-closed in analysis, and lowering only translates an
  analyzed domain AST into an executable one; emit and VM consume that lowered
  AST (no analysis in lowering, no second meaning, no emitter patches to hide a
  wrong lowering). A translation that cannot produce a plausibly valid
  executable AST must refuse, not guess.
- Front ends emit AST nodes/facets through the public seam; target emitters
  consume the lowered executable AST. The generated app needs a small emitted
  host support scaffold (result/failure/storage/policy contracts), but never a
  Poly runtime library — the domain semantics live in the translated AST.

## Target layering

Lowest first; **a project may reference only projects to its left**.

```text
core:         Poly.Grammar
              → Poly.Introspection (type/member/type-system contracts + CLR provider)
              → Poly.AbstractSyntax (AST + analysis framework in one module;
                                      analysis namespace Poly.AbstractSyntax.Analysis)
              → Poly.Interpretation (Interpreter, VM/ABI, neutral semantic passes)
              → Poly.DomainModeling (platform-neutral domain language, ontology,
                                      analysis, lowering to generic Syntax, simulation)
extensions:   Poly.Extensions.CSharp (C# front end + codegen: reader/writer/tokenizer/type
                           system + C#-specific analysis rules + the one C# generator)
              → Poly.Extensions.Storage / Poly.Extensions.Storage.Sqlite /
                Poly.Extensions.Storage.SqlServer / Poly.Extensions.Storage.MySql
              → Poly.Extensions.Product · Poly.Extensions.TestGeneration
hosts:        Poly.Compile · Poly.DslCompiler · Poly.Mcp · Poly.Cli (polyc host)
root:         Poly executable (composition root; loads modules, owns Main)
```

Rules that follow from the direction:

- `DomainModeling` depends on `Interpretation`, never the reverse.
- `Interpretation` and lower modules never reference `CSharp`, `DomainModeling`
  or any module/host. C# is a module, not the default type system.
- `DomainModeling` is platform-neutral: no C# names/type system/writer, no SQL,
  no HTTP, no CLR storage slots in its public surface.
- Front ends (C# now, PL/SQL later) are modules above `DomainModeling`; they add
  analyzers, type-system rules, projection readers and facets through a public
  seam, never by changing a core node meaning.
- **No runtime library ships with customer code.** `Poly.Runtime` is dissolved:
  generated apps get a small emitted support scaffold (result/failure/
  action-scope/storage/policy contract types) compiled into the app's own
  assembly/namespace, so a customer binary depends only on the BCL and the
  app's host packages, never on a Poly runtime assembly or NuGet package. The
  engine's internal copy of that contract lives in a core module
  (`Poly.Interpretation`), not a shipped package. No `Poly.Runtime` project or
  package survives.

Note on order: the charter's module direction is `Grammar → Introspection →
Ast → Analysis → Interpretation → DomainModeling`. This puts the AST and
analysis projects to the right of `Introspection` (so the AST project →
`Introspection` is allowed, leftward). The intent of "Grammar / Ast and
Analysis → Introspection" in the brief is the same stack; this ADR uses the
explicit charter edges.

**Naming and module update (2026-12-17):** `Poly.Ast` and `Poly.Analysis`
become one module, `Poly.AbstractSyntax`, with two namespace areas:
`Poly.AbstractSyntax` / `Poly.AbstractSyntax.Nodes` (the AST) and
`Poly.AbstractSyntax.Analysis` (the analysis framework). `Poly/Ast/` and
`Poly/Analysis/` both move into `src/Poly.AbstractSyntax`; no project keeps the
old `Poly.Ast` / `Poly.Analysis` names and there is no separate
`Poly.AbstractSyntax.Analysis` project. Merging is sound because the 18-file
analysis framework depends on the AST (never the reverse), both sit below
`Interpretation`, and no other module needs one without the other; the outer
layering stays compiler-enforced through `Poly.AbstractSyntax`'s project
references. The internal AST ← Analysis direction stays a folder/namespace rule
checked by the architecture test (AST namespaces never reference
`Poly.AbstractSyntax.Analysis`), not a second assembly.

**Project naming update (2026-12-17): "Pack" becomes "Extension".** Every
extension module is referred to as an Extension and lives under the
`Poly.Extensions.*` namespace/project family. The existing `Poly.Packs.*`
projects are renamed when their layers move: `Poly.Packs.Storage` →
`Poly.Extensions.Storage`, `Poly.Packs.Sqlite` →
`Poly.Extensions.Storage.Sqlite`, `Poly.Packs.SqlServer` →
`Poly.Extensions.Storage.SqlServer`, `Poly.Packs.MySql` →
`Poly.Extensions.Storage.MySql`, `Poly.Packs.Product` →
`Poly.Extensions.Product`, and the C# module is `Poly.Extensions.CSharp`;
the new test-artifact library is `Poly.Extensions.TestGeneration` (HTTP, if a
separate project, is `Poly.Extensions.Http`; PL/SQL later is
`Poly.Extensions.PlSql`). Namespaces follow the project names. The existing
6-file helper project `Poly.Extensions` is **retired, not turned into a
`Poly.Utilities`, `Poly.Foundation` or `Poly.Core` project**: three files are
unused (`PropertyInfoExtensions`, `SpanBoundsUtilities`, `TypeExtensions`) and
are deleted; the two live `Guard` methods are folded into `DomainModeling`
(their only consumer, `Ontology/DomainExpression.cs`); the dictionary
`GetOrAdd` calls in Ast/Analysis become local `TryGetValue` code (or one stays
with its consumer); and the one `ZipAll` call in Introspection is inlined into
`TypeMemberQueryExtensions`. So `Poly.Extensions.*` belongs solely to the
Extension module family, with no generic helper assembly. The current-inventory
table above lists master's names; every target section and slice uses the new
names, and no `Poly.Packs.*` project survives the split.

**Runtime update (2026-12-17): dissolve `Poly.Runtime`.** The 16-file
`Poly.Runtime` library is not a target project and stops shipping as a package.
Generated C# emits its own support scaffold for the contract types the app uses
(`DomainResult*`, `DomainFailure*`, `ConstraintFailureException`, `ActionScope`,
storage port/journal, policy/principal, `IVersioned`, etc.) into the app's
compilation/namespace; the app compiles to binaries with no Poly assembly
reference. The engine-side equivalents (needed by VM/ABI, domain analysis,
`Poly.Compile`, `Poly.Mcp` and tests) move into `Poly.Interpretation` as the
core-internal runtime contract, with `Poly.DomainModeling` referencing it
leftward. The `Poly.Runtime` csproj/package is deleted; package output is
self-contained generated apps, not Poly runtime shipping.

## Current project inventory (master @ `8323bf18`)

| Project | Kind | Files | Project references |
|---|---|---:|---|
| `Poly/Poly.csproj` | Library, monolithic core (`net10.0`) | 605 | `Poly.Runtime` |
| `Poly.Runtime/Poly.Runtime.csproj` | Library, BCL-only | 16 | none |
| `Poly.Mcp/Poly.Mcp.csproj` | Library (MCP server) | 19 | `Poly`, `Poly.Compile`, `Poly.Packs.Product` |
| `src/Poly.Compile` | Library (compiler facade) | 7 | `Poly` |
| `src/Poly.DslCompiler` | Library (legacy facade) | 1 | `Poly`, `Poly.Compile`, `Poly.Packs.Product` |
| `src/Poly.Packs.Product` | Library (DbContext/Minimal API generators) | 19 | `Poly`, `Poly.Packs.Sqlite`, `Poly.Packs.SqlServer` |
| `src/Poly.Packs.Sqlite` | Library | 3 | `Poly` |
| `src/Poly.Packs.SqlServer` | Library | 4 | `Poly` |
| `src/Poly.Packs.MySql` | Library | 3 | `Poly` |
| `src/polyc` | Exe (`polyc`, CLI+LSP+MCP dispatch) | 6 | `Poly`, `Poly.Compile`, `Poly.Packs.Product`, `Poly.Mcp` |
| `Poly.Tests` | Exe (TUnit, 762 test files) | — | `Poly`, `Poly.Benchmarks`, `Poly.Mcp`, `Poly.Compile`, `polyc`, `Poly.DslCompiler`, 3 module projects |
| `Poly.Benchmarks` | Exe | — | `Poly` |
| `Poly.Demo/*`, `demo/Poly.RestApi` | Demo apps | — | `Poly.DslCompiler` / `Poly` |

Namespaces today (C# file count): `Poly.Ast*` 96, `Poly.Analysis` 18,
`Poly.Introspection*` 47, `Poly.Interpretation*` 77 (incl. `CSharp` 17 and
`Vm.Abi` 14), `Poly.DomainModeling*` 340, `Poly.Grammar` 20,
`Poly.Extensions` 5, `Poly` root 1. `Poly.Mcp`, `Poly.Compile`,
`Poly.DslCompiler`, `Poly.Packs.*`, `Polyc`. Target names drop `Packs` entirely (see the naming note below).

Existing internal seams already usable by modules: `Facet` record with
`DomainType.Facets`, `Property.Facets`, `EnumType.MemberFacets`;
`SessionBuilder` accepts analyzers, constraint compilers, artifact contributors,
storage conventions, target type system, contract contributions, libraries;
`IAnnotationSyntax` and `ITypeSystem` are public. `Poly.Runtime` is already a
separate project with no Poly references.

## Actual dependency graph and wrong-way edges

Current reference graph is star-shaped: every module, host, `polyc`, MCP, demo,
benchmarks and tests projects references the monolithic `Poly`. Inside `Poly`
the namespace/module graph from the backcast map (updated for `8323bf18`) has
one large cycle and many two-way axes. Wrong-way edges are references from a
lower project to a higher one in the target order above.

### Wrong-way edges (7 semantic edges, 16 files)

| # | From → To | Files (real type/namespace use) | How it is broken |
|---|---|---|---|
| 1 | `Analysis` → `Interpretation` | `Poly/Analysis/AnalysisTypeSystem.cs` (uses `AstTypeIdentity` in `Interpretation.Analysis.Semantics`) | Move `AstTypeIdentity` and the AST-backed type definitions it compares (`AstTypeDefinition`, `AstCollectionTypeDefinition`, `AstGenericParameterTypeDefinition`, `AstTypeRegistry` support) down from `Interpretation/Analysis/Semantics` into `Poly.AbstractSyntax` under namespace `Poly.AbstractSyntax.Analysis` (they only need the AST + `Introspection`). `Interpretation` consumes them from `Poly.AbstractSyntax` (leftward). |
| 2 | `Analysis` → `CSharp` | `AnalysisContext.cs`, `AnalysisResult.cs` (both default to `CSharpTypeSystem.Shared`) | Delete the C# default. `AnalysisContext` and `AnalysisResult` require an explicit `ITypeSystem` supplied by the session/host/module; fail closed when absent. `Poly.Extensions.CSharp` supplies `CSharpTypeSystem`. |
| 3 | `Introspection` → `CSharp` | `CommonLanguageRuntime/ClrTypeDefinition.cs` (`CSharpBuiltIns.IsNativeInteger`, `CSharpTypeSystem.Shared`) | CLR definitions report the `ITypeSystem` that owns them (passed by the type-system/registry), not a global C# singleton. Move the native-integer operator exclusion into the CLR host rule (`ClrBuiltInRules`) as a CLR fact. No C# reference from `Introspection`. |
| 4 | `Interpretation.Analysis` → `CSharp` | `ConstantFoldingPass.cs`, `Semantics/SyntaxTypeCompatibilityAnalyzer.cs`, `Semantics/DateOffsetRule.cs`, `Semantics/TypeDefinitionNodeAnalyzer.cs`, `Semantics/AwaitPattern.cs` | These passes encode C# vocabulary/rules (`SimpleType`, `ICSharpTypeRules`, `CSharpBuiltIns`, `CSharpTypeNames`, `CSharpTypeSystem`). Move the C#-specific passes/rules to `Poly.Extensions.CSharp`; keep only language-neutral passes in `Poly.Interpretation`. `Interpretation` exposes rule/pipeline seams (`ITypeSystemRule`, analyzer registration) through which the C# module contributes its passes when analyzing C# or the lowered module. |
| 5 | `Interpretation.Vm.Abi` → `CSharp` | `Vm/Abi/LocalType.cs` (`CSharpTypeSystem.Shared.Conversion`) | `AbiEmitter`/`LocalType` take the caller's `ITypeSystem` (host/module supplies C# system) instead of reading the C# singleton. Move C# built-in numeric promotion logic (`AbiEmitter.CSharpBinaryNumericType`) behind the type-system conversion/operator query (`ITypeSystem`), so the VM ABI has no C# arithmetic semantics. |
| 6 | `DomainModeling` → `CSharp` | `Compile/DomainSession.Emit.cs` (`CSharpWriter`, `CSharpNamespace`), `Compile/DomainSession.cs` (default `CSharpTypeSystem.Shared`), `Meaning/DomainTypeMapping.cs` (`CSharpTypeSystem.Shared`), `Libraries/Tests/TestsArtifactContributor.cs` (`CSharpWriter`, `CSharpNamespace`) | Move the C# emission path (`Emit`, `EmitSingleUnit`, `CSharpNamespace`, printing through `CSharpWriter`) out of `DomainModeling` into `Poly.Extensions.CSharp` (code generation layer). `DomainModeling` keeps lowering to generic Syntax artifacts and an explicit `ITypeSystem` (no C# default). Neutralize `DomainTypeMapping.TryClrType` (CLR grounding without C# system). Move `TestsArtifactContributor`/`TestsLibrary` to `Poly.Extensions.TestGeneration` or inject a printer from the module seam. Remove 19 stale `using Poly.Interpretation.CSharp;` lines (rest of the 21 in `DomainModeling`; only 2 are real) and the comment-only references. |
| 7 | `Interpretation.Vm.Abi` → `DomainModeling` namespace | `Vm/Abi/AbiEmitter.Invoke.cs`, `Vm/Abi/AbiEmitter.Expressions.cs` reference `Poly.DomainModeling.Runtime.ConstraintFailureException`; the type physically lives in `Poly.Runtime` but declares `namespace Poly.DomainModeling.Runtime` | Dissolve `Poly.Runtime` (slice 3): move `ConstraintFailureException` and the rest of the engine-side runtime contract into `Poly.Interpretation` (core-internal), and have generated C# emit its own app-local copy. Update `AbiEmitter`, `CSharpWriter` emitted scaffold/imports and tests. This namespace edge disappears with the runtime project. |

Raw namespace scan also reports `DomainModeling → CSharp` as 23 files; only 4 use
real C# types (row 6), 19 are stale usings and 4 are comments. Other map
"edges" that look wrong are actually allowed by the charter order:
`Ast → Introspection` (row: `MethodDefinitionNode` uses `OperatorKind` /
`ConversionOperatorKind`) is leftward and stays; `Analysis → Ast/Introspection/
Extensions` is leftward; `Interpretation → Analysis/Ast/Introspection` and
`DomainModeling → Interpretation/Ast/Introspection/Analysis/Grammar/Runtime` are
leftward. `CSharp → Ast/Introspection/Grammar/Analysis/Interpretation` is
leftward for the module and stays once `Poly.Extensions.CSharp` sits above `DomainModeling`.
`Poly.Mcp → Poly.Compile/Poly.Extensions.Product`, `polyc → Poly.Mcp/Compile/Poly.Extensions.Product`,
`Poly.Extensions.Product → Sqlite/SqlServer`, `Poly.DslCompiler → Compile/Product` are
all downward/hostward once those layers are split.

### Platform leaks inside `DomainModeling` (not project edges yet; would become wrong-way when modules are split)

1. **SQL/CLR slots in core type mapping**: `Meaning/TypeMappingRegistry.cs`
   (`ToSqlColumnType`, `ToClrTypeName`, SQL/CLR override dictionaries) and
   `Meaning/DomainTypeMapping.cs` (`ToClrTypeName`, `ToSqlColumnType`,
   `IsNonNullableClrValueType`, `TryClrType`, `TryDefaultMember`) bake C# and
   generic SQL names into the neutral model.
2. **Storage facts in core analysis**: `Analysis/StorageAnalyzer.cs`,
   `StorageModel.cs`, `StoragePass.cs`, `StorageMappingMetadata.cs`,
   `PersistenceSurfaceMetadata.cs`, `Libraries/Storage/*`
   (`StorageFacetLibrary`, `PersistenceEmitLibrary`, `UniqueConstraintCompiler`).
3. **HTTP library in core**: `Libraries/Http/HttpLibrary.cs` and
   `Analysis/HttpSurfaceMetadata.cs` (`HttpSurfacePass`).
4. **C#-specific names/reserved surface in core**: `Analysis/ReservedNames.cs`
   enumerates C# compile errors (`CS0542`, `CS0076`), `System`/`Poly` namespaces
   and generated C# member names; `DomainExpressionLoweringPass`/`DomainToCSharpExporter`
   names and comments assume the C# writer; `DomainModeling/Libraries/Tests`
   prints C# through `CSharpWriter`.
5. **Default target type systems**: `DomainSession.TargetTypeSystem` falls back to
   `CSharpTypeSystem.Shared`; `AnalysisContext`/`AnalysisResult` fall back to the
   same singleton.

### How the platform leaks are broken

- Add the public **projection contract** on `SessionBuilder` (keyword/facet
  reader registration, module analyzer/expression-form/type-map registration) and
  move SQL/CLR vocabulary out of `DomainModeling` into `Poly.Extensions.Storage`
  (generic) and the C# module / `Poly.Extensions.Product` where host-specific.
  `DomainModeling` keeps neutral primitive kinds and the projection protocol
  only. Vendor modules register their SQL type maps through the contract; the C#
  module owns CLR spelling/type names.
- Move generic storage facet/analyzer/type mapping/persistence emit to
  `Poly.Extensions.Storage`; `Poly.Extensions.Storage.Sqlite`/`SqlServer`/`MySql` reference it and
  `DomainModeling`; they never reference the old monolith.
- Move `HttpLibrary`/`HttpSurfacePass` to `Poly.Extensions.Product` (the only HTTP
  host provider today) or a `Poly.Extensions.Http` project above `DomainModeling`.
- Move `ReservedNames` target-language rows to the C# module (contributed through
  the front-end/projection seam) and leave only neutral domain-name rules in
  `DomainModeling`.
- Move the `uses tests` library/contributor to `Poly.Extensions.TestGeneration` above the C#
  module; it can print through the module's writer.
- Spatial/CLR spellings in `Temporal` (`TemporalTypeMaps`) go through the
  projection contract; no hard-coded CLR names in core.

## Target project list and what moves where

Directory layout: all new class-library projects under `src/` (existing
`src/Poly.Compile`, `src/Poly.DslCompiler`, `src/polyc` keep their paths
until the host slice; the existing `src/Poly.Packs.*` projects are renamed and
moved when their layers split, and no target project is called `Packs`); the
monolithic `Poly/` project is dissolved when its last code moves, and the
existing `Poly.Runtime` project is dissolved in slice 3 rather than moved.
Tests stay in `Poly.Tests` during the split so the Testing Overhaul branch
(#1180) is not touched; test namespaces/usings follow the moved types in each
slice.

### No runtime or shared helper library

- **No `Poly.Runtime` library.** The 16-file `Poly.Runtime` project is
  dissolved in slice 3, not extracted and not shipped. Generated apps receive
  an emitted support scaffold compiled into their own assembly/namespace (no
  Poly reference; BCL + host packages only). The engine's internal runtime
  contract (`DomainResult*`, `DomainFailure*`, `ConstraintFailureException`,
  action scope, storage port/journal, policy/principal, `IVersioned`, key
  codec) moves into `Poly.Interpretation`, which `Poly.DomainModeling` already
  may reference. `Poly.Compile`, `Poly.Mcp` and tests reference that core
  contract, never a shipped runtime package.
- **No shared helper project.** `Poly/Extensions/` is retired in slice 2 rather
  than extracted as `Poly.Utilities`/`Poly.Core`: unused helpers are deleted and
  the live ones (`Guard`, the dictionary `GetOrAdd` uses, `ZipAll`) move into
  their consumers as described above. Every module keeps its own small private
  helpers; no foundation helper assembly exists.

### Core (low → high)

- **`Poly.Grammar`** (`src/Poly.Grammar`) — move `Poly/Grammar/` (20 files:
  `Grammar`, `Matcher`, `Pattern*`, `Printer`, `SourceText`, token
  readers/writers, `NameTable`, etc.). No Poly dependencies.
- **`Poly.Introspection`** (`src/Poly.Introspection`) — move
  `Poly/Introspection/` (47 files: contracts `ITypeSystem`, `ITypeDefinition`,
  `ITypeMember`, `ITypeOperator`, `ITypeConversion`, `TypeSystemRules`,
  extensions; `CommonLanguageRuntime/` CLR provider). No Poly dependencies.
  Cut `ClrTypeDefinition` from the C# singleton (edge 3). CLR
  provider remains the first host inside this project for the split; extracting
  it as a host module can be a later row if needed.
- **`Poly.AbstractSyntax`** (`src/Poly.AbstractSyntax`) — one module holding
  both the AST and the analysis framework:
  - AST: move `Poly/Ast/` (96 files: `Node`, `NodeId`, `NodeExtensions`,
    `Nodes/**`) and rename `Poly.Ast` → `Poly.AbstractSyntax`,
    `Poly.Ast.Nodes` → `Poly.AbstractSyntax.Nodes`.
  - Analysis: move `Poly/Analysis/` (18 files: `AnalysisContext`,
    `AnalysisResult`, `Analyzer*`, `Diagnostic`, metadata, `ExecutionStack`,
    `NodeDiffUtil`, etc.) and rename `Poly.Analysis` →
    `Poly.AbstractSyntax.Analysis`; add the AST-backed type definitions moved
    down from Interpretation (edge 1). Remove the C# type-system default
    (edge 2); callers/session/hosts supply the `ITypeSystem`.
  References Introspection only (allowed leftward;
  `MethodDefinitionNode`'s operator/conversion kinds). No project keeps the old
  `Poly.Ast` / `Poly.Analysis` names. Internal rule: AST namespaces never
  reference `Poly.AbstractSyntax.Analysis`; checked by the architecture test.
- **`Poly.Interpretation`** (`src/Poly.Interpretation`) — move
  `Poly/Interpretation/` minus `CSharp/` and minus C#-specific passes: root
  (`Interpreter*`, `NodeFacts`, `ExecutionResult`, `ReferenceEqualityComparer`),
  `Vm/**` (incl. `Abi/**`), `Analysis/**` neutral passes (`ControlFlow`,
  `ConstantFolding` only if made neutral — the C# value-folding rules move to
  CSharp), `Mermaid/**`. References Grammar, Introspection, Ast,
  Analysis. No CSharp, no DomainModeling. Take `ITypeSystem` explicitly in
  `AbiEmitter`/`LocalType`; remove C# numeric promotion (edges 4/5); keep the
  procedural foundation independent of domain modeling.
- **`Poly.DomainModeling`** (`src/Poly.DomainModeling`) — move
  `Poly/DomainModeling/` minus platform modules/codegen: `Ontology/**` (domain
  AST, facets, effects, constraints, contracts, bootstrap), `Language/**` (DSL
  tokenizer/parser/outline/printer), `Meaning/**` (neutral part + projection
  contract), `Analysis/**` (neutral passes; storage/http/C# reserved names
  removed in module slices), `Compile/**` (session, catalog, artifacts, pipeline;
  no `CSharpNamespace`, no `Emit` print path, no C# default type system),
  `Evolution/**`, `Queries/**`, `Runtime/**` (module instance executor over
  Interpretation), `Lowering/**` (domain→generic Syntax lowering; rename
  `DomainToCSharpExporter` to a neutral name such as `DomainModuleLowering` in
  this slice or a follow-up, keeping its public behavior). References
  Grammar + Introspection + `Poly.AbstractSyntax` + Interpretation. No
  CSharp, no module, no host.

### Code generation and platform modules (above DomainModeling)

- **`Poly.Extensions.CSharp`** (`src/Poly.Extensions.CSharp`) — the C# platform module:
  - C# language front end/surface from `Poly/Interpretation/CSharp/` (17 files:
    `CSharpReader`, `CSharpWriter`, `CSharpTokenizer`, `CSharpTokenWriter`,
    `CSharpGrammar`, `CSharpLanguage`, `CSharpScript`, `CSharpTypeSystem`,
    `CSharpBuiltIns`, `CSharpTypeNames`, `SimpleType`, `ICSharpTypeRules`,
    `TypeReferenceExtensions`, `CSharpGenerator`, `CSharpComment`, token types).
  - C#-specific analysis passes/rules moved out of Interpretation
    (`ConstantFoldingPass`'s C# numeric rules, `SyntaxTypeCompatibilityAnalyzer`,
    `DateOffsetRule`, `TypeDefinitionNodeAnalyzer`'s C# parts/`AwaitPattern` C#
    defaults) and any C# reserved-name rows.
  - The one C# code generator: the C# emission path moved out of
    `DomainModeling` (`DomainSession.Emit`/`EmitSingleUnit`/`CSharpNamespace`/
    `LowerAndPrint` logic, refactored to operate on the domain/session and
    lowered artifacts), plus C# namespace/identifier escaping helpers.
  - Implements the front-end seam below (first module); references Grammar +
    Introspection + `Poly.AbstractSyntax` + Interpretation + DomainModeling.
    Never referenced by those lower projects.
- **`Poly.Extensions.Storage`** (`src/Poly.Extensions.Storage`) — generic storage
  facet/analyzer/`StoragePass`/`StorageModel`/`StorageMapping*`/
  `PersistenceSurfaceMetadata`, `StorageFacetLibrary`, `PersistenceEmitLibrary`,
  `UniqueConstraintCompiler`, generic SQL type maps. References DomainModeling
  (+ CSharp only if it prints; currently no C# printing). Vendor storage
  modules extend it.
- **`Poly.Extensions.Storage.Sqlite`**, **`Poly.Extensions.Storage.SqlServer`**,
  **`Poly.Extensions.Storage.MySql`** — renamed from `src/Poly.Packs.Sqlite`,
  `src/Poly.Packs.SqlServer`, `src/Poly.Packs.MySql` (namespaces follow);
  reference DomainModeling + `Poly.Extensions.Storage` instead of monolithic `Poly`;
  keep their defaults.
- **`Poly.Extensions.Product`** — renamed from `src/Poly.Packs.Product` (namespace
  `Poly.Extensions.Product`); DbContext/HttpFile/MinimalApi generators remain; reference
  DomainModeling, CSharp, Storage, Storage.Sqlite, Storage.SqlServer; absorb
  `HttpLibrary`/`HttpSurfacePass` (or a sibling `Poly.Extensions.Http`).
- **`Poly.Extensions.TestGeneration`** (`src/Poly.Extensions.TestGeneration`) — move
  `DomainModeling/Libraries/Tests/` (`TestsLibrary`, `TestsArtifactContributor`,
  `TestArtifacts`); references DomainModeling + CSharp (writer).

### Hosts and composition root

- **`Poly.Compile`** (existing `src/Poly.Compile`) — compiler facade
  (`PolyCompiler`, diagnostics, span bridge, line map); references
  DomainModeling + CSharp (and lower modules only as needed), no monolithic
  `Poly`.
- **`Poly.DslCompiler`** (existing) — legacy facade over `Poly.Compile` +
  `Poly.Extensions.Product`; kept as an application adapter above modules, or folded
  into `Poly.Extensions.Product` later; no reverse edge.
- **`Poly.Mcp`** (existing `Poly.Mcp`) — MCP server host library (19 files:
  host, sessions/store/eviction, surface tools/inspect, tools). References
  Compile, Poly.Extensions.Product, DomainModeling/CSharp as needed; no fixed module
  catalog in the library — composition root/catalog supplies the modules (slice 11).
- **`Poly.Cli`** (`src/Poly.Cli`, renamed from `src/polyc`) — host library for
  `PolycApp`/`Options`/`Lsp/*`; no `Main`. Its command surface remains `polyc
  build/check/lsp/mcp` during the split. Keep `polyc` invocable for the
  verification contract (the final composition root can expose it as the
  `polyc` command/alias while `Poly` executable owns `Main`; the `poly`
  subcommand naming from AGENTS charter is a composition-root naming detail,
  not a behavior regression).
- **`Poly` executable** (`src/Poly/Poly.csproj`, `OutputType=Exe`) — the
  composition root on top: owns `Main`, selects/loads modules and the catalog this
  process ships (product catalog, type system, front ends), and dispatches
  build/check/lsp/mcp. References Poly.Cli, Poly.Mcp, Poly.Compile,
  Poly.Extensions.Product, Poly.Extensions.CSharp and needed modules. No lower module references
  it. No `Main` in any library. `polyc` surface stays working end to end.

### Supporting projects

- `Poly.Tests`, `Poly.Benchmarks`, `Poly.Demo/*`, `demo/Poly.RestApi` update
  project references and usings as modules move. `Poly.Tests` remains the single
  test executable for the split (does not touch #1180's testing overhaul).

## Front-end seam (leave it; do not build PL/SQL)

The seam must let a later `Poly.PlSql` (or IL/assembly) module plug into the
same core without changing `DomainModeling`, `Interpretation` or `Analysis`:

1. **Facet bags on all domain elements.** `Facet`/`Annotation` already exist on
   `DomainType`, `Property` and enum members. Extend the same immutable facet
   list to actions, stages, relationships, navigations and the domain/compile
   unit. Facets are metadata only; they never change core node meaning or VM
   execution.
2. **Public projection contract on `SessionBuilder`.** A public registration API
   for a module/front end to contribute keyword/facet readers and printers
   (`IAnnotationSyntax` generalized from the SQL/term special cases), analyzers,
   expression-form/operator claims, type-system rules and artifact contributors.
   Facets reach the model only through this contract. `CoreLibrary` stops
   hard-coding SQL/annotation vocabulary; the C# module and storage modules register
   through it.
3. **Front-end module contract.** Front ends are normal module projects above
   `DomainModeling` that register through the projection contract (their own
   reader/parser, type system, rules and facets). `Poly.Extensions.CSharp` is the first such
   module. Nothing in core names C#, SQL or CLR. Core `DomainModeling` exposes
   domain facts and lowering to the neutral Syntax module; modules own source
   parsing/writing, type vocabulary and target emission.
4. **Hosts load modules, not fixed catalogs.** `polyc` and MCP get their extension
   catalog from the composition root / module selection instead of a hard-coded
   `ProductCatalog` inside core. A future front-end module adds itself there.
5. **Tests for the seam.** Module registration through the public contract, facet
   round-trip/preservation, neutral-domain tests with no C#/SQL vocabulary, and
   the existing public surfaces (DSL → analysis → generated C# / VM result, MCP
   tools, `polyc`). No PL/SQL front end is built.

## Ordered PR slices

Each slice is one PR against `master`, starts from master after #1180 lands,
builds with 0 warnings and passes the full suite (`dotnet build`; `dotnet run
--project Poly.Tests/Poly.Tests.csproj`) on that head. Each touches no
behavior beyond reshaping APIs/namespaces/layout and updating tests to the new
shape (tests may be moved/updated, never weakened or deleted to get green).
No new package dependencies. One full suite per machine at a time.

1. **Extract `Poly.Grammar` + layering guard test.** Create
   `src/Poly.Grammar`, move 20 Grammar files/namespace unchanged, reference it
   from `Poly` (monolith) and test/bench projects as needed. Add the architecture
   test pinning the target layer graph and forbidding reverse project
   references; while the monolith exists it is an explicit transitional node
   removed in slice 13. Expected: build + 10,801 tests green.
2. **Retire `Poly/Extensions` (no new helper project).** Delete the three
   unused helpers (`PropertyInfoExtensions`, `SpanBoundsUtilities`,
   `TypeExtensions`); move `Guard.ThrowIfNullOrEmpty`/`ThrowIfNullOrWhiteSpace`
   into `DomainModeling` (its only consumer) or use BCL guards at
   `DomainExpression.cs`; replace the dictionary `GetOrAdd` calls in Ast/Analysis
   with local `TryGetValue` code; inline `ZipAll` into Introspection's
   `TypeMemberQueryExtensions`. Remove `Poly/Extensions/` and the
   `global using Poly.Extensions;`. No `Poly.Utilities`/`Poly.Core` project is
   created; `Poly.Extensions` stays free for the extension module family.
3. **Dissolve `Poly.Runtime` into core-internal contract + generated support.**
   Move the engine-side runtime contract into `Poly.Interpretation`
   (`DomainResult*`, `DomainFailure*`, `ConstraintFailureException`, action
   scope, storage port/journal, policy/principal, `IVersioned`, key codec;
   namespace follows the module, not `Poly.DomainModeling.Runtime`). Update
   `AbiEmitter`, DomainModeling/analysis/`ModuleInstanceExecutor`,
   `Poly.Compile`, `Poly.Mcp`, tests and the C# emitter: generated C# now emits
   its own app-local support scaffold and `using`/header, compiles without any
   `Poly.Runtime` reference or package, and runs the same behavior. Delete
   `Poly.Runtime/Poly.Runtime.csproj` and its PackageId. Tests prove a generated
   app compiles with no Poly assembly reference while DSL analysis, generated
   code and VM results stay green. (Wrong-way edge 7 gone; no runtime package
   ships.)
4. **Extract `Poly.Introspection` and cut C# default.** Move the 47
   Introspection files to `src/Poly.Introspection`; make CLR definitions carry
   their owning `ITypeSystem`, move native-integer fact into CLR rules; remove
   `CSharpTypeSystem`/`CSharpBuiltIns` references. Monolith references it.
   Update callers/tests to pass `CSharpTypeSystem` explicitly where needed.
   (Edge 3 gone.)
5. **Extract `Poly.AbstractSyntax` (AST + analysis) and cut analysis upward
   edges.** Create `src/Poly.AbstractSyntax`; move the 96 AST files (`Poly/Ast/`)
   and rename `Poly.Ast*` namespaces to `Poly.AbstractSyntax*`, and move the
   18 analysis files (`Poly/Analysis/`) under namespace
   `Poly.AbstractSyntax.Analysis`. Move AST-backed type definitions +
   `AstTypeIdentity` down from Interpretation (or split the concrete synthetic
   definition classes into the analysis area); remove default
   `CSharpTypeSystem.Shared` from `AnalysisContext`/`AnalysisResult` (explicit
   `ITypeSystem`; hosts/session/tests updated). References Introspection only;
   monolith and all consumers reference it. Internal guard:
   AST namespaces never reference `Poly.AbstractSyntax.Analysis`. Delete
   `Poly/Ast/` and `Poly/Analysis/`. (Edges 1, 2 gone.)
6. **Cut C# out of Interpretation/DomainModeling and create `Poly.Extensions.CSharp`.**
   Create `src/Poly.Extensions.CSharp` with C# language surface (17 files), C#-specific
   semantic passes/rules moved out of `Interpretation.Analysis`, and the C#
   emitter moved out of `DomainSession.Emit` (print path refactored onto
   DomainModeling session/artifacts). Remove all `Poly.Interpretation.CSharp`
   references from DomainModeling/Interpretation/Introspection/Analysis
   (21 stale usings, 4 real refs); neutralize `DomainTypeMapping.TryClrType`;
   make `AbiEmitter`/`LocalType` take `ITypeSystem` and move C# numeric
   promotion behind type-system rules; remove `DomainSession` C# default.
   Transitionally `Poly.Extensions.CSharp` references the remaining monolith `Poly` for
   lower layers; monolith does not reference CSharp. Tests updated. (Edges 4,
   5, 6 gone; codegen/C# module exists.)
7. **Extract `Poly.Interpretation`.** Move remaining Interpretation root/VM/
   Analysis-neutral/Mermaid files to `src/Poly.Interpretation`; references
   Grammar + Introspection + `Poly.AbstractSyntax` only; monolith
   (now DomainModeling only) references it; `Poly.Extensions.CSharp` references it/lower
   directly. Remove `Poly/Interpretation/` from monolith.
8. **Extract `Poly.DomainModeling`.** Move remaining DomainModeling files
   (Ontology, Language, Meaning, Analysis, Compile, Evolution, Queries, Runtime,
   Lowering, Libraries/Temporal/Storage/Http/Tests for now) to
   `src/Poly.DomainModeling`; references Grammar + Introspection +
   `Poly.AbstractSyntax` + Interpretation; `Poly.Extensions.CSharp`/modules/hosts/tests
   reference it. Dissolve `Poly/Poly.csproj` (empty monolith gone); update
   solution, benchmarks, demos, tests. Architecture guard now covers all
   extracted projects with no monolith.
9. **Move storage platform out of DomainModeling.** Create
   `src/Poly.Extensions.Storage`: move Storage facet/analyzer/model/pass/metadata,
   `StorageFacetLibrary`, `PersistenceEmitLibrary`, `UniqueConstraintCompiler`
   and generic SQL type maps; add public projection contract on
   `SessionBuilder` for facets/type maps; neutralize `TypeMappingRegistry`/
   `DomainTypeMapping` in DomainModeling (remove SQL/CLR slots and C# names);
   update Sqlite/SqlServer/MySql/Product/Compile/MCP/tests. Rename existing
   `src/Poly.Packs.Sqlite`, `src/Poly.Packs.SqlServer`, `src/Poly.Packs.MySql`
   projects/namespaces to `Poly.Extensions.Storage.Sqlite` / `Poly.Extensions.Storage.SqlServer` /
   `Poly.Extensions.Storage.MySql` and reference `Poly.Extensions.Storage`. DomainModeling remains
   platform-neutral.
10. **Move HTTP and tests libraries to modules; rename Product.** Rename
    `src/Poly.Packs.Product` to `src/Poly.Extensions.Product` (namespace `Poly.Extensions.Product`).
    Move `HttpLibrary`/`HttpSurfacePass` to `Poly.Extensions.Product` (or a new `Poly.Extensions.Http`);
    create `src/Poly.Extensions.TestGeneration` with `TestsLibrary`/`TestsArtifactContributor`/
    `TestArtifacts` printing through `Poly.Extensions.CSharp`. Update catalog/registration
    and tests. Remove `DomainModeling/Libraries/{Http,Tests}` and HTTP analysis
    metadata from core; move C# reserved-name rows to `Poly.Extensions.CSharp` through the
    projection/front-end contract.
11. **Complete the front-end/facet seam.** Extend facet bags to actions,
    stages, relationships, navigations/domain; publish the projection contract
    on `SessionBuilder` (`AddFacetReader`/`IAnnotationSyntax` generalization,
    expression-form/analyzer/type-map registration); add `IFrontEnd`/module
    registration consumed by hosts; remove fixed product catalog from core host
    paths (composition root loads modules). Tests prove module registration/facets
    without building a second front end. No PL/SQL code.
12. **Split hosts: `Poly.Cli` and `Poly.Mcp` boundary.** Rename `src/polyc` to
    `src/Poly.Cli` as a library-host (move `Main` to the composition root in
    slice 13, keep a thin temporary `polyc` entry until then); update
    `Poly.Mcp`/`Poly.Compile`/`Poly.DslCompiler` project references to direct
    module/module references; remove any remaining monolithic references.
13. **Add `Poly` executable composition root and finalize guard.** Create
    `src/Poly/Poly.csproj` (`OutputType=Exe`) owning `Main`, module/catalog
    composition, and build/check/lsp/mcp dispatch via `Poly.Cli`/`Poly.Mcp`;
    make `polyc` surface continue to work (command/alias/launcher as agreed;
    `poly` subcommand naming from charter if approved); remove transitional
    monolith exception from the architecture test and delete any temporary
    `polyc` executable duplicate. Update solution, tests, benchmarks, demos.
    End state: target layering enforced by `ProjectReference` graph and
    architecture test; public surfaces green.

Slice count: **13 slices**, Grammar first, `Poly` executable last. Slices 9–11
may be split further (one module move per PR) if a slice's diff is too large; the
order stays: core extraction → platform-neutral core → front-end seam → hosts →
composition root. No slice starts while an approved PR waits for review; one
full local suite per head, command/totals/sha recorded.

## Risks and mitigations

- **Tests are coupled to namespaces** (239 test files mention
  `Poly.Interpretation.CSharp`, 286 `Poly.Interpretation`, 389
  `Poly.DomainModeling`). Each slice updates usings/namespace references; no
  behavior assertions are removed. Full suite is the gate (10,801 tests).
- **`InternalsVisibleTo`**: today `Poly` grants internals to `Poly.Tests`,
  `Poly.Mcp`, `Poly.Extensions.Product`, `Poly.Compile`. Each new project carries the
  equivalent `InternalsVisibleTo` only where needed; prefer public seam over
  widening visibility.
- **Package output**: both old `Poly` and `Poly.Runtime` packages stop
  shipping; generated apps are self-contained (BCL + host packages only) and
  reference no Poly assembly. No new NuGet dependencies. Package IDs/tool
  command naming settled in host slice; zero consumers means breaking OK.
- **`DomainToCSharpExporter` name is misleading**: it builds generic Syntax
  ASTs used by both VM simulation and C# print. It moves into neutral
  `Poly.DomainModeling` (renamed if convenient), while actual C# printing comes
  from `Poly.Extensions.CSharp`.
- **Testing Overhaul #1180** may change test project layout; the plan keeps
  `Poly.Tests` untouched now and rebases Phase B on master after #1180 lands.
- **C# default removal** touches many call sites; slices 5/6 update
  AnalysisContext/AnalysisResult/session hosts and tests. Fail closed if no
  type system is supplied.

## Verification for every slice

- `dotnet build` (whole solution) → 0 warnings, 0 errors.
- `dotnet run --project Poly.Tests/Poly.Tests.csproj` → full suite green;
  report total/failed/skipped and sha.
- Public surface smoke: a `.poly` program through analysis → generated C# /
  VM result; MCP tools; `polyc` (`build`/`check` etc.). Tests cover these; any
  changed behavior is a failure.
- Architecture test: no reverse `ProjectReference` edges; each project
  references only lower layers.
- `git diff` confined to slice paths; no new package references (check
  `Directory.Packages.props` and csproj `PackageReference` diffs); no AGENTS.md
  edit; no new dependency.
