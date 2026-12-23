using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.TestHelpers;

/// <summary>The PL/SQL acceptance package on disk: a package body, and the table its SQL and anchors name.</summary>
internal static class DemoPackage {
    private const string Schema = """
        CREATE TABLE customers (
          cust_id    NUMBER(10)     NOT NULL,
          code       VARCHAR2(10)   NOT NULL,
          nick       NVARCHAR2(20),
          balance    NUMBER(10,2),
          created_on DATE
        );
        """;

    private const string Body = """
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

    /// <summary><c>line:column-line:column source -> target site</c>, one a line.</summary>
    public static readonly string Conversions = """
        4:51-4:55 VARCHAR2(10) -> NUMBER sql-predicate-column
        10:12-10:20 NUMBER -> PLS_INTEGER sql-into
        10:65-10:70 VARCHAR2 -> DATE sql-predicate-value
        11:15-11:22 DATE -> VARCHAR2(40) assignment
        12:23-12:26 PLS_INTEGER -> VARCHAR2 operand
        19:23-19:27 CHAR(2) -> NUMBER initializer
        23:16-23:22 NUMBER(10,2) -> NUMBER(5) assignment
        24:14-24:19 NUMBER -> POSITIVE assignment
        25:14-25:20 VARCHAR2(10) -> VARCHAR2(5) assignment
        31:33-31:34 NUMBER -> VARCHAR2(10) sql-set
        31:51-31:56 CHAR(3) -> NUMBER sql-predicate-value
        """.ReplaceLineEndings("\n");

    /// <summary>Writes <c>demo/demo_pkg.pkb</c> and <c>demo/schema.sql</c> under a new directory and returns <c>demo</c>, so that two copies differ in
    /// nothing but where they are.</summary>
    public static string Write(bool dynamicSql = true) {
        var directory = Path.Combine(HostingTestSupport.TempDir(), "demo");
        Directory.CreateDirectory(directory);
        var body = Body.ReplaceLineEndings("\n");
        var start = body.IndexOf("  PROCEDURE dyn", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(directory, "demo_pkg.pkb"),
            dynamicSql ? body : body.Remove(start, body.IndexOf("END demo_pkg", StringComparison.Ordinal) - start));
        File.WriteAllText(Path.Combine(directory, "schema.sql"), Schema);
        return directory;
    }
}
