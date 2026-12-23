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
        var destination = assignment.Destination;
        if (assignment.Value is not BinaryOperation binary
            || OperatorKindOf(binary) is not { } operatorKind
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
        if (!IsPredefinedOperator(system, operatorKind, destinationType, rightType))
            return CompoundConversionKind.None;
        if (!ConversionRules.Classify(system, resultType, destinationType, explicitAllowed: true).Exists)
            return CompoundConversionKind.None;
        if (binary is ShiftLeft)
            return CompoundConversionKind.Explicit;
        if (right is Constant { Value: null })
            return SyntaxTypeCompatibilityAnalyzer.AcceptsNull(destinationType)
                ? CompoundConversionKind.Explicit
                : CompoundConversionKind.None;
        return ConversionRules.Classify(system, rightType, destinationType, explicitAllowed: false,
            ConversionRules.ConstantValueOf(provider, binary.RightHandValue)).Exists
            ? CompoundConversionKind.Explicit
            : CompoundConversionKind.None;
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

    /// <summary>C# §12.21.4 allows the explicit-result branch only for a predefined operator.
    /// A built-in operator has no declared method; decimal's CLR <c>op_*</c> members are the
    /// predefined decimal operators; enum bitwise operators are language-defined.</summary>
    private static bool IsPredefinedOperator(
        ITypeSystem system, OperatorKind kind, ITypeDefinition destinationType, ITypeDefinition rightType) {
        var leftUnderlying = system.NullableOf(destinationType) ?? destinationType;
        var rightUnderlying = system.NullableOf(rightType) ?? rightType;
        var resolution = system.Operator(kind, leftUnderlying, rightUnderlying);
        if (resolution is null)
            return EnumBitwiseRule.Of(kind, leftUnderlying, rightUnderlying) is not null;
        if (resolution.Method is null)
            return true;
        return system.Rule<ITypeShapeRules>()?.ShapeOf(resolution.DeclaringTypeDefinition) is PrimitiveShape.Decimal;
    }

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
