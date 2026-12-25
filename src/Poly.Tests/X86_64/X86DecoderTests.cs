using System.Globalization;
using System.Text.RegularExpressions;

using Poly.Extensions.X86_64;

namespace Poly.Tests.X86_64;

public partial class X86DecoderTests {
    private static List<X86Instruction> DecodeAll(byte[] bytes) {
        var elf = Elf64Reader.Read(bytes, "fixture.elf", out var failure) ?? throw new InvalidOperationException(failure);
        var instructions = new List<X86Instruction>();
        foreach (var function in elf.Functions) {
            using var decoder = X86Backend.Shared.Open(bytes, (int)function.Offset, (int)function.Length, function.Address);
            while (decoder.Position < function.Length) {
                if (!decoder.TryDecode(out var instruction))
                    break;
                instructions.Add(instruction with { Offset = function.Offset + instruction.Offset });
            }
        }
        return [.. instructions.OrderBy(static instruction => instruction.Offset)];
    }

    private static bool SameSemantics(X86Instruction left, X86Instruction right) {
        if (left.Mnemonic != right.Mnemonic || left.Condition != right.Condition || left.Operands.Count != right.Operands.Count)
            return false;
        for (var i = 0; i < left.Operands.Count; i++) {
            var a = left.Operands[i];
            var b = right.Operands[i];
            if (a.Kind != b.Kind)
                return false;
            if (a.IsRegister && a.Register != b.Register)
                return false;
            if (a.IsImmediate && a.Immediate != b.Immediate)
                return false;
            if (a.IsBranch && a.BranchTarget != b.BranchTarget)
                return false;
            if (a.IsMemory && (a.Memory!.Base != b.Memory!.Base || a.Memory.Index != b.Memory.Index || a.Memory.Scale != b.Memory.Scale
                || a.Memory.Displacement != b.Memory.Displacement || a.Memory.SizeBits != b.Memory.SizeBits
                || a.Memory.AddressBits != b.Memory.AddressBits))
                return false;
        }
        return true;
    }

    [Test]
    public async Task Decode_Encode_Decode_Fixpoint_OnSupportedFixtureInstructions() {
        var bytes = X86Fixtures.Fixture();
        var supported = DecodeAll(bytes).Where(static instruction => instruction.IsSupported).ToList();
        await Assert.That(supported.Count).IsGreaterThan(50);

        foreach (var instruction in supported) {
            var encoded = X86Backend.Shared.TryEncode(instruction, instruction.Address, out var code)
                ? code : throw new InvalidOperationException($"No canonical encoding for {instruction.RawCode} at {instruction.Offset}.");
            using var decoder = X86Backend.Shared.Open(encoded, 0, encoded.Length, instruction.Address);
            await Assert.That(decoder.TryDecode(out var again)).IsTrue().Because($"{instruction.RawCode} at {instruction.Offset}");
            await Assert.That(SameSemantics(instruction, again)).IsTrue()
                .Because($"{instruction.RawCode} at {instruction.Offset} encoded {Convert.ToHexString(encoded)} re-decoded as {again.RawCode}");
            await Assert.That(decoder.Position).IsEqualTo(encoded.Length);
        }
    }

    [Test]
    public async Task Differential_AgainstCheckedInObjdumpListing_OverTheFixture() {
        var bytes = X86Fixtures.Fixture();
        var elf = Elf64Reader.Read(bytes, "fixture.elf", out _)!;
        var ranges = elf.Functions.Select(static function => (Start: function.Address, End: function.Address + (ulong)function.Length)).ToList();
        var expected = new List<(ulong Address, int Length, string Mnemonic)>();
        foreach (var line in File.ReadAllLines(X86Fixtures.PathOf("fixture.dump.txt"))) {
            var match = DumpLine().Match(line);
            if (!match.Success)
                continue;
            var address = ulong.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (!ranges.Any(range => address >= range.Start && address < range.End))
                continue;
            var length = match.Groups[2].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            expected.Add((address, length, match.Groups[3].Value));
        }
        var actual = DecodeAll(bytes)
            .Select(static instruction => (instruction.Address, instruction.Length, instruction.RawMnemonic)).ToList();

        await Assert.That(actual.Count).IsEqualTo(expected.Count);
        for (var i = 0; i < expected.Count; i++) {
            await Assert.That(actual[i].Address).IsEqualTo(expected[i].Address).Because($"instruction {i}");
            await Assert.That(actual[i].Length).IsEqualTo(expected[i].Length).Because($"instruction {i} at {expected[i].Address:x}");
            await Assert.That(actual[i].RawMnemonic).IsEqualTo(expected[i].Mnemonic).Because($"instruction {i} at {expected[i].Address:x}");
        }
    }

    [Test]
    public async Task Undecodable_Bytes_AreNotGuessedAndPositionDoesNotAdvance() {
        byte[] code = [0x90, 0x06, 0x07];
        using var decoder = X86Backend.Shared.Open(code, 0, code.Length, 0x1000);

        await Assert.That(decoder.TryDecode(out var nop)).IsTrue();
        await Assert.That(nop.Mnemonic).IsEqualTo(X86Mnemonic.Nop);
        await Assert.That(decoder.Position).IsEqualTo(1);
        await Assert.That(decoder.TryDecode(out _)).IsFalse();
        await Assert.That(decoder.Position).IsEqualTo(1);
    }

    [GeneratedRegex(@"^\s*([0-9a-f]+):\s*((?:[0-9a-f]{2} )+)\s*([a-z][a-z0-9]*)\b")]
    private static partial Regex DumpLine();
}
