using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Tests.Ingestion;

public class SourceRangeTests {
    private static readonly string Hash = new('a', 64);

    private static ConversionFact BinaryFact(
        string document = "bin/a.o", long offset = 16, long length = 4, string source = "r32", string target = "r64",
        string? category = null, ConversionTraits traits = ConversionTraits.None) =>
        new("x86_64", new SourceRange(document, offset, length), source, target, ConversionKind.Numeric, true, "operand",
            Category: category, Traits: traits);

    private static SourcePackage Package(string root = "/work/a", string? revision = null, params string[] documents) =>
        new("Demo", "x86_64", root, revision, documents.Select(static path => new SourceDocument(path, Hash)));

    [Test]
    [Arguments(-1, 1)]
    [Arguments(0, -1)]
    [Arguments(-1, -1)]
    public async Task SourceRange_NegativeOffsetOrLength_IsRefused(long offset, long length) =>
        await Assert.That(() => new SourceRange("a.o", offset, length)).Throws<ArgumentOutOfRangeException>();

    [Test]
    public async Task SourceRange_NormalizesItsDocumentAndHasNoTextPosition() {
        var range = new SourceRange(".\\bin//a.o", 0, 4);

        await Assert.That((range.Document, range.Offset, range.Length)).IsEqualTo(("bin/a.o", 0L, 4L));
        await Assert.That(() => range.Line).Throws<InvalidOperationException>();
        await Assert.That(() => range.Column).Throws<InvalidOperationException>();
        await Assert.That(() => range.EndLine).Throws<InvalidOperationException>();
        await Assert.That(() => range.EndColumn).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task SourceRange_ComposesWithSourceSpan() {
        SourceSpan range = new SourceRange("a.o", 8, 2);

        await Assert.That(range is SourceRange).IsTrue();
        await Assert.That(range).IsNotEqualTo(new SourceSpan("a.o", 8, 1, 8, 3));
        var (document, offset, length) = (SourceRange)range;
        await Assert.That((document, offset, length)).IsEqualTo(("a.o", 8L, 2L));
    }

    [Test]
    public async Task SourceSpan_TextToString_IsUnchanged() {
        var span = new SourceSpan("a.cs", 1, 2, 1, 3);

        await Assert.That(span.ToString()).IsEqualTo("SourceSpan { Document = a.cs, Line = 1, Column = 2, EndLine = 1, EndColumn = 3 }");
    }

    [Test]
    public async Task SourceRange_ToString_DoesNotReadASharedTextPosition() {
        var range = new SourceRange("bin/a.o", 8, 2);

        var text = range.ToString();

        await Assert.That(text).Contains("SourceRange");
        await Assert.That(text).Contains("Document = bin/a.o");
        await Assert.That(text).Contains("Offset = 8");
        await Assert.That(text).Contains("Length = 2");
    }

    [Test]
    public async Task BinaryRecords_ToString_DoNotThrow() {
        var fact = BinaryFact();
        var entry = new CoverageLedgerEntry(CoverageEntryKind.ConstructNotWalked, "opcode", "x86-unknown-byte",
            "bin/a.o", new SourceRange("bin/a.o", 24, 1), "F");
        var result = new IngestResult(Package(documents: "bin/a.o"), "x86_64-poly@1", [fact], new CoverageLedger([entry]), members: 1);

        await Assert.That(fact.ToString()).Contains("bin/a.o");
        await Assert.That(entry.ToString()).Contains("bin/a.o");
        await Assert.That(result.ToString()).IsNotNull();
        await Assert.That(result.Conversions[0].ToString()).Contains("bin/a.o");
    }

    [Test]
    public async Task BinaryConversionFact_Id_IsPinned() {
        await Assert.That(BinaryFact().Id).IsEqualTo("6cce68788b6f934c983d9ae7a1387aed637b728c572ac2902eb7b0a8a9cb2f36");
    }

    [Test]
    public async Task BinaryConversionFact_Id_IsStableAcrossRootsRevisionsAndKnowledge() {
        var fact = BinaryFact();
        var again = new IngestResult(Package("/other", "r2", "bin/a.o"), "x86_64-poly@1", [BinaryFact(category: "x86.zero-extend", traits: ConversionTraits.UnsoundRegion)], CoverageLedger.Complete)
            .Conversions.Single();
        var first = new IngestResult(Package("/work/a", "r1", "bin/a.o"), "x86_64-poly@1", [fact], CoverageLedger.Complete)
            .Conversions.Single();

        await Assert.That(again.Id).IsEqualTo(first.Id);
        await Assert.That(first.Id).IsEqualTo(fact.Id);
    }

    [Test]
    public async Task BinaryConversionFact_EachIdentityPart_ChangesItsId() {
        ConversionFact[] facts = [
            BinaryFact(), BinaryFact(offset: 20), BinaryFact(length: 8), BinaryFact(document: "bin/b.o"),
            BinaryFact(source: "eax"), BinaryFact(target: "rax"),
        ];
        var baseline = BinaryFact().Id;
        await Assert.That(facts.Select(static fact => fact.Id).Distinct().Count()).IsEqualTo(facts.Length);
        await Assert.That(facts[0].Id).IsEqualTo(baseline);
        await Assert.That(facts.Any(static fact => fact.Id == new ConversionFact(
            "x86_64", new SourceSpan("bin/a.o", 16, 1, 16, 4), "r32", "r64", ConversionKind.Numeric, true, "operand").Id))
            .IsFalse().Because("a byte range is not a text span that happens to hold the same numbers");
    }

    [Test]
    public async Task CoverageLedger_AcceptsByteRangeSpansAndOrdersThem() {
        CoverageLedgerEntry[] entries = [
            new(CoverageEntryKind.ConstructNotWalked, "opcode", "x86-unknown-byte", Span: new SourceRange("bin/a.o", 24, 1)),
            new(CoverageEntryKind.ConstructNotWalked, "opcode", "x86-unknown-byte", Span: new SourceRange("bin/a.o", 8, 1)),
            new(CoverageEntryKind.DocumentNotRead, "document", "not-found", "bin/b.o"),
        ];
        var ledger = new CoverageLedger(entries);

        await Assert.That(ledger.Entries.Take(2).Select(static entry => ((SourceRange)entry.Span!).Offset).SequenceEqual([8L, 24L])).IsTrue();
        await Assert.That(ledger.Entries[^1].Document).IsEqualTo("bin/b.o");
        await Assert.That(() => new CoverageLedgerEntry(
            CoverageEntryKind.ConstructNotWalked, "opcode", "x", "a.o", new SourceRange("b.o", 0, 1))).Throws<ArgumentException>();
        var totals = new IngestResult(Package(documents: "bin/a.o"), "x86_64-poly@1", [], ledger, members: 2).Totals;
        await Assert.That((totals.Documents, totals.DocumentsRead, totals.Members, totals.MembersCovered)).IsEqualTo((2, 1, 2, 2));
    }

    [Test]
    public async Task IngestResult_BinaryFacts_AreContentOrderedAndNumbered() {
        var package = Package(documents: "bin/a.o");
        var result = new IngestResult(package, "x86_64-poly@1", [BinaryFact(offset: 16), BinaryFact(offset: 8), BinaryFact(offset: 16)], CoverageLedger.Complete);

        await Assert.That(result.Conversions.Select(static fact => ((SourceRange)fact.Span).Offset).SequenceEqual([8L, 16L, 16L])).IsTrue();
        await Assert.That(result.Conversions.Select(static fact => fact.Id).Distinct().Count()).IsEqualTo(3);
        await Assert.That(result.Conversions.Select(static fact => fact.Occurrence).SequenceEqual([0, 0, 1])).IsTrue();
    }
}
