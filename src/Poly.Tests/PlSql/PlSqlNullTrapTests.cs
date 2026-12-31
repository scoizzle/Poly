using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Tests.PlSql;

/// <summary>NULL-trap rules over PL/SQL static SQL and PL/SQL variable comparisons.</summary>
public sealed class PlSqlNullTrapTests {
    private const string Ddl = """
        CREATE TABLE accounts (
          acct_id  NUMBER(10)   NOT NULL,
          status   VARCHAR2(10),
          code     VARCHAR2(10) NOT NULL,
          label    NVARCHAR2(20),
          balance  NUMBER(10,2)
        );
        CREATE TABLE transfers (
          transfer_id NUMBER(10) NOT NULL,
          acct_id     NUMBER(10),
          tag         VARCHAR2(10),
          note        VARCHAR2(20)
        );
        """;

    private static IngestResult Read(string source) =>
        PlSqlSchemaFixture.ReadWith(source, [("schema.sql", Ddl)]);

    private static IReadOnlyList<FailurePathFact> Traps(IngestResult result) =>
        [.. result.Failures.Where(static fact => fact.Category == "plsql.null-trap")];

    private static FailurePathFact Single(string source, FailurePathKind kind) {
        var fact = Read(source).Failures.Single(failure =>
            failure.Category == "plsql.null-trap" && failure.Kind == kind);
        return fact;
    }

    [Test]
    public async Task NotInSubquery_NullableSelectedColumn_ReportsInformation() {
        var fact = Single("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              DELETE FROM accounts WHERE acct_id NOT IN (SELECT acct_id FROM transfers);
            END;
            /
            """, FailurePathKind.NullNotInSubquery);
        await Assert.That(fact.Code).IsEqualTo("FLP0006");
        await Assert.That(fact.Site).IsEqualTo("plsql.sql.not-in-subquery");
        await Assert.That(fact.Severity).IsEqualTo(FailurePathSeverity.Information);
        await Assert.That(fact.Member).IsEqualTo("P");
        await Assert.That(fact.Span.Line).IsEqualTo(4);
    }

    [Test]
    public async Task NotInSubquery_NotNullOrIsNotNullFiltered_Suppressed() {
        var result = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              DELETE FROM accounts WHERE status NOT IN (SELECT code FROM accounts);
              DELETE FROM accounts WHERE acct_id NOT IN (SELECT acct_id FROM transfers WHERE acct_id IS NOT NULL);
              DELETE FROM accounts WHERE acct_id NOT IN (SELECT acct_id FROM transfers WHERE acct_id IS NOT NULL AND transfer_id = 1);
            END;
            /
            """);
        await Assert.That(result.Failures.Where(static failure => failure.Category == "plsql.null-trap")).IsEmpty();
    }

    [Test]
    public async Task NotInSubquery_NotExistsAndNullHandledSelection_Suppressed() {
        var result = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              SELECT COUNT(*) INTO n FROM accounts a
                WHERE NOT EXISTS (SELECT 1 FROM transfers t WHERE t.tag = a.status);
              DELETE FROM accounts WHERE status NOT IN (SELECT NVL(tag, 'x') FROM transfers);
              DELETE FROM accounts WHERE status NOT IN (SELECT COALESCE(tag, 'x') FROM transfers);
              DELETE FROM accounts WHERE status NOT IN (SELECT DECODE(tag, 'a', 'b', 'c') FROM transfers);
            END;
            /
            """);
        await Assert.That(result.Failures.Where(static failure => failure.Category == "plsql.null-trap")).IsEmpty();
    }

    [Test]
    public async Task NotInList_NullLiteral_ReportsInformation() {
        var fact = Single("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              DELETE FROM accounts WHERE status NOT IN ('A', NULL);
            END;
            /
            """, FailurePathKind.NullNotInList);
        await Assert.That(fact.Code).IsEqualTo("FLP0007");
        await Assert.That(fact.Site).IsEqualTo("plsql.sql.not-in-list");
        await Assert.That(fact.Severity).IsEqualTo(FailurePathSeverity.Information);
        await Assert.That(fact.Span.Line).IsEqualTo(4);
    }

    [Test]
    public async Task NotInList_NullableColumnOrExpression_ReportsInformation() {
        var fact = Single("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              DELETE FROM accounts WHERE status NOT IN ('A', label);
            END;
            /
            """, FailurePathKind.NullNotInList);
        await Assert.That(fact.Code).IsEqualTo("FLP0007");
        await Assert.That(fact.Severity).IsEqualTo(FailurePathSeverity.Information);
    }

    [Test]
    public async Task NotInList_NotNullOrNullHandledItems_Suppressed() {
        var result = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              DELETE FROM accounts WHERE status NOT IN ('A', code);
              DELETE FROM accounts WHERE status NOT IN ('A', NVL(label, 'x'));
              DELETE FROM accounts WHERE status NOT IN ('A', COALESCE(status, 'x'));
              DELETE FROM accounts WHERE status NOT IN ('A', DECODE(label, 'a', 'b', 'c'));
              DELETE FROM accounts WHERE status NOT IN ('A', 'B');
            END;
            /
            """);
        await Assert.That(result.Failures.Where(static failure => failure.Category == "plsql.null-trap")).IsEmpty();
    }

    [Test]
    [Arguments("status <> 'X'")]
    [Arguments("status != 'X'")]
    [Arguments("status = 'X'")]
    [Arguments("NOT (status = 'X')")]
    public async Task NullableColumnComparison_InSqlFilter_ReportsInformation(string predicate) {
        var fact = Single($"""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              DELETE FROM accounts WHERE {predicate};
            END;
            /
            """, FailurePathKind.NullableColumnComparison);
        await Assert.That(fact.Code).IsEqualTo("FLP0008");
        await Assert.That(fact.Site).IsEqualTo("plsql.sql.nullable-column-comparison");
        await Assert.That(fact.Severity).IsEqualTo(FailurePathSeverity.Information);
    }

    [Test]
    public async Task NullableColumnComparison_CursorWhereAndJoinOn_AreDataShaping() {
        var result = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
              CURSOR c IS SELECT label FROM accounts WHERE label = 'x';
            BEGIN
              SELECT COUNT(*) INTO n FROM accounts a JOIN transfers t ON a.status = t.tag;
            END;
            /
            """);
        var facts = Traps(result);
        await Assert.That(facts.Count).IsEqualTo(2);
        await Assert.That(facts.All(static fact => fact.Kind == FailurePathKind.NullableColumnComparison
            && fact.Code == "FLP0008"
            && fact.Severity == FailurePathSeverity.Information)).IsTrue();
        await Assert.That(string.Join(',', facts.Select(static fact => fact.Span.Line).Order())).IsEqualTo("3,5");
    }

    [Test]
    public async Task NullableColumnComparison_GuardsWrappersAndNotNull_Suppressed() {
        var result = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              DELETE FROM accounts WHERE status IS NOT NULL AND status <> 'X';
              DELETE FROM accounts WHERE status IS NULL OR status = 'X';
              DELETE FROM accounts WHERE NVL(status, '') <> 'X';
              DELETE FROM accounts WHERE COALESCE(status, '') = 'X';
              DELETE FROM accounts WHERE DECODE(status, 'A', 'B', 'C') <> 'X';
              DELETE FROM accounts WHERE code <> 'X';
            END;
            /
            """);
        await Assert.That(result.Failures.Where(static failure => failure.Category == "plsql.null-trap")).IsEmpty();
    }

    [Test]
    public async Task NullLiteralComparison_EqualAndNotEqual_ReportInformation() {
        var result = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              SELECT COUNT(*) INTO n FROM accounts WHERE status = NULL;
              DELETE FROM accounts WHERE label <> NULL;
            END;
            /
            """);
        var facts = Traps(result);
        await Assert.That(facts.Count).IsEqualTo(2);
        await Assert.That(facts.All(static fact => fact.Kind == FailurePathKind.NullLiteralComparison
            && fact.Code == "FLP0009"
            && fact.Site == "plsql.sql.null-literal-comparison"
            && fact.Severity == FailurePathSeverity.Information)).IsTrue();
        await Assert.That(string.Join(',', facts.Select(static fact => fact.Span.Line).Order())).IsEqualTo("4,5");
    }

    [Test]
    public async Task VariableComparison_FromPercentTypeNullableColumn_IsHint() {
        var fact = Single("""
            CREATE PROCEDURE p IS
              v accounts.status%TYPE;
            BEGIN
              IF v <> 'X' THEN NULL; END IF;
            END;
            /
            """, FailurePathKind.NullableVariableComparison);
        await Assert.That(fact.Code).IsEqualTo("FLP0010");
        await Assert.That(fact.Site).IsEqualTo("plsql.if.nullable-variable-comparison");
        await Assert.That(fact.Severity).IsEqualTo(FailurePathSeverity.Hint);
    }

    [Test]
    public async Task VariableComparison_FromFetchOfNullableColumn_IsHint() {
        var fact = Single("""
            CREATE PROCEDURE p IS
              CURSOR c IS SELECT status FROM accounts;
              v VARCHAR2(10);
            BEGIN
              OPEN c;
              FETCH c INTO v;
              CLOSE c;
              IF v <> 'X' THEN NULL; END IF;
            END;
            /
            """, FailurePathKind.NullableVariableComparison);
        await Assert.That(fact.Code).IsEqualTo("FLP0010");
        await Assert.That(fact.Severity).IsEqualTo(FailurePathSeverity.Hint);
    }

    [Test]
    public async Task VariableComparison_NotNullGuardWrapperAndNotNullColumn_Suppressed() {
        var result = Read("""
            CREATE PROCEDURE p IS
              c accounts.code%TYPE;
              s accounts.status%TYPE;
            BEGIN
              IF c <> 'X' THEN NULL; END IF;
              IF s IS NOT NULL AND s <> 'X' THEN NULL; END IF;
              IF NVL(s, '') <> 'X' THEN NULL; END IF;
              IF COALESCE(s, '') = 'X' THEN NULL; END IF;
            END;
            /
            """);
        await Assert.That(result.Failures.Where(static failure => failure.Category == "plsql.null-trap")).IsEmpty();
    }

    [Test]
    public async Task UnknownNullability_NoFindingWithCoverageLedger() {
        const string csv = "OWNER,TABLE_NAME,COLUMN_NAME,DATA_TYPE,DATA_LENGTH,DATA_PRECISION,DATA_SCALE,CHAR_LENGTH,CHAR_USED\n"
            + "HR,ACCOUNTS,STATUS,VARCHAR2,10,,,10,B\n";
        var result = PlSqlSchemaFixture.ReadWith("""
            CREATE PROCEDURE p IS
              n NUMBER;
              v accounts.status%TYPE;
            BEGIN
              DELETE FROM accounts WHERE status = 'X';
              DELETE FROM accounts WHERE status NOT IN ('A', status);
              DELETE FROM accounts WHERE acct_id NOT IN (SELECT status FROM accounts);
              IF v <> 'X' THEN NULL; END IF;
            END;
            /
            """, [("schema.csv", csv)]);
        await Assert.That(result.Failures.Where(static failure => failure.Category == "plsql.null-trap")).IsEmpty();
        var unknown = result.Coverage.Entries.Where(static entry => entry.Code == "nullability-unknown"
            && entry.Construct == "sql-nullability").ToList();
        await Assert.That(unknown.Count).IsEqualTo(4);
        await Assert.That(unknown.All(static entry => entry.Kind == CoverageEntryKind.ConstructNotWalked && entry.Member == "P")).IsTrue();
    }

    [Test]
    public async Task OuterJoinOnClause_NotNullColumns_AreNotFlagged() {
        var result = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              SELECT COUNT(*) INTO n FROM accounts a LEFT JOIN transfers t ON t.transfer_id = a.acct_id;
              SELECT COUNT(*) INTO n FROM accounts a RIGHT JOIN transfers t ON a.acct_id = t.transfer_id;
              SELECT COUNT(*) INTO n FROM accounts a, transfers t WHERE a.acct_id = t.transfer_id(+);
            END;
            /
            """);
        await Assert.That(result.Failures.Where(static failure => failure.Category == "plsql.null-trap")).IsEmpty();
    }

    [Test]
    public async Task GuardOnDifferentColumn_DoesNotHideSameColumnGuard() {
        var result = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              SELECT COUNT(*) INTO n FROM accounts WHERE (status = 'A' OR status IS NULL) AND label IS NOT NULL;
            END;
            /
            """);
        await Assert.That(result.Failures.Where(static failure => failure.Category == "plsql.null-trap")).IsEmpty();

        var wrongGuard = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              SELECT COUNT(*) INTO n FROM accounts WHERE label IS NOT NULL AND status <> 'A';
            END;
            /
            """);
        var fact = Traps(wrongGuard).Single(static failure => failure.Kind == FailurePathKind.NullableColumnComparison);
        await Assert.That(fact.Code).IsEqualTo("FLP0008");
    }

    [Test]
    public async Task VariableComparison_NvlAssignmentClearsAndBranchAssignmentDoesNot() {
        var cleared = Read("""
            CREATE PROCEDURE p IS
              v accounts.status%TYPE;
            BEGIN
              SELECT status INTO v FROM accounts WHERE acct_id = 1;
              v := NVL(v, 'X');
              IF v <> 'A' THEN NULL; END IF;
            END;
            /
            """);
        await Assert.That(Traps(cleared)).IsEmpty();

        var branched = Read("""
            CREATE PROCEDURE p IS
              v accounts.status%TYPE;
              flag BOOLEAN;
            BEGIN
              SELECT status INTO v FROM accounts WHERE acct_id = 1;
              IF flag THEN v := 'B'; END IF;
              IF v <> 'A' THEN NULL; END IF;
            END;
            /
            """);
        var fact = Traps(branched).Single(static failure => failure.Kind == FailurePathKind.NullableVariableComparison);
        await Assert.That(fact.Code).IsEqualTo("FLP0010");
    }

    [Test]
    public async Task NotInSubquery_UnknownSelection_DoesNotBorrowOuterOperandAndLedgers() {
        var result = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              DELETE FROM accounts WHERE status NOT IN (SELECT * FROM missing_tbl);
            END;
            /
            """);
        await Assert.That(Traps(result)).IsEmpty();
        await Assert.That(result.Coverage.Entries.Any(static entry => entry.Code == "nullability-unknown"
            && entry.Construct == "sql-nullability")).IsTrue();
    }

    [Test]
    public async Task NegatedComparison_AndExistsNullLiteral_EdgeCases() {
        var result = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
              v accounts.status%TYPE;
            BEGIN
              DELETE FROM accounts WHERE NOT (status <> 'X');
              IF NOT (v <> 'X') THEN NULL; END IF;
              SELECT COUNT(*) INTO n FROM accounts a
                WHERE EXISTS (SELECT 1 FROM transfers t WHERE t.tag = NULL);
            END;
            /
            """);
        var facts = Traps(result);
        await Assert.That(facts.Any(static fact => fact.Kind == FailurePathKind.NullableColumnComparison
            && fact.Code == "FLP0008")).IsTrue();
        await Assert.That(facts.Any(static fact => fact.Kind == FailurePathKind.NullLiteralComparison
            && fact.Code == "FLP0009")).IsTrue();
        await Assert.That(facts.Any(static fact => fact.Kind == FailurePathKind.NullableVariableComparison)).IsFalse();
    }

    [Test]
    public async Task MultiColumnNotInSubquery_IsOutsideTheSingleColumnRule() {
        var result = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              DELETE FROM accounts
                WHERE (status, label) NOT IN (SELECT tag, note FROM transfers);
            END;
            /
            """);
        await Assert.That(Traps(result)).IsEmpty();
    }

    [Test]
    public async Task PlSqlConditionMembership_IsNotDataShapingSql() {
        var result = Read("""
            CREATE PROCEDURE p IS
              v VARCHAR2(10);
              x VARCHAR2(10);
            BEGIN
              IF v NOT IN ('A', x) THEN NULL; END IF;
              IF v NOT IN ('A', NULL) THEN NULL; END IF;
              IF v NOT IN (SELECT status FROM accounts) THEN NULL; END IF;
            END;
            /
            """);
        await Assert.That(Traps(result)).IsEmpty();
        await Assert.That(result.Coverage.Entries.Any(static entry => entry.Code == "nullability-unknown")).IsFalse();
    }

    [Test]
    public async Task NotInSubquery_NestedInsideAnotherMembership_StillReports() {
        var result = Read("""
            CREATE PROCEDURE p IS
              n NUMBER;
            BEGIN
              DELETE FROM accounts WHERE code NOT IN
                (SELECT code FROM accounts WHERE acct_id NOT IN (SELECT acct_id FROM transfers));
              DELETE FROM accounts WHERE code IN
                (SELECT code FROM accounts WHERE acct_id NOT IN (SELECT acct_id FROM transfers));
            END;
            /
            """);
        var facts = Traps(result).Where(static fact => fact.Kind == FailurePathKind.NullNotInSubquery).ToList();
        await Assert.That(facts.Count).IsEqualTo(2);
        await Assert.That(facts.All(static fact => fact.Code == "FLP0006")).IsTrue();
    }
}
