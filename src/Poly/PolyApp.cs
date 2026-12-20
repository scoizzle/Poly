using System.CommandLine;
using System.CommandLine.Help;
using System.Diagnostics;

using Poly.Compilation;
using Poly.DomainModeling.Compile;

namespace Poly.Hosting;

/// <summary>The <c>build</c> and <c>check</c> commands. Testable: all I/O is passed in.</summary>
internal static class PolyApp {
    public static int Run(
        string[] args,
        TextReader stdin,
        bool stdinRedirected,
        TextWriter stdout,
        TextWriter stderr) {
        var root = PolyCommand.CreateRoot(new PolyIo(stdin, stdinRedirected));
        try {
            if (args.Length == 0) {
                WriteHelp(root, command: null, stderr);
                return 1;
            }
            var parseResult = Parse(root, args);
            if (parseResult.Errors.Count > 0 && parseResult.Action is not HelpAction) {
                foreach (var error in parseResult.Errors)
                    stderr.WriteLine($"poly: {error.Message}");
                var command = parseResult.CommandResult.Command;
                WriteHelp(root, ReferenceEquals(command, root) ? null : command.Name, stderr);
                return 1;
            }
            var configuration = new InvocationConfiguration {
                Output = stdout,
                Error = stderr,
                EnableDefaultExceptionHandler = false,
            };
            return parseResult.InvokeAsync(configuration).GetAwaiter().GetResult();
        }
        catch (Exception ex) {
            stderr.WriteLine($"poly: unexpected failure: {ex}");
            return 2;
        }
    }

    private static ParseResult Parse(Command root, string[] args) =>
        root.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });

    private static void WriteHelp(Command root, string? command, TextWriter writer) {
        string[] args = command is null ? ["--help"] : [command, "--help"];
        var configuration = new InvocationConfiguration {
            Output = writer,
            Error = writer,
            EnableDefaultExceptionHandler = false,
        };
        Parse(root, args).InvokeAsync(configuration).GetAwaiter().GetResult();
    }

    internal static int RunOptions(
        Options options,
        TextReader stdin,
        bool stdinRedirected,
        TextWriter stdout,
        TextWriter stderr) {
        try {
            return RunCore(options, stdin, stdinRedirected, stdout, stderr);
        }
        catch (Exception ex) {
            stderr.WriteLine($"poly: unexpected failure: {ex}");
            return 2;
        }
    }

    private static int RunCore(Options options, TextReader stdin, bool stdinRedirected, TextWriter stdout, TextWriter stderr) {
        var inputs = new List<(string File, string Text)>();
        if (options.Paths.Count == 0) {
            if (!stdinRedirected) {
                WriteHelp(PolyCommand.CreateRoot(new PolyIo(stdin, stdinRedirected)), options.Command, stderr);
                return 1;
            }
            inputs.Add(("<stdin>", stdin.ReadToEnd()));
        }
        else {
            foreach (var path in options.Paths) {
                if (Directory.Exists(path)) {
                    foreach (var file in Directory.EnumerateFiles(path, "*.poly", SearchOption.TopDirectoryOnly)
                                 .OrderBy(f => f, StringComparer.Ordinal))
                        inputs.Add((file, File.ReadAllText(file)));
                }
                else if (File.Exists(path)) {
                    inputs.Add((path, File.ReadAllText(path)));
                }
                else {
                    stderr.WriteLine($"poly: no such file or directory: {path}");
                    return 1;
                }
            }
            if (inputs.Count == 0) {
                stderr.WriteLine("poly: no .poly files found.");
                return 1;
            }
        }

        var compiler = Options.CreateCompiler(options.Seed);
        var units = inputs.Select(i => compiler.Compile(i.Text, i.File, target: options.Target)).ToList();

        var extra = new List<CompileDiagnostic>();
        var written = new List<(string Path, CompileResult Unit)>();
        var plan = new List<(string Path, string Text, CompileResult Unit)>();
        if (options.Command == "build" && !units.Any(u => !u.Succeeded)) {
            if (!Plan(options, units, plan, extra, stderr))
                return Finish(options, units, extra, written, stdout, stderr);
        }

        var allDiagnostics = units.SelectMany(u => u.Diagnostics).Concat(extra).ToList();
        var failed = units.Any(u => !u.Succeeded) || extra.Any(d => d.IsError)
            || (options.WarnAsError && allDiagnostics.Any(d => d.IsWarning));
        if (options.Command == "build" && !failed) {
            foreach (var (path, text, unit) in plan) {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
                written.Add((path, unit));
            }
        }
        return Finish(options, units, extra, written, stdout, stderr);
    }

    private static int Finish(
        Options options,
        IReadOnlyList<CompileResult> units,
        IReadOnlyList<CompileDiagnostic> extra,
        IReadOnlyList<(string Path, CompileResult Unit)> written,
        TextWriter stdout,
        TextWriter stderr) {
        var all = units.SelectMany(u => u.Diagnostics).Concat(extra).ToList();
        var errors = all.Count(d => d.IsError);
        var warnings = all.Count(d => d.IsWarning);
        if (options.Format == "json") {
            stdout.WriteLine(DiagnosticFormat.Report(units, extra));
            foreach (var (path, _) in written)
                stderr.WriteLine($"wrote {path}");
        }
        else {
            foreach (var line in DiagnosticFormat.TextLines(all, options.Verbosity))
                stdout.WriteLine(line);
            if (options.Command == "build" && errors == 0 && !(options.WarnAsError && warnings > 0))
                stdout.WriteLine($"poly: wrote {written.Count} file(s).{CompileDependencies(written)}");
        }
        return errors > 0 || (options.WarnAsError && warnings > 0) ? 1 : 0;
    }

    /// <summary>
    /// The assembly references the written C# needs (#490, #1237), claimed only when C# was
    /// written; an artifact-only build writes reports, not code. Each unit's files are named with
    /// that unit's storage provider, so a SQL Server host is never reported as SQLite.
    /// </summary>
    private static string CompileDependencies(IReadOnlyList<(string Path, CompileResult Unit)> written) {
        var requirements = new List<string>();
        foreach (var group in written
            .Where(item => item.Path.EndsWith(".cs", StringComparison.Ordinal))
            .GroupBy(item => item.Unit, (IEqualityComparer<CompileResult>)ReferenceEqualityComparer.Instance)) {
            var requirement = CSharpHostDependencies.Requirement(
                group.Select(item => item.Path).ToList(), ProviderOf(group.Key));
            if (!requirements.Contains(requirement, StringComparer.Ordinal))
                requirements.Add(requirement);
        }
        return requirements.Count == 0
            ? ""
            : $" Compile them against {string.Join(" and ", requirements)}.";
    }

    private static string? ProviderOf(CompileResult unit) {
        var extensions = unit.Domain?.Extensions ?? unit.Session?.Extensions;
        if (extensions is null)
            return null;
        foreach (var id in extensions) {
            if (string.Equals(id, "sqlite", StringComparison.Ordinal)
                || string.Equals(id, "sqlserver", StringComparison.Ordinal))
                return id;
        }
        return null;
    }

    /// <summary>Plans every write before any happens. Returns false after recording an error.</summary>
    private static bool Plan(
        Options options,
        IReadOnlyList<CompileResult> units,
        List<(string Path, string Text, CompileResult Unit)> plan,
        List<CompileDiagnostic> extra,
        TextWriter stderr) {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var unit in units) {
            var filesOutcome = TryFilesFor(options, unit);
            if (filesOutcome is PlanFailure failure) {
                extra.Add(Refused(unit.File, failure.Message));
                return false;
            }
            var files = filesOutcome is PlannedFiles planned
                ? planned.Files
                : throw new UnreachableException("Unreachable files outcome.");
            var directory = Path.Combine(options.Out, unit.DomainName ?? "PolyDomain");
            foreach (var (name, text) in files) {
                var path = Path.Combine(directory, name);
                if (owners.TryGetValue(path, out var owner)) {
                    extra.Add(Refused(unit.File, $"'{unit.File}' and '{owner}' both write '{path}'."));
                    return false;
                }
                owners[path] = unit.File;
                plan.Add((path, text, unit));
            }
        }
        return true;
    }

    private union FilesForResult(PlannedFiles, PlanFailure);

    private sealed record PlannedFiles(IReadOnlyList<(string Name, string Text)> Files);

    private sealed record PlanFailure(string Message);

    private static FilesForResult TryFilesFor(
        Options options,
        CompileResult unit) {
        if (options.Artifacts.Count == 0)
            return new PlannedFiles(unit.Files.Select(f => (f.FileName, f.Source)).ToList());

        if (unit.Catalog is not { } catalog)
            return new PlanFailure("No artifact catalog was produced.");
        var result = new List<(string, string)>();
        foreach (var type in options.Artifacts) {
            var matching = catalog.Artifacts.Where(a => string.Equals(a.Descriptor.Id.Type, type, StringComparison.Ordinal)).ToList();
            if (matching.Count == 0)
                return new PlanFailure($"No artifact of type '{type}' was produced for '{unit.File}'.");
            foreach (var artifact in matching) {
                if (type == ContributedFile.Type) {
                    result.Add((ContributedFile.FileName(artifact), ContributedFile.Text(artifact)));
                }
                else if (artifact.Payload is AnalysisReport report) {
                    var findings = report.Findings.Select(f => new {
                        code = f.Code,
                        severity = f.Severity.ToString().ToLowerInvariant(),
                        message = f.Message,
                        path = f.ElementPath,
                    });
                    result.Add(($"{string.Join('.', artifact.Descriptor.Id.Segments)}.{type}.json",
                        System.Text.Json.JsonSerializer.Serialize(findings, new System.Text.Json.JsonSerializerOptions { WriteIndented = true })));
                }
                else {
                    return new PlanFailure($"Artifact type '{type}' is not a file or a report, so poly cannot write it.");
                }
            }
        }
        return new PlannedFiles(result);
    }

    private static CompileDiagnostic Refused(string file, string message) =>
        new(file, 1, 1, 1, 2, Severities.Error, DiagnosticCodes.Refused, message, "", Placed: false);
}
