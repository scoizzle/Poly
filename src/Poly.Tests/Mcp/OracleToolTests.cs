using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Poly.Tests.Mcp;

/// <summary>
/// Tests for OracleTool oracle_expression, and the element descriptions that moved to InspectService (M-03).
/// </summary>
public class OracleToolTests {
    [Test]
    public async Task InspectService_Entity_AfterAdd() {
        var response = McpTestTools.Session.CreateDomainSession("OracleTest");
        await Assert.That(response.Success).IsTrue();
        var sessionId = response.SessionId!;

        var applied = McpTestTools.Surface.Define(sessionId, """
            domain OracleTest
            Widget: entity {
              Name: Text
              Active: stage { }
            }
            """);
        await Assert.That(applied.Success).IsTrue();

        // Now describe the entity
        var desc = InspectPathTests.Describe(sessionId, "Widget");
        await Assert.That(desc.Ok).IsTrue();
        await Assert.That(desc.Data).IsNotNull();

        var descJson = System.Text.Json.JsonSerializer.Serialize(desc.Data);
        await Assert.That(descJson).Contains("Widget");
        await Assert.That(desc.Summary).Contains("1 stages");
    }

    [Test]
    public async Task InspectService_Unknown_Fails() {
        var (sessionId, _) = McpTestTools.Store.Create("OracleTest");

        var desc = InspectPathTests.Describe(sessionId, "NonExistent");
        await Assert.That(desc.Ok).IsFalse();
        await Assert.That(desc.ErrorCode).IsEqualTo("ELEMENT_NOT_FOUND");
    }

    [Test]
    public async Task InspectService_GarbagePath_IsElementNotFound() {
        var (sessionId, _) = McpTestTools.Store.Create("OracleTest");

        var desc = InspectPathTests.Describe(sessionId, "garbage.something");
        await Assert.That(desc.Ok).IsFalse();
        await Assert.That(desc.ErrorCode).IsEqualTo("ELEMENT_NOT_FOUND");
    }

    // ── V0′.2: Policy describe smoke test ──────────────────────

    [Test]
    public async Task InspectService_Policy_IncludesExpressionEnglish() {
        var (sessionId, _) = McpTestTools.Store.Create("OracleTest");

        var applied = McpTestTools.Surface.Define(sessionId, """
            domain OracleTest
            Person: entity {
              Age: Number
              Adult: policy { Age >= 18 }
            }
            """);
        await Assert.That(applied.Success).IsTrue();

        var desc = InspectPathTests.Describe(sessionId, "Person.Adult");
        await Assert.That(desc.Ok).IsTrue();

        // The plain-English description should mention the expression
        var descJson = System.Text.Json.JsonSerializer.Serialize(desc.Data);
        await Assert.That(descJson.ToLowerInvariant()).Contains("at least");
        await Assert.That(descJson).Contains("Adult");
    }

    [Test]
    public async Task InspectService_Stage_NeedsTheEntityToDisambiguate() {
        var (sessionId, _) = McpTestTools.Store.Create("OracleTest");

        // Create two entities with same-named stage
        var applied = McpTestTools.Surface.Define(sessionId, """
            domain OracleTest
            Order: entity { Active: stage { } }
            Invoice: entity { Active: stage { } }
            """);
        await Assert.That(applied.Success).IsTrue();

        // A bare stage name is no longer a path: not found, with a code
        var desc = InspectPathTests.Describe(sessionId, "Active");
        await Assert.That(desc.Ok).IsFalse();
        await Assert.That(desc.ErrorCode).IsEqualTo("ELEMENT_NOT_FOUND");

        // With the entity, the specific one
        var desc2 = InspectPathTests.Describe(sessionId, "Invoice.Active");
        await Assert.That(desc2.Ok).IsTrue();
        var json2 = System.Text.Json.JsonSerializer.Serialize(desc2.Data);
        await Assert.That(json2).Contains("Invoice");
    }

    // ── oracle_expression tests ──────────────────────────────

    [Test]
    public async Task OracleExpression_AgeGte_PassesForAdult() {
        var response = McpTestTools.Oracle.OracleExpression(
            "Age >= 18",
            @"{""Age"":25}");

        await Assert.That(response.Success).IsTrue();
        var dataJson = System.Text.Json.JsonSerializer.Serialize(response.Data);
        await Assert.That(dataJson).Contains("true");
    }

    [Test]
    public async Task OracleExpression_AgeGte_FailsForMinor() {
        var response = McpTestTools.Oracle.OracleExpression(
            "Age >= 18",
            @"{""Age"":10}");

        await Assert.That(response.Success).IsTrue();
        var dataJson = System.Text.Json.JsonSerializer.Serialize(response.Data);
        await Assert.That(dataJson).Contains("false");
    }

    [Test]
    public async Task OracleExpression_And_Works() {
        var response = McpTestTools.Oracle.OracleExpression(
            "(Age >= 18) and (Active == true)",
            @"{""Age"":25,""Active"":true}");

        await Assert.That(response.Success).IsTrue();
        var dataJson = System.Text.Json.JsonSerializer.Serialize(response.Data);
        await Assert.That(dataJson).Contains("true");
    }

    [Test]
    public async Task OracleExpression_InvalidExpression_Fails() {
        var response = McpTestTools.Oracle.OracleExpression("Age >=", @"{""Age"":25}");

        await Assert.That(response.Success).IsFalse();
    }

    [Test]
    public async Task OracleExpression_AnalysisError_ReturnsDiagnostics() {
        // Parses, and every property is in the bag, but Text plus Number does not analyze.
        var response = McpTestTools.Oracle.OracleExpression(
            "Name + 1 == \"x1\"",
            @"{""Name"":""x""}");

        await Assert.That(response.Success).IsFalse();
        await Assert.That(response.Data).IsNull();
        await Assert.That(response.Diagnostics).IsNotNull();
        await Assert.That(response.Diagnostics!.Any(d => d.Contains("not numeric"))).IsTrue();
    }

    [Test]
    public async Task OracleExpression_EmptyProperties_Fails() {
        var response = McpTestTools.Oracle.OracleExpression(
            "Age >= 18",
            @"{}");

        await Assert.That(response.Success).IsFalse();
    }

    [Test]
    public async Task OracleExpression_UnknownProperty_FailsClosed() {
        var response = McpTestTools.Oracle.OracleExpression(
            "NonExistent == 1",
            @"{""Something"":5}");

        await Assert.That(response.Success).IsFalse();
        await Assert.That(response.Message).Contains("NonExistent");
        await Assert.That(response.Message).Contains("not present");
    }

    // ── owned-2: relationship navigation in DSL expressions ──

    [Test]
    public async Task OracleExpression_RelationshipDsl_WithoutStore_FailsClosed() {
        var response = McpTestTools.Oracle.OracleExpression(
            "profile City is \"Metropolis\"",
            @"{""City"":""Metropolis""}");

        await Assert.That(response.Success).IsFalse();
        await Assert.That(response.Diagnostics!.Any(d => d.Contains("'profile'"))).IsTrue();
    }

    /// <summary>#489: `poly_export csharp` returns ONE .cs artifact, so its `using` directives appear once,
    /// before every type, and the domain and its generated <c>Poly.Runtime</c> support are block-scoped
    /// namespaces in one unit (CS1529, CS8954; slice 16d).</summary>
    [Test]
    public async Task ExportCSharp_IsOneCompilableCompilationUnit() {
        var (sessionId, _) = McpTestTools.Store.Create("ExportUnit");
        var applied = McpTestTools.Surface.Define(sessionId, """
            domain M
            Leg: entity { N: Number }
            Trip: entity {
              Name: Text
              legs: many Leg
            }
            """);
        await Assert.That(applied.Success).IsTrue().Because(applied.Summary);

        var export = McpTestTools.Surface.Export(sessionId, "csharp", inline: true);
        await Assert.That(export.Success).IsTrue().Because(export.Summary);
        var cs = export.Data!["content"]!.GetValue<string>();

        await Assert.That(Occurrences(cs, "#nullable enable")).IsEqualTo(1);
        await Assert.That(Occurrences(cs, "namespace M\n{")).IsEqualTo(1);
        await Assert.That(Occurrences(cs, "namespace Poly.Runtime\n{")).IsEqualTo(1);
        var firstType = cs.IndexOf("class Leg", StringComparison.Ordinal);
        await Assert.That(cs.IndexOf("using ", firstType < 0 ? 0 : firstType, StringComparison.Ordinal)).IsEqualTo(-1)
            .Because("a using clause after a type declaration is CS1529");

        var compile = CSharpCompilation.Create(
            "ExportUnit_" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(cs, path: "export.cs")],
            RoslynReferences.PlatformAndTestOutput,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var errors = compile.GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .Select(d => d.ToString()).ToArray();
        await Assert.That(string.Join("\n", errors)).IsEqualTo("");
    }

    private static int Occurrences(string text, string part) {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0;
             at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}