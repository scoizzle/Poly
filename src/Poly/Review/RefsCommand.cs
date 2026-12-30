using System.CommandLine;
using System.CommandLine.Help;

using Poly.Hosting.Conversions;

namespace Poly.Hosting.Review;

/// <summary>
/// <c>poly refs</c>: declaration, grouped references, callers, tests, dependent projects and coverage for one C# symbol
/// across a file, solution, project or directory.
/// </summary>
internal static class RefsCommand {
    internal static Command Create() {
        var command = new Command("refs",
            "Find a C# symbol's declaration, references grouped by project/file/member, call sites, tests that reference it, "
            + "dependent projects and what was not covered, in a file, solution (.slnx), project (.csproj) or directory. "
            + "Ambiguous names return their candidates instead of choosing one.");
        command.Options.Add(new HelpOption());

        var symbol = PolyCommand.PathArgument(command, "symbol",
            "The symbol name, qualified member (Type.Member) or signature (Type.Member(int)).");
        var path = PolyCommand.PathArgument(command, "path", "A C# file, .slnx solution, .csproj project or directory.");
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
                var request = new ImpactQueryRequest(
                    symbolValue, pathValue,
                    PolyCommand.LastValue(parseResult, framework),
                    parseResult.GetValue(references) ?? [],
                    PolyCommand.LastValue(parseResult, langVersion),
                    parseResult.GetValue(defines) ?? [],
                    parseResult.GetValue(callers) ? "callers" : "all",
                    IncludeTests: true);
                var result = await new ImpactQueries().RunAsync(request, cancellationToken);
                var json = ReviewCommandSupport.Format(parseResult, format) == ReviewCommandSupport.JsonFormat;
                if (result.Status != "resolved") {
                    if (result.Mode == "workspace") {
                        if (json) {
                            stdout.Write(ImpactReport.Json(result));
                        }
                        else {
                            var message = ImpactReport.Text(result).TrimEnd('\n');
                            stderr.WriteLine($"poly: {message}");
                        }
                        return 1;
                    }
                    var candidates = result.Candidates.Count == 0
                        ? "" : $" Did you mean: {string.Join(", ", result.Candidates)}?";
                    var reason = result.Status == "ambiguous"
                        ? $"symbol '{result.Query}' is ambiguous{candidates.Replace(" Did you mean: ", ": ")}. Use a qualified name or signature."
                        : $"symbol '{result.Query}' was not found in the package.{candidates}";
                    return ReviewCommandSupport.UsageError(stderr, reason);
                }
                stdout.Write(json ? ImpactReport.Json(result) : ImpactReport.Text(result));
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
}
