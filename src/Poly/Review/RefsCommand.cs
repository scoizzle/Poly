using System.CommandLine;
using System.CommandLine.Help;
using System.Text;
using System.Text.Json;

using Poly.Extensions.CSharp.Roslyn;
using Poly.Hosting.Conversions;

namespace Poly.Hosting.Review;

/// <summary><c>poly refs</c>: declaration, reference and call sites for one C# symbol in a package.</summary>
internal static class RefsCommand {
    internal static Command Create() {
        var command = new Command("refs",
            "Find declarations, references and call sites of a C# symbol in a file, project or directory.");
        command.Options.Add(new HelpOption());

        var symbol = new Argument<string>("symbol") {
            Description = "The symbol name, qualified member (Type.Member) or signature (Type.Member(int)).",
        };
        var path = new Argument<string>("path") {
            Description = "A C# file, .csproj or directory.",
        };
        command.Arguments.Add(symbol);
        command.Arguments.Add(path);

        var format = PolyCommand.FormatOption("Output format: text or json (default text).");
        var callers = new Option<bool>("--callers") {
            Description = "Only call sites (invocations of the symbol).",
        };
        var framework = PolyCommand.ValueOption("--framework", "Target framework to evaluate a .csproj for; needed when it has several.");
        var references = PolyCommand.ValueOption("--reference", "Assembly, or directory of assemblies, a C# file or directory compiles against (repeatable).");
        var langVersion = PolyCommand.ValueOption("--lang-version", "C# language version of a file or directory.");
        var defines = PolyCommand.ValueOption("--define", "Preprocessor symbol for a file or directory (repeatable).");
        foreach (var option in (Option[])[format, callers, framework, references, langVersion, defines])
            command.Options.Add(option);

        command.SetAction(async (parseResult, cancellationToken) => {
            var stdout = parseResult.InvocationConfiguration.Output;
            var stderr = parseResult.InvocationConfiguration.Error;
            var symbolValue = parseResult.GetValue(symbol)!;
            var pathValue = parseResult.GetValue(path)!;
            if ((File.Exists(symbolValue) || Directory.Exists(symbolValue))
                && !File.Exists(pathValue) && !Directory.Exists(pathValue)) {
                (symbolValue, pathValue) = (pathValue, symbolValue);
            }
            try {
                var input = new PackageInput(pathValue) {
                    Language = PackageInput.CSharp,
                    Framework = PolyCommand.LastValue(parseResult, framework),
                    References = parseResult.GetValue(references) ?? [],
                    LangVersion = PolyCommand.LastValue(parseResult, langVersion),
                    Defines = parseResult.GetValue(defines) ?? [],
                };
                var request = await ReviewCommandSupport.CSharpRequestAsync(input, cancellationToken);
                var answer = CSharpReviewQueries.References(request, symbolValue, cancellationToken);
                var hits = parseResult.GetValue(callers)
                    ? [.. answer.References.Where(static hit => hit.Kind == "call")]
                    : answer.References;
                stdout.Write(ReviewCommandSupport.Format(parseResult, format) == ReviewCommandSupport.JsonFormat
                    ? Json(answer, hits)
                    : Text(answer, hits));
                return 0;
            }
            catch (KeyNotFoundException ex) {
                return ReviewCommandSupport.UsageError(stderr, ex.Message);
            }
            catch (InvalidOperationException ex) {
                return ReviewCommandSupport.UsageError(stderr, ex.Message);
            }
            catch (PackageInputException ex) {
                return ReviewCommandSupport.UsageError(stderr, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException) {
                return ReviewCommandSupport.UsageError(stderr, ex.Message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                stderr.WriteLine("poly: cancelled.");
                return 2;
            }
        });
        return command;
    }

    private static string Json(CSharpReferenceAnswer answer, IReadOnlyList<CSharpReferenceHit> hits) =>
        JsonSerializer.Serialize(new {
            query = answer.Query,
            symbol = answer.Symbol,
            symbolKind = answer.SymbolKind,
            count = hits.Count,
            references = hits.Select(static hit => new {
                file = hit.File,
                line = hit.Line,
                column = hit.Column,
                endLine = hit.EndLine,
                endColumn = hit.EndColumn,
                kind = hit.Kind,
                text = hit.Text,
                member = hit.Member,
            }),
        }, Poly.Hosting.Analyze.AnalyzeReport.JsonOptions) + "\n";

    private static string Text(CSharpReferenceAnswer answer, IReadOnlyList<CSharpReferenceHit> hits) {
        var text = new StringBuilder();
        if (hits.Count == 0) {
            text.Append("no references for ").Append(answer.Symbol).Append('\n');
            return text.ToString();
        }
        foreach (var hit in hits) {
            if (hit.Kind == "declaration (metadata)") {
                text.Append($"declaration (metadata) {hit.File}\n");
                continue;
            }
            text.Append($"{hit.File}:{hit.Line}:{hit.Column}  {hit.Kind}  {answer.Symbol}")
                .Append(hit.Member is null ? "" : $"  in {hit.Member}")
                .Append('\n');
        }
        return text.ToString();
    }
}
