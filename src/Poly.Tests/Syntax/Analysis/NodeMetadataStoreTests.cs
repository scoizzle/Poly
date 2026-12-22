namespace Poly.Tests.Syntax.Analysis;

public class NodeMetadataStoreTests {
    // --- Set overwrite semantics ---

    [Test]
    public async Task Set_CalledTwiceForSameNodeAndType_OverwritesWithoutThrowing() {
        var store = new NodeMetadataStore();
        var node = new Constant(1);

        store.SetForNode(node, new ValueMetadata(10));
        store.SetForNode(node, new ValueMetadata(20));

        await Assert.That(store.GetForNode<ValueMetadata>(node)!.Value).IsEqualTo(20);
    }

    // --- RemoveAll ---

    [Test]
    public async Task RemoveAll_ClearsAllMetadataForNode() {
        var store = new NodeMetadataStore();
        var node = new Constant(1);

        store.SetForNode(node, new ValueMetadata(1));
        store.SetForNode(node, new LabelMetadata("x"));
        store.RemoveAll(node);

        await Assert.That(store.GetForNode<ValueMetadata>(node)).IsNull();
        await Assert.That(store.GetForNode<LabelMetadata>(node)).IsNull();
    }

    [Test]
    public async Task RemoveAll_DoesNotAffectOtherNodes() {
        var store = new NodeMetadataStore();
        var nodeA = new Constant(1);
        var nodeB = new Constant(2);

        store.SetForNode(nodeA, new ValueMetadata(1));
        store.SetForNode(nodeB, new ValueMetadata(2));
        store.RemoveAll(nodeA);

        await Assert.That(store.GetForNode<ValueMetadata>(nodeA)).IsNull();
        await Assert.That(store.GetForNode<ValueMetadata>(nodeB)!.Value).IsEqualTo(2);
    }

    // --- GetOrAdd ---

    [Test]
    public async Task GetOrAdd_WhenEntryMissing_CreatesAndReturnsNewEntry() {
        var store = new NodeMetadataStore();
        var node = new Constant(1);

        var result = store.GetOrAddForNode(node, static () => new ValueMetadata(42));

        await Assert.That(result.Value).IsEqualTo(42);
    }

    [Test]
    public async Task GetOrAdd_WhenEntryExists_ReturnsExistingWithoutCallingFactory() {
        var store = new NodeMetadataStore();
        var node = new Constant(1);

        store.SetForNode(node, new ValueMetadata(7));
        var factoryCalled = false;
        var result = store.GetOrAddForNode(node, () => { factoryCalled = true; return new ValueMetadata(99); });

        await Assert.That(result.Value).IsEqualTo(7);
        await Assert.That(factoryCalled).IsFalse();
    }

    // --- Inline-to-overflow promotion ---

    [Test]
    public async Task Set_ExceedingInlineCapacity_StillRetrievesAllEntries() {
        var store = new NodeMetadataStore();
        var node = new Constant(1);

        store.SetForNode(node, new ValueMetadata(1));
        store.SetForNode(node, new LabelMetadata("a"));
        store.SetForNode(node, new FlagMetadata(true));
        store.SetForNode(node, new CountMetadata(10));
        store.SetForNode(node, new ValueMetadata(99)); // overwrite in overflow

        await Assert.That(store.GetForNode<ValueMetadata>(node)!.Value).IsEqualTo(99);
        await Assert.That(store.GetForNode<LabelMetadata>(node)!.Label).IsEqualTo("a");
        await Assert.That(store.GetForNode<FlagMetadata>(node)!.Flag).IsTrue();
        await Assert.That(store.GetForNode<CountMetadata>(node)!.Count).IsEqualTo(10);
    }

    // --- Remove<T> ---

    [Test]
    public async Task Remove_RemovesOnlySpecifiedType() {
        var store = new NodeMetadataStore();
        var node = new Constant(1);

        store.SetForNode(node, new ValueMetadata(5));
        store.SetForNode(node, new LabelMetadata("hello"));
        store.Remove<ValueMetadata>(node);

        await Assert.That(store.GetForNode<ValueMetadata>(node)).IsNull();
        await Assert.That(store.GetForNode<LabelMetadata>(node)!.Label).IsEqualTo("hello");
    }

    // --- Remove then add a new type (stale inline slot must not resurface) ---

    [Test]
    public async Task Remove_ThenSetNewType_PromotesFromRemainingEntriesWithoutStaleSlot() {
        var store = new NodeMetadataStore();
        var node = new Constant(1);

        // Fill enough distinct types to force inline mode (≤ 4 entries).
        store.SetForNode(node, new ValueMetadata(1));
        store.SetForNode(node, new LabelMetadata("a"));

        // Remove the entry in the middle of the inline array, then add a new 3rd
        // type. If the vacated trailing slot was not cleared and later (via the
        // promotion loop) read as a live entry, the removed metadata would leak
        // back into the overflow.
        store.Remove<ValueMetadata>(node);
        store.SetForNode(node, new FlagMetadata(true));

        await Assert.That(store.GetForNode<ValueMetadata>(node)).IsNull();
        await Assert.That(store.GetForNode<LabelMetadata>(node)!.Label).IsEqualTo("a");
        await Assert.That(store.GetForNode<FlagMetadata>(node)!.Flag).IsTrue();
    }

    // --- Copy constructor (snapshot) ---

    [Test]
    public async Task CopyConstructor_IsIndependent_OfOriginal() {
        var original = new NodeMetadataStore();
        var node = new Constant(1);

        original.SetForNode(node, new ValueMetadata(1));
        var copy = new NodeMetadataStore(original);

        copy.SetForNode(node, new ValueMetadata(99));

        await Assert.That(original.GetForNode<ValueMetadata>(node)!.Value).IsEqualTo(1);
        await Assert.That(copy.GetForNode<ValueMetadata>(node)!.Value).IsEqualTo(99);
    }

    // --- Module metadata is its own namespace ---

    [Test]
    public async Task GetForNode_OnlyModuleMetadataStored_ReturnsNull() {
        var store = new NodeMetadataStore();
        var node = new Constant(1);

        store.SetModule(new ValueMetadata(1));

        await Assert.That(store.GetForNode<ValueMetadata>(node)).IsNull();
        await Assert.That(store.GetAll(node)).IsEmpty();
        await Assert.That(store.GetModule<ValueMetadata>()!.Value).IsEqualTo(1);
    }

    [Test]
    public async Task GetModule_OnlyNodeMetadataStored_ReturnsNull() {
        var store = new NodeMetadataStore();

        store.SetForNode(new Constant(1), new ValueMetadata(1));

        await Assert.That(store.GetModule<ValueMetadata>()).IsNull();
    }

    [Test]
    public async Task NodeOperations_EmptyNodeId_Throw() {
        var store = new NodeMetadataStore();
        var node = new Constant(1) { Id = NodeId.Empty };

        await Assert.That(() => store.SetForNode(node, new ValueMetadata(1))).ThrowsExactly<ArgumentException>();
        await Assert.That(() => store.GetForNode<ValueMetadata>(node)).ThrowsExactly<ArgumentException>();
        await Assert.That(() => store.GetOrAddForNode(node, static () => new ValueMetadata(1))).ThrowsExactly<ArgumentException>();
        await Assert.That(() => store.GetAll(node)).ThrowsExactly<ArgumentException>();
        await Assert.That(() => store.Remove<ValueMetadata>(node)).ThrowsExactly<ArgumentException>();
        await Assert.That(() => store.RemoveAll(node)).ThrowsExactly<ArgumentException>();
        await Assert.That(() => store.RemoveAll(NodeId.Empty)).ThrowsExactly<ArgumentException>();
    }

    [Test]
    public async Task CopyConstructor_ModuleMetadata_IsIndependentOfOriginal() {
        var original = new NodeMetadataStore();
        original.SetModule(new ValueMetadata(1));

        var copy = new NodeMetadataStore(original);
        original.SetModule(new ValueMetadata(2));

        await Assert.That(copy.GetModule<ValueMetadata>()!.Value).IsEqualTo(1);
    }

    // --- Test metadata types ---

    private sealed record ValueMetadata(int Value) : IAnalysisMetadata;
    private sealed record LabelMetadata(string Label) : IAnalysisMetadata;
    private sealed record FlagMetadata(bool Flag) : IAnalysisMetadata;
    private sealed record CountMetadata(int Count) : IAnalysisMetadata;
}