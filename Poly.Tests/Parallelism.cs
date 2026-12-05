using TUnit.Core.Interfaces;

[assembly: ParallelLimiter<Poly.Tests.TestParallelLimit>]
[assembly: Timeout(180_000)]

namespace Poly.Tests;

/// <summary>Caps how many tests run at once. The suite's long poles are Roslyn
/// compilations (golden files, printed C#, demo domains); running a dozen of them
/// concurrently peaks the test host at 7-8 GB and pushes a 16-18 GB machine into
/// swap. Four concurrent compilations peak near 2 GB and finish faster.
/// With server GC (runtimeconfig.template.json) the collector no longer serializes the
/// run, and six at once is the measured optimum (2026-12-05, 12 cores, in-process suite):
/// 4 → 1m49s, 6 → 1m28s, 8 → 1m40s, at a peak RSS of 3.5-3.8 GB under the 4 GiB cap.
/// The assembly timeout here and the GC heap cap in runtimeconfig.template.json
/// exist because a hung or leaking test froze an 18 GB machine on 2026-11-11: a
/// test that trips either limit is a bug to report, never a limit to raise.
/// Measured since, the freeze was contention, not one hung test: clean single
/// full runs take 43-53 s at a peak RSS of 4.1-5.95 GB with no swapping. The
/// timeout's limit is that a test blocked synchronously is failed on time but its
/// thread cannot be killed, so the run-level <c>--timeout</c> is the backstop (CI passes <c>--timeout 10m</c>).
/// This suite is in-process: a test that starts a process belongs in
/// <c>Poly.IntegrationTests</c>, which carries its own limit and the per-test
/// <c>[Timeout(300_000)]</c> note for the tests that boot or rebuild twice.</summary>
public sealed class TestParallelLimit : IParallelLimit {
    public int Limit => 6;
}