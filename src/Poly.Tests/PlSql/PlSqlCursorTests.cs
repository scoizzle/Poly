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
    [Arguments("CURSOR c IS SELECT code FROM customers WHERE code = 1;", "NULL;", "3:46-50 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("CURSOR c IS (SELECT code FROM customers WHERE code = 1);", "NULL;", "3:47-51 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("CURSOR c(p NUMBER, code DATE) IS SELECT 1 a FROM tags WHERE code = p AND c.p = '1' AND c.code = '1';", "NULL;", "3:61-65 VARCHAR2(10) -> NUMBER sql-predicate-column; 3:80-83 CHAR(1) -> NUMBER sql-predicate-value; 3:97-100 CHAR(1) -> DATE sql-predicate-value")]
    [Arguments("CURSOR c IS SELECT code, cust_id AS id, balance + 1, balance + 2 total, (nick), c.created_on FROM customers c;", "FOR r IN c LOOP n := r.code; s := r.id; s := r.total; s := r.nick; s := r.created_on; END LOOP;", "5:22-28 VARCHAR2(10) -> NUMBER assignment; 5:35-39 NUMBER(10) -> VARCHAR2(10) assignment; 5:46-53 NUMBER -> VARCHAR2(10) assignment; 5:73-85 DATE -> VARCHAR2(10) assignment; 5:62-66 PLSQL0301")]
    [Arguments("CURSOR c IS SELECT c.code, t.code, ROWID AS rid FROM customers c, tags t;", "FOR r IN c LOOP n := r.code; END LOOP;", "3:36-41 PLSQL0301; 5:24-28 PLSQL0301")]
    [Arguments("CURSOR c IS SELECT ROWID, ROWNUM, sq.NEXTVAL, s, SYSDATE FROM customers;", "FOR r IN c LOOP s := r.rowid; s := r.rownum; s := r.nextval; n := r.s; n := r.sysdate; END LOOP;", "5:22-29 ROWID -> VARCHAR2(10) assignment; 5:36-44 NUMBER -> VARCHAR2(10) assignment; 5:51-60 NUMBER -> VARCHAR2(10) assignment; 5:69-70 PLSQL0301; 5:79-86 PLSQL0301")]
    [Arguments("CURSOR c IS SELECT * FROM tags; r c%ROWTYPE; TYPE k IS RECORD (c DATE); v k;", "n := r.code; v := r;", "5:6-12 VARCHAR2(10) -> NUMBER assignment; 5:19-20 VARCHAR2(10) -> DATE assignment")]
    [Arguments("CURSOR c IS SELECT * FROM nowhere; r c%ROWTYPE;", "FETCH c INTO r; n := r.code; FETCH c INTO n, n;", "3:27-34 PLSQL0301")]
    [Arguments("CURSOR c IS SELECT code FROM nowhere; r c%ROWTYPE;", "FETCH c INTO r; n := r.code; n := r.other;", "3:30-37 PLSQL0301; 5:37-42 PLSQL0301")]
    [Arguments("CURSOR c IS SELECT NULL x FROM dual;", "FETCH c INTO n;", "3:20-24 PLSQL0301")]
    [Arguments("CURSOR c IS SELECT 1 FROM dual UNION SELECT 2 FROM dual; r c%ROWTYPE;", "OPEN c; FETCH c INTO n; s := r.x; n := '1'; CLOSE c;", "5:40-43 CHAR(1) -> NUMBER assignment; 3:13-56 PLSQL0204")]
    [Arguments("CURSOR c;", "FETCH c INTO n;", "3:1-10 PLSQL0301")]
    [Arguments("CURSOR c RETURN two IS SELECT cust_id, code FROM customers;", "FETCH c INTO s, n;", "3:40-44 VARCHAR2(10) -> VARCHAR2(9) sql-into; 5:14-15 NUMBER -> VARCHAR2(10) sql-into; 5:17-18 VARCHAR2(9) -> NUMBER sql-into")]
    [Arguments("CURSOR c RETURN two IS SELECT code, cust_id FROM customers;", "NULL;", "3:31-35 PLSQL0304; 3:37-44 PLSQL0304")]
    [Arguments("CURSOR c RETURN two IS SELECT cust_id FROM customers;", "NULL;", "3:31-38 PLSQL0302")]
    [Arguments("CURSOR c RETURN customers%ROWTYPE IS SELECT * FROM customers; CURSOR e RETURN c%ROWTYPE;", "FOR r IN e LOOP n := r.code; END LOOP;", "5:22-28 VARCHAR2(10) -> NUMBER assignment")]
    [Arguments("CURSOR c RETURN NUMBER IS SELECT 1 FROM dual;", "FETCH c INTO s;", "3:17-23 PLSQL0301")]
    [Arguments("CURSOR c IS SELECT code FROM customers WHERE cust_id = (SELECT MAX(cust_id) FROM orders o WHERE o.note = code) FOR UPDATE;", "FETCH c INTO n;", "3:56-111 VARCHAR2(10) -> NUMBER sql-predicate-value; 5:14-15 VARCHAR2(10) -> NUMBER sql-into")]
    public async Task Ingest_Cursor_HasTheRowOfItsQuery(string declarations, string statements, string expected) =>
        await Assert.That(Show(declarations, statements)).IsEqualTo(expected);

    [Test]
    [Arguments("CURSOR c(p NUMBER, q DATE := SYSDATE) IS SELECT 1 a FROM dual;", "OPEN c('1'); OPEN c(q => '2', p => 1); OPEN c(1); CLOSE c;", "5:8-11 CHAR(1) -> NUMBER argument; 5:26-29 CHAR(1) -> DATE argument")]
    [Arguments("CURSOR c(p NUMBER, q DATE := SYSDATE) IS SELECT 1 a FROM dual;", "OPEN c; OPEN c(1, d, 3); OPEN c(x => '1' + 1);", "5:38-41 CHAR(1) -> NUMBER operand; 5:6-7 PLSQL0302; 5:14-15 PLSQL0302; 5:31-32 PLSQL0302")]
    [Arguments("CURSOR c(p NUMBER) IS SELECT 1 a FROM dual;", "FOR r IN c('1') LOOP s := r.a; END LOOP; FOR r IN c LOOP s := r.a; END LOOP;", "5:12-15 CHAR(1) -> NUMBER argument; 5:27-30 NUMBER -> VARCHAR2(10) assignment; 5:63-66 NUMBER -> VARCHAR2(10) assignment; 5:51-52 PLSQL0302")]
    [Arguments("CURSOR c IS SELECT 1 a FROM dual;", "OPEN n; OPEN nope; OPEN rc; OPEN rc(1); CLOSE rc; CLOSE n; CLOSE nope;", "5:6-7 PLSQL0304; 5:14-18 PLSQL0301; 5:25-27 PLSQL0304; 5:34-39 PLSQL0304; 5:57-58 PLSQL0304; 5:66-70 PLSQL0301")]
    [Arguments("CURSOR c IS SELECT 1 a FROM dual;", "FOR r IN rc LOOP s := r.a; n := '1'; END LOOP; FOR r IN n LOOP NULL; END LOOP; FOR r IN nope('1') LOOP NULL; END LOOP;", "5:33-36 CHAR(1) -> NUMBER assignment; 5:10-12 PLSQL0304; 5:57-58 PLSQL0304; 5:89-93 PLSQL0301")]
    [Arguments("r DATE;", "FOR r IN (SELECT code, r x FROM customers WHERE code = 1) LOOP n := r.code; s := r.x; r.code := n; END LOOP; s := r;", "5:49-53 VARCHAR2(10) -> NUMBER sql-predicate-column; 5:69-75 VARCHAR2(10) -> NUMBER assignment; 5:82-85 DATE -> VARCHAR2(10) assignment; 5:97-98 NUMBER -> VARCHAR2(10) assignment; 5:115-116 DATE -> VARCHAR2(10) assignment")]
    [Arguments("r DATE;", "FOR r IN (SELECT 1 a FROM dual UNION SELECT 2 FROM dual) LOOP n := r.a; n := '1'; END LOOP; s := r;", "5:78-81 CHAR(1) -> NUMBER assignment; 5:98-99 DATE -> VARCHAR2(10) assignment; 5:11-56 PLSQL0204")]
    [Arguments("r DATE;", "FOR r IN ((SELECT code FROM customers)) LOOP n := r.code; END LOOP;", "5:51-57 VARCHAR2(10) -> NUMBER assignment")]
    [Arguments("r DATE;", "FOR r IN (SELECT code FROM customers) LOOP FOR r IN (SELECT r.code || 1 x FROM dual) LOOP n := r.x; END LOOP; n := r.code; END LOOP;", "5:71-72 NUMBER -> VARCHAR2 operand; 5:96-99 VARCHAR2(11) -> NUMBER assignment; 5:116-122 VARCHAR2(10) -> NUMBER assignment")]
    [Arguments("r DATE;", "FOR r IN (SELECT code, balance FROM customers) LOOP t := r; UPDATE customers SET code = r.balance WHERE code = r.balance; END LOOP;", "5:58-59 NUMBER(10,2) -> VARCHAR2(9) assignment; 5:58-59 VARCHAR2(10) -> NUMBER assignment; 5:89-98 NUMBER(10,2) -> VARCHAR2(10) sql-set; 5:105-109 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    public async Task Ingest_OpenOrLoop_ConvertsTheArgumentsAndDeclaresTheRow(string declarations, string statements, string expected) =>
        await Assert.That(Show(declarations, statements)).IsEqualTo(expected);

    [Test]
    [Arguments("CURSOR c IS SELECT code, cust_id, created_on FROM customers;", "FETCH c INTO n, s, d; FETCH c INTO n, s; FETCH c INTO t; FETCH c INTO vn, n, d; FETCH c INTO n, 1, d;", "5:14-15 VARCHAR2(10) -> NUMBER sql-into; 5:17-18 NUMBER(10) -> VARCHAR2(10) sql-into; 5:31-40 PLSQL0302; 5:50-56 PLSQL0302; 5:81-102 PLSQL0204")]
    [Arguments("CURSOR c IS SELECT code, balance FROM customers; r c%ROWTYPE;", "FETCH c INTO r; FETCH c INTO t; FETCH c INTO nope;", "5:30-31 NUMBER(10,2) -> VARCHAR2(9) sql-into; 5:30-31 VARCHAR2(10) -> NUMBER sql-into; 5:46-50 PLSQL0301")]
    [Arguments("CURSOR c IS SELECT code, balance FROM customers; TYPE rows IS TABLE OF c%ROWTYPE; r rows;", "FETCH c BULK COLLECT INTO r LIMIT 100; FETCH c BULK COLLECT INTO ns, ns LIMIT '5'; FETCH c BULK COLLECT INTO ts; FETCH c BULK COLLECT INTO ns; n := r(1).code;", "5:66-68 VARCHAR2(10) -> NUMBER sql-into; 5:79-82 CHAR(1) -> PLS_INTEGER operand; 5:110-112 NUMBER(10,2) -> VARCHAR2(9) sql-into; 5:110-112 VARCHAR2(10) -> NUMBER sql-into; 5:149-158 VARCHAR2(10) -> NUMBER assignment; 5:122-142 PLSQL0302")]
    [Arguments("CURSOR c IS SELECT code FROM customers;", "FETCH c BULK COLLECT INTO ns LIMIT n; FETCH c BULK COLLECT INTO n; FETCH c BULK COLLECT INTO ms; FETCH n INTO s; FETCH nope INTO s;", "5:27-29 VARCHAR2(10) -> NUMBER sql-into; 5:36-37 NUMBER -> PLS_INTEGER operand; 5:65-66 PLSQL0304; 5:94-96 PLSQL0304; 5:104-105 PLSQL0304; 5:120-124 PLSQL0301")]
    [Arguments("TYPE strong IS REF CURSOR RETURN two; v strong;", "OPEN rc FOR SELECT code FROM customers WHERE code = 1; FETCH rc INTO n; FETCH rc BULK COLLECT INTO ns; CLOSE rc;", "5:46-50 VARCHAR2(10) -> NUMBER sql-predicate-column; 5:56-72 PLSQL0301; 5:73-103 PLSQL0301")]
    [Arguments("TYPE strong IS REF CURSOR RETURN two; v strong;", "OPEN v FOR SELECT cust_id, code FROM customers; FETCH v INTO s, n; OPEN v FOR SELECT code, code FROM customers; OPEN v FOR (SELECT 1 FROM dual);", "5:28-32 VARCHAR2(10) -> VARCHAR2(9) sql-into; 5:62-63 NUMBER -> VARCHAR2(10) sql-into; 5:65-66 VARCHAR2(9) -> NUMBER sql-into; 5:92-96 VARCHAR2(10) -> VARCHAR2(9) sql-into; 5:86-90 PLSQL0304; 5:132-133 PLSQL0302")]
    [Arguments("TYPE strong IS REF CURSOR RETURN two; v strong;", "OPEN v FOR SELECT NULL, 'x' FROM dual; OPEN v FOR SELECT * FROM nowhere; OPEN n FOR SELECT 1 + '1' FROM dual; OPEN rc FOR 'select 1'; OPEN rc FOR SELECT 1 FROM dual UNION SELECT 2 FROM dual;", "5:96-99 CHAR(1) -> NUMBER operand; 5:65-72 PLSQL0301; 5:79-80 PLSQL0304; 5:111-134 PLSQL0201; 5:135-191 PLSQL0204")]
    [Arguments("CURSOR c IS SELECT 1 a FROM dual;", "OPEN c FOR SELECT 1 FROM dual; OPEN :b FOR SELECT code + 1 FROM customers; FETCH :b INTO n;", "5:51-55 VARCHAR2(10) -> NUMBER operand; 5:6-7 PLSQL0304; 5:37-39 PLSQL0301; 5:82-84 PLSQL0301")]
    [Arguments("CURSOR c IS SELECT code FROM customers; w c%ROWTYPE;", "DELETE FROM customers WHERE CURRENT OF c; IF c%ROWCOUNT > '1' THEN CLOSE c; END IF;", "5:59-62 CHAR(1) -> NUMBER operand")]
    public async Task Ingest_Fetch_ConvertsEachColumnToItsTarget(string declarations, string statements, string expected) =>
        await Assert.That(Show(declarations, statements)).IsEqualTo(expected);

    [Test]
    [Arguments("SELECT code BULK COLLECT INTO ns FROM customers; SELECT code, balance BULK COLLECT INTO ns, ns FROM customers; SELECT code, balance BULK COLLECT INTO ts FROM customers;", "5:8-12 VARCHAR2(10) -> NUMBER sql-into; 5:57-61 VARCHAR2(10) -> NUMBER sql-into; 5:119-123 VARCHAR2(10) -> NUMBER sql-into; 5:125-132 NUMBER(10,2) -> VARCHAR2(9) sql-into")]
    [Arguments("SELECT code bulk BULK COLLECT INTO ns FROM customers; SELECT code, balance BULK COLLECT INTO ns FROM customers; SELECT code BULK COLLECT INTO ts FROM customers;", "5:8-12 VARCHAR2(10) -> NUMBER sql-into; 5:76-96 PLSQL0302; 5:125-145 PLSQL0302")]
    [Arguments("SELECT code BULK COLLECT INTO n FROM customers; SELECT cust_id BULK COLLECT INTO ms FROM customers; SELECT * BULK COLLECT INTO nope FROM tags; SELECT * BULK COLLECT INTO ns FROM nowhere;", "5:31-32 PLSQL0304; 5:82-84 PLSQL0304; 5:128-132 PLSQL0301; 5:179-186 PLSQL0301")]
    public async Task Ingest_BulkCollect_ConvertsToTheElement(string statements, string expected) =>
        await Assert.That(Show("", statements)).IsEqualTo(expected);

    [Test]
    [Arguments("INSERT INTO tags VALUES ('a') RETURNING code, code || 1 INTO n, vn; INSERT INTO tags (code) VALUES (n) RETURN code INTO vn;", "5:41-45 VARCHAR2(10) -> NUMBER sql-into; 5:47-56 VARCHAR2(11) -> VARCHAR2(10) NOT NULL sql-into; 5:55-56 NUMBER -> VARCHAR2 operand; 5:101-102 NUMBER -> VARCHAR2(10) sql-insert-value")]
    [Arguments("UPDATE customers SET code = 'a' WHERE code = 1 RETURNING code, balance INTO t; UPDATE customers c SET code = 'a' RETURNING c.code, n BULK COLLECT INTO ns, ns;", "5:39-43 VARCHAR2(10) -> NUMBER sql-predicate-column; 5:58-62 VARCHAR2(10) -> NUMBER sql-into; 5:64-71 NUMBER(10,2) -> VARCHAR2(9) sql-into; 5:124-130 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("DELETE FROM customers RETURNING code INTO n; DELETE customers RETURN MAX(code) INTO vn; DELETE FROM customers RETURNING code BULK COLLECT INTO ns;", "5:33-37 VARCHAR2(10) -> NUMBER sql-into; 5:70-79 VARCHAR2(10) -> VARCHAR2(10) NOT NULL sql-into; 5:121-125 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("DELETE FROM customers RETURNING code, nick INTO n; DELETE FROM customers RETURNING nope INTO n; DELETE FROM nowhere RETURNING code, n INTO n, n;", "5:44-50 PLSQL0302; 5:84-88 PLSQL0301; 5:109-116 PLSQL0301; 5:133-134 PLSQL0303")]
    [Arguments("UPDATE customers SET ROW = t RETURNING cust_id INTO s; INSERT INTO tags SELECT 'a' FROM dual RETURNING code INTO n; DELETE FROM customers RETURNING code INTO;", "5:40-47 NUMBER(10) -> VARCHAR2(10) sql-into; 5:28-29 PLSQL0302; 5:56-116 PLSQL0204; 5:117-159 PLSQL0204")]
    public async Task Ingest_Returning_ConvertsWhatTheChangedRowsHold(string statements, string expected) =>
        await Assert.That(Show("", statements)).IsEqualTo(expected);

    [Test]
    [Arguments("k DATE;", "FORALL k IN 1..ns.COUNT INSERT INTO tags VALUES (ns(k)); s := k;", "5:50-55 NUMBER -> VARCHAR2(10) sql-insert-value; 5:63-64 DATE -> VARCHAR2(10) assignment")]
    [Arguments("", "FORALL k IN '1'..n UPDATE customers SET code = ns(k) WHERE code = k RETURNING code BULK COLLECT INTO ns;", "5:13-16 CHAR(1) -> PLS_INTEGER operand; 5:18-19 NUMBER -> PLS_INTEGER operand; 5:48-53 NUMBER -> VARCHAR2(10) sql-set; 5:79-83 VARCHAR2(10) -> NUMBER sql-into; 5:60-68 PLSQL0305")]
    [Arguments("", "FORALL k IN INDICES OF ns SAVE EXCEPTIONS DELETE FROM customers WHERE code = ns(k); FORALL k IN INDICES OF ts BETWEEN '1' AND 9 DELETE FROM customers WHERE code = ts(k).a;", "5:71-75 VARCHAR2(10) -> NUMBER sql-predicate-column; 5:119-122 CHAR(1) -> PLS_INTEGER operand; 5:157-161 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("TYPE ints IS TABLE OF PLS_INTEGER; x ints;", "FORALL k IN VALUES OF x DELETE FROM customers WHERE cust_id = ns(k); FORALL k IN VALUES OF ns DELETE FROM customers WHERE code = 1; FORALL k IN INDICES OF ms DELETE FROM tags; FORALL k IN INDICES OF n DELETE FROM tags;", "5:123-127 VARCHAR2(10) -> NUMBER sql-predicate-column; 5:92-94 PLSQL0304; 5:156-158 PLSQL0304; 5:200-201 PLSQL0304")]
    [Arguments("", "FORALL k IN 1..2 EXECUTE IMMEDIATE 'x' USING ns(k), '1' + 1; FORALL k IN 1..'2' MERGE INTO tags t USING dual ON (1 = 1) WHEN MATCHED THEN UPDATE SET code = 1; FORALL k IN 1..2 SELECT 1 INTO n FROM dual;", "5:53-56 CHAR(1) -> NUMBER operand; 5:77-80 CHAR(1) -> PLS_INTEGER operand; 5:18-61 PLSQL0201; 5:81-159 PLSQL0202; 5:160-203 PLSQL0204")]
    [Arguments("", "FORALL k IN 1 DELETE FROM customers WHERE code = 1; FORALL k IN 1..2 DELETE FROM (SELECT 1 FROM dual); FORALL k IN 1..2 INSERT INTO tags VALUES ts(k);", "5:1-52 PLSQL0204; 5:70-103 PLSQL0204; 5:145-150 PLSQL0302")]
    public async Task Ingest_ForAll_ReadsItsRangeAndRepeatsItsStatement(string declarations, string statements, string expected) =>
        await Assert.That(Show(declarations, statements)).IsEqualTo(expected);

    // A cursor of another package, and one whose query is in the body only.
    [Test]
    [Arguments("CURSOR c(p NUMBER := '1') RETURN tags%ROWTYPE;", "CURSOR c(p NUMBER := '1') RETURN tags%ROWTYPE IS SELECT code FROM customers WHERE code = p;", "1:80-83 CHAR(1) -> NUMBER argument; 1:101-102 VARCHAR2(10) -> NUMBER sql-into; 1:119-120 VARCHAR2(10) -> VARCHAR2(10) NOT NULL sql-into; 1:148-154 VARCHAR2(10) -> NUMBER assignment; 4:22-25 CHAR(1) -> NUMBER initializer; 8:83-87 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("CURSOR c(p NUMBER) IS SELECT code FROM customers WHERE code = p;", "", "1:80-83 CHAR(1) -> NUMBER argument; 1:101-102 VARCHAR2(10) -> NUMBER sql-into; 1:148-154 VARCHAR2(10) -> NUMBER assignment; 4:56-60 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("CURSOR c(p NUMBER);", "CURSOR c(p NUMBER) IS SELECT code FROM customers;", "1:80-83 CHAR(1) -> NUMBER argument; 1:101-102 VARCHAR2(10) -> NUMBER sql-into; 1:148-154 VARCHAR2(10) -> NUMBER assignment")]
    public async Task Ingest_CursorOfAPackage_IsTheSameEverywhere(string specification, string body, string expected) {
        var result = ReadWith(
            $"CREATE PROCEDURE q IS n NUMBER; v VARCHAR2(10) NOT NULL := 'x'; BEGIN OPEN k.c('2'); FETCH k.c INTO n; FETCH k.c INTO v; FOR r IN k.c(1) LOOP n := r.code; END LOOP; CLOSE k.c; END;\n/\n"
            + $"CREATE PACKAGE k IS\n{specification}\nEND;\n/\nCREATE PACKAGE BODY k IS\n{body}\nEND;\n/\n", [("s.sql", Tables)]);
        await Assert.That(Text(result)).IsEqualTo(expected);
    }

    [Test]
    public async Task Ingest_TwoStatementsOfOneLoop_KeepTheirOwnFacts() {
        var result = Show("CURSOR c IS SELECT code FROM customers;", "LOOP FETCH c INTO n; EXIT WHEN c%NOTFOUND; FETCH c INTO n, n; n := '1'; END LOOP;");
        await Assert.That(result).IsEqualTo("5:19-20 VARCHAR2(10) -> NUMBER sql-into; 5:68-71 CHAR(1) -> NUMBER assignment; 5:52-61 PLSQL0302");
    }

    // No semicolon stands inside SQL, and no LOOP inside the parentheses of its query.
    [Test]
    [Arguments("CURSOR c IS SELECT CASE WHEN 1 = 1 THEN 2 FROM dual; q VARCHAR2(9) := SYSDATE;", "n := '1';", "3:71-78 DATE -> VARCHAR2(9) initializer; 5:6-9 CHAR(1) -> NUMBER assignment; 3:13-52 PLSQL0204")]
    [Arguments("", "FOR r IN (SELECT CASE WHEN 1 = 1 THEN 2 FROM dual) LOOP n := '1'; END LOOP; n := '1';", "5:62-65 CHAR(1) -> NUMBER assignment; 5:82-85 CHAR(1) -> NUMBER assignment; 5:11-50 PLSQL0204")]
    [Arguments("", "FORALL k IN 1..2 DELETE FROM tags WHERE code = CASE WHEN 1 = 1 THEN 2; n := '1';", "5:77-80 CHAR(1) -> NUMBER assignment; 5:18-71 PLSQL0204")]
    [Arguments("", "FORALL k IN 1..CASE WHEN 1 = 1 THEN 2 DELETE FROM tags; n := '1';", "5:62-65 CHAR(1) -> NUMBER assignment; 5:1-56 PLSQL0204")]
    [Arguments("", "FORALL k IN 1..2 EXECUTE IMMEDIATE CASE WHEN 1 = 1 THEN 'x'; n := '1';", "5:67-70 CHAR(1) -> NUMBER assignment; 5:18-61 PLSQL0201")]
    [Arguments("", "OPEN rc FOR SELECT CASE WHEN 1 = 1 THEN 2 FROM dual; n := '1';", "5:59-62 CHAR(1) -> NUMBER assignment; 5:1-53 PLSQL0204")]
    [Arguments("", "FETCH rc BULK COLLECT INTO ns LIMIT CASE WHEN 1 = 1 THEN 2; n := '1';", "5:66-69 CHAR(1) -> NUMBER assignment; 5:1-60 PLSQL0204")]
    [Arguments("", "DELETE FROM tags WHERE code = (SELECT CASE WHEN 1 = 1 THEN 2 FROM dual) AND code = 1; n := '1';", "5:77-81 VARCHAR2(10) -> NUMBER sql-predicate-column; 5:92-95 CHAR(1) -> NUMBER assignment; 5:31-72 PLSQL0204")]
    public async Task Ingest_CaseWithoutItsEnd_LosesNothingAfterIt(string declarations, string statements, string expected) =>
        await Assert.That(Show(declarations, statements)).IsEqualTo(expected);

    private static string Show(string declarations, string statements) =>
        Text(ReadWith($"CREATE PROCEDURE p IS\n{Variables}\n{declarations}\nBEGIN\n{statements}\nEND;\n/\n", [("s.sql", Tables)]));

    private static string Text(IngestResult result) => string.Join("; ", [
        .. result.Conversions.Select(static fact => $"{fact.Span.Line}:{fact.Span.Column}-{fact.Span.EndColumn} {Brief(fact)}"),
        .. result.Coverage.Entries.Select(static entry => $"{entry.Span?.Line}:{entry.Span?.Column}-{entry.Span?.EndColumn} {entry.Code}"),
    ]);
}
