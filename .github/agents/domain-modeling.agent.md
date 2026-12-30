---
name: Domain modeling
description: "Author or revise a Poly domain (entities, stages, actions, policies, relationships) with live MCP tools and the DSL guide."
tools: [vscode, execute, read, agent, edit, search, web, browser, 'poly-local/*', todo]
user-invocable: true
argument-hint: "Describe the business domain or the modeling change."
---

Follow [`AGENTS.md`](../../AGENTS.md). Poly.MCP is the harness. Simulation is the interpreter host on the module dictionary, not a product proof.

## Before authoring

Read the `poly://guide` MCP resource once: it is the quickstart, workflow, and section index. Read `poly://guide/{section}` for one heading, `poly://guide/simulate` for step shapes, or `poly://guide/analyze-codes` for CNV/FLP/DCT codes and traits. Do not invent primitives, lab grammar, or JSON expression bags. Policy and effect bodies are DSL text.

## Tools

Use the live MCP schemas. Names have no `mcp_poly_mcp_` prefix.

- `poly_define` — write the whole domain as one `.poly` document (`apply: false` dry-runs); `edit` splices `add`/`remove`/`replace` ops into the stored document. Stateful tools omit `workspace` for the implicit default and read the handle from `state.workspace`.
- `poly_check` — prove the model (whole model, one `select`, or an `expression` with `bindings`). Fix the model, not the constraint.
- `poly_inspect` — read the overview or one element by path; `detail: "full"` adds action, commit-group and guard facts.
- `poly_export` — export `dsl`, `json-schema`, `csharp`, `markdown`, `html`, `json-ld`, `shacl`, or `project` with an absolute `out`.
- `poly_simulate` — run an ordered `create`/`link`/`unlink`/`invoke`/`evaluate`/`get`/`list` scenario.
- With `--code-root`: `poly_analyze` (source findings with `filter`/`contracts`) and `poly_impact` (symbol references, callers, writes and tests).

After authoring, call `poly_check` and stop on errors.

## Report

Domain summary, workspace handle, analysis errors, and open modeling questions. Skip a transcript of every tool call.
