using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;
using Poly.DomainModeling.Lowering;
using Poly.Extensions.CSharp;
using Poly.Interpretation;

namespace Poly.Extensions.Product;

/// <summary>
/// The HTTP status table for the support scaffold's <c>Poly.Runtime.DomainFailureKind</c>.
/// It is a product concern (only HTTP hosts call it), so it is not part of the shared
/// support scaffold; the HTTP artifact contributor emits it as <c>Poly.Runtime.Http.cs</c>.
/// </summary>
public static class DomainFailureStatusSupport {
    internal const string FileName = "Poly.Runtime.Http.cs";

    /// <summary>The emitted HTTP status table as one block-named compilation unit.</summary>
    internal static CompilationUnitNode Unit() =>
        new([], "Poly.Runtime", [Definition()], null);

    public static string Source() => new CSharpWriter(name => name, "Poly.Runtime").Write(Unit());

    private static readonly IReadOnlyList<(FailureKind Kind, int Status)> Rows = [
        (FailureKind.Link, 409),
        (FailureKind.Conflict, 409),
        (FailureKind.Unique, 409),
        (FailureKind.Cascade, 500),
        (FailureKind.Required, 400),
        (FailureKind.Stage, 409),
        (FailureKind.Policy, 422),
        (FailureKind.Range, 400),
        (FailureKind.Length, 400),
        (FailureKind.Pattern, 400),
        (FailureKind.Enum, 400),
        (FailureKind.Arithmetic, 400),
        (FailureKind.Argument, 400),
        (FailureKind.Constraint, 400),
        (FailureKind.MissingHandler, 500),
        (FailureKind.MissingTarget, 500),
        (FailureKind.Unauthenticated, 401),
        (FailureKind.Forbidden, 403),
    ];

    /// <summary>The one HTTP status mapping for a domain failure kind; throws for an unknown kind.</summary>
    public static int HttpStatus(FailureKind kind) {
        foreach (var (candidate, status) in Rows) {
            if (candidate == kind)
                return status;
        }
        throw new ArgumentOutOfRangeException(nameof(kind), kind, "No HTTP status is defined for this domain failure kind.");
    }

    /// <summary>
    /// The same canonical kind table, with an optional modeled route override. The override only
    /// changes the wire status after the kind is known to be a real member of the closed table.
    /// </summary>
    public static int HttpStatus(FailureKind kind, int? statusOverride) =>
        statusOverride ?? HttpStatus(kind);

    private static TypeDefinitionNode Definition() {
        var kind = new Parameter("kind", SupportType("DomainFailureKind"));
        var body = new List<Node>();
        foreach (var (failureKind, status) in Rows) {
            var name = failureKind.ToString();
            body.Add(new IfStatement(
                new Equal(kind, new Member(SupportType("DomainFailureKind"), name)),
                new Block([new Return(new Constant(status))])));
        }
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
        var overrideStatus = new Parameter("statusOverride",
            new OptionalTypeReference(TypeReference.To(typeof(int))));
        var httpWithOverride = new MethodDefinitionNode(
            "Http",
            TypeReference.To(typeof(int)),
            [kind, overrideStatus],
            new Block(new Return(new Coalesce(
                overrideStatus,
                new Invoke(new Member(SupportType("DomainFailureStatus"), "Http"), kind)))),
            IsStatic: true);
        return new TypeDefinitionNode(
            "DomainFailureStatus",
            "Poly.Runtime",
            Methods: [http, httpWithOverride]) { IsStatic = true };
    }

    private static NamedTypeReference SupportType(string name) =>
        new(name, "Poly.Runtime");
}
