using Poly.Extensions.Ingestion;
using Poly.Extensions.X86_64;

namespace Poly.Tests.X86_64;

public class X86FrontEndTests {
    private static readonly X86_64PackageFrontEnd FrontEnd = new();

    private static SourcePackageRequest Request(params (string Path, byte[] Bytes)[] documents) {
        var root = HostingTemp();
        foreach (var (path, bytes) in documents)
            File.WriteAllBytes(Path.Combine(root, path), bytes);
        return new SourcePackageRequest("fixture", root, documents.Select(static document => document.Path),
            options: new Dictionary<string, string> { ["IncludeExplicit"] = "true" });
    }

    private static string HostingTemp() {
        var path = Path.Combine(Path.GetTempPath(), "poly-x86-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    [Test]
    public async Task Fixture_FactsCoverAllSixWidthCategoriesAndLedgerNamesTheUnsupportedInstruction() {
        var request = new SourcePackageRequest("fixture.elf", X86Fixtures.Directory, ["fixture.elf"],
            options: new Dictionary<string, string> { ["IncludeExplicit"] = "true" });

        var result = FrontEnd.Ingest(request);

        await Assert.That(result.Package.Language).IsEqualTo("x86_64");
        await Assert.That(result.Producer).StartsWith("x86_64-poly@");
        await Assert.That(result.Package.Documents.Single().Sha256.Length).IsEqualTo(64);
        await Assert.That(result.Conversions.Select(static fact => fact.Category!).Distinct().Order(StringComparer.Ordinal).ToArray())
            .IsEquivalentTo(new[] {
                "x86.accumulator-widen", "x86.address-size-truncation", "x86.partial-register-write",
                "x86.sign-extend", "x86.truncate", "x86.zero-extend",
            });
        await Assert.That(result.Conversions.All(static fact => fact.Span is SourceRange && fact.Language == "x86_64")).IsTrue();

        var partial = result.Conversions.Single(fact => fact.Category == "x86.partial-register-write" && fact.Member == "x86_extra_ops" && fact.SourceType == "r8");
        await Assert.That((partial.SourceType, partial.TargetType, partial.IsImplicit, partial.Site, partial.Member))
            .IsEqualTo(("r8", "r64", true, "x86.partial-register-write", "x86_extra_ops"));
        await Assert.That((partial.Kind, partial.Traits)).IsEqualTo((Poly.Interpretation.Analysis.Semantics.ConversionKind.Numeric,
            Poly.Interpretation.Analysis.Semantics.ConversionTraits.Lossy));
        var range = (SourceRange)partial.Span;
        await Assert.That((range.Document, range.Offset, range.Length)).IsEqualTo(("fixture.elf", 4396L, 3L));

        var truncate = result.Conversions.Single(fact => fact.Category == "x86.truncate");
        await Assert.That((truncate.SourceType, truncate.TargetType, truncate.IsImplicit, truncate.Site))
            .IsEqualTo(("r64", "r32", false, "x86.instruction"));
        await Assert.That(truncate.Traits).IsEqualTo(Poly.Interpretation.Analysis.Semantics.ConversionTraits.Lossy);
        var address = result.Conversions.Single(fact => fact.Category == "x86.address-size-truncation");
        await Assert.That((address.SourceType, address.TargetType, address.IsImplicit, address.Site))
            .IsEqualTo(("r64", "r32", true, "x86.address"));
        var sign = result.Conversions.Where(static fact => fact.Category == "x86.sign-extend").ToList();
        await Assert.That(sign.Any(static fact => fact.SourceType == "i32" && fact.TargetType == "r64" && !fact.IsImplicit)).IsTrue();
        await Assert.That(sign.Any(static fact => fact.SourceType == "i16" && fact.TargetType == "r32" && !fact.IsImplicit)).IsTrue();
        await Assert.That(result.Conversions.Any(static fact => fact.Category == "x86.accumulator-widen" && fact.SourceType == "a64" && fact.TargetType == "a128")).IsTrue();

        var entry = result.Coverage.Entries.Single(static entry => entry.Code == "x86-unsupported-mnemonic");
        await Assert.That((entry.Kind, entry.Construct, entry.Member)).IsEqualTo(
            (CoverageEntryKind.ConstructNotWalked, "cpuid", "x86_extra_ops"));
        var entryRange = (SourceRange)entry.Span!;
        await Assert.That((entryRange.Document, entryRange.Offset, entryRange.Length)).IsEqualTo(("fixture.elf", 4404L, 2L));
        await Assert.That(result.Coverage.Entries.Count(static entry => entry.Code == "x86-uncovered-bytes")).IsEqualTo(9);
        await Assert.That(result.Coverage.Entries.Count(static entry => entry.Code == "x86-unsupported-opcode")).IsEqualTo(2);
        await Assert.That((result.Totals.Members, result.Totals.MembersCovered)).IsEqualTo((10, 7));
        await Assert.That(result.Coverage.IsComplete).IsFalse();
    }

    [Test]
    public async Task SegmentControlAndDebugRegisters_AreUnsupportedOpcodesNotFacts() {
        byte[] code = [0x66, 0x8E, 0xD8, 0x0F, 0x22, 0xC0, 0x0F, 0x23, 0xC0];
        var bytes = X86Fixtures.Elf(code, [new("f", 0, code.Length)]);

        var result = FrontEnd.Ingest(Request(("regs.elf", bytes)));

        await Assert.That(result.Conversions).IsEmpty();
        var entries = result.Coverage.Entries;
        await Assert.That(entries.Count).IsEqualTo(3);
        await Assert.That(entries.All(static entry => entry.Code == "x86-unsupported-opcode"
            && entry.Kind == CoverageEntryKind.ConstructNotWalked && entry.Member == "f")).IsTrue();
        await Assert.That(entries.Select(static entry => ((SourceRange)entry.Span!).Offset).ToArray())
            .IsEquivalentTo(new[] { 0x100L, 0x103L, 0x106L });
        await Assert.That(result.Coverage.IsComplete).IsFalse();
    }

    [Test]
    public async Task ExecutableBytesOutsideSizedFunctionSymbols_AreLedgerEntries() {
        byte[] code = [0xC3, 0x0F, 0x22, 0xC0, 0xC3];
        var bytes = X86Fixtures.Elf(code, [new("f", 0, 1), new("g", 1, 0)]);

        var result = FrontEnd.Ingest(Request(("gap.elf", bytes)));

        await Assert.That(result.Conversions).IsEmpty();
        var entry = result.Coverage.Entries.Single();
        await Assert.That((entry.Kind, entry.Code, entry.Construct)).IsEqualTo(
            (CoverageEntryKind.ConstructNotWalked, "x86-uncovered-bytes", "function symbols"));
        await Assert.That(entry.Member is null).IsTrue();
        var range = (SourceRange)entry.Span!;
        await Assert.That((range.Document, range.Offset, range.Length)).IsEqualTo(("gap.elf", 0x101L, 4L));
        await Assert.That(result.Coverage.IsComplete).IsFalse();
    }

    [Test]
    public async Task DivisionAndFarReturn_AreUnsupportedNotSilentlyCovered() {
        byte[] code = [0xF7, 0xF1, 0xF7, 0xF9, 0xCB];
        var bytes = X86Fixtures.Elf(code, [new("f", 0, code.Length)]);

        var result = FrontEnd.Ingest(Request(("div.elf", bytes)));

        await Assert.That(result.Conversions).IsEmpty();
        var entries = result.Coverage.Entries;
        await Assert.That(entries.Count).IsEqualTo(3);
        await Assert.That(entries.Select(static entry => entry.Code).ToArray()).IsEquivalentTo(new[] {
            "x86-unsupported-opcode", "x86-unsupported-opcode", "x86-unsupported-mnemonic",
        });
        await Assert.That(entries.Select(static entry => ((SourceRange)entry.Span!).Offset).ToArray())
            .IsEquivalentTo(new[] { 0x100L, 0x102L, 0x104L });
        await Assert.That(result.Coverage.IsComplete).IsFalse();
    }

    [Test]
    public async Task LeaInto16BitRegister_ReportsExplicitTruncationAndCategory() {
        byte[] code = [0x66, 0x8D, 0x04, 0x18];
        var bytes = X86Fixtures.Elf(code, [new("f", 0, code.Length)]);

        var result = FrontEnd.Ingest(Request(("lea16.elf", bytes)));

        var truncate = result.Conversions.Single(static fact => fact.Category == "x86.truncate");
        await Assert.That((truncate.SourceType, truncate.TargetType, truncate.IsImplicit, truncate.Site))
            .IsEqualTo(("r64", "r16", false, "x86.instruction"));
        await Assert.That(truncate.Traits).IsEqualTo(Poly.Interpretation.Analysis.Semantics.ConversionTraits.Lossy);
        await Assert.That(result.Conversions.Any(static fact => fact.Category == "x86.partial-register-write"
            && fact.SourceType == "r16" && fact.TargetType == "r64")).IsTrue();
    }

    [Test]
    public async Task AddressSize32WithoutBaseOrIndex_ReportsAddressTruncation() {
        byte[] code = [0x67, 0x8B, 0x04, 0x25, 0x00, 0x00, 0x00, 0x00];
        var bytes = X86Fixtures.Elf(code, [new("f", 0, code.Length)]);

        var result = FrontEnd.Ingest(Request(("addr32.elf", bytes)));

        var address = result.Conversions.Single(static fact => fact.Category == "x86.address-size-truncation");
        await Assert.That((address.SourceType, address.TargetType, address.IsImplicit, address.Site))
            .IsEqualTo(("r64", "r32", true, "x86.address"));
        await Assert.That(address.Traits).IsEqualTo(Poly.Interpretation.Analysis.Semantics.ConversionTraits.Lossy);
    }

    [Test]
    public async Task IncludeExplicit_DefaultsFalse_AndControlsWrittenExtensionAndTruncationFacts() {
        var directory = X86Fixtures.Directory;
        var plain = FrontEnd.Ingest(new SourcePackageRequest("fixture.elf", directory, ["fixture.elf"]));
        var explicitIncluded = FrontEnd.Ingest(new SourcePackageRequest("fixture.elf", directory, ["fixture.elf"],
            options: new Dictionary<string, string> { ["IncludeExplicit"] = "true" }));

        await Assert.That(plain.Conversions.Any(static fact => !fact.IsImplicit)).IsFalse();
        await Assert.That(explicitIncluded.Conversions.Any(static fact => !fact.IsImplicit)).IsTrue();
        await Assert.That(plain.Conversions.Count).IsLessThan(explicitIncluded.Conversions.Count);
        await Assert.That(plain.Conversions.All(static fact => fact.IsImplicit)).IsTrue();
        foreach (var fact in explicitIncluded.Conversions.Where(static fact => !fact.IsImplicit))
            await Assert.That(fact.Site).IsEqualTo("x86.instruction");
    }

    [Test]
    public async Task NonElf_AndUnsupportedElf_AreDocumentNotRead() {
        var notElf = X86Fixtures.Elf([]);
        var unsupported = (byte[])X86Fixtures.Elf([0x90]).Clone();
        unsupported[18] = 3; // EM_386
        var request = Request(("text.bin", "not an elf"u8.ToArray()), ("x86.elf", notElf), ("wrong.elf", unsupported));

        var result = FrontEnd.Ingest(request);

        await Assert.That(result.Package.Documents.Single().Path).IsEqualTo("x86.elf");
        var entries = result.Coverage.Entries;
        await Assert.That(entries.Single(entry => entry.Document == "text.bin").Code).IsEqualTo("x86-not-elf");
        await Assert.That(entries.Single(entry => entry.Document == "text.bin").Kind).IsEqualTo(CoverageEntryKind.DocumentNotRead);
        await Assert.That(entries.Single(entry => entry.Document == "wrong.elf").Code).IsEqualTo("x86-unsupported-elf");
        await Assert.That(entries.Any(entry => entry.Document == "x86.elf" && entry.Code == "x86-no-symbols")).IsTrue();
        await Assert.That((result.Totals.Documents, result.Totals.DocumentsRead)).IsEqualTo((3, 1));
    }

    [Test]
    public async Task MissingDocument_IsDocumentNotReadWithNotFound() {
        var request = new SourcePackageRequest("fixture", HostingTemp(), ["missing.elf"]);

        var result = FrontEnd.Ingest(request);

        var entry = result.Coverage.Entries.Single();
        await Assert.That((entry.Kind, entry.Code, entry.Document)).IsEqualTo((CoverageEntryKind.DocumentNotRead, "not-found", "missing.elf"));
        await Assert.That(result.Package.Documents).IsEmpty();
    }

    [Test]
    public async Task StrippedElf_IsReadButHasNoSymbolsEntryWithByteRange() {
        var bytes = X86Fixtures.Elf([0x90, 0x90, 0x90], symbols: []);

        var result = FrontEnd.Ingest(Request(("stripped.elf", bytes)));

        await Assert.That(result.Package.Documents.Count).IsEqualTo(1);
        await Assert.That(result.Conversions).IsEmpty();
        var entry = result.Coverage.Entries.Single(static entry => entry.Code == "x86-no-symbols");
        await Assert.That((entry.Kind, entry.Code, entry.Span is SourceRange)).IsEqualTo((CoverageEntryKind.ConstructNotWalked, "x86-no-symbols", true));
        await Assert.That((result.Totals.Members, result.Totals.MembersCovered)).IsEqualTo((0, 0));
    }

    [Test]
    public async Task UnsupportedMnemonic_UnsupportedOpcode_AndUndecodableBytes_AreLedgerEntriesAtTheirOffsets() {
        // nop; cpuid; ip-relative mov (unsupported opcode); 0x06 0x07 invalid in 64-bit mode.
        byte[] code = [0x90, 0x0f, 0xa2, 0x48, 0x8b, 0x05, 0x00, 0x00, 0x00, 0x00, 0x06, 0x07];
        var bytes = X86Fixtures.Elf(code, [new("f", 0, code.Length)]);

        var result = FrontEnd.Ingest(Request(("code.elf", bytes)));

        var entries = result.Coverage.Entries;
        var mnemonic = entries.Single(static entry => entry.Code == "x86-unsupported-mnemonic");
        await Assert.That((mnemonic.Construct, ((SourceRange)mnemonic.Span!).Offset, ((SourceRange)mnemonic.Span!).Length))
            .IsEqualTo(("cpuid", 0x101L, 2L));
        var opcode = entries.Single(static entry => entry.Code == "x86-unsupported-opcode");
        await Assert.That((opcode.Construct, ((SourceRange)opcode.Span!).Offset, ((SourceRange)opcode.Span!).Length))
            .IsEqualTo(("Mov_r64_rm64", 0x103L, 7L));
        var bad = entries.Where(static entry => entry.Code == "x86-undecodable-byte").OrderBy(static entry => ((SourceRange)entry.Span!).Offset).ToList();
        await Assert.That(bad.Select(static entry => ((SourceRange)entry.Span!).Offset).SequenceEqual([0x10AL, 0x10BL])).IsTrue();
        await Assert.That(bad.All(static entry => ((SourceRange)entry.Span!).Length == 1 && entry.Member == "f")).IsTrue();
        await Assert.That(result.Conversions).IsEmpty();
    }

    [Test]
    public async Task RelocationsAndDynamicLinking_AreExplicitLedgerEntries() {
        var relocatable = X86Fixtures.Elf([0x90], relocations: true, type: 1);
        var dynamic = X86Fixtures.Elf([0x90], dynamicSection: true, type: 3);

        var result = FrontEnd.Ingest(Request(("obj.o", relocatable), ("pie.elf", dynamic)));

        var relocations = result.Coverage.Entries.Single(static entry => entry.Code == "x86-relocations");
        await Assert.That((relocations.Construct, ((SourceRange)relocations.Span!).Length)).IsEqualTo(("relocation", 24L));
        var dynamicEntry = result.Coverage.Entries.Single(static entry => entry.Code == "x86-dynamic");
        await Assert.That((dynamicEntry.Construct, ((SourceRange)dynamicEntry.Span!).Length)).IsEqualTo(("dynamic linking", 16L));
        await Assert.That(result.Package.Documents.Count).IsEqualTo(2);
    }


    [Test]
    public async Task AccumulatorSignExtensions_AlsoReportTheirRegisterWrites() {
        // cbw (66 98); cwde (98); cwd (66 99); cdq (99); cdqe (48 98); cqo (48 99); ret (c3)
        byte[] code = [0x66, 0x98, 0x98, 0x66, 0x99, 0x99, 0x48, 0x98, 0x48, 0x99, 0xc3];
        var bytes = X86Fixtures.Elf(code, [new("f", 0, code.Length)]);

        var facts = FrontEnd.Ingest(Request(("acc.elf", bytes))).Conversions;

        await Assert.That(facts.Count(static fact => fact.Category == "x86.accumulator-widen")).IsEqualTo(6);
        var zero = facts.Where(static fact => fact.Category == "x86.zero-extend")
            .Select(static fact => (((SourceRange)fact.Span).Offset, fact.SourceType, fact.TargetType)).OrderBy(static item => item.Offset).ToArray();
        await Assert.That(zero.SequenceEqual(new[] {
            (0x102L, "r32", "r64"), (0x105L, "r32", "r64"),
        })).IsTrue();
        var partial = facts.Where(static fact => fact.Category == "x86.partial-register-write")
            .Select(static fact => (((SourceRange)fact.Span).Offset, fact.SourceType, fact.TargetType)).OrderBy(static item => item.Offset).ToArray();
        await Assert.That(partial.SequenceEqual(new[] {
            (0x100L, "r16", "r64"), (0x103L, "r16", "r64"),
        })).IsTrue();
    }

    [Test]
    public async Task OverlappingSymbolAliases_DecodeBytesOnce() {
        byte[] code = [0x89, 0xC8, 0x90, 0xC3];
        var bytes = X86Fixtures.Elf(code, [new("f", 0, 4), new("alias", 0, 2), new("longer", 0, 3)]);

        var result = FrontEnd.Ingest(Request(("overlap.elf", bytes)));

        await Assert.That(result.Conversions.Count(static fact => fact.SourceType == "r32" && fact.TargetType == "r64"
            && fact.IsImplicit)).IsEqualTo(1);
        await Assert.That(result.Coverage.IsComplete).IsTrue();
    }

    [Test]
    public async Task UnknownOrInvalidOption_IsARequestArgumentException() {
        var directory = X86Fixtures.Directory;
        foreach (var options in (Dictionary<string, string>[])[
            new() { ["Bogus"] = "1" },
            new() { ["IncludeExplicit"] = "maybe" },
        ]) {
            var request = new SourcePackageRequest("fixture.elf", directory, ["fixture.elf"], options: options);
            ArgumentException? caught = null;
            try {
                FrontEnd.Ingest(request);
            }
            catch (ArgumentException exception) {
                caught = exception;
            }
            await Assert.That(caught).IsNotNull();
            await Assert.That(caught!.ParamName).IsEqualTo("request");
        }
    }
}
