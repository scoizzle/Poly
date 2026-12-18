using Poly.Introspection;

namespace Poly.DomainModeling.Meaning;

/// <summary>The domain's vocabulary question: which canonical word binds a definition.</summary>
public static class DomainTypeWords {
    /// <summary>The canonical domain word that binds <paramref name="definition"/>, or null when no word binds it.</summary>
    public static string? WordOf(ITypeDefinition? definition) => DomainTypeSystem.WordOf(definition);
}
