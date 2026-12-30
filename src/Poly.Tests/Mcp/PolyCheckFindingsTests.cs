using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Logging.Abstractions;

using Poly.Mcp.Surface;

namespace Poly.Tests.Mcp;

/// <summary>
/// #506: <c>poly_check</c> reports <c>hintCount</c> but never lists the hints, and a whole-model
/// finding carries no line/column although the same finding from <c>poly_define</c> is placed.
/// The document's own outline places both, so the two tools name the same source line.
/// </summary>
public class PolyCheckFindingsTests {
    /// <summary>A collection nothing writes: DMREL002, a warning with an element path.</summary>
    private const string Unwritten = """
        domain Shop
        Order: entity {
          Total: Number
          lines: many Line
          HasLines: policy { count lines > 0 }
          Get: action require HasLines { }
        }
        Line: entity { Value: Number }
        """;

    /// <summary>An entity with no stages or policies, which the analyzer answers with hints.</summary>
    private const string Suggestions = """
        domain P
        A: entity { Q: Number range(0, 10) }
        """;

    private static PolySurfaceTools Surface() =>
        new(McpTestTools.Store, NullLogger<PolySurfaceTools>.Instance);

    private static string Define(PolySurfaceTools surface, string name, string source) {
        var workspace = McpTestTools.Store.Create(name).SessionId;
        var defined = surface.Define(workspace, poly: source);
        if (!defined.Ok)
            throw new InvalidOperationException(string.Join("; ", defined.Findings.Select(f => f.Message)));
        return workspace;
    }

    private static JsonNode Data(PolyResponse response) => JsonSerializer.SerializeToNode(response.Data)!;

    [Test]
    public async Task Check_PlacesAWholeModelFinding_WhereDefinePlacesIt() {
        var surface = Surface();
        var workspace = McpTestTools.Store.Create("Positions").SessionId;

        // A dry run is the define half that lists the findings; apply lists only the counts.
        var dry = surface.Define(workspace, poly: Unwritten, apply: false);
        var fromDefine = dry.Findings.FirstOrDefault(f => f.Code == "DMREL002")
            ?? throw new InvalidOperationException("dry-run codes: " + string.Join(",", dry.Findings.Select(f => f.Code)));
        await Assert.That(fromDefine.Line).IsNotNull().Because("poly_define places the finding");

        var defined = surface.Define(workspace, poly: Unwritten);
        await Assert.That(defined.Ok).IsTrue();

        var response = surface.Check(workspace);
        var fromCheck = response.Findings.Single(f => f.Code == "DMREL002");

        await Assert.That(fromCheck.Line).IsEqualTo(fromDefine.Line);
        await Assert.That(fromCheck.Column).IsEqualTo(fromDefine.Column);
    }

    [Test]
    public async Task Check_ListsTheHints_ItsSummaryCounts() {
        var surface = Surface();
        var workspace = Define(surface, "Hints", Suggestions);

        var data = Data(surface.Check(workspace));
        var hintCount = data["hintCount"]!.GetValue<int>();
        await Assert.That(hintCount).IsGreaterThan(0);

        var hints = data["hints"]!.AsArray();
        await Assert.That(hints.Count).IsEqualTo(hintCount);
        foreach (var hint in hints)
            await Assert.That(hint!["severity"]!.GetValue<string>()).IsEqualTo("Hint");
        await Assert.That(hints[0]!["message"]!.GetValue<string>()).IsNotEmpty();
    }

    /// <summary>
    /// A finding on an effect inside a member body is placed at that effect by poly_define. poly_check used to
    /// place it at the enclosing member instead, so an agent read two positions for one finding.
    /// </summary>
    [Test]
    public async Task Check_PlacesAnEffectFinding_WhereDefinePlacesIt() {
        const string source = """
            domain Shop
            Order: entity {
              Total: Number range(0, 100)
              Pay: action (amount: Number) {
                assign Total to amount
              }
            }
            """;
        var surface = Surface();
        var workspace = McpTestTools.Store.Create("EffectPositions").SessionId;
        var fromDefine = surface.Define(workspace, poly: source, apply: false).Findings.Single(f => f.Code == "DMCS003");
        await Assert.That((fromDefine.Line, fromDefine.Column)).IsEqualTo((5, 5));

        await Assert.That(surface.Define(workspace, poly: source).Ok).IsTrue();
        var fromCheck = surface.Check(workspace).Findings.Single(f => f.Code == "DMCS003");

        await Assert.That((fromCheck.Line, fromCheck.Column)).IsEqualTo((fromDefine.Line, fromDefine.Column));
        await Assert.That(fromCheck.Path).IsEqualTo(fromDefine.Path);
        await Assert.That(fromCheck.Message).IsEqualTo(fromDefine.Message);
    }
}