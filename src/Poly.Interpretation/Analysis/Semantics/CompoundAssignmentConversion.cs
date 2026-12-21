using Poly.Introspection;
using Poly.Introspection.CommonLanguageRuntime;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;

namespace Poly.Interpretation.Analysis.Semantics;

/// <summary>C#'s compound-assignment result conversion (§12.21.4), shared by analysis and the VM emitter.</summary>
internal static class CompoundAssignmentConversion {
    /// <summary>True when <paramref name="assignment"/> is a compound write whose operator result may take the
    /// explicit conversion back to its destination: the destination is the binary's left member access and the
    /// right operand converts implicitly to the destination type (constant-aware), or the operator is a shift.</summary>
    public static bool AllowsExplicitResult(
        Assignment assignment, INodeMetadataProvider provider, ITypeSystem system) {
        ArgumentNullException.ThrowIfNull(assignment);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(system);
        if (!assignment.IsCompound || assignment.Destination is not Member destination)
            return false;
        if (assignment.Value is not BinaryOperation binary || !SameMemberAccess(binary.LeftHandValue, destination))
            return false;
        if (binary is ShiftLeft or ShiftRight)
            return true;
        if (provider.GetResolvedMember(destination)?.MemberTypeDefinition is not { } destinationType)
            return false;
        var right = provider.GetEffectiveNode(binary.RightHandValue);
        if (right is Constant { Value: null })
            return SyntaxTypeCompatibilityAnalyzer.AcceptsNull(destinationType);
        var rightType = provider.GetResolvedType(right)
            ?? (right is Constant { Value: not null } constant
                ? system.ClrDefinitionOf(constant.Value.GetType())
                : null);
        if (rightType is null)
            return false;
        return ConversionRules.Classify(system, rightType, destinationType, explicitAllowed: false,
            ConversionRules.ConstantValueOf(provider, binary.RightHandValue)).Exists;
    }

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
            (NamedTypeReference a, NamedTypeReference b) => string.Equals(a.FullName, b.FullName, StringComparison.Ordinal),
            (IndexAccess a, IndexAccess b) => SameReceiver(a.Value, b.Value)
                && a.Arguments.Count() == b.Arguments.Count()
                && a.Arguments.Zip(b.Arguments).All(pair => SameReceiver(pair.First, pair.Second)),
            _ => false,
        };
    }
}
