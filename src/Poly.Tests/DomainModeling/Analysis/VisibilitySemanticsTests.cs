using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.Product;

using Action = Poly.DomainModeling.Ontology.Action;
using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #1911 visibility semantics: public = external, internal = family, unmarked = private.
/// Model-level cases; DSL parsing and transport boundaries live in VisibilityTransportBoundaryTests.
/// </summary>
public sealed class VisibilitySemanticsTests {
    private static Entity Entity(string name, Visibility visibility, params Action[] actions) =>
        new(name, [], actions, [], []) { Visibility = visibility };

    private static Action Action(string name, Visibility visibility, string? route = null, string parameterType = "Text") =>
        new(name, InvocationResult.Void,
            [new Property("request", new DomainTypeReference(parameterType), [])],
            [], []) {
            Visibility = visibility,
            Route = route is null ? null : new ActionRoute("GET", route),
        };

    private static IReadOnlyList<Diagnostic> Errors(Domain domain) =>
        RuntimeAnalysisCache.Session(domain, ProductCatalog.Model).Analyze(domain).Diagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToList();

    [Test]
    public async Task FamilySurface_IncludesInternalAndPublic_ExternalRequiresPublic() {
        var valueInternal = new ValueType("InternalMoney", [new Property("Amount", new DomainTypeReference("Number"), [])], []) {
            Visibility = Visibility.Internal,
        };
        var valuePublic = new ValueType("PublicMoney", [new Property("Amount", new DomainTypeReference("Number"), [])], []) {
            Visibility = Visibility.Public,
        };
        var domain = new Domain("Billing", [
            Entity("Ledger", Visibility.Internal, Action("Post", Visibility.Internal, parameterType: "InternalMoney")),
            Entity("Account", Visibility.Public, Action("Open", Visibility.Public, "/api/accounts/{id}", "PublicMoney")),
            Entity("Secret", Visibility.Private, Action("Hide", Visibility.Private)),
            valueInternal,
            valuePublic,
        ]);

        var family = new InternalDomainProducer().ProduceFamily(domain);
        var external = new InternalDomainProducer().Produce(domain);

        await Assert.That(family.Entities).Contains("Ledger");
        await Assert.That(family.Entities).Contains("Account");
        await Assert.That(family.Entities).DoesNotContain("Secret");
        await Assert.That(family.Endpoints.Select(endpoint => endpoint.SourceName)).Contains("Post");
        await Assert.That(family.Endpoints.Select(endpoint => endpoint.SourceName)).Contains("Open");
        await Assert.That(family.Types.Select(type => type.Name)).Contains("InternalMoney");

        await Assert.That(external.Entities).Contains("Account");
        await Assert.That(external.Entities).DoesNotContain("Ledger");
        await Assert.That(external.Entities).DoesNotContain("Secret");
        await Assert.That(external.Endpoints.Select(endpoint => endpoint.SourceName)).DoesNotContain("Post");
        await Assert.That(external.Endpoints.Select(endpoint => endpoint.SourceName)).Contains("Open");
        await Assert.That(external.Types.Select(type => type.Name)).DoesNotContain("InternalMoney");
        await Assert.That(external.Types.Select(type => type.Name)).Contains("PublicMoney");
    }

    [Test]
    public async Task InternalContract_Fill_UsesFamilySurface_NotExternal() {
        var source = new Domain("Billing", [
            Entity("Ledger", Visibility.Internal, Action("Post", Visibility.Internal)),
            Entity("Account", Visibility.Public, Action("Open", Visibility.Public)),
            Entity("Secret", Visibility.Private),
        ]);
        var parent = new Domain("Orders", []) {
            ImportedContracts = [
                new ImportedContract("Billing", ContractSourceKind.InternalDomain, "Billing", "v1", []) {
                    Entities = [],
                    Endpoints = [],
                },
            ],
        };

        var filled = new DomainSuite([source]).FillInternalContracts(parent);
        var contract = filled.ImportedContracts.Single();

        await Assert.That(contract.Entities).Contains("Ledger");
        await Assert.That(contract.Entities).Contains("Account");
        await Assert.That(contract.Entities).DoesNotContain("Secret");
        await Assert.That(contract.Endpoints.Select(endpoint => endpoint.SourceName)).Contains("Post");
    }

    [Test]
    public async Task OwnerCeiling_RejectsMoreVisibleMember_AllowsEqualOrLower() {
        var publicOnInternal = new Domain("D", [Entity("Ledger", Visibility.Internal, Action("Pay", Visibility.Public))]);
        var internalOnPrivate = new Domain("D", [Entity("Ledger", Visibility.Private, Action("Pay", Visibility.Internal))]);
        var equalCeiling = new Domain("D", [Entity("Ledger", Visibility.Internal, Action("Pay", Visibility.Internal))]);
        var lowerMember = new Domain("D", [Entity("Ledger", Visibility.Public, Action("Pay", Visibility.Internal))]);

        await Assert.That(Errors(publicOnInternal).Select(diagnostic => diagnostic.Code))
            .Contains(DomainModelDiagnosticCodes.PublicMemberOnInternalOwner);
        await Assert.That(Errors(internalOnPrivate).Select(diagnostic => diagnostic.Code))
            .Contains(DomainModelDiagnosticCodes.PublicMemberOnInternalOwner);
        await Assert.That(Errors(equalCeiling).Select(diagnostic => diagnostic.Code))
            .DoesNotContain(DomainModelDiagnosticCodes.PublicMemberOnInternalOwner);
        await Assert.That(Errors(lowerMember).Select(diagnostic => diagnostic.Code))
            .DoesNotContain(DomainModelDiagnosticCodes.PublicMemberOnInternalOwner);
    }

    [Test]
    public async Task Transport_ViewsHubsPortsAndRoutedActions_RequirePublic() {
        var internalView = new Domain("D", []) {
            Extensions = ["http"],
            Views = [new DomainView("V", [], [], [], "/api/v", null, Visibility.Internal)],
        };
        var publicView = internalView with {
            Views = [new DomainView("V", [], [], [], "/api/v", null, Visibility.Public)],
        };
        var internalHub = new Domain("D", []) {
            Extensions = ["http"],
            Hubs = [new DomainHub("H", "/hubs/h", [], [], [], null, Visibility.Internal)],
        };
        var publicHub = internalHub with {
            Hubs = [new DomainHub("H", "/hubs/h", [], [], [], null, Visibility.Public)],
        };
        var internalPort = new Domain("D", []) {
            Extensions = ["http"],
            Ports = [new DomainPort("P", [], Visibility.Internal)],
        };
        var publicPort = internalPort with {
            Ports = [new DomainPort("P", [], Visibility.Public)],
        };
        var internalRoute = new Domain("D", [
            Entity("E", Visibility.Public, Action("Run", Visibility.Internal, "/api/e/run")),
        ]);
        var publicRoute = new Domain("D", [
            Entity("E", Visibility.Public, Action("Run", Visibility.Public, "/api/e/run")),
        ]);

        foreach (var domain in new[] { internalView, internalHub, internalPort, internalRoute }) {
            await Assert.That(Errors(domain).Select(diagnostic => diagnostic.Code))
                .Contains(DomainModelDiagnosticCodes.VisibilityTransportExposure);
        }
        foreach (var domain in new[] { publicView, publicHub, publicPort, publicRoute }) {
            await Assert.That(Errors(domain).Select(diagnostic => diagnostic.Code))
                .DoesNotContain(DomainModelDiagnosticCodes.VisibilityTransportExposure);
        }
    }

    [Test]
    public async Task SeedsAndFunctions_RejectAnyVisibilityMark() {
        var seedMarked = new Domain("D", []) {
            Seeds = [new DomainSeed("S", []) { Visibility = Visibility.Public }],
        };
        var seedUnmarked = new Domain("D", []) {
            Seeds = [new DomainSeed("S", [])],
        };
        var functionMarked = new Domain("D", []) {
            Functions = [new DomainFunction("F", [], new DomainTypeReference("Number"), DomainExpression.Literal(1L)) {
                Visibility = Visibility.Internal,
            }],
        };
        var functionUnmarked = new Domain("D", []) {
            Functions = [new DomainFunction("F", [], new DomainTypeReference("Number"), DomainExpression.Literal(1L))],
        };

        await Assert.That(Errors(seedMarked).Select(diagnostic => diagnostic.Code))
            .Contains(DomainModelDiagnosticCodes.VisibilityUnsupported);
        await Assert.That(Errors(seedUnmarked).Select(diagnostic => diagnostic.Code))
            .DoesNotContain(DomainModelDiagnosticCodes.VisibilityUnsupported);
        await Assert.That(Errors(functionMarked).Select(diagnostic => diagnostic.Code))
            .Contains(DomainModelDiagnosticCodes.VisibilityUnsupported);
        await Assert.That(Errors(functionUnmarked).Select(diagnostic => diagnostic.Code))
            .DoesNotContain(DomainModelDiagnosticCodes.VisibilityUnsupported);
    }
}
