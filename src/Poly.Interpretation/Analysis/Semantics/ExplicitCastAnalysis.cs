using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Interpretation.Analysis.ConstantFolding;
using Poly.Introspection;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>What an explicit cast can do to a value at this site. The pair's <see cref="ConversionTraits"/> stay
/// a fact about the types; this is the finding's reason, narrowed by constants, guards and operators.</summary>
[Flags]
internal enum ExplicitCastIssues {
    None = 0,
    Truncation = 1 << 0,
    OutOfRange = 1 << 1,
    Overflow = 1 << 2,
    Precision = 1 << 3,
}

/// <summary>A conservative closed interval over the values an expression can hold at one point in a method. Integral
/// arithmetic uses decimal so every C# integral width fits; unknown bounds are <see cref="decimal.MinValue"/> and
/// <see cref="decimal.MaxValue"/>. <see cref="Fractional"/> says a non-integral value is possible.</summary>
internal readonly record struct ValueRange(decimal Min, decimal Max, bool Fractional) {
    public static readonly ValueRange Full = new(decimal.MinValue, decimal.MaxValue, true);
    public static ValueRange Exact(decimal value) => new(value, value, value != decimal.Truncate(value));
    public static ValueRange Integral(decimal min, decimal max) => new(min, max, false);

    public bool Fits(decimal min, decimal max) => Min >= min && Max <= max;

    public ValueRange Intersect(ValueRange other) => new(
        Math.Max(Min, other.Min), Math.Min(Max, other.Max), Fractional && other.Fractional);

    public ValueRange Union(ValueRange other) => new(
        Math.Min(Min, other.Min), Math.Max(Max, other.Max), Fractional || other.Fractional);

    public ValueRange WithFractional(bool fractional) => this with { Fractional = fractional };
}

/// <summary>Variable ranges known at the current point in a statement sequence. A child scope starts from its parent
/// and copies outer updates back, so a guard or clamp stays in force for later statements without leaking locals.</summary>
internal sealed class RangeEnvironment {
    private readonly Dictionary<string, ValueRange> _ranges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Node> _predicates = new(StringComparer.Ordinal);

    public RangeEnvironment() { }

    public RangeEnvironment(RangeEnvironment? other) {
        if (other is null)
            return;
        foreach (var (name, range) in other._ranges)
            _ranges[name] = range;
        foreach (var (name, predicate) in other._predicates)
            _predicates[name] = predicate;
    }

    public RangeEnvironment Clone() => new(this);

    public bool TryGet(string name, out ValueRange range) => _ranges.TryGetValue(name, out range);

    public void Set(string name, ValueRange range) => _ranges[name] = range;

    public bool TryGetPredicate(string name, out Node predicate) => _predicates.TryGetValue(name, out predicate!);

    public void SetPredicate(string name, Node predicate) => _predicates[name] = predicate;

    public void RemovePredicate(string name) => _predicates.Remove(name);

    /// <summary>Drops every recorded predicate that reads <paramref name="name"/>, because its value changed.</summary>
    public void InvalidatePredicatesReading(string name) {
        foreach (var key in _predicates.Keys.ToArray()) {
            if (MentionsVariable(_predicates[key], name))
                _predicates.Remove(key);
        }
    }

    private static bool MentionsVariable(Node node, string name) {
        if (node is Variable variable && variable.Name == name)
            return true;
        foreach (var child in node.Children)
            if (MentionsVariable(child, name))
                return true;
        return false;
    }

    public void Remove(string name) {
        _ranges.Remove(name);
        _predicates.Remove(name);
    }

    public void Clear() {
        _ranges.Clear();
        _predicates.Clear();
    }

    /// <summary>Merges another path's ranges into this one by taking their union; a name present on only one path
    /// is dropped so no range is claimed that only one path proves. Saved conditions survive only when both paths
    /// state the same condition.</summary>
    public void UnionWith(RangeEnvironment other) {
        foreach (var name in _ranges.Keys.ToArray()) {
            if (other._ranges.TryGetValue(name, out var right))
                _ranges[name] = _ranges[name].Union(right);
            else
                _ranges.Remove(name);
        }
        foreach (var name in _predicates.Keys.ToArray()) {
            if (!other._predicates.TryGetValue(name, out var right) || !ReferenceEquals(_predicates[name], right))
                _predicates.Remove(name);
        }
    }

    /// <summary>Forgets a variable's range and every saved condition that reads it.</summary>
    public void Forget(string name) {
        _ranges.Remove(name);
        InvalidatePredicatesReading(name);
    }

    /// <summary>Applies a child scope's updates to this one; when <paramref name="onlyExisting"/> is true, names the
    /// child introduced stay local.</summary>
    public void Apply(RangeEnvironment child, bool onlyExisting = false) {
        if (onlyExisting) {
            foreach (var name in _ranges.Keys.ToArray()) {
                if (child._ranges.TryGetValue(name, out var range))
                    _ranges[name] = range;
                else
                    _ranges.Remove(name);
            }
            foreach (var name in _predicates.Keys.ToArray()) {
                if (child._predicates.TryGetValue(name, out var predicate))
                    _predicates[name] = predicate;
                else
                    _predicates.Remove(name);
            }
            return;
        }
        _ranges.Clear();
        foreach (var (name, range) in child._ranges)
            _ranges[name] = range;
        _predicates.Clear();
        foreach (var (name, predicate) in child._predicates)
            _predicates[name] = predicate;
    }
}

/// <summary>The answer for one explicit cast: whether this analyzer owns the pair, the loss its value can cause,
/// and whether that loss was suppressed because the value is provably preserved.</summary>
internal readonly record struct ExplicitCastDecision(ExplicitCastIssues Issues, bool SuppressedByRange) {
    public static readonly ExplicitCastDecision NotApplicable = new(ExplicitCastIssues.None, false);
    public static readonly ExplicitCastDecision Suppressed = new(ExplicitCastIssues.None, true);
    public static ExplicitCastDecision Found(ExplicitCastIssues issues) =>
        issues is ExplicitCastIssues.None ? Suppressed : new(issues, false);
}

/// <summary>Classifies an explicit numeric cast against the operand's value range. It runs inside the existing
/// conversion metadata walk: the caller supplies the range environment at the cast, and this asks only whether the
/// cast is provably value-preserving or which loss it can cause.</summary>
internal static class ExplicitCastAnalysis {
    public static ExplicitCastDecision Analyze(
        AnalysisContext context, TypeCast cast, ITypeDefinition source, ITypeDefinition target, RangeEnvironment? ranges) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(cast);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        var shapes = context.TypeSystem.Rule<ITypeShapeRules>();
        if (shapes is null
            || shapes.IsEnumType(context.TypeSystem.NullableOf(source) ?? source)
            || shapes.IsEnumType(context.TypeSystem.NullableOf(target) ?? target))
            return ExplicitCastDecision.NotApplicable;
        var sourceUnderlying = context.TypeSystem.NullableOf(source) ?? source;
        var targetUnderlying = context.TypeSystem.NullableOf(target) ?? target;
        if (shapes.ShapeOf(sourceUnderlying) is not { } from || from is PrimitiveShape.Boolean
            || shapes.ShapeOf(targetUnderlying) is not { } to || to is PrimitiveShape.Boolean
            || from == to)
            return ExplicitCastDecision.NotApplicable;

        var fromFloating = IsFloating(from);
        var fromDecimal = from is PrimitiveShape.Decimal;
        var fromIntegral = IsIntegral(from);
        var toIntegral = IsIntegral(to);
        var toFloating = IsFloating(to);

        // Only the lossy numeric cast classes are part of this check: a widening or identity pair has no issue.
        var relevant = (toIntegral && (fromFloating || fromDecimal))
            || (toIntegral && fromIntegral && IsLossyIntegralPair(from, to))
            || (toFloating && fromDecimal)
            || (toFloating && fromIntegral && IsLossyIntegralToFloatingPair(from, to))
            || (toFloating && fromFloating && from is PrimitiveShape.Float64 && to is PrimitiveShape.Float32);
        if (!relevant)
            return ExplicitCastDecision.NotApplicable;
        if (cast.IsChecked)
            return ExplicitCastDecision.Suppressed;

        var issues = ExplicitCastIssues.None;

        // A written cast whose operand is a known constant is suppressed when the constant arrives unchanged.
        var constant = ConstantValueOf(context, cast.Operand);
        if (constant is not null)
            return ExplicitCastDecision.Found(ConstantIssues(
                constant, from, to, fromFloating, fromDecimal, fromIntegral, toIntegral, toFloating));
        if (toIntegral && (fromFloating || fromDecimal) && IsRoundLikeCall(context, cast.Operand))
            return ExplicitCastDecision.Suppressed;

        var operandRange = RangeOf(context, cast.Operand, ranges, shapes);
        if (toIntegral) {
            if (fromFloating || fromDecimal) {
                if (operandRange.Fractional)
                    issues |= ExplicitCastIssues.Truncation;
            }
            if (TargetRange(to) is { } targetBounds && !operandRange.Fits(targetBounds.Min, targetBounds.Max))
                issues |= IsIntegralArithmetic(cast.Operand) ? ExplicitCastIssues.Overflow : ExplicitCastIssues.OutOfRange;
        }
        else if (toFloating) {
            if (fromDecimal) {
                // decimal has up to 28 significant digits; neither float nor double carries them all.
                issues |= ExplicitCastIssues.Precision;
            }
            if (fromIntegral) {
                var precision = to is PrimitiveShape.Float32 ? 24 : 53;
                var limit = Pow2(precision);
                if (!operandRange.Fits(-limit, limit))
                    issues |= ExplicitCastIssues.Precision;
            }
            if (fromFloating)
                issues |= ExplicitCastIssues.Precision;
        }
        return ExplicitCastDecision.Found(issues);
    }

    private static bool IsLossyIntegralPair(PrimitiveShape from, PrimitiveShape to) =>
        ShapeRange(from, asSource: true) is { } source
        && ShapeRange(to, asSource: false) is { } target
        && !(source.Min >= target.Min && source.Max <= target.Max);

    private static bool IsLossyIntegralToFloatingPair(PrimitiveShape from, PrimitiveShape to) {
        if (!IsIntegral(from))
            return false;
        var precision = to is PrimitiveShape.Float32 ? 24 : 53;
        var limit = Pow2(precision);
        return ShapeRange(from, asSource: true) is { } source
            && !(source.Min >= -limit && source.Max <= limit);
    }

    private static ExplicitCastIssues ConstantIssues(
        object constant, PrimitiveShape from, PrimitiveShape to,
        bool fromFloating, bool fromDecimal, bool fromIntegral, bool toIntegral, bool toFloating) {
        if (toIntegral) {
            if (TargetRange(to) is not { } target)
                return ExplicitCastIssues.None;
            if (constant is float or double)
                return FloatConstantIssues((double)constant, target);
            if (constant is decimal d)
                return DecimalConstantIssues(d, target);
            if (TryIntegral(constant, out var integral)) {
                if (integral < (Int128)target.Min || integral > (Int128)target.Max)
                    return ExplicitCastIssues.OutOfRange;
                return ExplicitCastIssues.None;
            }
            return ExplicitCastIssues.None;
        }
        if (toFloating && fromIntegral && TryIntegral(constant, out var integer)) {
            var precision = to is PrimitiveShape.Float32 ? 24 : 53;
            var limit = Pow2(precision);
            var magnitude = Int128.Abs(integer);
            return magnitude > (Int128)limit ? ExplicitCastIssues.Precision : ExplicitCastIssues.None;
        }
        if (toFloating && fromDecimal && constant is decimal decimalValue) {
            return DecimalRepresentableInFloating(decimalValue, to is PrimitiveShape.Float32)
                ? ExplicitCastIssues.None : ExplicitCastIssues.Precision;
        }
        if (toFloating && fromFloating && constant is float or double) {
            var number = constant is float f ? (double)f : (double)constant;
            if (to is PrimitiveShape.Float32) {
                var narrowed = (float)number;
                return float.IsNaN(narrowed) || float.IsInfinity(narrowed)
                    ? ExplicitCastIssues.OutOfRange
                    : (double)narrowed == number ? ExplicitCastIssues.None : ExplicitCastIssues.Precision;
            }
            return ExplicitCastIssues.None;
        }
        // decimal target from a constant floating value: finite values may still round, and the VM/CLR check range.
        if (fromFloating && constant is float or double) {
            var number = constant is float f2 ? (double)f2 : (double)constant;
            return double.IsNaN(number) || double.IsInfinity(number)
                || number > (double)decimal.MaxValue || number < (double)decimal.MinValue
                ? ExplicitCastIssues.OutOfRange : ExplicitCastIssues.None;
        }
        return ExplicitCastIssues.None;
    }

    private static ExplicitCastIssues FloatConstantIssues(double value, (decimal Min, decimal Max) target) {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return ExplicitCastIssues.OutOfRange;
        var truncated = Math.Truncate(value);
        if (truncated > (double)target.Max || truncated < (double)target.Min)
            return ExplicitCastIssues.OutOfRange;
        return truncated != value ? ExplicitCastIssues.Truncation : ExplicitCastIssues.None;
    }

    private static ExplicitCastIssues DecimalConstantIssues(decimal value, (decimal Min, decimal Max) target) {
        var truncated = decimal.Truncate(value);
        if (truncated < target.Min || truncated > target.Max)
            return ExplicitCastIssues.OutOfRange;
        return truncated != value ? ExplicitCastIssues.Truncation : ExplicitCastIssues.None;
    }

    private static bool DecimalRepresentableInFloating(decimal value, bool single) {
        try {
            if (single) {
                var narrowed = (float)value;
                if (float.IsNaN(narrowed) || float.IsInfinity(narrowed))
                    return false;
                return (decimal)narrowed == value;
            }
            var widened = (double)value;
            if (double.IsNaN(widened) || double.IsInfinity(widened))
                return false;
            return (decimal)widened == value;
        }
        catch (OverflowException) {
            return false;
        }
    }

    internal static object? ConstantValueOf(AnalysisContext context, Node node) {
        var current = node;
        while (current is IImplicitConversionNode conversion)
            current = conversion.Value;
        if (ConversionRules.ConstantValueOf(context, current) is { } direct)
            return direct;
        return ConstantFoldingPass.EvaluateConstant(context, current);
    }

    private static bool IsRoundLikeCall(AnalysisContext context, Node node) {
        var effective = context.GetEffectiveNode(node);
        if (effective is not Invoke invoke || invoke.Arguments.Length == 0)
            return false;
        var method = context.GetResolvedMember(invoke)
            ?? (invoke.Delegate is Member member ? context.GetResolvedMember(member) : null);
        if (method is null)
            return false;
        var declaring = method.DeclaringTypeDefinition.FullName;
        if (declaring is not ("System.Math" or "System.MathF" or "System.Decimal"))
            return false;
        return method.Name is "Floor" or "Ceiling" or "Round" or "Truncate";
    }

    private static bool IsIntegralArithmetic(Node node) => node is
        Add or Subtract or Multiply or ShiftLeft or UnaryMinus;

    public static bool IsIntegral(PrimitiveShape shape) => shape is
        PrimitiveShape.SByte or PrimitiveShape.Byte or PrimitiveShape.Int16 or PrimitiveShape.UInt16
        or PrimitiveShape.Character or PrimitiveShape.Int32 or PrimitiveShape.UInt32 or PrimitiveShape.Int64
        or PrimitiveShape.UInt64 or PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt;

    public static bool IsFloating(PrimitiveShape shape) =>
        shape is PrimitiveShape.Float32 or PrimitiveShape.Float64;

    public static (decimal Min, decimal Max)? ShapeRange(PrimitiveShape shape, bool asSource = true) => shape switch {
        PrimitiveShape.SByte => (sbyte.MinValue, sbyte.MaxValue),
        PrimitiveShape.Byte => (byte.MinValue, byte.MaxValue),
        PrimitiveShape.Int16 => (short.MinValue, short.MaxValue),
        PrimitiveShape.UInt16 or PrimitiveShape.Character => (ushort.MinValue, ushort.MaxValue),
        PrimitiveShape.Int32 => (int.MinValue, int.MaxValue),
        PrimitiveShape.UInt32 => (uint.MinValue, uint.MaxValue),
        PrimitiveShape.Int64 => (long.MinValue, long.MaxValue),
        PrimitiveShape.UInt64 => (ulong.MinValue, ulong.MaxValue),
        PrimitiveShape.NativeInt => asSource ? ((decimal)long.MinValue, long.MaxValue) : (int.MinValue, int.MaxValue),
        PrimitiveShape.NativeUInt => asSource ? ((decimal)ulong.MinValue, ulong.MaxValue) : (uint.MinValue, uint.MaxValue),
        _ => null,
    };

    private static (decimal Min, decimal Max)? TargetRange(PrimitiveShape shape) => ShapeRange(shape, asSource: false);

    public static decimal Pow2(int bits) => (decimal)Math.Pow(2, bits);

    public static bool TryIntegral(object? value, out Int128 integral) {
        switch (value) {
            case sbyte v: integral = v; return true;
            case byte v: integral = v; return true;
            case short v: integral = v; return true;
            case ushort v: integral = v; return true;
            case char v: integral = v; return true;
            case int v: integral = v; return true;
            case uint v: integral = v; return true;
            case long v: integral = v; return true;
            case ulong v: integral = v; return true;
            case nint v: integral = v; return true;
            case nuint v: integral = v; return true;
            default: integral = 0; return false;
        }
    }

    public static ValueRange RangeOf(
        AnalysisContext context, Node node, RangeEnvironment? ranges, ITypeShapeRules shapes) {
        var effective = context.GetEffectiveNode(node);
        if (effective is not Constant && ConstantValueOf(context, node) is { } constant)
            return RangeOfConstant(constant);
        return RangeOfNode(context, effective, ranges, shapes);
    }

    private static ValueRange RangeOfConstant(object value) => value switch {
        sbyte or byte or short or ushort or char or int or uint or long or ulong or nint or nuint =>
            TryIntegral(value, out var integral) ? ValueRange.Exact((decimal)integral) : ValueRange.Full,
        float f when !float.IsNaN(f) && !float.IsInfinity(f) => ExactFloating(f),
        double d when !double.IsNaN(d) && !double.IsInfinity(d) => ExactFloating(d),
        decimal m => ValueRange.Exact(m),
        _ => ValueRange.Full,
    };

    private static ValueRange ExactFloating(double value) {
        try {
            return ValueRange.Exact((decimal)value);
        }
        catch (OverflowException) {
            return value < 0 ? ValueRange.Integral(decimal.MinValue, decimal.MinValue)
                : ValueRange.Integral(decimal.MaxValue, decimal.MaxValue);
        }
    }

    private static ValueRange RangeOfNode(
        AnalysisContext context, Node node, RangeEnvironment? ranges, ITypeShapeRules shapes) {
        switch (node) {
            case Variable variable:
                if (ranges is not null && ranges.TryGet(variable.Name, out var known))
                    return known;
                return TypeRange(context, node, shapes);
            case Constant constant when constant.Value is not null:
                return RangeOfConstant(constant.Value);
            case TypeCast cast:
                return TypeRange(context, node, shapes);
            case Member member when IsNonNegativeLength(context, member):
                return ValueRange.Integral(0, int.MaxValue);
            case UnaryMinus minus: {
                    var operand = RangeOf(context, minus.Operand, ranges, shapes);
                    return new ValueRange(SatNeg(operand.Max), SatNeg(operand.Min), operand.Fractional);
                }
            case Add add:
                return AddRanges(RangeOf(context, add.LeftHandValue, ranges, shapes),
                    RangeOf(context, add.RightHandValue, ranges, shapes));
            case Subtract subtract:
                return SubtractRanges(RangeOf(context, subtract.LeftHandValue, ranges, shapes),
                    RangeOf(context, subtract.RightHandValue, ranges, shapes));
            case Multiply multiply:
                return MultiplyRanges(RangeOf(context, multiply.LeftHandValue, ranges, shapes),
                    RangeOf(context, multiply.RightHandValue, ranges, shapes));
            case Divide divide:
                return DivideRanges(context, divide, ranges, shapes);
            case Modulo modulo:
                return ModuloRanges(context, modulo, ranges, shapes);
            case BitwiseAnd and:
                return BitwiseAndRange(context, and, ranges, shapes);
            case BitwiseOr or:
                return BitwiseOrXorRange(context, or, ranges, shapes);
            case BitwiseXor xor:
                return BitwiseOrXorRange(context, xor, ranges, shapes);
            case Conditional conditional: {
                    var trueRanges = ranges?.Clone() ?? new RangeEnvironment();
                    ApplyAssumptions(context, conditional.Condition, true, trueRanges, shapes);
                    var falseRanges = ranges?.Clone() ?? new RangeEnvironment();
                    ApplyAssumptions(context, conditional.Condition, false, falseRanges, shapes);
                    return RangeOf(context, conditional.IfTrue, trueRanges, shapes)
                        .Union(RangeOf(context, conditional.IfFalse, falseRanges, shapes));
                }
            case Invoke invoke:
                return InvokeRange(context, invoke, ranges, shapes);
            case Coalesce coalesce:
                return RangeOf(context, coalesce.LeftHandValue, ranges, shapes)
                    .Union(RangeOf(context, coalesce.RightHandValue, ranges, shapes));
            default:
                return TypeRange(context, node, shapes);
        }
    }

    private static bool IsNonNegativeLength(AnalysisContext context, Member member) {
        if (!string.Equals(member.MemberName, "Length", StringComparison.Ordinal))
            return false;
        var receiver = context.GetResolvedType(member.Value)
            ?? context.GetResolvedType(context.GetEffectiveNode(member.Value));
        if (receiver is null)
            return false;
        var name = receiver.FullName;
        return name.EndsWith("[]", StringComparison.Ordinal)
            || name is "System.String" or "System.Array"
            || name.StartsWith("System.Span<", StringComparison.Ordinal)
            || name.StartsWith("System.ReadOnlySpan<", StringComparison.Ordinal)
            || name.StartsWith("System.Memory<", StringComparison.Ordinal)
            || name.StartsWith("System.ReadOnlyMemory<", StringComparison.Ordinal);
    }

    public static ValueRange TypeRange(AnalysisContext context, Node node, ITypeShapeRules shapes) {
        var type = context.GetResolvedType(node) ?? context.GetResolvedType(context.GetEffectiveNode(node));
        if (type is null)
            return ValueRange.Full;
        var underlying = context.TypeSystem.NullableOf(type) ?? type;
        if (shapes.ShapeOf(underlying) is not { } shape)
            return ValueRange.Full;
        if (ShapeRange(shape, asSource: true) is { } range)
            return ValueRange.Integral(range.Min, range.Max);
        if (IsFloating(shape) || shape is PrimitiveShape.Decimal)
            return ValueRange.Full;
        return ValueRange.Full;
    }

    private static ValueRange AddRanges(ValueRange left, ValueRange right) => new(
        SatAdd(left.Min, right.Min), SatAdd(left.Max, right.Max), left.Fractional || right.Fractional);

    private static ValueRange SubtractRanges(ValueRange left, ValueRange right) => new(
        SatSub(left.Min, right.Max), SatSub(left.Max, right.Min), left.Fractional || right.Fractional);

    private static ValueRange MultiplyRanges(ValueRange left, ValueRange right) {
        decimal[] products = [
            SatMul(left.Min, right.Min), SatMul(left.Min, right.Max),
            SatMul(left.Max, right.Min), SatMul(left.Max, right.Max),
        ];
        return new ValueRange(products.Min(), products.Max(), left.Fractional || right.Fractional);
    }

    private static decimal SatAdd(decimal left, decimal right) {
        try { return left + right; }
        catch (OverflowException) { return left < 0 || right < 0 ? decimal.MinValue : decimal.MaxValue; }
    }

    private static decimal SatSub(decimal left, decimal right) {
        try { return left - right; }
        catch (OverflowException) { return left < 0 || right > 0 ? decimal.MinValue : decimal.MaxValue; }
    }

    private static decimal SatMul(decimal left, decimal right) {
        try { return left * right; }
        catch (OverflowException) { return (left < 0) ^ (right < 0) ? decimal.MinValue : decimal.MaxValue; }
    }

    private static decimal SatDiv(decimal left, decimal right) {
        try { return left / right; }
        catch (OverflowException) { return (left < 0) ^ (right < 0) ? decimal.MinValue : decimal.MaxValue; }
    }

    private static bool IsFloatingOrDecimalType(AnalysisContext context, Node node, ITypeShapeRules shapes) {
        var type = context.GetResolvedType(node) ?? context.GetResolvedType(context.GetEffectiveNode(node));
        if (type is null)
            return true;
        var shape = shapes.ShapeOf(context.TypeSystem.NullableOf(type) ?? type);
        return shape is PrimitiveShape.Float32 or PrimitiveShape.Float64 or PrimitiveShape.Decimal;
    }

    private static ValueRange DivideRanges(
        AnalysisContext context, Divide divide, RangeEnvironment? ranges, ITypeShapeRules shapes) {
        var left = RangeOf(context, divide.LeftHandValue, ranges, shapes);
        var right = RangeOf(context, divide.RightHandValue, ranges, shapes);
        if (right.Min <= 0 && right.Max >= 0)
            return TypeRange(context, divide, shapes);
        decimal[] values = [
            SatDiv(left.Min, right.Min), SatDiv(left.Min, right.Max),
            SatDiv(left.Max, right.Min), SatDiv(left.Max, right.Max),
        ];
        return new ValueRange(values.Min(), values.Max(),
            left.Fractional || right.Fractional || IsFloatingOrDecimalType(context, divide, shapes));
    }

    private static ValueRange ModuloRanges(
        AnalysisContext context, Modulo modulo, RangeEnvironment? ranges, ITypeShapeRules shapes) {
        var left = RangeOf(context, modulo.LeftHandValue, ranges, shapes);
        var right = RangeOf(context, modulo.RightHandValue, ranges, shapes);
        var fractional = IsFloatingOrDecimalType(context, modulo, shapes);
        if (right.Min > 0 && right.Max == right.Min) {
            var max = right.Min - 1;
            if (left.Min >= 0)
                return new ValueRange(0, Math.Min(left.Max, max), fractional);
            return new ValueRange(-max, max, fractional);
        }
        return TypeRange(context, modulo, shapes);
    }

    private static ValueRange BitwiseAndRange(
        AnalysisContext context, BitwiseAnd and, RangeEnvironment? ranges, ITypeShapeRules shapes) {
        var left = RangeOf(context, and.LeftHandValue, ranges, shapes);
        var right = RangeOf(context, and.RightHandValue, ranges, shapes);
        var leftConstant = ConstantAsUnsignedMask(context, and.LeftHandValue);
        var rightConstant = ConstantAsUnsignedMask(context, and.RightHandValue);
        var mask = rightConstant ?? leftConstant;
        if (mask is { } positive)
            return ValueRange.Integral(0, Math.Min(positive, decimal.MaxValue));
        decimal? bound = null;
        if (left.Min >= 0 && BitBound(left.Max) is { } leftBound)
            bound = leftBound;
        if (right.Min >= 0 && BitBound(right.Max) is { } rightBound)
            bound = bound is { } existing ? Math.Min(existing, rightBound) : rightBound;
        if (bound is { } upper)
            return ValueRange.Integral(0, upper);
        return TypeRange(context, and, shapes);
    }

    private static ValueRange BitwiseOrXorRange(
        AnalysisContext context, BinaryOperation operation, RangeEnvironment? ranges, ITypeShapeRules shapes) {
        var left = RangeOf(context, operation.LeftHandValue, ranges, shapes);
        var right = RangeOf(context, operation.RightHandValue, ranges, shapes);
        if (left.Min >= 0 && right.Min >= 0) {
            var bound = BitBound(Math.Max(left.Max, right.Max));
            if (bound is { } upper)
                return ValueRange.Integral(0, upper);
        }
        return TypeRange(context, operation, shapes);
    }

    private static decimal? ConstantAsUnsignedMask(AnalysisContext context, Node node) {
        if (ConstantValueOf(context, node) is not { } value || !TryIntegral(value, out var integral))
            return null;
        return integral >= 0 ? (decimal)integral : null;
    }

    private static decimal? BitBound(decimal max) {
        if (max < 0 || max > (decimal)ulong.MaxValue)
            return null;
        var bits = 0;
        var value = (ulong)max;
        while (value > 0) {
            bits++;
            value >>= 1;
        }
        if (bits >= 64)
            return ulong.MaxValue;
        return (decimal)((1UL << bits) - 1);
    }

    private static ValueRange InvokeRange(
        AnalysisContext context, Invoke invoke, RangeEnvironment? ranges, ITypeShapeRules shapes) {
        var method = context.GetResolvedMember(invoke);
        var declaring = method?.DeclaringTypeDefinition.FullName;
        if (declaring is "System.Math" or "System.MathF" or "System.Decimal" && method is not null) {
            switch (method.Name) {
                case "Clamp" when invoke.Arguments.Length >= 3: {
                        var value = RangeOf(context, invoke.Arguments[0], ranges, shapes);
                        var min = ConstantAsDecimal(context, invoke.Arguments[1]);
                        var max = ConstantAsDecimal(context, invoke.Arguments[2]);
                        if (min is { } lower && max is { } upper && lower <= upper)
                            return new ValueRange(Math.Max(value.Min, lower), Math.Min(value.Max, upper), value.Fractional)
                                .Intersect(new ValueRange(lower, upper, value.Fractional));
                        return value;
                    }
                case "Min" when invoke.Arguments.Length >= 2: {
                        var a = RangeOf(context, invoke.Arguments[0], ranges, shapes);
                        var b = RangeOf(context, invoke.Arguments[1], ranges, shapes);
                        return new ValueRange(Math.Min(a.Min, b.Min), Math.Min(a.Max, b.Max), a.Fractional || b.Fractional);
                    }
                case "Max" when invoke.Arguments.Length >= 2: {
                        var a = RangeOf(context, invoke.Arguments[0], ranges, shapes);
                        var b = RangeOf(context, invoke.Arguments[1], ranges, shapes);
                        return new ValueRange(Math.Max(a.Min, b.Min), Math.Max(a.Max, b.Max), a.Fractional || b.Fractional);
                    }
                case "Floor" or "Ceiling" or "Round" or "Truncate" when invoke.Arguments.Length >= 1:
                    return RangeOf(context, invoke.Arguments[0], ranges, shapes).WithFractional(false);
                case "Abs" when invoke.Arguments.Length >= 1: {
                        var value = RangeOf(context, invoke.Arguments[0], ranges, shapes);
                        var max = Math.Max(SatNeg(Math.Min(value.Min, 0)), Math.Max(value.Max, 0));
                        return new ValueRange(0, max, value.Fractional);
                    }
            }
        }
        return TypeRange(context, invoke, shapes);
    }

    private static decimal? ConstantAsDecimal(AnalysisContext context, Node node) {
        if (ConstantValueOf(context, node) is not { } value)
            return null;
        return value switch {
            sbyte v => v, byte v => v, short v => v, ushort v => v, char v => v,
            int v => v, uint v => v, long v => v, ulong v => v, decimal v => v,
            float v when !float.IsNaN(v) && !float.IsInfinity(v) => (decimal)v,
            double v when !double.IsNaN(v) && !double.IsInfinity(v) => (decimal)v,
            nint v => v, nuint v => v,
            _ => null,
        };
    }

    /// <summary>Adds the bounds a condition proves when it is <paramref name="truth"/> at a site after the test.
    /// Only conjunctions, negations and comparisons against constants narrow ranges; anything else proves nothing.</summary>
    public static void ApplyAssumptions(
        AnalysisContext context, Node condition, bool truth, RangeEnvironment env, ITypeShapeRules shapes,
        int depth = 0) {
        if (depth > 8)
            return;
        var effective = context.GetEffectiveNode(condition);
        switch (effective) {
            case Variable variable when env.TryGetPredicate(variable.Name, out var predicate):
                ApplyAssumptions(context, predicate, truth, env, shapes, depth + 1);
                return;
            case BitwiseAnd andNode when truth && IsBooleanOperand(context, andNode, shapes):
                ApplyAssumptions(context, andNode.LeftHandValue, true, env, shapes, depth + 1);
                ApplyAssumptions(context, andNode.RightHandValue, true, env, shapes, depth + 1);
                return;
            case Not notNode:
                ApplyAssumptions(context, notNode.Value, !truth, env, shapes, depth + 1);
                return;
            case And andNode when truth:
                ApplyAssumptions(context, andNode.LeftHandValue, true, env, shapes, depth + 1);
                ApplyAssumptions(context, andNode.RightHandValue, true, env, shapes, depth + 1);
                return;
            case Or orNode when !truth:
                ApplyAssumptions(context, orNode.LeftHandValue, false, env, shapes, depth + 1);
                ApplyAssumptions(context, orNode.RightHandValue, false, env, shapes, depth + 1);
                return;
            case And when !truth:
            case Or when truth:
                return;
            case Equal or NotEqual: {
                    var (left, right) = effective is Equal eq
                        ? (eq.LeftHandValue, eq.RightHandValue)
                        : (((NotEqual)effective).LeftHandValue, ((NotEqual)effective).RightHandValue);
                    var equal = (effective is Equal) == truth;
                    if (NameOf(left) is { } leftName && ConstantAsDecimal(context, right) is { } rightValue)
                        SetEquality(env, context, leftName, left, rightValue, equal, shapes);
                    else if (NameOf(right) is { } rightName && ConstantAsDecimal(context, left) is { } leftValue)
                        SetEquality(env, context, rightName, right, leftValue, equal, shapes);
                    return;
                }
            case LessThan less:
                ApplyComparison(context, less.LeftHandValue, less.RightHandValue, RangeComparison.LessThan, truth, env, shapes);
                return;
            case LessThanOrEqual lessOrEqual:
                ApplyComparison(context, lessOrEqual.LeftHandValue, lessOrEqual.RightHandValue, RangeComparison.LessThanOrEqual, truth, env, shapes);
                return;
            case GreaterThan greater:
                ApplyComparison(context, greater.LeftHandValue, greater.RightHandValue, RangeComparison.GreaterThan, truth, env, shapes);
                return;
            case GreaterThanOrEqual greaterOrEqual:
                ApplyComparison(context, greaterOrEqual.LeftHandValue, greaterOrEqual.RightHandValue, RangeComparison.GreaterThanOrEqual, truth, env, shapes);
                return;
            case IsPattern isPattern when NameOf(isPattern.Operand) is { } subjectName:
                ApplyPatternAssumptions(context, subjectName, isPattern.Operand, isPattern.Pattern, truth, env, shapes);
                return;
        }
    }

    private static void ApplyPatternAssumptions(
        AnalysisContext context, string name, Node subject, Pattern pattern, bool truth, RangeEnvironment env, ITypeShapeRules shapes) {
        switch (pattern) {
            case LogicalPattern { Kind: LogicalPatternKind.And } andPattern when truth:
                ApplyPatternAssumptions(context, name, subject, andPattern.Left, true, env, shapes);
                ApplyPatternAssumptions(context, name, subject, andPattern.Right!, true, env, shapes);
                return;
            case LogicalPattern { Kind: LogicalPatternKind.Or } orPattern when !truth:
                ApplyPatternAssumptions(context, name, subject, orPattern.Left, false, env, shapes);
                ApplyPatternAssumptions(context, name, subject, orPattern.Right!, false, env, shapes);
                return;
            case LogicalPattern { Kind: LogicalPatternKind.And }:
            case LogicalPattern { Kind: LogicalPatternKind.Or }:
                return;
            case LogicalPattern { Kind: LogicalPatternKind.Not } notPattern:
                ApplyPatternAssumptions(context, name, subject, notPattern.Left, !truth, env, shapes);
                return;
            case ConstantPattern constant when truth && ConstantAsDecimal(context, constant.Value) is { } value:
                env.Set(name, new ValueRange(value, value, value != decimal.Truncate(value)));
                return;
            case RelationalPattern relational when ConstantAsDecimal(context, relational.Value) is { } bound: {
                    var comparison = relational.Operator switch {
                        RelationalPatternOperator.LessThan => RangeComparison.LessThan,
                        RelationalPatternOperator.LessThanOrEqual => RangeComparison.LessThanOrEqual,
                        RelationalPatternOperator.GreaterThan => RangeComparison.GreaterThan,
                        RelationalPatternOperator.GreaterThanOrEqual => RangeComparison.GreaterThanOrEqual,
                        _ => RangeComparison.None,
                    };
                    if (comparison is not RangeComparison.None)
                        SetComparison(env, context, name, subject, bound, comparison, truth, shapes);
                    return;
                }
        }
    }

    private static void ApplyComparison(
        AnalysisContext context, Node left, Node right, RangeComparison comparison,
        bool truth, RangeEnvironment env, ITypeShapeRules shapes) {
        if (NameOf(left) is { } name && ConstantAsDecimal(context, right) is { } rightValue) {
            SetComparison(env, context, name, left, rightValue, comparison, truth, shapes);
            return;
        }
        if (NameOf(right) is { } name2 && ConstantAsDecimal(context, left) is { } leftValue) {
            var flipped = comparison switch {
                RangeComparison.LessThan => RangeComparison.GreaterThan,
                RangeComparison.LessThanOrEqual => RangeComparison.GreaterThanOrEqual,
                RangeComparison.GreaterThan => RangeComparison.LessThan,
                RangeComparison.GreaterThanOrEqual => RangeComparison.LessThanOrEqual,
                _ => RangeComparison.None,
            };
            SetComparison(env, context, name2, right, leftValue, flipped, truth, shapes);
        }
    }

    private enum RangeComparison { None, LessThan, LessThanOrEqual, GreaterThan, GreaterThanOrEqual }

    private static void SetComparison(
        RangeEnvironment env, AnalysisContext context, string name, Node operand, decimal bound,
        RangeComparison comparison, bool truth, ITypeShapeRules shapes) {
        if (!truth) {
            comparison = comparison switch {
                RangeComparison.LessThan => RangeComparison.GreaterThanOrEqual,
                RangeComparison.LessThanOrEqual => RangeComparison.GreaterThan,
                RangeComparison.GreaterThan => RangeComparison.LessThanOrEqual,
                RangeComparison.GreaterThanOrEqual => RangeComparison.LessThan,
                _ => RangeComparison.None,
            };
        }
        if (comparison is RangeComparison.None)
            return;
        var current = CurrentRange(env, context, name, operand, shapes);
        var integral = IsIntegralOperand(context, operand, shapes);
        var (min, max) = (current.Min, current.Max);
        switch (comparison) {
            case RangeComparison.LessThan:
                max = Math.Min(max, integral ? SatAdd(bound, -1) : bound);
                break;
            case RangeComparison.LessThanOrEqual:
                max = Math.Min(max, bound);
                break;
            case RangeComparison.GreaterThan:
                min = Math.Max(min, integral ? SatAdd(bound, 1) : bound);
                break;
            case RangeComparison.GreaterThanOrEqual:
                min = Math.Max(min, bound);
                break;
        }
        if (min <= max)
            env.Set(name, new ValueRange(min, max, current.Fractional));
    }

    private static void SetEquality(
        RangeEnvironment env, AnalysisContext context, string name, Node operand, decimal value, bool equal,
        ITypeShapeRules shapes) {
        if (!equal)
            return;
        var fractional = value != decimal.Truncate(value);
        env.Set(name, new ValueRange(value, value, fractional));
    }

    private static ValueRange CurrentRange(
        RangeEnvironment env, AnalysisContext context, string name, Node operand, ITypeShapeRules shapes) {
        if (env.TryGet(name, out var known))
            return known;
        return TypeRange(context, operand, shapes);
    }

    private static bool IsIntegralOperand(AnalysisContext context, Node operand, ITypeShapeRules shapes) {
        var type = context.GetResolvedType(operand) ?? context.GetResolvedType(context.GetEffectiveNode(operand));
        if (type is null)
            return false;
        var shape = shapes.ShapeOf(context.TypeSystem.NullableOf(type) ?? type);
        return shape is { } value && IsIntegral(value);
    }

    private static bool IsBooleanOperand(AnalysisContext context, Node node, ITypeShapeRules shapes) {
        var type = context.GetResolvedType(node) ?? context.GetResolvedType(context.GetEffectiveNode(node));
        return type is not null
            && shapes.ShapeOf(context.TypeSystem.NullableOf(type) ?? type) is PrimitiveShape.Boolean;
    }

    public static bool IsPredicateExpression(Node node) => node is
        Equal or NotEqual or LessThan or LessThanOrEqual or GreaterThan or GreaterThanOrEqual
        or And or Or or Not or IsPattern or BitwiseAnd or BitwiseOr or BitwiseXor;

    private static string? NameOf(Node node) => node is Variable variable ? variable.Name : null;

    private static decimal SatNeg(decimal value) {
        try { return -value; }
        catch (OverflowException) { return decimal.MaxValue; }
    }
}
