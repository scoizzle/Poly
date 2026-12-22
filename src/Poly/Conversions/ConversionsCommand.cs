using System.CommandLine;
using System.CommandLine.Help;

using Poly.Extensions.Ingestion;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Hosting.Conversions;

/// <summary>A path or project the command cannot turn into a package: reported on stderr with exit code 1.</summary>
internal sealed class PackageInputException(string message) : Exception(message);

/// <summary>The <c>conversions</c> command: every type conversion in a source package, and what was not covered.</summary>
internal static class ConversionsCommand {
    internal static Command Create(ISourcePackageFrontEnd frontEnd) {
        var command = new Command("conversions",
            "List every type conversion in C# source, and what was not covered. "
            + "A project is evaluated with MSBuild, which runs that project's build logic; "
            + "it must be restored and its references built. "
            + "Exit codes: 0 complete, 1 usage, bad path or failed evaluation, 2 unexpected failure, "
            + "3 partial (the coverage ledger has entries).");
        command.Options.Add(new HelpOption());

        var path = new Argument<string>("path") {
            Description = "A .cs file, a directory (every *.cs below it, except in bin, obj, node_modules and dot directories; no process is started) or a .csproj.",
        };
        command.Arguments.Add(path);

        var framework = PolyCommand.ValueOption("--framework", "Target framework to evaluate a .csproj for; needed when it has several.");
        var references = PolyCommand.ValueOption("--reference", "Assembly, or directory of assemblies, a file or directory compiles against besides the .NET runtime (repeatable).");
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
        var format = PolyCommand.FormatOption("Output format: text or json (default text).");
        var json = new Option<bool>("--json") { Description = "Same as --format json." };
        foreach (var option in (Option[])[framework, references, langVersion, defines, implicitOnly, lossy, categories, traits, format, json])
            command.Options.Add(option);

        command.SetAction(async (parseResult, cancellationToken) => {
            var stdout = parseResult.InvocationConfiguration.Output;
            var stderr = parseResult.InvocationConfiguration.Error;
            var filter = new ConversionFilter(
                parseResult.GetValue(implicitOnly),
                parseResult.GetValue(categories) ?? [],
                (parseResult.GetValue(traits) ?? []).Aggregate(
                    parseResult.GetValue(lossy) ? ConversionTraits.Lossy : ConversionTraits.None,
                    static (all, name) => all | ConversionFilter.ParseTrait(name)!.Value));
            try {
                var input = new PackageInput(
                    parseResult.GetValue(path)!,
                    PolyCommand.LastValue(parseResult, framework),
                    parseResult.GetValue(references) ?? [],
                    PolyCommand.LastValue(parseResult, langVersion),
                    parseResult.GetValue(defines) ?? [],
                    IncludeExplicit: !filter.ImplicitOnly);
                var request = await input.ToRequestAsync(cancellationToken);
                var result = frontEnd.Ingest(request, cancellationToken);
                var matched = result.Conversions.Where(filter.Matches).ToList();
                stdout.Write(parseResult.GetValue(json) || PolyCommand.LastValue(parseResult, format) == "json"
                    ? ConversionReport.Json(result, matched)
                    : ConversionReport.Text(result, matched));
                return result.Coverage.IsComplete ? 0 : 3;
            }
            catch (PackageInputException ex) {
                stderr.WriteLine($"poly: {ex.Message}");
                return 1;
            }
            catch (ArgumentException ex) when (ex.ParamName == "request") {
                // The front end refuses an option value it does not know, such as a language version.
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

/// <summary>Which conversions are listed. It never changes what the coverage says.</summary>
internal sealed record ConversionFilter(bool ImplicitOnly, IReadOnlyList<string> Categories, ConversionTraits Traits) {
    internal static IReadOnlyList<string> TraitNames { get; } =
        [.. Enum.GetNames<ConversionTraits>().Where(static name => name != nameof(ConversionTraits.None))];

    internal static ConversionTraits? ParseTrait(string text) =>
        TraitNames.FirstOrDefault(name => name.Equals(text.Replace("-", ""), StringComparison.OrdinalIgnoreCase)) is { } name
            ? Enum.Parse<ConversionTraits>(name)
            : null;

    internal bool Matches(ConversionFact fact) =>
        (!ImplicitOnly || fact.IsImplicit)
        && (fact.Traits & Traits) == Traits
        && (Categories.Count == 0 || Categories.Any(category => fact.Category is { } actual
            && (actual == category || actual.StartsWith(category + ".", StringComparison.Ordinal))));
}
