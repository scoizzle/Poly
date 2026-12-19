using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.Interpretation;

namespace Poly.Extensions.Product;

/// <summary>
/// The HTTP status table for the support scaffold's <c>Poly.Runtime.DomainFailureKind</c>.
/// It is a product concern (only HTTP hosts call it), so it is not part of the shared
/// support scaffold; the HTTP artifact contributor emits it as <c>Poly.Runtime.Http.cs</c>.
/// </summary>
internal static class DomainFailureStatusSupport {
    internal const string FileName = "Poly.Runtime.Http.cs";

    /// <summary>The emitted HTTP status table as one block-named compilation unit.</summary>
    internal static CompilationUnitNode Unit() =>
        new([], "Poly.Runtime", [Definition()], null);

    internal static string Source() => new CSharpWriter().Write(Unit());

    private static TypeDefinitionNode Definition() {
        var kind = new Parameter("kind", SupportType("DomainFailureKind"));
        var arms = new (string Kind, int Status)[] {
            ("Link", 409),
            ("Conflict", 409),
            ("Unique", 409),
            ("Cascade", 500),
            ("Required", 400),
            ("Stage", 409),
            ("Policy", 422),
            ("Range", 400),
            ("Length", 400),
            ("Pattern", 400),
            ("Enum", 400),
            ("Arithmetic", 400),
            ("Argument", 400),
            ("Constraint", 400),
        };
        var body = new List<Node>();
        foreach (var (name, status) in arms)
            body.Add(new IfStatement(
                new Equal(kind, new Member(SupportType("DomainFailureKind"), name)),
                new Block([new Return(new Constant(status))])));
        body.Add(new ThrowStatement(new New(
            new NamedTypeReference("System.ArgumentOutOfRangeException"),
            new Constant("kind"),
            kind,
            new Constant("No HTTP status is defined for this domain failure kind."))));
        var http = new MethodDefinitionNode(
            "Http",
            TypeReference.To(typeof(int)),
            [kind],
            new Block(body),
            IsStatic: true);
        return new TypeDefinitionNode(
            "DomainFailureStatus",
            "Poly.Runtime",
            Methods: [http]) { IsStatic = true };
    }

    private static NamedTypeReference SupportType(string name) =>
        new(name, "Poly.Runtime");
}
