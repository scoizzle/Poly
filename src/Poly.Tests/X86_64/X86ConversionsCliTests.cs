using System.Text.Json.Nodes;

using Poly.Hosting;

namespace Poly.Tests.X86_64;

public class X86ConversionsCliTests {
    private static (int Exit, string Out, string Err) Run(params string[] args) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(["conversions", .. args], TextReader.Null, false, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string Temp() {
        var path = Path.Combine(Path.GetTempPath(), "poly-x86-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    [Test]
    public async Task Fixture_JsonAndText_ExitsThreeWithFactsAndTheUnsupportedLedgerEntry() {
        var fixture = X86Fixtures.PathOf("fixture.elf");

        var (exit, output, stderr) = Run(fixture, "--lang", "x86_64", "--json");
        await Assert.That(exit).IsEqualTo(3).Because(stderr);
        await Assert.That(stderr).IsEmpty();
        var json = JsonNode.Parse(output)!;
        await Assert.That((string)json["package"]!["language"]!).IsEqualTo("x86_64");
        await Assert.That((string)json["producer"]!).StartsWith("x86_64-poly@");
        await Assert.That(json["conversions"]!.AsArray().Count).IsEqualTo(34);
        var entry = json["coverage"]!["entries"]!.AsArray().Single(entry => (string)entry!["code"]! == "x86-unsupported-mnemonic")!;
        await Assert.That(((string)entry["code"]!, (string)entry["construct"]!, (string)entry["file"]!))
            .IsEqualTo(("x86-unsupported-mnemonic", "cpuid", "fixture.elf"));
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(entry => (string)entry!["code"]! == "x86-uncovered-bytes")).IsTrue();
        await Assert.That(((long)entry["offset"]!, (long)entry["length"]!)).IsEqualTo((4404L, 2L));
        var first = json["conversions"]!.AsArray().Single(fact => (string)fact!["category"]! == "x86.partial-register-write"
            && (string)fact["member"]! == "x86_extra_ops" && (string)fact["source"]! == "r8")!;
        await Assert.That(((string)first["source"]!, (string)first["target"]!, (string)first["site"]!))
            .IsEqualTo(("r8", "r64", "x86.partial-register-write"));
        await Assert.That(((long)first["offset"]!, (long)first["length"]!)).IsEqualTo((4396L, 3L));

        var (textExit, text, _) = Run(fixture, "--lang", "x86_64");
        await Assert.That(textExit).IsEqualTo(3);
        await Assert.That(text).Contains("fixture.elf@4404+2  ConstructNotWalked x86-unsupported-mnemonic  cpuid  in x86_extra_ops\n");
        await Assert.That(text).Contains("fixture.elf@4396+3  r8 -> r64  x86.partial-register-write  [implicit] x86.partial-register-write  [Lossy]\n");
    }

    [Test]
    public async Task Directory_ReadsOnlyElfFiles_AndNonElfFileIsPartial() {
        var directory = Temp();
        File.Copy(X86Fixtures.PathOf("fixture.elf"), Path.Combine(directory, "fixture.elf"));
        await File.WriteAllTextAsync(Path.Combine(directory, "notes.txt"), "not an ELF");

        var (exit, output, _) = Run(directory, "--lang", "x86_64", "--json");
        await Assert.That(exit).IsEqualTo(3);
        var json = JsonNode.Parse(output)!;
        await Assert.That((int)json["coverage"]!["totals"]!["documents"]!).IsEqualTo(1);
        await Assert.That((int)json["coverage"]!["totals"]!["documentsRead"]!).IsEqualTo(1);
        await Assert.That(output).DoesNotContain("notes.txt");

        var notElf = Path.Combine(directory, "other.bin");
        await File.WriteAllTextAsync(notElf, "plain");
        var (notElfExit, notElfOutput, _) = Run(notElf, "--lang", "x86_64", "--json");
        await Assert.That(notElfExit).IsEqualTo(3);
        var entry = JsonNode.Parse(notElfOutput)!["coverage"]!["entries"]!.AsArray().Single()!;
        await Assert.That(((string)entry["code"]!, (string)entry["kind"]!)).IsEqualTo(("x86-not-elf", "DocumentNotRead"));
    }

    [Test]
    public async Task UnsupportedOptionsAndBadPaths_ExitOne() {
        var fixture = X86Fixtures.PathOf("fixture.elf");
        string[][] invocations = [
            [fixture, "--lang", "x86_64", "--schema", "s.sql"],
            [fixture, "--lang", "x86_64", "--length-semantics", "char"],
            [fixture, "--lang", "x86_64", "--framework", "net11.0"],
            [fixture, "--lang", "x86_64", "--lang-version", "12"],
            [fixture + ".missing", "--lang", "x86_64"],
        ];
        foreach (var args in invocations) {
            var (exit, stdout, stderr) = Run(args);
            await Assert.That(exit).IsEqualTo(1).Because(string.Join(' ', args));
            await Assert.That(stdout).IsEmpty();
            await Assert.That(stderr).StartsWith("poly: ");
        }
    }
}
