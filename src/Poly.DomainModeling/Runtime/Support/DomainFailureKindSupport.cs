using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Lowering;

namespace Poly.DomainModeling.Runtime.Support;

/// <summary>
/// Generates the support <c>Poly.Runtime.DomainFailureKind</c> enum definition from the single
/// <see cref="FailureKind"/> source. The enum member values print from declaration order; the
/// builder orders by the source values and refuses gaps so the printed ordinals equal them.
/// </summary>
internal static class DomainFailureKindSupport {
    internal static TypeDefinitionNode Definition() {
        var ordered = Enum.GetValues<FailureKind>().OrderBy(static kind => (int)kind).ToArray();
        for (var index = 0; index < ordered.Length; index++) {
            if ((int)ordered[index] != index)
                throw new InvalidOperationException(
                    $"FailureKind values must be contiguous from zero; '{ordered[index]}' is {(int)ordered[index]} at position {index}.");
        }
        var fields = ordered.Select(kind => new FieldDefinitionNode(
            kind.ToString(),
            new NamedTypeReference("DomainFailureKind", SupportSyntax.RuntimeNamespace),
            DefaultValue: new Constant(kind.ToString()),
            IsStatic: true,
            IsConst: true,
            AccessModifier: AccessModifier.Public)).ToArray();
        return new TypeDefinitionNode(
            "DomainFailureKind",
            SupportSyntax.RuntimeNamespace,
            Fields: fields,
            Form: TypeDeclarationForm.Enum);
    }
}
