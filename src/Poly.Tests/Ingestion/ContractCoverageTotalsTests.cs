using Poly.Extensions.Ingestion;

namespace Poly.Tests.Ingestion;

public class ContractCoverageTotalsTests {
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
