using Poly.Interpretation;
using Poly.Extensions.CSharp;

namespace Poly.Tests.Interpretation;

public class ThrowVmTests {
    [Test]
    public async Task Throw_Unprotected_PropagatesClrException() {
        var throwStmt = new ThrowStatement(
            new New(TypeReference.To<Exception>()));
        await Assert.That(() => { CSharpInterpreter.Execute(throwStmt); }).ThrowsExactly<Exception>();
    }

    [Test]
    public async Task Throw_WithMessage_PropagatesCorrectMessage() {
        var throwStmt = new ThrowStatement(
            new New(TypeReference.To<InvalidOperationException>(), new Constant("test message")));
        bool caught = false;
        try { CSharpInterpreter.Execute(throwStmt); }
        catch (InvalidOperationException ioex) { caught = ioex.Message == "test message"; }
        await Assert.That(caught).IsTrue();
    }

    [Test]
    public async Task Throw_InVoidContext_Propagates() {
        var block = new Block(new ThrowStatement(new New(TypeReference.To<Exception>())));
        await Assert.That(() => { CSharpInterpreter.Execute(block); }).ThrowsExactly<Exception>();
    }

    [Test]
    public async Task Throw_AfterLocal_TerminatesExecution() {
        var varX = new Variable("x");
        var block = new Block([
            new Assignment(varX, new Constant(42)),
            new ThrowStatement(new New(TypeReference.To<Exception>())),
            new Return(varX)
        ], [varX]);
        await Assert.That(() => { CSharpInterpreter.Execute(block); }).ThrowsExactly<Exception>();
    }

    /// <summary>F1: non-New Throw operand must propagate that same exception instance.</summary>
    [Test]
    public async Task Throw_ConstantExceptionInstance_PropagatesSameInstance() {
        var expected = new InvalidOperationException("constant-ex");
        var throwStmt = new ThrowStatement(new Constant(expected));
        Exception? caught = null;
        try { CSharpInterpreter.Execute(throwStmt); }
        catch (Exception ex) { caught = ex; }
        await Assert.That(caught).IsSameReferenceAs(expected);
    }

    [Test]
    public async Task ThrowExpression_ConstantExceptionInstance_PropagatesSameInstance() {
        var expected = new InvalidOperationException("expr-ex");
        var node = new ThrowExpression(new Constant(expected));
        Exception? caught = null;
        try { CSharpInterpreter.Execute(CSharpInterpreter.Compile(node)); }
        catch (Exception ex) { caught = ex; }
        await Assert.That(caught).IsSameReferenceAs(expected);
    }

    [Test]
    public async Task Throw_VariableHoldingException_PropagatesSameInstance() {
        var expected = new InvalidOperationException("var-ex");
        var e = new Variable("e");
        var block = new Block([
            new Assignment(e, new Constant(expected)),
            new ThrowStatement(e)
        ], [e]);
        Exception? caught = null;
        try { CSharpInterpreter.Execute(CSharpInterpreter.Compile(block)); }
        catch (Exception ex) { caught = ex; }
        await Assert.That(caught).IsSameReferenceAs(expected);
    }
}