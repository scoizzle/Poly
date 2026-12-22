using Poly.Extensions.Ingestion;

using static Poly.Tests.PlSql.PlSqlSchemaFixture;
using static Poly.Tests.PlSql.PlSqlSourcePackage;

namespace Poly.Tests.PlSql;

/// <summary>Cursors and cursor variables, BULK COLLECT, FORALL and RETURNING.</summary>
public class PlSqlCursorTests {
    private const string Tables = Ddl + """

        CREATE TABLE orders (order_id NUMBER(10) NOT NULL, cust_id VARCHAR2(10) NOT NULL, placed DATE, note VARCHAR2(20), amount NUMBER(10,2), odd SDO_GEOMETRY);
        CREATE TABLE tags (code VARCHAR2(10) NOT NULL);
        """;

    private const string Variables = "n NUMBER; i PLS_INTEGER; s VARCHAR2(10); d DATE; vn VARCHAR2(10) NOT NULL := 'x'; TYPE two IS RECORD (a NUMBER, b VARCHAR2(9)); t two; "
        + "TYPE nums IS TABLE OF NUMBER; ns nums; TYPE twos IS TABLE OF two INDEX BY PLS_INTEGER; ts twos; TYPE names IS TABLE OF NUMBER INDEX BY VARCHAR2(9); ms names; rc SYS_REFCURSOR;";

    // The declarations are line 3, the statements line 5.
    [Test]
    [Arguments("CURSOR c IS SELECT code FROM customers WHERE code = 1;", "NULL;", "?")]
    [Arguments("CURSOR c IS (SELECT code FROM customers WHERE code = 1);", "NULL;", "?")]
    [Arguments("CURSOR c(p NUMBER, code DATE) IS SELECT 1 a FROM tags WHERE code = p AND c.p = '1' AND c.code = '1';", "NULL;", "?")]
    [Arguments("CURSOR c IS SELECT code, cust_id AS id, balance + 1, balance + 2 total, (nick), c.created_on FROM customers c;", "FOR r IN c LOOP n := r.code; s := r.id; s := r.total; s := r.nick; s := r.created_on; END LOOP;", "?")]
    [Arguments("CURSOR c IS SELECT c.code, t.code, ROWID AS rid FROM customers c, tags t;", "FOR r IN c LOOP n := r.code; END LOOP;", "?")]
    [Arguments("CURSOR c IS SELECT ROWID, ROWNUM, sq.NEXTVAL, s, SYSDATE FROM customers;", "FOR r IN c LOOP s := r.rowid; s := r.rownum; s := r.nextval; n := r.s; n := r.sysdate; END LOOP;", "?")]
    [Arguments("CURSOR c IS SELECT * FROM tags; r c%ROWTYPE; TYPE k IS RECORD (c DATE); v k;", "n := r.code; v := r;", "?")]
    [Arguments("CURSOR c IS SELECT * FROM nowhere; r c%ROWTYPE;", "FETCH c INTO r; n := r.code; FETCH c INTO n, n;", "?")]
    [Arguments("CURSOR c IS SELECT code FROM nowhere; r c%ROWTYPE;", "FETCH c INTO r; n := r.code; n := r.other;", "?")]
    [Arguments("CURSOR c IS SELECT NULL x FROM dual;", "FETCH c INTO n;", "?")]
    [Arguments("CURSOR c IS SELECT 1 FROM dual UNION SELECT 2 FROM dual; r c%ROWTYPE;", "OPEN c; FETCH c INTO n; s := r.x; n := '1'; CLOSE c;", "?")]
    [Arguments("CURSOR c;", "FETCH c INTO n;", "?")]
    [Arguments("CURSOR c RETURN two IS SELECT cust_id, code FROM customers;", "FETCH c INTO s, n;", "?")]
    [Arguments("CURSOR c RETURN two IS SELECT code, cust_id FROM customers;", "NULL;", "?")]
    [Arguments("CURSOR c RETURN two IS SELECT cust_id FROM customers;", "NULL;", "?")]
    [Arguments("CURSOR c RETURN customers%ROWTYPE IS SELECT * FROM customers; CURSOR e RETURN c%ROWTYPE;", "FOR r IN e LOOP n := r.code; END LOOP;", "?")]
    [Arguments("CURSOR c RETURN NUMBER IS SELECT 1 FROM dual;", "FETCH c INTO s;", "?")]
    [Arguments("CURSOR c IS SELECT code FROM customers WHERE cust_id = (SELECT MAX(cust_id) FROM orders o WHERE o.note = code) FOR UPDATE;", "FETCH c INTO n;", "?")]
    public async Task Ingest_Cursor_HasTheRowOfItsQuery(string declarations, string statements, string expected) =>
        await Assert.That(Show(declarations, statements)).IsEqualTo(expected);

    [Test]
    [Arguments("CURSOR c(p NUMBER, q DATE := SYSDATE) IS SELECT 1 a FROM dual;", "OPEN c('1'); OPEN c(q => '2', p => 1); OPEN c(1); CLOSE c;", "?")]
    [Arguments("CURSOR c(p NUMBER, q DATE := SYSDATE) IS SELECT 1 a FROM dual;", "OPEN c; OPEN c(1, d, 3); OPEN c(x => '1' + 1);", "?")]
    [Arguments("CURSOR c(p NUMBER) IS SELECT 1 a FROM dual;", "FOR r IN c('1') LOOP s := r.a; END LOOP; FOR r IN c LOOP s := r.a; END LOOP;", "?")]
    [Arguments("CURSOR c IS SELECT 1 a FROM dual;", "OPEN n; OPEN nope; OPEN rc; OPEN rc(1); CLOSE rc; CLOSE n; CLOSE nope;", "?")]
    [Arguments("CURSOR c IS SELECT 1 a FROM dual;", "FOR r IN rc LOOP s := r.a; n := '1'; END LOOP; FOR r IN n LOOP NULL; END LOOP; FOR r IN nope('1') LOOP NULL; END LOOP;", "?")]
    [Arguments("r DATE;", "FOR r IN (SELECT code, r x FROM customers WHERE code = 1) LOOP n := r.code; s := r.x; r.code := n; END LOOP; s := r;", "?")]
    [Arguments("r DATE;", "FOR r IN (SELECT 1 a FROM dual UNION SELECT 2 FROM dual) LOOP n := r.a; n := '1'; END LOOP; s := r;", "?")]
    [Arguments("r DATE;", "FOR r IN ((SELECT code FROM customers)) LOOP n := r.code; END LOOP;", "?")]
    [Arguments("r DATE;", "FOR r IN (SELECT code FROM customers) LOOP FOR r IN (SELECT r.code || 1 x FROM dual) LOOP n := r.x; END LOOP; n := r.code; END LOOP;", "?")]
    [Arguments("r DATE;", "FOR r IN (SELECT code, balance FROM customers) LOOP t := r; UPDATE customers SET code = r.balance WHERE code = r.balance; END LOOP;", "?")]
    public async Task Ingest_OpenOrLoop_ConvertsTheArgumentsAndDeclaresTheRow(string declarations, string statements, string expected) =>
        await Assert.That(Show(declarations, statements)).IsEqualTo(expected);

    [Test]
    [Arguments("CURSOR c IS SELECT code, cust_id, created_on FROM customers;", "FETCH c INTO n, s, d; FETCH c INTO n, s; FETCH c INTO t; FETCH c INTO vn, n, d; FETCH c INTO n, 1, d;", "?")]
    [Arguments("CURSOR c IS SELECT code, balance FROM customers; r c%ROWTYPE;", "FETCH c INTO r; FETCH c INTO t; FETCH c INTO nope;", "?")]
    [Arguments("CURSOR c IS SELECT code, balance FROM customers; TYPE rows IS TABLE OF c%ROWTYPE; r rows;", "FETCH c BULK COLLECT INTO r LIMIT 100; FETCH c BULK COLLECT INTO ns, ns LIMIT '5'; FETCH c BULK COLLECT INTO ts; FETCH c BULK COLLECT INTO ns; n := r(1).code;", "?")]
    [Arguments("CURSOR c IS SELECT code FROM customers;", "FETCH c BULK COLLECT INTO ns LIMIT n; FETCH c BULK COLLECT INTO n; FETCH c BULK COLLECT INTO ms; FETCH n INTO s; FETCH nope INTO s;", "?")]
    [Arguments("TYPE strong IS REF CURSOR RETURN two; v strong;", "OPEN rc FOR SELECT code FROM customers WHERE code = 1; FETCH rc INTO n; FETCH rc BULK COLLECT INTO ns; CLOSE rc;", "?")]
    [Arguments("TYPE strong IS REF CURSOR RETURN two; v strong;", "OPEN v FOR SELECT cust_id, code FROM customers; FETCH v INTO s, n; OPEN v FOR SELECT code, code FROM customers; OPEN v FOR (SELECT 1 FROM dual);", "?")]
    [Arguments("TYPE strong IS REF CURSOR RETURN two; v strong;", "OPEN v FOR SELECT NULL, 'x' FROM dual; OPEN v FOR SELECT * FROM nowhere; OPEN n FOR SELECT 1 + '1' FROM dual; OPEN rc FOR 'select 1'; OPEN rc FOR SELECT 1 FROM dual UNION SELECT 2 FROM dual;", "?")]
    [Arguments("CURSOR c IS SELECT 1 a FROM dual;", "OPEN c FOR SELECT 1 FROM dual; OPEN :b FOR SELECT code + 1 FROM customers; FETCH :b INTO n;", "?")]
    [Arguments("CURSOR c IS SELECT code FROM customers; w c%ROWTYPE;", "DELETE FROM customers WHERE CURRENT OF c; IF c%ROWCOUNT > '1' THEN CLOSE c; END IF;", "?")]
    public async Task Ingest_Fetch_ConvertsEachColumnToItsTarget(string declarations, string statements, string expected) =>
        await Assert.That(Show(declarations, statements)).IsEqualTo(expected);

    [Test]
    [Arguments("SELECT code BULK COLLECT INTO ns FROM customers; SELECT code, balance BULK COLLECT INTO ns, ns FROM customers; SELECT code, balance BULK COLLECT INTO ts FROM customers;", "?")]
    [Arguments("SELECT code bulk BULK COLLECT INTO ns FROM customers; SELECT code, balance BULK COLLECT INTO ns FROM customers; SELECT code BULK COLLECT INTO ts FROM customers;", "?")]
    [Arguments("SELECT code BULK COLLECT INTO n FROM customers; SELECT cust_id BULK COLLECT INTO ms FROM customers; SELECT * BULK COLLECT INTO nope FROM tags; SELECT * BULK COLLECT INTO ns FROM nowhere;", "?")]
    public async Task Ingest_BulkCollect_ConvertsToTheElement(string statements, string expected) =>
        await Assert.That(Show("", statements)).IsEqualTo(expected);

    [Test]
    [Arguments("INSERT INTO tags VALUES ('a') RETURNING code, code || 1 INTO n, vn; INSERT INTO tags (code) VALUES (n) RETURN code INTO vn;", "?")]
    [Arguments("UPDATE customers SET code = 'a' WHERE code = 1 RETURNING code, balance INTO t; UPDATE customers c SET code = 'a' RETURNING c.code, n BULK COLLECT INTO ns, ns;", "?")]
    [Arguments("DELETE FROM customers RETURNING code INTO n; DELETE customers RETURN MAX(code) INTO vn; DELETE FROM customers RETURNING code BULK COLLECT INTO ns;", "?")]
    [Arguments("DELETE FROM customers RETURNING code, nick INTO n; DELETE FROM customers RETURNING nope INTO n; DELETE FROM nowhere RETURNING code, n INTO n, n;", "?")]
    [Arguments("UPDATE customers SET ROW = t RETURNING cust_id INTO s; INSERT INTO tags SELECT 'a' FROM dual RETURNING code INTO n; DELETE FROM customers RETURNING code INTO;", "?")]
    public async Task Ingest_Returning_ConvertsWhatTheChangedRowsHold(string statements, string expected) =>
        await Assert.That(Show("", statements)).IsEqualTo(expected);

    [Test]
    [Arguments("i DATE;", "FORALL i IN 1..ns.COUNT INSERT INTO tags VALUES (ns(i)); s := i;", "?")]
    [Arguments("", "FORALL k IN '1'..n UPDATE customers SET code = ns(k) WHERE code = k RETURNING code BULK COLLECT INTO ns;", "?")]
    [Arguments("", "FORALL k IN INDICES OF ns SAVE EXCEPTIONS DELETE FROM customers WHERE code = ns(k); FORALL k IN INDICES OF ts BETWEEN '1' AND 9 DELETE FROM customers WHERE code = ts(k).a;", "?")]
    [Arguments("TYPE ints IS TABLE OF PLS_INTEGER; x ints;", "FORALL k IN VALUES OF x DELETE FROM customers WHERE cust_id = ns(k); FORALL k IN VALUES OF ns DELETE FROM customers WHERE code = 1; FORALL k IN INDICES OF ms DELETE FROM tags; FORALL k IN INDICES OF n DELETE FROM tags;", "?")]
    [Arguments("", "FORALL k IN 1..2 EXECUTE IMMEDIATE 'x' USING ns(k), '1' + 1; FORALL k IN 1..'2' MERGE INTO tags t USING dual ON (1 = 1) WHEN MATCHED THEN UPDATE SET code = 1; FORALL k IN 1..2 SELECT 1 INTO n FROM dual;", "?")]
    [Arguments("", "FORALL k IN 1 DELETE FROM customers WHERE code = 1; FORALL k IN 1..2 DELETE FROM (SELECT 1 FROM dual); FORALL k IN 1..2 INSERT INTO tags VALUES ts(k);", "?")]
    public async Task Ingest_ForAll_ReadsItsRangeAndRepeatsItsStatement(string declarations, string statements, string expected) =>
        await Assert.That(Show(declarations, statements)).IsEqualTo(expected);

    // A cursor of another package, and one whose query is in the body only.
    [Test]
    [Arguments("CURSOR c(p NUMBER := '1') RETURN tags%ROWTYPE;", "CURSOR c(p NUMBER := '1') RETURN tags%ROWTYPE IS SELECT code FROM customers WHERE code = p;", "?")]
    [Arguments("CURSOR c(p NUMBER) IS SELECT code FROM customers WHERE code = p;", "", "?")]
    [Arguments("CURSOR c(p NUMBER);", "CURSOR c(p NUMBER) IS SELECT code FROM customers;", "?")]
    public async Task Ingest_CursorOfAPackage_IsTheSameEverywhere(string specification, string body, string expected) {
        var result = ReadWith(
            $"CREATE PROCEDURE q IS n NUMBER; v VARCHAR2(10) NOT NULL := 'x'; BEGIN OPEN k.c('2'); FETCH k.c INTO n; FETCH k.c INTO v; FOR r IN k.c(1) LOOP n := r.code; END LOOP; CLOSE k.c; END;\n/\n"
            + $"CREATE PACKAGE k IS\n{specification}\nEND;\n/\nCREATE PACKAGE BODY k IS\n{body}\nEND;\n/\n", [("s.sql", Tables)]);
        await Assert.That(Text(result)).IsEqualTo(expected);
    }

    [Test]
    public async Task Ingest_TwoStatementsOfOneLoop_KeepTheirOwnFacts() {
        var result = Show("CURSOR c IS SELECT code FROM customers;", "LOOP FETCH c INTO n; EXIT WHEN c%NOTFOUND; FETCH c INTO n, n; n := '1'; END LOOP;");
        await Assert.That(result).IsEqualTo("?");
    }

    // No semicolon stands inside SQL, and no LOOP inside the parentheses of its query.
    [Test]
    [Arguments("CURSOR c IS SELECT CASE WHEN 1 = 1 THEN 2 FROM dual; q VARCHAR2(9) := SYSDATE;", "n := '1';", "?")]
    [Arguments("", "FOR r IN (SELECT CASE WHEN 1 = 1 THEN 2 FROM dual) LOOP n := '1'; END LOOP; n := '1';", "?")]
    [Arguments("", "FORALL k IN 1..2 DELETE FROM tags WHERE code = CASE WHEN 1 = 1 THEN 2; n := '1';", "?")]
    [Arguments("", "FORALL k IN 1..CASE WHEN 1 = 1 THEN 2 DELETE FROM tags; n := '1';", "?")]
    [Arguments("", "FORALL k IN 1..2 EXECUTE IMMEDIATE CASE WHEN 1 = 1 THEN 'x'; n := '1';", "?")]
    [Arguments("", "OPEN rc FOR SELECT CASE WHEN 1 = 1 THEN 2 FROM dual; n := '1';", "?")]
    [Arguments("", "FETCH rc BULK COLLECT INTO ns LIMIT CASE WHEN 1 = 1 THEN 2; n := '1';", "?")]
    [Arguments("", "DELETE FROM tags WHERE code = (SELECT CASE WHEN 1 = 1 THEN 2 FROM dual) AND code = 1; n := '1';", "?")]
    public async Task Ingest_CaseWithoutItsEnd_LosesNothingAfterIt(string declarations, string statements, string expected) =>
        await Assert.That(Show(declarations, statements)).IsEqualTo(expected);

    private static string Show(string declarations, string statements) =>
        Text(ReadWith($"CREATE PROCEDURE p IS\n{Variables}\n{declarations}\nBEGIN\n{statements}\nEND;\n/\n", [("s.sql", Tables)]));

    private static string Text(IngestResult result) => string.Join("; ", [
        .. result.Conversions.Select(static fact => $"{fact.Span.Line}:{fact.Span.Column}-{fact.Span.EndColumn} {Brief(fact)}"),
        .. result.Coverage.Entries.Select(static entry => $"{entry.Span?.Line}:{entry.Span?.Column}-{entry.Span?.EndColumn} {entry.Code}"),
    ]);
}
