using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Poly.Hosting.Conversions;

/// <summary>What MSBuild says one project compiles.</summary>
internal sealed record ProjectEvaluation(
    IReadOnlyList<string> Documents, IReadOnlyList<string> References, Dictionary<string, string> Options) {
    internal static async Task<ProjectEvaluation> RunAsync(string project, string? framework, CancellationToken cancellationToken) {
        List<string> arguments = [
            // ResolveReferences alone leaves ReferencePathWithRefAssemblies empty.
            "-t:ResolveReferences;FindReferenceAssembliesForReferences",
            "-p:BuildProjectReferences=false", "-p:DesignTimeBuild=true",
            "-getItem:Compile", "-getItem:Using", "-getItem:ReferencePathWithRefAssemblies",
            "-getProperty:LangVersion", "-getProperty:DefineConstants", "-getProperty:Nullable", "-getProperty:OutputType",
            "-getProperty:BaseIntermediateOutputPath", "-getProperty:UsingMicrosoftNETSdk", "-getProperty:ProjectAssetsFile",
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
            return Read(project, json.RootElement);
        }
        catch (JsonException) {
            throw Failure(project, stdout);
        }
    }

    private static ProjectEvaluation Read(string project, JsonElement root) {
        var properties = root.GetProperty("Properties");
        // A design-time evaluation of an unrestored project succeeds and leaves its packages out without a word.
        if (Property("UsingMicrosoftNETSdk") == "true" && Property("ProjectAssetsFile") is { Length: > 0 } assets && !File.Exists(assets))
            throw new PackageInputException($"{project} is not restored; run dotnet restore first.");

        var directory = Path.GetDirectoryName(project)!;
        var intermediate = Path.GetFullPath(Property("BaseIntermediateOutputPath") is { Length: > 0 } path ? path : "obj", directory);
        intermediate = Path.TrimEndingDirectorySeparator(intermediate) + Path.DirectorySeparatorChar;
        var options = new Dictionary<string, string>();
        foreach (var name in (string[])["LangVersion", "DefineConstants", "Nullable"])
            PackageInput.Add(options, name, Property(name));
        PackageInput.Add(options, "GlobalUsings", string.Join(';', Items("Using").Select(static item =>
            PackageInput.GlobalUsing(Text(item, "Identity")!, Text(item, "Static"), Text(item, "Alias")))));
        PackageInput.Add(options, "OutputKind", Property("OutputType").ToLowerInvariant() switch {
            "exe" or "winexe" => "exe",
            "library" => "library",
            _ => null,
        });
        return new(
            [.. Items("Compile").Select(static item => Text(item, "FullPath")!)
                .Where(file => !file.StartsWith(intermediate, StringComparison.Ordinal))
                .Select(file => Path.GetRelativePath(directory, file))],
            [.. Items("ReferencePathWithRefAssemblies").Select(static item => Text(item, "FullPath")!)],
            options);

        string Property(string name) => Text(properties, name) ?? "";
        IEnumerable<JsonElement> Items(string name) => root.GetProperty("Items").GetProperty(name).EnumerateArray();
        static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) ? value.GetString() : null;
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
