using Poly.AbstractSyntax;
using Poly.AbstractSyntax.Analysis;
using Poly.AbstractSyntax.Nodes;
using Poly.Extensions.CSharp;
using Poly.DomainModeling.Runtime.Support;
using Poly.Interpretation;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Runtime.Support;

/// <summary>
/// Slice 16c: the printed support unit is BCL-only, warnings-as-errors clean and round-trips
/// through the C# reader/writer without moving.
/// </summary>
public class SupportUnitTests {
    [Test]
    public async Task PrintedSupportUnit_CompilesAgainstBclOnly_WithWarningsAsErrors() {
        var diagnostics = SupportSides.SupportUnitDiagnostics();
        await Assert.That(string.Join("\n", diagnostics.Select(static d => d.ToString()))).IsEmpty()
            .Because(SupportSides.SupportUnitText());
    }

    [Test]
    public async Task SupportGolden_MatchesPrintedUnit() {
        var path = Path.Combine(GoldenDomains.RepoRoot, "src", "Poly.Tests", "DomainModeling",
            "Compile", "EmitGolden", "_support", "Poly.Runtime.cs.golden");
        var text = SupportSides.SupportUnitText();
        if (Environment.GetEnvironmentVariable("POLY_UPDATE_GOLDEN") == "1") {
            await File.WriteAllTextAsync(path, text);
            return;
        }
        var golden = (await File.ReadAllTextAsync(path)).Replace("\r\n", "\n");
        await Assert.That(golden).IsEqualTo(text);
    }

    [Test]
    public async Task PrintedSupportUnit_WriteReadWrite_IsIdempotent() {
        var text = SupportSides.SupportUnitText();
        var reread = CSharpLanguage.Write(CSharpLanguage.Read(text));
        await Assert.That(reread).IsEqualTo(text);
    }

    [Test]
    public async Task RuntimeSupportTypes_AnalyzeCleanly() {
        var unit = new CompilationUnitNode([], "Poly.Runtime", RuntimeSupport.Types, [new Constant(0)]);
        var analysis = CSharpInterpreter.Analyze(unit);
        var errors = analysis.Diagnostics
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .Select(static d => d.Message)
            .ToArray();
        await Assert.That(string.Join("\n", errors)).IsEmpty();
    }

    [Test]
    public async Task PrintedSupport_DeclaresTheStoragePortAndItsInMemoryImplementation() {
        var port = PrintedSupport.Type(SupportSides.SupportAssembly, "IStoragePort");
        var memory = PrintedSupport.Type(SupportSides.SupportAssembly, "InMemoryStoragePort");

        await Assert.That(port.FullName).IsEqualTo("Poly.Runtime.IStoragePort");
        await Assert.That(memory.GetInterfaces().Any(type => type == port)).IsTrue();
    }

    [Test]
    public async Task NoClrPolyRuntimeAssembly_IsLoadedInTheTestProcess() {
        // Replaces the assembly-load pin: with the Poly.Runtime project deleted, no shipped or
        // test assembly carries a Poly.Runtime.dll; the support types are source in each app.
        var loaded = AppDomain.CurrentDomain.GetAssemblies()
            .Select(static assembly => assembly.GetName().Name)
            .Where(static name => string.Equals(name, "Poly.Runtime", StringComparison.Ordinal))
            .ToArray();
        await Assert.That(loaded).IsEmpty();
    }

    [Test]
    public async Task CSharpHostDependencies_TargetTheSupportScaffoldFramework() {
        // The support unit is printed into the app and compiled against the same BCL this
        // test assembly targets, so the host requirement must name that framework.
        var running = new System.Runtime.Versioning.FrameworkName(AppContext.TargetFrameworkName!);
        var tfm = $"net{running.Version.Major}.{running.Version.Minor}";
        await Assert.That(Poly.Compilation.CSharpHostDependencies.TargetFramework).IsEqualTo(tfm);
        await Assert.That(Poly.Compilation.CSharpHostDependencies.Requirement([], []))
            .IsEqualTo($"a {tfm} project");
        await Assert.That(Poly.Compilation.CSharpHostDependencies.Requirement(["Widget.cs"], []))
            .IsEqualTo($"a {tfm} project");
        await Assert.That(Poly.Compilation.CSharpHostDependencies.RequiresEntityFrameworkCore(["Widget.cs"])).IsFalse();
        await Assert.That(Poly.Compilation.CSharpHostDependencies.RequiresEntityFrameworkCore([])).IsFalse();

        // A DbContext without a host needs Relational for its generated model APIs (#1237).
        await Assert.That(Poly.Compilation.CSharpHostDependencies.Requirement(["src/ShopDbContext.cs", "Widget.cs"], []))
            .IsEqualTo($"a {tfm} project (+ Microsoft.EntityFrameworkCore.Relational for ShopDbContext.cs)");
        await Assert.That(Poly.Compilation.CSharpHostDependencies.RequiresEntityFrameworkCore(["src/ShopDbContext.cs", "Widget.cs"])).IsTrue();
    }

    [Test]
    public async Task CSharpHostDependencies_HttpHost_NamesTheProviderPackage() {
        // An HTTP host needs a Web project and the exact provider package; the provider package
        // brings EF Core and Relational, so Relational is not listed again (#1237).
        var running = new System.Runtime.Versioning.FrameworkName(AppContext.TargetFrameworkName!);
        var tfm = $"net{running.Version.Major}.{running.Version.Minor}";
        string[] files = ["Program.cs", "src/ShopDbContext.cs", "Widget.cs"];

        await Assert.That(Poly.Compilation.CSharpHostDependencies.RequiresEntityFrameworkCore(files)).IsTrue();
        await Assert.That(Poly.Compilation.CSharpHostDependencies.Requirement(files, ["sqlite"]))
            .IsEqualTo($"a {tfm} web project (+ Microsoft.EntityFrameworkCore.Sqlite for Program.cs)");
        await Assert.That(Poly.Compilation.CSharpHostDependencies.Requirement(files, ["sqlserver"]))
            .IsEqualTo($"a {tfm} web project (+ Microsoft.EntityFrameworkCore.SqlServer for Program.cs)");
        // The generic in-memory provider does not bring Relational, so a generic host names both.
        await Assert.That(Poly.Compilation.CSharpHostDependencies.Requirement(files, []))
            .IsEqualTo($"a {tfm} web project (+ Microsoft.EntityFrameworkCore.InMemory and Microsoft.EntityFrameworkCore.Relational for Program.cs)");
        await Assert.That(Poly.Compilation.CSharpHostDependencies.Requirement(files, ["generic"]))
            .IsEqualTo($"a {tfm} web project (+ Microsoft.EntityFrameworkCore.InMemory and Microsoft.EntityFrameworkCore.Relational for Program.cs)");
    }

    [Test]
    public async Task RuntimeSupport_TypeLookup_UsesGenericArity() {
        var nonGeneric = RuntimeSupport.Type("DomainResult");
        var generic = RuntimeSupport.Type("DomainResult", 1);
        await Assert.That(nonGeneric.GenericParameters?.Count ?? 0).IsEqualTo(0);
        await Assert.That(generic.GenericParameters?.Count ?? 0).IsEqualTo(1);
        await Assert.That(nonGeneric.Name).IsEqualTo("DomainResult");
        await Assert.That(generic.Name).IsEqualTo("DomainResult");
        await Assert.That(generic.GenericParameters).IsNotNull();
        await Assert.That(() => RuntimeSupport.Type("DomainResult", 2)).Throws<KeyNotFoundException>();
        await Assert.That(() => RuntimeSupport.Type("NoSuchType")).Throws<KeyNotFoundException>();
    }
}
