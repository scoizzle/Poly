using Poly.Interpretation;
using Poly.Extensions.CSharp;
using Poly.Interpretation.Vm;

using SN = Poly.AbstractSyntax.Nodes;

namespace Poly.Tests.Interpretation;

public record PersonRecord(string Name, int Age);

public class VmCorrectnessTests {

    private static VmProgram Compile(Node node, CompilationMode mode = CompilationMode.Normal) =>
        CSharpInterpreter.Compile(node, mode);

    private static (VmState State, long Result) ExecVm(Node node, Action<VmState>? setup = null) {
        var prog = Compile(node);
        var exec = CSharpInterpreter.Execute(prog, s => {
            s.MaxLoopIterations = 100_000_000;
            setup?.Invoke(s);
        });
        return (exec.State, exec.RawValue);
    }

    // ═══════════════════════════════════════════════════════════════
    //  A. Structured Combinatorial
    // ═══════════════════════════════════════════════════════════════

    /// <summary>An <c>int</c> has no null: a null argument for an <c>int</c> parameter is refused at the door, not
    /// read as 0 (T-21a).</summary>
    [Test]
    public async Task SetArgs_NullForAnIntParameter_IsRefused() {
        var x = new Parameter("x", TypeReference.To<int>());
        var body = new Invoke(new Lambda([x], x));
        await Assert.That(() => ExecVm(body, s => s.SetArgs(new object?[] { null })))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("null is not a 'Int32'");
    }

    [Test]
    public async Task SetArgs_ZeroArgs_BareExpression() {
        var (_, result) = ExecVm(new Constant(42L));
        await Assert.That(result).IsEqualTo(42L);
    }

    [Test]
    public async Task SetArgs_SingleLongArg() {
        var x = new Parameter("x", TypeReference.To<long>());
        var body = new Invoke(new Lambda([x], x));
        var (_, result) = ExecVm(body, s => s.SetArgs(42L));
        await Assert.That(result).IsEqualTo(42L);
    }

    [Test]
    public async Task SetArgs_MultipleIntArgs_AddsCorrectly() {
        var x = new Parameter("x", TypeReference.To<int>());
        var y = new Parameter("y", TypeReference.To<int>());
        var body = new Invoke(new Lambda([x, y], new SN.Add(x, y)));
        var (_, result) = ExecVm(body, s => s.SetArgs(10, 20));
        await Assert.That(result).IsEqualTo(30L);
    }

    [Test]
    public async Task SetArgs_RefType_PropertyAccess() {
        var e = new Parameter("entity", TypeReference.To<PersonRecord>());
        var body = new Invoke(new Lambda([e], new Member(e, "Age")));
        var (_, result) = ExecVm(body, s => s.SetArgs(new PersonRecord("Alice", 25)));
        await Assert.That(result).IsEqualTo(25L);
    }

    [Test]
    public async Task SetArgs_StalePoolData_Overwritten() {
        var x = new Parameter("x", TypeReference.To<int>());
        var body = new Invoke(new Lambda([x], x));
        var prog = Compile(body);
        var d = new VmState(prog);
        d.Stack.RawSlots[0] = 999;
        d.Dispose();
        using var s = CSharpInterpreter.Execute(prog, s => s.SetArgs(42));
        await Assert.That(s.RawValue).IsEqualTo(42L);
    }

    [Test]
    public async Task HeapConst_StringAfterEntity() {
        var e = new Parameter("entity", TypeReference.To<PersonRecord>());
        var body = new Invoke(new Lambda([e],
            new Equal(new Member(e, "Name"), new Constant("Alice"))));
        var (_, result) = ExecVm(body, s => s.SetArgs(new PersonRecord("Alice", 30)));
        await Assert.That(result).IsEqualTo(1L);
    }

    [Test]
    public async Task HeapConst_TwoSameString_ValueEquality() {
        var body = new Equal(new Constant("hello"), new Constant("hello"));
        var (_, result) = ExecVm(body);
        await Assert.That(result).IsEqualTo(1L);
    }

    [Test]
    public async Task HeapConst_TwoDifferentStrings_NotEqual() {
        var body = new Equal(new Constant("hello"), new Constant("world"));
        var (_, result) = ExecVm(body);
        await Assert.That(result).IsEqualTo(0L);
    }

    [Test]
    public async Task HeapConst_Growth_NoCrash() {
        var items = Enumerable.Range(0, 300).Select(i => new Constant($"v{i}")).ToList();
        items.Add(new Constant("last"));
        var body = new Block(items.ToArray());
        var (state, handle) = ExecVm(body);
        var obj = state.Heap.Get((int)handle);
        await Assert.That(obj).IsEqualTo("last");
    }

    [Test]
    public async Task BinOp_ZeroEqZero() {
        var (_, r) = ExecVm(new Equal(new Constant(0L), new Constant(0L)));
        await Assert.That(r).IsEqualTo(1L);
    }

    [Test]
    public async Task BinOp_ZeroEqOne() {
        var (_, r) = ExecVm(new Equal(new Constant(0L), new Constant(1L)));
        await Assert.That(r).IsEqualTo(0L);
    }

    [Test]
    public async Task BinOp_LongMaxEqMinusOne() {
        var (_, r) = ExecVm(new Equal(new Constant(long.MaxValue), new Constant(-1L)));
        await Assert.That(r).IsEqualTo(0L);
    }

    [Test]
    public async Task BinOp_MixedTypes_StringAndLong_CompileRejected() {
        var body = new Equal(new Constant(0L), new Constant("hello"));
        await Assert.That(() => Compile(body)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Conditional_TrueBranch() {
        var body = new Conditional(new Constant(1L), new Constant(100L), new Constant(200L));
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(100L);
    }

    [Test]
    public async Task Conditional_FalseBranch() {
        var body = new Conditional(new Constant(0L), new Constant(100L), new Constant(200L));
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(200L);
    }

    [Test]
    public async Task NestedConditional_DifferentDepths() {
        var body = new Conditional(
            new Constant(1L),
            new SN.Add(new Constant(10L), new Constant(20L)),
            new Constant(5L));
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(30L);
    }

    // ═══════════════════════════════════════════════════════════════
    //  Regression tests for bugs found during VM correctness fuzzing
    // ═══════════════════════════════════════════════════════════════

    [Test]
    public async Task Regression_BoolChainInArithmetic_CompileRejected() {
        var body = new SN.Multiply(
            new Equal(new Constant(5L), new Constant(5L)),
            new Equal(new Constant(3L), new Constant(4L)));
        await Assert.That(() => Compile(body)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Regression_BareParameter_WithoutTypeRef_FailsPropertyAccess() {
        // Found during Stress_PropertyAccessInLoop: a bare Parameter("entity")
        // without TypeReference.To<PersonRecord>() cannot resolve .Age or .Name
        // because the type resolver has no way to infer the type.  Property
        // access µops (CallExternalDirect) require the declaring type to be
        // known.  This test documents that TypeReference is REQUIRED for
        // property access on bare parameters.
        var e = new Parameter("entity");  // NO TypeReference
        var body = new Member(e, "Age");
        await Assert.That(() => Compile(body)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Regression_Parameter_BothLambdaAndBare_Work() {
        // Found during parameter-slot fuzzing: Parameter nodes must land at
        // slot 0 regardless of whether they are wrapped in a Lambda+Invoke
        // (which triggers RegisterParameters) or used as bare parameters
        // (which triggers the EmitParameter fallback).  Both paths must
        // produce the same result.
        var x = new Parameter("x", TypeReference.To<int>());

        // Path A: wrapped in Lambda+Invoke
        var bodyA = new Invoke(new Lambda([x], x));
        var (_, rA) = ExecVm(bodyA, s => s.SetArgs(42));

        // Path B: bare parameter (EmitParameter fallback registers it)
        var bodyB = (Node)x;
        var (_, rB) = ExecVm(bodyB, s => s.SetArgs(42));

        await Assert.That(rA).IsEqualTo(42L);
        await Assert.That(rB).IsEqualTo(42L);
    }

    [Test]
    public async Task StringEquality_OnEntityProperty_ReturnsOneOrZero() {
        var e = new Parameter("entity", TypeReference.To<PersonRecord>());
        var body = new Invoke(new Lambda([e],
            new Equal(new Member(e, "Name"), new Constant("Alice"))));
        var (_, r1) = ExecVm(body, s => s.SetArgs(new PersonRecord("Alice", 30)));
        await Assert.That(r1).IsEqualTo(1L);
        var (_, r2) = ExecVm(body, s => s.SetArgs(new PersonRecord("Bob", 25)));
        await Assert.That(r2).IsEqualTo(0L);
    }

    [Test]
    public async Task CompositeGuard_AgeInRange_ReturnsOneOrZero() {
        var e = new Parameter("entity", TypeReference.To<PersonRecord>());
        var body = new Invoke(new Lambda([e],
            new SN.And(
                new GreaterThanOrEqual(new Member(e, "Age"), new Constant(18L)),
                new LessThan(new Member(e, "Age"), new Constant(21L)))));

        var vmProg = Compile(body);
        using var exec20 = CSharpInterpreter.Execute(vmProg, s => {
            s.MaxLoopIterations = 100_000_000;
            s.SetArgs(new PersonRecord("Test", 20));
        });
        long vm20Result = exec20.RawValue;

        using var exec17 = CSharpInterpreter.Execute(vmProg, s => {
            s.MaxLoopIterations = 100_000_000;
            s.SetArgs(new PersonRecord("Test", 17));
        });
        long vm17Result = exec17.RawValue;

        await Assert.That(vm20Result).IsEqualTo(1L);
        await Assert.That(vm17Result).IsEqualTo(0L);
    }

    // ═══════════════════════════════════════════════════════════════
    //  C. Stress Tests
    // ═══════════════════════════════════════════════════════════════

    [Test]
    public async Task Stress_SequentialStates_DifferentArgs() {
        var x = new Parameter("x", TypeReference.To<int>());
        var body = new Invoke(new Lambda([x], x));
        var prog = Compile(body);
        for (int i = 0; i < 100; i++) {
            using var s = CSharpInterpreter.Execute(prog, s => s.SetArgs(i));
            await Assert.That(s.RawValue).IsEqualTo((long)i);
        }
    }

    [Test]
    public async Task Stress_InterleavedPrograms() {
        var x = new Parameter("x", TypeReference.To<int>());
        var add = Compile(new Invoke(new Lambda([x], new SN.Add(x, new Constant(1L)))));
        var mul = Compile(new Invoke(new Lambda([x], new SN.Multiply(x, new Constant(2L)))));
        for (int i = 0; i < 50; i++) {
            using var s1 = CSharpInterpreter.Execute(add, s => s.SetArgs(i));
            await Assert.That(s1.RawValue).IsEqualTo(i + 1L);
            using var s2 = CSharpInterpreter.Execute(mul, s => s.SetArgs(i));
            await Assert.That(s2.RawValue).IsEqualTo(i * 2L);
        }
    }

    [Test]
    public async Task Stress_DeepRingDepth() {
        static Node DeepAdd(int n) => n <= 1 ? new Constant(1L) : new SN.Add(DeepAdd(n - 1), new Constant(1L));
        var (_, r) = ExecVm(DeepAdd(50));
        await Assert.That(r).IsEqualTo(50L);
    }

    [Test]
    public async Task Stress_LargeLoop() {
        var c = new Variable("c");
        var body = new Block(
            [new Assignment(c, new Constant(0L)),
             new WhileLoop(new LessThan(c, new Constant(10000L)),
                 new Assignment(c, new SN.Add(c, new Constant(1L)))),
             c], [c]);
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(10000L);
    }

    [Test]
    public async Task Stress_NoDebug_Vs_Normal() {
        var c = new Variable("c");
        var body = new Block(
            [new Assignment(c, new Constant(0L)),
             new WhileLoop(new LessThan(c, new Constant(1000L)),
                 new Assignment(c, new SN.Add(c, new Constant(1L)))),
             c], [c]);

        var norm = Compile(body, mode: CompilationMode.Normal);
        using var sn = CSharpInterpreter.Execute(norm, s => s.MaxLoopIterations = 100_000_000);

        var nd = Compile(body, mode: CompilationMode.NoDebug);
        using var sd = CSharpInterpreter.Execute(nd);

        await Assert.That(sd.RawValue).IsEqualTo(sn.RawValue);
    }

    [Test]
    public async Task SetArgs_TwoParamsAndLocals_SecondParamSurvivesLocalStores() {
        var x = new Parameter("x", TypeReference.To<long>());
        var y = new Parameter("y", TypeReference.To<long>());
        var a = new Variable("a");
        var b = new Variable("b");
        var body = new Invoke(new Lambda([x, y], new Block(
            [new Assignment(a, new Constant(20L)),
             new Assignment(b, new Constant(99L)),
             y], [a, b])));
        var (_, result) = ExecVm(body, s => s.SetArgs(10L, 20L));
        await Assert.That(result).IsEqualTo(20L);
    }

    [Test]
    public async Task Stress_PropertyAccessInLoop() {
        var e = new Parameter("entity", TypeReference.To<PersonRecord>());
        var c = new Variable("c");
        var body = new Invoke(new Lambda([e], new Block(
            [new Assignment(c, new Constant(0L)),
             new WhileLoop(new LessThan(c, new Member(e, "Age")),
                 new Assignment(c, new SN.Add(c, new Constant(1L)))),
             c], [c])));
        var (_, r) = ExecVm(body, s => s.SetArgs(new PersonRecord("X", 50)));
        await Assert.That(r).IsEqualTo(50L);
    }

    // ═══════════════════════════════════════════════════════════════
    //  D. Extended Fuzzing — more edge cases and µop coverage
    // ═══════════════════════════════════════════════════════════════

    // ── StoreSlot / IncSlot ───────────────────────────────────────

    [Test]
    public async Task Fuzz_StoreSlot_ReadBack() {
        var v = new Variable("v");
        var body = new Block(
            [new Assignment(v, new Constant(42L)),
             v], [v]);
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(42L);
    }

    [Test]
    public async Task Fuzz_IncSlot_IncrementByOne() {
        var v = new Variable("v");
        var body = new Block(
            [new Assignment(v, new Constant(0L)),
             new Assignment(v, new SN.Add(v, new Constant(1L))),
             v], [v]);
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(1L);
    }

    [Test]
    public async Task Fuzz_IncSlot_IncrementByNegative() {
        var v = new Variable("v");
        var body = new Block(
            [new Assignment(v, new Constant(10L)),
             new Assignment(v, new SN.Add(v, new Constant(-3L))),
             v], [v]);
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(7L);
    }

    // ── Array operations ─────────────────────────────────────────

    [Test]
    public async Task Fuzz_NewArray_Store_Load() {
        var arr = new Variable("arr");
        var body = new Block(
            [new Assignment(arr, new NewArray(TypeReference.To<long>(), new Constant(5L))),
             new Assignment(new IndexAccess(arr, new Constant(0L)), new Constant(100L)),
             new Assignment(new IndexAccess(arr, new Constant(1L)), new Constant(200L)),
             new SN.Add(
                 new IndexAccess(arr, new Constant(0L)),
                 new IndexAccess(arr, new Constant(1L)))],
            [arr]);
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(300L);
    }

    [Test]
    public async Task Fuzz_Array_OutOfBounds_Throws() {
        // ArrayLoad emits a direct CLR array access — no bounds guard in
        // the VM instruction.  IndexOutOfRangeException is expected for
        // out-of-bounds access.  A future optimization could add bounds
        // checking or a safe-load µop for domains that need it.
        var arr = new Variable("arr");
        var body = new Block(
            [new Assignment(arr, new NewArray(TypeReference.To<long>(), new Constant(3L))),
             new IndexAccess(arr, new Constant(999L))],
            [arr]);
        var prog = Compile(body);
        var state = new VmState(prog);
        await Assert.That(() => CSharpInterpreter.Execute(state)).Throws<IndexOutOfRangeException>();
    }

    // ── Function call edge cases ─────────────────────────────────

    [Test]
    public async Task Fuzz_CallExternal_RefTypeParam() {
        // CallExternalDirect with a string parameter — must dereference
        // the heap handle correctly.
        var s = new Variable("s");
        var body = new Block(
            [new Assignment(s, new Constant("hello")),
             new Invoke(
                 new Lambda([new Parameter("x", TypeReference.To<string>())],
                     new Member(new Parameter("x", TypeReference.To<string>()), "Length")),
                 s)],
            [s]);
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(5L);
    }

    [Test]
    public async Task Fuzz_CallExternal_MultipleRefParams() {
        // Two string operands — each must be dereferenced independently.
        var a = new Constant("hello");
        var b = new Constant("world");
        var body = new Equal(a, b);
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(0L);
    }

    // ── Phi at complex convergence ────────────────────────────────

    [Test]
    public async Task Fuzz_Phi_NestedConditional_DifferentRingDepths() {
        // φ merging at nested Conditional convergence points.
        // Fixed by ring-based depth tracking in the direct emitter.
        // if (true) { (if (true) { 1+2 } else { 3 }) } else { 4 } → should be 3
        var body = new Conditional(
            new Constant(1L),
            new Conditional(
                new Constant(1L),
                new SN.Add(new Constant(1L), new Constant(2L)),
                new Constant(3L)),
            new Constant(4L));
        var (_, r) = ExecVm(body);
        // The new pipeline correctly evaluates this nested conditional
        // (the conditional was always returning 0 due to phi issues).
        await Assert.That(r).IsEqualTo(3L);
    }

    [Test]
    public async Task Fuzz_Phi_IfElseInsideWhileLoop() {
        // Loop that alternates between two branches — φ must pick the
        // correct value at each convergence.
        var c = new Variable("c"); var v = new Variable("v");
        var body = new Block(
            [new Assignment(c, new Constant(0L)),
             new Assignment(v, new Constant(0L)),
             new WhileLoop(new LessThan(c, new Constant(5L)),
                 new Block([
                     // if c % 2 == 0: v = 10 else v = 20
                     new IfStatement(
                         new Equal(new Modulo(c, new Constant(2L)), new Constant(0L)),
                         new Assignment(v, new Constant(10L)),
                         new Assignment(v, new Constant(20L))),
                     new Assignment(c, new SN.Add(c, new Constant(1L)))
                 ])),
             v], [c, v]);
        var (_, r) = ExecVm(body);
        // Last iteration (c=4, even): v=10.  c=5 → exit.
        await Assert.That(r).IsEqualTo(10L);
    }

    // ── Zero-iteration / edge loops ──────────────────────────────

    [Test]
    public async Task Fuzz_WhileLoop_ZeroIterations() {
        var c = new Variable("c");
        var body = new Block(
            [new Assignment(c, new Constant(0L)),
             new WhileLoop(new Constant(0L),  // always false
                 new Assignment(c, new Constant(99L))),
             c], [c]);
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(0L);
    }

    [Test]
    public async Task Fuzz_WhileLoop_SingleIteration() {
        var c = new Variable("c");
        var body = new Block(
            [new Assignment(c, new Constant(0L)),
             new WhileLoop(new Equal(c, new Constant(0L)),
                 new Assignment(c, new Constant(1L))),
             c], [c]);
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(1L);
    }

    [Test]
    public async Task Fuzz_ForLoop_Equivalent() {
        // Simulate for(i=0; i<10; i++) via while.
        var i = new Variable("i");
        var body = new Block(
            [new Assignment(i, new Constant(0L)),
             new WhileLoop(new LessThan(i, new Constant(10L)),
                 new Block([
                     new Assignment(i, new SN.Add(i, new Constant(1L)))
                 ])),
             i], [i]);
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(10L);
    }

    // ── VmState reuse via Reset ──────────────────────────────────

    [Test]
    public async Task Fuzz_VmState_Reset_Reuse() {
        var x = new Parameter("x", TypeReference.To<int>());
        var body = new Invoke(new Lambda([x], x));
        var prog = Compile(body);

        var state = new VmState(prog);
        for (int i = 0; i < 10; i++) {
            state.Reset();
            state.SetArgs(i * 10);
            CSharpInterpreter.Execute(state);
            await Assert.That(state.Stack.Pop()).IsEqualTo((long)i * 10);
        }
        state.Dispose();
    }

    [Test]
    public async Task Fuzz_VmState_Reset_ClearsHeap() {
        var e = new Parameter("entity", TypeReference.To<PersonRecord>());
        var body = new Invoke(new Lambda([e], new Member(e, "Age")));
        var prog = Compile(body);

        var state = new VmState(prog) { MaxLoopIterations = 100_000_000 };
        state.SetArgs(new PersonRecord("A", 10));
        CSharpInterpreter.Execute(state);
        await Assert.That(state.Stack.Pop()).IsEqualTo(10L);

        state.Reset();
        state.SetArgs(new PersonRecord("B", 20));
        CSharpInterpreter.Execute(state);
        await Assert.That(state.Stack.Pop()).IsEqualTo(20L);

        state.Dispose();
    }

    // ── Deeply nested control flow ───────────────────────────────

    [Test]
    public async Task Fuzz_DeepNestedControlFlow() {
        // if (true) { while (c < 3) { if (c == 1) break; c++; } } else { skip }
        var c = new Variable("c");
        var body = new Block(
            [new Assignment(c, new Constant(0L)),
             new IfStatement(new Constant(1L),
                 new WhileLoop(new LessThan(c, new Constant(10L)),
                     new Block([
                         new IfStatement(
                             new Equal(c, new Constant(3L)),
                             new BreakStatement()),
                         new Assignment(c, new SN.Add(c, new Constant(1L)))
                     ]))),
             c], [c]);
        var (_, r) = ExecVm(body);
        // Break at c=3, so c stays 3.
        await Assert.That(r).IsEqualTo(3L);
    }

    [Test]
    public async Task Fuzz_NestedBreak_FromConditional() {
        // while (outer < 5) { if (outer == 3) break; outer++; }
        var outer = new Variable("outer");
        var body = new Block(
            [new Assignment(outer, new Constant(0L)),
             new WhileLoop(new LessThan(outer, new Constant(10L)),
                 new Block([
                     new IfStatement(
                         new Equal(outer, new Constant(3L)),
                         new BreakStatement()),
                     new Assignment(outer, new SN.Add(outer, new Constant(1L)))
                 ])),
             outer], [outer]);
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(3L);
    }

    // ── All µop types exercised ──────────────────────────────────

    // Block returns the last expression; earlier values are popped (PopOp).
    [Test]
    public async Task Fuzz_Block_DiscardsIntermediates() {
        var body = new Block(new Node[] {
            new Constant(10L),
            new Constant(20L),
            new Constant(30L)
        });
        var (_, r) = ExecVm(body);
        await Assert.That(r).IsEqualTo(30L);
    }

    [Test]
    public async Task Fuzz_BinOp_DivideByZero_NoCrash() {
        var body = new SN.Divide(new Constant(10L), new Constant(0L));
        var prog = Compile(body);
        // DivideByZeroException at runtime — the VM should not crash the
        // host process. The VM doesn't catch CLR DivideByZeroException, so the
        // exception propagates to the host rather than being swallowed.
        await Assert.That(() => {
            using var _ = CSharpInterpreter.Execute(prog);
        }).Throws<DivideByZeroException>();
    }

    // ── New pipeline helpers ──────────────────────────────────────

    private static VmProgram CompileNew(Node node) =>
        CSharpInterpreter.Compile(node, CompilationMode.Normal);

    private static long ExecNew(Node node) {
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node), s => s.MaxLoopIterations = 10_000);
        return (long)(exec.Result.Value ?? 0);
    }

    // ═══════════════════════════════════════════════════════════════
    //  E. Standard pipeline tests (direct ABI lowering)
    // ═══════════════════════════════════════════════════════════════

    [Test, Timeout(10_000)]
    public async Task New_Constant_ReturnsValue(CancellationToken ct) {
        var r = ExecNew(new Constant(42L));
        await Assert.That(r).IsEqualTo(42L);
    }

    [Test, Timeout(10_000)]
    public async Task New_Add_ReturnsSum(CancellationToken ct) {
        var r = ExecNew(new SN.Add(new Constant(5), new Constant(3)));
        await Assert.That(r).IsEqualTo(8L);
    }

    [Test, Timeout(10_000)]
    public async Task New_Sub_ReturnsDifference(CancellationToken ct) {
        var r = ExecNew(new SN.Subtract(new Constant(10), new Constant(3)));
        await Assert.That(r).IsEqualTo(7L);
    }

    [Test, Timeout(10_000)]
    public async Task New_Mul_ReturnsProduct(CancellationToken ct) {
        var r = ExecNew(new SN.Multiply(new Constant(7), new Constant(6)));
        await Assert.That(r).IsEqualTo(42L);
    }

    [Test, Timeout(10_000)]
    public async Task New_Div_ReturnsQuotient(CancellationToken ct) {
        var r = ExecNew(new SN.Divide(new Constant(10), new Constant(3)));
        await Assert.That(r).IsEqualTo(3L);
    }

    [Test, Timeout(10_000)]
    public async Task New_Eq_ReturnsOne(CancellationToken ct) {
        var r = ExecNew(new Equal(new Constant(42L), new Constant(42L)));
        await Assert.That(r).IsEqualTo(1L);
    }

    [Test, Timeout(10_000)]
    public async Task New_Eq_ReturnsZero(CancellationToken ct) {
        var r = ExecNew(new Equal(new Constant(42L), new Constant(0L)));
        await Assert.That(r).IsEqualTo(0L);
    }

    [Test, Timeout(10_000)]
    public async Task New_Conditional_TrueBranch(CancellationToken ct) {
        var r = ExecNew(new Conditional(new Constant(1), new Constant(42), new Constant(0)));
        await Assert.That(r).IsEqualTo(42L);
    }

    [Test, Timeout(10_000)]
    public async Task New_Conditional_FalseBranch(CancellationToken ct) {
        var r = ExecNew(new Conditional(new Constant(0), new Constant(1), new Constant(99)));
        await Assert.That(r).IsEqualTo(99L);
    }

    [Test, Timeout(10_000)]
    public async Task New_WhileLoop_CountsTo100(CancellationToken ct) {
        var i = new Variable("i");
        var body = new Block(
            [new Assignment(i, new Constant(0L)),
             new WhileLoop(new LessThan(i, new Constant(100L)),
                 new Assignment(i, new SN.Add(i, new Constant(1L)))),
             i], [i]);
        var r = ExecNew(body);
        await Assert.That(r).IsEqualTo(100L);
    }

    [Test, Timeout(10_000)]
    public async Task New_NestedAdd_Deep(CancellationToken ct) {
        static Node DeepAdd(int n) => n <= 1 ? new Constant(1L) : new SN.Add(DeepAdd(n - 1), new Constant(1L));
        var r = ExecNew(DeepAdd(20));
        await Assert.That(r).IsEqualTo(20L);
    }

    [Test, Timeout(10_000)]
    public async Task New_Block_ReturnsLast(CancellationToken ct) {
        var body = new Block([new Constant(10), new Constant(20), new Constant(30)]);
        var r = ExecNew(body);
        await Assert.That(r).IsEqualTo(30L);
    }

    [Test, Timeout(10_000)]
    public async Task New_Block_WithVariable(CancellationToken ct) {
        var x = new Variable("x");
        var body = new Block([new Assignment(x, new Constant(42)), x], [x]);
        var r = ExecNew(body);
        await Assert.That(r).IsEqualTo(42L);
    }

    [Test, Timeout(10_000)]
    public async Task New_If_TrueBranch(CancellationToken ct) {
        var result = new Variable("r");
        var r = ExecNew(new Block([
            new Assignment(result, new Constant(0L)),
            new IfStatement(new Constant(1L), new Assignment(result, new Constant(42L))),
            result
        ], [result]));
        await Assert.That(r).IsEqualTo(42L);
    }

    [Test, Timeout(10_000)]
    public async Task New_If_FalseBranch(CancellationToken ct) {
        var result = new Variable("r");
        var r = ExecNew(new Block([
            new Assignment(result, new Constant(0L)),
            new IfStatement(new Constant(0L), new Assignment(result, new Constant(1L)), new Assignment(result, new Constant(99L))),
            result
        ], [result]));
        await Assert.That(r).IsEqualTo(99L);
    }

    [Test, Timeout(10_000)]
    public async Task New_ForLoop_SumToTen(CancellationToken ct) {
        var sum = new Variable("sum"); var i = new Variable("i");
        var body = new Block(
            [new Assignment(sum, new Constant(0L)),
             new ForLoop(new Assignment(i, new Constant(0L)),
                 new LessThan(i, new Constant(10L)),
                 new Assignment(i, new SN.Add(i, new Constant(1L))),
                 new Assignment(sum, new SN.Add(sum, i))),
             sum], [sum, i]);
        var r = ExecNew(body);
        await Assert.That(r).IsEqualTo(45L);
    }

    [Test, Timeout(10_000)]
    public async Task New_DoWhileLoop_CountsToFive(CancellationToken ct) {
        var i = new Variable("i");
        var body = new Block(
            [new Assignment(i, new Constant(0L)),
             new DoWhileLoop(new Assignment(i, new SN.Add(i, new Constant(1L))),
                 new LessThan(i, new Constant(5L))),
             i], [i]);
        var r = ExecNew(body);
        await Assert.That(r).IsEqualTo(5L);
    }

    // ── New pipeline: string constants via direct path ──

    [Test, Timeout(10_000)]
    public async Task New_StringConstant_ReturnsString(CancellationToken ct) {
        var program = CSharpInterpreter.Compile(new Constant("hello"));
        using var exec = CSharpInterpreter.Execute(program);
        await Assert.That(exec.Result.HasValue).IsTrue();
        await Assert.That(exec.Result.Value).IsEqualTo("hello");
    }

    // ── New pipeline: Member access via direct path ──

    [Test, Timeout(10_000)]
    public async Task New_Member_ToStringOnInt_ReturnsString(CancellationToken ct) {
        var program = CSharpInterpreter.Compile(new Member(new Constant(42L), "ToString"));
        using var exec = CSharpInterpreter.Execute(program);
        await Assert.That(exec.Result.HasValue).IsTrue();
        await Assert.That(exec.Result.Value).IsEqualTo("42");
    }

    [Test, Timeout(10_000)]
    public async Task New_Invoke_ToStringOnInt_ReturnsString(CancellationToken ct) {
        var program = CSharpInterpreter.Compile(new Invoke(new Member(new Constant(42L), "ToString")));
        using var exec = CSharpInterpreter.Execute(program);
        await Assert.That(exec.Result.HasValue).IsTrue();
        await Assert.That(exec.Result.Value).IsEqualTo("42");
    }

    // ═══════════════════════════════════════════════════════════════
    //  F. Real-world algorithm tests
    // ═══════════════════════════════════════════════════════════════

    [Test, Timeout(10_000)]
    public async Task RealWorld_Fib_0(CancellationToken ct) {
        var result = Fib(0);
        await Assert.That(result).IsEqualTo(0L);
    }

    [Test, Timeout(10_000)]
    public async Task RealWorld_Fib_1(CancellationToken ct) {
        var result = Fib(1);
        await Assert.That(result).IsEqualTo(1L);
    }

    [Test, Timeout(10_000)]
    public async Task RealWorld_Fib_10(CancellationToken ct) {
        var result = Fib(10);
        await Assert.That(result).IsEqualTo(55L);
    }

    [Test, Timeout(10_000)]
    public async Task RealWorld_Fib_20(CancellationToken ct) {
        var result = Fib(20);
        await Assert.That(result).IsEqualTo(6765L);
    }

    private static long Fib(int n) {
        var a = new Variable("a"); var b = new Variable("b");
        var i = new Variable("i"); var next = new Variable("next");
        var body = new Block(
            [new Assignment(a, new Constant(0L)),
             new Assignment(b, new Constant(1L)),
             new Assignment(i, new Constant(0L)),
             new WhileLoop(new LessThan(i, new Constant(n)),
                 new Block([new Assignment(next, new SN.Add(a, b)),
                            new Assignment(a, b), new Assignment(b, next),
                            new Assignment(i, new SN.Add(i, new Constant(1)))])),
             a], [a, b, i, next]);
        return ExecVm(body).Result;
    }

    [Test, Timeout(10_000)]
    public async Task RealWorld_Fact_0(CancellationToken ct) { await Assert.That(Fact(0)).IsEqualTo(1L); }
    [Test, Timeout(10_000)]
    public async Task RealWorld_Fact_1(CancellationToken ct) { await Assert.That(Fact(1)).IsEqualTo(1L); }
    [Test, Timeout(10_000)]
    public async Task RealWorld_Fact_5(CancellationToken ct) { await Assert.That(Fact(5)).IsEqualTo(120L); }
    [Test, Timeout(10_000)]
    public async Task RealWorld_Fact_10(CancellationToken ct) { await Assert.That(Fact(10)).IsEqualTo(3628800L); }

    private static long Fact(int n) {
        var r = new Variable("r"); var i = new Variable("i");
        var body = new Block(
            [new Assignment(r, new Constant(1L)), new Assignment(i, new Constant(1L)),
             new WhileLoop(new LessThanOrEqual(i, new Constant(n)),
                 new Block([new Assignment(r, new SN.Multiply(r, i)),
                            new Assignment(i, new SN.Add(i, new Constant(1)))])),
             r], [r, i]);
        return ExecVm(body).Result;
    }

    [Test, Timeout(10_000)]
    public async Task RealWorld_Gcd_12_8(CancellationToken ct) { await Assert.That(Gcd(12, 8)).IsEqualTo(4L); }
    [Test, Timeout(10_000)]
    public async Task RealWorld_Gcd_54_24(CancellationToken ct) { await Assert.That(Gcd(54, 24)).IsEqualTo(6L); }
    [Test, Timeout(10_000)]
    public async Task RealWorld_Gcd_101_10(CancellationToken ct) { await Assert.That(Gcd(101, 10)).IsEqualTo(1L); }

    private static long Gcd(int a, int b) {
        var x = new Variable("x"); var y = new Variable("y"); var tmp = new Variable("tmp");
        var body = new Block(
            [new Assignment(x, new Constant((long)a)), new Assignment(y, new Constant((long)b)),
             new WhileLoop(new NotEqual(y, new Constant(0L)),
                 new Block([new Assignment(tmp, new Modulo(x, y)),
                            new Assignment(x, y), new Assignment(y, tmp)])),
             x], [x, y, tmp]);
        return ExecVm(body).Result;
    }

    [Test, Timeout(10_000)]
    public async Task RealWorld_Triangular_10(CancellationToken ct) {
        var r = ExecVm(new SN.Divide(new SN.Multiply(new Constant(10L), new Constant(11L)), new Constant(2L))).Result;
        await Assert.That(r).IsEqualTo(55L);
    }

    [Test, Timeout(10_000)]
    public async Task RealWorld_Triangular_100(CancellationToken ct) {
        var r = ExecVm(new SN.Divide(new SN.Multiply(new Constant(100L), new Constant(101L)), new Constant(2L))).Result;
        await Assert.That(r).IsEqualTo(5050L);
    }

    [Test, Timeout(30_000)]
    public async Task RealWorld_DeepSum_5000(CancellationToken ct) {
        await Assert.That(ExecVm(BuildDeepSum(5000)).Result).IsEqualTo(12502500L);
    }

    private static Node BuildDeepSum(int n) {
        var values = new int[n];
        for (int i = 0; i < n; i++) values[i] = i + 1;
        return BuildBalanced(values, 0, n - 1);
    }

    private static Node BuildBalanced(int[] values, int start, int end) {
        if (start == end) return new Constant(values[start]);
        int mid = (start + end) / 2;
        return new SN.Add(BuildBalanced(values, start, mid), BuildBalanced(values, mid + 1, end));
    }

    [Test, Timeout(10_000)]
    public async Task RealWorld_ClrMaxChain_50(CancellationToken ct) {
        var maxMethod = new Member(new TypeReference(typeof(Math).FullName!), nameof(Math.Max));
        Node chain = new Constant(1);
        for (int i = 2; i <= 50; i++) chain = new Invoke(maxMethod, chain, new Constant(i));
        await Assert.That(ExecVm(chain).Result).IsEqualTo(50L);
    }

    [Test, Timeout(10_000)]
    public async Task RealWorld_CountDigits_0(CancellationToken ct) { await Assert.That(CountDigits(0)).IsEqualTo(1L); }
    [Test, Timeout(10_000)]
    public async Task RealWorld_CountDigits_12345(CancellationToken ct) { await Assert.That(CountDigits(12345)).IsEqualTo(5L); }
    [Test, Timeout(10_000)]
    public async Task RealWorld_CountDigits_1000000(CancellationToken ct) { await Assert.That(CountDigits(1000000)).IsEqualTo(7L); }

    private static long CountDigits(int n) {
        var num = new Variable("num"); var count = new Variable("count");
        var body = new Block(
            [new Assignment(num, new Constant((long)n)), new Assignment(count, new Constant(0L)),
             new WhileLoop(new GreaterThan(num, new Constant(0L)),
                 new Block([new Assignment(num, new SN.Divide(num, new Constant(10L))),
                            new Assignment(count, new SN.Add(count, new Constant(1L)))])),
             new Conditional(new Equal(count, new Constant(0L)), new Constant(1L), count)],
            [num, count]);
        return ExecVm(body).Result;
    }

    [Test, Timeout(10_000)]
    public async Task RealWorld_Reverse_123(CancellationToken ct) { await Assert.That(Reverse(123)).IsEqualTo(321L); }
    [Test, Timeout(10_000)]
    public async Task RealWorld_Reverse_100(CancellationToken ct) { await Assert.That(Reverse(100)).IsEqualTo(1L); }
    [Test, Timeout(10_000)]
    public async Task RealWorld_Reverse_987654321(CancellationToken ct) { await Assert.That(Reverse(987654321)).IsEqualTo(123456789L); }

    private static long Reverse(int n) {
        var num = new Variable("num"); var rev = new Variable("rev");
        var body = new Block(
            [new Assignment(num, new Constant((long)n)), new Assignment(rev, new Constant(0L)),
             new WhileLoop(new GreaterThan(num, new Constant(0L)),
                 new Block([new Assignment(rev, new SN.Add(new SN.Multiply(rev, new Constant(10L)),
                                     new Modulo(num, new Constant(10L)))),
                            new Assignment(num, new SN.Divide(num, new Constant(10L)))])),
             rev], [num, rev]);
        return ExecVm(body).Result;
    }

    // ═══════════════════════════════════════════════════════════════
    //  G. Debug: nested loops
    // ═══════════════════════════════════════════════════════════════

    [Test, Timeout(10_000)]
    public async Task Debug_SimpleNestedLoop(CancellationToken ct) {
        var outer = new Variable("outer"); var inner = new Variable("inner");
        var sum = new Variable("sum");
        var body = new Block(
            [new Assignment(sum, new Constant(0L)),
             new Assignment(outer, new Constant(0L)),
             new WhileLoop(new LessThan(outer, new Constant(5)),
                 new Block([
                     new Assignment(inner, new Constant(0L)),
                     new WhileLoop(new LessThan(inner, new Constant(3)),
                         new Block([
                             new Assignment(sum, new SN.Add(sum, new Constant(1L))),
                             new Assignment(inner, new SN.Add(inner, new Constant(1L)))
                         ])),
                     new Assignment(outer, new SN.Add(outer, new Constant(1L)))
                 ])),
             sum],
            [outer, inner, sum]);
        var result = ExecVm(body).Result;
        // 5 outer × 3 inner = 15 increments
        await Assert.That(result).IsEqualTo(15L);
    }

    [Test, Timeout(10_000)]
    public async Task Debug_AndInLoopCondition(CancellationToken ct) {
        var i = new Variable("i"); var isPrime = new Variable("isPrime");
        var body = new Block(
            [new Assignment(i, new Constant(2L)),
             new Assignment(isPrime, new Constant(1L)),
             new WhileLoop(
                 new SN.And(new LessThanOrEqual(new SN.Multiply(i, i), new Constant(100L)),
                         new Equal(isPrime, new Constant(1L))),
                 new Block([
                     new Assignment(isPrime, new Constant(0L)),
                     new Assignment(i, new SN.Add(i, new Constant(1L)))
                 ])),
             isPrime],
            [i, isPrime]);
        var result = ExecVm(body).Result;
        await Assert.That(result).IsEqualTo(0L);
    }

    [Test, Timeout(10_000)]
    public async Task Debug_NestedLoopWithAnd(CancellationToken ct) {
        // Minimal repro: outer loop with inner loop that uses And condition.
        // n iterates 0..4. When n==1, inner loop should run (i*i<=50 && n==1).
        // i starts at 2 and increments while i*i <= 50 (so i=2..7, 6 iterations).
        // Total should be 6 (only one outer iteration triggers inner loop).
        var n = new Variable("n"); var i = new Variable("i"); var total = new Variable("total");
        var body = new Block(
            [new Assignment(total, new Constant(0L)),
             new Assignment(n, new Constant(0L)),
             new WhileLoop(new LessThan(n, new Constant(5)),
                 new Block([
                     new Assignment(i, new Constant(2L)),
                     new WhileLoop(
                         new SN.And(new LessThanOrEqual(new SN.Multiply(i, i), new Constant(50L)),
                                 new Equal(n, new Constant(1L))),
                         new Block([
                             new Assignment(total, new SN.Add(total, new Constant(1L))),
                             new Assignment(i, new SN.Add(i, new Constant(1L)))
                         ])),
                     new Assignment(n, new SN.Add(n, new Constant(1L)))
                 ])),
             total],
            [n, i, total]);
        var result = ExecVm(body).Result;
        // When n=1, inner loop runs while i*i <= 50: i=2..7 = 6 iterations
        await Assert.That(result).IsEqualTo(6L);
    }
}