using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Extensions.CSharp;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Interpretation;

public class AstConstructorDefinitionTests {
    [Test]
    public async Task Analyze_TypeDefinitionNode_MapsConstructorDefinitions() {
        var typeNode = new TypeDefinitionNode(
            "Widget",
            "Sample",
            Constructors: [
                new ConstructorDefinitionNode(),
                new ConstructorDefinitionNode([
                    new Parameter("name", TypeReference.To(typeof(string))),
                    new Parameter("count", TypeReference.To(typeof(int)), new Constant(5))
                ]),
            ]);

        var analysis = new AnalyzerBuilder()
            .AddAnalyzer(new TypeDefinitionNodeAnalyzer())
            .Build()
            .Analyze(typeNode, settings: CSharpAnalysisSettings.Settings);
        var resolvedType = analysis.GetMetadata<TypeDefinitionMetadata>(typeNode)?.TypeDefinition;

        await Assert.That(resolvedType).IsNotNull();
        await Assert.That(resolvedType!.Constructors.Count()).IsEqualTo(2);

        var constructor = resolvedType.Constructors.Single(static ctor => ctor.Parameters.Any());
        await Assert.That(constructor.Name).IsEqualTo("Widget");
        await Assert.That(constructor.MemberTypeDefinition).IsSameReferenceAs(resolvedType);

        var parameters = constructor.Parameters.ToArray();
        await Assert.That(parameters.Length).IsEqualTo(2);
        await Assert.That(parameters[0].Name).IsEqualTo("name");
        await Assert.That(parameters[0].ParameterTypeDefinition.GetRuntimeType()).IsEqualTo(typeof(string));
        await Assert.That(parameters[1].Name).IsEqualTo("count");
        await Assert.That(parameters[1].IsOptional).IsTrue();
        await Assert.That(parameters[1].DefaultValue).IsEqualTo(5);
        await Assert.That(parameters[1].ParameterTypeDefinition.GetRuntimeType()).IsEqualTo(typeof(int));
    }

    [Test]
    public async Task AnalyzeNode_New_ResolvesAstDefinedConstructor() {
        var typeNode = new TypeDefinitionNode(
            "Widget",
            "Sample",
            Constructors: [
                new ConstructorDefinitionNode(),
                new ConstructorDefinitionNode([
                    new Parameter("name", TypeReference.To(typeof(string))),
                    new Parameter("count", TypeReference.To(typeof(int)), new Constant(2)),
                ])
            ]);
        var newNode = new New(new TypeReference("Sample.Widget"), new Constant("alpha"));
        var root = new Block([typeNode, newNode]);

        var tda = new TypeDefinitionNodeAnalyzer();
        var analysis = new AnalyzerBuilder()
            .AddAnalyzer(tda)
            .UseThisReferenceContext()
            .UseTypeAndMemberResolver()
            .Build()
            .Analyze(root, settings: CSharpAnalysisSettings.Settings);
        var resolvedConstructor = analysis.GetResolvedMember(newNode) as ITypeConstructor;
        var resolvedType = analysis.GetResolvedType(newNode);

        await Assert.That(resolvedConstructor).IsNotNull();
        await Assert.That(resolvedConstructor!.DeclaringTypeDefinition.FullName).IsEqualTo("Sample.Widget");
        await Assert.That(resolvedConstructor.Parameters.Count()).IsEqualTo(2);
        await Assert.That(resolvedConstructor.Parameters.Last().IsOptional).IsTrue();
        await Assert.That(resolvedType).IsNotNull();
        await Assert.That(resolvedType!.FullName).IsEqualTo("Sample.Widget");
    }

    [Test]
    public async Task Compile_NewOfAstDefinedType_AllocatesDictionary() {
        var typeNode = new TypeDefinitionNode(
            "Widget",
            "Sample",
            Constructors: [new ConstructorDefinitionNode()]);
        var tda = new TypeDefinitionNodeAnalyzer();
        var ctx = AnalysisContext.CreateDefault(CSharpTypeSystem.Shared);
        tda.Analyze(ctx, typeNode);
        var newNode = new New(new TypeReference("Sample.Widget"));
        using var exec = CSharpInterpreter.Execute(CSharpInterpreter.Compile(newNode, ctx.Declarations()));
        var bag = exec.GetValue<Dictionary<string, object?>>();
        await Assert.That(bag).IsNotNull();
        await Assert.That(bag!.Count).IsEqualTo(0);
        await Assert.That(bag.Comparer).IsEqualTo(StringComparer.Ordinal);
    }

    [Test]
    public async Task AnalyzeNode_New_ResolvesExactConstructorWhenArgumentTypeIsNull() {
        var typeNode = new TypeDefinitionNode(
            "Order",
            "Sample",
            Constructors: [
                new ConstructorDefinitionNode(
                    Parameters: [new Parameter("total", TypeReference.To(typeof(long)))],
                    AccessModifier: AccessModifier.Private)
            ]);
        // An argument whose type does not resolve (an untyped parameter is object since T-21a).
        var newNode = new New(new TypeReference("Sample.Order"), new Default(null));
        var root = new Block([typeNode, newNode]);

        var analysis = new AnalyzerBuilder()
            .AddAnalyzer(new TypeDefinitionNodeAnalyzer())
            .UseThisReferenceContext()
            .UseTypeAndMemberResolver()
            .Build()
            .Analyze(root, settings: CSharpAnalysisSettings.Settings);
        var resolvedConstructor = analysis.GetResolvedMember(newNode) as ITypeConstructor;

        await Assert.That(resolvedConstructor).IsNotNull();
        await Assert.That(resolvedConstructor!.DeclaringTypeDefinition.FullName).IsEqualTo("Sample.Order");
        await Assert.That(resolvedConstructor.Parameters.Single().Name).IsEqualTo("total");
        await Assert.That(analysis.GetResolvedType(newNode)!.FullName).IsEqualTo("Sample.Order");
    }

    [Test]
    public async Task AnalyzeNode_New_ClosedGeneric_SubstitutesTypeArgument() {
        var widget = new TypeDefinitionNode(
            "Widget",
            "Sample",
            Constructors: [new ConstructorDefinitionNode()]);
        var box = new TypeDefinitionNode(
            "Box",
            "Sample",
            Constructors: [
                new ConstructorDefinitionNode(
                    Parameters: [new Parameter("value", new NamedTypeReference("T"))])
            ],
            GenericParameters: [new Parameter("T")]);
        var newNode = new New(
            new NamedTypeReference("Box", "Sample", TypeArguments: [new NamedTypeReference("Widget", "Sample")]),
            new New(new NamedTypeReference("Widget", "Sample")));
        var root = new Block([widget, box, newNode]);

        var analysis = new AnalyzerBuilder()
            .AddAnalyzer(new TypeDefinitionNodeAnalyzer())
            .UseThisReferenceContext()
            .UseTypeAndMemberResolver()
            .Build()
            .Analyze(root, settings: CSharpAnalysisSettings.Settings);
        var resolvedConstructor = analysis.GetResolvedMember(newNode) as ITypeConstructor;

        await Assert.That(resolvedConstructor).IsNotNull();
        await Assert.That(resolvedConstructor!.Parameters.Single().ParameterTypeDefinition.Name).IsEqualTo("Widget");
    }
}