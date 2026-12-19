using System.Xml.Linq;

using Poly.Introspection.CommonLanguageRuntime;

namespace Poly.Tests.Runtime;

/// <summary>
/// Guards the R-01 assembly move and the R-05 namespace move: <see cref="IStoragePort"/>
/// and <see cref="ConstraintFailureException"/> ship in their own BCL-only, separately
/// packable assembly <c>Poly.Runtime</c>. Both are <c>Poly.Runtime.*</c> in the emitted C#.
/// </summary>
public class PolyRuntimePackageTests {
    [Test]
    public async Task PolyRuntime_ReferencesNothingBeyondTheBcl() {
        var runtime = typeof(IStoragePort).Assembly;

        // Assert the move first: on the pre-move tree the rest of this test would run
        // against Poly's own reference set and prove nothing.
        await Assert.That(runtime.GetName().Name).IsEqualTo("Poly.Runtime");

        // Name-prefix allowlists admit System.CommandLine and friends. Require every
        // reference to be an assembly the shared framework actually ships.
        var framework = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var foreign = runtime.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => !File.Exists(Path.Combine(framework, name + ".dll")))
            .ToArray();

        await Assert.That(foreign).IsEmpty();

        // The reference set above only proves what the compiler emitted. The project file
        // is what stops a package or project edge from being added and silently followed.
        // A build-only analyzer (PrivateAssets="all") is not an edge: it never reaches the package.
        var project = XDocument.Load(Path.Combine(GoldenDomains.RepoRoot, "src", "Poly.Runtime", "Poly.Runtime.csproj"));
        await Assert.That(project.Descendants("PackageReference")
            .Any(reference => (string?)reference.Attribute("PrivateAssets") != "all")).IsFalse();
        await Assert.That(project.Descendants("ProjectReference").Any()).IsFalse();
    }

    [Test]
    public async Task DomainModeling_DoesNotReferencePolyRuntime() {
        var domainModeling = typeof(ModuleStoragePort).Assembly;
        var runtime = typeof(IStoragePort).Assembly;

        await Assert.That(domainModeling.GetName().Name).IsEqualTo("Poly.DomainModeling");
        await Assert.That(domainModeling).IsNotSameReferenceAs(runtime);

        var referencesRuntime = domainModeling.GetReferencedAssemblies()
            .Any(reference => string.Equals(reference.Name, "Poly.Runtime", StringComparison.Ordinal));
        await Assert.That(referencesRuntime).IsFalse();
        var project = XDocument.Load(Path.Combine(GoldenDomains.RepoRoot, "src", "Poly.DomainModeling", "Poly.DomainModeling.csproj"));
        await Assert.That(project.Descendants("ProjectReference")
            .Any(reference => ((string?)reference.Attribute("Include"))?.Contains("Poly.Runtime", StringComparison.Ordinal) == true))
            .IsFalse();
    }

    [Test]
    public async Task GetTypeDefinition_ResolvesStoragePortByFullName() {
        // Must be run on its own (--treenode-filter for this method) to mean anything:
        // the registry resolves a bare name through Type.GetType (calling assembly and
        // CoreLib only) and then the loaded-assembly scan, so it only exercises the
        // fallback that loads Poly's referenced assemblies when nothing has yet touched
        // a Poly.Runtime type in this process. Inside the full suite another test may
        // have loaded that assembly already, and then this passes for the wrong reason.
        var resolved = ClrTypeDefinitionRegistry.Shared.GetTypeDefinition("Poly.Runtime.IStoragePort");

        await Assert.That(resolved).IsNotNull();
        await Assert.That(resolved!.Name).IsEqualTo(nameof(IStoragePort));
        await Assert.That(resolved!.Namespace).IsEqualTo("Poly.Runtime");
    }

    [Test]
    public async Task PolyRuntime_IsPackable_UntilSlice16eDeletesIt() {
        var root = GoldenDomains.RepoRoot;
        var runtime = XDocument.Load(Path.Combine(root, "src", "Poly.Runtime", "Poly.Runtime.csproj"));

        await Assert.That(ProjectProperty(runtime, "PackageId")).IsEqualTo("Poly.Runtime");
        await Assert.That(ProjectProperty(runtime, "IsPackable")).IsNotEqualTo("false");
    }

    /// <summary>The export summary tells a consumer what its project needs, so it names the target framework
    /// Poly.Runtime actually ships: a project on an older one cannot reference it (NU1201).</summary>
    [Test]
    public async Task ExportRequirement_NamesTheTargetFrameworkPolyRuntimeShips() {
        var runtime = XDocument.Load(Path.Combine(GoldenDomains.RepoRoot, "src", "Poly.Runtime", "Poly.Runtime.csproj"));
        var framework = ProjectProperty(runtime, "TargetFramework");

        await Assert.That(Poly.Compilation.CSharpHostDependencies.TargetFramework).IsEqualTo(framework);
        await Assert.That(Poly.Compilation.CSharpHostDependencies.Requirement(["Widget.cs"]))
            .IsEqualTo($"a {framework} project");
        await Assert.That(Poly.Compilation.CSharpHostDependencies.RequiresEntityFrameworkCore(["Widget.cs"])).IsFalse();
        await Assert.That(Poly.Compilation.CSharpHostDependencies.Requirement(["src/ShopDbContext.cs", "Widget.cs"]))
            .IsEqualTo($"a {framework} project (+ Microsoft.EntityFrameworkCore for ShopDbContext.cs)");
        await Assert.That(Poly.Compilation.CSharpHostDependencies.RequiresEntityFrameworkCore(["src/ShopDbContext.cs", "Widget.cs"])).IsTrue();
    }

    private static string? ProjectProperty(XDocument project, string name) =>
        project.Descendants(name).Select(element => element.Value.Trim()).FirstOrDefault();
}