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
        using var shutdown = Process.Start(new ProcessStartInfo(server, ["-shutdown", $"-pipename:{Id}"]) {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (shutdown is null)
            return;
        using var wait = new CancellationTokenSource(_shutdownWait);
        try {
            await shutdown.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException) {
            shutdown.Kill();
        }
    }
}
