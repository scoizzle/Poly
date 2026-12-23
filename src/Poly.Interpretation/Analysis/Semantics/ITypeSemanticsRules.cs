namespace Poly.Interpretation.Analysis.Semantics;

using Poly.Introspection;

/// <summary>
/// The closed primitive shapes a language rule may report for a definition. Neutral names: the rule owner maps its own
/// vocabulary (C#'s <c>SimpleType</c>, for example) to these facts, and the analysis passes read only the facts.
/// </summary>
public enum PrimitiveShape {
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
public interface ITypeShapeRules : ITypeSystemRule {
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
public interface IShiftCountRules : ITypeSystemRule {
    /// <summary>True when a shift count of <paramref name="definition"/> is the target's wider-integer policy case.</summary>
    bool IsWiderIntegerCount(ITypeDefinition definition);
}

/// <summary>
/// The neutral implicit numeric-conversion question the compatibility pass asks before rewriting a native-integer
/// assignment or cast: the target's additional implicit conversion kind, or null when none applies.
/// </summary>
public interface INumericConversionRules : ITypeSystemRule {
    /// <summary>The implicit conversion kind the target's numeric rule adds from <paramref name="source"/> to
    /// <paramref name="destination"/>, or null when it adds none.</summary>
    ConversionOperatorKind? ImplicitConversion(ITypeDefinition destination, ITypeDefinition source, ITypeSystem system);
}

/// <summary>
/// The target's verdict for a bare null-literal conversion: a null literal has no runtime type, so only the language
/// system says whether (and as what kind) it converts to <paramref name="target"/>. A system with no null literal
/// answers null rather than inheriting another language's rule.
/// </summary>
public interface INullLiteralConversionRules : ITypeSystemRule {
    /// <summary>The implicit conversion kind from a bare null literal to <paramref name="target"/>, or null when the
    /// target accepts no null literal.</summary>
    Poly.Interpretation.Analysis.Semantics.ConversionKind? NullLiteralConversion(ITypeDefinition target);
}

/// <summary>
/// The language's implicit constant-expression conversions: a constant of <paramref name="source"/> may convert to
/// <paramref name="target"/> as a standard implicit conversion because its value fits. A system with no such rule
/// answers null rather than inheriting another language's constant-expression rules.
/// </summary>
public interface IConstantConversionRules : ITypeSystemRule {
    /// <summary>The implicit conversion kind from a constant of <paramref name="source"/> to
    /// <paramref name="target"/>, or null when no constant-expression conversion applies.</summary>
    Poly.Interpretation.Analysis.Semantics.ConversionKind? ConstantConversion(
        ITypeDefinition source, ITypeDefinition target, object constant, ITypeSystem system);
}

/// <summary>
/// The language's better-conversion-target tie rule between two applicable conversion targets when neither converts
/// implicitly to the other: positive when <paramref name="first"/> is the better target, negative when
/// <paramref name="second"/> is, and zero when the language states no preference. A system with no rule answers zero.
/// </summary>
public interface IBetterConversionTargetRules : ITypeSystemRule {
    /// <summary>The language's comparison of <paramref name="first"/> and <paramref name="second"/> as conversion
    /// targets: positive for the first, negative for the second, zero for a tie.</summary>
    int CompareConversionTargets(ITypeDefinition first, ITypeDefinition second, ITypeSystem system);
}

/// <summary>
/// The language's own name for a conversion the shared rule table already classified, and what that conversion can do to
/// a value. The category set is open: each language prefixes its own (<c>csharp.numeric.lossy</c>,
/// <c>plsql.char-to-number</c>). The rule describes; it never decides whether a conversion exists or its kind.
/// </summary>
public interface IConversionCategoryRule : ITypeSystemRule {
    /// <summary>The category and traits of <paramref name="conversion"/>, whose <see cref="ConversionMetadata.Category"/>
    /// is not stated yet.</summary>
    /// <param name="conversion">The classified conversion: its types, kinds, method, constant and whether it is implicit.</param>
    /// <param name="system">The type system the analysis decided by.</param>
    (string Category, ConversionTraits Traits) Categorize(ConversionMetadata conversion, ITypeSystem system);
}
