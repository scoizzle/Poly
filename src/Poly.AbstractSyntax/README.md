# Poly AbstractSyntax

`Poly.AbstractSyntax` is the language-neutral AST and analysis-framework module (`src/Poly.AbstractSyntax/`). It
references `Poly.Introspection` only; no Poly project to its right is referenced.

- **AST** (`Poly.AbstractSyntax`, `Poly.AbstractSyntax.Nodes`): immutable `Node` records, identities and the fluent
  construction API (`Node.cs`, `NodeId.cs`, `NodeExtensions.cs`, `Nodes/**`).
- **Analysis** (`Poly.AbstractSyntax.Analysis`): the analysis framework (`Analyzer`, `AnalyzerBuilder`,
  `AnalysisContext`, `AnalysisResult`, metadata, diagnostics, node replacement) and the AST-backed type definitions
  (`TypeDefinitionNodeAnalyzer.cs`, `AstTypeIdentity.cs`) over the neutral `ClrTypeSystem.Shared`.

**Internal rule:** AST namespaces never reference `Poly.AbstractSyntax.Analysis` (analysis depends on AST, never the
reverse). `ModuleArchitectureTests` enforces this, the module direction, and the public-API baseline
(`PublicAPI.Shipped.txt`/`PublicAPI.Unshipped.txt`).

**Platform map:** [`docs/CORE.md`](../../docs/CORE.md) §3.1 and §3.5.
