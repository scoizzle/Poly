using System.Buffers.Binary;
using System.Text;

using Poly.Extensions.Ingestion;

namespace Poly.Extensions.X86_64;

internal sealed record ElfSection(
    int Index, uint Type, ulong Flags, ulong Address, long Offset, long Size, uint Link, ulong EntSize) {
    public bool IsExecutable => (Flags & 0x4) != 0 && Type != 8;
}

internal sealed record ElfFunction(string Name, long Offset, long Length, ulong Address, int Section);

/// <summary>What an ELF64 little-endian x86-64 SysV document gives the front end: its executable function symbols, and the
/// things that keep it from being fully covered.</summary>
internal sealed record ElfImage(
    IReadOnlyList<ElfFunction> Functions,
    IReadOnlyList<CoverageLedgerEntry> Entries);

internal static class Elf64Reader {
    private const int SectionHeaderSize = 64;
    private const int SymbolSize = 24;
    private const int ProgramHeaderSize = 56;
    private const uint ShtSymtab = 2;
    private const uint ShtRela = 4;
    private const uint ShtDynamic = 6;
    private const uint ShtNobits = 8;
    private const uint ShtRel = 9;
    private const uint ShtDynsym = 11;
    private const uint PtDynamic = 2;
    private const ushort EtRel = 1;
    private const ushort EtDyn = 3;
    private const ushort SttFunc = 2;

    /// <summary>Reads one document. A null image means it was not read; <paramref name="failureCode"/> says why.</summary>
    public static ElfImage? Read(byte[] bytes, string document, out string? failureCode) {
        failureCode = null;
        if (bytes.Length < 16 || bytes[0] != 0x7f || bytes[1] != (byte)'E' || bytes[2] != (byte)'L' || bytes[3] != (byte)'F') {
            failureCode = X86Reason.NotElf;
            return null;
        }
        if (bytes.Length < 64 || bytes[4] != 2 || bytes[5] != 1 || bytes[6] != 1) {
            failureCode = X86Reason.UnsupportedElf;
            return null;
        }
        var type = U16(bytes, 16);
        var machine = U16(bytes, 18);
        var version = U32(bytes, 20);
        var phoff = U64(bytes, 32);
        var shoff = U64(bytes, 40);
        var phentsize = U16(bytes, 54);
        var phnum = U16(bytes, 56);
        var shentsize = U16(bytes, 58);
        var shnum = U16(bytes, 60);
        if (machine != 62 || version != 1 || type is not (EtRel or 2 or EtDyn)) {
            failureCode = X86Reason.UnsupportedElf;
            return null;
        }
        if (shnum > 0 && (shentsize < SectionHeaderSize || !InRange(shoff, (ulong)shnum * shentsize, bytes.Length))
            || phnum > 0 && (phentsize < ProgramHeaderSize || !InRange(phoff, (ulong)phnum * phentsize, bytes.Length))) {
            failureCode = X86Reason.UnsupportedElf;
            return null;
        }

        var entries = new List<CoverageLedgerEntry>();
        var sections = new List<ElfSection>();
        for (var i = 0; i < shnum; i++) {
            var at = (int)shoff + i * shentsize;
            var sectionType = U32(bytes, at + 4);
            var flags = U64(bytes, at + 8);
            var address = U64(bytes, at + 16);
            var offset = U64(bytes, at + 24);
            var size = U64(bytes, at + 32);
            var link = U32(bytes, at + 40);
            var entSize = U64(bytes, at + 56);
            if (sectionType != ShtNobits && !InRange(offset, size, bytes.Length)) {
                failureCode = X86Reason.UnsupportedElf;
                return null;
            }
            sections.Add(new ElfSection(i, sectionType, flags, address, (long)offset, (long)size, link, entSize));
        }

        var isRelocatable = type == EtRel;
        var dynamic = type == EtDyn;
        for (var i = 0; i < phnum; i++) {
            var at = (int)phoff + i * phentsize;
            if (U32(bytes, at) == PtDynamic) {
                dynamic = true;
                break;
            }
        }
        if (sections.Any(static section => section.Type == ShtDynamic))
            dynamic = true;
        if (dynamic) {
            var (offset, length) = DynamicRange(bytes, sections, phoff, phentsize, phnum);
            entries.Add(new(CoverageEntryKind.ConstructNotWalked, X86Reason.DynamicLinking, X86Reason.Dynamic, document,
                new SourceRange(document, offset, length)));
        }
        foreach (var section in sections.Where(static section => section.Type is ShtRel or ShtRela)) {
            entries.Add(new(CoverageEntryKind.ConstructNotWalked, X86Reason.Relocation, X86Reason.Relocations, document,
                new SourceRange(document, section.Offset, section.Size)));
        }

        var functions = new List<ElfFunction>();
        foreach (var table in sections.Where(static section => section.Type is ShtSymtab or ShtDynsym)) {
            if (table.Link >= sections.Count || table.Size <= 0)
                continue;
            var strings = sections[(int)table.Link];
            var entrySize = table.EntSize is >= (ulong)SymbolSize and <= 0x1000 ? (int)table.EntSize : SymbolSize;
            for (long at = 0; at + SymbolSize <= table.Size; at += entrySize) {
                var position = (int)(table.Offset + at);
                var nameIndex = U32(bytes, position);
                var info = bytes[position + 4];
                var sectionIndex = U16(bytes, position + 6);
                if ((info & 0xf) != SttFunc || sectionIndex >= sections.Count)
                    continue;
                var section = sections[sectionIndex];
                if (!section.IsExecutable)
                    continue;
                var value = U64(bytes, position + 8);
                var size = U64(bytes, position + 16);
                if (size == 0 || size > long.MaxValue)
                    continue;
                long relative;
                if (isRelocatable)
                    relative = (long)value;
                else if (value >= section.Address && value - section.Address < (ulong)section.Size)
                    relative = (long)(value - section.Address);
                else
                    continue;
                if (relative < 0 || relative >= section.Size)
                    continue;
                var length = Math.Min((long)size, section.Size - relative);
                if (length <= 0)
                    continue;
                var offset = section.Offset + relative;
                if (offset < 0 || offset + length > bytes.Length)
                    continue;
                var name = NameOf(bytes, strings, nameIndex);
                if (name.Length == 0)
                    name = $"sub_{offset:x}";
                functions.Add(new ElfFunction(name, offset, length, value, section.Index));
            }
        }

        var unique = functions
            .GroupBy(static function => function.Offset)
            .Select(static group => group.OrderByDescending(static function => function.Length)
                .ThenBy(static function => function.Name, StringComparer.Ordinal).First())
            .OrderBy(static function => function.Offset).ThenBy(static function => function.Name, StringComparer.Ordinal)
            .ToList();
        var executableSections = sections.Where(static section => section.IsExecutable).ToList();
        if (unique.Count == 0) {
            var nonEmpty = executableSections.Where(static section => section.Size > 0).ToList();
            if (nonEmpty.Count == 0)
                entries.Add(new(CoverageEntryKind.ConstructNotWalked, X86Reason.FunctionSymbols, X86Reason.NoSymbols, document,
                    new SourceRange(document, 0, bytes.LongLength)));
            else
                foreach (var section in nonEmpty)
                    entries.Add(new(CoverageEntryKind.ConstructNotWalked, X86Reason.FunctionSymbols, X86Reason.NoSymbols, document,
                        new SourceRange(document, section.Offset, section.Size)));
        }
        else {
            foreach (var section in executableSections) {
                var cursor = 0L;
                foreach (var function in unique.Where(function => function.Section == section.Index)
                    .OrderBy(static function => function.Offset).ThenBy(static function => function.Length)) {
                    var start = function.Offset - section.Offset;
                    var end = start + function.Length;
                    if (start > cursor)
                        entries.Add(new(CoverageEntryKind.ConstructNotWalked, X86Reason.FunctionSymbols, X86Reason.UncoveredBytes,
                            document, new SourceRange(document, section.Offset + cursor, start - cursor)));
                    if (end > cursor)
                        cursor = end;
                }
                if (cursor < section.Size)
                    entries.Add(new(CoverageEntryKind.ConstructNotWalked, X86Reason.FunctionSymbols, X86Reason.UncoveredBytes,
                        document, new SourceRange(document, section.Offset + cursor, section.Size - cursor)));
            }
        }
        return new ElfImage(unique, entries);
    }

    private static (long Offset, long Length) DynamicRange(byte[] bytes, List<ElfSection> sections, ulong phoff, int phentsize, int phnum) {
        if (sections.FirstOrDefault(static section => section.Type == ShtDynamic) is { } dynamic)
            return (dynamic.Offset, dynamic.Size);
        if (phnum > 0)
            return ((long)phoff, (long)phnum * phentsize);
        return (0, bytes.LongLength);
    }

    private static string NameOf(byte[] bytes, ElfSection strings, uint index) {
        if (index >= strings.Size || strings.Offset < 0)
            return "";
        var start = checked((int)(strings.Offset + index));
        var end = (int)Math.Min(bytes.Length, strings.Offset + strings.Size);
        var at = start;
        while (at < end && bytes[at] != 0)
            at++;
        return Encoding.UTF8.GetString(bytes, start, at - start);
    }

    private static bool InRange(ulong offset, ulong size, long length) =>
        offset <= (ulong)length && size <= (ulong)length - offset;

    private static ushort U16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2));
    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
    private static ulong U64(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset, 8));
}
