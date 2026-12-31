using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Grammar;
using Poly.Interpretation;
using Poly.Introspection;

namespace Poly.Tests.Interpretation;

/// <summary>
/// C# 14 extension blocks and C# 15 extension indexers through the C# read/write surface:
/// AST shape, Roslyn parity for printed output, round-trip stability, and positioned refusals
/// for shapes the language forbids.
/// </summary>
public class CSharpExtensionBlockTests {
    private const string ProjectionSource = """
        public static class OrderProjections
        {
            private static readonly System.Linq.Expressions.Expression<System.Func<Order, OrderSummary>> ToSummaryExpression =
                x => new OrderSummary(x.Id);

            extension(Order)
            {
                public static System.Linq.Expressions.Expression<System.Func<Order, OrderSummary>> ToSummary => ToSummaryExpression;
            }

            extension(System.Linq.IQueryable<Order> orders)
            {
                public System.Linq.IQueryable<OrderSummary> SelectSummary() => orders.Select(Order.ToSummary);
            }
        }
        """;

    private const string AllMembersSource = """
        public static class Demos
        {
            extension<T>(System.Collections.Generic.IEnumerable<T> source)
            {
                public bool IsEmpty => !source.Any();
                public T this[int index] => source.ElementAt(index);
                public System.Collections.Generic.IEnumerable<T> TakeTwo()
                {
                    return source;
                }
                public static System.Collections.Generic.IEnumerable<T> Identity => System.Linq.Enumerable.Empty<T>();
            }

            extension(int)
            {
                public static int Twice(int value) => value * 2;
                public static int operator +(int left, int right) => left + right;
                public static int operator -(int value) => -value;
                public static implicit operator long(int value) => value;
            }
        }
        """;

    private const string AllOperatorSymbolsSource = """
        public static class OperatorDemos
        {
            extension(int value)
            {
                public static int operator +(int a, int b) => a;
                public static int operator -(int a, int b) => a;
                public static int operator -(int a) => a;
                public static int operator *(int a, int b) => a;
                public static int operator /(int a, int b) => a;
                public static int operator %(int a, int b) => a;
                public static int operator &(int a, int b) => a;
                public static int operator |(int a, int b) => a;
                public static int operator ^(int a, int b) => a;
                public static int operator <<(int a, int b) => a;
                public static int operator >>(int a, int b) => a;
                public static bool operator ==(int a, int b) => true;
                public static bool operator !=(int a, int b) => false;
                public static bool operator <(int a, int b) => true;
                public static bool operator <=(int a, int b) => true;
                public static bool operator >(int a, int b) => false;
                public static bool operator >=(int a, int b) => false;
                public static int operator !(int a) => a;
                public static int operator ~(int a) => a;
                public static explicit operator long(int a) => a;
            }
        }
        """;

    private static GrammarException FailsPositioned(string text) {
        var error = Assert.Throws<FormatException>(() => CSharpLanguage.Read(text));
        var grammar = error as GrammarException
            ?? throw new InvalidOperationException($"Expected a positioned GrammarException, got {error.GetType().Name}.");
        if (grammar.Line <= 0 || grammar.Column <= 0)
            throw new InvalidOperationException($"Expected a positioned error, got '{grammar.Message}'.");
        return grammar;
    }

    private static string[] SyntaxErrors(string text, LanguageVersion version = LanguageVersion.Preview) =>
        [.. CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(version))
            .GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .Select(static diagnostic => $"{diagnostic.Id} {diagnostic.GetMessage()}")];

    [Test]
    public async Task ProjectionExtensionBlocks_ReadWriteRoundTrip() {
        var unit = CSharpLanguage.Read(ProjectionSource);
        var type = unit.Types.Single();
        await Assert.That(type.IsStatic).IsTrue();
        await Assert.That(type.Extensions).IsNotNull();
        await Assert.That(type.Extensions!.Count).IsEqualTo(2);
        await Assert.That(type.Extensions[0].ReceiverName).IsNull();
        await Assert.That(type.Extensions[0].Properties!.Single().Name).IsEqualTo("ToSummary");
        await Assert.That(type.Extensions[0].Properties!.Single().IsStatic).IsTrue();
        await Assert.That(type.Extensions[0].Properties!.Single().IsExpressionBodied).IsTrue();
        await Assert.That(type.Extensions[1].ReceiverName).IsEqualTo("orders");
        await Assert.That(type.Extensions[1].Methods!.Single().Name).IsEqualTo("SelectSummary");
        await Assert.That(type.Extensions[1].Methods!.Single().IsStatic).IsFalse();

        var printed = CSharpLanguage.Write(unit);
        await Assert.That(SyntaxErrors(printed)).IsEmpty();
        await Assert.That(SyntaxErrors(printed, LanguageVersion.Default)).IsEmpty();
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
        await Assert.That(printed).Contains("extension(Order)")
            .And.Contains("extension(System.Linq.IQueryable<Order> orders)")
            .And.Contains("public static System.Linq.Expressions.Expression<System.Func<Order, OrderSummary>> ToSummary => ToSummaryExpression;");
    }

    [Test]
    public async Task GenericExtensionBlocks_IndexersOperatorsAndConversions_RoundTrip() {
        var unit = CSharpLanguage.Read(AllMembersSource);
        var type = unit.Types.Single();
        await Assert.That(type.Extensions!.Count).IsEqualTo(2);
        var generic = type.Extensions[0];
        await Assert.That(generic.GenericParameters!.Single().Name).IsEqualTo("T");
        await Assert.That(generic.ReceiverName).IsEqualTo("source");
        await Assert.That(generic.Methods!.Select(static method => method.Name))
            .IsEquivalentTo(["TakeTwo"]);
        await Assert.That(generic.Properties!.Select(static property => property.Name))
            .IsEquivalentTo(["IsEmpty", "this", "Identity"]);
        var indexer = generic.Properties!.Single(static property => property.Name == "this");
        await Assert.That(indexer.IndexParameters!.Single().Name).IsEqualTo("index");
        var operators = type.Extensions[1].Methods!.Where(static method => method.Operator is not null).ToList();
        await Assert.That(operators.Select(static method => method.Operator!.Value))
            .IsEquivalentTo([OperatorKind.Add, OperatorKind.UnaryMinus]);
        await Assert.That(type.Extensions[1].Methods!.Single(static method => method.Conversion is not null).Conversion)
            .IsEqualTo(ConversionOperatorKind.Implicit);

        var printed = CSharpLanguage.Write(unit);
        await Assert.That(SyntaxErrors(printed)).IsEmpty();
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
        await Assert.That(printed).Contains("extension<T>(System.Collections.Generic.IEnumerable<T> source)")
            .And.Contains("public T this[int index] => source.ElementAt(index);")
            .And.Contains("public static int operator +(int left, int right) => left + right;")
            .And.Contains("public static implicit operator long(int value) => value;");
    }

    [Test]
    public async Task AllOperatorSymbolsAndExplicitConversion_RoundTrip() {
        var unit = CSharpLanguage.Read(AllOperatorSymbolsSource);
        var printed = CSharpLanguage.Write(unit);
        await Assert.That(SyntaxErrors(printed)).IsEmpty();
        await Assert.That(CSharpLanguage.Write(CSharpLanguage.Read(printed))).IsEqualTo(printed);
        await Assert.That(printed).Contains("public static int operator +(int a, int b) => a;")
            .And.Contains("public static int operator <<(int a, int b) => a;")
            .And.Contains("public static bool operator ==(int a, int b) => true;")
            .And.Contains("public static int operator !(int a) => a;")
            .And.Contains("public static explicit operator long(int a) => a;");
    }

    [Test]
    public async Task PrintedProjectionExtensionBlocks_CompileWithRoslyn() {
        const string source = """
            using System.Linq;
            namespace Demo;
            public sealed class Order { public int Id { get; set; } }
            public sealed record OrderSummary(int Id);
            """ + "\n" + ProjectionSource;
        var printed = CSharpLanguage.Write(CSharpLanguage.Read(source));
        var compilation = CSharpCompilation.Create(
            "ExtensionProjections",
            [CSharpSyntaxTree.ParseText(printed, new CSharpParseOptions(LanguageVersion.Preview))],
            RoslynReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var errors = compilation.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .Select(static diagnostic => $"{diagnostic.Id} {diagnostic.GetMessage()}")
            .ToArray();
        await Assert.That(errors).IsEmpty();
    }

    [Test]
    [Arguments("class C { extension(int x) { public int P => x; } }")]
    [Arguments("public class C { extension(int x) { public int P => x; } }")]
    [Arguments("public record C { extension(int x) { public int P => x; } }")]
    [Arguments("public readonly struct C { extension(int x) { public int P => x; } }")]
    [Arguments("public interface I { extension(int x) { public int P => x; } }")]
    [Arguments("public static class C<T> { extension(int x) { public int P => x; } }")]
    public async Task ExtensionBlock_InInvalidType_FailsClosedPositioned(string text) {
        var error = FailsPositioned(text);
        await Assert.That(error.Message).Contains("extension");
    }

    [Test]
    [Arguments("public static class C { extension(int x) { private int _field; } }")]
    [Arguments("public static class C { extension(int x) { public C() { } } }")]
    [Arguments("public static class C { extension(int) { public int P { get; set; } } }")]
    [Arguments("public static class C { extension(int x) { public int P { get; } } }")]
    [Arguments("public static class C { extension(int x) { public int P { get; set; } } }")]
    [Arguments("public static class C { extension<int>(int x) { public void M<int>() { } } }")]
    [Arguments("public static class C { extension(int x) { public int M(int x) => x; } }")]
    [Arguments("public static class C { extension(int x) { public int this[int x] => 0; } }")]
    [Arguments("public static class C { extension(int x) { public int this[int index] { get; set; } } }")]
    [Arguments("public static class C { extension(int x) { public static int operator +(string a, string b) => 1; } }")]
    [Arguments("public static class C { extension(int x) { public static int operator +(int a, int b, int c) => a; } }")]
    [Arguments("public static class C { extension(int x) { public static implicit operator long(int a, int b) => a; } }")]
    public async Task InvalidExtensionMember_FailsClosedPositioned(string text) {
        FailsPositioned(text);
    }

    [Test]
    [Arguments("public static class C { extension(int) { public int P => 1; } }")]
    [Arguments("public static class C { extension(int) { public void M() { } } }")]
    [Arguments("public static class C { extension(int) { public bool this[int index] => false; } }")]
    [Arguments("public static class C { extension(int) { public int this[int index] { get => 1; } } }")]
    public async Task InstanceMember_InUnnamedReceiver_FailsClosedPositioned(string text) {
        var error = FailsPositioned(text);
        await Assert.That(error.Message).Contains("named receiver");
    }

    [Test]
    [Arguments("public class C { public int this[int index] { get => 1; } }")]
    [Arguments("public class C { public static C operator +(C left, C right) => left; }")]
    [Arguments("public interface I { int this[int index] { get; } }")]
    [Arguments("public interface I { static I operator +(I left, I right) => left; }")]
    public async Task IndexerOrOperator_OutsideExtensionBlock_FailsClosedPositioned(string text) {
        FailsPositioned(text);
    }

    [Test]
    public async Task Writer_RefusesMalformedExtensionIndexerNode() {
        var indexer = new PropertyDefinitionNode(
            "this",
            TypeReference.To<int>(),
            Getter: new PropertyGetterDefinitionNode(),
            IndexParameters: [new Parameter("index", TypeReference.To<int>())]);
        var block = new ExtensionBlockNode(
            TypeReference.To<int>(),
            ReceiverName: "value",
            Properties: [indexer]);
        var type = new TypeDefinitionNode("C") { IsStatic = true, Extensions = [block] };
        await Assert.That(() => CSharpLanguage.Write([type])).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Writer_RefusesExtensionBlockOutsideStaticClass() {
        var block = new ExtensionBlockNode(
            TypeReference.To<int>(),
            ReceiverName: "value",
            Properties: [new PropertyDefinitionNode(
                "P",
                TypeReference.To<int>(),
                Getter: new PropertyGetterDefinitionNode(new Constant(1)) { },
                IsStatic: false)]);
        var type = new TypeDefinitionNode("C") { Extensions = [block] };
        await Assert.That(() => CSharpLanguage.Write([type])).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task NonStaticOperator_FailsClosedPositioned() {
        var error = FailsPositioned("public static class C { extension(int x) { public int operator +(int left, int right) => left + right; } }");
        await Assert.That(error.Message).Contains("static");
    }
}
