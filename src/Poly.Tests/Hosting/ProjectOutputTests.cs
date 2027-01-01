using System.Text.Json;
using System.Xml.Linq;

using Poly.Compilation;
using Poly.Hosting;

namespace Poly.Tests.Hosting;

/// <summary>
/// What <c>poly build</c> leaves in <c>out/&lt;Domain&gt;/</c>: the project it owns, the manifest, and what
/// a later build removes. The integration suite builds and runs the emitted projects.
/// </summary>
public class ProjectOutputTests {
    private const string Shop = "domain Shop\nuses sqlite\nuses http\n\nItem: entity {\n  Name: Text length(1, 20)\n}\n\nOrder: entity {\n  Number: Text length(1, 20)\n}\n";

    private static (int Exit, string Out, string Err) Build(string dir, string poly, params string[] options) {
        var path = Path.Combine(dir, "model.poly");
        File.WriteAllText(path, poly);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = PolyApp.Run(["build", path, "--out", Path.Combine(dir, "out"), .. options], TextReader.Null, false, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string Output(string dir, string domain = "Shop") => Path.Combine(dir, "out", domain);

    private static string Manifest(string dir) => Path.Combine(Output(dir), ProjectOutput.ManifestFileName);

    /// <summary>Every file under the domain directory with its bytes.</summary>
    private static string Snapshot(string directory) => string.Join('\n', Directory.EnumerateFiles(directory)
        .Order(StringComparer.Ordinal)
        .Select(file => $"{Path.GetFileName(file)} {Convert.ToHexString(File.ReadAllBytes(file))}"));

    private static XDocument Project(string dir, string domain = "Shop") =>
        XDocument.Load(Path.Combine(Output(dir, domain), domain + ".csproj"));

    private static string Packages(XDocument project) => string.Join(',', project.Descendants("PackageReference")
        .Where(reference => reference.Attribute("Include") is not null)
        .Select(reference => $"{reference.Attribute("Include")!.Value} {reference.Attribute("Version")!.Value}"));

    [Test]
    [Arguments("uses sqlite\nuses http\n", "Microsoft.NET.Sdk.Web", "Microsoft.EntityFrameworkCore.Sqlite 11.0.1,SQLitePCLRaw.lib.e_sqlite3 2.1.13")]
    [Arguments("uses sqlserver\nuses http\n", "Microsoft.NET.Sdk.Web", "Microsoft.EntityFrameworkCore.SqlServer 11.0.1")]
    [Arguments("uses persistence\nuses http\n", "Microsoft.NET.Sdk.Web", "Microsoft.EntityFrameworkCore.InMemory 11.0.1,Microsoft.EntityFrameworkCore.Relational 11.0.1")]
    [Arguments("uses sqlite\n", "Microsoft.NET.Sdk", "Microsoft.EntityFrameworkCore.Sqlite 11.0.1,SQLitePCLRaw.lib.e_sqlite3 2.1.13")]
    [Arguments("", "Microsoft.NET.Sdk", "Microsoft.EntityFrameworkCore.Relational 11.0.1")]
    [Arguments("uses temporal\n", "Microsoft.NET.Sdk", "")]
    public async Task Project_FollowsTheLoadedLibraries(string uses, string sdk, string packages) {
        var dir = HostingTestSupport.TempDir();
        var (exit, stdout, _) = Build(dir, $"domain Shop\n{uses}\nItem: entity {{\n  Name: Text length(1, 20)\n}}\n");
        await Assert.That(exit).IsEqualTo(0);

        var project = Project(dir);
        await Assert.That(project.Root!.Attribute("Sdk")!.Value).IsEqualTo(sdk);
        await Assert.That(Packages(project)).IsEqualTo(packages);
        await Assert.That(stdout).Contains(Path.Combine(Output(dir), "Shop.csproj"));
    }

    [Test]
    public async Task Project_PrincipalOnlyActorLibrary_ReferencesAspNetCoreSharedFrameworkForAuthorization() {
        var dir = HostingTestSupport.TempDir();
        var (exit, _, _) = Build(dir, """
            domain Shop
            uses sqlite
            Auditor: actor {
              Subject: Text key
              Region: Text claim
            }
            Item: entity {
              Name: Text length(1, 20)
            }
            """);
        await Assert.That(exit).IsEqualTo(0);
        var project = Project(dir);
        await Assert.That(project.Root!.Attribute("Sdk")!.Value).IsEqualTo("Microsoft.NET.Sdk");
        await Assert.That(project.Descendants("FrameworkReference")
            .Any(element => element.Attribute("Include")?.Value == "Microsoft.AspNetCore.App")).IsTrue();
        await Assert.That(Packages(project)).DoesNotContain("Microsoft.AspNetCore.Identity.EntityFrameworkCore");
    }

    /// <summary>#1328: an entity whose file is named like a DbContext asks for no EF Core package.</summary>
    [Test]
    public async Task Project_EntityNamedAppDbContext_NeedsNoPackage() {
        var dir = HostingTestSupport.TempDir();
        var (exit, stdout, _) = Build(dir, "domain Shop\nAppDbContext: entity { Name: Text }\n", "--seed", "language");
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(File.Exists(Path.Combine(Output(dir), "AppDbContext.cs"))).IsTrue();
        await Assert.That(Packages(Project(dir))).IsEmpty();
        await Assert.That(stdout).DoesNotContain("EntityFrameworkCore");
    }

    /// <summary>The versions generated projects pin are the ones this repo compiles and boots generated code against.</summary>
    [Test]
    public async Task PackageVersions_MatchTheRepositorys() {
        var central = XDocument.Load(Path.Combine(HostingTestSupport.RepoRoot(), "Directory.Packages.props"))
            .Descendants("PackageVersion")
            .ToDictionary(element => element.Attribute("Include")!.Value, element => element.Attribute("Version")!.Value, StringComparer.Ordinal);
        foreach (var vendor in new[] { "sqlite", "sqlserver" }) {
            var session = DomainSession.Create([vendor], new SessionOptions(ProductCatalog.Catalog, []));
            var required = session.SessionExtensions.Of<PackageRequirement>();
            await Assert.That(required).IsNotEmpty();
            foreach (var package in required)
                await Assert.That(package.Version).IsEqualTo(central[package.Id]).Because(package.Id);
        }
    }

    [Test]
    public async Task Rebuild_SameInput_IsByteIdentical() {
        var first = HostingTestSupport.TempDir();
        var second = HostingTestSupport.TempDir();
        await Assert.That(Build(first, Shop).Exit).IsEqualTo(0);
        await Assert.That(Build(second, Shop).Exit).IsEqualTo(0);
        var expected = Snapshot(Output(first));
        await Assert.That(Snapshot(Output(second))).IsEqualTo(expected);

        await Assert.That(Build(first, Shop).Exit).IsEqualTo(0);
        await Assert.That(Snapshot(Output(first))).IsEqualTo(expected);
    }

    [Test]
    public async Task Rebuild_AfterARename_RemovesTheOldFileAndKeepsHandWrittenOnes() {
        var dir = HostingTestSupport.TempDir();
        await Assert.That(Build(dir, Shop).Exit).IsEqualTo(0);
        var notes = Path.Combine(Output(dir), "Notes.cs");
        File.WriteAllText(notes, "// mine");

        await Assert.That(Build(dir, Shop.Replace("Item:", "Product:", StringComparison.Ordinal)).Exit).IsEqualTo(0);

        await Assert.That(File.Exists(Path.Combine(Output(dir), "Item.cs"))).IsFalse();
        await Assert.That(File.Exists(Path.Combine(Output(dir), "Product.cs"))).IsTrue();
        await Assert.That(File.ReadAllText(notes)).IsEqualTo("// mine");
    }

    /// <summary>On a case-insensitive file system both names are one file, so the new one must survive the removal of the old.</summary>
    [Test]
    public async Task Rebuild_AfterACaseOnlyRename_LeavesTheNewFile() {
        var dir = HostingTestSupport.TempDir();
        await Assert.That(Build(dir, Shop.Replace("Item:", "ITEM:", StringComparison.Ordinal)).Exit).IsEqualTo(0);
        await Assert.That(Build(dir, Shop).Exit).IsEqualTo(0);
        var names = Directory.EnumerateFiles(Output(dir)).Select(Path.GetFileName).ToList();
        await Assert.That(names).Contains("Item.cs");
        await Assert.That(names).DoesNotContain("ITEM.cs");
    }

    [Test]
    public async Task Rebuild_WithoutTheHost_RemovesTheHostFilesAndIsALibrary() {
        var dir = HostingTestSupport.TempDir();
        await Assert.That(Build(dir, Shop).Exit).IsEqualTo(0);
        await Assert.That(Build(dir, Shop.Replace("uses http\n", "", StringComparison.Ordinal)).Exit).IsEqualTo(0);
        await Assert.That(File.Exists(Path.Combine(Output(dir), "Program.cs"))).IsFalse();
        await Assert.That(File.Exists(Path.Combine(Output(dir), "demo.http"))).IsFalse();
        await Assert.That(Project(dir).Root!.Attribute("Sdk")!.Value).IsEqualTo("Microsoft.NET.Sdk");
    }

    /// <summary>A renamed domain is a new directory; the old one belongs to a domain that may still be built there.</summary>
    [Test]
    public async Task Rebuild_AfterADomainRename_LeavesTheOldDirectoryAsItWas() {
        var dir = HostingTestSupport.TempDir();
        await Assert.That(Build(dir, Shop).Exit).IsEqualTo(0);
        var before = Snapshot(Output(dir));
        await Assert.That(Build(dir, Shop.Replace("domain Shop", "domain Store", StringComparison.Ordinal)).Exit).IsEqualTo(0);
        await Assert.That(Snapshot(Output(dir))).IsEqualTo(before);
        await Assert.That(File.Exists(Path.Combine(Output(dir, "Store"), "Store.csproj"))).IsTrue();
    }

    [Test]
    public async Task DocumentBuild_WritesNoProject() {
        var dir = HostingTestSupport.TempDir();
        await Assert.That(Build(dir, Shop, "--artifact", "html").Exit).IsEqualTo(0);
        await Assert.That(Directory.EnumerateFiles(Output(dir), "*.csproj")).IsEmpty();
    }

    [Test]
    public async Task FileArtifactBuild_IsTheFullBuild() {
        var full = HostingTestSupport.TempDir();
        var files = HostingTestSupport.TempDir();
        await Assert.That(Build(full, Shop).Exit).IsEqualTo(0);
        await Assert.That(Build(files, Shop, "--artifact", "file").Exit).IsEqualTo(0);
        await Assert.That(Snapshot(Output(files))).IsEqualTo(Snapshot(Output(full)));
    }

    /// <summary>Each build replaces only the artifact types it writes, in either order, and each type still drops its own stale files.</summary>
    [Test]
    public async Task DocumentAndFullBuilds_ShareADirectory_WithoutRemovingEachOthersFiles() {
        var dir = HostingTestSupport.TempDir();
        await Assert.That(Build(dir, Shop).Exit).IsEqualTo(0);
        var code = Directory.GetFiles(Output(dir));

        await Assert.That(Build(dir, Shop, "--artifact", "html").Exit).IsEqualTo(0);
        await Assert.That(Build(dir, Shop, "--artifact", "markdown").Exit).IsEqualTo(0);
        await Assert.That(code.All(File.Exists)).IsTrue();
        var documents = Directory.GetFiles(Output(dir)).Except(code).ToList();
        await Assert.That(documents.Count).IsEqualTo(2);

        await Assert.That(Build(dir, Shop.Replace("Item:", "Product:", StringComparison.Ordinal)).Exit).IsEqualTo(0);
        await Assert.That(documents.All(File.Exists)).IsTrue();
        await Assert.That(File.Exists(Path.Combine(Output(dir), "Item.cs"))).IsFalse();
    }

    [Test]
    [Arguments("domain Shop\n\nItem: entity { Name: Nope }\n")]
    [Arguments(null)]
    public async Task FailedBuild_ChangesNothing(string? broken) {
        var dir = HostingTestSupport.TempDir();
        await Assert.That(Build(dir, Shop).Exit).IsEqualTo(0);
        var before = Snapshot(Output(dir));

        // The second case compiles and then fails on its artifact choice, after planning started.
        var failed = broken is null
            ? Build(dir, Shop.Replace("Item:", "Product:", StringComparison.Ordinal), "--artifact", "file", "--artifact", "nope")
            : Build(dir, broken);

        await Assert.That(failed.Exit).IsEqualTo(1);
        await Assert.That(Snapshot(Output(dir))).IsEqualTo(before);
    }

    /// <summary>A manifest poly could not have written decides nothing: the build is refused and every file stays.</summary>
    [Test]
    [Arguments("../victim.txt")]
    [Arguments("..\\victim.txt")]
    [Arguments("..")]
    [Arguments("sub/../../victim.txt")]
    [Arguments("linked/victim.txt")]
    [Arguments("C:victim.txt")]
    [Arguments("<absolute>")]
    public async Task HostileManifestEntry_IsRefusedAndNothingIsDeleted(string entry) {
        var dir = HostingTestSupport.TempDir();
        await Assert.That(Build(dir, Shop).Exit).IsEqualTo(0);
        var outside = Directory.CreateDirectory(Path.Combine(dir, "outside")).FullName;
        string[] victims = [Path.Combine(dir, "out", "victim.txt"), Path.Combine(outside, "victim.txt")];
        foreach (var victim in victims)
            File.WriteAllText(victim, "keep");
        Directory.CreateSymbolicLink(Path.Combine(Output(dir), "linked"), outside);
        var name = entry == "<absolute>" ? victims[0] : entry;
        File.WriteAllText(Manifest(dir), JsonSerializer.Serialize(new { version = 1, files = new { file = new[] { "Item.cs", name } } }));
        var before = Snapshot(Output(dir));

        var (exit, stdout, _) = Build(dir, Shop.Replace("Item:", "Product:", StringComparison.Ordinal));

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(stdout).Contains("error DSL0004");
        await Assert.That(victims.All(File.Exists)).IsTrue();
        await Assert.That(Snapshot(Output(dir))).IsEqualTo(before);
    }

    [Test]
    public async Task OwnedNameThatIsNowALink_IsNotDeleted() {
        var dir = HostingTestSupport.TempDir();
        await Assert.That(Build(dir, Shop).Exit).IsEqualTo(0);
        var victim = Path.Combine(dir, "victim.txt");
        File.WriteAllText(victim, "keep");
        var link = Path.Combine(Output(dir), "Item.cs");
        File.Delete(link);
        File.CreateSymbolicLink(link, victim);

        await Assert.That(Build(dir, Shop.Replace("Item:", "Product:", StringComparison.Ordinal)).Exit).IsEqualTo(0);

        await Assert.That(File.ReadAllText(victim)).IsEqualTo("keep");
        await Assert.That(new FileInfo(link).LinkTarget).IsEqualTo(victim);
    }

    [Test]
    [Arguments("Item.cs")]
    [Arguments("Shop.csproj")]
    [Arguments(ProjectOutput.ManifestFileName)]
    public async Task WrittenNameThatIsALink_IsRefusedAndItsTargetIsKept(string name) {
        var dir = HostingTestSupport.TempDir();
        await Assert.That(Build(dir, Shop).Exit).IsEqualTo(0);
        var link = Path.Combine(Output(dir), name);
        var target = Path.Combine(dir, "target.txt");
        File.Move(link, target);
        File.CreateSymbolicLink(link, target);
        var before = File.ReadAllText(target);

        var (exit, stdout, _) = Build(dir, Shop.Replace("Item:", "Product:", StringComparison.Ordinal) + "\nItem: entity { Name: Text }\n");

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(stdout).Contains("error DSL0004");
        await Assert.That(File.ReadAllText(target)).IsEqualTo(before);
        await Assert.That(File.Exists(Path.Combine(Output(dir), "Product.cs"))).IsFalse();
    }

    [Test]
    public async Task Plan_FileNameOutsideTheDirectory_Throws() {
        var unit = Poly.Compilation.HostCompilation.CreateCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds).Compile(Shop, "shop.poly");
        await Assert.That(() => ProjectOutput.Plan(unit, "out", [new OutputFile("file", "../victim.cs", "")])).Throws<ArgumentException>();
    }

    [Test]
    [Arguments("")]
    [Arguments("not json")]
    [Arguments("[]")]
    [Arguments("{\"files\":{}}")]
    [Arguments("{\"version\":2,\"files\":{}}")]
    [Arguments("{\"version\":1}")]
    [Arguments("{\"version\":1,\"files\":{\"file\":\"Item.cs\"}}")]
    [Arguments("{\"version\":1,\"files\":{\"file\":[null]}}")]
    public async Task MalformedManifest_IsRefusedAndNothingChanges(string text) {
        var dir = HostingTestSupport.TempDir();
        await Assert.That(Build(dir, Shop).Exit).IsEqualTo(0);
        File.WriteAllText(Manifest(dir), text);
        var before = Snapshot(Output(dir));

        var (exit, stdout, _) = Build(dir, Shop.Replace("Item:", "Product:", StringComparison.Ordinal));

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(stdout).Contains("error DSL0004");
        await Assert.That(stdout).Contains(Manifest(dir));
        await Assert.That(Snapshot(Output(dir))).IsEqualTo(before);

        File.Delete(Manifest(dir));
        await Assert.That(Build(dir, Shop).Exit).IsEqualTo(0);
    }

    [Test]
    [Arguments("new ChargeRequest()")]
    [Arguments("new ChargeRequest { Amount = 1 }")]
    public async Task ContractAlias_UsedOnlyInObjectCreation_IsIncludedInGlobalUsings(string usage) {
        var dir = HostingTestSupport.TempDir();
        var unit = Poly.Compilation.HostCompilation.CreateCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds).Compile(Shop, "shop.poly");
        var plan = ProjectOutput.Plan(
            unit,
            dir,
            [new OutputFile("file", "Use.cs", $"public static class Use {{ public static object Make() => {usage}; }}")],
            workspace: new WorkspaceDomainProjection(
                [],
                new HashSet<string>(StringComparer.Ordinal) { "ChargeRequest" },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["ChargeRequest"] = "global::Poly.Generated.Other.ChargeRequest" }));
        var output = plan switch {
            ProjectOutput planned => planned,
            ProjectOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
            _ => throw new InvalidOperationException("Unexpected plan type."),
        };

        await Assert.That(output.WrittenFiles.Any(path => Path.GetFileName(path) == "GlobalUsings.cs")).IsTrue();
        output.Write();
        var aliases = File.ReadAllText(Path.Combine(output.Directory, "GlobalUsings.cs"));
        await Assert.That(aliases).Contains("ChargeRequest = global::Poly.Generated.Other.ChargeRequest");
    }

    [Test]
    [Arguments("ChargeRequest()")]
    [Arguments("new Holder().ChargeRequest")]
    public async Task ContractAlias_UsedOnlyAsMethodOrPropertyName_IsNotIncludedInGlobalUsings(string usage) {
        var dir = HostingTestSupport.TempDir();
        var unit = Poly.Compilation.HostCompilation.CreateCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds).Compile(Shop, "shop.poly");
        var plan = ProjectOutput.Plan(
            unit,
            dir,
            [new OutputFile("file", "Use.cs", $"public static class Use {{ public static object Make() => {usage}; }}")],
            workspace: new WorkspaceDomainProjection(
                [],
                new HashSet<string>(StringComparer.Ordinal) { "ChargeRequest" },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["ChargeRequest"] = "global::Poly.Generated.Other.ChargeRequest" }));
        var output = plan switch {
            ProjectOutput planned => planned,
            ProjectOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
            _ => throw new InvalidOperationException("Unexpected plan type."),
        };

        await Assert.That(output.WrittenFiles.Any(path => Path.GetFileName(path) == "GlobalUsings.cs")).IsFalse();
    }
}
