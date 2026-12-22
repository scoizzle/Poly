using Poly.Extensions.Ingestion;

using static Poly.Tests.PlSql.PlSqlSchemaFixture;
using static Poly.Tests.PlSql.PlSqlSourcePackage;

namespace Poly.Tests.PlSql;

/// <summary>SELECT INTO, INSERT, UPDATE and DELETE: what converts, where, and what a name means.</summary>
public class PlSqlStatementTests {
    private const string Tables = Ddl + """

        CREATE TABLE orders (order_id NUMBER(10) NOT NULL, cust_id VARCHAR2(10) NOT NULL, placed DATE, note VARCHAR2(20), amount NUMBER(10,2), odd SDO_GEOMETRY);
        CREATE TABLE tags (code VARCHAR2(10) NOT NULL);
        CREATE TABLE hr.places (id NUMBER(4));
        """;

    private const string Declarations = "n NUMBER; i PLS_INTEGER; s VARCHAR2(10); nv NVARCHAR2(20); d DATE; b BOOLEAN; pos POSITIVEN := 1; vn VARCHAR2(10) NOT NULL := 'x'; code NUMBER; c customers%ROWTYPE; "
        + "TYPE two IS RECORD (a NUMBER, b VARCHAR2(9)); t two; TYPE lst IS TABLE OF NUMBER; l lst; FUNCTION f(x NUMBER) RETURN VARCHAR2 IS BEGIN RETURN 'x'; END; FUNCTION initcap(x NUMBER) RETURN NUMBER IS BEGIN RETURN x; END;";

    [Test]
    [Arguments("SELECT cust_id INTO n FROM customers WHERE code = 42;", "44-48 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("SELECT DISTINCT c.cust_id AS id, code nm INTO s, n FROM customers c WHERE c.code > 1 AND created_on < '2020';", "17-26 NUMBER(10) -> VARCHAR2(10) sql-into; 34-38 VARCHAR2(10) -> NUMBER sql-into; 75-81 VARCHAR2(10) -> NUMBER sql-predicate-column; 103-109 CHAR(4) -> DATE sql-predicate-value")]
    [Arguments("SELECT UNIQUE code INTO n FROM customers;", "15-19 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("SELECT ALL code INTO n FROM customers;", "12-16 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("SELECT code INTO s FROM customers GROUP BY code, code + 1 HAVING COUNT(*) > '1' AND code = 5 AND MIN(cust_id) = '2' ORDER BY code + 2 DESC NULLS LAST, 1;", "50-54 VARCHAR2(10) -> NUMBER operand; 77-80 CHAR(1) -> NUMBER sql-predicate-value; 85-89 VARCHAR2(10) -> NUMBER sql-predicate-column; 113-116 CHAR(1) -> NUMBER sql-predicate-value; 126-130 VARCHAR2(10) -> NUMBER operand")]
    [Arguments("SELECT cust_id INTO n FROM customers FOR UPDATE OF customers.code, nick WAIT 5;", "")]
    [Arguments("SELECT cust_id INTO n FROM customers FOR UPDATE NOWAIT;", "")]
    [Arguments("SELECT cust_id INTO n FROM customers FOR UPDATE SKIP LOCKED;", "")]
    [Arguments("SELECT * INTO c FROM customers;", "")]
    [Arguments("SELECT * INTO n, s, nv, i, s FROM customers;", "8-9 DATE -> VARCHAR2(10) sql-into; 8-9 NUMBER(10,2) -> PLS_INTEGER sql-into")]
    [Arguments("SELECT o.*, c.code INTO n, n, s, s, n, n FROM customers c, orders o;", "8-11 PLSQL0301; 20-41 PLSQL0302")]
    [Arguments("SELECT customers.*, 1 INTO n, n, nv, n, d, s FROM customers;", "8-19 VARCHAR2(10) -> NUMBER sql-into; 21-22 NUMBER -> VARCHAR2(10) sql-into")]
    [Arguments("SELECT code, created_on INTO t FROM customers;", "8-12 VARCHAR2(10) -> NUMBER sql-into; 14-24 DATE -> VARCHAR2(9) sql-into")]
    [Arguments("SELECT code INTO l(1) FROM customers;", "8-12 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("SELECT code INTO l('1') FROM customers;", "8-12 VARCHAR2(10) -> NUMBER sql-into; 20-23 CHAR(1) -> PLS_INTEGER argument")]
    [Arguments("SELECT code INTO c.cust_id FROM customers;", "8-12 VARCHAR2(10) -> NUMBER(10) sql-into")]
    [Arguments("SELECT 1, 'x', NULL INTO i, s, d FROM dual;", "")]
    [Arguments("SELECT dummy INTO n FROM sys.dual;", "8-13 VARCHAR2(1 BYTE) -> NUMBER sql-into")]
    public async Task Ingest_SelectInto_ConvertsEachItemToItsTarget(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    // The target that cannot be NULL shows which table an outer join may leave without a row.
    [Test]
    [Arguments("SELECT c.cust_id INTO n FROM customers c, orders o WHERE c.cust_id = o.cust_id;", "70-79 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("SELECT c.cust_id INTO n FROM customers c JOIN orders o ON c.cust_id = o.cust_id AND amount = '5' WHERE placed = s;", "71-80 VARCHAR2(10) -> NUMBER sql-predicate-column; 94-97 CHAR(1) -> NUMBER sql-predicate-value; 113-114 VARCHAR2(10) -> DATE sql-predicate-value")]
    [Arguments("SELECT c.cust_id INTO n FROM customers c INNER JOIN orders o ON o.cust_id = 1 CROSS JOIN dual;", "65-74 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("SELECT note INTO n FROM customers c JOIN orders o USING (cust_id);", "8-12 VARCHAR2(20) -> NUMBER sql-into; 58-65 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("SELECT cust_id INTO n FROM customers c JOIN orders o USING (cust_id);", "61-68 VARCHAR2(10) -> NUMBER sql-predicate-column; 8-15 PLSQL0301")]
    [Arguments("SELECT code INTO n FROM customers JOIN tags USING (code);", "8-12 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("SELECT code INTO n FROM customers JOIN tags USING (code) JOIN tags u USING (code);", "8-12 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("SELECT * INTO n FROM customers JOIN tags USING (code);", "8-9 PLSQL0101")]
    [Arguments("SELECT nick INTO n FROM customers JOIN tags USING (nick);", "52-56 PLSQL0301")]
    [Arguments("SELECT code INTO vn FROM customers;", "")]
    [Arguments("SELECT c.code INTO vn FROM orders o LEFT OUTER JOIN customers c ON 1 = 1;", "8-14 VARCHAR2(10) -> VARCHAR2(10) NOT NULL sql-into")]
    [Arguments("SELECT c.code INTO vn FROM customers c LEFT JOIN orders o ON 1 = 1;", "")]
    [Arguments("SELECT c.code INTO vn FROM customers c RIGHT JOIN orders o ON 1 = 1;", "8-14 VARCHAR2(10) -> VARCHAR2(10) NOT NULL sql-into")]
    [Arguments("SELECT c.code INTO vn FROM customers c FULL JOIN orders o ON 1 = 1;", "8-14 VARCHAR2(10) -> VARCHAR2(10) NOT NULL sql-into")]
    [Arguments("SELECT c.code INTO vn FROM customers c, orders o WHERE c.cust_id(+) = o.order_id;", "8-14 VARCHAR2(10) -> VARCHAR2(10) NOT NULL sql-into")]
    [Arguments("SELECT o.cust_id INTO vn FROM customers c, orders o WHERE c.cust_id(+) = o.order_id;", "")]
    [Arguments("SELECT o.cust_id INTO vn FROM customers c, orders o WHERE code(+) = 1;", "59-63 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("SELECT c.cust_id INTO n FROM customers c JOIN orders o ON c.code = t.code JOIN tags t ON t.code = 1;", "90-96 VARCHAR2(10) -> NUMBER sql-predicate-column; 70-74 PLSQL0301")]
    [Arguments("SELECT o.cust_id INTO vn FROM customers c, orders o WHERE nope(+) = o.order_id;", "59-63 PLSQL0301")]
    public async Task Ingest_Join_ReadsItsConditionAndTheRowsItMayLack(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    // The names in VALUES are PL/SQL's: Oracle allows no column there.
    [Test]
    [Arguments("INSERT INTO customers (cust_id, code, created_on) VALUES ('7', n, s);", "59-62 CHAR(1) -> NUMBER(10) sql-insert-value; 64-65 NUMBER -> VARCHAR2(10) sql-insert-value; 67-68 VARCHAR2(10) -> DATE sql-insert-value")]
    [Arguments("INSERT INTO customers c (c.cust_id, customers.code) VALUES (s, n);", "61-62 VARCHAR2(10) -> NUMBER(10) sql-insert-value; 37-51 PLSQL0301")]
    [Arguments("INSERT INTO customers VALUES ('1', 2, 'x', DEFAULT, NULL);", "31-34 CHAR(1) -> NUMBER(10) sql-insert-value; 36-37 NUMBER -> VARCHAR2(10) sql-insert-value; 39-42 CHAR(1) -> NVARCHAR2(20) sql-insert-value")]
    [Arguments("INSERT INTO customers VALUES c;", "")]
    [Arguments("INSERT INTO orders VALUES c;", "27-28 PLSQL0302")]
    [Arguments("INSERT INTO customers VALUES ('1', 2);", "31-37 PLSQL0302")]
    [Arguments("INSERT INTO customers (cust_id) VALUES (1, 2);", "41-45 PLSQL0302")]
    [Arguments("INSERT INTO customers VALUES two_dates;", "30-39 PLSQL0301")]
    [Arguments("INSERT INTO dual VALUES n;", "25-26 PLSQL0304")]
    [Arguments("INSERT INTO customers (cust_id, code) SELECT note, amount FROM orders WHERE note = 1;", "46-50 VARCHAR2(20) -> NUMBER(10) sql-insert-value; 52-58 NUMBER(10,2) -> VARCHAR2(10) sql-insert-value; 77-81 VARCHAR2(20) -> NUMBER sql-predicate-column")]
    [Arguments("INSERT INTO customers (code) SELECT o.* FROM orders o;", "37-40 PLSQL0302; 37-40 PLSQL0301")]
    [Arguments("INSERT INTO tags SELECT cust_id FROM customers ORDER BY code + 1;", "25-32 NUMBER(10) -> VARCHAR2(10) sql-insert-value; 57-61 VARCHAR2(10) -> NUMBER operand")]
    [Arguments("INSERT INTO customers (code) VALUES (code);", "38-42 NUMBER -> VARCHAR2(10) sql-insert-value")]
    public async Task Ingest_Insert_ConvertsEachValueToItsColumn(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("UPDATE customers SET code = 7, balance = s, created_on = SYSTIMESTAMP WHERE cust_id = '100';", "29-30 NUMBER -> VARCHAR2(10) sql-set; 42-43 VARCHAR2(10) -> NUMBER(10,2) sql-set; 58-70 TIMESTAMP WITH TIME ZONE -> DATE sql-set; 87-92 CHAR(3) -> NUMBER sql-predicate-value")]
    [Arguments("UPDATE customers c SET c.code = c.balance + '1', nick = DEFAULT, customers.code = 1 WHERE CURRENT OF cur;", "33-48 NUMBER -> VARCHAR2(10) sql-set; 45-48 CHAR(1) -> NUMBER operand; 66-80 PLSQL0301")]
    [Arguments("UPDATE customers SET code = '', balance = NULL;", "")]
    [Arguments("UPDATE customers SET ROW = c WHERE code = 1;", "36-40 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("UPDATE customers SET ROW = t;", "28-29 PLSQL0302")]
    [Arguments("UPDATE customers SET nope = 1, code = n;", "39-40 NUMBER -> VARCHAR2(10) sql-set; 22-26 PLSQL0301")]
    [Arguments("UPDATE customers SET cust_id = code WHERE nope = 1;", "32-36 VARCHAR2(10) -> NUMBER(10) sql-set; 43-47 PLSQL0301")]
    [Arguments("DELETE FROM customers WHERE code = 1;", "29-33 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE customers c WHERE c.code = 1;", "26-32 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE CURRENT OF cur;", "")]
    [Arguments("DELETE FROM customers;", "")]
    [Arguments("DELETE FROM customers PARTITION (p1) c WHERE c.code = 1;", "46-52 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("SELECT cust_id INTO n FROM customers SAMPLE BLOCK (10) c WHERE c.code = 1;", "64-70 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    public async Task Ingest_UpdateOrDelete_ConvertsToTheColumnOfItsTable(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("DELETE FROM customers WHERE code = nv;", "29-33 VARCHAR2(10) -> NVARCHAR2 sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE created_on = SYSTIMESTAMP;", "29-39 DATE -> TIMESTAMP WITH TIME ZONE sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE cust_id LIKE '12%';", "29-36 NUMBER(10) -> VARCHAR2 sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE created_on = TO_DATE(created_on);", "50-60 DATE -> VARCHAR2 argument")]
    [Arguments("SELECT DECODE(cust_id, '1', 10, 2, '20') INTO n FROM customers;", "15-22 NUMBER(10) -> CHAR argument; 33-34 NUMBER -> CHAR argument; 36-40 CHAR(2) -> NUMBER argument")]
    [Arguments("SELECT DECODE(n, '1', 10, 2, '20') INTO n FROM dual;", "15-16 NUMBER -> CHAR argument; 27-28 NUMBER -> CHAR argument; 30-34 CHAR(2) -> NUMBER argument")]
    [Arguments("DELETE FROM customers WHERE UPPER(code) = 1 OR code || 1 = 2 OR code + 1 = 3;", "29-40 VARCHAR2(10) -> NUMBER sql-predicate-value; 48-57 VARCHAR2(11) -> NUMBER sql-predicate-value; 56-57 NUMBER -> VARCHAR2 operand; 65-69 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE code BETWEEN 1 AND 2 OR code IN (3, 4) OR NOT (code) <> 5 OR -code = 6;", "29-33 VARCHAR2(10) -> NUMBER sql-predicate-column; 53-57 VARCHAR2(10) -> NUMBER sql-predicate-column; 76-80 VARCHAR2(10) -> NUMBER sql-predicate-column; 91-95 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE CASE WHEN code = 1 THEN 2 END = '3' OR UPPER(cust_id) = 'X';", "39-43 VARCHAR2(10) -> NUMBER sql-predicate-column; 61-64 CHAR(1) -> NUMBER sql-predicate-value; 74-81 NUMBER(10) -> VARCHAR2 argument")]
    [Arguments("DELETE FROM customers WHERE cust_id = i;", "39-40 PLS_INTEGER -> NUMBER sql-predicate-value")]
    [Arguments("DELETE FROM customers WHERE code = i;", "29-37 PLSQL0305")]
    [Arguments("DELETE FROM customers WHERE code = b;", "29-37 PLSQL0304")]
    [Arguments("DELETE FROM customers WHERE created_on + s > d;", "29-43 PLSQL0305")]
    [Arguments("SELECT CASE WHEN code = 1 THEN code || 2 END INTO s FROM customers;", "8-45 VARCHAR2(11) -> VARCHAR2(10) sql-into; 18-22 VARCHAR2(10) -> NUMBER operand; 40-41 NUMBER -> VARCHAR2 operand")]
    public async Task Ingest_Predicate_NamesTheSideThatConverts(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    // The block declares code, n, s, t and c too.
    [Test]
    [Arguments("DELETE FROM customers WHERE cust_id = s AND balance = code;", "39-40 VARCHAR2(10) -> NUMBER sql-predicate-value; 55-59 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM tags WHERE amount = s;", "24-30 PLSQL0301")]
    [Arguments("SELECT cust_id INTO n FROM customers, orders;", "8-15 PLSQL0301")]
    [Arguments("SELECT nope INTO n FROM customers;", "8-12 PLSQL0301")]
    [Arguments("DELETE FROM nowhere WHERE code = '1' AND other = '1' AND n = '1';", "13-20 PLSQL0301; 27-31 PLSQL0303; 58-59 PLSQL0303")]
    [Arguments("DELETE FROM nowhere w WHERE w.code = '1' AND nowhere.x = '1' AND n = f('1');", "72-75 CHAR(1) -> NUMBER argument; 13-20 PLSQL0301; 46-55 PLSQL0301; 66-67 PLSQL0303")]
    [Arguments("SELECT a.code INTO n FROM nowhere a, nowhere b, elsewhere, customers c WHERE c.code = 1 AND cust_id = '1';", "78-84 VARCHAR2(10) -> NUMBER sql-predicate-column; 103-106 CHAR(1) -> NUMBER sql-predicate-value; 27-34 PLSQL0301; 49-58 PLSQL0301")]
    [Arguments("SELECT * INTO n FROM nowhere;", "22-29 PLSQL0301")]
    [Arguments("SELECT code, w.*, code INTO n, n, n FROM customers, nowhere w;", "8-12 PLSQL0303; 19-23 PLSQL0303; 53-60 PLSQL0301")]
    [Arguments("SELECT c.code INTO n FROM customers c;", "8-14 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("SELECT c.code INTO n FROM customers;", "8-14 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("SELECT t.code INTO n FROM tags t;", "8-14 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("SELECT customers.code INTO n FROM customers x;", "8-22 PLSQL0301")]
    [Arguments("SELECT x.nope, x.code INTO n, n FROM customers x;", "16-22 VARCHAR2(10) -> NUMBER sql-into; 10-14 PLSQL0301")]
    [Arguments("SELECT hr.places.id INTO d FROM hr.places;", "8-20 PLSQL0304")]
    [Arguments("SELECT places.id, hr.places.id INTO d, d FROM places;", "8-17 PLSQL0304; 19-31 PLSQL0304")]
    [Arguments("SELECT x.id INTO d FROM no.places x;", "25-34 PLSQL0301")]
    [Arguments("SELECT code c, cust_id q INTO n, n FROM customers WHERE q = 1 ORDER BY c + 1, q || 'x';", "8-12 VARCHAR2(10) -> NUMBER sql-into; 72-73 VARCHAR2(10) -> NUMBER operand; 79-80 NUMBER(10) -> VARCHAR2 operand; 57-58 PLSQL0301")]
    [Arguments("SELECT cust_id code INTO n FROM customers ORDER BY code;", "")]
    [Arguments("SELECT cust_id code INTO n FROM customers ORDER BY code + 1;", "52-56 PLSQL0301")]
    [Arguments("SELECT code x, nick x INTO s, nv FROM customers ORDER BY x || 1;", "58-59 PLSQL0301")]
    [Arguments("SELECT \"code\" INTO n FROM customers;", "8-14 PLSQL0301")]
    [Arguments("SELECT odd INTO n FROM orders;", "8-11 PLSQL0301")]
    [Arguments("SELECT * INTO n, n, n, n, n, n FROM orders;", "8-9 VARCHAR2(10) -> NUMBER sql-into; 8-9 VARCHAR2(20) -> NUMBER sql-into; 8-9 PLSQL0304; 8-9 PLSQL0301")]
    [Arguments("SELECT code INTO n, n FROM customers;", "13-22 PLSQL0302")]
    [Arguments("SELECT code INTO nope FROM customers;", "18-22 PLSQL0301")]
    [Arguments("SELECT code INTO f FROM customers;", "18-19 PLSQL0302")]
    [Arguments("SELECT s INTO n FROM customers WHERE pos = '1';", "8-9 VARCHAR2(10) -> NUMBER sql-into; 38-47 PLSQL0305")]
    [Arguments("SELECT p.code INTO n FROM customers p;", "8-14 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("SELECT t.a INTO s FROM customers;", "8-11 NUMBER -> VARCHAR2(10) sql-into")]
    [Arguments("SELECT code INTO n FROM customers WHERE s = cust_id AND nick = t.b AND c.created_on = nick;", "8-12 VARCHAR2(10) -> NUMBER sql-into; 41-42 VARCHAR2(10) -> NUMBER sql-predicate-value; 64-67 VARCHAR2(9) -> NVARCHAR2 sql-predicate-value; 87-91 NVARCHAR2(20) -> DATE sql-predicate-column")]
    [Arguments("SELECT c.code INTO c.cust_id FROM customers c WHERE c.balance = '1';", "8-14 VARCHAR2(10) -> NUMBER(10) sql-into; 65-68 CHAR(1) -> NUMBER sql-predicate-value")]
    [Arguments("SELECT order_id INTO s FROM orders, nowhere WHERE placed = '1';", "8-16 NUMBER(10) -> VARCHAR2(10) sql-into; 60-63 CHAR(1) -> DATE sql-predicate-value; 37-44 PLSQL0301")]
    public async Task Ingest_NameInSql_IsAColumnBeforeAPlSqlName(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("SELECT initcap(code), initcap INTO n, n FROM customers;", "8-15 PLSQL0302; 23-30 PLSQL0302")]
    [Arguments("SELECT NVL(code, 1), TRIM(code), COUNT(*) + 1 INTO n, vn, s FROM customers;", "8-20 VARCHAR2 -> NUMBER sql-into; 18-19 NUMBER -> VARCHAR2 argument; 22-32 VARCHAR2(10) -> VARCHAR2(10) NOT NULL sql-into; 34-46 NUMBER -> VARCHAR2(10) sql-into")]
    [Arguments("SELECT ROWNUM, sq.NEXTVAL, sq.CURRVAL, USER INTO s, s, s, n FROM dual WHERE ROWNUM < '10' AND LEVEL = '1';", "8-14 NUMBER -> VARCHAR2(10) sql-into; 16-26 NUMBER -> VARCHAR2(10) sql-into; 28-38 NUMBER -> VARCHAR2(10) sql-into; 40-44 VARCHAR2 -> NUMBER sql-into; 86-90 CHAR(2) -> NUMBER sql-predicate-value; 103-106 CHAR(1) -> NUMBER sql-predicate-value")]
    [Arguments("SELECT ROWID, x.ROWID INTO n, s FROM customers x WHERE ROWID = s;", "15-22 ROWID -> VARCHAR2(10) sql-into; 64-65 VARCHAR2(10) -> ROWID sql-predicate-value; 8-13 PLSQL0304")]
    [Arguments("SELECT ROWID INTO s FROM customers, orders;", "8-13 PLSQL0301")]
    [Arguments("INSERT INTO tags VALUES (LEVEL);", "26-31 PLSQL0301")]
    [Arguments("SELECT COUNT(DISTINCT code), SUM(ALL code), MAX(created_on), AVG(balance) INTO i, n, s, s FROM customers;", "8-28 NUMBER -> PLS_INTEGER sql-into; 38-42 VARCHAR2(10) -> NUMBER argument; 45-60 DATE -> VARCHAR2(10) sql-into; 62-74 NUMBER -> VARCHAR2(10) sql-into")]
    [Arguments("SELECT COUNT(*) INTO pos FROM customers;", "8-16 NUMBER -> POSITIVEN sql-into")]
    [Arguments("SELECT MAX(code) INTO vn FROM customers;", "8-17 VARCHAR2(10) -> VARCHAR2(10) NOT NULL sql-into")]
    [Arguments("SELECT NVL2(code, 1, 2), SYSDATE, f('1'), f(x => '2') INTO s, s, n, n FROM customers;", "8-24 NUMBER -> VARCHAR2(10) sql-into; 26-33 DATE -> VARCHAR2(10) sql-into; 35-41 VARCHAR2 -> NUMBER sql-into; 37-40 CHAR(1) -> NUMBER argument; 43-54 VARCHAR2 -> NUMBER sql-into; 50-53 CHAR(1) -> NUMBER argument")]
    [Arguments("SELECT SQLCODE INTO n FROM dual;", "8-15 PLSQL0301")]
    [Arguments("SELECT nope(1) INTO n FROM dual;", "8-12 PLSQL0301")]
    [Arguments("SELECT t.nextval INTO s FROM dual;", "10-17 PLSQL0301")]
    [Arguments("SELECT l.COUNT, l('1') INTO s, s FROM dual;", "8-15 PLS_INTEGER -> VARCHAR2(10) sql-into; 17-23 NUMBER -> VARCHAR2(10) sql-into; 19-22 CHAR(1) -> PLS_INTEGER argument")]
    [Arguments("SELECT SYSTIMESTAMP INTO s FROM nowhere;", "8-20 TIMESTAMP WITH TIME ZONE -> VARCHAR2(10) sql-into; 33-40 PLSQL0301")]
    [Arguments("n := COUNT(1);", "6-11 PLSQL0301")]
    [Arguments("SELECT CAST(code AS NUMBER), CAST('1' AS DATE) INTO n, s FROM customers;", "30-47 DATE -> VARCHAR2(10) sql-into")]
    [Arguments("SELECT upper(s) INTO n FROM dual;", "8-16 VARCHAR2(10) -> NUMBER sql-into")]
    public async Task Ingest_WhatOnlySqlHas_IsKnownThereOnly(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("DELETE FROM customers WHERE code IN ((SELECT 1 FROM dual) UNION (SELECT 2 FROM dual)) AND code = 1;", "91-95 VARCHAR2(10) -> NUMBER sql-predicate-column; 37-86 PLSQL0204")]
    [Arguments("SELECT ROW_NUMBER() OVER (PARTITION BY code ORDER BY (SELECT 1 FROM dual)), code INTO n, n FROM customers WHERE code = 1;", "77-81 VARCHAR2(10) -> NUMBER sql-into; 113-117 VARCHAR2(10) -> NUMBER sql-predicate-column; 8-75 PLSQL0203")]
    [Arguments("SELECT x.f(1) OVER (ORDER BY 1) + code INTO n FROM customers WHERE code = 1;", "68-72 VARCHAR2(10) -> NUMBER sql-predicate-column; 8-32 PLSQL0203")]
    [Arguments("SELECT LAST_VALUE(code) IGNORE NULLS OVER (ORDER BY 1) INTO n FROM customers WHERE code = 1;", "84-88 VARCHAR2(10) -> NUMBER sql-predicate-column; 8-55 PLSQL0203")]
    [Arguments("SELECT LISTAGG(code, ',') WITHIN GROUP (ORDER BY code) INTO n FROM customers WHERE code = 1;", "84-88 VARCHAR2(10) -> NUMBER sql-predicate-column; 8-55 PLSQL0101")]
    [Arguments("SELECT MAX(code) KEEP (DENSE_RANK FIRST ORDER BY 1) INTO n FROM customers WHERE code = 1;", "81-85 VARCHAR2(10) -> NUMBER sql-predicate-column; 8-52 PLSQL0101")]
    [Arguments("SELECT EXTRACT(YEAR FROM created_on) INTO n FROM customers WHERE code = 1;", "66-70 VARCHAR2(10) -> NUMBER sql-predicate-column; 8-37 PLSQL0101")]
    [Arguments("SELECT code INTO n FROM customers@far WHERE code = '1';", "8-12 PLSQL0303; 25-38 PLSQL0204; 45-49 PLSQL0303")]
    [Arguments("SELECT x.a, c.code INTO n, n FROM hr.t@far.away x, customers c WHERE c.code = 1 AND s = 1;", "13-19 VARCHAR2(10) -> NUMBER sql-into; 70-76 VARCHAR2(10) -> NUMBER sql-predicate-column; 35-48 PLSQL0204; 85-86 PLSQL0303")]
    [Arguments("SELECT f@far(code + 1), code INTO n, n FROM customers;", "14-18 VARCHAR2(10) -> NUMBER operand; 25-29 VARCHAR2(10) -> NUMBER sql-into; 8-13 PLSQL0204")]
    [Arguments("SELECT sq.NEXTVAL@far INTO s FROM dual;", "8-22 PLSQL0204")]
    public async Task Ingest_PartThatIsNotRead_IsOneEntryAndTheRestIsAnalysed(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("MERGE INTO customers c USING tags t ON (c.code = t.code) WHEN MATCHED THEN UPDATE SET c.nick = 1;", "1-98 PLSQL0202")]
    [Arguments("WITH q AS (SELECT 1 a FROM dual) SELECT a INTO n FROM q;", "1-57 PLSQL0204")]
    [Arguments("SELECT code INTO n FROM customers UNION ALL SELECT code FROM tags;", "1-67 PLSQL0204")]
    [Arguments("SELECT code INTO n FROM customers MINUS SELECT code FROM tags;", "1-63 PLSQL0204")]
    [Arguments("SELECT code INTO n FROM (SELECT code FROM customers);", "1-54 PLSQL0204")]
    [Arguments("SELECT code INTO n FROM customers CONNECT BY PRIOR code = nick;", "1-64 PLSQL0204")]
    [Arguments("SELECT code INTO n FROM customers START WITH code = 1 CONNECT BY PRIOR code = nick;", "1-84 PLSQL0204")]
    [Arguments("SELECT a INTO n FROM customers PIVOT (COUNT(*) FOR code IN (1));", "1-65 PLSQL0204")]
    [Arguments("SELECT a INTO n FROM customers MODEL DIMENSION BY (code) MEASURES (nick) RULES (nick[1] = 1);", "1-94 PLSQL0204")]
    [Arguments("SELECT code INTO n FROM customers FETCH FIRST 1 ROW ONLY;", "1-58 PLSQL0204")]
    [Arguments("SELECT code INTO n FROM customers AS OF TIMESTAMP SYSDATE;", "1-59 PLSQL0204")]
    [Arguments("SELECT code INTO n FROM customers NATURAL JOIN tags;", "1-53 PLSQL0204")]
    [Arguments("SELECT code INTO n FROM customers GROUP BY ROLLUP(code);", "1-57 PLSQL0204")]
    [Arguments("SELECT code INTO n FROM TABLE(l);", "1-34 PLSQL0204")]
    [Arguments("SELECT code FROM customers;", "1-28 PLSQL0204")]
    [Arguments("INSERT ALL INTO tags VALUES (1) SELECT 1 FROM dual;", "1-52 PLSQL0204")]
    [Arguments("INSERT INTO tags VALUES (1) LOG ERRORS;", "1-40 PLSQL0204")]
    [Arguments("DELETE FROM (SELECT * FROM tags) WHERE code = 1;", "1-49 PLSQL0204")]
    [Arguments("UPDATE customers SET code = &x WHERE code = 1;", "1-47 PLSQL0204")]
    [Arguments("SELECT code = 1 INTO n FROM customers;", "1-39 PLSQL0204")]
    [Arguments("SELECT code INTO n FROM customers WHERE;", "1-41 PLSQL0204")]
    [Arguments("UPDATE customers SET WHERE code = 1;", "1-37 PLSQL0204")]
    public async Task Ingest_StatementThatIsNotRead_IsOneEntry(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("SELECT code INTO vn FROM customers LEFT JOIN tags USING (code);", "")]
    [Arguments("SELECT code INTO vn FROM customers RIGHT JOIN tags USING (code);", "")]
    [Arguments("SELECT code INTO vn FROM orders CROSS JOIN customers JOIN tags USING (code) RIGHT JOIN dual ON 1 = 1;", "8-12 VARCHAR2(10) -> VARCHAR2(10) NOT NULL sql-into")]
    [Arguments("SELECT '1' q INTO n FROM nowhere ORDER BY q + 1, q;", "8-11 CHAR(1) -> NUMBER sql-into; 26-33 PLSQL0301")]
    [Arguments("SELECT o.cust_id INTO vn FROM nowhere w, orders o WHERE nope(+) = o.order_id;", "31-38 PLSQL0301")]
    [Arguments("SELECT o.cust_id INTO vn FROM nowhere w, orders o WHERE w.id(+) = o.order_id;", "31-38 PLSQL0301")]
    [Arguments("SELECT code INTO n FROM customers WHERE code = 1 garbage here;", "1-63 PLSQL0204")]
    [Arguments("UPDATE customers SET code = 1 WHERE code = 2 extra;", "1-52 PLSQL0204")]
    [Arguments("SELECT code INTO n FROM customers WHERE created_on = DATE '2020-01-01' OR created_on > SYSDATE - '1';", "8-12 VARCHAR2(10) -> NUMBER sql-into; 88-101 PLSQL0305")]
    [Arguments("SELECT MAX(DECODE(code, 1, 2)) INTO s FROM customers;", "8-31 NUMBER -> VARCHAR2(10) sql-into; 19-23 VARCHAR2(10) -> NUMBER argument")]
    [Arguments("SELECT CASE code WHEN 1 THEN 2 END INTO n FROM customers WHERE CASE code WHEN 1 THEN 2 END = '2';", "13-17 VARCHAR2(10) -> NUMBER operand; 69-73 VARCHAR2(10) -> NUMBER sql-predicate-column; 94-97 CHAR(1) -> NUMBER sql-predicate-value")]
    [Arguments("DELETE FROM customers WHERE code = ANY (1, 2);", "1-47 PLSQL0204")]
    [Arguments("DELETE FROM customers WHERE (code, cust_id) IN ((1, '2'), (3, 4)) AND code = 1;", "1-80 PLSQL0204")]
    [Arguments("DELETE FROM customers WHERE code LIKE 1 ESCAPE '!' AND nick LIKE code;", "39-40 NUMBER -> VARCHAR2 sql-predicate-value; 66-70 VARCHAR2(10) -> NVARCHAR2 sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE code IS NULL AND cust_id IS NOT NULL AND code = 1;", "70-74 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE code IS OF TYPE (x) AND code = 1;", "1-62 PLSQL0204")]
    [Arguments("DELETE FROM customers WHERE REGEXP_LIKE(cust_id, 'x') AND code = 1;", "59-63 VARCHAR2(10) -> NUMBER sql-predicate-column; 29-40 PLSQL0301")]
    [Arguments("LOCK TABLE customers IN EXCLUSIVE MODE;", "1-40 PLSQL0101")]
    [Arguments("SELECT DISTINCT (code) INTO n FROM customers;", "18-22 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("SELECT code INTO n FROM customers ORDER BY 1, '1', code;", "8-12 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("SELECT p.n INTO s FROM customers WHERE p.code = code;", "8-11 NUMBER -> VARCHAR2(10) sql-into; 49-53 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("SELECT s.code INTO n FROM tags s;", "8-14 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("SELECT s.nope INTO n FROM customers;", "10-14 PLSQL0301")]
    [Arguments("UPDATE tags t SET t.code = t.a;", "30-31 PLSQL0301")]
    [Arguments("INSERT INTO tags t VALUES (t.a);", "28-31 NUMBER -> VARCHAR2(10) sql-insert-value")]
    [Arguments("INSERT INTO tags VALUES t;", "25-26 PLSQL0302")]
    [Arguments("UPDATE tags SET code = code || 1;", "24-33 VARCHAR2(11) -> VARCHAR2(10) sql-set; 32-33 NUMBER -> VARCHAR2 operand")]
    [Arguments("SELECT x.code INTO n FROM customers c, LATERAL (SELECT 1 FROM dual) x;", "1-71 PLSQL0204")]
    [Arguments("SELECT code INTO n FROM customers c LEFT JOIN orders o ON c.cust_id = o.cust_id AND nope = 1;", "8-12 VARCHAR2(10) -> NUMBER sql-into; 71-80 VARCHAR2(10) -> NUMBER sql-predicate-column; 85-89 PLSQL0301")]
    [Arguments("SELECT 'a' || (code + 1) INTO n FROM customers WHERE (code) = (1);", "8-25 VARCHAR2 -> NUMBER sql-into; 16-20 VARCHAR2(10) -> NUMBER operand; 16-24 NUMBER -> VARCHAR2 operand; 55-59 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE code || (SELECT 1 FROM dual) = 1;", "29-57 VARCHAR2(11) -> NUMBER sql-predicate-value; 37-57 NUMBER -> VARCHAR2 operand")]
    [Arguments("UPDATE customers SET balance = balance * '2', cust_id = NVL(code, '0');", "32-45 NUMBER -> NUMBER(10,2) sql-set; 42-45 CHAR(1) -> NUMBER operand; 57-71 VARCHAR2 -> NUMBER(10) sql-set")]
    [Arguments("SELECT COALESCE(cust_id, '1') INTO n FROM customers;", "26-29 CHAR(1) -> NUMBER argument")]
    [Arguments("SELECT code INTO n FROM customers WHERE UPPER((SELECT 1 FROM dual)) = 1 AND code = 1;", "8-12 VARCHAR2(10) -> NUMBER sql-into; 41-68 VARCHAR2 -> NUMBER sql-predicate-value; 47-67 NUMBER -> VARCHAR2 argument; 77-81 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("SELECT q'[a]' INTO n FROM customers WHERE nick = N'x' AND code = :b1;", "8-14 CHAR(1) -> NUMBER sql-into; 66-69 PLSQL0301")]
    [Arguments("SELECT code BULK COLLECT INTO l FROM customers WHERE code = 1;", "8-12 VARCHAR2(10) -> NUMBER sql-into; 54-58 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("INSERT INTO tags (code) VALUES (1) RETURNING code INTO n;", "33-34 NUMBER -> VARCHAR2(10) sql-insert-value; 46-50 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("UPDATE customers SET code = 1 WHERE code = 2 RETURN code, nick BULK COLLECT INTO l, l;", "29-30 NUMBER -> VARCHAR2(10) sql-set; 37-41 VARCHAR2(10) -> NUMBER sql-predicate-column; 53-57 VARCHAR2(10) -> NUMBER sql-into; 59-63 NVARCHAR2(20) -> NUMBER sql-into")]
    [Arguments("DELETE FROM customers WHERE code = 1 RETURNING code INTO n;", "29-33 VARCHAR2(10) -> NUMBER sql-predicate-column; 48-52 VARCHAR2(10) -> NUMBER sql-into")]
    [Arguments("SELECT (SELECT MAX(code) FROM customers) INTO n FROM customers WHERE code = 1;", "8-41 VARCHAR2(10) -> NUMBER sql-into; 70-74 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE code = (SELECT 1 FROM dual) AND code = 1;", "29-33 VARCHAR2(10) -> NUMBER sql-predicate-column; 61-65 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE code + 1 IN (SELECT 1 FROM dual) AND code = 1;", "29-33 VARCHAR2(10) -> NUMBER sql-predicate-column; 66-70 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE (code, code + 1) NOT IN (SELECT 1, 2 FROM dual) AND code = 1;", "30-34 VARCHAR2(10) -> NUMBER sql-predicate-column; 36-40 VARCHAR2(10) -> NUMBER sql-predicate-column; 81-85 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE (code, code + 1) = (SELECT 1, 2 FROM dual) AND code = 1;", "30-34 VARCHAR2(10) -> NUMBER sql-predicate-column; 36-40 VARCHAR2(10) -> NUMBER sql-predicate-column; 76-80 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE NOT EXISTS (SELECT 1 FROM dual) AND code = 1;", "65-69 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE code > ANY (SELECT 1 FROM dual) AND code = 1;", "29-33 VARCHAR2(10) -> NUMBER sql-predicate-column; 65-69 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("UPDATE customers SET (cust_id, code) = (SELECT 1, 2 FROM dual), balance = '1' WHERE code = 1;", "51-52 NUMBER -> VARCHAR2(10) sql-set; 75-78 CHAR(1) -> NUMBER(10,2) sql-set; 85-89 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("UPDATE customers SET code = (SELECT 1 FROM dual) WHERE code = 1;", "29-49 NUMBER -> VARCHAR2(10) sql-set; 56-60 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("INSERT INTO tags VALUES ((SELECT 1 FROM dual));", "26-46 NUMBER -> VARCHAR2(10) sql-insert-value")]
    [Arguments("INSERT INTO tags (SELECT 1 FROM dual);", "26-27 NUMBER -> VARCHAR2(10) sql-insert-value")]
    public async Task Ingest_CombinedForms_LeaveNothingOut(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    // No semicolon stands inside a SQL statement, so one ends it whatever is still open.
    [Test]
    [Arguments("SELECT CASE WHEN code = 1 THEN 2 INTO n FROM customers;")]
    [Arguments("UPDATE customers SET code = CASE code WHEN '1' THEN CASE WHEN 1 = 1 THEN 2 END;")]
    [Arguments("DELETE FROM customers WHERE code = (CASE WHEN 1 = 1 THEN 2;")]
    [Arguments("OPEN cur FOR SELECT CASE WHEN 1 = 1 THEN 2 FROM dual;")]
    public async Task Ingest_StatementWithACaseWithoutItsEnd_IsOneEntryUpToItsSemicolon(string statement) =>
        await Assert.That(Show(statement)).IsEqualTo($"1-{statement.Length + 1} PLSQL0204");

    [Test]
    public async Task Ingest_CursorWithACaseWithoutItsEnd_LosesNoOtherDeclaration() {
        var result = ReadWith("CREATE PROCEDURE p IS\nCURSOR c IS SELECT CASE WHEN 1 = 1 THEN 2 FROM dual;\ns VARCHAR2(9) := SYSDATE;\nBEGIN NULL; END;\n/\n", [("s.sql", Tables)]);
        await Assert.That(string.Join("; ", result.Conversions.Select(Brief))).IsEqualTo("DATE -> VARCHAR2(9) initializer");
        await Assert.That(result.Coverage.Entries.Select(static entry => $"{entry.Code} {entry.Span!.Line}")).IsEquivalentTo(["PLSQL0204 2"]);
    }

    // Without the table a name of PL/SQL may be a column of it, so what it converts is not stated.
    [Test]
    [Arguments("DELETE FROM tags WHERE code = 1;", "24-28 VARCHAR2(10) -> NUMBER sql-predicate-column", "13-17 PLSQL0301; 24-28 PLSQL0303")]
    [Arguments("DELETE FROM tags WHERE n = '1';", "28-31 CHAR(1) -> NUMBER sql-predicate-value", "13-17 PLSQL0301; 24-25 PLSQL0303")]
    [Arguments("SELECT code INTO n FROM tags;", "8-12 VARCHAR2(10) -> NUMBER sql-into", "8-12 PLSQL0303; 25-29 PLSQL0301")]
    [Arguments("INSERT INTO tags (code) VALUES (n);", "33-34 NUMBER -> VARCHAR2(10) sql-insert-value", "13-17 PLSQL0301")]
    public async Task Ingest_NameAColumnMayHave_NeedsTheTable(string statement, string withTable, string without) {
        await Assert.That(Show(statement)).IsEqualTo(withTable);
        await Assert.That(Show(statement, "CREATE TABLE z (a NUMBER);")).IsEqualTo(without);
    }

    [Test]
    public async Task Ingest_DualOfASchemaFile_ReplacesTheBuiltInOne() {
        const string Statement = "SELECT dummy INTO d FROM dual;";
        await Assert.That(Show(Statement)).IsEqualTo("8-13 VARCHAR2(1 BYTE) -> DATE sql-into");
        await Assert.That(Show(Statement, "CREATE TABLE dual (dummy NUMBER);")).IsEqualTo("8-13 PLSQL0304");
        // Another owner's table is not SYS's.
        await Assert.That(Show("SELECT dummy INTO d FROM sys.dual;", "CREATE TABLE hr.dual (dummy NUMBER);")).IsEqualTo("8-13 VARCHAR2(1 BYTE) -> DATE sql-into");
        await Assert.That(Show(Statement, "CREATE TABLE hr.dual (dummy NUMBER);")).IsEqualTo("8-13 VARCHAR2(1 BYTE) -> DATE sql-into");
        await Assert.That(Show("SELECT dummy INTO d FROM hr.dual;", "CREATE TABLE hr.dual (dummy NUMBER);")).IsEqualTo("8-13 PLSQL0304");
        await Assert.That(Show(Statement, "CREATE TABLE sys.dual (dummy NUMBER);")).IsEqualTo("8-13 PLSQL0304");
        await Assert.That(Show("SELECT dummy INTO d FROM sys.dual;", "CREATE TABLE sys.dual (dummy NUMBER);")).IsEqualTo("8-13 PLSQL0304");
        // A file that names it and leaves open what it is.
        const string Undecided = "CREATE TABLE sys.dual AS SELECT 1 dummy FROM t;";
        await Assert.That(Show(Statement, Undecided)).IsEqualTo("26-30 PLSQL0301");
        await Assert.That(Show("SELECT dummy INTO d FROM sys.dual;", Undecided)).IsEqualTo("26-34 PLSQL0301");
    }

    // A table of the statement wins over the package of that name; without one the name is the package's.
    [Test]
    public async Task Ingest_AliasNamedAsAPackage_IsTheTable() {
        static string Of(string alias) => string.Join("; ", ReadWith($"""
            CREATE PACKAGE k IS code DATE; END;
            /
            CREATE PROCEDURE q IS s NUMBER; v VARCHAR2(9); BEGIN
            SELECT k.code INTO v FROM tags {alias} WHERE k.code = s;
            END;
            /
            """, [("s.sql", Tables)]).Conversions.Select(Brief));
        await Assert.That(Of("k")).IsEqualTo("VARCHAR2(10) -> VARCHAR2(9) sql-into; VARCHAR2(10) -> NUMBER sql-predicate-column");
        await Assert.That(Of("x")).IsEqualTo("DATE -> VARCHAR2(9) sql-into");
    }

    /// <summary>What a statement converts and what it leaves out, with their columns. The statement after it is always read.</summary>
    internal static string Show(string statement, string tables = Tables) {
        var result = ReadWith($"CREATE PROCEDURE p IS\n{Declarations}\nBEGIN\n{statement}\ns := d;\nEND;\n/\n", [("s.sql", tables)]);
        var after = result.Conversions.Where(static fact => fact.Span.Line == 5).Select(Brief).SingleOrDefault();
        return string.Join("; ", [
            .. after == "DATE -> VARCHAR2(10) assignment" ? Array.Empty<string>() : ["the next statement is lost"],
            .. result.Conversions.Where(static fact => fact.Span.Line == 4).Select(static fact => $"{fact.Span.Column}-{fact.Span.EndColumn} {Brief(fact)}"),
            .. result.Coverage.Entries.Where(static entry => entry.Span?.Line is not 2).Select(static entry => $"{entry.Span?.Column}-{entry.Span?.EndColumn} {entry.Code}"),
        ]);
    }
}
