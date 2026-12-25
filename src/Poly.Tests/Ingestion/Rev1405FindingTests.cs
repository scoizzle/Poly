using Poly.Extensions.CSharp;
using Poly.Extensions.Ingestion;
using Poly.Interpretation;
using Poly.Interpretation.Analysis.Semantics;

namespace Poly.Tests.Ingestion;

public class Rev1405FindingTests {
    // F1: the C# reader path. Expected pairs are Roslyn's IConversionOperation list for the same cast.
    [Test]
    [Arguments("System.IntPtr?", "5L", "long->nint:implicit nint->nint?:explicit")]
    [Arguments("System.UIntPtr?", "5L", "long->nuint:implicit nuint->nuint?:explicit")]
    [Arguments("decimal?", "1.5", "double->decimal:implicit decimal->decimal?:explicit")]
    [Arguments("int?", "(long)5", "int->long:explicit long->int:implicit int->int?:explicit")]
    public async Task ReaderConstantCastToNullable_ExplicitInner_RecordsBothConversions(string target, string constant, string expected) {
        var analysis = CSharpInterpreter.Analyze(CSharpScript.ReadUnit(
            $"public class P {{ public P() {{ }} public {target} M() {{ return ({target}){constant}; }} }}"));
        var facts = analysis.GetConversions().Where(static c => c.Kind is not ConversionKind.Identity)
            .Select(c => ConversionFactAdapter.From(c, analysis.TypeSystem, "csharp", new SourceSpan("P.cs", 1, 1, 1, 1), ConversionSites.Cast));
        await Assert.That(Describe(facts)).IsEqualTo(expected);
    }

    // F1 and F2: the Roslyn front end.
    [Test]
    [Arguments("nint?", "5L", "long->nint:implicit nint->nint?:explicit")]
    [Arguments("float?", "1.5", "double->float:implicit float->float?:explicit")]
    [Arguments("decimal?", "1.5", "double->decimal:implicit decimal->decimal?:explicit")]
    [Arguments("sbyte?", "(-1)", "int->sbyte:implicit sbyte->sbyte?:explicit")]
    [Arguments("byte?", "(1 + 2)", "int->byte:implicit byte->byte?:explicit")]
    [Arguments("int?", "E.B", "E->int:implicit int->int?:explicit")]
    public async Task FrontEndConstantCastToNullable_RecordsBothConversions(string target, string constant, string expected) {
        var result = RoslynPackage.Read($"enum E {{ A, B }} class C {{ {target} M() => ({target}){constant}; }}");
        await Assert.That(Describe(result.Conversions)).IsEqualTo(expected);
    }

    private static string Describe(IEnumerable<ConversionFact> facts) => string.Join(" ", facts.Select(static f =>
        $"{f.SourceType}->{f.TargetType}:{(f.IsImplicit ? "implicit" : "explicit")}"));
}
