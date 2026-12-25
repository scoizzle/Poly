namespace Poly.Extensions.X86_64;

/// <summary>The stable reason codes and constructs of the x86_64 coverage ledger.</summary>
internal static class X86Reason {
    public const string NotElf = "x86-not-elf";
    public const string UnsupportedElf = "x86-unsupported-elf";
    public const string Dynamic = "x86-dynamic";
    public const string Relocations = "x86-relocations";
    public const string NoSymbols = "x86-no-symbols";
    public const string UncoveredBytes = "x86-uncovered-bytes";
    public const string UnsupportedMnemonic = "x86-unsupported-mnemonic";
    public const string UnsupportedOpcode = "x86-unsupported-opcode";
    public const string UndecodableByte = "x86-undecodable-byte";

    public const string Document = "document";
    public const string FunctionSymbols = "function symbols";
    public const string Uncovered = "executable bytes";
    public const string DynamicLinking = "dynamic linking";
    public const string Relocation = "relocation";
    public const string Opcode = "opcode";
    public const string Byte = "byte";
}
