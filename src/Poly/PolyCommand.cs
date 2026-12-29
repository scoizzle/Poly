using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Parsing;

using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.Extensions.CSharp.Roslyn;
using Poly.Extensions.Ingestion;
using Poly.Extensions.PlSql;
using Poly.Extensions.Product;
using Poly.Extensions.X86_64;
using Poly.Hosting.Analyze;
using Poly.Hosting.Conversions;
using Poly.Hosting.Lsp;
using Poly.Hosting.Review;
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
        SimulateCommand.Create(io),
        ConversionsCommand.Create(Conversions()),
        AnalyzeCommand.Create(Analyze()),
        DeadCommand.Create(io),
        EvalCommand.Create(io),
        GraphCommand.Create(),
        OutlineCommand.Create(),
        RefsCommand.Create(),
        Lsp(),
        Mcp(),
    ];

    /// <summary>The one place that knows every source language.</summary>
    internal static IReadOnlyList<ISourcePackageFrontEnd> SourceFrontEnds() => [new RoslynCSharpFrontEnd(), new PlSqlPackageFrontEnd(), new X86_64PackageFrontEnd()];

    internal static ConversionQueries Conversions() => new(SourceFrontEnds());

    internal static AnalyzeQueries Analyze() => new(SourceFrontEnds());

    internal static Command CreateRoot(PolyIo io) => CreateRoot(io, out _, out _, out _);

    internal static Command CreateRoot(
        PolyIo io,
        out Option<bool> trace,
        out Option<string?> traceFile,
        out Option<bool> traceVm) {
        var root = new Command("poly",
            "The Poly compiler: check and build .poly domains, serve them over LSP and MCP, and analyze C# and PL/SQL source. "
            + "When launching the built apphost outside the default .NET location, set DOTNET_ROOT to that installation.");
        root.Options.Add(new HelpOption());
        root.Options.Add(new Option<bool>("--version") { Description = "Print the Poly version, commit and build information." });
        trace = new Option<bool>("--trace") {
            Description = "Enable coarse ActivitySource tracing (env: POLY_TRACE=1). Writes poly-trace-<pid>.jsonl under the per-user poly/traces directory and prints its path on stderr unless --trace-file or OTLP env is set.",
            Recursive = true,
        };
        traceFile = new Option<string?>("--trace-file") {
            Description = "Write JSON-lines spans and a slowest-span summary to this file (env: POLY_TRACE_FILE). Implies --trace.",
            Recursive = true,
        };
        traceVm = new Option<bool>("--trace-vm") {
            Description = "Also capture the existing Poly.Interpretation.Vm activities (env: POLY_TRACE_VM=1). Off unless enabled separately.",
            Recursive = true,
        };
        root.Options.Add(trace);
        root.Options.Add(traceFile);
        root.Options.Add(traceVm);
        foreach (var command in HostCommands(io))
            root.Subcommands.Add(command);
        return root;
    }

    private static Command BuildCheck(string name, bool build, PolyIo io) {
        var command = new Command(name, build
            ? "Compile .poly domains and write the generated artifacts."
            : "Check .poly domains and report diagnostics without writing.");
        command.Options.Add(new HelpOption());

        var paths = PathsArgument(command, "paths",
            "A .poly file or a directory of *.poly files (not recursive). With no path and piped stdin, stdin is one document.");
        command.Arguments.Add(paths);

        Option<string[]>? outOption = null;
        if (build) {
            outOption = OutOption("Output directory.");
            outOption.DefaultValueFactory = _ => ["./poly-out"];
            command.Options.Add(outOption);
        }
        var seedOption = SeedOption();
        var targetOption = TargetOption();
        var formatOption = FormatOption("Output format: text or json (default text). json prints an object with summary counts and a diagnostics array.");
        var warnOption = new Option<bool>("--warn-as-error") {
            Description = "Treat warnings as errors.",
        };
        var failOnWarningOption = new Option<bool>("--fail-on-warning") {
            Description = "Treat warnings as errors (same as --warn-as-error).",
        };
        var verbosityOption = VerbosityOption();

        command.Options.Add(seedOption);
        command.Options.Add(targetOption);
        command.Options.Add(formatOption);
        command.Options.Add(warnOption);
        command.Options.Add(failOnWarningOption);
        command.Options.Add(verbosityOption);
        Option<bool>? verifyCompileOption = null;
        if (build) {
            verifyCompileOption = new Option<bool>("--verify-compile") {
                Description = "Compile the generated C# with the .NET SDK after writing it and fail when it does not build. Off by default; adds build time.",
            };
            command.Options.Add(verifyCompileOption);
        }

        Option<string[]>? languageOption = null;
        Option<string[]>? schemaOption = null;
        Option<string[]>? lengthSemanticsOption = null;
        Option<string[]>? frameworkOption = null;
        Option<string[]>? referenceOption = null;
        Option<string[]>? langVersionOption = null;
        Option<string[]>? defineOption = null;
        if (!build) {
            languageOption = ValueOption("--lang", "csharp or plsql for a source package path.");
            languageOption.OneOf(PackageInput.CSharp, PackageInput.PlSql);
            schemaOption = ValueOption("--schema", "Schema file that types PL/SQL's tables (repeatable).");
            lengthSemanticsOption = ValueOption("--length-semantics", "What a PL/SQL character length without a unit counts: byte or char.");
            lengthSemanticsOption.OneOf("byte", "char");
            frameworkOption = ValueOption("--framework", "Target framework to evaluate a .csproj for; needed when it has several.");
            referenceOption = ValueOption("--reference", "Assembly, or directory of assemblies, a C# file or directory compiles against (repeatable).");
            langVersionOption = ValueOption("--lang-version", "C# language version of a file or directory.");
            defineOption = ValueOption("--define", "Preprocessor symbol for a file or directory (repeatable).");
            foreach (var option in (Option[])[languageOption, schemaOption, lengthSemanticsOption, frameworkOption, referenceOption, langVersionOption, defineOption])
                command.Options.Add(option);
        }

        Option<string[]>? artifactOption = null;
        if (build) {
            artifactOption = ValueOption("--artifact",
                "Artifact type to write (repeatable): file, analysis-report, json-schema, json-ld, shacl, html, markdown.");
            command.Options.Add(artifactOption);
        }

        command.SetAction(parseResult => {
            var options = new Options {
                Command = name,
                Out = outOption is null ? "./poly-out" : LastValue(parseResult, outOption) ?? "./poly-out",
                Seed = LastValue(parseResult, seedOption),
                Target = LastValue(parseResult, targetOption),
                Format = LastValue(parseResult, formatOption) ?? "text",
                WarnAsError = parseResult.GetValue(warnOption) || parseResult.GetValue(failOnWarningOption),
                Verbosity = LastValue(parseResult, verbosityOption) switch {
                    "info" or "information" => Severities.Information,
                    "hint" => Severities.Hint,
                    _ => Severities.Warning,
                },
                VerifyCompile = verifyCompileOption is not null && parseResult.GetValue(verifyCompileOption),
                Language = languageOption is null ? null : LastValue(parseResult, languageOption),
                LengthSemantics = lengthSemanticsOption is null ? null : LastValue(parseResult, lengthSemanticsOption),
                Framework = frameworkOption is null ? null : LastValue(parseResult, frameworkOption),
                LangVersion = langVersionOption is null ? null : LastValue(parseResult, langVersionOption),
            };
            if (schemaOption is not null)
                options.Schemas.AddRange(parseResult.GetValue(schemaOption) ?? []);
            if (referenceOption is not null)
                options.References.AddRange(parseResult.GetValue(referenceOption) ?? []);
            if (defineOption is not null)
                options.Defines.AddRange(parseResult.GetValue(defineOption) ?? []);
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
        var codeRoot = ValueOption("--code-root", "Also serve poly_conversions, poly_analyze and poly_impact, which read source files in this directory and nothing outside it.");
        codeRoot.Validators.Add(result => {
            if (result.Tokens.Count > 1 || result.IdentifierTokenCount > 1)
                result.AddError("--code-root is given once.");
        });
        command.Options.Add(codeRoot);
        var allowProjectEval = new Option<bool>("--allow-project-eval") {
            Description = "With --code-root, let poly_conversions and poly_analyze evaluate .csproj files inside the root with MSBuild, which runs that project's build logic and imports above the root and resolves project references, framework, ImplicitUsings, DefineConstants and Nullable; analyzer and AdditionalFiles items leading outside the root are skipped and listed in coverage. Off by default: a .csproj is then refused.",
        };
        command.Options.Add(allowProjectEval);
        command.SetAction(async (parseResult, cancellationToken) => {
            Func<ConversionsRequest, CancellationToken, Task<ConversionsAnswer>>? conversions = null;
            Func<AnalyzeRequest, CancellationToken, Task<AnalyzeAnswer>>? analyze = null;
            Func<ImpactRequest, CancellationToken, Task<ImpactAnswer>>? impact = null;
            var allowProjectEvaluation = parseResult.GetValue(allowProjectEval);
            if (allowProjectEvaluation && LastValue(parseResult, codeRoot) is null) {
                parseResult.InvocationConfiguration.Error.WriteLine("poly: --allow-project-eval needs --code-root.");
                return 1;
            }
            if (LastValue(parseResult, codeRoot) is { } directory) {
                try {
                    var root = new CodeRoot(directory, allowProjectEvaluation: allowProjectEvaluation);
                    conversions = new ConversionsTool(Conversions(), root).AnswerAsync;
                    analyze = new AnalyzeTool(Analyze(), root).AnswerAsync;
                    impact = new ImpactTool(new ImpactQueries(allowProjectEvaluation, root)).AnswerAsync;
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
                conversions: conversions,
                analyze: analyze,
                impact: impact,
                allowProjectEvaluation: allowProjectEvaluation);
            return 0;
        });
        return command;
    }

    internal static Option<string[]> FormatOption(string description, params string[] more) {
        var option = ValueOption("--format", description);
        option.OneOf(["text", "json", .. more]);
        return option;
    }

    /// <summary>The one seed option and validator shared by build, check and simulate.</summary>
    internal static Option<string[]> SeedOption() {
        var option = ValueOption("--seed",
            "Seed library set: default implicit set [storage, persistence]; authoring: alias for it; language: no ids.");
        option.Validators.Add(result => {
            var values = result.GetValueOrDefault<string[]>();
            if (values is not { Length: > 0 })
                return;
            var value = values[^1];
            if (string.IsNullOrWhiteSpace(value)) {
                result.AddError("Unknown seed ''. Valid values: authoring, language. Omit --seed for the implicit set [storage, persistence].");
                return;
            }
            if (ProductCatalog.Catalog.TrySeed(value) is SeedFailure)
                result.AddError($"Unknown seed '{value}'. Valid values: authoring, language. Omit --seed for the implicit set [storage, persistence].");
        });
        return option;
    }

    /// <summary>The one target option and validator shared by build, check and simulate.</summary>
    internal static Option<string[]> TargetOption() {
        var option = ValueOption("--target", "Host target (for example posix); an unknown id is DSL0005.");
        option.Validators.Add(result => {
            if (result.Tokens.Count == 0)
                return;
            foreach (var value in result.GetValueOrDefault<string[]>() ?? []) {
                if (string.IsNullOrWhiteSpace(value))
                    result.AddError("--target needs a value.");
            }
        });
        return option;
    }

    /// <summary>The text verbosity option shared by build and check.</summary>
    internal static Option<string[]> VerbosityOption() {
        var option = ValueOption("--verbosity", "Text verbosity: info or hint (default warning).");
        option.Validators.Add(result => {
            if (result.Tokens.Count == 0)
                return;
            foreach (var value in result.GetValueOrDefault<string[]>() ?? []) {
                if (value is not ("info" or "information" or "hint"))
                    result.AddError($"Unknown verbosity '{value}'. Use info or hint.");
            }
        });
        return option;
    }

    /// <summary>The one <c>--out</c> option, with <c>-o</c> as its alias.</summary>
    internal static Option<string[]> OutOption(string description) => ValueOption("--out", description, "-o");

    /// <summary>A positional path argument that rejects option-looking tokens with a clear suggestion.</summary>
    internal static Argument<string[]> PathsArgument(Command command, string name, string description) {
        var argument = new Argument<string[]>(name) {
            Description = description,
            Arity = ArgumentArity.ZeroOrMore,
        };
        argument.Validators.Add(result => RejectUnknownOptions(command, result));
        return argument;
    }

    /// <summary>A single positional path argument that rejects option-looking tokens with a clear suggestion.</summary>
    internal static Argument<string> PathArgument(Command command, string name, string description) {
        var argument = new Argument<string>(name) { Description = description };
        argument.Validators.Add(result => RejectUnknownOptions(command, result));
        return argument;
    }

    /// <summary>The shared rejection for a positional token that names an unknown option.</summary>
    internal static void RejectUnknownOptions(Command command, ArgumentResult result) {
        foreach (var token in result.Tokens) {
            if (token.Value is { Length: > 1 } value && value[0] == '-')
                result.AddError(UnknownOptionMessage(command, value));
        }
    }

    /// <summary>Rewrites a System.CommandLine unrecognized-option error into the shared unknown-option message.</summary>
    internal static string ParseErrorMessage(Command command, string message) {
        const string marker = "Unrecognized command or argument";
        if (!message.StartsWith(marker, StringComparison.Ordinal))
            return message;
        var start = message.IndexOf('\'');
        var end = start >= 0 ? message.IndexOf('\'', start + 1) : -1;
        if (start < 0 || end <= start)
            return message;
        var token = message[(start + 1)..end];
        return token.Length > 1 && token[0] == '-' ? UnknownOptionMessage(command, token) : message;
    }

    /// <summary>An unknown-option message naming the token and the nearest accepted option, when there is one.</summary>
    internal static string UnknownOptionMessage(Command command, string value) {
        var candidates = command.Options
            .SelectMany(option => option.Aliases.Prepend(option.Name))
            .Where(name => name.StartsWith('-') && name is not ("-?" or "-h" or "--help"))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var nearest = candidates
            .Select(name => (Name: name, Distance: EditDistance(value, name)))
            .OrderBy(pair => pair.Distance)
            .ThenBy(pair => pair.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        var threshold = Math.Max(1, value.Length / 3);
        var suggestion = nearest.Name is not null && nearest.Distance <= threshold
            ? $" Did you mean '{nearest.Name}'?"
            : "";
        var help = string.Equals(command.Name, "poly", StringComparison.Ordinal)
            ? "poly --help"
            : $"poly {command.Name} --help";
        return $"Unknown option '{value}'.{suggestion} Run '{help}' to see the accepted options.";
    }

    private static int EditDistance(string left, string right) {
        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        for (var i = 1; i <= left.Length; i++) {
            var current = new int[right.Length + 1];
            current[0] = i;
            for (var j = 1; j <= right.Length; j++) {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            previous = current;
        }
        return previous[right.Length];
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

    internal static Option<string[]> ValueOption(string name, string description, params string[] aliases) {
        var option = new Option<string[]>(name, aliases) {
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
