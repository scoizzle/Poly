using Poly.Extensions.Dsl;
using Poly.Grammar;

namespace Poly.Tests.DomainModeling.Language;

/// <summary>
/// #638: functions ship at top level in the noun-first form
/// (<c>F: function (x: Number) -> Number = x</c>). The retired leading-keyword form is a
/// positioned parse error with the supported form as its fix-it.
/// </summary>
public sealed class FunctionDeclarationPositionTests {
    [Test]
    public async Task CanonicalFunctionHead_Parses() {
        var changes = new PolyDslParser("domain T\nF: function (x: Number) -> Number = x").Parse();

        await Assert.That(changes).IsNotEmpty();
    }

    [Test]
    public async Task LegacyFunctionHead_IsRefusedWithTheTopLevelForm() {
        var ex = Assert.Throws<GrammarException>(
            () => new PolyDslParser("domain T\nfunction F(x: Number): Number = x").Parse());

        await Assert.That(ex!.Line).IsEqualTo(2);
        await Assert.That(ex.Column).IsEqualTo(1);
        await Assert.That(ex.Detail).Contains("F: function (x: Number) -> Number = x");
    }
}
