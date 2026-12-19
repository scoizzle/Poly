using System.Diagnostics;

using Poly.AbstractSyntax;
using Poly.Extensions.CSharp;
using Poly.Interpretation;
using Poly.Interpretation.Vm;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Interpretation;

public class VmTracerTests {
    private static VmProgram Compile(string source, CompilationMode mode = CompilationMode.Normal) {
        var unit = CSharpLanguage.Read(source);
        return CSharpInterpreter.Compile(unit.TopLevelStatements![0], CSharpInterpreter.Analyze(unit), mode);
    }

    private static VmProgram CompileBlock(Node block, CompilationMode mode = CompilationMode.Normal) =>
        CSharpInterpreter.Compile(block, CSharpInterpreter.Analyze(block), mode);

    private const string CallProgram = """
        class P {
            P() { }
            long Add(long a, long b) { return a + b; }
        }
        {
            var x = 40;
            var p = new P();
            var y = p.Add(x, 2);
            y;
        }
        """;

    private const string ThrowingProgram = """
        class P {
            P() { }
            long Boom() { throw new InvalidOperationException("bad"); }
        }
        {
            var p = new P();
            p.Boom();
        }
        """;

    [Test]
    public async Task Trace_MethodCall_ProducesRootCallAndStatementEventsWithLocals() {
        var program = Compile(CallProgram);
        using var capture = VmTraceCapture.Start();
        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.RawValue).IsEqualTo(42L);
        var root = capture.Activities.Single();
        await Assert.That(root.Name).IsEqualTo("vm.run");
        await Assert.That(root.Source).IsEqualTo(VmTracer.Source.Name);
        await Assert.That(root.Status).IsEqualTo(ActivityStatusCode.Unset);

        var call = root.Children.Single(child => child.Name == "vm.call");
        await Assert.That(call.Tag("method")).IsEqualTo("Add");
        await Assert.That(call.Tag("arg.a")).IsEqualTo("40");
        await Assert.That(call.Tag("arg.b")).IsEqualTo("2");

        var statements = root.Events.Where(evt => evt.Name == "statement").ToList();
        await Assert.That(statements).IsNotEmpty();
        await Assert.That(statements.Any(evt => Equals(evt.Tag("node.kind"), "Block"))).IsTrue();
        await Assert.That(statements.Any(evt =>
            Equals(evt.Tag("node.kind"), "Assignment")
            && Equals(evt.Tag("local.x"), "40"))).IsTrue()
            .Because(capture.Dump());
        await Assert.That(call.Events.Any(evt => evt.Name == "statement")).IsTrue();
    }

    [Test]
    public async Task Trace_LambdaCall_ProducesCallActivityWithArguments() {
        var x = new Variable("x");
        var fn = new Variable("fn");
        var p = new Parameter("p", TypeReference.To<long>());
        var lambda = new Lambda([p], new Add(p, new Constant(1L)));
        var program = CompileBlock(new Block([
            new Assignment(x, new Constant(41L)),
            new Assignment(fn, lambda),
            new Invoke(fn, x),
        ], [x, fn]));
        using var capture = VmTraceCapture.Start();
        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.RawValue).IsEqualTo(42L);
        var root = capture.Activities.Single();
        var call = root.Children.SingleOrDefault(child => child.Name == "vm.call")
            ?? throw new InvalidOperationException(capture.Dump());
        await Assert.That(call.Tag("method")).IsEqualTo("<lambda>");
        await Assert.That(call.Tag("arg.p")).IsEqualTo("41");
        await Assert.That(call.Status).IsEqualTo(ActivityStatusCode.Unset);
    }

    [Test]
    public async Task Trace_StatementNode_WithPositionalNodeId_TagsSourcePosition() {
        var x = new Variable("x");
        var assignment = new Assignment(x, new Constant(1L)) {
            Id = NodeId.FromPosition(3, 5),
        };
        var program = CompileBlock(new Block([assignment, x], [x]));
        using var capture = VmTraceCapture.Start();
        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.RawValue).IsEqualTo(1L);
        var eventWithPosition = capture.All
            .SelectMany(activity => activity.Events)
            .Single(evt => Equals(evt.Tag("source.position"), "3:5"));
        await Assert.That(eventWithPosition.Name).IsEqualTo("statement");
        await Assert.That(eventWithPosition.Tag("node.kind")).IsEqualTo("Assignment");
    }

    [Test]
    public async Task Trace_ExceptionInCall_MarksErrorAddsExceptionEventAndPropagatesUnchanged() {
        var program = Compile(ThrowingProgram);
        Exception? caught;
        using (var capture = VmTraceCapture.Start()) {
            caught = null;
            try {
                using var exec = CSharpInterpreter.Execute(program);
            }
            catch (Exception ex) {
                caught = ex;
            }

            await Assert.That(caught).IsNotNull();
            await Assert.That(caught).IsTypeOf<InvalidOperationException>();
            var root = capture.Activities.Single();
            await Assert.That(root.Status).IsEqualTo(ActivityStatusCode.Error);
            var rootException = root.Events.Single(evt => evt.Name == "exception");
            await Assert.That(rootException.Tag("exception.type")).IsEqualTo(typeof(InvalidOperationException).FullName);
            await Assert.That(rootException.Tag("exception.message")).IsEqualTo(caught!.Message);

            var call = root.Children.Single(child => child.Name == "vm.call");
            await Assert.That(call.Tag("method")).IsEqualTo("Boom");
            await Assert.That(call.Status).IsEqualTo(ActivityStatusCode.Error);
            var callException = call.Events.Single(evt => evt.Name == "exception");
            await Assert.That(callException.Tag("exception.type")).IsEqualTo(typeof(InvalidOperationException).FullName);
            await Assert.That(callException.Tag("exception.message")).IsEqualTo(caught.Message);
        }

        Exception? untraced;
        try {
            using var exec = CSharpInterpreter.Execute(program);
            untraced = null;
        }
        catch (Exception ex) {
            untraced = ex;
        }
        await Assert.That(untraced).IsNotNull();
        await Assert.That(untraced!.GetType()).IsEqualTo(caught!.GetType());
        await Assert.That(untraced.Message).IsEqualTo(caught.Message);
    }

    [Test]
    public async Task Trace_NoListener_LeavesNoActivityCurrentAndResultUnchanged() {
        var program = Compile(CallProgram);
        var seenActivities = new List<string>();
        var result = 0L;
        using (var exec = CSharpInterpreter.Execute(program, state =>
            state.DebugHook = (_, _, _) => {
                if (Activity.Current is { } current)
                    seenActivities.Add(current.Source.Name + ":" + current.OperationName);
            })) {
            result = exec.RawValue;
        }

        await Assert.That(result).IsEqualTo(42L);
        await Assert.That(seenActivities.Where(a => a.StartsWith(VmTracer.Source.Name, StringComparison.Ordinal))).IsEmpty()
            .Because(string.Join(", ", seenActivities));
    }

    [Test]
    public async Task Trace_NoDebug_EmitsNoActivitiesEvenWithListener() {
        var program = Compile(CallProgram, CompilationMode.NoDebug);
        using var capture = VmTraceCapture.Start();
        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.RawValue).IsEqualTo(42L);
        await Assert.That(capture.Activities).IsEmpty();
        await Assert.That(capture.All).IsEmpty();
    }

    [Test]
    public async Task Trace_DebugHookAndTracer_CoexistOnSameRun() {
        var program = Compile(CallProgram);
        var seen = new List<string>();
        using var capture = VmTraceCapture.Start();
        long result;
        using (var exec = CSharpInterpreter.Execute(program,
            state => state.DebugHook = (node, _, _) => seen.Add(node.GetType().Name))) {
            result = exec.RawValue;
        }

        await Assert.That(result).IsEqualTo(42L);
        await Assert.That(seen).Contains("Block");
        await Assert.That(seen).Contains("Assignment");
        var root = capture.Activities.Single();
        await Assert.That(root.Events.Any(evt => evt.Name == "statement")).IsTrue();
        await Assert.That(root.Children.Any(child => child.Name == "vm.call")).IsTrue();
    }

    [Test]
    public async Task Trace_DebugHookSelfAssign_DuringTracedRun_DoesNotDuplicateTraceOrMutateHook() {
        var program = Compile(CallProgram);
        using var capture = VmTraceCapture.Start();
        Action<Node, ReadOnlySpan<long>, VmManagedObjectHeap>? handler = null;
        var hookCalls = 0;
        long result;
        using (var exec = CSharpInterpreter.Execute(program, state => {
            handler = (_, _, _) => {
                hookCalls++;
                state.DebugHook = state.DebugHook;
            };
            state.DebugHook = handler;
        })) {
            result = exec.RawValue;
            await Assert.That(exec.State.DebugHook).IsSameReferenceAs(handler);
        }

        await Assert.That(result).IsEqualTo(42L);
        await Assert.That(hookCalls).IsGreaterThan(0);
        var root = capture.Activities.Single();
        var statementEvents = root.Events.Count(evt => evt.Name == "statement");
        await Assert.That(statementEvents).IsEqualTo(5);
    }

    [Test]
    public async Task TryCompile_ZeroParameterRoot_WithDebugHook_KeepsTryFinallyReturnValue() {
        var x = new Variable("x");
        var body = new Block([
            new TryCatchFinally(
                new Block([new Return(new Constant(7L))]),
                CatchClauses: null,
                FinallyBlock: new Block([new Assignment(x, new Constant(9L))])),
        ], [x]);
        var compiled = Interpreter.TryCompile(
            body, [], CSharpTypeSystem.Shared, setup: null, rootParameters: [], new VmStaticScope());
        var program = compiled switch {
            VmProgram emitted => emitted,
            _ => throw new InvalidOperationException("the program did not compile"),
        };
        using var exec = CSharpInterpreter.Execute(program, state => state.DebugHook = (_, _, _) => { });

        await Assert.That(exec.RawValue).IsEqualTo(7L);
    }

    [Test]
    public async Task TryCompile_EmptyRootParameters_ParksStackPointerPastRootFrameSlots() {
        var x = new Variable("x");
        var fn = new Variable("fn");
        var p = new Parameter("p", TypeReference.To<long>());
        var lambda = new Lambda([p], new Add(p, new Constant(1L)));
        var inner = new Block([
            new Assignment(x, new Constant(41L)),
            new Assignment(fn, lambda),
            new Invoke(fn, x),
        ], [x, fn]);
        var marker = new Constant(7L);
        var body = new Block([inner, marker]);
        var compiled = Interpreter.TryCompile(
            body, [], CSharpTypeSystem.Shared, setup: null, rootParameters: [], new VmStaticScope());
        var program = compiled switch {
            VmProgram emitted => emitted,
            _ => throw new InvalidOperationException("the program did not compile"),
        };
        long slotZero = 0;
        long seeded = 0;
        var sawMarker = false;
        using var exec = CSharpInterpreter.Execute(program, state => {
            state.SetArgs(new object());
            seeded = state.Stack.RawSlots[0];
            state.DebugHook = (node, locals, _) => {
                if (ReferenceEquals(node, marker)) {
                    sawMarker = true;
                    slotZero = locals.Length > 0 ? locals[0] : 0;
                }
            };
        });

        await Assert.That(exec.RawValue).IsEqualTo(7L);
        await Assert.That(sawMarker).IsTrue();
        await Assert.That(seeded).IsNotEqualTo(0L);
        await Assert.That(slotZero).IsEqualTo(seeded);
    }

    [Test]
    public async Task Trace_VmDebuggerAndTracer_CoexistOnSameRun() {
        var program = Compile(CallProgram);
        using var capture = VmTraceCapture.Start();
        using var dbg = new VmDebugger(program);
        var first = dbg.Start();
        await Assert.That(first.Node).IsNotNull();
        var done = dbg.Continue();

        await Assert.That(done.IsCompleted).IsTrue();
        await Assert.That(done.Fault).IsNull();
        var root = capture.Activities.Single();
        await Assert.That(root.Name).IsEqualTo("vm.run");
        await Assert.That(root.Events.Any(evt => evt.Name == "statement")).IsTrue();
        await Assert.That(root.Children.Any(child => child.Name == "vm.call")).IsTrue();
    }
}