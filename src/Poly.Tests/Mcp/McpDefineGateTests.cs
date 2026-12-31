using System.Text.Json;

namespace Poly.Tests.Mcp;

/// <summary>
/// #1228: the MCP authoring gate runs the same fail-closed produce gate <c>poly check</c> and
/// <c>poly build</c> run, so a document refused by the host contributors is refused at define
/// instead of reporting valid and later failing at build.
/// </summary>
public sealed class McpDefineGateTests {
    /// <summary>A host route shape needs storage metadata; HTTP alone is refused by poly check.</summary>
    [Test]
    public async Task Define_HttpWithoutStorage_IsRefusedWithTheHostGateFinding() {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("HttpOnly");

        var defined = harness.Define(workspace, """
            domain Bin
            uses http
            A: internal entity {
              N: Text
            }
            """);

        await Assert.That(defined.Success).IsFalse();
        await Assert.That(defined.Summary).Contains("HTTP artifacts require storage", StringComparison.Ordinal);
    }

    /// <summary>A Binary unique route key cannot bind from a path segment; poly check refuses it.</summary>
    [Test]
    public async Task Define_BinaryRouteKey_IsRefusedWithTheHostGateFinding() {
        var harness = PolySurfaceHarness.New();
        var workspace = harness.Open("BinaryKey");

        var defined = harness.Define(workspace, """
            domain Bin
            uses sqlite
            uses http
            A: public entity {
              B: Binary unique
            }
            """);

        await Assert.That(defined.Success).IsFalse();
        var reasons = string.Join("\n", defined.Findings.Select(f => f.Message));
        await Assert.That(reasons).Contains("Binary route key", StringComparison.Ordinal)
            .Because(defined.Summary + "\n" + JsonSerializer.Serialize(defined.Findings));
    }
}
