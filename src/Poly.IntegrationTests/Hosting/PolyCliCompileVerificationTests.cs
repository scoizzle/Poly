using Poly.Tests.Hosting;

namespace Poly.IntegrationTests.Hosting;

/// <summary><c>poly build --verify-compile</c>: opt-in SDK compile check of generated C#.</summary>
[NotInParallel("ChildProcessSlots")]
public class PolyCliCompileVerificationTests {
    private static Task<ProcessResult> Poly(params string[] args) =>
        PolyProcess.RunAsync(new ChildSpec(PolyProcess.HostFiles("Poly").Dll, args) {
            Env = PolyProcess.Children.Env(null),
            Timeout = TimeSpan.FromMinutes(4),
        });

    [Test]
    public async Task Build_VerifyCompile_ReportsSuccessAndFailsOnBrokenGeneratedCSharp() {
        var dir = HostingTestSupport.TempDir();
        var path = Path.Combine(dir, "orders.poly");
        await File.WriteAllTextAsync(path, HostingTestSupport.Orders);

        var goodOut = Path.Combine(dir, "good");
        var good = await Poly("build", path, "--out", goodOut, "--verify-compile");
        await Assert.That(good.ExitCode).IsEqualTo(0).Because(good.Stdout + good.Stderr);
        await Assert.That(good.Stdout).Contains("compile verification passed for 1 generated project(s)");
        await Assert.That(good.Stdout).Contains("Orders/Orders.csproj");

        var badOut = Path.Combine(dir, "bad");
        Directory.CreateDirectory(Path.Combine(badOut, "Orders"));
        await File.WriteAllTextAsync(Path.Combine(badOut, "Orders", "Broken.cs"), "this is not valid c#\n");
        var bad = await Poly("build", path, "--out", badOut, "--verify-compile");
        await Assert.That(bad.ExitCode).IsEqualTo(1).Because(bad.Stdout + bad.Stderr);
        await Assert.That(bad.Stderr).Contains("compile verification failed");
        await Assert.That(bad.Stderr).Contains("error CS");
        await Assert.That(bad.Stdout).DoesNotContain("compile verification passed");
    }

    [Test]
    public async Task Build_VerifyCompile_DirectoryWorkspace_ReportsEveryGeneratedProject() {
        var dir = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir, "alpha.poly"),
            "domain Alpha\n\nAlphaThing: entity {\n  Name: Text\n}\n");
        await File.WriteAllTextAsync(Path.Combine(dir, "beta.poly"),
            "domain Beta\n\nBetaThing: entity {\n  Name: Text\n}\n");

        var result = await Poly("build", dir, "--out", Path.Combine(dir, "out"), "--verify-compile");

        await Assert.That(result.ExitCode).IsEqualTo(0).Because(result.Stdout + result.Stderr);
        await Assert.That(result.Stdout).Contains("compile verification passed for 5 generated project(s)");
        foreach (var project in new[] {
            "Alpha/Alpha.csproj", "Beta/Beta.csproj", "Contracts/Contracts.csproj",
            "Host/Host.csproj", "Poly.Runtime/Poly.Runtime.csproj",
        })
            await Assert.That(result.Stdout).Contains(project);
    }

    [Test]
    public async Task Build_VerifyCompile_DirectoryWorkspace_FailsAndNamesBrokenProject() {
        var dir = HostingTestSupport.TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir, "alpha.poly"),
            "domain Alpha\n\nAlphaThing: entity {\n  Name: Text\n}\n");
        await File.WriteAllTextAsync(Path.Combine(dir, "beta.poly"),
            "domain Beta\n\nBetaThing: entity {\n  Name: Text\n}\n");
        var outDir = Path.Combine(dir, "out");

        var first = await Poly("build", dir, "--out", outDir);
        await Assert.That(first.ExitCode).IsEqualTo(0).Because(first.Stdout + first.Stderr);
        Directory.CreateDirectory(Path.Combine(outDir, "Beta"));
        await File.WriteAllTextAsync(Path.Combine(outDir, "Beta", "Broken.cs"), "this is not valid c#\n");

        var broken = await Poly("build", dir, "--out", outDir, "--verify-compile");

        await Assert.That(broken.ExitCode).IsEqualTo(1).Because(broken.Stdout + broken.Stderr);
        await Assert.That(broken.Stderr).Contains("compile verification failed");
        await Assert.That(broken.Stderr).Contains("Beta/Beta.csproj");
        await Assert.That(broken.Stderr).Contains("error CS");
        await Assert.That(broken.Stdout).DoesNotContain("compile verification passed");
    }
}
