using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;
using DomainValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.DomainModeling.Analysis;

/// <summary>
/// Enforces #1911 visibility boundaries at the domain and transport edges:
/// D2 — only <c>public</c> declarations may be exposed over HTTP/OpenAPI/client/SignalR
/// (routed actions, views, hubs, ports and implicit storage CRUD under <c>uses http</c>);
/// D7 — seeds and functions take no visibility mark.
/// </summary>
internal sealed class VisibilityAnalyzer : INodeAnalyzer {
    public const string Id = "DomainVisibilityAnalyzer";
    public string PassName => Id;
    public IReadOnlyList<Type> Requires => [];
    public IReadOnlyList<Type> Produces => [];

    private static readonly string[] ExtensionIds = ["storage", "persistence", "sqlite", "sqlserver", "mysql"];

    public void Analyze(AnalysisContext context, Node node) {
        if (node is Domain domain)
            ValidateDomain(context, domain);
    }

    private static void ValidateDomain(AnalysisContext context, Domain domain) {

        foreach (var view in domain.Views) {
            if (view.Visibility != Visibility.Public)
                ReportTransport(context, domain, $"View '{view.Name}' is exposed over HTTP/OpenAPI/client but is {Kind(view.Visibility)}; mark it public.");
        }
        foreach (var hub in domain.Hubs) {
            if (hub.Visibility != Visibility.Public)
                ReportTransport(context, domain, $"Hub '{hub.Name}' is exposed over SignalR/OpenAPI/client but is {Kind(hub.Visibility)}; mark it public.");
        }
        foreach (var port in domain.Ports) {
            if (port.Visibility != Visibility.Public)
                ReportTransport(context, domain, $"Port '{port.Name}' is exposed over HTTP/OpenAPI/client but is {Kind(port.Visibility)}; mark it public.");
            foreach (var operation in port.Operations) {
                foreach (var parameter in operation.Parameters) {
                    if (IsNonPublicLocalType(domain, parameter.Type.TypeName))
                        ReportTransport(context, domain, $"Port '{port.Name}' operation '{operation.Name}' exposes non-public type '{parameter.Type.TypeName}' over HTTP/OpenAPI/client; mark it public.");
                }
                if (IsNonPublicLocalType(domain, operation.ResultType.TypeName))
                    ReportTransport(context, domain, $"Port '{port.Name}' operation '{operation.Name}' exposes non-public result type '{operation.ResultType.TypeName}' over HTTP/OpenAPI/client; mark it public.");
            }
        }
        foreach (var hub in domain.Hubs) {
            foreach (var group in hub.Groups) {
                if (IsNonPublicLocalType(domain, group.KeyType.TypeName))
                    ReportTransport(context, domain, $"Hub '{hub.Name}' group '{group.Name}' exposes non-public type '{group.KeyType.TypeName}' over SignalR/OpenAPI/client; mark it public.");
            }
            foreach (var field in hub.Subscriptions.SelectMany(subscription => subscription.Parameters)
                .Concat(hub.Notices.SelectMany(notice => notice.Fields))
                .Concat(hub.Presence?.Fields ?? [])) {
                if (IsNonPublicLocalType(domain, field.Type.TypeName))
                    ReportTransport(context, domain, $"Hub '{hub.Name}' field '{field.Name}' exposes non-public type '{field.Type.TypeName}' over SignalR/OpenAPI/client; mark it public.");
            }
        }
        foreach (var entity in domain.Types.OfType<Entity>()) {
            if (entity.Actor is not null && entity.Visibility != Visibility.Private)
                context.ReportError(entity, $"Actor '{entity.Name}' takes no visibility mark; actors are always host-internal.", DomainModelDiagnosticCodes.VisibilityUnsupported);
            foreach (var action in entity.Actions.Concat(entity.InitialStage?.Actions ?? [])) {
                if (action.Route is not null && action.Visibility != Visibility.Public)
                    context.ReportError(action, $"Action '{entity.Name}.{action.Name}' declares an HTTP route but is {Kind(action.Visibility)}; mark it public.", DomainModelDiagnosticCodes.VisibilityTransportExposure);
            }
        }
        foreach (var seed in domain.Seeds) {
            if (seed.Visibility != Visibility.Private)
                context.ReportError(domain, $"Seed '{seed.Name}' takes no visibility mark; seeds are host-internal.", DomainModelDiagnosticCodes.VisibilityUnsupported);
        }
        foreach (var function in domain.Functions) {
            if (function.Visibility != Visibility.Private)
                context.ReportError(function, $"Function '{function.Name}' takes no visibility mark; functions are domain-local.", DomainModelDiagnosticCodes.VisibilityUnsupported);
        }
    }

    private static bool IsNonPublicLocalType(Domain domain, string typeName) {
        var local = domain.Types.FirstOrDefault(type => string.Equals(type.Name, typeName, StringComparison.Ordinal));
        var visibility = local switch {
            Entity entity => entity.Visibility,
            DomainValueType valueType => valueType.Visibility,
            EnumType enumType => enumType.Visibility,
            NamedConstrainedType namedType => namedType.Visibility,
            _ => Visibility.Public,
        };
        return local is not null && visibility != Visibility.Public;
    }

    private static void ReportTransport(AnalysisContext context, Domain domain, string message) =>
        context.ReportError(domain, message, DomainModelDiagnosticCodes.VisibilityTransportExposure);

    private static string Kind(Visibility visibility) => visibility switch {
        Visibility.Public => "public",
        Visibility.Internal => "internal",
        _ => "private",
    };
}
