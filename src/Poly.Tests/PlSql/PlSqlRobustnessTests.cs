using System.Diagnostics;
using System.Text;

using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Tests.PlSql.Syntax;

using static Poly.Tests.PlSql.PlSqlSchemaFixture;
using static Poly.Tests.PlSql.PlSqlSourcePackage;

namespace Poly.Tests.PlSql;

/// <summary>No source stops the PL/SQL front end, and none makes it guess.</summary>
public class PlSqlRobustnessTests {
    private const string Declarations = "s VARCHAR2(9); n NUMBER; b BOOLEAN; i PLS_INTEGER;";

    /// <summary>A program that uses what the reader's fixtures do not.</summary>
    private const string Names = """
        CREATE PACKAGE hr.a IS
          reverse NUMBER;
          TYPE rec IS RECORD (id NUMBER(5) := '1', nm VARCHAR2(5));
          TYPE lst IS TABLE OF rec;
          TYPE cur IS REF CURSOR RETURN rec;
          PROCEDURE q(a NUMBER, o OUT NUMBER, x IN OUT VARCHAR2, d NUMBER := '7');
          FUNCTION g(x NUMBER) RETURN VARCHAR2;
          FUNCTION g(x VARCHAR2) RETURN rec;
        END;
        /
        CREATE PACKAGE BODY b IS
          c a.cur; w c%ROWTYPE; r a.rec := w; l a.lst := a.lst(r, w);
          PROCEDURE p IS s VARCHAR2(3); n s%TYPE; BEGIN
            a.q(o => s, x => n, a => '1');
            s := a.g(1) || a.g('x').id;
            l(s).id := CASE n WHEN 1 THEN 2 WHEN s THEN l.COUNT END;
            FOR i IN REVERSE (a.reverse)..5 LOOP n := i; END LOOP;
            r := a.rec(nm => s, id => n);
          END;
        END;
        /
        """;

    private static string[] Fixtures { get; } = [PlSqlFixtures.Demo, PlSqlFixtures.Everything, PlSqlFixtures.Context, PlSqlFixtures.Sql, PlSqlFixtures.Statements, PlSqlFixtures.Queries, PlSqlFixtures.RealCode, Names];

    private static async Task HasNoGap(IngestResult result, string because) =>
        await Assert.That(result.Coverage.Entries.Where(static entry => entry.Code == "PLSQL0901").Select(Line)).IsEmpty().Because(because);

    [Test]
    public async Task Ingest_EveryFixture_StatesOnlyConversionsOfTheTypeSystem() {
        foreach (var fixture in Fixtures) {
            var results = new[] { Read(fixture), ReadWith(fixture, [("s.sql", PlSqlSchemaFixture.Ddl)]) };
            foreach (var result in results)
                await HasNoGap(result, fixture);
            foreach (var fact in results.SelectMany(static result => result.Conversions)) {
                // The rule throws for a pair that Oracle does not convert.
                var (category, traits) = OracleTypeSystem.Shared.Rule<IConversionCategoryRule>()!.Categorize(
                    new ConversionMetadata(new Constant(0), OracleTypes.T(fact.SourceType), OracleTypes.T(fact.TargetType), fact.Kind, fact.IsImplicit), OracleTypeSystem.Shared);
                await Assert.That((category, traits)).IsEqualTo((fact.Category!, fact.Traits)).Because(Line(fact));
            }
        }
    }

    // The reader's fixtures with each token left out in turn: a loop, so a failure is the same every time.
    [Test]
    public async Task Ingest_EveryFixtureWithoutOneToken_HasNoGap() {
        foreach (var fixture in Fixtures) {
            var tokens = PlSqlSourceSet.Read([("a.sql", fixture)]).Documents[0].Tokens;
            using var package = new PlSqlSourcePackage(("a.sql", fixture));
            var path = Path.Combine(package.Root, "a.sql");
            var schema = PlSqlSchemaFixture.Write(package, ("s.sql", PlSqlSchemaFixture.Ddl));
            foreach (var token in tokens) {
                await File.WriteAllTextAsync(path, fixture.Remove(token.Start, token.Length));
                await HasNoGap(package.Ingest(), $"without '{token.Text}' at {token.Start}");
                await HasNoGap(package.Ingest(references: schema), $"with a schema and without '{token.Text}' at {token.Start}");
            }
        }
    }

    [Test]
    [Arguments(" || ", "s", "s := ")]
    [Arguments(" + ", "n", "n := ")]
    [Arguments(" OR ", "b", "b := ")]
    [Arguments(", ", "'1'", "b := n IN (")]
    [Arguments(" ", "WHEN '1' THEN 2", "n := CASE n ")]
    [Arguments(" ", "ELSIF n = '1' THEN NULL;", "IF b THEN NULL; ")]
    public async Task Ingest_LongExpression_IsReadToItsEnd(string separator, string part, string start) {
        var end = start.Contains('(', StringComparison.Ordinal) ? ");" : start.Contains("CASE", StringComparison.Ordinal) ? " END;" : start.StartsWith("IF", StringComparison.Ordinal) ? " END IF;" : ";";
        var result = Block(Declarations, start + string.Join(separator, Enumerable.Repeat(part, 5_000)) + end + "\ns := i;");
        await Assert.That(result.Coverage.Entries).IsEmpty();
        // A long || is a text of no stated length.
        await Assert.That(result.Conversions.Count(static fact => fact.SourceType == "CHAR(1)")).IsEqualTo(part.Contains('\'', StringComparison.Ordinal) ? 5_000 : 0);
        await Assert.That(result.Conversions.Count(static fact => fact.SourceType == "PLS_INTEGER")).IsEqualTo(1);
    }

    [Test]
    public async Task Ingest_DeepNesting_NeverThrows() {
        foreach (var (open, close) in new[] { ("(", ")"), ("ABS(", ")"), ("NOT ", ""), ("- ", ""), ("CASE WHEN b THEN ", " END"), ("s || (", ")"), ("lst(", ")"), ("n(", ").x") }) {
            foreach (var depth in new[] { 60, 70, 200, 5_000 }) {
                var nested = string.Concat(Enumerable.Repeat(open, depth)) + "n" + string.Concat(Enumerable.Repeat(close, depth));
                await HasNoGap(Block(Declarations, $"n := {nested};"), $"{open} x {depth}");
            }
        }
        foreach (var (open, close) in new[] { ("(SELECT ", " FROM dual)"), ("(SELECT 1 FROM dual WHERE n = ", ")"), ("CASE WHEN EXISTS (SELECT 1 FROM dual WHERE n = ", ") THEN 1 END"), ("CASE WHEN n IN (SELECT 1 FROM dual WHERE n = ", ") THEN 1 END") }) {
            foreach (var depth in new[] { 30, 60, 70, 120, 200, 5_000 }) {
                var nested = string.Concat(Enumerable.Repeat(open, depth)) + "'1' + 1" + string.Concat(Enumerable.Repeat(close, depth));
                var result = Block(Declarations, $"DELETE FROM dual WHERE n = {nested};\nn := '2';");
                await HasNoGap(result, $"{open} x {depth}");
                await Assert.That(result.Conversions.Count).IsEqualTo(result.Coverage.IsComplete ? 2 : 1).Because($"{open} x {depth}");
                await Assert.That(result.Coverage.Entries.Select(static entry => entry.Code)).IsEquivalentTo(result.Coverage.IsComplete ? Array.Empty<string>() : ["PLSQL0105"]).Because($"{open} x {depth}");
            }
        }
        await HasNoGap(Block(Declarations, string.Concat(Enumerable.Repeat("BEGIN IF b THEN ", 1_000)) + "NULL;" + string.Concat(Enumerable.Repeat(" END IF; END;", 1_000))), "blocks");
    }

    [Test]
    [Arguments("a b%TYPE; b c%TYPE; c a%TYPE;")]
    [Arguments("SUBTYPE a IS b; SUBTYPE b IS a; v a;")]
    [Arguments("TYPE a IS TABLE OF a; v a;")]
    [Arguments("TYPE a IS RECORD (x a); v a;")]
    [Arguments("TYPE a IS REF CURSOR RETURN a; v a; w v%ROWTYPE;")]
    [Arguments("CURSOR a RETURN a%ROWTYPE; w a%ROWTYPE;")]
    public async Task Ingest_TypeThatDependsOnItself_IsAnEntry(string declarations) {
        var result = Block(declarations, "NULL;");
        await Assert.That(result.Coverage.Entries.Select(static entry => entry.Code).Distinct()).IsEquivalentTo(["PLSQL0301"]);
    }

    [Test]
    public async Task Ingest_PackagesThatDependOnEachOther_Terminate() {
        var result = Read("""
            CREATE PACKAGE a IS v b.v%TYPE; c CONSTANT PLS_INTEGER := b.c; s VARCHAR2(c); END;
            /
            CREATE PACKAGE b IS v a.v%TYPE; c CONSTANT PLS_INTEGER := a.c; s VARCHAR2(c); END;
            /
            """);
        await Assert.That(result.Coverage.Entries.Select(static entry => entry.Code).Distinct()).IsEquivalentTo(["PLSQL0301"]);
        await HasNoGap(result, "cycle");
    }

    // Generous limits: what they catch is time that grows with the square of the source.
    [Test]
    public async Task Ingest_TenThousandLines_TakeLinearTime() {
        static string Package(int subprograms) {
            var text = new StringBuilder("CREATE PACKAGE BODY k IS\n  g NUMBER;\n");
            for (var i = 0; i < subprograms; i++)
                text.Append($"  PROCEDURE p{i}(a NUMBER) IS\n    v VARCHAR2(9);\n  BEGIN\n    v := a;\n    g := v + {i};\n    IF v = 1 THEN\n      p{subprograms - 1 - i}('1');\n    END IF;\n    nope{i};\n  END;\n");
            return text.Append("END;\n/\n").ToString();
        }
        _ = Read(Package(100));
        var small = Stopwatch.StartNew();
        await Assert.That(Read(Package(250)).Conversions.Count).IsEqualTo(1_000);
        small.Stop();
        var large = Stopwatch.StartNew();
        var result = Read(Package(1_000));
        large.Stop();
        await Assert.That(result.Conversions.Count).IsEqualTo(4_000);
        await Assert.That(result.Coverage.Entries.Count).IsEqualTo(1_000);
        await Assert.That(large.Elapsed).IsLessThan((small.Elapsed * 12) + TimeSpan.FromSeconds(2));
    }
}
