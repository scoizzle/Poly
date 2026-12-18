using Poly.DomainModeling;
using Poly.DomainModeling.Evolution;
using Poly.DomainModeling.Ontology;

namespace Poly.Tests.Mcp;

/// <summary>
/// MCP <c>create_domain_session</c> and <c>poly_define</c> accept a new name exactly when the DSL parser would.
/// </summary>
public class McpNameRuleTests {
    private const string PropertyTemplate =
        "domain D\n\nOther: entity {\n  N: Text\n}\n\nE: entity {\n  NAME: TYPE\n}\n";
    private const string StageTemplate = "domain D\n\nE: entity {\n  NAME: stage { }\n}\n";
    private const string EntityTemplate = "domain D\n\nNAME: entity {\n  N: Text\n}\n";
    private const string DomainTemplate = "domain NAME\n\nE: entity {\n  N: Text\n}\n";

    // Valid and invalid under the DSL scanner: digits first, punctuation, spaces, and keywords.
    private static readonly string[] Names = [
        "Order", "_x", "a1", "Café", "Order_Item",
        "1Order", "Order-Item", "A.B", "A B", "A/B", "A#B", "stage", "length", "entity", "default", "equals", "",
    ];

    // Text, Number and Boolean are keywords the parser still accepts as a property name of a primitive type.
    private static readonly string[] PrimitiveKeywords = ["Text", "Number", "Boolean"];

    private static readonly PolySurfaceHarness Surface = McpTestTools.Surface;

    /// <summary>Whether the DSL parser and evolution accept the document: the path MCP <c>define</c> takes, without a session per row.</summary>
    private static bool Accepts(string poly) {
        try {
            return new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(new PolyDslParser(poly).Parse()).Succeeded;
        }
        catch (FormatException) {
            return false;
        }
    }

    private static bool Parses(string template, string name) => Accepts(template.Replace("NAME", name));

    private static readonly IReadOnlySet<string> Primitives =
        new DomainEvolution(TestCatalogs.Core, DomainTestFactory.Create("_", [], [])).ApplyAndAnalyze(new PolyDslParser(EntityTemplate.Replace("NAME", "E")).Parse())
            .Root!.Types.OfType<PrimitiveType>().Select(t => t.Name).ToHashSet();

    [Test]
    [MethodDataSource(nameof(IdentifierCases))]
    public async Task IsIdentifier_AgreesWithTheDslParser(string template, string name) {
        var parsed = Parses(template, name);

        await Assert.That(DslTokenReader.IsIdentifier(name)).IsEqualTo(parsed);
    }

    public static IEnumerable<Func<(string, string)>> IdentifierCases() =>
        from template in new[] { EntityTemplate, StageTemplate, DomainTemplate }
        from name in Names.Concat(PrimitiveKeywords)
        select (Func<(string, string)>)(() => (template, name));

    [Test]
    [MethodDataSource(nameof(PropertyNameCases))]
    public async Task IsPropertyName_AgreesWithTheDslParser(string name, string typeName) {
        var parsed = Accepts(PropertyTemplate.Replace("NAME", name).Replace("TYPE", typeName));

        await Assert.That(DslTokenReader.IsPropertyName(name, typeName, Primitives.Contains)).IsEqualTo(parsed);
    }

    // Primitive keyword types, a known primitive name (Date), and a non-primitive entity.
    // (A stored value-typed property is rejected by analysis, not by the name rule.)
    public static IEnumerable<Func<(string, string)>> PropertyNameCases() =>
        from name in Names.Concat(PrimitiveKeywords)
        from typeName in new[] { "Text", "Number", "Boolean", "Date", "Other" }
        select (Func<(string, string)>)(() => (name, typeName));

    [Test]
    [Arguments("1Domain")]
    [Arguments("My-Domain")]
    [Arguments("stage")]
    public async Task CreateDomainSession_WithNameTheDslRefuses_CreatesNoSession(string name) {
        var response = Surface.Workspace(name: name);

        await Assert.That(response.Success).IsFalse();
        await Assert.That(response.Summary).Contains("is not a valid name");
        await Assert.That(response.Workspace).IsNull();
        // Other tests create sessions in parallel, so look for this name rather than count sessions.
        var created = McpTestTools.Store.ListSessions()
            .Any(id => McpTestTools.Store.TryGet(id, out var state) && state.Domain.Name == name);
        await Assert.That(created).IsFalse();
    }
}