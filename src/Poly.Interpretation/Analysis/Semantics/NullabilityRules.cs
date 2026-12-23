using Poly.Interpretation.Analysis.Nullability;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>
/// The language's reference-vs-value nullability facts, asked by the shared null-state flow pass
/// through <see cref="ITypeSystem.Rule{TRule}"/>. A type system answers which definitions are
/// references and what null state a declaration of a definition starts in; a system with no rule
/// answers <see cref="NullState.Unknown"/> (fail closed), and a value-type <c>Nullable&lt;T&gt;</c>
/// keeps its existing <see cref="ITypeSystem.NullableOf"/> meaning.
/// </summary>
public interface INullabilityRules : ITypeSystemRule {
    /// <summary>True when values of <paramref name="definition"/> are references whose null state the flow tracks.</summary>
    bool IsReferenceType(ITypeDefinition definition);

    /// <summary>
    /// The state a value declared with <paramref name="definition"/> starts in. <paramref name="annotated"/>
    /// is true when the source wrote an optional annotation (for example <c>T?</c> or Roslyn's annotated symbol).
    /// Returns <see cref="NullState.Unknown"/> when the system states no fact.
    /// </summary>
    NullState DeclaredNullState(ITypeDefinition definition, bool annotated);
}
