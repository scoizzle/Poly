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
    /// The model-derived 401/403 failure codes of an entity action, read from its lowered body
    /// so a route's authorization middleware ProblemDetails carries the same code the guard emits.
    /// </summary>
    private (string? Unauthenticated, string? Forbidden) ActorAuthFailureCodes(Entity entity, string actionName) {
        if (_catalog?.Tree(entity.Name)?.Payload is not IReadOnlyList<TypeDefinitionNode> types)
            return (null, null);
        string? unauth = null;
        string? forbidden = null;
        foreach (var type in types.Where(type => string.Equals(type.Name, entity.Name, StringComparison.Ordinal))) {
            foreach (var method in type.Methods ?? []) {
                if (method.Body is null || !string.Equals(method.Name, actionName, StringComparison.Ordinal))
                    continue;
                Walk(method.Body);
            }
        }
        return (unauth, forbidden);
        void Walk(Node? node) {
            if (node is null)
                return;
            if (node is Invoke {
                    Delegate: Member { Value: var target, MemberName: var kindName },
                    Arguments: { Length: 4 } arguments
                }
                && arguments[3] is Constant { Value: string code }
                && IsFailureFactoryCall(target, kindName)
                && code.StartsWith($"{_domainName}.", StringComparison.Ordinal)) {
                if (kindName == "Unauthenticated")
                    unauth ??= code;
                else if (kindName == "Forbidden")
                    forbidden ??= code;
            }
            foreach (var child in node.Children)
                Walk(child);
        }
    }

    /// <summary>The authored message (#1982) the action raises for <paramref name="code"/>, when it needs no captured value.</summary>
    private string? AuthorizationMessage(Entity entity, string code) =>
        _catalog?.Tree(entity.Name)?.Payload is IReadOnlyList<TypeDefinitionNode> types
            ? FailureMessageFacts.FromModule(types)
                .FirstOrDefault(message => string.Equals(message.Code, code, StringComparison.Ordinal) && message.Placeholders.Count == 0)?.Template
            : null;

    private static bool IsFailureFactoryCall(Node target, string kindName) {
        var typeName = target switch {
            TypeReference reference => reference.TypeName,
            NamedTypeReference named => named.FullName,
            _ => null,
        };
        return typeName is "Poly.Runtime.DomainFailure" or "DomainFailure"
            && Enum.TryParse<Poly.DomainModeling.Lowering.FailureKind>(kindName, ignoreCase: false, out _);
    }

    private Node RequireActorAuthorization(Node mapCall, Entity entity, string actionName) {
        var chain = new Invoke(new Member(mapCall, "RequireAuthorization"));
        var (unauth, forbidden) = ActorAuthFailureCodes(entity, actionName);
        unauth ??= forbidden;
        Node Message(string? code) =>
            code is not null && AuthorizationMessage(entity, code) is { } template ? new Constant(template) : new Constant(null!);
        var metadata = new New(
            new NamedTypeReference("PolyAuthorizationFailure", CSharpEmit.CSharpNamespace(_domain)),
            unauth is null ? new Constant(null!) : new Constant(unauth),
            forbidden is null ? new Constant(null!) : new Constant(forbidden),
            Message(unauth),
            Message(forbidden));
        return new Invoke(new Member(chain, "WithMetadata"), metadata);
    }

}
