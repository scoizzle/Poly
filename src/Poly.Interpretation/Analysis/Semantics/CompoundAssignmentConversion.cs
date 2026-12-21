using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>How a compound member write converts its operator result under C# §12.21.4.</summary>
internal enum CompoundConversionKind {
    /// <summary>The shape is not a qualifying compound member write or no conversion exists.</summary>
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
    /// <summary>Classifies a compound member assignment. A qualifying shape is one of C#'s compound-assignable
    /// binary operators whose left operand is the same member access as the assignment destination; the result
    /// converts implicitly first, otherwise the result must convert explicitly, and the right operand must convert
    /// implicitly to the destination (constant-aware) or the operator must be a shift.</summary>
    public static CompoundConversionKind Classify(
        Assignment assignment, INodeMetadataProvider provider, ITypeSystem system) {
        ArgumentNullException.ThrowIfNull(assignment);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(system);
        if (!assignment.IsCompound || assignment.Destination is not Member destination)
            return CompoundConversionKind.None;
        if (assignment.Value is not BinaryOperation binary
            || !IsCompoundAssignableOperator(binary)
            || !SameMemberAccess(binary.LeftHandValue, destination))
            return CompoundConversionKind.None;
        if (provider.GetResolvedMember(destination)?.MemberTypeDefinition is not { } destinationType)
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

    /// <summary>The binary operators the reader desugars with <c>IsCompound</c> and C# makes
    /// compound-assignable (§12.21.4): arithmetic, bitwise and left shift. Comparison, coalesce and
    /// logical operators are never compound-assignable.</summary>
    private static bool IsCompoundAssignableOperator(BinaryOperation binary) =>
        binary is Add or Subtract or Multiply or Divide or Modulo
            or BitwiseAnd or BitwiseOr or BitwiseXor or ShiftLeft;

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
