using Poly.Extensions.CSharp;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Introspection;

/// <summary>
/// The type system (#998 T1; docs/decisions/2026-11-19-a-type-system-owns-definitions-vocabulary-and-rules.md): the
/// C# system binds and spells its keywords and answers the conversion and operator rules today's doors answer; rules
/// are typed questions declared outside Introspection on one base; the system's surface is decided, not grown.
/// </summary>
public class TypeSystemTests {
    private static readonly string[] Keywords = [
        "bool", "sbyte", "short", "int", "long", "byte", "ushort", "uint", "ulong", "float", "double", "decimal",
        "string", "char", "object",
    ];

    private static ITypeDefinition Clr(Type type) => ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(type);

    [Test]
    public async Task CSharp_BindsEveryKeyword_ToTheClrDefinition_AndSpellsItBack() {
        var csharp = CSharpTypeSystem.Shared;
        foreach (var keyword in Keywords) {
            var bound = csharp.Bind(keyword);
            await Assert.That(bound).IsNotNull().Because($"'{keyword}' is a C# type keyword");
            await Assert.That(TypeDefinitionExtensions.IsSameType(bound!, Clr(CSharpTypeNames.TypeOf(keyword)!))).IsTrue();
            await Assert.That(csharp.Spell(bound!)).IsEqualTo(keyword);
        }
        await Assert.That(csharp.Bind("Int32")).IsNull().Because("a type's name is not a C# word; the scope binds names");
        await Assert.That(csharp.Bind("Number")).IsNull().Because("the domain's words are the domain's");
        await Assert.That(csharp.Spell(Clr(typeof(Uri)))).IsNull();
    }

    [Test]
    public async Task NeutralClrSystem_BindsAndSpellsNoKeyword() {
        await Assert.That(ClrTypeSystem.Shared.Bind("int")).IsNull();
        await Assert.That(ClrTypeSystem.Shared.Spell(Clr(typeof(int)))).IsNull();
        await Assert.That(CSharpTypeNames.SpellingOf(typeof(int))).IsEqualTo("int");
        await Assert.That(CSharpTypeNames.TypeOf("int")).IsEqualTo(typeof(int));
    }

    [Test]
    public async Task CSharp_Relations_AreTheDefinitionsAnswers() {
        var csharp = CSharpTypeSystem.Shared;
        await Assert.That(csharp.IsSame(Clr(typeof(int)), Clr(typeof(int)))).IsTrue();
        await Assert.That(csharp.IsSame(Clr(typeof(int)), Clr(typeof(long)))).IsFalse();
        await Assert.That(TypeDefinitionExtensions.IsSameType(csharp.NullableOf(Clr(typeof(int?)))!, Clr(typeof(int)))).IsTrue();
        await Assert.That(csharp.NullableOf(Clr(typeof(int)))).IsNull();
        await Assert.That(TypeDefinitionExtensions.IsSameType(csharp.ElementType(Clr(typeof(List<int>)))!, Clr(typeof(int)))).IsTrue();
        await Assert.That(csharp.IsAssignableWithoutConversion(Clr(typeof(object)), Clr(typeof(string)))).IsTrue();
        await Assert.That(csharp.IsAssignableWithoutConversion(Clr(typeof(string)), Clr(typeof(object)))).IsFalse();
        await Assert.That(TypeDefinitionExtensions.IsSameType(csharp.Resolve("System.Uri")!, Clr(typeof(Uri)))).IsTrue();
        await Assert.That(csharp.Sources).Contains((ITypeSource)ClrTypeDefinitionRegistry.Shared);
        await Assert.That(csharp.Target).IsSameReferenceAs(ClrTypeSystem.Shared).Because("C# layers its rules over the neutral CLR system");
    }

    [Test]
    public async Task Rule_IsTheRegisteredOne_ElseTheSystemItself_ElseNone() {
        var csharp = new CSharpTypeSystem();
        await Assert.That(csharp.Rule<IProbeRule>()).IsNull().Because("nothing answers a question no one registered");

        var probe = new ProbeRule();
        csharp.Rules.Add<IProbeRule>(probe);

        await Assert.That(csharp.Rule<IProbeRule>()).IsSameReferenceAs(probe);
        await Assert.That(() => csharp.Rules.Add<IProbeRule>(new ProbeRule())).Throws<InvalidOperationException>()
            .Because("a second rule of the same type is an error, never a silent replacement");
        await Assert.That(CSharpTypeSystem.Shared.Rule<IProbeRule>()).IsNull().Because("rules belong to one system");
    }

    [Test]
    public async Task Rules_AnswerExactlyTheQuestionTheyWereRegisteredFor() {
        var rules = new TypeSystemRules();
        var both = new BothRules();

        rules.Add<IProbeRule>(both);

        await Assert.That(rules.Find<IProbeRule>()).IsSameReferenceAs(both);
        await Assert.That(rules.Find<IOtherProbeRule>()).IsNull()
            .Because("a rule answers the question it was registered for, not every interface its object implements");
        await Assert.That(() => rules.Add<IOtherProbeRule>(both)).ThrowsNothing();
        await Assert.That(rules.Find<IOtherProbeRule>()).IsSameReferenceAs(both);
    }

    // ── Guard: rules sit outside Introspection (the surface itself is the PublicAPI baseline) ──

    [Test]
    public async Task Introspection_DeclaresNoRule() {
        var declared = typeof(ITypeSystemRule).Assembly.GetTypes()
            .Where(static type => type.Namespace is { } ns && (ns == "Poly.Introspection" || ns.StartsWith("Poly.Introspection.", StringComparison.Ordinal)))
            .Where(static type => type != typeof(ITypeSystemRule) && typeof(ITypeSystemRule).IsAssignableFrom(type))
            .Select(static type => type.FullName);

        await Assert.That(declared).IsEmpty().Because("a rule's owner declares it, outside Introspection");
    }

    private static string Describe(ITypeConversion? conversion) => conversion is null
        ? "none"
        : $"{conversion.Kind} {conversion.SourceTypeDefinition.FullName}->{conversion.ResultTypeDefinition.FullName} {conversion.Method?.Name}";

    private static string Describe(ITypeOperator? op) => op is null
        ? "none"
        : $"{op.Kind} {op.DeclaringTypeDefinition.FullName}({string.Join(",", op.Parameters.Select(static p => p.ParameterTypeDefinition.FullName))})->{op.ResultTypeDefinition.FullName} {op.Method?.Name}";

    private interface IProbeRule : ITypeSystemRule;

    private sealed class ProbeRule : IProbeRule;

    private interface IOtherProbeRule : ITypeSystemRule;

    private sealed class BothRules : IProbeRule, IOtherProbeRule;
}