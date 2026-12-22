using static Poly.Tests.PlSql.PlSqlStatementTests;

namespace Poly.Tests.PlSql;

/// <summary>Queries inside SQL statements: what their values convert to, and which query's table a name means.</summary>
public class PlSqlSubqueryTests {
    [Test]
    [Arguments("SELECT (SELECT code FROM tags) INTO vn FROM dual;", "?")]
    [Arguments("SELECT (SELECT 1 FROM dual), ((SELECT '1' FROM dual)) INTO i, n FROM dual;", "?")]
    [Arguments("INSERT INTO customers (cust_id, code) VALUES ((SELECT '7' FROM dual), (SELECT 7 FROM dual));", "?")]
    [Arguments("UPDATE customers SET balance = (SELECT 1 FROM dual), code = 'a' || (SELECT 2 FROM dual);", "?")]
    [Arguments("UPDATE customers SET (cust_id) = (SELECT code FROM tags);", "?")]
    [Arguments("UPDATE customers SET (cust_id, code) = (SELECT code, order_id FROM tags, orders WHERE amount = '1');", "?")]
    [Arguments("UPDATE customers SET (cust_id, code) = (SELECT 1 FROM dual);", "?")]
    [Arguments("UPDATE customers SET (code, nick) = (SELECT * FROM nowhere);", "?")]
    [Arguments("DELETE FROM customers WHERE code = (SELECT cust_id FROM orders) AND (SELECT order_id FROM orders) = code;", "?")]
    [Arguments("DELETE FROM customers WHERE created_on > (SELECT MAX(placed) FROM orders WHERE note = 1 GROUP BY note HAVING COUNT(*) > '1');", "?")]
    [Arguments("DELETE FROM customers WHERE cust_id = (SELECT 1, 2 FROM dual);", "?")]
    [Arguments("DELETE FROM customers WHERE cust_id = (SELECT * FROM nowhere);", "?")]
    [Arguments("DELETE FROM customers WHERE cust_id = (SELECT NULL FROM dual) OR cust_id = (SELECT CASE WHEN 1 = 1 THEN '1' END FROM dual);", "?")]
    [Arguments("DELETE FROM customers WHERE created_on = (SELECT cust_id FROM orders o WHERE order_id = '1');", "?")]
    [Arguments("SELECT code INTO s FROM customers ORDER BY (SELECT 1 + '1' FROM dual);", "?")]
    public async Task Ingest_ScalarSubquery_IsAValueOfItsItemsType(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("DELETE FROM customers WHERE code IN (SELECT order_id FROM orders);", "?")]
    [Arguments("DELETE FROM orders WHERE order_id NOT IN (SELECT code FROM tags);", "?")]
    [Arguments("DELETE FROM orders WHERE order_id IN ((SELECT code FROM tags));", "?")]
    [Arguments("DELETE FROM orders WHERE order_id IN ((SELECT code FROM tags), '2');", "?")]
    [Arguments("DELETE FROM customers WHERE (cust_id, code) IN (SELECT '1' || 'x', cust_id + 1 FROM orders);", "?")]
    [Arguments("DELETE FROM customers WHERE (cust_id, code) NOT IN (SELECT 1 FROM dual) AND code = 1;", "?")]
    [Arguments("DELETE FROM customers WHERE (created_on, b) = (SELECT 1, 1 FROM dual);", "?")]
    [Arguments("DELETE FROM customers WHERE code IN (SELECT 'a', 'b' FROM dual);", "?")]
    [Arguments("DELETE FROM orders WHERE order_id > ANY (SELECT code FROM tags) OR order_id <= SOME (SELECT code FROM tags) OR order_id <> ALL (SELECT code FROM tags);", "?")]
    [Arguments("DELETE FROM customers WHERE (cust_id, code) = ANY (SELECT order_id, order_id FROM orders);", "?")]
    [Arguments("DELETE FROM customers WHERE cust_id IN (SELECT nope FROM nowhere);", "?")]
    [Arguments("DELETE FROM customers WHERE (cust_id, code) IN (SELECT * FROM nowhere);", "?")]
    [Arguments("DELETE FROM customers WHERE code = i OR code IN (SELECT placed FROM orders) OR created_on IN (SELECT order_id FROM orders);", "?")]
    public async Task Ingest_ComparisonWithAQuery_ConvertsTheOperandAndTheItem(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("DELETE FROM customers c WHERE EXISTS (SELECT 1 FROM orders o WHERE o.cust_id = c.cust_id);", "?")]
    [Arguments("DELETE FROM customers c WHERE NOT EXISTS (SELECT * FROM orders WHERE order_id = '1');", "?")]
    [Arguments("DELETE FROM customers c WHERE EXISTS (SELECT NULL FROM orders WHERE code = 1);", "?")]
    [Arguments("DELETE FROM customers c WHERE EXISTS (SELECT 1 + '1' FROM nowhere) AND code = 1;", "?")]
    public async Task Ingest_Exists_ReadsItsQueryAndConvertsNothing(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    // Every query here sees another meaning: customers.code is a VARCHAR2(10), orders.amount a NUMBER(10,2), and the block's code a NUMBER.
    [Test]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM tags WHERE code = 1);", "?")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM orders WHERE code = 1);", "?")]
    [Arguments("DELETE FROM orders WHERE EXISTS (SELECT 1 FROM dual WHERE code = '1');", "?")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM orders WHERE EXISTS (SELECT 1 FROM dual WHERE code = 1 AND amount = '1' AND n = '1'));", "?")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM nowhere WHERE nick = 1 AND n = 1 AND other = 1) AND nick = 1;", "?")]
    [Arguments("DELETE FROM nowhere WHERE EXISTS (SELECT 1 FROM customers WHERE code = 1 AND n = '1' AND other = 1);", "?")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM orders, nowhere WHERE cust_id = 1 AND order_id = '1');", "?")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM nowhere WHERE EXISTS (SELECT 1 FROM orders WHERE code = 1 AND cust_id = 1));", "?")]
    [Arguments("DELETE FROM customers c WHERE EXISTS (SELECT 1 FROM tags c WHERE c.code = 1 AND c.nick = 1 AND customers.code = 1);", "?")]
    [Arguments("DELETE FROM customers c WHERE EXISTS (SELECT 1 FROM nowhere x WHERE c.code = 1 AND x.code = 1);", "?")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM tags WHERE customers.code = 1);", "?")]
    [Arguments("DELETE FROM nowhere WHERE EXISTS (SELECT 1 FROM nowhere WHERE EXISTS (SELECT 1 FROM nowhere));", "?")]
    [Arguments("INSERT INTO customers (code) VALUES ((SELECT s FROM tags WHERE code = 1));", "?")]
    [Arguments("INSERT INTO tags SELECT (SELECT c.cust_id FROM dual) FROM customers c;", "?")]
    [Arguments("UPDATE customers c SET code = (SELECT c.cust_id FROM dual WHERE nick = 1), balance = (SELECT order_id FROM orders o WHERE o.cust_id = c.cust_id);", "?")]
    [Arguments("SELECT code q INTO s FROM customers ORDER BY (SELECT q FROM dual);", "?")]
    [Arguments("SELECT c.cust_id INTO n FROM customers c JOIN orders o ON EXISTS (SELECT 1 FROM dual WHERE t.code = 1) JOIN tags t ON t.code = 1;", "?")]
    [Arguments("SELECT c.code INTO vn FROM customers c, orders o WHERE c.cust_id = (SELECT order_id FROM orders x WHERE x.order_id(+) = 1);", "?")]
    [Arguments("SELECT ROWNUM INTO s FROM customers WHERE EXISTS (SELECT 1 FROM tags WHERE ROWID = s AND ROWNUM < '2');", "?")]
    public async Task Ingest_NameInASubquery_MeansTheInnermostTableThatHasIt(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("DELETE FROM customers WHERE code IN (SELECT 1 FROM dual UNION SELECT 2 FROM dual) AND code = 1;", "?")]
    [Arguments("DELETE FROM customers WHERE code = (WITH q AS (SELECT 1 a FROM dual) SELECT a FROM q) AND code = 1;", "?")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM (SELECT 1 FROM dual)) AND code = 1;", "?")]
    [Arguments("DELETE FROM customers WHERE code > ANY (SELECT 1 FROM customers CONNECT BY PRIOR code = nick) AND code = 1;", "?")]
    [Arguments("DELETE FROM customers WHERE (code, nick) IN (SELECT 1, 2 FROM dual GROUP BY ROLLUP(1)) AND code = 1;", "?")]
    [Arguments("UPDATE customers SET (code, nick) = (SELECT 1, 2 FROM customers MODEL DIMENSION BY (code) MEASURES (nick) RULES (nick[1] = 1)), balance = '1';", "?")]
    [Arguments("DELETE FROM customers WHERE EXISTS (SELECT 1 FROM tags WHERE code = 1 AND code = (SELECT 1 FROM dual MINUS SELECT 1 FROM dual));", "?")]
    [Arguments("DELETE FROM customers WHERE cust_id = (SELECT ROW_NUMBER() OVER (ORDER BY 1) + code FROM customers WHERE code = 1);", "?")]
    [Arguments("DELETE FROM customers WHERE cust_id = (SELECT cust_id FROM customers@far WHERE order_id = 1);", "?")]
    [Arguments("SELECT CURSOR(SELECT 1 FROM dual), code INTO n, n FROM customers;", "?")]
    [Arguments("SELECT CAST(MULTISET(SELECT 1 FROM dual) AS lst) INTO l FROM dual;", "?")]
    [Arguments("DELETE FROM customers WHERE code = (SELECT 1 INTO n FROM dual) AND code = 1;", "?")]
    public async Task Ingest_SubqueryThatIsNotRead_IsOneEntryAndTheRestIsAnalysed(string statement, string expected) =>
        await Assert.That(Show(statement)).IsEqualTo(expected);

    [Test]
    [Arguments("x := (SELECT 1 FROM dual);")]
    [Arguments("IF EXISTS (SELECT 1 FROM dual) THEN NULL; END IF;")]
    [Arguments("b := n IN (SELECT 1 FROM dual);")]
    public async Task Ingest_SubqueryOutsideSql_IsOneEntry(string statement) =>
        await Assert.That(Show(statement)).EndsWith(" PLSQL0101");
}
