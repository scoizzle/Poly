using System.Reflection;

namespace Poly.Tests.Style;

/// <summary>
/// An <see cref="AnalysisResult"/> shares its metadata values with the context that produced them, so a published
/// value must not change. What a pass accumulates belongs in <see cref="AnalysisContext.GetOrAddState{TState}"/>.
/// This checks the value's own shape: every field is readonly and none is declared as a mutable collection.
/// </summary>
public class AnalysisMetadataImmutabilityTests {
    private static readonly Assembly[] Producers = [
        typeof(IAnalysisMetadata).Assembly,
        typeof(Poly.Interpretation.Interpreter).Assembly,
        typeof(Poly.DomainModeling.Ontology.Domain).Assembly,
        typeof(Poly.Extensions.Storage.StorageMappingMetadata).Assembly,
        typeof(Poly.Extensions.Http.HttpSurfaceMetadata).Assembly,
    ];

    private static readonly HashSet<Type> MutableCollections = [
        typeof(List<>), typeof(Dictionary<,>), typeof(HashSet<>), typeof(Stack<>), typeof(Queue<>),
        typeof(IList<>), typeof(ICollection<>), typeof(IDictionary<,>), typeof(ISet<>),
    ];

    [Test]
    public async Task PublishedMetadata_HasNoMutableMember() {
        var types = Producers.SelectMany(static assembly => assembly.GetTypes())
            .Where(static type => type is { IsClass: true, IsAbstract: false } && type.IsAssignableTo(typeof(IAnalysisMetadata)))
            .ToArray();
        var offenders = types.SelectMany(MutableMembers).Order(StringComparer.Ordinal).ToArray();

        await Assert.That(types.Length).IsGreaterThan(40).Because("the scan must see the shipped metadata types");
        await Assert.That(string.Join("; ", offenders)).IsEmpty();
    }

    private static IEnumerable<string> MutableMembers(Type type) {
        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var field in type.GetFields(Instance)) {
            // An init-only auto-property has a readonly backing field, so a settable one shows up here too.
            if (!field.IsInitOnly)
                yield return $"{type.FullName}.{field.Name} can be reassigned";
            if (field.FieldType.IsArray
                || field.FieldType.IsGenericType && MutableCollections.Contains(field.FieldType.GetGenericTypeDefinition()))
                yield return $"{type.FullName}.{field.Name} is a mutable collection";
        }
    }
}