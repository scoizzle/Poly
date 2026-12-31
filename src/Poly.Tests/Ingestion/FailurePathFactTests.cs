using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Tests.Ingestion;

public class FailurePathFactTests {
    private static readonly SourceSpan Span = new("src/A.cs", 3, 5, 3, 20);
    private static readonly FailureHandler DefaultHandler = new([], true, false, false, FailureHandlerOutcome.ReturnsNormally);

    private static FailurePathFact Fact(
        string language = "csharp",
        SourceSpan? span = null,
        string? member = "N.C.M",
        FailurePathKind kind = FailurePathKind.SwallowedFailure,
        string site = "csharp.catch.empty",
        string category = "csharp.swallowed-failure",
        FailureHandler? handler = null,
        FailurePropagation propagation = FailurePropagation.Swallowed,
        FailureCrossing? crossing = null,
        FailurePathTraits traits = FailurePathTraits.None,
        string code = "FLP0001",
        FailurePathSeverity severity = FailurePathSeverity.Warning,
        string? message = "message",
        FailureTransaction? transaction = null,
        int occurrence = 0) =>
        new(language, span ?? Span, member, kind, site, category, handler ?? DefaultHandler, propagation,
            crossing ?? new FailureCrossing(false), traits, code, severity, message, transaction, occurrence);

    [Test]
    public async Task FailurePathFactId_IsPinned() {
        // The id is stored outside the process, so a changed recipe orphans every stored reference.
        await Assert.That(Fact().Id).IsEqualTo("b163f7e84e3482cadea794d61c39b1a4d1ba336d337722fd6c18535df5d072b6");
    }

    [Test]
    public async Task FailurePathFactId_ExcludesCodeSeverityCategoryTraitsAndMessage() {
        var baseline = Fact();
        FailurePathFact[] changed = [
            Fact(code: "FLP9999"), Fact(severity: FailurePathSeverity.Hint), Fact(category: "csharp.other"),
            Fact(traits: FailurePathTraits.UnsoundRegion | FailurePathTraits.Interprocedural), Fact(message: null),
            Fact(message: "different message"),
        ];
        foreach (var fact in changed)
            await Assert.That(fact.Id).IsEqualTo(baseline.Id);
    }

    [Test]
    public async Task FailurePathFactId_EachIdentityPart_ChangesIt() {
        FailurePathFact[] facts = [
            Fact(),
            Fact(language: "plsql"),
            Fact(span: new SourceSpan("src/B.cs", 3, 5, 3, 20)),
            Fact(span: new SourceSpan("src/A.cs", 4, 5, 4, 20)),
            Fact(member: null),
            Fact(member: "N.C.N"),
            Fact(kind: FailurePathKind.ExceptionOriginLost),
            Fact(site: "csharp.catch.returns-normally"),
            Fact(handler: new FailureHandler(["System.Exception"], true, false, false, FailureHandlerOutcome.ReturnsNormally)),
            Fact(handler: new FailureHandler([], false, false, false, FailureHandlerOutcome.ReturnsNormally)),
            Fact(handler: new FailureHandler([], true, true, false, FailureHandlerOutcome.ReturnsNormally)),
            Fact(handler: new FailureHandler([], true, false, true, FailureHandlerOutcome.ReturnsNormally)),
            Fact(handler: new FailureHandler([], true, false, false, FailureHandlerOutcome.ReturnsValue)),
            Fact(propagation: FailurePropagation.Escapes),
            Fact(crossing: new FailureCrossing(true)),
            Fact(crossing: new FailureCrossing(false, Callee: "N.C.H")),
            Fact(crossing: new FailureCrossing(false, Boundary: "Endpoint")),
            Fact(crossing: new FailureCrossing(false, Condition: "x > 0")),
            Fact(transaction: new FailureTransaction(FailureTransactionAction.Commit)),
            Fact(transaction: new FailureTransaction(FailureTransactionAction.RollbackToSavepoint, "sp")),
            Fact(occurrence: 1),
        ];
        await Assert.That(facts.Select(static fact => fact.Id).Distinct().Count()).IsEqualTo(facts.Length);
    }

    [Test]
    public async Task IngestResult_DuplicateFindingIds_AreNumberedDeterministicallyToMatchFacts() {
        var fact = Fact();
        var package = new SourcePackage("Demo", "csharp", "/work/a", "r1",
            [new SourceDocument("src/A.cs", new string('a', 64))]);
        var failures = new[] { fact, fact };
        var findings = failures.Select(Poly.Extensions.Ingestion.AnalysisFinding.ForFailure).ToArray();
        var first = new IngestResult(package, "test@1", [], CoverageLedger.Complete,
            failures: failures, findings: findings);
        var second = new IngestResult(package, "test@1", [], CoverageLedger.Complete,
            failures: failures.Reverse(), findings: findings.Reverse());
        await Assert.That(first.Failures.Count).IsEqualTo(2);
        await Assert.That(first.Findings.Count).IsEqualTo(2);
        await Assert.That(first.Findings.Select(static finding => finding.Id).Distinct().Count()).IsEqualTo(2);
        await Assert.That(first.Findings.Select(static finding => finding.Id)
            .SequenceEqual(first.Failures.Select(static fact => fact.Id))).IsTrue();
        await Assert.That(first.Findings.Select(static finding => (finding.Id, finding.Occurrence))
            .SequenceEqual(first.Failures.Select(static fact => (fact.Id, fact.Occurrence)))).IsTrue();
        await Assert.That(second.Findings.Select(static finding => finding.Id)
            .SequenceEqual(first.Findings.Select(static finding => finding.Id))).IsTrue();
    }

    [Test]
    public async Task IngestResult_Failures_AreOrderedNumberedAndRootRevisionIndependent() {
        FailurePathFact[] found = [
            Fact("csharp", new SourceSpan("src/B.cs", 2, 1, 2, 4)),
            Fact("csharp", new SourceSpan("src/A.cs", 3, 5, 3, 20), site: "b"),
            Fact("csharp", new SourceSpan("src/A.cs", 3, 5, 3, 20), site: "a"),
            Fact("csharp", new SourceSpan("src/A.cs", 3, 5, 3, 20), site: "a"),
        ];
        var package = new SourcePackage("Demo", "csharp", "/work/a", "r1",
            [new SourceDocument("src/A.cs", new string('a', 64)), new SourceDocument("src/B.cs", new string('b', 64))]);
        var first = new IngestResult(package, "test@1", [], CoverageLedger.Complete, failures: found);
        var otherPackage = new SourcePackage("Demo", "csharp", "/other", "r2",
            [new SourceDocument("src/B.cs", new string('b', 64)), new SourceDocument("src/A.cs", new string('a', 64))]);
        var second = new IngestResult(otherPackage, "test@1", [], CoverageLedger.Complete, failures: found.Reverse());
        await Assert.That(first.Failures.Select(static fact => (fact.Span.Document, fact.Span.Line, fact.Site, fact.Occurrence)))
            .IsEquivalentTo([
                ("src/A.cs", 3, "a", 0), ("src/A.cs", 3, "a", 1), ("src/A.cs", 3, "b", 0), ("src/B.cs", 2, "csharp.catch.empty", 0),
            ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(first.Failures.Select(static fact => fact.Id).Distinct().Count()).IsEqualTo(found.Length);
        await Assert.That(second.Failures.Select(static fact => fact.Id).SequenceEqual(first.Failures.Select(static fact => fact.Id))).IsTrue();
        await Assert.That(first.Conversions).IsEmpty();
    }

    [Test]
    public async Task IngestResult_FailureOutsidePackageOrWrongLanguage_IsRefused() {
        var package = new SourcePackage("Demo", "csharp", "/work", null, [new SourceDocument("src/A.cs", new string('a', 64))]);
        await Assert.That(() => new IngestResult(package, "test@1", [], CoverageLedger.Complete, failures: [Fact(language: "plsql")]))
            .Throws<ArgumentException>();
        await Assert.That(() => new IngestResult(package, "test@1", [], CoverageLedger.Complete,
                failures: [Fact(span: new SourceSpan("src/B.cs", 1, 1, 1, 2))]))
            .Throws<ArgumentException>();
        var plsql = new SourcePackage("Demo", "plsql", "/work", null, [new SourceDocument("src/A.cs", new string('a', 64))]);
        await Assert.That(() => new IngestResult(plsql, "test@1", [], CoverageLedger.Complete, failures: [Fact()]))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task FailurePathFact_InvalidValues_AreRefused() {
        await Assert.That(() => Fact(language: " ")).Throws<ArgumentException>();
        await Assert.That(() => Fact(site: "")).Throws<ArgumentException>();
        await Assert.That(() => Fact(category: " ")).Throws<ArgumentException>();
        await Assert.That(() => Fact(code: "")).Throws<ArgumentException>();
        await Assert.That(() => Fact(member: " ")).Throws<ArgumentException>();
        await Assert.That(() => Fact(occurrence: -1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new FailurePathFact(
                "csharp", Span, null, FailurePathKind.SwallowedFailure, "site", "category", null,
                FailurePropagation.Swallowed, null, FailurePathTraits.None, "FLP0001", (FailurePathSeverity)99))
            .Throws<ArgumentException>();
        await Assert.That(() => new FailurePathFact(
            "csharp", null!, null, FailurePathKind.SwallowedFailure, "site", "category", null,
            FailurePropagation.Swallowed, null, FailurePathTraits.None, "FLP0001", FailurePathSeverity.Warning))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task FailureHandler_DefensiveCopyAndValidation() {
        var names = new List<string> { "System.InvalidOperationException" };
        var handler = new FailureHandler(names, false, false, false, FailureHandlerOutcome.ReturnsNormally);
        names.Add("System.Exception");
        names[0] = "changed";
        await Assert.That(handler.ExceptionNames.SequenceEqual(["System.InvalidOperationException"])).IsTrue();
        await Assert.That(() => new FailureHandler(null!, true, false, false, FailureHandlerOutcome.ReturnsNormally))
            .Throws<ArgumentNullException>();
        await Assert.That(() => new FailureHandler([null!], true, false, false, FailureHandlerOutcome.ReturnsNormally))
            .Throws<ArgumentException>();
        await Assert.That(() => new FailureHandler([" "], true, false, false, FailureHandlerOutcome.ReturnsNormally))
            .Throws<ArgumentException>();
        await Assert.That(new FailureHandler(["A"], true, false, false, FailureHandlerOutcome.ReturnsNormally))
            .IsEqualTo(new FailureHandler(["A"], true, false, false, FailureHandlerOutcome.ReturnsNormally));
    }

    [Test]
    public async Task FailureTransaction_RequiresActionAndNonBlankSavepoint() {
        await Assert.That(() => new FailureTransaction(FailureTransactionAction.None)).Throws<ArgumentException>();
        await Assert.That(() => new FailureTransaction(FailureTransactionAction.RollbackToSavepoint, " ")).Throws<ArgumentException>();
        await Assert.That(new FailureTransaction(FailureTransactionAction.Commit).Savepoint).IsNull();
        await Assert.That(new FailureTransaction(FailureTransactionAction.Savepoint, "sp").Savepoint).IsEqualTo("sp");
    }

    [Test]
    public async Task FailurePathMetadata_InvalidFields_AreRefused() {
        var node = new Constant(1);
        await Assert.That(() => new FailurePathMetadata(null!, FailurePathKind.SwallowedFailure, "site", "category",
                FailurePathSeverity.Warning, "FLP0001", "message", null, FailurePropagation.Swallowed, null,
                FailurePathTraits.None))
            .Throws<ArgumentNullException>();
        await Assert.That(() => new FailurePathMetadata(node, FailurePathKind.SwallowedFailure, " ", "category",
                FailurePathSeverity.Warning, "FLP0001", "message", null, FailurePropagation.Swallowed, null,
                FailurePathTraits.None))
            .Throws<ArgumentException>();
        await Assert.That(() => new FailurePathMetadata(node, FailurePathKind.SwallowedFailure, "site", "",
                FailurePathSeverity.Warning, "FLP0001", "message", null, FailurePropagation.Swallowed, null,
                FailurePathTraits.None))
            .Throws<ArgumentException>();
        await Assert.That(() => new FailurePathMetadata(node, FailurePathKind.SwallowedFailure, "site", "category",
                FailurePathSeverity.Warning, " ", "message", null, FailurePropagation.Swallowed, null,
                FailurePathTraits.None))
            .Throws<ArgumentException>();
        await Assert.That(() => new FailurePathMetadata(node, FailurePathKind.SwallowedFailure, "site", "category",
                FailurePathSeverity.Warning, "FLP0001", "", null, FailurePropagation.Swallowed, null,
                FailurePathTraits.None))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task FailurePathCatalog_FindingsExcludeClearedCandidates() {
        var node = new Constant(1);
        var cleared = new FailurePathMetadata(node, FailurePathKind.SwallowedFailure, "site", "category",
            FailurePathSeverity.Warning, "FLP0001", "message", null, FailurePropagation.Unknown, null,
            FailurePathTraits.None, FailurePathClearance.UnknownCallee);
        var finding = new FailurePathMetadata(node, FailurePathKind.SwallowedFailure, "site", "category",
            FailurePathSeverity.Warning, "FLP0001", "message", null, FailurePropagation.Swallowed, null,
            FailurePathTraits.None);
        var catalog = new FailurePathCatalogMetadata([cleared, finding]);
        await Assert.That(catalog.Candidates.Count).IsEqualTo(2);
        await Assert.That(catalog.Findings.Count).IsEqualTo(1);
        await Assert.That(catalog.Findings[0]).IsEqualTo(finding);
    }


    private static CallableFact Callable(
        string language = "csharp",
        string member = "N.C.M",
        IReadOnlyList<string>? parameters = null,
        bool alwaysRaises = false,
        bool returnsNormally = true,
        bool unknown = false,
        IReadOnlyList<string>? exceptions = null,
        IReadOnlyList<FailureTransaction>? transactions = null,
        IReadOnlyList<string>? edges = null) =>
        new(language, member, parameters ?? [], alwaysRaises, returnsNormally, unknown,
            exceptions ?? [], transactions ?? [], edges ?? []);

    [Test]
    public async Task CallableFact_IdentityIsStableAndSignatureAware() {
        var baseline = Callable();
        await Assert.That(baseline.Id).IsEqualTo(Callable().Id);
        await Assert.That(baseline.Id).IsEqualTo(new FailureCallable("csharp", "N.C.M", []).Id);
        await Assert.That(baseline.Signature).IsEqualTo("N.C.M()");
        CallableFact[] changed = [
            Callable(language: "plsql"),
            Callable(member: "N.C.N"),
            Callable(parameters: ["int"]),
            Callable(parameters: ["int", "string"]),
            Callable(parameters: ["long"]),
        ];
        await Assert.That(changed.Select(static fact => fact.Id).Distinct().Count()).IsEqualTo(changed.Length);
        await Assert.That(changed.All(fact => fact.Id != baseline.Id)).IsTrue();
    }

    [Test]
    public async Task CallableFact_IdAndOrder_ExcludeRootRevisionAndDiscoveryOrder() {
        CallableFact[] found = [
            Callable(member: "N.C.B", parameters: ["int"]),
            Callable(member: "N.C.A", parameters: ["string"]),
            Callable(member: "N.C.A", parameters: []),
        ];
        var package = new SourcePackage("Demo", "csharp", "/work/a", "r1", [new SourceDocument("src/A.cs", new string('a', 64))]);
        var other = new SourcePackage("Demo", "csharp", "/other", "r2", [new SourceDocument("src/A.cs", new string('b', 64))]);
        var first = new IngestResult(package, "test@1", [], CoverageLedger.Complete, callables: found);
        var second = new IngestResult(other, "test@1", [], CoverageLedger.Complete, callables: found.Reverse());
        await Assert.That(first.Callables.Select(static item => (item.Member, string.Join(",", item.ParameterTypes)))
            .SequenceEqual([("N.C.A", ""), ("N.C.A", "string"), ("N.C.B", "int")])).IsTrue();
        await Assert.That(second.Callables.Select(static item => item.Id).SequenceEqual(first.Callables.Select(static item => item.Id))).IsTrue();
    }

    [Test]
    public async Task CallableFact_ValidationRefusesBlankValuesWrongLanguageAndDuplicates() {
        await Assert.That(() => Callable(language: " ")).Throws<ArgumentException>();
        await Assert.That(() => Callable(member: " ")).Throws<ArgumentException>();
        await Assert.That(() => Callable(parameters: [""])).Throws<ArgumentException>();
        await Assert.That(() => Callable(exceptions: [" "])).Throws<ArgumentException>();
        var package = new SourcePackage("Demo", "csharp", "/work", null, [new SourceDocument("src/A.cs", new string('a', 64))]);
        await Assert.That(() => new IngestResult(package, "test@1", [], CoverageLedger.Complete, callables: [Callable(language: "plsql")]))
            .Throws<ArgumentException>();
        await Assert.That(() => new IngestResult(package, "test@1", [], CoverageLedger.Complete, callables: [Callable(), Callable()]))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task CallableFact_CopiesListsAndCarriesSummaryFields() {
        var exceptions = new List<string> { "System.Exception" };
        var transactions = new List<FailureTransaction> { new(FailureTransactionAction.Commit) };
        var edges = new List<string> { "callee-id" };
        var fact = Callable(alwaysRaises: false, returnsNormally: false, unknown: true, exceptions: exceptions,
            transactions: transactions, edges: edges);
        exceptions.Add("Other");
        transactions.Add(new FailureTransaction(FailureTransactionAction.Rollback));
        edges.Add("other");
        await Assert.That(fact.ExceptionNames.SequenceEqual(["System.Exception"])).IsTrue();
        await Assert.That(fact.Transactions.Count).IsEqualTo(1);
        await Assert.That(fact.CallEdges.SequenceEqual(["callee-id"])).IsTrue();
        await Assert.That(fact.Unknown).IsTrue();
        await Assert.That(fact.AlwaysRaises).IsFalse();
        await Assert.That(fact.ReturnsNormally).IsFalse();
    }
}
