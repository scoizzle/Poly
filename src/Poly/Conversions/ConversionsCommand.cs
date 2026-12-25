using System.CommandLine;
using System.CommandLine.Help;

using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Hosting.Conversions;

/// <summary>The <c>conversions</c> command: every type conversion in a source package, and what was not covered.</summary>
internal static class ConversionsCommand {
    internal static Command Create(params IEnumerable<ISourcePackageFrontEnd> frontEnds) => Create(new ConversionQueries(frontEnds));

    internal static Command Create(ConversionQueries queries) {
        var command = new Command("conversions",
            "List every type conversion in C#, PL/SQL or x86_64 ELF source, and what was not covered. "
            + "A project is evaluated with MSBuild, which runs that project's build logic; "
            + "it must be restored and its references built. "
            + "Exit codes: 0 complete, 1 usage, bad path or failed evaluation, 2 unexpected failure, "
            + "3 partial (the coverage ledger has entries).");
        command.Options.Add(new HelpOption());

        var path = new Argument<string>("path") {
            Description = "A .cs file, a .csproj, a PL/SQL file (.pks, .pkb, .pls, .plb, .prc, .fnc), an x86_64 ELF file or a directory (every such source file below it, except in bin, obj, node_modules and dot directories; no process is started).",
        };
        command.Arguments.Add(path);

        var language = PolyCommand.ValueOption("--lang", "csharp, plsql or x86_64. Needed for a .sql file and a directory that holds .sql files or both languages; with plsql, .sql files count; with x86_64, ELF files count.");
        language.OneOf(PackageInput.CSharp, PackageInput.PlSql, PackageInput.X86_64);
        var schemas = PolyCommand.ValueOption("--schema", "Schema file that types PL/SQL's tables: DDL (.sql), or an ALL_TAB_COLUMNS export (.csv, .json) (repeatable).");
        var lengthSemantics = PolyCommand.ValueOption("--length-semantics", "What a PL/SQL character length without a unit counts: byte or char (default byte).");
        lengthSemantics.OneOf("byte", "char");
        var framework = PolyCommand.ValueOption("--framework", "Target framework to evaluate a .csproj for; needed when it has several.");
        var references = PolyCommand.ValueOption("--reference", "Assembly, or directory of assemblies, a C# file or directory compiles against besides the .NET runtime (repeatable).");
        var langVersion = PolyCommand.ValueOption("--lang-version", "C# language version of a file or directory.");
        var defines = PolyCommand.ValueOption("--define", "Preprocessor symbol for a file or directory (repeatable).");
        var implicitOnly = new Option<bool>("--implicit-only") { Description = "Only conversions the source does not write." };
        var lossy = new Option<bool>("--lossy") { Description = "Same as --trait lossy." };
        var categories = PolyCommand.ValueOption("--category", "Only this category and the ones below it, for example csharp.numeric (repeatable; any may match).");
        var traits = PolyCommand.ValueOption("--trait", $"Only conversions with this trait (repeatable; all must match): {string.Join(", ", ConversionFilter.TraitNames)}.");
        traits.Validators.Add(result => {
            if (result.Tokens.Count == 0)
                return;
            foreach (var value in result.GetValueOrDefault<string[]>() ?? []) {
                if (ConversionFilter.ParseTrait(value) is null)
                    result.AddError($"Unknown trait '{value}'. Use {string.Join(", ", ConversionFilter.TraitNames)}.");
            }
        });
        var sites = PolyCommand.ValueOption("--site", "Only conversions at this site, for example assignment or sql-predicate-column (repeatable; any may match).");
        var from = PolyCommand.ValueOption("--from", "Only conversions from this type: its whole spelling, or its family (VARCHAR2 for VARCHAR2(10)).");
        var to = PolyCommand.ValueOption("--to", "Only conversions to this type, matched like --from.");
        var all = new Option<bool>("--all") { Description = "List unproven narrowings in text output too; it counts them unless --category, --site or --trait asks." };
        var format = PolyCommand.FormatOption("Output format: text, json or sarif (default text).", "sarif");
        var json = new Option<bool>("--json") { Description = "Same as --format json." };
        foreach (var option in (Option[])[
            language, schemas, lengthSemantics, framework, references, langVersion, defines,
            implicitOnly, lossy, categories, traits, sites, from, to, all, format, json,
        ])
            command.Options.Add(option);
        command.Validators.Add(result => {
            if (result.GetValue(json) && result.GetValue(format) is [.., not "json"])
                result.AddError("--json and another --format exclude each other.");
        });

        command.SetAction(async (parseResult, cancellationToken) => {
            var stdout = parseResult.InvocationConfiguration.Output;
            var stderr = parseResult.InvocationConfiguration.Error;
            var filter = new ConversionFilter {
                ImplicitOnly = parseResult.GetValue(implicitOnly),
                Categories = parseResult.GetValue(categories) ?? [],
                Traits = (parseResult.GetValue(traits) ?? []).Aggregate(
                    parseResult.GetValue(lossy) ? ConversionTraits.Lossy : ConversionTraits.None,
                    static (all, name) => all | ConversionFilter.ParseTrait(name)!.Value),
                Sites = parseResult.GetValue(sites) ?? [],
                From = PolyCommand.LastValue(parseResult, from),
                To = PolyCommand.LastValue(parseResult, to),
            };
            var input = new PackageInput(parseResult.GetValue(path)!) {
                Language = PolyCommand.LastValue(parseResult, language),
                Framework = PolyCommand.LastValue(parseResult, framework),
                References = parseResult.GetValue(references) ?? [],
                LangVersion = PolyCommand.LastValue(parseResult, langVersion),
                Defines = parseResult.GetValue(defines) ?? [],
                Schemas = parseResult.GetValue(schemas) ?? [],
                LengthSemantics = PolyCommand.LastValue(parseResult, lengthSemantics),
            };
            try {
                var answer = await queries.RunAsync(input, filter, cancellationToken);
                stdout.Write((parseResult.GetValue(json) ? "json" : PolyCommand.LastValue(parseResult, format)) switch {
                    "json" => ConversionReport.Json(answer),
                    "sarif" => ConversionReport.Sarif(answer),
                    _ => ConversionReport.Text(answer, filter, parseResult.GetValue(all)),
                });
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
}
