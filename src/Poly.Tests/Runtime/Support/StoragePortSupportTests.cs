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
