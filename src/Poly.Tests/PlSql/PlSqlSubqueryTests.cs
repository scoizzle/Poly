using static Poly.Tests.PlSql.PlSqlStatementTests;

namespace Poly.Tests.PlSql;

/// <summary>Queries inside SQL statements: what their values convert to, and which query's table a name means.</summary>
public class PlSqlSubqueryTests {
    [Test]
    [Arguments("SELECT (SELECT code FROM tags) INTO vn FROM dual;", "8-31 VARCHAR2(10) -> VARCHAR2(10) NOT NULL sql-into")]
    [Arguments("SELECT (SELECT 1 FROM dual), ((SELECT '1' FROM dual)) INTO i, n FROM dual;", "31-53 CHAR(1) -> NUMBER sql-into")]
    [Arguments("INSERT INTO customers (cust_id, code) VALUES ((SELECT '7' FROM dual), (SELECT 7 FROM dual));", "47-69 CHAR(1) -> NUMBER(10) sql-insert-value; 71-91 NUMBER -> VARCHAR2(10) sql-insert-value")]
    [Arguments("UPDATE customers SET balance = (SELECT 1 FROM dual), code = 'a' || (SELECT 2 FROM dual);", "68-88 NUMBER -> VARCHAR2 operand")]
    [Arguments("UPDATE customers SET (cust_id) = (SELECT code FROM tags);", "34-57 VARCHAR2(10) -> NUMBER(10) sql-set")]
    [Arguments("UPDATE customers SET (cust_id, code) = (SELECT code, order_id FROM tags, orders WHERE amount = '1');", "48-52 VARCHAR2(10) -> NUMBER(10) sql-set; 54-62 NUMBER(10) -> VARCHAR2(10) sql-set; 96-99 CHAR(1) -> NUMBER sql-predicate-value")]
    [Arguments("UPDATE customers SET (cust_id, code) = (SELECT 1 FROM dual);", "40-60 PLSQL0302")]
    [Arguments("UPDATE customers SET (code, nick) = (SELECT * FROM nowhere);", "52-59 PLSQL0301")]
    [Arguments("DELETE FROM customers WHERE code = (SELECT cust_id FROM orders) AND (SELECT order_id FROM orders) = code;", "101-105 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE created_on > (SELECT MAX(placed) FROM orders WHERE note = 1 GROUP BY note HAVING COUNT(*) > '1');", "80-84 VARCHAR2(20) -> NUMBER sql-predicate-column; 121-124 CHAR(1) -> NUMBER sql-predicate-value")]
    [Arguments("DELETE FROM customers WHERE cust_id = (SELECT 1, 2 FROM dual);", "39-62 PLSQL0302")]
    [Arguments("DELETE FROM customers WHERE cust_id = (SELECT * FROM nowhere);", "54-61 PLSQL0301")]
    [Arguments("DELETE FROM customers WHERE cust_id = (SELECT NULL FROM dual) OR cust_id = (SELECT CASE WHEN 1 = 1 THEN '1' END FROM dual);", "76-123 CHAR -> NUMBER sql-predicate-value")]
    [Arguments("DELETE FROM customers WHERE created_on = (SELECT cust_id FROM orders o WHERE order_id = '1');", "42-93 VARCHAR2(10) -> DATE sql-predicate-value; 89-92 CHAR(1) -> NUMBER sql-predicate-value")]
    [Arguments("SELECT code INTO s FROM customers ORDER BY (SELECT 1 + '1' FROM dual);", "56-59 CHAR(1) -> NUMBER operand")]
    public async Task Ingest_ScalarSubquery_IsAValueOfItsItemsType(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("DELETE FROM customers WHERE code IN (SELECT order_id FROM orders);", "29-33 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM orders WHERE order_id NOT IN (SELECT code FROM tags);", "50-54 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM orders WHERE order_id IN ((SELECT code FROM tags));", "47-51 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM orders WHERE order_id IN ((SELECT code FROM tags), '2');", "39-62 VARCHAR2(10) -> NUMBER sql-predicate-value; 64-67 CHAR(1) -> NUMBER sql-predicate-value")]
    [Arguments("DELETE FROM customers WHERE (cust_id, code) IN (SELECT '1' || 'x', cust_id + 1 FROM orders);", "39-43 VARCHAR2(10) -> NUMBER sql-predicate-column; 56-66 CHAR(2) -> NUMBER sql-predicate-value; 68-75 VARCHAR2(10) -> NUMBER operand")]
    [Arguments("DELETE FROM customers WHERE (cust_id, code) NOT IN (SELECT 1 FROM dual) AND code = 1;", "77-81 VARCHAR2(10) -> NUMBER sql-predicate-column; 52-72 PLSQL0302")]
    [Arguments("DELETE FROM customers WHERE (created_on, b) = (SELECT 1, 1 FROM dual);", "55-56 PLSQL0304; 58-59 PLSQL0304")]
    [Arguments("DELETE FROM customers WHERE code IN (SELECT 'a', 'b' FROM dual);", "37-64 PLSQL0302")]
    [Arguments("DELETE FROM orders WHERE order_id > ANY (SELECT code FROM tags) OR order_id <= SOME (SELECT code FROM tags) OR order_id <> ALL (SELECT code FROM tags);", "49-53 VARCHAR2(10) -> NUMBER sql-predicate-column; 93-97 VARCHAR2(10) -> NUMBER sql-predicate-column; 136-140 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE (cust_id, code) = ANY (SELECT order_id, order_id FROM orders);", "39-43 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE cust_id IN (SELECT nope FROM nowhere);", "58-65 PLSQL0301")]
    [Arguments("DELETE FROM customers WHERE (cust_id, code) IN (SELECT * FROM nowhere);", "63-70 PLSQL0301")]
    [Arguments("DELETE FROM customers WHERE code = i OR code IN (SELECT placed FROM orders) OR created_on IN (SELECT order_id FROM orders);", "41-45 VARCHAR2(10) -> DATE sql-predicate-column; 29-37 PLSQL0305; 80-123 PLSQL0304")]
    public async Task Ingest_ComparisonWithAQuery_ConvertsTheOperandAndTheItem(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("DELETE FROM customers c WHERE EXISTS (SELECT 1 FROM orders o WHERE o.cust_id = c.cust_id);", "68-77 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers c WHERE NOT EXISTS (SELECT * FROM orders WHERE order_id = '1');", "81-84 CHAR(1) -> NUMBER sql-predicate-value")]
    [Arguments("DELETE FROM customers c WHERE EXISTS (SELECT NULL FROM orders WHERE code = 1);", "69-73 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers c WHERE EXISTS (SELECT 1 + '1' FROM nowhere) AND code = 1;", "50-53 CHAR(1) -> NUMBER operand; 72-76 VARCHAR2(10) -> NUMBER sql-predicate-column; 59-66 PLSQL0301")]
    public async Task Ingest_Exists_ReadsItsQueryAndConvertsNothing(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    // Every query here sees another meaning: customers.code is a VARCHAR2(10), orders.amount a NUMBER(10,2), and the block's code a NUMBER.
    [Test]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM tags WHERE code = 1);", "62-66 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM orders WHERE code = 1);", "64-68 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM orders WHERE EXISTS (SELECT 1 FROM dual WHERE code = '1');", "66-69 CHAR(1) -> NUMBER sql-predicate-value")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM orders WHERE EXISTS (SELECT 1 FROM dual WHERE code = 1 AND amount = '1' AND n = '1'));", "97-101 VARCHAR2(10) -> NUMBER sql-predicate-column; 119-122 CHAR(1) -> NUMBER sql-predicate-value; 131-134 CHAR(1) -> NUMBER sql-predicate-value")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM nowhere WHERE nick = 1 AND n = 1 AND other = 1) AND nick = 1;", "103-107 NVARCHAR2(20) -> NUMBER sql-predicate-column; 51-58 PLSQL0301; 65-69 PLSQL0303; 78-79 PLSQL0303")]
    [Arguments("DELETE FROM nowhere WHERE EXISTS (SELECT 1 FROM customers WHERE code = 1 AND n = '1' AND other = 1);", "65-69 VARCHAR2(10) -> NUMBER sql-predicate-column; 13-20 PLSQL0301; 78-79 PLSQL0303")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM orders, nowhere WHERE cust_id = 1 AND order_id = '1');", "100-103 CHAR(1) -> NUMBER sql-predicate-value; 59-66 PLSQL0301; 73-80 PLSQL0303")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM nowhere WHERE EXISTS (SELECT 1 FROM orders WHERE code = 1 AND cust_id = 1));", "113-120 VARCHAR2(10) -> NUMBER sql-predicate-column; 51-58 PLSQL0301; 100-104 PLSQL0303")]
    [Arguments("DELETE FROM customers c WHERE EXISTS (SELECT 1 FROM tags c WHERE c.code = 1 AND c.nick = 1 AND customers.code = 1);", "66-72 VARCHAR2(10) -> NUMBER sql-predicate-column; 83-87 PLSQL0301; 96-110 PLSQL0301")]
    [Arguments("DELETE FROM customers c WHERE EXISTS (SELECT 1 FROM nowhere x WHERE c.code = 1 AND x.code = 1);", "69-75 VARCHAR2(10) -> NUMBER sql-predicate-column; 53-60 PLSQL0301")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM tags WHERE customers.code = 1);", "62-76 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("DELETE FROM nowhere WHERE EXISTS (SELECT 1 FROM nowhere WHERE EXISTS (SELECT 1 FROM nowhere));", "13-20 PLSQL0301")]
    [Arguments("INSERT INTO customers (code) VALUES ((SELECT s FROM tags WHERE code = 1));", "64-68 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("INSERT INTO tags SELECT (SELECT c.cust_id FROM dual) FROM customers c;", "25-53 NUMBER(10) -> VARCHAR2(10) sql-insert-value")]
    [Arguments("UPDATE customers c SET code = (SELECT c.cust_id FROM dual WHERE nick = 1), balance = (SELECT order_id FROM orders o WHERE o.cust_id = c.cust_id);", "31-74 NUMBER(10) -> VARCHAR2(10) sql-set; 65-69 NVARCHAR2(20) -> NUMBER sql-predicate-column; 86-145 NUMBER(10) -> NUMBER(10,2) sql-set; 123-132 VARCHAR2(10) -> NUMBER sql-predicate-column")]
    [Arguments("SELECT code q INTO s FROM customers ORDER BY (SELECT q FROM dual);", "54-55 PLSQL0301")]
    [Arguments("SELECT c.cust_id INTO n FROM customers c JOIN orders o ON EXISTS (SELECT 1 FROM dual WHERE t.code = 1) JOIN tags t ON t.code = 1;", "119-125 VARCHAR2(10) -> NUMBER sql-predicate-column; 94-98 PLSQL0301")]
    [Arguments("SELECT c.code INTO vn FROM customers c, orders o WHERE c.cust_id = (SELECT order_id FROM orders x WHERE x.order_id(+) = 1);", "")]
    [Arguments("SELECT ROWNUM INTO s FROM customers WHERE EXISTS (SELECT 1 FROM tags WHERE ROWID = s AND ROWNUM < '2');", "8-14 NUMBER -> VARCHAR2(10) sql-into; 84-85 VARCHAR2(10) -> ROWID sql-predicate-value; 99-102 CHAR(1) -> NUMBER sql-predicate-value")]
    public async Task Ingest_NameInASubquery_MeansTheInnermostTableThatHasIt(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("DELETE FROM customers WHERE code IN (SELECT 1 FROM dual UNION SELECT 2 FROM dual) AND code = 1;", "87-91 VARCHAR2(10) -> NUMBER sql-predicate-column; 37-82 PLSQL0204")]
    [Arguments("DELETE FROM customers WHERE code = (WITH q AS (SELECT 1 a FROM dual) SELECT a FROM q) AND code = 1;", "91-95 VARCHAR2(10) -> NUMBER sql-predicate-column; 36-86 PLSQL0204")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM (SELECT 1 FROM dual)) AND code = 1;", "77-81 VARCHAR2(10) -> NUMBER sql-predicate-column; 36-72 PLSQL0204")]
    [Arguments("DELETE FROM customers WHERE code > ANY (SELECT 1 FROM customers CONNECT BY PRIOR code = nick) AND code = 1;", "99-103 VARCHAR2(10) -> NUMBER sql-predicate-column; 40-94 PLSQL0204")]
    [Arguments("DELETE FROM customers WHERE (code, nick) IN (SELECT 1, 2 FROM dual GROUP BY ROLLUP(1)) AND code = 1;", "92-96 VARCHAR2(10) -> NUMBER sql-predicate-column; 45-87 PLSQL0204")]
    [Arguments("UPDATE customers SET (code, nick) = (SELECT 1, 2 FROM customers MODEL DIMENSION BY (code) MEASURES (nick) RULES (nick[1] = 1)), balance = '1';", "139-142 CHAR(1) -> NUMBER(10,2) sql-set; 37-127 PLSQL0204")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM tags WHERE code = 1 AND code = (SELECT 1 FROM dual MINUS SELECT 1 FROM dual));", "62-66 VARCHAR2(10) -> NUMBER sql-predicate-column; 82-127 PLSQL0204")]
    [Arguments("DELETE FROM customers WHERE cust_id = (SELECT ROW_NUMBER() OVER (ORDER BY 1) + code FROM customers WHERE code = 1);", "106-110 VARCHAR2(10) -> NUMBER sql-predicate-column; 47-77 PLSQL0203")]
    [Arguments("DELETE FROM customers WHERE cust_id = (SELECT cust_id FROM customers@far WHERE order_id = 1);", "47-54 PLSQL0303; 60-73 PLSQL0204")]
    [Arguments("SELECT CURSOR(SELECT 1 FROM dual), code INTO n, n FROM customers;", "36-40 VARCHAR2(10) -> NUMBER sql-into; 8-34 PLSQL0204")]
    [Arguments("SELECT CAST(MULTISET(SELECT 1 FROM dual) AS lst) INTO l FROM dual;", "1-67 PLSQL0204")]
    [Arguments("DELETE FROM customers WHERE code = (SELECT 1 INTO n FROM dual) AND code = 1;", "68-72 VARCHAR2(10) -> NUMBER sql-predicate-column; 36-63 PLSQL0204")]
    public async Task Ingest_SubqueryThatIsNotRead_IsOneEntryAndTheRestIsAnalysed(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("x := (SELECT 1 FROM dual);")]
    [Arguments("IF EXISTS (SELECT 1 FROM dual) THEN NULL; END IF;")]
    [Arguments("b := n IN (SELECT 1 FROM dual);")]
    public async Task Ingest_SubqueryOutsideSql_IsOneEntry(string statement) =>
        await Assert.That(Show(statement)).EndsWith(" PLSQL0101");
}
