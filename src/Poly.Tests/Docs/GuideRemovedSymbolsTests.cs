namespace Poly.Tests.Docs;

/// <summary>
/// The DSL guide is the product-true reference. Symbols removed from the runtime must not survive
/// in it as live instructions (#1684, #1689), and the shared-transaction replacement is named.
/// </summary>
public class GuideRemovedSymbolsTests {
    private static readonly string[] RemovedSymbols = [
        "WorkspaceExecutionContext",
        "ActionScope",
        "IActionScoped",
        "CaptureActionState",
        "RestoreActionState",
        "TrackKey",
        "UntrackKey",
    ];

    [Test]
    public async Task Guide_NeverNamesRemovedRuntimeSymbols() {
        var guide = GuideBlocks.ReadGuide();
        var found = RemovedSymbols
            .Where(symbol => guide.Contains(symbol, StringComparison.Ordinal))
            .ToList();
        await Assert.That(string.Join(", ", found)).IsEmpty()
            .Because("the guide must describe the current runtime, never removed symbols: "
                + string.Join(", ", found));
    }

    [Test]
    public async Task Guide_NamesCurrentSharedTransactionSymbols() {
        var guide = GuideBlocks.ReadGuide();
        await Assert.That(guide).Contains("WorkspaceTransactionScope");
        await Assert.That(guide).Contains("WorkspaceTransactionDatabase");
        await Assert.That(guide).Contains("CanJoinSharedTransaction");
    }
}
