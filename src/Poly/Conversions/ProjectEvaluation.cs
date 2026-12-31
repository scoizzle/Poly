using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Poly.Diagnostics;
using Poly.Extensions.CSharp.Roslyn;

namespace Poly.Hosting.Conversions;

/// <summary>What MSBuild says one project compiles.</summary>
internal sealed record ProjectEvaluation(
    IReadOnlyList<string> Documents, IReadOnlyList<string> References, Dictionary<string, string> Options) {
    private static readonly char PathListSeparator = Path.PathSeparator;

    internal static async Task<ProjectEvaluation> RunAsync(
        string project, string? framework, string? configuration, CancellationToken cancellationToken) {
        using var span = PolyTracing.Start("query.project");
        span?.SetTag("project", project);
        span?.SetTag("framework", framework);
        span?.SetTag("configuration", configuration);
        try {
            var evaluation = await RunCoreAsync(project, framework, configuration, span, cancellationToken).ConfigureAwait(false);
            span?.SetTag("documents", evaluation.Documents.Count);
            span?.SetTag("references", evaluation.References.Count);
            return evaluation;
        }
        catch (Exception ex) {
            PolyTracing.RecordException(span, ex);
            throw;
        }
    }

    private static async Task<ProjectEvaluation> RunCoreAsync(
        string project, string? framework, string? configuration, System.Diagnostics.Activity? span, CancellationToken cancellationToken) {
        var selectedConfiguration = configuration ?? SelectConfiguration(project);
        span?.SetTag("selected_configuration", selectedConfiguration);
        List<string> arguments = [
            // ResolveReferences alone leaves ReferencePathWithRefAssemblies empty.
            "-t:ResolveReferences;FindReferenceAssembliesForReferences",
            "-p:BuildProjectReferences=false", "-p:DesignTimeBuild=true",
            $"-p:Configuration={selectedConfiguration}",
            "-getItem:Compile", "-getItem:Using", "-getItem:ReferencePathWithRefAssemblies",
            "-getItem:Analyzer", "-getItem:AdditionalFiles", "-getItem:RazorComponent",
            "-getProperty:LangVersion", "-getProperty:DefineConstants", "-getProperty:Nullable", "-getProperty:OutputType",
            "-getProperty:GeneratedGlobalUsingsFile", "-getProperty:UsingMicrosoftNETSdk", "-getProperty:ProjectAssetsFile",
            "-getProperty:RootNamespace", "-getProperty:AssemblyName",
            $"-getProperty:{RoslynCSharpFrontEnd.NoWarnOption}",
            $"-getProperty:{RoslynCSharpFrontEnd.TreatWarningsAsErrorsOption}",
            $"-getProperty:{RoslynCSharpFrontEnd.WarningsAsErrorsOption}",
            $"-getProperty:{RoslynCSharpFrontEnd.WarningsNotAsErrorsOption}",
            $"-getProperty:{RoslynCSharpFrontEnd.WarnAsErrorOption}",
        ];
        if (framework is not null)
            arguments.Add($"-p:TargetFramework={framework}");
        var (exitCode, stdout, stderr) = await MSBuildAsync(project, arguments, cancellationToken);
        if (exitCode != 0) {
            // A multi-target project has no ResolveReferences target of its own, so it fails above.
            if (framework is null && await TargetFrameworksAsync(project, cancellationToken) is { Length: > 0 } frameworks)
                throw new PackageInputException($"{project} sets TargetFrameworks; choose one with --framework: {frameworks}");
            throw Failure(project, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
        }
        try {
            using var json = JsonDocument.Parse(stdout);
            var root = json.RootElement;
            var visibleNames = root.TryGetProperty("Items", out var items)
                && items.TryGetProperty("CompilerVisibleProperty", out var visible)
                ? visible.EnumerateArray()
                    .Select(static item => item.TryGetProperty("Identity", out var identity) ? identity.GetString() : null)
                    .Where(static name => !string.IsNullOrWhiteSpace(name))
                    .Select(static name => name!)
                    .Distinct(StringComparer.Ordinal)
                    .ToList()
                : [];
            Dictionary<string, string> buildProperties = visibleNames.Count == 0
                ? []
                : await ReadCompilerVisiblePropertiesAsync(project, selectedConfiguration, framework, visibleNames, cancellationToken);
            return Read(project, root, selectedConfiguration, framework, buildProperties);
        }
        catch (JsonException) {
            throw Failure(project, stdout);
        }
    }


    /// <summary>The evaluated ProjectReference items of one project, after imports and conditions.</summary>
    internal static async Task<IReadOnlyList<string>> ProjectReferencesAsync(string project, CancellationToken cancellationToken) {
        var (exitCode, stdout, stderr) = await MSBuildAsync(project, ["-getItem:ProjectReference"], cancellationToken);
        if (exitCode != 0)
            throw Failure(project, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
        try {
            using var json = JsonDocument.Parse(stdout);
            if (!json.RootElement.TryGetProperty("Items", out var items)
                || !items.TryGetProperty("ProjectReference", out var references))
                return [];
            var result = new List<string>();
            foreach (var item in references.EnumerateArray()) {
                var path = ItemText(item, "FullPath") ?? ItemText(item, "Identity");
                if (!string.IsNullOrWhiteSpace(path))
                    result.Add(Path.GetFullPath(path));
            }
            return [.. result.Distinct(StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) {
            throw Failure(project, stdout);
        }
    }

    private static string? ItemText(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static async Task<Dictionary<string, string>> ReadCompilerVisiblePropertiesAsync(
        string project, string configuration, string? framework, List<string> names, CancellationToken cancellationToken) {
        List<string> arguments = [$"-p:Configuration={configuration}"];
        if (framework is not null)
            arguments.Add($"-p:TargetFramework={framework}");
        foreach (var name in names)
            arguments.Add($"-getProperty:{name}");
        var (exitCode, stdout, _) = await MSBuildAsync(project, arguments, cancellationToken);
        if (exitCode != 0)
            return [];
        try {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            if (names.Count == 1 && !stdout.TrimStart().StartsWith('{')) {
                PackageInput.Add(values, names[0], stdout.Trim());
                return values;
            }
            using var json = JsonDocument.Parse(stdout);
            if (!json.RootElement.TryGetProperty("Properties", out var properties))
                return [];
            foreach (var name in names) {
                if (properties.TryGetProperty(name, out var value) && value.GetString() is { Length: > 0 } text)
                    PackageInput.Add(values, name, text);
            }
            return values;
        }
        catch (JsonException) {
            return [];
        }
    }

    /// <summary>The configuration whose output was built; Debug when both or neither are built.</summary>
    private static string SelectConfiguration(string project) {
        var directory = Path.GetDirectoryName(Path.GetFullPath(project));
        if (directory is null)
            return "Debug";
        var bin = Path.Combine(directory, "bin");
        if (!Directory.Exists(bin))
            return "Debug";
        string[] configurations;
        try {
            configurations = [.. Directory.EnumerateDirectories(bin)
                .Where(directory => HasBuiltOutput(directory))
                .Select(Path.GetFileName)
                .Where(static name => !string.IsNullOrWhiteSpace(name))
                .Select(static name => name!)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
            return "Debug";
        }
        if (configurations.Length == 0 || configurations.Contains("Debug", StringComparer.OrdinalIgnoreCase))
            return "Debug";
        if (configurations.Contains("Release", StringComparer.OrdinalIgnoreCase))
            return "Release";
        return configurations.Length == 1 ? configurations[0] : "Debug";
    }

    private static bool HasBuiltOutput(string configurationDirectory) {
        if (Directory.EnumerateFiles(configurationDirectory, "*.dll", SearchOption.TopDirectoryOnly).Any())
            return true;
        return Directory.EnumerateDirectories(configurationDirectory)
            .Where(static directory => IsTargetFrameworkDirectory(Path.GetFileName(directory)))
            .Any(static directory => Directory.EnumerateFiles(directory, "*.dll", SearchOption.AllDirectories).Any());
    }

    private static bool IsTargetFrameworkDirectory(string directoryName) =>
        directoryName.StartsWith("net", StringComparison.OrdinalIgnoreCase);

    private static ProjectEvaluation Read(
        string project, JsonElement root, string configuration, string? framework,
        IReadOnlyDictionary<string, string> buildProperties) {
        var properties = root.GetProperty("Properties");
        // A design-time evaluation of an unrestored project succeeds and leaves its packages out without a word.
        if (Property("UsingMicrosoftNETSdk") == "true" && Property("ProjectAssetsFile") is { Length: > 0 } assets && !File.Exists(assets))
            throw new PackageInputException($"{project} is not restored; run dotnet restore first.");

        var directory = Path.GetDirectoryName(project)!;
        var references = Items("ReferencePathWithRefAssemblies")
            .Select(static item => Text(item, "FullPath"))
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => path!)
            .ToList();
        var missingReferences = referenceItems()
            .Where(item => Text(item, "FullPath") is { Length: > 0 } path && !File.Exists(path))
            .Select(item => Path.GetFileName(Text(item, "FullPath")!))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (missingReferences.Count > 0) {
            var build = BuildCommand(project, configuration, framework);
            throw new PackageInputException(
                $"{project} is missing {missingReferences.Count} referenced assembly(ies): {string.Join(", ", missingReferences.Take(5))}. "
                + $"Build the project and its references first: {build}");
        }

        var options = new Dictionary<string, string>();
        foreach (var name in (string[])["LangVersion", "DefineConstants", "Nullable",
            RoslynCSharpFrontEnd.NoWarnOption, RoslynCSharpFrontEnd.TreatWarningsAsErrorsOption,
            RoslynCSharpFrontEnd.WarningsAsErrorsOption, RoslynCSharpFrontEnd.WarningsNotAsErrorsOption,
            RoslynCSharpFrontEnd.WarnAsErrorOption])
            PackageInput.Add(options, name, Property(name));
        PackageInput.Add(options, "GlobalUsings", string.Join(';', Items("Using").Select(static item =>
            PackageInput.GlobalUsing(Text(item, "Identity")!, Text(item, "Static"), Text(item, "Alias")))));
        PackageInput.Add(options, "OutputKind", Property("OutputType").ToLowerInvariant() switch {
            "exe" or "winexe" => "exe",
            "library" => "library",
            _ => null,
        });
        PackageInput.Add(options, "RootNamespace", Property("RootNamespace"));
        PackageInput.Add(options, "AssemblyName", Property("AssemblyName"));
        List<string> AbsolutePaths(string itemName) => [.. Items(itemName)
            .Select(item => Text(item, "FullPath") ?? Text(item, "Identity"))
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(Path.IsPathFullyQualified(path!) ? path! : Path.Combine(directory, path!)))];
        var analyzers = AbsolutePaths("Analyzer");
        if (analyzers.Count > 0)
            options["SourceGenerators"] = string.Join(PathListSeparator, analyzers.Distinct(StringComparer.Ordinal));
        var additionalFiles = AbsolutePaths("AdditionalFiles");
        if (additionalFiles.Count > 0)
            options["AdditionalFiles"] = string.Join(PathListSeparator, additionalFiles.Distinct(StringComparer.Ordinal));
        var razorDocuments = Items("RazorComponent")
            .Select(item => Text(item, "FullPath") ?? Text(item, "Identity"))
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetRelativePath(directory,
                Path.GetFullPath(Path.IsPathFullyQualified(path!) ? path! : Path.Combine(directory, path!))))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (razorDocuments.Count > 0)
            options["UnsupportedDocuments"] = string.Join(PathListSeparator, razorDocuments);
        if (buildProperties.Count > 0)
            options["BuildProperties"] = JsonSerializer.Serialize(buildProperties);
        return new(
            // The generated file holds exactly the Using items above.
            [.. Items("Compile").Where(item => Text(item, "Identity") != Property("GeneratedGlobalUsingsFile"))
                .Select(item => Path.GetRelativePath(directory, Text(item, "FullPath")!))],
            references,
            options);

        IEnumerable<JsonElement> referenceItems() => Items("ReferencePathWithRefAssemblies");
        string Property(string name) => Text(properties, name) ?? "";
        IEnumerable<JsonElement> Items(string name) => root.GetProperty("Items").GetProperty(name).EnumerateArray();
        static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    internal static string BuildCommand(string project, string configuration, string? framework) {
        var command = $"dotnet build \"{Path.GetFullPath(project)}\" -c {configuration}";
        if (!string.IsNullOrWhiteSpace(framework))
            command += $" -f {framework}";
        return command;
    }

    private static async Task<string?> TargetFrameworksAsync(string project, CancellationToken cancellationToken) {
        // One property is printed as plain text, not JSON.
        var (exitCode, stdout, _) = await MSBuildAsync(project, ["-getProperty:TargetFrameworks"], cancellationToken);
        return exitCode == 0
            ? string.Join(", ", stdout.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            : null;
    }

    private static PackageInputException Failure(string project, string output) =>
        new($"could not evaluate {project}:{Environment.NewLine}{output.Trim()}");

    private static async Task<(int ExitCode, string Stdout, string Stderr)> MSBuildAsync(
        string project, IEnumerable<string> arguments, CancellationToken cancellationToken) {
        var start = new ProcessStartInfo("dotnet") {
            WorkingDirectory = Path.GetDirectoryName(project)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // A reused node would outlive the command and hold its output pipes open.
        foreach (var argument in (string[])["msbuild", project, "-nologo", "-nodeReuse:false", .. arguments])
            start.ArgumentList.Add(argument);
        start.Environment["DOTNET_NOLOGO"] = "1";

        using var process = new Process { StartInfo = start };
        try {
            process.Start();
        }
        catch (Win32Exception ex) {
            throw new PackageInputException($"could not start dotnet to evaluate {project}: {ex.Message}");
        }
        try {
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            await Task.WhenAll(stdout, stderr);
            await process.WaitForExitAsync(cancellationToken);
            return (process.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException) {
            process.Kill(entireProcessTree: true);
            throw;
        }
    }
}
