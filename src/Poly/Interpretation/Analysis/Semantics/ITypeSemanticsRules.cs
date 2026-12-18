namespace Poly.Interpretation.Analysis.Semantics;

using Poly.Introspection;

/// <summary>
/// The closed primitive shapes a language rule may report for a definition. Neutral names: the rule owner maps its own
/// vocabulary (C#'s <c>SimpleType</c>, for example) to these facts, and the analysis passes read only the facts.
/// </summary>
internal enum PrimitiveShape {
    Boolean,
    Character,
    SByte,
    Byte,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    NativeInt,
    NativeUInt,
    Float32,
    Float64,
    Decimal,
}

/// <summary>
/// The neutral type-classification questions the semantic passes ask (<see cref="ITypeSystem.Rule{TRule}"/>): the
/// primitive shape of a definition, whether it is an enum or has value semantics, and its keyword spelling. A language
/// system implements this rule; a target that is not that language answers none (fail closed).
/// </summary>
internal interface ITypeShapeRules : ITypeSystemRule {
    /// <summary>The primitive shape <paramref name="definition"/> is, or null.</summary>
    PrimitiveShape? ShapeOf(ITypeDefinition definition);

    /// <summary>True when <paramref name="definition"/> is an enum type.</summary>
    bool IsEnumType(ITypeDefinition definition);

    /// <summary>True when <paramref name="definition"/> is a value type.</summary>
    bool HasValueSemantics(ITypeDefinition definition);

    /// <summary>The language keyword <paramref name="definition"/> is spelled by, or null.</summary>
    string? KeywordOf(ITypeDefinition definition);
}

/// <summary>
/// The neutral shift-count policy question: whether <paramref name="definition"/> is a wider integer the shift policy
/// converts to <c>int</c> unchecked, as the target language defines.
/// </summary>
internal interface IShiftCountRules : ITypeSystemRule {
    /// <summary>True when a shift count of <paramref name="definition"/> is the target's wider-integer policy case.</summary>
    bool IsWiderIntegerCount(ITypeDefinition definition);
}

/// <summary>
/// The neutral implicit numeric-conversion question the compatibility pass asks before rewriting a native-integer
/// assignment or cast: the target's additional implicit conversion kind, or null when none applies.
/// </summary>
internal interface INumericConversionRules : ITypeSystemRule {
    /// <summary>The implicit conversion kind the target's numeric rule adds from <paramref name="source"/> to
    /// <paramref name="destination"/>, or null when it adds none.</summary>
    ConversionOperatorKind? ImplicitConversion(ITypeDefinition destination, ITypeDefinition source, ITypeSystem system);
}
