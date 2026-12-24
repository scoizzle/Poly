using Poly.Interpretation;

namespace Poly.Tests.Interpretation;

public class ThrowRethrowVmTests {
    [Test]
    public async Task BareThrow_InsideCatch_RethrowsToOuterCatch() {
        var caught = new Variable("caught");
        var node = new Block([
            new Assignment(caught, new Constant(0L)),
            new TryCatchFinally(
                new TryCatchFinally(
                    new ThrowStatement(new New(TypeReference.To(typeof(InvalidOperationException)))),
                    CatchClauses: [
                        new CatchClause(
                            TypeReference.To(typeof(InvalidOperationException)),
                            "ex",
                            new ThrowStatement(new Constant(null)) { IsRethrow = true })
                    ]),
                CatchClauses: [
                    new CatchClause(
                        TypeReference.To(typeof(InvalidOperationException)),
                        null,
                        new Assignment(caught, new Constant(7L)))
                ]),
            caught
        ], [caught]);
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(node));
        await Assert.That(exec.Result.GetValue<long>()).IsEqualTo(7L);
    }

    [Test]
    public async Task BareThrow_OutsideCatch_IsCompileRejectedWithPosition() {
        var rethrow = new ThrowStatement(new Constant(null)) {
            IsRethrow = true,
            Location = new SourceLocation(3, 5, 3, 12),
        };
        var exception = Assert.Throws<VmCompileRejectedException>(() => CSharpInterpreter.Compile(rethrow));
        await Assert.That(exception.At).IsSameReferenceAs(rethrow);
        await Assert.That(exception.Message).Contains("catch");
        await Assert.That(exception.Reason).Contains("catch");
    }

    [Test]
    public async Task RethrowFlag_PrintsBareThrow_AndExpressionThrowOtherwise() {
        var rethrow = new ThrowStatement(new Constant(null)) { IsRethrow = true };
        var expression = new ThrowStatement(new Constant(null));
        await Assert.That(rethrow.ToString()).IsEqualTo("throw;");
        await Assert.That(expression.ToString()).IsEqualTo("throw null;");
        await Assert.That(CSharpLanguage.Write(rethrow)).Contains("throw;");
        await Assert.That(CSharpLanguage.Write(expression)).Contains("throw null;");
    }

    [Test]
    public async Task BareThrow_InFinallyNestedInCatch_IsCompileRejectedWithPosition() {
        var rethrow = new ThrowStatement(new Constant(null)) {
            IsRethrow = true,
            Location = new SourceLocation(4, 9, 4, 16),
        };
        var inner = new TryCatchFinally(new Block(), CatchClauses: null, FinallyBlock: rethrow);
        var outer = new TryCatchFinally(
            new ThrowStatement(new New(TypeReference.To(typeof(InvalidOperationException)))),
            CatchClauses: [
                new CatchClause(TypeReference.To(typeof(InvalidOperationException)), "ex", inner)
            ]);
        var exception = Assert.Throws<VmCompileRejectedException>(() => CSharpInterpreter.Compile(outer));
        await Assert.That(exception.At).IsSameReferenceAs(rethrow);
        await Assert.That(exception.Message).Contains("catch");
    }
}
