using Poly.IntegrationTests.TestHelpers;
using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// Generated HTTP host surfaces compiled and exercised as a consumer uses them: duplicate
/// DTO names across domain hosts live in each domain's namespace and compile together, and
/// workspace integration adapters reject a missing required cross-domain port at composition.
/// </summary>
[NotInParallel("ChildProcessSlots")]
public sealed class HttpHostPortAndDtoIntegrationTests {
    private static async Task<string> BuildWorkspace(string directory, params (string File, string Text)[] documents) {
        foreach (var (file, text) in documents)
            await File.WriteAllTextAsync(Path.Combine(directory, file), text);
        var output = Path.Combine(directory, "out");
        var build = await PolyProcess.BuildAsync(directory, output);
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(build.Stdout + build.Stderr);
        var solutionBuild = await PolyProcess.RunAsync(new ChildSpec("build",
            [Path.Combine(output, "PolyWorkspace.slnx"), "-warnaserror", "-nodeReuse:false", "-p:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        var log = solutionBuild.Stdout + solutionBuild.Stderr;
        await Assert.That(solutionBuild.ExitCode).IsEqualTo(0).Because(log);
        await Assert.That(log.Contains(": warning ", StringComparison.OrdinalIgnoreCase)).IsFalse().Because(log);
        return output;
    }

    [Test]
    [Timeout(600_000)]
    public async Task TwoGeneratedHttpHosts_WithSameDtoNames_CompileTogether(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string alpha = """
            domain Alpha
            uses sqlite
            uses http

            Tenant: public entity {
              Name: Text
              Note: Text
            }
            """;
        const string beta = """
            domain Beta
            uses sqlite
            uses http

            Tenant: public entity {
              Name: Text
              Note: Text
            }
            """;
        var directory = HostingTestSupport.TempDir();
        var output = await BuildWorkspace(directory, ("alpha.poly", alpha), ("beta.poly", beta));

        var harness = Path.Combine(directory, "Harness");
        Directory.CreateDirectory(harness);
        var harnessProject = Path.Combine(harness, "Harness.csproj");
        await File.WriteAllTextAsync(harnessProject, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>disable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../out/Alpha/Alpha.csproj" />
                <ProjectReference Include="../out/Beta/Beta.csproj" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), """
            using System;

            internal static class Program {
                private static int Main() {
                    var alpha = new Alpha.TenantDto();
                    var beta = new Beta.TenantDto();
                    return alpha.GetType() == beta.GetType() ? 1 : 0;
                }
            }
            """);
        var build = await PolyProcess.RunAsync(new ChildSpec("build",
            [harnessProject, "-warnaserror", "-nodeReuse:false", "-p:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        var buildLog = build.Stdout + build.Stderr;
        await Assert.That(build.ExitCode).IsEqualTo(0).Because(buildLog);
        await Assert.That(buildLog.Contains(": warning ", StringComparison.OrdinalIgnoreCase)).IsFalse().Because(buildLog);
        var run = await PolyProcess.RunAsync(new ChildSpec("run",
            ["--project", harnessProject, "-nodeReuse:false", "--property:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
        _ = output;
    }

    [Test]
    [Timeout(600_000)]
    public async Task WorkspaceAccessAdapter_MissingRequiredCrossDomainPort_ThrowsAtComposition(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string ledger = """
            domain Ledger
            uses sqlite

            Account: internal entity key(Id) {
              Id: Text
              Total: Number default(0)
              Add: internal action { assign Total to Total + 1 }
            }
            """;
        const string billing = """
            domain Billing
            uses sqlite
            uses ledger

            Entitlement: internal entity key(Id) {
              Id: Text
              account: Account optional
              Bump: internal action { invoke account.Add }
            }
            """;
        const string mcp = """
            domain Mcp
            uses sqlite
            uses http
            uses billing

            Quota: public entity {
              Id: Text
              entitlement: Entitlement optional
              Mutate: public action { invoke entitlement.Bump }
            }
            """;
        var directory = HostingTestSupport.TempDir();
        await BuildWorkspace(directory,
            ("ledger.poly", ledger), ("billing.poly", billing), ("mcp.poly", mcp));

        var harness = Path.Combine(directory, "Harness");
        Directory.CreateDirectory(harness);
        var harnessProject = Path.Combine(harness, "Harness.csproj");
        await File.WriteAllTextAsync(harnessProject, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>disable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../out/Host/Host.csproj" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(harness, "Program.cs"), """
            using System;
            using Poly.Generated.Host;
            using Poly.Generated.Ledger;

            internal static class Program {
                private static int Main() {
                    Func<Billing.BillingDbContext> dbContextFactory = () => null!;
                    try {
                        _ = new BillingEntitlementAccessAdapter(dbContextFactory, (ILedgerAccountAccess)null!);
                        return 1;
                    }
                    catch (ArgumentNullException ex) when (ex.ParamName == "ledgerAccountAccess") {
                        return 0;
                    }
                }
            }
            """);
        var run = await PolyProcess.RunAsync(new ChildSpec("run",
            ["--project", harnessProject, "-nodeReuse:false", "--property:UseSharedCompilation=false"]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(run.ExitCode).IsEqualTo(0).Because(run.Stdout + run.Stderr);
    }
}
