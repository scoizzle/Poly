using System.Diagnostics;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Poly.Hosting;

/// <summary>Runs the .NET SDK build over generated C# projects for <c>poly build --verify-compile</c>.</summary>
internal static class CompileVerifier {
    internal sealed record Result(bool Succeeded, string Output, TimeSpan Duration, string? FailedTarget = null);

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    public static Result Verify(IReadOnlyList<string> targets) {
        ArgumentNullException.ThrowIfNull(targets);
        var started = Stopwatch.StartNew();
        var output = new StringBuilder();
        foreach (var target in targets) {
            var (exitCode, text) = RunAsync(target).GetAwaiter().GetResult();
            output.Append("--- ").Append(target).AppendLine(" ---");
            if (!string.IsNullOrWhiteSpace(text))
                output.AppendLine(text.TrimEnd());
            if (exitCode != 0)
                return new Result(false, output.ToString(), started.Elapsed, target);
        }
        return new Result(true, output.ToString(), started.Elapsed);
    }

    /// <summary>Reads every project path listed by a generated <c>.slnx</c>, or fails closed.</summary>
    public static bool TryReadSolutionProjects(
        string solutionPath, out IReadOnlyList<string> projects, out string error) {
        projects = [];
        error = "";
        if (!File.Exists(solutionPath)) {
            error = $"'{solutionPath}' does not exist.";
            return false;
        }
        try {
            using var stream = File.OpenRead(solutionPath);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
            });
            var document = XDocument.Load(reader);
            if (document.Root?.Name.LocalName != "Solution") {
                error = $"'{solutionPath}' is not a solution file.";
                return false;
            }
            var root = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
            var listed = new List<string>();
            foreach (var element in document.Descendants().Where(static item => item.Name.LocalName == "Project")) {
                var relative = element.Attribute("Path")?.Value;
                if (string.IsNullOrWhiteSpace(relative)
                    || !relative.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) {
                    error = $"'{solutionPath}' has a project entry without a .csproj path.";
                    return false;
                }
                listed.Add(Path.GetFullPath(Path.Combine(root, relative)));
            }
            projects = listed.Distinct(StringComparer.Ordinal).ToList();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException) {
            error = $"could not read '{solutionPath}': {ex.Message}";
            return false;
        }
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(string target) {
        var start = new ProcessStartInfo("dotnet") {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in (string[])["build", target, "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-warnaserror"])
            start.ArgumentList.Add(argument);
        start.Environment["DOTNET_NOLOGO"] = "1";

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start 'dotnet build' to verify generated C#.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(Timeout);
        try {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) {
            process.Kill(entireProcessTree: true);
            return (124, $"compile verification timed out after {Timeout.TotalSeconds:0} s.");
        }
        var output = (await stdout) + (await stderr);
        return (process.ExitCode, output);
    }
}
