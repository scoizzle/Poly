# ADR: Roslyn is a front end

**Date:** 2026-12-21
**Status:** Proposed — accepted when the owner merges the change that adds it
**Related:** [`docs/CORE.md`](../CORE.md) Deps · [`2026-09-04-frozen-core-pipeline.md`](2026-09-04-frozen-core-pipeline.md)

## Context

"Which conversions does this package apply?" needs the binding of every expression in real C# source. Poly's own C# reader
accepts only what its VM executes, so it cannot read an arbitrary package. The C# compiler can.

## Decision

`Poly.Extensions.CSharp.Roslyn` holds `RoslynCSharpFrontEnd`, an `ISourcePackageFrontEnd`. It is the only module that
references `Microsoft.CodeAnalysis`, and only `poly` and the tests reference it.

- **Its public output is facts and coverage, not meaning.** Its whole public output is an `IngestResult`: `ConversionFact`s
  (text and closed enums) and a `CoverageLedger`. No Roslyn symbol, node or operation leaves the module.
- **It lowers internally to Poly's AST for analysis only.** Each document is lowered to the existing `Poly.AbstractSyntax`
  `Node` tree (an internal extension node only where C# has no existing form), and the shared
  `PostLoweringIngestion.IngestPackage` seam runs each document's contributed `RoslynBinder` with Poly's shared
  conversion, failure-path and boundary passes over the package's document trees, with shared resolved-type,
  resolved-member, constant and conversion metadata and one cross-document failure-path resolution. C#'s conversion
  vocabulary comes through the shared type-system and category-rule interfaces (`CSharpConversionNames`). The lowered
  tree plus the shared seam is the only source of published facts and findings: no parallel walker, local
  `AnalyzerBuilder` wiring or C#-private analysis pass remains. Constructs the tree cannot yet represent and nodes with
  no site are recorded as explicit gaps in the internal gap list (copied to the coverage ledger) and publish no facts;
  they are never silently skipped. The shared seam's per-document result is the Ingestion-to-front-end contract used
  for cross-document failure resolution and conformance tests; there is no new public tree API on the Roslyn module.
- **Nothing it produces is executed or generated.** The internal tree feeds no artifact and is not compiled or run, so it
  is not a second interpreter and not a second route to a program's meaning. The lowered Syntax module stays the only
  executable one.
- **It states what it did not cover.** Every `OperationKind` is walked or excluded by name, and a test fails when a new
  compiler adds one. An excluded construct that occurs, an error and an unread input are ledger entries.
- **It shares Poly's vocabulary.** `CSharpConversionNames` owns the category names and the numeric traits for both this
  module and Poly's own analysis, and a test compares the two over every numeric pair.
- **It is replaceable.** Callers see only the interface, so another binder can take its place without a caller changing.

## Consequences

- `poly` ships Roslyn's assemblies, for `poly conversions` alone. The owner accepted this as temporary: the command sees only
  `ISourcePackageFrontEnd`, so replacing the front end removes them. `AuthoringLoopTests` checks that a live `poly mcp` loads
  none of them.
- A source generator's output is not seen unless the host passes it as a document; the missing half of a partial member is
  an error in the ledger.
- Where Roslyn has no public operation for a construct (pointer indirection, `fixed`), the
  construct is a ledger entry even when no conversion is possible there.
- A conversion the compiler applies without stating it in its public API is reported only where the operation tree implies
  it: the boxing of a value receiver is, `using` to `IDisposable` and the receiver of a type parameter's member are not.
- Every published fact comes from the shared post-lowering seam over the lowered tree: conversions (literals, reference
  and boxing, lambdas, constructor initializers, conditional access, `is`/`is not` patterns, switch expressions,
  collection expressions, tuples, deconstruction, compound assignments, increments, interpolated strings, query clauses,
  attributes, local functions and the bodies of `foreach`, `try`, `switch`, `using`, `lock` and operators), failure
  paths, findings, callables and boundary candidates. Constructs the lowering cannot yet represent and nodes with no
  site are explicit gaps in the internal gap list and publish no facts. The narrow operation walk still records excluded
  operation kinds, invalid conversion operations and error-typed conversion sites in the public coverage ledger, and
  counts members; it publishes no conversion fact. `PostLoweringIngestion.IngestPackage` is that seam; the module has no
  local `AnalyzerBuilder` wiring.
