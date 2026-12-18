using Poly.Extensions.Storage;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Extensions.CSharp;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Introspection;

/// <summary>
/// A definition belongs to the system that made it, and identity and element type are that system's rules (#998 T9,
/// decision §2.4). The pins hold today's answers so the move does not change one.
/// </summary>
public class TypeSystemOwnershipTests {
    private static readonly CSharpTypeSystem CSharp = CSharpTypeSystem.Shared;
    private static ITypeDefinition Clr(Type type) => ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(type);

    [Test]
    [Arguments(typeof(List<int>), "Int32")]
    [Arguments(typeof(byte[]), "Byte")]
    [Arguments(typeof(int[]), "Int32")]
    [Arguments(typeof(System.Collections.IEnumerable), "Object")]
    [Arguments(typeof(Dictionary<string, int>), "KeyValuePair`2")]
    [Arguments(typeof(string), "Char")]
    public async Task ElementType_IsCSharpsRule(Type type, string element) =>
        await Assert.That(CSharp.ElementType(Clr(type))?.Name).IsEqualTo(element);

    [Test]
    [Arguments(typeof(int))]
    [Arguments(typeof(Uri))]
    public async Task ElementType_OfANonSequence_IsNull(Type type) =>
        await Assert.That(CSharp.ElementType(Clr(type))).IsNull();

    [Test]
    public async Task Identity_ADeclaredCollection_IsNotTheClrCollection() {
        var declared = new AstCollectionTypeDefinition(Clr(typeof(int)), CollectionKind.List);

        await Assert.That(TypeDefinitionExtensions.IsSameType(declared, Clr(typeof(List<int>)))).IsFalse();
        await Assert.That(TypeDefinitionExtensions.IsSameType(declared, new AstCollectionTypeDefinition(Clr(typeof(int)), CollectionKind.List)))
            .IsTrue().Because("two synthetic collections of one kind and element are one type");
    }

    [Test]
    public async Task Identity_AWordBoundThroughALayer_IsTheTargetsDefinition() {
        var domain = new DomainTypeSystem(new DomainTypeMap(), CSharp);

        await Assert.That(TypeDefinitionExtensions.IsSameType(domain.Bind("Int32")!, CSharp.Bind("int")!)).IsTrue();
        await Assert.That(TypeDefinitionExtensions.IsSameType(domain.Bind("Number")!, CSharp.Bind("int")!)).IsFalse();
    }

    [Test]
    public async Task DomainWord_BindsThroughCSharpsSpelling_ToAPreludeDefinitionOnly() {
        // #998 S3: a domain word resolves to its canonical neutral word (or a target-spelling override), which binds
        // a prelude definition, never a type outside the prelude: Binary's `byte[]` binds.
        var domain = new DomainTypeSystem(new DomainTypeMap(), CSharp);
        await Assert.That(domain.Bind("Binary")).IsSameReferenceAs(Clr(typeof(byte[])));
        await Assert.That(domain.Bind("Number")).IsSameReferenceAs(Clr(typeof(long)));
        await Assert.That(domain.Bind("Uuid")).IsSameReferenceAs(Clr(typeof(Guid)));
        await Assert.That(domain.Bind("Uri")).IsNull().Because("System.Uri is no prelude definition, so a name C# could resolve binds nothing");

        var maps = new DomainTypeMap();
        maps.Override("Number", "short");
        maps.Override("Stamp", "DateTime");
        var overridden = new DomainTypeSystem(maps, CSharp);
        await Assert.That(overridden.Bind("Number")).IsNull().Because("short is C#'s, but the prelude holds no Int16");
        await Assert.That(overridden.Bind("Stamp")).IsSameReferenceAs(Clr(typeof(DateTime)));

        await Assert.That(domain.Bind("short")).IsNull();
    }

    [Test]
    public async Task DomainTypeMap_TargetSpelling_AsksTheTarget() {
        var map = new Poly.DomainModeling.Meaning.DomainTypeMap();
        await Assert.That(map.TargetSpelling("Number", CSharp)).IsEqualTo("long");
        await Assert.That(new Poly.DomainModeling.Meaning.DomainTypeMap().TargetSpelling("Number", ClrTypeSystem.Shared))
            .IsNull().Because("the neutral CLR system spells no definition");
        Poly.DomainModeling.Libraries.Temporal.TemporalTypeMaps.Apply(map);
        await Assert.That(map.TargetSpelling("Date", CSharp)).IsEqualTo("DateOnly");
    }

    [Test]
    public async Task ImplicitUsings_AreCSharps_NeverTheDomainLanguages() {
        // #998 S2b: C#'s implicit usings are C#'s rule. The domain language layers on C# but imports no host namespace, so a
        // bare host name (File, Environment) never binds beneath a domain analysis.
        var domain = new DomainTypeSystem(new DomainTypeMap(), CSharp);

        await Assert.That(CSharp.Rule<IImplicitUsings>()?.Namespaces).IsNotNull();
        await Assert.That(CSharp.Rule<IImplicitUsings>()!.Namespaces).Contains("System");
        await Assert.That(domain.Rule<IImplicitUsings>()?.Namespaces).IsNotNull();
        await Assert.That(domain.Rule<IImplicitUsings>()!.Namespaces).IsEmpty()
            .Because("the domain answers the question itself rather than inheriting C#'s");
        await Assert.That(new LedgerHost().Rule<IImplicitUsings>()).IsNull();
    }

    [Test]
    public async Task Identity_AcrossSystems_IsNeverTheSame() {
        var ledger = new LedgerHost();

        await Assert.That(TypeDefinitionExtensions.IsSameType(ledger.Amount, Clr(typeof(decimal)))).IsFalse();
        await Assert.That(TypeDefinitionExtensions.IsSameType(Clr(typeof(decimal)), ledger.Amount)).IsFalse();
        await Assert.That(TypeDefinitionExtensions.IsSameType(ledger.Amount, ledger.Amount)).IsTrue();
    }

    [Test]
    public async Task Identity_AFreshClrRegistrysDefinition_IsItsOwn() {
        // CLR definitions compare by reference: a definition from another registry instance is not the shared one's.
        var fresh = new ClrTypeDefinitionRegistry(ClrTypeSystem.Shared).GetTypeDefinition(typeof(int));

        await Assert.That(TypeDefinitionExtensions.IsSameType(fresh, Clr(typeof(int)))).IsFalse();
        await Assert.That(TypeDefinitionExtensions.IsSameType(Clr(typeof(int)), Clr(typeof(int)))).IsTrue();
    }
}