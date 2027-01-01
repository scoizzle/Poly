using System.Diagnostics;

namespace Poly.IntegrationTests.TestHelpers;

/// <summary>The compiler server the suite's SDK build children share: one per test run, named by this process id so it
/// is never a developer's own server, and started by the first child build with that child's environment, so it
/// carries the children's capped heap (<see cref="PolyProcess.Children.Env"/>). A test session's end shuts it down;
/// a killed test host leaves it to its idle timeout.</summary>
internal static class CompilerServer {
    private static readonly TimeSpan _shutdownWait = TimeSpan.FromSeconds(30);

    public static string Id { get; } = $"poly-it-{Environment.ProcessId}";

    [After(TestSession)]
    public static async Task ShutdownAsync() {
        // Any running server names the SDK's server binary; -shutdown with this run's pipe name stops only this run's.
        var server = Process.GetProcessesByName("VBCSCompiler")
            .Select(static process => {
                try {
                    return process.MainModule?.FileName;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) {
                    return null;
                }
                finally {
                    process.Dispose();
                }
            })
            .FirstOrDefault(static path => path is not null);
        if (server is null)
            return;
        // Through the muxer, not the apphost: the apphost cannot find the runtime when DOTNET_ROOT is unset and .NET
        // is not installed in the default location.
        var serverDll = Path.ChangeExtension(server, ".dll");
        var info = File.Exists(serverDll)
            ? new ProcessStartInfo(PackOracle.LauncherPath(), [serverDll, "-shutdown", $"-pipename:{Id}"])
            : new ProcessStartInfo(server, ["-shutdown", $"-pipename:{Id}"]);
        info.UseShellExecute = false;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        using var shutdown = Process.Start(info);
        if (shutdown is null)
            return;
        var stdout = shutdown.StandardOutput.ReadToEndAsync();
        var stderr = shutdown.StandardError.ReadToEndAsync();
        using var wait = new CancellationTokenSource(_shutdownWait);
        try {
            await shutdown.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException) {
            shutdown.Kill();
            await Console.Error.WriteLineAsync($"compiler server {Id}: shutdown did not finish in {_shutdownWait.TotalSeconds} s");
            return;
        }
        if (shutdown.ExitCode != 0)
            await Console.Error.WriteLineAsync(
                $"compiler server {Id}: shutdown exited {shutdown.ExitCode}: {await stdout}{await stderr}");
    }
}
