namespace Poly.Tests.Syntax.Analysis;

public class SyntaxDiffUtilTests {
    [Test]
    public async Task Compare_WhenNodeAddedRemovedAndChanged_ReportsAllCategories() {
        var sharedRootId = NodeId.NewId();
        var sharedChildId = NodeId.NewId();
        var removedId = NodeId.NewId();
        var addedId = NodeId.NewId();

        var before = new Block([
            new Constant(1) { Id = sharedChildId },
            new Constant(10) { Id = removedId }
        ]) { Id = sharedRootId };

        var after = new Block([
            new Constant(2) { Id = sharedChildId },
            new Constant(20) { Id = addedId }
        ]) { Id = sharedRootId };

        var diff = NodeDiffUtil.Compare(before, after, GetNodeName, BuildFingerprint);

        await Assert.That(diff.Added.Any(node => node.NodeId == addedId)).IsTrue();
        await Assert.That(diff.Removed.Any(node => node.NodeId == removedId)).IsTrue();
        await Assert.That(diff.Changed.Any(node => node.NodeId == sharedChildId)).IsTrue();
    }

    [Test]
    public async Task CompareSnapshots_WithAnalysis_AttachesDiagnosticsToChangedNodes() {
        var sharedRootId = NodeId.NewId();
        var changedId = NodeId.NewId();

        var before = new Block([
            new Constant(1) { Id = changedId }
        ]) { Id = sharedRootId };

        var afterLeaf = new Constant(2) { Id = changedId };
        var after = new Block([afterLeaf]) { Id = sharedRootId };

        var beforeSnapshot = NodeDiffUtil.CaptureSnapshot(before, GetNodeName, BuildFingerprint);
        var afterSnapshot = NodeDiffUtil.CaptureSnapshot(after, GetNodeName, BuildFingerprint);

        var analysis = new AnalyzerBuilder().Build().Analyze(after, setup: ctx =>
            ctx.ReportWarning(afterLeaf, "changed leaf", "DIFF001"), settings: CSharpAnalysisSettings.Settings);

        var diff = NodeDiffUtil.CompareSnapshots(beforeSnapshot, afterSnapshot, analysis);
        var changed = diff.Changed.Single(entry => entry.NodeId == changedId);

        await Assert.That(changed.RelatedDiagnostics.Count).IsEqualTo(1);
        await Assert.That(changed.RelatedDiagnostics[0].Code).IsEqualTo("DIFF001");
    }

    private static string GetNodeName(Node node) => node switch {
        Constant constant => constant.Value?.ToString() ?? "null",
        _ => node.GetType().Name
    };

    private static string BuildFingerprint(Node node) => node switch {
        Constant constant => $"Constant|{constant.Value}",
        Block block => $"Block|children:{block.Nodes.Count}",
        _ => node.GetType().Name
    };
}