using Poly.Extensions.CSharp;
using Poly.Hosting;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1519: a common action name such as <c>Record</c> must not collide with a storage-port call in
/// the generated <c>__BodyOfCreate</c>. The threading pass resolves the receiver's declared type
/// from the method signature, so <c>db.Record(...)</c> is not mistaken for the entity action.
/// </summary>
public class RecordActionCollisionTests {
    private const string Dsl = """
        domain Test
        Log: entity key(Id) {
          Id: Text unique prefixed("log_")
          entries: many Entry
          Record: action (label: Text) -> Entry
            require Length(label) > 0
          {
            create in entries { label: label }
          }
        }
        Entry: entity key(Id) {
          Id: Text unique prefixed("ent_")
          label: Text
          log: Log
        }
        """;

    private static (int Exit, string Out, string Err) Run(string[] args, string? stdin = null) {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(args, stdin is null ? TextReader.Null : new StringReader(stdin), stdin is not null, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    [Test]
    public async Task ActionNamedRecord_CheckDeadAndBuildSucceed_AndPrintedCSharpCompilesClean() {
        var check = Run(["check"], Dsl);
        await Assert.That(check.Exit).IsEqualTo(0).Because(check.Out + check.Err);

        var dead = Run(["dead"], Dsl);
        await Assert.That(dead.Exit).IsEqualTo(0).Because(dead.Out + dead.Err);
        await Assert.That(dead.Out).Contains("0 issue(s)");

        var dir = HostingTestSupport.TempDir();
        var source = Path.Combine(dir, "model.poly");
        await File.WriteAllTextAsync(source, Dsl);
        var build = Run(["build", source, "--out", Path.Combine(dir, "out")]);
        await Assert.That(build.Exit).IsEqualTo(0).Because(build.Out + build.Err);
        var output = Path.Combine(dir, "out", "Test");
        var files = Directory.EnumerateFiles(output, "*.cs")
            .Select(path => (Path.GetFileName(path), File.ReadAllText(path)))
            .ToList();
        await Assert.That(files.Count).IsGreaterThan(0);
        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors("RecordActionCollision", files);
        await Assert.That(string.Join("\n", diagnostics.Select(d => d.ToString()))).IsEqualTo("");
    }

    [Test]
    public async Task ActionNamedRecord_SimulateAndPrintedCSharpAgree() {
        var (simulate, printed) = ParityScenario.FromDsl(Dsl, "RecordActionCollisionParity").Run(side => {
            var log = side.Create("Log");
            side.Invoke("Record", ("label", "first"));
            side.UseLinked("entries", 0);
            side.Use(log);
            side.Invoke("Record", ("label", "second"));
            side.Invoke("Record", ("label", ""));
        });
        var differences = ParityScenario.Differences(simulate, printed)
            .Where(d => !d.Contains("'Id' differs", StringComparison.Ordinal))
            .ToList();
        await Assert.That(differences).IsEmpty();
        var outcomes = simulate;

        await Assert.That(outcomes[0].Success).IsTrue();
        await Assert.That(outcomes[1].Success).IsTrue()
            .Because($"{outcomes[1].ExceptionType} {outcomes[1].Message}");
        await Assert.That(outcomes[2].State["label"]).IsEqualTo("first");
        await Assert.That(outcomes[4].Success).IsTrue();
        await Assert.That(outcomes[5].Success).IsFalse();
        await Assert.That(outcomes[5].FailureKind).IsEqualTo("Policy");
    }

    [Test]
    [Arguments("Record")]
    [Arguments("Get")]
    [Arguments("Set")]
    public async Task CommonActionNames_WithManyNavigation_CheckAndSimulate(string actionName) {
        var dsl = Dsl.Replace("Record: action", $"{actionName}: action", StringComparison.Ordinal);
        var gate = GateParity.Check(dsl,
            SimStep.Create("Log", alias: "log"),
            SimStep.Invoke("log", actionName, """{"label":"ok"}"""));
        await Assert.That(gate.Holds).IsTrue().Because(gate.ToString());
    }
}
