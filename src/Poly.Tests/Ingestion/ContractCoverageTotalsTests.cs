using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Hosting.Analyze;
using Poly.Hosting.Conversions;
using Poly.Tests.Hosting;

namespace Poly.Tests.Ingestion;

public class ContractCoverageTotalsTests {
    private static void Write(string root, string relative, string text) {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Test]
    public async Task MergeContract_CountsMappedCleanAndUnmappedConsumerProperties_ButNoProviderFields() {
        var root = HostingTestSupport.TempDir();
        Write(root, "consumer/Rec.cs", """
            namespace Demo {
                [System.AttributeUsage(System.AttributeTargets.Property)]
                public sealed class MaxLengthAttribute : System.Attribute {
                    public MaxLengthAttribute(int length) { Length = length; }
                    public int Length;
                }
                public class Rec {
                    [MaxLength(20)] public string Name { get; set; } = "";
                    public long Id { get; set; }
                    public int Count { get; set; }
                }
                public class Box<T> {
                    public int Value { get; set; }
                }
            }
            """);
        Write(root, "schema.sql", """
            CREATE TABLE odpt.rec (
              id NUMBER NOT NULL,
              name VARCHAR2(20) NOT NULL,
              other VARCHAR2(10)
            );
            """);
        Write(root, "map.json", """
            {"version":1,"contracts":[
              {"csharp":"Demo.Rec.Id","column":"odpt.rec.id"},
              {"csharp":"Demo.Rec.Name","column":"odpt.rec.name"}]}
            """);
        Write(root, "provider/pkg.pkb", """
            CREATE OR REPLACE PACKAGE BODY PKG IS
              PROCEDURE PROC IS
                v odpt.rec.id%TYPE;
                x odpt.rec.other%TYPE;
              BEGIN
                NULL;
              END;
            END PKG;
            /
            """);
        var queries = new AnalyzeQueries(new RoslynCSharpFrontEnd(), new PlSqlPackageFrontEnd());
        var consumerPath = Path.Combine(root, "consumer");
        var plain = await queries.RunAsync(
            new PackageInput(consumerPath) { Language = PackageInput.CSharp }, new AnalyzeFilter(), default);
        var merged = await queries.RunAsync(
            new PackageInput(consumerPath) {
                Language = PackageInput.CSharp,
                Schemas = [Path.Combine(root, "schema.sql")],
                AllowSchemas = true,
            },
            new AnalyzeFilter(), default,
            new AnalyzeOptions(
                [new PackageInput(Path.Combine(root, "provider")) {
                    Language = PackageInput.PlSql,
                    Schemas = [Path.Combine(root, "schema.sql")],
                    AllowSchemas = true,
                }],
                ContractPath: Path.Combine(root, "map.json")));

        var plainTotals = plain.Result.Totals;
        var totals = merged.Result.Totals;
        await Assert.That(plainTotals.Members).IsNotNull();
        await Assert.That(totals.Members).IsEqualTo(plainTotals.Members + 3)
            .Because("Id, unmapped Count and generic Box<T>.Value were searched by the join and not already counted; Name was already counted by the front end");
        await Assert.That(totals.MembersCovered).IsEqualTo(totals.Members - 2)
            .Because("unmapped Count and unsupported Box<T>.Value are uncovered; mapped clean fields are covered");
        var propertyEntries = merged.Result.Coverage.Entries
            .Where(static entry => entry.Construct == "contract-property")
            .Select(static entry => (entry.Code, entry.Member))
            .ToList();
        await Assert.That(propertyEntries.SequenceEqual([
            ("unmapped-property", "Demo.Rec.Count"),
            ("generic-containing-type", "Demo.Box<T>.Value"),
        ])).IsTrue().Because("the generic property ledgers its gap end to end instead of unmapped-property");
        await Assert.That(merged.Result.Coverage.Entries.Any(static entry =>
            entry.Construct.StartsWith("contract-provider:", StringComparison.Ordinal))).IsTrue()
            .Because("the provider declaration stays in the ledger without entering consumer totals");
        await Assert.That(totals.Members).IsEqualTo(plainTotals.Members + 3)
            .Because("provider fields are excluded from consumer member totals");
    }

    [Test]
    public async Task MergedProviderEntries_DoNotCountTowardConsumerDocumentsOrMembers_ButConsumerContractMembersDo() {
        var package = new SourcePackage("consumer", "csharp", "/work/consumer", null, [
            new SourceDocument("consumer/A.cs", new string('a', 64)),
            new SourceDocument("consumer/B.cs", new string('b', 64)),
        ]);
        var ledger = new CoverageLedger([
            new(CoverageEntryKind.DocumentHasErrors, "compilation", "CS0246", "consumer/A.cs"),
            new(CoverageEntryKind.DocumentHasErrors, "compilation", "CS0103", "consumer/A.cs"),
            new(CoverageEntryKind.ConstructNotWalked, "contract-property", "unmapped-property", "consumer/A.cs",
                new SourceSpan("consumer/A.cs", 4, 5, 4, 20), "Demo.Rec.One"),
            new(CoverageEntryKind.ConstructNotWalked, "contract-property", "unmapped-property", "consumer/A.cs",
                new SourceSpan("consumer/A.cs", 4, 5, 4, 20), "Demo.Rec.One"),
            new(CoverageEntryKind.ConstructNotWalked, "contract-plsql", "unmapped-percent-type", "consumer/B.cs",
                new SourceSpan("consumer/B.cs", 8, 3, 8, 12), "PKG.PROC.V"),
            new(CoverageEntryKind.DocumentHasErrors, "compilation", "PLSQL0201", "provider/pkg.pkb"),
            new(CoverageEntryKind.ConstructNotWalked, "contract-property", "unmapped-property", "provider/pkg.pkb",
                new SourceSpan("provider/pkg.pkb", 2, 1, 2, 8), "Provider.One"),
            new(CoverageEntryKind.ConstructNotWalked, "contract-plsql", "nullability-unknown", "provider/pkg.pkb",
                new SourceSpan("provider/pkg.pkb", 3, 1, 3, 8), "Provider.Two"),
        ]);

        var totals = new IngestResult(package, "test@1", [], ledger, members: 3).Totals;

        await Assert.That((totals.Documents, totals.DocumentsRead, totals.DocumentsWithErrors)).IsEqualTo((2, 2, 1));
        await Assert.That((totals.Members, totals.MembersCovered)).IsEqualTo((3, 1))
            .Because("only consumer documents cover consumer members; provider document entries stay in the ledger");
        await Assert.That(new IngestResult(package, "test@1", [], ledger, members: 2).Totals.MembersCovered)
            .IsEqualTo(0);
        await Assert.That(() => new IngestResult(package, "test@1", [], ledger, members: 1))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task NullDocumentEntries_StillCountAsSamePackageCoverage() {
        var package = new SourcePackage("consumer", "csharp", "/work/consumer", null, [
            new SourceDocument("consumer/A.cs", new string('a', 64)),
        ]);
        var ledger = new CoverageLedger([
            new(CoverageEntryKind.ConstructNotWalked, "contract-property", "unmapped-property", Document: null,
                Member: "NoDocument.One"),
            new(CoverageEntryKind.ConstructNotWalked, "contract-property", "unmapped-property", Document: null,
                Member: "NoDocument.One"),
            new(CoverageEntryKind.ConstructNotWalked, "contract-property", "unmapped-property", Document: null,
                Member: "NoDocument.Two"),
        ]);

        var totals = new IngestResult(package, "test@1", [], ledger, members: 3).Totals;

        await Assert.That(totals.MembersCovered).IsEqualTo(1)
            .Because("entries without a document belong to this package and count as uncovered members");
        await Assert.That(() => new IngestResult(package, "test@1", [], ledger, members: 1))
            .Throws<ArgumentException>();
    }
}
