# Lessons

One row per rule in `AGENTS.md` that something mechanical enforces: why it exists, and what enforces it.

| Rule | Why (evidence) | Enforced by |
| --- | --- | --- |
| .NET guards use built-in `ThrowIf*` helpers (toolkit `Guard` only where they fall short); broken internal state throws in every build | 2026-12-04 Scot: `Debug.Assert` vanishes in Release, so it cannot protect security, money or data-integrity invariants | CA1510–CA1513 at `warning` in `.editorconfig` |
| Platform refactor charter: one stream `stream/platform`, slices may run in parallel when they share no files | Owner decision 2026-12-14: the engine split and the feature slices touch disjoint files and serialising them wastes weeks | brief lists allowed paths; verifier checks the diff stays inside them |
| Modules never reference one to their right (`Grammar` → `Introspection` → `Ast` → `Analysis` → `Interpretation` → `DomainModeling` → platform packs → hosts → `poly`); DomainModeling stays platform-neutral | Owner direction 2026-12-14: reproducibility, per-language front ends, N targets behind one seam | architecture test before any move; `ProjectReference` after extraction |
| Every host is reached through `poly <subcommand>`; no other executable ships; `polyc` is removed with no alias | Owner decisions 2026-12-14: `dotnet`-style single entry point; nobody depends on `polyc` yet | test enumerates the root command's subcommands against the host list; packaging builds one tool |
| A model change the running software's database cannot follow is refused at build time or ships with a generated migration | Owner product shape 2026-12-14: customers get container images or binaries, so every release is a new image meeting a live database | migration test on `hotel.poly`: v1 data survives a v2 image |
| Runtime errors and traces name the `ElementPath` of the DSL element that caused them | Customers never see generated source, so they need the fault mapped back to the definition | test: a violated rule in the built app reports its `ElementPath` |
| The Interpreter simulation and the shipped binary agree | Customers judge shipped behaviour, and the simulation is how Poly proves claims about it | decision-table test run on both for each corpus domain |
| Analysis answers state their coverage; nothing claims completeness it does not have | An index that silently under-reports gives confident wrong answers | totality test per index walk: every node and effect kind is walked or listed as excluded |
| Imported source may load with a per-member "not understood" ledger; nothing in the ledger is ever executed or generated | Owner ruling 2026-12-14: real imported code cannot be all-or-nothing, but an ununderstood form must never run or be generated | ledger test per front end: every unsupported construct shows up as a ledger entry, never as a silent skip |
