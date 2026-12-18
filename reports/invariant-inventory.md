# Invariant inventory: Poly.Tests (#1133)

Measured on `47fb2f23c`. An **invariant** is a property of internal state or of a production table that must always hold; a **behavior** is an observable outcome at a public boundary (a return value, an emitted artifact, a diagnostic, a rejected input). Behavior stays tested. An invariant moves into production when a guard can enforce the *same* invariant where the state is built, and a remaining behavior test still runs that code.

## Method

1. Every `[Test]` method (8,173) was classified by its body, with same-file helpers expanded two levels. A test that reaches a public boundary (DSL text, parse, analyze, lower, emit, print, simulate, run, a diagnostic or an expected throw) is behavior. That leaves 681 candidates.
2. The candidates, every test that enumerates an enum or the assembly's types, and every test that reflects into non-public members were read by hand.
3. Almost all candidates assert the return values of a component's own API (interval arithmetic, CLR introspection, `ValueStack`, `NodeMetadataStore`, `ActionScope` rollback, `DomainResult`). That is behavior at that component's boundary, so it stays.

The rule for "a guard enforces the same invariant" is a whole-table check that runs once, in an explicit static constructor, so it fires before the type's first use in any process. A lazy `_ => throw` default does not qualify, because it fires only for the member a test happens to touch.

## Counts per folder

"Moved" means the test was removed in this change and its invariant is now a production guard.

| folder | tests | invariant-only | mixed | moved |
|---|---|---|---|---|
| DomainModeling | 4,553 | 6 | 3 | 1 |
| Interpretation | 2,042 | 5 | 0 | 0 |
| Mcp | 543 | 2 | 0 | 0 |
| Introspection | 339 | 4 | 0 | 0 |
| Grammar | 287 | 3 | 0 | 3 |
| Polyc | 127 | 0 | 0 | 0 |
| Runtime | 97 | 0 | 0 | 0 |
| Integration | 53 | 0 | 0 | 0 |
| Docs | 43 | 0 | 0 | 0 |
| Quality | 28 | 0 | 0 | 0 |
| Syntax | 23 | 0 | 0 | 0 |
| Analysis | 21 | 0 | 0 | 0 |
| Style | 15 | 7 | 0 | 0 |
| (root) `TestRunLimitsTests` | 2 | 0 | 0 | 0 |
| **total** | **8,173** | **27** | **3** | **4** |

The suite is overwhelmingly behavior tests: 27 of 8,173 (0.3%) are invariant-only. Shrinking it is a duplication problem (#965, #1133), not an invariants-in-tests problem.

## Moved to production in this change

| test (removed) | guard | behavior test that runs the guarded code |
|---|---|---|
| `Grammar/GrammarChangeProtocolTests.cs:59` `EveryDslTokenKind_HasCanonicalText_OrIsValueBearing` | `Poly/DomainModeling/Language/DslGrammar.cs`, static constructor | `GrammarChangeProtocolTests.EveryCanonicalText_IsTheTokenizerInverse` |
| `Grammar/GrammarChangeProtocolTests.cs:120` `EveryCanonicalText_IsUnique` | same | same |
| `Grammar/GrammarChangeProtocolTests.cs:145` `EveryValueBearingKind_HasNoCanonicalText` | same | same |
| `DomainModeling/Lowering/FailureTypingTests.cs:122` `FailureKindOf_IsTotalOverEveryCheckKind` | `Poly/DomainModeling/Lowering/ConstraintCheckWriter.cs`, static constructor (also covers `CategoryRank`, which no test checked) | `FailureTypingTests.FailureSpec_PerKind_HasTheFailureKindAndNoGuard` |

## Invariant-only, kept as tests

These hold for types or source files, not for runtime state. A production guard would have to scan the assembly with reflection at startup in the shipped compiler. That costs startup time, works against trimming, and `System.Reflection` is banned in `Poly.AbstractSyntax`, `Poly.Introspection` and `src/Poly.Interpretation/Analysis` (`Style/ArchitectureBoundaryTests`). A build-time check is the right home: these tests, or a Roslyn analyzer later.

| test | invariant | where a guard would belong |
|---|---|---|
| `DomainModeling/Dispatch/EffectDispatchTotalityTests.cs:18` `EveryConcreteEffect_HasARouteArm` | every concrete `Effect` has a route arm | `Poly/DomainModeling/Dispatch/EffectDispatch.cs` `Route` (assembly scan) |
| `DomainModeling/Analysis/ConstraintKindRegistryTests.cs:27` `EveryConcreteConstraintType_IsRegistered` | every concrete `Constraint` is registered | `ConstraintKinds.All` (assembly scan) |
| `DomainModeling/Lowering/ConstraintWriterCoverageTests.cs:14` `EveryConstraintRecord_HasWriterKindOrDocumentedException` | every constraint record has a writer row | `ConstraintCheckWriter.CoverageByConstraint` (needs the record list) |
| `DomainModeling/Parsing/TokenShapeTests.cs:31` `NoProductionTokenCarriesAString` | no token struct holds a string | type layout (assembly scan) |
| `DomainModeling/Parsing/TokenShapeTests.cs:38` `..._AllowListHasNoStaleEntry` | the test's allow-list is current | test data |
| `Interpretation/NodeFactsTotalityTests.cs:25` `EveryConcreteNodeType_HasAFact` | every concrete `Node` has a `NodeFacts` row | `NodeFacts.All` (assembly scan) |
| `Interpretation/SemanticDispatchTotalityTests.cs:64` `EverySemanticDispatchSite_DecidesEveryKind` | every dispatch site decides every AbstractSyntax kind | source scan; no runtime home |
| `Interpretation/PrintedSubsetVmTests.cs:50` `EveryCompileRejectKind_HasPrintForm` | the test's print-form table covers the reject set | test data |
| `Interpretation/LoweredTreeOperandCoverageTests.cs:451` `EveryNodeFactsKind_IsClassified` | the test's classification covers every kind | test data |
| `Interpretation/LoweredTreeOperandCoverageTests.cs:587` `GapLedger_RowsAreSortedAndUnique` | the gap ledger is sorted and unique | `Poly.Tests/TestHelpers/OperandGapLedger.cs`, at construction (test helper) |
| `Mcp/SurfaceRegistrationTests.cs:13` `OnlyPolySurfaceTools_IsMcpServerToolType_...` | one MCP tool type | assembly scan |
| `Mcp/SurfaceRegistrationTests.cs:33` `NoHandMaintainedAllowList_Remains` | no hand-kept allow-list | source scan |
| `Introspection/PrimitiveVocabularyTests.cs:14,32,39,48` (4 tests) | deleted types stay deleted; a shorthand stays internal | type and source scans |
| `Style/ArchitectureBoundaryTests.cs` (3) | meaning layers name no reflection or CLR type fact | source and IL scans |
| `Style/AssertionStyleTests.cs` (1) | no banned assertion forms | source scan |
| `Style/InitialStageAccessorTests.cs:33` (1) | initial-stage reads go through the accessor | source scan; the 8 other tests in the class check the scanner and the accessor's behavior |
| `Style/StringConventionOwnershipTests.cs` (2) | a string convention has one owner | source scan |

## Mixed: kept, nothing trimmed

In each of these the invariant part is a completeness check on the test's own expected-value list, which the behavior part needs. It is not a production invariant.

| test | behavior | invariant part |
|---|---|---|
| `DomainModeling/Analysis/DomainTypeModelTests.cs:333` `OperatorTable_MapsEverySyntaxToExactlyOneOperatorKind` | each syntax maps to its exact kind | the case list plus platform-only kinds equal the enum |
| `DomainModeling/Analysis/VerificationSummaryTests.cs:512` `EveryUnverifiedReason_HasAnExplicitRank` | the ranks order the reasons | the ladder equals the enum |
| `DomainModeling/Analysis/OperatorLookupTests.cs:408` `EveryOperatorKind_IsClassifiedForArity` | `GetOperator` answers every kind without throwing | arity totality (`OperatorShape.ArityOf` already throws lazily; a type-init guard there would let this test focus on `GetOperator`) |

## Not invariants (checked and cleared)

- **Public contract pins** (`Runtime/DomainResultTests` sealed records, no setters, kind order and values; `Runtime/DomainFailureStatusTests`; `Runtime/StoragePortContractTests.IStoragePort_DeclaresAtomicTryReserve`; `Runtime/PolicyEvaluatorContractTests`): these state the shape of the public `Poly.Runtime` package, which is behavior at the package boundary.
- **Data-structure API tests** (`Interpretation/ValueStackTests`, `HeapBoundsTests`, `HeapLifetimeTests`, `Syntax/Analysis/NodeMetadataStoreTests`, `Runtime/ActionScopeTests`): every assertion reads back through the public API.
- **Reflection over generated assemblies** (the many `Lowering`/`Compile` hits for `BindingFlags.NonPublic`): they inspect emitted C#, which is an artifact, so behavior.
- **`Interpretation/VmTreeInvariantTests`**: it checks compiled VM output, so behavior despite the name.

## Analyzer rules

`CA1510`–`CA1513` are `warning` in the root `.editorconfig`. The solution raised four hits, all `CA1510`: `Poly.Runtime/PolicyRequest.cs` (3) and `src/Poly.Interpretation/Vm/Abi/AbiEmitter.cs` (1). Each was fixed with `ArgumentNullException.ThrowIfNull`. The custom whitespace messages in `PolicyRequest` are kept, because they are public behavior. The repo's 118 other explicit throws carry custom messages, which these rules do not flag.
