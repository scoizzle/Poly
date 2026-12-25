using Poly.Interpretation;

namespace Poly.Tests.Interpretation;

public class CatchFilterVmTests {
    private static Node TryWithFilter(Node filter, Variable caught, long value) =>
        new Block([
            new Assignment(caught, new Constant(0L)),
            new TryCatchFinally(
                new ThrowStatement(new New(TypeReference.To(typeof(InvalidOperationException)))),
                CatchClauses: [
                    new CatchClause(
                        TypeReference.To(typeof(InvalidOperationException)),
                        null,
                        new Assignment(caught, new Constant(value)))
                    {
                        Filter = filter,
                    }
                ]),
            caught
        ], [caught]);

    [Test]
    public async Task CatchFilter_True_Catches() {
        var caught = new Variable("caught");
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(
            TryWithFilter(new Constant(1L), caught, 11L)));
        await Assert.That(exec.Result.GetValue<long>()).IsEqualTo(11L);
    }

    [Test]
    public async Task CatchFilter_ReadsOuterCondition() {
        var flag = new Variable("flag");
        var caught = new Variable("caught");
        var node = new Block([
            new Assignment(flag, new Constant(1L)),
            new Assignment(caught, new Constant(0L)),
            new TryCatchFinally(
                new ThrowStatement(new New(TypeReference.To(typeof(InvalidOperationException)))),
                CatchClauses: [
                    new CatchClause(
                        TypeReference.To(typeof(InvalidOperationException)),
                        null,
                        new Assignment(caught, new Constant(17L)))
                    {
                        Filter = new Equal(flag, new Constant(1L)),
                    }
                ]),
            caught
        ], [flag, caught]);
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));
        await Assert.That(exec.Result.GetValue<long>()).IsEqualTo(17L);
    }

    [Test]
    public async Task CatchFilter_False_LeavesExceptionUncaught() {
        var caught = new Variable("caught");
        var program = CSharpInterpreter.Compile(TryWithFilter(new Constant(0L), caught, 11L));
        await Assert.That(() => {
            using var exec = CSharpInterpreter.Execute(program);
        }).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task AlsoCatches_SecondExceptionType_CatchesSameBody() {
        var caught = new Variable("caught");
        var clause = new CatchClause(
            TypeReference.To(typeof(ArgumentException)),
            null,
            new Assignment(caught, new Constant(23L))) {
            AlsoCatches = [TypeReference.To(typeof(InvalidOperationException))],
        };
        var node = new Block([
            new Assignment(caught, new Constant(0L)),
            new TryCatchFinally(
                new ThrowStatement(new New(TypeReference.To(typeof(InvalidOperationException)))),
                CatchClauses: [clause]),
            caught
        ], [caught]);
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));
        await Assert.That(exec.Result.GetValue<long>()).IsEqualTo(23L);
    }

    [Test]
    public async Task AlsoCatches_MatchesPrimaryAndSecondaryTypes() {
        foreach (var thrown in new[] { typeof(ArgumentException), typeof(InvalidOperationException) }) {
            var caught = new Variable("caught");
            var node = new Block([
                new Assignment(caught, new Constant(0L)),
                new TryCatchFinally(
                    new ThrowStatement(new New(TypeReference.To(thrown))),
                    CatchClauses: [
                        new CatchClause(
                            TypeReference.To(typeof(ArgumentException)),
                            null,
                            new Assignment(caught, new Constant(29L))) {
                            AlsoCatches = [TypeReference.To(typeof(InvalidOperationException))],
                        }
                    ]),
                caught
            ], [caught]);
            using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));
            await Assert.That(exec.Result.GetValue<long>()).IsEqualTo(29L);
        }
    }

    [Test]
    public async Task CatchFilter_ReferencingCatchVariable_IsRejectedWithPosition() {
        var filter = new NotEqual(new Member(new Variable("ex"), "Message"), new Constant(null));
        var caught = new Variable("caught");
        var node = new Block([
            new Assignment(caught, new Constant(0L)),
            new TryCatchFinally(
                new ThrowStatement(new New(TypeReference.To(typeof(InvalidOperationException)))),
                CatchClauses: [
                    new CatchClause(
                        TypeReference.To(typeof(InvalidOperationException)),
                        "ex",
                        new Assignment(caught, new Constant(11L))) {
                        Filter = filter,
                    }
                ]),
            caught
        ], [caught]);

        var exception = Assert.Throws<VmCompileRejectedException>(() => CSharpInterpreter.Compile(node));
        await Assert.That(exception.At).IsSameReferenceAs(filter);
        await Assert.That(exception.Message).Contains("filter");
    }

    [Test]
    public async Task AlsoCatches_BodyWithLoopAndBreak_RunsIndependentlyForEachCatchBlock() {
        foreach (var thrown in new[] { typeof(ArgumentException), typeof(InvalidOperationException) }) {
            var caught = new Variable("caught");
            var i = new Variable("i");
            var body = new Block([
                new Assignment(i, new Constant(0L)),
                new Assignment(caught, new Constant(0L)),
                new WhileLoop(
                    new LessThan(i, new Constant(5L)),
                    new Block([
                        new Assignment(i, new Add(i, new Constant(1L))),
                        new IfStatement(new Equal(i, new Constant(2L)), new ContinueStatement(), null),
                        new IfStatement(new Equal(i, new Constant(4L)), new BreakStatement(), null),
                        new Assignment(caught, new Add(caught, new Constant(1L))),
                    ]))
            ], [i]);
            var clause = new CatchClause(
                TypeReference.To(typeof(ArgumentException)),
                null,
                body) {
                AlsoCatches = [TypeReference.To(typeof(InvalidOperationException))],
            };
            var node = new Block([
                new Assignment(caught, new Constant(-1L)),
                new TryCatchFinally(
                    new ThrowStatement(new New(TypeReference.To(thrown))),
                    CatchClauses: [clause]),
                caught
            ], [caught]);
            using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));
            await Assert.That(exec.Result.GetValue<long>()).IsEqualTo(2L);
        }
    }
}
