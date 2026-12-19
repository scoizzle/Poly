using System.Text;

using Poly.Tests.Hosting;

using Poly.Hosting;

namespace Poly.Tests.Integration;

/// <summary><c>poly check &lt;file&gt;</c> through <see cref="PolyApp.Run"/> over a real file: a too-deep expression
/// is a positioned DSL0001 (not an abort), and a leading UTF-8 BOM changes nothing but the file path.</summary>
public class PolyCheckFileTests {
    /// <summary>Length of a <c>not not ... Flag is true</c> chain. Before G-09 this aborted with exit 134 ("Stack overflow." in
    /// Poly.Grammar.Matcher) at 2000 and above; the expression driver's depth limit reports it as a positioned DSL0001 instead.</summary>
    private const int OverflowDepth = 20_000;

    /// <summary>A document whose one positioned error names the file, so the BOM comparison is not vacuous:
    /// <c>uses nope</c> is a single error, the same one <c>DslBomTests</c> checks in-process.</summary>
    private const string BomDocument = "domain B\nuses nope\nA: entity { N: Text }\n";

    private static (int Exit, string Out, string Err) Check(string path) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(["check", path], new StringReader(""), false, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    [Test]
    public async Task Check_DeepNotChain_ReportsPositionedParseError() {
        var dir = HostingTestSupport.TempDir();
        try {
            var path = Path.Combine(dir, "deep.poly");
            File.WriteAllText(path, "domain Deep\n\nA: entity {\n  Flag: Boolean\n  Ok: policy { " + string.Concat(Enumerable.Repeat("not ", OverflowDepth)) + "Flag is true }\n}\n");

            var (exit, stdout, _) = Check(path);

            await Assert.That(exit).IsEqualTo(1);
            await Assert.That(stdout).Contains(": error DSL0001: ");
            // The depth error sits on the 257th `not`: the policy line starts "  Ok: policy { " (first `not` at column 16),
            // and each "not " is four columns, so 16 + 4 * 256. G-09's matcher budget reported column 16 (the first `not`).
            await Assert.That(stdout).Contains(":5:1040: error DSL0001: ");
        }
        finally {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>G-02: a file whose first three bytes are a real UTF-8 BOM (EF BB BF) and the same document without
    /// them report the same thing, exit and all, with only the file path differing.</summary>
    [Test]
    public async Task Check_LeadingBomFile_MatchesNoBomFile() {
        var dir = HostingTestSupport.TempDir();
        try {
            var plain = Path.Combine(dir, "plain.poly");
            var bom = Path.Combine(dir, "bom.poly");
            File.WriteAllBytes(plain, Encoding.UTF8.GetBytes(BomDocument));
            File.WriteAllBytes(bom, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(BomDocument)]);

            var noBom = Check(plain);
            var withBom = Check(bom);

            await Assert.That(noBom.Out).Contains(plain);
            await Assert.That(noBom.Exit).IsNotEqualTo(0);
            await Assert.That(withBom.Exit).IsEqualTo(noBom.Exit);
            await Assert.That(RelativeTo(withBom.Out, bom)).IsEqualTo(RelativeTo(noBom.Out, plain));
            await Assert.That(withBom.Err).IsEqualTo(noBom.Err);
        }
        finally {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string RelativeTo(string report, string path) => report.Replace(path, "<file>", StringComparison.Ordinal);
}