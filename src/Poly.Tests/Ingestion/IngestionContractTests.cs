using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Ingestion;

public class IngestionContractTests {
    private static readonly string Hash = new('a', 64);

    private static ConversionFact Fact(
        string document = "src/A.cs", int line = 3, string source = "int", string target = "long", string site = "argument",
        bool isImplicit = true, string? member = null, string? category = null) =>
        new("csharp", new SourceSpan(document, line, 5, line, 9), source, target, ConversionKind.Numeric, isImplicit, site,
            Member: member, Category: category);

    private static SourcePackage Package(string root = "/work/a", string? revision = null, params string[] documents) =>
        new("Demo", "csharp", root, revision, documents.Select(static path => new SourceDocument(path, Hash)));

    [Test]
    public async Task ConversionFactId_IsPinned() {
        // The id is stored outside the process, so a changed recipe orphans every stored reference.
        await Assert.That(Fact().Id).IsEqualTo("c5b529e1001d4283685560daef369068b06e780dee6b98c6edc15013fcd9c2d8");
    }

    [Test]
    [Arguments("src\\A.cs")]
    [Arguments("./src/A.cs")]
    [Arguments("src//A.cs")]
    [Arguments("src/sub/../A.cs")]
    public async Task ConversionFactId_SamePathSpelledDifferently_IsTheSame(string document) {
        await Assert.That(Fact(document).Id).IsEqualTo(Fact().Id);
        await Assert.That(Fact(document).Span.Document).IsEqualTo("src/A.cs");
    }

    [Test]
    public async Task ConversionFactId_EachIdentityPart_ChangesIt() {
        ConversionFact[] facts = [
            Fact(), Fact(document: "src/B.cs"), Fact(line: 4), Fact(source: "short"), Fact(target: "nint"),
            Fact(site: "return"), Fact(isImplicit: false),
        ];
        await Assert.That(facts.Select(static fact => fact.Id).Distinct().Count()).IsEqualTo(facts.Length);
        await Assert.That(Fact(category: "csharp.numeric.widening").Id).IsEqualTo(Fact().Id)
            .Because("better knowledge about a conversion does not rename it");
    }

    [Test]
    [Arguments("/work/src/A.cs")]
    [Arguments("C:\\work\\A.cs")]
    [Arguments("\\\\server\\share\\A.cs")]
    [Arguments("./C:/work/A.cs")]
    [Arguments("x/../C:/work/A.cs")]
    [Arguments("src/..")]
    [Arguments(" ")]
    public async Task SourceSpan_PathThatIsNotAPackageDocument_IsRefused(string document) =>
        await Assert.That(() => new SourceSpan(document, 1, 1, 1, 1)).Throws<ArgumentException>();

    [Test]
    public async Task SourceSpan_LinkedDocumentOutsideTheRoot_KeepsItsParentSegments() =>
        await Assert.That(new SourceSpan("..\\Shared\\X.cs", 1, 1, 1, 1).Document).IsEqualTo("../Shared/X.cs");

    [Test]
    public async Task SourceSpan_FromLocation_KeepsTheEndOrIsEmpty() {
        await Assert.That(SourceSpan.From("A.cs", new SourceLocation(2, 3, 4, 5))).IsEqualTo(new SourceSpan("A.cs", 2, 3, 4, 5));
        await Assert.That(SourceSpan.From("A.cs", new SourceLocation(2, 3))).IsEqualTo(new SourceSpan("A.cs", 2, 3, 2, 3));
    }

    [Test]
    [Arguments(0, 1, 1, 1)]
    [Arguments(1, 0, 1, 1)]
    [Arguments(2, 1, 1, 9)]
    [Arguments(1, 5, 1, 4)]
    [Arguments(1, 5, 2, 0)]
    public async Task SourceSpan_ImpossibleRange_IsRefused(int line, int column, int endLine, int endColumn) =>
        await Assert.That(() => new SourceSpan("A.cs", line, column, endLine, endColumn)).Throws<ArgumentOutOfRangeException>();

    [Test]
    public async Task IngestResult_SameFactsInAnyOrderRootAndRevision_AreTheSame() {
        ConversionFact[] found = [
            Fact("src/B.cs"), Fact(line: 9), Fact(member: "M"), Fact(), Fact(), Fact(source: "short"),
        ];
        var first = new IngestResult(Package("/work/a", "r1", "src/B.cs", "src/A.cs"), "test@1", found, CoverageLedger.Complete);
        var second = new IngestResult(Package("/other", "r2", "src/A.cs", "src/B.cs"), "test@1", found.Reverse(), CoverageLedger.Complete);
        await Assert.That(second.Conversions.SequenceEqual(first.Conversions)).IsTrue();
        await Assert.That(first.Conversions.Select(static fact => (fact.Span.Document, fact.Span.Line)))
            .IsEquivalentTo([("src/A.cs", 3), ("src/A.cs", 3), ("src/A.cs", 3), ("src/A.cs", 3), ("src/A.cs", 9), ("src/B.cs", 3)],
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(first.Conversions.Select(static fact => fact.Id).Distinct().Count()).IsEqualTo(found.Length)
            .Because("identical conversions at one span are numbered, never merged");
        await Assert.That(new IngestResult(first.Package, "test@1", first.Conversions, first.Coverage).Conversions
            .SequenceEqual(first.Conversions)).IsTrue().Because("numbering an already numbered result changes nothing");
    }

    [Test]
    public async Task IngestResult_FactOutsideThePackage_IsRefused() {
        await Assert.That(() => new IngestResult(Package(documents: "src/B.cs"), "test@1", [Fact()], CoverageLedger.Complete))
            .Throws<ArgumentException>();
        var other = new SourcePackage("Demo", "plsql", "/work", null, [new SourceDocument("src/A.cs", Hash)]);
        await Assert.That(() => new IngestResult(other, "test@1", [Fact()], CoverageLedger.Complete)).Throws<ArgumentException>();
    }

    [Test]
    public async Task SourcePackage_ListingADocumentTwice_IsRefused() =>
        await Assert.That(() => Package(documents: ["src/A.cs", "src\\A.cs"])).Throws<ArgumentException>();

    [Test]
    public async Task CoverageLedger_AnyEntryKind_MakesItIncomplete() {
        await Assert.That(CoverageLedger.Complete.IsComplete).IsTrue();
        foreach (var kind in Enum.GetValues<CoverageEntryKind>()) {
            var ledger = new CoverageLedger([new CoverageLedgerEntry(kind, "construct", "code", "src/A.cs")]);
            await Assert.That(ledger.IsComplete).IsFalse().Because(kind.ToString());
        }
    }

    [Test]
    public async Task CoverageLedger_Entries_AreInDocumentOrder() {
        CoverageLedgerEntry[] entries = [
            new(CoverageEntryKind.ConstructNotWalked, "goto", "x", Span: new SourceSpan("b.cs", 2, 1, 2, 3)),
            new(CoverageEntryKind.DocumentHasErrors, "document", "CS1002", "b.cs"),
            new(CoverageEntryKind.Excluded, "generated", "g", "a.cs"),
            new(CoverageEntryKind.ReferenceUnresolved, "Missing.dll", "CS0006"),
        ];
        var ledger = new CoverageLedger(entries);
        await Assert.That(ledger.Entries.SequenceEqual(entries.Reverse())).IsTrue();
        await Assert.That(ledger.Entries[^1].Document).IsEqualTo("b.cs");
    }

    [Test]
    public async Task CoverageLedgerEntry_DocumentKindWithoutADocument_IsRefused() {
        await Assert.That(() => new CoverageLedgerEntry(CoverageEntryKind.DocumentNotRead, "document", "io")).Throws<ArgumentException>();
        await Assert.That(() => new CoverageLedgerEntry(
            CoverageEntryKind.ConstructNotWalked, "goto", "x", "a.cs", new SourceSpan("b.cs", 1, 1, 1, 1))).Throws<ArgumentException>();
    }

    [Test]
    public async Task CoverageTotals_AreCountedFromTheDocumentsAndTheLedger() {
        var ledger = new CoverageLedger([
            new(CoverageEntryKind.DocumentNotRead, "document", "not-found", "src/C.cs"),
            new(CoverageEntryKind.DocumentHasErrors, "compilation", "CS0029", "src/A.cs"),
            new(CoverageEntryKind.DocumentHasErrors, "compilation", "CS0103", "src/A.cs"),
            new(CoverageEntryKind.ConstructNotWalked, "x", "one", "src/A.cs", Member: "M"),
            new(CoverageEntryKind.ConstructNotWalked, "x", "two", "src/A.cs", Member: "M"),
            new(CoverageEntryKind.ConstructNotWalked, "x", "one", "src/B.cs", Member: "M"),
        ]);
        var package = Package(documents: ["src/A.cs", "src/B.cs"]);
        var totals = new IngestResult(package, "test@1", [], ledger, members: 5).Totals;
        await Assert.That((totals.Documents, totals.DocumentsRead, totals.DocumentsWithErrors)).IsEqualTo((3, 2, 1));
        await Assert.That((totals.Members, totals.MembersCovered)).IsEqualTo((5, 3)).Because("a member is one per document, however many entries name it");
        await Assert.That(new IngestResult(package, "test@1", [], ledger).Totals.MembersCovered).IsNull();
        await Assert.That(() => new IngestResult(package, "test@1", [], ledger, members: 1)).Throws<ArgumentException>();
    }

    private const string Source = """
        public class P {
            public P() { }
            public float Narrow(long x) { return x; }
            public decimal? Lift(int? x) { return x; }
            public decimal Money(int x) { return x; }
            public byte Small() { return 5; }
        }
        """;

    private static ConversionFact[] Adapt() {
        var analysis = CSharpInterpreter.Analyze(CSharpScript.ReadUnit(Source));
        return [.. analysis.GetConversions().Select(conversion => ConversionFactAdapter.From(
            conversion, analysis.TypeSystem, "csharp",
            SourceSpan.From("P.cs", conversion.Span!.Value),
            ConversionSites.Return, "P"))];
    }

    [Test]
    public async Task Adapter_AnalysedConversions_BecomeFactsWithStableIds() {
        var facts = Adapt();
        await Assert.That(facts.Select(static fact => fact.Id).SequenceEqual(Adapt().Select(static fact => fact.Id))).IsTrue();

        var narrow = facts.Single(static fact => fact.Span.Line == 3);
        await Assert.That((narrow.SourceType, narrow.TargetType)).IsEqualTo(("long", "float"));
        await Assert.That(narrow.Kind).IsEqualTo(ConversionKind.Numeric);
        await Assert.That(narrow.IsImplicit).IsTrue();
        await Assert.That(narrow.Category).IsEqualTo("csharp.numeric.lossy");
        await Assert.That(narrow.Traits).IsEqualTo(ConversionTraits.Lossy);
        await Assert.That((narrow.Site, narrow.Member, narrow.Method)).IsEqualTo(("return", "P", null));

        var lifted = facts.Single(static fact => fact.Span.Line == 4);
        await Assert.That((lifted.SourceType, lifted.TargetType)).IsEqualTo(("int?", "decimal?"));
        await Assert.That((lifted.Kind, lifted.InnerKind)).IsEqualTo((ConversionKind.NullableLifted, ConversionKind.Declared));

        await Assert.That(facts.Single(static fact => fact.Span.Line == 5).Method).IsEqualTo("System.Decimal.op_Implicit");
        await Assert.That(facts.Single(static fact => fact.Span.Line == 6).Constant).IsEqualTo("5");
    }

    [Test]
    public async Task Adapter_ClosedGenericType_NamesNoAssemblyVersion() {
        var conversion = new ConversionMetadata(
            new Constant(0),
            ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(typeof(Dictionary<string, int>)),
            ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(typeof(object)),
            ConversionKind.ReferenceOrBoxing, IsImplicit: true);
        var fact = ConversionFactAdapter.From(
            conversion, CSharpTypeSystem.Shared, "csharp", new SourceSpan("P.cs", 1, 1, 1, 1), ConversionSites.Return);
        await Assert.That(fact.SourceType).IsEqualTo("System.Collections.Generic.Dictionary`2[[System.String],[System.Int32]]");
        await Assert.That(fact.TargetType).IsEqualTo("object");
    }

    [Test]
    public async Task FrontEnd_ThroughTheInterface_StatesWhatItDidNotRead() {
        ISourcePackageFrontEnd frontEnd = new RefusingFrontEnd();
        var result = frontEnd.Ingest(new SourcePackageRequest("Demo", "/work", ["b.x", "a.x", ".\\a.x"]));
        await Assert.That(result.Conversions).IsEmpty();
        await Assert.That(result.Coverage.IsComplete).IsFalse();
        await Assert.That(result.Coverage.Entries.Select(static entry => entry.Document).SequenceEqual(["a.x", "b.x"])).IsTrue();
    }

    private sealed class RefusingFrontEnd : ISourcePackageFrontEnd {
        public string Language => "none";
        public IngestResult Ingest(SourcePackageRequest request, CancellationToken cancellationToken = default) => new(
            new SourcePackage(request.Id, Language, request.Root, request.Revision, []), "none@1", [],
            new CoverageLedger(request.Documents.Select(static path =>
                new CoverageLedgerEntry(CoverageEntryKind.DocumentNotRead, "document", "unsupported", path))));
    }
}
