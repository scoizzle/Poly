using System.Text.Json.Nodes;

using Poly.Extensions.Ingestion;
using Poly.Hosting.Conversions;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Tests.Hosting;

public class PolyConversionsByteRangeTests {
    private static readonly string Hash = new('a', 64);

    private static ConversionAnswer Answer() {
        var package = new SourcePackage("a.o", "x86_64", "/work", "r1", [new SourceDocument("a.o", Hash)]);
        ConversionFact[] facts = [
            new("x86_64", new SourceRange("a.o", 16, 4), "r32", "r64", ConversionKind.Numeric, true, "operand",
                Category: "x86.zero-extend", Traits: ConversionTraits.Lossy, Member: "F"),
        ];
        CoverageLedgerEntry[] entries = [
            new(CoverageEntryKind.ConstructNotWalked, "opcode", "x86-unknown-byte", Span: new SourceRange("a.o", 24, 1), Member: "F"),
        ];
        var result = new IngestResult(package, "x86_64-poly@1", facts, new CoverageLedger(entries), members: 1);
        return new ConversionAnswer(result, result.Conversions.ToList());
    }

    [Test]
    public async Task Text_RendersByteRanges() {
        var text = ConversionReport.Text(Answer(), new ConversionFilter(), all: true);

        await Assert.That(text).StartsWith("a.o@16+4  r32 -> r64  x86.zero-extend  [implicit] operand  [Lossy]\n");
        await Assert.That(text).Contains("\n  a.o@24+1  ConstructNotWalked x86-unknown-byte  opcode  in F\n");
    }

    [Test]
    public async Task Sarif_ByteRange_HasByteOffsetAndByteLengthRegion() {
        var sarif = JsonNode.Parse(ConversionReport.Sarif(Answer()))!;
        var run = sarif["runs"]![0]!;
        var region = run["results"]![0]!["locations"]![0]!["physicalLocation"]!["region"]!.AsObject();
        await Assert.That((long)region["byteOffset"]!).IsEqualTo(16);
        await Assert.That((long)region["byteLength"]!).IsEqualTo(4);
        await Assert.That(region.ContainsKey("startLine")).IsFalse();

        var entryRegion = run["invocations"]![0]!["toolExecutionNotifications"]![0]!["locations"]![0]!
            ["physicalLocation"]!["region"]!.AsObject();
        await Assert.That((long)entryRegion["byteOffset"]!).IsEqualTo(24);
        await Assert.That((long)entryRegion["byteLength"]!).IsEqualTo(1);
        await Assert.That(entryRegion.ContainsKey("startLine")).IsFalse();
    }

    [Test]
    public async Task Json_CarriesOffsetAndLength() {
        var json = JsonNode.Parse(ConversionReport.Json(Answer()))!;
        var fact = json["conversions"]!.AsArray().Single()!.AsObject();
        await Assert.That((string)fact["file"]!).IsEqualTo("a.o");
        await Assert.That((long)fact["offset"]!).IsEqualTo(16);
        await Assert.That((long)fact["length"]!).IsEqualTo(4);
        await Assert.That(fact.ContainsKey("line")).IsFalse();
        var entry = json["coverage"]!["entries"]!.AsArray().Single()!.AsObject();
        await Assert.That((string)entry["file"]!).IsEqualTo("a.o");
        await Assert.That((long)entry["offset"]!).IsEqualTo(24);
        await Assert.That((long)entry["length"]!).IsEqualTo(1);
        await Assert.That(entry.ContainsKey("line")).IsFalse();
    }
}
