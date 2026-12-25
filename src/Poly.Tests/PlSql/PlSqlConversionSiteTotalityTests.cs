using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Extensions.PlSql.Binding;
using Poly.Extensions.PlSql.Schema;
using Poly.Extensions.PlSql.Syntax;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Tests.PlSql;

/// <summary>Every lowered PL/SQL construct has a conversion site, and the analyzer checks every site it is given.</summary>
public class PlSqlConversionSiteTotalityTests {
    private const string Schema = PlSqlSchemaFixture.Ddl + "\nCREATE TABLE tags (code VARCHAR2(10) NOT NULL);";

    private static readonly string[] ExpectedSites = [
        ConversionSites.Assignment,
        ConversionSites.Argument,
        ConversionSites.Return,
        ConversionSites.Operand,
        ConversionSites.Initializer,
        ConversionSites.Cast,
        PlSqlConversionAnalyzer.ConditionSite,
        PlSqlSites.OutArgument,
        PlSqlSites.SqlInto,
        PlSqlSites.SqlSet,
        PlSqlSites.SqlInsertValue,
        PlSqlSites.SqlPredicateColumn,
        PlSqlSites.SqlPredicateValue,
    ];

    private static readonly string[] Corpus = [
        """
        CREATE PACKAGE p IS
          flag BOOLEAN := 'x';
          PROCEDURE q(b IN OUT NUMBER);
          FUNCTION f RETURN NUMBER;
        END p;
        /
        CREATE PACKAGE BODY p IS
          PROCEDURE q(b IN OUT NUMBER) IS BEGIN NULL; END;
          FUNCTION f RETURN NUMBER IS
            n NUMBER;
            b BOOLEAN;
            k PLS_INTEGER;
            TYPE m_t IS TABLE OF NUMBER INDEX BY VARCHAR2(3);
            m m_t;
          BEGIN
            n := '1';
            q(n);
            IF b THEN
              RETURN '2';
            END IF;
            n := CAST(b AS NUMBER);
            m('k') := n;
            n := CASE WHEN b THEN 1 ELSE 'x' END;
            FOR k IN '1'..n LOOP
              NULL;
            END LOOP;
            RETURN 1;
          END;
        END p;
        /
        CREATE PROCEDURE defaulted(pb BOOLEAN := 'y') IS BEGIN NULL; END;
        /
        """,
        """
        CREATE PROCEDURE sql_sites IS
          n NUMBER;
        BEGIN
          SELECT code INTO n FROM customers WHERE code = 1;
          UPDATE customers SET code = 1 WHERE created_on < '2020';
          INSERT INTO tags (code) VALUES (1);
        END;
        /
        """,
    ];

    private static PlSqlLowered Lower(string source) {
        var set = PlSqlSourceSet.Read([("a.sql", source)]);
        var catalog = SchemaCatalog.Read([("schema.sql", Schema)], OracleLengthSemantics.Byte, CancellationToken.None);
        return PlSqlLowering.Lower(set, catalog, OracleLengthSemantics.Byte, CancellationToken.None);
    }

    [Test]
    public async Task Ingest_Corpus_LowersEverySiteNameAndLeavesNoConversionSiteUnconsumed() {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in Corpus) {
            var lowered = Lower(source);
            foreach (var site in lowered.Sites.Values)
                seen.Add(site.Name);
            // Single-tree ingestion throws on an analysis failure instead of catching, so not throwing is the fail-closed proof.
            _ = PlSqlSchemaFixture.ReadWith(source, [("schema.sql", Schema)]);
        }

        await Assert.That(seen.SetEquals(ExpectedSites)).IsTrue();
    }

    [Test]
    public async Task Analyze_ConversionSiteFromAnotherDocument_IsNotThisDocumentsSite() {
        var other = new Constant(2);
        var root = new Block(new Constant(1));
        var sites = new Dictionary<(NodeId Node, bool IsImplicit), ConversionSite> {
            [(other.Id, true)] = new(ConversionSites.Assignment, new SourceSpan("b.sql", 1, 1, 1, 1)),
        };
        var analyzer = new PlSqlConversionAnalyzer(sites, new HashSet<(SourceSpan Span, string Code)>(), []);
        var analysis = SharedPackageAnalysis.Analyze(root, OracleTypeSystem.Shared, new PlSqlBinder([], []), analyzer);

        await Assert.That(analysis.GetModuleMetadata<CoverageLedgerMetadata>()!.Entries).IsEmpty();
    }

    [Test]
    public async Task Analyze_ReachableNodeTheWalkerDoesNotEnter_FailsClosedOnItsSite() {
        var fieldType = new Constant(1);
        var field = new FieldDefinitionNode("X", fieldType);
        var root = new CompilationUnitNode([], null, [], [field]);
        var sites = new Dictionary<(NodeId Node, bool IsImplicit), ConversionSite> {
            [(fieldType.Id, true)] = new(ConversionSites.Assignment, new SourceSpan("a.sql", 1, 1, 1, 1)),
        };
        var analyzer = new PlSqlConversionAnalyzer(sites, new HashSet<(SourceSpan Span, string Code)>(), []);

        await Assert.That(() => SharedPackageAnalysis.Analyze(root, OracleTypeSystem.Shared, new PlSqlBinder([], []), analyzer))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Analyze_UnconsumedConversionSite_FailsClosed() {
        var constant = new Constant(1);
        var root = new Block(constant);
        var key = (constant.Id, true);
        var sites = new Dictionary<(NodeId Node, bool IsImplicit), ConversionSite> {
            [key] = new(ConversionSites.Assignment, new SourceSpan("a.sql", 1, 1, 1, 1)),
        };
        var analyzer = new PlSqlConversionAnalyzer(sites, new HashSet<(SourceSpan Span, string Code)>(), []);

        await Assert.That(() => SharedPackageAnalysis.Analyze(root, OracleTypeSystem.Shared, new PlSqlBinder([], []), analyzer))
            .Throws<InvalidOperationException>();
    }
}
