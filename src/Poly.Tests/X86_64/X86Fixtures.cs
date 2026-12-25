using System.Buffers.Binary;
using System.Text;

using Poly.Extensions.Ingestion;

namespace Poly.Tests.X86_64;

/// <summary>A tiny hand-built ELF64 little-endian x86-64 SysV file for the edge cases the checked-in fixture does not have.</summary>
internal static class X86Fixtures {
    internal sealed record FunctionSymbol(string Name, int Offset, int Length);

    public static string Directory => Path.Combine(AppContext.BaseDirectory, "X86_64", "Fixtures");

    public static string PathOf(string name) => Path.Combine(Directory, name);

    public static byte[] Fixture() => File.ReadAllBytes(PathOf("fixture.elf"));

    public static byte[] Elf(
        byte[] code, IReadOnlyList<FunctionSymbol>? symbols = null, ushort type = 2,
        bool relocations = false, bool dynamicSection = false, ulong textAddress = 0x401000) {
        symbols ??= [new("f", 0, code.Length)];
        const int headerSize = 64;
        var sections = new List<(string Name, uint Type, ulong Flags, ulong Address, byte[] Data, uint Link, ulong EntSize)>();
        sections.Add((".text", 1, 0x6, type == 1 ? 0 : textAddress, code, 0, 0));
        var strtabIndex = 0;
        if (symbols.Count > 0) {
            var strings = new List<byte> { 0 };
            var names = new Dictionary<string, uint>(StringComparer.Ordinal);
            var symtab = new byte[(symbols.Count + 1) * 24];
            for (var i = 0; i < symbols.Count; i++) {
                var symbol = symbols[i];
                if (!names.TryGetValue(symbol.Name, out var nameOffset)) {
                    nameOffset = (uint)strings.Count;
                    strings.AddRange(Encoding.UTF8.GetBytes(symbol.Name));
                    strings.Add(0);
                    names[symbol.Name] = nameOffset;
                }
                var at = (i + 1) * 24;
                BinaryPrimitives.WriteUInt32LittleEndian(symtab.AsSpan(at), nameOffset);
                symtab[at + 4] = 0x12; // GLOBAL FUNC
                symtab[at + 5] = 0;
                BinaryPrimitives.WriteUInt16LittleEndian(symtab.AsSpan(at + 6), 1);
                BinaryPrimitives.WriteUInt64LittleEndian(symtab.AsSpan(at + 8), type == 1 ? (ulong)symbol.Offset : textAddress + (ulong)symbol.Offset);
                BinaryPrimitives.WriteUInt64LittleEndian(symtab.AsSpan(at + 16), (ulong)symbol.Length);
            }
            strtabIndex = sections.Count + 2;
            sections.Add((".symtab", 2, 0, 0, symtab, (uint)strtabIndex, 24));
            sections.Add((".strtab", 3, 0, 0, [.. strings], 0, 0));
        }
        if (relocations)
            sections.Add((".rela.text", 4, 0, 0, new byte[24], 0, 24));
        if (dynamicSection)
            sections.Add((".dynamic", 6, 0, 0, new byte[16], 0, 16));
        var shstrtabDataIndex = sections.Count + 1;
        var shstrtab = new List<byte> { 0 };
        var shnames = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var section in sections) {
            if (shnames.ContainsKey(section.Name))
                continue;
            shnames[section.Name] = (uint)shstrtab.Count;
            shstrtab.AddRange(Encoding.UTF8.GetBytes(section.Name));
            shstrtab.Add(0);
        }
        var shstrNameOffset = (uint)shstrtab.Count;
        shstrtab.AddRange(".shstrtab"u8.ToArray());
        shstrtab.Add(0);
        sections.Add((".shstrtab", 3, 0, 0, [.. shstrtab], 0, 0));

        var count = sections.Count + 1;
        var offsets = new long[count];
        var cursor = 0x100L;
        for (var i = 0; i < sections.Count; i++) {
            cursor = (cursor + 7) & ~7L;
            offsets[i + 1] = cursor;
            cursor += sections[i].Data.Length;
        }
        var shoff = (cursor + 7) & ~7L;
        var total = (int)(shoff + count * 64L);
        var bytes = new byte[total];
        "ELF"u8.CopyTo(bytes.AsSpan(1));
        bytes[0] = 0x7f;
        bytes[4] = 2; // ELFCLASS64
        bytes[5] = 1; // little endian
        bytes[6] = 1; // version
        WriteU16(bytes, 16, type);
        WriteU16(bytes, 18, 62); // EM_X86_64
        WriteU32(bytes, 20, 1);
        WriteU64(bytes, 40, (ulong)shoff);
        WriteU16(bytes, 52, headerSize);
        WriteU16(bytes, 54, 56);
        WriteU16(bytes, 56, 0);
        WriteU16(bytes, 58, 64);
        WriteU16(bytes, 60, (ushort)count);
        WriteU16(bytes, 62, (ushort)(sections.Count));
        for (var i = 0; i < sections.Count; i++) {
            var section = sections[i];
            section.Data.AsSpan().CopyTo(bytes.AsSpan((int)offsets[i + 1]));
            var header = (int)(shoff + (i + 1) * 64L);
            WriteU32(bytes, header, shnames.TryGetValue(section.Name, out var name) ? name : 0);
            WriteU32(bytes, header + 4, section.Type);
            WriteU64(bytes, header + 8, section.Flags);
            WriteU64(bytes, header + 16, section.Address);
            WriteU64(bytes, header + 24, (ulong)offsets[i + 1]);
            WriteU64(bytes, header + 32, (ulong)section.Data.Length);
            WriteU32(bytes, header + 40, section.Link);
            WriteU32(bytes, header + 44, 0);
            WriteU64(bytes, header + 48, 1);
            WriteU64(bytes, header + 56, section.EntSize);
        }
        // The null section's name is zero and the shstrtab index is the last section.
        WriteU32(bytes, (int)(shoff + 0 * 64L), 0);
        // fix shstrtab section header's name: it was written above as zero because it was added after dictionary? no, it was added.
        _ = shstrNameOffset;
        return bytes;
    }

    public static SourcePackageRequest Request(string root, params string[] documents) =>
        new("fixture", root, documents, options: new Dictionary<string, string> { ["IncludeExplicit"] = "true" });

    private static void WriteU16(byte[] bytes, int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at), value);
    private static void WriteU32(byte[] bytes, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), value);
    private static void WriteU64(byte[] bytes, int at, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(at), value);
}
