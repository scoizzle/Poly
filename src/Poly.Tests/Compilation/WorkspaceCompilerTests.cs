using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.DomainModeling.ContractFill;
using Poly.DomainModeling.Ontology;
using Poly.DomainModeling.Ontology.Effects;
using Poly.DomainModeling.Ontology.Contract;
using Poly.Extensions.Dsl;
using Poly.Extensions.Product;

namespace Poly.Tests.Compilation;

/// <summary>
/// Slice v1.1 (#1518): a directory of .poly documents is one workspace. Sibling uses resolve to
/// the dependency's exported surface through the shared ImportedContract / ContractContribution /
/// fingerprint path, in topological order, with fail-closed graph errors.
/// </summary>
public sealed class WorkspaceCompilerTests {
    private const string Billing = """
        domain Billing

        Color: enum { Red, Green }

        ChargeRequest: public value {
          Amount: Number
          Currency: Text
        }

        Ledger: public entity key(Id) {
          Id: Text
          Charge: public action (request: ChargeRequest) {
          }
          Paint: public action (color: Color) {
          }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses billing

        Meter: entity {
          Id: Text
          ledger: Ledger optional
          Charge: action (request: ChargeRequest) {
            invoke ledger.Charge(request: request)
          }
        }
        """;

    private static WorkspaceCompiler Compiler() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) =>
        Compiler().Compile([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static CompileResult File(WorkspaceCompileResult result, string name) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == name);

    private static string FingerprintOf(string text) {
        var result = Compile(("billing.poly", text));
        var domain = result.Documents.Single().Domain
            ?? throw new InvalidOperationException("Billing did not compile.");
        return new InternalDomainProducer().Produce(domain).Fingerprint;
    }

    [Test]
    public async Task Compile_SiblingUses_SeedsTheProducersSurfaceInTopologicalOrder() {
        var result = Compile(("mcp.poly", Mcp), ("billing.poly", Billing));

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(result.Documents.Select(document => document.File))
            .IsEquivalentTo(new[] { "mcp.poly", "billing.poly" });

        var billing = File(result, "billing.poly").Domain!;
        var mcp = File(result, "mcp.poly").Domain!;
        var contract = mcp.ImportedContracts.Single();
        var produced = new InternalDomainProducer().Produce(billing);

        await Assert.That(contract.Name).IsEqualTo("Billing");
        await Assert.That(contract.UsesId).IsEqualTo("billing");
        await Assert.That(contract.Version).IsEqualTo("v1");
        await Assert.That(contract.Pin is null).IsTrue();
        await Assert.That(contract.Endpoints.Select(endpoint => endpoint.Name))
            .IsEquivalentTo(new[] { "Charge", "Paint" });
        await Assert.That(contract.Types.Select(type => type.Name)).IsEquivalentTo(new[] { "ChargeRequest" });
        await Assert.That(contract.Enums.Select(e => e.Name)).IsEquivalentTo(new[] { "Color" });
        await Assert.That(contract.Entities).IsEquivalentTo(new[] { "Ledger" });
        await Assert.That(contract.Fingerprint).IsEqualTo(produced.Fingerprint);

        var analysis = File(result, "mcp.poly").Analysis!;
        var surface = analysis.GetMetadata<ContractSurfaceMetadata>(contract)!;
        await Assert.That(surface.LibraryId).IsEqualTo("billing");
        await Assert.That(surface.Fingerprint).IsEqualTo(produced.Fingerprint);
        await Assert.That(surface.PinKind).IsEqualTo(ContractPinKind.None);
        await Assert.That(surface.PinMatched).IsTrue();

        var meter = mcp.Types.OfType<Entity>().Single(entity => entity.Name == "Meter");
        var invoke = meter.Actions.Single(action => action.Name == "Charge")
            .Effects.OfType<InvokeActionEffect>().Single();
        var crossDomain = analysis.GetMetadata<CrossDomainInvokeMetadata>(invoke);
        await Assert.That(crossDomain).IsNotNull();
        await Assert.That(crossDomain!.Action.Name).IsEqualTo("Charge");
        await Assert.That(crossDomain.Target.Entity).IsEqualTo("Ledger");
    }

    [Test]
    public async Task Compile_Chain_CompilesEveryLinkBeforeItsConsumer() {
        const string Alpha = """
            domain Alpha

            Thing: public entity {
              Do: public action (request: Number) {
              }
            }
            """;
        const string Beta = """
            domain Beta
            uses alpha

            Other: internal entity {
              Do: internal action (request: Number) {
              }
            }
            """;
        const string Gamma = """
            domain Gamma
            uses beta

            Leaf: entity { Name: Text }
            """;

        var result = Compile(("gamma.poly", Gamma), ("alpha.poly", Alpha), ("beta.poly", Beta));

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(File(result, "beta.poly").Domain!.ImportedContracts.Single().Name).IsEqualTo("Alpha");
        await Assert.That(File(result, "gamma.poly").Domain!.ImportedContracts.Single().Name).IsEqualTo("Beta");
    }

    [Test]
    public async Task Compile_VersionPin_MatchingSucceedsAndMismatchIsDmcon010() {
        const string Matching = """
            domain Mcp
            uses billing v1

            Meter: entity { Id: Text }
            """;
        const string Mismatch = """
            domain Mcp
            uses billing v2

            Meter: entity { Id: Text }
            """;

        var matching = Compile(("billing.poly", Billing), ("mcp.poly", Matching));
        await Assert.That(matching.Succeeded).IsTrue();
        var contract = File(matching, "mcp.poly").Domain!.ImportedContracts.Single();
        var surface = File(matching, "mcp.poly").Analysis!.GetMetadata<ContractSurfaceMetadata>(contract)!;
        await Assert.That(surface.Pin).IsEqualTo("v1");
        await Assert.That(surface.PinKind).IsEqualTo(ContractPinKind.Version);
        await Assert.That(surface.PinMatched).IsTrue();

        var mismatch = Compile(("billing.poly", Billing), ("mcp.poly", Mismatch));
        var mcp = File(mismatch, "mcp.poly");
        await Assert.That(mcp.Succeeded).IsFalse();
        await Assert.That(mcp.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "DMCON010" && diagnostic.IsError
            && diagnostic.Message.Contains("v2", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Compile_FingerprintPin_MatchesTheProducedSurfaceAndStalePinIsDmcon010() {
        var fingerprint = FingerprintOf(Billing);
        var pinned = $$"""
            domain Mcp
            uses billing {{fingerprint}}

            Meter: entity { Id: Text }
            """;

        var matching = Compile(("billing.poly", Billing), ("mcp.poly", pinned));
        await Assert.That(matching.Succeeded).IsTrue();
        var contract = File(matching, "mcp.poly").Domain!.ImportedContracts.Single();
        var surface = File(matching, "mcp.poly").Analysis!.GetMetadata<ContractSurfaceMetadata>(contract)!;
        await Assert.That(surface.PinKind).IsEqualTo(ContractPinKind.Fingerprint);
        await Assert.That(surface.PinMatched).IsTrue();
        await Assert.That(surface.Fingerprint).IsEqualTo(fingerprint);

        var stale = new string('0', 64);
        var staleResult = Compile(("billing.poly", Billing), ("mcp.poly", $$"""
            domain Mcp
            uses billing {{stale}}

            Meter: entity { Id: Text }
            """));
        var staleMcp = File(staleResult, "mcp.poly");
        await Assert.That(staleMcp.Succeeded).IsFalse();
        await Assert.That(staleMcp.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "DMCON010" && diagnostic.IsError
            && diagnostic.Message.Contains(stale, StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Compile_Cycle_FailsClosedOnEveryDomainInTheCycle() {
        const string A = """
            domain Alpha
            uses beta

            Thing: entity { Name: Text }
            """;
        const string B = """
            domain Beta
            uses alpha

            Thing: entity { Name: Text }
            """;

        var result = Compile(("a.poly", A), ("b.poly", B));

        await Assert.That(result.Succeeded).IsFalse();
        foreach (var document in result.Documents) {
            await Assert.That(document.Succeeded).IsFalse();
            await Assert.That(document.Domain is null).IsTrue();
            var diagnostic = document.Diagnostics.Single();
            await Assert.That(diagnostic.Code).IsEqualTo("DSL0004");
            await Assert.That(diagnostic.Message).Contains("cycle");
            await Assert.That(diagnostic.Message).Contains("alpha");
            await Assert.That(diagnostic.Message).Contains("beta");
        }
    }

    [Test]
    public async Task Compile_SelfUse_IsCyclic() {
        var result = Compile(("self.poly", """
            domain Self
            uses self

            Thing: entity { Name: Text }
            """));

        var document = result.Documents.Single();
        await Assert.That(document.Succeeded).IsFalse();
        await Assert.That(document.Domain is null).IsTrue();
        await Assert.That(document.Diagnostics.Single().Code).IsEqualTo("DSL0004");
        await Assert.That(document.Diagnostics.Single().Message).Contains("cycle");
    }

    [Test]
    public async Task Compile_DuplicateDomainNames_FailsClosed() {
        var result = Compile(
            ("one.poly", "domain Billing\n\nOne: entity { Name: Text }\n"),
            ("two.poly", "domain billing\n\nTwo: entity { Name: Text }\n"));

        await Assert.That(result.Succeeded).IsFalse();
        foreach (var document in result.Documents) {
            await Assert.That(document.Succeeded).IsFalse();
            await Assert.That(document.Domain is null).IsTrue();
            var diagnostic = document.Diagnostics.Single();
            await Assert.That(diagnostic.Code).IsEqualTo("DSL0004");
            await Assert.That(diagnostic.Message).Contains("more than one");
        }
    }

    [Test]
    public async Task Compile_SiblingIdCollidingWithLibraryId_FailsClosedAndBlocksItsConsumer() {
        var result = Compile(
            ("http.poly", "domain Http\n\nThing: entity { Name: Text }\n"),
            ("consumer.poly", "domain Consumer\nuses http\n\nOther: entity { Name: Text }\n"));

        var http = File(result, "http.poly");
        await Assert.That(http.Succeeded).IsFalse();
        await Assert.That(http.Domain is null).IsTrue();
        var collision = http.Diagnostics.Single(diagnostic => diagnostic.Code == "DSL0004");
        await Assert.That(collision.Message).Contains("collides");
        await Assert.That(collision.Message).Contains("'http'");

        var consumer = File(result, "consumer.poly");
        await Assert.That(consumer.Succeeded).IsFalse();
        await Assert.That(consumer.Diagnostics.Single().Code).IsEqualTo("DSL0004");
        await Assert.That(consumer.Diagnostics.Single().Message).Contains("failed workspace validation");
    }

    [Test]
    public async Task Compile_UnknownUses_IsDsl0002ListingSiblingAndLibraryIds() {
        var result = Compile(
            ("billing.poly", "domain Billing\n\nThing: entity { Name: Text }\n"),
            ("mcp.poly", "domain Mcp\nuses nope\n\nThing: entity { Name: Text }\n"));

        await Assert.That(File(result, "billing.poly").Succeeded).IsTrue();
        var mcp = File(result, "mcp.poly");
        await Assert.That(mcp.Succeeded).IsFalse();
        var diagnostic = mcp.Diagnostics.Single();
        await Assert.That(diagnostic.Code).IsEqualTo("DSL0002");
        await Assert.That(diagnostic.Line).IsEqualTo(2);
        await Assert.That(diagnostic.Column).IsEqualTo(6);
        await Assert.That(diagnostic.Placed).IsTrue();
        await Assert.That(diagnostic.Message).Contains("Unknown domain extension 'nope'");
        await Assert.That(diagnostic.Message).Contains("billing");
        await Assert.That(diagnostic.Message).Contains("http");
        await Assert.That(diagnostic.Message).Contains("sqlite");
        await Assert.That(diagnostic.Message).Contains("tests");
        await Assert.That(diagnostic.Message).DoesNotContain("mcp");
    }

    [Test]
    public async Task Compile_FailedDependency_BlocksDependentWithAWorkspaceDiagnostic() {
        const string BrokenBilling = """
            domain Billing

            Thing: entity { Bad: Missing }
            """;

        var result = Compile(("billing.poly", BrokenBilling), ("mcp.poly", "domain Mcp\nuses billing\n\nMeter: entity { Id: Text }\n"));

        var billing = File(result, "billing.poly");
        await Assert.That(billing.Succeeded).IsFalse();
        var mcp = File(result, "mcp.poly");
        await Assert.That(mcp.Succeeded).IsFalse();
        var diagnostic = mcp.Diagnostics.Single();
        await Assert.That(diagnostic.Code).IsEqualTo("DSL0004");
        await Assert.That(diagnostic.Message).Contains("billing");
        await Assert.That(diagnostic.Message).Contains("failed to compile");
    }

    [Test]
    public async Task Compile_UnusedDomainWithUnexportablePublicShape_StillCompiles() {
        var result = Compile(("orders.poly", """
            domain Orders

            Order: public entity {
              Total: Number
              Adjust: public action (a: Number, b: Number) { }
            }
            """));

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(File(result, "orders.poly").Domain is not null).IsTrue();
    }

    [Test]
    [Arguments("Uuid")]
    [Arguments("Decimal")]
    public async Task Compile_SiblingPayloadType_AcceptsBuiltInClrTypes(string payloadType) {
        var producer = $$"""
            domain Alpha

            Thing: public entity key(Id) {
              Id: Text
              Record: public action (payload: {{payloadType}}) { }
            }
            """;
        const string consumer = """
            domain Beta
            uses alpha

            Box: entity { Id: Text }
            """;

        var result = Compile(("alpha.poly", producer), ("beta.poly", consumer));

        await Assert.That(File(result, "alpha.poly").Succeeded).IsTrue();
        await Assert.That(File(result, "beta.poly").Succeeded).IsTrue();
    }

    [Test]
    public async Task Compile_LocalEnumClashingWithSiblingContractEnum_IsDmcon001() {
        const string BillingWithEnum = """
            domain Billing

            Color: enum { Red, Green }

            Ledger: public entity {
              Paint: public action (color: Color) { }
            }
            """;
        const string McpWithLocalEnum = """
            domain Mcp
            uses billing

            Color: enum { Blue }

            Meter: entity {
              Id: Text
              Paint: action (color: Color) { }
            }
            """;

        var result = Compile(("billing.poly", BillingWithEnum), ("mcp.poly", McpWithLocalEnum));

        await Assert.That(File(result, "billing.poly").Succeeded).IsTrue();
        var mcp = File(result, "mcp.poly");
        await Assert.That(mcp.Succeeded).IsFalse();
        await Assert.That(mcp.Diagnostics.Any(diagnostic =>
            diagnostic.Code == "DMCON001" && diagnostic.IsError
            && diagnostic.Message.Contains("Enum 'Color'")
            && diagnostic.Message.Contains("clashes"))).IsTrue();
    }

    [Test]
    public async Task Compile_UsedDomainReexportingImportedValueType_FailsOnTheProducer() {
        const string Alpha = """
            domain Alpha

            Req: public value {
              Amount: Number
            }

            Source: public entity {
              Submit: public action (request: Req) { }
            }
            """;
        const string Beta = """
            domain Beta
            uses alpha

            Box: internal entity {
              Relay: internal action (request: Req) { }
            }
            """;
        const string Gamma = """
            domain Gamma
            uses beta

            Thing: entity { Id: Text }
            """;

        var result = Compile(("alpha.poly", Alpha), ("beta.poly", Beta), ("gamma.poly", Gamma));

        var beta = File(result, "beta.poly");
        await Assert.That(beta.Succeeded).IsFalse();
        var betaError = beta.Diagnostics.Single(diagnostic => diagnostic.IsError);
        await Assert.That(betaError.Code).IsEqualTo("DSL0004");
        await Assert.That(betaError.Message).Contains("Relay");
        await Assert.That(betaError.Message).Contains("Req");

        var gamma = File(result, "gamma.poly");
        await Assert.That(gamma.Succeeded).IsFalse();
        await Assert.That(gamma.Diagnostics.Single(diagnostic => diagnostic.IsError).Message)
            .Contains("failed to compile");
    }

    [Test]
    public async Task Analyze_DirectoryWorkspace_ResolvesSiblingsWithoutProducing() {
        var result = Compiler().Analyze([
            new WorkspaceDocument("mcp.poly", Mcp),
            new WorkspaceDocument("billing.poly", Billing),
        ]);

        await Assert.That(result.Succeeded).IsTrue();
        foreach (var document in result.Documents) {
            await Assert.That(document.Domain is not null).IsTrue();
            await Assert.That(document.Files).IsEmpty();
        }
        var contract = File(result, "mcp.poly").Domain!.ImportedContracts.Single();
        await Assert.That(contract.Name).IsEqualTo("Billing");
    }

    private sealed class CountingFrontEnd : IFrontEnd {
        private readonly IFrontEnd _inner = DslFrontEnd.Instance;
        public int ParseHeaderCalls { get; private set; }
        public int ResolveCalls { get; private set; }

        public FrontEndDocumentResult ParseHeader(string text) {
            ParseHeaderCalls++;
            return _inner.ParseHeader(text);
        }

        public FrontEndResolveResult Resolve(
            FrontEndDocument document,
            IReadOnlyList<string> uses,
            IReadOnlyList<string?> versions,
            DomainSession session) {
            ResolveCalls++;
            return _inner.Resolve(document, uses, versions, session);
        }

        public FrontEndLocation? Locate(FrontEndDocument document, string text, string elementPath) =>
            _inner.Locate(document, text, elementPath);
    }

    private static WorkspaceCompiler Compiler(IFrontEnd frontEnd) =>
        new(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds), frontEnd);

    [Test]
    public async Task Compile_ParsesEachHeaderAndResolvesEachDomainOnce() {
        var frontEnd = new CountingFrontEnd();
        var result = Compiler(frontEnd).Compile([
            new WorkspaceDocument("mcp.poly", Mcp),
            new WorkspaceDocument("billing.poly", Billing),
        ]);

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(frontEnd.ParseHeaderCalls).IsEqualTo(2);
        await Assert.That(frontEnd.ResolveCalls).IsEqualTo(2);
    }

    [Test]
    public async Task Analyze_ParsesEachHeaderAndResolvesEachDomainOnce() {
        var frontEnd = new CountingFrontEnd();
        var result = Compiler(frontEnd).Analyze([
            new WorkspaceDocument("mcp.poly", Mcp),
            new WorkspaceDocument("billing.poly", Billing),
        ]);

        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(frontEnd.ParseHeaderCalls).IsEqualTo(2);
        await Assert.That(frontEnd.ResolveCalls).IsEqualTo(2);
    }

    [Test]
    public async Task Compile_HeaderFailure_IsReportedFromTheSingleWorkspaceHeaderParse() {
        var frontEnd = new CountingFrontEnd();
        var result = Compiler(frontEnd).Compile([
            new WorkspaceDocument("bad.poly", "domain Bad\n@@"),
            new WorkspaceDocument("good.poly", "domain Good\n\nThing: entity { Name: Text }\n"),
        ]);

        await Assert.That(frontEnd.ParseHeaderCalls).IsEqualTo(2);
        await Assert.That(frontEnd.ResolveCalls).IsEqualTo(1);
        await Assert.That(File(result, "bad.poly").Succeeded).IsFalse();
        await Assert.That(File(result, "good.poly").Succeeded).IsTrue();
    }
}
