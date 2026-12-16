using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Introspection;

/// <summary>
/// What shape a type has is a rule of the system that owns the question (#998 T8): C#'s enums and value semantics, a
/// host's own rule; never a closed list of kinds, and the definition answers none of it.
/// </summary>
public class TypeShapeTests {
    private static ITypeDefinition Clr<T>() => ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(typeof(T));
    private static readonly Poly.Interpretation.CSharp.CSharpTypeSystem CSharp = Poly.Interpretation.CSharp.CSharpTypeSystem.Shared;

    [Test]
    public async Task ClrEnum_IsAnEnumByCSharpsRule() {
        await Assert.That(CSharp.IsEnumType(Clr<DayOfWeek>())).IsTrue();
        await Assert.That(CSharp.HasValueSemantics(Clr<DayOfWeek>())).IsTrue().Because("the answers are not exclusive");
        await Assert.That(CSharp.IsEnumType(Clr<int>())).IsFalse();
        await Assert.That(CSharp.IsEnumType(Clr<string>())).IsFalse();
    }

    [Test]
    public async Task ClrValueType_HasValueSemanticsByCSharpsRule_AndAReferenceTypeDoesNot() {
        await Assert.That(CSharp.HasValueSemantics(Clr<int>())).IsTrue();
        await Assert.That(CSharp.HasValueSemantics(Clr<DayOfWeek>())).IsTrue();
        await Assert.That(CSharp.HasValueSemantics(Clr<DateTimeOffset>())).IsTrue();
        await Assert.That(CSharp.HasValueSemantics(Clr<int?>())).IsTrue();
        await Assert.That(CSharp.HasValueSemantics(Clr<string>())).IsFalse();
        await Assert.That(CSharp.HasValueSemantics(Clr<Uri>())).IsFalse();
    }

    [Test]
    public async Task Declaration_CSharpStatesWhatItsFormDeclares() {
        var registry = new AstTypeRegistry();
        ITypeDefinition Declared(TypeDeclarationForm form) =>
            new AstTypeDefinition(new TypeDefinitionNode("T", Form: form), registry, CSharp);

        await Assert.That(CSharp.IsEnumType(Declared(TypeDeclarationForm.Enum))).IsTrue();
        await Assert.That(CSharp.HasValueSemantics(Declared(TypeDeclarationForm.Struct))).IsTrue();
        var @class = Declared(TypeDeclarationForm.Class);
        await Assert.That(CSharp.IsEnumType(@class)).IsFalse();
        await Assert.That(CSharp.HasValueSemantics(@class)).IsFalse();
    }

    [Test]
    public async Task HostWithNoClrTypes_AnswersAQuestionOfItsOwn_AsARuleOfItsSystem() {
        ITypeSystem ledger = new LedgerHost();
        var host = (LedgerHost)ledger;

        await Assert.That(ledger.Rule<LedgerHost.ILedgerRules>()).IsNotNull();
        await Assert.That(ledger.Rule<LedgerHost.ILedgerRules>()?.MinorUnits(host.Amount)).IsEqualTo(2)
            .Because("a type system answers a question no other system has heard of, as a rule of its own");
        await Assert.That(ledger.Rule<LedgerHost.ILedgerRules>()?.MinorUnits(host.Account)).IsNull();
        await Assert.That(CSharp.IsEnumType(host.Amount)).IsFalse();
        await Assert.That(CSharp.HasValueSemantics(host.Amount)).IsFalse();
        await Assert.That(Poly.Interpretation.CSharp.CSharpTypeSystem.Shared.Rule<LedgerHost.ILedgerRules>()).IsNull()
            .Because("a system is never asked a question it does not own");
    }

    [Test]
    public async Task Contract_DeclaresNoClosedListOfKinds() {
        var introspection = typeof(ITypeDefinition).Assembly.GetTypes()
            .Where(static type => type.Namespace == typeof(ITypeDefinition).Namespace)
            .Select(static type => type.Name).ToList();

        const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        await Assert.That(introspection).DoesNotContain("TypeKind");
        await Assert.That(introspection).DoesNotContain("PrimitiveAtom");
        await Assert.That(introspection).DoesNotContain("TypeFact").Because("what a type is, the definition answers");
        await Assert.That(typeof(ITypeDefinition).GetMethod("GetFact", any)).IsNull();
        await Assert.That(typeof(ITypeDefinition).GetProperty("Kind", any)).IsNull();
        await Assert.That(typeof(ITypeDefinition).GetProperty("PlatformAtom", any)).IsNull();
    }
}
