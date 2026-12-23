namespace Poly.Tests.PlSql.Syntax;

internal static class PlSqlFixtures {
    /// <summary>The demonstration package: a body without its specification.</summary>
    public const string Demo = """
        CREATE OR REPLACE PACKAGE BODY demo_pkg IS
          PROCEDURE find_by_code(p_id OUT NUMBER) IS
          BEGIN
            SELECT cust_id INTO p_id FROM customers WHERE code = 42;
          END find_by_code;

          PROCEDURE since(p_day VARCHAR2, p_n OUT PLS_INTEGER) IS
            v_text VARCHAR2(40);
          BEGIN
            SELECT COUNT(*) INTO p_n FROM customers WHERE created_on >= p_day;
            v_text := SYSDATE;
            v_text := 'n=' || p_n;
          END since;

          PROCEDURE narrow IS
            v_wide  customers.balance%TYPE;
            v_small NUMBER(5,0);
            v_pos   POSITIVE;
            v_num   NUMBER := '42';
            v_tag   VARCHAR2(5);
            v_code  customers.code%TYPE;
          BEGIN
            v_small := v_wide;
            v_pos := v_num;
            v_tag := v_code;
          END narrow;

          PROCEDURE dyn(p_tab VARCHAR2) IS
          BEGIN
            EXECUTE IMMEDIATE 'DELETE FROM ' || p_tab;
            UPDATE customers SET code = 7 WHERE cust_id = '100';
          END dyn;
        END demo_pkg;
        /
        """;

    /// <summary>Every accepted form outside SQL. It has no ledger entry.</summary>
    public const string Everything = """
        CREATE OR REPLACE NONEDITIONABLE PACKAGE hr.everything AUTHID CURRENT_USER ACCESSIBLE BY (PACKAGE hr.other) AS
          c_limit CONSTANT PLS_INTEGER NOT NULL := 10;
          SUBTYPE t_small IS PLS_INTEGER RANGE -5..5 NOT NULL;
          TYPE t_rec IS RECORD (id NUMBER(10) NOT NULL := 1, code VARCHAR2(10 CHAR) DEFAULT 'x');
          TYPE t_map IS TABLE OF t_rec NOT NULL INDEX BY VARCHAR2(30 BYTE);
          TYPE t_list IS TABLE OF customers%ROWTYPE;
          TYPE t_array IS VARRAY(10) OF NUMBER(*, 2);
          TYPE t_varying IS VARYING ARRAY (5) OF DATE;
          TYPE t_ref IS REF CURSOR RETURN customers%ROWTYPE;
          TYPE t_weak IS REF CURSOR;
          CURSOR c_declared(p NUMBER := 1) RETURN t_rec;
          e_bad EXCEPTION;
          PRAGMA EXCEPTION_INIT(e_bad, -20001);
          FUNCTION f(a NUMBER, b IN OUT NOCOPY t_rec, c OUT VARCHAR2, d IN DATE DEFAULT SYSDATE) RETURN hr.other.t_x%TYPE
            DETERMINISTIC PARALLEL_ENABLE RESULT_CACHE RELIES_ON (customers);
          PROCEDURE p;
        END everything;
        /
        CREATE PACKAGE BODY hr.everything AS
          v_double DOUBLE PRECISION;
          v_raw LONG RAW;
          v_ts TIMESTAMP(6);
          v_tz TIMESTAMP(3) WITH TIME ZONE;
          v_ltz TIMESTAMP WITH LOCAL TIME ZONE;
          v_ym INTERVAL YEAR(4) TO MONTH;
          v_ds INTERVAL DAY(2) TO SECOND(6);
          "Mixed Case" NUMBER := .5;

          FUNCTION f(a NUMBER, b IN OUT NOCOPY t_rec, c OUT VARCHAR2, d IN DATE DEFAULT SYSDATE) RETURN hr.other.t_x%TYPE
            DETERMINISTIC PARALLEL_ENABLE RESULT_CACHE RELIES_ON (customers) IS
            FUNCTION inner_f(x NUMBER) RETURN NUMBER;
            FUNCTION inner_f(x NUMBER) RETURN NUMBER IS
            BEGIN
              RETURN (x);
            END inner_f;
          BEGIN
            IF a > 1 AND NOT b.id IS NULL OR c IS NOT NULL THEN
              c := q'[it's]' || N'x' || 'it''s';
            ELSIF a BETWEEN 1 AND 2 AND a NOT BETWEEN 3 AND 4 THEN
              b.code := CASE a WHEN 1 THEN 'one' WHEN 2 THEN 'two' ELSE NULL END;
            ELSE
              c := CASE WHEN c LIKE 'a%' ESCAPE '\' THEN 'y' WHEN c NOT LIKE 'b%' THEN 'n' END;
            END IF;
            CASE a
              WHEN 1 THEN NULL;
              WHEN 2 THEN p;
              ELSE RAISE e_bad;
            END CASE;
            CASE WHEN a IN (1, 2, 3) THEN p(); WHEN a NOT IN (4) THEN p; END CASE;
            <<outer_loop>>
            LOOP
              EXIT outer_loop WHEN a = 1;
              CONTINUE WHEN a <> 2;
              EXIT;
            END LOOP outer_loop;
            WHILE a != 5 LOOP
              CONTINUE outer_loop;
            END LOOP;
            FOR i IN REVERSE 1..10 LOOP
              v_double := -i ** -2 * (a + 1.5e-3) / 10f - +10d;
            END LOOP;
            <<named>>
            DECLARE
              v_local t_map;
              PRAGMA AUTONOMOUS_TRANSACTION;
            BEGIN
              v_local('k').id := f(a, c => c, b => b)(1).x;
              v_local.DELETE;
              v_local.DELETE('k');
              GOTO named;
            EXCEPTION
              WHEN NO_DATA_FOUND OR hr.other.e_x THEN
                RAISE;
              WHEN OTHERS THEN
                RAISE_APPLICATION_ERROR(-20001, SQLERRM);
            END named;
            v_tz := CAST(d AS TIMESTAMP WITH TIME ZONE);
            v_ts := DATE '2020-01-01' + INTERVAL '1' DAY + INTERVAL '1-2' YEAR(4) TO MONTH - TIMESTAMP '2020-01-01 00:00:00';
            IF cur%FOUND AND SQL%ROWCOUNT > 0 AND TRUE AND a ^= 1 AND a ~= 2 AND a >= 1 AND a <= 9 AND a < 8 THEN
              :new.id := :b1;
            END IF;
            PRAGMA INLINE(p, 'YES');
            COMMIT;
            COMMIT WORK;
            SAVEPOINT sp;
            ROLLBACK TO SAVEPOINT sp;
            ROLLBACK TO sp;
            ROLLBACK;
            RETURN NULL;
          END f;

          PROCEDURE p IS
          BEGIN
            RETURN;
          END;
        BEGIN
          v_double := 1;
        EXCEPTION
          WHEN OTHERS THEN NULL;
        END everything;
        /
        CREATE PROCEDURE standalone(p NUMBER) AUTHID DEFINER AS
        BEGIN
          NULL;
        END;
        /
        DECLARE
          x NUMBER;
        BEGIN
          x := 1;
        END;
        /
        """;

    /// <summary>Words that only their context makes keywords, and subprograms local to a block. It has no ledger entry.</summary>
    public const string Context = """
        CREATE PACKAGE BODY k IS
          x loop := 1;
          PROCEDURE first_one IS BEGIN x := 1; END first_one;
          PROCEDURE loop(elsif NUMBER, reverse NUMBER) IS
            PROCEDURE hidden IS BEGIN NULL; END hidden;
          BEGIN
            FOR i IN 1..loop LOOP
              WHILE loop > elsif LOOP
                x := loop + 1;
              END LOOP;
            END LOOP;
            FOR i IN REVERSE reverse..10 LOOP NULL; END LOOP;
            FOR i IN reverse + 1..10 LOOP NULL; END LOOP;
            IF elsif > 1 THEN x := elsif; ELSIF loop = 1 THEN LOOP EXIT; END LOOP; END IF;
            DECLARE
              PROCEDURE hidden IS BEGIN NULL; END;
            BEGIN
              hidden;
            END;
          END loop;
          PROCEDURE last_one IS BEGIN x := 1; END last_one;
        END k;
        /
        <<one>> <<two>>
        DECLARE
          PROCEDURE hidden IS BEGIN NULL; END;
        BEGIN
          hidden;
        END two;
        /
        """;

    /// <summary>Every SQL and dynamic SQL form.</summary>
    public const string Sql = """
        CREATE PACKAGE BODY sql_forms IS
          CURSOR c_one(p NUMBER) IS SELECT id, CASE WHEN a = 1 THEN 2 END FROM t WHERE id = p FOR UPDATE;
          CURSOR c_two RETURN t%ROWTYPE IS WITH q AS (SELECT 1 FROM dual) SELECT * FROM q;
          PROCEDURE p IS
          BEGIN
            SELECT a BULK COLLECT INTO l FROM t@remote;
            INSERT INTO t (a) VALUES (1) RETURNING a INTO v;
            DELETE FROM t WHERE a = 1;
            DELETE t;
            WITH q AS (SELECT 1 a FROM dual) SELECT a INTO v FROM q;
            MERGE INTO t USING s ON (t.a = s.a) WHEN MATCHED THEN UPDATE SET t.b = s.b;
            OPEN c_one(1);
            OPEN rc FOR SELECT a FROM t;
            OPEN rc FOR (SELECT a FROM t);
            FETCH c_one INTO v;
            CLOSE c_one;
            FORALL i IN 1..l.COUNT INSERT INTO t VALUES l(i);
            FOR r IN (SELECT a FROM t) LOOP
              v := r.a;
            END LOOP;
            FOR r IN c_one(1) LOOP
              v := r.b;
            END LOOP;
            OPEN rc FOR v_sql USING a, IN b;
            OPEN rc FOR 'select ' || x;
            EXECUTE IMMEDIATE 'x' BULK COLLECT INTO l, m USING a, OUT b, IN OUT c RETURNING INTO d;
            FORALL i IN INDICES OF l SAVE EXCEPTIONS EXECUTE IMMEDIATE v_sql USING l(i);
            v := 1;
          END p;
        END sql_forms;
        /
        """;

    /// <summary>Every form of SELECT INTO, INSERT, UPDATE and DELETE, over the tables of the schema fixture and one that none has.</summary>
    public const string Statements = """
        CREATE PACKAGE BODY statements IS
          n NUMBER; s VARCHAR2(10); d DATE; code NUMBER; r customers%ROWTYPE; TYPE lst IS TABLE OF NUMBER; l lst;
          PROCEDURE reads IS
          BEGIN
            SELECT DISTINCT c.cust_id AS id, code nm, 'x' INTO s, n, s FROM hr.customers c WHERE c.code = 1 AND created_on < s
              GROUP BY c.cust_id, code HAVING COUNT(*) > '1' AND COUNT(DISTINCT nick) = 2 ORDER BY id DESC NULLS LAST, nm + 1;
            SELECT * INTO r FROM customers FOR UPDATE OF customers.code, nick WAIT 5;
            SELECT c.*, ROWNUM INTO n, n, s, s, s, l(1) FROM customers c, dual WHERE c.code(+) = dummy FOR UPDATE SKIP LOCKED;
            SELECT a.code INTO n FROM customers a INNER JOIN customers b ON a.code = b.cust_id LEFT OUTER JOIN customers USING (code, nick) CROSS JOIN dual;
            SELECT a.x INTO n FROM nowhere PARTITION (p1) SAMPLE BLOCK (10) a FULL JOIN elsewhere@far b ON a.x = b.y RIGHT JOIN dual ON code = '1';
            SELECT code BULK COLLECT INTO l FROM customers WHERE code IN (SELECT 1 FROM dual) AND (code, nick) = (SELECT 1, 2 FROM dual);
            SELECT SUM(code) OVER (ORDER BY code), EXTRACT(YEAR FROM created_on), sq.NEXTVAL, f@far(code + 1) INTO n, n, s, s FROM customers;
          END reads;
          PROCEDURE writes IS
          BEGIN
            INSERT INTO customers (cust_id, code) VALUES ('7', DEFAULT) RETURNING code INTO n;
            INSERT INTO customers VALUES r;
            INSERT INTO customers (code) SELECT cust_id FROM customers WHERE NOT EXISTS (SELECT 1 FROM dual);
            UPDATE customers SET code = 7, (balance, nick) = (SELECT 1, 2 FROM dual), created_on = s WHERE cust_id = '100';
            UPDATE customers c SET ROW = r WHERE CURRENT OF cur;
            DELETE FROM customers WHERE code LIKE 1 OR code NOT BETWEEN 1 AND n;
            DELETE nowhere WHERE code = 1;
            s := d;
          END writes;
        END statements;
        /
        """;

    /// <summary>Every form of cursor, FORALL, BULK COLLECT, RETURNING and subquery, all of them read.</summary>
    public const string Queries = """
        CREATE PACKAGE BODY queries IS
          TYPE rec IS RECORD (id NUMBER, nm VARCHAR2(9)); TYPE recs IS TABLE OF rec; TYPE nums IS TABLE OF NUMBER; TYPE cur IS REF CURSOR RETURN rec;
          n NUMBER; s VARCHAR2(10); r rec; rs recs; ns nums; rc SYS_REFCURSOR; sc cur;
          CURSOR c_all RETURN rec;
          CURSOR c_par(p NUMBER, q VARCHAR2 := 'x') IS SELECT cust_id AS id, code nm, 1 + 1 FROM customers WHERE code = p AND nick = q FOR UPDATE OF code;
          CURSOR c_all RETURN rec IS (SELECT cust_id, code FROM customers ORDER BY 1);
          PROCEDURE cursors IS
          BEGIN
            OPEN c_all;
            OPEN queries.c_par(q => 'y', p => '1');
            LOOP
              FETCH c_all INTO r;
              EXIT WHEN c_all%NOTFOUND;
            END LOOP;
            FETCH c_par BULK COLLECT INTO ns, rs(1).nm, ns LIMIT n + 1;
            UPDATE customers SET code = 'a' WHERE CURRENT OF c_par;
            CLOSE c_all;
            OPEN sc FOR SELECT cust_id, code FROM customers;
            OPEN rc FOR (SELECT 1 FROM dual);
            FETCH sc INTO n, s;
            FOR x IN c_all LOOP n := x.id; END LOOP;
            FOR x IN c_par(1, 'y') LOOP s := x.nm; END LOOP;
            FOR x IN (SELECT code FROM customers WHERE cust_id = (SELECT MAX(cust_id) FROM customers)) LOOP n := x.code; END LOOP;
          END cursors;
          PROCEDURE bulk IS
          BEGIN
            SELECT cust_id, code BULK COLLECT INTO rs FROM customers;
            FORALL i IN 1..ns.COUNT INSERT INTO customers (code) VALUES (ns(i)) RETURNING cust_id INTO n;
            FORALL i IN INDICES OF ns BETWEEN 1 AND n SAVE EXCEPTIONS UPDATE customers SET code = ns(i) RETURN cust_id, code BULK COLLECT INTO rs;
            FORALL i IN VALUES OF ns DELETE FROM customers WHERE cust_id = ns(i) RETURNING code BULK COLLECT INTO ns;
          END bulk;
          PROCEDURE subqueries IS
          BEGIN
            SELECT (SELECT COUNT(*) FROM customers i WHERE i.code = o.code AND EXISTS (SELECT * FROM dual WHERE o.nick = dummy)) INTO n FROM customers o;
            DELETE FROM customers WHERE code IN (SELECT dummy FROM dual) AND cust_id NOT IN (SELECT 1 FROM dual) AND (cust_id, code) IN (SELECT 1, 'a' FROM dual)
              AND (cust_id, code) = (SELECT 1, 2 FROM dual) AND NOT EXISTS (SELECT 1 FROM dual);
            DELETE FROM customers WHERE cust_id > ANY (SELECT 1 FROM dual) OR cust_id <= SOME (SELECT 2 FROM dual) OR code <> ALL (SELECT 'a' FROM dual);
            UPDATE customers SET code = (SELECT dummy FROM dual), (balance, nick) = (SELECT 1, 'a' FROM dual) WHERE cust_id = 1;
            INSERT INTO customers (code) (SELECT dummy FROM dual WHERE dummy = (SELECT 'x' FROM dual));
          END subqueries;
        END queries;
        /
        """;

    /// <summary>Conditional compilation around and inside declarations, fields named by a reserved word, MOD and privileges to create.</summary>
    public const string RealCode = """
        grant create view, create procedure to u;
        CREATE PACKAGE BODY real_code IS
          $IF $$a $THEN SUBTYPE s IS VARCHAR2(9); $ELSIF $$b $THEN FUNCTION f(x NUMBER) RETURN NUMBER; $ELSE $ERROR 'no' $END $END
          $IF $$a $THEN g $ELSE h $END NUMBER;
          SUBTYPE t IS $IF $$a $THEN NUMBER; $ELSE DATE; $END i NUMBER;
          TYPE r IS RECORD (type VARCHAR2(5), subtype NUMBER); v r;
          PROCEDURE p(type NUMBER, y $IF $$a $THEN NUMBER $ELSE DATE $END) IS BEGIN i := UPPER(v.type); END;
          PROCEDURE q(type NUMBER) IS
          BEGIN
            IF ((i MOD 64) <> '3') THEN v.type := type; END IF;
            q(type => '1');
            UPDATE nowhere SET type = 1 WHERE ((type) = 2);
          END q;
        END real_code;
        /
        """;
}
