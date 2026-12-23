using Poly.Extensions.PlSql;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Tests.PlSql.Syntax;

using static Poly.Tests.PlSql.PlSqlSchemaFixture;
using static Poly.Tests.PlSql.PlSqlSourcePackage;

namespace Poly.Tests.PlSql;

/// <summary>What <c>%TYPE</c> and <c>%ROWTYPE</c> mean with a schema, and what stays unresolved with one.</summary>
public class PlSqlSchemaTests {
    private static (string, string)[] Script(string ddl) => [("s.sql", ddl)];

    [Test]
    public async Task Ingest_DemoPackageWithItsSchema_IsTheSameFromEveryFormat() {
        var expected = """
            4:51-4:55 VARCHAR2(10) -> NUMBER sql-predicate-column plsql.char-to-number MayFail, EnvironmentDependent DEMO_PKG.FIND_BY_CODE
            10:12-10:20 NUMBER -> PLS_INTEGER sql-into plsql.numeric.lossy Lossy, MayFail DEMO_PKG.SINCE
            10:65-10:70 VARCHAR2 -> DATE sql-predicate-value plsql.char-to-date MayFail, EnvironmentDependent DEMO_PKG.SINCE
            11:15-11:22 DATE -> VARCHAR2(40) assignment plsql.date-to-char Lossy, MayFail, EnvironmentDependent DEMO_PKG.SINCE
            12:23-12:26 PLS_INTEGER -> VARCHAR2 operand plsql.number-to-char None DEMO_PKG.SINCE
            19:23-19:27 CHAR(2) -> NUMBER initializer plsql.char-to-number MayFail, EnvironmentDependent DEMO_PKG.NARROW
            23:16-23:22 NUMBER(10,2) -> NUMBER(5) assignment plsql.numeric.lossy Lossy, MayFail DEMO_PKG.NARROW
            24:14-24:19 NUMBER -> POSITIVE assignment plsql.numeric.lossy Lossy, MayFail DEMO_PKG.NARROW
            25:14-25:20 VARCHAR2(10) -> VARCHAR2(5) assignment plsql.char.narrowing MayFail DEMO_PKG.NARROW
            31:33-31:34 NUMBER -> VARCHAR2(10) sql-set plsql.number-to-char MayFail, EnvironmentDependent DEMO_PKG.DYN
            31:51-31:56 CHAR(3) -> NUMBER sql-predicate-value plsql.char-to-number MayFail, EnvironmentDependent DEMO_PKG.DYN
            30:5-30:47 PLSQL0201 DEMO_PKG.DYN
            """.ReplaceLineEndings("\n");
        (string, string)[] formats = [("s.sql", Ddl), ("s.csv", Csv), ("s.json", Json), ("t.json", JsonExport), ("S.SQL", Ddl.Replace("customers", "hr.customers", StringComparison.Ordinal))];
        foreach (var file in formats) {
            var result = ReadWith(PlSqlFixtures.Demo, [file]);
            await Assert.That(Describe(result)).IsEqualTo(expected).Because(file.Item1);
            await Assert.That(string.Join(" ", result.Conversions.Where(static fact => fact.Kind is ConversionKind.Numeric).Select(static fact => $"{fact.Span.Line}:{fact.Span.Column}"))).IsEqualTo("10:12 23:16 24:14");
            await Assert.That(result.Conversions.All(static fact => fact.IsImplicit && fact.Kind is ConversionKind.Numeric or ConversionKind.BuiltIn)).IsTrue();
            await Assert.That(result.Package.Documents.Select(static document => document.Path)).IsEquivalentTo(["a.pkb"]);
        }
        await Assert.That(Describe(ReadWith(PlSqlFixtures.Demo, formats))).IsEqualTo(expected).Because("one table with and without its owner");
    }

    [Test]
    public async Task Ingest_DemoPackageWithoutItsDynamicSql_IsComplete() {
        var start = PlSqlFixtures.Demo.IndexOf("  PROCEDURE dyn", StringComparison.Ordinal);
        var result = ReadWith(PlSqlFixtures.Demo.Remove(start, PlSqlFixtures.Demo.IndexOf("END demo_pkg", StringComparison.Ordinal) - start), Script(Ddl));
        await Assert.That((result.Conversions.Count, result.Coverage.Entries.Count(), result.Coverage.IsComplete)).IsEqualTo((9, 0, true));
    }

    [Test]
    public async Task Ingest_ColumnAnchor_LeavesOutNotNullAndAVariablesKeepsIt() {
        var result = ReadWith("CREATE PROCEDURE p IS\nm VARCHAR2(10);\na customers.code%TYPE;\nb customers.code%TYPE NOT NULL := 'x';\nc b%TYPE := 'x';\nBEGIN\na := m;\nc := m;\nEND;\n/\n", Script(Ddl));
        await Assert.That(result.Conversions.Select(Brief)).IsEquivalentTo(["VARCHAR2(10) -> VARCHAR2(10) NOT NULL assignment"]);
        await Assert.That(result.Coverage.Entries).IsEmpty();
    }

    [Test]
    public async Task Ingest_AnchoredFormalAndResult_HaveNoSize() {
        var result = ReadWith("CREATE FUNCTION f(a customers.balance%TYPE, b customers.nick%TYPE) RETURN customers.code%TYPE IS\ns VARCHAR2(5); n NUMBER(3);\nBEGIN\nn := a;\ns := b;\ns := f(1, 'x');\nRETURN n;\nEND;\n/\n", Script(Ddl));
        await Assert.That(result.Conversions.Where(static fact => fact.Span.Line is 4 or 5 or 7 || fact.Span.Column == 6 && fact.Span.Line == 6).Select(Brief)).IsEquivalentTo([
            "NUMBER -> NUMBER(3) assignment", "NVARCHAR2 -> VARCHAR2(5) assignment", "VARCHAR2 -> VARCHAR2(5) assignment", "NUMBER(3) -> VARCHAR2 return",
        ]);
    }

    [Test]
    public async Task Ingest_RowType_IsOneTypePerTableAndGoesToARecordFieldByField() {
        var result = ReadWith("""
            CREATE PROCEDURE p IS
              TYPE rec IS RECORD (id NUMBER(5), code NUMBER, nick NVARCHAR2(20), balance NUMBER(10,2), made VARCHAR2(9));
              a customers%ROWTYPE; b CUSTOMERS%rowtype; t old_customers%ROWTYPE; r rec;
              PROCEDURE q(x customers%ROWTYPE) IS BEGIN a := x; END;
            BEGIN
              a := b;
              q(b);
              r := a;
              t := a;
              r.id := a.code;
              a.nope := 1;
            END;
            /
            """, Script(Ddl + "CREATE TABLE old_customers (id NUMBER(10), code VARCHAR2(3), nick NVARCHAR2(20), balance NUMBER, created_on DATE);"));
        await Assert.That(Describe(result)).IsEqualTo("""
            8:8-8:9 DATE -> VARCHAR2(9) assignment plsql.date-to-char Lossy, MayFail, EnvironmentDependent P
            8:8-8:9 NUMBER(10) -> NUMBER(5) assignment plsql.numeric.narrowing MayFail P
            8:8-8:9 VARCHAR2(10) -> NUMBER assignment plsql.char-to-number MayFail, EnvironmentDependent P
            9:8-9:9 VARCHAR2(10) -> VARCHAR2(3) assignment plsql.char.narrowing MayFail P
            10:11-10:17 VARCHAR2(10) -> NUMBER(5) assignment plsql.char-to-number Lossy, MayFail, EnvironmentDependent P
            11:5-11:9 PLSQL0301 P
            """.ReplaceLineEndings("\n"));
    }

    [Test]
    public async Task Ingest_AnchorWithoutItsTable_IsOneEntryAndNoFact() {
        foreach (var schema in new[] { [], Script("CREATE TABLE other (code NUMBER);") }) {
            var result = ReadWith("CREATE PROCEDURE p IS\na customers.code%TYPE;\nr customers%ROWTYPE;\nn NUMBER;\nBEGIN\nn := a;\na := n;\nn := r.code || a;\nEND;\n/\n", schema);
            await Assert.That(Describe(result)).IsEqualTo("2:3-2:22 PLSQL0301 P\n3:3-3:20 PLSQL0301 P");
        }
    }

    [Test]
    public async Task Ingest_ColumnOfATypePolyDoesNotModel_IsAnEntryAtTheAnchorAndNoFact() {
        var schema = Script("CREATE TABLE t (n NUMBER(3), x XMLTYPE, f BFILE, l LONG RAW, u hr.money_t, b BOOLEAN, i PLS_INTEGER, v VARCHAR2);");
        await Assert.That(TypesOf("t.n%TYPE t.x%TYPE t.f%TYPE t.l%TYPE t.u%TYPE t.b%TYPE t.i%TYPE t.v%TYPE t.nope%TYPE", schema))
            .IsEqualTo("NUMBER(3); " + string.Join("; ", Enumerable.Repeat("PLSQL0301", 8)));
        var result = ReadWith("CREATE PROCEDURE p IS\nr t%ROWTYPE;\nq t%ROWTYPE;\ns VARCHAR2(1); d DATE;\nBEGIN\ns := r.n;\ns := r.x;\nd := r.i + '1';\nr := q;\nEND;\n/\n", schema);
        await Assert.That(result.Coverage.Entries.Select(Line)).IsEquivalentTo(["2:3-2:12 PLSQL0301 P", "3:3-3:12 PLSQL0301 P"]);
        await Assert.That(result.Conversions.Select(Brief)).IsEquivalentTo(["NUMBER(3) -> VARCHAR2(1) assignment"]);
    }

    [Test]
    [Arguments("customers.code%TYPE", "VARCHAR2(3)")] // no owner first
    [Arguments("hr.customers.code%TYPE", "VARCHAR2(4)")]
    [Arguments("HR.Customers.CODE%TYPE", "VARCHAR2(4)")]
    [Arguments("sales.customers.code%TYPE", "PLSQL0301")]
    [Arguments("hr.lone.c%TYPE", "VARCHAR2(5)")]
    [Arguments("lone.c%TYPE", "VARCHAR2(5)")] // the only owner's
    [Arguments("shared.c%TYPE", "PLSQL0301")] // two owners'
    [Arguments("a.shared.c%TYPE", "VARCHAR2(6)")]
    [Arguments("b.shared.c%TYPE", "VARCHAR2(7)")]
    [Arguments("free.c%TYPE", "VARCHAR2(8)")]
    [Arguments("hr.free.c%TYPE", "PLSQL0301")] // nothing says that it is HR's
    [Arguments("\"Quoted\".\"Name\"%TYPE", "VARCHAR2(9)")]
    [Arguments("quoted.name%TYPE", "PLSQL0301")]
    [Arguments("\"Quoted\".name%TYPE", "PLSQL0301")]
    [Arguments("half.c%TYPE", "PLSQL0301")] // the other owner's cannot be read
    [Arguments("odd.type%TYPE", "VARCHAR2(11)")]
    public async Task Ingest_TableName_MeansOneTableOrNone(string anchor, string type) {
        var schema = Script("""
            CREATE TABLE customers (code VARCHAR2(3)); CREATE TABLE hr.customers (code VARCHAR2(4)); CREATE TABLE hr.lone (c VARCHAR2(5));
            CREATE TABLE a.shared (c VARCHAR2(6)); CREATE TABLE b.shared (c VARCHAR2(7)); CREATE TABLE free (c VARCHAR2(8));
            CREATE TABLE "Quoted" ("Name" VARCHAR2(9)); CREATE TABLE a.half (c VARCHAR2(10)); CREATE VIEW b.half AS SELECT 1 c FROM dual;
            CREATE TABLE odd (type VARCHAR2(11), end DATE);
            """);
        await Assert.That(TypesOf(anchor, schema)).IsEqualTo(type);
    }

    [Test]
    public async Task Ingest_CharWithoutALength_HasOneCharacter() {
        foreach (var file in new[] { ("s.sql", "CREATE TABLE t (c CHAR);"), ("s.csv", CsvHeader + "HR,T,C,CHAR,1,,,1,B,Y,1\n") })
            await Assert.That(ReadWith("CREATE PROCEDURE p IS c t.c%TYPE; n NUMBER; BEGIN n := c; END;\n/\n", [file]).Conversions.Select(Brief)).IsEquivalentTo(["CHAR(1) -> NUMBER assignment"]);
    }

    [Test]
    public async Task Ingest_NameOfSomethingDeclared_IsNotTheTable() {
        var result = ReadWith("""
            CREATE PACKAGE customers IS x NUMBER; END;
            /
            CREATE PROCEDURE p IS
              a customers.code%TYPE;
              nick NUMBER;
              t t%ROWTYPE;
              u t%ROWTYPE;
              s VARCHAR2(1);
            BEGIN
              s := a;
              s := t.c;
            END;
            /
            """, Script(Ddl + "CREATE TABLE t (c VARCHAR2(7));"));
        // A package of the name hides the table; a variable of the table's own name hides it once it is declared.
        await Assert.That(Describe(result)).IsEqualTo("11:8-11:11 VARCHAR2(7) -> VARCHAR2(1) assignment plsql.char.narrowing MayFail P\n4:5-4:24 PLSQL0301 P\n7:5-7:14 PLSQL0301 P");
    }

    private const string Routine = "FUNCTION t RETURN NUMBER IS BEGIN RETURN 1; END;";

    [Test]
    // A subprogram hides the table from its declaration on, and so does what may be one.
    [Arguments("CREATE PACKAGE k IS END;\n/\n", "a t.c%TYPE; " + Routine, "VARCHAR2(7) -> VARCHAR2(1) assignment", "")]
    [Arguments("CREATE PACKAGE k IS END;\n/\n", Routine + " a t.c%TYPE;", "", "PLSQL0301")]
    [Arguments("CREATE PACKAGE k IS FUNCTION t RETURN NUMBER; END;\n/\n", "a t.c%TYPE; " + Routine, "", "PLSQL0301")]
    // The specification is not here, and could declare it.
    [Arguments("", "a t.c%TYPE; " + Routine, "", "PLSQL0301")]
    [Arguments("CREATE PACKAGE k IS END;\n/\n", "a t.c%TYPE; CURSOR t RETURN t%ROWTYPE;", "VARCHAR2(7) -> VARCHAR2(1) assignment", "")]
    [Arguments("CREATE PACKAGE k IS END;\n/\n", "a t.c%TYPE; bad NUMBER !! t;", "VARCHAR2(7) -> VARCHAR2(1) assignment", "PLSQL0101")]
    [Arguments("CREATE PACKAGE k IS END;\n/\n", "bad NUMBER !! t; a t.c%TYPE;", "VARCHAR2(7) -> VARCHAR2(1) assignment", "PLSQL0101")]
    [Arguments("CREATE PACKAGE k IS END;\n/\n", "$IF $$a $THEN t NUMBER; $END a t.c%TYPE;", "", "PLSQL0103;PLSQL0301")]
    public async Task Ingest_TableAnchorBeforeADeclarationOfItsName_IsTheTable(string specification, string declarations, string conversions, string codes) {
        var result = ReadWith($"{specification}CREATE PACKAGE BODY k IS {declarations} PROCEDURE p IS s VARCHAR2(1); BEGIN s := a; END; END;\n/\n", Script("CREATE TABLE t (c VARCHAR2(7));"));
        await Assert.That(string.Join(";", result.Conversions.Select(Brief))).IsEqualTo(conversions);
        await Assert.That(string.Join(";", result.Coverage.Entries.Select(static entry => entry.Code).Order(StringComparer.Ordinal))).IsEqualTo(codes);
    }

    [Test]
    [Arguments("VARCHAR2(n)", "")]
    [Arguments("NUMBER(k.n, -2)", "")]
    [Arguments("PLS_INTEGER RANGE -n..+n", "")]
    [Arguments("TIMESTAMP(3) WITH TIME ZONE", "")]
    [Arguments("INTERVAL DAY(n) TO SECOND(2)", "")]
    [Arguments("t.c%TYPE", "")]
    // A constraint that is refused is one entry, whichever of its expressions was read last.
    [Arguments("VARCHAR2(n + 1)", "PLSQL0301")]
    [Arguments("NUMBER(nope(1), n - 1)", "PLSQL0301")]
    [Arguments("PLS_INTEGER RANGE nope..n + 1", "PLSQL0301")]
    [Arguments("TIMESTAMP(n + 1) WITH TIME ZONE", "PLSQL0301")]
    [Arguments("INTERVAL DAY(nope) TO SECOND(n + 1)", "PLSQL0301")]
    [Arguments("DATE(1 + 2)", "PLSQL0301")]
    public async Task Ingest_ConstraintOfADeclaration_IsReadInFullOrOneEntry(string type, string codes) {
        var result = ReadWith($"CREATE PACKAGE k IS n CONSTANT PLS_INTEGER := 5; v {type}; END;\n/\n", Script("CREATE TABLE t (c NUMBER(3) DEFAULT 1 + 2);"));
        await Assert.That(string.Join(";", result.Coverage.Entries.Select(static entry => entry.Code))).IsEqualTo(codes);
        await Assert.That(result.Conversions).IsEmpty();
    }

    // Oracle takes the first part for an object of the current schema before it takes it for a schema.
    [Test]
    public async Task Ingest_PackageWithTheNameOfTheOwner_HidesItsTables() {
        const string Procedure = "CREATE PROCEDURE p IS a hr.customers.code%TYPE; s VARCHAR2(1); BEGIN s := a; END;\n/\n";
        var schema = Script("CREATE TABLE hr.customers (code VARCHAR2(4));");
        await Assert.That(ReadWith(Procedure, schema).Conversions.Select(Brief)).IsEquivalentTo(["VARCHAR2(4) -> VARCHAR2(1) assignment"]);
        var hidden = ReadWith("CREATE PACKAGE hr IS x NUMBER; END;\n/\n" + Procedure, schema);
        await Assert.That(hidden.Conversions).IsEmpty();
        await Assert.That(hidden.Coverage.Entries.Select(static entry => entry.Code)).IsEquivalentTo(["PLSQL0301"]);
    }

    [Test]
    public async Task Ingest_CursorOfATable_HasItsRowWithAndWithoutAReturnType() {
        var result = ReadWith("CREATE PROCEDURE p IS\nCURSOR c IS SELECT * FROM customers;\nCURSOR d RETURN customers%ROWTYPE;\nr c%ROWTYPE; q d%ROWTYPE; s VARCHAR2(1);\nBEGIN\ns := r.code;\ns := q.code;\nEND;\n/\n", Script(Ddl));
        await Assert.That(result.Coverage.Entries.Select(static entry => entry.Code)).IsEmpty();
        await Assert.That(result.Conversions.Select(Line)).IsEquivalentTo(["6:6-6:12 VARCHAR2(10) -> VARCHAR2(1) assignment plsql.char.narrowing MayFail P", "7:6-7:12 VARCHAR2(10) -> VARCHAR2(1) assignment plsql.char.narrowing MayFail P"]);
    }

    [Test]
    [Arguments("BYTE", "VARCHAR2(10); VARCHAR2(10); VARCHAR2(10 CHAR); NVARCHAR2(10)")]
    [Arguments("CHAR", "VARCHAR2(10); VARCHAR2(10 BYTE); VARCHAR2(10); NVARCHAR2(10)")]
    public async Task Ingest_LengthUnits_AreSpelledAsInTheSession(string session, string types) {
        var ddl = Script("CREATE TABLE t (a VARCHAR2(10), b VARCHAR2(10 BYTE), c VARCHAR2(10 CHAR), e NVARCHAR2(10));");
        await Assert.That(TypesOf("t.a%TYPE t.b%TYPE t.c%TYPE t.e%TYPE", ddl, (PlSqlPackageFrontEnd.LengthSemanticsOption, session)))
            .IsEqualTo(types);
        (string, string)[] csv = [("s.csv", CsvHeader + $"HR,T,A,VARCHAR2,10,,,10,{session[0]},,1\nHR,T,B,VARCHAR2,10,,,2,B,,2\nHR,T,C,VARCHAR2,40,,,10,C,,3\nHR,T,E,NVARCHAR2,20,,,10,C,,5\n")];
        await Assert.That(TypesOf("t.a%TYPE t.b%TYPE t.c%TYPE t.e%TYPE", csv, (PlSqlPackageFrontEnd.LengthSemanticsOption, session)))
            .IsEqualTo(types);
        await Assert.That(TypesOf("t.a%TYPE", [("s.sql", $"ALTER SESSION SET NLS_LENGTH_SEMANTICS = 'CHAR';\nCREATE TABLE t (a VARCHAR2(10));")], (PlSqlPackageFrontEnd.LengthSemanticsOption, session)))
            .IsEqualTo(session == "CHAR" ? "VARCHAR2(10)" : "VARCHAR2(10 CHAR)");
    }

    // Each token of the demonstration package left out in turn, and the reader's other fixtures: with a schema too, no gap.
    [Test]
    public async Task Ingest_FixturesWithASchema_HaveNoGap() {
        var schema = Script(Ddl + "CREATE TABLE t (a NUMBER, b XMLTYPE);");
        var tokens = PlSqlSourceSet.Read([("a.pkb", PlSqlFixtures.Demo)]).Documents[0].Tokens;
        foreach (var source in tokens.Select(static token => PlSqlFixtures.Demo.Remove(token.Start, token.Length)).Concat([PlSqlFixtures.Everything, PlSqlFixtures.Context, PlSqlFixtures.Sql, PlSqlFixtures.Queries]))
            await Assert.That(ReadWith(source, schema).Coverage.Entries.Where(static entry => entry.Code == "PLSQL0901").Select(Line)).IsEmpty().Because(source);
    }
}
