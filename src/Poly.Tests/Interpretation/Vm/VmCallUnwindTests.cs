using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Interpretation.Vm;

/// <summary>
/// #1115 on linux/amd64: a nested VM call recurses on the CLR stack, so a failed run unwinds a chain thousands of
/// frames deep. Restoring each frame with a catch-and-rethrow costs thousands of bytes of the unwind per live level,
/// so a depth refusal thrown deep in an invoke chain overflowed the very stack it protects — the process aborted
/// instead of reporting. The entry point restores the frame state once, and the unwind crosses plain frames.
/// </summary>
public class VmCallUnwindTests {
    /// <summary>
    /// A delegate that fails mid-run leaves the state as it found it: the entry point zeroes the frame pointer,
    /// closure and value-stack pointer once, which is what every call frame used to do on its own way out.
    /// </summary>
    [Test]
    public async Task Execute_DelegateThrows_RestoresEntryFrameState() {
        var program = new VmProgram(s => {
            s.Stack.Push(1L);
            s.Stack.Push(2L);
            s.FramePos = 7;
            s.ClosureHandle = 3;
            throw new InvalidOperationException("boom");
        }, 0);
        using var state = new VmState(program, 64);

        Exception? failure = null;
        try {
            CSharpInterpreter.Execute(state);
        }
        catch (InvalidOperationException ex) {
            failure = ex;
        }

        await Assert.That(failure).IsNotNull();
        await Assert.That(failure!.Message).IsEqualTo("boom");
        await Assert.That(state.Stack.StackPointer).IsEqualTo(0);
        await Assert.That(state.FramePos).IsEqualTo(0);
        await Assert.That(state.ClosureHandle).IsEqualTo(0);
    }

    [Test]
    public async Task DeepRecursion_OnOneMiBStack_ThrowsTypedStackOverflow_WithAndWithoutTracer() {
        var unit = CSharpLanguage.Read("""
            class P { P() { } long Down(long n) { return this.Down(n + 1) + 1; } }
            { var p = new P(); p.Down(0); }
            """);
        var program = CSharpInterpreter.Compile(
            unit.TopLevelStatements![0], CSharpInterpreter.Analyze(unit), CompilationMode.Normal);

        var untraced = RunOnSmallStack(program, traced: false);
        var traced = RunOnSmallStack(program, traced: true);

        await Assert.That(untraced).IsTypeOf<VmStackOverflowException>();
        await Assert.That(traced).IsTypeOf<VmStackOverflowException>();
    }

    [Test]
    public async Task StackLimit_With24Locals_ThrowsTypedStackOverflow_UntracedTracedAndDebugHook() {
        var locals = string.Join("\n", Enumerable.Range(0, 24).Select(i => $"long v{i} = {i};"));
        var sum = string.Join(" + ", Enumerable.Range(0, 24).Select(i => $"v{i}"));
        var source = $$"""
            class P { P() { } long Down(long n) {
            {{locals}}
            return this.Down(n + 1) + {{sum}} + 1; } }
            { var p = new P(); p.Down(0); }
            """;
        var unit = CSharpLanguage.Read(source);
        var program = CSharpInterpreter.Compile(
            unit.TopLevelStatements![0], CSharpInterpreter.Analyze(unit), CompilationMode.Normal);

        var untraced = RunOnHugeStack(program, mode: 0);
        var traced = RunOnHugeStack(program, mode: 1);
        var debugHook = RunOnHugeStack(program, mode: 2);

        await Assert.That(untraced).IsTypeOf<VmStackOverflowException>();
        await Assert.That(traced).IsTypeOf<VmStackOverflowException>();
        await Assert.That(debugHook).IsTypeOf<VmStackOverflowException>();
    }

    [Test]
    public async Task Recursion63Deep_OnDefaultValueStack_CompletesAsOnMaster() {
        var unit = CSharpLanguage.Read("""
            class P { P() { } long Down(long n) { if (n == 0) { return 0; } return this.Down(n - 1) + 1; } }
            { var p = new P(); p.Down(63); }
            """);
        var program = CSharpInterpreter.Compile(
            unit.TopLevelStatements![0], CSharpInterpreter.Analyze(unit), CompilationMode.Normal);
        Exception? failure = null;
        try {
            Interpreter.Execute(program, _ => { });
        }
        catch (Exception ex) {
            failure = ex;
        }
        await Assert.That(failure).IsNull();
    }

    [Test]
    public async Task DepthRefusal_UnwindFinally_CanSpendMoreThanOldHeadroom_AndRestoresLimit() {
        var chainCompletions = 0;
        Action<VmState>? chain = null;
        chain = state => {
            var remaining = state.Stack.RawSlots[state.FramePos];
            if (remaining > 0)
                VmCall.Invoke(state, chain!, remaining - 1);
            else
                chainCompletions++;
        };
        var entered = 0;
        Action<VmState>? down = null;
        down = state => {
            entered++;
            try {
                VmCall.Invoke(state, down!, 0L);
            }
            finally {
                // 18 slots deep: beyond the old 16-slot headroom, inside the unwind reserve.
                VmCall.Invoke(state, chain!, 5L);
            }
        };
        using var vmState = new VmState(new VmProgram(down, 0), 256);
        var normalLimit = vmState.Stack.Limit;

        Exception? failure = null;
        try {
            CSharpInterpreter.Execute(vmState);
        }
        catch (VmStackOverflowException ex) {
            failure = ex;
        }

        await Assert.That(failure).IsTypeOf<VmStackOverflowException>();
        await Assert.That(entered).IsGreaterThan(0);
        await Assert.That(chainCompletions).IsEqualTo(entered);
        await Assert.That(vmState.Stack.StackPointer).IsEqualTo(0);
        await Assert.That(vmState.Stack.Limit).IsEqualTo(normalLimit);
    }

    private static Exception? RunOnHugeStack(VmProgram program, int mode) {
        Exception? failure = null;
        var thread = new Thread(() => {
            try {
                using var state = new VmState(program, 4_000);
                if (mode == 1) {
                    using var capture = VmTraceCapture.Start();
                    Interpreter.Execute(state);
                }
                else {
                    if (mode == 2)
                        state.DebugHook = (_, _, _) => { };
                    Interpreter.Execute(state);
                }
            }
            catch (Exception ex) {
                failure = ex;
            }
        }, 256 * 1024 * 1024);
        thread.Start();
        thread.Join();
        return failure;
    }

    private static Exception? RunOnSmallStack(VmProgram program, bool traced) {
        Exception? failure = null;
        var thread = new Thread(() => {
            try {
                using var state = new VmState(program, 4_000_000);
                if (traced) {
                    using var capture = VmTraceCapture.Start();
                    Interpreter.Execute(state);
                }
                else {
                    Interpreter.Execute(state);
                }
            }
            catch (Exception ex) {
                failure = ex;
            }
        }, 1024 * 1024);
        thread.Start();
        thread.Join();
        return failure;
    }
}