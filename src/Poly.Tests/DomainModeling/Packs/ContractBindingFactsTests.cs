using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

using static Poly.Tests.TestHelpers.ContractContributions;

using ValueType = Poly.DomainModeling.Ontology.ValueType;

namespace Poly.Tests.DomainModeling.Packs;

/// <summary>
/// #420: analysis records the surface each imported contract resolved to (source, version,
/// fingerprint, pin outcome) and each expression call's endpoint resolution/status. Top-level
/// <c>bind</c> declarations were removed; the pin and endpoint-resolution behavior remains on
/// <c>uses</c> and expression calls.
/// </summary>
public sealed class ContractBindingFactsTests {
    private static ImportedContract OverloadSurface(
        IReadOnlyList<(string Name, string Source, string Payload)> endpoints,
        ContractEndpointKind kind = ContractEndpointKind.Operation) =>
        new(
            "Billing",
            ContractSourceKind.ExternalProvider,
            "billing",
            "v1",
            endpoints.Select(endpoint => new ContractEndpoint(
                endpoint.Name,
                kind,
                ContractEndpointDirection.Outbound,
                new DomainTypeReference(endpoint.Payload)) {
                SourceName = endpoint.Source,
            }).ToList()) {
            Types = [
                new ValueType("Amount",
                    [new Property("Value", new DomainTypeReference("Number"), [])], []),
                new ValueType("Money",
                    [new Property("Value", new DomainTypeReference("Number"), [new RangeConstraint(0, 100)])], []),
                new ValueType("Small",
                    [new Property("Value", new DomainTypeReference("Number"), [new RangeConstraint(0, 1000)])], []),
                new ValueType("Wide",
                    [new Property("Value", new DomainTypeReference("Number"), [new RangeConstraint(-100, 100)])], []),
                new ValueType("TextPayload",
                    [new Property("Value", new DomainTypeReference("Text"), [])], []),
            ],
        };

    private static (Domain Domain, DomainSession Session, AnalysisResult Analysis) Analyze(
        string poly,
        IDomainLibrary library) {
        var tree = DslSyntaxTree.Parse(poly);
        var session = DomainSession.Create(tree.Uses, SessionOptions.Bare(Catalog(library)));
        var changes = new DomainResolver(tree, session).Resolve();
        // Apply without the analysis gate: a test that expects an error still needs the
        // proposed root (and its facts), not the rolled-back seed.
        var applied = new DomainEvolution(TestCatalogs.Core, new Domain("_", [])).Apply(changes, session: session);
        var analysis = session.Analyze(applied.Root);
        return (applied.Root, session, analysis);
    }

    private static (Domain Domain, DomainSession Session, AnalysisResult Analysis) Analyze(
        string poly,
        ImportedContract surface,
        string libraryId = "billing",
        IReadOnlyDictionary<string, Func<Poly.AbstractSyntax.Nodes.Block>>? bodies = null) =>
        Analyze(poly, new ContractLibrary(libraryId, surface, bodies));

    private static IReadOnlyList<Diagnostic> WithCode(AnalysisResult analysis, string code) =>
        analysis.Diagnostics.Where(d => string.Equals(d.Code, code, StringComparison.Ordinal)).ToList();

    private static IEnumerable<FunctionCall> Calls(Node? node) {
        if (node is null)
            yield break;
        if (node is FunctionCall call)
            yield return call;
        foreach (var child in node.Children)
            foreach (var nested in Calls(child))
                yield return nested;
    }

    private static FunctionCall Call(Domain domain) =>
        Calls(domain.Types.OfType<Entity>().Single()).First();

    private static ContractCallMetadata CallFacts(Domain domain, AnalysisResult analysis) =>
        analysis.GetMetadata<ContractCallMetadata>(Call(domain))
        ?? throw new InvalidOperationException("No call facts were recorded.");

    private static string Caller(string argumentType, string call = "Charge(request)") => $$"""
        domain Shop
        uses billing

        Order: entity {
          Paid: Boolean optional
          Pay: action (request: {{argumentType}}) {
            assign Paid to {{call}}
          }
        }
        """;

    private const string NoCallDsl = """
        domain Shop
        uses billing

        Order: entity {
          Pay: action (request: ChargeRequest) { }
        }
        """;

    [Test]
    public async Task Uses_NoPin_RecordsTheResolvedFingerprintAndLowers() {
        var (domain, session, analysis) = Analyze(NoCallDsl, BillingSurface());
        var contract = domain.ImportedContracts.Single();

        await Assert.That(analysis.HasErrors).IsFalse();
        var surface = analysis.GetMetadata<ContractSurfaceMetadata>(contract)
            ?? throw new InvalidOperationException("No surface facts were recorded.");
        await Assert.That(surface.Fingerprint).IsEqualTo(contract.Fingerprint);
        await Assert.That(surface.Version).IsEqualTo("v1");
        await Assert.That(surface.Pin is null).IsTrue();
        await Assert.That(surface.PinKind).IsEqualTo(ContractPinKind.None);
        await Assert.That(surface.PinMatched).IsTrue();
        await Assert.That(surface.LibraryId).IsEqualTo("billing");
        await Assert.That(session.Lower(domain, analysis.RequireClean()).Count).IsGreaterThan(0);
    }

    [Test]
    public async Task Call_Matching_RecordsSourceVersionFingerprintAndEndpoint() {
        var (domain, _, analysis) = Analyze(Caller("ChargeRequest"), BillingSurface());

        var fact = CallFacts(domain, analysis);
        await Assert.That(fact.Status).IsEqualTo(ContractBindingStatus.Bound);
        await Assert.That(fact.Contract).IsEqualTo("Billing");
        await Assert.That(fact.LibraryId).IsEqualTo("billing");
        await Assert.That(fact.SourceIdentifier).IsEqualTo("billing");
        await Assert.That(fact.Version).IsEqualTo("v1");
        await Assert.That(fact.Endpoint).IsEqualTo("Charge");
        await Assert.That(fact.AuthoredEndpoint).IsEqualTo("Charge");
        await Assert.That(fact.Fingerprint).IsEqualTo(domain.ImportedContracts.Single().Fingerprint);
    }

    [Test]
    public async Task Uses_VersionPinMatchingThePackage_IsClean() {
        const string poly = """
            domain Shop
            uses billing v1

            Order: entity { Pay: action (request: ChargeRequest) { } }
            """;
        var (domain, _, analysis) = Analyze(poly, BillingSurface());

        await Assert.That(analysis.HasErrors).IsFalse();
        var surface = analysis.GetMetadata<ContractSurfaceMetadata>(domain.ImportedContracts.Single())!;
        await Assert.That(surface.Pin).IsEqualTo("v1");
        await Assert.That(surface.PinKind).IsEqualTo(ContractPinKind.Version);
        await Assert.That(surface.PinMatched).IsTrue();
    }

    [Test]
    public async Task Uses_WrongVersionPin_FailsWithDmcon010AndNamesThePin() {
        const string poly = """
            domain Shop
            uses billing 2024-11-20

            Order: entity { Pay: action (request: ChargeRequest) { } }
            """;
        var (domain, _, analysis) = Analyze(poly, BillingSurface());

        var finding = WithCode(analysis, "DMCON010").Single();
        await Assert.That(analysis.HasErrors).IsTrue();
        var surface = analysis.GetMetadata<ContractSurfaceMetadata>(domain.ImportedContracts.Single())!;
        await Assert.That(surface.Pin).IsEqualTo("2024-11-20");
        await Assert.That(surface.Version).IsEqualTo("v1");
        await Assert.That(surface.PinMatched).IsFalse();
        await Assert.That(finding.Severity).IsEqualTo(DiagnosticSeverity.Error);
    }

    [Test]
    public async Task Call_WrongPin_RecordsPinMismatchOnTheCall() {
        const string poly = """
            domain Shop
            uses billing 2024-11-20

            Order: entity {
              Paid: Boolean optional
              Pay: action (request: ChargeRequest) {
                assign Paid to Charge(request)
              }
            }
            """;
        var (domain, _, analysis) = Analyze(poly, BillingSurface());

        await Assert.That(WithCode(analysis, "DMCON010")).IsNotEmpty();
        await Assert.That(CallFacts(domain, analysis).Status).IsEqualTo(ContractBindingStatus.PinMismatch);
    }

    [Test]
    public async Task Uses_FingerprintPin_MatchesTheCurrentExport() {
        var surface = BillingSurface();
        var poly = $$"""
            domain Shop
            uses billing {{surface.Fingerprint}}

            Order: entity { Pay: action (request: ChargeRequest) { } }
            """;
        var (domain, session, analysis) = Analyze(poly, surface);

        await Assert.That(analysis.HasErrors).IsFalse();
        var contract = domain.ImportedContracts.Single();
        var facts = analysis.GetMetadata<ContractSurfaceMetadata>(contract)!;
        await Assert.That(facts.PinKind).IsEqualTo(ContractPinKind.Fingerprint);
        await Assert.That(facts.PinMatched).IsTrue();

        // The pin is the surface the caller named; the package version is its own fact.
        // A pin copied into Version (or the reverse) fails these.
        await Assert.That(facts.Pin).IsEqualTo(surface.Fingerprint);
        await Assert.That(facts.Version).IsEqualTo("v1");
        await Assert.That(facts.Pin).IsNotEqualTo(facts.Version);
        await Assert.That(contract.Pin).IsEqualTo(surface.Fingerprint);
        await Assert.That(contract.Version).IsEqualTo("v1");

        var printed = new DomainDslPrinter(session).Print(domain);
        await Assert.That(printed.Contains($"uses billing {surface.Fingerprint}", StringComparison.Ordinal)).IsTrue();
        await Assert.That(printed.Contains("Billing: contract", StringComparison.Ordinal)).IsFalse();
        await Assert.That(printed.Contains("uses billing v1", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task Uses_StaleFingerprintPin_FailsWithDmcon010AndNamesThePin() {
        var stale = new string('0', 64);
        var poly = $$"""
            domain Shop
            uses billing {{stale}}

            Order: entity { Pay: action (request: ChargeRequest) { } }
            """;
        var (domain, _, analysis) = Analyze(poly, BillingSurface());

        var finding = WithCode(analysis, "DMCON010").Single();
        await Assert.That(finding.Severity).IsEqualTo(DiagnosticSeverity.Error);
        var surface = analysis.GetMetadata<ContractSurfaceMetadata>(domain.ImportedContracts.Single())!;
        await Assert.That(surface.PinMatched).IsFalse();
        await Assert.That(surface.PinKind).IsEqualTo(ContractPinKind.Fingerprint);
    }

    [Test]
    public async Task FingerprintPin_ReadsAsOnePinTokenRun() {
        var fingerprint = BillingSurface().Fingerprint;
        var tree = DslSyntaxTree.Parse($"domain Shop\nuses billing {fingerprint}\n");

        await Assert.That(tree.UsesVersions.Single()).IsEqualTo(fingerprint);
    }

    [Test]
    public async Task Call_UnknownEndpointName_ReportsUnknownFunctionAndNoCallFact() {
        var (domain, _, analysis) = Analyze(Caller("ChargeRequest", "Nope(request)"), BillingSurface());

        var finding = WithCode(analysis, "DMFUN001").Single();
        await Assert.That(finding.Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(analysis.GetMetadata<ContractCallMetadata>(Call(domain)) is null).IsTrue();
    }

    [Test]
    public async Task Call_OriginalName_ExactPayloadResolvesTheSuffixedEndpointSilently() {
        var surface = OverloadSurface([
            ("Charge__Money", "Charge", "Money"),
            ("Charge__Text", "Charge", "TextPayload"),
        ]);
        var (domain, _, analysis) = Analyze(Caller("Money"), surface);

        await Assert.That(WithCode(analysis, "DMCON011")).IsEmpty();
        var fact = CallFacts(domain, analysis);
        await Assert.That(fact.Status).IsEqualTo(ContractBindingStatus.Bound);
        await Assert.That(fact.Endpoint).IsEqualTo("Charge__Money");
    }

    [Test]
    public async Task Call_OriginalName_MoreConstrainedPayloadWinsAndReportsDmcon011() {
        var surface = OverloadSurface([
            ("Charge__Amount", "Charge", "Amount"),
            ("Charge__Small", "Charge", "Small"),
        ]);
        var (domain, _, analysis) = Analyze(Caller("Money"), surface);

        var warning = WithCode(analysis, "DMCON011").Single();
        await Assert.That(warning.Severity).IsEqualTo(DiagnosticSeverity.Warning);
        var fact = CallFacts(domain, analysis);
        await Assert.That(fact.Status).IsEqualTo(ContractBindingStatus.Bound);
        await Assert.That(fact.Endpoint).IsEqualTo("Charge__Small");
    }

    [Test]
    public async Task Call_OriginalName_IncomparableAcceptingPayloads_IsDmcon012() {
        var surface = OverloadSurface([
            ("Charge__Small", "Charge", "Small"),
            ("Charge__Wide", "Charge", "Wide"),
        ]);
        var (domain, _, analysis) = Analyze(Caller("Money"), surface);

        var finding = WithCode(analysis, "DMCON012").Single();
        await Assert.That(finding.Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(CallFacts(domain, analysis).Status).IsEqualTo(ContractBindingStatus.Ambiguous);
    }

    [Test]
    public async Task Call_ParameterTypeThePayloadCannotAccept_IsIncompatible() {
        var surface = OverloadSurface([
            ("Charge__Text", "Charge", "TextPayload"),
        ]);
        var (domain, _, analysis) = Analyze(Caller("Money"), surface);

        await Assert.That(WithCode(analysis, "DMCON001")).IsNotEmpty();
        await Assert.That(CallFacts(domain, analysis).Status).IsEqualTo(ContractBindingStatus.Incompatible);
    }

    [Test]
    public async Task StageDispatchedActionCall_ResolvesUsingStageActionParameterType() {
        const string poly = """
            domain Shop
            uses billing

            Order: entity {
              Paid: Boolean optional
              Open: stage {
                Pay: action (request: ChargeRequest) {
                  assign Paid to Charge(request)
                  transition to Done
                }
              }
              Done: stage {
                Pay: action (request: Text) { }
              }
            }
            """;
        var (domain, _, analysis) = Analyze(poly, BillingSurface());
        var entity = domain.Types.OfType<Entity>().Single();
        var calls = Calls(entity).ToList();

        await Assert.That(calls.Count).IsEqualTo(1);
        var fact = analysis.GetMetadata<ContractCallMetadata>(calls[0])!;
        await Assert.That(fact.Status).IsEqualTo(ContractBindingStatus.Bound);
        await Assert.That(fact.Endpoint).IsEqualTo("Charge");
        await Assert.That(WithCode(analysis, "DMCON016")).HasSingleItem();
    }
}
