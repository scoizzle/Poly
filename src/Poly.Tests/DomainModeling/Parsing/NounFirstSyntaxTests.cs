using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Dsl;
using Poly.Grammar;

namespace Poly.Tests.DomainModeling.Parsing;

/// <summary>#1909: noun-first declaration heads, post-colon visibility and the retired forms' fix-its.</summary>
public sealed class NounFirstSyntaxTests {
    private static (Domain Domain, string Printed) ParseAndPrint(string poly) {
        var evolution = new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], []));
        var applied = evolution.Apply(new PolyDslParser(poly).Parse());
        if (!applied.Succeeded)
            throw new InvalidOperationException(applied.FailureSummary);
        return (applied.Root, new DomainDslPrinter().Print(applied.Root));
    }

    public static IEnumerable<(string Name, string Poly, string Expected)> NewForms() {
        yield return ("public-entity", "domain A\nOrder: public entity {\n  Id: Text\n}", "Order: public entity {");
        yield return ("public-value", "domain A\nMoney: public value {\n  Amount: Number\n}", "Money: public value {");
        yield return ("public-enum", "domain A\nColor: public enum { Red, Green }", "Color: public enum {");
        yield return ("public-named-type", "domain A\nProjectName: public Text length(1, 256)", "ProjectName: public Text length(1, 256)");
        yield return ("public-action", "domain A\nOrder: public entity {\n  Pay: public action {\n  }\n}", "  Pay: public action {");
        yield return ("internal-entity", "domain A\nOrder: internal entity {\n  Id: Text\n}", "Order: internal entity {");
        yield return ("internal-value", "domain A\nMoney: internal value {\n  Amount: Number\n}", "Money: internal value {");
        yield return ("internal-enum", "domain A\nColor: internal enum { Red, Green }", "Color: internal enum {");
        yield return ("internal-named-type", "domain A\nProjectName: internal Text length(1, 256)", "ProjectName: internal Text length(1, 256)");
        yield return ("internal-action", "domain A\nOrder: public entity {\n  Pay: internal action {\n  }\n}", "  Pay: internal action {");
        yield return ("internal-view", "domain A\nDocumentView: internal view (id: Text) {\n  route GET \"/api/{id}\"\n}", "DocumentView: internal view (id: Text) {");
        yield return ("internal-hub", "domain A\nDocumentHub: internal hub \"/hubs/documents\" {\n  group document(documentId: Text)\n}", "DocumentHub: internal hub \"/hubs/documents\" {");
        yield return ("internal-port", "domain A\nPolyEngine: internal port {\n}", "PolyEngine: internal port {");
        yield return ("public-stage-action", "domain A\nOrder: public entity {\n  Open: stage {\n    Pay: public action {\n    }\n  }\n}", "    Pay: public action {");
        yield return ("public-view", "domain A\nDocumentView: public view (id: Text) {\n  route GET \"/api/{id}\"\n}", "DocumentView: public view (id: Text) {");
        yield return ("public-hub", "domain A\nDocumentHub: public hub \"/hubs/documents\" {\n  group document(documentId: Text)\n}", "DocumentHub: public hub \"/hubs/documents\" {");
        yield return ("public-port", "domain A\nCheckRequest: public value {\n  text: Text\n}\nCheckResult: public value {\n  ok: Boolean\n}\nPolyEngine: public port {\n  Check: POST \"/api/check\" (request: CheckRequest) -> CheckResult\n}", "PolyEngine: public port {");
        yield return ("unmarked-seed", "domain A\nTenant: public entity key(Alias) {\n  Alias: Text\n}\nWestline: seed {\n  Tenant natural Alias {\n    Alias: \"westline\"\n  }\n}", "Westline: seed {");
        yield return ("function", "domain A\nAdd: function (a: Number, b: Number) -> Number = a + b", "Add: function (a: Number, b: Number) -> Number");
    }

    [Test]
    [MethodDataSource(nameof(NewForms))]
    public async Task NewForm_ParsesAndPrintsCanonicallyAndRoundTrips((string Name, string Poly, string Expected) item) {
        var (_, printed) = ParseAndPrint(item.Poly);
        await Assert.That(printed).Contains(item.Expected).Because(item.Name);

        var (_, reprinted) = ParseAndPrint(printed);
        await Assert.That(reprinted).IsEqualTo(printed).Because(item.Name);
    }

    [Test]
    [Arguments("domain A\nAdd: public function (a: Number) -> Number = a + 1")]
    [Arguments("domain A\nAdd: internal function (a: Number) -> Number = a + 1")]
    public async Task Functions_RejectVisibilityMarksWithPositionedErrors(string poly) {
        var error = Assert.Throws<GrammarException>(() => new PolyDslParser(poly).Parse())!;
        await Assert.That(error.Line).IsGreaterThan(0);
        await Assert.That(error.Column).IsGreaterThan(0);
    }

    public static IEnumerable<(string Name, string Poly, string Suggestion)> RetiredForms() {
        yield return ("leading-public-entity", "domain A\npublic entity Order {\n}", "Order: public entity");
        yield return ("leading-public-value", "domain A\npublic value Money {\n}", "Money: public value");
        yield return ("leading-public-enum", "domain A\npublic enum Color { Red }", "Color: public enum");
        yield return ("leading-public-named-type", "domain A\npublic ProjectName: Text length(1, 256)", "ProjectName: public Text");
        yield return ("leading-public-action", "domain A\nOrder: entity {\n  public action Pay {\n  }\n}", "Pay: public action");
        yield return ("leading-public-stage-action", "domain A\nOrder: entity {\n  Open: stage {\n    public action Pay {\n    }\n  }\n}", "Pay: public action");
        yield return ("leading-public-view-keyword", "domain A\npublic view DocumentView (id: Text) {\n  route GET \"/api/{id}\"\n}", "DocumentView: public view");
        yield return ("leading-public-view-colon", "domain A\npublic DocumentView: view (id: Text) {\n  route GET \"/api/{id}\"\n}", "DocumentView: public view");
        yield return ("leading-public-hub-keyword", "domain A\npublic hub DocumentHub \"/h\" {\n  group document(documentId: Text)\n}", "DocumentHub: public hub");
        yield return ("leading-public-hub-colon", "domain A\npublic DocumentHub: hub \"/h\" {\n  group document(documentId: Text)\n}", "DocumentHub: public hub");
        yield return ("leading-public-port-keyword", "domain A\npublic port PolyEngine {\n}", "PolyEngine: public port");
        yield return ("leading-public-port-colon", "domain A\npublic PolyEngine: port {\n}", "PolyEngine: public port");
        yield return ("leading-public-seed-keyword", "domain A\npublic seed Westline {\n}", "Westline: seed");
        yield return ("leading-public-seed-colon", "domain A\npublic Westline: seed {\n}", "Westline: seed");
        yield return ("legacy-function-head", "domain A\nfunction Add(a: Number, b: Number): Number = a + b", "Add: function (a: Number, b: Number) -> Number");
    }

    [Test]
    public async Task LeadingPublicOnAPropertyMember_IsRejectedWithoutANamedTypeFixIt() {
        const string poly = "domain A\nOrder: entity {\n  public Name: Text\n}";
        var error = Assert.Throws<GrammarException>(() => new PolyDslParser(poly).Parse())!;

        await Assert.That(error.Line).IsEqualTo(3);
        await Assert.That(error.Column).IsEqualTo(3);
        await Assert.That(error.Detail).DoesNotContain("Name: public Text");
    }

    [Test]
    [MethodDataSource(nameof(RetiredForms))]
    public async Task RetiredForm_IsRejectedWithPositionedFixIt((string Name, string Poly, string Suggestion) item) {
        var error = Assert.Throws<GrammarException>(() => new PolyDslParser(item.Poly).Parse())!;

        await Assert.That(error.Detail).Contains(item.Suggestion).Because(item.Name);
        var lines = item.Poly.Split('\n');
        var lineIndex = Array.FindIndex(lines, line => line.Contains("public ", StringComparison.Ordinal) || line.TrimStart().StartsWith("function ", StringComparison.Ordinal));
        await Assert.That(error.Line).IsEqualTo(lineIndex + 1).Because(item.Name);
        var column = lines[lineIndex].IndexOf("public ", StringComparison.Ordinal) is var p and >= 0
            ? p + 1
            : lines[lineIndex].IndexOf("function ", StringComparison.Ordinal) + 1;
        await Assert.That(error.Column).IsEqualTo(column).Because(item.Name);
    }
}
