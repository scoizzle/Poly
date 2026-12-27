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
    public async Task PrintedSupport_DeclaresStoragePortExistsAndExistsKey() {
        var port = PrintedSupport.Type(SupportSides.SupportAssembly, "IStoragePort");

        await Assert.That(port.FullName).IsEqualTo("Poly.Runtime.IStoragePort");
        await Assert.That(port.GetMethods().Select(m => m.Name).ToArray()).IsEquivalentTo(["Exists", "ExistsKey"]);
        await Assert.That(SupportSides.SupportAssembly.GetType("Poly.Runtime.InMemoryStoragePort")).IsNull();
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
        await Assert.That(Requirement()).IsEqualTo($"a {tfm} project");
        // A DbContext without a host needs Relational for its generated model APIs (#1237).
        await Assert.That(Requirement("persistence")).IsEqualTo($"a {tfm} project (+ Microsoft.EntityFrameworkCore.Relational)");
    }

    [Test]
    public async Task CSharpHostDependencies_HttpHost_NamesTheProviderPackage() {
        // An HTTP host needs a Web project and the exact provider package; the provider package
        // brings EF Core and Relational, so Relational is not listed again (#1237).
        var tfm = Poly.Compilation.CSharpHostDependencies.TargetFramework;
        await Assert.That(Requirement("http", "sqlite"))
            .IsEqualTo($"a {tfm} web project (+ Microsoft.EntityFrameworkCore.Sqlite and SQLitePCLRaw.lib.e_sqlite3)");
        await Assert.That(Requirement("http", "sqlserver"))
            .IsEqualTo($"a {tfm} web project (+ Microsoft.EntityFrameworkCore.SqlServer)");
        // The generic in-memory provider does not bring Relational, so a generic host names both.
        await Assert.That(Requirement("http", "persistence"))
            .IsEqualTo($"a {tfm} web project (+ Microsoft.EntityFrameworkCore.InMemory and Microsoft.EntityFrameworkCore.Relational)");
    }

    private static string Requirement(params string[] ids) =>
        Poly.Compilation.CSharpHostDependencies.Requirement(
            DomainSession.Create(ids, new SessionOptions(ProductCatalog.Catalog, [])));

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
