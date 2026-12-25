using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Extensions.PlSql.Binding;
using Poly.Extensions.PlSql.Schema;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Tests.Ingestion;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.PlSql;

/// <summary>PL/SQL handler and transaction failure-path rules over the shared analysis pass.</summary>
public sealed class PlSqlFailurePathTests {
    private static string RepoRoot() {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent) {
            if (File.Exists(Path.Combine(directory.FullName, "Poly.slnx")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("Poly.slnx is not above the test output.");
    }

    private static IngestResult Read(string source) => PlSqlSourcePackage.Read(source);

    private static string Describe(FailurePathFact fact) {
        var handler = fact.Handler is null
            ? "none"
            : $"[{string.Join(",", fact.Handler.ExceptionNames)}]|all={fact.Handler.CatchesAll}|filter={fact.Handler.HasFilter}|empty={fact.Handler.BodyEmpty}|out={fact.Handler.Outcome}";
        var transaction = fact.Transaction is null
            ? "none"
            : $"{fact.Transaction.Action}:{fact.Transaction.Savepoint ?? "none"}";
        return $"{fact.Span.Line}:{fact.Span.Column}-{fact.Span.EndLine}:{fact.Span.EndColumn} {fact.Member} {fact.Kind}/{fact.Site}/{fact.Severity}/{fact.Category}/{fact.Propagation} handler={handler} tx={transaction}";
    }

    private static (FailurePathCatalogMetadata Catalog, AnalysisResult Analysis) AnalyzeTree(string source) {
        var set = PlSqlSourceSet.Read([("a.sql", source)]);
        var schema = SchemaCatalog.Read([], OracleLengthSemantics.Byte, CancellationToken.None);
        var lowered = PlSqlLowering.Lower(set, schema, OracleLengthSemantics.Byte, CancellationToken.None);
        var analysis = SharedPackageAnalysis.Analyze(
            lowered.Root, OracleTypeSystem.Shared, new PlSqlBinder(lowered.Types, lowered.Members));
        return (analysis.GetModuleMetadata<FailurePathCatalogMetadata>()!, analysis);
    }

    // ── S5: PL/SQL handler rules ──

    [Test]
    public async Task OthersThenNull_IsOthersNullWarning() {
        var result = Read("""
            CREATE PROCEDURE p IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN NULL;
            END;
            /
            """);
        var failure = result.Failures.Single();
        await Assert.That(failure.Kind).IsEqualTo(FailurePathKind.SwallowedFailure);
        await Assert.That(failure.Site).IsEqualTo("plsql.handler.others-null");
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(failure.Category).IsEqualTo("plsql.handler");
        await Assert.That(failure.Propagation).IsEqualTo(FailurePropagation.Swallowed);
        await Assert.That(failure.Member).IsEqualTo("P");
        await Assert.That(failure.Handler!.CatchesAll).IsTrue();
        await Assert.That(failure.Handler!.BodyEmpty).IsTrue();
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ReturnsNormally);
        await Assert.That(failure.Handler!.ExceptionNames.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("RETURN;", FailureHandlerOutcome.ReturnsNormally)]
    [Arguments("x := 1;", FailureHandlerOutcome.ReturnsNormally)]
    [Arguments("dbms_output.put_line('x');", FailureHandlerOutcome.ReturnsNormally)]
    public async Task OthersThenNormalCompletion_IsNoReraiseWarning(string statement, FailureHandlerOutcome outcome) {
        var result = Read($"""
            CREATE PROCEDURE p IS
              x NUMBER;
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN {statement}
            END;
            /
            """);
        var failure = result.Failures.Single();
        await Assert.That(failure.Site).IsEqualTo("plsql.handler.no-reraise");
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(failure.Handler!.CatchesAll).IsTrue();
        await Assert.That(failure.Handler!.BodyEmpty).IsFalse();
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(outcome);
        await Assert.That(failure.Handler!.ExceptionNames.Count).IsEqualTo(0);
    }

    [Test]
    public async Task OthersThenReturnValue_IsReturnsValueNoReraiseWarning() {
        var result = Read("""
            CREATE FUNCTION f RETURN BOOLEAN IS
            BEGIN
              RETURN TRUE;
            EXCEPTION
              WHEN OTHERS THEN RETURN FALSE;
            END;
            /
            """);
        var failure = result.Failures.Single();
        await Assert.That(failure.Site).IsEqualTo("plsql.handler.no-reraise");
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ReturnsValue);
        await Assert.That(failure.Member).IsEqualTo("F");
    }

    [Test]
    [Arguments("NULL;", true, FailureHandlerOutcome.ReturnsNormally)]
    [Arguments("RETURN;", false, FailureHandlerOutcome.ReturnsNormally)]
    public async Task NamedHandler_IsHintAndKeepsExceptionName(string statement, bool bodyEmpty, FailureHandlerOutcome outcome) {
        var result = Read($"""
            CREATE PROCEDURE p IS
              e1 EXCEPTION;
            BEGIN
              NULL;
            EXCEPTION
              WHEN e1 THEN {statement}
            END;
            /
            """);
        var failure = result.Failures.Single();
        await Assert.That(failure.Site).IsEqualTo(bodyEmpty ? "plsql.handler.empty-handler" : "plsql.handler.no-reraise");
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Hint);
        await Assert.That(failure.Category).IsEqualTo("plsql.handler");
        await Assert.That(failure.Handler!.CatchesAll).IsFalse();
        await Assert.That(failure.Handler!.BodyEmpty).IsEqualTo(bodyEmpty);
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(outcome);
        await Assert.That(failure.Handler!.ExceptionNames.SequenceEqual(["E1"])).IsTrue();
    }

    [Test]
    public async Task WhenOrList_KeepsSourceOrderAndIsNamed() {
        var result = Read("""
            CREATE PROCEDURE p IS
              e1 EXCEPTION;
              e2 EXCEPTION;
            BEGIN
              NULL;
            EXCEPTION
              WHEN e2 OR e1 THEN NULL;
            END;
            /
            """);
        var failure = result.Failures.Single();
        await Assert.That(failure.Site).IsEqualTo("plsql.handler.empty-handler");
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Hint);
        await Assert.That(failure.Handler!.CatchesAll).IsFalse();
        await Assert.That(failure.Handler!.ExceptionNames.SequenceEqual(["E2", "E1"])).IsTrue();
    }

    [Test]
    public async Task BareRaise_IsReRaisesAndNoFinding() {
        var result = Read("""
            CREATE PROCEDURE p IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN RAISE;
            END;
            /
            """);
        await Assert.That(result.Failures).IsEmpty();
    }

    [Test]
    public async Task NamedRaise_IsReplacementAndNoSwallowFinding() {
        var result = Read("""
            CREATE PROCEDURE p IS
              e1 EXCEPTION;
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN RAISE e1;
            END;
            /
            """);
        await Assert.That(result.Failures).IsEmpty();
    }

    [Test]
    public async Task HandlerThatEndsInRaise_IsNoFinding() {
        var result = Read("""
            CREATE PROCEDURE p IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                dbms_output.put_line('x');
                RAISE;
            END;
            /
            """);
        await Assert.That(result.Failures).IsEmpty();
    }

    [Test]
    public async Task SourceHelperCall_ReturningNormally_ReportsInterproceduralFinding() {
        const string source = """
            CREATE PROCEDURE p IS
              PROCEDURE helper IS
              BEGIN
                NULL;
              END;
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                helper;
            END;
            /
            """;
        var result = Read(source);
        var failure = result.Failures.Single();
        var callable = result.Callables.Single(static item => item.Member.EndsWith("P.HELPER", StringComparison.Ordinal));
        await Assert.That(failure.Kind).IsEqualTo(FailurePathKind.SwallowedFailure);
        await Assert.That(failure.Site).IsEqualTo("plsql.handler.no-reraise");
        await Assert.That(failure.Traits.HasFlag(FailurePathTraits.Interprocedural)).IsTrue();
        await Assert.That(failure.Crossing!.CrossesCall).IsTrue();
        await Assert.That(failure.Crossing.Callee).IsEqualTo(callable.Id);
        await Assert.That(callable.ReturnsNormally).IsTrue();
        await Assert.That(callable.Unknown).IsFalse();
        var (catalog, analysis) = AnalyzeTree(source);
        await Assert.That(catalog.Findings.Count).IsEqualTo(1);
        await Assert.That(catalog.Candidates.Single().Clearance).IsEqualTo(FailurePathClearance.UnknownCallee);
        await Assert.That(analysis.Diagnostics.Any(static diagnostic => diagnostic.Code == "FLP0001")).IsTrue();
    }

    [Test]
    public async Task UnknownPackageRoutineCall_ClearsHandlerCandidate() {
        const string source = """
            CREATE PROCEDURE p IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                no_such_package.do_thing;
            END;
            /
            """;
        var result = Read(source);
        await Assert.That(result.Failures).IsEmpty();
        var (catalog, _) = AnalyzeTree(source);
        await Assert.That(catalog.Findings).IsEmpty();
        var candidate = catalog.Candidates.Single();
        await Assert.That(candidate.Propagation).IsEqualTo(FailurePropagation.Unknown);
        await Assert.That(candidate.Clearance).IsEqualTo(FailurePathClearance.UnknownCallee);
        await Assert.That(result.Coverage.Entries.Any(static entry => entry.Code == "PLSQL0301")).IsTrue();
    }

    [Test]
    public async Task RaiseApplicationError_ClearsHandlerCandidateAsProvenRaises() {
        const string source = """
            CREATE PROCEDURE p IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                RAISE_APPLICATION_ERROR(-20001, 'failed');
            END;
            /
            """;
        var result = Read(source);
        await Assert.That(result.Failures).IsEmpty();
        var (catalog, _) = AnalyzeTree(source);
        var candidate = catalog.Candidates.Single();
        await Assert.That(candidate.Propagation).IsEqualTo(FailurePropagation.Unknown);
        await Assert.That(candidate.Clearance).IsEqualTo(FailurePathClearance.ProvenRaises);
    }

    [Test]
    public async Task DbmsOutputPutLine_DoesNotClearHandlerFinding() {
        var result = Read("""
            CREATE PROCEDURE p IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                dbms_output.put_line('failed');
            END;
            /
            """);
        var failure = result.Failures.Single();
        await Assert.That(failure.Site).IsEqualTo("plsql.handler.no-reraise");
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Warning);
    }

    [Test]
    public async Task PackageInitializationHandler_IsIncluded() {
        var result = Read("""
            CREATE PACKAGE BODY k IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN NULL;
            END;
            /
            """);
        var failure = result.Failures.Single();
        await Assert.That(failure.Site).IsEqualTo("plsql.handler.others-null");
        await Assert.That(failure.Severity).IsEqualTo(FailurePathSeverity.Warning);
        await Assert.That(failure.Member).IsEqualTo("K");
    }

    [Test]
    public async Task NestedHandler_IsItsOwnFinding() {
        var result = Read("""
            CREATE PROCEDURE p IS
              e1 EXCEPTION;
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                BEGIN
                  NULL;
                EXCEPTION
                  WHEN e1 THEN NULL;
                END;
            END;
            /
            """);
        await Assert.That(result.Failures.Count).IsEqualTo(2);
        await Assert.That(result.Failures.Any(static fact => fact is
            { Site: "plsql.handler.no-reraise", Severity: FailurePathSeverity.Warning })).IsTrue();
        await Assert.That(result.Failures.Any(static fact => fact is
            { Site: "plsql.handler.empty-handler", Severity: FailurePathSeverity.Hint }
            && fact.Handler!.ExceptionNames.SequenceEqual(["E1"]))).IsTrue();
    }

    [Test]
    public async Task UnreadHandlerNames_ProduceNoInventedSwallowFactAndStayLedgered() {
        const string source = """
            CREATE PROCEDURE p IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN $IF $$a $THEN e1 $ELSE e2 $END THEN NULL;
            END;
            /
            """;
        var result = Read(source);
        await Assert.That(result.Failures).IsEmpty();
        await Assert.That(result.Coverage.Entries.Any(static entry => entry.Code == "PLSQL0103")).IsTrue();
    }

    // ── S6: PL/SQL transaction control in handlers ──

    [Test]
    [Arguments("COMMIT;", "plsql.handler.commit", FailurePathSeverity.Warning, FailureTransactionAction.Commit, null)]
    [Arguments("ROLLBACK;", "plsql.handler.rollback", FailurePathSeverity.Hint, FailureTransactionAction.Rollback, null)]
    [Arguments("ROLLBACK TO SAVEPOINT sp1;", "plsql.handler.rollback-to-savepoint", FailurePathSeverity.Hint, FailureTransactionAction.RollbackToSavepoint, "SP1")]
    [Arguments("SAVEPOINT sp2;", "plsql.handler.savepoint", FailurePathSeverity.Hint, FailureTransactionAction.Savepoint, "SP2")]
    public async Task TransactionControlInOthersHandler_IsTransactionInHandler(
        string statement, string site, FailurePathSeverity severity, FailureTransactionAction action, string? savepoint) {
        var result = Read($"""
            CREATE PROCEDURE p IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN {statement}
            END;
            /
            """);
        var failure = result.Failures.Single(static fact => fact.Kind == FailurePathKind.TransactionInHandler);
        await Assert.That(failure.Site).IsEqualTo(site);
        await Assert.That(failure.Severity).IsEqualTo(severity);
        await Assert.That(failure.Category).IsEqualTo("plsql.transaction");
        await Assert.That(failure.Propagation).IsNotEqualTo(FailurePropagation.Unknown);
        await Assert.That(failure.Transaction!.Action).IsEqualTo(action);
        await Assert.That(failure.Transaction!.Savepoint).IsEqualTo(savepoint);
        if (action == FailureTransactionAction.Commit)
            await Assert.That(failure.Propagation).IsEqualTo(FailurePropagation.Swallowed);
    }

    [Test]
    public async Task TransactionControlOutsideHandlers_IsNotFlagged() {
        var result = Read("""
            CREATE PROCEDURE p IS
            BEGIN
              COMMIT;
              ROLLBACK;
              SAVEPOINT sp1;
              ROLLBACK TO SAVEPOINT sp1;
            END;
            /
            """);
        await Assert.That(result.Failures).IsEmpty();
    }

    [Test]
    [Arguments("BEGIN NULL; EXCEPTION WHEN OTHERS THEN COMMIT; END;")]
    [Arguments("IF 1 = 1 THEN COMMIT; END IF;")]
    [Arguments("CASE 1 WHEN 1 THEN COMMIT; END CASE;")]
    [Arguments("FOR i IN 1..2 LOOP COMMIT; END LOOP;")]
    [Arguments("WHILE 1 = 0 LOOP COMMIT; END LOOP;")]
    public async Task TransactionControlNestedInHandler_IsFlagged(string body) {
        var result = Read($"""
            CREATE PROCEDURE p IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                {body}
            END;
            /
            """);
        var failure = result.Failures.Single(static fact => fact.Kind == FailurePathKind.TransactionInHandler);
        await Assert.That(failure.Site).IsEqualTo("plsql.handler.commit");
        await Assert.That(failure.Transaction!.Action).IsEqualTo(FailureTransactionAction.Commit);
    }

    [Test]
    public async Task TransactionControlInReRaisingHandler_HasEscapesPropagation() {
        var result = Read("""
            CREATE PROCEDURE p IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                COMMIT;
                RAISE;
            END;
            /
            """);
        var failure = result.Failures.Single(static fact => fact.Kind == FailurePathKind.TransactionInHandler);
        await Assert.That(failure.Propagation).IsEqualTo(FailurePropagation.Escapes);
        await Assert.That(failure.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ReRaises);
        await Assert.That(result.Failures.Any(static fact => fact.Kind == FailurePathKind.SwallowedFailure)).IsFalse();
    }

    [Test]
    [Arguments("ROLLBACK; EXIT;", FailureTransactionAction.Rollback)]
    [Arguments("COMMIT; EXIT;", FailureTransactionAction.Commit)]
    [Arguments("NULL; ROLLBACK; EXIT;", FailureTransactionAction.Rollback)]
    [Arguments("IF 1 = 1 THEN COMMIT; EXIT; END IF;", FailureTransactionAction.Commit)]
    [Arguments("ROLLBACK; CONTINUE;", FailureTransactionAction.Rollback)]
    public async Task TransactionInHandlerThatLeavesLoop_HasSwallowedPropagationAndSwallowedFailure(
        string body, FailureTransactionAction action) {
        var result = Read($"""
            CREATE PROCEDURE p IS
            BEGIN
              FOR i IN 1..2 LOOP
                BEGIN
                  NULL;
                EXCEPTION
                  WHEN OTHERS THEN
                    {body}
                END;
              END LOOP;
            END;
            /
            """);
        var transaction = result.Failures.Single(static fact => fact.Kind == FailurePathKind.TransactionInHandler);
        await Assert.That(transaction.Propagation).IsEqualTo(FailurePropagation.Swallowed);
        await Assert.That(transaction.Transaction!.Action).IsEqualTo(action);
        var swallowed = result.Failures.Single(static fact => fact.Kind == FailurePathKind.SwallowedFailure);
        await Assert.That(swallowed.Propagation).IsEqualTo(FailurePropagation.Swallowed);
        await Assert.That(swallowed.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ReturnsNormally);
    }

    [Test]
    public async Task TransactionInReturningHandler_HasSwallowedPropagation() {
        var result = Read("""
            CREATE FUNCTION f RETURN NUMBER IS
            BEGIN
              NULL;
              RETURN 1;
            EXCEPTION
              WHEN OTHERS THEN
                ROLLBACK;
                RETURN 0;
            END;
            /
            """);
        var transaction = result.Failures.Single(static fact => fact.Kind == FailurePathKind.TransactionInHandler);
        await Assert.That(transaction.Propagation).IsEqualTo(FailurePropagation.Swallowed);
        await Assert.That(transaction.Transaction!.Action).IsEqualTo(FailureTransactionAction.Rollback);
        var swallowed = result.Failures.Single(static fact => fact.Kind == FailurePathKind.SwallowedFailure);
        await Assert.That(swallowed.Propagation).IsEqualTo(FailurePropagation.Swallowed);
        await Assert.That(swallowed.Handler!.Outcome).IsEqualTo(FailureHandlerOutcome.ReturnsValue);
    }

    [Test]
    public async Task NestedHandlers_ScopeTransactionsSeparately() {
        var result = Read("""
            CREATE PROCEDURE p IS
              e1 EXCEPTION;
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                COMMIT;
                BEGIN
                  NULL;
                EXCEPTION
                  WHEN e1 THEN ROLLBACK;
                END;
                SAVEPOINT sp1;
            END;
            /
            """);
        var transactions = result.Failures.Where(static fact => fact.Kind == FailurePathKind.TransactionInHandler).ToArray();
        await Assert.That(transactions.Length).IsEqualTo(3);
        await Assert.That(transactions.Any(static fact => fact is
            { Site: "plsql.handler.commit" } && fact.Handler!.CatchesAll)).IsTrue();
        await Assert.That(transactions.Any(static fact => fact is
            { Site: "plsql.handler.rollback" } && fact.Handler!.ExceptionNames.SequenceEqual(["E1"]))).IsTrue();
        await Assert.That(transactions.Any(static fact => fact is
            { Site: "plsql.handler.savepoint" } && fact.Transaction!.Savepoint == "SP1" && fact.Handler!.CatchesAll)).IsTrue();
    }

    [Test]
    public async Task DynamicSqlWithCommit_IsLedgeredAndNotFlagged() {
        var result = Read("""
            CREATE PROCEDURE p IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                EXECUTE IMMEDIATE 'COMMIT';
            END;
            /
            """);
        await Assert.That(result.Failures.Any(static fact => fact.Kind == FailurePathKind.TransactionInHandler)).IsFalse();
        await Assert.That(result.Coverage.Entries.Any(static entry => entry is { Code: "PLSQL0201", Construct: "dynamic SQL" })).IsTrue();
    }

    [Test]
    public async Task TransactionInUnreadHandlerNames_StillFlaggedWithKnownPropagation() {
        var result = Read("""
            CREATE PROCEDURE p IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN $IF $$a $THEN e1 $ELSE e2 $END THEN COMMIT;
            END;
            /
            """);
        var transactions = result.Failures.Where(static fact => fact.Kind == FailurePathKind.TransactionInHandler).ToArray();
        await Assert.That(transactions.Length).IsEqualTo(1);
        await Assert.That(transactions[0].Site).IsEqualTo("plsql.handler.commit");
        await Assert.That(transactions[0].Propagation).IsNotEqualTo(FailurePropagation.Unknown);
        await Assert.That(result.Failures.Any(static fact => fact.Kind == FailurePathKind.SwallowedFailure)).IsFalse();
    }

    // ── Pinned public fixtures and regression ──

    [Test]
    public async Task PublicFixture_UtCoverageHelperBlock_RecordsActualFindingsAndCoverage() {
        var fixture = Path.Combine(RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources/plsql/utPLSQL/ut_coverage_helper_block.pkb.txt");
        using var package = new PlSqlSourcePackage(("ut_coverage_helper_block.pkb", File.ReadAllText(fixture)));
        var first = package.Ingest();
        var second = package.Ingest();
        await Assert.That(first.Failures.Select(static fact => fact.Id).SequenceEqual(second.Failures.Select(static fact => fact.Id))).IsTrue();
        await Assert.That(string.Join("\n", first.Failures.Select(Describe))).IsEqualTo("""
            36:7-41:14 UT_COVERAGE_HELPER_BLOCK.COVERAGE_STOP SwallowedFailure/plsql.handler.no-reraise/Warning/plsql.handler/Swallowed handler=[]|all=True|filter=False|empty=False|out=ReturnsNormally tx=none
            """);
        await Assert.That(first.Coverage.IsComplete).IsFalse();
    }

    [Test]
    public async Task PublicFixture_UtMetadata_RecordsActualFindingsAndCoverage() {
        var fixture = Path.Combine(RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources/plsql/utPLSQL/ut_metadata.pkb.txt");
        using var package = new PlSqlSourcePackage(("ut_metadata.pkb", File.ReadAllText(fixture)));
        var first = package.Ingest();
        var second = package.Ingest();
        await Assert.That(first.Failures.Select(static fact => fact.Id).SequenceEqual(second.Failures.Select(static fact => fact.Id))).IsTrue();
        await Assert.That(string.Join("\n", first.Failures.Select(Describe))).IsEqualTo("""
            52:7-52:20 UT_METADATA.PACKAGE_VALID SwallowedFailure/plsql.handler.no-reraise/Warning/plsql.handler/Swallowed handler=[]|all=True|filter=False|empty=False|out=ReturnsValue tx=none
            69:7-69:20 UT_METADATA.PROCEDURE_EXISTS SwallowedFailure/plsql.handler.no-reraise/Warning/plsql.handler/Swallowed handler=[]|all=True|filter=False|empty=False|out=ReturnsValue tx=none
            164:7-164:20 UT_METADATA.IS_OBJECT_VISIBLE SwallowedFailure/plsql.handler.no-reraise/Hint/plsql.handler/Swallowed handler=[L_INVALID_OBJECT_NAME]|all=False|filter=False|empty=False|out=ReturnsValue tx=none
            249:11-249:16 UT_METADATA.GET_USER_DEFINED_TYPE SwallowedFailure/plsql.handler.empty-handler/Hint/plsql.handler/Swallowed handler=[NOT_FOUND]|all=False|filter=False|empty=True|out=ReturnsNormally tx=none
            """);
        await Assert.That(first.Coverage.IsComplete).IsFalse();
    }

    [Test]
    public async Task PublicFixture_UtRunner_HelperRollbackIsInterproceduralTransactionFinding() {
        var fixture = Path.Combine(RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources/plsql/utPLSQL/ut_runner.pkb.txt");
        using var package = new PlSqlSourcePackage(("ut_runner.pkb", File.ReadAllText(fixture)));
        var first = package.Ingest();
        var second = package.Ingest();
        await Assert.That(first.Failures.Select(static fact => fact.Id).SequenceEqual(second.Failures.Select(static fact => fact.Id))).IsTrue();
        await Assert.That(first.Failures.Any(static fact => fact is { Site: "plsql.handler.no-reraise" } && (fact.Span.Line is 149 or 150))).IsFalse();
        var transaction = first.Failures.Single(static fact => fact.Kind == FailurePathKind.TransactionInHandler);
        var helper = first.Callables.Single(static callable => callable.Member.EndsWith("UT_RUNNER.FINISH_RUN", StringComparison.Ordinal));
        await Assert.That(transaction.Span.Line).IsEqualTo(150);
        await Assert.That(transaction.Site).IsEqualTo("plsql.handler.rollback");
        await Assert.That(transaction.Traits.HasFlag(FailurePathTraits.Interprocedural)).IsTrue();
        await Assert.That(transaction.Crossing!.CrossesCall).IsTrue();
        await Assert.That(transaction.Crossing.Callee).IsEqualTo(helper.Id);
        await Assert.That(transaction.Transaction!.Action).IsEqualTo(FailureTransactionAction.Rollback);
        await Assert.That(helper.Transactions.Any(static item => item.Action == FailureTransactionAction.Rollback)).IsTrue();
        await Assert.That(first.Coverage.IsComplete).IsFalse();
    }

    [Test]
    public async Task PublicFixture_Logger_RecordsActualFindingsAndCoverage() {
        var root = Path.Combine(RepoRoot(), "src/Poly.Tests/Fixtures/PublicSources/plsql/Logger");
        using var package = new PlSqlSourcePackage(
            ("logger.pks", File.ReadAllText(Path.Combine(root, "logger.pks.txt"))),
            ("logger.pkb", File.ReadAllText(Path.Combine(root, "logger.pkb.txt"))));
        var first = package.Ingest();
        var second = package.Ingest();
        await Assert.That(first.Failures.Select(static fact => fact.Id).SequenceEqual(second.Failures.Select(static fact => fact.Id))).IsTrue();
        await Assert.That(string.Join("\n", first.Failures.Select(Describe))).IsEqualTo("""
            109:7-109:20 LOGGER.IS_NUMBER SwallowedFailure/plsql.handler.no-reraise/Warning/plsql.handler/Swallowed handler=[]|all=True|filter=False|empty=False|out=ReturnsValue tx=none
            313:9-313:14 LOGGER.GET_SYS_CONTEXT.APPEND_CTX SwallowedFailure/plsql.handler.empty-handler/Hint/plsql.handler/Swallowed handler=[INVALID_USERENV_PARM]|all=False|filter=False|empty=True|out=ReturnsNormally tx=none
            2001:7-2001:19 LOGGER.GET_PREF SwallowedFailure/plsql.handler.no-reraise/Hint/plsql.handler/Swallowed handler=[NO_DATA_FOUND]|all=False|filter=False|empty=False|out=ReturnsValue tx=none
            """);
        await Assert.That(first.Failures.Any(static fact => fact.Kind == FailurePathKind.TransactionInHandler)).IsFalse();
        await Assert.That(first.Coverage.Entries.Any(static entry => entry.Code == "PLSQL0103")).IsTrue();
        await Assert.That(first.Coverage.IsComplete).IsFalse();
    }

    [Test]
    public async Task HandlerBodyConversions_AreStillRecorded() {
        var result = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                n := '1';
            END;
            /
            """);
        var failure = result.Failures.Single();
        await Assert.That(failure.Site).IsEqualTo("plsql.handler.no-reraise");
        var conversion = result.Conversions.Single(static fact => fact is { SourceType: "CHAR(1)", TargetType: "NUMBER", Site: "assignment" });
        await Assert.That(conversion.Span.Line).IsEqualTo(7);
        await Assert.That(conversion.Member).IsEqualTo("P");
    }

    [Test]
    public async Task CSharpFixture_HasNoPlSqlFindings() {
        const string source = "class C { void M() { try { } catch { } } }";
        using var package = new RoslynPackage(("A.cs", source));
        var request = new SourcePackageRequest("Demo", package.Root, package.Documents, references: RoslynPackage.Core);
        var result = new Poly.Extensions.CSharp.Roslyn.RoslynCSharpFrontEnd().Ingest(request);
        await Assert.That(result.Failures.Any(static fact => fact.Language == "plsql" || fact.Site.StartsWith("plsql.", StringComparison.Ordinal))).IsFalse();
        await Assert.That(result.Failures.Single().Site).IsEqualTo("csharp.catch.empty");
    }


    // ── S7: interprocedural failure summaries within a package ──

    [Test]
    public async Task HelperAlwaysRaises_SuppressesSwallowedFinding() {
        const string source = """
            CREATE PROCEDURE p IS
              PROCEDURE helper IS
              BEGIN
                raise_application_error(-20001, 'failed');
              END;
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                helper;
            END;
            /
            """;
        var result = Read(source);
        await Assert.That(result.Failures).IsEmpty();
        var helper = result.Callables.Single(static item => item.Member.EndsWith("P.HELPER", StringComparison.Ordinal));
        await Assert.That(helper.AlwaysRaises).IsTrue();
        await Assert.That(helper.ReturnsNormally).IsFalse();
        await Assert.That(helper.Unknown).IsFalse();
    }

    [Test]
    public async Task HelperBareRaise_SuppressesSwallowedFinding() {
        const string source = """
            CREATE PROCEDURE p IS
              PROCEDURE helper IS
              BEGIN
                RAISE;
              END;
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                helper;
            END;
            /
            """;
        var result = Read(source);
        await Assert.That(result.Failures).IsEmpty();
        await Assert.That(result.Callables.Single(static item => item.Member.EndsWith("P.HELPER", StringComparison.Ordinal)).AlwaysRaises).IsTrue();
    }

    [Test]
    public async Task HelperWithUnknownExternalCall_RemainsCleared() {
        const string source = """
            CREATE PROCEDURE p IS
              PROCEDURE helper IS
              BEGIN
                no_such_package.do_thing;
              END;
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                helper;
            END;
            /
            """;
        var result = Read(source);
        await Assert.That(result.Failures).IsEmpty();
        await Assert.That(result.Callables.Single(static item => item.Member.EndsWith("P.HELPER", StringComparison.Ordinal)).Unknown).IsTrue();
    }

    [Test]
    public async Task RecursiveHelper_TerminatesWithSafeSummary() {
        const string source = """
            CREATE PROCEDURE p IS
              PROCEDURE helper IS
              BEGIN
                helper;
              END;
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                helper;
            END;
            /
            """;
        var result = Read(source);
        await Assert.That(result.Failures).IsEmpty();
        var helper = result.Callables.Single(static item => item.Member.EndsWith("P.HELPER", StringComparison.Ordinal));
        await Assert.That(helper.Unknown).IsTrue();
        await Assert.That(helper.ReturnsNormally).IsFalse();
        await Assert.That(helper.AlwaysRaises).IsFalse();
    }

    [Test]
    [Arguments("COMMIT;", "plsql.handler.commit", FailurePathSeverity.Warning, FailureTransactionAction.Commit, null)]
    [Arguments("ROLLBACK TO SAVEPOINT sp1;", "plsql.handler.rollback-to-savepoint", FailurePathSeverity.Hint, FailureTransactionAction.RollbackToSavepoint, "SP1")]
    public async Task HelperTransactionInHandler_ReportsInterproceduralTransaction(
        string statement, string site, FailurePathSeverity severity, FailureTransactionAction action, string? savepoint) {
        var result = Read($"""
            CREATE PROCEDURE p IS
              PROCEDURE helper IS
              BEGIN
                {statement}
              END;
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                helper;
            END;
            /
            """);
        var helper = result.Callables.Single(static item => item.Member.EndsWith("P.HELPER", StringComparison.Ordinal));
        var transaction = result.Failures.Single(static fact => fact.Kind == FailurePathKind.TransactionInHandler);
        await Assert.That(transaction.Site).IsEqualTo(site);
        await Assert.That(transaction.Severity).IsEqualTo(severity);
        await Assert.That(transaction.Traits.HasFlag(FailurePathTraits.Interprocedural)).IsTrue();
        await Assert.That(transaction.Crossing!.CrossesCall).IsTrue();
        await Assert.That(transaction.Crossing.Callee).IsEqualTo(helper.Id);
        await Assert.That(transaction.Transaction!.Action).IsEqualTo(action);
        await Assert.That(transaction.Transaction.Savepoint).IsEqualTo(savepoint);
        await Assert.That(helper.Transactions.Any(item => item.Action == action && item.Savepoint == savepoint)).IsTrue();
        var swallowed = result.Failures.Single(static fact => fact.Kind == FailurePathKind.SwallowedFailure);
        await Assert.That(swallowed.Crossing!.Callee).IsEqualTo(helper.Id);
    }

    [Test]
    public async Task PackageSpecAndBody_ShareCallableId_AndOverloadsAreDistinct() {
        const string source = """
            CREATE PACKAGE k AS
              PROCEDURE p(x NUMBER);
              PROCEDURE p(x VARCHAR2);
            END;
            /
            CREATE PACKAGE BODY k AS
              PROCEDURE p(x NUMBER) IS
              BEGIN
                NULL;
              END;
              PROCEDURE p(x VARCHAR2) IS
              BEGIN
                NULL;
              END;
            END;
            /
            CREATE PROCEDURE caller IS
            BEGIN
              NULL;
            EXCEPTION
              WHEN OTHERS THEN
                k.p(1);
            END;
            /
            """;
        var result = Read(source);
        var overloads = result.Callables.Where(static item => item.Member.EndsWith("K.P", StringComparison.Ordinal)).ToArray();
        await Assert.That(overloads.Length).IsEqualTo(2);
        await Assert.That(overloads[0].Id).IsNotEqualTo(overloads[1].Id);
        await Assert.That(overloads.Select(static item => string.Join(",", item.ParameterTypes)).Order().SequenceEqual(["NUMBER", "VARCHAR2"])).IsTrue();
        await Assert.That(overloads.All(static item => item.ReturnsNormally && !item.Unknown)).IsTrue();
        var number = overloads.Single(static item => item.ParameterTypes.SequenceEqual(["NUMBER"]));
        var failure = result.Failures.Single();
        await Assert.That(failure.Traits.HasFlag(FailurePathTraits.Interprocedural)).IsTrue();
        await Assert.That(failure.Crossing!.Callee).IsEqualTo(number.Id);
    }
}
