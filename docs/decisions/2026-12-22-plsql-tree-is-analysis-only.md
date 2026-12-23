# ADR: The PL/SQL tree is analysis-only

**Date:** 2026-12-22
**Status:** Proposed — accepted when the owner merges the change that adds it
**Related:** [`docs/CORE.md`](../CORE.md) Deps · [`2026-12-21-roslyn-is-a-front-end.md`](2026-12-21-roslyn-is-a-front-end.md) · [`2026-09-04-frozen-core-pipeline.md`](2026-09-04-frozen-core-pipeline.md)

## Context

"Which implicit conversions does this PL/SQL apply?" needs real packages read, and real packages hold constructs Poly does not
understand. `Poly.Extensions.PlSql` therefore reads tolerantly: it keeps what it understood and ledgers the rest. A tree
with holes must not become a program.

## Decision

- **PL/SQL input is for analysis only.** Nothing read from PL/SQL is compiled, simulated or generated from. This is stricter
  than the ledger rule in `AGENTS.md`, which forbids that only for what the ledger holds.
- **The module exposes no tree.** `PlSqlSyntax` and everything under `Syntax/` are internal. The reader's tree exists for the
  binder, which lowers it to Poly's own nodes for the shared conversion analysis. It is not a second product IR.
- **What is not understood is stated.** Each token is in a form, in the structure around one, or in one ledger entry. The
  reader checks this for every document, and tests check it for every fixture with each token removed in turn.
- **The target is Oracle Database 19c.** The implicit BOOLEAN conversions that 23ai adds are not modelled, and there is no
  version switch until someone needs one.
- **Dynamic SQL leaves the answer partial.** The text of `EXECUTE IMMEDIATE` and `OPEN … FOR` is unknown, so each one is a
  ledger entry and the result is incomplete, with no flag to hide it. The expressions that build the text are still analysed.

## Consequences

- `PlSqlPackageFrontEnd` is the way in. `Binding/` lowers the tree to existing AST nodes only so that the shared
  conversion pass can read their types; the nodes are never compiled or run, and hold no meaning of their own.
- Static SQL that is not read stays a ledger entry on the smallest part that holds it. `PlSqlReason.UnreadSql` lists each
  form with its code: `MERGE` (`PLSQL0202`), analytic functions (`PLSQL0203`), and `WITH`, set operators, inline views and
  the rest (`PLSQL0204`). A form leaves the list when a codebase needs it.
- A package body without its specification is no ledger entry, because every member in it is still read.
- A codebase with one `EXECUTE IMMEDIATE` never has a complete result. A gate can test the findings instead.
- Poly cannot translate or run PL/SQL through this module. Doing so needs a reader that refuses what it does not understand,
  and a decision that replaces this one.
