using Poly.AbstractSyntax.Analysis;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.CSharp;
using Poly.Extensions.Posix;

using static Poly.Tests.TestHelpers.ContractContributions;

using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// #422 (epic #427, spike #413 decision 8): a contract failure is acknowledged by the existing
/// <see cref="DiagnosticAllowance"/>. A match reports the finding as a warning, stores one
/// queryable <see cref="ContractToleranceMetadata"/> fact on the domain, consumes the allowance,
/// and Lower, Emit, Compile, and direct projection still refuse while the fact is present.
/// Strict analysis is unchanged; flow findings and the never-acknowledgeable codes are not routed
/// through the contract arm.
/// </summary>
public sealed class ContractToleranceTests {
    private const string Dsl = """
        domain Orders

        Money: value {
          Amount: Number
        }

        Order: public entity {
          Pay: public action (bill: Money, tip: Money) {
          }
        }
        """;

    private const string DslPath = "Orders/Order/Pay";

    private const string MissingEndpointDsl = """
        domain Shop
        uses billing

        Order: entity {
          Paid: Boolean optional
          Pay: action (request: ChargeRequest) {
            assign Paid to Nope(request)
          }
        }
        """;

    private static (DomainSession Session, Domain Domain, AnalysisResult Analysis) Run(
        string dsl,
        IReadOnlyList<DiagnosticAllowance>? allowances = null,
        IDomainLibrary? library = null,
        string? target = null,
        IReadOnlyList<ObservedFlow>? flows = null) {
        var builder = SessionBuilder.CreateEmpty()
            .WithHostTargetTypeSystem(CSharpTypeSystem.Shared)
            .LoadCore()
            .LoadTemporal();
        if (library is not null)
            builder.Load(library);
        var session = builder
            .WithObservedFlows(flows)
            .WithDiagnosticAllowances(allowances)
            .Build()
            .WithTarget(target);
        var tree = DslSyntaxTree.Parse(dsl);
        var changes = new DomainResolver(tree, session).Resolve();
        var applied = new DomainEvolution(TestCatalogs.Core, new Domain("_", []))
            .Apply(changes, session: session);
        return (session, applied.Root, session.Analyze(applied.Root));
    }

    private static (Domain Domain, DomainSession Session, AnalysisResult Analysis) Analyze(
        string dsl,
        IDomainLibrary? library = null,
        IReadOnlyList<DiagnosticAllowance>? allowances = null,
        string? target = null,
        IReadOnlyList<ObservedFlow>? flows = null) {
        var (session, domain, analysis) = Run(dsl, allowances, library, target, flows);
        return (domain, session, analysis);
    }

    private static Diagnostic Single(AnalysisResult analysis, string code) =>
        analysis.Diagnostics.Single(finding => string.Equals(finding.Code, code, StringComparison.Ordinal));

    private static ContractToleranceMetadata? Tolerance(Domain domain, AnalysisResult analysis) =>
        analysis.GetMetadata<ContractToleranceMetadata>(domain);

    private static IDomainLibrary Billing(ImportedContract? surface = null) =>
        new ContractLibrary("billing", surface ?? BillingSurface());

    private static ImportedContract OverloadSurface(
        IReadOnlyList<(string Name, string Source, string Payload)> endpoints) =>
        new(
            "Billing",
            ContractSourceKind.ExternalProvider,
            "billing",
            "v1",
            endpoints.Select(endpoint => new ContractEndpoint(
                endpoint.Name,
                ContractEndpointKind.Operation,
                ContractEndpointDirection.Outbound,
                new DomainTypeReference(endpoint.Payload)) {
                SourceName = endpoint.Source,
            }).ToList()) {
            Types = [
                new ValueType("Money",
                    [new Property("Value", new DomainTypeReference("Number"), [new RangeConstraint(0, 100)])], []),
                new ValueType("Small",
                    [new Property("Value", new DomainTypeReference("Number"), [new RangeConstraint(0, 1000)])], []),
                new ValueType("Wide",
                    [new Property("Value", new DomainTypeReference("Number"), [new RangeConstraint(-100, 100)])], []),
            ],
        };

    [Test]
    public async Task WithoutAllowance_FindingIsAnErrorAndLowerRefuses() {
        var (_, domain, analysis) = Run(Dsl);
        var errors = analysis.Diagnostics.Where(d =>
            d.Code == DomainModelDiagnosticCodes.PublicSurfaceNotClosed
            && d.Severity == DiagnosticSeverity.Error).ToList();
        await Assert.That(errors.Count).IsEqualTo(2);
        await Assert.That(errors.All(d => DomainElementPath.Resolve(domain, d.Node) == DslPath)).IsTrue();
        await Assert.That(analysis.GetMetadata<ContractToleranceMetadata>(domain)).IsNull();
    }

    [Test]
    public async Task WithAllowance_RecordsOneToleranceFact_Warns_ConsumesAllowance_AndLowerRefuses() {
        var allowance = new DiagnosticAllowance(
            DomainModelDiagnosticCodes.PublicSurfaceNotClosed, DslPath, ["review-1"]);
        var (session, domain, analysis) = Run(Dsl, [allowance]);

        await Assert.That(analysis.HasErrors).IsFalse();
        var warnings = analysis.Diagnostics.Where(d =>
            d.Code == DomainModelDiagnosticCodes.PublicSurfaceNotClosed
            && d.Severity == DiagnosticSeverity.Warning).ToList();
        await Assert.That(warnings.Count).IsEqualTo(2);
        await Assert.That(analysis.Diagnostics.Any(d => d.Code == "DMALW001")).IsFalse();

        var metadata = analysis.GetMetadata<ContractToleranceMetadata>(domain);
        await Assert.That(metadata).IsNotNull();
        var fact = metadata!.Facts.Single();
        await Assert.That(fact.Code).IsEqualTo(DomainModelDiagnosticCodes.PublicSurfaceNotClosed);
        await Assert.That(fact.ElementPath).IsEqualTo(DslPath);

        var thrown = Assert.Throws<InvalidOperationException>(() =>
            session.Lower(domain, analysis.RequireClean()));
        await Assert.That(thrown.Message).Contains(DomainModelDiagnosticCodes.PublicSurfaceNotClosed);
        await Assert.That(thrown.Message).Contains(DslPath);
    }

    [Test]
    public async Task UnknownEndpointCall_ReportsUnknownFunctionAndStoresNoContractFact() {
        var (domain, _, analysis) = Analyze(MissingEndpointDsl, Billing());

        var finding = Single(analysis, "DMFUN001");
        await Assert.That(finding.Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(Tolerance(domain, analysis) is null).IsTrue();
    }

    [Test]
    public async Task Tolerant_StalePin_IsAWarningWithAFact_AndLowerRefuses() {
        const string poly = """
            domain Shop
            uses billing v2

            Order: entity { Total: Number }
            """;
        var (domain, session, analysis) = Analyze(
            poly, Billing(), [new DiagnosticAllowance("DMCON010", "Shop/Billing", ["review-1"])]);

        await Assert.That(session.Analyze(domain).HasErrors).IsFalse();
        await Assert.That(Single(analysis, DomainModelDiagnosticCodes.ContractPinMismatch).Severity)
            .IsEqualTo(DiagnosticSeverity.Warning);
        var surface = analysis.GetMetadata<ContractSurfaceMetadata>(domain.ImportedContracts.Single())!;
        await Assert.That(surface.PinMatched).IsFalse();
        await Assert.That(Tolerance(domain, analysis)!.Facts.Single().Code).IsEqualTo("DMCON010");

        Assert.Throws<InvalidOperationException>(() => session.Lower(domain, analysis.RequireClean()));
    }

    [Test]
    public async Task Tolerant_StalePin_AnalysisIsNonFatal_WhileLowerRefuses() {
        const string poly = """
            domain Shop
            uses billing v2

            Order: entity { Total: Number }
            """;
        var tree = DslSyntaxTree.Parse(poly);
        var session = SessionBuilder.CreateEmpty().WithHostTargetTypeSystem(CSharpTypeSystem.Shared).LoadCore().LoadTemporal()
            .Load(Billing())
            .WithDiagnosticAllowances([new DiagnosticAllowance("DMCON010", "Shop/Billing", ["review-1"])])
            .Build();
        var result = new DomainEvolution(TestCatalogs.Core, new Domain("_", []))
            .ApplyAndAnalyze(new DomainResolver(tree, session).Resolve(), session: session);

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(result.Analysis.HasErrors).IsFalse();
        Assert.Throws<InvalidOperationException>(() => session.Lower(result.Root!, result.Analysis.RequireClean()));
    }

    [Test]
    public async Task Tolerant_PlatformTargetMismatch_IsAWarningWithAFact_AndLowerRefuses() {
        const string poly = """
            domain Shop
            uses posix

            Order: entity { Total: Number }
            """;
        var (domain, session, analysis) = Analyze(
            poly, new PosixLibrary(),
            [new DiagnosticAllowance("DMCON004", "Shop/Posix", ["review-1"])],
            target: "windows");

        await Assert.That(analysis.HasErrors).IsFalse();
        await Assert.That(Single(analysis, DomainModelDiagnosticCodes.PlatformTargetMismatch).Severity)
            .IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(Tolerance(domain, analysis)!.Facts.Single().ElementPath).IsEqualTo("Shop/Posix");
        Assert.Throws<InvalidOperationException>(() => session.Lower(domain, analysis.RequireClean()));
    }

    [Test]
    public async Task Tolerant_UnclosedPublicSignature_DedupesFactsPerElementPath() {
        var (session, domain, analysis) = Run(
            Dsl, [new DiagnosticAllowance(DomainModelDiagnosticCodes.PublicSurfaceNotClosed, DslPath, ["review-1"])]);

        await Assert.That(analysis.HasErrors).IsFalse();
        var findings = analysis.Diagnostics
            .Where(finding => finding.Code == DomainModelDiagnosticCodes.PublicSurfaceNotClosed)
            .ToList();
        await Assert.That(findings.Count).IsEqualTo(2);
        await Assert.That(findings.All(finding => finding.Severity == DiagnosticSeverity.Warning)).IsTrue();
        var facts = Tolerance(domain, analysis)!.Facts;
        await Assert.That(facts.Count).IsEqualTo(1);
        await Assert.That(facts[0].Code).IsEqualTo("DMCON002");
        Assert.Throws<InvalidOperationException>(() => session.Lower(domain, analysis.RequireClean()));
    }

    [Test]
    public async Task Tolerant_PublicActionOnInternalEntity_IsAWarningWithAFact_AndLowerRefuses() {
        const string poly = """
            domain Shop

            Order: entity {
              Pay: public action {
              }
            }
            """;
        var (domain, session, analysis) = Analyze(
            poly, allowances: [new DiagnosticAllowance("DMCON003", "Shop/Order/Pay", ["review-1"])]);

        await Assert.That(analysis.HasErrors).IsFalse();
        await Assert.That(Single(analysis, DomainModelDiagnosticCodes.PublicMemberOnInternalOwner).Severity)
            .IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(Tolerance(domain, analysis)!.Facts.Single().Code).IsEqualTo("DMCON003");
        Assert.Throws<InvalidOperationException>(() => session.Lower(domain, analysis.RequireClean()));
    }

    [Test]
    public async Task StaleOrAnonymousAllowance_LeavesTheFindingAnError_AndIsDmalw001() {
        foreach (var allowance in new[] {
            new DiagnosticAllowance(DomainModelDiagnosticCodes.PublicSurfaceNotClosed, "Orders/Other", ["review-1"]),
            new DiagnosticAllowance("DMCON010", DslPath, ["review-1"]),
            new DiagnosticAllowance(DomainModelDiagnosticCodes.PublicSurfaceNotClosed, DslPath, []),
        }) {
            var (session, domain, analysis) = Run(Dsl, [allowance]);

            await Assert.That(analysis.Diagnostics
                .Where(d => d.Code == DomainModelDiagnosticCodes.PublicSurfaceNotClosed)
                .All(d => d.Severity == DiagnosticSeverity.Error)).IsTrue();
            await Assert.That(Single(analysis, DomainModelDiagnosticCodes.UnusedDiagnosticAllowance).Severity)
                .IsEqualTo(DiagnosticSeverity.Error);
            await Assert.That(Tolerance(domain, analysis) is null).IsTrue();
            Assert.Throws<InvalidOperationException>(() => session.Lower(domain, analysis.RequireClean()));
        }
    }

    [Test]
    public async Task NeverAcknowledgeableCodes_StayErrors_AndAreDmalw001() {
        // DMCON012: an ambiguous overload is an authoring error, not a proposal to store.
        var ambiguous = OverloadSurface([
            ("Charge__Small", "Charge", "Small"),
            ("Charge__Wide", "Charge", "Wide"),
        ]);
        const string overloadDsl = """
            domain Shop
            uses billing

            Order: entity {
              Paid: Boolean optional
              Pay: action (request: Money) {
                assign Paid to Charge(request)
              }
            }
            """;
        var (overloadDomain, _, baseline) = Analyze(overloadDsl, Billing(ambiguous));
        var ambiguousFinding = Single(baseline, DomainModelDiagnosticCodes.ContractOverloadAmbiguous);
        var ambiguousPath = DomainElementPath.Resolve(overloadDomain, ambiguousFinding.Node);
        var (ambiguousDomain, ambiguousSession, ambiguousAnalysis) = Analyze(
            overloadDsl, Billing(ambiguous),
            [new DiagnosticAllowance("DMCON012", ambiguousPath, ["review-1"])]);
        await Assert.That(Single(ambiguousAnalysis, DomainModelDiagnosticCodes.ContractOverloadAmbiguous).Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(Single(ambiguousAnalysis, DomainModelDiagnosticCodes.UnusedDiagnosticAllowance).Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(Tolerance(ambiguousDomain, ambiguousAnalysis) is null).IsTrue();
        Assert.Throws<InvalidOperationException>(() => ambiguousSession.Lower(ambiguousDomain, ambiguousAnalysis.RequireClean()));

        // DMCON001: package metadata is not an unresolved proposal.
        var badSurface = new ImportedContract("Billing", ContractSourceKind.ExternalProvider, "billing", "", []);
        const string badPackageDsl = """
            domain Shop
            uses billing

            Order: entity { Total: Number }
            """;
        var (badDomain, badSession, badAnalysis) = Analyze(
            badPackageDsl, Billing(badSurface),
            [new DiagnosticAllowance("DMCON001", "Shop/Billing", ["review-1"])]);
        await Assert.That(Single(badAnalysis, DomainModelDiagnosticCodes.ContractIntegration).Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(Tolerance(badDomain, badAnalysis) is null).IsTrue();
        await Assert.That(Single(badAnalysis, DomainModelDiagnosticCodes.UnusedDiagnosticAllowance).Severity)
            .IsEqualTo(DiagnosticSeverity.Error);
        Assert.Throws<InvalidOperationException>(() => badSession.Lower(badDomain, badAnalysis.RequireClean()));
    }

    [Test]
    public async Task AcknowledgedFlowFinding_StillLowers_AndStoresNoContractFact() {
        const string poly = """
            domain Orders
            Customer: entity {
              Notes: Text length(0, 200)
            }
            Order: entity {
              Notes: Text length(0, 50)
            }
            """;
        var (domain, session, analysis) = Analyze(
            poly,
            allowances: [new DiagnosticAllowance("DMEFF008", "Orders/Order/Notes", ["review-1"])],
            flows: [new ObservedFlow("Customer.Notes", "Order.Notes")]);

        await Assert.That(analysis.HasErrors).IsFalse();
        await Assert.That(Single(analysis, "DMEFF008").Severity).IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(Tolerance(domain, analysis) is null).IsTrue();
        await Assert.That(session.Lower(domain, analysis.RequireClean()).Count).IsGreaterThan(0);
    }

    [Test]
    public async Task CleanUses_Lowers_AndStoresNoToleranceFact() {
        const string poly = """
            domain Shop
            uses billing

            Order: entity { Total: Number }
            """;
        var (domain, session, analysis) = Analyze(poly, Billing());

        await Assert.That(analysis.HasErrors).IsFalse();
        await Assert.That(Tolerance(domain, analysis) is null).IsTrue();
        await Assert.That(session.Lower(domain, analysis.RequireClean()).Count).IsGreaterThan(0);
    }

    [Test]
    public async Task ToleratedContractFailure_RefusesEveryLowerDoor_EvenAfterACachedLowerAttempt() {
        const string poly = """
            domain Shop
            uses billing v2

            Order: entity { Total: Number }
            """;
        var (domain, session, analysis) = Analyze(
            poly, Billing(), [new DiagnosticAllowance("DMCON010", "Shop/Billing", ["review-1"])]);

        Assert.Throws<InvalidOperationException>(() => session.Lower(domain, analysis.RequireClean()));
        Assert.Throws<InvalidOperationException>(() => session.Emit(domain, analysis.RequireClean()));
        Assert.Throws<InvalidOperationException>(() => session.Compile(domain, analysis.RequireClean()));
        Assert.Throws<InvalidOperationException>(() => DomainProgramProjection.ToSyntax(domain, analysis.RequireClean()));
        // No cache escape: the refused Lower above must not have stored a module for the next call.
        Assert.Throws<InvalidOperationException>(() => session.Lower(domain, analysis.RequireClean()));
    }
}
