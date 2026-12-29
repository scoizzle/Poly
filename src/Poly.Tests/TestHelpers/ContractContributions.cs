using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;

using ValueType = Poly.DomainModeling.Ontology.ValueType;

using Poly.Interpretation;
namespace Poly.Tests.TestHelpers;

/// <summary>
/// Shared hand-built contract libraries for the `uses` / bind slices: a surface-only
/// sibling and an external provider that registers the old trace body.
/// </summary>
public static class ContractContributions {
    public static readonly IReadOnlyDictionary<string, Func<Block>> NoBodies =
        new Dictionary<string, Func<Block>>(StringComparer.Ordinal);

    public static ImportedContract BillingSurface(
        ContractSourceKind kind = ContractSourceKind.InternalDomain,
        string version = "v1",
        string name = "Billing",
        string source = "billing",
        ContractEndpointKind endpointKind = ContractEndpointKind.Operation) =>
        new(
            name,
            kind,
            source,
            version,
            [
                new ContractEndpoint(
                    "Charge",
                    endpointKind,
                    ContractEndpointDirection.Outbound,
                    new DomainTypeReference("ChargeRequest")),
                new ContractEndpoint(
                    "Refund",
                    endpointKind,
                    ContractEndpointDirection.Outbound,
                    new DomainTypeReference("Number")),
            ]) {
            Types = [
                new ValueType("ChargeRequest", [
                    new Property("Amount", new DomainTypeReference("Number"), []),
                ], []),
            ]
        };

    /// <summary>
    /// The body the hard-coded adapter stub used to hold: trace the request, then return
    /// success. A fresh block per call, as a library body factory must be.
    /// </summary>
    public static Func<Block> TraceBody(string endpointName) => () => new Block([
        new Invoke(
            new Member(TypeReference.To(typeof(System.Diagnostics.Debug)), "WriteLine"),
            [
                new Invoke(
                    new Member(TypeReference.To<string>(), "Concat"),
                    [
                        new Constant($"Contract endpoint '{endpointName}' request: "),
                        new Parameter("request"),
                    ]),
            ]),
        new Return(new Invoke(new Member(new NamedTypeReference("DomainResult"), "Success"), [])),
    ]);

    public static IDomainLibrary StripeLibrary(string contract = "Stripe", string endpoint = "Charge") =>
        new ContractLibrary(
            "stripe",
            BillingSurface(ContractSourceKind.ExternalProvider, name: contract, source: "stripe"),
            new Dictionary<string, Func<Block>>(StringComparer.Ordinal) {
                [endpoint] = TraceBody($"{contract}.{endpoint}"),
            });

    public static LibraryCatalog Catalog(params IDomainLibrary[] libraries) {
        var catalog = TestCatalogs.Blank;
        foreach (var library in libraries)
            catalog = catalog.With(library);
        return catalog;
    }

    public static (Domain Domain, DomainSession Session, AnalysisResult Analysis) Evolve(
        string poly,
        params IDomainLibrary[] libraries) {
        var (domain, session, analysis) = AnalyzeUnchecked(poly, libraries);
        if (!analysis.HasErrors)
            return (domain, session, analysis);
        throw new InvalidOperationException(
            "Test domain failed to apply: " +
            string.Join("; ", analysis.Diagnostics.Select(d => d.Message)));
    }

    /// <summary>Applies and analyzes a document without an analysis gate, so tests can inspect diagnostics.</summary>
    public static (Domain Domain, DomainSession Session, AnalysisResult Analysis) AnalyzeUnchecked(
        string poly,
        params IDomainLibrary[] libraries) {
        var tree = DslSyntaxTree.Parse(poly);
        var session = DomainSession.Create(tree.Uses, SessionOptions.Bare(Catalog(libraries)));
        var changes = new DomainResolver(tree, session).Resolve();
        var applied = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).Apply(changes, session: session);
        if (!applied.Succeeded) {
            throw new InvalidOperationException(
                "Test domain failed to apply: " +
                string.Join("; ", applied.FailureSummary ?? "mutation failed"));
        }
        return (applied.Root, session, session.Analyze(applied.Root));
    }

    /// <summary>One library that contributes a surface and, optionally, per-endpoint bodies.</summary>
    public sealed class ContractLibrary(
        string id,
        ImportedContract surface,
        IReadOnlyDictionary<string, Func<Block>>? bodies = null) : IDomainLibrary {
        public string Id => id;

        public void Register(SessionBuilder builder) =>
            builder.AddContract(surface, bodies ?? NoBodies);
    }
}