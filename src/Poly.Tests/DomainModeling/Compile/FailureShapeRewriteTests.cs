using Poly.Interpretation;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Runtime;

namespace Poly.Tests.DomainModeling.Compile;

public class FailureShapeRewriteTests {
    [Test]
    public async Task BindTypedParameters_MapsFilterAndPreservesAlsoCatchesAndRethrow() {
        var methodParam = new Parameter("x");
        var rethrow = new ThrowStatement(new Constant(null)) { IsRethrow = true };
        var alsoType = TypeReference.To(typeof(ArgumentException));
        var filter = new Equal(new Parameter("x"), new Constant(1L));
        var clause = new CatchClause(
            TypeReference.To(typeof(InvalidOperationException)),
            "ex",
            new Block([rethrow])) {
            Filter = filter,
            AlsoCatches = [alsoType],
        };
        var method = new MethodDefinitionNode(
            "M",
            TypeReference.To(typeof(void)),
            [methodParam],
            new TryCatchFinally(new Block(), [clause]));

        var bound = ModuleMethodBinding.BindTypedParameters("T", method);
        var boundClause = ((TryCatchFinally)bound.Tree).CatchClauses!.Single();
        await Assert.That(ReferenceEquals(boundClause.Filter, filter)).IsFalse();
        var boundFilter = (Equal)boundClause.Filter!;
        await Assert.That(ReferenceEquals(boundFilter.LeftHandValue, methodParam)).IsTrue();
        await Assert.That(ReferenceEquals(boundClause.AlsoCatches!.Single(), alsoType)).IsTrue();
        var boundThrow = (ThrowStatement)((Block)boundClause.Body).Nodes.Single();
        await Assert.That(boundThrow.IsRethrow).IsTrue();
    }

    [Test]
    public async Task ThreadingThroughContributedParameter_MapsFilterAndPreservesAlsoCatchesAndRethrow() {
        var rethrow = new ThrowStatement(new Constant(null)) { IsRethrow = true };
        var alsoType = TypeReference.To(typeof(ArgumentException));
        var callInFilter = new Invoke(new Member(new ThisReference(), "Need"));
        var clause = new CatchClause(
            TypeReference.To(typeof(InvalidOperationException)),
            null,
            new Block([rethrow])) {
            Filter = callInFilter,
            AlsoCatches = [alsoType],
        };
        var need = new MethodDefinitionNode("Need", TypeReference.To(typeof(void)));
        var caller = new MethodDefinitionNode(
            "Caller",
            TypeReference.To(typeof(void)),
            Body: new TryCatchFinally(new Block(), [clause]));
        var module = new[] { new TypeDefinitionNode("Host", Methods: [need, caller]) };
        var contribution = new MethodContribution(
            "lib",
            "Host",
            "Need",
            ContributionPlacement.Start,
            [new ContributedParameter("db", TypeReference.To(typeof(object)), ThreadToCallers: true)]);

        var applied = ContributedMethods.Apply(module, [contribution]);
        var host = applied.Module.Single(t => t.Name == "Host");
        var rewrittenCaller = host.Methods!.Single(m => m.Name == "Caller");
        await Assert.That(rewrittenCaller.Parameters!.Any(static p => p.Name == "db")).IsTrue();
        var rewrittenClause = ((TryCatchFinally)rewrittenCaller.Body!).CatchClauses!.Single();
        var rewrittenFilter = (Invoke)rewrittenClause.Filter!;
        await Assert.That(rewrittenFilter.Arguments.Length).IsEqualTo(1);
        await Assert.That(((Parameter)rewrittenFilter.Arguments[0]).Name).IsEqualTo("db");
        await Assert.That(rewrittenClause.AlsoCatches!.Count).IsEqualTo(1);
        await Assert.That(ReferenceEquals(rewrittenClause.AlsoCatches[0], alsoType)).IsTrue();
        var rewrittenThrow = (ThrowStatement)((Block)rewrittenClause.Body).Nodes.Single();
        await Assert.That(rewrittenThrow.IsRethrow).IsTrue();
    }
}
