using Poly.Hosting;

namespace Poly.Tests.Hosting;

public class PolyCommandTests {
    [Test]
    public async Task RootCommand_Subcommands_EqualHostList() {
        var root = PolyCommand.CreateRoot(new PolyIo(TextReader.Null, false));
        var names = root.Subcommands.Select(command => command.Name).Order(StringComparer.Ordinal).ToArray();

        await Assert.That(names).IsEquivalentTo(new[] {
            "analyze", "build", "check", "conversions", "dead", "eval", "graph", "lsp", "mcp", "outline", "refs",
        });
        await Assert.That(names.SequenceEqual([
            "analyze", "build", "check", "conversions", "dead", "eval", "graph", "lsp", "mcp", "outline", "refs",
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
}
