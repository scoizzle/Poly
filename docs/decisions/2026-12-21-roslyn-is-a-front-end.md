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

- **It supplies facts, not meaning.** Its whole output is an `IngestResult`: `ConversionFact`s (text and closed enums) and a
  `CoverageLedger`. No Roslyn symbol, node or operation leaves the module.
- **Nothing it produces is executed or generated.** It lowers to no Poly AST and feeds no artifact, so it is not a second
  interpreter and not a second route to a program's meaning. The lowered Syntax module stays the only one.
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
