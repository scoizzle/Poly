using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Interpretation;

namespace Poly.Tests.Interpretation;

/// <summary>Guards the facts the TypeAndMember pass publishes while it memoizes and marks return slots in one walk.</summary>
public class TypeAndMemberResolutionMemoTests {
    [Test]
    public async Task ReturnSlots_MarkMethodAndGetterReturns_ButNotLambdaOrSetterReturns() {
        var methodReturn = new Return(new Constant("method"));
        var getterReturn = new Return(new Constant("getter"));
        var lambdaReturn = new Return(new Constant("lambda"));
        var setterReturn = new Return(new Constant("setter"));
        var lambda = new Lambda([], new Block([lambdaReturn], []));
        var method = new MethodDefinitionNode(
            "Get",
            TypeReference.To<string>(),
            Body: new Block([methodReturn], []));
        var lambdaMethod = new MethodDefinitionNode(
            "GetLambda",
            TypeReference.To<Func<string>>(),
            Body: new Return(lambda));
        var property = new PropertyDefinitionNode(
            "Value",
            TypeReference.To<string>(),
            Getter: new PropertyGetterDefinitionNode(new Block([getterReturn], [])),
            Setter: new PropertySetterDefinitionNode(Body: new Block([setterReturn], [])));
        var asyncReturn = new Return(new Constant("awaited"));
        var asyncMethod = new MethodDefinitionNode(
            "GetAsync",
            TypeReference.To<Task<string>>(),
            Body: new Block([asyncReturn], []),
            IsAsync: true);
        var type = new TypeDefinitionNode(
            "Widget",
            "Sample",
            Properties: [property],
            Methods: [method, lambdaMethod, asyncMethod]);

        var analysis = CSharpInterpreter.Analyze(type);
        var methodSlot = analysis.GetMetadata<TypeAndMemberResolver.ReturnSlotMetadata>(methodReturn);
        var getterSlot = analysis.GetMetadata<TypeAndMemberResolver.ReturnSlotMetadata>(getterReturn);
        var asyncSlot = analysis.GetMetadata<TypeAndMemberResolver.ReturnSlotMetadata>(asyncReturn);

        await Assert.That(methodSlot).IsNotNull();
        await Assert.That(methodSlot!.Type.FullName).IsEqualTo("System.String");
        await Assert.That(getterSlot).IsNotNull();
        await Assert.That(getterSlot!.Type.FullName).IsEqualTo("System.String");
        await Assert.That(asyncSlot).IsNotNull();
        await Assert.That(asyncSlot!.Type.FullName).IsEqualTo("System.String");
        await Assert.That(analysis.GetMetadata<TypeAndMemberResolver.ReturnSlotMetadata>(lambdaReturn)).IsNull();
        await Assert.That(analysis.GetMetadata<TypeAndMemberResolver.ReturnSlotMetadata>(setterReturn)).IsNull();
    }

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

    [Test]
    public async Task MissingMemberInInvoke_KeepsRepeatedDiagnosticFacts_AndResolvesValidArguments() {
        var missingDelegate = new Member(new Constant("text"), "Missing");
        var missingArgument = new Member(new Constant("text"), "Missing");
        var invoke = new Invoke(missingDelegate, missingArgument);
        var analysis = CSharpInterpreter.Analyze(invoke);
        var missingDiagnostics = analysis.Diagnostics
            .Where(diagnostic => ReferenceEquals(diagnostic.Node, missingDelegate)
                || ReferenceEquals(diagnostic.Node, missingArgument))
            .ToArray();

        await Assert.That(missingDiagnostics.Length).IsEqualTo(3);
        await Assert.That(missingDiagnostics.Count(diagnostic => ReferenceEquals(diagnostic.Node, missingDelegate))).IsEqualTo(1);
        await Assert.That(missingDiagnostics.Count(diagnostic => ReferenceEquals(diagnostic.Node, missingArgument))).IsEqualTo(2);

        var validArgument = new Member(new Constant("text"), "Length");
        var valid = new Invoke(new Member(new Constant("text"), "Substring"), validArgument);
        var validAnalysis = CSharpInterpreter.Analyze(valid);
        var resolvedMember = validAnalysis.GetResolvedMember(valid);
        await Assert.That(resolvedMember).IsNotNull();
        await Assert.That(resolvedMember!.Name).IsEqualTo("Substring");
        await Assert.That(validAnalysis.GetResolvedType(validArgument)?.FullName).IsEqualTo("System.Int32");
    }
}
