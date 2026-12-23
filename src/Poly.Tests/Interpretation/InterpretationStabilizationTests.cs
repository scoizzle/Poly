using Poly.Interpretation;
using Poly.Interpretation.Analysis.ConstantFolding;
using Poly.Interpretation.Analysis.ControlFlow;
using Poly.Interpretation.Analysis.Nullability;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Extensions.CSharp;
using Poly.Interpretation.Vm;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Interpretation;

public class InterpretationStabilizationTests {
    [Test]
    public async Task CompileChecked_MissingMember_Throws() {
        var analyzer = AnalyzePerson();
        var entity = new Parameter("entity", new TypeReference("Person"));
        await Assert.That(() =>
            CSharpInterpreter.CompileChecked(new Member(entity, "Nope"), analyzer)
        ).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Execute_UnresolvedMemberRead_Throws() {
        var e = new Parameter("entity");
        await Assert.That(() => CSharpInterpreter.Compile(new Member(e, "Age")))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task VmForEach_IntArray_SumsItems() {
        var sum = new Variable("sum");
        var item = new Variable("item");
        var node = new Block([
            new Assignment(sum, new Constant(0L)),
            new ForEachLoop(
                item,
                new Constant(new[] { 1, 2, 3, 4 }),
                new Assignment(sum, new Add(sum, item))),
            sum
        ], [sum]);
        var program = CSharpInterpreter.Compile(node);
        using var exec = CSharpInterpreter.Execute(program);
        await Assert.That(exec.Result.GetValue<long>()).IsEqualTo(10L);
    }

    [Test]
    public async Task VmForEach_HashSet_SumsItems() {
        var sum = new Variable("sum");
        var item = new Variable("item");
        var node = new Block([
            new Assignment(sum, new Constant(0L)),
            new ForEachLoop(
                item,
                new Constant(new HashSet<int> { 1, 2, 3 }),
                new Assignment(sum, new Add(sum, item))),
            sum
        ], [sum]);
        var program = CSharpInterpreter.Compile(node);
        using var exec = CSharpInterpreter.Execute(program);
        await Assert.That(exec.Result.GetValue<long>()).IsEqualTo(6L);
    }

    [Test]
    public async Task VmForEach_NullCollection_Throws() {
        var item = new Variable("item");
        var node = new ForEachLoop(item, new Constant(null!), new Constant(0L));
        var program = CSharpInterpreter.Compile(node);
        await Assert.That(() => {
            using var exec = CSharpInterpreter.Execute(program);
        }).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Switch_NonTakenCase_DoesNotRun() {
        var taken = new Variable("taken");
        var skipped = new Variable("skipped");
        var node = new Block([
            new Assignment(taken, new Constant(0L)),
            new Assignment(skipped, new Constant(0L)),
            new SwitchStatement(
                new Constant(1L),
                [
                    new SwitchCase(new Constant(1L),
                        new Assignment(taken, new Constant(1L))),
                    new SwitchCase(new Constant(2L),
                        new Assignment(skipped, new Constant(1L)))
                ],
                new Constant(0L)),
            skipped
        ], [taken, skipped]);
        var program = CSharpInterpreter.Compile(node);
        using var exec = CSharpInterpreter.Execute(program);
        await Assert.That(exec.Result.GetValue<long>()).IsEqualTo(0L);
    }

    [Test]
    public async Task Using_DisposesResource() {
        var resource = new TrackingDisposable();
        var node = new UsingStatement(new Constant(resource), new Constant(1L));
        var program = CSharpInterpreter.Compile(node);
        using var exec = CSharpInterpreter.Execute(program);
        await Assert.That(resource.Disposed).IsTrue();
    }

    [Test]
    public async Task Coalesce_NullMember_TakesRight() {
        var bag = new Dictionary<string, object?> { ["Ref"] = null };
        var type = PersonTypeDef();
        var analyzer = Analyze(type);
        var entity = new Parameter("entity", new TypeReference("Person"));
        var node = new Coalesce(new Member(entity, "Ref"), new Constant("fallback"));
        var program = CSharpInterpreter.CompileChecked(node, analyzer);
        using var exec = CSharpInterpreter.Execute(program, s => s.SetArgs(new object?[] { bag }));
        await Assert.That(exec.Result.GetValue<string>()).IsEqualTo("fallback");
    }

    [Test, Timeout(10_000)]
    public async Task ForLoop_Continue_RunsIncrement(CancellationToken ct) {
        var sum = new Variable("sum");
        var i = new Variable("i");
        var node = new Block([
            new Assignment(sum, new Constant(0L)),
            new ForLoop(
                new Assignment(i, new Constant(0L)),
                new LessThan(i, new Constant(5L)),
                new Assignment(i, new Add(i, new Constant(1L))),
                new Block([
                    new IfStatement(
                        new LessThan(i, new Constant(2L)),
                        new ContinueStatement(null)),
                    new Assignment(sum, new Add(sum, new Constant(1L)))
                ]),
                null),
            sum
        ], [sum, i]);
        var program = CSharpInterpreter.Compile(node);
        using var exec = CSharpInterpreter.Execute(program, s => s.MaxLoopIterations = 10_000);
        await Assert.That(exec.Result.GetValue<long>()).IsEqualTo(3L);
    }

    [Test]
    public async Task CollectionOfAstType_GetElementType_IsTarget() {
        var target = new TypeDefinitionNode("Target",
            Properties: [
                new PropertyDefinitionNode("Age",
                    TypeReference.To(typeof(long)),
                    Getter: new PropertyGetterDefinitionNode())
            ]);
        var source = new TypeDefinitionNode("Source",
            Properties: [
                new PropertyDefinitionNode("Items",
                    new CollectionTypeReference(new TypeReference("Target")),
                    Getter: new PropertyGetterDefinitionNode())
            ]);
        var analyzer = new TypeDefinitionNodeAnalyzer();
        var ctx = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        analyzer.Analyze(ctx, target);
        analyzer.Analyze(ctx, source);
        var items = ctx.TypeSystem.Resolve("Source")!.Properties.Single(p => p.Name == "Items");
        var element = items.MemberTypeDefinition.GetElementType(Poly.Extensions.CSharp.CSharpTypeSystem.Shared);
        await Assert.That(element).IsNotNull();
        await Assert.That(element!.Name).IsEqualTo("Target");
    }

    [Test]
    public async Task UnknownTypeReference_ThrowsOnResolve() {
        var type = new TypeDefinitionNode("Holder",
            Properties: [
                new PropertyDefinitionNode("X",
                    new TypeReference("Missing"),
                    Getter: new PropertyGetterDefinitionNode())
            ]);
        var analyzer = new TypeDefinitionNodeAnalyzer();
        var ctx = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        analyzer.Analyze(ctx, type);
        var prop = ctx.TypeSystem.Resolve("Holder")!.Properties.Single();
        await Assert.That(() => _ = prop.MemberTypeDefinition)
            .Throws<InvalidOperationException>();
    }

    private static ITypeSource AnalyzePerson() => Analyze(PersonTypeDef());

    private static TypeDefinitionNode PersonTypeDef() => new(
        "Person",
        Properties: [
            new PropertyDefinitionNode("Age",
                TypeReference.To(typeof(long)),
                Getter: new PropertyGetterDefinitionNode()),
            new PropertyDefinitionNode("Name",
                TypeReference.To(typeof(string)),
                Getter: new PropertyGetterDefinitionNode()),
            new PropertyDefinitionNode("Ref",
                TypeReference.To(typeof(object)),
                Getter: new PropertyGetterDefinitionNode())
        ]);

    private static ITypeSource Analyze(TypeDefinitionNode node) {
        var analyzer = new TypeDefinitionNodeAnalyzer();
        var ctx = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        analyzer.Analyze(ctx, node);
        return ctx.Declarations();
    }

    [Test]
    public async Task ThisReference_AfterSetArgs_ReturnsInstance() {
        var instance = new object();
        var x = new Variable("x");
        var node = new Block([
            new Assignment(x, new Constant(1L)),
            new ThisReference()
        ], [x]);
        var program = CSharpInterpreter.Compile(node);
        using var exec = CSharpInterpreter.Execute(program, s => s.SetArgs(instance));
        await Assert.That(exec.GetValue<object>()).IsSameReferenceAs(instance);
    }

    [Test]
    public async Task GetValue_NullConstant_IsNull() {
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Constant(null)));
        await Assert.That(exec.GetValue<object>()).IsNull();
    }

    [Test]
    public async Task GetValue_DoubleConstant_IsBitcast() {
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Constant(1.5)));
        await Assert.That(exec.GetValue<double>()).IsEqualTo(1.5);
    }

    [Test]
    public async Task GetValue_ZeroLong_IsZeroNotNull() {
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Constant(0L)));
        await Assert.That(exec.GetValue<long>()).IsEqualTo(0L);
        await Assert.That(exec.GetValue<object>()).IsEqualTo(0L);
    }

    [Test, Timeout(10_000)]
    public async Task MaxLoopIterations_WhileTrue_Throws(CancellationToken ct) {
        await AssertExceedsLoopLimit(new WhileLoop(new Constant(true), new Constant(0L)));
    }

    [Test, Timeout(10_000)]
    public async Task MaxLoopIterations_DoWhileTrue_Throws(CancellationToken ct) {
        await AssertExceedsLoopLimit(new DoWhileLoop(new Constant(0L), new Constant(true)));
    }

    [Test, Timeout(10_000)]
    public async Task MaxLoopIterations_ForTrue_Throws(CancellationToken ct) {
        await AssertExceedsLoopLimit(new ForLoop(null, new Constant(true), null, new Constant(0L)));
    }

    [Test, Timeout(10_000)]
    public async Task MaxLoopIterations_ForEachInfinite_Throws(CancellationToken ct) {
        var item = new Variable("item");
        await AssertExceedsLoopLimit(new ForEachLoop(
            item, new Constant(Forever(1)), new Constant(0L)));
    }

    [Test]
    public async Task MaxLoopIterations_CountsHeaderVisits_NIterationsNeedNPlusOne() {
        var i = new Variable("i");
        var node = CountToThree(i);
        var program = CSharpInterpreter.Compile(node);
        await Assert.That(() => {
            using var exec = CSharpInterpreter.Execute(program, s => s.MaxLoopIterations = 3);
        }).Throws<InvalidOperationException>();
        using var ok = CSharpInterpreter.Execute(program, s => s.MaxLoopIterations = 4);
        await Assert.That(ok.GetValue<long>()).IsEqualTo(3L);
    }

    [Test]
    public async Task MaxLoopIterations_NoDebug_DoesNotGuard() {
        var i = new Variable("i");
        var program = CSharpInterpreter.Compile(CountToThree(i), CompilationMode.NoDebug);
        using var exec = CSharpInterpreter.Execute(program, s => s.MaxLoopIterations = 1);
        await Assert.That(exec.GetValue<long>()).IsEqualTo(3L);
        await Assert.That(exec.State.LoopTicks).IsEqualTo(0L);
    }

    [Test]
    public async Task MaxLoopIterations_Unlimited_DoesNotIncrementLoopTicks() {
        var i = new Variable("i");
        var program = CSharpInterpreter.Compile(CountToThree(i));
        using var exec = CSharpInterpreter.Execute(program, s => s.MaxLoopIterations = -1);
        await Assert.That(exec.GetValue<long>()).IsEqualTo(3L);
        await Assert.That(exec.State.LoopTicks).IsEqualTo(0L);
    }

    [Test]
    public async Task MaxLoopIterations_Reset_ZerosLoopTicks() {
        var program = CSharpInterpreter.Compile(new WhileLoop(new Constant(true), new Constant(0L)));
        var state = new VmState(program) { MaxLoopIterations = 5 };
        state.Status = InterpreterStatus.Running;
        try {
            await Assert.That(() => program.Delegate(state)).Throws<InvalidOperationException>();
            await Assert.That(state.LoopTicks).IsGreaterThan(5L);
            state.Reset();
            await Assert.That(state.LoopTicks).IsEqualTo(0L);
        }
        finally {
            state.Dispose();
        }
    }

    [Test]
    public async Task CompileChecked_RootThisReference_DoesNotThrow() {
        var program = CSharpInterpreter.CompileChecked(new ThisReference(), ClrTypeDefinitionRegistry.Shared);
        using var exec = CSharpInterpreter.Execute(program);
        await Assert.That(exec.RawValue).IsEqualTo(0L);
    }

    [Test]
    public async Task GetValue_FloatConstant_IsBitcast() {
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Constant(1.5f)));
        await Assert.That(exec.GetValue<float>()).IsEqualTo(1.5f);
    }

    [Test]
    public async Task GetValue_BoolConstant_IsTrueFalse() {
        using var t = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Constant(true)));
        using var f = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Constant(false)));
        await Assert.That(t.GetValue<bool>()).IsTrue();
        await Assert.That(f.GetValue<bool>()).IsFalse();
    }

    [Test]
    public async Task Return_Void_ExitsWithoutValue() {
        var program = CSharpInterpreter.Compile(new Block([Return.Void]));
        using var exec = CSharpInterpreter.Execute(program);
        await Assert.That(exec.Result.IsVoid).IsTrue();
        await Assert.That(exec.Result.HasValue).IsFalse();
        await Assert.That(exec.GetValue<long>()).IsEqualTo(0L);
    }

    [Test]
    public async Task Return_VoidAfterAssignment_DoesNotLeaveValue() {
        var x = new Variable("x");
        var node = new Block([
            new Assignment(x, new Constant(42L)),
            Return.Void
        ], [x]);
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));
        await Assert.That(exec.Result.IsVoid).IsTrue();
    }

    [Test]
    public async Task Vm_Variable_FirstAssignmentIsTheWrite() {
        var x = new Variable("x");
        var node = new Block([new Assignment(x, new Constant(41L)), new Add(x, new Constant(1L))], [x]);
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));
        await Assert.That(exec.GetValue<long>()).IsEqualTo(42L);
    }

    [Test]
    public async Task Vm_Variable_LaterAssignmentDoesNotReplayFirstWrite() {
        var x = new Variable("x");
        var node = new Block([
            new Assignment(x, new Constant(1L)),
            new Assignment(x, new Constant(10L)),
            x
        ], [x]);
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));
        await Assert.That(exec.GetValue<long>()).IsEqualTo(10L);
    }

    [Test]
    public async Task Heap_AllocateNull_ReturnsZero() {
        var heap = new VmManagedObjectHeap();
        await Assert.That(heap.Allocate(null)).IsEqualTo(0);
        await Assert.That(heap.Get(0)).IsNull();
    }

    [Test]
    public async Task Heap_SetHandleZero_Throws() {
        var heap = new VmManagedObjectHeap();
        await Assert.That(() => heap.Set(0, "x")).Throws<ArgumentOutOfRangeException>();
    }

    /// <summary>The contract changed in IS7e: a null store is a value, not a free. Before
    /// this slice <c>Set(h, null)</c> recycled the handle and a second store failed closed;
    /// that made any null store a silent free of a handle another holder could still have.
    /// Now only <see cref="VmManagedObjectHeap.Recycle"/> returns a handle to the free-list,
    /// and doing it twice is the double free this row fails on.</summary>
    [Test]
    public async Task Heap_Recycle_IsTheOnlyFree_DoubleRecycleThrows() {
        var heap = new VmManagedObjectHeap();
        int h = heap.Allocate("a");

        heap.Set(h, null);
        await Assert.That(heap.Get(h)).IsNull()
            .Because("a null value is stored; the handle stays live");
        await Assert.That(heap.Allocate("b")).IsNotEqualTo(h)
            .Because("the null store must not have freed the handle");

        heap.Recycle(h);
        await Assert.That(() => heap.Recycle(h)).Throws<InvalidOperationException>()
            .Because("a second recycle is the double free the old Set-null row guarded");

        int reused = heap.Allocate("c");
        await Assert.That(reused).IsEqualTo(h)
            .Because("Recycle is what makes a handle reusable");
        await Assert.That(heap.Get(reused)).IsEqualTo("c");
    }

    [Test]
    public async Task SetArgs_Double_StoresIeeeBits() {
        await AssertSlot0(1.5, BitConverter.DoubleToInt64Bits(1.5));
    }

    [Test]
    public async Task SetArgs_Float_StoresIeeeBitsViaDouble() {
        await AssertSlot0(1.5f, BitConverter.DoubleToInt64Bits(1.5f));
    }

    [Test]
    public async Task SetArgs_Char_StoresCodeUnit() {
        await AssertSlot0('A', 'A');
    }

    [Test]
    public async Task SetArgs_Bool_StoresZeroOrOne() {
        await AssertSlot0(true, 1L);
        await AssertSlot0(false, 0L);
    }

    [Test]
    public async Task SetArgs_Null_StoresAbiZero() {
        await AssertSlot0(null, 0L);
    }

    [Test]
    public async Task SetArgs_UInt_StoresAsLong() {
        await AssertSlot0(uint.MaxValue, uint.MaxValue);
    }

    [Test]
    public async Task SetArgs_Decimal_IsHeapHandle() {
        var program = CSharpInterpreter.Compile(new ThisReference());
        using var exec = CSharpInterpreter.Execute(program, s => s.SetArgs(1.5m));
        await Assert.That(exec.RawValue).IsGreaterThan(0L);
        await Assert.That(exec.State.Heap.Get((int)exec.RawValue)).IsEqualTo(1.5m);
    }

    [Test]
    public async Task VmForEach_NonEnumerable_Throws() {
        var item = new Variable("item");
        var node = new ForEachLoop(item, new Constant(new object()), new Constant(0L));
        var program = CSharpInterpreter.Compile(node);
        await Assert.That(() => {
            using var exec = CSharpInterpreter.Execute(program);
        }).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task StandardAnalyzer_PassNames_MatchInterpreterPipeline() {
        string[] expected = [
            TypeDefinitionNodeAnalyzer.Id,
            UnitTypeScopeAnalyzer.Id,
            ThisReferenceContextAnalyzer.Id,
            ScopeValidator.Id,
            TypeAndMemberResolver.Id,
            ParameterModifierAnalyzer.Id,
            LambdaReturnTypeAnalyzer.Id,
            SideEffectAnalyzer.Id,
            ConstantFoldingPass.Id,
            JumpTargetAnalyzer.Id,
            ControlFlowAnalysisPass.Id,
            AvailableExpressionPass.Id,
            LoopInvariantMotionPass.Id,
            ExceptionRegionAnalyzer.Id,
            SyntaxTypeCompatibilityAnalyzer.Id,
            ConversionMetadataAnalyzer.Id,
            IteratorLegalityAnalyzer.Id,
            CallSiteCatalogAnalyzer.Id,
            DefiniteAssignmentAnalyzer.Id,
            NullFlowAnalysisPass.Id,
        ];
        await Assert.That(string.Join(",", CSharpInterpreter.Analyzer.PassNames)).IsEqualTo(string.Join(",", expected));
    }

    private static Node CountToThree(Variable i) => new Block([
        new Assignment(i, new Constant(0L)),
        new WhileLoop(
            new LessThan(i, new Constant(3L)),
            new Assignment(i, new Add(i, new Constant(1L)))),
        i
    ], [i]);

    private static async Task AssertExceedsLoopLimit(Node node) {
        var program = CSharpInterpreter.Compile(node);
        await Assert.That(() => {
            using var exec = CSharpInterpreter.Execute(program, s => s.MaxLoopIterations = 10);
        }).Throws<InvalidOperationException>()
            .WithMessage("MaxLoopIterations exceeded.");
    }

    /// <summary>The word <c>SetArgs</c> stores for an argument of the parameter's own declared type.</summary>
    private static async Task AssertSlot0(object? arg, long expectedRaw) {
        var program = CSharpInterpreter.Compile(arg is null
            ? new ThisReference()
            : new Parameter("p", TypeReference.To(arg.GetType())));
        using var exec = CSharpInterpreter.Execute(program, s => s.SetArgs(arg));
        await Assert.That(exec.RawValue).IsEqualTo(expectedRaw);
    }

    private static IEnumerable<int> Forever(int value) {
        while (true) yield return value;
    }

    private sealed class TrackingDisposable : IDisposable {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }
}