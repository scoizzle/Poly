using System.Text;

using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// The project <c>poly build</c> writes, built by the SDK exactly as written. The output sits under a parent
/// that turns central package management, implicit usings and warnings-as-errors on, so a project that leans on
/// its surroundings fails here.
/// </summary>
// Runs SDK builds and boots a child: one of the width-limited child-process classes.
[ParallelLimiter<ChildProcessTestLimit>]
public class EmittedProjectTests {
    private const string Entities = """

        Customer: public entity {
          Code: Text length(1, 20) unique
          Name: Text length(1, 20)
        }

        Tag: public entity {
          Label: Text length(1, 20)
        }
        """;

    /// <summary>A directory whose build files are the ones a central-package-management repository has.</summary>
    private static string ParentDirectory() {
        var dir = HostingTestSupport.TempDir();
        File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <ImplicitUsings>enable</ImplicitUsings>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.CodeAnalysis.PublicApiAnalyzers" PrivateAssets="all" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(dir, "Directory.Packages.props"), """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Microsoft.CodeAnalysis.PublicApiAnalyzers" Version="0.0.1" />
              </ItemGroup>
            </Project>
            """);
        return dir;
    }

    /// <summary>Runs <c>poly build</c> and returns the domain's own directory.</summary>
    private static async Task<string> PolyBuild(string dir, string domain, string poly) {
        var path = Path.Combine(dir, "model.poly");
        await File.WriteAllTextAsync(path, poly);
        var result = await PolyProcess.BuildAsync(path, Path.Combine(dir, "out"));
        await Assert.That(result.ExitCode).IsEqualTo(0).Because(result.Stdout + result.Stderr);
        return Path.Combine(dir, "out", domain);
    }

    /// <summary>Builds the directory as a user would, naming no project file, and expects no warning.</summary>
    internal static async Task SdkBuild(string directory) {
        var result = await PolyProcess.RunAsync(new ChildSpec("build",
            [directory, "-warnaserror", .. PolyProcess.IsolatedBuildSwitches]) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });
        await Assert.That(result.ExitCode).IsEqualTo(0).Because(result.Stdout + result.Stderr);
    }

    [Test]
    [Category("OracleFull")]
    [Timeout(480_000)]
    public async Task HttpSqliteHost_UnderACentrallyManagedParent_BuildsAndServes(CancellationToken cancellationToken) {
        _ = cancellationToken;
        var output = await PolyBuild(ParentDirectory(), "Shop", "domain Shop\nuses sqlite\nuses http\n" + Entities);
        await SdkBuild(output);

        var dll = Path.Combine(output, "bin", "Debug", "net11.0", "Shop.dll");
        await using var oracle = await PackOracle.BootAppAsync(new CompiledApp(Path.GetDirectoryName(dll)!, dll, "Shop", "sdk"));
        using var body = new StringContent("""{"Code":"ACME","Name":"Acme"}""", Encoding.UTF8, "application/json");
        using var created = await oracle.Client.PostAsync("/api/customers", body);
        await Assert.That((int)created.StatusCode).IsEqualTo(201);
        using var read = await oracle.Client.GetAsync("/api/customers/ACME");
        await Assert.That((int)read.StatusCode).IsEqualTo(200);
        await Assert.That(await read.Content.ReadAsStringAsync()).Contains("Acme");
    }

    [Test]
    [Category("OracleFull")]
    [Timeout(600_000)]
    public async Task RenamedEntity_RebuiltInPlace_CompilesBesideAHandWrittenFile(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string model = "domain Shop\nuses sqlite\nuses http\n" + Entities;
        var dir = ParentDirectory();
        var output = await PolyBuild(dir, "Shop", model);
        var handWritten = Path.Combine(output, "HandWritten.cs");
        await File.WriteAllTextAsync(handWritten, "internal static class HandWritten { }\n");
        await SdkBuild(output);
        await Assert.That(File.Exists(Path.Combine(output, "Tag.cs"))).IsTrue();

        await PolyBuild(dir, "Shop", model.Replace("Tag: public entity", "Badge: public entity"));
        await SdkBuild(output);

        await Assert.That(File.Exists(Path.Combine(output, "Tag.cs"))).IsFalse();
        await Assert.That(File.Exists(Path.Combine(output, "Badge.cs"))).IsTrue();
        await Assert.That(await File.ReadAllTextAsync(handWritten)).IsEqualTo("internal static class HandWritten { }\n");
    }

    [Test]
    [Category("OracleFull")]
    [Timeout(480_000)]
    [Arguments("")]
    [Arguments("uses temporal\n")]
    [Arguments("uses sqlserver\n")]
    [Arguments("uses sqlserver\nuses http\n")]
    [Arguments("uses persistence\nuses http\n")]
    public async Task EveryProjectShape_Builds(string uses, CancellationToken cancellationToken) {
        _ = cancellationToken;
        // `unique` needs a store, so the storage-free shape is written without it.
        var entities = uses.Contains("temporal") ? Entities.Replace(" unique", "") : Entities;
        await SdkBuild(await PolyBuild(ParentDirectory(), "Shop", "domain Shop\n" + uses + entities));
    }
}
