using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>How a compound assignment converts its operator result under C# §12.21.4.</summary>
internal enum CompoundConversionKind {
    /// <summary>The shape is not a qualifying compound assignment or no conversion exists.</summary>
    None,
    /// <summary>The operator result or the right operand has no resolved type yet; another diagnostic may cover it.</summary>
    Unresolved,
    /// <summary>The operator result converts implicitly to the destination: a plain <c>x = x op y</c>.</summary>
    Implicit,
    /// <summary>The result, right operand and operator qualify for the §12.21.4 explicit result conversion.</summary>
    Explicit,
}

/// <summary>C#'s compound-assignment result conversion (§12.21.4), shared by analysis and the VM emitter.</summary>
internal static class CompoundAssignmentConversion {
    /// <summary>Classifies a compound assignment to a local, parameter, member or index/array element.
    /// A qualifying shape is one of C#'s compound-assignable binary operators whose left operand is the
    /// same destination; the result converts implicitly first (a plain write), otherwise the operator must be
    /// predefined, the result must convert explicitly, and the right operand must convert implicitly to the
    /// destination (constant-aware) or the operator must be a shift.</summary>
    public static CompoundConversionKind Classify(
        Assignment assignment, INodeMetadataProvider provider, ITypeSystem system) {
        ArgumentNullException.ThrowIfNull(assignment);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(system);
        if (!assignment.IsCompound)
            return CompoundConversionKind.None;
        if (system.Rule<ICompoundAssignmentRules>() is not { } rules)
            return CompoundConversionKind.None;
        var destination = assignment.Destination;
        if (assignment.Value is not BinaryOperation binary
            || OperatorKindOf(binary) is not { } operatorKind
            || !rules.IsCompoundAssignable(operatorKind)
            || !SameTarget(binary.LeftHandValue, destination))
            return CompoundConversionKind.None;
        if (DestinationType(destination, provider) is not { } destinationType)
            return CompoundConversionKind.None;
        var result = provider.GetEffectiveNode(assignment.Value);
        var resultType = provider.GetResolvedType(result);
        var right = provider.GetEffectiveNode(binary.RightHandValue);
        var rightType = provider.GetResolvedType(right)
            ?? (right is Constant { Value: not null } constant
                ? system.ClrDefinitionOf(constant.Value.GetType())
                : null);
        if (resultType is null || rightType is null)
            return CompoundConversionKind.Unresolved;
        if (ConversionRules.Classify(system, resultType, destinationType, explicitAllowed: false).Exists)
            return CompoundConversionKind.Implicit;
        if (!rules.IsPredefinedOperator(system, operatorKind, destinationType, rightType))
            return CompoundConversionKind.None;
        if (!ConversionRules.Classify(system, resultType, destinationType, explicitAllowed: true).Exists)
            return CompoundConversionKind.None;
        if (binary is ShiftLeft)
            return CompoundConversionKind.Explicit;
        if (right is Constant { Value: null })
            return SyntaxTypeCompatibilityAnalyzer.AcceptsNull(system, destinationType)
                ? CompoundConversionKind.Explicit
                : CompoundConversionKind.None;
        return ConversionRules.Classify(system, rightType, destinationType, explicitAllowed: false,
            ConversionRules.ConstantValueOf(provider, binary.RightHandValue)).Exists
            ? CompoundConversionKind.Explicit
            : CompoundConversionKind.None;
    }

    /// <summary>True when this compound assignment's explicit result conversion cannot lose information: the
    /// operator's result range over the destination's and right operand's operand ranges lies inside the destination's
    /// range. The language guarantees it for C#'s bitwise small-integral forms, and the range check also recognizes
    /// in-range constants and operators whose result magnitude stays within the left operand's range.</summary>
    public static bool PreservesResultRange(
        Assignment assignment, INodeMetadataProvider provider, ITypeSystem system) {
        ArgumentNullException.ThrowIfNull(assignment);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(system);
        if (!assignment.IsCompound
            || assignment.Value is not BinaryOperation binary
            || OperatorKindOf(binary) is not { } kind)
            return false;
        if (DestinationType(assignment.Destination, provider) is not { } destinationType)
            return false;
        var resultType = provider.GetResolvedType(provider.GetEffectiveNode(assignment.Value));
        var right = provider.GetEffectiveNode(binary.RightHandValue);
        var rightType = provider.GetResolvedType(right)
            ?? (right is Constant { Value: not null } literal
                ? system.ClrDefinitionOf(literal.Value.GetType())
                : null);
        if (resultType is null || rightType is null)
            return false;
        var destinationIsNullable = system.NullableOf(destinationType) is not null;
        if (destinationIsNullable != (system.NullableOf(resultType) is not null)
            || (!destinationIsNullable && system.NullableOf(rightType) is not null))
            return false;
        var destinationUnderlying = system.NullableOf(destinationType) ?? destinationType;
        var resultUnderlying = system.NullableOf(resultType) ?? resultType;
        var rightUnderlying = system.NullableOf(rightType) ?? rightType;
        if (system.Rule<ITypeShapeRules>() is not { } shapes)
            return false;
        var destinationShape = shapes.ShapeOf(destinationUnderlying);
        if (destinationShape is not { } destination || !IsSmallIntegral(destination)
            || ShapeRange(destination) is not { } destinationRange)
            return false;
        var resultShape = shapes.ShapeOf(resultUnderlying);
        if (resultShape is not { } result || !IsIntegral(result))
            return false;
        var constantValue = ConversionRules.ConstantValueOf(provider, binary.RightHandValue);
        Int128 rightMin, rightMax;
        var isConstant = TryIntegralConstant(constantValue, out rightMin);
        if (isConstant) {
            rightMax = rightMin;
        }
        else {
            var rightShape = shapes.ShapeOf(rightUnderlying);
            if (rightShape is not { } rightPrimitive || !IsIntegral(rightPrimitive)
                || ShapeRange(rightPrimitive) is not { } rightRange)
                return false;
            (rightMin, rightMax) = rightRange;
        }
        var leftMin = destinationRange.Min;
        var leftMax = destinationRange.Max;
        switch (kind) {
            case OperatorKind.BitwiseAnd or OperatorKind.BitwiseOr or OperatorKind.BitwiseXor:
                // Two values inside the destination's range bitwise-combine to a value inside it. For an unsigned
                // destination, AND with any integral operand keeps only the left operand's bits, so it always fits.
                if (rightMin >= leftMin && rightMax <= leftMax)
                    return true;
                return kind is OperatorKind.BitwiseAnd && IsUnsigned(destination);
            case OperatorKind.Modulo:
                // The remainder has the dividend's sign and magnitude no larger than the dividend's: inside the range.
                return !(isConstant && rightMin == 0);
            case OperatorKind.Divide:
                return DivisionFits(leftMin, leftMax, rightMin, rightMax, leftMin, leftMax);
            case OperatorKind.Add: {
                    var (min, max) = (leftMin + rightMin, leftMax + rightMax);
                    return min >= leftMin && max <= leftMax;
                }
            case OperatorKind.Subtract: {
                    var (min, max) = (leftMin - rightMax, leftMax - rightMin);
                    return min >= leftMin && max <= leftMax;
                }
            case OperatorKind.Multiply: {
                    Int128[] products = [leftMin * rightMin, leftMin * rightMax, leftMax * rightMin, leftMax * rightMax];
                    var min = products.Min();
                    var max = products.Max();
                    return min >= leftMin && max <= leftMax;
                }
            case OperatorKind.ShiftLeft:
                // Only a zero shift count (masked to the promoted int's width) leaves the operand unchanged.
                return isConstant && (rightMin & 31) == 0;
            default:
                return false;
        }
    }

    private static bool DivisionFits(
        Int128 leftMin, Int128 leftMax, Int128 rightMin, Int128 rightMax,
        Int128 targetMin, Int128 targetMax) {
        var any = false;
        var min = Int128.MaxValue;
        var max = Int128.MinValue;
        void Consider(Int128 divisor) {
            if (divisor == 0)
                return;
            foreach (var dividend in new[] { leftMin, leftMax }) {
                var quotient = dividend / divisor;
                min = Int128.Min(min, quotient);
                max = Int128.Max(max, quotient);
                any = true;
            }
        }
        if (rightMin <= 0 && rightMax >= 0) {
            if (rightMax >= 1) {
                Consider(1);
                Consider(rightMax);
            }
            if (rightMin <= -1) {
                Consider(-1);
                Consider(rightMin);
            }
        }
        else {
            Consider(rightMin);
            Consider(rightMax);
        }
        return any && min >= targetMin && max <= targetMax;
    }

    private static bool IsIntegral(PrimitiveShape shape) => shape is
        PrimitiveShape.SByte or PrimitiveShape.Byte or PrimitiveShape.Int16 or PrimitiveShape.UInt16
        or PrimitiveShape.Character or PrimitiveShape.Int32 or PrimitiveShape.UInt32 or PrimitiveShape.Int64
        or PrimitiveShape.UInt64 or PrimitiveShape.NativeInt or PrimitiveShape.NativeUInt;

    private static bool IsSmallIntegral(PrimitiveShape shape) => shape is
        PrimitiveShape.SByte or PrimitiveShape.Byte or PrimitiveShape.Int16 or PrimitiveShape.UInt16
        or PrimitiveShape.Character;

    private static bool IsUnsigned(PrimitiveShape shape) => shape is
        PrimitiveShape.Byte or PrimitiveShape.UInt16 or PrimitiveShape.Character;

    private static (Int128 Min, Int128 Max)? ShapeRange(PrimitiveShape shape) => shape switch {
        PrimitiveShape.SByte => (sbyte.MinValue, sbyte.MaxValue),
        PrimitiveShape.Byte => (byte.MinValue, byte.MaxValue),
        PrimitiveShape.Int16 => (short.MinValue, short.MaxValue),
        PrimitiveShape.UInt16 or PrimitiveShape.Character => (ushort.MinValue, ushort.MaxValue),
        PrimitiveShape.Int32 => (int.MinValue, int.MaxValue),
        PrimitiveShape.UInt32 => (uint.MinValue, uint.MaxValue),
        PrimitiveShape.Int64 => (long.MinValue, long.MaxValue),
        PrimitiveShape.UInt64 => (ulong.MinValue, ulong.MaxValue),
        PrimitiveShape.NativeInt => (nint.MinValue, nint.MaxValue),
        PrimitiveShape.NativeUInt => (nuint.MinValue, nuint.MaxValue),
        _ => null,
    };

    private static bool TryIntegralConstant(object? value, out Int128 integral) {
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

    /// <summary>The declared type a compound assignment writes into: a variable or parameter's resolved
    /// type, a member's declared type, or an index access element type.</summary>
    public static ITypeDefinition? DestinationType(Node destination, INodeMetadataProvider provider) =>
        destination switch {
            Member member => provider.GetResolvedMember(member)?.MemberTypeDefinition,
            Variable or Parameter or IndexAccess => provider.GetResolvedType(destination),
            _ => null,
        };

    private static OperatorKind? OperatorKindOf(BinaryOperation binary) => binary switch {
        Add => OperatorKind.Add,
        Subtract => OperatorKind.Subtract,
        Multiply => OperatorKind.Multiply,
        Divide => OperatorKind.Divide,
        Modulo => OperatorKind.Modulo,
        BitwiseAnd => OperatorKind.BitwiseAnd,
        BitwiseOr => OperatorKind.BitwiseOr,
        BitwiseXor => OperatorKind.BitwiseXor,
        ShiftLeft => OperatorKind.ShiftLeft,
        _ => null,
    };

    private static bool SameTarget(Node left, Node destination) => (left, destination) switch {
        (Member candidate, Member target) => SameMemberAccess(candidate, target),
        (Variable candidate, Variable target) =>
            string.Equals(candidate.Name, target.Name, StringComparison.Ordinal),
        (Parameter candidate, Parameter target) =>
            string.Equals(candidate.Name, target.Name, StringComparison.Ordinal),
        (IndexAccess candidate, IndexAccess target) => SameReceiver(candidate, target),
        _ => false,
    };

    private static bool SameMemberAccess(Node node, Member destination) =>
        node is Member candidate
        && string.Equals(candidate.MemberName, destination.MemberName, StringComparison.Ordinal)
        && SameReceiver(candidate.Value, destination.Value);

    private static bool SameReceiver(Node left, Node right) {
        if (ReferenceEquals(left, right))
            return true;
        return (left, right) switch {
            (Variable a, Variable b) => string.Equals(a.Name, b.Name, StringComparison.Ordinal),
            (Parameter a, Parameter b) => string.Equals(a.Name, b.Name, StringComparison.Ordinal),
            (ThisReference, ThisReference) => true,
            (Member a, Member b) => SameMemberAccess(a, b),
            (Constant a, Constant b) => Equals(a.Value, b.Value),
            (TypeReference a, TypeReference b) => string.Equals(a.TypeName, b.TypeName, StringComparison.Ordinal),
            (NamedTypeReference a, NamedTypeReference b) => SameNamedTypeReference(a, b),
            (IndexAccess a, IndexAccess b) => SameReceiver(a.Value, b.Value)
                && a.Arguments.Count() == b.Arguments.Count()
                && a.Arguments.Zip(b.Arguments).All(pair => SameReceiver(pair.First, pair.Second)),
            _ => false,
        };
    }

    private static bool SameNamedTypeReference(NamedTypeReference left, NamedTypeReference right) =>
        string.Equals(left.FullName, right.FullName, StringComparison.Ordinal)
        && SameTypeArguments(left.TypeArguments, right.TypeArguments);

    private static bool SameTypeArguments(IReadOnlyList<Node>? left, IReadOnlyList<Node>? right) {
        if (left is null || left.Count == 0)
            return right is null || right.Count == 0;
        if (right is null || left.Count != right.Count)
            return false;
        return left.Zip(right).All(pair => SameTypeReference(pair.First, pair.Second));
    }

    private static bool SameTypeReference(Node left, Node right) {
        if (ReferenceEquals(left, right))
            return true;
        return (left, right) switch {
            (NamedTypeReference a, NamedTypeReference b) => SameNamedTypeReference(a, b),
            (TypeReference a, TypeReference b) => string.Equals(a.TypeName, b.TypeName, StringComparison.Ordinal),
            (Constant a, Constant b) => Equals(a.Value, b.Value),
            _ => string.Equals(left.ToString(), right.ToString(), StringComparison.Ordinal),
        };
    }
}
