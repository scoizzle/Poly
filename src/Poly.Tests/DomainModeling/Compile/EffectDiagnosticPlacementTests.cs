using Poly.Compilation;
using Poly.Extensions.Product;

namespace Poly.Tests.DomainModeling.Compile;

/// <summary>
/// #1229: an effect-level analysis diagnostic inside a multi-line action is placed at the effect's own
/// node location (the statement line), not at the action header from the outline fallback.
/// </summary>
public class EffectDiagnosticPlacementTests {
    private const string MultiLineAction = """
        domain T
        A: entity {
          N: Number default(0)
          Go: action {
            assign N to 1
            assign N to "hello"
          }
        }
        """;

    private const string RangeAction = """
        domain T
        A: entity {
          Score: Number range(0, 10) default(0)
          Bump: action {
            assign Score to Score + 1
          }
        }
        """;

    private static CompileResult Compile(string text) =>
        new PolyCompiler(ProductCatalog.Catalog, new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(text, "effects.poly");

    private static int LineOf(string text, string needle) =>
        Array.FindIndex(text.Split('\n'), line => line.Contains(needle, StringComparison.Ordinal)) + 1;

    private static int ColumnOf(string text, string needle)
    {
        var line = text.Split('\n').Single(l => l.Contains(needle, StringComparison.Ordinal));
        return line.IndexOf(needle, StringComparison.Ordinal) + 1;
    }

    [Test]
    public async Task MismatchedAssign_InMultiLineAction_IsPlacedOnTheLaterStatement() {
        var result = Compile(MultiLineAction);

        var error = result.Diagnostics.Single(d => d.Code == "DMSEM003");
        await Assert.That(error.Placed).IsTrue();
        await Assert.That(error.Path).IsEqualTo("T/A/Go");
        await Assert.That(error.Line).IsEqualTo(LineOf(MultiLineAction, "assign N to \"hello\""));
        await Assert.That(error.Column).IsEqualTo(ColumnOf(MultiLineAction, "assign N to \"hello\""));
        await Assert.That(error.Line).IsNotEqualTo(LineOf(MultiLineAction, "Go: action"));
    }

    [Test]
    public async Task RangeOverflow_InMultiLineAction_IsPlacedOnTheLaterStatement() {
        var result = Compile(RangeAction);

        var warning = result.Diagnostics.Single(d => d.Code == "DMEFF008");
        await Assert.That(warning.Placed).IsTrue();
        await Assert.That(warning.Path).IsEqualTo("T/A/Bump");
        await Assert.That(warning.Line).IsEqualTo(LineOf(RangeAction, "assign Score to Score + 1"));
        await Assert.That(warning.Column).IsEqualTo(ColumnOf(RangeAction, "assign Score to Score + 1"));
        await Assert.That(warning.Line).IsNotEqualTo(LineOf(RangeAction, "Bump: action"));
    }
}
