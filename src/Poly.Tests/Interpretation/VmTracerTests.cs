using System.Diagnostics;
using System.Text;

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

    /// <summary>Executes with per-state raw value tracing opted in; default tracing is structure-only.</summary>
    private static ExecutionResult ExecuteWithValues(VmProgram program, Action<VmState>? configure = null) =>
        CSharpInterpreter.Execute(program, state => {
            state.TraceOptions = new VmTraceOptions { IncludeValues = true };
            configure?.Invoke(state);
        });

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

    private const string FactProgram = """
        class M {
            M() { }
            long Fact(long n) {
                if (n <= 1) { return 1; }
                return n * this.Fact(n - 1);
            }
        }
        {
            var m = new M();
            m.Fact(4);
        }
        """;

    private const string SafeProgram = """
        class P {
            P() { }
            long Boom() { throw new InvalidOperationException("bad"); }
            long Safe() {
                long x = 0;
                try {
                    this.Boom();
                }
                catch (InvalidOperationException) {
                    x = 7;
                }
                finally {
                    x = x + 1;
                }
                return x;
            }
            long Outer() { return this.Safe(); }
        }
        {
            var p = new P();
            p.Outer();
        }
        """;

    private const string VoidCallProgram = """
        class P {
            long total;
            P() { }
            void Note(long v) { this.total = v; }
        }
        {
            var p = new P();
            p.Note(5);
            5;
        }
        """;

    /// <summary>The 1-based line and column of <paramref name="statement"/>'s first character in
    /// the text the reader reads.</summary>
    private static string PositionOf(string source, string statement) {
        var lines = source.Split('\n');
        for (var i = 0; i < lines.Length; i++) {
            var column = lines[i].IndexOf(statement, StringComparison.Ordinal);
            if (column >= 0)
                return $"{i + 1}:{column + 1}";
        }
        throw new InvalidOperationException($"'{statement}' is not in the source.");
    }

    private static IReadOnlyList<TracedEvent> Statements(TracedActivity activity) =>
        [.. activity.Events.Where(evt => evt.Name == "statement")];

    private static string Joined(IEnumerable<TracedEvent> events, string tag) =>
        string.Join(",", events.Select(evt => evt.Tag(tag)));

    [Test]
    public async Task Trace_MethodCall_ProducesRootCallAndStatementEventsWithLocals() {
        var program = Compile(CallProgram);
        using var capture = VmTraceCapture.Start();
        using var exec = ExecuteWithValues(program);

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
        using var exec = ExecuteWithValues(program);

        await Assert.That(exec.RawValue).IsEqualTo(42L);
        var root = capture.Activities.Single();
        var call = root.Children.SingleOrDefault(child => child.Name == "vm.call")
            ?? throw new InvalidOperationException(capture.Dump());
        await Assert.That(call.Tag("method")).IsEqualTo("<lambda>");
        await Assert.That(call.Tag("arg.p")).IsEqualTo("41");
        await Assert.That(call.Tag("return")).IsEqualTo("42");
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
                using var exec = ExecuteWithValues(program);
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
    [NotInParallel]
    public async Task Source_WithoutListener_HasNoHostListeners() {
        await Assert.That(VmTracer.Source.HasListeners()).IsFalse();
    }

    [Test]
    [NotInParallel]
    public async Task PlainHostListener_WithoutTestHelper_SeesRunCallAndStatementEvents() {
        var activityNames = new List<string>();
        var eventNames = new List<string>();
        var captured = new List<Activity>();
        using var listener = new ActivityListener {
            ShouldListenTo = source => source.Name == VmTracer.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity => {
                activityNames.Add(activity.OperationName);
                captured.Add(activity);
            },
            ActivityStopped = activity => {
                foreach (var evt in activity.Events)
                    eventNames.Add(activity.OperationName + ":" + evt.Name);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var program = Compile(CallProgram);
        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.RawValue).IsEqualTo(42L);
        await Assert.That(activityNames).Contains("vm.run");
        await Assert.That(activityNames).Contains("vm.call");
        await Assert.That(eventNames.Any(name => name.EndsWith(":statement", StringComparison.Ordinal))).IsTrue();
        var dump = DumpHostActivities(captured);
        await Assert.That(dump).Contains("event statement");
    }

    private static string DumpHostActivities(IReadOnlyList<Activity> captured) {
        var bySpan = captured.ToDictionary(a => a.SpanId.ToString(), StringComparer.Ordinal);
        var children = new Dictionary<string, List<Activity>>(StringComparer.Ordinal);
        var roots = new List<Activity>();
        foreach (var activity in captured) {
            var parent = activity.Parent;
            if (parent is not null && bySpan.ContainsKey(parent.SpanId.ToString()))
                (children.TryGetValue(parent.SpanId.ToString(), out var list)
                    ? list
                    : children[parent.SpanId.ToString()] = []).Add(activity);
            else if (parent is not null && parent.Source == VmTracer.Source && bySpan.Count > 0)
                (children.TryGetValue(bySpan.Keys.First(), out var list)
                    ? list
                    : children[bySpan.Keys.First()] = []).Add(activity);
            else
                roots.Add(activity);
        }
        var text = new StringBuilder();
        void Append(Activity activity, int depth) {
            var indent = new string(' ', depth * 2);
            text.AppendLine($"{indent}{activity.OperationName} [{activity.Status}]");
            foreach (var tag in activity.TagObjects)
                text.AppendLine($"{indent}  tag {tag.Key} = {tag.Value}");
            foreach (var evt in activity.Events) {
                text.AppendLine($"{indent}  event {evt.Name}");
                foreach (var tag in evt.Tags)
                    text.AppendLine($"{indent}    tag {tag.Key} = {tag.Value}");
            }
            if (children.TryGetValue(activity.SpanId.ToString(), out var list))
                foreach (var child in list)
                    Append(child, depth + 1);
        }
        foreach (var root in roots)
            Append(root, 0);
        return text.ToString();
    }

    [Test]
    [NotInParallel]
    public async Task PropagationDataListener_DoesNotEnableTracing() {
        var eventNames = new List<string>();
        var current = new AsyncLocal<bool> { Value = true };
        using var listener = new ActivityListener {
            ShouldListenTo = source => source.Name == VmTracer.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                current.Value ? ActivitySamplingResult.PropagationData : ActivitySamplingResult.None,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) =>
                current.Value ? ActivitySamplingResult.PropagationData : ActivitySamplingResult.None,
            ActivityStarted = activity => {
                if (!current.Value)
                    return;
                foreach (var evt in activity.Events)
                    eventNames.Add(evt.Name);
            },
            ActivityStopped = activity => {
                if (!current.Value)
                    return;
                foreach (var evt in activity.Events)
                    eventNames.Add(evt.Name);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var program = Compile(CallProgram);
        VmState? state = null;
        using var exec = CSharpInterpreter.Execute(program, s => state = s);

        await Assert.That(exec.RawValue).IsEqualTo(42L);
        await Assert.That(state!.TraceActive).IsFalse();
        await Assert.That(eventNames).IsEmpty();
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

    [Test]
    public async Task Trace_ReadProgram_StatementEventsCarryTheirSourcePosition() {
        var program = Compile(CallProgram);
        using var capture = VmTraceCapture.Start();
        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.RawValue).IsEqualTo(42L);
        var root = capture.Activities.Single();
        var assignments = Statements(root).Where(evt => Equals(evt.Tag("node.kind"), "Assignment")).ToList();
        await Assert.That(Joined(assignments, "source.position")).IsEqualTo(string.Join(",",
            PositionOf(CallProgram, "var x = 40;"),
            PositionOf(CallProgram, "var p = new P();"),
            PositionOf(CallProgram, "var y = p.Add(x, 2);"))).Because(capture.Dump());
        var call = root.Children.Single(child => child.Name == "vm.call");
        var returnStatement = Statements(call).Single(evt => Equals(evt.Tag("node.kind"), "Return"));
        await Assert.That(returnStatement.Tag("source.position")).IsEqualTo(PositionOf(CallProgram, "return a + b;"));
    }

    [Test]
    public async Task Trace_RecursiveCall_EachFrameDecodesItsOwnLocalsAndTagsItsReturn() {
        var program = Compile(FactProgram);
        using var capture = VmTraceCapture.Start();
        using var exec = ExecuteWithValues(program);

        await Assert.That(exec.RawValue).IsEqualTo(24L);
        var calls = capture.All.Where(activity => Equals(activity.Tag("method"), "Fact")).ToList();
        await Assert.That(string.Join(",", calls.Select(call => call.Tag("arg.n")))).IsEqualTo("4,3,2,1")
            .Because(capture.Dump());
        await Assert.That(string.Join(",", calls.Select(call => call.Tag("return")))).IsEqualTo("24,6,2,1")
            .Because(capture.Dump());
        foreach (var call in calls) {
            var statements = Statements(call);
            await Assert.That(statements).IsNotEmpty();
            await Assert.That(statements.All(evt => Equals(evt.Tag("local.n"), call.Tag("arg.n")))).IsTrue()
                .Because(capture.Dump());
        }
    }

    [Test]
    public async Task Trace_TryCatchFinallyInCall_DecodesCalleeLocalsAndReturn() {
        var program = Compile(SafeProgram);
        using var capture = VmTraceCapture.Start();
        using var exec = ExecuteWithValues(program);

        await Assert.That(exec.RawValue).IsEqualTo(8L);
        var safe = capture.All.Single(activity => Equals(activity.Tag("method"), "Safe"));
        await Assert.That(safe.Tag("return")).IsEqualTo("8");
        var assignments = Statements(safe).Where(evt => Equals(evt.Tag("node.kind"), "Assignment")).ToList();
        await Assert.That(Joined(assignments, "source.position")).IsEqualTo(string.Join(",",
            PositionOf(SafeProgram, "long x = 0;"),
            PositionOf(SafeProgram, "x = 7;"),
            PositionOf(SafeProgram, "x = x + 1;"))).Because(capture.Dump());
        // Each event is taken before its statement runs: 0 before x = 7, 7 before x = x + 1.
        await Assert.That(Joined(assignments.Skip(1), "local.x")).IsEqualTo("0,7").Because(capture.Dump());
        var returnStatement = Statements(safe).Single(evt => Equals(evt.Tag("node.kind"), "Return"));
        await Assert.That(returnStatement.Tag("local.x")).IsEqualTo("8");
        var outer = capture.All.Single(activity => Equals(activity.Tag("method"), "Outer"));
        await Assert.That(outer.Tag("return")).IsEqualTo("8");
    }

    [Test]
    public async Task Trace_VoidCall_HasNoReturnTag() {
        var program = Compile(VoidCallProgram);
        using var capture = VmTraceCapture.Start();
        using var exec = ExecuteWithValues(program);

        await Assert.That(exec.RawValue).IsEqualTo(5L);
        var note = capture.All.Single(activity => Equals(activity.Tag("method"), "Note"));
        await Assert.That(note.Tag("arg.v")).IsEqualTo("5");
        await Assert.That(note.Tags.Any(tag => tag.Key == "return")).IsFalse().Because(capture.Dump());
        await Assert.That(Statements(note).Any(evt => Equals(evt.Tag("local.v"), "5"))).IsTrue().Because(capture.Dump());
    }

    [Test]
    public async Task Dump_ChildCall_PrintsWhereItRanAmongTheParentsEvents() {
        var program = Compile(SafeProgram);
        using var capture = VmTraceCapture.Start();
        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.RawValue).IsEqualTo(8L);
        var lines = capture.Dump().Split('\n').Select(line => line.Trim()).ToList();
        var safeStart = lines.IndexOf("tag method = Safe");
        var invoke = lines.FindIndex(safeStart, line => line == "tag node.kind = Invoke");
        var boom = lines.FindIndex(safeStart, line => line == "tag method = Boom");
        var exception = lines.FindIndex(boom, line => line == "event exception");
        var catchAssignment = lines.FindIndex(safeStart, line => line == $"tag source.position = {PositionOf(SafeProgram, "x = 7;")}");
        var safeReturn = lines.FindIndex(safeStart, line => line == "tag node.kind = Return");

        await Assert.That(safeStart).IsGreaterThanOrEqualTo(0).Because(capture.Dump());
        await Assert.That(invoke).IsGreaterThan(safeStart).Because(capture.Dump());
        await Assert.That(boom).IsGreaterThan(invoke).Because(capture.Dump());
        await Assert.That(exception).IsGreaterThan(boom).Because(capture.Dump());
        await Assert.That(catchAssignment).IsGreaterThan(exception).Because(capture.Dump());
        await Assert.That(safeReturn).IsGreaterThan(catchAssignment).Because(capture.Dump());
    }

    [Test]
    public async Task Trace_ReadProgram_BlockStatementsCarryTheirOpeningBracePosition() {
        const string source = "{\n    long a = 1;\n    { a = a + 1; }\n    a;\n}";
        var program = Compile(source);
        using var capture = VmTraceCapture.Start();
        using var exec = CSharpInterpreter.Execute(program);

        await Assert.That(exec.RawValue).IsEqualTo(2L);
        var blocks = Statements(capture.Activities.Single()).Where(evt => Equals(evt.Tag("node.kind"), "Block"));
        await Assert.That(Joined(blocks, "source.position")).IsEqualTo("1:1,3:5").Because(capture.Dump());
    }

    private const string SecretProgram = """
        class P {
            P() { }
            void Leak(long secretArg) {
                var secretLocal = secretArg;
                throw new InvalidOperationException("CUSTOMER-SECRET");
            }
        }
        {
            var p = new P();
            p.Leak(987654321);
        }
        """;

    [Test]
    public async Task Trace_Default_StructureOnlyRedactsValuesMessagesAndStatusDescription() {
        const string secret = "CUSTOMER-SECRET";
        const string valueSentinel = "987654321";
        var program = Compile(SecretProgram);
        Exception? caught = null;
        using var capture = VmTraceCapture.Start();
        try {
            using var exec = CSharpInterpreter.Execute(program);
        }
        catch (Exception ex) {
            caught = ex;
        }

        await Assert.That(caught).IsTypeOf<InvalidOperationException>();
        var all = capture.All;
        await Assert.That(capture.Dump()).DoesNotContain(secret);
        await Assert.That(capture.Dump()).DoesNotContain(valueSentinel);
        await Assert.That(all.SelectMany(activity => activity.Tags)
                .Any(tag => tag.Key.StartsWith("local.", StringComparison.Ordinal)
                    || tag.Key.StartsWith("arg.", StringComparison.Ordinal)
                    || tag.Key == "return")).IsFalse()
            .Because(capture.Dump());
        await Assert.That(all.SelectMany(activity => activity.Events).SelectMany(evt => evt.Tags)
                .Any(tag => tag.Key == "exception.message")).IsFalse().Because(capture.Dump());
        await Assert.That(all.All(activity => string.IsNullOrEmpty(activity.StatusDescription))).IsTrue()
            .Because(capture.Dump());

        var root = all.Single(activity => activity.Name == "vm.run");
        await Assert.That(root.Status).IsEqualTo(ActivityStatusCode.Error);
        var exception = root.Events.Single(evt => evt.Name == "exception");
        await Assert.That(exception.Tag("exception.type")).IsEqualTo(typeof(InvalidOperationException).FullName);
        var call = all.Single(activity => activity.Name == "vm.call");
        await Assert.That(call.Tag("method")).IsEqualTo("Leak");
        await Assert.That(call.Status).IsEqualTo(ActivityStatusCode.Error);
        var statement = all.SelectMany(activity => activity.Events).First(evt => evt.Name == "statement");
        await Assert.That(statement.Tag("node.kind")).IsNotNull();
        await Assert.That(statement.Tag("node.id")).IsNotNull();
    }

    [Test]
    public async Task Trace_IncludeValues_OptIn_ShowsRawArgumentsLocalsReturnAndExceptionMessage() {
        const string secret = "CUSTOMER-SECRET";
        const string valueSentinel = "987654321";
        var program = Compile(SecretProgram);
        Exception? caught = null;
        using var capture = VmTraceCapture.Start();
        try {
            using var exec = ExecuteWithValues(program);
        }
        catch (Exception ex) {
            caught = ex;
        }

        await Assert.That(caught).IsTypeOf<InvalidOperationException>();
        var root = capture.All.Single(activity => activity.Name == "vm.run");
        await Assert.That(root.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(root.StatusDescription).IsEqualTo(secret);
        var exception = root.Events.Single(evt => evt.Name == "exception");
        await Assert.That(exception.Tag("exception.message")).IsEqualTo(secret);
        var call = capture.All.Single(activity => activity.Name == "vm.call");
        await Assert.That(call.Tag("arg.secretArg")).IsEqualTo(valueSentinel);
        var statements = capture.All.SelectMany(activity => activity.Events)
            .Where(evt => evt.Name == "statement").ToList();
        await Assert.That(statements.Any(evt => Equals(evt.Tag("local.secretLocal"), valueSentinel))).IsTrue()
            .Because(capture.Dump());
    }
}
