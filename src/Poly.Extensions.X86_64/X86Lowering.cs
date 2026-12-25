using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.Ingestion;
using Poly.Introspection;

namespace Poly.Extensions.X86_64;

internal sealed record X86DecodedFunction(string Document, ElfFunction Function, IReadOnlyList<X86Instruction> Instructions);

internal sealed record X86Lowered(
    X86ModuleNode Root,
    IReadOnlyList<(Node Node, ITypeDefinition Type)> Types,
    IReadOnlyDictionary<(NodeId Node, bool IsImplicit), ConversionSite> Sites);

/// <summary>
/// Lowers the decoded width-conversion subset to an internal analysis-only Poly.AbstractSyntax tree. Every implicit
/// width effect becomes an Assignment and every explicit extension/truncation becomes a TypeCast; the shared
/// ConversionMetadataAnalyzer then records the conversions from the types the binder stamps.
/// </summary>
internal static class X86Lowering {
    private static readonly X86TypeSystem Types = X86TypeSystem.Shared;

    public static X86Lowered Lower(IReadOnlyList<X86DecodedFunction> functions) {
        var lowered = new Builder();
        var nodes = new List<X86FunctionNode>();
        foreach (var function in functions) {
            var statements = new List<Node>();
            foreach (var instruction in function.Instructions)
                lowered.Lower(statements, function.Document, function.Function.Name, instruction);
            nodes.Add(new X86FunctionNode(function.Function.Name, new Block(statements)));
        }
        return new X86Lowered(new X86ModuleNode(nodes), lowered.TypeEntries, lowered.Sites);
    }

    private sealed class Builder {
        public List<(Node Node, ITypeDefinition Type)> TypeEntries { get; } = [];
        public Dictionary<(NodeId Node, bool IsImplicit), ConversionSite> Sites { get; } = [];

        public void Lower(List<Node> statements, string document, string member, X86Instruction instruction) {
            var range = new SourceRange(document, instruction.Offset, instruction.Length);
            var ops = instruction.Operands;
            foreach (var operand in ops) {
                if (operand.IsMemory && operand.Memory!.AddressBits == 32)
                    // A 32-bit effective address is truncated from the 64-bit address space and zero-extended.
                    Implicit(statements, range, member, X86Sites.Address,
                        "r64", "r32");
            }
            switch (instruction.Mnemonic) {
                case X86Mnemonic.Mov:
                    if (ops is [var destination, ..] && destination.IsRegister)
                        RegisterWrite(statements, range, member, destination.Register!);
                    break;
                case X86Mnemonic.Movzx:
                    if (ops is [var zeroDest, var zeroSource] && zeroDest.IsRegister) {
                        var sourceType = zeroSource.WidthBits == 8 ? "r8" : "r16";
                        Explicit(statements, range, member, X86Sites.Instruction,
                            sourceType, RegisterType(zeroDest.Register!.Bits),
                            sourceType, zeroDest.Register!.Name);
                        RegisterWrite(statements, range, member, zeroDest.Register!);
                    }
                    break;
                case X86Mnemonic.Movsx:
                    if (ops is [var signedDest, var signedSource] && signedDest.IsRegister) {
                        var sourceType = signedSource.WidthBits == 8 ? "i8" : "i16";
                        Explicit(statements, range, member, X86Sites.Instruction,
                            sourceType, RegisterType(signedDest.Register!.Bits),
                            sourceType, signedDest.Register!.Name);
                        RegisterWrite(statements, range, member, signedDest.Register!);
                    }
                    break;
                case X86Mnemonic.Movsxd:
                    if (ops is [var extendedDest, _] && extendedDest.IsRegister) {
                        Explicit(statements, range, member, X86Sites.Instruction,
                            "i32", "r64", "i32", extendedDest.Register!.Name);
                    }
                    break;
                case X86Mnemonic.Lea:
                    if (ops is [var leaDest, var leaSource] && leaDest.IsRegister && leaSource.IsMemory) {
                        var destinationBits = leaDest.Register!.Bits;
                        var addressBits = leaSource.Memory!.AddressBits;
                        if (destinationBits < addressBits)
                            Explicit(statements, range, member, X86Sites.Instruction,
                                $"r{addressBits}", $"r{destinationBits}", $"r{addressBits}", leaDest.Register.Name);
                        RegisterWrite(statements, range, member, leaDest.Register);
                    }
                    break;
                case X86Mnemonic.Cbw:
                    Implicit(statements, range, member, X86Sites.Accumulator, "a8", "a16");
                    RegisterWrite(statements, range, member, new("ax", 16, false, true));
                    break;
                case X86Mnemonic.Cwde:
                    Implicit(statements, range, member, X86Sites.Accumulator, "a16", "a32");
                    RegisterWrite(statements, range, member, new("eax", 32, false, true));
                    break;
                case X86Mnemonic.Cwd:
                    Implicit(statements, range, member, X86Sites.Accumulator, "a16", "a32");
                    RegisterWrite(statements, range, member, new("dx", 16, false, true));
                    break;
                case X86Mnemonic.Cdqe or X86Mnemonic.Cdq:
                    Implicit(statements, range, member, X86Sites.Accumulator, "a32", "a64");
                    if (instruction.Mnemonic is X86Mnemonic.Cdq)
                        RegisterWrite(statements, range, member, new("edx", 32, false, true));
                    break;
                case X86Mnemonic.Cqo:
                    Implicit(statements, range, member, X86Sites.Accumulator, "a64", "a128");
                    break;
                case X86Mnemonic.Add or X86Mnemonic.Sub or X86Mnemonic.And or X86Mnemonic.Or or X86Mnemonic.Xor
                    or X86Mnemonic.Imul or X86Mnemonic.Shl or X86Mnemonic.Shr or X86Mnemonic.Sar
                    or X86Mnemonic.Inc or X86Mnemonic.Dec or X86Mnemonic.Neg or X86Mnemonic.Not:
                    if (ops is [var written, ..] && written.IsRegister)
                        RegisterWrite(statements, range, member, written.Register!);
                    break;
            }
        }

        private void RegisterWrite(List<Node> statements, SourceRange range, string member, X86Register register) {
            if (register.Bits == 32) {
                Implicit(statements, range, member, X86Sites.RegisterWrite,
                    "r32", "r64", register.Name, "r64");
            }
            else if (register.Bits == 16) {
                Implicit(statements, range, member, X86Sites.PartialRegisterWrite,
                    "r16", "r64", register.Name, "r64");
            }
            else if (register.Bits == 8) {
                var source = register.IsHighByte ? "r8h" : "r8";
                Implicit(statements, range, member, X86Sites.PartialRegisterWrite,
                    source, "r64", register.Name, "r64");
            }
        }

        private void Implicit(
            List<Node> statements, SourceRange range, string member, string site,
            string sourceName, string targetName, string? sourceText = null, string? targetText = null) {
            var source = Types.Type(sourceName);
            var target = Types.Type(targetName);
            var value = new X86ValueNode(sourceText ?? sourceName);
            var destination = new Variable(targetText ?? targetName);
            var assignment = new Assignment(destination, value);
            TypeEntries.Add((value, source));
            TypeEntries.Add((destination, target));
            Sites[(assignment.Id, true)] = new ConversionSite(site, range, member);
            statements.Add(assignment);
        }

        private void Explicit(
            List<Node> statements, SourceRange range, string member, string site,
            string sourceName, string targetName, string sourceText, string targetText) {
            var source = Types.Type(sourceName);
            var target = Types.Type(targetName);
            var operand = new X86ValueNode(sourceText);
            var targetReference = new TypeDefinitionReference(target);
            var cast = new TypeCast(operand, targetReference);
            TypeEntries.Add((operand, source));
            TypeEntries.Add((targetReference, target));
            TypeEntries.Add((cast, target));
            Sites[(cast.Id, false)] = new ConversionSite(site, range, member);
            statements.Add(cast);
        }

        private static string RegisterType(int bits) => bits switch {
            8 => "r8",
            16 => "r16",
            32 => "r32",
            64 => "r64",
            _ => throw new InvalidOperationException($"No register width type for {bits} bits."),
        };
    }
}
