using Poly.Extensions.Ingestion;

namespace Poly.Tests.PlSql;

/// <summary>The ledger PL/SQL reports from the shared tree and the lowered deferred reports.</summary>
public class PlSqlConversionLedgerTests {
    [Test]
    [Arguments("CREATE PROCEDURE q(b IN OUT BOOLEAN) IS BEGIN NULL; END;\n/\nCREATE PROCEDURE p IS\nBEGIN\nq('x');\nEND;\n/\n")]
    [Arguments("CREATE PROCEDURE q(d IN OUT DATE) IS BEGIN NULL; END;\n/\nCREATE PROCEDURE p IS\nx NUMBER;\nBEGIN\nq(x + 1);\nEND;\n/\n")]
    public async Task OutArgument_NotAVariable_WithoutConversion_ReportsTheArgumentConstruct(string source) {
        var entries = PlSqlSourcePackage.Read(source).Coverage.Entries.Where(static entry => entry.Code == "PLSQL0304").ToList();
        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Construct).IsEqualTo("argument");
    }

    [Test]
    public async Task OutArgument_NotAVariable_WithAConversion_ReportsTheOutArgumentConstruct() {
        var result = PlSqlSourcePackage.Read(
            "CREATE PROCEDURE q(b IN OUT NUMBER) IS BEGIN NULL; END;\n/\nCREATE PROCEDURE p IS\nBEGIN\nq(1);\nEND;\n/\n");
        var entries = result.Coverage.Entries.Where(static entry => entry.Code == "PLSQL0304").ToList();
        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Construct).IsEqualTo("OUT argument that is not a variable");
    }
}
