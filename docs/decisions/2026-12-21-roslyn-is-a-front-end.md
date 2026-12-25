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
  `PostLoweringIngestion.Ingest` seam runs the binder with Poly's shared conversion metadata pass over that tree. C#'s
  conversion vocabulary comes through the shared type-system and category-rule interfaces (`CSharpConversionNames`).
  Anything the lowered tree cannot yet match to the existing walker fact is kept from the existing implementation and
  recorded as a gap in the internal gap list; unsupported constructs are explicit gaps, never silently skipped. There is
  no new public tree API.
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
- Constructs with no lowered Poly node form yet (properties, events, indexers, enums, attributes, generic
  declaration parameters, record primary constructor parameters, constructor initializers, lambdas, query/pattern/
  switch expressions, collection expressions, array creation, object/collection initializers, element access, tuples,
  compound assignments and parameter modifiers) remain in the internal gap list; their reported facts stay with the
  existing operation walker and are recorded as walker-fallback gaps until the shared analysis pass produces the same
  fact. The shared `PostLoweringIngestion.Ingest` seam is consumed directly; no local `AnalyzerBuilder` wiring remains,
  and the lowering contributes only its `RoslynBinder` stamping pass and shared `ConversionSite` map.
