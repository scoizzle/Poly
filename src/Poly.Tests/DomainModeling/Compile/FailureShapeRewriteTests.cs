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

    private static (TypeDefinitionNode[] Module, MethodContribution Contribution, MethodDefinitionNode Need)
        PatternModule(Node hostPropertyType, Node notifyBody) {
        var dbType = TypeReference.To(typeof(object));
        var need = new MethodDefinitionNode(
            "Need",
            TypeReference.To(typeof(void)),
            [new Parameter("db", dbType)]);
        var host = new TypeDefinitionNode(
            "Host",
            Properties: [
                new PropertyDefinitionNode("Subject", hostPropertyType, Getter: new PropertyGetterDefinitionNode())
            ],
            Methods: [need, new MethodDefinitionNode("Notify", TypeReference.To(typeof(void)), Body: notifyBody)]);
        var contribution = new MethodContribution(
            "lib", "Host", "Need", ContributionPlacement.Start,
            [new ContributedParameter("db", dbType, ThreadToCallers: true)]);
        return ([host], contribution, need);
    }

    [Test]
    [Arguments("property-pattern")]
    [Arguments("var-pattern")]
    [Arguments("type-pattern")]
    public async Task ThreadingThroughIsPatternBinding_ResolvesBoundVariableType(string patternKind) {
        // #1572: an IsPattern declaration binds its variable to the matched/declared type, so a handler call on
        // that variable threads the contributed parameter instead of refusing the receiver as an unknown Variable.
        Pattern pattern = patternKind switch {
            "property-pattern" => new PropertyPattern(null, "sub", []),
            "var-pattern" => new VarPattern("sub"),
            _ => new TypePattern(new NamedTypeReference("Host"), "sub"),
        };
        var subjectType = patternKind == "type-pattern"
            ? new OptionalTypeReference(new NamedTypeReference("Other"))
            : new OptionalTypeReference(new NamedTypeReference("Host"));
        var body = new Block([
            new IfStatement(
                new IsPattern(new Member(new ThisReference(), "Subject"), pattern),
                new Block([new Invoke(new Member(new Variable("sub"), "Need"))]))
        ]);
        var (module, contribution, _) = PatternModule(subjectType, body);

        var applied = ContributedMethods.Apply(module, [contribution]);
        var notify = applied.Module.Single(type => type.Name == "Host").Methods!.Single(method => method.Name == "Notify");
        await Assert.That(notify.Parameters!.Any(parameter => parameter.Name == "db")).IsTrue();
        var call = ((Block)((IfStatement)((Block)notify.Body!).Nodes.Single()).ThenBranch).Nodes
            .OfType<Invoke>().Single();
        await Assert.That(call.Arguments.Length).IsEqualTo(1);
        await Assert.That(call.Arguments[0]).IsTypeOf<Parameter>();
        await Assert.That(((Parameter)call.Arguments[0]).Name).IsEqualTo("db");
    }

    [Test]
    public async Task ThreadingThroughForEachOverNavigationProperty_ResolvesElementType() {
        // #1556/#1572: the inverse collection navigation is a property typed IReadOnlyList<T>, not a List<T> field.
        var listType = new NamedTypeReference(
            "IReadOnlyList",
            TypeArguments: [new NamedTypeReference("Host")]);
        var body = new Block([
            new ForEachLoop(
                new Variable("sub"),
                new Member(new ThisReference(), "Subject"),
                new Block([new Invoke(new Member(new Variable("sub"), "Need"))]))
        ]);
        var (module, contribution, _) = PatternModule(listType, body);

        var applied = ContributedMethods.Apply(module, [contribution]);
        var notify = applied.Module.Single(type => type.Name == "Host").Methods!.Single(method => method.Name == "Notify");
        await Assert.That(notify.Parameters!.Any(parameter => parameter.Name == "db")).IsTrue();
        var loop = ((Block)notify.Body!).Nodes.OfType<ForEachLoop>().Single();
        var call = ((Block)loop.Body).Nodes.OfType<Invoke>().Single();
        await Assert.That(call.Arguments.Length).IsEqualTo(1);
        await Assert.That(((Parameter)call.Arguments[0]).Name).IsEqualTo("db");
    }

    [Test]
    public async Task ThreadingThroughIsPattern_WithCallInOperand_RewritesOperand() {
        // General IsPattern expressions participate in rewriting when an operand needs the contributed argument.
        var body = new Block([
            new IfStatement(
                new IsPattern(
                    new Invoke(new Member(new ThisReference(), "Need")),
                    new DiscardPattern()),
                new Block())
        ]);
        var (module, contribution, _) = PatternModule(
            new OptionalTypeReference(new NamedTypeReference("Thing")), body);

        var applied = ContributedMethods.Apply(module, [contribution]);
        var notify = applied.Module.Single(type => type.Name == "Host").Methods!.Single(method => method.Name == "Notify");
        var condition = (IsPattern)((IfStatement)((Block)notify.Body!).Nodes.Single()).Condition;
        var call = (Invoke)condition.Operand;
        await Assert.That(call.Arguments.Length).IsEqualTo(1);
        await Assert.That(((Parameter)call.Arguments[0]).Name).IsEqualTo("db");
    }
}
