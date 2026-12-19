using PortContract = Poly.Runtime.IStoragePort;
using RuntimePort = Poly.Runtime.InMemoryStoragePort;

namespace Poly.Tests.Runtime.Support;

/// <summary>
/// Ports the <c>IStoragePort</c>/<c>InMemoryStoragePort</c> contract onto the two-sided harness.
/// The journaled <c>ModuleStoragePort</c> cases are dropped per slice 16c decision 3
/// (<c>IStorageJournal</c> removed).
/// </summary>
public class StoragePortSupportTests {
    [Test]
    public async Task Port_ExistsReserveRecordRelease_AgreeAcrossSides() {
        var run = SupportSides.Start();
        var printed = run.A.NewPort();
        var vm = run.B.NewPort();

        foreach (var port in new[] { printed, vm }) {
            var before = port.Exists("Patron", "Email", "a@b.c");
            await Assert.That(before.Threw).IsFalse().Because(before.Message ?? "");
            await Assert.That(before.Value).IsFalse();

            await Assert.That(port.TryReserve("Patron", "Email", "a@b.c").Value).IsTrue();
            await Assert.That(port.TryReserve("Patron", "Email", "a@b.c").Value).IsFalse();
            await Assert.That(port.Exists("Patron", "Email", "a@b.c").Value).IsTrue();
            await Assert.That(port.Exists("Patron", "Email", "other@b.c").Value).IsFalse();

            var record = port.Record("Patron", "Email", "rec@b.c");
            await Assert.That(record.Threw).IsFalse().Because(record.Message ?? "");
            await Assert.That(port.Exists("Patron", "Email", "rec@b.c").Value).IsTrue();

            var release = port.Release("Patron", "Email", "a@b.c");
            await Assert.That(release.Threw).IsFalse().Because(release.Message ?? "");
            await Assert.That(port.Exists("Patron", "Email", "a@b.c").Value).IsFalse();
            await Assert.That(port.TryReserve("Patron", "Email", "a@b.c").Value).IsTrue();
        }
    }

    [Test]
    public async Task Port_NullArguments_ThrowBeforeMutation_AgreeAcrossSides() {
        var run = SupportSides.Start();
        var printed = run.A.NewPort();
        var vm = run.B.NewPort();

        foreach (var port in new[] { printed, vm }) {
            var calls = new (string Name, Func<SupportOutcome<bool>> Call)[] {
                ("TryReserve", () => port.TryReserve(null!, "Email", "a@b.c")),
                ("TryReserve", () => port.TryReserve("Patron", null!, "a@b.c")),
                ("TryReserve", () => port.TryReserve("Patron", "Email", null!)),
                ("Exists", () => port.Exists(null!, "Email", "a@b.c")),
                ("Exists", () => port.Exists("Patron", null!, "a@b.c")),
                ("Exists", () => port.Exists("Patron", "Email", null!)),
                ("Record", () => port.Record(null!, "Email", "a@b.c")),
                ("Release", () => port.Release("Patron", "Email", null!)),
            };
            foreach (var (name, call) in calls) {
                _ = name;
                var outcome = call();
                await Assert.That(outcome.ExceptionType).IsEqualTo("ArgumentNullException");
                await Assert.That(outcome.ParamName is "entity" or "property" or "value").IsTrue().Because(outcome.ParamName ?? "null");
            }
            await Assert.That(port.Exists("Patron", "Email", "a@b.c").Value).IsFalse();
            await Assert.That(port.TryReserve("Patron", "Email", "a@b.c").Value).IsTrue();
        }
    }

    [Test]
    public async Task TryReserve_ParallelSameKeys_ExactlyOneWins_PerKey() {
        const int threadCount = 24;
        const int keyCount = 30;
        var keys = Enumerable.Range(0, keyCount).Select(static k => $"patron{k}@example.test").ToArray();
        foreach (var side in new[] { "printed", "vm" }) {
            var run = SupportSides.Start();
            var port = side == "printed" ? run.A.NewPort() : run.B.NewPort();
            using var barrier = new Barrier(threadCount);
            var outcomes = new SupportOutcome<int>[threadCount];
            var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            var threads = new Thread[threadCount];
            for (var t = 0; t < threadCount; t++) {
                var index = t;
                threads[t] = new Thread(() => {
                    try {
                        barrier.SignalAndWait(TimeSpan.FromSeconds(30));
                        outcomes[index] = port.TryReserveMany("Patron", "Email", keys);
                    }
                    catch (Exception exception) {
                        failures.Enqueue(exception);
                    }
                }) { IsBackground = true };
            }
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();

            await Assert.That(failures.Count).IsEqualTo(0).Because(side);
            var wins = 0;
            foreach (var outcome in outcomes) {
                if (outcome.Threw)
                    wins = -1;
                else
                    wins += outcome.Value;
            }
            await Assert.That(wins).IsEqualTo(keyCount).Because(side);
            foreach (var key in keys)
                await Assert.That((port.Exists("Patron", "Email", key)).Value).IsTrue().Because(side + " " + key);
            foreach (var key in keys) {
                var release = port.Release("Patron", "Email", key);
                await Assert.That(release.Threw).IsFalse().Because(side);
            }
            await Assert.That((port.Exists("Patron", "Email", keys[0])).Value).IsFalse().Because(side);
            await Assert.That((port.TryReserve("Patron", "Email", keys[0])).Value).IsTrue().Because(side);
        }
    }

    [Test]
    public async Task Port_ReferenceImplementation_MatchesTheContract() {
        PortContract clr = new RuntimePort();
        var run = SupportSides.Start();
        var printed = run.A.NewPort();
        var vm = run.B.NewPort();

        await Assert.That(clr.Exists("Patron", "Email", "a@b.c")).IsFalse();
        await Assert.That(printed.Exists("Patron", "Email", "a@b.c").Value).IsFalse();
        await Assert.That(vm.Exists("Patron", "Email", "a@b.c").Value).IsFalse();

        await Assert.That(clr.TryReserve("Patron", "Email", "a@b.c")).IsTrue();
        await Assert.That(printed.TryReserve("Patron", "Email", "a@b.c").Value).IsTrue();
        await Assert.That(vm.TryReserve("Patron", "Email", "a@b.c").Value).IsTrue();

        await Assert.That(clr.TryReserve("Patron", "Email", "a@b.c")).IsFalse();
        await Assert.That(printed.TryReserve("Patron", "Email", "a@b.c").Value).IsFalse();
        await Assert.That(vm.TryReserve("Patron", "Email", "a@b.c").Value).IsFalse();
    }
}
