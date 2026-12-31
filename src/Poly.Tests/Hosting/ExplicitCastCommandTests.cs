using System.Text.Json.Nodes;

using Poly.Hosting;

namespace Poly.Tests.Hosting;

public class ExplicitCastCommandTests {
    private static string Directory() {
        var directory = HostingTestSupport.TempDir();
        File.WriteAllText(Path.Combine(directory, "a.cs"),
            "class C { long M(double d) => (long)d; double N(long x) => x; }");
        return directory;
    }

    private static (int Exit, JsonNode Json) Analyze(params string[] args) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(["analyze", Directory(), "--json", .. args], TextReader.Null, false, stdout, stderr);
        return (exit, JsonNode.Parse(stdout.ToString())!);
    }

    [Test]
    public async Task LossyFilter_ListsExplicitCastAsWarningAndImplicitAsInformation() {
        var (exit, json) = Analyze("--lossy");
        await Assert.That(exit).IsEqualTo(0);
        var findings = json["findings"]!.AsArray();
        await Assert.That(findings.Count).IsEqualTo(2);
        var explicitCast = findings.Single(static finding => (string)finding!["code"]! == "CNV0002")!;
        await Assert.That((string)explicitCast["severity"]!).IsEqualTo("warning");
        await Assert.That((string)explicitCast["category"]!).IsEqualTo("csharp.numeric.explicit");
        await Assert.That((bool)explicitCast["implicit"]!).IsFalse();
        var implicitConversion = findings.Single(static finding => (string)finding!["code"]! == "CNV0001")!;
        await Assert.That((string)implicitConversion["severity"]!).IsEqualTo("information");
        await Assert.That((bool)implicitConversion["implicit"]!).IsTrue();
    }

    [Test]
    public async Task SeverityAndImplicitOnlyFilters_SeparateTheTwoKinds() {
        var (warningExit, warningJson) = Analyze("--lossy", "--severity", "warning");
        await Assert.That(warningExit).IsEqualTo(0);
        var warningFindings = warningJson["findings"]!.AsArray();
        await Assert.That(warningFindings.Count).IsEqualTo(1);
        await Assert.That((string)warningFindings[0]!["code"]!).IsEqualTo("CNV0002");

        var (implicitExit, implicitJson) = Analyze("--lossy", "--implicit-only");
        await Assert.That(implicitExit).IsEqualTo(0);
        var implicitFindings = implicitJson["findings"]!.AsArray();
        await Assert.That(implicitFindings.Count).IsEqualTo(1);
        await Assert.That((string)implicitFindings[0]!["code"]!).IsEqualTo("CNV0001");
    }
}
