using System.CommandLine;
using System.CommandLine.Help;
using System.Text;
using System.Text.Json;

using Poly.DomainModeling.Queries;
using Poly.Hosting.Conversions;

namespace Poly.Hosting.Review;

/// <summary><c>poly dead</c>: unreachable stages and subscriptions and never-assigned properties in .poly domains.</summary>
internal static class DeadCommand {
    internal static Command Create(PolyIo io) {
        var command = new Command("dead",
            "Report unreachable stages, subscriptions that can never fire, and never-assigned properties in .poly domains.");
        command.Options.Add(new HelpOption());

        var paths = new Argument<string[]>("paths") {
            Description = "A .poly file or a directory of *.poly files. With no path and piped stdin, stdin is one document.",
            Arity = ArgumentArity.ZeroOrMore,
        };
        command.Arguments.Add(paths);
        var format = PolyCommand.FormatOption("Output format: text or json (default text).");
        command.Options.Add(format);

        command.SetAction(async (parseResult, cancellationToken) => {
            await Task.CompletedTask;
            var stdout = parseResult.InvocationConfiguration.Output;
            var stderr = parseResult.InvocationConfiguration.Error;
            try {
                var inputs = new List<(string File, string Text)>();
                var pathValues = parseResult.GetValue(paths) ?? [];
                if (pathValues.Length == 0) {
                    if (!io.StdinRedirected)
                        throw new PackageInputException("provide a .poly file or directory, or pipe a document on stdin.");
                    inputs.Add(("<stdin>", io.Stdin.ReadToEnd()));
                }
                else {
                    foreach (var path in pathValues) {
                        if (Directory.Exists(path)) {
                            foreach (var file in Directory.EnumerateFiles(path, "*.poly", SearchOption.TopDirectoryOnly)
                                         .OrderBy(static file => file, StringComparer.Ordinal))
                                inputs.Add((file, File.ReadAllText(file)));
                        }
                        else if (File.Exists(path)) {
                            if (!path.EndsWith(".poly", StringComparison.OrdinalIgnoreCase))
                                throw new PackageInputException($"{path}: not a .poly file.");
                            inputs.Add((path, File.ReadAllText(path)));
                        }
                        else {
                            throw new PackageInputException($"no such file or directory: {path}");
                        }
                    }
                    if (inputs.Count == 0)
                        throw new PackageInputException("no .poly files found.");
                }

                var compiler = Options.CreateCompiler(seed: null);
                var results = new List<(string File, string Domain, DomainDeadReport Report)>();
                foreach (var (file, text) in inputs) {
                    cancellationToken.ThrowIfCancellationRequested();
                    var compiled = compiler.Analyze(text, file, cancellationToken);
                    if (compiled.Domain is not { } domain || compiled.Diagnostics.Any(static diagnostic => diagnostic.IsError)) {
                        var errors = string.Join("; ", compiled.Diagnostics
                            .Where(static diagnostic => diagnostic.IsError)
                            .Select(static diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));
                        throw new PackageInputException($"{file}: cannot analyze: {errors}");
                    }
                    results.Add((file, domain.Name, DomainDeadQueries.Analyze(domain)));
                }

                stdout.Write(ReviewCommandSupport.Format(parseResult, format) == ReviewCommandSupport.JsonFormat
                    ? Json(results)
                    : Text(results));
                return 0;
            }
            catch (PackageInputException ex) {
                return ReviewCommandSupport.UsageError(stderr, ex.Message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                stderr.WriteLine("poly: cancelled.");
                return 2;
            }
        });
        return command;
    }

    private static string Json(IReadOnlyList<(string File, string Domain, DomainDeadReport Report)> results) {
        var issues = results.SelectMany(result => result.Report.Issues.Select(issue => (result.File, result.Domain, Issue: issue))).ToList();
        return JsonSerializer.Serialize(new {
            summary = new {
                files = results.Count,
                issues = issues.Count,
                unreachableStages = results.Sum(static result => result.Report.UnreachableStages.Count),
                unreachableSubscriptions = results.Sum(static result => result.Report.UnreachableSubscriptions.Count),
                neverAssignedProperties = results.Sum(static result => result.Report.NeverAssignedProperties.Count),
            },
            files = results.Select(static result => new { file = result.File, domain = result.Domain }),
            issues = issues.Select(static item => new {
                file = item.File,
                domain = item.Domain,
                kind = item.Issue.Kind,
                entity = item.Issue.Entity,
                stage = item.Issue.Stage,
                property = item.Issue.Property,
                path = item.Issue.ElementPath,
                message = item.Issue.Message,
            }),
        }, Poly.Hosting.Analyze.AnalyzeReport.JsonOptions) + "\n";
    }

    private static string Text(IReadOnlyList<(string File, string Domain, DomainDeadReport Report)> results) {
        var text = new StringBuilder();
        var count = 0;
        foreach (var (file, domain, report) in results) {
            foreach (var issue in report.Issues) {
                count++;
                var target = issue.Stage is { } stage ? $"{issue.Entity}.{stage}"
                    : issue.Property is { } property ? $"{issue.Entity}.{property}"
                    : issue.Entity;
                text.Append(file).Append("  ").Append(issue.Kind).Append("  ").Append(target)
                    .Append("  ").Append(issue.Message).Append('\n');
            }
        }
        var stages = results.Sum(static result => result.Report.UnreachableStages.Count);
        var subscriptions = results.Sum(static result => result.Report.UnreachableSubscriptions.Count);
        var properties = results.Sum(static result => result.Report.NeverAssignedProperties.Count);
        if (count == 0)
            text.Append("no dead or unreachable domain facts.\n");
        text.Append($"summary: {count} issue(s): {stages} unreachable stage(s), {subscriptions} unreachable subscription(s), "
            + $"{properties} never-assigned property(ies)\n");
        return text.ToString();
    }
}
