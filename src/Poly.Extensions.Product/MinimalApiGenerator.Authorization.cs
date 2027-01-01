using System.Text;

using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Nodes;

using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;

namespace Poly.Extensions.Product;

// MinimalApiGenerator (Authorization) — .NET/ASP.NET Core authorization lowering for named actor
// policies (#1504 D6/slice 5). This is the only layer naming ASP.NET Core authorization types:
// the model carries the neutral principal-only / resource-based classification and the generated
// handlers delegate to the exact lowered policy methods (one source of truth). Host auth wiring
// (JwtBearer/Identity, route RequireAuthorization, ProblemDetails 401/403) is slice 6a.

public sealed partial class MinimalApiGenerator {
    /// <summary>
    /// Emits the generated ASP.NET Core authorization definitions (one named policy + static
    /// requirement instance + handler per classified actor policy) or null when the domain has none.
    /// </summary>
    internal string? GenerateAuthorizationSource() =>
        ActorAuthorizationSource.Generate(_domain, _analysis, _catalog);

    private bool ActionNeedsPrincipal(Entity entity, string actionName) =>
        ModuleMethod(entity, actionName)?.Parameters?.Any(IsPrincipalSeam) == true;

    /// <summary>
    /// The model-derived 401/403 failure codes an entity action or create can return, read from its
    /// lowered body and the stage, create and subscription bodies it threads the principal into, so
    /// a route's authorization middleware ProblemDetails carries the same code the guard emits.
    /// </summary>
    private (string? Unauthenticated, string? Forbidden) ActorAuthFailureCodes(Entity entity, string actionName) =>
        _catalog is null
            ? (null, null)
            : ActorSeamFacts.AuthFailureCodes(_catalog.AllTypes(), entity.Name, actionName, _domainName);

    private Node RequireActorAuthorization(Node mapCall, Entity entity, string actionName) {
        var chain = new Invoke(new Member(mapCall, "RequireAuthorization"));
        var (unauth, forbidden) = ActorAuthFailureCodes(entity, actionName);
        unauth ??= forbidden;
        var metadata = new New(
            new NamedTypeReference("PolyAuthorizationFailure", CSharpEmit.CSharpNamespace(_domain)),
            unauth is null ? new Constant(null!) : new Constant(unauth),
            forbidden is null ? new Constant(null!) : new Constant(forbidden));
        return new Invoke(new Member(chain, "WithMetadata"), metadata);
    }

}
