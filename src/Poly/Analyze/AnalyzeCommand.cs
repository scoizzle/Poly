using System.CommandLine;
using System.CommandLine.Help;

using Poly.Extensions.Ingestion;
using Poly.Hosting.Conversions;

namespace Poly.Hosting.Analyze;

/// <summary>The <c>analyze</c> command: every analysis finding in a source package, and what was not covered.</summary>
internal static class AnalyzeCommand {
    internal static Command Create(params IEnumerable<ISourcePackageFrontEnd> frontEnds) => Create(new AnalyzeQueries(frontEnds));

    internal static Command Create(AnalyzeQueries queries) {
        var command = new Command("analyze",
            "Cross-boundary domain and invariant validation: list every analysis finding (type conversions, failure paths "
            + "and data-contract disagreements) in C# or PL/SQL source, and what was not covered. "
            + "A project is evaluated with MSBuild, which runs that project's build logic; before analyzing a .csproj, "
            + "restore and build it in the same configuration and framework, for example: "
            + "dotnet build <project> -c Debug (or pass --configuration Release after building Release). "
            + "Exit codes: 0 complete (or no requested failure condition), 1 usage, bad path, failed evaluation, "
            + "or a --fail-on/--require-complete condition failed, 2 unexpected failure, "
            + "3 partial by default (the coverage ledger has entries).");
        command.Options.Add(new HelpOption());

        var path = PolyCommand.PathArgument(command, "path",
            "A .cs file, a .csproj, a PL/SQL file (.pks, .pkb, .pls, .plb, .prc, .fnc) or a directory (every such source file below it, except in bin, obj, node_modules and dot directories; no process is started).");
        command.Arguments.Add(path);

        var language = PolyCommand.ValueOption("--lang", "csharp or plsql. Needed for a .sql file and a directory that holds .sql files or both languages; with plsql, .sql files count.");
        language.OneOf(PackageInput.CSharp, PackageInput.PlSql);
        var schemas = PolyCommand.ValueOption("--schema", "Schema file that types PL/SQL's tables: DDL (.sql), or an ALL_TAB_COLUMNS export (.csv, .json) (repeatable). With --contract, a C# package may carry schema files too.");
        var lengthSemantics = PolyCommand.ValueOption("--length-semantics", "What a PL/SQL character length without a unit counts: byte or char (default byte). With --contract, also applies to schema files a C# package carries.");
        lengthSemantics.OneOf("byte", "char");
        var framework = PolyCommand.ValueOption("--framework", "Target framework to evaluate a .csproj for; needed when it has several.");
        var configuration = PolyCommand.ValueOption("--configuration", "MSBuild configuration to evaluate a .csproj for (default: Debug when built, otherwise the sole built configuration such as Release). Build the project and its references in that configuration first: dotnet build <project> -c <configuration>.");
        var references = PolyCommand.ValueOption("--reference", "Assembly, or directory of assemblies, a C# file or directory compiles against besides the .NET runtime (repeatable).");
        var langVersion = PolyCommand.ValueOption("--lang-version", "C# language version of a file or directory.");
        var defines = PolyCommand.ValueOption("--define", "Preprocessor symbol for a file or directory (repeatable).");
        var factKinds = PolyCommand.ValueOption("--fact", "Only findings of this fact kind: conversion, failure-path or data-contract (repeatable; any may match).");
        factKinds.Validators.Add(result => Validate(result, factKinds.Name, AnalyzeFilter.ParseFactKind, AnalyzeFilter.FactKindNames));
        var kinds = PolyCommand.ValueOption("--kind", $"Only findings of this kind (repeatable; any may match): {string.Join(", ", AnalyzeFilter.KindNames)}.");
        kinds.Validators.Add(result => Validate(result, kinds.Name, AnalyzeFilter.ParseKind, AnalyzeFilter.KindNames));
        var sites = PolyCommand.ValueOption("--site", "Only findings at this site, for example assignment or csharp.catch.empty (repeatable; any may match).");
        var categories = PolyCommand.ValueOption("--category", "Only this category and the ones below it, for example csharp.numeric (repeatable; any may match).");
        var traits = PolyCommand.ValueOption("--trait", $"Only findings with this trait (repeatable; all must match): {string.Join(", ", AnalyzeFilter.TraitNames)}.");
        traits.Validators.Add(result => Validate(result, traits.Name, AnalyzeFilter.ParseTrait, AnalyzeFilter.TraitNames));
        var severities = PolyCommand.ValueOption("--severity", "Only findings with this severity: warning, hint or information (repeatable; any may match).");
        severities.Validators.Add(result => Validate(result, severities.Name, AnalyzeFilter.ParseSeverity, AnalyzeFilter.SeverityNames));
        var members = PolyCommand.ValueOption("--member", "Only findings in this qualified member (repeatable; any exact match).");
        var pathFilter = PolyCommand.ValueOption("--path", "Only findings in this package-relative path or under this directory (repeatable; * and ? match a file name).");
        var signal = PolyCommand.ValueOption("--signal", "Severity preset: all (default), warning/warnings, hint/hints (warning and hint), or test (failure-path findings at warning severity; combine with --summary to tame test projects).");
        signal.OneOf("all", "warning", "warnings", "hint", "hints", "test");
        var failOn = PolyCommand.ValueOption("--fail-on", "Exit 1 instead of 3 when a condition fails: findings (any matched finding), coverage (incomplete coverage), or both.");
        failOn.OneOf("findings", "coverage", "both");
        var requireComplete = new Option<bool>("--require-complete") { Description = "Same as --fail-on coverage: exit 1 when coverage is incomplete." };
        var summary = new Option<bool>("--summary") { Description = "Print only summary counts and the compact coverage summary, not every finding or ledger entry." };
        var allowProjectEval = new Option<bool>("--allow-project-eval") {
            Description = "Accepted for parity with 'poly mcp --code-root --allow-project-eval'; poly analyze always evaluates a .csproj with MSBuild.",
        };
        var limit = new Option<int?>("--limit") { Description = "List at most this many matched findings (the summary still counts every match)." };
        limit.Validators.Add(result => {
            if (result.GetValueOrDefault<int?>() is <= 0)
                result.AddError("--limit must be a positive integer.");
        });
        var providerPaths = PolyCommand.ValueOption("--provider-path", "A provider source package (.cs file, .csproj or directory; or PL/SQL file or directory) to join across a boundary; its findings are not listed, only its callable summaries and failure paths feed the join (repeatable). --lang, --framework, --reference, --lang-version, --define, --schema and --length-semantics also apply to every provider package.");
        var contractOption = new Option<string?>("--contract") {
            Description = "Explicit data-contract map JSON file (at most 1 MiB); requires a C# package path (pass PL/SQL with --provider-path). Strict schema: {\"version\":1,\"contracts\":[{\"csharp\":\"Ns.Type.Prop\",\"column\":\"ODPT.TABLE.COLUMN\",\"plsql\":[\"PKG.PROC.X\"]}]}; column and/or plsql are optional targets. Malformed, duplicate or unknown-property maps are refused; unknown or ambiguous C# property targets are refused. Schema files may then be given for C# packages.",
        };
        var dimensions = PolyCommand.ValueOption("--dimension", $"Only data-contract findings on this dimension (repeatable; any may match, case-insensitive): {string.Join(", ", AnalyzeFilter.DimensionNames)}.");
        dimensions.Validators.Add(result => Validate(result, dimensions.Name, AnalyzeFilter.ParseDimension, AnalyzeFilter.DimensionNames));
        var tables = PolyCommand.ValueOption("--table", "Only data-contract findings on this table, [OWNER.]TABLE (repeatable; any may match, case-insensitive).");
        var columns = PolyCommand.ValueOption("--column", "Only data-contract findings on this column (repeatable; any may match, case-insensitive).");
        var boundaryOption = new Option<string?>("--boundary") {
            Description = "Explicit boundary map JSON file (at most 1 MiB). Strict schema: {\"version\":1,\"edges\":[{\"consumer\":\"C.M\",\"site\":\"csharp.boundary.dbcommand-text\",\"provider\":\"PKG.PROC\"}]}; consumer and site are optional, provider names a provider member, signature or providerCallableId. Malformed, duplicate, missing-provider or conflicting maps are refused or ledgered, never guessed. A matching edge uses declared evidence even for dynamic command text; call-free literal SQL is not a coverage gap.",
        };
        var acrossBoundary = new Option<bool>("--across-boundary") { Description = "Only boundary reachability findings derived across consumer and provider packages." };
        var consumers = PolyCommand.ValueOption("--consumer", "Only boundary findings for this consumer member or consumer callable id (repeatable; any exact match).");
        var providers = PolyCommand.ValueOption("--provider", "Only boundary findings for this provider member or provider callable id (repeatable; any exact match).");
        var implicitOnly = new Option<bool>("--implicit-only") { Description = "Only conversions the source does not write." };
        var lossy = new Option<bool>("--lossy") { Description = "Only lossy conversions (same as --trait lossy)." };
        var from = PolyCommand.ValueOption("--from", "Only conversions from this type: its whole spelling, or its family (VARCHAR2 for VARCHAR2(10)).");
        var to = PolyCommand.ValueOption("--to", "Only conversions to this type, matched like --from.");
        var format = PolyCommand.FormatOption("Output format: text, json or sarif (default text).", "sarif");
        var json = new Option<bool>("--json") { Description = "Same as --format json." };
        foreach (var option in (Option[])[
            language, schemas, lengthSemantics, framework, configuration, references, langVersion, defines,
            factKinds, kinds, sites, categories, traits, severities, members, pathFilter, signal, failOn,
            requireComplete, summary, limit, allowProjectEval,
            providerPaths, boundaryOption, acrossBoundary, consumers, providers,
            contractOption, dimensions, tables, columns,
            implicitOnly, lossy, from, to, format, json,
        ])
            command.Options.Add(option);
        command.Validators.Add(result => {
            if (result.GetValue(json) && result.GetValue(format) is [.., not "json"])
                result.AddError("--json and another --format exclude each other.");
        });

        command.SetAction(async (parseResult, cancellationToken) => {
            var stdout = parseResult.InvocationConfiguration.Output;
            var stderr = parseResult.InvocationConfiguration.Error;
            var selectedSignal = PolyCommand.LastValue(parseResult, signal) ?? "all";
            IReadOnlyList<string> signalSeverities = selectedSignal switch {
                "warning" or "warnings" => ["warning"],
                "hint" or "hints" => ["warning", "hint"],
                "test" => ["warning"],
                _ => [],
            };
            IReadOnlyList<string> signalFacts = selectedSignal == "test" ? [AnalysisFactKinds.FailurePath] : [];
            var explicitFacts = parseResult.GetValue(factKinds) ?? [];
            var explicitSeverities = parseResult.GetValue(severities) ?? [];
            var filter = new AnalyzeFilter {
                FactKinds = explicitFacts.Length > 0 ? [.. explicitFacts.Select(static value => AnalyzeFilter.ParseFactKind(value)!)] : signalFacts,
                Kinds = [.. (parseResult.GetValue(kinds) ?? []).Select(static value => AnalyzeFilter.ParseKind(value)!)],
                Sites = parseResult.GetValue(sites) ?? [],
                Categories = parseResult.GetValue(categories) ?? [],
                Traits = [.. (parseResult.GetValue(traits) ?? []).Select(static value => AnalyzeFilter.ParseTrait(value)!)],
                Severities = explicitSeverities.Length > 0
                    ? [.. explicitSeverities.Select(static value => AnalyzeFilter.ParseSeverity(value)!)]
                    : signalSeverities,
                Members = parseResult.GetValue(members) ?? [],
                Paths = parseResult.GetValue(pathFilter) ?? [],
                Consumers = parseResult.GetValue(consumers) ?? [],
                Providers = parseResult.GetValue(providers) ?? [],
                Dimensions = [.. (parseResult.GetValue(dimensions) ?? []).Select(static value => AnalyzeFilter.ParseDimension(value)!)],
                Tables = parseResult.GetValue(tables) ?? [],
                Columns = parseResult.GetValue(columns) ?? [],
                BoundaryOnly = parseResult.GetValue(acrossBoundary),
                ImplicitOnly = parseResult.GetValue(implicitOnly),
                Lossy = parseResult.GetValue(lossy),
                From = PolyCommand.LastValue(parseResult, from),
                To = PolyCommand.LastValue(parseResult, to),
            };
            var contract = parseResult.GetValue(contractOption);
            var allowSchemas = contract is not null;
            var selectedConfiguration = PolyCommand.LastValue(parseResult, configuration);
            var input = new PackageInput(parseResult.GetValue(path)!) {
                Language = PolyCommand.LastValue(parseResult, language),
                Framework = PolyCommand.LastValue(parseResult, framework),
                Configuration = selectedConfiguration,
                References = parseResult.GetValue(references) ?? [],
                LangVersion = PolyCommand.LastValue(parseResult, langVersion),
                Defines = parseResult.GetValue(defines) ?? [],
                Schemas = parseResult.GetValue(schemas) ?? [],
                LengthSemantics = PolyCommand.LastValue(parseResult, lengthSemantics),
                AllowSchemas = allowSchemas,
            };
            var providerInputs = (parseResult.GetValue(providerPaths) ?? [])
                .Select(provider => new PackageInput(provider) {
                    Language = PolyCommand.LastValue(parseResult, language),
                    Framework = PolyCommand.LastValue(parseResult, framework),
                    Configuration = selectedConfiguration,
                    References = parseResult.GetValue(references) ?? [],
                    LangVersion = PolyCommand.LastValue(parseResult, langVersion),
                    Defines = parseResult.GetValue(defines) ?? [],
                    Schemas = parseResult.GetValue(schemas) ?? [],
                    LengthSemantics = PolyCommand.LastValue(parseResult, lengthSemantics),
                    AllowSchemas = allowSchemas,
                })
                .ToList();
            var boundary = parseResult.GetValue(boundaryOption);
            var options = new AnalyzeOptions(providerInputs, boundary, ContractPath: contract);
            try {
                if (boundary is not null && string.IsNullOrWhiteSpace(boundary))
                    throw new PackageInputException("--boundary needs a file path.");
                if (contract is not null && string.IsNullOrWhiteSpace(contract))
                    throw new PackageInputException("--contract needs a file path.");
                var answer = await queries.RunAsync(input, filter, cancellationToken, options);
                var summaryOnly = parseResult.GetValue(summary);
                var selectedLimit = parseResult.GetValue(limit);
                IReadOnlyList<AnalysisFinding> listed = selectedLimit is { } max && max < answer.Matched.Count
                    ? [.. answer.Matched.Take(max)]
                    : answer.Matched;
                var truncated = selectedLimit is { } cap && cap < answer.Matched.Count;
                var note = truncated && !summaryOnly && listed.Count > 0
                    ? $"Listed: 1 to {listed.Count} of {answer.Matched.Count}"
                    : null;
                var selectedFormat = parseResult.GetValue(json) ? "json" : PolyCommand.LastValue(parseResult, format);
                stdout.Write(selectedFormat switch {
                    "json" => AnalyzeReport.Json(answer, summaryOnly, listed,
                        truncated && !summaryOnly ? listed.Count : null),
                    "sarif" => AnalyzeReport.Sarif(answer, summaryOnly ? [] : listed),
                    _ => AnalyzeReport.Text(answer, listed, note, summaryOnly),
                });
                var failFindings = PolyCommand.LastValue(parseResult, failOn) is "findings" or "both";
                var failCoverage = parseResult.GetValue(requireComplete) || PolyCommand.LastValue(parseResult, failOn) is "coverage" or "both";
                if (failFindings || failCoverage) {
                    var failed = (failFindings && answer.Matched.Count > 0)
                        || (failCoverage && !answer.Result.Coverage.IsComplete);
                    return failed ? 1 : answer.Result.Coverage.IsComplete ? 0 : 3;
                }
                return answer.Result.Coverage.IsComplete ? 0 : 3;
            }
            catch (PackageInputException ex) {
                stderr.WriteLine($"poly: {ex.Message}");
                return 1;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                stderr.WriteLine("poly: cancelled.");
                return 2;
            }
        });
        return command;
    }

    private static void Validate(
        System.CommandLine.Parsing.OptionResult result, string option, Func<string, string?> parse,
        IReadOnlyList<string> names) {
        if (result.Tokens.Count == 0)
            return;
        foreach (var value in result.GetValueOrDefault<string[]>() ?? []) {
            if (parse(value) is null)
                result.AddError($"Unknown value '{value}' of {option}. Use {string.Join(", ", names)}.");
        }
    }
}
