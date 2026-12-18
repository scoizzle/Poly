using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Extensions.CSharp;

/// <summary>
/// The C# spelling of the CLR's ground types: the keyword the language writes for a type (<c>int</c> for
/// <c>System.Int32</c>), or the short name it writes for one it has no keyword for (<c>DateTime</c>). A fact about C#,
/// so it lives with the reader and writer that use it; the keyword is a name the C# surface binds to a definition, not
/// an id shared with any other platform. The ground table itself is the neutral CLR system's (<see cref="ClrTypeSystem"/>).
/// </summary>
public static class CSharpTypeNames {
    /// <summary>The C# spelling of the ground type <paramref name="type"/>, or null when C# spells it by its name.</summary>
    public static string? SpellingOf(Type type) => ClrTypeSystem.Spell(type);

    /// <summary>The C# spelling of the ground type <paramref name="definition"/> is, or null.</summary>
    public static string? SpellingOf(ITypeDefinition definition) =>
        definition is ClrTypeDefinition clr ? SpellingOf(clr.RuntimeType) : null;

    /// <summary>The CLR type the type keyword <paramref name="keyword"/> names, or null when it is not one.</summary>
    public static Type? TypeOf(string keyword) => ClrTypeSystem.TypeOf(keyword);
}