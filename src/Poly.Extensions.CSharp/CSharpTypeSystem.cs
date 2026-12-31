using System.Collections.Frozen;

using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Extensions.CSharp;

/// <summary>
/// C# over the CLR: the CLR supplies the definitions (reflection), C# supplies the words (its type keywords) and the
/// rules (the C# standard's conversions, promotion and operators). One shared instance backs every CLR definition.
/// It decides every pair it is asked about, whichever system an operand comes from (#998 T3): it reads what both types
/// declare and applies C#'s rules; a foreign definition's own answer never decides. Its rules for its own definitions
/// live here or in the CLR host's internals it calls (#998 T9: the definitions answer none of them).
/// </summary>
public sealed class CSharpTypeSystem : ITypeSystem,
    Poly.Interpretation.Analysis.Semantics.ITypeShapeRules,
    Poly.Interpretation.Analysis.Semantics.IShiftCountRules,
    Poly.Interpretation.Analysis.Semantics.INumericConversionRules,
    Poly.Interpretation.Analysis.Semantics.INullabilityRules,
    Poly.Interpretation.Analysis.Semantics.IImplicitUsings,
    Poly.Interpretation.Analysis.Semantics.IPatternRules,
    Poly.Interpretation.Analysis.Semantics.IFailurePathRules {
    public static CSharpTypeSystem Shared { get; } = new();

    internal CSharpTypeSystem() {
        Rules.Add<Poly.DomainModeling.Analysis.IReservedNameProvider>(CSharpReservedNames.Instance);
        Rules.Add<Poly.Interpretation.Analysis.Semantics.IConversionCategoryRule>(CSharpConversionCategories.Instance);
        Rules.Add<Poly.Interpretation.Analysis.Semantics.INullLiteralConversionRules>(CSharpNullLiteralRules.Instance);
        Rules.Add<Poly.Interpretation.Analysis.Semantics.IConstantConversionRules>(CSharpConstantConversionRules.Instance);
        Rules.Add<Poly.Interpretation.Analysis.Semantics.ICompoundAssignmentRules>(CSharpCompoundAssignmentRules.Instance);
        Rules.Add<Poly.Interpretation.Analysis.Semantics.IGenericMethodInferenceRules>(CSharpGenericMethodInferenceRules.Instance);
    }

    public TypeSystemRules Rules { get; } = new();

    /// <summary>C# layers its rules over the neutral CLR system that owns the CLR and AST-collection definitions.</summary>
    public ITypeSystem? Target => ClrTypeSystem.Shared;

    public IReadOnlyList<ITypeSource> Sources { get; } = [ClrTypeDefinitionRegistry.Shared];

    /// <summary>A qualified name through the CLR registry. A bare name is a scope's to bind (#998 S2b), so it resolves to
    /// nothing here.</summary>
    public ITypeDefinition? Resolve(string qualifiedName) =>
        ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(qualifiedName);

    /// <summary>The SDK's implicit global usings (<c>Microsoft.NET.Sdk</c> with <c>ImplicitUsings</c> enabled), which a
    /// C# scope imports with no directive (#998 S2b, owner Q2).</summary>
    public IReadOnlyList<string> Namespaces { get; } = [
        "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading",
        "System.Threading.Tasks",
    ];

    public ITypeDefinition? Bind(string word) =>
        CSharpTypeNames.TypeOf(word) is { } type ? ClrTypeDefinitionRegistry.Shared.GetTypeDefinition(type) : null;

    public string? Spell(ITypeDefinition definition) => CSharpTypeNames.SpellingOf(definition);

    /// <summary>
    /// C#'s identity (#998 T9, moved from the definitions): a CLR definition and a declared type are the same only as
    /// the same object; a synthetic collection and a generic parameter answer through the body an analysis layer shares
    /// (#998 T12c, <see cref="Poly.AbstractSyntax.Analysis.AstTypeIdentity"/>).
    /// </summary>
    public bool IsSame(ITypeDefinition a, ITypeDefinition b) =>
        Poly.AbstractSyntax.Analysis.AstTypeIdentity.IsSame(a, b);

    /// <summary>The CLR's nullable form wraps its underlying type; C#'s declarations and foreign definitions wrap nothing
    /// (#998 T9).</summary>
    public ITypeDefinition? NullableOf(ITypeDefinition definition) =>
        definition is ClrTypeDefinition clr ? clr.NullableOf : null;

    /// <summary>
    /// C#'s element type of a sequence: a collection's positional indexer (an <c>Item</c> whose parameters are all C#'s
    /// fixed-width integers; the fewest parameters, then one that does not return <c>object</c>), else the sequence's
    /// element (#998 T6c: the pick is C#'s rule, asked of its own simple types and words).
    /// </summary>
    public ITypeDefinition? ElementType(ITypeDefinition definition) {
        ArgumentNullException.ThrowIfNull(definition);
        var top = Bind("object");
        var positional = definition.Properties
            .Where(static property => property.Name == "Item" && property.Parameters.Any())
            .Select(property => new {
                Property = property,
                Parameters = property.Parameters.ToArray(),
                ReturnsObject = top is not null && IsSame(top, property.MemberTypeDefinition)
            })
            .Where(candidate => candidate.Parameters.All(parameter => SimpleTypeOf(parameter.ParameterTypeDefinition)
                is SimpleType.SByte or SimpleType.Byte or SimpleType.Short or SimpleType.UShort
                or SimpleType.Int or SimpleType.UInt or SimpleType.Long or SimpleType.ULong))
            .OrderBy(static candidate => candidate.Parameters.Length)
            .ThenBy(static candidate => candidate.ReturnsObject)
            .FirstOrDefault();
        if (positional is not null && IsCollectionShape(definition))
            return positional.Property.MemberTypeDefinition;
        return SequenceElementType(definition);
    }

    /// <summary>C#'s identity and reference conversions without a conversion applied: the CLR host's body for its own
    /// definitions (variance, array covariance, the lift into <c>T?</c>, the box into <c>object</c>), else the declared
    /// hierarchy (#998 T9).</summary>
    // A sequence shape (#998 T9, merged into ElementType): the CLR host's own (an array or a closed IEnumerable<>, not a
    // primitive, so byte[] stays binary) or a declared synthetic collection; anything else, a foreign definition
    // included, is no C# sequence.
    private static bool IsCollectionShape(ITypeDefinition definition) => definition switch {
        ClrTypeDefinition clr => clr.IsCollectionShape,
        Poly.AbstractSyntax.Analysis.AstCollectionTypeDefinition => true,
        _ => false,
    };

    private static ITypeDefinition? SequenceElementType(ITypeDefinition definition) => definition switch {
        ClrTypeDefinition clr => clr.SequenceElementType,
        Poly.AbstractSyntax.Analysis.AstCollectionTypeDefinition collection => collection.ElementType,
        _ => null,
    };

    public bool IsAssignableWithoutConversion(ITypeDefinition destination, ITypeDefinition source) =>
        destination is ClrTypeDefinition clr
            ? clr.AssignsWithoutConversion(source)
            : TypeDefinitionExtensions.IsAssignableByHierarchy(destination, source);

    /// <summary>Into C#'s own definition, its door (built-in rules plus both ends' declared conversions). Into a foreign
    /// definition, only a conversion either end declares with a method: a foreign system's own built-in conversion is not
    /// a C# conversion.</summary>
    public ITypeConversion? Conversion(ITypeDefinition source, ITypeDefinition destination) =>
        destination is ClrTypeDefinition clr
            ? CSharpBuiltIns.ConversionInto(clr, source)
            : Poly.Interpretation.Analysis.Semantics.ModeledConversions.Find(source, destination);

    /// <summary>C#'s operator selection over the operators both operands declare, with applicability decided by this
    /// system's <see cref="Conversion"/>.</summary>
    public ITypeOperator? Operator(OperatorKind kind, ITypeDefinition left, ITypeDefinition? right) {
        ArgumentNullException.ThrowIfNull(left);
        var arity = OperatorShape.ArityOf(kind);
        if (arity == 2)
            ArgumentNullException.ThrowIfNull(right);
        else if (right is not null)
            throw new ArgumentException($"Operator '{kind}' is unary; a right operand was given.", nameof(right));
        return ClrOperatorResolution.Resolve(left, kind, right, Conversion, OfferedBy);
    }

    /// <summary>The candidates C# offers for <paramref name="definition"/> beside <paramref name="other"/> (#998 T10): for a
    /// CLR definition, C#'s built-ins and its declared operators; for any other, the operators it declares.</summary>
    private static IEnumerable<ITypeOperator> OfferedBy(ITypeDefinition definition, OperatorKind kind, ITypeDefinition? other) =>
        definition is ClrTypeDefinition clr
            ? CSharpBuiltIns.OperatorsBeside(clr, kind, other)
            : definition.Operators.Where(o => o.Kind == kind);

    public TRule? Rule<TRule>() where TRule : class, ITypeSystemRule =>
        Rules.Find<TRule>() ?? this as TRule ?? Target?.Rule<TRule>();

    // ── The neutral type-semantics rules, answered for C#'s own definitions (#998 T6a) ──

    private static readonly FrozenDictionary<Type, SimpleType> SimpleTypes = new Dictionary<Type, SimpleType> {
        [typeof(bool)] = SimpleType.Bool,
        [typeof(char)] = SimpleType.Char,
        [typeof(sbyte)] = SimpleType.SByte,
        [typeof(byte)] = SimpleType.Byte,
        [typeof(short)] = SimpleType.Short,
        [typeof(ushort)] = SimpleType.UShort,
        [typeof(int)] = SimpleType.Int,
        [typeof(uint)] = SimpleType.UInt,
        [typeof(long)] = SimpleType.Long,
        [typeof(ulong)] = SimpleType.ULong,
        [typeof(nint)] = SimpleType.NInt,
        [typeof(nuint)] = SimpleType.NUInt,
        [typeof(float)] = SimpleType.Float,
        [typeof(double)] = SimpleType.Double,
        [typeof(decimal)] = SimpleType.Decimal,
    }.ToFrozenDictionary();

    /// <summary>The C# simple type of a CLR definition; a declared or foreign definition is none.</summary>
    internal SimpleType? SimpleTypeOf(ITypeDefinition definition) =>
        definition is ClrTypeDefinition clr ? SimpleTypeOf(clr.RuntimeType) : null;

    /// <summary>The C# simple type a CLR runtime type denotes; any other type is none.</summary>
    internal static SimpleType? SimpleTypeOf(Type? type) =>
        type is not null && SimpleTypes.TryGetValue(type, out var simple) ? simple : null;

    /// <summary>C#'s reference-vs-value nullability: CLR value types are not references; a declaration
    /// is a reference unless it is an enum or struct, and an annotated reference is maybe null while
    /// an unannotated one is non-null (nullable context enabled). A value-type <c>Nullable&lt;T&gt;</c>
    /// stays maybe null without changing its <see cref="NullableOf"/> meaning.</summary>
    public bool IsReferenceType(ITypeDefinition definition) {
        ArgumentNullException.ThrowIfNull(definition);
        return definition switch {
            ClrTypeDefinition clr => !clr.RuntimeType.IsValueType && Nullable.GetUnderlyingType(clr.RuntimeType) is null,
            Poly.AbstractSyntax.Analysis.AstTypeDefinition declared => declared.Form
                is not (Poly.AbstractSyntax.Nodes.TypeDeclarationForm.Enum or Poly.AbstractSyntax.Nodes.TypeDeclarationForm.Struct),
            _ => false,
        };
    }

    public Poly.Interpretation.Analysis.Nullability.NullState DeclaredNullState(
        ITypeDefinition definition, bool annotated) {
        ArgumentNullException.ThrowIfNull(definition);
        if (!IsReferenceType(definition)) {
            if (definition is ClrTypeDefinition clr)
                return Nullable.GetUnderlyingType(clr.RuntimeType) is not null
                    ? Poly.Interpretation.Analysis.Nullability.NullState.MaybeNull
                    : Poly.Interpretation.Analysis.Nullability.NullState.NotNull;
            if (definition is Poly.AbstractSyntax.Analysis.AstTypeDefinition declared
                && declared.Form is Poly.AbstractSyntax.Nodes.TypeDeclarationForm.Enum
                    or Poly.AbstractSyntax.Nodes.TypeDeclarationForm.Struct)
                return Poly.Interpretation.Analysis.Nullability.NullState.NotNull;
            return Poly.Interpretation.Analysis.Nullability.NullState.Unknown;
        }
        return annotated
            ? Poly.Interpretation.Analysis.Nullability.NullState.MaybeNull
            : Poly.Interpretation.Analysis.Nullability.NullState.NotNull;
    }

    /// <summary>A CLR enum, or a declaration written as an enum.</summary>
    public bool IsEnumType(ITypeDefinition definition) => definition switch {
        ClrTypeDefinition clr => clr.RuntimeType.IsEnum,
        Poly.AbstractSyntax.Analysis.AstTypeDefinition declared => declared.Form == Poly.AbstractSyntax.Nodes.TypeDeclarationForm.Enum,
        _ => false,
    };

    /// <summary>An enum written as a declaration (the projected/modeled enumerations) accepts text values of its
    /// member names; a CLR enum parameter does not (C# CS1503).</summary>
    bool Poly.Interpretation.Analysis.Semantics.ITypeShapeRules.AcceptsTextForEnumeration(ITypeDefinition definition) =>
        definition is Poly.AbstractSyntax.Analysis.AstTypeDefinition { Form: Poly.AbstractSyntax.Nodes.TypeDeclarationForm.Enum };

    /// <summary>A CLR value type, or a declaration written as a struct (a declared enum states no value semantics, as
    /// before).</summary>
    public bool HasValueSemantics(ITypeDefinition definition) => definition switch {
        ClrTypeDefinition clr => clr.RuntimeType.IsValueType,
        Poly.AbstractSyntax.Analysis.AstTypeDefinition declared => declared.Form == Poly.AbstractSyntax.Nodes.TypeDeclarationForm.Struct,
        _ => false,
    };

    Poly.Interpretation.Analysis.Semantics.PrimitiveShape? Poly.Interpretation.Analysis.Semantics.ITypeShapeRules.ShapeOf(ITypeDefinition definition) =>
        ShapeOf(definition);

    internal Poly.Interpretation.Analysis.Semantics.PrimitiveShape? ShapeOf(ITypeDefinition definition) =>
        SimpleTypeOf(definition) is { } simple
            ? simple switch {
                SimpleType.Bool => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.Boolean,
                SimpleType.Char => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.Character,
                SimpleType.SByte => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.SByte,
                SimpleType.Byte => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.Byte,
                SimpleType.Short => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.Int16,
                SimpleType.UShort => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.UInt16,
                SimpleType.Int => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.Int32,
                SimpleType.UInt => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.UInt32,
                SimpleType.Long => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.Int64,
                SimpleType.ULong => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.UInt64,
                SimpleType.NInt => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.NativeInt,
                SimpleType.NUInt => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.NativeUInt,
                SimpleType.Float => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.Float32,
                SimpleType.Double => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.Float64,
                SimpleType.Decimal => Poly.Interpretation.Analysis.Semantics.PrimitiveShape.Decimal,
                _ => null,
            }
            : null;

    public string? KeywordOf(ITypeDefinition definition) => CSharpTypeNames.SpellingOf(definition);

    /// <summary>C#'s better conversion target (§12.6.4.7): an implicit conversion between the targets first, otherwise
    /// between integral targets (nullable forms unwrapped) the signed target wins (long over ulong, int over uint,
    /// nint over nuint).</summary>
    int ITypeSystem.CompareConversionTargets(ITypeDefinition first, ITypeDefinition second) {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (IsSame(first, second))
            return 0;
        var firstToSecond = IsAssignableWithoutConversion(second, first)
            || Conversion(first, second) is { Kind: ConversionOperatorKind.Implicit };
        var secondToFirst = IsAssignableWithoutConversion(first, second)
            || Conversion(second, first) is { Kind: ConversionOperatorKind.Implicit };
        if (firstToSecond && !secondToFirst)
            return 1;
        if (secondToFirst && !firstToSecond)
            return -1;
        if (firstToSecond || secondToFirst)
            return 0;
        return CompareIntegralTargets(ShapeOf(NullableOf(first) ?? first), ShapeOf(NullableOf(second) ?? second));
    }

    /// <summary>C#'s signed-over-unsigned integral target tie-break (§12.6.4.7): positive when the first target is a
    /// signed integral shape and the second unsigned, negative for the reverse, and zero otherwise. The comparison runs
    /// only after implicit conversions between the targets found none in either direction.</summary>
    public static int CompareIntegralTargets(
        Poly.Interpretation.Analysis.Semantics.PrimitiveShape? first,
        Poly.Interpretation.Analysis.Semantics.PrimitiveShape? second) {
        if (IsSignedIntegralShape(first) && IsUnsignedIntegralShape(second))
            return 1;
        if (IsUnsignedIntegralShape(first) && IsSignedIntegralShape(second))
            return -1;
        return 0;
    }

    private static bool IsSignedIntegralShape(Poly.Interpretation.Analysis.Semantics.PrimitiveShape? shape) =>
        shape is Poly.Interpretation.Analysis.Semantics.PrimitiveShape.SByte
            or Poly.Interpretation.Analysis.Semantics.PrimitiveShape.Int16
            or Poly.Interpretation.Analysis.Semantics.PrimitiveShape.Int32
            or Poly.Interpretation.Analysis.Semantics.PrimitiveShape.Int64
            or Poly.Interpretation.Analysis.Semantics.PrimitiveShape.NativeInt;

    private static bool IsUnsignedIntegralShape(Poly.Interpretation.Analysis.Semantics.PrimitiveShape? shape) =>
        shape is Poly.Interpretation.Analysis.Semantics.PrimitiveShape.Byte
            or Poly.Interpretation.Analysis.Semantics.PrimitiveShape.UInt16
            or Poly.Interpretation.Analysis.Semantics.PrimitiveShape.UInt32
            or Poly.Interpretation.Analysis.Semantics.PrimitiveShape.UInt64
            or Poly.Interpretation.Analysis.Semantics.PrimitiveShape.NativeUInt;

    public bool IsWiderIntegerCount(ITypeDefinition definition) =>
        CSharpBuiltIns.IsPolicyShiftCount(SimpleTypeOf(definition));

    public ConversionOperatorKind? ImplicitConversion(ITypeDefinition destination, ITypeDefinition source, ITypeSystem system) =>
        CSharpBuiltIns.NativeIntegerConversionFrom(destination, source, system);

    // ── IFailurePathRules (#1419) ──

    public string Language => "csharp";

#pragma warning disable CS8524
    public bool Supports(Poly.Interpretation.Analysis.Semantics.FailurePathKind kind) => kind switch {
        Poly.Interpretation.Analysis.Semantics.FailurePathKind.SwallowedFailure => true,
        Poly.Interpretation.Analysis.Semantics.FailurePathKind.ExceptionOriginLost => true,
        Poly.Interpretation.Analysis.Semantics.FailurePathKind.UnobservedTask => true,
        Poly.Interpretation.Analysis.Semantics.FailurePathKind.AsyncVoid => true,
        Poly.Interpretation.Analysis.Semantics.FailurePathKind.TransactionInHandler => false,
        Poly.Interpretation.Analysis.Semantics.FailurePathKind.BoundaryReachability => false,
        Poly.Interpretation.Analysis.Semantics.FailurePathKind.NullNotInSubquery => false,
        Poly.Interpretation.Analysis.Semantics.FailurePathKind.NullNotInList => false,
        Poly.Interpretation.Analysis.Semantics.FailurePathKind.NullableColumnComparison => false,
        Poly.Interpretation.Analysis.Semantics.FailurePathKind.NullLiteralComparison => false,
        Poly.Interpretation.Analysis.Semantics.FailurePathKind.NullableVariableComparison => false,
    };
#pragma warning restore CS8524

    public bool IsCatchAll(ITypeDefinition? exceptionType, bool hasFilter) =>
        !hasFilter && (exceptionType is null
            || exceptionType.FullName == "System.Exception"
            || exceptionType.GetRuntimeType() == typeof(Exception));

    public string HandlerSite(bool bodyEmpty, bool catchesAll, bool hasFilter) =>
        bodyEmpty ? "csharp.catch.empty" : "csharp.catch.returns-normally";

    public Poly.Interpretation.Analysis.Semantics.FailureCallKind ClassifyCall(ITypeMember? member) => member switch {
        null => Poly.Interpretation.Analysis.Semantics.FailureCallKind.Unknown,
        ClrMethod method => HasDoesNotReturn(method.MethodInfo)
            ? Poly.Interpretation.Analysis.Semantics.FailureCallKind.AlwaysRaises
            : Poly.Interpretation.Analysis.Semantics.FailureCallKind.Returns,
        ClrConstructor => Poly.Interpretation.Analysis.Semantics.FailureCallKind.Returns,
        ClrTypeMember => Poly.Interpretation.Analysis.Semantics.FailureCallKind.None,
        _ => Poly.Interpretation.Analysis.Semantics.FailureCallKind.Unknown,
    };

    public bool IsDynamicDispatch(ITypeMember? member) =>
        member is ClrMethod method && (method.MethodInfo.IsVirtual || method.MethodInfo.IsAbstract);

    public Poly.Interpretation.Analysis.Semantics.FailureCallable? CallableOf(ITypeMember? member) => null;

    private static bool HasDoesNotReturn(System.Reflection.MethodInfo method) =>
        method.GetCustomAttributesData().Any(static attribute =>
            attribute.AttributeType.FullName == "System.Diagnostics.CodeAnalysis.DoesNotReturnAttribute");

    public string? ExceptionName(ITypeDefinition? exceptionType) =>
        exceptionType is null ? null : Spell(exceptionType) ?? exceptionType.FullName;

    public Poly.Interpretation.Analysis.Semantics.FailureTransactionAction TransactionActionOf(ITypeMember member) {
        ArgumentNullException.ThrowIfNull(member);
        return Poly.Interpretation.Analysis.Semantics.FailureTransactionAction.None;
    }

    public Poly.Interpretation.Analysis.Semantics.FailureTaskKind TaskLikeOf(ITypeDefinition type) {
        ArgumentNullException.ThrowIfNull(type);
        if (type.GetRuntimeType() is not { } runtime)
            return Poly.Interpretation.Analysis.Semantics.FailureTaskKind.None;
        if (runtime == typeof(Task))
            return Poly.Interpretation.Analysis.Semantics.FailureTaskKind.Task;
        if (runtime == typeof(ValueTask))
            return Poly.Interpretation.Analysis.Semantics.FailureTaskKind.ValueTask;
        if (runtime.IsGenericType) {
            var definition = runtime.GetGenericTypeDefinition();
            if (definition == typeof(Task<>))
                return Poly.Interpretation.Analysis.Semantics.FailureTaskKind.TaskOfT;
            if (definition == typeof(ValueTask<>))
                return Poly.Interpretation.Analysis.Semantics.FailureTaskKind.ValueTaskOfT;
        }
        return Poly.Interpretation.Analysis.Semantics.FailureTaskKind.None;
    }

    public bool IsVoid(ITypeDefinition type) {
        ArgumentNullException.ThrowIfNull(type);
        return type.FullName == "System.Void" || type.GetRuntimeType() == typeof(void);
    }

    public Poly.Interpretation.Analysis.Semantics.BoundarySinkKind BoundarySinkKindOf(ITypeMember? member, int? argumentIndex) {
        if (member is null)
            return Poly.Interpretation.Analysis.Semantics.BoundarySinkKind.None;
        var declaring = member.DeclaringTypeDefinition;
        if (member.Kind == MemberKind.Property && argumentIndex is null) {
            if (member.Name == "CommandText" && IsCommandCarrier(declaring))
                return Poly.Interpretation.Analysis.Semantics.BoundarySinkKind.DbCommandText;
            if (member.Name == "ProcedureName" && IsOracleCommand(declaring))
                return Poly.Interpretation.Analysis.Semantics.BoundarySinkKind.StoredProcedureName;
            return Poly.Interpretation.Analysis.Semantics.BoundarySinkKind.None;
        }
        if (argumentIndex is not { } index)
            return Poly.Interpretation.Analysis.Semantics.BoundarySinkKind.None;
        if (member is ClrConstructor constructor && index == 0 && IsOracleCommand(declaring)) {
            var first = constructor.Parameters.FirstOrDefault(static parameter => parameter.Position == 0);
            return first is not null && IsString(first.ParameterTypeDefinition)
                ? Poly.Interpretation.Analysis.Semantics.BoundarySinkKind.OracleCommandConstructor
                : Poly.Interpretation.Analysis.Semantics.BoundarySinkKind.None;
        }
        if (member is not ClrMethod method)
            return Poly.Interpretation.Analysis.Semantics.BoundarySinkKind.None;
        var parameter = method.Parameters.FirstOrDefault(item => item.Position == index);
        if (parameter is null || parameter.Name != "sql" || !IsString(parameter.ParameterTypeDefinition))
            return Poly.Interpretation.Analysis.Semantics.BoundarySinkKind.None;
        var typeName = declaring?.FullName ?? declaring?.GetRuntimeType()?.FullName;
        if (typeName == "Dapper.SqlMapper")
            return Poly.Interpretation.Analysis.Semantics.BoundarySinkKind.DapperSql;
        if (typeName?.StartsWith("Microsoft.EntityFrameworkCore.", StringComparison.Ordinal) == true
            && method.Name is "ExecuteSqlRaw" or "ExecuteSqlInterpolated" or "FromSqlRaw" or "FromSqlInterpolated")
            return Poly.Interpretation.Analysis.Semantics.BoundarySinkKind.EntityFrameworkSql;
        return Poly.Interpretation.Analysis.Semantics.BoundarySinkKind.None;
    }

    private static bool IsString(ITypeDefinition type) =>
        type.FullName == "System.String" || type.GetRuntimeType() == typeof(string);

    private static bool IsCommandCarrier(ITypeDefinition? type) {
        var runtime = type?.GetRuntimeType();
        if (runtime is not null && (typeof(System.Data.Common.DbCommand).IsAssignableFrom(runtime)
            || typeof(System.Data.IDbCommand).IsAssignableFrom(runtime)))
            return true;
        var name = type?.FullName ?? runtime?.FullName;
        return name is "System.Data.Common.DbCommand" or "System.Data.IDbCommand";
    }

    private static bool IsOracleCommand(ITypeDefinition? type) {
        var name = type?.FullName ?? type?.GetRuntimeType()?.FullName;
        return name is "Oracle.ManagedDataAccess.Client.OracleCommand" or "Oracle.DataAccess.Client.OracleCommand";
    }

    // ── Pattern rules (#1395 Wave 3: broadened pattern matching) ──

    bool Poly.Interpretation.Analysis.Semantics.IPatternRules.TypePatternCanMatch(
        ITypeSystem system, ITypeDefinition subject, ITypeDefinition target) {
        if (system.IsSame(subject, target))
            return true;
        var subjectUnderlying = system.NullableOf(subject) ?? subject;
        var targetUnderlying = system.NullableOf(target) ?? target;
        if (system.IsSame(subjectUnderlying, targetUnderlying))
            return true;
        if (system.IsAssignableWithoutConversion(targetUnderlying, subjectUnderlying)
            || system.IsAssignableWithoutConversion(target, subject))
            return true;
        if (subjectUnderlying.IsAssignableFrom(targetUnderlying, system)
            || targetUnderlying.IsAssignableFrom(subjectUnderlying, system))
            return true;
        var subjectClr = subjectUnderlying.GetRuntimeType();
        var targetClr = targetUnderlying.GetRuntimeType();
        if (targetClr is { IsValueType: true } && subjectClr is not null
            && (!subjectClr.IsValueType
                || subjectClr == typeof(object) || subjectClr == typeof(ValueType) || subjectClr == typeof(Enum)))
            return true;
        if (subjectClr == typeof(object) || subjectClr == typeof(ValueType))
            return true;
        if (subjectClr is not null && targetClr is not null
            && !subjectClr.IsValueType && !targetClr.IsValueType
            && (subjectClr.IsAssignableFrom(targetClr) || targetClr.IsAssignableFrom(subjectClr)))
            return true;
        return false;
    }

    bool Poly.Interpretation.Analysis.Semantics.IPatternRules.ConstantPatternCompatible(
        ITypeSystem system, ITypeDefinition subject, ITypeDefinition constantType, object? constant) {
        var subjectUnderlying = system.NullableOf(subject) ?? subject;
        if (constant is null)
            return !system.IsSame(subject, system.Bind("bool") ?? subject)
                && (!(subject.GetRuntimeType() is { IsValueType: true } rt)
                    || Nullable.GetUnderlyingType(rt) is not null
                    || system.NullableOf(subject) is not null);
        var constantUnderlying = system.NullableOf(constantType) ?? constantType;
        if (system.IsSame(subjectUnderlying, constantUnderlying))
            return true;
        if (system.IsAssignableWithoutConversion(subject, constantType)
            || system.IsAssignableWithoutConversion(subjectUnderlying, constantUnderlying))
            return true;
        if (system.Conversion(constantType, subject) is { Kind: ConversionOperatorKind.Implicit })
            return true;
        if (constant is not null
            && system.Rule<Poly.Interpretation.Analysis.Semantics.IConstantConversionRules>() is { } constantRules
            && constantRules.ConstantConversion(constantType, subjectUnderlying, constant, system) is { } kind
            && kind is not Poly.Interpretation.Analysis.Semantics.ConversionKind.None)
            return true;
        var subjectClr = subjectUnderlying.GetRuntimeType();
        var constantClr = constantUnderlying.GetRuntimeType();
        if (subjectClr == typeof(object) || subjectClr == typeof(ValueType))
            return true;
        if (subjectClr is not null && constantClr is not null && subjectClr.IsAssignableFrom(constantClr))
            return true;
        return false;
    }

    bool Poly.Interpretation.Analysis.Semantics.IPatternRules.RelationalPatternSupported(
        ITypeSystem system, OperatorKind kind, ITypeDefinition subject, ITypeDefinition value, object? constant) {
        var subjectUnderlying = system.NullableOf(subject) ?? subject;
        var valueUnderlying = system.NullableOf(value) ?? value;
        if (system.Operator(kind, subjectUnderlying, valueUnderlying) is not null)
            return true;
        if (system.Operator(kind, subjectUnderlying, subjectUnderlying) is not null) {
            if (system.IsSame(subjectUnderlying, valueUnderlying)
                || system.IsAssignableWithoutConversion(subjectUnderlying, valueUnderlying)
                || system.Conversion(valueUnderlying, subjectUnderlying) is { Kind: ConversionOperatorKind.Implicit }
                || (constant is not null
                    && system.Rule<Poly.Interpretation.Analysis.Semantics.IConstantConversionRules>() is { } rules
                    && rules.ConstantConversion(valueUnderlying, subjectUnderlying, constant, system) is { } converted
                    && converted is not Poly.Interpretation.Analysis.Semantics.ConversionKind.None))
                return true;
        }
        return false;
    }

    ITypeDefinition? Poly.Interpretation.Analysis.Semantics.IPatternRules.ListElementType(
        ITypeSystem system, ITypeDefinition subject) {
        var underlying = system.NullableOf(subject) ?? subject;
        var runtime = underlying.GetRuntimeType();
        if (runtime == typeof(string))
            return system.Bind("char");
        if (runtime is { IsArray: true })
            return system.ElementType(underlying);
        if (underlying is Poly.AbstractSyntax.Analysis.AstCollectionTypeDefinition collection
            && collection.Kind == Poly.AbstractSyntax.Nodes.CollectionKind.List)
            return collection.ElementType;
        if (runtime is not null && typeof(System.Collections.IList).IsAssignableFrom(runtime))
            return system.ElementType(underlying);
        return null;
    }
}