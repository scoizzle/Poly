namespace Poly.Extensions.X86_64;

/// <summary>The replaceable decoder/encoder boundary: no backend type crosses it.</summary>
internal interface IX86DecoderBackend {
    /// <summary>A decoder over <paramref name="count"/> bytes of <paramref name="image"/> starting at <paramref name="offset"/>,
    /// whose first instruction has address <paramref name="address"/>.</summary>
    IX86Decoder Open(byte[] image, int offset, int count, ulong address);

    /// <summary>Encodes one supported instruction canonically at <paramref name="address"/>; false when the minimal
    /// encoder has no canonical form for it.</summary>
    bool TryEncode(X86Instruction instruction, ulong address, out byte[] encoded);
}

internal interface IX86Decoder : IDisposable {
    /// <summary>Bytes consumed by instructions decoded so far, relative to the range's start.</summary>
    int Position { get; }

    /// <summary>Decodes the next instruction. False means the bytes at <see cref="Position"/> are not an instruction;
    /// nothing is consumed, and the caller must not guess past them.</summary>
    bool TryDecode(out X86Instruction instruction);
}
