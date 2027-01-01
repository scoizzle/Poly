using Poly.Compilation;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1646 / #1662: a generated *Actions handler takes an entity-reference action or root-Create
/// parameter as its target's route key, loads the tracked target (and the navigations read through
/// it) in its own DbContext, and fails closed with MissingTarget/Required. The HTTP endpoint
/// forwards the DTO key once.
/// </summary>
public sealed class EntityReferenceHandlerGenerationTests {
    private const string RootCreateFixture = """
        domain RootCreateRef
        uses sqlite
        uses http

        SeedOwner: public entity key(Id) {
          Id: Text unique prefixed("own_")
          active: Boolean default(true)
        }

        ProcedureSeed: public entity key(Id) {
          Id: Text unique prefixed("seed_")
          owner: SeedOwner
          procedureName: Text length(1, 64)
        }

        ExtractedAction: public entity key(Id) {
          Id: Text unique prefixed("xact_")
          proposalKey: Text unique length(1, 64)
          procedureName: Text length(1, 1024)
          seed: ProcedureSeed
          HasActiveOwner: policy { seed owner active }
          Draft: stage require HasActiveOwner { }
        }
        """;

    private const string Fixture = """
        domain EntityRefGen
        uses sqlite
        uses http

        Entitlement: public entity key(Id) {
          Id: Text unique prefixed("ent_")
          tenant: Tenant
        }

        Tenant: public entity key(Id) {
          Id: Text unique prefixed("ten_")
          ledgers: many Ledger
          Open: public action (entitlementRef: Entitlement) -> Ledger
            require entitlementRef tenant Id == Id
          {
            create in ledgers { entitlement: entitlementRef }
          }
        }

        Ledger: public entity key(Id) {
          Id: Text unique prefixed("led_")
          entitlement: Entitlement
          tenant: Tenant
        }
        """;

    private static string HandlerSource(string fixture = Fixture, string fileName = "EntityRefGenHandlers.cs") {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(fixture, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(string.Join("; ", result.Errors ?? []));
        return result.Files!.Single(file => file.FileName == fileName).Source;
    }

    private static string ProgramSource(string fixture = Fixture) {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(fixture, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(string.Join("; ", result.Errors ?? []));
        return result.Files!.Single(file => file.FileName == "Program.cs").Source;
    }

    private static string MethodSource(string source, string signature, string nextSignature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Could not locate {signature}.");
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        return source[start..(end < 0 ? source.Length : end)];
    }

    [Test]
    public async Task ActionHandler_TakesEntityRefAsKey_LoadsTrackedTargetAndReadNavigation() {
        var handlers = HandlerSource();
        var open = MethodSource(handlers, "OpenAsync(string id", "\n    }\n");
        await Assert.That(open).Contains("OpenAsync(string id, string? entitlementRefId, CancellationToken ct = default)");
        await Assert.That(open).DoesNotContain("Entitlement entitlementRef");
        await Assert.That(open).Contains("Tenant.__ValidateOpen(entitlementRefId)");
        await Assert.That(open).Contains(
            "var entitlementRef = await _db.Entitlements.Include(x => x.Tenant).SingleOrDefaultAsync(x => x.Id == entitlementRefId, ct).ConfigureAwait(false);");
        await Assert.That(open).Contains("DomainResult<Ledger>.Failure(DomainFailure.MissingTarget(\"Entitlement not found.\", \"Entitlement.id\", null, \"EntityRefGen.Entitlement.id.MissingTarget\"))");
        await Assert.That(open).Contains("var result = entity.Open(entitlementRef);");
        var tenant = HandlerSource(Fixture, "Tenant.cs");
        await Assert.That(tenant).Contains("DomainFailure.Required(\"'entitlementRef' is required.\", \"Tenant.Open\", null, \"EntityRefGen.Tenant.Open.entitlementRef.Required\")");
    }

    [Test]
    public async Task ActionEndpoint_PassesKeyOnce_AndMapsMissingReferenceTo404() {
        var program = ProgramSource();
        var route = MethodSource(program, "app.MapPost(\"/api/tenants/{id}/open\"", "\n});");
        await Assert.That(route).Contains("var result = await actions.HttpRouteOpenAsync(id, dto.EntitlementRefId).ConfigureAwait(false);");
        await Assert.That(route).Contains("result.Error!.Kind == DomainFailureKind.MissingTarget");
        await Assert.That(route).Contains("return StatusProblem(404, \"Not Found\", result.Error!.Message, result.Error!.Code);");
        await Assert.That(route).DoesNotContain("await db.Entitlements");
        await Assert.That(route).DoesNotContain("var entitlementRef");

        var handlers = HandlerSource();
        var routeHandler = MethodSource(handlers, "HttpRouteOpenAsync(string id", "\n    }\n");
        await Assert.That(routeHandler).Contains("if (entitlementRefId == null)");
        await Assert.That(routeHandler).Contains(
            "return DomainResult<Ledger>.Failure(DomainFailure.MissingTarget(\"Entitlement not found\", null, null, \"entityrefgen.entitlement_not_found\"));");
        await Assert.That(routeHandler).Contains(
            "var entitlementRef = await _db.Entitlements.Include(x => x.Tenant).SingleOrDefaultAsync(x => x.Id == entitlementRefId, ct).ConfigureAwait(false);");
        await Assert.That(routeHandler).DoesNotContain("Entitlement entitlementRef");
    }

    [Test]
    public async Task RootCreateHandler_TakesSeedKey_LoadsTrackedSeedAndReadNavigation() {
        var handlers = HandlerSource(RootCreateFixture, "RootCreateRefHandlers.cs");
        var create = MethodSource(handlers, "CreateAsync(string proposalKey", "\n    }\n");
        await Assert.That(create).Contains("CreateAsync(string proposalKey, string procedureName, string? seedId, CancellationToken ct = default)");
        await Assert.That(create).DoesNotContain("ProcedureSeed seed");
        await Assert.That(create).Contains("if (seedId == null)");
        await Assert.That(create).Contains("DomainFailure.Required(\"'seed' is required.\", \"ExtractedAction.seed\", null, \"RootCreateRef.ExtractedAction.seed.Required\")");
        await Assert.That(create).Contains("var seed = await _db.ProcedureSeeds.Include(x => x.Owner).SingleOrDefaultAsync(x => x.Id == seedId, ct).ConfigureAwait(false);");
        await Assert.That(create).Contains("DomainFailure.MissingTarget(\"ProcedureSeed not found.\", \"ProcedureSeed.id\", null, \"RootCreateRef.ProcedureSeed.id.MissingTarget\")");
        await Assert.That(create).Contains("ExtractedAction.Create(proposalKey!, procedureName!, seed)");
    }

    [Test]
    public async Task RootCreateEndpoint_PassesSeedKeyOnce_AndMapsMissingSeedTo404() {
        var program = ProgramSource(RootCreateFixture);
        var route = MethodSource(program, "app.MapPost(\"/api/extractedactions\"", "\n});");
        await Assert.That(route).Contains("var extractedActionResult = await actions.CreateAsync(dto.ProposalKey!, dto.ProcedureName!, dto.SeedId);");
        await Assert.That(route).Contains("extractedActionResult.Error!.Kind == DomainFailureKind.MissingTarget");
        await Assert.That(route).Contains("return StatusProblem(404, \"Not Found\", extractedActionResult.Error!.Message, extractedActionResult.Error!.Code);");
        await Assert.That(route).DoesNotContain("db.ProcedureSeeds");
        await Assert.That(route).DoesNotContain("var seed");
    }
}