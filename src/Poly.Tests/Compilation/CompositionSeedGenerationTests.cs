using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;

namespace Poly.Tests.Compilation;

/// <summary>
/// Slice 7c (#1826 / #1868): a modeled seed block emits an idempotent per-domain seeder and a
/// host startup hook inside one shared transaction, with dependency-ordered references.
/// </summary>
public sealed class CompositionSeedGenerationTests {
    private const string Authoring = """
        domain Authoring
        uses sqlite

        Tenant: internal entity key(Alias) {
          Alias: Text unique length(1, 34)
          Name: Text
        }

        Project: internal entity key(Alias) {
          Alias: Text unique length(1, 34)
          Name: Text
          tenant: Tenant
        }

        seed Westline {
          Project natural Alias {
            tenant: Tenant("westline")
            Alias: "proj_demo"
            Name: "Westline"
          }
          Tenant natural Alias {
            Alias: "westline"
            Name: "Westline Fuel"
          }
        }
        """;

    private const string Bff = """
        domain Bff
        uses authoring
        uses http

        TenantView: public view (tenantAlias: Tenant.Alias) {
          route GET "/api/tenants/{tenantAlias}"
          tenant: Tenant where Alias == tenantAlias
          alias: tenant.Alias
          name: tenant.Name
        }
        """;

    private static WorkspaceCompileResult Compile() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("authoring.poly", Authoring),
                new WorkspaceDocument("bff.poly", Bff),
            ]);

    private static string PlanText(WorkspaceCSharpPlan plan, string relativePath) =>
        plan.Files.SingleOrDefault(file => file.RelativePath == relativePath)?.Text ?? "";

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    [Test]
    public async Task Seed_EmitsIdempotentDomainSeederAndHostStartupHook() {
        var compiled = Compile();
        await Assert.That(compiled.Succeeded).IsTrue().Because(Diagnostics(compiled));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);

        var seeding = PlanText(plan, "Authoring/AuthoringSeeding.cs");
        await Assert.That(seeding).Contains("public static class AuthoringSeeding");
        await Assert.That(seeding).Contains("db.Set<global::Authoring.Tenant>().FirstOrDefaultAsync(row => row.Alias == \"westline\", ct)");
        await Assert.That(seeding).Contains("db.Set<global::Authoring.Project>().FirstOrDefaultAsync(row => row.Alias == \"proj_demo\", ct)");
        await Assert.That(seeding).Contains("global::Authoring.Tenant.Create(alias: \"westline\", name: \"Westline Fuel\")");
        await Assert.That(seeding).Contains("global::Authoring.Project.Create(alias: \"proj_demo\", name: \"Westline\", tenant: seedRecord1)");
        await Assert.That(seeding).Contains("db.Set<global::Authoring.Project>().Add(created.Value)");
        await Assert.That(seeding).Contains("await db.SaveChangesAsync(ct).ConfigureAwait(false)");
        await Assert.That(seeding).Contains("if (existing is null)");

        var hostSeeding = PlanText(plan, "Host/CompositionSeeding.cs");
        await Assert.That(hostSeeding).Contains("public static class CompositionSeeding");
        await Assert.That(hostSeeding).Contains("BeginTransactionAsync(ct)");
        await Assert.That(hostSeeding).Contains("WorkspaceTransactionScope.Enter(seedTransaction0.GetDbTransaction())");
        await Assert.That(hostSeeding).Contains("await global::Authoring.AuthoringSeeding.SeedAsync(seedDb0, ct)");
        await Assert.That(hostSeeding).Contains("await seedTransaction0.CommitAsync(ct)");
        await Assert.That(hostSeeding).Contains("RollbackQuietlyAsync(seedTransaction0)");
        await Assert.That(hostSeeding).Contains("Poly:Seeding:Enabled");
        await Assert.That(hostSeeding).Contains("public sealed class CompositionSeedingService : IHostedService");

        var schema = PlanText(plan, "Host/CompositionSchema.cs");
        await Assert.That(schema).Contains("public sealed class CompositionSchemaService : IHostedService");
        await Assert.That(schema).Contains("IRelationalDatabaseCreator");
        await Assert.That(schema).Contains("CreateTablesAsync(cancellationToken)");
        await Assert.That(schema).Contains("PRAGMA user_version =");
        await Assert.That(schema).Contains("pragma_user_version");

        var host = PlanText(plan, "Host/CompositionHost.cs");
        await Assert.That(host).Contains("AddHostedService<global::Poly.Generated.Host.CompositionSchemaService>()");
        await Assert.That(host).Contains("AddHostedService<global::Poly.Generated.Host.CompositionSeedingService>()");
        await Assert.That(host).Contains("AddDbContextFactory<global::Authoring.AuthoringDbContext>");
    }
}
