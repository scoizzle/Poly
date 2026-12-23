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

    /// <summary>True when a text value is accepted for a parameter of the enumeration <paramref name="definition"/>
    /// (a projected or modeled enumeration whose values are member-name strings); a runtime-backed enumeration
    /// answers false.</summary>
    bool AcceptsTextForEnumeration(ITypeDefinition definition) => false;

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

    /// <summary>True when <paramref name="definition"/> is this system's null-literal source form. A system that
    /// states its own null form overrides this; the shared bare-null definition is the default.</summary>
    bool IsNullLiteral(ITypeDefinition definition) => definition is NullLiteralTypeDefinition;
}

/// <summary>
/// The language's compound-assignment verdict (C# §12.21.4): which operators may compound-assign, and which
/// operators are predefined so the explicit-result branch may apply. Shared analysis asks this rule and owns only the
/// generic conversion checks.
/// </summary>
public interface ICompoundAssignmentRules : ITypeSystemRule {
    /// <summary>True when <paramref name="kind"/> is a compound-assignable binary operator in this language.</summary>
    bool IsCompoundAssignable(OperatorKind kind);

    /// <summary>True when the operator is predefined for this destination and right operand, so a language may apply
    /// its explicit-result conversion rule.</summary>
    bool IsPredefinedOperator(
        ITypeSystem system, OperatorKind kind, ITypeDefinition destinationType, ITypeDefinition rightType);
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

    /// <summary>True when an implicit conversion crosses language type families (for example C# boxing or a PL/SQL
    /// text-to-number conversion), so shared analysis can emit the conversion diagnostic.</summary>
    bool IsCrossFamilyConversion(ConversionMetadata conversion) => false;
}

/// <summary>
/// The language's generic-method type-argument inference (C# §12.6.3.2): given the method's type-parameter markers and
/// its declared parameter types (expressed over those markers), infer one concrete type argument per marker from the
/// argument types. The shared analysis pass asks this rule and owns candidate selection and diagnostics; the language
/// owns unification and bound selection.
/// </summary>
public interface IGenericMethodInferenceRules : ITypeSystemRule {
    /// <summary>The inferred type arguments in declaration order, or null when inference fails (with
    /// <paramref name="failureMessage"/> naming why).</summary>
    IReadOnlyList<ITypeDefinition>? InferTypeArguments(
        ITypeSystem system,
        IReadOnlyList<ITypeDefinition> typeParameters,
        IReadOnlyList<ITypeDefinition> parameterTypes,
        IReadOnlyList<ITypeDefinition?> argumentTypes,
        out string? failureMessage);

    /// <summary>Closes a generic method over <paramref name="typeArguments"/>, or returns null with a reason when the
    /// language/platform rejects the instantiation (for example a violated constraint).</summary>
    ITypeMethod? CloseGenericMethod(
        ITypeSystem system,
        ITypeMethod method,
        IReadOnlyList<ITypeDefinition> typeArguments,
        out string? failureMessage);
}
