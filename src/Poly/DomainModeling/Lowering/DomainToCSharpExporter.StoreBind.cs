using Poly.Interpretation.CSharp;
using Poly.Ast;
using Poly.Ast.Nodes;

namespace Poly.DomainModeling.Lowering;

public sealed partial class DomainToCSharpExporter {
    internal static Node StoreJobObjectType() =>
        TypeReference.To(typeof(object));

    internal static Node TypedNull(string typeName) =>
        new TypeCast(new Constant(null),
            new OptionalTypeReference(new NamedTypeReference(typeName)));
}