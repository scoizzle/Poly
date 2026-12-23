using System.CommandLine;
using System.CommandLine.Help;

using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.PlSql;
using Poly.Extensions.X86_64;
using Poly.Extensions.Product;
using Poly.Hosting.Conversions;
using Poly.Hosting.Lsp;
using Poly.Mcp;

namespace Poly.Hosting;

/// <summary>What the build and check actions read from standard input.</summary>
internal sealed record PolyIo(TextReader Stdin, bool StdinRedirected);

/// <summary>The <c>poly</c> root command and its host subcommands. One list is the host set.</summary>
internal static class PolyCommand {
    /// <summary>The one host list: the root command adds exactly these subcommands.</summary>
    internal static IReadOnlyList<Command> HostCommands(PolyIo io) => [
        BuildCheck("build", build: true, io),
        BuildCheck("check", build: false, io),
        ConversionsCommand.Create(Conversions()),
        Lsp(),
        Mcp(),
    ];

    /// <summary>The one place that knows every source language.</summary>
    internal static ConversionQueries Conversions() => new(new RoslynCSharpFrontEnd(), new PlSqlPackageFrontEnd(), new X86_64PackageFrontEnd());

    internal static Command CreateRoot(PolyIo io) {
        var root = new Command("poly", "The Poly compiler: check and build .poly domains, serve them over LSP and MCP, and list the type conversions in C# and PL/SQL source.");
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
        paths.Validators.Add(result => {
            foreach (var token in result.Tokens) {
                if (token.Value is { } value && value.StartsWith("--", StringComparison.Ordinal))
                    result.AddError($"Unknown option '{value}'.");
            }
        });
        command.Arguments.Add(paths);

        Option<string[]>? outOption = null;
        if (build) {
            outOption = ValueOption("--out", "Output directory.");
            outOption.DefaultValueFactory = _ => ["./poly-out"];
            command.Options.Add(outOption);
        }
        var seedOption = ValueOption("--seed", "omit: implicit set [storage, persistence]; authoring: alias for it; language: no ids.");
        var targetOption = ValueOption("--target", "Host target (for example posix); an unknown id is DSL0005.");
        targetOption.Validators.Add(result => {
            if (result.Tokens.Count == 0)
                return;
            foreach (var value in result.GetValueOrDefault<string[]>() ?? []) {
                if (string.IsNullOrWhiteSpace(value))
                    result.AddError("--target needs a value.");
            }
        });
        var formatOption = FormatOption("Diagnostic output format: text or json (default text).");
        var warnOption = new Option<bool>("--warn-as-error") {
            Description = "Treat warnings as errors.",
        };
        var verbosityOption = ValueOption("--verbosity", "Text verbosity: info or hint (default warning).");
        verbosityOption.Validators.Add(result => {
            if (result.Tokens.Count == 0)
                return;
            foreach (var value in result.GetValueOrDefault<string[]>() ?? []) {
                if (value is not ("info" or "information" or "hint"))
                    result.AddError($"Unknown verbosity '{value}'. Use info or hint.");
            }
        });
        seedOption.Validators.Add(result => {
            var values = result.GetValueOrDefault<string[]>();
            if (values is not { Length: > 0 })
                return;
            var value = values[^1];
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
                Description = "Artifact type to write (repeatable): file, analysis-report, json-schema, json-ld, shacl, html, markdown.",
                Arity = ArgumentArity.ZeroOrMore,
                AllowMultipleArgumentsPerToken = false,
            };
            artifactOption.Validators.Add(result => {
                if (result.Implicit)
                    return;
                if (result.Tokens.Count < result.IdentifierTokenCount)
                    result.AddError("--artifact needs a value.");
            });
            command.Options.Add(artifactOption);
        }

        command.SetAction(parseResult => {
            var options = new Options {
                Command = name,
                Out = outOption is null ? "./poly-out" : LastValue(parseResult, outOption) ?? "./poly-out",
                Seed = LastValue(parseResult, seedOption),
                Target = LastValue(parseResult, targetOption),
                Format = LastValue(parseResult, formatOption) ?? "text",
                WarnAsError = parseResult.GetValue(warnOption),
                Verbosity = LastValue(parseResult, verbosityOption) switch {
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

    private static Command Lsp() {
        var command = new Command("lsp", "Serve diagnostics, hover, go-to-definition and document symbols over stdio.");
        command.Options.Add(new HelpOption());
        command.SetAction(_ => new LspServer(Console.OpenStandardInput(), Console.OpenStandardOutput()).Run());
        return command;
    }

    private static Command Mcp() {
        var command = new Command("mcp", "Serve the Poly MCP tools over stdio.") {
            TreatUnmatchedTokensAsErrors = false,
        };
        command.Options.Add(new HelpOption());
        var codeRoot = ValueOption("--code-root", "Also serve poly_conversions, which reads source files in this directory and nothing outside it.");
        codeRoot.Validators.Add(result => {
            if (result.Tokens.Count > 1 || result.IdentifierTokenCount > 1)
                result.AddError("--code-root is given once.");
        });
        command.Options.Add(codeRoot);
        command.SetAction(async (parseResult, cancellationToken) => {
            Func<ConversionsRequest, CancellationToken, Task<ConversionsAnswer>>? conversions = null;
            if (LastValue(parseResult, codeRoot) is { } directory) {
                try {
                    conversions = new ConversionsTool(Conversions(), new CodeRoot(directory)).AnswerAsync;
                }
                catch (Exception ex) when (ex is PackageInputException or ArgumentException or IOException or UnauthorizedAccessException) {
                    parseResult.InvocationConfiguration.Error.WriteLine($"poly: {ex.Message}");
                    return 1;
                }
            }
            await PolyMcpHost.RunAsync(
                [.. parseResult.UnmatchedTokens],
                ProductCatalog.Model,
                ProductCatalog.ImplicitIds,
                cancellationToken,
                executionOverlayId: ProductCatalog.GenericStorageId,
                gateCatalog: ProductCatalog.Catalog,
                conversions: conversions);
            return 0;
        });
        return command;
    }

    internal static Option<string[]> FormatOption(string description, params string[] more) {
        var option = ValueOption("--format", description);
        option.OneOf(["text", "json", .. more]);
        return option;
    }

    /// <summary>Refuses every value of the option that is not one of <paramref name="values"/>.</summary>
    internal static void OneOf(this Option<string[]> option, params string[] values) => option.Validators.Add(result => {
        if (result.Tokens.Count == 0)
            return;
        foreach (var value in result.GetValueOrDefault<string[]>() ?? []) {
            if (!values.Contains(value, StringComparer.Ordinal))
                result.AddError($"Unknown value '{value}' of {option.Name}. Use {string.Join(" or ", values)}.");
        }
    });

    internal static Option<string[]> ValueOption(string name, string description) {
        var option = new Option<string[]>(name) {
            Description = description,
            Arity = ArgumentArity.ZeroOrMore,
            AllowMultipleArgumentsPerToken = false,
        };
        option.Validators.Add(result => {
            if (result.Implicit)
                return;
            if (result.Tokens.Count < result.IdentifierTokenCount)
                result.AddError($"{name} needs a value.");
        });
        return option;
    }

    internal static string? LastValue(ParseResult parseResult, Option<string[]> option) {
        var values = parseResult.GetValue(option);
        return values is { Length: > 0 } ? values[^1] : null;
    }
}
