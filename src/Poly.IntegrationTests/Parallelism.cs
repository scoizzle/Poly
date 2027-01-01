using TUnit.Core.Interfaces;

[assembly: ParallelLimiter<Poly.IntegrationTests.TestParallelLimit>]
[assembly: Timeout(180_000)]

namespace Poly.IntegrationTests;

/// <summary>Caps how many integration tests run at once. Every test here boots or drives a child process,
/// and those children are capped by <c>ChildProcessGate</c>; this limit keeps further tests compiling or
/// preparing a fixture from starving the child slots. The heavy child-process classes run under
/// <see cref="ChildProcessTestLimit"/> instead.
/// The assembly timeout here and the GC heap cap in runtimeconfig.template.json are the same guard the
/// unit suite carries: a test that trips either limit is a bug to report, never a limit to raise.
/// A test that boots or rebuilds twice carries its own <c>[Timeout(300_000)]</c>
/// (<c>PackOracleMatrixTests</c>'s boot rows and the schema-id boot rows); its ceiling is not raised
/// here, because a wider default would hide the contention this limit exists to surface.
/// The run-level <c>--timeout</c> is the backstop (CI passes <c>--timeout 10m</c>).</summary>
public sealed class TestParallelLimit : IParallelLimit {
    public int Limit => 4;
}

/// <summary>Caps how many of the heavy child-process classes run at once: an SDK build of a generated workspace, a
/// booted pack app, a poly build. They used to share one <c>[NotInParallel]</c> key, a single serial chain that was
/// the whole suite's wall time (issue #1988). A class carrying this limiter runs under it instead of under
/// <see cref="TestParallelLimit"/>, so two of them run beside the other tests; measured on 12 cores, a third made the
/// run no faster while pushing the load average past 25. Their children still draw on <c>ChildProcessGate</c>.</summary>
public sealed class ChildProcessTestLimit : IParallelLimit {
    public int Limit => 2;
}
