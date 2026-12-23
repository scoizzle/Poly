using static Poly.Tests.PlSql.PlSqlSourcePackage;

namespace Poly.Tests.PlSql;

/// <summary>Forms that public PL/SQL code uses, each with the neighbours that must keep their meaning.</summary>
public sealed class PlSqlRealCodeTests {
    /// <summary>A package body whose line 2 is <paramref name="declarations"/> and whose procedure has <paramref name="statements"/> on line 5.</summary>
    private static string Package(string declarations, string statements) =>
        $"CREATE PACKAGE BODY k IS\n{declarations}\nPROCEDURE p IS n NUMBER; v VARCHAR2(9); d DATE;\nBEGIN\n{statements}\nEND; END;\n/\n";

    private const string Uses = "n := UPPER(v);";
    private const string UsesFound = "5:6-5:14 VARCHAR2(9) -> NUMBER assignment plsql.char-to-number MayFail, EnvironmentDependent K.P";

    private static async Task HoldsOnly(string source, string expected, string unread) {
        var result = Read(source);
        await Assert.That(string.Join("\n", result.Conversions.Where(static fact => fact.Span.Line >= 5).Select(Line))).IsEqualTo(expected);
        await Assert.That(string.Join("\n", result.Coverage.Entries.Select(Line))).IsEqualTo(unread);
    }

    [Test]
    // The text uses VARCHAR2, NUMBER and UPPER and declares none of them.
    [Arguments("$IF $$debug $THEN g VARCHAR2(9) := UPPER('a'); h NUMBER; $END", "2:1-2:62 PLSQL0103 K")]
    [Arguments("$IF $$a $THEN SUBTYPE s IS VARCHAR2(9); $ELSIF $$b $THEN SUBTYPE s IS NUMBER; $ELSE SUBTYPE s IS DATE; $END", "2:1-2:108 PLSQL0103 K")]
    [Arguments("$IF $$a $THEN FUNCTION f(x VARCHAR2 DEFAULT UPPER('a'), y NUMBER) RETURN VARCHAR2 IS z VARCHAR2(9) := NVL(x, UPPER('b')); BEGIN RETURN z || UPPER(x); END; $END", "2:1-2:160 PLSQL0103 K")]
    [Arguments("$IF $$a $THEN FUNCTION f(x VARCHAR2 DEFAULT CAST('a' AS VARCHAR2), y NUMBER) RETURN VARCHAR2; $END", "2:1-2:99 PLSQL0103 K")]
    [Arguments("$IF $$a $THEN $ERROR 'no ' || upper $END $END", "2:1-2:46 PLSQL0103 K")]
    [Arguments("$IF upper.number $THEN g DATE; $END", "2:1-2:36 PLSQL0103 K")]
    [Arguments("g VARCHAR2($$upper) := UPPER('a');", "2:1-2:35 PLSQL0103 K")]
    [Arguments("TYPE r IS RECORD (a VARCHAR2(9) !! UPPER(1));", "2:1-2:46 PLSQL0101 K")]
    [Arguments("CURSOR c(x VARCHAR2) !! 3 IS SELECT CAST(a AS VARCHAR2(9)) b, UPPER(a) FROM t;", null)]
    public async Task Ingest_UnreadDeclarationThatUsesAName_DoesNotHideIt(string declarations, string? entry) {
        if (entry is not null)
            await HoldsOnly(Package(declarations, Uses), UsesFound, entry);
        else
            await Assert.That(Read(Package(declarations, Uses)).Conversions.Select(Line)).IsEquivalentTo([UsesFound]);
    }

    [Test]
    [Arguments("$IF $$a $THEN SUBTYPE varchar2 IS NUMBER; $END")]
    [Arguments("$IF $$a $THEN $ELSE SUBTYPE varchar2 IS NUMBER; $END")]
    [Arguments("$IF $$a $THEN x DATE; $ELSIF $$b $THEN TYPE VarChar2 IS RECORD (a DATE); $END")]
    [Arguments("$IF $$a $THEN x DATE; \"VARCHAR2\" DATE; $END")]
    [Arguments("SUBTYPE $IF $$a $THEN varchar2 $ELSE other $END IS NUMBER;")]
    [Arguments("$IF $$a $THEN SUBTYPE $END varchar2 IS NUMBER;")]
    [Arguments("$IF $$a $THEN x DATE; $IF $$b $THEN SUBTYPE varchar2 IS NUMBER; $END $END")]
    [Arguments("$IF $$a $THEN $ERROR 'no' $END $ELSE SUBTYPE varchar2 IS NUMBER; $END")]
    [Arguments("x varchar2 := 1 !! 2; SUBTYPE varchar2 IS NUMBER(1 !! 2);")]
    // Not the text that Oracle compiles, or not all of it.
    [Arguments("$IF $$a $THEN x &y; $END")]
    [Arguments("x DATE !! 1; $ELSE y DATE; $END")]
    public async Task Ingest_UnreadDeclarationOfAType_KeepsTheNameUnresolved(string declarations) {
        var result = Read(Package(declarations, "v := 1; n := '1';"));
        // V's type is unresolved, so nothing is said about the assignment to it.
        await Assert.That(result.Conversions.Where(static fact => fact.Span.Line == 5 && fact.Span.Column == 6)).IsEmpty();
        await Assert.That(result.Coverage.Entries.Any(static entry => entry is { Code: "PLSQL0301", Span.Line: 3 } or { Code: "PLSQL0101", Span.Line: 2 })).IsTrue();
    }

    [Test]
    [Arguments("$IF $$a $THEN FUNCTION upper(x DATE) RETURN DATE; $END")]
    [Arguments("$IF $$a $THEN FUNCTION up $ELSE FUNCTION upper $END (x DATE) RETURN DATE;")]
    [Arguments("FUNCTION $IF $$a $THEN up $ELSE upper $END (x DATE) RETURN DATE;")]
    [Arguments("$IF $$a $THEN up $ELSE upper $END DATE;")]
    [Arguments("$IF $$a $THEN up $END upper DATE;")]
    [Arguments("$IF $$a $THEN x DATE := SYSDATE; $ELSE x DATE $END; upper DATE !! 1;")]
    [Arguments("x DATE $IF $$a $THEN := SYSDATE; $ELSE ; $END upper DATE !! 1;")]
    [Arguments("CURSOR upper !! 1 IS SELECT a FROM t;")]
    [Arguments("$IF $$a $THEN PROCEDURE q IS BEGIN NULL; END; FUNCTION upper(x DATE) RETURN DATE IS BEGIN RETURN x; END; $END")]
    // The body after the directive belongs to a header in it.
    [Arguments("$IF $$a $THEN PROCEDURE q(x DATE, upper DATE) IS $ELSE PROCEDURE q(upper DATE) IS $END")]
    [Arguments("$IF $$a $THEN PROCEDURE q(x DATE DEFAULT CAST(NULL AS DATE), upper DATE) IS $END")]
    [Arguments("$IF $$a $THEN PROCEDURE q(x DATE) IS upper DATE; $END")]
    public async Task Ingest_UnreadDeclarationOfAName_KeepsTheCallUnresolved(string declarations) {
        var result = Read(Package(declarations, Uses));
        await Assert.That(result.Conversions.Where(static fact => fact.Span.Line == 5)).IsEmpty();
        await Assert.That(result.Coverage.Entries.Any(static entry => entry is { Code: "PLSQL0301" or "PLSQL0302", Span.Line: 5 }
            // One whose name was found is explained where it is declared.
            or { Code: "PLSQL0101" or "PLSQL0103", Span.Line: 2 })).IsTrue();
    }

    [Test]
    public async Task Ingest_DirectiveInsideADeclaration_IsOneEntryWithTheWholeOfIt() =>
        await HoldsOnly(Package("$IF $$a $THEN g $ELSE h $END NUMBER; i NUMBER;", "g := '1'; h := '1'; i := '1';"),
            "5:26-5:29 CHAR(1) -> NUMBER assignment plsql.char-to-number MayFail, EnvironmentDependent K.P",
            "2:1-2:37 PLSQL0103 K\n5:1-5:2 PLSQL0301 K.P\n5:11-5:12 PLSQL0301 K.P");

    [Test]
    public async Task Ingest_DirectiveThatEndsADeclaration_LeavesTheNextOneRead() =>
        // Example 2-59 of the PL/SQL Language Reference has this shape.
        await HoldsOnly(Package("SUBTYPE s IS $IF $$a $THEN NUMBER; $ELSE BINARY_DOUBLE; $END i NUMBER;", "i := '1';"),
            "5:6-5:9 CHAR(1) -> NUMBER assignment plsql.char-to-number MayFail, EnvironmentDependent K.P", "2:1-2:61 PLSQL0103 K");

    [Test]
    // The parameters of a header that was not read are names of its body.
    [Arguments("PROCEDURE q(upper DATE !! 1, x DATE) IS n NUMBER; BEGIN n := UPPER('1'); END;", 0)]
    [Arguments("PROCEDURE q(x DATE !! 1, upper DATE) IS n NUMBER; BEGIN n := UPPER('1'); END;", 0)]
    [Arguments("PROCEDURE q(x DATE !! 1, \"UPPER\" DATE) IS n NUMBER; BEGIN n := UPPER('1'); END;", 0)]
    [Arguments("PROCEDURE q($IF $$a $THEN x DATE, $END upper DATE) IS n NUMBER; BEGIN n := UPPER('1'); END;", 0)]
    [Arguments("PROCEDURE q(x DATE DEFAULT NVL(a, UPPER(b)) !! 1) IS n NUMBER; BEGIN n := UPPER('1'); END;", 1)]
    [Arguments("PROCEDURE q(x UPPER !! 1, \"upper\" DATE) IS n NUMBER; BEGIN n := UPPER('1'); END;", 1)]
    // The index of a loop whose head was not read is a name of the loop.
    [Arguments("PROCEDURE q IS n NUMBER; BEGIN FOR $IF $$a $THEN x $ELSE upper $END IN 1..2 LOOP n := UPPER('1'); END LOOP; END;", 0)]
    [Arguments("PROCEDURE q IS n NUMBER; BEGIN FOR x, upper IN PAIRS OF y LOOP n := UPPER('1'); END LOOP; END;", 0)]
    [Arguments("PROCEDURE q IS n NUMBER; BEGIN FOR x NUMBER IN UPPER(1)..2 LOOP n := UPPER('1'); END LOOP; END;", 1)]
    public async Task Ingest_NameInAnUnreadHeader_IsHiddenOnlyWhereItIsDeclared(string declaration, int conversions) {
        var facts = Read(Package(declaration, "NULL;")).Conversions.Where(static fact => fact.Site == "assignment").Select(Brief);
        await Assert.That(facts).IsEquivalentTo(Enumerable.Repeat("CHAR(1) -> NUMBER assignment", conversions));
    }

    [Test]
    public async Task Ingest_FieldNamedTypeOrSubtype_IsRead() =>
        await HoldsOnly(Package("TYPE r IS RECORD (type VARCHAR2(5), subtype VARCHAR2(15) := 'a', c NUMBER); g r;", "g.type := 1; n := g.subtype; WHILE n < g.type LOOP g.c := '1'; END LOOP;"), """
            5:11-5:12 NUMBER -> VARCHAR2(5) assignment plsql.number-to-char MayFail, EnvironmentDependent K.P
            5:19-5:28 VARCHAR2(15) -> NUMBER assignment plsql.char-to-number MayFail, EnvironmentDependent K.P
            5:40-5:46 VARCHAR2(5) -> NUMBER operand plsql.char-to-number MayFail, EnvironmentDependent K.P
            5:59-5:62 CHAR(1) -> NUMBER assignment plsql.char-to-number MayFail, EnvironmentDependent K.P
            """, "");

    [Test]
    public async Task Ingest_ParameterNamedType_IsRead() =>
        await HoldsOnly(Package("PROCEDURE q(type NUMBER, subtype IN OUT NUMBER) IS BEGIN subtype := type; WHILE type LOOP NULL; END LOOP; END;", "q(type => '1', subtype => n);"),
            "5:11-5:14 CHAR(1) -> NUMBER argument plsql.char-to-number MayFail, EnvironmentDependent K.P", "2:81-2:85 PLSQL0304 K.Q");

    [Test]
    public async Task Ingest_ColumnNamedType_IsRead() {
        var result = PlSqlSchemaFixture.ReadWith(Package("", "SELECT type, t.type AS type INTO n, n FROM t WHERE type = 1 ORDER BY type;\nINSERT INTO t (id, type) VALUES (1, 2);\nUPDATE t SET type = 3;"),
            [("t.sql", "CREATE TABLE t (id NUMBER, type VARCHAR2(9));")]);
        await Assert.That(string.Join("\n", result.Conversions.Select(static fact => $"{fact.Span.Line}:{fact.Span.Column} {Brief(fact)}"))).IsEqualTo("""
            5:8 VARCHAR2(9) -> NUMBER sql-into
            5:14 VARCHAR2(9) -> NUMBER sql-into
            5:52 VARCHAR2(9) -> NUMBER sql-predicate-column
            6:37 NUMBER -> VARCHAR2(9) sql-insert-value
            7:21 NUMBER -> VARCHAR2(9) sql-set
            """);
        await Assert.That(result.Coverage.Entries.Select(Line)).IsEmpty();
    }

    [Test]
    public async Task Ingest_VariableNamedType_StaysUnread() =>
        // TYPE starts a type's declaration there, so the line is not guessed to be a variable.
        await Assert.That(Read(Package("type DATE;", "n := '1';")).Coverage.Entries.Select(Line)).IsEquivalentTo(["2:1-2:11 PLSQL0101 K"]);

    [Test]
    [Arguments("IF ((n MOD 64) <> '3') THEN NULL; END IF;", "5:19-5:22")]
    [Arguments("IF (n MOD 64) <> '3' THEN NULL; END IF;", "5:18-5:21")]
    [Arguments("WHILE ((n + 1) * 2 > '3') LOOP NULL; END LOOP;", "5:22-5:25")]
    [Arguments("IF ((n) = '3') AND n = 1 THEN NULL; END IF;", "5:11-5:14")]
    [Arguments("IF ((n + 1) IN (1, '3')) THEN NULL; END IF;", "5:20-5:23")]
    [Arguments("IF ((n) IS NULL) OR ((n)) = '3' THEN NULL; END IF;", "5:29-5:32")]
    [Arguments("IF ((((n + 1)) * (2) MOD 3 = '3') OR ((n) BETWEEN (1) AND 2)) THEN NULL; END IF;", "5:30-5:33")]
    [Arguments("WHILE n MOD 64 = '3' LOOP NULL; END LOOP;", "5:18-5:21")]
    [Arguments("n := 1 + 7 MOD '3';", "5:16-5:19")]
    [Arguments("SELECT COUNT(*) INTO n FROM dual WHERE ((1 + 1) * 2 > '3');", "5:55-5:58")]
    public async Task Ingest_ConditionThatStartsWithParentheses_IsRead(string statement, string span) {
        var result = Read(Package("", statement));
        await Assert.That(result.Conversions.Select(static fact => $"{fact.Span.Line}:{fact.Span.Column}-{fact.Span.EndLine}:{fact.Span.EndColumn} {fact.SourceType} -> {fact.TargetType}"))
            .IsEquivalentTo([$"{span} CHAR(1) -> NUMBER"]);
        await Assert.That(result.Coverage.Entries.Select(Line)).IsEmpty();
    }

    [Test]
    public async Task Ingest_ModAsAName_StaysOne() {
        var result = Read(Package("", "SELECT 1 mod INTO n FROM dual; n := MOD(n, '2'); DECLARE mod NUMBER; BEGIN mod := '3'; END;"));
        await Assert.That(result.Conversions.Select(Brief)).IsEquivalentTo(["CHAR(1) -> NUMBER argument", "CHAR(1) -> NUMBER assignment"]);
        await Assert.That(result.Coverage.Entries.Select(Line)).IsEmpty();
    }

    [Test]
    public async Task Ingest_ModOperatorWhereTheNameIsDeclared_IsNotDecided() =>
        await HoldsOnly(Package("FUNCTION mod(a DATE, b DATE) RETURN DATE;", "n := n MOD '2';"), "", "2:1-2:42 PLSQL0110 K.MOD\n5:6-5:15 PLSQL0302 K.P");

    // STANDARD's names are found before a schema's, so a standalone function takes neither form over.
    [Test]
    public async Task Ingest_ModBesideAStandaloneFunctionOfTheName_IsThePredefinedOne() {
        const string Standalone = "CREATE FUNCTION mod(a DATE, b DATE) RETURN DATE IS BEGIN RETURN a; END;\n/\n";
        var result = Read(Standalone + Package("", "n := n MOD '2'; n := MOD(n, '2');"));
        await Assert.That(result.Conversions.Select(Brief)).IsEquivalentTo(["CHAR(1) -> NUMBER argument", "CHAR(1) -> NUMBER operand"]);
        await Assert.That(result.Coverage.Entries.Select(Line)).IsEmpty();
    }

    [Test]
    public async Task Ingest_GrantOfACreatePrivilege_IsOneStatement() {
        var result = Read("""
            grant create view, create procedure,
              create trigger, create any context to u;
            grant create type to u
            /
            revoke create function from u;
            CREATE PROCEDURE p IS n NUMBER; BEGIN n := '1'; END;
            /
            GRANT EXECUTE ON p TO u
            CREATE PROCEDURE q IS n NUMBER; BEGIN n := '1'; END;
            /
            """);
        await Assert.That(result.Coverage.Entries.Select(Line)).IsEquivalentTo(
            ["1:1-2:43 PLSQL0106 ", "3:1-3:23 PLSQL0106 ", "5:1-5:31 PLSQL0106 ", "8:1-8:24 PLSQL0106 "]);
        await Assert.That(result.Conversions.Select(static fact => fact.Member!)).IsEquivalentTo(["P", "Q"]);
    }
}
