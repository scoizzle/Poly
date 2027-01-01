using System.Diagnostics;
using System.Globalization;

using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>#1265: scripts/run-with-deadline.sh is the CI gate. Fixture-driven checks of its deadline, memory,
/// swap, exit-code, straggler and TERM contracts, driven through temporary meminfo and /proc fixtures.</summary>
[ParallelLimiter<ChildProcessTestLimit>]
public class RunWithDeadlineTests {
    private const string MissingMeminfo = "no-such-meminfo";

    [Test]
    [Timeout(60_000)]
    public async Task Deadline_KillsRunningCommand_ExitsOne_ReportsDeadline(CancellationToken cancellationToken) {
        using var fixture = new Fixture();
        var pidFile = Path.Combine(fixture.Root, "pid");
        var command = fixture.WriteScript("long.sh", "echo $$ > \"$1\"\nexec sleep 30\n");
        using var script = await DeadlineScript.StartAsync(
            ScriptPath, ["2", "bash", command, pidFile], fixture.Env(MissingMeminfo), cancellationToken);
        var pid = 0;
        try {
            pid = await DeadlineScript.WaitForPidFileAsync(pidFile, TimeSpan.FromSeconds(5), cancellationToken);
            var exit = await script.WaitForExitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            var output = script.Output;
            await DeadlineScript.WaitForDeathAsync(pid, TimeSpan.FromSeconds(5), cancellationToken);
            var errorLine = await SingleErrorLineAsync(output);

            await Assert.That(exit).IsEqualTo(1);
            await Assert.That(errorLine).Contains("after 2s");
            await Assert.That(output).DoesNotContain("MemAvailable");
            await Assert.That(output).DoesNotContain("SwapFree");
            await Assert.That(HasSummaryLine(output)).IsTrue();
        }
        finally {
            await DeadlineScript.KillProcessGroupAsync(pid);
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task Memory_LowAvailableOnTwoSamples_KillsGroupExitsOne(CancellationToken cancellationToken) {
        using var fixture = new Fixture();
        var pidFile = Path.Combine(fixture.Root, "pid");
        File.WriteAllText(fixture.Meminfo, Meminfo(availMb: 100, swapTotalMb: 512, swapFreeMb: 512));
        var command = fixture.WriteScript("long.sh", "echo $$ > \"$1\"\nexec sleep 30\n");
        using var script = await DeadlineScript.StartAsync(
            ScriptPath, ["15", "bash", command, pidFile], fixture.Env(fixture.Meminfo), cancellationToken);
        var watch = Stopwatch.StartNew();
        var pid = 0;
        try {
            pid = await DeadlineScript.WaitForPidFileAsync(pidFile, TimeSpan.FromSeconds(5), cancellationToken);
            var exit = await script.WaitForExitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            var elapsed = watch.Elapsed;
            var output = script.Output;
            await DeadlineScript.WaitForDeathAsync(pid, TimeSpan.FromSeconds(5), cancellationToken);
            var errorLine = await SingleErrorLineAsync(output);

            await Assert.That(exit).IsEqualTo(1);
            // The script's two 2-second meminfo samples must both run before it kills at ~4s.
            await Assert.That(elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(3.5));
            await Assert.That(elapsed).IsLessThan(TimeSpan.FromSeconds(30));
            await Assert.That(errorLine).Contains("MemAvailable 100MB");
            await Assert.That(errorLine).Contains("200MB");
            await Assert.That(errorLine).Contains("two consecutive samples");
            await Assert.That(HasSummaryLine(output)).IsTrue();
        }
        finally {
            await DeadlineScript.KillProcessGroupAsync(pid);
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task Swap_LowSwapFree_KillsGroupExitsOne(CancellationToken cancellationToken) {
        using var fixture = new Fixture();
        var pidFile = Path.Combine(fixture.Root, "pid");
        File.WriteAllText(fixture.Meminfo, Meminfo(availMb: 4096, swapTotalMb: 2048, swapFreeMb: 500));
        var command = fixture.WriteScript("long.sh", "echo $$ > \"$1\"\nexec sleep 30\n");
        using var script = await DeadlineScript.StartAsync(
            ScriptPath, ["15", "bash", command, pidFile], fixture.Env(fixture.Meminfo), cancellationToken);
        var pid = 0;
        try {
            pid = await DeadlineScript.WaitForPidFileAsync(pidFile, TimeSpan.FromSeconds(5), cancellationToken);
            var exit = await script.WaitForExitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            var output = script.Output;
            await DeadlineScript.WaitForDeathAsync(pid, TimeSpan.FromSeconds(5), cancellationToken);
            var errorLine = await SingleErrorLineAsync(output);

            await Assert.That(exit).IsEqualTo(1);
            await Assert.That(errorLine).Contains("SwapFree 500MB");
            await Assert.That(errorLine).Contains("1000MB");
            await Assert.That(HasSummaryLine(output)).IsTrue();
        }
        finally {
            await DeadlineScript.KillProcessGroupAsync(pid);
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(7)]
    [Timeout(60_000)]
    public async Task ExitCode_PropagatesWithoutKill(int expectedExit, CancellationToken cancellationToken) {
        using var fixture = new Fixture();
        using var script = await DeadlineScript.StartAsync(
            ScriptPath, ["10", "bash", "-c", $"exit {expectedExit}"], fixture.Env(MissingMeminfo), cancellationToken);
        var exit = await script.WaitForExitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        var output = script.Output;

        await Assert.That(exit).IsEqualTo(expectedExit);
        await Assert.That(output).DoesNotContain("::error::");
        await Assert.That(output).DoesNotContain("::warning::");
        await Assert.That(output).Contains("memory: unavailable");
        await Assert.That(HasSummaryLine(output)).IsTrue();
    }

    [Test]
    [Timeout(60_000)]
    public async Task Straggler_AfterCommandExit_WarnsAndKillsLeftover(CancellationToken cancellationToken) {
        using var fixture = new Fixture();
        var commandPidFile = Path.Combine(fixture.Root, "command.pid");
        var stragglerPidFile = Path.Combine(fixture.Root, "straggler.pid");
        var command = fixture.WriteScript(
            "straggler.sh",
            "echo $$ > \"$1\"\nsleep 30 &\necho $! > \"$2\"\nexit 0\n");
        using var script = await DeadlineScript.StartAsync(
            ScriptPath, ["15", "bash", command, commandPidFile, stragglerPidFile], fixture.Env(MissingMeminfo), cancellationToken);
        var commandPid = 0;
        var stragglerPid = 0;
        try {
            commandPid = await DeadlineScript.WaitForPidFileAsync(commandPidFile, TimeSpan.FromSeconds(5), cancellationToken);
            stragglerPid = await DeadlineScript.WaitForPidFileAsync(stragglerPidFile, TimeSpan.FromSeconds(5), cancellationToken);
            var exit = await script.WaitForExitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            var output = script.Output;
            await DeadlineScript.WaitForDeathAsync(stragglerPid, TimeSpan.FromSeconds(5), cancellationToken);

            await Assert.That(exit).IsEqualTo(0);
            await Assert.That(output).Contains("::warning::");
            await Assert.That(MentionsPid(output, stragglerPid)).IsTrue();
            await Assert.That(HasSummaryLine(output)).IsTrue();
        }
        finally {
            await DeadlineScript.KillProcessGroupAsync(commandPid);
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task Term_KillsGroup_PrintsSummary_Exits143(CancellationToken cancellationToken) {
        using var fixture = new Fixture();
        var pidFile = Path.Combine(fixture.Root, "pid");
        var command = fixture.WriteScript("long.sh", "echo $$ > \"$1\"\nexec sleep 30\n");
        using var script = await DeadlineScript.StartAsync(
            ScriptPath, ["30", "bash", command, pidFile], fixture.Env(MissingMeminfo), cancellationToken);
        var pid = 0;
        try {
            pid = await DeadlineScript.WaitForPidFileAsync(pidFile, TimeSpan.FromSeconds(5), cancellationToken);
            script.SendTerm();
            var exit = await script.WaitForExitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            var output = script.Output;
            await DeadlineScript.WaitForDeathAsync(pid, TimeSpan.FromSeconds(5), cancellationToken);

            await Assert.That(exit).IsEqualTo(143);
            await Assert.That(HasSummaryLine(output)).IsTrue();
        }
        finally {
            await DeadlineScript.KillProcessGroupAsync(pid);
        }
    }

    private static string ScriptPath =>
        Path.Combine(HostingTestSupport.RepoRoot(), "scripts", "run-with-deadline.sh");

    private static async Task<string> SingleErrorLineAsync(string output) {
        var errorLines = output.Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.StartsWith("::error::", StringComparison.Ordinal))
            .ToArray();
        await Assert.That(errorLines.Length).IsEqualTo(1);
        return errorLines[0];
    }

    private static bool HasSummaryLine(string output) =>
        output.Split('\n').Any(line => line.StartsWith("memory:", StringComparison.Ordinal));

    private static bool MentionsPid(string output, int pid) {
        var text = pid.ToString(CultureInfo.InvariantCulture);
        return output.Split('\n')
            .Select(line => line.TrimStart())
            .Any(line => line.StartsWith(text + " ", StringComparison.Ordinal));
    }

    private static string Meminfo(int availMb, int swapTotalMb, int swapFreeMb) =>
        $"MemTotal:       16777216 kB\n"
        + $"MemAvailable:   {(long)availMb * 1024} kB\n"
        + $"SwapTotal:      {(long)swapTotalMb * 1024} kB\n"
        + $"SwapFree:       {(long)swapFreeMb * 1024} kB\n";

    private sealed class Fixture : IDisposable {
        public string Root { get; } = Directory.CreateTempSubdirectory("poly-deadline-").FullName;
        public string Meminfo => Path.Combine(Root, "meminfo");
        public string Proc => Path.Combine(Root, "proc");

        public Fixture() => Directory.CreateDirectory(Proc);

        public string WriteScript(string name, string body) {
            var path = Path.Combine(Root, name);
            File.WriteAllText(path, "#!/usr/bin/env bash\n" + body);
            return path;
        }

        public IReadOnlyDictionary<string, string?> Env(string meminfoName) => new Dictionary<string, string?> {
            ["POLY_MEMINFO"] = Path.IsPathRooted(meminfoName) ? meminfoName : Path.Combine(Root, meminfoName),
            ["POLY_PROC"] = Proc,
        };

        public void Dispose() {
            try {
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception) {
            }
        }
    }
}
