using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Introspection;

public class ClrTypeDefinitionRegistryTests {
    [Test]
    public async Task GetTypeDefinition_ReturnsCorrectType() {
        var registry = new ClrTypeDefinitionRegistry(ClrTypeSystem.Shared);

        var intType = registry.GetTypeDefinition<int>();

        await Assert.That(intType.FullName).IsEqualTo("System.Int32");
    }

    [Test]
    public async Task GetTypeDefinition_ByName_ReturnsCorrectType() {
        var registry = new ClrTypeDefinitionRegistry(ClrTypeSystem.Shared);

        var intType = registry.GetTypeDefinition("System.Int32");

        await Assert.That(intType).IsNotNull();
        await Assert.That(intType!.Name).IsEqualTo("Int32");
    }

    [Test]
    public async Task GetDeferredTypeDefinitionResolver_ReturnsLazy() {
        var registry = new ClrTypeDefinitionRegistry(ClrTypeSystem.Shared);

        var lazyInt = registry.GetDeferredTypeDefinitionResolver(typeof(int));

        await Assert.That(lazyInt).IsNotNull();
        var intType = lazyInt.Value;
        await Assert.That(intType.FullName).IsEqualTo("System.Int32");
    }

    [Test]
    public async Task SharedRegistry_IsSingleton() {
        var registry1 = ClrTypeDefinitionRegistry.Shared;
        var registry2 = ClrTypeDefinitionRegistry.Shared;

        await Assert.That(registry1).IsEqualTo(registry2);
    }

    [Test]
    public async Task AddType_AddsTypeToRegistry() {
        var registry = new ClrTypeDefinitionRegistry(ClrTypeSystem.Shared);
        var stringType = registry.GetTypeDefinition<string>();

        // Remove and re-add
        registry.RemoveType(stringType);
        registry.AddType(stringType);

        var retrievedType = registry.GetTypeDefinition("System.String");
        await Assert.That(retrievedType).IsNotNull();
        await Assert.That(retrievedType).IsEqualTo(stringType);
    }

    [Test]
    public async Task AddType_ThrowsOnDuplicate() {
        var registry = new ClrTypeDefinitionRegistry(ClrTypeSystem.Shared);
        var stringType = registry.GetTypeDefinition<string>();

        await Assert.That(() => registry.AddType(stringType)).Throws<ArgumentException>();
    }

    [Test]
    public async Task RemoveType_RemovesTypeFromRegistry() {
        var registry = new ClrTypeDefinitionRegistry(ClrTypeSystem.Shared);
        var stringType = registry.GetTypeDefinition<string>();

        registry.RemoveType(stringType);

        // After removal, getting by string name should recreate it
        var retrievedType = registry.GetTypeDefinition("System.String");
        await Assert.That(retrievedType).IsNotNull();
        // But it should be a different instance
        await Assert.That(retrievedType).IsNotEqualTo(stringType);
    }

    [Test]
    public async Task RemoveType_ThrowsOnNonExistent() {
        var registry = new ClrTypeDefinitionRegistry(ClrTypeSystem.Shared);
        var stringType = registry.GetTypeDefinition<string>();

        registry.RemoveType(stringType);

        await Assert.That(() => registry.RemoveType(stringType)).Throws<ArgumentException>();
    }

    [Test]
    public async Task GetTypeDefinition_ByName_ReturnsNullOnInvalidType() {
        var registry = new ClrTypeDefinitionRegistry(ClrTypeSystem.Shared);

        var result = registry.GetTypeDefinition("NonExistent.InvalidType");
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task GetTypeDefinition_UnqualifiedCollectionName_ReturnsNull() {
        var registry = new ClrTypeDefinitionRegistry(ClrTypeSystem.Shared);

        await Assert.That(registry.GetTypeDefinition("IEnumerable")).IsNull();
        await Assert.That(registry.GetTypeDefinition("List")).IsNull();
        await Assert.That(registry.GetTypeDefinition("IReadOnlyList")).IsNull();
    }

    [Test]
    public async Task GetTypeDefinition_ByFullyQualifiedName_ResolvesGenericCollection() {
        var registry = new ClrTypeDefinitionRegistry(ClrTypeSystem.Shared);

        var list = registry.GetTypeDefinition("System.Collections.Generic.List`1");
        await Assert.That(list).IsNotNull();
        await Assert.That(list!.GetRuntimeType()).IsEqualTo(typeof(List<>));
    }

    [Test]
    public async Task GetTypeDefinition_TwoGenericParametersNamedT_AreDistinct() {
        var registry = new ClrTypeDefinitionRegistry(ClrTypeSystem.Shared);
        var firstParameter = typeof(FirstGeneric<>).GetGenericArguments()[0];
        var secondParameter = typeof(SecondGeneric<>).GetGenericArguments()[0];
        await Assert.That(firstParameter.Name).IsEqualTo("T");
        await Assert.That(secondParameter.Name).IsEqualTo("T");
        await Assert.That(firstParameter).IsNotSameReferenceAs(secondParameter);

        var firstT = registry.GetTypeDefinition(firstParameter);
        var secondT = registry.GetTypeDefinition(secondParameter);

        await Assert.That(firstT.GetRuntimeType()).IsEqualTo(firstParameter);
        await Assert.That(secondT.GetRuntimeType()).IsEqualTo(secondParameter);
        await Assert.That(firstT).IsNotSameReferenceAs(secondT);
        await Assert.That(registry.GetDeferredTypeDefinitionResolver(firstParameter).Value)
            .IsSameReferenceAs(firstT);
        await Assert.That(registry.GetDeferredTypeDefinitionResolver(secondParameter).Value)
            .IsSameReferenceAs(secondT);
    }

    private sealed class FirstGeneric<T>;
    private sealed class SecondGeneric<T>;
}