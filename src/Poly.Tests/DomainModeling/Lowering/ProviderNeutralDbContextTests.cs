using System.Reflection;
using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

using RoslynDiagnostic = Microsoft.CodeAnalysis.Diagnostic;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1551: provider-neutral <c>uses persistence</c> emits no vendor column types or CHECK SQL (no SQLite
/// <c>CAST … AS BLOB</c>, unsized <c>varchar</c>, or <c>boolean</c>), and the same generated model builds
/// and creates a schema under both SQLite and SQL Server providers.
/// </summary>
public class ProviderNeutralDbContextTests {
    private const string Fixture = """
        domain Limits
        uses persistence
        LimitDecision: entity key(Id) {
          Id: Text unique prefixed("ldec_")
          domainName: Text length(1, 1024)
          allowed: Boolean default(false)
          amount: Number range(0, 100)
        }
        """;

    private const string NumericFixture = """
        domain Numbers
        uses persistence
        uses temporal
        Reading: entity {
          Price: Decimal range(0, 1000)
          Span: Duration optional
        }
        """;

    private static Poly.Compilation.CompileResult Compile(string poly, string name) {
        var result = new PolyCompiler(
                ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.AuthoringSeed))
            .Compile(poly, name + ".poly");
        if (!result.Succeeded)
            throw new InvalidOperationException(
                "poly refused the fixture: " + string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        return result;
    }

    [Test]
    public async Task ProviderNeutralDbContext_OmitsDialectColumnTypesAndChecks() {
        var result = Compile(Fixture, "LimitsNeutral");
        var db = result.Files!.Single(f => f.FileName == "LimitsDbContext.cs").Source;

        await Assert.That(db).DoesNotContain("HasColumnType(");
        await Assert.That(db).DoesNotContain("HasCheckConstraint");
        await Assert.That(db).DoesNotContain("CAST");
        await Assert.That(db).DoesNotContain("BLOB");
        await Assert.That(db).DoesNotContain("\"varchar\"");
        await Assert.That(db).DoesNotContain("\"boolean\"");
        await Assert.That(db).Contains("b.Property(x => x.allowed).HasDefaultValue(false);");
        await Assert.That(db).Contains("b.Property(x => x.domainName).IsRequired().HasMaxLength(1024);");
    }

    [Test]
    public async Task ProviderNeutralModel_EnsureCreatedUnderSqlite() {
        using var model = EfModel.Create(Fixture, "LimitsSqlite").EnsureSchema();
        await Assert.That(model.BuildError).IsNull();
        var allowed = model.Entity("LimitDecision").FindProperty("allowed")!;
        await Assert.That(allowed.GetColumnType()).IsEqualTo("INTEGER");
        var domainName = model.Entity("LimitDecision").FindProperty("domainName")!;
        await Assert.That(domainName.GetMaxLength()).IsEqualTo(1024);
    }

    [Test]
    public async Task ProviderNeutralModel_GeneratesSqlServerCreateScript() {
        var result = Compile(Fixture, "LimitsSqlServer");
        using var context = LoadContext(result.Files!);
        using var db = CreateSqlServerContext(context.ContextType);
        var script = db.Database.GenerateCreateScript();

        await Assert.That(script).Contains("nvarchar(1024)");
        await Assert.That(script).Contains("bit");
        await Assert.That(script).DoesNotContain("BLOB");
        await Assert.That(script).DoesNotContain("AS BLOB");
        await Assert.That(script).DoesNotContain("varchar(1)");
        var entity = db.Model.GetEntityTypes().Single(e => e.ClrType.Name == "LimitDecision");
        await Assert.That(entity.FindProperty("allowed")!.GetColumnType()).IsEqualTo("bit");
    }

    /// <summary>#1551 follow-up: provider-neutral Decimal pins EF precision instead of SQL Server's
    /// decimal(18,2), and Duration stores ticks as bigint instead of a 24-hour time column.</summary>
    [Test]
    public async Task ProviderNeutralDecimalAndDuration_MapLosslesslyUnderSqlServer() {
        var result = Compile(NumericFixture, "NumbersNeutral");
        var db = result.Files!.Single(f => f.FileName == "NumbersDbContext.cs").Source;
        await Assert.That(db).Contains(".HasPrecision(38, 28)");
        await Assert.That(db).Contains(".HasConversion(");
        await Assert.That(db).DoesNotContain("HasColumnType(");
        await Assert.That(db).DoesNotContain("HasCheckConstraint");

        using var context = LoadContext(result.Files!);
        using var sqlServer = CreateSqlServerContext(context.ContextType);
        var script = sqlServer.Database.GenerateCreateScript();
        await Assert.That(script).Contains("decimal(38,28)");
        await Assert.That(script).Contains("bigint");
        await Assert.That(script).DoesNotContain(" [time] ");
    }

    private sealed class LoadedContext : IDisposable {
        public required Type ContextType { get; init; }
        public required AssemblyLoadContext LoadContext { get; init; }
        public void Dispose() => LoadContext.Unload();
    }

    private static LoadedContext LoadContext(IReadOnlyList<(string FileName, string Source)> files) {
        var trees = files
            .Where(f => f.FileName.EndsWith(".cs", StringComparison.Ordinal) && f.FileName != "Program.cs")
            .Select(f => CSharpSyntaxTree.ParseText(f.Source, path: f.FileName))
            .ToArray();
        var assemblyName = "ProviderNeutral" + Guid.NewGuid().ToString("N");
        var compilation = CSharpCompilation.Create(
            assemblyName,
            trees,
            RoslynReferences.Host,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        if (!emitted.Success)
            throw new InvalidOperationException("Generated provider-neutral files did not compile:\n"
                + string.Join("\n", emitted.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Take(20)));
        stream.Position = 0;
        var context = new AssemblyLoadContext(assemblyName, isCollectible: true);
        var assembly = context.LoadFromStream(stream);
        var contextType = assembly.GetTypes().Single(t => !t.IsAbstract && typeof(DbContext).IsAssignableFrom(t));
        return new LoadedContext { ContextType = contextType, LoadContext = context };
    }

    private static DbContext CreateSqlServerContext(Type contextType) {
        var builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType);
        var builder = (DbContextOptionsBuilder)Activator.CreateInstance(builderType)!;
        var useSqlServer = typeof(Microsoft.EntityFrameworkCore.SqlServerDbContextOptionsExtensions)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == "UseSqlServer" && m.IsGenericMethodDefinition
                && m.GetGenericArguments().Length == 1
                && m.GetParameters().Length >= 2
                && m.GetParameters()[1].ParameterType == typeof(string))
            .MakeGenericMethod(contextType);
        var arguments = useSqlServer.GetParameters().Length == 2
            ? new object?[] { builder, "Server=(localdb)\\mssqllocaldb;Database=PolyLimits;Trusted_Connection=True" }
            : [builder, "Server=(localdb)\\mssqllocaldb;Database=PolyLimits;Trusted_Connection=True", null];
        useSqlServer.Invoke(null, arguments);
        return (DbContext)Activator.CreateInstance(contextType, builder.Options)!;
    }
}
