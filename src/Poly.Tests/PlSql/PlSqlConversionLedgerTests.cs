using Poly.Extensions.Ingestion;

namespace Poly.Tests.PlSql;

/// <summary>The ledger PL/SQL reports from the shared tree and the lowered deferred reports.</summary>
public class PlSqlConversionLedgerTests {
    [Test]
    [Arguments("CREATE PROCEDURE q(b IN OUT BOOLEAN) IS BEGIN NULL; END;\n/\nCREATE PROCEDURE p IS\nBEGIN\nq('x');\nEND;\n/\n", "argument")]
    [Arguments("CREATE PROCEDURE q(d IN OUT DATE) IS BEGIN NULL; END;\n/\nCREATE PROCEDURE p IS\nx NUMBER;\nBEGIN\nq(x + 1);\nEND;\n/\n", "argument")]
    [Arguments("CREATE PROCEDURE q(b IN OUT NUMBER) IS BEGIN NULL; END;\n/\nCREATE PROCEDURE p IS\nBEGIN\nq(1);\nEND;\n/\n", "OUT argument that is not a variable")]
    [Arguments("CREATE PROCEDURE p IS\nb BOOLEAN;\nn NUMBER;\nBEGIN\nn := CAST(b AS NUMBER);\nEND;\n/\n", "CAST")]
    [Arguments("CREATE PROCEDURE p(b BOOLEAN := 'x') IS BEGIN NULL; END;\n/\n", "initializer")]
    [Arguments("CREATE PACKAGE p IS\nb BOOLEAN := 'x';\nEND;\n/\n", "initializer")]
    [Arguments("CREATE PROCEDURE p IS\nTYPE m IS TABLE OF NUMBER INDEX BY VARCHAR2(3);\nx m;\nb BOOLEAN;\nn NUMBER;\nBEGIN\nn := x(b);\nEND;\n/\n", "argument")]
    [Arguments("CREATE PROCEDURE p IS\nTYPE lst IS TABLE OF NUMBER;\nx lst;\nb BOOLEAN;\nBEGIN\nx := lst(b);\nEND;\n/\n", "argument")]
    [Arguments("CREATE PROCEDURE p IS\nn NUMBER;\nb BOOLEAN;\nBEGIN\nn := CASE WHEN b THEN 1 ELSE 'x' END;\nEND;\n/\n", "CASE results")]
    [Arguments("CREATE PROCEDURE p IS\nb BOOLEAN;\nBEGIN\nFOR k IN b..3 LOOP NULL; END LOOP;\nEND;\n/\n", "operand")]
    public async Task NoConversion_ReportsOnePlSql0304EntryWithTheSiteConstruct(string source, string construct) {
        var entries = PlSqlSourcePackage.Read(source).Coverage.Entries.Where(static entry => entry.Code == "PLSQL0304").ToList();
        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Construct).IsEqualTo(construct);
    }
}
