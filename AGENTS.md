# Poly Workspace Instructions

Authoritative always-on policy. User-wide agent defaults are a baseline; this file wins. Open [`docs/CORE.md`](docs/CORE.md) before changing platform machinery.

**Before you edit, check:** Is this a CORE mechanism change (then update `docs/CORE.md` in the same change)? Is the work an open GitHub issue (the queue is open issues, not a file)? Does the file already carry edits you did not make — then preserve them; never revert, stage, or clean them up.

## Core tenets

Depth: [`docs/decisions/2026-core-engineering-principles.md`](docs/decisions/2026-core-engineering-principles.md). Contract: Frozen core and Agent target below. Machinery: [`docs/CORE.md`](docs/CORE.md).

A domain is a library of legal operations. Session compile is Load → one analyze (fail closed) → `session.Lower` → artifact set. The Syntax module is operation meaning and the Interpreter sim. Other producer artifacts call that module. Shipped ⊆ lowerable. Product doors are opt-in `uses`. Poly.MCP is the harness, not the customer API.

1. **Domain model is the artifact** — when infra and the domain disagree, fix lower, analyze, or node replacement.
2. **End-to-end ownership** — one path through CORE seams.
3. **Only what helps the customer** — time-to-value, correctness, or operability. A workaround that hides a wrong answer helps no customer. "Nothing shipped reaches it" is a reason not to build a feature, never a reason to park a real fix.
4. **Go well to go fast** — small test→code loops; tests specific, production generic.
5. **Shipped capability over completeness** — thinnest slice through the right seam. Shrink the language before a host escape. Do not ship a known-wrong shape. No temporary fix in place of the real one: a pinned wrong result, a gate that skips the hard case, or an interim rule is not a fix. When the real fix does not fit the slice, refuse the shape (fail closed) or name the interim rule, the row that removes it and its test. A workstream is not shippable while an interim rule remains.
6. **Seam when multiplicity is known** — libraries, artifact producers, and `uses` doors get a named seam. No framework for an imaginary second use. A public instance runtime type is the cautionary tale.
7. **Guardrails only with real consumers.**

When tenets conflict: domain fidelity and CORE seams over a smaller wrong path; a smaller tested loop over a large untested batch; a known multi-impl seam over a one-off; no speculative framework.

**Hard nos:** `Main` in core · `Comment` / `null` lower / second interpreter as shipped meaning · consumer-specific lowering flag · Lower-inside-analysis · twin trees (`UseThisReference`; historical name, do not reintroduce) · `LowerActionBody` as shipped execute input · host-escape keyword · DEI/MCP walk as product proof · empty artifact catalog when required · a second CURRENT · an interim rule with no removing row.

## Frozen core

Depth: [`docs/CORE.md`](docs/CORE.md) §0 · [`docs/decisions/2026-09-04-frozen-core-pipeline.md`](docs/decisions/2026-09-04-frozen-core-pipeline.md).

Architecture is AST / Node / Analysis, plus libraries that publish bags and artifacts. Scratch store, C# print, HTTP Minimal API, and Store job names are consumers.

| Frozen | Do not |
|--------|--------|
| `Node` / `NodeId` as symbolic primary | Parallel product IR; Effect walk as shipped meaning |
| Analysis: bags + node replacement | Side tables; semantic consume without `AnalysisResult` |
| `Domain` = facts (`uses` ids); session loads libraries | `Domain.ResolveHost`; dialects; `Main` in core |
| Shipped ⊆ complete generic Syntax tree | `Comment` / `null` lower; second interpreter; domain opcodes |
| Clean analyze → `session.Lower` → artifact set | Lower-inside-analysis; empty catalog when required; consumer-specific lowering flag |
| Syntax module privileged for meaning + Interpreter sim | Twin trees; producers / DEI / Effect-IR as a second sim |
| New meaning: lower, analyze, or replace nodes | Emitter patch; ABI one-off |

Compose Interpreter, exporter, and `uses http`. MCP tool `Description` is usage text, not AST or store types.

## Agent target

The lowered operation module is the domain. Depth: [`docs/decisions/2026-09-05-lowered-module-is-domain-meaning.md`](docs/decisions/2026-09-05-lowered-module-is-domain-meaning.md).

Compilation unit = library. Interpreter sim and C# print share the Syntax module body. When they diverge, fix Lower. Put meaning in the operation AST. Prove it on that body (VM on bound `This`, or generated CLR). Lower subs, OnEntry/OnExit, and entity policies into the module. Simulation is the interpreter host on the module dictionary; there is no instance runtime type. A bag handle (`ModuleInstance`, id + entity + dictionary) is the host's index into that dictionary, not a runtime type: it carries no behaviour.

## Platform refactor charter (temporary)

Each charter rule's reason and enforcer are in `LESSONS.md`.

Owner ruling, 2026-12-14 (decided in the backcast thread; cite the issue comment once filed). Scope: split the engine into one-way modules, and open the seams for language front ends, facets and deploy/storage targets. This section overrides the rules it names until the stream lands on master; then it is deleted in that same merge and `docs/CORE.md` describes the result. Depth: the platform backcast (filed as a GitHub issue before the stream starts).

**Product shape.** The customer gets container images or binaries, never source. One platform-neutral domain definition, written with agents or imported by a front end, builds into software for N deploy/storage targets through the one C# generator. A second code generator (for example PL/SQL inside the database) is out of scope.

### Suspended for this refactor (each with its replacement)

| Rule today | Replacement while the charter stands | Enforced by |
|---|---|---|
| Workstreams: one at a time, plus at most one filler | The refactor is one stream, `stream/platform`. Its slices, feature or split, may run in parallel whenever they share no files (owner decision 2026-12-14). | Brief lists allowed paths; verifier checks the diff stays inside them |
| Placement (`Poly/Ast/`, `Poly/Analysis/`, … in one project) | Modules and direction below; a type goes in the lowest module that can own it | Architecture test + `ProjectReference` graph |
| CORE updated in the same change | Same, per slice that changes a mechanism; pure file moves update CORE once per extracted module | pr1 gate step checks CORE for each module PR |
| "No dialects" | A platform pack (front end, type system, storage target) is not a dialect: it contributes facets and analyzers through the pack seams and never changes what a core node means | Core modules reference no pack (architecture test) |
| Import: a form that cannot be understood fails the file | Owner ruling 2026-12-14: imported source may load with a per-member "not understood" ledger; nothing in the ledger is ever executed or generated | Ledger test per front end: every unsupported construct shows up as a ledger entry, never as a silent skip |

### Module direction

`Grammar` → `Introspection` → `Ast` → `Analysis` → `Interpretation` → `DomainModeling` → platform packs (`CSharp`, `Sql.Sqlite`, `Sql.Oracle`, `PlSql`) → hosts (`Poly.Mcp`, LSP, build) → the `poly` command.

- Front ends are not limited to source languages: IL, assembly and machine instructions are front ends on the same seam, and agents are expected to write many of them. The shared AST and Interpretation must leave room for a low-level instruction/basic-block shape, not only expressions and statements.
- A module never references one to its right. `Interpretation` is the procedural foundation; `DomainModeling` lowers onto it and never the reverse.
- `DomainModeling` is platform-neutral: no CLR, SQL or C# names in its public surface. C# is a pack, not the default.
- Facets reach the model only through the public projection contract on `SessionBuilder`. `polyc` and the MCP host load packs, not a fixed catalog.
- **One entry point: `poly`.** Every host is a subcommand, with the `dotnet` CLI's experience: `poly new`, `poly check`, `poly build`, `poly run`, `poly publish` (container image), `poly mcp`, `poly lsp`, `poly import <language>`, `poly --info`, and `--help` on every level. Packs contribute their own subcommands (for example `poly import plsql`) through the pack seam; the command knows no platform.
- The command lives in its own host project (today's `src/polyc`, renamed `src/Poly.Cli`) with `ToolCommandName` `poly`. Argument parsing uses `System.CommandLine` (owner-approved 2026-12-14; already pinned in `Directory.Packages.props`), replacing today's hand-written parser. Its assembly and package keep a distinct name (`Poly.Cli`): `poly.dll` beside `Poly.dll` collides on case-insensitive file systems, and NuGet ids ignore case, so a `poly` package would collide with the `Poly` library. The `Poly` library still gains no `Main`.
- **`Poly` package (owner decision 2026-12-14):** once split, `Poly` becomes an umbrella package with no code that references the core libraries (`Poly.Grammar` through `Poly.DomainModeling`), so existing `PackageReference Include="Poly"` users keep working. Enforced by: a pack check that `Poly.nupkg` contains no assembly and depends on exactly the core modules.
- `polyc` is removed in the same change, with no alias: no one depends on it yet (owner decision 2026-12-14). The `Poly.Polyc` package stops shipping.

Enforced by: one architecture test (lands first, before any move) that fails on a reverse edge; after extraction, `ProjectReference` makes the edge a compile error.

### New rules

| Rule | Enforced by |
|---|---|
| Every host is reached through `poly <subcommand>`; no other executable ships | Test enumerates the root command's subcommands against the host list; packaging builds one tool |
| A model change that the running software's database cannot follow is refused at build time, or ships with a generated migration | Migration test on `hotel.poly`: v1 data survives a v2 image |
| Runtime errors and traces name the `ElementPath` of the DSL element that caused them | Test: a violated rule in the built app reports its `ElementPath` |
| The Interpreter simulation and the shipped binary agree | Decision-table test run on both for each corpus domain |
| Analysis answers state their coverage; nothing claims completeness it does not have | Totality test per index walk: every node and effect kind is walked or listed as excluded |

### Kept unchanged (load-bearing for the product)

Frozen core; analyze fails closed; semantic reads go through `AnalysisResult`; one Interpreter as the simulation; shipped ⊆ lowerable; no consumer-specific lowering flag; no host-escape keyword; no interim rule without the row that removes it; a red build is an incomplete task; "behaviour that runs today" goes to the owner before a slice rejects it; minimal diffs and placement of tests.

### Order and entry condition

1. The open stacks (#1142 → #1147 → #1153/#1156/#1155 → #1158 → #1132) land first; mass moves conflict with them.
2. Architecture test pinning the direction, no moves.
3. Move the C# type system out of the core; cut the cheap edges.
4. Extract `Grammar`, then up the stack.
5. Storage meaning out of the internal `StorageAnalyzer` and `TypeMappingRegistry` into the projection contract; Oracle storage pack proves it.

Today's step ("who writes this property") and migrations do not wait for this charter.

Exit: every module extracted, the architecture test green, the stream merged to master, this section deleted.

## Ops

- **TFM:** `net11.0`, nullable on.
- **Build:** `dotnet build Poly.Benchmarks/Poly.Benchmarks.csproj`
- **Test:** `dotnet run --project Poly.Tests/Poly.Tests.csproj` — not `dotnet test`. While iterating, add `-- --treenode-filter` for the tests you changed. The full suite runs at the pre-ship gate, in the parent session: run it there and record the pass count in the summary — the `verifier` runs the build and changed-area tests and cannot run the full suite. Do not weaken audit in-repo. Exception for stream work (see Integration branch): the unit that produced the slice head runs the full suite and records the command, totals and sha. End-to-end checks run separately: `dotnet run --project Poly.IntegrationTests/Poly.IntegrationTests.csproj` (CI runs it as its own step). Poly.Tests is in-process (`Process` is a banned symbol); a test that starts a process goes to Poly.IntegrationTests.
- **Commit hook:** the `pre-commit` hook runs `dotnet format` on staged `.cs` files and re-stages them, so a commit can carry formatting your verification run never saw. Formatting is semantically inert — do not re-run the build or suite after a commit that changes only formatting; the green run before the commit still stands.
- **Workstreams:** one workstream at a time, taken to shippable (every row merged, every interim rule it introduced removed, release notes final); at most one filler stream that shares no files with it; no new row starts while an approved pull request waits for its closing round; the stream's owner questions are asked in one sitting before it starts. Owner ruling, [#677 comment](https://github.com/scoizzle/Poly/issues/677#issuecomment-6855444684).
- **Integration branch:** a stream's slices are small pull requests against `stream/<name>`, cut from master when the stream starts. A slice merges when its head is up to date with that branch and ONE full local suite is green on exactly that head (the command, totals and sha recorded), with the Benchmarks build at 0 warnings. A draft pull request from the stream branch to master runs GitHub CI and CodeQL in the background; a red run there stops the stream. The stream lands on master as one merge. Owner ruling, [#677 comment](https://github.com/scoizzle/Poly/issues/677#issuecomment-6855770465).
- **Behaviour that runs today:** anything that runs end to end on master comes to the owner, with the concrete example, numbered options and a recommendation, before a slice rejects it, unless the row's approved text names the class. Owner precedent, e.g. [#677 comment](https://github.com/scoizzle/Poly/issues/677#issuecomment-6854270157).
- A red build means the task is incomplete; the user may waive that, an agent may not. Prove the change with a command and its output; prefer an existing test going red then green. Mechanical work (typo, rename, version bump) uses the existing suite as its oracle. Never delete, skip, or weaken a test to pass; removing a test that only pins internals is a separate, stated change.
- **Test through public surfaces:** a DSL program in, diagnostics / generated code / VM result out; the MCP tools; the `poly` command (today `polyc`; see the charter). These are the tests any other front end (C#, PL/SQL, IL) must also pass. Put invariants in types, closed hierarchies, and analyzers before writing a test for them. Test an internal type only when its logic is genuinely tricky and its shape is stable, and say why in the test; a test `LESSONS.md` names as an enforcer is exempt. Never pin human-readable message wording (diagnostics or exceptions); assert typed facts instead (diagnostic code, `ElementPath`, position, exception type). Golden and generated-code output is not wording. Change an existing wording assertion only when you are already touching that test. TUnit: `async [Test]`, `await Assert.That(…).IsEqualTo(…)`, `Method_Condition_ExpectedResult`. `Poly.Tests/TestHelpers/` stays test-only.
- Minimal diffs. Names say what they are (`UopCompiler`). No drive-by comments. No new `#region`.
- **DSL:** before authoring, call `get_dsl_guide` (short body). Pass `section` for one heading, or `all` for [`Poly.Mcp/Docs/poly-dsl-guide.md`](Poly.Mcp/Docs/poly-dsl-guide.md). Update that file in the same change as the parser, printer, tokenizer, or an MCP tool that authors DSL.
- **Placement:** Ast → `Poly/Ast/`; analysis framework → `Poly/Analysis/`; semantic passes → `Poly/Interpretation/Analysis/`; VM → `Poly/Interpretation/Vm/`; C# language surface → `Poly/Interpretation/CSharp/`; types → `Poly/Introspection/`; domain → `Poly/DomainModeling/`; grammar engine → `Poly/Grammar/`; MCP tool code → `Poly.Mcp/` — a class library; the host is `polyc mcp`.
- **Admission:** The queue is open GitHub issues. Umbrella [#305](https://github.com/scoizzle/Poly/issues/305) — the Parse → Load → Resolve → Analyze → Lower → Produce pipeline — closed 2026-11-04; [#386](https://github.com/scoizzle/Poly/issues/386) carries the state-of-union follow-ups. The slice plan is the draft pull-request body. The first pinned pull-request comment that starts with `PLAN |` freezes that body as mill plan-first proof. Do not add plan or task files under `docs/`; open or update a GitHub issue. Plans removed on 2026-11-10 stay in git history at `067bde75`.
- **Review:** adversarial → [`docs/agent/phenomenal-review.md`](docs/agent/phenomenal-review.md) (severity: `bug` | `suggestion` | `nit`, §6; every `bug` ships a validated failing test in the report, §3.10 — no red test, no bug). Follow-ups are evidence until a human files them as a GitHub issue. Pre-ship → [`docs/agent/pr1-uncommitted-review-gate.md`](docs/agent/pr1-uncommitted-review-gate.md) (fail closed; 🔴 and 🟠 block, per phenomenal §6; pr1 Step 6; suite green).
- **Doc roles:** CORE = machinery map · `docs/decisions/` = why · `docs/reference/` = design records and research notes an issue may name · `docs/agent/` = protocols. A CORE mechanism change updates CORE in the same change.

## C# surface

`Poly/Interpretation/CSharp/` is a reader *and* a writer, and everything it accepts must execute on the VM.

- One grammar table drives reader and writer. A pattern-shape change updates the writer's positional fills in the same change.
- Closed hierarchies are enforced by the compiler: `Node` (and its AST abstract bases), `Constraint` and `Effect` are `closed`, and every classification switch is exhaustive with no discard arm, so a new case is CS8509. A new `Node` must land in `NodeFacts.FactFor` and `DirectVmAbiEmitter.CompileNodeInner` (plus `CompileValue` if it is a value); a new `Constraint` in `ConstraintKinds.Of` and `ConstraintCheckWriter.CoverageOf`; a new `Effect` in `EffectDispatch`'s abstract methods and `Route`; a new `OperatorKind` in `OperatorShape.ArityOf`, `ClrSpecialNames.OperatorName` and `OperatorTable.KindOf`.
- Console-only work leaves the DSL parser, the exporter, and the golden corpus untouched.
- Fail closed: a form that cannot execute soundly throws a positioned error; it never folds to a wrong shape.
- Tests ship with the feature, `Write(Read(x))` stays idempotent, and every feature gets its fail-closed case.
- Guard arguments with the built-in `ThrowIf*` helpers; add `CommunityToolkit.Diagnostics` only where they fall short. Broken internal state throws `InvalidOperationException` or `UnreachableException`, never a debug-only assert.

## Branching and PRs

- Base a feature branch on `origin/master`, not on a local `master` that may be behind. Exception: a stream slice bases on `origin/stream/<name>`.
- Never stage or commit files you do not own, or pre-existing modifications you did not make. If a file is already dirty when you start, leave it dirty; do not `git add` in the user's tree.
- A PR contains the task's work only. Check `git status` against the PR diff before you push.
- Removing a worktree whose untracked `bin/`/`obj/` blocks the delete needs `force`, and only with the user's confirmation.
