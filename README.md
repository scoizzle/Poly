# Poly

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE.txt)
[![.NET 11](https://img.shields.io/badge/.NET-11.0-purple.svg)](global.json)

Deterministic code generation from non-deterministic sources.

Domain models, discovered heuristics, and natural-language specifications all express *what could be*. Poly's analysis, lowering, and VM pipeline determines *what actually happens* — validating constraints, resolving ambiguities, expanding macros, and producing executable code through a canonical stack VM. The source is the ground truth; the pipeline turns intention into provably correct behavior.

## Key Concepts

- **Domain-first.** The `.poly` DSL, entities, policies, stages, and actions are the ground truth. Tools, languages, and infrastructure are evaluated by how faithfully they express the domain.
- **Analysis pipeline.** A multi-pass analyzer validates types, scopes, control flow, side effects, and structural well-formedness before anything executes. Node rewrites happen in analysis metadata — never by mutating the tree.
- **Canonical VM.** Every lowered program's meaning is determined by execution on a stack VM — the single source of truth for behavior. The same AST compiles to LINQ expressions, C# source, or runs directly through the VM.
- **Domain as library.** A domain is a library of legal operations, not a process with a required `Main`. Product entry points (REST, HTTP) are opt-in extensions loaded via `uses`.
- **Interactive harness.** The MCP server lets agents author, inspect, and simulate domain models — evaluating policies and invoking actions against runtime instances.
- **Cross-boundary domain and invariant validation.** One field-level contract model in `Poly.Interpretation.Contracts` is shared by DSL contract importing/codegen and source data-contract analysis: a C# property's declared type, length/precision/scale and nullability can be checked against the Oracle column and PL/SQL `%TYPE` declarations it maps to, with unknown facts left in the coverage ledger rather than guessed. This data-shape foundation is first; follow-up [#1428](https://github.com/scoizzle/Poly/issues/1428) tracks broader third-party contract importing and DSL-side validation.
- **Ontology terms.** Entities, properties, and enum members carry `iri`, `label`, `description`, and `term` metadata in `.poly`; the JSON Schema export keeps the model linked to its ontology instead of flattening it to a bare schema.

## Repository Layout

```
src/Poly.DomainModeling/       Domain AST, ontology, analysis and lowering
  Ast/                     Node records, NodeId, fluent construction API
  Analysis/                Analysis framework, metadata, node replacement
  Interpretation/          Semantic passes, VM runtime, C# code generation
    Analysis/              Type resolution, scope validation, CFG, folding
    Vm/                    Stack VM, DirectVmAbiEmitter, heap/ring ABI
    CSharp/                C# source code generation
  DomainModeling/          Domain model, evolution, DE→AST lowering, contracts
  Introspection/           Platform-agnostic type/member model + CLR provider
  Grammar/                 Pattern-table grammar engine (parse, match, print)
  Extensions/              Shared helpers

src/Poly.Extensions.Dsl/       The built-in .poly text front end (tokens, grammar, parser, printer, outline/edit)
src/Poly.Extensions.Storage/   Generic storage facet/analyzer/model/libraries and SQL type maps
src/Poly.Tests/                Test suite (TUnit)
src/Poly.Mcp/                  MCP tool surface (class library; the host is `poly mcp`)
src/Poly.Benchmarks/           BenchmarkDotNet benchmarks
src/Poly.Samples.Fulfillment/      Sample domain (fulfillment.poly) and the C# library `poly build` generates from it
src/Poly.Samples.Fulfillment.Cli/  Sample command line over that library, with no domain rule of its own

src/                       Extension packs
  Poly.Extensions.Product/  Product door set (packs + HTTP), the MCP catalog
  Poly.Extensions.Storage.Sqlite/       SQLite persistence pack
  Poly.Extensions.Storage.SqlServer/    SQL Server persistence pack
  Poly.Extensions.Storage.MySql/        MySQL persistence pack (model only; no host provider arm, so not in the product catalog)

demo/                      Demo applications
  Poly.RestApi/            REST API demo

src/Poly.Demo/                 MAUI + Blazor IDE demo (Poly.Demo.Shared is in Poly.slnx;
                           the MAUI host needs the maui workload and is not gated)
  Poly.Demo.Shared/        Razor IDE/REPL pages and the in-browser compiler
  src/Poly.Demo/               MAUI host
  Poly.Demo.Web/           Blazor Web host
```

## Quick Start

### Define a domain with the DSL

```poly
domain Orders

Customer: entity {
  Name: Text
  Email: Text unique
  Places: many Order
}

Order: entity {
  Total: Number
  Draft: stage {
    Submit: action { transition to Active }
  }
  Active: stage {}
}
```

### Check and build with poly

```bash
dotnet run --project src/Poly/Poly.csproj -- check Orders.poly
dotnet run --project src/Poly/Poly.csproj -- build Orders.poly --out ./poly-out
```

`poly check` runs the same pipeline as `build` (load, parse, evolve, analyze, lower) and writes
nothing. `build` writes `<out>/<DomainName>/`. A directory means every `*.poly` directly in it,
each its own compilation unit; with no path and piped stdin, stdin is one document.

- **Exit codes:** `0` no errors, `1` errors or usage, `2` unexpected failure. Warnings do not fail
  unless `--warn-as-error` (or its alias `--fail-on-warning`).
- **`--format json`** on `poly check` prints one object with `summary` counts (`total`, `errors`,
  `warnings`, `hints`, `information`) and a `diagnostics` array of every diagnostic record (file,
  line, column, endLine, endColumn, severity, code, message, path, placed). `poly build --format
  json` prints the bare array of those records. It is not filtered. A build also
  prints each written path on stderr as `wrote <path>`. Text shows errors and warnings, and
  `--verbosity info|hint` shows more. Codes: `DSL0001` parse, `DSL0002` unknown extension,
  `DSL0003` duplicate extension, `DSL0004` lower or emit refused, `DSL0005` unknown host target;
  analyzer codes pass through.
- **`uses` resolution:** with no `uses`, omitting `--seed` loads the implicit set
  `[storage, persistence]`; `--seed authoring` is an alias for the same set (CLI only) and
  `--seed language` loads no ids. A document's non-empty `uses` list replaces the seed, so a `unique` property
  needs `persistence` or a vendor library (`sqlite`, `sqlserver`) in that list: a loaded library
  that compiles no `unique` is `DMLIB001` at define time in `poly`, `poly_define`,
  `validate_dsl` and the host compilation factory, rather than a silently dropped constraint.
  An unknown id is `DSL0002` on its header token.
- **`poly build` output:** a domain that lists no `uses` writes `<Domain>DbContext.cs`
  (persistence is implicit), and a `unique` entity's `Create` gains a `db` parameter.
- **`<Domain>.csproj`** is written on every build that writes C#, and it builds as written: a web
  project when the domain has a host (`uses http`), else a class library, with the packages the
  loaded libraries need. For example:

  ```bash
  dotnet run --project src/Poly/Poly.csproj -- build demo/invoicing/invoicing.poly --out ./poly-out
  dotnet run --project ./poly-out/Invoicing
  ```

  `poly build` owns that file and replaces it every time, so put your own code in a separate
  project that references it.
- **`poly-build.manifest`** lists the files `poly build` wrote, by artifact type. The next build
  removes a listed file it no longer writes (a renamed entity's old file), and never one that is not
  listed. A build that picks artifacts with `--artifact` replaces only the files of those types. A
  manifest `poly build` could not have written is `DSL0004` and nothing changes. A renamed domain
  gets a new directory; the old one is left as it was.
- **HTTP contracts:** when a directory workspace contains at least one `uses http` domain,
  `poly build <dir> --out <out>` also writes at the output root `ApiContract/operations.json`
  (versioned operation manifest: `version` 1, `namespace` `Poly.Generated.Client`, `types` with
  ordered properties carrying language-neutral JSON `default` values and `constraints`
  (`minLength`, `maxLength`, `minimum`, `maximum`, `pattern`), and `operations` with a stable
  `operationId`, `domain`, `method`, `path`, `pathParameters`, `request`, `response`,
  `successStatus` (`201` create, `204` bodyless void action, `200` read or valued action),
  `failureCodes` (the model-declared codes for the operation's action/create prefix, entity
  constraints, and route/handler codes), `errors` for 400/401/403/404/409/422/500 and
  `notFoundNull`), `ApiContract/openapi.json`
  (OpenAPI 3.1.0 matching the manifest, carrying the same constraints and defaults, `x-poly-domain`,
  `x-poly-failure-codes`, and `x-poly-notFoundNull`, with System.Text.Json-style nullability:
  `type: [T, "null"]` for inline schemas and `$ref` + null `anyOf` only where a reference requires
  it; when two domains mount the same method and path it is split into per-domain
  `ApiContract/openapi.<Domain>.json` so keys stay unique), and `ApiClient/` (a `net11.0`
  `PolyApiClient` project with `ApiContracts.g.cs` in namespace `Poly.Generated.Client` and an
  injected `HttpClient`, a `CancellationToken` on every method, `JsonSerializerDefaults.Web` with
  `JsonStringEnumConverter` (matching the host's enum wire format), framework types written
  `global::`-qualified so domain type names cannot shadow them, and
  `PolyApiException(StatusCode, Problem)` with a `Code` property; a detail route returns null on
  404 only for its declared `notFoundNull` stable problem code, which keeps the lowercase
  `<domain>.<entity>_not_found` form while other codes use the dot-separated model-name scheme).
  Generated failures carry a stable `Poly.Runtime.DomainFailure.Code` and the HTTP `code`
  extension uses the model-derived scheme `{Domain}.{Entity}.{Action}.{guard-or-policy}` or
  `{Domain}.{Entity}.{Property}.{kind}`, falling back to kind-level codes (`Required`,
  `Constraint`, `NotFound`, …); a named inline guard `require Name: expression` gives its failure
  the stable code `{Domain}.{Entity}.{Action}.Name`. Operation ids are always qualified
  deterministically as `<DomainStem><Lineage>Async` — the domain stem plus the operation's own
  entity/action lineage (`OrdersGetOrderAsync`, `OrdersListOrderLinesAsync`,
  `OrdersOrderFreezeAsync`) — so adding an unrelated domain or a colliding action never renames an
  existing client method; a collision that cannot be avoided by lineage fails the build instead of
  adding an unstable suffix. Void action endpoints return `204 No Content`
  (`Results.NoContent()`). One read DTO serves both root and nested projections, so to-one
  navigation properties are nullable across the generated host DTO, manifest, OpenAPI and client,
  matching the `null` nested projections serialize. The files are deterministic, emitted only for
  workspaces with HTTP domains, tracked in `poly-workspace.manifest`, and `PolyWorkspace.slnx`
  lists `ApiClient/ApiClient.csproj`.
- **`--target <id>`** is the host target forwarded to the compile. Known targets: `posix`. Any
  other id, including a wrong-case spelling, is `DSL0005` and the message lists the known
  targets. It is a host fact, never read from a `uses` line. A package that declares targets
  (for example `uses posix`) is `DMCON004` when the host target is absent or not one the package
  declares; the target does not change the surface fingerprint. `poly build` and `poly check`
  are the only doors that carry a target in this slice; `poly lsp` and the MCP tools name none,
  so `uses posix` is refused there until they forward one.
- **`poly lsp`** serves diagnostics, hover, go-to-definition and document symbols over stdio;
  its diagnostics are the `check --format json` records. A malformed notification is reported and
  the server keeps serving; a broken frame exits 2. **`poly mcp`** serves the five tools below
  and the `poly://guide*` resources, and with `--code-root <directory>` also `poly_analyze` and
  `poly_impact` (`--allow-project-eval` lets `poly_analyze` evaluate `.csproj` files inside that root with MSBuild).
- **`poly conversions <path>`** lists the type conversions in C# or PL/SQL source; **`poly analyze <path>`** lists every analysis finding (conversion diagnostics and failure paths, including explicit lossy casts as `CNV0002` warnings with in-range constants, guards, clamps, masks and checked contexts suppressed) and what was not covered. **`poly check <source>`** and `poly lsp` report the same findings and coverage as package diagnostics.
- **`poly refs <symbol> <path>`** answers "who uses this symbol, and what does changing it affect?" across a
  `.slnx` solution, `.csproj` project, directory or single C# file. It returns the declaration, references
  grouped by project, file and enclosing member, call sites (`--callers` filters to calls), tests that
  reference it, only dependent projects that can actually reach the symbol given its accessibility (including
  `InternalsVisibleTo` friends and derived projects for protected members), and a coverage ledger for anything
  unresolved; an ambiguous name returns its candidates instead of guessing. Text output is compact (`file:line`,
  kind, enclosing member and the trimmed source line); `--format json` carries full detail and signatures. It
  searches the full dependent closure of the declaring project (accessibility only filters `dependentProjects`),
  prefilters files by text before binding, and includes any project that has a hit. The MCP tool `poly_impact` exposes the same query behind
  `poly mcp --code-root` and is meant to be used instead of grep/rg for symbol lookup, callers, tests and
  impact; `poly graph` shows the project-reference graph it uses for dependent projects.
- **Install:** from the repo root, pack the local tool and install only that package; a
  temporary `nuget.config` with `<clear/>` keeps nuget.org's older `Poly` package out of
  resolution. This is a throwaway smoke install in a temp directory; for a lasting install,
  point `--tool-path` at a directory on your `PATH`:

  ```bash
  NUPKG=$(cd "$(mktemp -d)" && pwd -P)
  dotnet pack src/Poly/Poly.csproj -o "$NUPKG"
  SCRATCH=$(cd "$(mktemp -d)" && pwd -P)
  cd "$SCRATCH"
  cat > nuget.config <<EOF
  <configuration>
    <packageSources>
      <clear />
      <add key="local" value="$NUPKG" />
    </packageSources>
  </configuration>
  EOF
  dotnet tool install --tool-path .tools --configfile ./nuget.config Poly
  ./.tools/poly --help
  ```

  To publish a runnable CLI directory, framework-dependent and outside the repo:

  ```bash
  dotnet publish src/Poly/Poly.csproj -c Release -o ./poly-publish
  ./poly-publish/Poly --help
  ```

  Add `-p:PublishSingleFile=true` for a single file. Framework-dependent is enough; there is no
  native AOT build.

### List the type conversions in C# or PL/SQL source

```bash
dotnet run --project src/Poly/Poly.csproj -- conversions ./src --implicit-only --lossy
dotnet run --project src/Poly/Poly.csproj -- conversions ./db --schema ./db/tables.sql --site sql-predicate-column
```

`<path>` is a file or a directory (recursive, without `bin`, `obj`, `node_modules` and dot directories):

- **C#:** a `.cs` file, a directory or a `.csproj`. A project is evaluated with MSBuild, which runs that project's build
  logic; restore it and build its references first.
- **PL/SQL:** `.pks`, `.pkb`, `.pls`, `.plb`, `.prc`, `.fnc`, or a directory with those and no `.cs` file. `--schema <file>`
  (repeatable) states the tables: DDL (`.sql`) or an export of `ALL_TAB_COLUMNS` (`.csv`, `.json`). Without it, what a column or
  `%TYPE` is stays unknown and is reported as not covered. `--length-semantics byte|char` is the database's `NLS_LENGTH_SEMANTICS`.
- A `.sql` file, a directory of PL/SQL with `.sql` files that are not `--schema`, and a directory with both languages need
  `--lang csharp` or `--lang plsql`; with `plsql`, `.sql` files are read too. An option of the other language is an error.

Filter with `--implicit-only`, `--lossy`, `--category <name>`, `--trait <name>`, `--site <site>`, `--from <type>` and `--to <type>`.
A type matches its whole spelling or its family: `--from VARCHAR2` finds `VARCHAR2(10)`, `--to List` finds `List<int>`.

`--format` is `text`, `json` (or `--json`) or `sarif` (2.1.0). Text output counts unproven narrowings, a value of unknown size into a
sized type, on one line; `--all`, or a `--category`, `--site`, `--trait` or `--lossy` filter, lists them. JSON and SARIF always do. A
SARIF level is `warning` when the conversion can fail or converts a predicate's column, else `note`; what was not covered is
`toolExecutionNotifications`.

The output always ends with, or holds, what was not covered, whatever the filters. Exit codes: `0` complete, `1` usage, bad path,
bad schema file or failed evaluation, `2` unexpected failure, `3` partial coverage. Finding conversions changes none.

### Find a symbol's impact across a solution

```bash
dotnet run --project src/Poly/Poly.csproj -- refs HostCompilation Poly.slnx
dotnet run --project src/Poly/Poly.csproj -- refs Lib.Target.Value src/App/App.csproj --format json
```

`poly refs` takes a symbol name (optionally qualified `Type.Member` or a signature such as `Type.Member(int)`)
and a `.slnx` solution, `.csproj` project, directory or C# file. The answer names the declaration, groups
references by project/file/enclosing member, lists caller sites and tests, lists only dependent projects that
can reach the symbol given its accessibility, and reports unresolved coverage. Text lines are compact
(`file:line  kind  enclosing member  source line`); JSON keeps the full detail. Ambiguous names return their
candidates and exit 1. `--framework`, `--reference`, `--lang-version` and `--define` tune compilation for loose
files and directories (in workspace mode `--lang-version`/`--define` override compile options and `--framework`
is recorded in the coverage ledger as not evaluated).

### Validate cross-boundary data contracts

```bash
dotnet run --project src/Poly/Poly.csproj -- analyze ./consumer \
  --schema ./schema.sql --contract ./contract.json --provider-path ./plsql \
  --fact data-contract --dimension Nullability --table ODPT.REC --column NAME --json
```

`poly analyze` and `poly_analyze` (with `poly mcp --code-root <dir>`) compare a C# property's declared type,
length/precision/scale and nullability with the Oracle schema column and/or PL/SQL `%TYPE` declaration named by an
explicit contract map, over the one unified field-level contract model shared with DSL contract importing/codegen.
This is the data-shape foundation of cross-boundary domain and invariant validation; wider third-party contract
import and DSL-side validation are tracked in [#1428](https://github.com/scoizzle/Poly/issues/1428).

The map is strict JSON (at most 1 MiB); `column` and/or `plsql` targets are required, and malformed, duplicate or
unknown-property maps and unknown or ambiguous C# property targets are refused:

```json
{"version":1,"contracts":[
  {"csharp":"Ns.Type.Prop","column":"ODPT.TABLE.COLUMN","plsql":["PKG.PROC.X"]}
]}
```

The contract map requires a C# package path; pass PL/SQL packages as `--provider-path` providers (including
`%TYPE` declarations and schema files). With `--contract`, a C# package may also carry `--schema` files (DDL or
`ALL_TAB_COLUMNS` exports); without a contract, `--schema` remains PL/SQL-only, and a non-C# consumer path is
refused. Providers contribute schema columns and PL/SQL declarations, with their own findings kept out of the
consumer list; provider gaps appear in the consumer coverage ledger as `contract-provider:<packageId>:<construct>`
entries without provider document paths, and `DCT0004` facts anchor at the mapped consumer property. Contract
findings use `factKind data-contract`, codes `DCT0001` (type), `DCT0002` (length/precision/scale), `DCT0003`
(nullability) and `DCT0004` (`%TYPE` type/length mismatch), severities `information` and `hint`, and standard
diagnostics in JSON/SARIF. Filter them with `--fact data-contract`, `--dimension
Type|LengthPrecisionScale|Nullability|PercentType`, `--table [OWNER.]TABLE`, `--column <name>` and `--kind <kind>`.
Exit codes: `0` complete, `1` bad input (including a malformed or unknown contract map, or a non-C# consumer),
`3` partial coverage (unknown length/nullability/types, unmapped properties or `%TYPE` declarations stay in the
coverage ledger). Without a contract map, conversion and failure-path output is unchanged.

### Run the sample

`src/Poly.Samples.Fulfillment.Cli` prices, submits, ships and cancels orders through the library generated
from `fulfillment.poly`. It reads a JSON request from a file or `-` (stdin):

```bash
echo '{"customers":[{"code":"ACME","creditLimit":5000}],
 "stock":[{"sku":"BOLT-10","unitPrice":2.5,"available":500}],
 "orders":[{"reference":"SO-1","customer":"ACME","level":"Express","tracking":"1Z999",
  "lines":[{"sku":"BOLT-10","quantity":10}],"steps":["submit","ship"]}]}' |
  dotnet run --project src/Poly.Samples.Fulfillment.Cli -- - --format text
```

It exits `0` when every order is accepted, `1` when a domain rule rejects something, and `2` on bad input.

### Build and run

```bash
# Build
dotnet build Poly.slnx

# Run tests (TUnit)
dotnet run --project src/Poly.Tests/Poly.Tests.csproj
```

### Interactive playground

The Blazor IDE/REPL (`Poly.Demo.Web`) compiles and runs Poly snippets in the browser:

```bash
dotnet run --project src/Poly.Demo/Poly.Demo.Web/Poly.Demo.Web.csproj
```

For a human-readable view of an authored domain, `export_domain_to_html` produces a
single self-contained HTML document (no server, no scripts) from the same facts the
machine exports read.

For the full DSL syntax reference, see [`src/Poly.Mcp/Docs/poly-dsl-guide.md`](src/Poly.Mcp/Docs/poly-dsl-guide.md).

## MCP Tools

The MCP server (`poly mcp`, stdio) provides **five outcome tools** for agents to describe the domain they are working in, prove it, and produce what the task needs, plus static reference resources at `poly://guide`, `poly://guide/{section}`, `poly://guide/simulate` and `poly://guide/analyze-codes`. Stateful tools take an optional `workspace`; omitting it uses the server's implicit default workspace and every response returns the handle in `state.workspace`, so `poly_define` on the first call can also set `name` or open a directory with `path`.

- **Describe:** `poly_define` (apply or edit a `.poly` document; dry-run with `apply:false`).
- **Prove:** `poly_check` (`proven` / `violated` / `unknown`): `proven` only when every write is verified against its range, length, pattern and equals constraints, `unknown` while any is not.
- **Read:** `poly_inspect`.
- **Produce:** `poly_export` (dsl, JSON Schema, C#, Markdown, HTML, JSON-LD, SHACL, or `project`: the runnable project `poly build` writes) and `poly_simulate` (ordered scenario with a trace).

`poly mcp --code-root <directory>` adds two source-reading tools: `poly_analyze` and `poly_impact`, the `poly analyze` and `poly refs` queries over files in that directory and nowhere else (conversion findings are part of `poly_analyze`). They are read-only and start no process by default. Add `--allow-project-eval` to let `poly_analyze` evaluate a `.csproj` inside that root with MSBuild, resolving its references, `framework`, `ImplicitUsings`, `DefineConstants` and `Nullable`; MSBuild then runs that project's build logic and imports project files above the root and referenced projects outside it, so `poly_analyze` is no longer marked read-only, and analyzer or `AdditionalFiles` inputs outside the root are skipped and listed in coverage. Without the flag a `.csproj` is refused by `poly_analyze`; `poly_impact` reads a simple `.csproj` as XML without evaluating it. `poly_impact` is the agent's symbol lookup, callers, tests and impact tool meant to replace grep/rg (`sites` selects all, callers or write sites; `includeTests:false` skips test-project binding) and reuses loaded workspace state across calls until files change. MCP tool arguments use one camelCase spelling across all tools (for example `language`). `poly_analyze` takes `filter` (`fact`, `kind`, `trait`, `site`, `implicitOnly`, `from`, `to`) and `contracts` (`contract`, `providerPaths`, `acrossBoundary`, `boundary`) for validation, with contract and boundary map files confined to the code root.

See [`src/Poly.Mcp/README.md`](src/Poly.Mcp/README.md) for the full tool surface and usage details.

## Stability in this release

- **Stable:** the DSL as the guide documents it; the JSON body of an entity (its declared scalars, plus `currentStage` when it has stages); the stable failure `Code` scheme and the HTTP failure shape (ProblemDetails whose `title` is the failure kind and whose `code` extension is the model-derived failure code, with the statuses the guide lists).
- **Not stable:** navigations in a JSON body (whether they appear, and their shape); the C# surface (C# text and API-built trees); generated C# member names beyond those the guide documents; the text MCP tools return.
- **Databases:** SQLite is the supported store. A generated app exits at startup when its SQLite file was made by a different version of the model, and there are no migrations: delete the file. A SQLite file made before this check existed is refused the same way. The schema id format changed in this release, so SQLite databases created by earlier generated hosts must be recreated. SQL Server and in-memory hosts have no startup check.
- **Known wrong:** the guide's *Stability in this release* (section 14) lists the behaviour known to be wrong in this release, each item with the row or issue that removes it.

Full lists: [`src/Poly.Mcp/Docs/poly-dsl-guide.md`](src/Poly.Mcp/Docs/poly-dsl-guide.md), section 14 (*Stability in this release*).

## Architecture

- **[`docs/CORE.md`](docs/CORE.md)** — Platform map: module boundaries, critical machinery, "use this / not that"
- **[`docs/decisions/`](docs/decisions/)** — Architectural decision records (ADRs)
- **[`AGENTS.md`](AGENTS.md)** — Agent and contributor conventions, placement rules, build/test instructions
- **[`docs/reference/`](docs/reference/)** — Design records and research notes; work is tracked in GitHub issues

## Support Poly

Poly is built in spare hours by one developer. If Poly or its MCP server saves you time, you can sponsor its development on GitHub Sponsors: https://github.com/sponsors/scoizzle. Sponsorships pay for the AI tooling Poly is built with.

## License

[MIT](LICENSE.txt)
