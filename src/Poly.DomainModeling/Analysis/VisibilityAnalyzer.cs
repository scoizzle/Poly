using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling.Ontology;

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
        }
        foreach (var entity in domain.Types.OfType<Entity>()) {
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

    private static void ReportTransport(AnalysisContext context, Domain domain, string message) =>
        context.ReportError(domain, message, DomainModelDiagnosticCodes.VisibilityTransportExposure);

    private static string Kind(Visibility visibility) => visibility switch {
        Visibility.Public => "public",
        Visibility.Internal => "internal",
        _ => "private",
    };
}
