# Entropy reduction: progress

Trial run, 2026-11-30, base `754d8bedc` (master). Owner: Scot. One batch only.

## Step 0: should we?

### Architecture map (verified against the tree)

| Project | Files / LOC | Role |
|---|---|---|
| `Poly/Ast`, `Poly/Analysis` (now `src/Poly.AbstractSyntax/`) | 112 / 3.4k | Immutable `Node` records (symbolic IR) and analysis framework: bags, `AnalysisResult`, node replacement |
| `Poly/Interpretation` | 77 / 25.7k | Semantic passes (`Analysis/`), VM + `AbiEmitter` (`Vm/`), C# reader/writer (`CSharp/`) |
| `Poly.Introspection` | 47 / 2.4k | CLR/type-system abstraction |
| `Poly/Grammar` | 20 / 2.6k | Grammar engine shared by DSL and C# |
| `Poly/DomainModeling` | 338 / 52.7k | The domain library: `Language` (DSL parse/print/resolve), `Ontology` (model), `Meaning` (type/operator tables), `Analysis` (21.7k, 89 files), `Lowering` (domain → Syntax module + C# exporter), `Compile` (session), `Runtime` (module executor), `Queries`/exporters, `Libraries/*` (`uses` doors), `Evolution` |
| `Poly.Runtime` | 17 / 1.1k | Runtime contract package (`DomainResult`, ports) |
| `Poly.Mcp` | 19 / 5.6k | MCP host; 7 registered outcome tools in `Surface/` |
| `src/*` | | `Poly.Compilation`, `Poly.DslCompiler`, `src/Poly` (now the `poly` command), `Poly.Packs.{Product,Sqlite,SqlServer,MySql}` |
| `Poly.Tests` | 760 / 194k | TUnit suite (2.2x the production code) |

### Dependency graph summary (from `.csproj` ProjectReference)

`Poly.Runtime` ← `Poly` ← `{Poly.Mcp, src/Poly.Compilation ← src/Poly.Packs.* , src/Poly.DslCompiler, src/polyc (now `src/Poly`, the `poly` command), Poly.Benchmarks, demo}` ← `Poly.Tests` (references all). Project level: acyclic, one direction. Inside `Poly`: `Ast` → `Analysis` → `Interpretation` → `DomainModeling`. `ArchitectureBoundaryTests` bans reflection and CLR-type facts in `AbstractSyntax`, `Introspection` and `Interpretation/Analysis`; it does not enforce namespace direction (28 `Language`/`Lowering` files already import `Analysis`). Cycles are not the problem here. The problem is lockstep facts restated across namespaces inside `DomainModeling` (`Analysis` ↔ `Language` ↔ `Lowering` ↔ `Runtime`).

### Duplicate / parallel-implementation list

Source: the 2026-11-16 duplication audit (umbrella #964, children #947-#963). Each fact was re-checked against `754d8bedc` and not trusted from the issue text.

| # | Candidate | Verified size now | Status |
|---|---|---|---|
| 1 | `"not_"` negation prefix and `{Entity}Stage` enum name, string protocols re-derived at many sites (#952) | `"not_"`: **21 literal sites** in 11 files + `RuntimeTool.cs:795`, though `PolicyGuardFacts.NegatedPrefix` exists (the issue said 12). `{Entity}Stage`: **13 interpolation sites** in 8 files, some preferring analysis metadata, some using the string, `EffectLoweringPass.Invoke.cs:163-166` falling back to the *relationship name* + `Stage` | **Chosen** |
| 2 | v1 MCP tool classes (`Poly.Mcp/Tools`: DomainTools 1880 / RuntimeTool 804 / OracleTool 529 lines, unregistered, kept as internal adapters; 1,000+ test references pinned by `V1ToolIndependenceTests`) | 3.2k LOC | Already a planned removal (M-13, #759); not a new batch |
| 3 | Primitive type names and aliases in ~8 tables (#949) | 8 sites + 3 SQL packs | Candidate; sprawl is wide. No concrete bug cited besides #905 |
| 4 | SQL dialect packs as data (#958) | 3 packs, same `Register` sequence | Candidate; no bug, so deferred |
| 5 | HTML/Markdown exporter twins; SHACL/JSON-Schema constraint switch (#959) | 261+239 lines | Candidate; no bug, so deferred |
| 6 | Effect-tree recursion in ~15-20 walkers (#947), Ast has no visitor (#948) | ~91 files | Too big for one pass |
| 7 | Hand-written per-pass operator lists (`LoopInvariantMotionPass`, `AvailableExpressionPass`, `ConstantFoldingPass`, ...) | | **PENDING: EL-9 (.NET 11 unions). Not touched.** |
| 8 | `DomainSemanticLookupExtensions` / `EntityStructureAnalyzer` / `Types.OfType<Entity>` bypasses (#953) | | **PENDING: `IDomainModel`, decision doc #1122. Not touched.** |
| 9 | Flow-analysis duplicate evaluators (`ProvableTruth`, `IntervalTransfers`, `EffectAnalyzer.Ranges`, `EffectInvariantAnalyzer`) | | **PENDING. Not touched.** |
| 10 | 87 diagnostic codes with message-text-asserting tests (#961, ~741 assertions) | | **PENDING. Not touched.** |

### Pain evidence per candidate

**#1 (`not_` / `{Entity}Stage` conventions): real pain, so we proceed.**

- **Bug caused by the stage-name string protocol.** #890 (closed): a member named `BookStage` shadows another entity's generated stage enum and the generated C# fails with CS1061. Analysis accepted the document, because the convention lived only in the exporter. Fixed by reserving `{Other}Stage` in `ReservedNames.cs:338,350` (commit `21d08d83f`), a *third* place that now has to restate the same string.
- **Bug caused by the `not_` protocol.** `a6a6ceec7` (N1): the stage `require not` guard called the real policy inverted, so Lower referenced an emitted method that did not exist. `8f2229794` / `92fbb6a66` (V-18): the guard-refinement rule had to be pulled into `PolicyGuardFacts` ("the one rule the lowered body, the stage-presence facts and Guards all read"), but only for the readers in `Analysis`. 21 literal sites still decode `"not_"` by hand, including `Substring(4)` magic numbers (`DomainDslPrinter.Actions.cs:49`, `DomainModuleLowering.Actions.Guards.cs:171`).
- **Sprawl.** One rename of either convention touches 11 + 8 files across `Analysis`, `Language`, `Lowering`, `ContractFill`, `Poly.Mcp`. The compiler catches none of it. A miss produces wrong generated C#, not a build error.
- **Drift already visible.** `StorageAnalyzer.cs:208` and `EntityStructureAnalyzer.cs:210` both search `Types.OfType<EnumType>` for the stage enum and then fall back to the string. `EffectLoweringPass.Stage.cs:102,139` use `_stageEnumTypeName ?? $"{_entity.Name}Stage"`. `EffectLoweringPass.Invoke.cs:166` falls back to `{relationshipName}Stage`, a name that is not an entity name at all.

**#3, #4, #5:** real duplication but no cited bug or repeated correction. Not chosen. They stay on the list for a later batch.

### Choice

Batch = **one authoritative implementation of the `not_X` policy-negation name and of the `{Entity}Stage` enum name** (#952). The smallest coherent subsystem with both a cited bug (#890, N1) and verified drift, and it is not in the pending areas.

Option scan (lowest total complexity wins):

- A. Structural flag on `Policy` (`NegatesPolicy`). Changes the public ontology record, the DSL round-trip, serialization and MCP data. Large, risky, breaks "data compatibility".
- B. One helper `PolicyNegation` (`Prefix`, `NameOf`, `IsMarker`, `TryGetNegated`) beside `PolicyGuardFacts`, plus `StageEnumName.Default` / `Of(metadata, entityName)`; migrate every site; grep-guard test. No data change, no public contract change. **Chosen.**
- C. Leave it; add only a grep guard. Leaves 21 + 13 sites decoding by hand, so the guard would have to allow-list them. Rejected.

Deletion test: removing the helper makes the 34 sites decode strings again, so the complexity spreads to callers. The helper contains the complexity and stays.

## Pending decisions

- PENDING (owner): a structural `NegatesPolicy` flag instead of the `not_` name prefix (option A). It changes the ontology record and data. The prefix stays as the stored form for now.
- PENDING (existing): EL-9 unions, `IDomainModel` (#1122), flow-evaluator drift, diagnostic-code tests (#961). Not touched.
- PENDING (owner): `{relationshipName}Stage` fallback in `EffectLoweringPass.Invoke.cs`: fail closed or keep.
- PENDING (owner): #949 primitive registry, #958 SQL dialect tables, #959 exporter twins as next batches.

## Result

Shipped as three commits on top of the Step 0 commit: `PolicyNegation` seam, `StageEnumName` seam (each with its migration), CORE.md note, then a guard-hardening commit. `PolicyGuardFacts.NegatedPrefix` is deleted (it was named in the Step 0 table above as the pre-state). One grep-guard test, `StringConventionOwnershipTests`, fails if `"not_"`, `}Stage"` or `"Stage"` reappears outside the two owner files.

Findings from the work:
- `StageEnumTypeName` metadata is always equal to `{Entity}Stage` today (`EntityStructureAnalyzer`/`StorageAnalyzer` search for an enum of that name and fall back to the same string), so the "prefer metadata" branch is a tautology. Kept, because removing it is a behaviour-neutral simplification that belongs with `IDomainModel` (PENDING).
- `EffectLoweringPass.Invoke.cs` falls back to `{relationshipName}Stage`, which is not an entity name. Behaviour preserved. PENDING: decide whether that path should fail closed instead (it would change a result that runs today).
