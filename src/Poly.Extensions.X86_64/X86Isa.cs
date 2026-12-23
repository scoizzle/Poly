namespace Poly.Extensions.X86_64;

/// <summary>The instructions the fenced subset understands. Anything else is decoded by the backend only to state its
/// bytes and mnemonic, and becomes a ledger entry.</summary>
internal enum X86Mnemonic {
    Unsupported,
    Mov,
    Movzx,
    Movsx,
    Movsxd,
    Lea,
    Push,
    Pop,
    Ret,
    Leave,
    Nop,
    Call,
    Jmp,
    Jcc,
    Add,
    Sub,
    And,
    Or,
    Xor,
    Cmp,
    Test,
    Imul,
    Shl,
    Shr,
    Sar,
    Inc,
    Dec,
    Neg,
    Not,
    Cdq,
    Cqo,
    Cdqe,
    Cwde,
    Cbw,
    Cwd,
    Idiv,
    Div,
}

internal enum X86UnsupportedReason {
    None,
    UnsupportedMnemonic,
    UnsupportedOpcode,
}

internal enum X86OperandKind {
    Register,
    Memory,
    Immediate,
    NearBranch,
}

/// <summary>A neutral register: its architectural name and width, with no backend type.</summary>
internal sealed record X86Register(string Name, int Bits, bool IsHighByte = false) {
    public bool IsLowByte => Bits == 8 && !IsHighByte;
    public bool IsGpr => Bits is 8 or 16 or 32 or 64;
}

internal sealed record X86Memory(
    string? Base,
    string? Index,
    int Scale,
    long Displacement,
    int SizeBits,
    int AddressBits,
    bool IsIPRelative = false,
    string? Segment = null);

internal sealed record X86Operand {
    private X86Operand(X86OperandKind kind, X86Register? register, X86Memory? memory, long immediate, int immediateBits, ulong branchTarget) =>
        (Kind, Register, Memory, Immediate, ImmediateBits, BranchTarget) =
        (kind, register, memory, immediate, immediateBits, branchTarget);

    public static X86Operand Reg(X86Register register) => new(X86OperandKind.Register, register, null, 0, 0, 0);
    public static X86Operand Mem(X86Memory memory) => new(X86OperandKind.Memory, null, memory, 0, 0, 0);
    public static X86Operand Imm(long value, int bits) => new(X86OperandKind.Immediate, null, null, value, bits, 0);
    public static X86Operand Branch(ulong target) => new(X86OperandKind.NearBranch, null, null, 0, 0, target);

    public X86OperandKind Kind { get; }
    public X86Register? Register { get; }
    public X86Memory? Memory { get; }
    public long Immediate { get; }
    public int ImmediateBits { get; }
    public ulong BranchTarget { get; }

    public bool IsRegister => Kind == X86OperandKind.Register;
    public bool IsMemory => Kind == X86OperandKind.Memory;
    public bool IsImmediate => Kind == X86OperandKind.Immediate;
    public bool IsBranch => Kind == X86OperandKind.NearBranch;
    public bool IsRegisterOrMemory => IsRegister || IsMemory;
    public int WidthBits => Kind switch {
        X86OperandKind.Register => Register!.Bits,
        X86OperandKind.Memory => Memory!.SizeBits,
        X86OperandKind.Immediate => ImmediateBits,
        _ => 64,
    };
}

/// <summary>One instruction the adapter decoded, with its byte provenance and no Iced type.</summary>
internal sealed record X86Instruction(
    long Offset,
    int Length,
    ulong Address,
    X86Mnemonic Mnemonic,
    string RawMnemonic,
    string RawCode,
    IReadOnlyList<X86Operand> Operands,
    X86UnsupportedReason Unsupported = X86UnsupportedReason.None) {
    public string Condition { get; init; } = "";
    public bool IsSupported => Unsupported == X86UnsupportedReason.None && Mnemonic != X86Mnemonic.Unsupported;
}

/// <summary>The fenced width-conversion subset: which mnemonics and operand shapes are lowered, and which are ledger entries.</summary>
internal static class X86Subset {
    private static readonly HashSet<string> ConditionalJumps = [
        "ja", "jae", "jb", "jbe", "je", "jz", "jg", "jge", "jl", "jle", "jna", "jnae", "jnb", "jnbe",
        "jne", "jnz", "jng", "jnge", "jnl", "jnle", "jno", "jnp", "jns", "jo", "jp", "jpe", "jpo", "js",
    ];

    public static X86Mnemonic MnemonicOf(string raw, out string condition) {
        condition = "";
        switch (raw) {
            case "mov": return X86Mnemonic.Mov;
            case "movzx": return X86Mnemonic.Movzx;
            case "movsx": return X86Mnemonic.Movsx;
            case "movsxd": return X86Mnemonic.Movsxd;
            case "lea": return X86Mnemonic.Lea;
            case "push": return X86Mnemonic.Push;
            case "pop": return X86Mnemonic.Pop;
            case "ret":
            case "retn":
            case "retf": return X86Mnemonic.Ret;
            case "leave": return X86Mnemonic.Leave;
            case "nop": return X86Mnemonic.Nop;
            case "call": return X86Mnemonic.Call;
            case "jmp": return X86Mnemonic.Jmp;
            case "add": return X86Mnemonic.Add;
            case "sub": return X86Mnemonic.Sub;
            case "and": return X86Mnemonic.And;
            case "or": return X86Mnemonic.Or;
            case "xor": return X86Mnemonic.Xor;
            case "cmp": return X86Mnemonic.Cmp;
            case "test": return X86Mnemonic.Test;
            case "imul": return X86Mnemonic.Imul;
            case "shl":
            case "sal": return X86Mnemonic.Shl;
            case "shr": return X86Mnemonic.Shr;
            case "sar": return X86Mnemonic.Sar;
            case "inc": return X86Mnemonic.Inc;
            case "dec": return X86Mnemonic.Dec;
            case "neg": return X86Mnemonic.Neg;
            case "not": return X86Mnemonic.Not;
            case "cdq": return X86Mnemonic.Cdq;
            case "cqo": return X86Mnemonic.Cqo;
            case "cdqe": return X86Mnemonic.Cdqe;
            case "cwde": return X86Mnemonic.Cwde;
            case "cbw": return X86Mnemonic.Cbw;
            case "cwd": return X86Mnemonic.Cwd;
            case "idiv": return X86Mnemonic.Idiv;
            case "div": return X86Mnemonic.Div;
        }
        if (ConditionalJumps.Contains(raw)) {
            condition = raw;
            return X86Mnemonic.Jcc;
        }
        return X86Mnemonic.Unsupported;
    }

    public static X86UnsupportedReason Support(X86Mnemonic mnemonic, IReadOnlyList<X86Operand> ops) {
        if (mnemonic == X86Mnemonic.Unsupported)
            return X86UnsupportedReason.UnsupportedMnemonic;
        if (ops.Any(op => op.IsRegister && !op.Register!.IsGpr)
            || ops.Any(op => op.IsMemory && (op.Memory!.IsIPRelative || op.Memory.Segment is not null)))
            return X86UnsupportedReason.UnsupportedOpcode;
        return mnemonic switch {
            X86Mnemonic.Mov => Mov(ops),
            X86Mnemonic.Movzx or X86Mnemonic.Movsx => Extend(ops),
            X86Mnemonic.Movsxd => Movsxd(ops),
            X86Mnemonic.Lea => Lea(ops),
            X86Mnemonic.Push => Result(ops is [var pushed] && ((pushed.IsRegisterOrMemory && pushed.WidthBits == 64)
                || (pushed.IsImmediate && pushed.ImmediateBits is 8 or 16 or 32))),
            X86Mnemonic.Pop => Result(ops is [var popped] && popped.IsRegisterOrMemory && popped.WidthBits == 64),
            X86Mnemonic.Ret or X86Mnemonic.Leave or X86Mnemonic.Nop
                or X86Mnemonic.Cdq or X86Mnemonic.Cqo or X86Mnemonic.Cdqe or X86Mnemonic.Cwde
                or X86Mnemonic.Cbw or X86Mnemonic.Cwd => Result(ops.Count == 0),
            X86Mnemonic.Call or X86Mnemonic.Jmp => Result(ops is [var target] && (target.IsBranch || (target.IsRegisterOrMemory && target.WidthBits == 64))),
            X86Mnemonic.Jcc => Result(ops is [var target] && target.IsBranch),
            X86Mnemonic.Add or X86Mnemonic.Sub or X86Mnemonic.And or X86Mnemonic.Or or X86Mnemonic.Xor
                or X86Mnemonic.Cmp or X86Mnemonic.Test => Binary(ops),
            X86Mnemonic.Imul => Imul(ops),
            X86Mnemonic.Shl or X86Mnemonic.Shr or X86Mnemonic.Sar => Shift(ops),
            X86Mnemonic.Inc or X86Mnemonic.Dec or X86Mnemonic.Neg or X86Mnemonic.Not
                or X86Mnemonic.Idiv or X86Mnemonic.Div => Result(ops is [var one] && one.IsRegisterOrMemory && one.WidthBits is 8 or 16 or 32 or 64),
            _ => X86UnsupportedReason.UnsupportedOpcode,
        };
    }

    private static X86UnsupportedReason Result(bool supported) =>
        supported ? X86UnsupportedReason.None : X86UnsupportedReason.UnsupportedOpcode;

    private static X86UnsupportedReason Mov(IReadOnlyList<X86Operand> ops) {
        if (ops is not [var dest, var src] || !dest.IsRegisterOrMemory)
            return X86UnsupportedReason.UnsupportedOpcode;
        if (dest.IsMemory && dest.Memory!.Segment is not null || src.IsMemory && src.Memory!.Segment is not null)
            return X86UnsupportedReason.UnsupportedOpcode;
        if (src.IsRegisterOrMemory)
            return dest.WidthBits is 8 or 16 or 32 or 64 && src.WidthBits == dest.WidthBits
                ? X86UnsupportedReason.None : X86UnsupportedReason.UnsupportedOpcode;
        if (!src.IsImmediate)
            return X86UnsupportedReason.UnsupportedOpcode;
        return dest.WidthBits is 8 or 16 or 32 or 64 && Fits(src, dest.WidthBits)
            ? X86UnsupportedReason.None : X86UnsupportedReason.UnsupportedOpcode;
    }

    private static X86UnsupportedReason Extend(IReadOnlyList<X86Operand> ops) =>
        ops is [var dest, var src] && dest.IsRegister && dest.Register!.Bits is 16 or 32 or 64
        && src.IsRegisterOrMemory && src.WidthBits is 8 or 16 && src.WidthBits < dest.Register.Bits
            ? X86UnsupportedReason.None : X86UnsupportedReason.UnsupportedOpcode;

    private static X86UnsupportedReason Movsxd(IReadOnlyList<X86Operand> ops) =>
        ops is [var dest, var src] && dest.IsRegister && dest.Register!.Bits == 64
        && src.IsRegisterOrMemory && src.WidthBits == 32
            ? X86UnsupportedReason.None : X86UnsupportedReason.UnsupportedOpcode;

    private static X86UnsupportedReason Lea(IReadOnlyList<X86Operand> ops) =>
        ops is [var dest, var src] && dest.IsRegister && dest.Register!.Bits is 16 or 32 or 64
        && src.IsMemory && src.Memory!.AddressBits is 32 or 64 && !src.Memory.IsIPRelative
        && (src.Memory.Segment is null || src.Memory.Segment == "ds")
            ? X86UnsupportedReason.None : X86UnsupportedReason.UnsupportedOpcode;

    private static X86UnsupportedReason Binary(IReadOnlyList<X86Operand> ops) {
        if (ops is not [var dest, var src] || !dest.IsRegisterOrMemory || dest.WidthBits is not (8 or 16 or 32 or 64))
            return X86UnsupportedReason.UnsupportedOpcode;
        if (src.IsRegisterOrMemory)
            return src.WidthBits == dest.WidthBits ? X86UnsupportedReason.None : X86UnsupportedReason.UnsupportedOpcode;
        return src.IsImmediate && Fits(src, dest.WidthBits)
            ? X86UnsupportedReason.None : X86UnsupportedReason.UnsupportedOpcode;
    }

    private static X86UnsupportedReason Imul(IReadOnlyList<X86Operand> ops) {
        if (ops is [var dest, var src] && dest.IsRegister && dest.Register!.Bits is 16 or 32 or 64
            && src.IsRegisterOrMemory && src.WidthBits == dest.WidthBits)
            return X86UnsupportedReason.None;
        if (ops is [var dest3, var src3, var imm] && dest3.IsRegister && dest3.Register!.Bits is 16 or 32 or 64
            && src3.IsRegisterOrMemory && src3.WidthBits == dest3.WidthBits && imm.IsImmediate && Fits(imm, dest3.Register.Bits))
            return X86UnsupportedReason.None;
        return X86UnsupportedReason.UnsupportedOpcode;
    }

    private static X86UnsupportedReason Shift(IReadOnlyList<X86Operand> ops) {
        if (ops is not [var dest, var count] || !dest.IsRegisterOrMemory || dest.WidthBits is not (8 or 16 or 32 or 64))
            return X86UnsupportedReason.UnsupportedOpcode;
        return (count.IsImmediate && count.ImmediateBits == 8)
            || (count.IsRegister && count.Register!.Name == "cl")
            ? X86UnsupportedReason.None : X86UnsupportedReason.UnsupportedOpcode;
    }

    private static bool Fits(X86Operand immediate, int widthBits) => widthBits switch {
        64 => immediate.Immediate is >= int.MinValue and <= int.MaxValue,
        32 => immediate.Immediate is >= int.MinValue and <= uint.MaxValue,
        16 => immediate.Immediate is >= short.MinValue and <= ushort.MaxValue,
        8 => immediate.Immediate is >= sbyte.MinValue and <= byte.MaxValue,
        _ => false,
    };
}
