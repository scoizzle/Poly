using System.Globalization;

using SupportKeyCodec = Poly.Runtime.KeyCodec;

namespace Poly.Tests.Runtime.Support;

/// <summary>
/// Ports the KeyCodec contract onto the two-sided harness and adds a table that also agrees
/// with the CLR <see cref="SupportKeyCodec"/> implementation clause by clause.
/// </summary>
public class KeyCodecSupportTests {
    public static IEnumerable<(string Label, object?[] Parts)> PartTable() {
        yield return ("empty", []);
        yield return ("null", [null]);
        yield return ("null-text", ["null"]);
        yield return ("empty-text", [""]);
        yield return ("pair", ["a", "b"]);
        yield return ("reversed", ["b", "a"]);
        yield return ("unit-separator-a", ["a\u001fb", "c"]);
        yield return ("unit-separator-b", ["a", "b\u001fc"]);
        yield return ("decimal", [1.5m]);
        yield return ("german-text", ["1,5"]);
        yield return ("bool-true", [true]);
        yield return ("bool-false", [false]);
        yield return ("char", ['x']);
        yield return ("int", [42]);
        yield return ("mixed", [1.5m, null, true, 'q', "s"]);
    }

    [Test]
    public async Task Canonical_ArrayForm_AgreesAcrossSidesAndClr() {
        foreach (var (label, parts) in PartTable()) {
            var run = SupportSides.Start();
            var expected = SupportKeyCodec.Canonical(parts);

            var printed = run.A.Canonical(parts);
            var vm = run.B.Canonical(parts);

            await Assert.That(printed.Threw).IsFalse().Because(label + ": " + (printed.Message ?? ""));
            await Assert.That(printed.Value).IsEqualTo(expected).Because(label);
            await Assert.That(vm.Threw).IsFalse().Because(label + ": " + (vm.Message ?? ""));
            await Assert.That(vm.Value).IsEqualTo(expected).Because(label);
        }
    }

    [Test]
    public async Task Canonical_IsInjectiveForSeparatorsInMembers() {
        var run = SupportSides.Start();
        var a = run.A.Canonical(["a\u001fb", "c"]).Value;
        var a2 = run.B.Canonical(["a\u001fb", "c"]).Value;
        var b = run.A.Canonical(["a", "b\u001fc"]).Value;
        var b2 = run.B.Canonical(["a", "b\u001fc"]).Value;

        await Assert.That(a).IsNotEqualTo(b);
        await Assert.That(a2).IsNotEqualTo(b2);
        await Assert.That(a).IsEqualTo(a2);
        await Assert.That(b).IsEqualTo(b2);
        await Assert.That(run.A.Canonical([null]).Value).IsNotEqualTo(run.A.Canonical(["null"]).Value);
        await Assert.That(run.B.Canonical([null]).Value).IsNotEqualTo(run.B.Canonical(["null"]).Value);
        await Assert.That(run.A.Canonical([""]).Value).IsNotEqualTo(run.A.Canonical([]).Value);
        await Assert.That(run.B.Canonical([""]).Value).IsNotEqualTo(run.B.Canonical([]).Value);
    }

    [Test]
    public async Task Canonical_FormatsUnderInvariantCulture() {
        var previous = CultureInfo.CurrentCulture;
        try {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var run = SupportSides.Start();
            var printed = run.A.Canonical([1.5m]);
            var vm = run.B.Canonical([1.5m]);
            var german = run.A.Canonical(["1,5"]);

            await Assert.That(printed.Value).IsEqualTo("3:1.5");
            await Assert.That(vm.Value).IsEqualTo("3:1.5");
            await Assert.That(german.Value).IsEqualTo("3:1,5");
            await Assert.That(printed.Value).IsNotEqualTo(german.Value);
        }
        finally {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Test]
    public async Task Canonical_StringOverload_AgreesWithArrayForm() {
        var run = SupportSides.Start();
        var tripleA = run.A.Canonical("Patron", "Email", "a@b.c");
        var tripleB = run.B.Canonical("Patron", "Email", "a@b.c");
        var arrayA = run.A.Canonical(["Patron", "Email", "a@b.c"]);
        var arrayB = run.B.Canonical(["Patron", "Email", "a@b.c"]);
        var clr = SupportKeyCodec.Canonical("Patron", "Email", "a@b.c");

        await Assert.That(tripleA.Value).IsEqualTo(clr);
        await Assert.That(tripleB.Value).IsEqualTo(clr);
        await Assert.That(arrayA.Value).IsEqualTo(clr);
        await Assert.That(arrayB.Value).IsEqualTo(clr);
    }

    [Test]
    public async Task Canonical_NullArray_ThrowsArgumentNullException() {
        var run = SupportSides.Start();
        var printed = run.A.Canonical(null!);
        var vm = run.B.Canonical(null!);

        await Assert.That(printed.ExceptionType).IsEqualTo("ArgumentNullException");
        await Assert.That(printed.ParamName).IsEqualTo("parts");
        await Assert.That(vm.ExceptionType).IsEqualTo("ArgumentNullException");
        await Assert.That(vm.ParamName).IsEqualTo("parts");
    }

    [Test]
    public async Task Canonical_RejectsUnsupportedTypes() {
        var run = SupportSides.Start();
        var printed = run.A.Canonical([new object()]);
        var vm = run.B.Canonical([new object()]);

        await Assert.That(printed.ExceptionType).IsEqualTo("ArgumentException");
        await Assert.That(printed.ParamName).IsEqualTo("part");
        await Assert.That(vm.ExceptionType).IsEqualTo("ArgumentException");
        await Assert.That(vm.ParamName).IsEqualTo("part");
        await Assert.That(printed.Message).Contains("System.Object");
        await Assert.That(vm.Message).Contains("System.Object");
    }
}
