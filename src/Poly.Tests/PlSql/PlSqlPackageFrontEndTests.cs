using System.Security.Cryptography;
using System.Text;

using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Introspection;
using Poly.Tests.PlSql.Syntax;

using static Poly.Tests.PlSql.PlSqlSourcePackage;

namespace Poly.Tests.PlSql;

/// <summary>Documents, options and totals of the PL/SQL front end, and what it says of whole packages.</summary>
public class PlSqlPackageFrontEndTests {
    [Test]
    public async Task Ingest_DemoPackageWithoutItsSchema_StatesTheConversionsThatNeedNone() {
        var result = Read(PlSqlFixtures.Demo);
        await Assert.That(Describe(result)).IsEqualTo("""
            10:12-10:20 NUMBER -> PLS_INTEGER sql-into plsql.numeric.lossy Lossy, MayFail DEMO_PKG.SINCE
            11:15-11:22 DATE -> VARCHAR2(40) assignment plsql.date-to-char Lossy, MayFail, EnvironmentDependent DEMO_PKG.SINCE
            12:23-12:26 PLS_INTEGER -> VARCHAR2 operand plsql.number-to-char None DEMO_PKG.SINCE
            19:23-19:27 CHAR(2) -> NUMBER initializer plsql.char-to-number MayFail, EnvironmentDependent DEMO_PKG.NARROW
            24:14-24:19 NUMBER -> POSITIVE assignment plsql.numeric.lossy Lossy, MayFail DEMO_PKG.NARROW
            4:35-4:44 PLSQL0301 DEMO_PKG.FIND_BY_CODE
            10:35-10:44 PLSQL0301 DEMO_PKG.SINCE
            10:65-10:70 PLSQL0303 DEMO_PKG.SINCE
            16:13-16:35 PLSQL0301 DEMO_PKG.NARROW
            21:13-21:32 PLSQL0301 DEMO_PKG.NARROW
            30:5-30:47 PLSQL0201 DEMO_PKG.DYN
            31:12-31:21 PLSQL0301 DEMO_PKG.DYN
            """.ReplaceLineEndings("\n"));
        await Assert.That(result.Conversions.All(static fact => fact is { IsImplicit: true, Language: "plsql" })).IsTrue();
        await Assert.That((result.Totals.Members, result.Totals.MembersCovered)).IsEqualTo((4, 0));
    }

    // The rows whose types are table anchors, with the types the table gives them.
    [Test]
    public async Task Ingest_DemoPackageWithLiteralTypes_StatesTheAnchoredRows() {
        var facts = Read(PlSqlFixtures.Demo
            .Replace("customers.balance%TYPE", "NUMBER(10,2)", StringComparison.Ordinal)
            .Replace("customers.code%TYPE", "VARCHAR2(10)", StringComparison.Ordinal)).Conversions.Select(Line).ToList();
        await Assert.That(facts).Contains("23:16-23:22 NUMBER(10,2) -> NUMBER(5) assignment plsql.numeric.lossy Lossy, MayFail DEMO_PKG.NARROW");
        await Assert.That(facts).Contains("25:14-25:20 VARCHAR2(10) -> VARCHAR2(5) assignment plsql.char.narrowing MayFail DEMO_PKG.NARROW");
    }

    [Test]
    public async Task Ingest_Documents_AreHashedAndTheProducerNamed() {
        using var package = new PlSqlSourcePackage(("a.pks", "BEGIN NULL; END;\n/\n"), ("sub/b.pkb", "BEGIN NULL; END;\n/\n"));
        var result = package.Ingest();
        await Assert.That(result.Package.Language).IsEqualTo("plsql");
        await Assert.That(result.Package.Documents.Select(static document => document.Path)).IsEquivalentTo(["a.pks", "sub/b.pkb"]);
        await Assert.That(result.Package.Documents[0].Sha256).IsEqualTo(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("BEGIN NULL; END;\n/\n"))));
        await Assert.That(result.Producer).StartsWith("plsql-poly@");
        await Assert.That(result.Producer).DoesNotContain("+");
        await Assert.That(result.Coverage.IsComplete).IsTrue();
    }

    [Test]
    public async Task Ingest_ByteOrderMark_MovesNoColumn() {
        using var package = new PlSqlSourcePackage();
        await File.WriteAllBytesAsync(Path.Combine(package.Root, "a.sql"), [0xEF, 0xBB, 0xBF, .. "DECLARE x NUMBER := '1'; BEGIN NULL; END;"u8]);
        await Assert.That(Describe(package.Ingest(["a.sql"])))
            .IsEqualTo("1:21-1:24 CHAR(1) -> NUMBER initializer plsql.char-to-number MayFail, EnvironmentDependent ");
    }

    [Test]
    public async Task Ingest_DocumentThatCannotBeRead_IsAnEntryAndTheOthersAreRead() {
        using var package = new PlSqlSourcePackage(("good.sql", "DECLARE x NUMBER := '1'; BEGIN NULL; END;"));
        await File.WriteAllBytesAsync(Path.Combine(package.Root, "latin1.sql"), [.. "BEGIN NULL; END; -- "u8, 0xE9]);
        var result = package.Ingest(["good.sql", "latin1.sql", "missing.sql"]);
        await Assert.That(result.Conversions.Count).IsEqualTo(1);
        await Assert.That(result.Package.Documents.Select(static document => document.Path)).IsEquivalentTo(["good.sql"]);
        await Assert.That(result.Coverage.Entries.Select(static entry => (entry.Kind, entry.Code, entry.Document!))).IsEquivalentTo([
            (CoverageEntryKind.DocumentNotRead, "PLSQL0104", "latin1.sql"), (CoverageEntryKind.DocumentNotRead, "not-found", "missing.sql"),
        ]);
    }

    [Test]
    public async Task Ingest_ReferenceThatIsNotThere_IsRefused() {
        using var package = new PlSqlSourcePackage(("a.sql", "BEGIN NULL; END;"));
        await Assert.That(() => package.Ingest(references: ["schema.sql"])).Throws<ArgumentException>().WithParameterName("request");
    }

    [Test]
    [Arguments("NLS_LENGTH_SEMANTICS", "WORD")]
    [Arguments("IncludeExplicit", "sometimes")]
    [Arguments("NLS_DATE_FORMAT", "DD-MON-RR")]
    public async Task Ingest_OptionItDoesNotHave_IsRefused(string name, string value) {
        using var package = new PlSqlSourcePackage(("a.sql", "BEGIN NULL; END;"));
        await Assert.That(() => package.Ingest(options: (name, value))).Throws<ArgumentException>().WithParameterName("request");
    }

    [Test]
    public async Task Ingest_Cancelled_Stops() {
        using var package = new PlSqlSourcePackage(("a.sql", "BEGIN NULL; END;"));
        await Assert.That(() => new PlSqlPackageFrontEnd().Ingest(
            new SourcePackageRequest("Demo", package.Root, package.Documents), new CancellationToken(canceled: true))).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task Ingest_LengthInTheSessionsUnit_IsTheTypeWithoutAUnit() {
        const string Declarations = "a VARCHAR2(4); b VARCHAR2(4 BYTE); c VARCHAR2(4 CHAR);";
        const string Statements = "a := b;\nb := a;\na := c;\nc := a;";
        await Assert.That(Block(Declarations, Statements).Conversions.Select(Brief)).IsEquivalentTo(["VARCHAR2(4 CHAR) -> VARCHAR2(4) assignment"]);
        await Assert.That(Block(Declarations, Statements, (PlSqlPackageFrontEnd.LengthSemanticsOption, "char")).Conversions.Select(Brief))
            .IsEquivalentTo(["VARCHAR2(4) -> VARCHAR2(4 BYTE) assignment"]);
    }

    [Test]
    public async Task Ingest_Cast_IsAFactOnlyWhenAskedFor() {
        const string Declarations = "x NUMBER; s VARCHAR2(9);";
        const string Statements = "x := CAST(s AS NUMBER);";
        await Assert.That(Describe(Block(Declarations, Statements))).IsEmpty();
        var fact = Block(Declarations, Statements, (PlSqlPackageFrontEnd.IncludeExplicitOption, "true")).Conversions.Single();
        await Assert.That(Line(fact)).IsEqualTo("4:11-4:12 VARCHAR2(9) -> NUMBER cast plsql.char-to-number MayFail, EnvironmentDependent P");
        await Assert.That(fact.IsImplicit).IsFalse();
    }

    [Test]
    public async Task Ingest_SourceInAnyCase_GivesTheSameTypesAndSpans() {
        static string Shape(string source) => string.Join("\n", Read(source).Conversions.Select(Line));
        foreach (var fixture in new[] { PlSqlFixtures.Demo, PlSqlFixtures.Everything }) {
            var written = Shape(fixture);
            await Assert.That(written).IsNotEmpty();
            await Assert.That(Shape(fixture.ToUpperInvariant())).IsEqualTo(written);
            await Assert.That(Shape(fixture.ToLowerInvariant())).IsEqualTo(written);
            await Assert.That(Shape(string.Concat(fixture.Select(static (c, i) => i % 2 == 0 ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c))))).IsEqualTo(written);
        }
    }

    [Test]
    public async Task Ingest_SpecificationAndBody_AreOnePackageInAnyOrder() {
        (string Path, string Text) specification = ("k.pks", """
            CREATE PACKAGE k IS
              g_limit NUMBER(3) := '1';
              PROCEDURE p(x NUMBER := '2');
              FUNCTION never RETURN NUMBER;
            END;
            /
            """);
        (string Path, string Text) body = ("k.pkb", """
            CREATE PACKAGE BODY k IS
              g_private VARCHAR2(10);
              PROCEDURE p(x NUMBER := '2') IS BEGIN g_limit := g_private; END;
            BEGIN
              g_limit := '5';
            END;
            /
            """);
        using var package = new PlSqlSourcePackage(specification, body);
        var forward = package.Ingest(["k.pks", "k.pkb"]);
        await Assert.That(Describe(package.Ingest(["k.pkb", "k.pks"]))).IsEqualTo(Describe(forward));
        // The default is stated in both, and is one conversion.
        await Assert.That(forward.Conversions.Select(static fact => $"{fact.Span.Document} {Line(fact)}")).IsEquivalentTo([
            "k.pks 2:24-2:27 CHAR(1) -> NUMBER(3) initializer plsql.char-to-number Lossy, MayFail, EnvironmentDependent K",
            "k.pks 3:27-3:30 CHAR(1) -> NUMBER initializer plsql.char-to-number MayFail, EnvironmentDependent K.P",
            "k.pkb 3:52-3:61 VARCHAR2(10) -> NUMBER(3) assignment plsql.char-to-number Lossy, MayFail, EnvironmentDependent K.P",
            "k.pkb 5:14-5:17 CHAR(1) -> NUMBER(3) assignment plsql.char-to-number Lossy, MayFail, EnvironmentDependent K",
        ]);
        // What the specification declares and no body defines is a member that is not covered.
        await Assert.That(forward.Coverage.Entries.Select(static entry => (entry.Code, entry.Member))).IsEquivalentTo([("PLSQL0110", (string?)"K.NEVER")]);
        await Assert.That((forward.Totals.Members, forward.Totals.MembersCovered)).IsEqualTo((2, 1));
        using var together = new PlSqlSourcePackage(("k.sql", body.Text + "\n" + specification.Text));
        await Assert.That(together.Ingest().Conversions.Select(Brief).Order()).IsEquivalentTo(forward.Conversions.Select(Brief).Order());
    }

    [Test]
    // Statements and units the reader does not accept, one entry each.
    [Arguments("", "EXECUTE IMMEDIATE 'x';", "PLSQL0201")]
    [Arguments("", "PIPE ROW (1);", "PLSQL0101")]
    [Arguments("", "$IF $$a $THEN v := 1; $END", "PLSQL0103")]
    [Arguments("", "v := a MULTISET UNION b;", "PLSQL0101")]
    [Arguments("", "v := TREAT(a AS b);", "PLSQL0101")]
    [Arguments("", "v := f@remote(1);", "PLSQL0101")]
    [Arguments("", "IF v MEMBER OF b THEN NULL; END IF;", "PLSQL0101")]
    [Arguments("CREATE TYPE t IS OBJECT (a NUMBER);\n/\n", "", "PLSQL0106")]
    [Arguments("CREATE TRIGGER t BEFORE INSERT ON x BEGIN NULL; END;\n/\n", "", "PLSQL0106")]
    [Arguments("CREATE PROCEDURE e IS LANGUAGE C NAME \"x\" LIBRARY l;\n/\n", "", "PLSQL0102")]
    public async Task Ingest_FormItDoesNotRead_IsOneEntryAndTheNextStatementIsAnalysed(string before, string statement, string code) {
        var result = Read($"{before}CREATE PROCEDURE p IS v NUMBER; BEGIN\n{statement}\nv := '1';\nEND;\n/\n");
        await Assert.That(result.Coverage.Entries.Select(static entry => entry.Code)).IsEquivalentTo([code]);
        await Assert.That(result.Conversions.Select(Brief)).IsEquivalentTo(["CHAR(1) -> NUMBER assignment"]);
    }

    [Test]
    public async Task Ingest_NullAndIdentity_AreNoFacts() {
        await Assert.That(Describe(Block("n NUMBER := NULL; s VARCHAR2(9) := ''; d DATE; e DATE; m NUMBER;", "n := m;\nd := e;\nd := NULL;\nIF n = NULL OR s = '' THEN NULL; END IF;"))).IsEmpty();
    }
}
