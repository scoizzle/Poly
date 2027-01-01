namespace Poly.IntegrationTests.TestHelpers;

/// <summary>Child-process classes run concurrently, so each class checks only the children it booted; this checks
/// every child any class booted, once they have all finished.</summary>
internal static class PackOracleSurvivors {
    [After(TestSession)]
    public static async Task NoRecordedChildSurvivesTheSession() {
        var alive = PackOracle.RecordedChildPids.Where(PackOracle.IsRecordedChildAlive).ToArray();
        await Assert.That(alive).IsEmpty();
    }
}
