using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Introspection;

public class ClrConstructorTests {
    [Test]
    public async Task FindMatchingConstructors_UsesParameterCompatibilityRules() {
        var registry = new ClrTypeDefinitionRegistry(ClrTypeSystem.Shared);
        var type = registry.GetTypeDefinition<ConstructorTarget>();
        var stringType = registry.GetTypeDefinition<string>();

        var constructors = type.FindMatchingConstructors([stringType], Poly.Extensions.CSharp.CSharpTypeSystem.Shared).ToList();

        await Assert.That(constructors).HasSingleItem();
        await Assert.That(constructors[0].Parameters.Count()).IsEqualTo(2);
        await Assert.That(constructors[0].Parameters.Last().IsOptional).IsTrue();
    }

    private sealed class ConstructorTarget {
        static ConstructorTarget() {
        }

        public ConstructorTarget() {
        }

        public ConstructorTarget(string name, int count = 0) {
            Name = name;
            Count = count;
        }

        private ConstructorTarget(Guid id) {
            Identifier = id;
        }

        public string? Name { get; }

        public int Count { get; }

        public Guid Identifier { get; }
    }
}