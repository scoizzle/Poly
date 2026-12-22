using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Tests.Syntax.Analysis;

/// <summary>A new node has a new identity unless the author states otherwise, a replacement chain ends, and
/// module metadata never answers for a node. All of it through the public analyzer surface.</summary>
public class NodeIdentityTests {
    private sealed record MarkMetadata(string Value) : IAnalysisMetadata;

    private sealed class Pass(string name, Action<AnalysisContext, Node> analyze) : INodeAnalyzer {
        public string PassName => name;
        public void Analyze(AnalysisContext context, Node node) => analyze(context, node);
    }

    private static AnalysisResult Run(Node root, Action<AnalysisContext, Node> analyze) =>
        new AnalyzerBuilder().AddAnalyzer(new Pass("test", analyze)).Build()
            .Analyze(root, settings: CSharpAnalysisSettings.Settings);

    [Test]
    public async Task With_NoIdStated_MintsFreshIdAndKeepsLocation() {
        var original = new Assignment(new Variable("x"), new Constant(1)) { Location = new SourceLocation(3, 5) };

        var copy = original with { Value = new Constant(2) };
        var untouched = original with { };

        await Assert.That(copy.Id).IsNotEqualTo(original.Id);
        await Assert.That(untouched.Id).IsNotEqualTo(original.Id);
        await Assert.That(copy.Location).IsEqualTo(original.Location);
        await Assert.That(copy.Destination).IsSameReferenceAs(original.Destination);
    }

    [Test]
    public async Task With_IdStated_KeepsIdentity() {
        var original = new Constant(1);

        var same = original with { Id = original.Id };

        await Assert.That(same).IsEqualTo(original);
    }

    [Test]
    public async Task With_CopyOfAnnotatedNode_DoesNotShareMetadata() {
        var original = new Constant(1);
        var copy = original with { };

        var result = Run(original, (context, node) => context.SetMetadata(node, new MarkMetadata("original")));

        await Assert.That(result.GetMetadata<MarkMetadata>(original)!.Value).IsEqualTo("original");
        await Assert.That(result.GetMetadata<MarkMetadata>(copy)).IsNull();
    }

    [Test]
    public async Task SetNodeReplacement_WithCopy_ResolvesToTheCopy() {
        var original = new Assignment(new Variable("x"), new Constant(1));
        var copy = original with { Value = new Constant(2) };

        var result = Run(original, (context, node) => context.SetNodeReplacement(node, copy));

        await Assert.That(result.GetEffectiveNode(original)).IsSameReferenceAs(copy);
    }

    [Test]
    public async Task SetNodeReplacement_SameIdentity_IsRefused() {
        var original = new Constant(1);

        await Assert.That(() => Run(original, (context, node) => context.SetNodeReplacement(node, node)))
            .ThrowsExactly<ArgumentException>();
        await Assert.That(() => Run(original, (context, node) =>
                context.SetNodeReplacement(node, original with { Id = original.Id, Value = 2 })))
            .ThrowsExactly<ArgumentException>();
    }

    [Test]
    public async Task SetNodeReplacement_ClosingACycle_IsRefusedAndKeepsTheChain() {
        Node a = new Constant(1), b = new Constant(2), c = new Constant(3);

        var result = Run(a, (context, _) => {
            context.SetNodeReplacement(a, b);
            context.SetNodeReplacement(b, c);
            try {
                context.SetNodeReplacement(c, a);
            }
            catch (ArgumentException) {
                context.SetModuleMetadata(new MarkMetadata("refused"));
            }
        });

        await Assert.That(result.GetModuleMetadata<MarkMetadata>()!.Value).IsEqualTo("refused");
        await Assert.That(result.GetEffectiveNode(a)).IsSameReferenceAs(c);
    }

    [Test]
    public async Task SetNodeReplacement_ReplacedAgain_LastOneWins() {
        Node a = new Constant(1), b = new Constant(2), c = new Constant(3);

        var result = Run(a, (context, _) => {
            context.SetNodeReplacement(a, b);
            context.SetNodeReplacement(a, c);
        });

        await Assert.That(result.GetEffectiveNode(a)).IsSameReferenceAs(c);
    }

    [Test]
    public async Task ModuleMetadata_IsNeverReturnedForANode() {
        var root = new Constant(1);
        MarkMetadata? seenByPass = null;

        var result = Run(root, (context, node) => {
            context.SetModuleMetadata(new MarkMetadata("module"));
            seenByPass = context.GetMetadata<MarkMetadata>(node);
        });

        await Assert.That(seenByPass).IsNull();
        await Assert.That(result.GetMetadata<MarkMetadata>(root)).IsNull();
        await Assert.That(result.GetModuleMetadata<MarkMetadata>()!.Value).IsEqualTo("module");
    }

    [Test]
    public async Task SetMetadata_EmptyNodeId_IsRefused() {
        var root = new Constant(1) { Id = NodeId.Empty };

        await Assert.That(() => Run(root, (context, node) => context.SetMetadata(node, new MarkMetadata("x"))))
            .ThrowsExactly<ArgumentException>();
    }

    [Test]
    public async Task Result_ContextChangedAfterAnalysis_IsUnaffected() {
        var root = new Constant(1);
        AnalysisContext? leaked = null;
        var result = Run(root, (context, node) => {
            leaked = context;
            context.SetResolvedType(node, context.TypeSystem.Resolve("System.Int32")!);
            context.SetModuleMetadata(new MarkMetadata("published"));
        });

        leaked!.SetResolvedType(root, leaked!.TypeSystem.Resolve("System.String")!);
        leaked.SetModuleMetadata(new MarkMetadata("late"));

        await Assert.That(result.GetResolvedType(root)!.FullName).IsEqualTo("System.Int32");
        await Assert.That(result.GetModuleMetadata<MarkMetadata>()!.Value).IsEqualTo("published");
    }

    [Test]
    public async Task GetOrAddState_IsSharedAcrossTheWalkAndFreshPerAnalysis() {
        var counts = new List<int>();
        var analyzer = new AnalyzerBuilder().AddAnalyzer(new Pass("count", (context, _) => {
            var state = context.GetOrAddState(static () => new List<string>());
            state.Add("visit");
            counts.Add(context.GetState<List<string>>()!.Count);
        })).Build();

        analyzer.Analyze(new Constant(1), settings: CSharpAnalysisSettings.Settings);
        analyzer.Analyze(new Constant(1), settings: CSharpAnalysisSettings.Settings);

        await Assert.That(counts).IsEquivalentTo([1, 1]);
    }
}