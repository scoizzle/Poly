using System.Text.Json.Nodes;

using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary><c>poly conversions --lang x86_64</c> as the built command, reading the checked-in ELF fixture.</summary>
[ParallelLimiter<ChildProcessTestLimit>]
public class X86ConversionsProcessTests {
    private static string Fixture() {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Poly.slnx")))
            directory = directory.Parent;
        return Path.Combine((directory ?? throw new InvalidOperationException("Poly.slnx not found")).FullName,
            "src", "Poly.Tests", "X86_64", "Fixtures", "fixture.elf");
    }

    private static Task<ProcessResult> Conversions(params string[] args) =>
        PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, ["conversions", .. args]));

    [Test]
    public async Task Fixture_Json_ExitsThreeWithFactsAndLedgerEntry() {
        var run = await Conversions(Fixture(), "--lang", "x86_64", "--json");

        await Assert.That(run.ExitCode).IsEqualTo(3).Because(run.Stdout + run.Stderr);
        await Assert.That(run.Stderr).IsEmpty();
        var json = JsonNode.Parse(run.Stdout)!;
        await Assert.That((string)json["package"]!["language"]!).IsEqualTo("x86_64");
        await Assert.That((string)json["producer"]!).StartsWith("x86_64-poly@");
        await Assert.That(json["conversions"]!.AsArray().Count).IsEqualTo(34);
        var entry = json["coverage"]!["entries"]!.AsArray().Single(entry => (string)entry!["code"]! == "x86-unsupported-mnemonic")!;
        await Assert.That(((string)entry["code"]!, (string)entry["construct"]!)).IsEqualTo(("x86-unsupported-mnemonic", "cpuid"));
        await Assert.That(json["coverage"]!["entries"]!.AsArray().Any(entry => (string)entry!["code"]! == "x86-uncovered-bytes")).IsTrue();
        await Assert.That(((long)entry["offset"]!, (long)entry["length"]!)).IsEqualTo((4404L, 2L));
        await Assert.That(json["conversions"]!.AsArray().Any(fact =>
            (string)fact!["category"]! == "x86.address-size-truncation" && (long)fact["offset"]! == 4401L)).IsTrue();
    }

    [Test]
    public async Task DirectoryAndNonElf_ArePartial_AndMixedOptionsAreUsageErrors() {
        var directory = HostingTestSupport.TempDir();
        File.Copy(Fixture(), Path.Combine(directory, "fixture.elf"));
        await File.WriteAllTextAsync(Path.Combine(directory, "notes.txt"), "not an ELF");
        var run = await Conversions(directory, "--lang", "x86_64", "--json");
        await Assert.That(run.ExitCode).IsEqualTo(3).Because(run.Stderr);
        await Assert.That((int)JsonNode.Parse(run.Stdout)!["coverage"]!["totals"]!["documents"]!).IsEqualTo(1);

        var notElf = Path.Combine(directory, "plain.bin");
        await File.WriteAllTextAsync(notElf, "plain");
        var partial = await Conversions(notElf, "--lang", "x86_64", "--json");
        await Assert.That(partial.ExitCode).IsEqualTo(3);
        await Assert.That((string)JsonNode.Parse(partial.Stdout)!["coverage"]!["entries"]!.AsArray().Single()!["code"]!).IsEqualTo("x86-not-elf");

        foreach (var args in (string[][])[
            [Fixture(), "--lang", "x86_64", "--schema", "s.sql"],
            [Fixture(), "--lang", "x86_64", "--lang-version", "12"],
            [Fixture() + ".missing", "--lang", "x86_64"],
        ]) {
            var refused = await Conversions(args);
            await Assert.That(refused.ExitCode).IsEqualTo(1).Because(string.Join(' ', args));
            await Assert.That(refused.Stdout).IsEmpty();
            await Assert.That(refused.Stderr).StartsWith("poly: ");
        }
    }
}
