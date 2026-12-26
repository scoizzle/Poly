using Poly.Hosting;

namespace Poly.Tests.Hosting;

public class PolyCommandTests {
    [Test]
    public async Task RootCommand_Subcommands_EqualHostList() {
        var root = PolyCommand.CreateRoot(new PolyIo(TextReader.Null, false));
        var names = root.Subcommands.Select(command => command.Name).Order(StringComparer.Ordinal).ToArray();

        await Assert.That(names).IsEquivalentTo(new[] {
            "analyze", "build", "check", "conversions", "dead", "eval", "graph", "lsp", "mcp", "outline", "refs", "simulate",
        });
        await Assert.That(names.SequenceEqual([
            "analyze", "build", "check", "conversions", "dead", "eval", "graph", "lsp", "mcp", "outline", "refs", "simulate",
        ])).IsTrue();
    }

    [Test]
    public async Task Help_RootAndEverySubcommand_ExitsZero() {
        string[][] invocations = [
            ["--help"],
            ["build", "--help"],
            ["check", "--help"],
            ["conversions", "--help"],
            ["analyze", "--help"],
            ["dead", "--help"],
            ["eval", "--help"],
            ["graph", "--help"],
            ["outline", "--help"],
            ["refs", "--help"],
            ["simulate", "--help"],
            ["lsp", "--help"],
            ["mcp", "--help"],
        ];

        foreach (var args in invocations) {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var exit = PolyApp.Run(args, TextReader.Null, false, stdout, stderr);

            await Assert.That(exit).IsEqualTo(0).Because(string.Join(' ', args));
            await Assert.That(stdout.ToString()).Contains("Usage:").Because(string.Join(' ', args));
            await Assert.That(stderr.ToString()).IsEmpty().Because(string.Join(' ', args));
        }
    }

    [Test]
    public async Task Version_PrintsVersionCommitAndBuildInfo() {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(["--version"], TextReader.Null, false, stdout, stderr);
        var informational = typeof(PolyApp).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>()
            .Single().InformationalVersion;
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stderr.ToString()).IsEmpty();
        await Assert.That(stdout.ToString()).StartsWith("poly " + informational);
        await Assert.That(stdout.ToString()).Contains(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
    }

    [Test]
    public async Task Help_NamesBuildPrerequisiteConfigurationAndDotnetRoot() {
        var rootHelp = new StringWriter();
        await Assert.That(PolyApp.Run(["--help"], TextReader.Null, false, rootHelp, new StringWriter())).IsEqualTo(0);
        await Assert.That(rootHelp.ToString()).Contains("DOTNET_ROOT");
        var analyzeHelp = new StringWriter();
        await Assert.That(PolyApp.Run(["analyze", "--help"], TextReader.Null, false, analyzeHelp, new StringWriter())).IsEqualTo(0);
        var text = analyzeHelp.ToString();
        await Assert.That(text).Contains("dotnet build");
        await Assert.That(text).Contains("--configuration");
        await Assert.That(text).Contains("--fail-on");
        await Assert.That(text).Contains("--summary");
        await Assert.That(text).Contains("--path");
        await Assert.That(text).Contains("--limit");
        await Assert.That(text).Contains("--signal");
    }
}
