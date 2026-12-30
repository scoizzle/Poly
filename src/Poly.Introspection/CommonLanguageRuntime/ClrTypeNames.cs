namespace Poly.Introspection.CommonLanguageRuntime;

/// <summary>The host's spelling of a CLR type's simple name, for diagnostics that must not read CLR facts themselves.</summary>
public static class ClrTypeNames {
    /// <summary>The simple name of <typeparamref name="T"/>.</summary>
    public static string SimpleName<T>() => typeof(T).Name;
}
