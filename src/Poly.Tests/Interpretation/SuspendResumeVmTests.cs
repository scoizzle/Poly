using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation.Vm;
using Poly.Extensions.CSharp;

namespace Poly.Tests.Interpretation;

/// <summary>F3: SuspendNode + ExecutionResult.Resume / Resuming PC dispatch.</summary>
public class SuspendResumeVmTests {
    [Test]
    public async Task Resume_WhenNotSuspended_Throws() {
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Constant(1L)));
        await Assert.That(exec.IsSuspended).IsFalse();
        await Assert.That(() => { using var _ = exec.Resume(); })
            .Throws<InvalidOperationException>()
            .WithMessageContaining("not suspended");
    }

    [Test]
    public async Task Suspend_ThenResume_FallsThroughToLaterStatements() {
        var x = new Variable("x");
        var node = new Block([
            new Assignment(x, new Constant(1L)),
            new SuspendNode(new Constant(0L), "mid"),
            new Assignment(x, new Constant(2L)),
            x
        ], [x]);
        var program = CSharpInterpreter.Compile(node);
        using var exec = CSharpInterpreter.Execute(program);
        await Assert.That(exec.IsSuspended).IsTrue();
        await Assert.That(exec.State.Status).IsEqualTo(InterpreterStatus.Suspended);
        using var resumed = exec.Resume();
        await Assert.That(resumed.IsSuspended).IsFalse();
        await Assert.That(resumed.Result.GetValue<long>()).IsEqualTo(2L);
    }

    [Test]
    public async Task SuspendInFunctionBody_IsACompileRejection() {
        var typeDef = new TypeDefinitionNode(
            "Widget",
            "Sample",
            Methods: [
                new MethodDefinitionNode(
                    "Tick",
                    TypeReference.To(typeof(long)),
                    Body: new Block([
                        new SuspendNode(new Constant(0L), "mid"),
                        new Constant(7L)
                    ]))
            ]);
        var analyzer = new TypeDefinitionNodeAnalyzer();
        var ctx = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        analyzer.Analyze(ctx, typeDef);
        var invoke = new Invoke(
            new Member(new Parameter("entity", new TypeReference("Sample.Widget")), "Tick"));

        await Assert.That(() => CSharpInterpreter.Compile(invoke, ctx.Declarations()))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("SuspendNode");
    }

    [Test]
    public async Task SuspendInLambda_IsACompileRejection() {
        var declaration = new Variable("fn");
        var x = new Parameter("x", TypeReference.To<long>());
        var node = new Block([
            new Assignment(declaration, new Lambda([x], new Block([
                new SuspendNode(new Constant(0L), "mid"),
                x
            ]))),
            new Invoke(new Variable("fn"), new Constant(6L))
        ], [declaration]);

        await Assert.That(() => CSharpInterpreter.Compile(node))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("SuspendNode");
    }

    [Test]
    public async Task Suspend_InsideSetArgsBody_ResumesAndReturnsParameter() {
        var x = new Parameter("x", TypeReference.To<long>());
        var body = new Invoke(new Lambda([x], new Block([
            new SuspendNode(new Constant(0L), "mid"),
            x
        ])));
        var program = CSharpInterpreter.Compile(body);
        using var exec = CSharpInterpreter.Execute(program, s => s.SetArgs(42L));
        await Assert.That(exec.IsSuspended).IsTrue();
        using var resumed = exec.Resume();
        await Assert.That(resumed.Result.GetValue<long>()).IsEqualTo(42L);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RootParamCaptured_ReadAfterResume(bool capture) {
        var p = new Parameter("p", TypeReference.To<long>());
        var g = new Variable("g");
        var stmts = new List<Node>();
        if (capture)
            stmts.Add(new Assignment(g, new Lambda([], p)));
        stmts.Add(new SuspendNode(new Constant(0L), "mid"));
        stmts.Add(p);
        var body = new Block(stmts, capture ? [g] : []);
        var analysis = CSharpInterpreter.Analyze(body);
        var program = Interpreter.Compile(body, analysis, [p], CompilationMode.Normal);
        using var exec = CSharpInterpreter.Execute(program, s => s.SetArgs(null, 7L));
        using var r = exec.Resume();
        await Assert.That(r.Result.GetValue<long>()).IsEqualTo(7L);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ResumeWithArgs_CapturedAgreesWithUncaptured(bool capture) {
        var p = new Parameter("p", TypeReference.To<long>());
        var g = new Variable("g");
        var s = new List<Node>();
        if (capture) s.Add(new Assignment(g, new Lambda([], p)));
        s.Add(new SuspendNode(new Constant(0L), "mid"));
        s.Add(p);
        var body = new Block(s, [g]);
        var program = Interpreter.Compile(body, CSharpInterpreter.Analyze(body), [p], CompilationMode.Normal);
        using var exec = CSharpInterpreter.Execute(program, st => st.SetArgs(null, 7L));
        using var r = exec.Resume(null, 8L);
        await Assert.That(r.Result.GetValue<long>()).IsEqualTo(8L);
    }

    [Test]
    public async Task ResumeWithArgs_ClosureCreatedBeforeSuspend_SharesNewValue() {
        var p = new Parameter("p", TypeReference.To<long>());
        var g = new Variable("g");
        var body = new Block([
            new Assignment(g, new Lambda([], p)),
            new SuspendNode(new Constant(0L), "mid"),
            new Add(p, new Invoke(g))
        ], [g]);
        var program = Interpreter.Compile(body, CSharpInterpreter.Analyze(body), [p], CompilationMode.Normal);
        using var exec = CSharpInterpreter.Execute(program, st => st.SetArgs(null, 7L));
        using var r = exec.Resume(null, 8L);
        await Assert.That(r.Result.GetValue<long>()).IsEqualTo(16L);
    }
}