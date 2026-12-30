# Poly.Mcp — MCP Server for Poly Domain Modeling

**Role:** the agent harness for Poly. It holds a `DomainSession`, lets an agent describe a domain as one `.poly` document, proves it with the constraint solver, and produces an artifact or a simulation. It is not a product entry-point library (REST is `uses http`) and not a second evaluator.

Lock: [`docs/decisions/2026-08-15-domain-library-extensions-mcp-harness.md`](../../docs/decisions/2026-08-15-domain-library-extensions-mcp-harness.md). Frozen core: [`docs/CORE.md`](../../docs/CORE.md) §0. Mechanisms: [`docs/CORE.md`](../../docs/CORE.md) §3.6.

Launch: `poly mcp` (stdio), optionally with `--code-root <directory>` and `--allow-project-eval`. `Poly.Mcp` is a class library with no entry point; the host is `src/Poly` (the `poly` command).

## Tool Surface

Five outcome tools and static guide resources. Server instructions carry the framing: use Poly when a task has a domain, write it down, prove it, then export or simulate. A project export turns the document into software you can run.

| Tool | Job |
|------|-----|
| `poly_define` | Validate and apply one `.poly` document, or edit the stored document in place (`edit`); `apply:false` is a dry run; a rejected document changes nothing. Omitting `workspace` uses/creates the implicit default; first-call `name` (single-domain name) or `path` (directory workspace; domain names come from its files) configures it, at most one |
| `poly_check` | Prove the model, one selected action/property, or an expression with `bindings`: `proven`, `violated`, or `unknown` (an empty model is `unknown`); `args` is removed |
| `poly_inspect` | Read the overview or one element by typed path (`Entity`, `Entity.Member`, `Entity.Stage.Action`, `Enum.Member`, or an enum, value type or function name); an unknown, ambiguous or not-addressable path is `ELEMENT_NOT_FOUND` with `data.reason` and `data.candidates`; brief by default, `detail:"full"` for the element. In a directory workspace it resolves every document: `Domain.Entity` qualifies a sibling, an unqualified name works when unique, and a shared name is `ambiguous` with qualified candidates; the overview lists every domain. `data.kind` is `navigation` / `entityAction` / `stageAction` (not `relationship` / `action`); bare stage, action, policy or relationship names with no entity no longer resolve; an entity action and a same-named stage action make the bare `Entity.Action` ambiguous (the stage action is `Entity.Stage.Action`; a leading domain name, `Domain/Entity/Action`, prefers the entity-level member, and the bare stage-action shorthand applies only when no entity-level member has that name; a policy defined on an action is `Entity.Action.P`); every offered path (`data.path`, `matches[].path`, `candidates`) selects its element, and when none does the summary says so; elements carry `data.path`, and a not-found carries `data.reason`, `data.candidates`, `data.partial`, `data.matches` |
| `poly_export` | One `format` enum: `dsl`, `json-schema`, `csharp`, `markdown`, `html`, `json-ld`, `shacl`; inline under 4 KB, otherwise a content-addressed file path. Or `project` with an absolute `out`: writes `<out>/<Domain>/` exactly as `poly build` does and returns the command that runs it |
| `poly_simulate` | Ordered `create`/`link`/`unlink`/`invoke`/`evaluate`/`get`/`list` (and workspace `drain`) steps; one trace entry per step |

### Guide resources

`poly://guide` (quickstart), `poly://guide/{section}` (heading number or title, including `http`), `poly://guide/simulate` (every step shape, field and op semantics) and `poly://guide/analyze-codes` (CNV/FLP/DCT codes, kinds and traits). They are served as MCP resources and carry no test-harness markers. `poly_guide` is not a tool.

Every response of the five core tools is `{ok, summary, findings[], data?, next[], state{workspace, model, revision, entities, instances}, errorCode?}` in `structuredContent`; every core tool publishes an output schema with its own `data` shape, and annotations match behavior. The text block is not a copy of that JSON: it carries the essentials as fixed prose lines (`ok — summary`, `workspace: <handle> model=… rev=…`, one `finding:` line each, `next:` call sketches) plus `data` flattened to `key: value` lines (export body, one line per simulate step, a witness count). This deliberately departs from the MCP SHOULD that a text block carry the serialized JSON; clients that read only text lose nothing they need to continue, except that `poly_check`'s witness is a count line in the text and full only in `structuredContent`; a dry-run edit's spliced document is in both. `structuredContent` keeps the full envelope. An inline export therefore doubles its bytes by design. An explicit unknown handle returns `WORKSPACE_NOT_FOUND` with the default handle in `state.workspace` when one exists and a `next` sketch; omitting `workspace` creates/uses the implicit default, and `name`/`path` are only accepted on its first creation. `poly_inspect` answers a path it cannot resolve with `ELEMENT_NOT_FOUND` (`data.reason` is `unknown`, `ambiguous` or `notAddressable`); `next` entries are call sketches with arguments. Arguments are validated against the tool's published `inputSchema` before the binder: an unknown name is `UNKNOWN_ARGUMENT` with the valid names, and a missing, wrong-typed or over-limit value is `INVALID_ARGUMENT` naming the argument and the expected type.

### `poly_analyze` and `poly_impact`, with a code root

`poly mcp --code-root <directory>` adds two source-analysis tools; without the option they do not exist and no source file is read. They are read-only and start no process unless the server was started with `--allow-project-eval`.

- **Arguments:** `poly_analyze` takes `path` (required), `language`, `framework`, `schema` (PL/SQL schema files), `lengthSemantics`, `references` (input assemblies), `filter` (`fact`, `kind`, `trait`, `site`, `implicitOnly`, `from`, `to`), `contracts` (`contract`, `providerPaths`, `acrossBoundary`, `boundary`), `limit` (1 to 1000, default 100, bounding findings and coverage entries), `cursor`, and `summary`. Conversion-only queries (`filter.fact:["conversion"]` or a conversion filter) return every conversion fact, including ones without a CNV0001 diagnostic. Every MCP tool uses the same camelCase parameter spelling (`language`, `framework`, `lengthSemantics`).
- **Result:** `structuredContent` is the command's JSON itself, not the envelope: `package`, `producer`, `summary`, `findings` (this page; `conversions` when filtered to conversions), `diagnostics`, `coverage` (`complete`, totals and coverage summary on every page, with `entries` paged at most `limit` per page), plus `page {offset, count, total, entriesOffset, entriesCount, entriesTotal, nextCursor}`. The text block is the summary for the page and does not repeat the ledger entries. Nothing is hidden.
- **Paging:** pass `page.nextCursor` as `cursor` with the same other arguments until it is null. Each call reads the files again; a cursor from another query, or from before the source changed, is `INVALID_ARGUMENT`, so a page never skips or repeats a finding or ledger entry.
- **Refusals** are the envelope with `isError`: `PATH_REFUSED` for a path that leads out of the root after every symbolic link is followed (also a link or schema file found in a listed directory) and for a `.csproj` unless the server was started with `--allow-project-eval`; `INVALID_ARGUMENT` for anything else. `--allow-project-eval` evaluates a `.csproj` inside the root with MSBuild, which runs that project's build targets and imports, including `Directory.Build.props`/`Directory.Build.targets` above the root and referenced projects outside it (so it can run the project's build logic) and resolves project references, `ImplicitUsings`, `DefineConstants` and `Nullable`; its `Compile` items are refused when they lead outside the root, its `Analyzer` and `AdditionalFiles` items that lead outside the root are skipped and recorded in the coverage ledger (`source-generator` or `additional-file`, code `outside-root`), and source-generator assemblies inside the root can run in the server process. `framework` chooses one target framework of a multi-targeted project. Without `--allow-project-eval`, a `Using` item in a project file above the root is not read, so such a package can be less complete than the command finds it; with the flag MSBuild imports it.
- **Annotation:** without `--allow-project-eval` both tools are published read-only and idempotent; with it they are marked non-read-only, non-idempotent and open-world because project build logic can run.
- **Untrusted data:** file names, types, members and constants are copied from the source. The root is a boundary for paths, not for a process that can change files in it while a call runs, nor for MSBuild evaluation or source generators started by `--allow-project-eval`.

### `poly_analyze`

`poly_analyze` lists every analysis finding in source code: implicit lossy/cross-family conversion diagnostics (`CNV0001`), failure-path findings (`FLP...`) and data-contract findings (`DCT...`), with their `diagnostics` projection in the same count and order. Filters are attributes of a finding: `fact`, `kind`, `trait`, `site`, `implicitOnly`, `from` and `to`; conversion filters select conversions only. Conversion-only queries list every conversion fact (not only CNV0001). Contract and boundary inputs live under `contracts`; map schemas and analysis codes/traits are in `poly://guide/analyze-codes`. The result is the `poly analyze` JSON with `page`; refusals and paging follow the rules above, and when a source document fails on unresolved namespaces or types the coverage ledger pools its construct gaps into one `UnresolvedReferences` entry with a count and an example.

The host answers the tools (`PolyMcpHost.RunAsync(analyze:, impact:, allowProjectEvaluation:)`, `AnalyzeRequest` → `AnalyzeAnswer`, `ImpactRequest` → `ImpactAnswer`); `Poly.Mcp` references no front end and checks no path.

### `poly_impact`

`poly_impact` is the symbol-impact tool an agent should use instead of grep/rg whenever it asks where a C# symbol is declared, who calls or uses or writes it, which tests reference it, or what changing it affects. It takes `symbol` (name, qualified `Type.Member` or signature `Type.Member(int)`), `path` (`.slnx`, `.csproj`, directory or `.cs` file relative to the code root; defaults to the root), `sites` (`all`, `callers` or `writes`; filters `references`/`projects` while `callers` and `writes` arrays stay populated), `includeTests` (default true; false skips test projects, reports `tests: {skipped:true}` and partial coverage), and optional `framework` and `references` (input assemblies). It is the same query as `poly refs` and returns the command's JSON in `structuredContent` (not the envelope): `query`, `symbol`, `symbolKind`, `status` (`resolved`, `ambiguous`, `notFound` or `unresolved`), `reason`, `mode`, `root`, `scope`, `declaration`, `references` (full detail including `sourceLine`), `projects` (references grouped by project → file → enclosing member), `callers`, `writes`, `tests` (or `{skipped:true}`), `declaringProject`, `dependentProjects`, `candidates` and `coverage {complete, entries}`. An ambiguous, missing or unbound name returns candidates and the searched scope instead of guessing; the text block is compact (`file:line`, kind, enclosing member, trimmed source line). The workspace loads one compilation per project, searches the full dependent closure of the declaring project (accessibility only filters `dependentProjects`, which always includes any project with a hit), prefilters files by text before binding, and reuses the loaded graph and workspace state across calls in the long-running server; a file, project-import or directory change invalidates and reloads it. Nothing is written, and a path outside the code root is refused (`PATH_REFUSED`); a `.csproj` is parsed as XML (no build logic) unless the server was started with `--allow-project-eval`. File names, types and members in the result are untrusted source data. Errors are the envelope with `PATH_REFUSED` or `INVALID_ARGUMENT`.

The legacy 30-tool v1 surface was removed. Its operation adapters remain internal to `PolySurfaceTools` (they are not registered as MCP tools). The historical A/B is the `Poly MCP agent surface implementation.md` note in `../reports/`.

## Workspaces

The first stateful call creates a process-local implicit default workspace (a GUID handle returned in `state.workspace`). `poly_define` replaces the model, clears runtime instances, and bumps the revision; on that first call `name` names a single-document workspace's domain and `path` opens a directory of `*.poly` documents as a multi-domain workspace (the files name their domains, so `name` and `path` cannot be combined). In a multi-document workspace `poly_inspect` and `poly_check` cover every document (the overview's `data.domains` lists each domain and its top-level counts/entity names aggregate all domains); `poly_export` and `poly_check(expression:...)` target one model and are refused with a clear error. Sessions are owned by the server (idle eviction; closing is not an agent task) and their temp files are deleted on removal; an exported project directory stays. Sessions are scratch; `poly_export(format:"dsl")` is how a model is kept.

## Authoring

One path: write the whole domain as one `.poly` document and call `poly_define`. Constraints and relationships are part of that document; there is no incremental element API. A rejected document changes nothing and returns findings with severity, code, element path, and message.

The guide is served as resources: `poly://guide` is a short quickstart, `poly://guide/{section}` returns one section of [`Docs/poly-dsl-guide.md`](Docs/poly-dsl-guide.md), `poly://guide/simulate` is the step reference and `poly://guide/analyze-codes` lists CNV/FLP/DCT codes and traits. The guide is the product-true syntax reference.

## Interop Artifacts

Read-only exports hand the analyzed domain to other toolchains without re-deriving it:

- **`export_domain_to_csharp`** is folded into `poly_export(format:"csharp")` — the lowered C# model. It names the HTTP host and DbContext it leaves out; `format:"project"` writes those.
- **JSON Schema** (`format:"json-schema"`) — `$defs` per entity/value type/enum, with range, length, pattern, equality, default, and enum constraints. A property is `required` unless it is `optional`, has a `default`, or is initialized by the first stage's entry effect. Term metadata projects to `title`/`description`/`x-poly-iri`; enum members to `x-poly-enum`. The IRI is deliberately not a subschema `$id` — that would rebase local `#/$defs` refs.
- **JSON-LD + RDFS** (`format:"json-ld"`) — an `@context` plus an RDFS `@graph`: `rdfs:Class` per type, `rdf:Property` with `rdfs:domain`/`rdfs:range`, enum members typed by their class. Declared IRIs win; untagged elements get stable `urn:poly:` IRIs.
- **SHACL** (`format:"shacl"`) — `sh:NodeShape` per entity/value type with `sh:targetClass`, `sh:closed`, and `sh:PropertyShape` per property/navigation. Range/length/pattern map to SHACL keywords; `equals` is a one-value `sh:in` list; `unique` is a context-defined `x-poly-unique`. A default is one typed `x-poly-default` literal of the property's datatype (an enum member as its IRI), and a runtime default (`Now`) is omitted: no static artifact can name it.
- **Markdown** (`format:"markdown"`) and **HTML** (`format:"html"`) — the same facts for a human.

All are pure projections over `Domain` under `src/Poly.DomainModeling/Queries/`.

## Term Metadata

`iri`, `label`, `description`, and (on enum members) `term` are **core** annotations, not a vendor pack. They attach to entity/enum headers, property tails, and enum members, round-trip through `poly_export(format:"dsl")`, and are read in code through `TermFacets.Read(...)` / `TermMetadata` (`src/Poly.DomainModeling/Ontology/TermMetadata.cs`). The parser accepts exactly one non-empty string argument — `iri` must be an absolute `http(s)` or `urn` IRI — and fails closed on anything else.

```poly
Color: enum iri("https://example.com/Color") {
  Red iri("https://example.com/Color/Red") term("red"),
  Green,
}
```

## Simulation

`poly_simulate` takes steps as a JSON array:

```json
[
  {"op":"create","entity":"Product","properties":{"Total":42},"as":"p"},
  {"op":"invoke","instanceId":"p","action":"Submit"},
  {"op":"get","instanceId":"p"}
]
```

`as` aliases a created instance, or the instance an invoked `-> Entity` action returned, for later steps. Each step is atomic; a guard-blocked invoke is a failed step, not a failed call, and earlier steps stay committed. `reset:true` starts from a clean instance state. No mid-run property writes: a scenario cannot repair data the model forbids.

## Honesty

- `poly_define` writes the model; a rejected document changes nothing.
- `poly_check` with `select` naming an action also returns `data.witness` — the analyzer's per-stage preconditions, narrowed ranges and postconditions (omitted when none were published; the verdict is unchanged).
- `poly_check` reports `proven` only when it has no error findings and every write was verified against its constraints; `unknown` while any write is unverified, when the request is not modelled (argument-specific proofs), or when the model is empty.
- `poly_export` fails closed when an exporter returns no artifact.
- Only `poly_export(format:"project")` emits host files, and only an HTTP host the document asks for with `uses http`. Checking, simulating and the other formats use the model-only catalog.
- `poly_inspect`/`poly_check` are read-only and idempotent. `poly_export` never changes the model but is annotated destructive and idempotent, because a project export replaces and removes files an earlier one wrote. `poly_define`/`poly_simulate` are destructive and not idempotent; `openWorldHint` is false on every core tool.
- Tool annotations, output schemas, and structured content are on every tool (structured = the full envelope; text = essentials plus flattened data); unknown arguments fail with the valid names.

## Harness Runtime

`PolyMcpHost.cs` composes the server through the host's DI container:

- **Store:** `ISessionStore` is a singleton (`McpSessionStore`). Sessions are in memory only; a restart loses them. Each session has its own lock.
- **Eviction:** sessions idle longer than `Mcp:Sessions:IdleTimeout` (default 8h) are removed by `SessionEvictionService`; `SweepInterval` (default 15m) controls the sweep. Set `IdleTimeout` to zero to disable eviction.
- **Boundary:** one `AddCallToolFilter` validates the raw argument bag against the tool's published `inputSchema` (`UNKNOWN_ARGUMENT`, `INVALID_ARGUMENT`); another catches uncaught exceptions (as the advertised envelope: a binder failure is `INVALID_ARGUMENT`, every other exception `INTERNAL_ERROR`); the innermost, `EnvelopeTextFilter`, replaces the text block with the prose projection of the structured envelope. All keep the `PolyResponse` envelope.
- **Transport:** stdio; session identity is the workspace handle, not an HTTP header.

See the `Poly MCP agent surface design.md` note in `../reports/` for the rationale and the gate results.
