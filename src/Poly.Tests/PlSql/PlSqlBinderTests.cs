using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql.Binding;
using Poly.Extensions.PlSql.Syntax;

using static Poly.Tests.PlSql.PlSqlSourcePackage;

namespace Poly.Tests.PlSql;

/// <summary>What PL/SQL's names, types and constructs mean, read through the public front end.</summary>
public class PlSqlBinderTests {
    private const string FromText = "MayFail, EnvironmentDependent P";

    // Declarations are on line 2 and statements on line 4.
    [Test]
    // The value of a constant decides, not its type.
    [Arguments("v POSITIVE := 0;", "2:15-2:16 PLS_INTEGER -> POSITIVE initializer plsql.numeric.narrowing MayFail P")]
    [Arguments("v POSITIVE := 1;", "")]
    [Arguments("v POSITIVE := -1;", "2:15-2:17 PLS_INTEGER -> POSITIVE initializer plsql.numeric.narrowing MayFail P")]
    [Arguments("v VARCHAR2(3) := 'abcd';", "2:18-2:24 CHAR(4) -> VARCHAR2(3) initializer plsql.char.narrowing MayFail P")]
    [Arguments("v VARCHAR2(4) := 'abcd';", "")]
    [Arguments("v CHAR := 'ab';", "2:11-2:15 CHAR(2) -> CHAR(1) initializer plsql.char.narrowing MayFail P")]
    [Arguments("v NUMBER(3,1) := 12.34;", "2:18-2:23 NUMBER(4,2) -> NUMBER(3,1) initializer plsql.numeric.lossy Lossy, MayFail P")]
    [Arguments("v NUMBER(3,1) := 12.3;", "")]
    [Arguments("v BINARY_FLOAT := 0.1;", "2:19-2:22 NUMBER(1,1) -> BINARY_FLOAT initializer plsql.numeric.lossy Lossy P")]
    [Arguments("v BINARY_FLOAT := 0.5;", "")]
    [Arguments("v PLS_INTEGER := 3000000000;", "2:18-2:28 NUMBER(10) -> PLS_INTEGER initializer plsql.numeric.narrowing MayFail P")]
    [Arguments("v PLS_INTEGER := 1.5;", "2:18-2:21 NUMBER(2,1) -> PLS_INTEGER initializer plsql.numeric.lossy Lossy P")]
    [Arguments("v PLS_INTEGER RANGE 1..10 := 11;", "2:30-2:32 PLS_INTEGER -> PLS_INTEGER RANGE 1..10 initializer plsql.numeric.narrowing MayFail P")]
    [Arguments("v VARCHAR2(9) := 5;", "2:18-2:19 NUMBER -> VARCHAR2(9) initializer plsql.number-to-char " + FromText)]
    [Arguments("v NVARCHAR2(3) := 'ab';", "2:19-2:23 CHAR(2) -> NVARCHAR2(3) initializer plsql.char.charset MayFail P")]
    [Arguments("v NVARCHAR2(3) := N'ab';", "")]
    // The database's character set is not known, and a character takes up to four bytes.
    [Arguments("v VARCHAR2(4) := 'ééé';", "2:18-2:23 CHAR(3 CHAR) -> VARCHAR2(4) initializer plsql.char.narrowing MayFail P")]
    [Arguments("v VARCHAR2(12) := 'ééé';", "")]
    // NOT NULL.
    [Arguments("v NUMBER NOT NULL := 1;", "")]
    [Arguments("v DATE NOT NULL := SYSDATE;", "")]
    [Arguments("a DATE; v DATE NOT NULL := a;", "2:28-2:29 DATE -> DATE NOT NULL initializer plsql.not-null MayFail P")]
    [Arguments("a PLS_INTEGER; v SIMPLE_INTEGER := a;", "2:36-2:37 PLS_INTEGER -> SIMPLE_INTEGER initializer plsql.numeric.narrowing MayFail P")]
    [Arguments("SUBTYPE t IS DATE NOT NULL; a DATE; v t := a;", "2:44-2:45 DATE -> DATE NOT NULL initializer plsql.not-null MayFail P")]
    // Constants as sizes, and what is no size.
    [Arguments("c CONSTANT PLS_INTEGER := 2; v VARCHAR2(c) := 'abc';", "2:47-2:52 CHAR(3) -> VARCHAR2(2) initializer plsql.char.narrowing MayFail P")]
    [Arguments("c PLS_INTEGER := 2; v VARCHAR2(c) := 'abc';", "2:31-2:34 PLSQL0301 P")]
    [Arguments("v VARCHAR2(0);", "2:11-2:14 PLSQL0301 P")]
    // Names of the language and of the source.
    [Arguments("SUBTYPE s IS VARCHAR2(2); v s := 'abc';", "2:34-2:39 CHAR(3) -> VARCHAR2(2) initializer plsql.char.narrowing MayFail P")]
    [Arguments("a NUMBER(3); v a%TYPE := '1';", "2:26-2:29 CHAR(1) -> NUMBER(3) initializer plsql.char-to-number Lossy, MayFail, EnvironmentDependent P")]
    [Arguments("v STANDARD.NUMBER := '1';", "2:22-2:25 CHAR(1) -> NUMBER initializer plsql.char-to-number " + FromText)]
    [Arguments("v UTL_FILE.FILE_TYPE := 1;", "2:3-2:21 PLSQL0301 P")]
    [Arguments("v NOWHERE; w v%TYPE := '1';", "2:3-2:10 PLSQL0301 P")]
    [Arguments("v BOOLEAN := 'x';", "2:14-2:17 PLSQL0304 P")]
    [Arguments("a b%TYPE; b a%TYPE;", "2:3-2:9 PLSQL0301 P")]
    [Arguments("a a%TYPE;", "2:3-2:9 PLSQL0301 P")]
    [Arguments("PRAGMA AUTONOMOUS_TRANSACTION; e EXCEPTION; PRAGMA EXCEPTION_INIT(e, -20001);", "")]
    public async Task Ingest_Declaration_ConvertsItsInitializer(string declarations, string expected) =>
        await Assert.That(Describe(Block(declarations, "NULL;"))).IsEqualTo(expected);

    private const string Variables =
        "n NUMBER; n5 NUMBER(5); i PLS_INTEGER; f BINARY_FLOAT; s VARCHAR2(9); s2 VARCHAR2(9); d DATE; b BOOLEAN; r RAW(4); o INTERVAL DAY TO SECOND;";

    [Test]
    // Assignments, the ones that cannot be proved in their own categories.
    [Arguments("n5 := n;", "4:7-4:8 NUMBER -> NUMBER(5) assignment plsql.numeric.narrowing-unproven Lossy, MayFail P")]
    [Arguments("n5 := n5 + n;", "4:7-4:13 NUMBER -> NUMBER(5) assignment plsql.numeric.narrowing-unproven Lossy, MayFail P")]
    [Arguments("s := s || s2;", "4:6-4:13 VARCHAR2(18) -> VARCHAR2(9) assignment plsql.char.narrowing MayFail P")]
    [Arguments("s := UPPER(s) || TO_CHAR(d, 'YYYY');", "4:6-4:36 VARCHAR2 -> VARCHAR2(9) assignment plsql.char.narrowing-unproven MayFail P")]
    [Arguments("n := i;", "4:6-4:7 PLS_INTEGER -> NUMBER assignment plsql.numeric.widening None P")]
    [Arguments("b := s;", "4:6-4:7 PLSQL0304 P")]
    [Arguments("1 := n;", "4:1-4:8 PLSQL0101 P")]
    // Operators.
    [Arguments("n := '1' + 2;", "4:6-4:9 CHAR(1) -> NUMBER operand plsql.char-to-number " + FromText)]
    [Arguments("n := -s;", "4:7-4:8 VARCHAR2(9) -> NUMBER operand plsql.char-to-number " + FromText)]
    [Arguments("n := +s;", "4:7-4:8 VARCHAR2(9) -> NUMBER operand plsql.char-to-number " + FromText)]
    [Arguments("i := i * 2;", "")]
    [Arguments("i := i / 2;", "4:6-4:7 PLS_INTEGER -> NUMBER operand plsql.numeric.widening None P\n4:6-4:11 NUMBER -> PLS_INTEGER assignment plsql.numeric.lossy Lossy, MayFail P")]
    [Arguments("n := i ** 2;", "4:6-4:7 PLS_INTEGER -> NUMBER operand plsql.numeric.widening None P")]
    [Arguments("s := 'a' || 1;", "4:13-4:14 NUMBER -> VARCHAR2 operand plsql.number-to-char " + FromText)]
    [Arguments("n := d - d;", "")]
    [Arguments("d := d + '1';", "4:6-4:13 PLSQL0305 P")]
    [Arguments("n := d * 2;", "4:6-4:11 PLSQL0304 P")]
    [Arguments("n := NULL + 1;", "")]
    // Conditions.
    [Arguments("IF s = 5 THEN NULL; END IF;", "4:4-4:5 VARCHAR2(9) -> NUMBER operand plsql.char-to-number " + FromText)]
    [Arguments("IF d = '01-JAN-20' THEN NULL; END IF;", "4:8-4:19 CHAR(9) -> DATE operand plsql.char-to-date " + FromText)]
    [Arguments("IF s = i THEN NULL; END IF;", "4:4-4:9 PLSQL0305 P")]
    [Arguments("IF n THEN NULL; ELSIF NOT s THEN NULL; END IF;", "4:4-4:5 PLSQL0304 P\n4:27-4:28 PLSQL0304 P")]
    [Arguments("WHILE b LOOP EXIT WHEN s; CONTINUE WHEN b OR 1; END LOOP;", "4:24-4:25 PLSQL0304 P\n4:46-4:47 PLSQL0304 P")]
    [Arguments("IF i LIKE '1%' THEN NULL; END IF;", "4:4-4:5 PLS_INTEGER -> VARCHAR2 operand plsql.number-to-char None P")]
    [Arguments("IF s IS NULL AND n IS NOT NULL THEN NULL; END IF;", "")]
    // The value that is tested is one expression, however often it is compared.
    [Arguments("IF s BETWEEN 1 AND 2 THEN NULL; END IF;", "4:4-4:5 VARCHAR2(9) -> NUMBER operand plsql.char-to-number " + FromText)]
    [Arguments("IF s NOT IN (1, 2, 3) THEN NULL; END IF;", "4:4-4:5 VARCHAR2(9) -> NUMBER operand plsql.char-to-number " + FromText)]
    [Arguments("IF n IN (1, '2', NULL) THEN NULL; END IF;", "4:13-4:16 CHAR(1) -> NUMBER operand plsql.char-to-number " + FromText)]
    // CASE.
    [Arguments("CASE n WHEN '1' THEN NULL; ELSE NULL; END CASE;", "4:13-4:16 CHAR(1) -> NUMBER operand plsql.char-to-number " + FromText)]
    [Arguments("CASE WHEN n THEN NULL; END CASE;", "4:11-4:12 PLSQL0304 P")]
    [Arguments("n := CASE n WHEN '1' THEN i ELSE 2.5 END;", "4:18-4:21 CHAR(1) -> NUMBER operand plsql.char-to-number " + FromText + "\n4:27-4:28 PLS_INTEGER -> NUMBER operand plsql.numeric.widening None P")]
    [Arguments("s := CASE WHEN b THEN 'abc' ELSE 'x' END;", "")]
    [Arguments("s := CASE WHEN b THEN 'abcdefghij' ELSE 'x' END;", "4:6-4:48 CHAR -> VARCHAR2(9) assignment plsql.char.narrowing-unproven MayFail P")]
    [Arguments("n := CASE WHEN b THEN 1 ELSE 'x' END;", "4:6-4:37 PLSQL0304 P")]
    // The bounds become PLS_INTEGER and the index is one.
    [Arguments("FOR k IN '1'..n5 LOOP s := k; END LOOP;", "4:10-4:13 CHAR(1) -> PLS_INTEGER operand plsql.char-to-number Lossy, MayFail, EnvironmentDependent P\n4:15-4:17 NUMBER(5) -> PLS_INTEGER operand plsql.numeric.widening None P\n4:28-4:29 PLS_INTEGER -> VARCHAR2(9) assignment plsql.number-to-char MayFail P")]
    [Arguments("FOR k IN 1..3 LOOP k := 1; END LOOP;", "4:20-4:21 PLSQL0304 P")]
    // Built-ins.
    [Arguments("n := LENGTH(n5);", "4:13-4:15 NUMBER(5) -> VARCHAR2 argument plsql.number-to-char " + FromText)]
    [Arguments("n := STANDARD.LENGTH(n5);", "4:22-4:24 NUMBER(5) -> VARCHAR2 argument plsql.number-to-char " + FromText)]
    [Arguments("n := SQRT(i);", "4:11-4:12 PLS_INTEGER -> NUMBER argument plsql.numeric.widening None P")]
    [Arguments("DBMS_OUTPUT.PUT_LINE(d);", "4:22-4:23 DATE -> VARCHAR2 argument plsql.date-to-char Lossy, MayFail, EnvironmentDependent P")]
    [Arguments("d := TO_DATE(d);", "4:14-4:15 DATE -> VARCHAR2 argument plsql.date-to-char Lossy, MayFail, EnvironmentDependent P")]
    [Arguments("RAISE_APPLICATION_ERROR('-20001', s);", "4:25-4:33 CHAR(6) -> NUMBER argument plsql.char-to-number " + FromText)]
    [Arguments("n := DECODE(n, 1, 2);", "4:6-4:12 PLSQL0301 P")]
    [Arguments("n := TO_NUMBER(x => s);", "4:6-4:15 PLSQL0302 P")]
    // An unknown name is one entry; what stands beside it is still analysed.
    [Arguments("n := nope + 1;", "4:6-4:10 PLSQL0301 P")]
    [Arguments("n := nope('1' + 2, nada).x.y(3) || 'a';", "4:11-4:14 CHAR(1) -> NUMBER operand plsql.char-to-number " + FromText + "\n4:6-4:10 PLSQL0301 P\n4:20-4:24 PLSQL0301 P")]
    [Arguments("nope.x := n;", "4:1-4:7 PLSQL0301 P")]
    [Arguments("n := :b1;", "4:6-4:9 PLSQL0301 P")]
    [Arguments("DBMS_SQL.PARSE(n, s || i, DBMS_SQL.NATIVE);", "4:24-4:25 PLS_INTEGER -> VARCHAR2 operand plsql.number-to-char None P\n4:1-4:15 PLSQL0201 P")]
    // What a cursor or SQL says of itself.
    [Arguments("IF SQL%FOUND AND SQL%ROWCOUNT > '1' THEN NULL; END IF;", "4:33-4:36 CHAR(1) -> NUMBER operand plsql.char-to-number " + FromText)]
    [Arguments("n := SQL%NOPE;", "4:10-4:14 PLSQL0301 P")]
    public async Task Ingest_Statement_StatesItsConversions(string statement, string expected) =>
        await Assert.That(Describe(Block(Variables, statement))).IsEqualTo(expected);

    private const string Types =
        "SUBTYPE pos IS POSITIVE; TYPE rec IS RECORD (id NUMBER(5), nm VARCHAR2(5)); TYPE lst IS TABLE OF NUMBER(3); TYPE map IS TABLE OF rec INDEX BY VARCHAR2(3); "
        + "TYPE cur IS REF CURSOR RETURN rec; r rec; q rec; l lst; l2 lst; m map; c cur; w c%ROWTYPE; n NUMBER; s VARCHAR2(9);";

    [Test]
    [Arguments("r.id := 'x';", "CHAR(1) -> NUMBER(5) assignment", "")]
    [Arguments("s := r.id;", "NUMBER(5) -> VARCHAR2(9) assignment", "")]
    [Arguments("r := q; l := l2;", "", "")]
    [Arguments("r := l;", "", "4:6-4:7 PLSQL0304 P")]
    // Only a row goes to another record type, and it has the same fields here.
    [Arguments("r := w;", "", "")]
    [Arguments("w := r;", "", "4:6-4:7 PLSQL0304 P")]
    [Arguments("r.nope := 1;", "", "4:3-4:7 PLSQL0301 P")]
    [Arguments("m('abcd') := r;", "CHAR(4) -> VARCHAR2(3) argument", "")]
    [Arguments("m(1).nm := l('2');", "NUMBER -> VARCHAR2(3) argument;NUMBER(3) -> VARCHAR2(5) assignment;CHAR(1) -> PLS_INTEGER argument", "")]
    [Arguments("l.NOPE('1' + 2);", "CHAR(1) -> NUMBER operand", "4:3-4:7 PLSQL0301 P")]
    [Arguments("n := r(1);", "", "4:6-4:10 PLSQL0304 P")]
    [Arguments("l := lst(1, 2000, '3');", "NUMBER(4) -> NUMBER(3) argument;CHAR(1) -> NUMBER(3) argument", "")]
    [Arguments("r := rec('1', nm => 'abcdef');", "CHAR(1) -> NUMBER(5) argument;CHAR(6) -> VARCHAR2(5) argument", "")]
    [Arguments("r := rec(1, 'a', 2);", "", "4:6-4:9 PLSQL0302 P")]
    [Arguments("s := m.FIRST; s := l.COUNT;", "PLS_INTEGER -> VARCHAR2(9) assignment", "")]
    [Arguments("IF m.EXISTS(5) THEN l.EXTEND('2'); l.DELETE; END IF;", "NUMBER -> VARCHAR2(3) argument;CHAR(1) -> PLS_INTEGER argument", "")]
    [Arguments("l.EXTEND(1, 2, 3);", "", "4:1-4:18 PLSQL0302 P")]
    [Arguments("IF c%NOTFOUND OR c%ROWCOUNT > '1' THEN NULL; END IF;", "CHAR(1) -> NUMBER operand", "")]
    [Arguments("n := rec;", "", "4:6-4:9 PLSQL0304 P")]
    public async Task Ingest_RecordOrCollection_ConvertsItsParts(string statement, string conversions, string entries) {
        var result = Block(Types, statement);
        await Assert.That(string.Join(";", result.Conversions.Select(Brief))).IsEqualTo(conversions);
        await Assert.That(string.Join("\n", result.Coverage.Entries.Select(Line))).IsEqualTo(entries);
    }

    // A row's fields go one by one, each at the value.
    [Test]
    public async Task Ingest_RowToARecordOfOtherTypes_ConvertsEachField() {
        var result = Block("TYPE a IS RECORD (x NUMBER, y VARCHAR2(9)); TYPE b IS RECORD (x NUMBER(5), y VARCHAR2(9)); TYPE c IS REF CURSOR RETURN a; v c; w v%ROWTYPE; r b;", "r := w;");
        await Assert.That(Describe(result)).IsEqualTo("4:6-4:7 NUMBER -> NUMBER(5) assignment plsql.numeric.narrowing-unproven Lossy, MayFail P");
    }

    private const string Routines = """
        n5 NUMBER(5); s VARCHAR2(9); i PLS_INTEGER; b BOOLEAN;
        PROCEDURE q(a IN NUMBER, o OUT NUMBER, x IN OUT VARCHAR2, d IN NUMBER := 7, e IN DATE := SYSDATE) IS BEGIN NULL; END;
        PROCEDURE qb(o OUT BOOLEAN) IS BEGIN NULL; END;
        FUNCTION g(x NUMBER) RETURN VARCHAR2 IS BEGIN RETURN NULL; END;
        FUNCTION g(x VARCHAR2) RETURN NUMBER IS BEGIN RETURN NULL; END;
        FUNCTION h(x NUMBER) RETURN VARCHAR2 IS BEGIN RETURN NULL; END;
        FUNCTION h(x PLS_INTEGER) RETURN NUMBER IS BEGIN RETURN NULL; END;
        PROCEDURE k(a NUMBER, b NUMBER) IS BEGIN NULL; END;
        PROCEDURE k(a VARCHAR2, b VARCHAR2) IS BEGIN NULL; END;
        """;

    [Test]
    // IN goes in, OUT comes back, IN OUT does both.
    [Arguments("q('1', n5, s);", "CHAR(1) -> NUMBER argument", "NUMBER -> NUMBER(5) out-argument;VARCHAR2 -> VARCHAR2(9) out-argument", "")]
    [Arguments("q(1, s, n5);", "NUMBER(5) -> VARCHAR2 argument", "NUMBER -> VARCHAR2(9) out-argument;VARCHAR2 -> NUMBER(5) out-argument", "")]
    // Named and mixed; what is left out reports nothing.
    [Arguments("q(x => s, o => i, a => i);", "PLS_INTEGER -> NUMBER argument", "VARCHAR2 -> VARCHAR2(9) out-argument;NUMBER -> PLS_INTEGER out-argument", "")]
    [Arguments("q(1, n5, s, e => '01-JAN-20');", "CHAR(9) -> DATE argument", "NUMBER -> NUMBER(5) out-argument;VARCHAR2 -> VARCHAR2(9) out-argument", "")]
    [Arguments("q(1, 5, s);", "", "VARCHAR2 -> VARCHAR2(9) out-argument", "PLSQL0304")]
    [Arguments("q(1, n5);", "", "", "PLSQL0302")]
    [Arguments("q(1, n5, s, nope => 1);", "", "", "PLSQL0302")]
    // It is still an expression of its own.
    [Arguments("q(1, ABS('5'), s);", "CHAR(1) -> NUMBER argument", "VARCHAR2 -> VARCHAR2(9) out-argument", "PLSQL0304")]
    [Arguments("qb(b);", "", "", "")]
    [Arguments("qb(s);", "", "", "PLSQL0304")]
    // Overloads.
    [Arguments("s := g(1); n5 := g('x');", "", "VARCHAR2 -> VARCHAR2(9) assignment;NUMBER -> NUMBER(5) assignment", "")]
    [Arguments("s := h(i);", "", "NUMBER -> VARCHAR2(9) assignment", "")]
    [Arguments("s := h(n5);", "", "VARCHAR2 -> VARCHAR2(9) assignment", "")]
    [Arguments("k(1, 2); k('a', 'b');", "", "", "")]
    [Arguments("k(1, 'a');", "", "", "PLSQL0302")]
    [Arguments("k(NULL, NULL);", "", "", "PLSQL0302")]
    // The unknown argument could decide it, and that is the finding.
    [Arguments("k(nope, 1);", "", "", "PLSQL0301")]
    [Arguments("s := qb(b);", "", "", "PLSQL0304")]
    public async Task Ingest_Call_ConvertsEachWayAnArgumentGoes(string statement, string arguments, string others, string codes) {
        var result = Block(Routines, statement);
        var facts = result.Conversions.Where(static fact => fact.Member == "P").ToList();
        await Assert.That(string.Join(";", facts.Where(static fact => fact.Site == ConversionSites.Argument).Select(Brief))).IsEqualTo(arguments);
        await Assert.That(string.Join(";", facts.Where(static fact => fact.Site != ConversionSites.Argument).Select(Brief))).IsEqualTo(others);
        await Assert.That(string.Join(";", result.Coverage.Entries.Select(static entry => entry.Code))).IsEqualTo(codes);
    }

    [Test]
    public async Task Ingest_SubprogramCode_BelongsToTheSubprogram() {
        var result = Read("""
            CREATE PACKAGE BODY k IS
              FUNCTION f(a IN NUMBER := '1', o OUT NUMBER) RETURN VARCHAR2 IS
                FUNCTION inner_f RETURN DATE IS BEGIN RETURN '01-JAN-20'; END;
              BEGIN
                a := 2;
                o := '3';
                RETURN a;
              EXCEPTION WHEN OTHERS THEN
                RETURN 5;
              END;
              PROCEDURE p IS BEGIN RETURN 5; END;
            END;
            /
            """);
        await Assert.That(Describe(result)).IsEqualTo("""
            2:29-2:32 CHAR(1) -> NUMBER initializer plsql.char-to-number MayFail, EnvironmentDependent K.F
            3:50-3:61 CHAR(9) -> DATE return plsql.char-to-date MayFail, EnvironmentDependent K.F.INNER_F
            6:10-6:13 CHAR(1) -> NUMBER assignment plsql.char-to-number MayFail, EnvironmentDependent K.F
            7:12-7:13 NUMBER -> VARCHAR2 return plsql.number-to-char MayFail, EnvironmentDependent K.F
            9:12-9:13 NUMBER -> VARCHAR2 return plsql.number-to-char MayFail, EnvironmentDependent K.F
            5:5-5:6 PLSQL0304 K.F
            11:31-11:32 PLSQL0304 K.P
            """.ReplaceLineEndings("\n"));
    }

    [Test]
    public async Task Ingest_NameInSeveralScopes_MeansTheNearest() {
        var result = Read("""
            CREATE PACKAGE BODY k IS
              v DATE;
              PROCEDURE p(v NUMBER) IS
                PROCEDURE q IS v VARCHAR2(9); BEGIN v := 1; k.v := '1'; p.v := 1; END;
              BEGIN
                <<lbl>> DECLARE x v%TYPE := '1'; v BOOLEAN; BEGIN
                  v := TRUE;
                  DECLARE v PLS_INTEGER; BEGIN lbl.v := FALSE; v := '1'; END;
                END;
              END;
            END;
            /
            """);
        await Assert.That(result.Conversions.Select(static fact => $"{fact.Span.Line} {Brief(fact)}")).IsEquivalentTo([
            "4 NUMBER -> VARCHAR2(9) assignment", "4 CHAR(1) -> DATE assignment", "6 CHAR(1) -> NUMBER initializer", "8 CHAR(1) -> PLS_INTEGER assignment",
        ]);
        // p.v is a parameter that only goes in.
        await Assert.That(result.Coverage.Entries.Select(Line)).IsEquivalentTo(["4:61-4:64 PLSQL0304 K.P.Q"]);
    }

    [Test]
    public async Task Ingest_SubprogramOfABlock_IsCalledOnlyThere() {
        var result = Read("""
            CREATE PROCEDURE p IS BEGIN
              DECLARE PROCEDURE hid(x NUMBER) IS BEGIN NULL; END; BEGIN hid('1'); END;
              DECLARE PROCEDURE hid(x DATE) IS BEGIN NULL; END; BEGIN hid('1'); END;
              hid('1');
            END;
            /
            <<lbl>>
            DECLARE v NUMBER; PROCEDURE hid(x NUMBER) IS BEGIN NULL; END; BEGIN
              DECLARE v VARCHAR2(1); BEGIN lbl.v := '1'; v := '1'; END;
              hid('1');
            END;
            /
            BEGIN hid('1'); END;
            /
            """);
        await Assert.That(result.Conversions.Select(static fact => $"{fact.Span.Line} {Brief(fact)}")).IsEquivalentTo([
            "2 CHAR(1) -> NUMBER argument", "3 CHAR(1) -> DATE argument", "9 CHAR(1) -> NUMBER assignment", "10 CHAR(1) -> NUMBER argument",
        ]);
        await Assert.That(result.Coverage.Entries.Select(Line)).IsEquivalentTo(["4:3-4:6 PLSQL0301 P", "13:7-13:10 PLSQL0301 "]);
    }

    private const string Shared = "CREATE PACKAGE hr.a IS g NUMBER(3); PROCEDURE p(x NUMBER); END;\n/\n"
        + "CREATE PACKAGE BODY hr.a IS hidden NUMBER; PROCEDURE own IS BEGIN NULL; END; PROCEDURE p(x NUMBER) IS BEGIN NULL; END; END;\n/\n"
        + "CREATE PACKAGE BODY bare IS v NUMBER; PROCEDURE p(x NUMBER) IS BEGIN NULL; END; END;\n/\n"
        + "CREATE PROCEDURE hr.alone(x NUMBER) IS BEGIN NULL; END;\n/\n";

    [Test]
    [Arguments("a.g := '1';", "CHAR(1) -> NUMBER(3) assignment", "")]
    [Arguments("hr.a.g := '1';", "CHAR(1) -> NUMBER(3) assignment", "")]
    [Arguments("a.p('1');", "CHAR(1) -> NUMBER argument", "")]
    [Arguments("alone('1'); hr.alone('1');", "CHAR(1) -> NUMBER argument;CHAR(1) -> NUMBER argument", "")]
    [Arguments("DECLARE v a.g%TYPE := '1'; BEGIN NULL; END;", "CHAR(1) -> NUMBER(3) initializer", "")]
    [Arguments("other.a.g := '1';", "", "PLSQL0301")]
    // Only what the specification declares can be used outside.
    [Arguments("a.hidden := '1';", "", "PLSQL0301")]
    [Arguments("a.own;", "", "PLSQL0301")]
    // Without a specification a routine that is called is taken for public; a variable may be private.
    [Arguments("bare.p('1');", "CHAR(1) -> NUMBER argument", "")]
    [Arguments("bare.v := '1';", "", "PLSQL0301")]
    [Arguments("DECLARE a VARCHAR2(9); BEGIN a.g := 1; END;", "", "PLSQL0301")]
    public async Task Ingest_NameOfAnotherUnit_IsFoundWhereItIsPublic(string statement, string conversions, string codes) {
        foreach (var source in new[] { Shared + $"BEGIN {statement} END;\n/\n", $"BEGIN {statement} END;\n/\n" + Shared }) {
            var result = Read(source);
            await Assert.That(string.Join(";", result.Conversions.Select(Brief))).IsEqualTo(conversions);
            await Assert.That(string.Join(";", result.Coverage.Entries.Select(static entry => entry.Code))).IsEqualTo(codes);
        }
    }

    [Test]
    // The unread text does not declare G, NUMBER or LENGTH.
    [Arguments("bad DATE !! 3;", "g := '1';", 1, 1)]
    [Arguments("bad DATE !! 3;", "DECLARE z NUMBER := '1'; BEGIN g := LENGTH(5); END;", 2, 1)]
    [Arguments("bad DATE !! g;", "g := '1';", 1, 1)]
    [Arguments("bad DATE !! \"G\";", "g := '1';", 1, 1)]
    [Arguments("bad DATE !! \"g\";", "g := '1';", 1, 1)]
    [Arguments("$IF $$a $THEN g DATE; $END", "g := '1';", 0, 2)]
    [Arguments("$IF $$a $THEN \"G\" DATE; $END", "g := '1';", 0, 2)]
    [Arguments("$IF $$a $THEN \"g\" DATE; $END", "g := '1';", 1, 1)]
    // SQL*Plus may put any text for the variable.
    [Arguments("bad DATE !! &x;", "g := '1';", 0, null)]
    [Arguments("PROCEDURE bad(g !! 3) IS BEGIN g := '1'; END;", "g := '1';", 1, null)]
    [Arguments("", "FOR 3 g IN 1..2 LOOP g := '1'; END LOOP;", 0, null)]
    [Arguments("", "FOR 3 x IN 1..2 LOOP g := '1'; END LOOP;", 1, null)]
    public async Task Ingest_NameTheUnreadTextDoesNotHold_IsFoundOutside(string declarations, string statements, int conversions, int? entries) {
        var result = Read($"CREATE PACKAGE BODY u IS\n g NUMBER;\n PROCEDURE p IS {declarations}\n BEGIN {statements} END;\nEND;\n/\n");
        await Assert.That(result.Conversions.Count).IsEqualTo(conversions);
        if (entries is { } count)
            await Assert.That(result.Coverage.Entries.Count).IsEqualTo(count);
    }

    [Test]
    public async Task Ingest_NameUsedInAnUnreadDeclaration_IsLookedUpOutside() {
        var result = Read("""
            CREATE PACKAGE BODY u IS
              g NUMBER;
              PROCEDURE p IS
                a NUMBER;
                bad NUMBER !! g;
              BEGIN
                a := '1';
                bad := '2';
                g := '3';
              END;
              PROCEDURE q IS BEGIN g := '3'; END;
            END;
            /
            """);
        await Assert.That(result.Conversions.Select(static fact => fact.Span.Line)).IsEquivalentTo([7, 9, 11]);
        await Assert.That(result.Coverage.Entries.Select(Line)).IsEquivalentTo(["5:5-5:21 PLSQL0101 U.P"]);
    }

    [Test]
    public async Task Ingest_NameDeclaredTwiceInAScope_IsNotChosen() =>
        await Assert.That(Describe(Block("v NUMBER; v DATE;", "v := '1';"))).IsEqualTo("4:1-4:2 PLSQL0301 P");

    [Test]
    // The reader reads REVERSE as the keyword, because the specification is another unit.
    [Arguments("reverse NUMBER;", "FOR i IN REVERSE -1..'5' LOOP v := '1'; END LOOP;", "2:10-2:20 PLSQL0101 K.P")]
    [Arguments("reverse NUMBER;", "FOR i IN REVERSE (v)..5 LOOP v := '1'; END LOOP;", "2:10-2:20 PLSQL0101 K.P")]
    [Arguments("FUNCTION reverse(x NUMBER) RETURN NUMBER;", "FOR i IN REVERSE (v)..5 LOOP v := '1'; END LOOP;", "2:10-2:20 PLSQL0101 K.P")]
    [Arguments("reverse NUMBER;", "FOR i IN REVERSE 1..5 LOOP v := '1'; END LOOP;", "")]
    [Arguments("other NUMBER;", "FOR i IN REVERSE -1..5 LOOP v := '1'; END LOOP;", "")]
    public async Task Ingest_ReverseThatMayBeAVariable_IsNotGuessed(string declaration, string loop, string expected) {
        using var package = new PlSqlSourcePackage(("k.pkb", $"CREATE PACKAGE BODY k IS v NUMBER; PROCEDURE p IS BEGIN\n{loop}\nEND; END;\n/\n"), ("k.pks", $"CREATE PACKAGE k IS {declaration} END;\n/\n"));
        var result = package.Ingest();
        var entries = result.Coverage.Entries.Where(static entry => entry.Code != "PLSQL0110").Select(Line);
        await Assert.That(string.Join("\n", entries)).IsEqualTo(expected);
        // The loop's own statements mean the same either way, and so does the upper bound.
        await Assert.That(result.Conversions.Any(static fact => fact is { Site: "assignment", SourceType: "CHAR(1)", TargetType: "NUMBER" })).IsTrue();
        await Assert.That(result.Conversions.Any(static fact => fact.TargetType == "PLS_INTEGER")).IsEqualTo(loop.Contains("'5'", StringComparison.Ordinal));
    }

    [Test]
    public async Task Ingest_ReverseVariableOfThePackageBody_IsNotGuessed() {
        // The body is this unit, so the reader sees it itself and reads a subtraction.
        var result = Read("CREATE PACKAGE BODY k IS reverse NUMBER; PROCEDURE p IS BEGIN\nFOR i IN REVERSE -1..5 LOOP NULL; END LOOP;\nEND; END;\n/\n");
        await Assert.That(Describe(result)).IsEqualTo("2:10-2:20 NUMBER -> PLS_INTEGER operand plsql.numeric.lossy Lossy, MayFail K.P");
    }

    [Test]
    public async Task Ingest_CursorLoopOverAQuery_HasTheRowOfIt() {
        var result = Block("v NUMBER; CURSOR c IS SELECT 1 a FROM dual; w c%ROWTYPE;", "FOR r IN (SELECT a FROM t) LOOP v := r.a; v := r.b + '1'; v := '2'; END LOOP; v := w.a;");
        await Assert.That(result.Coverage.Entries.Select(static entry => entry.Code)).IsEquivalentTo(["PLSQL0301", "PLSQL0301"]);
        await Assert.That(result.Conversions.Select(Brief)).IsEquivalentTo(["CHAR(1) -> NUMBER assignment"]);
    }

    [Test]
    public async Task Ingest_UseOfAnUnresolvedAnchor_AddsNoEntry() {
        var result = Block("a t.c%TYPE; b t%ROWTYPE; n NUMBER;", "n := a;\na := n;\nn := a + 1;\nn := b.x;\nn := LENGTH(a) + '1';\nIF a = b.y THEN NULL; END IF;");
        await Assert.That(result.Coverage.Entries.Select(Line)).IsEquivalentTo(["2:3-2:11 PLSQL0301 P", "2:15-2:24 PLSQL0301 P"]);
        await Assert.That(result.Conversions.Select(Brief)).IsEquivalentTo(["CHAR(1) -> NUMBER operand"]);
    }

    [Test]
    // A subprogram is visible from its declaration on, and before it a name means what it means outside.
    [Arguments("FUNCTION f(x NUMBER) RETURN NUMBER; FUNCTION f(x NUMBER) RETURN NUMBER IS BEGIN RETURN 1; END;", "v NUMBER := f('1'); FUNCTION f(x DATE) RETURN DATE IS BEGIN RETURN NULL; END;", "CHAR(1) -> NUMBER argument", "")]
    [Arguments("", "v NUMBER := f('1'); FUNCTION f(x DATE) RETURN DATE IS BEGIN RETURN NULL; END;", "", "PLSQL0301")]
    [Arguments("", "FUNCTION f(x DATE) RETURN NUMBER; v NUMBER := f('1'); FUNCTION f(x DATE) RETURN NUMBER IS BEGIN RETURN NULL; END;", "CHAR(1) -> DATE argument", "")]
    [Arguments("", "FUNCTION f(x DATE) RETURN NUMBER IS BEGIN RETURN f('1'); END;", "CHAR(1) -> DATE argument", "")]
    [Arguments("", "v NUMBER := LENGTH(1); FUNCTION length(x DATE) RETURN NUMBER IS BEGIN RETURN NULL; END;", "NUMBER -> VARCHAR2 argument", "")]
    // A later overload takes no part.
    [Arguments("", "FUNCTION f(x DATE) RETURN NUMBER IS BEGIN RETURN NULL; END; v NUMBER := f('1'); FUNCTION f(x VARCHAR2) RETURN NUMBER IS BEGIN RETURN NULL; END;", "CHAR(1) -> DATE argument", "")]
    // Types, cursors and exceptions follow the same rule.
    [Arguments("SUBTYPE t IS NUMBER;", "v t := '1'; SUBTYPE t IS DATE;", "CHAR(1) -> NUMBER initializer", "")]
    [Arguments("", "v t := '1'; SUBTYPE t IS DATE;", "", "PLSQL0301")]
    [Arguments("", "v BOOLEAN := c%FOUND; TYPE r IS RECORD (a NUMBER); CURSOR c RETURN r;", "", "PLSQL0301")]
    [Arguments("", "v NUMBER := e; e EXCEPTION;", "", "PLSQL0301")]
    public async Task Ingest_NameBeforeItsDeclaration_MeansTheOuterOne(string outer, string declarations, string conversions, string codes) {
        var result = Read($"CREATE PACKAGE k IS END;\n/\nCREATE PACKAGE BODY k IS {outer} PROCEDURE p IS {declarations} BEGIN NULL; END; END;\n/\n");
        await Assert.That(string.Join(";", result.Conversions.Select(Brief))).IsEqualTo(conversions);
        await Assert.That(string.Join(";", result.Coverage.Entries.Select(static entry => entry.Code))).IsEqualTo(codes);
    }

    private const string Later = "PROCEDURE q IS BEGIN f('1'); END; PROCEDURE f(x NUMBER) IS BEGIN NULL; END;";

    [Test]
    [Arguments("CREATE PACKAGE k IS PROCEDURE f(x NUMBER); END;\n/\n", Later, "", "CHAR(1) -> NUMBER argument", "")]
    [Arguments("CREATE PACKAGE k IS END;\n/\n", Later, "", "", "PLSQL0301")]
    // The specification is not here. The body compiles, so it declares the routine, unless the name also means another.
    [Arguments("", Later, "", "CHAR(1) -> NUMBER argument", "")]
    [Arguments("", Later, "CREATE PROCEDURE f(x DATE) IS BEGIN NULL; END;\n/\n", "", "PLSQL0301")]
    [Arguments("", "PROCEDURE f(x DATE) IS BEGIN NULL; END; PROCEDURE q IS BEGIN f('1'); END; PROCEDURE f(x VARCHAR2) IS BEGIN NULL; END;", "", "", "PLSQL0302")]
    [Arguments("", "PROCEDURE f(x DATE) IS BEGIN NULL; END; PROCEDURE q IS BEGIN f(SYSDATE); f(TRUE); END; PROCEDURE f(x BOOLEAN) IS BEGIN NULL; END;", "", "", "")]
    public async Task Ingest_RoutineBeforeItsBody_IsVisibleWhenTheSpecificationDeclaresIt(string specification, string body, string standalone, string conversions, string codes) {
        var result = Read($"{specification}CREATE PACKAGE BODY k IS {body} END;\n/\n{standalone}");
        await Assert.That(string.Join(";", result.Conversions.Select(Brief))).IsEqualTo(conversions);
        await Assert.That(string.Join(";", result.Coverage.Entries.Select(static entry => entry.Code))).IsEqualTo(codes);
    }

    [Test]
    [Arguments("CREATE PROCEDURE p IS BEGIN\n<<a>> <<b>> DECLARE v NUMBER; BEGIN {0} END;\nEND;\n/\n")]
    [Arguments("<<a>> <<b>> DECLARE v NUMBER; BEGIN {0} END;\n/\n")]
    [Arguments("BEGIN\n<<a>> <<b>> FOR v IN 1..2 LOOP DECLARE v DATE; n NUMBER; BEGIN n := LENGTH(a.v) + LENGTH(b.v); END; END LOOP;\nEND;\n/\n")]
    public async Task Ingest_EveryStackedLabel_QualifiesTheNames(string source) {
        var result = Read(source.Replace("{0}", "DECLARE v DATE; BEGIN a.v := '1'; b.v := '2'; END;", StringComparison.Ordinal));
        await Assert.That(result.Coverage.Entries.Select(Line)).IsEmpty();
        await Assert.That(result.Conversions.Count).IsEqualTo(2);
        await Assert.That(result.Conversions.Any(static fact => fact.SourceType == "DATE" || fact.TargetType == "DATE")).IsFalse();
    }

    [Test]
    [Arguments("bad NUMBER !! reverse;", 1)]
    [Arguments("$IF $$a $THEN reverse NUMBER; $END", 0)]
    [Arguments("bad NUMBER !! &x;", 0)]
    [Arguments("bad NUMBER !! other;", 1)]
    public async Task Ingest_ReverseThatUnreadTextMayDeclare_IsNotGuessed(string declaration, int bounds) {
        var result = Read($"CREATE PACKAGE k IS {declaration} END;\n/\nCREATE PACKAGE BODY k IS PROCEDURE p IS BEGIN\nFOR i IN REVERSE ('1')..5 LOOP NULL; END LOOP;\nEND; END;\n/\n");
        await Assert.That(result.Conversions.Select(Brief)).IsEquivalentTo(Enumerable.Repeat("CHAR(1) -> PLS_INTEGER operand", bounds));
        await Assert.That(result.Coverage.Entries.Where(static entry => entry.Member == "K.P").Select(static entry => $"{entry.Code} {entry.Span!.Line}:{entry.Span.Column}"))
            .IsEquivalentTo(Enumerable.Repeat("PLSQL0101 4:10", 1 - bounds));
    }

    [Test]
    // A result is NULL only when an operand is.
    [Arguments("v CLOB NOT NULL := TO_CLOB('a');", false)]
    [Arguments("v RAW(4) NOT NULL := HEXTORAW('AB');", false)]
    [Arguments("v VARCHAR2(4) NOT NULL := RAWTOHEX(HEXTORAW('AB'));", false)]
    [Arguments("v BOOLEAN NOT NULL := 'a' LIKE 'b';", false)]
    [Arguments("v BOOLEAN NOT NULL := 'a' NOT LIKE 'b' ESCAPE 'c';", false)]
    [Arguments("SUBTYPE line IS VARCHAR2(9) NOT NULL; FUNCTION f RETURN line IS BEGIN RETURN SQLERRM; END;", false)]
    [Arguments("s VARCHAR2(9); v BOOLEAN NOT NULL := s LIKE 'b';", true)]
    [Arguments("s VARCHAR2(9); v CLOB NOT NULL := TO_CLOB(s);", true)]
    // The result can be the empty string, which is NULL.
    [Arguments("v VARCHAR2(9) NOT NULL := SUBSTR('abc', 9, 1);", true)]
    [Arguments("v VARCHAR2(9) NOT NULL := TRIM(' ');", true)]
    [Arguments("SUBTYPE line IS VARCHAR2(9) NOT NULL; FUNCTION f RETURN line IS BEGIN RETURN REPLACE('a', 'a'); END;", true)]
    [Arguments("SUBTYPE line IS VARCHAR2(9) NOT NULL; FUNCTION f RETURN line IS BEGIN RETURN LPAD('a', 0); END;", true)]
    [Arguments("SUBTYPE line IS VARCHAR2(9) NOT NULL; FUNCTION f RETURN line IS BEGIN RETURN TO_CHAR(SYSDATE, 'FM'); END;", true)]
    [Arguments("SUBTYPE line IS VARCHAR2(9) NOT NULL; FUNCTION f RETURN line IS BEGIN RETURN TO_CHAR(SYSDATE); END;", false)]
    // A LOB can be empty without being NULL.
    [Arguments("c CLOB NOT NULL := TO_CLOB('a'); SUBTYPE line IS VARCHAR2(9) NOT NULL; FUNCTION f RETURN line IS BEGIN RETURN TO_CHAR(c); END;", true)]
    [Arguments("c CLOB NOT NULL := TO_CLOB('a'); v CLOB NOT NULL := TO_CLOB(c);", false)]
    [Arguments("c CLOB NOT NULL := TO_CLOB('a'); v CLOB NOT NULL := UPPER(LOWER(c));", false)]
    [Arguments("c CLOB NOT NULL := TO_CLOB('a'); v NUMBER NOT NULL := LENGTH(c);", false)]
    [Arguments("c CLOB NOT NULL := TO_CLOB('a'); v NUMBER NOT NULL := INSTR(c, 'a');", false)]
    [Arguments("c CLOB; v NUMBER NOT NULL := LENGTH(c);", true)]
    [Arguments("c CLOB NOT NULL := TO_CLOB('a'); v NUMBER NOT NULL := ASCII(c);", true)]
    public async Task Ingest_BuiltInOfOperandsThatAreNotNull_IsNullOnlyWhenItsResultCanBe(string declarations, bool canBeNull) {
        var result = Block(declarations, "NULL;");
        await Assert.That(result.Coverage.Entries).IsEmpty();
        await Assert.That(result.Conversions.Any(static fact => fact.TargetType.EndsWith("NOT NULL", StringComparison.Ordinal) && !fact.SourceType.EndsWith("NOT NULL", StringComparison.Ordinal))).IsEqualTo(canBeNull);
    }

    private const string Digits38 = "12345678901234567890123456789012345678";

    [Test]
    [Arguments("NUMBER(38)", "12345678901234567890123456789", "")]
    [Arguments("NUMBER(38)", "-" + Digits38, "")]
    [Arguments("NUMBER(38)", "000" + Digits38 + ".000", "")]
    [Arguments("NUMBER(38,37)", "1.2345678901234567890123456789012345678", "")]
    [Arguments("NUMBER(38)", "1e37", "")]
    [Arguments("NUMBER(38)", "1000e-3", "")]
    [Arguments("NUMBER(38)", "1.2E+1", "")]
    [Arguments("NUMBER(1,-40)", "1e40", "")]
    [Arguments("NUMBER", "1e125", "")]
    [Arguments("NUMBER", "1e-130", "")]
    [Arguments("NUMBER(28)", "12345678901234567890123456789", "NUMBER(29) plsql.numeric.narrowing")]
    [Arguments("NUMBER(38)", "1e38", "NUMBER(1,-38) plsql.numeric.narrowing")]
    [Arguments("NUMBER(38)", Digits38 + ".5", "NUMBER plsql.numeric.narrowing-unproven")]
    [Arguments("PLS_INTEGER", "12345678901234567890123456789", "NUMBER(29) plsql.numeric.narrowing")]
    // Oracle truncates a longer literal, and refuses an exponent that is out of range.
    [Arguments("NUMBER(38)", Digits38 + "9", "NUMBER plsql.numeric.narrowing-unproven")]
    [Arguments("NUMBER(38)", "1e999999999999999999999", "NUMBER plsql.numeric.narrowing-unproven")]
    [Arguments("NUMBER(38)", "1e-999999999999999999999", "NUMBER plsql.numeric.narrowing-unproven")]
    public async Task Ingest_NumberLiteralOfAnyLength_IsJudgedByItsValue(string type, string literal, string expected) {
        var result = Block($"v {type} := {literal};", "NULL;");
        await Assert.That(result.Coverage.Entries).IsEmpty();
        await Assert.That(string.Join(";", result.Conversions.Select(static fact => $"{fact.SourceType} {fact.Category}"))).IsEqualTo(expected);
    }

    [Test]
    [Arguments("", "TYPE rec IS RECORD (n NUMBER); CURSOR c(p NUMBER := '1') RETURN rec; CURSOR c(p NUMBER := '1') RETURN rec IS SELECT 1 FROM dual;")]
    [Arguments("TYPE rec IS RECORD (n NUMBER); CURSOR c(p NUMBER := '1') RETURN rec;", "CURSOR c(p NUMBER := '1') RETURN rec IS SELECT 1 FROM dual;")]
    public async Task Ingest_CursorDeclaredAndThenDefined_IsOne(string specification, string body) {
        var result = Read($"CREATE PACKAGE k IS {specification} END;\n/\nCREATE PACKAGE BODY k IS {body} PROCEDURE p IS w c%ROWTYPE; BEGIN w.n := '2'; IF c%FOUND THEN NULL; END IF; END; END;\n/\n");
        await Assert.That(result.Coverage.Entries.Select(Line)).IsEmpty();
        // The default is stated in both, and is one conversion.
        await Assert.That(result.Conversions.Select(Brief)).IsEquivalentTo(["CHAR(1) -> NUMBER initializer", "CHAR(1) -> NUMBER assignment"]);
    }

    [Test]
    public async Task Ingest_CursorDefinedTwice_IsNotChosen() =>
        await Assert.That(Block("CURSOR c IS SELECT 1 FROM dual; CURSOR c IS SELECT 1 FROM dual;", "IF c%FOUND THEN NULL; END IF;").Coverage.Entries.Select(static entry => entry.Code))
            .IsEquivalentTo(["PLSQL0301"]);

    [Test]
    [Arguments("10", "")]
    [Arguments("2147483647", "")]
    [Arguments("0", "2:18-2:19 PLSQL0101 P")]
    [Arguments("-1", "2:18-2:20 PLSQL0101 P")]
    [Arguments("2147483648", "2:18-2:28 PLSQL0101 P")]
    [Arguments("1.5", "2:18-2:21 PLSQL0101 P")]
    [Arguments("n + nope('1' + 2)", "2:18-2:35 PLSQL0101 P")]
    public async Task Ingest_VarrayLimit_IsAPositiveIntegerLiteral(string limit, string expected) =>
        await Assert.That(Describe(Block($"TYPE t IS VARRAY({limit}) OF NUMBER; v t;", "NULL;"))).IsEqualTo(expected);

    private const string Constructed = "TYPE rec IS RECORD (id NUMBER, nm VARCHAR2(5), d NUMBER := 1); TYPE lst IS TABLE OF NUMBER; TYPE map IS TABLE OF NUMBER INDEX BY PLS_INTEGER; r rec; l lst; m map;";

    [Test]
    [Arguments("r := rec('1', 'abcdef', 3);", "CHAR(1) -> NUMBER argument;CHAR(6) -> VARCHAR2(5) argument", "")]
    [Arguments("r := rec(d => '1', id => 2, nm => 'a');", "CHAR(1) -> NUMBER argument", "")]
    [Arguments("r := rec('1', d => 1, nm => 'a');", "CHAR(1) -> NUMBER argument", "")]
    [Arguments("r := rec(id => '1', 'a', 3);", "", "4:6-4:9 PLSQL0302 P")]
    [Arguments("r := rec('1', 'a', 3, id => 1);", "", "4:6-4:9 PLSQL0302 P")]
    [Arguments("r := rec(id => '1', id => 1, nm => 'a');", "", "4:6-4:9 PLSQL0302 P")]
    [Arguments("r := rec(id => '1', nope => 1, nm => 'a');", "", "4:6-4:9 PLSQL0302 P")]
    [Arguments("r := rec('1', 'a', 3, 4);", "", "4:6-4:9 PLSQL0302 P")]
    [Arguments("r := rec('1');", "", "4:6-4:9 PLSQL0302 P")]
    // 19c does not say that a field left out has its default.
    [Arguments("r := rec('1', 'a');", "", "4:6-4:9 PLSQL0302 P")]
    [Arguments("r := rec('1' + 2);", "CHAR(1) -> NUMBER operand", "4:6-4:9 PLSQL0302 P")]
    [Arguments("l := lst(); l := lst('1');", "CHAR(1) -> NUMBER argument", "")]
    [Arguments("l := lst(x => '1');", "", "4:6-4:9 PLSQL0302 P")]
    // An associative array has no constructor, and its elements need their indexes.
    [Arguments("m := map();", "", "")]
    [Arguments("m := map('1');", "", "4:6-4:9 PLSQL0302 P")]
    public async Task Ingest_Constructor_TakesEachPartOnce(string statement, string conversions, string entries) {
        var result = Block(Constructed, statement);
        await Assert.That(string.Join(";", result.Conversions.Select(Brief))).IsEqualTo(conversions);
        await Assert.That(string.Join("\n", result.Coverage.Entries.Select(Line))).IsEqualTo(entries);
    }

    [Test]
    [Arguments("q(a => '1', 2);")]
    [Arguments("q('1', a => 1);")]
    [Arguments("q(a => '1', a => 1);")]
    [Arguments("q('1', 2, 3);")]
    [Arguments("q(b => '1');")]
    public async Task Ingest_CallWhoseArgumentsDoNotFit_IsOneEntry(string statement) {
        var result = Block("PROCEDURE q(a NUMBER, b NUMBER := 1) IS BEGIN NULL; END;", statement);
        await Assert.That(result.Conversions).IsEmpty();
        await Assert.That(result.Coverage.Entries.Select(Line)).IsEquivalentTo(["4:1-4:2 PLSQL0302 P"]);
    }

    // Internal: it turns a defect of the binder into an entry, so no source can reach it.
    [Test]
    public async Task Check_ExpressionWithoutATypeOrAReason_IsAnEntry() {
        var set = PlSqlSourceSet.Read([("a.sql", "BEGIN x := y; END;")]);
        var scope = new PlSqlScope(set.Documents[0], new(0, 6), name: null, "P", parent: null);
        var root = new Constant(null);
        PlSqlOperand Operand(int token, bool isNull = false, bool isExplainedElsewhere = false) =>
            new(root, null, scope, new(token, token + 1)) { IsNull = isNull, IsExplainedElsewhere = isExplainedElsewhere };

        await Assert.That(PlSqlSafetyNet.Check(root, [Operand(3)], []).Select(Line)).IsEquivalentTo(["1:12-1:13 PLSQL0901 P"]);
        await Assert.That(PlSqlSafetyNet.Check(root, [Operand(3, isNull: true), Operand(3, isExplainedElsewhere: true)], [])).IsEmpty();
        CoverageLedgerEntry At(int column) => new(CoverageEntryKind.ReferenceUnresolved, "name", "PLSQL0301", "a.sql", new("a.sql", 1, column, 1, column + 1), "P");
        await Assert.That(PlSqlSafetyNet.Check(root, [Operand(3)], [At(12)])).IsEmpty();
        await Assert.That(PlSqlSafetyNet.Check(root, [Operand(3)], [At(1)]).Count).IsEqualTo(1);
        // The shared pass would never see it, whatever its type.
        await Assert.That(PlSqlSafetyNet.Check(new Constant(null), [Operand(3, isNull: true)], [At(12)]).Select(Line)).IsEquivalentTo(["1:12-1:13 PLSQL0901 P"]);
    }

    // Internal for the same reason: an expression that the lowering forgets.
    [Test]
    public async Task CheckVisited_ExpressionThatIsNotLowered_IsAnEntryUnlessOneCoversIt() {
        var set = PlSqlSourceSet.Read([("a.sql", "DECLARE v NUMBER := y; BEGIN NULL; END;")]);
        var forgotten = PlSqlSafetyNet.CheckVisited(set.Documents, new HashSet<PlSqlSyntax>(), []);
        await Assert.That(forgotten.Select(static entry => $"{entry.Code} {entry.Span!.Column}-{entry.Span.EndColumn}")).IsEquivalentTo(["PLSQL0901 21-22"]);
        CoverageLedgerEntry At(int start, int end) => new(CoverageEntryKind.ReferenceUnresolved, "name", "PLSQL0301", "a.sql", new("a.sql", 1, start, 1, end), "P");
        await Assert.That(PlSqlSafetyNet.CheckVisited(set.Documents, new HashSet<PlSqlSyntax>(), [At(9, 23)])).IsEmpty();
        // Beside it is not over it.
        await Assert.That(PlSqlSafetyNet.CheckVisited(set.Documents, new HashSet<PlSqlSyntax>(), [At(9, 21)]).Count).IsEqualTo(1);
    }
}
