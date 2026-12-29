using System.Diagnostics;
using System.Text;

namespace Poly.Hosting;

/// <summary>Runs the .NET SDK build over generated C# projects for <c>poly build --verify-compile</c>.</summary>
internal static class CompileVerifier {
    internal sealed record Result(bool Succeeded, string Output, TimeSpan Duration);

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
                return new Result(false, output.ToString(), started.Elapsed);
        }
        return new Result(true, output.ToString(), started.Elapsed);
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
