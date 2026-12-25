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

    [Test]
    public async Task Cast_WithNoConversion_ReportsTheCastConstruct() {
        var result = PlSqlSourcePackage.Read(
            "CREATE PROCEDURE p IS\nb BOOLEAN;\nn NUMBER;\nBEGIN\nn := CAST(b AS NUMBER);\nEND;\n/\n");
        var entries = result.Coverage.Entries.Where(static entry => entry.Code == "PLSQL0304").ToList();
        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Construct).IsEqualTo("CAST");
    }

    [Test]
    public async Task ParameterDefault_WithNoConversion_ReportsTheInitializerConstruct() {
        var result = PlSqlSourcePackage.Read(
            "CREATE PROCEDURE p(b BOOLEAN := 'x') IS BEGIN NULL; END;\n/\n");
        var entries = result.Coverage.Entries.Where(static entry => entry.Code == "PLSQL0304").ToList();
        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Construct).IsEqualTo("initializer");
    }

    [Test]
    public async Task PackageFieldInitializer_WithNoConversion_ReportsTheInitializerConstruct() {
        var result = PlSqlSourcePackage.Read(
            "CREATE PACKAGE p IS\nb BOOLEAN := 'x';\nEND;\n/\n");
        var entries = result.Coverage.Entries.Where(static entry => entry.Code == "PLSQL0304").ToList();
        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Construct).IsEqualTo("initializer");
    }

    [Test]
    public async Task CollectionIndex_WithNoConversion_ReportsTheArgumentConstruct() {
        var result = PlSqlSourcePackage.Read(
            "CREATE PROCEDURE p IS\nTYPE m IS TABLE OF NUMBER INDEX BY VARCHAR2(3);\nx m;\nb BOOLEAN;\nn NUMBER;\nBEGIN\nn := x(b);\nEND;\n/\n");
        var entries = result.Coverage.Entries.Where(static entry => entry.Code == "PLSQL0304").ToList();
        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Construct).IsEqualTo("argument");
    }

    [Test]
    public async Task ConstructorArgument_WithNoConversion_ReportsTheArgumentConstruct() {
        var result = PlSqlSourcePackage.Read(
            "CREATE PROCEDURE p IS\nTYPE lst IS TABLE OF NUMBER;\nx lst;\nb BOOLEAN;\nBEGIN\nx := lst(b);\nEND;\n/\n");
        var entries = result.Coverage.Entries.Where(static entry => entry.Code == "PLSQL0304").ToList();
        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Construct).IsEqualTo("argument");
    }

    [Test]
    public async Task CaseResult_WithNoConversion_ReportsTheCaseResultsConstruct() {
        var result = PlSqlSourcePackage.Read(
            "CREATE PROCEDURE p IS\nn NUMBER;\nb BOOLEAN;\nBEGIN\nn := CASE WHEN b THEN 1 ELSE 'x' END;\nEND;\n/\n");
        var entries = result.Coverage.Entries.Where(static entry => entry.Code == "PLSQL0304").ToList();
        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Construct).IsEqualTo("CASE results");
    }

    [Test]
    public async Task ForBounds_WithNoConversion_ReportsTheOperandConstruct() {
        var result = PlSqlSourcePackage.Read(
            "CREATE PROCEDURE p IS\nb BOOLEAN;\nBEGIN\nFOR k IN b..3 LOOP NULL; END LOOP;\nEND;\n/\n");
        var entries = result.Coverage.Entries.Where(static entry => entry.Code == "PLSQL0304").ToList();
        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Construct).IsEqualTo("operand");
    }
}
