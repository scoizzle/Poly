using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Ontology;
using Poly.Extensions.Dsl;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;

namespace Poly.Tests.DomainModeling.Analysis;

/// <summary>
/// Slice 7c (#1826 / #1868): modeled seed blocks round-trip, validate natural keys/references/
/// literals fail-closed, and generation emits an idempotent per-domain seeder and host hook.
/// </summary>
public sealed class SeedDslTests {
    private const string Authoring = """
        domain Authoring
        uses sqlite

        Tenant: public entity key(Alias) {
          Alias: Text unique length(1, 34)
          Name: Text
        }

        Project: public entity key(Alias) {
          Alias: Text unique length(1, 34)
          Name: Text
          tenant: Tenant
        }

        Westline: seed {
          Tenant natural Alias {
            Alias: "westline"
            Name: "Westline Fuel"
          }
          Project natural Alias {
            tenant: Tenant("westline")
            Alias: "proj_demo"
            Name: "Westline"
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
        }
        """;

    private static WorkspaceCompileResult Compile(params (string File, string Text)[] documents) =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Analyze([.. documents.Select(document => new WorkspaceDocument(document.File, document.Text))]);

    private static CompileResult File(WorkspaceCompileResult result, string name) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == name);

    private static string Diagnostics(WorkspaceCompileResult result) =>
        string.Join("; ", result.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}"));

    private static IReadOnlyList<string> ErrorCodes(WorkspaceCompileResult result, string file = "authoring.poly") =>
        [.. File(result, file).Diagnostics.Where(diagnostic => diagnostic.IsError).Select(diagnostic => diagnostic.Code)];

    [Test]
    public async Task Seed_WhoseCreateFiresSubscriptionReadingActor_IsRefused() {
        static string Producer(bool seeded) => $$"""
            domain Producer
            uses sqlite

            Run: public entity key(Alias) {
              Alias: Text unique length(1, 34)
              Draft: stage { }
            }
            {{(seeded ? "Starter: seed {\n  Run natural Alias {\n    Alias: \"r1\"\n  }\n}" : "")}}
            """;
        static string Consumer(string effect) => $$"""
            domain Consumer
            uses sqlite
            uses producer

            Employee: actor {
              Email: Text key length(1, 64)
            }

            Tracker: entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              Note: Text optional length(1, 64)
              when run Draft { {{effect}} }
            }
            """;
        const string view = """
            domain Bff
            uses producer
            uses http

            RunView: public view (runAlias: Run.Alias) {
              route GET "/api/runs/{runAlias}"
              run: Run where Alias == runAlias
              alias: run.Alias
            }
            """;
        var refused = Compile(("producer.poly", Producer(true)), ("consumer.poly", Consumer("assign Note to actor.Id")), ("bff.poly", view));
        await Assert.That(ErrorCodes(refused, "producer.poly")).Contains(DomainModelDiagnosticCodes.SeedReadsActor).Because(Diagnostics(refused));
        var allowed = Compile(("producer.poly", Producer(true)), ("consumer.poly", Consumer("assign Note to \"x\"")), ("bff.poly", view));
        await Assert.That(ErrorCodes(allowed, "producer.poly")).IsEmpty().Because(Diagnostics(allowed));
    }

    [Test]
    public async Task Seed_WithVisibilityMark_ReportsDmvis004() {
        const string marked = """
            domain Authoring
            uses sqlite
            Tenant: public entity key(Alias) { Alias: Text unique }
            Westline: public seed {
              Tenant natural Alias { Alias: "westline" }
            }
            """;
        var compiled = Compile(("authoring.poly", marked));
        await Assert.That(ErrorCodes(compiled)).Contains(DomainModelDiagnosticCodes.VisibilityUnsupported).Because(Diagnostics(compiled));
    }

    [Test]
    public async Task Seed_RoundTripsModelAndPrinter() {
        var analyzed = Compile(("authoring.poly", Authoring), ("bff.poly", Bff));
        await Assert.That(analyzed.Succeeded).IsTrue().Because(Diagnostics(analyzed));
        var domain = File(analyzed, "authoring.poly").Domain!;
        await Assert.That(domain.Seeds.Count).IsEqualTo(1);
        var seed = domain.Seeds.Single();
        await Assert.That(seed.Name).IsEqualTo("Westline");
        await Assert.That(seed.Records.Count).IsEqualTo(2);
        await Assert.That(seed.Records[0].NaturalKey.ToList()).IsEquivalentTo(new[] { "Alias" });
        await Assert.That(seed.Records[1].Fields.Single(field => field.Name == "tenant").Value.ReferenceEntity)
            .IsEqualTo("Tenant");
        await Assert.That(seed.Records[1].Fields.Single(field => field.Name == "tenant").Value.ReferenceKey!.Single())
            .IsEqualTo("westline");

        var printed = new DomainDslPrinter().Print(domain);
        await Assert.That(printed).Contains("Westline: seed {");
        await Assert.That(printed).Contains("  Tenant natural Alias {");
        await Assert.That(printed).Contains("    Alias: \"westline\"");
        await Assert.That(printed).Contains("    tenant: Tenant(\"westline\")");
        var reparsed = Compile(("authoring.poly", printed), ("bff.poly", Bff));
        await Assert.That(reparsed.Succeeded).IsTrue().Because(Diagnostics(reparsed));
        await Assert.That(File(reparsed, "authoring.poly").Domain!.Seeds.Single().Records.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Seed_FailsClosedOnUnknownFieldMissingRequiredWrongLiteralAndDuplicateKey() {
        const string bad = """
            domain Authoring
            uses sqlite
            Tenant: public entity key(Alias) {
              Alias: Text unique length(1, 34)
              Name: Text
            }
            Broken: seed {
              Tenant natural Alias {
                Alias: "westline"
              }
              Tenant natural Alias {
                Alias: "westline"
                Name: 5
                Missing: "x"
              }
            }
            """;
        var compiled = Compile(("authoring.poly", bad));
        var codes = ErrorCodes(compiled);
        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.SeedValueMismatch);
        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.SeedUnknownEntityOrField);
        await Assert.That(codes).Contains(DomainModelDiagnosticCodes.SeedDependency);
    }

    [Test]
    public async Task Seed_FailsClosedOnMissingStorageMissingReferenceAndCycle() {
        const string noStorage = """
            domain Authoring
            uses http
            Tenant: public entity key(Alias) {
              Alias: Text unique
            }
            Demo: seed {
              Tenant natural Alias { Alias: "a" }
            }
            """;
        await Assert.That(ErrorCodes(Compile(("authoring.poly", noStorage))))
            .Contains(DomainModelDiagnosticCodes.SeedInvalid);

        const string cycle = """
            domain Authoring
            uses sqlite
            Node: public entity key(Code) {
              Code: Text unique
              other: Node optional
            }
            Loop: seed {
              Node natural Code {
                Code: "a"
                other: Node("b")
              }
              Node natural Code {
                Code: "b"
                other: Node("a")
              }
            }
            """;
        var cyclic = Compile(("authoring.poly", cycle));
        await Assert.That(ErrorCodes(cyclic)).Contains(DomainModelDiagnosticCodes.SeedDependency);

        const string dangling = """
            domain Authoring
            uses sqlite
            Tenant: public entity key(Alias) { Alias: Text unique }
            Project: public entity key(Alias) {
              Alias: Text unique
              tenant: Tenant
            }
            Broken: seed {
              Project natural Alias {
                tenant: Tenant("missing")
                Alias: "p1"
              }
            }
            """;
        await Assert.That(ErrorCodes(Compile(("authoring.poly", dangling))))
            .Contains(DomainModelDiagnosticCodes.SeedDependency);
    }

    [Test]
    public async Task Seed_RequiresUniqueNaturalKeyAndNormalizesDuplicatesAndFailClosedWithoutHost() {
        const string nonUnique = """
            domain Authoring
            uses sqlite
            Tenant: public entity key(Id) {
              Id: Text unique
              Name: Text
            }
            Demo: seed {
              Tenant natural Name {
                Id: "t1"
                Name: "same"
              }
            }
            """;
        await Assert.That(ErrorCodes(Compile(("authoring.poly", nonUnique))))
            .Contains(DomainModelDiagnosticCodes.SeedInvalid);

        const string duplicate = """
            domain Authoring
            uses sqlite
            Tenant: public entity key(Code) {
              Code: Number unique
              Name: Text
            }
            A: seed {
              Tenant natural Code {
                Code: 1
                Name: "first"
              }
            }
            B: seed {
              Tenant natural Code {
                Code: 1.0
                Name: "second"
              }
            }
            """;
        await Assert.That(ErrorCodes(Compile(("authoring.poly", duplicate))))
            .Contains(DomainModelDiagnosticCodes.SeedDependency);

        const string unhosted = """
            domain Authoring
            uses sqlite
            Tenant: public entity key(Alias) {
              Alias: Text unique
            }
            Demo: seed {
              Tenant natural Alias { Alias: "a" }
            }
            """;
        var unhostedCompiled = Compile(("authoring.poly", unhosted));
        await Assert.That(unhostedCompiled.Succeeded).IsFalse();
        await Assert.That(ErrorCodes(unhostedCompiled)).Contains("DSL0004");
    }
}
