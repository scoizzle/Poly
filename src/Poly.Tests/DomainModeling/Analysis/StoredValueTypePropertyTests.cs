using Poly.Compilation;
using Poly.DomainModeling;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Evolution;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// A domain <c>value</c> type is a contract payload / action parameter with no storage
/// representation. A stored entity property typed as one used to pass analysis and fail
/// later: the DbContext emitted an unmappable column (<c>EnsureCreated</c> threw) and the
/// VM's <c>create in</c> path threw <c>Member 'IsSuccess' is not resolved</c>. Analysis
/// now fails closed (DMSTR006); the contract-payload / action-parameter shapes stay legal.
/// </summary>
public sealed class StoredValueTypePropertyTests {
    private static AnalysisResult Analyze(string dsl) {
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(
            new PolyDslParser(dsl).Parse());
        return result.Analysis;
    }

    private static IReadOnlyList<Diagnostic> Errors(AnalysisResult analysis, string code) =>
        analysis.Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error && d.Code == code)
            .ToList();

    [Test]
    public async Task ValueTypeProperty_OnEntity_IsAnalyzeError() {
        var analysis = Analyze("""
            domain Shop
            Money: value {
              Amount: Number
              Currency: Text
            }
            Order: entity {
              Bill: Money
            }
            """);

        var errors = Errors(analysis, DomainModelDiagnosticCodes.StoredValueTypeProperty);
        await Assert.That(errors.Count).IsEqualTo(1);
        await Assert.That(errors[0].Message)
            .Contains("Order")
            .And.Contains("Bill")
            .And.Contains("Money")
            .And.Contains("no storage representation")
            .And.Contains("nested entity");
    }

    [Test]
    public async Task ValueTypeProperty_OnEntity_FailsEvolutionClosed() {
        var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(
            new PolyDslParser("""
                domain Shop
                Money: value { Amount: Number }
                Order: entity { Bill: Money }
                """).Parse());

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Analysis.Diagnostics.Any(d =>
            d.Severity == DiagnosticSeverity.Error
            && d.Code == DomainModelDiagnosticCodes.StoredValueTypeProperty)).IsTrue();
    }

    private static List<CompileDiagnostic> CompileErrors(string text) =>
        [.. new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(text, "shop.poly").Diagnostics.Where(d => d.IsError)];

    private const string OrderTypedAsMoney = "Order: entity {\n  Total: Number default(0)\n  Bill: Money\n}\n";
    private const string Money = "Money: value { Amount: Number }\n";
    private const string Gateway = "Gateway: contract external acme v1 {\n  Money: value { Amount: Number }\n}\n";

    [Test]
    [Arguments(Money + OrderTypedAsMoney, DomainModelDiagnosticCodes.StoredValueTypeProperty)]
    [Arguments(OrderTypedAsMoney + Money, DomainModelDiagnosticCodes.StoredValueTypeProperty)]
    [Arguments("Money: public value { Amount: Number }\n" + OrderTypedAsMoney, DomainModelDiagnosticCodes.StoredValueTypeProperty)]
    [Arguments(OrderTypedAsMoney + "Money: public value { Amount: Number }\n", DomainModelDiagnosticCodes.StoredValueTypeProperty)]
    [Arguments(Gateway + OrderTypedAsMoney, DomainModelDiagnosticCodes.ContractIntegration)]
    [Arguments(OrderTypedAsMoney + Gateway, DomainModelDiagnosticCodes.ContractIntegration)]
    public async Task ValueTypeProperty_DeclaredAnywhere_IsTheSameDiagnosticAtTheSamePlace(string declarations, string code) {
        var text = "domain Shop\n" + declarations;

        var error = CompileErrors(text).Single();

        await Assert.That((error.Code, error.Path)).IsEqualTo((code, "Shop/Order/Bill"));
        await Assert.That(error.Line).IsEqualTo(Array.IndexOf(text.Split('\n'), "  Bill: Money") + 1);
    }

    [Test]
    [Arguments(Money + "Order: entity { Bills: many Money }\n")]
    [Arguments("Order: entity { Bills: many Money }\n" + Money)]
    [Arguments("Order: entity { Bills: many Money }\n" + Gateway)]
    public async Task ValueTypeNavigation_DeclaredAnywhere_IsTheSameDiagnosticAtTheSamePath(string declarations) {
        var error = CompileErrors("domain Shop\n" + declarations).Single();

        await Assert.That((error.Code, error.Path)).IsEqualTo((DomainModelDiagnosticCodes.SemanticTypeCompatibility, "Shop/Order/Bills"));
    }

    [Test]
    public async Task EnumProperty_DeclaredAfterTheEntity_IsTheSameDomainAsDeclaredBefore() {
        const string Status = "Status: enum { Open, Closed }\n";
        const string Order = "Order: entity { State: Status default(Open) }\n";

        foreach (var text in new[] { Status + Order, Order + Status }) {
            var result = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []))
                .ApplyAndAnalyze(new PolyDslParser("domain Shop\n" + text).Parse());
            await Assert.That(result.Succeeded).IsTrue();
            var order = result.Root!.Types.OfType<Poly.DomainModeling.Ontology.Entity>().Single();
            await Assert.That(order.Properties.Select(p => p.Type.TypeName)).IsEquivalentTo(["Status"]);
            await Assert.That(order.Navigations).IsEmpty();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task NavigationToAnEntity_WhoseNameAContractValueTypeAlsoHas_StaysANavigation(bool contractFirst) {
        const string Entities = "Money: entity { Code: Text }\nOrder: entity { Bill: Money }\n";
        var changes = new PolyDslParser("domain Shop\n" + (contractFirst ? Gateway + Entities : Entities + Gateway)).Parse();

        await Assert.That(changes.OfType<AddRelationshipChange>().Select(c => c.Name)).IsEquivalentTo(["Bill"]);
        await Assert.That(changes.OfType<AddPropertyToEntityChange>().Any(c => c.Property.Name == "Bill")).IsFalse();
    }

    [Test]
    public async Task ValueType_AsLocalActionParameter_StaysLegal() {
        var analysis = Analyze("""
            domain Shop
            Money: value {
              Amount: Number
              Currency: Text
            }
            Order: entity {
              Total: Number default(0)
              Charge: action (bill: Money) {
                assign Total to 0
              }
            }
            """);

        await Assert.That(Errors(analysis, DomainModelDiagnosticCodes.StoredValueTypeProperty)).IsEmpty();
        await Assert.That(analysis.HasErrors).IsFalse();
    }

    [Test]
    public async Task ContractValueType_AsPayloadAndBoundParameter_StaysLegal() {
        // crm.poly declares `ChargeRequest: value` inside a contract and uses it as an
        // action parameter. That stays legal — only stored entity properties are rejected.
        var poly = File.ReadAllText(Path.Combine(GoldenDomains.RepoRoot, "docs/probes/dogfood/crm.poly"));
        var analysis = Analyze(poly);

        await Assert.That(Errors(analysis, DomainModelDiagnosticCodes.StoredValueTypeProperty)).IsEmpty();
        await Assert.That(analysis.HasErrors).IsFalse();
    }
}