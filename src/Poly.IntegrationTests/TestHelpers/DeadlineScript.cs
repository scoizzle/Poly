using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Poly.IntegrationTests.TestHelpers;

/// <summary>Starts a shell script under a <see cref="ChildProcessGate"/> slot, drains its output with a bounded
/// sink, and kills its tree before releasing the slot on dispose. <see cref="SendTerm"/> delivers SIGTERM to the
/// script process itself (not its group), so the script's own trap runs.</summary>
internal sealed class DeadlineScript : IDisposable {
    private const int SigKill = 9;
    private const int SigTerm = 15;
    private static readonly TimeSpan _drainWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _killWait = TimeSpan.FromSeconds(10);
    private readonly Process _process;
    private readonly Task _drains;
    private readonly CancellationTokenSource _drainCts = new();
    private readonly PolyProcess.BoundedText _stdout = new(32 * 1024, 16 * 1024);
    private readonly PolyProcess.BoundedText _stderr = new(32 * 1024, 16 * 1024);

    private DeadlineScript(Process process) {
        _process = process;
        _drains = Task.WhenAll(
            DrainAsync(process.StandardOutput, _stdout, _drainCts.Token),
            DrainAsync(process.StandardError, _stderr, _drainCts.Token));
    }

    public int Id => _process.Id;
    public string Output => _stdout.Text + _stderr.Text;

    public static async Task<DeadlineScript> StartAsync(
        string scriptPath, IReadOnlyList<string> args, IReadOnlyDictionary<string, string?> env, CancellationToken ct = default) {
        await ChildProcessGate.AcquireAsync(ct);
        DeadlineScript? script = null;
        try {
            var info = new ProcessStartInfo("bash") {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            info.ArgumentList.Add(scriptPath);
            foreach (var arg in args)
                info.ArgumentList.Add(arg);
            info.Environment.Clear();
            foreach (var (key, value) in PolyProcess.Children.Env(env))
                if (value is not null)
                    info.Environment[key] = value;
            var process = Process.Start(info) ?? throw new InvalidOperationException("Process.Start returned null.");
            script = new DeadlineScript(process);
            try {
                process.StandardInput.Close();
            }
            catch (IOException) {
            }
            return script;
        }
        catch {
            if (script is not null)
                script.Dispose();
            else
                ChildProcessGate.Release();
            throw;
        }
    }

    public async Task<int> WaitForExitAsync(TimeSpan timeout, CancellationToken ct = default) {
        var testToken = TestContext.Current?.Execution.CancellationToken ?? CancellationToken.None;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, testToken);
        linked.CancelAfter(timeout);
        try {
            await _process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !testToken.IsCancellationRequested) {
            throw new TimeoutException($"Script {Id} did not exit within {timeout.TotalSeconds:0.###} s.");
        }
        await StopDrainsAsync();
        return _process.ExitCode;
    }

    public void SendTerm() {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new PlatformNotSupportedException("run-with-deadline.sh is Unix-only.");
        if (NativeKill(Id, SigTerm) != 0)
            throw new InvalidOperationException($"kill({Id}, {SigTerm}) failed with errno {Marshal.GetLastPInvokeError()}.");
    }

    public void Dispose() {
        try {
            try {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch (Exception) {
            }
            try {
                _process.WaitForExit((int)_killWait.TotalMilliseconds);
            }
            catch (Exception) {
            }
        }
        finally {
            try {
                _drainCts.Cancel();
            }
            catch (ObjectDisposedException) {
            }
            try {
                _process.Dispose();
            }
            catch (Exception) {
            }
            _drainCts.Dispose();
            ChildProcessGate.Release();
        }
    }

    public static async Task<int> WaitForPidFileAsync(string path, TimeSpan timeout, CancellationToken ct = default) {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout) {
            ct.ThrowIfCancellationRequested();
            try {
                if (File.Exists(path)) {
                    var text = File.ReadAllText(path).Trim();
                    if (int.TryParse(text, out var pid) && pid > 1)
                        return pid;
                }
            }
            catch (IOException) {
            }
            await Task.Delay(25, ct);
        }
        throw new TimeoutException($"No pid in {path} within {timeout.TotalSeconds:0.###} s.");
    }

    public static async Task WaitForDeathAsync(int pid, TimeSpan timeout, CancellationToken ct = default) {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout) {
            ct.ThrowIfCancellationRequested();
            if (!PackOracle.IsProcessAlive(pid))
                return;
            await Task.Delay(25, ct);
        }
        throw new TimeoutException($"Process {pid} is still alive after {timeout.TotalSeconds:0.###} s.");
    }

    /// <summary>Best-effort cleanup for a command started in its own process group by the script.</summary>
    public static async Task KillProcessGroupAsync(int groupId, TimeSpan? timeout = null) {
        if (groupId <= 1)
            return;
        _ = NativeKill(-groupId, SigKill);
        var limit = timeout ?? TimeSpan.FromSeconds(5);
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < limit) {
            if (NativeKill(-groupId, 0) != 0)
                return;
            await Task.Delay(25);
        }
    }

    private async Task StopDrainsAsync() {
        try {
            await _drains.WaitAsync(_drainWait);
        }
        catch (TimeoutException) {
            await _drainCts.CancelAsync();
        }
    }

    private static async Task DrainAsync(StreamReader reader, PolyProcess.BoundedText sink, CancellationToken ct) {
        try {
            await PolyProcess.Drain(reader, sink, ct);
        }
        catch (OperationCanceledException) {
        }
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int NativeKill(int pid, int signal);
}
