using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.Extensions.CSharp;
using Poly.Interpretation.Analysis.Semantics;
using Poly.Introspection;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Poly.Extensions.CSharp.Roslyn;

/// <summary>
/// The Roslyn bound tree's view of C#'s type system. It owns the definitions that wrap Roslyn symbols, decides the
/// questions the shared conversion rule table asks, and names the resulting conversions with
/// <see cref="CSharpConversionNames"/> so the vocabulary is the one Poly's C# surface already publishes.
/// </summary>
internal sealed partial class RoslynTypeSystem(CSharpCompilation compilation) : ITypeSystem, ITypeShapeRules, INumericConversionRules, INullLiteralConversionRules, IConstantConversionRules, IConversionCategoryRule, ICompoundAssignmentRules, INullabilityRules, IFailurePathRules {
    // Nullability annotations are part of a definition's symbol fact (for INullabilityRules), while
    // identity (IsSame) still ignores them through SymbolEqualityComparer.Default.
    private readonly Dictionary<ITypeSymbol, RoslynTypeDefinition> _definitions = new(SymbolEqualityComparer.IncludeNullability);
    private readonly Dictionary<RoslynFormKind, RoslynFormType> _forms = [];

    internal RoslynFormType Form(RoslynFormKind kind) {
        if (_forms.TryGetValue(kind, out var existing))
            return existing;
        var created = new RoslynFormType(kind, this);
        _forms[kind] = created;
        return created;
    }

    public ITypeSystem? Target => null;

    public IReadOnlyList<ITypeSource> Sources => [];

    public ITypeDefinition? Resolve(string qualifiedName) =>
        compilation.GetTypeByMetadataName(qualifiedName) is { } symbol ? Define(symbol) : null;

    public ITypeDefinition? Bind(string word) => null;

    public ITypeDefinition? Define(ITypeSymbol? symbol) =>
        symbol is null || symbol.TypeKind is TypeKind.Error ? null : DefineCore(symbol);

    private RoslynTypeDefinition DefineCore(ITypeSymbol symbol) {
        if (_definitions.TryGetValue(symbol, out var existing))
            return existing;
        var created = new RoslynTypeDefinition(symbol, this);
        _definitions[symbol] = created;
        return created;
    }

    internal RoslynTypeDefinition ObjectDefinition =>
        DefineCore(compilation.GetSpecialType(SpecialType.System_Object));

    public string? Spell(ITypeDefinition definition) => definition switch {
        RoslynTypeDefinition roslyn => roslyn.Symbol.ToDisplayString(CSharpSpelling.Type),
        RoslynFormType form => form.Spell,
        _ => null,
    };

    public bool IsSame(ITypeDefinition a, ITypeDefinition b) {
        if (a is RoslynFormType leftForm && b is RoslynFormType rightForm)
            return leftForm.Kind == rightForm.Kind;
        if (a is not RoslynTypeDefinition left || b is not RoslynTypeDefinition right)
            return false;
        if (SymbolEqualityComparer.Default.Equals(left.Symbol, right.Symbol))
            return true;
        if (left.Symbol is INamedTypeSymbol { IsTupleType: true } leftTuple
            && right.Symbol is INamedTypeSymbol { IsTupleType: true } rightTuple
            && leftTuple.TupleElements.Length == rightTuple.TupleElements.Length)
            return leftTuple.TupleElements.Zip(rightTuple.TupleElements).All(static pair =>
                SymbolEqualityComparer.Default.Equals(pair.First.Type, pair.Second.Type));
        return false;
    }

    public ITypeDefinition? NullableOf(ITypeDefinition definition) =>
        definition is RoslynTypeDefinition roslyn
        && roslyn.Symbol is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
        && nullable.TypeArguments.Length == 1
            ? Define(nullable.TypeArguments[0])
            : null;

    public ITypeDefinition? ElementType(ITypeDefinition definition) {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition is not RoslynTypeDefinition roslyn)
            return null;
        var symbol = roslyn.Symbol;
        if (symbol is IArrayTypeSymbol array)
            return Define(array.ElementType);
        if (symbol is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            return Define(nullable.TypeArguments[0]);
        if (symbol is INamedTypeSymbol named) {
            if (named.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T
                or SpecialType.System_Collections_Generic_IEnumerator_T)
                return Define(named.TypeArguments[0]);
            if (named.TypeArguments.Length == 1 && named.ContainingNamespace.ToDisplayString() switch {
                "System.Collections.Generic" => named.Name is "IAsyncEnumerable" or "IAsyncEnumerator",
                "System.Threading.Tasks" => named.Name is "Task" or "ValueTask",
                _ => false,
            })
                return Define(named.TypeArguments[0]);
            foreach (var candidate in named.AllInterfaces) {
                if (candidate.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T
                    or SpecialType.System_Collections_Generic_IEnumerator_T)
                    return Define(candidate.TypeArguments[0]);
                if (candidate.TypeArguments.Length == 1
                    && candidate.ContainingNamespace.ToDisplayString() switch {
                        "System.Collections.Generic" => candidate.Name is "IAsyncEnumerable" or "IAsyncEnumerator",
                        "System.Threading.Tasks" => candidate.Name is "Task" or "ValueTask",
                        _ => false,
                    })
                    return Define(candidate.TypeArguments[0]);
            }
            var current = named.GetMembers("GetEnumerator").OfType<IMethodSymbol>()
                .Select(static method => method.ReturnType)
                .Select(static enumerator => enumerator is INamedTypeSymbol namedEnumerator
                    ? namedEnumerator.GetMembers("Current").OfType<IPropertySymbol>().FirstOrDefault()?.Type
                    : null)
                .FirstOrDefault(static type => type is not null);
            if (current is not null)
                return Define(current);
        }
        return null;
    }

    public bool IsAssignableWithoutConversion(ITypeDefinition destination, ITypeDefinition source) {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(source);
        if (destination is not RoslynTypeDefinition to)
            return false;
        if (source is RoslynFormType form)
            return form.Kind is RoslynFormKind.Null && to.Symbol.IsReferenceType;
        if (source is not RoslynTypeDefinition from)
            return false;
        if (IsSame(to, from))
            return true;
        try {
            var conversion = compilation.ClassifyConversion(from.Symbol, to.Symbol);
            if (!conversion.IsImplicit)
                return false;
            if (conversion.IsIdentity || conversion.IsReference || conversion.IsBoxing)
                return true;
            return NullableOf(to) is { } underlying && IsSame(underlying, from);
        }
        catch (ArgumentException) {
            return false;
        }
    }

    public ITypeConversion? Conversion(ITypeDefinition source, ITypeDefinition destination) {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (source is RoslynFormType form) {
            if (destination is not RoslynTypeDefinition target)
                return null;
            if (form.Kind is RoslynFormKind.Null
                && !target.Symbol.IsReferenceType && NullableOf(target) is null)
                return null;
            return new RoslynTypeConversion(ConversionOperatorKind.Implicit, form, destination, null);
        }
        if (source is not RoslynTypeDefinition from || destination is not RoslynTypeDefinition to)
            return null;
        if (source is RoslynFormType nullForm && nullForm.Kind is RoslynFormKind.Null
            && !to.Symbol.IsReferenceType && NullableOf(to) is null)
            return null;
        // Nullable forms are unwrapped and lifted by the shared table, so this answers the non-nullable pair only.
        if (NullableOf(from) is not null || NullableOf(to) is not null)
            return null;
        if (IsInlineArraySymbol(from.Symbol) && IsSpanSymbol(to.Symbol))
            return new RoslynTypeConversion(ConversionOperatorKind.Implicit, from, to, null);
        if (from.Symbol is INamedTypeSymbol { IsTupleType: true } fromTuple
            && to.Symbol is INamedTypeSymbol { IsTupleType: true } toTuple
            && fromTuple.TupleElements.Length == toTuple.TupleElements.Length) {
            var implicitTuple = true;
            for (var i = 0; i < fromTuple.TupleElements.Length; i++) {
                var elementConversion = compilation.ClassifyConversion(fromTuple.TupleElements[i].Type, toTuple.TupleElements[i].Type);
                if (!elementConversion.IsImplicit)
                    implicitTuple = false;
            }
            return new RoslynTypeConversion(implicitTuple ? ConversionOperatorKind.Implicit : ConversionOperatorKind.Explicit, from, to, null);
        }
        if (from.Symbol.TypeKind is TypeKind.Dynamic || to.Symbol.TypeKind is TypeKind.Dynamic)
            return new RoslynTypeConversion(ConversionOperatorKind.Implicit, from, to, null);
        Conversion conversion;
        try {
            conversion = compilation.ClassifyConversion(from.Symbol, to.Symbol);
        }
        catch (ArgumentException) {
            return null;
        }
        if (!conversion.Exists) {
            if ((from.Symbol is ITypeParameterSymbol || to.Symbol is ITypeParameterSymbol)
                && !from.Symbol.IsValueType && !to.Symbol.IsValueType)
                return new RoslynTypeConversion(ConversionOperatorKind.Explicit, from, to, null);
            return null;
        }
        var kind = conversion.IsImplicit ? ConversionOperatorKind.Implicit : ConversionOperatorKind.Explicit;
        var fromShape = ShapeOfSymbol(from.Symbol);
        var toShape = ShapeOfSymbol(to.Symbol);
        if ((fromShape is PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt && toShape is PrimitiveShape.Decimal)
            || (fromShape is PrimitiveShape.Decimal && toShape is PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt))
            return new RoslynTypeConversion(kind, from, to, null);
        if (conversion.IsUserDefined && conversion.MethodSymbol is { } method) {
            var operatorKind = method.MetadataName.StartsWith("op_Implicit", StringComparison.Ordinal)
                ? ConversionOperatorKind.Implicit : ConversionOperatorKind.Explicit;
            return new RoslynTypeConversion(operatorKind, from, to, new RoslynMethod(method, this));
        }
        if (from.Symbol.TypeKind is TypeKind.Enum || to.Symbol.TypeKind is TypeKind.Enum)
            return null;
        if (conversion.IsPointer || conversion.IsSpan || conversion.IsInlineArray || conversion.IsUnion || conversion.IsDynamic)
            return new RoslynTypeConversion(kind, from, to, null);
        var sourceShape = ShapeOfSymbol(from.Symbol);
        var targetShape = ShapeOfSymbol(to.Symbol);
        if (sourceShape is null or PrimitiveShape.Boolean || targetShape is null or PrimitiveShape.Boolean)
            return null;
        if (sourceShape is PrimitiveShape.Decimal || targetShape is PrimitiveShape.Decimal) {
            var decimalType = Define(compilation.GetSpecialType(SpecialType.System_Decimal)) ?? to;
            var name = conversion.IsImplicit ? "op_Implicit" : "op_Explicit";
            return new RoslynTypeConversion(kind, from, to, new RoslynSyntheticMethod(name, decimalType, to));
        }
        return new RoslynTypeConversion(kind, from, to, null);
    }

    public ITypeOperator? Operator(OperatorKind kind, ITypeDefinition left, ITypeDefinition? right) {
        ArgumentNullException.ThrowIfNull(left);
        if (kind is OperatorKind.Equal or OperatorKind.NotEqual) {
            var boolDefinition = Define(compilation.GetSpecialType(SpecialType.System_Boolean))!;
            if (left is RoslynFormType { Kind: RoslynFormKind.Null } && right is RoslynTypeDefinition rightValue)
                return EqualityWithNull(kind, rightValue, boolDefinition);
            if (right is RoslynFormType { Kind: RoslynFormKind.Null } && left is RoslynTypeDefinition leftValue)
                return EqualityWithNull(kind, leftValue, boolDefinition);
            if (left is RoslynTypeDefinition leftRef && right is RoslynTypeDefinition rightRef
                && leftRef.Symbol.IsReferenceType && rightRef.Symbol.IsReferenceType) {
                if (DeclaresEqualityOperator(leftRef.Symbol) || DeclaresEqualityOperator(rightRef.Symbol))
                    return null;
                return new RoslynOperator(kind, ObjectDefinition, boolDefinition, [ObjectDefinition, ObjectDefinition]);
            }
        }
        if (kind is OperatorKind.Add
            && (IsString(left) || (right is not null && IsString(right)))) {
            var stringDefinition = Define(compilation.GetSpecialType(SpecialType.System_String))!;
            var objectDefinition = ObjectDefinition;
            var leftIsString = IsString(left);
            var rightIsString = right is not null && IsString(right);
            var leftParameter = leftIsString ? stringDefinition : objectDefinition;
            var rightParameter = rightIsString ? stringDefinition : objectDefinition;
            return new RoslynOperator(kind, stringDefinition, stringDefinition, [leftParameter, rightParameter]);
        }
        var resolved = OperatorCore(kind, left, right);
        if (resolved is null)
            return null;
        var lifted = IsNullableDefinition(left) || (right is not null && IsNullableDefinition(right));
        if (!lifted)
            return resolved;
        var parameters = resolved.Parameters.Select(static parameter => parameter.ParameterTypeDefinition).ToArray();
        var liftedParameters = parameters.Select(parameter => Lift(parameter) ?? parameter).ToArray();
        var comparison = kind is OperatorKind.Equal or OperatorKind.NotEqual or OperatorKind.LessThan
            or OperatorKind.LessThanOrEqual or OperatorKind.GreaterThan or OperatorKind.GreaterThanOrEqual;
        var resultType = comparison ? resolved.ResultTypeDefinition : Lift(resolved.ResultTypeDefinition) ?? resolved.ResultTypeDefinition;
        return new RoslynOperator(kind, resolved.DeclaringTypeDefinition, resultType, liftedParameters);
    }

    private ITypeOperator? OperatorCore(OperatorKind kind, ITypeDefinition left, ITypeDefinition? right) {
        if (left is not RoslynTypeDefinition leftDefinition)
            return null;
        var arity = OperatorShape.ArityOf(kind);
        if (arity == 1) {
            if (ShapeOfSymbol(Unwrap(leftDefinition.Symbol)) is not { } shape)
                return null;
            if (shape is PrimitiveShape.Boolean && kind is OperatorKind.Not)
                return new RoslynOperator(kind, leftDefinition, leftDefinition, [leftDefinition]);
            var unaryPromoted = UnaryPromote(shape);
            if (unaryPromoted is null)
                return null;
            var unaryResultShape = kind is OperatorKind.UnaryMinus && unaryPromoted is PrimitiveShape.UInt32
                ? PrimitiveShape.Int64 : unaryPromoted.Value;
            var unaryParameter = Define(SymbolOf(unaryPromoted.Value));
            var unaryResult = Define(SymbolOf(unaryResultShape));
            return unaryParameter is null || unaryResult is null
                ? null
                : new RoslynOperator(kind, unaryParameter, unaryResult, [unaryParameter]);
        }
        if (right is not RoslynTypeDefinition rightDefinition)
            return null;
        var bitwise = kind is OperatorKind.BitwiseAnd or OperatorKind.BitwiseOr or OperatorKind.BitwiseXor;
        if (bitwise && leftDefinition.Symbol.TypeKind is TypeKind.Enum && rightDefinition.Symbol.TypeKind is TypeKind.Enum
            && SymbolEqualityComparer.Default.Equals(leftDefinition.Symbol, rightDefinition.Symbol)) {
            return new RoslynOperator(kind, leftDefinition, leftDefinition, [leftDefinition, leftDefinition]);
        }
        var enumOperands = bitwise && (leftDefinition.Symbol.TypeKind is TypeKind.Enum || rightDefinition.Symbol.TypeKind is TypeKind.Enum);
        var leftShape = enumOperands ? OperandShapeOfSymbol(Unwrap(leftDefinition.Symbol)) : ShapeOfSymbol(Unwrap(leftDefinition.Symbol));
        var rightShape = enumOperands ? OperandShapeOfSymbol(Unwrap(rightDefinition.Symbol)) : ShapeOfSymbol(Unwrap(rightDefinition.Symbol));
        if (leftShape is null || rightShape is null)
            return null;
        if (leftShape is PrimitiveShape.Boolean && rightShape is PrimitiveShape.Boolean) {
            if (kind is OperatorKind.Equal or OperatorKind.NotEqual or OperatorKind.And or OperatorKind.Or
                or OperatorKind.BitwiseAnd or OperatorKind.BitwiseOr or OperatorKind.BitwiseXor) {
                var boolean = Define(SymbolOf(PrimitiveShape.Boolean))!;
                return new RoslynOperator(kind, boolean, boolean, [boolean, boolean]);
            }
            return null;
        }
        if (leftShape is PrimitiveShape.Boolean || rightShape is PrimitiveShape.Boolean)
            return null;
        if (kind is OperatorKind.ShiftLeft or OperatorKind.ShiftRight) {
            var promotedLeft = UnaryPromote(leftShape.Value);
            if (promotedLeft is null)
                return null;
            var leftType = Define(SymbolOf(promotedLeft.Value));
            var count = Define(SymbolOf(PrimitiveShape.Int32));
            return leftType is null || count is null
                ? null
                : new RoslynOperator(kind, leftType, leftType, [leftType, count]);
        }
        if (Promote(leftShape.Value, rightShape.Value) is not { } promoted)
            return null;
        var parameter = Define(SymbolOf(promoted));
        if (parameter is null)
            return null;
        var resultShape = kind is OperatorKind.Equal or OperatorKind.NotEqual or OperatorKind.LessThan
            or OperatorKind.LessThanOrEqual or OperatorKind.GreaterThan or OperatorKind.GreaterThanOrEqual
            ? PrimitiveShape.Boolean : promoted;
        var result = Define(SymbolOf(resultShape));
        return result is null ? null : new RoslynOperator(kind, parameter, result, [parameter, parameter]);
    }

    public TRule? Rule<TRule>() where TRule : class, ITypeSystemRule => this as TRule;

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
        return CSharpTypeSystem.CompareIntegralTargets(
            ShapeOf(NullableOf(first) ?? first), ShapeOf(NullableOf(second) ?? second));
    }

    // ── IFailurePathRules ──

    public string Language => "csharp";

#pragma warning disable CS8524
    public bool Supports(FailurePathKind kind) => kind switch {
        FailurePathKind.SwallowedFailure => true,
        FailurePathKind.ExceptionOriginLost => true,
        FailurePathKind.UnobservedTask => true,
        FailurePathKind.AsyncVoid => true,
        FailurePathKind.TransactionInHandler => false,
        FailurePathKind.BoundaryReachability => false,
        FailurePathKind.NullNotInSubquery => false,
        FailurePathKind.NullNotInList => false,
        FailurePathKind.NullableColumnComparison => false,
        FailurePathKind.NullLiteralComparison => false,
        FailurePathKind.NullableVariableComparison => false,
    };
#pragma warning restore CS8524

    public bool IsCatchAll(ITypeDefinition? exceptionType, bool hasFilter) {
        if (hasFilter)
            return false;
        if (exceptionType is null)
            return true;
        return exceptionType is RoslynTypeDefinition roslyn
            && compilation.GetTypeByMetadataName("System.Exception") is { } exception
            && SymbolEqualityComparer.Default.Equals(roslyn.Symbol, exception);
    }

    public string HandlerSite(bool bodyEmpty, bool catchesAll, bool hasFilter) =>
        bodyEmpty ? "csharp.catch.empty" : "csharp.catch.returns-normally";

    public FailureCallKind ClassifyCall(ITypeMember? member) => member switch {
        null => FailureCallKind.Unknown,
        RoslynMethod { Symbol: { } symbol } => ClassifyMethod(symbol),
        RoslynConstructor constructor => ClassifyMethod(constructor.Symbol),
        RoslynSyntheticMethod => FailureCallKind.Returns,
        _ => FailureCallKind.None,
    };

    private static FailureCallKind ClassifyMethod(IMethodSymbol symbol) {
        if (symbol.GetAttributes().Any(static attribute =>
                attribute.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.DoesNotReturnAttribute"))
            return FailureCallKind.AlwaysRaises;
        if (IsDynamicDispatch(symbol))
            return FailureCallKind.Unknown;
        return symbol.DeclaringSyntaxReferences.Length > 0 ? FailureCallKind.Unknown : FailureCallKind.Returns;
    }

    private static bool IsDynamicDispatch(IMethodSymbol symbol) =>
        symbol.IsVirtual || symbol.IsAbstract || symbol.IsOverride
        || symbol.ContainingType?.TypeKind is TypeKind.Interface;

    public bool IsDynamicDispatch(ITypeMember? member) {
        var symbol = member switch {
            RoslynMethod method => method.Symbol,
            RoslynConstructor constructor => constructor.Symbol,
            _ => null,
        };
        return symbol is not null && IsDynamicDispatch(symbol);
    }

    public FailureCallable? CallableOf(ITypeMember? member) {
        var symbol = member switch {
            RoslynMethod method => method.Symbol,
            RoslynConstructor constructor => constructor.Symbol,
            _ => null,
        };
        if (symbol is null)
            return null;
        var original = symbol.OriginalDefinition;
        if (!original.DeclaringSyntaxReferences.Any(reference => compilation.ContainsSyntaxTree(reference.SyntaxTree)))
            return null;
        var name = original.MethodKind switch {
            MethodKind.Constructor => "ctor",
            MethodKind.StaticConstructor => "cctor",
            _ => original.Name,
        };
        if (original.MethodKind is not (MethodKind.Constructor or MethodKind.StaticConstructor)
            && original.TypeParameters.Length > 0) {
            name = $"{name}<{string.Join(", ", original.TypeParameters.Select(static parameter => parameter.Name))}>";
        }
        var qualified = $"{original.ContainingType.ToDisplayString(CSharpSpelling.Type)}.{name}";
        var parameters = original.Parameters.Select(parameter =>
            (parameter.RefKind switch {
                RefKind.Ref => "ref ",
                RefKind.Out => "out ",
                RefKind.In => "in ",
                _ => "",
            }) + parameter.Type.ToDisplayString(CSharpSpelling.Type)).ToArray();
        return new FailureCallable("csharp", qualified, parameters);
    }

    public string? ExceptionName(ITypeDefinition? exceptionType) =>
        exceptionType is null ? null : Spell(exceptionType);

    public FailureTransactionAction TransactionActionOf(ITypeMember member) {
        ArgumentNullException.ThrowIfNull(member);
        return FailureTransactionAction.None;
    }

    public FailureTaskKind TaskLikeOf(ITypeDefinition type) {
        ArgumentNullException.ThrowIfNull(type);
        if (type is not RoslynTypeDefinition { Symbol: INamedTypeSymbol named })
            return FailureTaskKind.None;
        var original = named.OriginalDefinition;
        if (IsMetadataType(original, "System.Threading.Tasks.Task"))
            return FailureTaskKind.Task;
        if (IsMetadataType(original, "System.Threading.Tasks.Task`1"))
            return FailureTaskKind.TaskOfT;
        if (IsMetadataType(original, "System.Threading.Tasks.ValueTask"))
            return FailureTaskKind.ValueTask;
        if (IsMetadataType(original, "System.Threading.Tasks.ValueTask`1"))
            return FailureTaskKind.ValueTaskOfT;
        return FailureTaskKind.None;
    }

    private bool IsMetadataType(ISymbol symbol, string metadataName) =>
        compilation.GetTypeByMetadataName(metadataName) is { } target
        && SymbolEqualityComparer.Default.Equals(symbol, target);

    public bool IsVoid(ITypeDefinition type) {
        ArgumentNullException.ThrowIfNull(type);
        return type is RoslynTypeDefinition { Symbol.SpecialType: SpecialType.System_Void };
    }

    public BoundarySinkKind BoundarySinkKindOf(ITypeMember? member, int? argumentIndex) {
        switch (member) {
            case RoslynProperty property when argumentIndex is null: {
                    var name = property.Name;
                    var containing = property.Symbol.ContainingType;
                    if (name == "CommandText" && IsCommandCarrier(containing))
                        return BoundarySinkKind.DbCommandText;
                    if (name == "ProcedureName" && IsOracleCommand(containing))
                        return BoundarySinkKind.StoredProcedureName;
                    return BoundarySinkKind.None;
                }
            case RoslynConstructor constructor when argumentIndex == 0: {
                    if (!IsOracleCommand(constructor.Symbol.ContainingType)
                        || constructor.Symbol.Parameters.Length == 0
                        || !IsStringType(constructor.Symbol.Parameters[0].Type))
                        return BoundarySinkKind.None;
                    return BoundarySinkKind.OracleCommandConstructor;
                }
            case RoslynMethod method when argumentIndex is { } index && method.Symbol is { } symbol: {
                    var parameters = symbol.Parameters;
                    if (index < 0 || index >= parameters.Length)
                        return BoundarySinkKind.None;
                    var parameter = parameters[index];
                    if (parameter.Name != "sql" || !IsStringType(parameter.Type))
                        return BoundarySinkKind.None;
                    var containing = symbol.ContainingType.ToDisplayString();
                    if (containing == "Dapper.SqlMapper")
                        return BoundarySinkKind.DapperSql;
                    if (containing.StartsWith("Microsoft.EntityFrameworkCore.", StringComparison.Ordinal)
                        && symbol.Name is "ExecuteSqlRaw" or "ExecuteSqlInterpolated" or "FromSqlRaw" or "FromSqlInterpolated")
                        return BoundarySinkKind.EntityFrameworkSql;
                    return BoundarySinkKind.None;
                }
            default:
                return BoundarySinkKind.None;
        }
    }

    private static bool IsStringType(ITypeSymbol type) => type.SpecialType == SpecialType.System_String;

    private bool IsCommandCarrier(INamedTypeSymbol type) {
        for (var current = type; current is not null; current = current.BaseType) {
            var name = current.ToDisplayString();
            if (name is "System.Data.Common.DbCommand" or "System.Data.IDbCommand")
                return true;
        }
        return type.AllInterfaces.Any(static item => item.ToDisplayString() == "System.Data.IDbCommand");
    }

    private static bool IsOracleCommand(INamedTypeSymbol type) =>
        type.ToDisplayString() is "Oracle.ManagedDataAccess.Client.OracleCommand" or "Oracle.DataAccess.Client.OracleCommand";

    // ── INullabilityRules ──

    public bool IsReferenceType(ITypeDefinition definition) {
        ArgumentNullException.ThrowIfNull(definition);
        return definition is RoslynTypeDefinition { Symbol.IsReferenceType: true };
    }

    public Poly.Interpretation.Analysis.Nullability.NullState DeclaredNullState(
        ITypeDefinition definition, bool annotated) {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition is not RoslynTypeDefinition roslyn)
            return Poly.Interpretation.Analysis.Nullability.NullState.Unknown;
        var symbol = roslyn.Symbol;
        if (symbol is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
            return Poly.Interpretation.Analysis.Nullability.NullState.MaybeNull;
        if (symbol.IsReferenceType) {
            if (symbol.NullableAnnotation == NullableAnnotation.Annotated || annotated)
                return Poly.Interpretation.Analysis.Nullability.NullState.MaybeNull;
            if (symbol.NullableAnnotation == NullableAnnotation.NotAnnotated)
                return Poly.Interpretation.Analysis.Nullability.NullState.NotNull;
            return Poly.Interpretation.Analysis.Nullability.NullState.Unknown;
        }
        if (symbol.IsValueType)
            return Poly.Interpretation.Analysis.Nullability.NullState.NotNull;
        if (symbol is ITypeParameterSymbol)
            return annotated
                ? Poly.Interpretation.Analysis.Nullability.NullState.MaybeNull
                : Poly.Interpretation.Analysis.Nullability.NullState.Unknown;
        return Poly.Interpretation.Analysis.Nullability.NullState.Unknown;
    }

    // ── ITypeShapeRules ──

    public PrimitiveShape? ShapeOf(ITypeDefinition definition) =>
        definition is RoslynTypeDefinition roslyn ? ShapeOfSymbol(roslyn.Symbol) : null;

    public bool IsEnumType(ITypeDefinition definition) =>
        definition is RoslynTypeDefinition { Symbol.TypeKind: TypeKind.Enum };

    public bool HasValueSemantics(ITypeDefinition definition) =>
        definition is RoslynTypeDefinition { Symbol.IsValueType: true };

    public string? KeywordOf(ITypeDefinition definition) => Spell(definition);

    // ── INumericConversionRules ──

    public ConversionOperatorKind? ImplicitConversion(ITypeDefinition destination, ITypeDefinition source, ITypeSystem system) {
        var from = source is RoslynTypeDefinition left ? ShapeOfSymbol(left.Symbol) : null;
        var to = destination is RoslynTypeDefinition right ? ShapeOfSymbol(right.Symbol) : null;
        if (from is null or PrimitiveShape.Boolean || to is null or PrimitiveShape.Boolean)
            return null;
        if (from is not (PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt)
            && to is not (PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt))
            return null;
        var conversion = system.Conversion(source, destination);
        return conversion?.Kind;
    }

    // ── INullLiteralConversionRules ──

    public bool IsNullLiteral(ITypeDefinition definition) =>
        definition is RoslynFormType { Kind: RoslynFormKind.Null };

    public ConversionKind? NullLiteralConversion(ITypeDefinition target) {
        ArgumentNullException.ThrowIfNull(target);
        if (target is not RoslynTypeDefinition roslyn)
            return null;
        if (roslyn.Symbol is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T })
            return ConversionKind.BuiltIn;
        if (roslyn.Symbol.IsValueType)
            return null;
        return roslyn.Symbol.IsReferenceType ? ConversionKind.ReferenceOrBoxing : null;
    }

    // ── ICompoundAssignmentRules ──

    public bool IsCompoundAssignable(OperatorKind kind) =>
        Poly.Extensions.CSharp.CSharpCompoundAssignmentRules.Instance.IsCompoundAssignable(kind);

    public bool IsPredefinedOperator(
        ITypeSystem system, OperatorKind kind, ITypeDefinition destinationType, ITypeDefinition rightType) =>
        Poly.Extensions.CSharp.CSharpCompoundAssignmentRules.Instance.IsPredefinedOperator(
            system, kind, destinationType, rightType);

    // ── IConstantConversionRules ──

    public ConversionKind? ConstantConversion(
        ITypeDefinition source, ITypeDefinition target, object constant, ITypeSystem system) =>
        CSharpTypeSystem.Shared.Rule<IConstantConversionRules>()!.ConstantConversion(source, target, constant, system);

    // ── IConversionCategoryRule ──

    public (string Category, ConversionTraits Traits) Categorize(ConversionMetadata conversion, ITypeSystem system) {
        ArgumentNullException.ThrowIfNull(conversion);
        ArgumentNullException.ThrowIfNull(system);
        var (category, traits) = CategorizeCore(conversion, system);
        return conversion.RangePreserving ? (category, traits & ~ConversionTraits.Lossy) : (category, traits);
    }

    private (string Category, ConversionTraits Traits) CategorizeCore(
        ConversionMetadata conversion, ITypeSystem system) {
        var (source, target) = (conversion.SourceType, conversion.TargetType);
        if (source is RoslynFormType form)
            return (form.Category, ConversionTraits.None);
        return conversion.Kind switch {
            ConversionKind.Identity => (CSharpConversionNames.Identity, ConversionTraits.None),
            ConversionKind.ReferenceOrBoxing =>
                (HasValueSemantics(source) || IsEnumType(source) ? CSharpConversionNames.Boxing : CSharpConversionNames.Reference,
                    ConversionTraits.None),
            ConversionKind.ExplicitReference =>
                (HasValueSemantics(target) || IsEnumType(target) ? CSharpConversionNames.Unboxing : CSharpConversionNames.ExplicitReference,
                    ConversionTraits.MayFail),
            ConversionKind.NullableLift => (CSharpConversionNames.NullableLift, ConversionTraits.None),
            ConversionKind.NullableUnwrap =>
                (CSharpConversionNames.NullableUnwrap, ConversionTraits.MayFail | UnderlyingTraits(conversion, system)),
            ConversionKind.NullableLifted => (CSharpConversionNames.NullableLifted, UnderlyingTraits(conversion, system)),
            ConversionKind.Numeric or ConversionKind.NativeInteger => Numeric(source, target, conversion, system),
            ConversionKind.EnumNumeric => (CSharpConversionNames.Enumeration, EnumTraits(source, target, AppliedImplicitly(conversion, source, target, system))),
            ConversionKind.Declared when system.NullableOf(source) is { } underlying && system.IsSame(underlying, target) =>
                (CSharpConversionNames.NullableUnwrap, ConversionTraits.MayFail),
            ConversionKind.Declared => IsNumeric(source) && IsNumeric(target)
                ? Numeric(source, target, conversion, system)
                : (CSharpConversionNames.UserDefined, ConversionTraits.None),
            ConversionKind.BuiltIn => BuiltInCategory(source, target),
            _ => BuiltInCategory(source, target),
        };
    }

    public bool IsCrossFamilyConversion(ConversionMetadata conversion) {
        ArgumentNullException.ThrowIfNull(conversion);
        if (!conversion.IsImplicit)
            return false;
        var source = conversion.SourceType;
        var target = conversion.TargetType;
        var sourceValue = HasValueSemantics(source) || IsEnumType(source);
        var targetValue = HasValueSemantics(target) || IsEnumType(target);
        return conversion.Kind is ConversionKind.EnumNumeric
            || (conversion.Kind is ConversionKind.ReferenceOrBoxing && sourceValue && !targetValue);
    }

    private (string Category, ConversionTraits Traits) BuiltInCategory(ITypeDefinition source, ITypeDefinition target) {
        if (source is RoslynTypeDefinition from && target is RoslynTypeDefinition to) {
            Conversion conversion;
            try {
                conversion = compilation.ClassifyConversion(from.Symbol, to.Symbol);
            }
            catch (ArgumentException) {
                return (CSharpConversionNames.BuiltIn, ConversionTraits.None);
            }
            if (from.Symbol is INamedTypeSymbol { IsTupleType: true } fromTuple
                && to.Symbol is INamedTypeSymbol { IsTupleType: true } toTuple) {
                var traits = ConversionTraits.None;
                for (var i = 0; i < fromTuple.TupleElements.Length && i < toTuple.TupleElements.Length; i++)
                    traits |= TupleElementTraits(fromTuple.TupleElements[i].Type, toTuple.TupleElements[i].Type);
                return (CSharpConversionNames.Tuple, traits);
            }
            if (from.Symbol.TypeKind is TypeKind.Dynamic || to.Symbol.TypeKind is TypeKind.Dynamic)
                return (CSharpConversionNames.Dynamic, ConversionTraits.MayFail);
            if ((conversion.IsInlineArray || IsInlineArraySymbol(from.Symbol)) && IsSpanSymbol(to.Symbol))
                return (CSharpConversionNames.InlineArray, ConversionTraits.None);
            if (conversion.IsSpan)
                return (CSharpConversionNames.Span, ConversionTraits.None);
            if (conversion.IsPointer)
                return (CSharpConversionNames.Pointer, CSharpConversionNames.NumericTraits(ShapeOfSymbol(from.Symbol) ?? PrimitiveShape.NativeUInt, ShapeOfSymbol(to.Symbol) ?? PrimitiveShape.NativeUInt));
            if (conversion.IsUnion)
                return (CSharpConversionNames.Union, ConversionTraits.None);
            if (conversion.IsDynamic)
                return (CSharpConversionNames.Dynamic, ConversionTraits.MayFail);
        }
        return (CSharpConversionNames.BuiltIn, ConversionTraits.None);
    }


    private ConversionTraits TupleElementTraits(ITypeSymbol source, ITypeSymbol target) {
        var sourceUnderlying = NullableUnderlying(source);
        var targetUnderlying = NullableUnderlying(target);
        var nullableUnwrap = IsNullableType(source) && !IsNullableType(target);
        if (SymbolEqualityComparer.Default.Equals(sourceUnderlying, targetUnderlying))
            return nullableUnwrap ? ConversionTraits.MayFail : ConversionTraits.None;
        var elementSource = ShapeOfSymbol(sourceUnderlying);
        var elementTarget = ShapeOfSymbol(targetUnderlying);
        var traits = nullableUnwrap ? ConversionTraits.MayFail : ConversionTraits.None;
        if (elementSource is not null and not PrimitiveShape.Boolean
            && elementTarget is not null and not PrimitiveShape.Boolean)
            return traits | CSharpConversionNames.NumericTraits(elementSource, elementTarget);
        if (sourceUnderlying.TypeKind is TypeKind.Enum || targetUnderlying.TypeKind is TypeKind.Enum)
            return traits | CSharpConversionNames.EnumTraits(elementSource, elementTarget, false);
        return traits;
    }

    private static bool IsNullableType(ITypeSymbol type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };

    private static ITypeSymbol NullableUnderlying(ITypeSymbol type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable
            ? nullable.TypeArguments[0]
            : type;

    private ConversionTraits UnderlyingTraits(ConversionMetadata conversion, ITypeSystem system) {
        var source = system.NullableOf(conversion.SourceType) ?? conversion.SourceType;
        var target = system.NullableOf(conversion.TargetType) ?? conversion.TargetType;
        return conversion.InnerKind switch {
            ConversionKind.Numeric or ConversionKind.NativeInteger => Numeric(source, target, conversion, system).Traits,
            ConversionKind.Declared when IsNumeric(source) && IsNumeric(target) =>
                Numeric(source, target, conversion, system).Traits,
            ConversionKind.EnumNumeric => EnumTraits(source, target, AppliedImplicitly(conversion, source, target, system)),
            _ => ConversionTraits.None,
        };
    }

    private (string Category, ConversionTraits Traits) Numeric(
        ITypeDefinition source, ITypeDefinition target, ConversionMetadata conversion, ITypeSystem system) {
        var pairIsImplicit = system.Conversion(source, target) is { Kind: ConversionOperatorKind.Implicit };
        var appliedImplicitly = conversion.IsImplicit
            && (pairIsImplicit || ConstantAppliesImplicitly(conversion, source, target, system));
        return CSharpConversionNames.Numeric(ShapeOf(source), ShapeOf(target), pairIsImplicit, appliedImplicitly);
    }

    private static bool AppliedImplicitly(
        ConversionMetadata conversion, ITypeDefinition source, ITypeDefinition target, ITypeSystem system) =>
        conversion.IsImplicit
        && (conversion.Constant is null || ConstantAppliesImplicitly(conversion, source, target, system));

    private static bool ConstantAppliesImplicitly(
        ConversionMetadata conversion, ITypeDefinition source, ITypeDefinition target, ITypeSystem system) =>
        conversion.Constant is { } constant
        && system.Rule<IConstantConversionRules>()?.ConstantConversion(source, target, constant, system)
            is { } kind && kind is not ConversionKind.None;

    private ConversionTraits EnumTraits(ITypeDefinition source, ITypeDefinition target, bool isImplicit) =>
        CSharpConversionNames.EnumTraits(IntegerShapeOf(source), IntegerShapeOf(target), isImplicit);

    private PrimitiveShape? IntegerShapeOf(ITypeDefinition definition) =>
        definition is RoslynTypeDefinition { Symbol: INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying } }
            ? ShapeOfSymbol(underlying)
            : ShapeOf(definition);

    private bool IsNumeric(ITypeDefinition definition) =>
        ShapeOf(definition) is not null and not PrimitiveShape.Boolean;

    private PrimitiveShape? OperandShapeOfSymbol(ITypeSymbol symbol) =>
        symbol is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying }
            ? ShapeOfSymbol(underlying)
            : ShapeOfSymbol(symbol);

    internal PrimitiveShape? ShapeOfSymbol(ITypeSymbol symbol) => symbol switch {
        INamedTypeSymbol { TypeKind: TypeKind.Enum } => null,
        _ => symbol.SpecialType switch {
            SpecialType.System_Boolean => PrimitiveShape.Boolean,
            SpecialType.System_Char => PrimitiveShape.Character,
            SpecialType.System_SByte => PrimitiveShape.SByte,
            SpecialType.System_Byte => PrimitiveShape.Byte,
            SpecialType.System_Int16 => PrimitiveShape.Int16,
            SpecialType.System_UInt16 => PrimitiveShape.UInt16,
            SpecialType.System_Int32 => PrimitiveShape.Int32,
            SpecialType.System_UInt32 => PrimitiveShape.UInt32,
            SpecialType.System_Int64 => PrimitiveShape.Int64,
            SpecialType.System_UInt64 => PrimitiveShape.UInt64,
            SpecialType.System_IntPtr => PrimitiveShape.NativeInt,
            SpecialType.System_UIntPtr => PrimitiveShape.NativeUInt,
            SpecialType.System_Single => PrimitiveShape.Float32,
            SpecialType.System_Double => PrimitiveShape.Float64,
            SpecialType.System_Decimal => PrimitiveShape.Decimal,
            _ => null,
        },
    };

    private bool IsString(ITypeDefinition definition) =>
        definition is RoslynTypeDefinition { Symbol.SpecialType: SpecialType.System_String };

    private static bool DeclaresEqualityOperator(ITypeSymbol symbol) {
        for (var type = symbol as INamedTypeSymbol; type is not null; type = type.BaseType) {
            if (type.GetMembers("op_Equality").OfType<IMethodSymbol>().Any()
                || type.GetMembers("op_Inequality").OfType<IMethodSymbol>().Any())
                return true;
        }
        return false;
    }

    private ITypeOperator EqualityWithNull(OperatorKind kind, RoslynTypeDefinition type, ITypeDefinition boolDefinition) {
        var parameter = type.Symbol is INamedTypeSymbol { TypeKind: TypeKind.Interface }
            ? ObjectDefinition
            : DeclaresEqualityOperator(type.Symbol) ? type : ObjectDefinition;
        return new RoslynOperator(kind, parameter, boolDefinition, [parameter, parameter]);
    }

    private static bool IsSpanSymbol(ITypeSymbol symbol) =>
        symbol is INamedTypeSymbol named
        && named.OriginalDefinition.ToDisplayString(CSharpSpelling.Type) is "System.Span<T>" or "System.ReadOnlySpan<T>";

    private static bool IsInlineArraySymbol(ITypeSymbol symbol) =>
        symbol.GetAttributes().Any(static attribute => attribute.AttributeClass is { Name: "InlineArrayAttribute" });

    private static bool IsNullableDefinition(ITypeDefinition definition) =>
        definition is RoslynTypeDefinition { Symbol: INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } };

    private ITypeDefinition? Lift(ITypeDefinition definition) {
        if (definition is not RoslynTypeDefinition roslyn || !roslyn.Symbol.IsValueType
            || IsNullableDefinition(definition))
            return definition;
        if (roslyn.Symbol is not INamedTypeSymbol && roslyn.Symbol is not ITypeParameterSymbol)
            return definition;
        var nullable = compilation.GetSpecialType(SpecialType.System_Nullable_T).Construct(roslyn.Symbol);
        return Define(nullable);
    }

    private ITypeSymbol Unwrap(ITypeSymbol symbol) =>
        symbol is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0] : symbol;

    private ITypeSymbol? SymbolOf(PrimitiveShape shape) => shape switch {
        PrimitiveShape.Boolean => compilation.GetSpecialType(SpecialType.System_Boolean),
        PrimitiveShape.Character => compilation.GetSpecialType(SpecialType.System_Char),
        PrimitiveShape.SByte => compilation.GetSpecialType(SpecialType.System_SByte),
        PrimitiveShape.Byte => compilation.GetSpecialType(SpecialType.System_Byte),
        PrimitiveShape.Int16 => compilation.GetSpecialType(SpecialType.System_Int16),
        PrimitiveShape.UInt16 => compilation.GetSpecialType(SpecialType.System_UInt16),
        PrimitiveShape.Int32 => compilation.GetSpecialType(SpecialType.System_Int32),
        PrimitiveShape.UInt32 => compilation.GetSpecialType(SpecialType.System_UInt32),
        PrimitiveShape.Int64 => compilation.GetSpecialType(SpecialType.System_Int64),
        PrimitiveShape.UInt64 => compilation.GetSpecialType(SpecialType.System_UInt64),
        PrimitiveShape.NativeInt => compilation.GetSpecialType(SpecialType.System_IntPtr),
        PrimitiveShape.NativeUInt => compilation.GetSpecialType(SpecialType.System_UIntPtr),
        PrimitiveShape.Float32 => compilation.GetSpecialType(SpecialType.System_Single),
        PrimitiveShape.Float64 => compilation.GetSpecialType(SpecialType.System_Double),
        PrimitiveShape.Decimal => compilation.GetSpecialType(SpecialType.System_Decimal),
        _ => null,
    };

    private static PrimitiveShape? UnaryPromote(PrimitiveShape shape) => shape switch {
        PrimitiveShape.SByte or PrimitiveShape.Byte or PrimitiveShape.Int16 or PrimitiveShape.UInt16 or PrimitiveShape.Character
            => PrimitiveShape.Int32,
        PrimitiveShape.Boolean => null,
        _ => shape,
    };

    private static PrimitiveShape? Promote(PrimitiveShape left, PrimitiveShape right) {
        if (left is PrimitiveShape.Decimal || right is PrimitiveShape.Decimal)
            return left is PrimitiveShape.Float32 or PrimitiveShape.Float64 || right is PrimitiveShape.Float32 or PrimitiveShape.Float64
                ? null : PrimitiveShape.Decimal;
        if (left is PrimitiveShape.Float64 || right is PrimitiveShape.Float64)
            return PrimitiveShape.Float64;
        if (left is PrimitiveShape.Float32 || right is PrimitiveShape.Float32)
            return PrimitiveShape.Float32;
        if (left is PrimitiveShape.UInt64 || right is PrimitiveShape.UInt64) {
            var other = left is PrimitiveShape.UInt64 ? right : left;
            return other is PrimitiveShape.SByte or PrimitiveShape.Int16 or PrimitiveShape.Int32 or PrimitiveShape.Int64
                or PrimitiveShape.NativeInt or PrimitiveShape.Decimal ? null : PrimitiveShape.UInt64;
        }
        if (left is PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt
            || right is PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt) {
            if (left == right)
                return left;
            if (left is PrimitiveShape.NativeUInt || right is PrimitiveShape.NativeUInt) {
                var other = left is PrimitiveShape.NativeUInt ? right : left;
                return other is PrimitiveShape.Byte or PrimitiveShape.UInt16 or PrimitiveShape.UInt32 or PrimitiveShape.Character
                    ? PrimitiveShape.NativeUInt : null;
            }
            var signedOther = left is PrimitiveShape.NativeInt ? right : left;
            return signedOther is PrimitiveShape.UInt32 or PrimitiveShape.UInt64 ? PrimitiveShape.Int64 : PrimitiveShape.NativeInt;
        }
        if (left is PrimitiveShape.Int64 || right is PrimitiveShape.Int64)
            return PrimitiveShape.Int64;
        if (left is PrimitiveShape.UInt32 || right is PrimitiveShape.UInt32) {
            var other = left is PrimitiveShape.UInt32 ? right : left;
            return other is PrimitiveShape.SByte or PrimitiveShape.Int16 or PrimitiveShape.Int32
                ? PrimitiveShape.Int64 : PrimitiveShape.UInt32;
        }
        return PrimitiveShape.Int32;
    }
}

/// <summary>A C# expression form that has no CLR type of its own but is a conversion source in the compiler's model
/// (a lambda, a method group, a null literal, a target-typed new, ...). The shared conversion rule table sees these
/// through the type-system interfaces, so the classification stays in the shared pass.</summary>
internal enum RoslynFormKind {
    Null,
    Lambda,
    MethodGroup,
    CollectionExpression,
    TargetTypedNew,
    Conditional,
    Switch,
    Throw,
    Default,
    InterpolatedString,
    InterpolatedStringHandler,
    StackAlloc,
    Span,
    Union,
}

internal sealed class RoslynFormType(RoslynFormKind kind, RoslynTypeSystem system) : ITypeDefinition {
    public RoslynFormKind Kind { get; } = kind;
    public ITypeSystem System => system;
    public string Name => Spell;
    public string? Namespace => null;
    public string FullName => Spell;
    public ITypeDefinition? BaseType => null;
    public IEnumerable<ITypeDefinition> Interfaces => [];
    public IEnumerable<IParameter> GenericParameters => [];
    public IEnumerable<ITypeMember> Members => [];
    public IEnumerable<ITypeOperator> Operators => [];
    public IEnumerable<ITypeConversion> Conversions => [];

    internal string Spell => Kind switch {
        RoslynFormKind.Null => "null",
        RoslynFormKind.Lambda => "lambda",
        RoslynFormKind.MethodGroup => "method group",
        RoslynFormKind.CollectionExpression => "collection expression",
        RoslynFormKind.TargetTypedNew => "new()",
        RoslynFormKind.Conditional => "conditional expression",
        RoslynFormKind.Switch => "switch expression",
        RoslynFormKind.Throw => "throw",
        RoslynFormKind.Default => "default",
        RoslynFormKind.InterpolatedString => "interpolated string",
        RoslynFormKind.InterpolatedStringHandler => "interpolated string",
        RoslynFormKind.StackAlloc => "stackalloc",
        RoslynFormKind.Span => "span",
        RoslynFormKind.Union => "union",
        _ => "expression",
    };

    internal string Category => Kind switch {
        RoslynFormKind.Null => CSharpConversionNames.Null,
        RoslynFormKind.Lambda => CSharpConversionNames.Lambda,
        RoslynFormKind.MethodGroup => CSharpConversionNames.MethodGroup,
        RoslynFormKind.CollectionExpression => CSharpConversionNames.CollectionExpression,
        RoslynFormKind.TargetTypedNew => CSharpConversionNames.TargetTypedNew,
        RoslynFormKind.Conditional => CSharpConversionNames.Conditional,
        RoslynFormKind.Switch => CSharpConversionNames.Switch,
        RoslynFormKind.Throw => CSharpConversionNames.Throw,
        RoslynFormKind.Default => CSharpConversionNames.Default,
        RoslynFormKind.InterpolatedString => CSharpConversionNames.InterpolatedString,
        RoslynFormKind.InterpolatedStringHandler => CSharpConversionNames.InterpolatedStringHandler,
        RoslynFormKind.StackAlloc => CSharpConversionNames.StackAlloc,
        RoslynFormKind.Span => CSharpConversionNames.Span,
        RoslynFormKind.Union => CSharpConversionNames.Union,
        _ => CSharpConversionNames.BuiltIn,
    };

    public override string ToString() => Spell;
}

internal sealed class RoslynTypeDefinition(ITypeSymbol symbol, RoslynTypeSystem system) : ITypeDefinition {
    public ITypeSymbol Symbol { get; } = symbol;

    public ITypeSystem System => system;

    public string Name => Symbol.Name;

    public string? Namespace => Symbol.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null;

    public string FullName => Symbol.ToDisplayString(CSharpSpelling.ClrType);

    public ITypeDefinition? BaseType => system.Define(Symbol.BaseType);

    public IEnumerable<ITypeDefinition> Interfaces =>
        Symbol.AllInterfaces.Select(system.Define).Where(static type => type is not null)!;

    public IEnumerable<IParameter> GenericParameters => [];

    public IEnumerable<ITypeMember> Members => Symbol is INamedTypeSymbol named
        ? named.GetMembers().OfType<IMethodSymbol>().Where(static method => method.MethodKind is MethodKind.DelegateInvoke or MethodKind.Ordinary)
            .Select(method => new RoslynMethod(method, system))
        : [];

    public IEnumerable<ITypeOperator> Operators => [];

    public IEnumerable<ITypeConversion> Conversions => [];

    public override string ToString() => FullName;
}

internal sealed class RoslynMethod : ITypeMethod {
    private readonly IMethodSymbol? _symbol;
    private readonly string _name;
    private readonly ITypeDefinition _declaring;
    private readonly ITypeDefinition _return;
    private readonly IReadOnlyList<RoslynParameter> _parameters;

    public RoslynMethod(IMethodSymbol symbol, RoslynTypeSystem system) {
        _symbol = symbol;
        _name = symbol.MetadataName;
        _declaring = system.Define(symbol.ContainingType) ?? system.ObjectDefinition;
        _return = system.Define(symbol.ReturnType) ?? system.ObjectDefinition;
        _parameters = [.. symbol.Parameters.Select(parameter => new RoslynParameter(parameter, system))];
    }

    internal RoslynMethod(string name, ITypeDefinition declaring, ITypeDefinition result) {
        _name = name;
        _declaring = declaring;
        _return = result;
        _parameters = [];
    }

    public IMethodSymbol? Symbol => _symbol;

    public MemberKind Kind => MemberKind.Method;

    public string Name => _name;

    public ITypeDefinition MemberTypeDefinition => _return;

    public ITypeDefinition DeclaringTypeDefinition => _declaring;

    public IEnumerable<IParameter> Parameters => _parameters;

    public AccessModifier AccessModifier => AccessModifierOf(_symbol);

    public LifetimeModifier LifetimeModifier =>
        _symbol?.IsStatic == true ? LifetimeModifier.Static : LifetimeModifier.Instance;

    public Mutability Mutability => Mutability.Mutable;

    internal static AccessModifier AccessModifierOf(ISymbol? symbol) => symbol?.DeclaredAccessibility switch {
        Microsoft.CodeAnalysis.Accessibility.Public => AccessModifier.Public,
        Microsoft.CodeAnalysis.Accessibility.Private => AccessModifier.Private,
        Microsoft.CodeAnalysis.Accessibility.Protected or Microsoft.CodeAnalysis.Accessibility.ProtectedAndInternal => AccessModifier.Protected,
        _ => AccessModifier.Internal,
    };
}

internal sealed class RoslynField(IFieldSymbol symbol, RoslynTypeSystem system) : ITypeField {
    public MemberKind Kind => MemberKind.Field;
    public string Name => symbol.Name;
    public ITypeDefinition MemberTypeDefinition => system.Define(symbol.Type) ?? system.ObjectDefinition;
    public ITypeDefinition DeclaringTypeDefinition => system.Define(symbol.ContainingType) ?? system.ObjectDefinition;
    public IEnumerable<IParameter> Parameters => [];
    public AccessModifier AccessModifier => RoslynMethod.AccessModifierOf(symbol);
    public LifetimeModifier LifetimeModifier =>
        symbol.IsStatic ? LifetimeModifier.Static : LifetimeModifier.Instance;
    public Mutability Mutability => symbol switch {
        { IsConst: true } => Mutability.CompileTimeConst,
        { IsReadOnly: true } => Mutability.ReadOnlyAfterInit,
        { IsVolatile: true } => Mutability.VolatileAccess,
        _ => Mutability.Mutable,
    };
}

/// <summary>The compiler-chosen operand type of an array element access index. C# accepts an index implicitly
/// convertible to int, uint, long or ulong and does not narrow it to int, so each parameter carries the converted
/// type Roslyn stated for that index.</summary>
internal sealed class RoslynArrayIndexer(IArrayTypeSymbol array, IReadOnlyList<ITypeSymbol> indexTypes, ITypeSymbol resultType, RoslynTypeSystem system) : ITypeProperty {
    public MemberKind Kind => MemberKind.Indexer;
    public string Name => "Item";
    public ITypeDefinition MemberTypeDefinition => system.Define(resultType) ?? system.ObjectDefinition;
    public ITypeDefinition DeclaringTypeDefinition => system.Define(array) ?? system.ObjectDefinition;
    public IEnumerable<IParameter> Parameters =>
        [.. indexTypes.Select((type, position) => new RoslynArrayIndexParameter(position, system.Define(type) ?? system.ObjectDefinition))];
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Instance;
    public Mutability Mutability => Mutability.ReadOnlyAfterInit;
}

internal sealed class RoslynArrayIndexParameter(int position, ITypeDefinition type) : IParameter {
    public int Position => position;
    public string Name => "index";
    public ITypeDefinition ParameterTypeDefinition => type;
    public bool IsOptional => false;
    public object? DefaultValue => null;
}

internal sealed class RoslynProperty(IPropertySymbol symbol, RoslynTypeSystem system) : ITypeProperty {
    internal IPropertySymbol Symbol => symbol;
    public MemberKind Kind => symbol.Parameters.Length > 0 ? MemberKind.Indexer : MemberKind.Property;
    public string Name => symbol.Name;
    public ITypeDefinition MemberTypeDefinition => system.Define(symbol.Type) ?? system.ObjectDefinition;
    public ITypeDefinition DeclaringTypeDefinition => system.Define(symbol.ContainingType) ?? system.ObjectDefinition;
    public IEnumerable<IParameter> Parameters =>
        [.. symbol.Parameters.Select(parameter => new RoslynParameter(parameter, system))];
    public AccessModifier AccessModifier => RoslynMethod.AccessModifierOf(symbol);
    public LifetimeModifier LifetimeModifier =>
        symbol.IsStatic ? LifetimeModifier.Static : LifetimeModifier.Instance;
    public Mutability Mutability => symbol.SetMethod is null ? Mutability.ReadOnlyAfterInit : Mutability.Mutable;
}

/// <summary>A method Roslyn states as an operator but whose declaration is a compiler built-in (decimal's operators).</summary>
internal sealed class RoslynSyntheticMethod(string name, ITypeDefinition declaring, ITypeDefinition result) : ITypeMethod {
    public MemberKind Kind => MemberKind.Method;
    public string Name => name;
    public ITypeDefinition MemberTypeDefinition => result;
    public ITypeDefinition DeclaringTypeDefinition => declaring;
    public IEnumerable<IParameter> Parameters => [];
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Static;
    public Mutability Mutability => Mutability.Mutable;
}

internal sealed class RoslynConstructor : ITypeConstructor {
    private readonly IMethodSymbol _symbol;
    private readonly IReadOnlyList<RoslynParameter> _parameters;
    private readonly ITypeDefinition _declaring;

    public RoslynConstructor(IMethodSymbol symbol, RoslynTypeSystem system) {
        _symbol = symbol;
        _declaring = system.Define(symbol.ContainingType) ?? system.ObjectDefinition;
        _parameters = [.. symbol.Parameters.Select(parameter => new RoslynParameter(parameter, system))];
    }

    internal IMethodSymbol Symbol => _symbol;

    public MemberKind Kind => MemberKind.Constructor;
    public string Name => ".ctor";
    public ITypeDefinition MemberTypeDefinition => _declaring;
    public ITypeDefinition DeclaringTypeDefinition => _declaring;
    public IEnumerable<IParameter> Parameters => _parameters;
    public AccessModifier AccessModifier => AccessModifier.Public;
    public LifetimeModifier LifetimeModifier => LifetimeModifier.Instance;
    public Mutability Mutability => Mutability.Mutable;
}

internal sealed class RoslynParameter(IParameterSymbol symbol, RoslynTypeSystem system) : IParameter {
    public int Position => symbol.Ordinal;
    public string Name => symbol.Name;
    public ITypeDefinition ParameterTypeDefinition => system.Define(symbol.Type) ?? system.ObjectDefinition;
    public bool IsOptional => symbol.IsOptional;
    public object? DefaultValue => symbol.HasExplicitDefaultValue ? symbol.ExplicitDefaultValue : null;
}

internal sealed class RoslynTypeConversion(
    ConversionOperatorKind kind, ITypeDefinition source, ITypeDefinition result, ITypeMethod? method) : ITypeConversion {
    public ConversionOperatorKind Kind => kind;
    public ITypeDefinition SourceTypeDefinition => source;
    public ITypeDefinition ResultTypeDefinition => result;
    public ITypeMethod? Method => method;
}

internal sealed class RoslynOperator(
    OperatorKind kind, ITypeDefinition declaring, ITypeDefinition result, IReadOnlyList<ITypeDefinition> parameters) : ITypeOperator {
    public OperatorKind Kind => kind;
    public ITypeDefinition DeclaringTypeDefinition => declaring;
    public ITypeDefinition ResultTypeDefinition => result;
    public ITypeMethod? Method => null;
    public IEnumerable<IParameter> Parameters =>
        [.. parameters.Select((type, index) => new RoslynOperatorParameter(index, type))];
}

internal sealed class RoslynOperatorParameter(int position, ITypeDefinition type) : IParameter {
    public int Position => position;
    public string Name => position == 0 ? "left" : "right";
    public ITypeDefinition ParameterTypeDefinition => type;
    public bool IsOptional => false;
    public object? DefaultValue => null;
}
