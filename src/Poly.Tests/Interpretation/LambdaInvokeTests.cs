using Poly.Interpretation;
using Poly.Extensions.CSharp;

namespace Poly.Tests.Interpretation;

public class LambdaInvokeTests {
    // Lambda compilation

    [Test]
    public async Task Lambda_WithNoParameters_CompilesAndReturnsConstant() {
        var lambda = new Lambda([], Wrap(42));

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Invoke(lambda)));
        await Assert.That(exec.GetValue<int>()).IsEqualTo(42);
    }

    [Test]
    public async Task Lambda_WithOneParameter_ReturnsParameter() {
        var p = new Parameter("x", TypeReference.To<int>());
        var lambda = new Lambda([p], p);

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Invoke(lambda, Wrap(7))));
        await Assert.That(exec.GetValue<int>()).IsEqualTo(7);
    }

    [Test]
    public async Task Lambda_WithTwoParameters_ReturnsSum() {
        var x = new Parameter("x", TypeReference.To<int>());
        var y = new Parameter("y", TypeReference.To<int>());
        var lambda = new Lambda([x, y], new Add(x, y));

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Invoke(lambda, Wrap(3), Wrap(4))));
        await Assert.That(exec.GetValue<int>()).IsEqualTo(7);
    }

    // Lambda return scoping

    [Test]
    public async Task Lambda_WithReturnStatement_ExitsLambdaNotOuterScope() {
        // outer param
        var n = new Parameter("n", TypeReference.To<int>());
        // inner lambda: (x) => { if (x > 0) return 1; return -1; }
        var x = new Parameter("x", TypeReference.To<int>());
        var innerLambda = new Lambda([x],
            new Block([
                new IfStatement(new GreaterThan(x, Wrap(0)), Return.True),
                Return.False
            ], []));

        // outer: the lambda is just created and immediately invoked on n
        var invoke = new Invoke(innerLambda, n);

        using var execPos = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Invoke(innerLambda, Wrap(5))));
        await Assert.That(execPos.GetValue<bool>()).IsTrue();
        using var execNeg = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Invoke(innerLambda, Wrap(-3))));
        await Assert.That(execNeg.GetValue<bool>()).IsFalse();
        using var execZero = CSharpInterpreter.Execute(CSharpInterpreter.Compile(new Invoke(innerLambda, Wrap(0))));
        await Assert.That(execZero.GetValue<bool>()).IsFalse();
    }

    // Invoke

    [Test]
    public async Task Invoke_WithLambdaNode_ExecutesBody() {
        var p = new Parameter("v", TypeReference.To<int>());
        var lambda = new Lambda([p], new Add(p, Wrap(10)));
        var invoke = new Invoke(lambda, Wrap(5));

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(invoke));
        await Assert.That(exec.GetValue<int>()).IsEqualTo(15);
    }

    [Test]
    public async Task Invoke_WithOuterParameter_PassesValueIntoLambda() {
        var outer = new Parameter("n", TypeReference.To<int>());
        var inner = new Parameter("x", TypeReference.To<int>());
        var lambda = new Lambda([inner], new Add(inner, Wrap(1)));
        var invoke = new Invoke(lambda, outer);

        var program = CSharpInterpreter.Compile(invoke);
        using var exec9 = CSharpInterpreter.Execute(program, s => s.SetArgs(9));
        await Assert.That(exec9.GetValue<int>()).IsEqualTo(10);
        using var exec0 = CSharpInterpreter.Execute(program, s => s.SetArgs(0));
        await Assert.That(exec0.GetValue<int>()).IsEqualTo(1);
    }

    [Test]
    public async Task Lambda_CapturesOuterParameter_FromLexicalParentScope() {
        var outer = new Parameter("outer", TypeReference.To<int>());
        var inner = new Parameter("inner", TypeReference.To<int>());
        var lambda = new Lambda([inner], new Add(inner, outer));
        var invoke = new Invoke(lambda, Wrap(5));

        var program = CSharpInterpreter.Compile(invoke);
        using var exec10 = CSharpInterpreter.Execute(program, s => s.SetArgs(10));
        await Assert.That(exec10.GetValue<int>()).IsEqualTo(15);
        using var exec0 = CSharpInterpreter.Execute(program, s => s.SetArgs(0));
        await Assert.That(exec0.GetValue<int>()).IsEqualTo(5);
    }

    // InvokeWith extension

    [Test]
    public async Task InvokeWith_ExtensionMethod_BuildsInvokeNode() {
        var p = new Parameter("v", TypeReference.To<int>());
        var lambda = new Lambda([p], new Add(p, Wrap(100)));
        var invoke = lambda.InvokeWith(Wrap(7));

        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(invoke));
        await Assert.That(exec.GetValue<int>()).IsEqualTo(107);
    }

    // Return statement in a plain block (no lambda) - regression for return-label injection

    [Test]
    public async Task Block_WithEarlyReturn_ReturnsEarlyValue() {
        var param = new Parameter("x", TypeReference.To<bool>());
        var block = new Block([
            new IfStatement(param, Return.True),
            Return.False
        ], []);

        var program = CSharpInterpreter.Compile(block);
        using var execTrue = CSharpInterpreter.Execute(program, s => s.SetArgs(true));
        await Assert.That(execTrue.GetValue<bool>()).IsTrue();
        using var execFalse = CSharpInterpreter.Execute(program, s => s.SetArgs(false));
        await Assert.That(execFalse.GetValue<bool>()).IsFalse();
    }
}