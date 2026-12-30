using Poly.Extensions.CSharp;

namespace Poly.Tests.Interpretation;

/// <summary>Behavioral regressions for pattern-conditioned conditional type resolution.</summary>
public class TypeAndMemberResolutionRegressionTests {
    [Test]
    public async Task ConditionalOverPatternVariable_BlockYieldMatchesArm() {
        var result = CSharpScript.Evaluate("object o = 5; o is int n ? n : 2.5");

        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.ResultType).IsEqualTo("System.Int32");
        await Assert.That(result.Value).IsEqualTo("5");
    }

    [Test]
    public async Task ConditionalOverPatternVariable_InLambdaBody_KeepsIntResult() {
        var result = CSharpScript.Evaluate(
            "var f = (object x) => { return x is string s ? s.Length : 0L; }; f(\"hi\");");

        await Assert.That(result.Success).IsTrue().Because(string.Join("; ", result.Diagnostics));
        await Assert.That(result.Value).IsEqualTo("2");
    }
}
