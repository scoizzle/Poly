# ADR: Split Poly into layered class-library modules

**Date:** 2026-12-17  
**Status:** Proposed — waiting for owner approval (revised after Opus 5.5 max-effort review)  
**Deciders:** Scot Murphy  
**Related:** [`AGENTS.md`](../../AGENTS.md) Platform refactor charter · [`docs/CORE.md`](../CORE.md) · [`2026-09-04-frozen-core-pipeline.md`](2026-09-04-frozen-core-pipeline.md) · [`2026-09-05-lowered-module-is-domain-meaning.md`](2026-09-05-lowered-module-is-domain-meaning.md) · 2026-12-14 backcast

## Context

Poly's layering lives in conventions, folders and grep tests. Almost all engine
code sits in one project (`Poly/Poly.csproj`, 605 C# files under `Poly/`), so
the compiler cannot stop a reverse layer edge. The 2026-12-14 backcast found a
16-module cycle, 22 two-way namespace edges and 29 layering violations, most
cheap to cut. The agreed direction is separate class-library projects with the
compiler enforcing the layering, and one `Poly` executable as the composition
root on top.

Owner ruling (Scot, 2026-12-17): Poly has zero consumers, so public APIs,
namespaces, type names and layout may break freely. The plan optimizes for the
target architecture, not minimal churn. Every slice must build with 0 warnings
and pass the full suite on its own; no new package dependencies; no new features
or front ends (leave the seam); do not edit AGENTS.md; commit as Scot. Owner
granted merge permission (2026-12-17): passing slice PRs may merge once the
build, full suite and required checks are green; Phase B itself still waits
for owner approval and #1180.

### Baseline (master @ `8323bf18`, 2026-12-17)

- Toolchain: `global.json` pins .NET SDK 10.0.100 (`rollForward: latestMinor`).
  This machine had only SDK 11.0.101; installed SDK 10.0.100 with
  `dotnet-install.sh` into `~/.dotnet`. No NuGet dependency added.
- `dotnet build` (whole solution): **succeeded, 0 warnings, 0 errors** (exit 0).
- Full suite `dotnet run --project Poly.Tests/Poly.Tests.csproj`:
  **10,801 total, 10,801 succeeded, 0 failed, 0 skipped** (exit 0, 3m 52s).
- Public surfaces today: `.poly` → analysis → generated C# / VM result, MCP
  tools (`Poly.Mcp`), `polyc` (`build`, `check`, `lsp`, `mcp`).

### Re-baseline once Testing Overhaul #1180 lands

Phase B starts after #1180 merges. At that head the repo moves to **net11.0 /
SDK 11.0.100**, adds a second test executable (`Poly.IntegrationTests`), adds
public-API baselines to `Poly` and `Poly.Runtime` (new projects need their own
`PublicAPI.Shipped.txt`/`PublicAPI.Unshipped.txt`), and adds
`Poly/BannedSymbols.Lowering.txt` banning the `Comment` node. Before slice 1:
re-record SDK/TFM, both test projects' totals and build command; in the
AbstractSyntax rename slice rewrite the ban file's `M:Poly.Ast...` entries and
move the ban file with Lowering, with a check that every ban entry resolves
(the analyzer silently ignores a ban naming a missing renamed type).

## Model framing (2026-12-17)

A domain model is already an AST with invariants: `DomainObject : Node`, so
domain/ontology nodes are `Node`s; analysis checks invariants before lowering
translates the domain AST into an executable Syntax AST (`Node` trees the VM
interprets and the C# emitter prints).

- `Poly.AbstractSyntax` owns `Node`, identity/metadata and the analysis
  framework (bags, diagnostics, node replacement); AST + analysis in one module
  is its invariant-checking substrate.
- `Poly.DomainModeling` is the domain AST/grammar + invariant analyzers +
  lowering (`Ontology`, `Language`, `Analysis`, `Lowering`, `Compile`), one
  platform-neutral module. It is not a runtime or a second interpreter.
- Invariants stay fail-closed in analysis; lowering only translates an analyzed
  domain AST into a plausibly valid executable one; emit/VM consume that lowered
  AST (no analysis in lowering, no second meaning, no emitter patches). A
  translation that cannot produce a valid executable AST refuses, not guesses.
- Front ends are generic: besides C# and PL/SQL, a future front end may ingest
  neural-network activations as an "analog AST" (crisp definite nodes and real
  edges); that front end/analyzer decides which discrete domain AST to emit.
  The AST/Analysis layers must not depend on a particular source language, and
  existing contradiction/gap detection must run unmodified on whatever domain
  AST a front end emits (see Future seams for today's DSL-syntax coupling).
- Front ends emit AST nodes/facets through the public seam; target emitters
  consume the lowered AST. Generated apps need only their own host support
  scaffold, never a Poly runtime library (runtime elimination is a separate
  owner-approved row; see below).

## Owner decisions (resolved 2026-12-17)

Scot answered every open decision in one sitting on 2026-12-17, before slice 1.
These override AGENTS.md's temporary charter where they differ:

| Item | Ruling | Lands in |
|---|---|---|
| Branching | Slices are PRs against `master` after #1180 (brief override of `stream/platform`) | every slice |
| Merging | A slice PR merges without a separate owner click once its head builds with 0 warnings, passes the full suite (both test projects after #1180), has required CI checks green, and its diff stays inside the slice paths; a red slice never merges | every slice |
| First move | The type-level architecture guard test is the first commit inside slice 1, before the Grammar move | 1 |
| Host shape | `Poly` **is** the CLI: `src/Poly` (assembly and project `Poly`, `OutputType` Exe, command `poly`) is the composition root (`poly mcp`, `poly build`, `poly check`, `poly lsp`, …) on the already-pinned `System.CommandLine`. `polyc` is removed with **no alias**. No `Poly.Cli` project and no umbrella package: slice 8 dissolves the `Poly` library, so the name is free and there is no `poly.dll`/`Poly.dll` collision. Shipping it as a NuGet tool (`PackAsTool`) is a later row, not part of the split. Overrides the charter's `Poly.Cli` + umbrella shape | 14, 15 |
| `uses` vocabulary | "Extension" means only a `Poly.Extensions.*` module project. The `uses` concept is renamed **library**: `ExtensionCatalog` → `LibraryCatalog`, `AddDomainExtensionChange` → `AddDomainLibraryChange`, CORE/DSL guide/MCP tool text say "library". The DSL `uses` keyword is unchanged | 2 |
| CLR type identity (#998 T12c, CORE.md:232) | A platform-neutral CLR type system in `Poly.Introspection` owns process-wide CLR and AST-collection definitions (`List<int>`); the C# type system layers its rules over it. CORE.md:232 is rewritten in the same slice | 4 (edge 3), 6 (T12c fallback) |
| Platform neutrality | DomainModeling may name CLR types through the neutral CLR type system; it hard-codes no C#, SQL or target semantics | 4, 6, 8 |
| Core library list | Core keeps no storage. The composition root (`poly` command, MCP host) registers StorageFacet, PersistenceEmit and Tests as the default library set, so a domain with no `uses` line behaves exactly as today (CORE.md:107) | 11 |
| Front-end contract | `IFrontEnd` is defined in the slice that moves the DSL out, with the `.poly` DSL as its first real consumer. Facets stay on entities/members through the existing `SessionBuilder.Annotations`; no new facet kinds (actions/stages/relationships) until a front end needs them | 9, 10 |
| Runtime | No Poly runtime library ships with customer code. The split keeps `Poly.Runtime` as a BCL-only leaf; slice 16 dissolves it right after the split, in this stream | 16 |
| Storage proof | Oracle is **not** in this stream; the existing SQLite/SQL Server/MySQL modules prove the storage seams. Oracle is its own later issue | — |
| Charter exit | Approved: the final slice edits AGENTS.md — deletes the platform refactor charter section, rewrites Placement/Build/Test for the `src/` modules | 15 |

Decided by the coordinator under the zero-consumers ruling (no owner input
needed): each of the ~190 `InternalsVisibleTo`-crossing symbols moves down when
only lower modules use it, otherwise becomes `public`; the lowering class is
renamed `DomainModuleLowering`.

## Target layering

Lowest first; **a project may reference only projects to its left**.

```text
leaf:         Poly.Runtime (BCL-only generated-code contract; stays until slice 16)
core:         Poly.Grammar
              → Poly.Introspection (type/member/type-system contracts + CLR provider)
              → Poly.AbstractSyntax (AST + analysis in one module;
                                      analysis namespace Poly.AbstractSyntax.Analysis)
              → Poly.Interpretation (Interpreter, VM/ABI, neutral semantic passes)
              → Poly.DomainModeling (platform-neutral domain language, ontology,
                                      analysis, lowering to generic Syntax, simulation)
extensions:   Poly.Extensions.Dsl (the .poly text front end: tokens/grammar/
              parser/resolver/printer -> domain AST) · Poly.Extensions.CSharp
              (C# front end + codegen) → Poly.Extensions.Storage / Poly.Extensions.Storage.Sqlite /
                Poly.Extensions.Storage.SqlServer / Poly.Extensions.Storage.MySql
              → Poly.Extensions.Product · Poly.Extensions.TestGeneration
verification: Poly.Verification (future seam only, NOT built: independent
              propose/check/promote orchestration; promotion writes through
              Poly.DomainModeling.Evolution)
hosts:        Poly.Compile · Poly.DslCompiler · Poly.Mcp
root:         Poly — the `poly` command (composition root; loads modules, owns Main)
```

Rules:

- `DomainModeling` depends on `Interpretation`, never the reverse.
- `Interpretation` and lower modules never reference `CSharp`, `DomainModeling`
  or any extension/host. C# is an extension module, not the default type system.
- `DomainModeling` is platform-neutral: no hard-coded C# names/type system/
  writer, SQL, HTTP or CLR storage slots in its public surface (platform-neutral
  narrowing per owner ruling above: CLR types only through the neutral CLR
  type system).
- Front ends are extension modules above `DomainModeling`; they add analyzers,
  type-system rules, projection readers and facets through the existing public
  seam, never by changing a core node meaning.
- No shared helper project (`Poly.Extensions` helper folder is retired, not a
  `Poly.Utilities`/`Poly.Core` library).
- **No Poly runtime library ships with customer code** is the end goal; the
  split itself keeps `Poly.Runtime` as a leaf (it is outside all cycles), and
  slice 16 is the owner-approved runtime-elimination row.

## Naming and structure changes

- `Poly.Ast` and `Poly.Analysis` become one module **`Poly.AbstractSyntax`**:
  AST namespaces `Poly.AbstractSyntax` / `.Nodes`; analysis namespace
  `Poly.AbstractSyntax.Analysis`. Analysis depends on AST, never reverse; the
  internal rule (AST namespaces never reference `.Analysis`) is checked by the
  architecture test. No separate analysis project.
- Modules formerly called Packs become **Extensions** under
  `Poly.Extensions.*`. Mapping of master's projects:
  `Poly.Packs.Storage` → `Poly.Extensions.Storage`;
  `Poly.Packs.Sqlite` → `Poly.Extensions.Storage.Sqlite`;
  `Poly.Packs.SqlServer` → `Poly.Extensions.Storage.SqlServer`;
  `Poly.Packs.MySql` → `Poly.Extensions.Storage.MySql`;
  `Poly.Packs.Product` → `Poly.Extensions.Product`;
  C# module → `Poly.Extensions.CSharp`; `.poly` text front end (master's
  `Poly/DomainModeling/Language/`) → `Poly.Extensions.Dsl`; new test artifacts →
  `Poly.Extensions.TestGeneration`; HTTP (if separate) →
  `Poly.Extensions.Http`; PL/SQL later → `Poly.Extensions.PlSql`; future analog
  AST front end → its own `Poly.Extensions.*` module (no name invented/built
  now). Reserved verification row: `Poly.Verification` (not built).
  Namespaces follow project names; no target project is named `Packs`.
- `Poly/Extensions` helpers are **retired**, not extracted (no
  `Poly.Utilities`/`Poly.Core`): `PropertyInfoExtensions`,
  `SpanBoundsUtilities`, `TypeExtensions` have zero references and are deleted;
  of `Guard` only `ThrowIfNullOrEmpty` is live (10 uses) and uses the BCL
  `ArgumentException.ThrowIfNullOrEmpty`; dictionary `GetOrAdd` has 2 call
  sites (Ast `VariableScope`, Analysis `NodeMetadataStore`) and becomes local
  `TryGetValue` code; `ZipAll` has one call in Introspection and is inlined into
  `TypeMemberQueryExtensions`.
- The `uses` concept is called a **library** (owner ruling): `ExtensionCatalog`
  → `LibraryCatalog`, `AddDomainExtensionChange` → `AddDomainLibraryChange`,
  docs and MCP tool text say "library". "Extension" then means only a
  `Poly.Extensions.*` module project. The DSL keyword `uses` is unchanged.
- **`Poly.Runtime`** stays a 17-file BCL-only leaf for the split. Its one
  wrong-way namespace (`ConstraintFailureException` in
  `Poly.DomainModeling.Runtime`) is renamed to `Poly.Runtime` in slice 3. The
  package is not shipped to customer code in the end state; dissolving it is
  slice 16 (see below), not a rushed step inside the split.

## Current project inventory (master @ `8323bf18`)

| Project | Kind | Files | Project references |
|---|---|---:|---|
| `Poly/Poly.csproj` | Library, monolithic core (`net10.0`) | 605 | `Poly.Runtime` |
| `Poly.Runtime/Poly.Runtime.csproj` | Library, BCL-only | 17 | none |
| `Poly.Mcp/Poly.Mcp.csproj` | Library (MCP server) | 19 | `Poly`, `Poly.Compile`, `Poly.Packs.Product` |
| `src/Poly.Compile` | Library (compiler facade) | 7 | `Poly` |
| `src/Poly.DslCompiler` | Library (legacy facade) | 1 | `Poly`, `Poly.Compile`, `Poly.Packs.Product` |
| `src/Poly.Packs.Product` | Library (DbContext/Minimal API generators) | 19 | `Poly`, `Poly.Packs.Sqlite`, `Poly.Packs.SqlServer` |
| `src/Poly.Packs.Sqlite` | Library | 3 | `Poly` |
| `src/Poly.Packs.SqlServer` | Library | 4 | `Poly` |
| `src/Poly.Packs.MySql` | Library | 3 | `Poly` |
| `src/polyc` | Exe (`polyc`, CLI+LSP+MCP dispatch) | 6 | `Poly`, `Poly.Compile`, `Poly.Packs.Product`, `Poly.Mcp` |
| `Poly.Tests` | Exe (TUnit, 762 files) | — | `Poly`, `Poly.Benchmarks`, `Poly.Mcp`, `Poly.Compile`, `polyc`, `Poly.DslCompiler`, 3 pack projects |
| `Poly.Benchmarks` | Exe | — | `Poly` |
| `Poly.Demo/*`, `demo/Poly.RestApi` | Demo apps | — | `Poly.DslCompiler` / `Poly` |

Namespaces today (C# file count): `Poly.Ast*` 96, `Poly.Analysis` 18,
`Poly.Introspection*` 47, `Poly.Interpretation*` 77 (incl. `CSharp` 17,
`Vm.Abi` 14), `Poly.DomainModeling*` 340, `Poly.Grammar` 20,
`Poly.Extensions` folder 5 files (6 with `ZipAllExtension` namespace `Poly`),
`Poly` root 1, plus `Poly.Mcp`, `Poly.Compile`, `Poly.DslCompiler`,
`Poly.Packs.*`, `Polyc`.

Existing internal seams: `Facet`/`Annotation` records on types, properties and
enum members; `SessionBuilder.Annotations`/`AnnotationRegistry` (the real
public projection registry, used by `StorageFacetLibrary`); `SessionBuilder`
analyzers/constraint compilers/artifact contributors/storage conventions/target
type system/contracts/libraries; `IAnnotationSyntax`; `ITypeSystem`.

## Dependency graph and wrong-way edges

Reference graph is star-shaped today: every pack, host, `polyc`, MCP, demo,
benchmarks and tests project references monolithic `Poly`. Inside `Poly` the
namespace/module graph has one large cycle and many two-way axes.

### Wrong-way edges (7 semantic edges, 35 files)

| # | From → To | Files (real type/namespace use) | How it is broken |
|---|---|---|---|
| 1 | `Analysis` → `Interpretation` | `Poly/Analysis/AnalysisTypeSystem.cs` (uses `AstTypeIdentity` in `Interpretation.Analysis.Semantics`) | Move `AstTypeIdentity` and the AST-backed type definitions it compares down into `Poly.AbstractSyntax` under namespace `Poly.AbstractSyntax.Analysis`. `AstTypeIdentity` needs `AstCollectionTypeDefinition`/`AstGenericParameterTypeDefinition`, whose `System` falls back to `CSharpTypeSystem.Shared` (`TypeDefinitionNodeAnalyzer.cs:994-996`, #998 T12c owner ruling 13); cut that fallback in the same slice in favour of the neutral CLR type system (owner ruling 2026-12-17; rewrite CORE.md:232, which records why `List<int>` stays C#'s across analyses today). The whole `TypeDefinitionNodeAnalyzer.cs` (1,118 lines) moves. `Interpretation` consumes them from `Poly.AbstractSyntax` (leftward). |
| 2 | `Analysis` → `CSharp` | `AnalysisContext.cs`, `AnalysisResult.cs` (both default to `CSharpTypeSystem.Shared`) | Delete the C# default. `AnalysisContext`/`AnalysisResult` require an explicit `ITypeSystem` supplied by session/host/module; fail closed when absent. `Poly.Extensions.CSharp` supplies `CSharpTypeSystem`. |
| 3 | `Introspection` → `CSharp` | `CommonLanguageRuntime/ClrTypeDefinition.cs` (`CSharpBuiltIns.IsNativeInteger`, `CSharpTypeSystem.Shared`) | CLR definitions report the `ITypeSystem` that owns them (passed by the type-system/registry), not a C# singleton; move native-integer exclusion into the CLR host rule (`ClrBuiltInRules`). This changes type identity for CLR definitions (CORE.md:232 says process-wide CLR definitions belong to one shared C# system), so add a neutral CLR type system in `Poly.Introspection` and update CORE (owner ruling 2026-12-17). |
| 4 | `Interpretation.Analysis` → `CSharp` | `ConstantFoldingPass.cs`, `Semantics/SyntaxTypeCompatibilityAnalyzer.cs`, `Semantics/DateOffsetRule.cs`, `Semantics/TypeDefinitionNodeAnalyzer.cs`, `Semantics/AwaitPattern.cs` | Do **not** move whole passes: `Interpreter`, `TypeAndMemberResolutionPass`, `ControlFlowAnalysisPass`, `IteratorLegalityAnalyzer`, `AbiEmitter` and `ModuleInstanceExecutor` call them. `TypeDefinitionNodeAnalyzer` and `AwaitPattern` have one C# line each (default type system) — cut it. For constant folding, date-offset and type compatibility, declare neutral rule interfaces in `Interpretation` replacing `ICSharpTypeRules`, then move only the C# rule implementations to `Poly.Extensions.CSharp`. |
| 5 | `Interpretation.Vm.Abi` → `CSharp` | `Vm/Abi/LocalType.cs` (`CSharpTypeSystem.Shared.Conversion`) | `AbiEmitter`/`LocalType` take the caller's `ITypeSystem` (host/module supplies it) instead of reading the C# singleton. Keep CLR/C# binary numeric promotion (`AbiEmitter.CSharpBinaryNumericType`) in the Syntax module under a neutral name, not pluggable: the one C# generator must keep VM arithmetic equal to compiled C#. |
| 6 | `DomainModeling` → `CSharp` | **23 files, not 4**: 21 `using Poly.Interpretation.CSharp;` lines are all live — 19 use C#14 extension members from `TypeReferenceExtensions.cs:14-47` (`TypeReference.To<T>()`, `To`, `Denotes`, `States`) in 13 `Lowering/` files plus `CatalogIndex`, `ConstraintCompiler`, `UniqueConstraintCompiler`, `TemporalLowering`, `DomainTypeDefinitionProvider`, `ModuleInstanceExecutor`; 2 use `CSharpWriter` (`DomainSession.Emit.cs`, `Libraries/Tests/TestsArtifactContributor.cs`); plus 2 fully-qualified uses (`DomainSession.cs`, `Meaning/DomainTypeMapping.cs`). `Denotes` calls `CSharpTypeSystem.Shared.IsAssignableWithoutConversion`. | Move `TypeReference.To`/`States` below `DomainModeling` into `Interpretation`; re-base `Denotes` on a neutral CLR assignability rule (update CORE.md:115); move the C# emission path (`Emit`, `EmitSingleUnit`, `CSharpNamespace`, `LowerAndPrint`) out of `DomainModeling` into `Poly.Extensions.CSharp`; move `TestsArtifactContributor`/`TestsLibrary` to `Poly.Extensions.TestGeneration`; remove `DomainSession`/`DomainTypeMapping` C# defaults; leave `DomainTypeMapping.TryClrType` neutral. Do **not** delete the 19 usings as "stale" — they break the build. |
| 7 | `Interpretation.Vm.Abi` → `DomainModeling` namespace | `Vm/Abi/AbiEmitter.Invoke.cs`, `Expressions.cs` reference `Poly.DomainModeling.Runtime.ConstraintFailureException`; type lives in `Poly.Runtime` but declares `namespace Poly.DomainModeling.Runtime` | Rename the namespace of `ConstraintFailureException` to `Poly.Runtime` (slice 3), update `AbiEmitter`, `CSharpWriter` emitted header/usings and tests. Namespace edge only; `Poly.Runtime` project stays a leaf. |

`Ast → Introspection` is 10 files (not one) and is leftward/allowed. Other map
edges that look wrong are allowed by order: `Analysis → Ast/Introspection` is
leftward; `Interpretation → Analysis/Ast/Introspection` and `DomainModeling →
Interpretation/Ast/Introspection/Analysis/Grammar/Runtime` are leftward;
`CSharp → Ast/Introspection/Grammar/Analysis/Interpretation` is leftward for
the extension module; host/pack downward edges stay.

### Platform leaks inside `DomainModeling` (not project edges yet)

1. **SQL/CLR slots in core type mapping**: `Meaning/TypeMappingRegistry.cs`
   (`ToSqlColumnType`, `ToClrTypeName`, overrides) and
   `Meaning/DomainTypeMapping.cs` (`ToClrTypeName`, `ToSqlColumnType`,
   `IsNonNullableClrValueType`, `TryClrType`, `TryDefaultMember`).
2. **Storage wired into core seams** (hidden reverse edges if moved naively):
   `ConstraintCompiler.cs:93-133` carries `StorageModel`/`StorageEntity` in the
   compiler context; `Meaning/IStorageConvention.cs:16-21`;
   `Compile/LibrarySelection.cs:57-87,125` replaces
   `PersistenceEmitLibrary.LibraryId`, calls `StorageFacetLibrary.EnsureRegistered`;
   `Compile/ExtensionCatalog.cs:52-56` Core wires StorageFacet, PersistenceEmit
   and Tests; `Compile/ConstraintCompilation.cs:94`;
   `Lowering/DomainToCSharpExporter.Create.cs:580` reads
   `PersistenceSurfaceMetadata`. Moving libraries out of `ExtensionCatalog.Core`
   also changes how unbound domains resolve ids (CORE.md:107).
3. **HTTP and platform libraries in core**: `Libraries/Http/HttpLibrary.cs`,
   `Analysis/HttpSurfaceMetadata.cs` (`HttpSurfacePass`),
   `Libraries/Platform/PosixLibrary.cs`.
4. **C#-specific names/rules in core**: `Analysis/ReservedNames.cs` (C# errors
   CS0542/CS0076, `System`/`Poly` namespaces, generated C# member names);
   `DomainToCSharpExporter` name/comments; `TestsArtifactContributor` prints C#
   through `CSharpWriter`; `Meaning/SqlAnnotationSyntax.cs`.
5. **Default target type systems**: `DomainSession.TargetTypeSystem`,
   `AnalysisContext`/`AnalysisResult`, `DomainTypeMapping.TryClrType` fall back
   to `CSharpTypeSystem.Shared`.

Destinations for unlisted code: `Libraries/Platform/PosixLibrary.cs` →
`Poly.Extensions.Product` (or a platform header extension); `SqlAnnotationSyntax`,
`IStorageConvention`, storage semantics → `Poly.Extensions.Storage` behind the
projection contract; `ContractFill/` and `Dispatch/` stay in `Poly.DomainModeling`.

## Target project list and what moves where

**Everything physically lives under `src/`.** There are no project directories
at the repo root in the target layout; root keeps only `Poly.slnx`, config,
docs, scripts and `src/`. Target paths: `src/Poly.Runtime` (moved from root
`Poly.Runtime/`), `src/Poly.Mcp` (from root `Poly.Mcp/`), `src/Poly.Compile`,
`src/Poly.DslCompiler`, `src/Poly` (from `src/polyc`; the `poly` command),
`src/Poly.Grammar`, `src/Poly.Introspection`,
`src/Poly.AbstractSyntax`, `src/Poly.Interpretation`, `src/Poly.DomainModeling`,
`src/Poly.Extensions.*`, `src/Poly.Tests` (from root `Poly.Tests/`),
`src/Poly.IntegrationTests` (after #1180 lands), `src/Poly.Benchmarks` (from
root), `src/Poly.Demo/*` (from root `Poly.Demo/`) and `src/Poly.RestApi` (from
`demo/Poly.RestApi`). Tests stay in those test projects so the Test Overhaul
branch is untouched; test namespaces/usings follow moves. `Poly.slnx`, CI,
scripts, `opencode.jsonc` and docs paths update with the moves.

**Clone-first, delete-last workflow.** In each slice, clone/copy the source
files into their new `src/...` project/path first (keeping the old copy out of
compilation with an explicit `Compile Remove`/project-reference switch while
wiring the new project), make the new project and its consumers build, then
finish the slice with **one big deletion commit** that removes every cloned
original from the old location/project. Do not spread deletions across commits
or leave half-moved files; the PR head has the old copies gone and the full
suite green. The same pattern applies to the physical `src/` relocation of
existing projects (slice 1) and to each later extraction slice.

### Leaf and core (low → high)

- **`Poly.Runtime`** (17 files, BCL-only, no Poly refs) — moves to
  `src/Poly.Runtime` in slice 1 and stays a leaf until slice 16; slice 3 renames
  its one namespace outlier. End state: no runtime library shipped; generated
  apps emit their own support (slice 16 detail).
- **`Poly.Grammar`** (`src/Poly.Grammar`) — move `Poly/Grammar/` (20 files).
  No Poly dependencies. It is the foundational, format-neutral IO grammar
  engine **and port definition for both reading/parsing and writing/emitting**:
  Grammar defines the ports that platforms and languages adapt to — the token
  contract `IToken<TTokenKind>` (kind only; content/position live on the
  adapter's token type), the read ports `ITokenReader`/`BufferedTokenReader`
  scan seam and `Matcher`, and the **first-class write ports**
  `ITokenWriter`, `Printer` (pattern-table-driven emission into an
  `ITokenWriter`, never assuming text), `Language.WriterFactory` and print
  bindings/traces. Reading and writing are two equal halves of the same
  grammar/pattern table. Platforms and languages (DSL, C#, PL/SQL,
  binary/IL/assembly, neural activations/analog AST, other text or non-text
  IO) provide the **adapters on both sides**: token types, scanners/readers
  and writers/serializers; they never require Grammar to know their format.
  `SourceText`, `SpanToken`, `StringTokenWriter` and `ListTokenReader` are
  built-in text reference adapters for now; they are not required by non-text
  adapters (future cleanup may move them to a text helper/front end), and
  Grammar must not grow format assumptions. The architecture guard forbids
  Grammar referencing any AST/domain/front-end/production type, including from
  its write/print ports and adapters.
- **`Poly.Introspection`** (`src/Poly.Introspection`) — move
  `Poly/Introspection/` (47 files contracts + `CommonLanguageRuntime/` CLR
  provider). No Poly dependencies; CLR provider stays inside for the split
  (extracting it as a host module is a later row). Neutral CLR type-system
  identity change in slice 4 (owner ruling 2026-12-17).
- **`Poly.AbstractSyntax`** (`src/Poly.AbstractSyntax`) — one module:
  AST: `Poly/Ast/` (96 files) renamed `Poly.AbstractSyntax` /
  `Poly.AbstractSyntax.Nodes`; Analysis: `Poly/Analysis/` (18 files) renamed
  `Poly.AbstractSyntax.Analysis`, plus AST-backed type definitions moved down
  from Interpretation (including `TypeDefinitionNodeAnalyzer`/`AstTypeIdentity`).
  References Introspection only. Internal rule: AST namespaces never reference
  `.Analysis` (architecture test).
- **`Poly.Interpretation`** (`src/Poly.Interpretation`) — move
  `Poly/Interpretation/` minus `CSharp/` and minus C# rules: root
  (`Interpreter*`, `NodeFacts`, `ExecutionResult`, `ReferenceEqualityComparer`),
  `Vm/**` incl. `Abi/**`, `Analysis/**` (ControlFlow, neutral ConstantFolding,
  `Analysis/Semantics/**` neutral passes), `Mermaid/**`; plus
  `TypeReference.To/States` moved down, neutral CLR assignability rule,
  neutral rule interfaces replacing `ICSharpTypeRules`, explicit `ITypeSystem`
  in ABI, neutral-named numeric promotion. References Grammar, Introspection,
  `Poly.AbstractSyntax`. No CSharp, no DomainModeling.
- **`Poly.DomainModeling`** (`src/Poly.DomainModeling`) — move
  `Poly/DomainModeling/` minus extension/codegen pieces and minus the `.poly`
  text front end: `Ontology/**`, neutral `Meaning/**`, `Analysis/**` (neutral
  passes; storage/HTTP/C# reserved rows removed in extension slices),
  `Compile/**` (session, catalog, artifacts, pipeline; no `Emit`/
  `CSharpNamespace`/C# default), `Evolution/**`, `Queries/**`, `Runtime/**`,
  `Lowering/**` (rename `DomainToCSharpExporter`/related files to neutral
  `DomainModuleLowering` in slice 8, keeping behavior), `ContractFill/**`,
  `Dispatch/**`. References Grammar, Introspection, `Poly.AbstractSyntax`,
  Interpretation. No CSharp, no DSL tokens/parser/printer, no extension, no
  host. **Neutrality debt to pay in slice 9:** `Analysis/EffectAnalyzer.Ranges.cs`,
  `ContractPayloadRelation.cs`, `ContractBoundaryCheck.cs`,
  `ExpressionTypeAnalyzer.cs` and `Ontology/Contract/ContractSurfaceFingerprint.cs`
  instantiate `Language.DomainDslPrinter`; diagnostics embed DSL `Line`/`Col`
  fields. Those become a neutral expression printer/structural key and optional
  source positions in `DomainModeling` so analysis runs unmodified on any
  front-end AST.

### Extensions (above DomainModeling)

- **`Poly.Extensions.Dsl`** (`src/Poly.Extensions.Dsl`) — the built-in `.poly`
  text front end: move `Poly/DomainModeling/Language/` (35 files: tokenizer,
  token kinds/readers/writers, `DslGrammar`, `DslExpressionParser`,
  `PolyDslParser`, `DomainResolver.*`, `DomainDslPrinter.*`, `DslOutline`,
  `PolyEdit`, `DslLimits`, etc.) here. It parses/prints DSL text and emits the
  domain AST (`Domain`/`Ontology`/effects/expressions); it is a front-end
  extension, not domain meaning. References DomainModeling, `Poly.AbstractSyntax`,
  Grammar, Interpretation. DomainModeling/Analysis never references it.
- **`Poly.Extensions.CSharp`** (`src/Poly.Extensions.CSharp`) — C# front
  end/type system surface (17 files from `Poly/Interpretation/CSharp/`:
  reader/writer/tokenizer/grammar/language/script/type system/builtins/type
  names/simple type/rules/type-reference extensions/generator/comment/tokens),
  C#-specific analysis rules/profiles moved out of Interpretation, and the one
  C# code generator (emission path from `DomainSession.Emit`). Implements the
  existing public front-end seam; references Grammar, Introspection,
  `Poly.AbstractSyntax`, Interpretation, DomainModeling. Never referenced by
  lower projects.
- **`Poly.Extensions.Storage`** (`src/Poly.Extensions.Storage`) — generic
  storage facet/analyzer/`StoragePass`/`StorageModel`/`StorageMapping*`/
  `PersistenceSurfaceMetadata`, `StorageFacetLibrary`, `PersistenceEmitLibrary`,
  `UniqueConstraintCompiler`, `SqlAnnotationSyntax`, `IStorageConvention`,
  generic SQL type maps. References DomainModeling; storage seams in
  DomainModeling become storage-agnostic first (slice 11).
- **`Poly.Extensions.Storage.Sqlite`**, **`.SqlServer`**, **`.MySql`** —
  renamed from `src/Poly.Packs.Sqlite` etc (namespaces follow); reference
  DomainModeling + `Poly.Extensions.Storage`; keep defaults.
- **`Poly.Extensions.Product`** — renamed from `src/Poly.Packs.Product`
  (namespace follows); DbContext/HttpFile/MinimalApi generators remain;
  references DomainModeling, CSharp, Storage, Storage.Sqlite, Storage.SqlServer;
  absorbs `HttpLibrary`/`HttpSurfacePass` and `PosixLibrary` (or sibling
  `Poly.Extensions.Http`).
- **`Poly.Extensions.TestGeneration`** (`src/Poly.Extensions.TestGeneration`) —
  moves `DomainModeling/Libraries/Tests/` (`TestsLibrary`,
  `TestsArtifactContributor`, `TestArtifacts`); references DomainModeling +
  CSharp.

### Hosts and composition root

- **`Poly.Compile`** (`src/Poly.Compile`) — compiler facade; references
  DomainModeling + CSharp + lower modules only as needed; no monolith.
- **`Poly.DslCompiler`** — legacy facade over `Poly.Compile` +
  `Poly.Extensions.Product`; application adapter above extensions, no reverse
  edge.
- **`Poly.Mcp`** — MCP server host library; references Compile, Product,
  DomainModeling/CSharp as needed; no fixed product catalog in the library
  (composition root loads modules).
- **`Poly`** (`src/Poly`, renamed from `src/polyc` once slice 8 has dissolved
  the `Poly` library) — the CLI and composition root (owner ruling
  2026-12-17): owns `Main`, module/library registration and dispatch; command
  `poly`, so every host is `poly <subcommand>`
  (`poly build`, `poly check`, `poly lsp`, `poly mcp`, …) with `--help` on
  every level, parsed by `System.CommandLine` (already pinned in
  `Directory.Packages.props`; no new package version). `polyc` keeps working
  until slice 15 and is then removed with no alias. No module references
  `Poly`; no library has `Main`. No umbrella package. Packaging `Poly` as a
  NuGet tool is a later row.

Supporting projects all move under `src/`: `src/Poly.Tests`,
`src/Poly.IntegrationTests` (after #1180), `src/Poly.Benchmarks`,
`src/Poly.Demo/*`, `src/Poly.RestApi`; update references/usings and solution
paths. Scripts/config that name moved paths/namespaces update in the same
slice: `opencode.jsonc:7`, `scripts/restart-poly-mcp.sh:14`,
`scripts/run-probe.sh:51,70,99`, `scripts/mcp-surface-eval.py:21`, plus
CORE.md, `src/Poly.Mcp/Docs/poly-dsl-guide.md` (lines 225,229,1289,1958),
LESSONS.md.

## Future seams (2026-12-17 direction notes — leave seams, do not build features now)

1. **Generic front ends, format-neutral Grammar read/write ports, and
   source-neutral AST/Analysis.** `Poly.Grammar` is the solid clean foundation
   for any and all text and non-text IO formats, **for writing (emitting,
   printing, serializing) as much as for reading/parsing**, by **defining the
   ports** that platforms and languages adapt to. Reading is
   parameterized over `IToken<TTokenKind>` (kind only) and the read ports
   `ITokenReader`/`BufferedTokenReader` scan seam + `Matcher`; the write half is
   equally first-class — pattern tables drive `Printer` into the `ITokenWriter`
   port (never assuming text), `Language.WriterFactory` supplies the write
   adapter, and print bindings/traces are part of the Grammar contract. Each
   platform/language supplies adapters on **both** sides — token shape,
   scanner/reader **and** writer/serializer — whether text, binary,
   IL/assembly/machine instructions, neural-network activations or an analog
   AST. Text adapters (`SourceText`/`SpanToken`/`StringTokenWriter`/
   `ListTokenReader`) are reference adapters, not engine assumptions; adapters
   belong with their front end/platform, not in Grammar's port definitions,
   and the write side is not an afterthought bolted onto a reader. The
   AST/Analysis layer (`Poly.AbstractSyntax` +
   the domain AST/invariant analyzers in `Poly.DomainModeling`) must not depend
   on C#, PL/SQL or `.poly` text syntax. A future front end may ingest
   neural-network activations as an "analog AST" (crisp definite nodes, real
   edges); that front end/analyzer decides which discrete domain AST to emit,
   and existing contradiction/gap detection runs unmodified on it. Today's
   DSL-syntax coupling to remove in slice 9:
   - `DomainModeling/Analysis/EffectAnalyzer.Ranges.cs:15`,
     `ContractPayloadRelation.cs:125`, `ContractBoundaryCheck.cs:762`,
     `ExpressionTypeAnalyzer.cs:599-600` and
     `Ontology/Contract/ContractSurfaceFingerprint.cs:19` use
     `Language.DomainDslPrinter` for diagnostics/keys/fingerprints — replace
     with a neutral structural expression key/printer owned by
     `DomainModeling`;
   - diagnostics embed `Line`/`Col` (e.g. `ExpressionTypeAnalyzer.Arms.Calls.cs:78`,
     `DomainExpression.cs:144`, `ExpressionTypeRules.cs:156`,
     `ContractCallResolver.cs:35`, `FunctionAnalysis.cs:110`); make source
     positions optional/source-neutral, supplied by the front end;
   - `PolyDslParser`/`DomainResolver`/`DslCursor`/printer live in the DSL
     front end (`Poly.Extensions.Dsl`), and `DomainSession`/`PolyCompiler`
     accept a front-end-produced analyzed domain AST rather than hard-calling
     the DSL parser; `Meaning/AnnotationRegistry`/`SessionBuilder.Annotations`
     is the registration seam for any front end (DSL, future PL/SQL, future
     analog AST), including the owner-ruled per-member "not understood" ledger.
   The target layering already allows this because `Poly.Extensions.Dsl` and
   future front ends sit above `Poly.DomainModeling`; slice 9 removes the
   remaining syntax references from core analysis.
2. **Verify-promote loop.** A model proposes a deterministic rule; Poly checks
   it independently; only verified knowledge is promoted into the domain model.
   Layer ownership (reserved, NOT built in this plan):
   - **Verification** belongs to a future `Poly.Verification` module above
     `Poly.DomainModeling`/`Poly.Interpretation` (and below hosts): it accepts
     a proposed rule as data, compiles/checks it independently through the
     domain AST + analysis + executable AST/VM path, and returns a typed
     verified/unverified result with evidence; it never mutates the model and
     is independent of the model that proposed the rule.
   - **Promotion** belongs to `Poly.DomainModeling.Evolution`: the only door
     that turns verified knowledge into `DomainChange`s and applies them to an
     immutable domain model (the frozen immutable-domain boundary). Promotion
     emits/report the evidence trail; it is not an analyzer side effect.
   - Hosts (MCP/CLI) only orchestrate propose → verify → promote; no
     verification rule lives in MCP or the DSL front end. No `Poly.Verification`
     project is created now; the architecture guard reserves the row/layer and
     slice 10 leaves the public seam/placement documented.
3. **Thin MCP host.** Many small domain models talk through Poly's DSL/IR/MCP
   layers. `Poly.Mcp` stays a thin host library over `Poly.Compile`,
   `Poly.DomainModeling` (analysis/queries), `Poly.Interpretation` and future
   `Poly.Verification`: no domain rules, no second evaluator, no fixed catalog
   in the library, and no MCP-only semantics. State/session stores stay harness
   plumbing above the libraries.
4. **Near-term PoC ordering.** After the core split, the first end-to-end proof
   of concept is: model in → contradiction found → promotion verified. The
   slice order below puts every prerequisite early — slices 1–10 deliver
   `Poly.Grammar`, `Poly.AbstractSyntax` (generic AST + analysis), generic
   front-end seam, `Poly.Interpretation`, neutral `Poly.DomainModeling`
   analysis/lowering, `Poly.Extensions.Dsl` (model in), and the reserved
   verify-promote seam (promotion via `DomainModeling.Evolution`), so the PoC
   can be built without waiting for storage/HTTP/host cleanup (slices 11–15).
   No PoC feature code is part of Phase A/B slices; the placement must not
   force a second AST, second evaluator or DSL-only analysis path.

## Front-end seam (leave it; do not build PL/SQL or analog front ends)

Build on what exists, not a parallel path. A front end (the `.poly` DSL, C#,
future PL/SQL, future analog-activation AST) is a module above
`Poly.DomainModeling` that emits a discrete domain AST plus facets/positions;
it does not add source-specific nodes or rules to `Poly.AbstractSyntax` or the
neutral analyzers.

1. **Existing projection registry:** `SessionBuilder.Annotations` /
   `AnnotationRegistry` (with grammar contributors) is the public projection
   contract used by `StorageFacetLibrary`. Extend it for extension modules
   instead of adding `AddFacetReader`.
2. **Facet bags:** `Facet`/`Annotation` on `DomainType`, `Property`, enum
   members; add to actions/stages/relationships/navigations/domain only when a
   first consumer is named or owner rules they are needed. Facets stay metadata
   and never change core node meaning/VM execution. This changes DSL grammar only
   with that consumer and guide/test updates.
3. **Extension/front-end registration:** extension modules register analyzers,
   expression forms, type-system rules, artifact contributors and facet/type
   maps through `SessionBuilder`; core names neither C#, SQL nor CLR.
   `Poly.Extensions.Dsl` is the built-in text front end for `.poly`;
   `Poly.Extensions.CSharp` owns the C# language surface (C# parses Syntax for
   the console today, not `.poly` domains) + codegen; a future
   `Poly.Extensions.PlSql` or analog-AST front end plugs in the same way.
   Existing contradiction/gap detection runs on the emitted discrete domain AST
   unmodified (slice 9 removes DSL printer/position coupling). Honor the
   owner-ruled per-member "not understood" ledger (LESSONS.md:15); no PL/SQL or
   analog front end is built now.
4. **Hosts load modules:** `poly`/MCP get their library catalog from the
   composition root/module selection, not a hard-coded `ProductCatalog` in core.
5. **Tests for the seam:** module registration through the public contract,
   facet round-trip/preservation, neutral-domain tests with no C#/SQL vocabulary,
   and public surfaces (DSL → analysis → generated C#/VM result, MCP, `poly`).

## Ordered PR slices

Each slice is one PR against `master` starting after #1180, builds with 0
warnings, passes both test projects once #1180 splits them, updates CORE.md
(same change for a mechanism/path change), executes `pr1-uncommitted-review-gate`
and records command/totals/sha. Tests may move/adapt to namespaces but never be
weakened/deleted to get green. No new package dependencies. One full suite per
machine at a time. Owner decisions above were closed 2026-12-17. A slice PR
merges without a separate owner click once its head builds with 0 warnings,
passes the full suite (both test projects after #1180), has required CI checks
green, and its diff is confined to the slice paths; a red slice never merges.

1. **Architecture guard test (first commit in the PR) + physically relocate all
   projects under `src/` + extract `Poly.Grammar`.** Add a type-level
   architecture test: scans real namespace/type references and project refs,
   has an allow-list of today's 35 wrong-way files each tagged with the slice
   that removes it (not just ProjectReference, which cannot see monolith
   internals), and forbids `InternalsVisibleTo` grants to higher modules except
   tests. Relocate existing projects into `src/` clone-first: `Poly.Runtime` →
   `src/Poly.Runtime`, `Poly.Mcp` → `src/Poly.Mcp`, `Poly.Tests` →
   `src/Poly.Tests`, `Poly.Benchmarks` → `src/Poly.Benchmarks`, `Poly.Demo/*` →
   `src/Poly.Demo/*`, `demo/Poly.RestApi` → `src/Poly.RestApi`, updating
   `Poly.slnx`, CI, scripts and `opencode.jsonc`, then one deletion commit
   removes the old root project directories; no project remains outside
   `src/`. Then create `src/Poly.Grammar`, clone/move 20 Grammar files unchanged
   (keeping Grammar as the port-definition layer for **both** reading and
   writing: `IToken<TTokenKind>`, `ITokenReader`/`BufferedTokenReader` +
   `Matcher` and the first-class write ports `ITokenWriter`/`Printer`/
   `Language.WriterFactory`, with platform and language adapters supplied by
   front ends on both sides; no Poly dependencies and no front-end/AST/format
   assumptions). The architecture guard test covers Grammar's write/print ports
   and adapters too (they may reference only Grammar/BCL); keep existing
   round-trip/print/protocol tests green. Reference from monolith/tests/
   benchmarks; end with one deletion commit for the old `Poly/Grammar/` copy;
   update CORE paths. Expected: build + full suite green.
2. **Retire `Poly/Extensions` (no new helper project).** Delete the three
   unused helper files; replace `Guard.ThrowIfNullOrEmpty` (10 uses) with BCL
   `ArgumentException.ThrowIfNullOrEmpty` (keep `ThrowIfNullOrWhiteSpace` only
   if a use is found — none today); replace the 2 dictionary `GetOrAdd` call
   sites with `TryGetValue`; inline `ZipAll` into Introspection's
   `TypeMemberQueryExtensions`. Remove folder and `global using
   Poly.Extensions;`. Rename the `uses` concept to **library**
   (`ExtensionCatalog` → `LibraryCatalog`, `AddDomainExtensionChange` →
   `AddDomainLibraryChange`, CORE/DSL guide/MCP tool text), keeping the DSL
   `uses` keyword. `Poly.Extensions.*` then means only extension modules.
3. **Rename `ConstraintFailureException` namespace to `Poly.Runtime`.**
   Update `AbiEmitter`, `CSharpWriter` emitted header/usings, tests. `Poly.Runtime`
   remains a BCL-only leaf with no Poly refs. (Edge 7 gone.)
4. **Create `Poly.Extensions.CSharp` and cut all C# edges inside the monolith.**
   This is the largest slice; split into sub-PRs reviewed together if needed:
   `4a` move `TypeReference.To`/`States` below DomainModeling into
   Interpretation, re-base `Denotes` on a neutral CLR assignability rule, update
   CORE.md:115; `4b` neutral rule interfaces in Interpretation replacing
   `ICSharpTypeRules`, move C# rules into a C# folder; cut the default type
   system lines in `TypeDefinitionNodeAnalyzer`/`AwaitPattern`, remove C#
   defaults from AnalysisContext/AnalysisResult/DomainSession/DomainTypeMapping/
   DomainTypeSystem, give AbiEmitter/LocalType explicit `ITypeSystem`, keep
   neutral-named Syntax numeric promotion; `4c` create `Poly.Extensions.CSharp`
   referencing the monolith for lower layers (monolith no longer references
   CSharp), move 17 C# surface files + C# rules + C# emitter (`Emit` path), move
   Tests artifacts to new `Poly.Extensions.TestGeneration`; remove all 21 live
   usings by updating code (not deleting); neutral CLR type system in
   Introspection for edge 3 (owner ruling 2026-12-17; rewrite CORE.md:232).
   Tests updated. (Edges 2–6 gone;
   `Poly.Runtime` untouched.)
5. **Extract `Poly.Introspection`.** Move 47 files to `src/Poly.Introspection`;
   neutral CLR type system / owning `ITypeSystem` from slice 4; no Poly deps;
   update references/tests/CORE. (Edge 3 complete.)
6. **Extract `Poly.AbstractSyntax` (AST + analysis) and cut analysis upward
   edges.** Move 96 AST files renamed `Poly.AbstractSyntax*` and 18 analysis
   files under `Poly.AbstractSyntax.Analysis`; move AST-backed type definitions
   including the whole `TypeDefinitionNodeAnalyzer.cs` + `AstTypeIdentity`
   down; cut the `CSharpTypeSystem.Shared` fallback in favour of the neutral
   CLR type system (#998 T12c, owner ruling 2026-12-17); no C# default (done slice 4). References Introspection only;
   AST namespaces never reference `.Analysis` (guard). Rewrite ban file entries
   for `Poly.Ast`→`Poly.AbstractSyntax` and move ban file with Lowering later.
   Delete `Poly/Ast/`, `Poly/Analysis/`. (Edges 1, 2 gone.)
7. **Extract `Poly.Interpretation`.** Move remaining Interpretation root/VM/
   `Analysis/**` (incl. `Semantics/**` neutral passes)/Mermaid files plus moved
   `TypeReference` helpers/rules to `src/Poly.Interpretation`; references
   Grammar + Introspection + `Poly.AbstractSyntax` only; monolith (now
   DomainModeling only) references it; `Poly.Extensions.CSharp` references it
   and lower directly. Delete `Poly/Interpretation/`.
8. **Extract `Poly.DomainModeling` and dissolve the monolith.** Move remaining
   DomainModeling files (incl. `ContractFill/`, `Dispatch/`, `Libraries/*` and
   `Language/*` for now) to `src/Poly.DomainModeling`; references Grammar + Introspection +
   `Poly.AbstractSyntax` + Interpretation; rename `DomainToCSharpExporter`/
   `.cs` partials to neutral `DomainModuleLowering`; move `BannedSymbols.Lowering.txt`
   to the project and verify every ban resolves; update solution, benchmarks,
   demos, tests, CORE.md, scripts/config/opencode paths. Delete empty
   `Poly/Poly.csproj`; remove the monolith exception from the architecture
   guard (same slice). `Poly.Extensions.CSharp`/hosts reference it.
9. **Extract `Poly.Extensions.Dsl` and neutralize analysis syntax coupling
   (PoC: model in / contradiction found).** Create `src/Poly.Extensions.Dsl`;
   move `Poly/DomainModeling/Language/` (35 files: tokens/grammar/expression
   parser/`PolyDslParser`/`DomainResolver`/`DomainDslPrinter`/outline/edit)
   there; it emits the domain AST. Remove every `Language` reference from
   `DomainModeling/Analysis` and `DomainModeling/Ontology`: replace
   `DomainDslPrinter` diagnostic/key/fingerprint use in
   `EffectAnalyzer.Ranges.cs`, `ContractPayloadRelation.cs`,
   `ContractBoundaryCheck.cs`, `ExpressionTypeAnalyzer.cs`,
   `Ontology/Contract/ContractSurfaceFingerprint.cs` with a neutral structural
   expression key/printer owned by `DomainModeling`; make DSL `Line`/`Col`
   source positions optional/source-neutral (front ends supply them).
   `DomainSession`/`PolyCompiler` accept a front-end-produced analyzed domain
   AST instead of hard-calling the DSL parser through a new `IFrontEnd`
   contract whose first consumer is the DSL (owner ruling 2026-12-17);
   `SessionBuilder.Annotations`/`AnnotationRegistry` stays the generic
   facet registration seam. Update
   CORE/guide/tests. Architecture guard adds `DomainModeling` ↛ DSL. After
   this slice the PoC prerequisites exist: model in, generic AST analysis and
   contradiction detection run unmodified on any emitted domain AST.
10. **Complete the front-end/facet seam and reserve verify-promote placement
    (PoC: promotion verified seam).** Extend existing
    `SessionBuilder.Annotations`/`AnnotationRegistry` (facets on entities/
    members only; no action/stage/relationship facets until a front end needs
    them); add not-understood
    ledger contract for future front ends; document/guard the reserved
    `Poly.Verification` row (verification independently checks proposed rules;
    promotion writes only through `DomainModeling.Evolution`; no project/code
    built now); move fixed catalog composition out of host libraries to
    composition root; tests prove registration/facets/neutral domain and that
    a generic front-end-emitted domain AST reaches contradiction analysis
    unmodified; no PL/SQL or analog front end code. This completes the
    position for the model-in → contradiction-found → promotion-verified PoC;
    slices 11–15 are cleanup/host work that no longer gates the PoC.
11. **Make DomainModeling storage-agnostic (seams before moving storage).**
    Fix the hidden reverse edges Opus found: remove `StorageModel`/`StorageEntity`
    from `IConstraintCompiler` context or expose via neutral extension seam;
    neutralize `IStorageConvention`; move vendor replacement out of
    `LibrarySelection`; move `ExtensionCatalog.Core`'s library list (StorageFacet,
    PersistenceEmit, Tests) to composition-root/module registration; remove
    `PersistenceSurfaceMetadata` read from lowering behind interface/seam; update
    `ConstraintCompilation.cs:94`. Core keeps no storage; the composition root
    registers StorageFacet, PersistenceEmit and Tests as the default set so an
    unbound domain behaves as today (owner ruling 2026-12-17, CORE.md:107).
    Tests prove neutral DomainModeling has no storage types and an unbound
    domain still gets the same artifacts. Oracle is not in this stream.
12. **Move storage out to `Poly.Extensions.Storage`.** Create
    `src/Poly.Extensions.Storage`; move storage facet/analyzer/model/pass/
    metadata, libraries, `UniqueConstraintCompiler`, `SqlAnnotationSyntax`,
    `IStorageConvention`, generic SQL maps; register through existing
    `SessionBuilder.Annotations`/`AnnotationRegistry` + projection contract;
    neutralize `TypeMappingRegistry`/`DomainTypeMapping`; rename existing
    `src/Poly.Packs.Sqlite`/`SqlServer`/`MySql` to
    `Poly.Extensions.Storage.*` (namespaces follow); update Product/Compile/MCP/
    tests/CORE/guide.
13. **Move HTTP, Posix and test-generation out; rename Product.** Rename
    `src/Poly.Packs.Product` → `src/Poly.Extensions.Product`; move
    `HttpLibrary`/`HttpSurfacePass`/`PosixLibrary` there (or `Poly.Extensions.Http`);
    create `src/Poly.Extensions.TestGeneration` with tests library/contributor/
    artifacts printing through CSharp (if not already in slice 4); move C#
    reserved-name rows to CSharp; update catalog/registration/tests/CORE/guide.
14. **Split hosts: `Poly` and `Poly.Mcp` boundary.** Rename `src/polyc` to
    `src/Poly` (assembly `Poly`; the library of that name is gone since
    slice 8); update Poly.Mcp/Compile/DslCompiler references to direct
    module/extension references; remove monolithic references; keep `Poly.Mcp`
    a thin host over libraries (no domain rules/second evaluator/catalog).
15. **Add the `poly` command and finalize guard.** `src/Poly` becomes the
    composition root with command `poly` on `System.CommandLine`
    (`poly build/check/lsp/mcp`, `--help` at every level); `polyc` removed with
    no alias; no umbrella package; a test enumerates the root
    command's subcommands against the host list. Update solution/tests/
    benchmarks/demos/CORE/guide/scripts/opencode config; remove transitional
    allow-list entries and guard exceptions; delete the AGENTS.md platform
    refactor charter section and rewrite its Placement/Build/Test lines for the
    `src/` modules (owner approved 2026-12-17).
16. **Dissolve `Poly.Runtime` (owner approved 2026-12-17; runs right after
    slice 15 in this stream).** Not part of the 15 split slices; required to reach the owner's "no runtime library
    shipped" end state but needs its own design:
    - single source for the support scaffold (no twin executable copies of
      `ActionScope`/`KeyCodec`/`InMemoryStoragePort`); simulation and shipped
      binary must agree, with the LESSONS.md:13 decision-table test landing first;
    - choose an app/server namespace without colliding with user types
      (`Principal`, `ActionScope`, `DomainFailure`, `KeyCodec`, etc.) or prove
      reserved-name coverage; no print-time emitter patch;
    - replace CLR-type-identity lowering (`TypeReference.To<ActionScope>()`
      in 10 files) and `NamedTypeReference("Poly.Runtime.IActionScoped")` with
      the single-source scaffold model; update `Poly.Extensions.Product` (7
      files, whitelist strings), `demo/Poly.RestApi` (7), `CSharpHostDependencies`,
      `CSharpWriter`, `scripts/run-probe.sh`, DSL guide, CORE;
    - replace/remove the 5 `PolyRuntimePackageTests` that pin the assembly as a
      stated test change; delete `Poly.Runtime.csproj`/PackageId;
    - fresh-context review by another model family because it touches the auth
      contract (`Principal`, `PolicyRequest`, `IPolicyEvaluator`) and generated
      public contracts; add simulation-vs-binary agreement tests.

Slice count: **15 split slices + 1 post-split runtime row**, Grammar first.
Slices 11–13 may split into smaller PRs if diff too large; order is core
extraction → neutral AST/analysis + DSL front end → front-end/verify-promote
seam → neutral storage seams → extensions → hosts → composition root. The PoC
prerequisites land in slices 1–10; storage/host cleanup (11–15) does not gate
the PoC. A green slice merges (owner merge permission, 2026-12-17); the next
slice starts from updated master.

## Risks and mitigations

- **Edge 6 is 23 files**, not stale usings: `TypeReferenceExtensions` C#14
  extension members (`To`, `States`, `Denotes`) are live; fix in slice 4a/6
  before deleting any using.
- **InternalsVisibleTo crosses ~190 internal symbols** (Interpretation →
  Introspection 86/25 files; C# → Introspection 27; Interpretation →
  AbstractSyntax 19/18 files; Storage → DomainModeling 13; DomainModeling →
  Interpretation 9; C# → Interpretation 9; `GrammarError` used from 11
  DomainModeling files). Decide per symbol public vs move; add guard test
  forbidding IVT to higher modules except tests. Today's grants: Poly →
  Poly.Tests, Poly.Mcp, Poly.Packs.Product, Poly.Compile, Poly.Benchmarks
  (`Poly/GlobalUsings.cs:22`); tests/benchmarks/mcp/compile keep needed ones.
- **Tests coupled to namespaces** (238 files mention
  `Poly.Interpretation.CSharp`, 285 `Poly.Interpretation`, 383
  `Poly.DomainModeling`). Each slice updates usings/namespaces; no assertions
  removed. Both test projects are the gate after #1180.
- **Package output / runtime**: old `Poly` and `Poly.Runtime` packages are not
  shipped to customer code in the end state; during the split `Poly.Runtime`
  stays a leaf; `Poly.Extensions.*` are compiler-side tooling, not part of
  generated binary. No new NuGet dependencies (existing pinned packages only).
- **`DomainToCSharpExporter` rename** happens in slice 8 (neutral
  `DomainModuleLowering`); actual C# printing lives in `Poly.Extensions.CSharp`.
- **Naming**: resolved — the `uses` concept is renamed "library" in slice 2,
  so `Poly.Extensions.*` is unambiguous.
- **Oracle** is not in this stream (owner ruling); the AGENTS.md edit happens
  only in slice 15, as approved.
