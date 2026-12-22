using System.Threading;

namespace Poly.Tests.TestHelpers;

/// <summary>
/// Process-wide teardown counters for the two expensive test-suite operations whose cost we want
/// to watch per shard: Roslyn compilation emits and parity scenarios built. Each recording site is
/// one interlocked increment; the totals are printed once at assembly teardown.
/// </summary>
public static class TestTimingCounters {
    static long _roslynEmits;
    static long _parityScenariosBuilt;

    public static void RecordRoslynEmit() => Interlocked.Increment(ref _roslynEmits);

    public static void RecordParityScenarioBuilt() => Interlocked.Increment(ref _parityScenariosBuilt);

    public static long RoslynEmits => Interlocked.Read(ref _roslynEmits);

    public static long ParityScenariosBuilt => Interlocked.Read(ref _parityScenariosBuilt);

    [After(HookType.Assembly)]
    public static void ReportAtAssemblyTeardown() {
        // Write to the process stdout handle: the test runner captures Console.Out per test and
        // hides it for passing tests.
        using var stdout = Console.OpenStandardOutput();
        using var writer = new StreamWriter(stdout);
        writer.WriteLine($"timing-counters: roslyn-emits={RoslynEmits} parity-scenarios-built={ParityScenariosBuilt}");
        writer.Flush();
    }
}
