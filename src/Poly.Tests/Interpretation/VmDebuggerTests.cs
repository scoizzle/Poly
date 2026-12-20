using Poly.Interpretation;
using Poly.Extensions.CSharp;
using Poly.Interpretation.Vm;

namespace Poly.Tests.Interpretation;

/// <summary>
/// Edge cases for <see cref="VmDebugger"/> and the Normal-mode
/// <c>CompileStatement</c> / <c>DebugHook</c> integration.
/// </summary>
public class VmDebuggerTests {
    [Test]
    public async Task DebugHook_FiresBeforeEachBlockStatement() {
        var nodes = new List<string>();
        var x = new Variable("x");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(x, new Constant(1L)),
            new Assignment(x, new Constant(2L)),
            x
        ], [x]));
        CSharpInterpreter.Execute(program, s => s.DebugHook = (n, _, _) => nodes.Add(n.GetType().Name));
        await Assert.That(nodes).IsEquivalentTo(new[] { "Block", "Assignment", "Assignment", "Variable" });
    }

    [Test]
    public async Task DebugHook_IfNakedAssignment_DoesNotHookInnerStatement() {
        var nodes = new List<string>();
        var x = new Variable("x");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(x, new Constant(0L)),
            new IfStatement(new Constant(true), new Assignment(x, new Constant(1L))),
            x
        ], [x]));
        CSharpInterpreter.Execute(program, s => s.DebugHook = (n, _, _) => nodes.Add(n.GetType().Name));
        await Assert.That(nodes.Count(n => n == "IfStatement")).IsEqualTo(1);
        await Assert.That(nodes.Count(n => n == "Assignment")).IsEqualTo(1);
    }

    [Test]
    public async Task DebugHook_IfBlockThen_HooksInnerStatements() {
        var nodes = new List<string>();
        var x = new Variable("x");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(x, new Constant(0L)),
            new IfStatement(new Constant(true), new Block([
                new Assignment(x, new Constant(1L))
            ], [x])),
            x
        ], [x]));
        CSharpInterpreter.Execute(program, s => s.DebugHook = (n, _, _) => nodes.Add(n.GetType().Name));
        await Assert.That(nodes.Count(n => n == "Assignment")).IsEqualTo(2);
        await Assert.That(nodes.Count(n => n == "Block")).IsEqualTo(1);
    }

    [Test]
    public async Task DebugHook_WhileBlockBody_FiresEachIteration() {
        var assignments = 0;
        var i = new Variable("i");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(i, new Constant(0L)),
            new WhileLoop(
                new LessThan(i, new Constant(3L)),
                new Block([
                    new Assignment(i, new Add(i, new Constant(1L)))
                ])),
            i
        ], [i]));
        CSharpInterpreter.Execute(program, s => s.DebugHook = (n, _, _) => {
            if (n is Assignment) assignments++;
        });
        await Assert.That(assignments).IsEqualTo(4);
    }

    [Test]
    public async Task DebugHook_WhileHeader_FiresOnce() {
        var whiles = 0;
        var i = new Variable("i");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(i, new Constant(0L)),
            new WhileLoop(
                new LessThan(i, new Constant(2L)),
                new Assignment(i, new Add(i, new Constant(1L)))),
            i
        ], [i]));
        CSharpInterpreter.Execute(program, s => s.DebugHook = (n, _, _) => {
            if (n is WhileLoop) whiles++;
        });
        await Assert.That(whiles).IsEqualTo(1);
    }

    [Test]
    public async Task DebugHook_TryCatchFinally_HooksBlockBodies() {
        var kinds = new List<string>();
        var x = new Variable("x");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(x, new Constant(0L)),
            new TryCatchFinally(
                new Block([
                    new ThrowStatement(new New(TypeReference.To<InvalidOperationException>()))
                ]),
                CatchClauses: [
                    new CatchClause(
                        TypeReference.To<InvalidOperationException>(),
                        null,
                        new Block([new Assignment(x, new Constant(1L))]))
                ],
                FinallyBlock: new Block([new Assignment(x, new Constant(2L))])),
            x
        ], [x]));
        CSharpInterpreter.Execute(program, s => s.DebugHook = (n, _, _) => kinds.Add(n.GetType().Name));
        await Assert.That(kinds).Contains("TryCatchFinally");
        await Assert.That(kinds).Contains("ThrowStatement");
        await Assert.That(kinds.Count(k => k == "Assignment")).IsEqualTo(3);
    }

    [Test]
    public async Task DebugHook_LambdaBlockBody_FiresInsideInvoke() {
        var kinds = new List<string>();
        var x = new Parameter("x", TypeReference.To<long>());
        var lambda = new Lambda([x], new Block([new Add(x, new Constant(1L))]));
        var program = CSharpInterpreter.Compile(new Invoke(lambda, new Constant(41L)));
        CSharpInterpreter.Execute(program, s => s.DebugHook = (n, _, _) => kinds.Add(n.GetType().Name));
        await Assert.That(kinds).Contains("Invoke");
        await Assert.That(kinds).Contains("Add");
    }

    [Test]
    public async Task DebugHook_ReceivesHeapAndCanReadAllocations() {
        VmManagedObjectHeap? seen = null;
        var program = CSharpInterpreter.Compile(new Constant("hi"));
        CSharpInterpreter.Execute(program, s => s.DebugHook = (_, _, heap) => seen = heap);
        await Assert.That(seen).IsNotNull();
        await Assert.That(seen!.Get(0)).IsNull();
    }

    [Test]
    public async Task DebugHook_ThrowingHandler_Propagates() {
        var program = CSharpInterpreter.Compile(new Constant(1L));
        await Assert.That(() => {
            CSharpInterpreter.Execute(program, s => s.DebugHook = (_, _, _) =>
                throw new InvalidOperationException("hook"));
        }).Throws<InvalidOperationException>().WithMessage("hook");
    }

    [Test]
    public async Task DebugInterrupt_IsNotInvokedByEmitter() {
        var fired = false;
        var program = CSharpInterpreter.Compile(new Block([
            new Constant(1L),
            new Constant(2L)
        ]));
        CSharpInterpreter.Execute(program, s => s.DebugInterrupt = _ => fired = true);
        await Assert.That(fired).IsFalse();
    }

    [Test]
    public async Task DebugHook_NoDebug_DoesNotFireOnBlock() {
        var calls = 0;
        var program = CSharpInterpreter.Compile(new Block([
            new Constant(1L),
            new Constant(2L)
        ]), CompilationMode.NoDebug);
        CSharpInterpreter.Execute(program, s => s.DebugHook = (_, _, _) => calls++);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task VmDebugger_NoDebug_StartCompletesWithoutPause() {
        var program = CSharpInterpreter.Compile(new Constant(7L), CompilationMode.NoDebug);
        using var dbg = new VmDebugger(program);
        var result = dbg.Start();
        await Assert.That(result.IsCompleted).IsTrue();
        await Assert.That(dbg.IsCompleted).IsTrue();
    }

    [Test]
    public async Task VmDebugger_Start_PausesAtRootStatement() {
        var program = CSharpInterpreter.Compile(new Constant(42L));
        using var dbg = new VmDebugger(program);
        var result = dbg.Start();
        await Assert.That(result.IsCompleted).IsFalse();
        await Assert.That(result.Node).IsTypeOf<Constant>();
        var done = dbg.StepOver();
        await Assert.That(done.IsCompleted).IsTrue();
    }

    [Test]
    public async Task VmDebugger_Continue_RunsToCompletion() {
        var x = new Variable("x");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(x, new Constant(1L)),
            new Assignment(x, new Constant(2L)),
            x
        ], [x]));
        using var dbg = new VmDebugger(program);
        dbg.Start();
        var result = dbg.Continue();
        await Assert.That(result.IsCompleted).IsTrue();
        await Assert.That(result.Fault).IsNull();
        await Assert.That(dbg.State.Stack.RawSlots[0]).IsEqualTo(2L);
    }

    [Test]
    public async Task VmDebugger_StepOver_AfterComplete_ReturnsCompleted() {
        var program = CSharpInterpreter.Compile(new Constant(1L));
        using var dbg = new VmDebugger(program);
        dbg.Start();
        dbg.StepOver();
        var extra = dbg.StepOver();
        await Assert.That(extra.IsCompleted).IsTrue();
    }

    [Test]
    public async Task VmDebugger_StepOver_BeforeStart_Throws() {
        var program = CSharpInterpreter.Compile(new Constant(1L));
        using var dbg = new VmDebugger(program);
        await Assert.That(() => dbg.StepOver())
            .Throws<InvalidOperationException>()
            .WithMessageContaining("not been started");
    }

    [Test]
    public async Task VmDebugger_Continue_BeforeStart_Throws() {
        var program = CSharpInterpreter.Compile(new Constant(1L));
        using var dbg = new VmDebugger(program);
        await Assert.That(() => dbg.Continue())
            .Throws<InvalidOperationException>()
            .WithMessageContaining("not been started");
    }

    [Test]
    public async Task VmDebugger_Start_Twice_Throws() {
        var program = CSharpInterpreter.Compile(new Constant(1L));
        using var dbg = new VmDebugger(program);
        dbg.Start();
        await Assert.That(() => dbg.Start())
            .Throws<InvalidOperationException>()
            .WithMessageContaining("already been started");
        dbg.Continue();
    }

    [Test]
    public async Task VmDebugger_Dispose_UnblocksPausedHook() {
        var program = CSharpInterpreter.Compile(new Constant(1L));
        var dbg = new VmDebugger(program);
        dbg.Start();
        dbg.Dispose();
        await Assert.That(dbg.State.DebugHook).IsNull();
    }

    [Test]
    public async Task VmDebugger_Dispose_Twice_IsIdempotent() {
        var program = CSharpInterpreter.Compile(new Constant(1L));
        var dbg = new VmDebugger(program);
        dbg.Start();
        dbg.Dispose();
        dbg.Dispose();
        await Assert.That(dbg.State.DebugHook).IsNull();
    }

    [Test]
    public async Task VmDebugger_AfterDispose_StartThrows() {
        var program = CSharpInterpreter.Compile(new Constant(1L));
        var dbg = new VmDebugger(program);
        dbg.Dispose();
        await Assert.That(() => dbg.Start()).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task VmDebugger_ProgramThrow_IsCapturedAsFault() {
        var program = CSharpInterpreter.Compile(
            new ThrowStatement(new New(TypeReference.To<InvalidOperationException>(), new Constant("boom"))));
        using var dbg = new VmDebugger(program);
        var start = dbg.Start();
        DebugResult done = start.IsCompleted ? start : dbg.Continue();
        await Assert.That(done.IsCompleted).IsTrue();
        await Assert.That(done.Fault).IsTypeOf<InvalidOperationException>();
        await Assert.That(dbg.ExecutionException).IsTypeOf<InvalidOperationException>();
        await Assert.That(dbg.ExecutionException!.Message).IsEqualTo("boom");
    }

    [Test]
    public async Task VmDebugger_Start_HonorsCancellation() {
        var i = new Variable("i");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(i, new Constant(0L)),
            new WhileLoop(new Constant(true), new Assignment(i, new Add(i, new Constant(1L)))),
            i
        ], [i]));
        using var dbg = new VmDebugger(program);
        using var cts = new CancellationTokenSource();
        dbg.Start();
        cts.Cancel();
        await Assert.That(() => dbg.StepOver(cts.Token)).Throws<OperationCanceledException>();
    }

    [Test, Timeout(10_000)]
    public async Task VmDebugger_Continue_HonorsCancellation(CancellationToken ct) {
        var i = new Variable("i");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(i, new Constant(0L)),
            new WhileLoop(new Constant(true), new Block([
                new Assignment(i, new Add(i, new Constant(1L)))
            ])),
            i
        ], [i]));
        using var dbg = new VmDebugger(program);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        dbg.Start();
        await Assert.That(() => dbg.Continue(cts.Token)).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task VmDebugger_GetLocals_EmptyDebugInfo_IsEmpty() {
        var program = CSharpInterpreter.Compile(new Constant(1L));
        var locals = VmDebugger.GetLocals(program, ReadOnlySpan<long>.Empty);
        await Assert.That(locals).IsEmpty();
    }

    [Test]
    public async Task VmDebugger_GetLocals_OffsetPastSpan_IsZero() {
        var layout = new VmDebugInfo([new VariableLayout("x", 5)]);
        var program = CSharpInterpreter.Compile(new Constant(1L)) with { DebugInfo = layout };
        var locals = VmDebugger.GetLocals(program, new long[] { 9L }.AsSpan());
        await Assert.That(locals).Count().IsEqualTo(1);
        await Assert.That(locals[0].Name).IsEqualTo("x");
        await Assert.That(locals[0].Value).IsEqualTo(0L);
    }

    [Test]
    public async Task VmDebugger_GetLocals_FromState_AfterExecute() {
        var x = new Variable("x");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(x, new Constant(11L)),
            x
        ], [x]));
        using var exec = CSharpInterpreter.Execute(program);
        var locals = VmDebugger.GetLocals(exec.State);
        var xEntry = locals.FirstOrDefault(l => l.Name == "x");
        await Assert.That(xEntry.Name).IsEqualTo("x");
        await Assert.That(xEntry.Value).IsEqualTo(11L);
    }

    [Test]
    public async Task FrameCopy_OfALeasedLocal_RunsOnlyWhileDebugHookIsAttached() {
        var x = new Variable("x");
        var y = new Variable("y");
        var body = new Block([
            new Assignment(x, new Constant(11L)),
            new Assignment(y, new Constant(22L)),
            x
        ], [x, y]);

        var bare = CSharpInterpreter.Compile(body);
        using (var exec = CSharpInterpreter.Execute(bare)) {
            await Assert.That(exec.RawValue).IsEqualTo(11L);
            await Assert.That(Local(exec.State, "y")).IsEqualTo(0L);
        }

        var hooked = CSharpInterpreter.Compile(body);
        using (var exec = CSharpInterpreter.Execute(hooked, s => s.DebugHook = (_, _, _) => { })) {
            await Assert.That(Local(exec.State, "y")).IsEqualTo(22L);
        }

        var noDebug = CSharpInterpreter.Compile(body, CompilationMode.NoDebug);
        using (var exec = CSharpInterpreter.Execute(noDebug)) {
            await Assert.That(exec.RawValue).IsEqualTo(11L);
            await Assert.That(Local(exec.State, "y")).IsEqualTo(0L);
        }
    }

    [Test]
    public async Task VmDebugger_NestedBlocks_FrameOffsetsAreDistinct() {
        var outer = new Variable("outer");
        var inner = new Variable("inner");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(outer, new Constant(1L)),
            new Block([
                new Assignment(inner, new Constant(2L)),
                inner
            ], [inner]),
            outer
        ], [outer]));
        var info = program.DebugInfo as VmDebugInfo;
        await Assert.That(info).IsNotNull();
        var outerLayout = info!.Variables.First(v => v.Name == "outer");
        var innerLayout = info.Variables.First(v => v.Name == "inner");
        await Assert.That(outerLayout.FrameOffset).IsNotEqualTo(innerLayout.FrameOffset);
        using var exec = CSharpInterpreter.Execute(program, s => s.DebugHook = (_, _, _) => { });
        var locals = VmDebugger.GetLocals(exec.State);
        await Assert.That(locals.First(l => l.Name == "outer").Value).IsEqualTo(1L);
        await Assert.That(locals.First(l => l.Name == "inner").Value).IsEqualTo(2L);
    }

    [Test]
    public async Task DebugHook_SequentialInnerBlocks_SpanCoversHighWaterSlot() {
        var outer = new Variable("outer");
        var a = new Variable("a");
        var b = new Variable("b");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(outer, new Constant(0L)),
            new Block([
                new Assignment(a, new Constant(1L)),
                a
            ], [a]),
            new Block([
                new Assignment(b, new Constant(2L)),
                b
            ], [b]),
            outer
        ], [outer]));
        var info = program.DebugInfo as VmDebugInfo;
        await Assert.That(info).IsNotNull();
        var bLayout = info!.Variables.First(v => v.Name == "b");
        await Assert.That(bLayout.FrameOffset).IsEqualTo(2);

        IReadOnlyList<(string Name, long Value)>? innerBLocals = null;
        CSharpInterpreter.Execute(program, s => s.DebugHook = (n, span, heap) => {
            if (n is Variable v && ReferenceEquals(v, b))
                innerBLocals = VmDebugger.GetLocals(program, span, heap);
        });
        await Assert.That(innerBLocals).IsNotNull();
        await Assert.That(innerBLocals!.First(l => l.Name == "b").Value).IsEqualTo(2L);
    }

    [Test]
    public async Task DebugHook_WhileBody_ReportsEnclosingLocalsCurrent() {
        var i = new Variable("i");
        var sum = new Variable("sum");
        var bump = new Assignment(i, new Add(i, new Constant(1L)));
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(i, new Constant(0L)),
            new Assignment(sum, new Constant(0L)),
            new WhileLoop(
                new LessThan(i, new Constant(3L)),
                new Block([
                    new Assignment(sum, new Add(sum, i)),
                    bump
                ])),
            sum
        ], [i, sum]));

        var seen = new List<IReadOnlyList<(string Name, long Value)>>();
        CSharpInterpreter.Execute(program, s => s.DebugHook = (n, span, heap) => {
            if (ReferenceEquals(n, bump))
                seen.Add(VmDebugger.GetLocals(program, span, heap));
        });

        await Assert.That(seen.Count).IsEqualTo(3);
        await Assert.That(seen[0].First(l => l.Name == "i").Value).IsEqualTo(0L);
        await Assert.That(seen[0].First(l => l.Name == "sum").Value).IsEqualTo(0L);
        await Assert.That(seen[1].First(l => l.Name == "i").Value).IsEqualTo(1L);
        await Assert.That(seen[1].First(l => l.Name == "sum").Value).IsEqualTo(1L);
        await Assert.That(seen[2].First(l => l.Name == "i").Value).IsEqualTo(2L);
        await Assert.That(seen[2].First(l => l.Name == "sum").Value).IsEqualTo(3L);
    }

    [Test]
    public async Task DebugHook_NestedIfBlock_ReportsEnclosingLocalsCurrent() {
        var a = new Variable("a");
        var assignTwo = new Assignment(a, new Constant(2L));
        var assignThree = new Assignment(a, new Constant(3L));
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(a, new Constant(1L)),
            new IfStatement(
                new Equal(a, new Constant(1L)),
                new Block([assignTwo, assignThree])),
            a
        ], [a]));

        var atThree = new List<long>();
        CSharpInterpreter.Execute(program, s => s.DebugHook = (n, span, heap) => {
            if (ReferenceEquals(n, assignThree))
                atThree.Add(VmDebugger.GetLocals(program, span, heap).First(l => l.Name == "a").Value);
        });

        await Assert.That(atThree).IsEquivalentTo(new[] { 2L });
    }

    [Test]
    public async Task VmDebugger_GetLocals_CapturedVariable_IsCellValueNotHandle() {
        var x = new Variable("x");
        var fn = new Variable("fn");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(x, new Constant(11L)),
            new Assignment(fn, new Lambda([], x)),
            x
        ], [x, fn]));
        using var exec = CSharpInterpreter.Execute(program, s => s.DebugHook = (_, _, _) => { });
        var locals = VmDebugger.GetLocals(exec.State);
        var xEntry = locals.First(l => l.Name == "x");
        await Assert.That(xEntry.Value).IsEqualTo(11L);
    }

    [Test]
    public async Task VmDebugger_FormatCurrentFrame_NoNode_UsesQuestionMark() {
        var program = CSharpInterpreter.Compile(new Constant(1L), CompilationMode.NoDebug);
        using var exec = CSharpInterpreter.Execute(program);
        var text = VmDebugger.FormatCurrentFrame(exec.State);
        await Assert.That(text).Contains("?");
    }

    [Test]
    public async Task VmDebugger_CurrentAstNode_SetOnlyWhenDebugHookAttached() {
        var program = CSharpInterpreter.Compile(new Constant(1L));
        using var without = CSharpInterpreter.Execute(program);
        await Assert.That(without.State.CurrentAstNode).IsNull();
        using var withHook = CSharpInterpreter.Execute(program, s => s.DebugHook = (_, _, _) => { });
        await Assert.That(withHook.State.CurrentAstNode).IsTypeOf<Constant>();
        var text = VmDebugger.FormatCurrentFrame(withHook.State);
        await Assert.That(text).Contains("Constant");
    }

    [Test]
    public async Task VmDebugger_PreexistingState_UsesSameState() {
        var program = CSharpInterpreter.Compile(new Constant(3L));
        var state = new VmState(program);
        using var dbg = new VmDebugger(program, state);
        dbg.Start();
        dbg.Continue();
        await Assert.That(dbg.State).IsSameReferenceAs(state);
    }

    [Test]
    public async Task VmDebugger_RootParameters_AppearAmongLocals() {
        var x = new Variable("x");
        var amount = new Parameter("amount", TypeReference.To<long>());
        var body = new Block([
            new Assignment(x, new Add(amount, new Constant(1L))),
            x
        ], [x]);
        var compiled = Interpreter.TryCompile(
            body, [], CSharpTypeSystem.Shared, setup: null, rootParameters: [amount], new VmStaticScope());
        var program = compiled switch {
            VmProgram emitted => emitted,
            _ => throw new InvalidOperationException("the program did not compile"),
        };
        var state = new VmState(program);
        state.SetArgs(new object?[] { null, 5L });
        using var dbg = new VmDebugger(program, state);
        dbg.Start();

        await Assert.That(dbg.CurrentLocals.Select(local => local.Name)).Contains("amount");
        await Assert.That(dbg.CurrentLocals.First(local => local.Name == "amount").Value).IsEqualTo(5L);
        dbg.Continue();
    }

    [Test]
    public async Task VmDebugger_Return_StopsSteppingAtExit() {
        var x = new Variable("x");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(x, new Constant(1L)),
            new Return(new Constant(9L)),
            new Assignment(x, new Constant(2L))
        ], [x]));
        using var dbg = new VmDebugger(program);
        dbg.Start();
        DebugResult r;
        do { r = dbg.StepOver(); }
        while (!r.IsCompleted);
        await Assert.That(r.IsCompleted).IsTrue();
        await Assert.That(r.Fault).IsNull();
    }

    [Test]
    public async Task VmDebugger_StepOver_CurrentLocalsMatchesResult() {
        var x = new Variable("x");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(x, new Constant(4L)),
            x
        ], [x]));
        using var dbg = new VmDebugger(program);
        var start = dbg.Start();
        await Assert.That(dbg.CurrentLocals).IsEquivalentTo(start.Locals);
        var next = dbg.StepOver();
        await Assert.That(dbg.CurrentNode).IsEqualTo(next.Node);
    }

    [Test]
    public async Task VmDebugger_NoDebug_StillHasVariableLayouts() {
        var x = new Variable("x");
        var program = CSharpInterpreter.Compile(new Block([
            new Assignment(x, new Constant(1L)),
            x
        ], [x]), CompilationMode.NoDebug);
        var info = program.DebugInfo as VmDebugInfo;
        await Assert.That(info).IsNotNull();
        await Assert.That(info!.Variables.Any(v => v.Name == "x")).IsTrue();
    }

    [Test]
    public async Task VmDebugger_Continue_OnSuspendNode_ReportsSuspend() {
        var program = CSharpInterpreter.Compile(new SuspendNode(new Constant(5L), "bp"));
        using var dbg = new VmDebugger(program);
        var start = dbg.Start();
        var r = start.IsSuspend ? start : dbg.Continue();
        await Assert.That(r.IsSuspend).IsTrue();
        await Assert.That(dbg.State.Status).IsEqualTo(InterpreterStatus.Suspended);
    }

    private static long Local(VmState state, string name) =>
        VmDebugger.GetLocals(state).First(local => local.Name == name).Value;
}