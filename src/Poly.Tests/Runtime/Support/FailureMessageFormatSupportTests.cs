using System.Globalization;

namespace Poly.Tests.Runtime.Support;

/// <summary>
/// #1982: <c>Poly.Runtime.FailureMessageFormat</c> is one Syntax body that the VM runs and every generated app
/// prints. Both sides substitute placeholders by name and culture, honour <c>{{</c>/<c>}}</c>, and return null
/// (the caller's cue to fall through) for a malformed template, a missing value or an unknown format.
/// </summary>
public sealed class FailureMessageFormatSupportTests {
    private static readonly (string, object?)[] Amount = [("amount", 1234.5m), ("Code", "A-1")];

    [Test]
    public async Task Format_SubstitutesByNameAndCulture_OnBothSides() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var en = side.FormatMessage("Order {Code}: {amount:number(2)} {{x}}", Amount, "en-US");
            var fr = side.FormatMessage("{amount:number(2)}", Amount, "fr-FR");
            await Assert.That(en.Threw).IsFalse().Because(side.Name + ": " + en.Exception);
            await Assert.That(en.Value).IsEqualTo("Order A-1: 1,234.50 {x}").Because(side.Name);
            await Assert.That(fr.Value).IsEqualTo(1234.5m.ToString("N2", CultureInfo.GetCultureInfo("fr-FR"))).Because(side.Name);
        }
    }

    [Test]
    public async Task Format_PlainAndNullValues_OnBothSides() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            var text = side.FormatMessage("{ Code } / {missing.value}", [("Code", "A-1"), ("missing.value", null)], "en-US");
            await Assert.That(text.Threw).IsFalse().Because(side.Name + ": " + text.Message);
            await Assert.That(text.Value).IsEqualTo("A-1 / ").Because(side.Name);
        }
    }

    [Test]
    public async Task Format_UnrenderableTemplate_ReturnsNull_OnBothSides() {
        var run = SupportSides.Start();
        foreach (var side in new[] { run.A, run.B }) {
            foreach (var template in new[] { "open {amount", "stray }", "{nope}", "{amount:money}" }) {
                var text = side.FormatMessage(template, Amount, "en-US");
                await Assert.That(text.Threw).IsFalse().Because(side.Name + " " + template + ": " + text.Message);
                await Assert.That(text.Value).IsNull().Because(side.Name + " " + template);
            }
        }
    }
}
