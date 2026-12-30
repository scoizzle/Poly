using System.CommandLine;
using System.CommandLine.Help;
using System.Text.Json;

using Poly.Diagnostics;
using Poly.Extensions.CSharp;

namespace Poly.Hosting.Review;

/// <summary>
/// <c>poly eval</c>: evaluate a C# snippet through the shared Poly analyzer and VM, reporting
/// the folded node, the result type and the runtime value.
/// </summary>
internal static class EvalCommand {
    internal static Command Create(PolyIo io) {
        var command = new Command("eval",
            "Analyze, fold and execute a C# snippet with Poly's interpreter.");
        command.Options.Add(new HelpOption());

        var snippet = new Argument<string?>("snippet") {
            Description = "The C# snippet to evaluate. With no snippet and piped stdin, stdin is the snippet.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        command.Arguments.Add(snippet);
        var expression = PolyCommand.ValueOption("--expr", "The C# snippet to evaluate (alternative to the positional argument).");
        var format = PolyCommand.FormatOption("Output format: text or json (default text).");
        command.Options.Add(expression);
        command.Options.Add(format);

        command.SetAction(async (parseResult, cancellationToken) => {
            await Task.CompletedTask;
            _ = cancellationToken;
            var stdout = parseResult.InvocationConfiguration.Output;
            var stderr = parseResult.InvocationConfiguration.Error;
            try {
                var snippetValue = PolyCommand.LastValue(parseResult, expression) ?? parseResult.GetValue(snippet);
                if (string.IsNullOrWhiteSpace(snippetValue)) {
                    if (!io.StdinRedirected)
                        throw new ArgumentException("provide a C# snippet or pipe it on stdin.");
                    snippetValue = io.Stdin.ReadToEnd();
                }
                if (string.IsNullOrWhiteSpace(snippetValue))
                    throw new ArgumentException("the C# snippet is empty.");
                using var evalSpan = PolyTracing.Start("query.eval");
                var result = CSharpScript.Evaluate(snippetValue);
                evalSpan?.SetTag("success", result.Success);
                evalSpan?.SetTag("diagnostics", result.Diagnostics.Count);
                if (evalSpan is not null && !result.Success)
                    PolyTracing.RecordError(evalSpan, result.Diagnostics.FirstOrDefault()?.Message ?? "evaluation failed");
                var json = ReviewCommandSupport.Format(parseResult, format) == ReviewCommandSupport.JsonFormat;
                if (json) {
                    stdout.Write(JsonSerializer.Serialize(new {
                        success = result.Success,
                        foldedNode = result.FoldedNode,
                        resultType = result.ResultType,
                        value = result.Value,
                        diagnostics = result.Diagnostics.Select(static diagnostic => new {
                            severity = diagnostic.Severity,
                            code = diagnostic.Code,
                            message = diagnostic.Message,
                            line = diagnostic.Line,
                            column = diagnostic.Column,
                            endLine = diagnostic.EndLine,
                            endColumn = diagnostic.EndColumn,
                        }),
                    }, Poly.Hosting.Analyze.AnalyzeReport.JsonOptions) + "\n");
                }
                else if (result.Success) {
                    stdout.WriteLine($"folded: {result.FoldedNode}");
                    stdout.WriteLine($"result type: {result.ResultType ?? "unknown"}");
                    stdout.WriteLine($"value: {result.Value}");
                }
                else {
                    foreach (var diagnostic in result.Diagnostics) {
                        var position = diagnostic.Line is { } line && diagnostic.Column is { } column ? $"{line}:{column}" : "-";
                        stdout.WriteLine($"{position}  {diagnostic.Severity}{(diagnostic.Code is null ? "" : " " + diagnostic.Code)}  {diagnostic.Message}");
                    }
                }
                return result.Success ? 0 : 1;
            }
            catch (ArgumentException ex) {
                return ReviewCommandSupport.UsageError(stderr, ex.Message);
            }
        });
        return command;
    }
}
