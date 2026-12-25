using System.Globalization;
using System.Reflection;

using Iced.Intel;

namespace Poly.Extensions.X86_64;

/// <summary>Iced.Intel behind the replaceable adapter: decoding into the neutral ISA model and a minimal canonical encoder
/// for the fenced subset. No Iced type leaves this file or the module's internals.</summary>
internal sealed class IcedX86Backend : IX86DecoderBackend {
    private static readonly Dictionary<string, Register> Registers = typeof(Register)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(static field => field.FieldType == typeof(Register))
        .ToDictionary(static field => field.Name.ToLowerInvariant(), static field => (Register)field.GetValue(null)!, StringComparer.Ordinal);

    private static readonly HashSet<string> HighBytes = ["ah", "bh", "ch", "dh"];

    public IX86Decoder Open(byte[] image, int offset, int count, ulong address) =>
        new Decoder(image, offset, count, address);

    public bool TryEncode(X86Instruction instruction, ulong address, out byte[] encoded) {
        encoded = [];
        if (!instruction.IsSupported || !TryInstruction(instruction, out var iced))
            return false;
        var writer = new CollectingWriter();
        var encoder = Encoder.Create(64, writer);
        try {
            encoder.Encode(in iced, address);
        }
        catch (EncoderException) {
            return false;
        }
        encoded = [.. writer.Bytes];
        return encoded.Length > 0;
    }

    private static bool TryInstruction(X86Instruction instruction, out Instruction result) {
        result = default;
        var ops = instruction.Operands;
        var mnemonic = instruction.Mnemonic;
        var name = NameOf(mnemonic);
        string codeName;
        switch (mnemonic) {
            case X86Mnemonic.Ret: codeName = "Retnq"; break;
            case X86Mnemonic.Leave: codeName = "Leaveq"; break;
            case X86Mnemonic.Nop: codeName = "Nopd"; break;
            case X86Mnemonic.Cdq: codeName = "Cdq"; break;
            case X86Mnemonic.Cqo: codeName = "Cqo"; break;
            case X86Mnemonic.Cdqe: codeName = "Cdqe"; break;
            case X86Mnemonic.Cwde: codeName = "Cwde"; break;
            case X86Mnemonic.Cbw: codeName = "Cbw"; break;
            case X86Mnemonic.Cwd: codeName = "Cwd"; break;
            case X86Mnemonic.Mov when ops is [var d, var s]:
                if (d.IsRegisterOrMemory && s.IsRegisterOrMemory && d.WidthBits == s.WidthBits) {
                    codeName = d.IsRegister ? $"Mov_r{d.WidthBits}_rm{s.WidthBits}" : $"Mov_rm{d.WidthBits}_r{s.WidthBits}";
                }
                else if (d.IsRegister && s.IsImmediate) {
                    codeName = d.WidthBits == 64 ? "Mov_r64_imm64" : $"Mov_r{d.WidthBits}_imm{d.WidthBits}";
                }
                else if (d.IsMemory && s.IsImmediate) {
                    codeName = d.WidthBits == 64 ? "Mov_rm64_imm32" : $"Mov_rm{d.WidthBits}_imm{d.WidthBits}";
                }
                else return false;
                break;
            case X86Mnemonic.Movzx or X86Mnemonic.Movsx when ops is [var d, var s] && d.IsRegister && s.IsRegisterOrMemory:
                codeName = $"{name}_r{d.Register!.Bits}_rm{s.WidthBits}";
                break;
            case X86Mnemonic.Movsxd when ops is [var d, var s] && d.IsRegister && s.IsRegisterOrMemory:
                codeName = $"Movsxd_r{d.Register!.Bits}_rm{s.WidthBits}";
                break;
            case X86Mnemonic.Lea when ops is [var d, var s] && d.IsRegister && s.IsMemory:
                codeName = $"Lea_r{d.Register!.Bits}_m";
                break;
            case X86Mnemonic.Push when ops is [var p]:
                if (p.IsRegister) codeName = $"Push_r{p.WidthBits}";
                else if (p.IsMemory) codeName = $"Push_rm{p.WidthBits}";
                else if (p.IsImmediate) codeName = "Pushq_imm32";
                else return false;
                break;
            case X86Mnemonic.Pop when ops is [var p]:
                if (p.IsRegister) codeName = $"Pop_r{p.WidthBits}";
                else if (p.IsMemory) codeName = $"Pop_rm{p.WidthBits}";
                else return false;
                break;
            case X86Mnemonic.Call when ops is [var t]:
                if (t.IsBranch) codeName = "Call_rel32_64";
                else if (t.IsRegister) codeName = $"Call_rm{t.WidthBits}";
                else if (t.IsMemory) codeName = "Call_rm64";
                else return false;
                break;
            case X86Mnemonic.Jmp when ops is [var t]:
                if (t.IsBranch) codeName = "Jmp_rel32_64";
                else if (t.IsRegister) codeName = $"Jmp_rm{t.WidthBits}";
                else if (t.IsMemory) codeName = "Jmp_rm64";
                else return false;
                break;
            case X86Mnemonic.Jcc when ops is [var t] && t.IsBranch:
                codeName = $"{Capitalize(instruction.Condition)}_rel32_64";
                break;
            case X86Mnemonic.Add or X86Mnemonic.Sub or X86Mnemonic.And or X86Mnemonic.Or or X86Mnemonic.Xor
                or X86Mnemonic.Cmp or X86Mnemonic.Test when ops is [var d, var s]:
                if (s.IsImmediate) {
                    var width = d.WidthBits;
                    codeName = $"{name}_rm{width}_imm{(width == 64 || width == 32 ? 32 : width)}";
                }
                else if (s.IsRegisterOrMemory) {
                    if (mnemonic == X86Mnemonic.Test || d.IsMemory)
                        codeName = $"{name}_rm{d.WidthBits}_r{s.WidthBits}";
                    else
                        codeName = $"{name}_r{d.WidthBits}_rm{s.WidthBits}";
                }
                else return false;
                break;
            case X86Mnemonic.Imul when ops is [var d, var s] && d.IsRegister:
                codeName = $"Imul_r{d.Register!.Bits}_rm{s.WidthBits}";
                break;
            case X86Mnemonic.Imul when ops is [var d, var s, var i] && d.IsRegister && i.IsImmediate:
                codeName = $"Imul_r{d.Register!.Bits}_rm{s.WidthBits}_imm32";
                break;
            case X86Mnemonic.Shl or X86Mnemonic.Shr or X86Mnemonic.Sar when ops is [var d, var c]:
                codeName = c.IsRegister ? $"{name}_rm{d.WidthBits}_CL" : $"{name}_rm{d.WidthBits}_imm8";
                break;
            case X86Mnemonic.Inc or X86Mnemonic.Dec or X86Mnemonic.Neg or X86Mnemonic.Not
                or X86Mnemonic.Idiv or X86Mnemonic.Div when ops is [var d]:
                codeName = $"{name}_rm{d.WidthBits}";
                break;
            default:
                return false;
        }
        if (!Enum.TryParse<Code>(codeName, ignoreCase: true, out var code))
            return false;
        try {
            result = Create(code, instruction, ops);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or EncoderException) {
            return false;
        }
    }

    private static Instruction Create(Code code, X86Instruction instruction, IReadOnlyList<X86Operand> ops) {
        var mnemonic = instruction.Mnemonic;
        if (mnemonic == X86Mnemonic.Jcc)
            return Instruction.CreateBranch(code, ops[0].BranchTarget);
        if (mnemonic is X86Mnemonic.Ret or X86Mnemonic.Leave or X86Mnemonic.Nop or X86Mnemonic.Cdq or X86Mnemonic.Cqo
            or X86Mnemonic.Cdqe or X86Mnemonic.Cwde or X86Mnemonic.Cbw or X86Mnemonic.Cwd)
            return Instruction.Create(code);
        if (mnemonic is X86Mnemonic.Call or X86Mnemonic.Jmp) {
            var target = ops[0];
            if (target.IsBranch)
                return Instruction.CreateBranch(code, target.BranchTarget);
            if (target.IsRegister)
                return Instruction.Create(code, IcedRegister(target.Register!.Name));
            return Instruction.Create(code, MemoryOf(target.Memory!));
        }
        if (mnemonic is X86Mnemonic.Push or X86Mnemonic.Pop) {
            var op = ops[0];
            if (op.IsRegister) return Instruction.Create(code, IcedRegister(op.Register!.Name));
            if (op.IsMemory) return Instruction.Create(code, MemoryOf(op.Memory!));
            return Instruction.Create(code, unchecked((uint)(int)op.Immediate));
        }
        if (mnemonic is X86Mnemonic.Imul) {
            var dest = IcedRegister(ops[0].Register!.Name);
            var source = ToRm(ops[1]);
            if (ops.Count == 2)
                return source.IsRegister ? Instruction.Create(code, dest, source.Register) : Instruction.Create(code, dest, source.Memory);
            var value = unchecked((uint)(int)ops[2].Immediate);
            return source.IsRegister ? Instruction.Create(code, dest, source.Register, value) : Instruction.Create(code, dest, source.Memory, value);
        }
        if (mnemonic is X86Mnemonic.Movzx or X86Mnemonic.Movsx or X86Mnemonic.Movsxd) {
            var dest = IcedRegister(ops[0].Register!.Name);
            var source = ToRm(ops[1]);
            return source.IsRegister ? Instruction.Create(code, dest, source.Register) : Instruction.Create(code, dest, source.Memory);
        }
        if (mnemonic is X86Mnemonic.Lea)
            return Instruction.Create(code, IcedRegister(ops[0].Register!.Name), MemoryOf(ops[1].Memory!));
        if (mnemonic is X86Mnemonic.Mov) {
            var (dest, source) = (ops[0], ops[1]);
            if (dest.IsRegister && source.IsRegister)
                return Instruction.Create(code, IcedRegister(dest.Register!.Name), IcedRegister(source.Register!.Name));
            if (dest.IsRegister && source.IsMemory)
                return Instruction.Create(code, IcedRegister(dest.Register!.Name), MemoryOf(source.Memory!));
            if (dest.IsMemory && source.IsRegister)
                return Instruction.Create(code, MemoryOf(dest.Memory!), IcedRegister(source.Register!.Name));
            if (dest.IsRegister && source.IsImmediate) {
                if (dest.WidthBits == 64)
                    return Instruction.Create(code, IcedRegister(dest.Register!.Name), unchecked((ulong)source.Immediate));
                return Instruction.Create(code, IcedRegister(dest.Register!.Name), ImmediateBits(source, dest.WidthBits));
            }
            if (dest.IsMemory && source.IsImmediate)
                return Instruction.Create(code, MemoryOf(dest.Memory!), ImmediateBits(source, dest.WidthBits));
            throw new InvalidOperationException("mov operands are not encodable.");
        }
        if (mnemonic is X86Mnemonic.Shl or X86Mnemonic.Shr or X86Mnemonic.Sar) {
            var dest = ops[0];
            var dst = dest.IsRegister ? ToRm(dest) : ToRm(dest);
            if (ops[1].IsRegister)
                return dst.IsRegister ? Instruction.Create(code, dst.Register, Register.CL) : Instruction.Create(code, dst.Memory, Register.CL);
            var count = unchecked((uint)(byte)ops[1].Immediate);
            return dst.IsRegister ? Instruction.Create(code, dst.Register, count) : Instruction.Create(code, dst.Memory, count);
        }
        if (mnemonic is X86Mnemonic.Inc or X86Mnemonic.Dec or X86Mnemonic.Neg or X86Mnemonic.Not
            or X86Mnemonic.Idiv or X86Mnemonic.Div) {
            var dest = ToRm(ops[0]);
            return dest.IsRegister ? Instruction.Create(code, dest.Register) : Instruction.Create(code, dest.Memory);
        }
        // add/sub/and/or/xor/cmp/test
        {
            var dest = ops[0];
            var source = ops[1];
            var dst = ToRm(dest);
            if (source.IsImmediate) {
                var value = ImmediateBits(source, dest.WidthBits);
                if (dest.IsRegister)
                    return Instruction.Create(code, dst.Register, value);
                return Instruction.Create(code, dst.Memory, value);
            }
            if (source.IsRegister) {
                var src = IcedRegister(source.Register!.Name);
                if (dest.IsRegister)
                    return Instruction.Create(code, dst.Register, src);
                return Instruction.Create(code, dst.Memory, src);
            }
            if (dest.IsRegister)
                return Instruction.Create(code, dst.Register, MemoryOf(source.Memory!));
            // test has no memory,memory and no code can encode two memories.
            throw new InvalidOperationException("arithmetic operands are not encodable.");
        }
    }

    private static uint ImmediateBits(X86Operand source, int widthBits) {
        var value = source.Immediate;
        return widthBits == 64 ? unchecked((uint)(int)value) : widthBits == 32 ? unchecked((uint)value) : unchecked((uint)value);
    }

    private readonly record struct Rm(Register Register, MemoryOperand Memory, bool IsRegister);

    private static Rm ToRm(X86Operand operand) =>
        operand.IsRegister
            ? new Rm(IcedRegister(operand.Register!.Name), default, true)
            : new Rm(default, MemoryOf(operand.Memory!), false);

    private static MemoryOperand MemoryOf(X86Memory memory) {
        var @base = memory.Base is null ? Register.None : IcedRegister(memory.Base);
        var index = memory.Index is null ? Register.None : IcedRegister(memory.Index);
        var displacement = memory.Displacement;
        var displSize = displacement == 0 && @base is not (Register.RBP or Register.EBP or Register.R13) ? 0
            : displacement is >= sbyte.MinValue and <= sbyte.MaxValue ? 1 : 4;
        return new MemoryOperand(@base, index, memory.Scale, displacement, displSize);
    }

    private static Register IcedRegister(string name) =>
        Registers.TryGetValue(name, out var register)
            ? register
            : throw new InvalidOperationException($"The backend has no register '{name}'.");

    private static string NameOf(X86Mnemonic mnemonic) => mnemonic switch {
        X86Mnemonic.Mov => "Mov",
        X86Mnemonic.Movzx => "Movzx",
        X86Mnemonic.Movsx => "Movsx",
        X86Mnemonic.Movsxd => "Movsxd",
        X86Mnemonic.Lea => "Lea",
        X86Mnemonic.Push => "Push",
        X86Mnemonic.Pop => "Pop",
        X86Mnemonic.Call => "Call",
        X86Mnemonic.Jmp => "Jmp",
        X86Mnemonic.Jcc => "Jcc",
        X86Mnemonic.Add => "Add",
        X86Mnemonic.Sub => "Sub",
        X86Mnemonic.And => "And",
        X86Mnemonic.Or => "Or",
        X86Mnemonic.Xor => "Xor",
        X86Mnemonic.Cmp => "Cmp",
        X86Mnemonic.Test => "Test",
        X86Mnemonic.Imul => "Imul",
        X86Mnemonic.Shl => "Shl",
        X86Mnemonic.Shr => "Shr",
        X86Mnemonic.Sar => "Sar",
        X86Mnemonic.Inc => "Inc",
        X86Mnemonic.Dec => "Dec",
        X86Mnemonic.Neg => "Neg",
        X86Mnemonic.Not => "Not",
        X86Mnemonic.Idiv => "Idiv",
        X86Mnemonic.Div => "Div",
        X86Mnemonic.Ret => "Retn",
        X86Mnemonic.Leave => "Leave",
        X86Mnemonic.Nop => "Nop",
        X86Mnemonic.Cdq => "Cdq",
        X86Mnemonic.Cqo => "Cqo",
        X86Mnemonic.Cdqe => "Cdqe",
        X86Mnemonic.Cwde => "Cwde",
        X86Mnemonic.Cbw => "Cbw",
        X86Mnemonic.Cwd => "Cwd",
        _ => throw new InvalidOperationException($"No Iced mnemonic name for {mnemonic}."),
    };

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private sealed class CollectingWriter : CodeWriter {
        public List<byte> Bytes { get; } = [];

        public override void WriteByte(byte value) => Bytes.Add(value);
    }

    private sealed class Decoder(byte[] image, int offset, int count, ulong address) : IX86Decoder {
        private int _position;

        public int Position => _position;

        public void Dispose() { }

        public bool TryDecode(out X86Instruction instruction) {
            instruction = null!;
            if (_position >= count)
                return false;
            var reader = new ByteArrayCodeReader(image, offset + _position, count - _position);
            var decoder = Iced.Intel.Decoder.Create(64, reader, address + (ulong)_position);
            var iced = decoder.Decode();
            if (iced.IsInvalid || decoder.LastError != DecoderError.None || iced.Length <= 0)
                return false;
            instruction = Convert(iced, _position, address + (ulong)_position, decoder);
            _position += iced.Length;
            return true;
        }

        private static X86Instruction Convert(Instruction iced, int position, ulong ip, Iced.Intel.Decoder decoder) {
            var rawMnemonic = iced.Mnemonic.ToString().ToLowerInvariant();
            var rawCode = iced.Code.ToString();
            var mnemonic = X86Subset.MnemonicOf(rawMnemonic, out var condition);
            var operands = new List<X86Operand>();
            var supportedOperand = true;
            var count = iced.OpCount;
            for (var i = 0; i < count; i++) {
                var kind = iced.GetOpKind(i);
                switch (kind) {
                    case OpKind.Register:
                        operands.Add(X86Operand.Reg(NeutralRegister(iced.GetOpRegister(i))));
                        break;
                    case OpKind.Memory:
                        operands.Add(X86Operand.Mem(NeutralMemory(iced)));
                        break;
                    case OpKind.Immediate8:
                        operands.Add(X86Operand.Imm(iced.Immediate8, 8));
                        break;
                    case OpKind.Immediate8to16:
                        operands.Add(X86Operand.Imm(iced.Immediate8to16, 8));
                        break;
                    case OpKind.Immediate8to32:
                        operands.Add(X86Operand.Imm(iced.Immediate8to32, 8));
                        break;
                    case OpKind.Immediate8to64:
                        operands.Add(X86Operand.Imm(iced.Immediate8to64, 8));
                        break;
                    case OpKind.Immediate16:
                        operands.Add(X86Operand.Imm(iced.Immediate16, 16));
                        break;
                    case OpKind.Immediate32:
                        operands.Add(X86Operand.Imm(iced.Immediate32, 32));
                        break;
                    case OpKind.Immediate32to64:
                        operands.Add(X86Operand.Imm(iced.Immediate32to64, 32));
                        break;
                    case OpKind.Immediate64:
                        operands.Add(X86Operand.Imm(unchecked((long)iced.Immediate64), 64));
                        break;
                    case OpKind.NearBranch16 or OpKind.NearBranch32 or OpKind.NearBranch64:
                        operands.Add(X86Operand.Branch(iced.NearBranchTarget));
                        break;
                    default:
                        supportedOperand = false;
                        break;
                }
            }
            var unsupported = !supportedOperand ? X86UnsupportedReason.UnsupportedOpcode
                : iced.HasLockPrefix || iced.HasRepPrefix || iced.HasRepePrefix || iced.HasRepnePrefix || iced.HasXacquirePrefix
                    || iced.HasXreleasePrefix || iced.HasOpMask || iced.IsBroadcast || iced.HasSegmentPrefix
                    ? X86UnsupportedReason.UnsupportedOpcode
                    : X86Subset.Support(mnemonic, operands);
            return new X86Instruction(position, iced.Length, ip, mnemonic, rawMnemonic, rawCode, operands, unsupported) {
                Condition = condition,
            };
        }

        private static X86Register NeutralRegister(Register register) {
            var name = register.ToString().ToLowerInvariant();
            var bits = register.GetInfo().Size * 8;
            return new X86Register(name, bits, HighBytes.Contains(name), register.IsGPR());
        }

        private static X86Memory NeutralMemory(Instruction iced) {
            var @base = iced.MemoryBase is Register.None ? null : iced.MemoryBase.ToString().ToLowerInvariant();
            var index = iced.MemoryIndex is Register.None ? null : iced.MemoryIndex.ToString().ToLowerInvariant();
            var sizeBits = iced.MemorySize.GetSize() * 8;
            var addressBits = WidthOf(@base) == 32 || WidthOf(index) == 32
                || (@base is null && index is null && !iced.IsIPRelativeMemoryOperand && iced.MemoryDisplSize == 4)
                ? 32 : 64;
            var segment = iced.HasSegmentPrefix ? iced.SegmentPrefix.ToString().ToLowerInvariant() : null;
            return new X86Memory(@base, index, iced.MemoryIndexScale, unchecked((long)iced.MemoryDisplacement64),
                sizeBits, addressBits, iced.IsIPRelativeMemoryOperand, segment);

            static int WidthOf(string? name) {
                if (name is null) return 64;
                return Registers.TryGetValue(name, out var reg) ? reg.GetInfo().Size * 8 : 64;
            }
        }
    }
}
