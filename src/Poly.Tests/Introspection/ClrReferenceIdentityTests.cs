using Poly.Extensions.CSharp;
using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using Poly.Interpretation;
namespace Poly.Tests.Introspection;

/// <summary>
/// A type reference the CLR host mints carries the platform's definition, not a spelling of its name: two types that
/// share a full name are still different types, and an implementer is assignable to the interface it implements. The
/// string form is what a reference prints, never what it means.
/// </summary>
public class ClrReferenceIdentityTests {
    [Test]
    public async Task Of_PlainType_CarriesTheProvidersDefinition() {
        var reference = TypeReference.To(typeof(string));

        await Assert.That(reference).IsTypeOf<TypeDefinitionReference>();
        var stated = ((TypeDefinitionReference)reference).TypeDefinition;
        await Assert.That(TypeDefinitionExtensions.IsSameType(stated, ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(typeof(string))))
            .IsTrue().Because("a minted reference states the provider's definition, not a name to resolve again");
    }

    [Test]
    public async Task Of_GenericType_CarriesTheClosedDefinition() {
        var reference = TypeReference.To(typeof(Func<int, string>));

        await Assert.That(reference).IsTypeOf<TypeDefinitionReference>();
        var stated = ((TypeDefinitionReference)reference).TypeDefinition;
        await Assert.That(stated.TryGetRuntimeType(out var runtime) && runtime == typeof(Func<int, string>))
            .IsTrue();
    }

    [Test]
    public async Task Of_NullableType_KeepsTheOptionalShapeOverItsUnderlyingDefinition() {
        var reference = TypeReference.To(typeof(int?));

        await Assert.That(reference).IsTypeOf<OptionalTypeReference>();
        await Assert.That(((OptionalTypeReference)reference).InnerType).IsTypeOf<TypeDefinitionReference>();
    }

    [Test]
    public async Task Assignability_AsksTheDefinition_NotTheName() {
        var disposable = ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(typeof(IDisposable));

        ITypeDefinition sameName = new ForeignDefinition("System", "IDisposable");
        await Assert.That(TypeDefinitionExtensions.IsAssignableByHierarchy(disposable, sameName)).IsFalse()
            .Because("a definition from another platform with the same full name is not the interface");

        ITypeDefinition implementer = new ForeignDefinition("App", "AppDisposable", [disposable]);
        await Assert.That(TypeDefinitionExtensions.IsAssignableByHierarchy(disposable, implementer)).IsTrue()
            .Because("an implementer of the interface has the interface's shape, which a name comparison cannot see");
    }

    [Test]
    public async Task Denotes_AnImplementerOfThePort_IsTrue() {
        var implementer = TypeReference.To(typeof(ForeignDisposable));
        await Assert.That(implementer.Denotes(typeof(IDisposable))).IsTrue()
            .Because("a parameter typed as an implementer of the interface takes the interface");
    }

    [Test]
    public async Task Denotes_ASpelledName_IsFalse() {
        var spelled = new NamedTypeReference("IDisposable", "System");
        await Assert.That(spelled.Denotes(typeof(IDisposable))).IsFalse()
            .Because("a name is not a type: only a stated definition denotes one");
        await Assert.That(TypeReference.To<string>().Denotes(typeof(IDisposable))).IsFalse();
        await Assert.That(TypeReference.To<IDisposable>().Denotes(typeof(IDisposable))).IsTrue();
    }

    /// <summary>A definition from another platform: identity is its own reference, so a same-named definition from
    /// elsewhere is a different type.</summary>
    private sealed class ForeignDisposable : IDisposable {
        public void Dispose() { }
    }

    private sealed class ForeignDefinition(
        string ns, string name, IReadOnlyList<ITypeDefinition>? interfaces = null) : ITypeDefinition {
        public string Name => name;
        public string? Namespace => ns;
        public ITypeDefinition? BaseType => null;
        public IEnumerable<ITypeDefinition> Interfaces => interfaces ?? [];
        public IEnumerable<IParameter> GenericParameters => [];
        public IEnumerable<ITypeMember> Members => [];
        public IEnumerable<ITypeOperator> Operators => [];
        public ITypeSystem System => Poly.Tests.TestHelpers.TestTypeSystem.Instance;
        IEnumerable<ITypeConversion> ITypeDefinition.Conversions => [];
    }
}