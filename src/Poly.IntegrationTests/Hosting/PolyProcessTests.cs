namespace Poly.IntegrationTests.TestHelpers;

/// <summary>The child-process runner's one smoke: a child that outlives its timeout is killed, so the suite cannot
/// leak children.</summary>
[ParallelLimiter<ChildProcessTestLimit>]
public class PolyProcessTests {
    [Test]
    public async Task Run_TimesOut_KillsChild() {
        var (dll, _) = PolyProcess.HostFiles("Poly");
        var pid = 0;
        var spec = new ChildSpec(dll, ["mcp"]) { Timeout = TimeSpan.FromSeconds(2), Started = p => pid = p };

        var ex = await Assert.ThrowsAsync<PolyTimeoutException>(() => PolyProcess.RunAsync(spec));

        await Assert.That(ex!.Killed).IsTrue();
        await Assert.That(pid).IsGreaterThan(0);
        await Assert.That(PackOracle.IsProcessAlive(pid)).IsFalse();
    }
}