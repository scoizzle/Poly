using System.CommandLine;
using System.CommandLine.Help;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

using Poly.Compilation;
using Poly.Diagnostics;
using Poly.Hosting.Tracing;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Queries;

namespace Poly.Hosting;

/// <summary>The <c>build</c> and <c>check</c> commands. Testable: all I/O is passed in.</summary>
internal static class PolyApp {
    public static int Run(
        string[] args,
        TextReader stdin,
        bool stdinRedirected,
        TextWriter stdout,
        TextWriter stderr) {
        var root = PolyCommand.CreateRoot(new PolyIo(stdin, stdinRedirected), out var traceOption, out var traceFileOption, out var traceVmOption);
        var parseResult = Parse(root, args);
        var options = HostTracingOptions.FromParseResult(parseResult, traceOption, traceFileOption, traceVmOption);
        using var tracing = HostTracing.Start(options, stderr);
        var command = parseResult.CommandResult.Command;
        var commandName = ReferenceEquals(command, root)
            ? (args is ["--version"] ? "version" : args.Any(static arg => arg is "--help" or "-h" or "-?") ? "help" : "poly")
            : command.Name;
        using var rootSpan = PolyTracing.StartRoot("cli.", commandName, "command", commandName);
        var span = rootSpan.Activity;
        try {
            var exitCode = RunCore(root, parseResult, args, stdin, stdinRedirected, stdout, stderr);
            span?.SetTag("exit_code", exitCode);
            if (span is not null && exitCode != 0)
                PolyTracing.RecordError(span, $"exit code {exitCode}");
            return exitCode;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    private static int RunCore(
        Command root,
        ParseResult parseResult,
        string[] args,
        TextReader stdin,
        bool stdinRedirected,
        TextWriter stdout,
        TextWriter stderr) {
        try {
            if (args is ["--version"]) {
                stdout.WriteLine(VersionText());
                return 0;
            }
            if (args.Length == 0) {
                WriteHelp(root, command: null, stderr);
                return 1;
            }
            if (parseResult.Errors.Count > 0 && parseResult.Action is not HelpAction) {
                var command = parseResult.CommandResult.Command;
                foreach (var error in parseResult.Errors)
                    stderr.WriteLine($"poly: {PolyCommand.ParseErrorMessage(command, error.Message)}");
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
        catch (Exception ex) when (ex is ArgumentException or FormatException or IOException or UnauthorizedAccessException) {
            stderr.WriteLine($"poly: {ex.Message}");
            return 1;
        }
        catch (Exception ex) {
            stderr.WriteLine($"poly: unexpected failure: {ex}");
            return 2;
        }
    }

    internal static string VersionText() {
        var assembly = typeof(PolyApp).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "unknown";
        var configuration = assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration;
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(configuration))
            parts.Add(configuration);
        parts.Add(RuntimeInformation.FrameworkDescription);
        parts.Add(RuntimeInformation.RuntimeIdentifier);
        return $"poly {informational} ({string.Join("; ", parts)})";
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
        catch (Exception ex) when (ex is ArgumentException or FormatException or IOException or UnauthorizedAccessException) {
            stderr.WriteLine($"poly: {ex.Message}");
            return 1;
        }
        catch (Exception ex) {
            stderr.WriteLine($"poly: unexpected failure: {ex}");
            return 2;
        }
    }

    private static int RunCore(Options options, TextReader stdin, bool stdinRedirected, TextWriter stdout, TextWriter stderr) {
        if (options.Command == "check" && options.Paths.Count > 0) {
            var sourcePaths = options.Paths.Where(path => PackageCheck.IsSourcePath(path, options.Language)).ToList();
            if (sourcePaths.Count > 0) {
                if (sourcePaths.Count != options.Paths.Count) {
                    stderr.WriteLine("poly: cannot check .poly documents and C#/PL/SQL source packages in one invocation.");
                    return 1;
                }
                return PackageCheck.Run(options, stdout, stderr);
            }
        }
        var inputs = new List<(bool Workspace, IReadOnlyList<WorkspaceDocument> Documents)>();
        if (options.Paths.Count == 0) {
            if (!stdinRedirected) {
                WriteHelp(PolyCommand.CreateRoot(new PolyIo(stdin, stdinRedirected)), options.Command, stderr);
                return 1;
            }
            inputs.Add((false, [new WorkspaceDocument("<stdin>", stdin.ReadToEnd())]));
        }
        else {
            foreach (var path in options.Paths) {
                if (Directory.Exists(path)) {
                    var documents = Directory.EnumerateFiles(path, "*.poly", SearchOption.TopDirectoryOnly)
                        .OrderBy(f => f, StringComparer.Ordinal)
                        .Select(file => new WorkspaceDocument(file, File.ReadAllText(file)))
                        .ToList();
                    if (documents.Count > 0)
                        inputs.Add((true, documents));
                }
                else if (File.Exists(path)) {
                    inputs.Add((false, [new WorkspaceDocument(path, File.ReadAllText(path))]));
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

        var units = new List<CompileResult>();
        var workspaceUnits = new List<CompileResult>();
        var workspaceInputCount = 0;
        PolyCompiler? compiler = null;
        foreach (var input in inputs) {
            if (input.Workspace) {
                workspaceInputCount++;
                using var workspaceSpan = PolyTracing.Start("compile.workspace");
                workspaceSpan?.SetTag("documents", input.Documents.Count);
                workspaceSpan?.SetTag("target", options.Target);
                try {
                    var workspace = Options.CreateWorkspaceCompiler(options.Seed);
                    var compiled = workspace.Compile(input.Documents, options.Target).Documents;
                    workspaceSpan?.SetTag("domains", compiled.Count);
                    workspaceSpan?.SetTag("failed", compiled.Any(static unit => !unit.Succeeded));
                    workspaceUnits.AddRange(compiled);
                    units.AddRange(compiled);
                }
                catch (Exception ex) {
                    PolyTracing.RecordException(workspaceSpan, ex);
                    throw;
                }
            }
            else {
                compiler ??= Options.CreateCompiler(options.Seed);
                var document = input.Documents[0];
                units.Add(compiler.Compile(document.Text, document.File, target: options.Target));
            }
        }

        var extra = new List<CompileDiagnostic>();
        var outputs = new List<ProjectOutput>();
        var workspaceProjectFiles = new HashSet<string>(StringComparer.Ordinal);
        WorkspaceOutput? workspaceOutput = null;
        if (options.Command == "build" && !units.Any(u => !u.Succeeded))
            Plan(options, units, workspaceUnits, workspaceInputCount, outputs, extra, ref workspaceOutput, workspaceProjectFiles);

        var allDiagnostics = units.SelectMany(u => u.Diagnostics).Concat(extra).ToList();
        var failed = allDiagnostics.Any(d => d.IsError) || (options.WarnAsError && allDiagnostics.Any(d => d.IsWarning));
        if (failed) {
            outputs.Clear();
            workspaceOutput = null;
        }
        foreach (var output in outputs)
            output.Write();
        workspaceOutput?.Write();
        var verificationFailed = false;
        if (!failed && options.Command == "build" && options.VerifyCompile) {
            var outRoot = Path.GetFullPath(options.Out);
            string Label(string project) {
                var relative = Path.GetRelativePath(outRoot, Path.GetFullPath(project));
                return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
                    ? project
                    : relative.Replace(Path.DirectorySeparatorChar, '/');
            }
            int BuildOrder(string project) => Label(project) switch {
                "Poly.Runtime/Poly.Runtime.csproj" => 0,
                "Contracts/Contracts.csproj" => 1,
                "Host/Host.csproj" => 3,
                _ => 2,
            };
            var targets = new List<string>();
            if (workspaceOutput is not null) {
                var expected = workspaceOutput.WrittenFiles
                    .Where(static path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    .Select(Path.GetFullPath)
                    .Concat(workspaceProjectFiles)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(BuildOrder)
                    .ThenBy(Label, StringComparer.Ordinal)
                    .ToList();
                var expectedSet = expected.ToHashSet(StringComparer.Ordinal);
                var solution = Path.Combine(workspaceOutput.Directory, "PolyWorkspace.slnx");
                if (!CompileVerifier.TryReadSolutionProjects(solution, out var listed, out var error)) {
                    verificationFailed = true;
                    extra.Add(new CompileDiagnostic(solution, 1, 1, 1, 2, Severities.Error, DiagnosticCodes.Refused,
                        $"Generated solution could not be read for compile verification: {error}", "", Placed: false));
                    stderr.WriteLine($"poly: compile verification failed: {error}");
                }
                else if (!expectedSet.SetEquals(listed)) {
                    verificationFailed = true;
                    extra.Add(new CompileDiagnostic(solution, 1, 1, 1, 2, Severities.Error, DiagnosticCodes.Refused,
                        "Generated solution does not list every generated project; refusing compile verification.", "", Placed: false));
                    stderr.WriteLine("poly: compile verification failed: PolyWorkspace.slnx does not list every generated project.");
                }
                else {
                    targets.AddRange(expected);
                    targets.AddRange(outputs.Where(static output => output.ProjectFile is not null)
                        .Select(output => Path.GetFullPath(output.ProjectFile!))
                        .Where(path => !expectedSet.Contains(path))
                        .OrderBy(Label, StringComparer.Ordinal));
                }
            }
            else {
                targets.AddRange(outputs.Where(static output => output.ProjectFile is not null)
                    .Select(output => Path.GetFullPath(output.ProjectFile!))
                    .OrderBy(Label, StringComparer.Ordinal));
            }
            if (targets.Count > 0) {
                var verified = CompileVerifier.Verify(targets);
                if (!verified.Succeeded) {
                    verificationFailed = true;
                    var failedTarget = verified.FailedTarget ?? targets[0];
                    extra.Add(new CompileDiagnostic(failedTarget, 1, 1, 1, 2, Severities.Error, DiagnosticCodes.Refused,
                        "Generated C# failed compile verification; fix the generator or model and build again.", "", Placed: false));
                    stderr.WriteLine($"poly: compile verification failed for {Label(failedTarget)}: generated C# does not build.");
                    var failedIndex = targets.IndexOf(failedTarget);
                    if (failedIndex >= 0 && failedIndex + 1 < targets.Count)
                        stderr.WriteLine($"poly: compile verification stopped after {Label(failedTarget)}; {targets.Count - failedIndex - 1} remaining generated project(s) were not compiled.");
                    if (!string.IsNullOrWhiteSpace(verified.Output))
                        stderr.WriteLine(verified.Output.TrimEnd());
                }
                else if (options.Format != "json") {
                    var compiled = string.Join(", ", targets.Select(Label));
                    stdout.WriteLine($"poly: compile verification passed for {targets.Count} generated project(s): {compiled}.");
                }
            }
            else if (!verificationFailed && options.Format != "json") {
                stdout.WriteLine("poly: compile verification found no generated projects to compile.");
            }
        }
        if (verificationFailed)
            outputs.Clear();
        if (!verificationFailed && workspaceOutput is not null && options.Format != "json")
            stdout.WriteLine($"poly: wrote {workspaceOutput.WrittenFiles.Count()} workspace file(s) to {workspaceOutput.Directory}: Poly.Runtime, Contracts, Host and PolyWorkspace.slnx.");
        return Finish(options, units, extra, outputs, stdout, stderr);
    }

    private static int Finish(
        Options options,
        IReadOnlyList<CompileResult> units,
        IReadOnlyList<CompileDiagnostic> extra,
        IReadOnlyList<ProjectOutput> outputs,
        TextWriter stdout,
        TextWriter stderr) {
        var all = units.SelectMany(u => u.Diagnostics).Concat(extra).ToList();
        var errors = all.Count(d => d.IsError);
        var warnings = all.Count(d => d.IsWarning);
        if (options.Format == "json") {
            stdout.WriteLine(options.Command == "check"
                ? CheckReport.Json(all)
                : DiagnosticFormat.Report(units, extra));
            foreach (var output in outputs) {
                foreach (var path in output.RemovedFiles)
                    stderr.WriteLine($"removed {path}");
                foreach (var path in output.WrittenFiles)
                    stderr.WriteLine($"wrote {path}");
            }
        }
        else {
            foreach (var line in DiagnosticFormat.TextLines(all, options.Verbosity))
                stdout.WriteLine(line);
            foreach (var output in outputs)
                WriteSummary(output, stdout);
            if (options.Command == "check" && errors == 0 && !(options.WarnAsError && warnings > 0)) {
                var diagnostics = warnings == 0 ? "no diagnostics." : $"no errors, {warnings} warning(s).";
                stdout.WriteLine($"poly: checked {units.Count} input(s): {diagnostics}");
            }
        }
        return errors > 0 || (options.WarnAsError && warnings > 0) ? 1 : 0;
    }

    /// <summary>What one document's build changed on disk and, when it wrote C#, what to do with the project.</summary>
    private static void WriteSummary(ProjectOutput output, TextWriter stdout) {
        var removed = output.RemovedFiles.Count == 0 ? "" : $", removed {output.RemovedFiles.Count} stale file(s)";
        stdout.WriteLine($"poly: wrote {output.WrittenFiles.Count()} file(s) to {output.Directory}{removed}.");
        if (output.ProjectFile is not { } project)
            return;
        stdout.WriteLine($"poly: {Path.GetFileName(project)} is {CSharpHostDependencies.Requirement(output.Session, output.HasHost, output.Domain)}. "
            + $"{(output.HasHost ? "Run" : "Build")} it: {output.Command}");
        if (output.HasHost)
            stdout.WriteLine("poly: when launching the built apphost outside the default .NET location, set DOTNET_ROOT to that installation.");
    }

    /// <summary>Plans every write before any happens. The first refusal is recorded and ends planning.</summary>
    private static void Plan(
        Options options,
        IReadOnlyList<CompileResult> units,
        IReadOnlyList<CompileResult> workspaceUnits,
        int workspaceInputCount,
        List<ProjectOutput> outputs,
        List<CompileDiagnostic> extra,
        ref WorkspaceOutput? workspaceOutput,
        HashSet<string> workspaceProjectFiles) {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        var workspaceSet = workspaceUnits.ToHashSet();
        var contractAliases = workspaceUnits.Count > 0
            ? WorkspaceCSharpGenerator.ContractAliasesByDomain(workspaceUnits)
            : new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var unit in units) {
            IReadOnlyList<OutputFile>? files = null;
            if (options.Artifacts.Count > 0) {
                var filesOutcome = TryFilesFor(options, unit);
                if (filesOutcome is PlanFailure failure) {
                    extra.Add(Refused(unit.File, failure.Message));
                    return;
                }
                files = filesOutcome is PlannedFiles planned
                    ? planned.Files
                    : throw new UnreachableException("Unreachable files outcome.");
            }
            WorkspaceDomainProjection? workspaceProjection = null;
            if (workspaceSet.Contains(unit)) {
                IReadOnlyDictionary<string, string> aliases = unit.DomainName is { } domainName
                    && contractAliases.TryGetValue(domainName, out var found)
                    ? found
                    : new Dictionary<string, string>(StringComparer.Ordinal);
                workspaceProjection = new WorkspaceDomainProjection(
                    ["../Poly.Runtime/Poly.Runtime.csproj", "../Contracts/Contracts.csproj"],
                    aliases.Keys.ToHashSet(StringComparer.Ordinal),
                    aliases);
            }
            switch (ProjectOutput.Plan(unit, options.Out, files, projectReferences: null, workspaceProjection)) {
                case ProjectOutputRefusal refusal:
                    extra.Add(Refused(unit.File, refusal.Message));
                    return;
                case ProjectOutput output:
                    foreach (var path in output.WrittenFiles) {
                        if (owners.TryGetValue(path, out var owner)) {
                            extra.Add(Refused(unit.File, $"'{unit.File}' and '{owner}' both write '{path}'."));
                            return;
                        }
                        owners[path] = unit.File;
                    }
                    outputs.Add(output);
                    if (workspaceSet.Contains(unit) && output.ProjectFile is { } projectFile)
                        workspaceProjectFiles.Add(Path.GetFullPath(projectFile));
                    break;
            }
        }
        if (workspaceUnits.Count == 0 || workspaceInputCount != 1 || options.Artifacts.Count > 0)
            return;
        switch (WorkspaceOutput.Plan(workspaceUnits, options.Out)) {
            case WorkspaceOutputRefusal refusal:
                extra.Add(Refused(workspaceUnits[0].File, refusal.Message));
                break;
            case WorkspaceOutput planned:
                foreach (var path in planned.WrittenFiles) {
                    if (owners.TryGetValue(path, out var owner)) {
                        extra.Add(Refused(workspaceUnits[0].File, $"workspace output and '{owner}' both write '{path}'."));
                        return;
                    }
                    owners[path] = "<workspace>";
                }
                workspaceOutput = planned;
                break;
        }
    }

    private union FilesForResult(PlannedFiles, PlanFailure);

    private sealed record PlannedFiles(IReadOnlyList<OutputFile> Files);

    private sealed record PlanFailure(string Message);

    private static FilesForResult TryFilesFor(
        Options options,
        CompileResult unit) {
        if (unit.Catalog is not { } catalog)
            return new PlanFailure("No artifact catalog was produced.");
        var result = new List<OutputFile>();
        foreach (var type in options.Artifacts) {
            var matching = catalog.Artifacts.Where(a => string.Equals(a.Descriptor.Id.Type, type, StringComparison.Ordinal)).ToList();
            if (matching.Count == 0)
                return new PlanFailure($"No artifact of type '{type}' was produced for '{unit.File}'.");
            foreach (var artifact in matching) {
                if (type == ContributedFile.Type) {
                    result.Add(new OutputFile(type, ContributedFile.FileName(artifact), ContributedFile.Text(artifact)));
                }
                else if (DocumentExportArtifact.Types.Contains(type, StringComparer.Ordinal)) {
                    result.Add(new OutputFile(type, artifact.Descriptor.Id.Segments[^1], DocumentExportArtifact.Text(artifact)));
                }
                else if (artifact.Payload is AnalysisReport report) {
                    var findings = report.Findings.Select(f => new {
                        code = f.Code,
                        severity = f.Severity.ToString().ToLowerInvariant(),
                        message = f.Message,
                        path = f.ElementPath,
                    });
                    result.Add(new OutputFile(type, $"{string.Join('.', artifact.Descriptor.Id.Segments)}.{type}.json",
                        System.Text.Json.JsonSerializer.Serialize(findings, new System.Text.Json.JsonSerializerOptions { WriteIndented = true })));
                }
                else {
                    return new PlanFailure($"Artifact type '{type}' is not a file, a text document or a report, so poly cannot write it.");
                }
            }
        }
        return new PlannedFiles(result);
    }

    private static CompileDiagnostic Refused(string file, string message) =>
        new(file, 1, 1, 1, 2, Severities.Error, DiagnosticCodes.Refused, message, "", Placed: false);
}
