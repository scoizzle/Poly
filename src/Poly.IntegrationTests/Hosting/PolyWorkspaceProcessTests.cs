using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>Directory-as-workspace compilation through the built <c>poly</c> host: sibling uses resolve in one workspace.</summary>
[NotInParallel("ChildProcessSlots")]
public class PolyWorkspaceProcessTests {
    private const string Billing = """
        domain Billing

        public value ChargeRequest {
          Amount: Number
        }

        public entity Ledger {
          public action Charge (request: ChargeRequest) {
          }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses billing

        Meter: entity {
          Id: Text
          Charge: action (request: ChargeRequest) { }
        }

        Record: bind Billing Charge to Charge request
        """;

    private static Task<ProcessResult> Poly(params string[] args) =>
        PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, args));

    [Test]
    public async Task CheckAndBuild_DirectoryWorkspace_ResolveSiblingContract() {
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "billing.poly"), Billing);
        await File.WriteAllTextAsync(Path.Combine(directory, "mcp.poly"), Mcp);

        var check = await Poly("check", directory, "--warn-as-error");
        await Assert.That(check.ExitCode).IsEqualTo(0).Because(check.Stdout + check.Stderr);

        var output = Path.Combine(directory, "out");
        var build = await Poly("build", directory, "--out", output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);
        await Assert.That(File.Exists(Path.Combine(output, "Billing", "Ledger.cs"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(output, "Mcp", "Meter.cs"))).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(output, "Mcp", "Poly.Types.cs")))
            .Contains("ChargeRequest");
    }

    [Test]
    public async Task Build_DirectoryWorkspace_ImportedPublicEnumAndReference_BuildsCleanly() {
        const string billing = """
            domain Billing

            public enum Meter { Documents, Writes }

            public value UsageCharge {
              Meter: Meter
              Quantity: Number
            }

            public entity Entitlement key(Id) {
              Id: Text
              Limit: Number
              public action View (request: UsageCharge) {
              }
            }
            """;
        const string mcp = """
            domain Mcp
            uses billing

            EntitlementQuery: value {
              Entitlement: EntitlementRef
            }
            Quota: entity {
              Id: Text
              Meter: Meter
              Last: Meter default(Documents)
              View: action (request: UsageCharge) { }
              Ask: action (query: EntitlementQuery) { }
            }
            View: bind Billing View to View request
            """;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "billing.poly"), billing);
        await File.WriteAllTextAsync(Path.Combine(directory, "mcp.poly"), mcp);
        var output = Path.Combine(directory, "out");

        var build = await Poly("build", directory, "--out", output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        await EmittedProjectTests.SdkBuild(Path.Combine(output, "Mcp"));
        var types = await File.ReadAllTextAsync(Path.Combine(output, "Mcp", "Poly.Types.cs"));
        await Assert.That(types).Contains("public enum Meter");
        await Assert.That(types).Contains("public record EntitlementRef");
    }

    [Test]
    public async Task Check_DirectoryWorkspace_CycleAndUnknownUses_FailClosed() {
        var cycle = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(cycle, "a.poly"), "domain Alpha\nuses beta\n\nThing: entity { Name: Text }\n");
        await File.WriteAllTextAsync(Path.Combine(cycle, "b.poly"), "domain Beta\nuses alpha\n\nThing: entity { Name: Text }\n");
        var cycleRun = await Poly("check", cycle);
        await Assert.That(cycleRun.ExitCode).IsEqualTo(1);
        await Assert.That(cycleRun.Stdout).Contains("DSL0004");
        await Assert.That(cycleRun.Stdout).Contains("cycle");

        var unknown = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(unknown, "billing.poly"), "domain Billing\n\nThing: entity { Name: Text }\n");
        await File.WriteAllTextAsync(Path.Combine(unknown, "mcp.poly"), "domain Mcp\nuses nope\n\nThing: entity { Name: Text }\n");
        var unknownRun = await Poly("check", unknown);
        await Assert.That(unknownRun.ExitCode).IsEqualTo(1);
        await Assert.That(unknownRun.Stdout).Contains("DSL0002");
        await Assert.That(unknownRun.Stdout).Contains("billing");
        await Assert.That(unknownRun.Stdout).Contains("http");
    }
}
