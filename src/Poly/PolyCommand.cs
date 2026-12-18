using System.CommandLine;
using System.CommandLine.Help;

using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.Extensions.Product;
using Poly.Hosting.Lsp;

namespace Poly.Hosting;

/// <summary>What the build and check actions read from standard input.</summary>
internal sealed record PolyIo(TextReader Stdin, bool StdinRedirected);

/// <summary>The <c>poly</c> root command and its host subcommands. One list is the host set.</summary>
internal static class PolyCommand {
    /// <summary>The one host list: the root command adds exactly these subcommands.</summary>
    internal static IReadOnlyList<Command> HostCommands(PolyIo io) => [
        BuildCheck("build", build: true, io),
        BuildCheck("check", build: false, io),
        Lsp(io),
        Mcp(io),
    ];

    internal static Command CreateRoot(PolyIo io) {
        var root = new Command("poly", "The Poly compiler: check and build .poly domains, and serve them over LSP and MCP.");
        root.Options.Add(new HelpOption());
        foreach (var command in HostCommands(io))
            root.Subcommands.Add(command);
        return root;
    }

    private static Command BuildCheck(string name, bool build, PolyIo io) {
        var command = new Command(name, build
            ? "Compile .poly domains and write the generated artifacts."
            : "Check .poly domains and report diagnostics without writing.");
        command.Options.Add(new HelpOption());

        var paths = new Argument<string[]>("paths") {
            Description = "A .poly file or a directory of *.poly files (not recursive). With no path and piped stdin, stdin is one document.",
            Arity = ArgumentArity.ZeroOrMore,
        };
        command.Arguments.Add(paths);

        Option<string?>? outOption = null;
        if (build) {
            outOption = ValueOption("--out", "Output directory (default ./poly-out).");
            outOption.DefaultValueFactory = _ => "./poly-out";
            command.Options.Add(outOption);
        }
        var seedOption = ValueOption("--seed", "omit: implicit set [storage, persistence]; authoring: alias for it; language: no ids.");
        var targetOption = ValueOption("--target", "Host target (for example posix); an unknown id is DSL0005.");
        targetOption.Validators.Add(result => {
            if (result.Tokens.Count == 0 || string.IsNullOrWhiteSpace(result.GetValueOrDefault<string>()))
                result.AddError("--target needs a value.");
        });
        var formatOption = ValueOption("--format", "Diagnostic output format: text or json (default text).");
        formatOption.Validators.Add(result => {
            if (result.Tokens.Count == 0)
                return;
            var value = result.GetValueOrDefault<string>();
            if (value is not ("text" or "json"))
                result.AddError($"Unknown format '{value}'. Use text or json.");
        });
        var warnOption = new Option<bool>("--warn-as-error") {
            Description = "Treat warnings as errors.",
        };
        var verbosityOption = ValueOption("--verbosity", "Text verbosity: info or hint (default warning).");
        verbosityOption.Validators.Add(result => {
            if (result.Tokens.Count == 0)
                return;
            var value = result.GetValueOrDefault<string>();
            if (value is not ("info" or "information" or "hint"))
                result.AddError($"Unknown verbosity '{value}'. Use info or hint.");
        });
        seedOption.Validators.Add(result => {
            if (result.Tokens.Count == 0)
                return;
            var value = result.GetValueOrDefault<string>();
            if (value is not null && ProductCatalog.Catalog.TrySeed(value) is SeedFailure seedFailure)
                result.AddError(seedFailure.Error.Message);
        });

        command.Options.Add(seedOption);
        command.Options.Add(targetOption);
        command.Options.Add(formatOption);
        command.Options.Add(warnOption);
        command.Options.Add(verbosityOption);

        Option<string[]>? artifactOption = null;
        if (build) {
            artifactOption = new Option<string[]>("--artifact") {
                Description = "Artifact type to write (repeatable).",
                Arity = ArgumentArity.ZeroOrMore,
                AllowMultipleArgumentsPerToken = false,
            };
            artifactOption.Validators.Add(result => {
                if (result.Tokens.Count == 0)
                    result.AddError("--artifact needs a value.");
            });
            command.Options.Add(artifactOption);
        }

        command.SetAction(parseResult => {
            var options = new Options {
                Command = name,
                Out = outOption is null ? "./poly-out" : parseResult.GetValue(outOption) ?? "./poly-out",
                Seed = parseResult.GetValue(seedOption),
                Target = parseResult.GetValue(targetOption),
                Format = parseResult.GetValue(formatOption) ?? "text",
                WarnAsError = parseResult.GetValue(warnOption),
                Verbosity = parseResult.GetValue(verbosityOption) switch {
                    "info" or "information" => Severities.Information,
                    "hint" => Severities.Hint,
                    _ => Severities.Warning,
                },
            };
            options.Paths.AddRange(parseResult.GetValue(paths) ?? []);
            if (artifactOption is not null)
                options.Artifacts.AddRange(parseResult.GetValue(artifactOption) ?? []);
            var config = parseResult.InvocationConfiguration;
            return PolyApp.RunOptions(
                options,
                io.Stdin,
                io.StdinRedirected,
                config.Output ?? Console.Out,
                config.Error ?? Console.Error);
        });
        return command;
    }

    private static Command Lsp(PolyIo io) {
        var command = new Command("lsp", "Serve diagnostics, hover, go-to-definition and document symbols over stdio.");
        command.Options.Add(new HelpOption());
        command.SetAction(_ => new LspServer(Console.OpenStandardInput(), Console.OpenStandardOutput()).Run());
        return command;
    }

    private static Command Mcp(PolyIo io) {
        var command = new Command("mcp", "Serve the Poly MCP tools over stdio.") {
            TreatUnmatchedTokensAsErrors = false,
        };
        command.Options.Add(new HelpOption());
        command.SetAction(parseResult => {
            Poly.Mcp.PolyMcpHost.RunAsync(
                [.. parseResult.UnmatchedTokens],
                ProductCatalog.Model,
                ProductCatalog.ImplicitIds).GetAwaiter().GetResult();
            return 0;
        });
        return command;
    }

    private static Option<string?> ValueOption(string name, string description) =>
        new(name) {
            Description = description,
            Arity = ArgumentArity.ZeroOrOne,
        };
}
