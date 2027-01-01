using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>Directory-as-workspace compilation through the built <c>poly</c> host: sibling uses resolve in one workspace.</summary>
[ParallelLimiter<ChildProcessTestLimit>]
public class PolyWorkspaceProcessTests {
    private const string Billing = """
        domain Billing

        ChargeRequest: public value {
          Amount: Number
        }

        Ledger: public entity key(Id) {
          Id: Text
          Charge: public action (request: ChargeRequest) {
          }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses billing

        Meter: entity {
          Id: Text
          ledger: Ledger optional
          Charge: action (request: ChargeRequest) {
            invoke ledger.Charge(request: request)
          }
        }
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
        // Mcp has no local scaffolding types, so the empty Poly.Types.cs is not emitted (#1582).
        await Assert.That(File.Exists(Path.Combine(output, "Mcp", "Poly.Types.cs"))).IsFalse();
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(output, "Mcp", "GlobalUsings.cs")))
            .Contains("ChargeRequest = global::Poly.Generated.Billing.ChargeRequest");
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(output, "Contracts", "Billing.cs")))
            .Contains("public readonly record struct ChargeRequest");
    }

    [Test]
    public async Task Build_DirectoryWorkspace_ImportedPublicEnumAndReference_BuildsCleanly() {
        const string billing = """
            domain Billing

            Meter: public enum { Documents, Writes }

            UsageCharge: public value {
              Meter: Meter
              Quantity: Number
            }

            Entitlement: public entity key(Id) {
              Id: Text
              Limit: Number
              View: public action (request: UsageCharge) {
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
              entitlement: Entitlement optional
              Meter: Meter
              Last: Meter default(Documents)
              View: action (request: UsageCharge) {
                invoke entitlement.View(request: request)
              }
              Ask: action (query: EntitlementQuery) { }
            }
            """;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "billing.poly"), billing);
        await File.WriteAllTextAsync(Path.Combine(directory, "mcp.poly"), mcp);
        var output = Path.Combine(directory, "out");

        var build = await Poly("build", directory, "--out", output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        await EmittedProjectTests.SdkBuild(Path.Combine(output, "Mcp"));
        var types = await File.ReadAllTextAsync(Path.Combine(output, "Mcp", "Poly.Types.cs"));
        await Assert.That(types).DoesNotContain("public enum Meter");
        await Assert.That(types).DoesNotContain("public record EntitlementRef");
        var aliases = await File.ReadAllTextAsync(Path.Combine(output, "Mcp", "GlobalUsings.cs"));
        await Assert.That(aliases).Contains("Meter = global::Poly.Generated.Billing.Meter");
        await Assert.That(aliases).Contains("EntitlementRef = global::Poly.Generated.Billing.EntitlementRef");
        var contract = await File.ReadAllTextAsync(Path.Combine(output, "Contracts", "Billing.cs"));
        await Assert.That(contract).Contains("public enum Meter");
        await Assert.That(contract).Contains("public readonly record struct EntitlementRef");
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

    [Test]
    public async Task Build_DirectoryWorkspace_PropertyNamesShadowingTypes_BuildsCleanly() {
        const string authoring = """
            domain Authoring

            ActorKind: public enum { Human, Agent, Service }

            ReferenceTransition: public entity key(Id) {
              Id: Text
              actorKind: ActorKind default(Human)
              IsHuman: policy { actorKind is Human }
              Assign: action { assign actorKind to Agent }
            }

            Document: public entity key(Id) {
              Id: Text
              revision: Number default(0)
              revisions: many Revision
              AddRevision: action -> Revision {
                create in revisions { Number: 1 }
              }
            }

            Revision: public entity {
              Number: Number
              owner: Document
            }
            """;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "authoring.poly"), authoring);
        var output = Path.Combine(directory, "out");

        var check = await Poly("check", directory, "--warn-as-error");
        await Assert.That(check.ExitCode).IsEqualTo(0).Because(check.Stdout + check.Stderr);
        var build = await Poly("build", directory, "--out", output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        var transition = await File.ReadAllTextAsync(Path.Combine(output, "Authoring", "ReferenceTransition.cs"));
        await Assert.That(transition).Contains("ActorKind.Human");
        await Assert.That(transition).Contains("ActorKind.Agent");
        var document = await File.ReadAllTextAsync(Path.Combine(output, "Authoring", "Document.cs"));
        await Assert.That(document).Contains("Authoring.Revision.Create(");

        await EmittedProjectTests.SdkBuild(output);
    }

    [Test]
    public async Task Build_DirectoryWorkspace_LowercaseOwnerDecimalTypes_BuildsCleanly() {
        const string billing = """
            domain billing
            Money: public value {
              Amount: Decimal
              At: Date
              Ref: Uuid
            }
            Ledger: public entity key(Id) {
              Id: Text
              Charge: public action (request: Money) { }
            }
            """;
        const string mcp = """
            domain mcp
            uses billing
            Wallet: entity {
              Id: Text
              ledger: Ledger optional
              Last: Text default("")
              Check: action (request: Money) {
                assign Last to "ok"
                invoke ledger.Charge(request: request)
              }
            }
            """;
        var directory = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(directory, "billing.poly"), billing);
        await File.WriteAllTextAsync(Path.Combine(directory, "mcp.poly"), mcp);
        var output = Path.Combine(directory, "out");
        var build = await Poly("build", directory, "--out", output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);

        await EmittedProjectTests.SdkBuild(output);
    }
}
