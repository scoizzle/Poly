namespace Poly.Tests.TestHelpers;

public sealed partial class ParityScenario {
    /// <summary>The explicit traced variant: the same run inside <see cref="VmTraceCapture"/>.</summary>
    public (IReadOnlyList<ParityOutcome> Simulate, IReadOnlyList<ParityOutcome> Printed) RunTraced(
        Action<ParitySide> steps) {
        using var capture = VmTraceCapture.Start();
        var outcomes = Run(steps);
        if (!capture.All.Any(activity => activity.Name == "vm.run"))
            throw new InvalidOperationException("A traced parity run produced no vm.run activity.");
        return outcomes;
    }

    /// <summary><see cref="AssertAgree(Action{ParitySide})"/> under <see cref="VmTraceCapture"/>.</summary>
    public async Task<IReadOnlyList<ParityOutcome>> AssertAgreeTraced(Action<ParitySide> steps) {
        var (simulate, printed) = RunTraced(steps);
        await Assert.That(Differences(simulate, printed)).IsEmpty();
        return simulate;
    }
}
