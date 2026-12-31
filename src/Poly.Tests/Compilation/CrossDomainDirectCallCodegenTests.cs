using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Direct cross-domain access prints async C# in domains, Contracts, handlers and the generated Host:
/// the VM module stays synchronous, the generated host awaits access interface calls, joins shared
/// transactions for mutating calls, and introduces no blocking bridges.
/// </summary>
public sealed class CrossDomainDirectCallCodegenTests {
    private const string Billing = """
        domain Billing
        uses sqlite

        Meter: internal enum { Documents, Writes }

        UsageCharge: internal value {
          Meter: Meter
          Quantity: Number
        }

        Entitlement: internal entity key(Id) {
          Id: Text
          Limit: Number default(0)
          Title: Text default("")
          Positive: policy { Limit > 0 }
          View: internal action (request: UsageCharge) { }
          Bump: internal action { assign Limit to Limit + 1 }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses sqlite
        uses billing

        Quota: entity {
          Id: Text
          entitlement: Entitlement optional
          Last: Text default("")
          LimitCopy: Number default(0)
          Flag: Boolean default(false)
          LinkPositive: policy { entitlement.Limit > 0 }
          ReadLimit: action {
            assign Last to entitlement.Title
            assign LimitCopy to entitlement.Limit
            if (entitlement.Positive) { assign Flag to true }
          }
          Guard: action require LinkPositive { assign Flag to true }
          Mutate: action {
            invoke entitlement.Bump
          }
        }
        """;

    private static WorkspaceCompileResult Compile() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("billing.poly", Billing),
                new WorkspaceDocument("mcp.poly", Mcp),
            ]);

    private static CompileResult Document(WorkspaceCompileResult result, string name) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == name);

    [Test]
    public async Task DirectCrossDomain_ContractsDomainsHandlersAndHost_AreAsync_NoBlockingBridges() {
        var compiled = Compile();
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);

        var billingContract = plan.Files.Single(file => file.RelativePath == "Contracts/Billing.cs").Text;
        await Assert.That(billingContract).Contains("public interface IBillingEntitlementAccess");
        await Assert.That(billingContract).DoesNotContain("ViewAsync");
        await Assert.That(billingContract).Contains(
            "Task<DomainResult> BumpAsync(string Id, CancellationToken ct = default);");
        await Assert.That(billingContract).Contains(
            "Task<DomainResult<long>> ReadLimitAsync(string Id, CancellationToken ct = default);");
        await Assert.That(billingContract).Contains(
            "Task<DomainResult<bool>> CheckPositiveAsync(string Id, CancellationToken ct = default);");

        var quota = Document(compiled, "mcp.poly").Files.Single(file => file.FileName == "Quota.cs").Source;
        await Assert.That(quota).Contains("public async Task<DomainResult> ReadLimitAsync(");
        await Assert.That(quota).Contains(
            "await billingEntitlementAccess.ReadTitleAsync(this.EntitlementId!, ct)");
        await Assert.That(quota).Contains(
            "await billingEntitlementAccess.CheckPositiveAsync(this.EntitlementId!, ct)");
        await Assert.That(quota).Contains("public async Task<DomainResult> MutateAsync(");
        await Assert.That(quota).Contains("await billingEntitlementAccess.BumpAsync(this.EntitlementId!, ct)");
        await Assert.That(quota).Contains("public async Task<bool> LinkPositiveAsync(");
        await Assert.That(quota).DoesNotContain("__BindOperation_");

        var handlers = Document(compiled, "mcp.poly").Files.Single(file => file.FileName == "McpHandlers.cs").Source;
        await Assert.That(handlers).Contains(
            "public QuotaActions(McpDbContext db, IBillingEntitlementAccess billingEntitlementAccess)");
        await Assert.That(handlers).Contains("ArgumentNullException.ThrowIfNull(billingEntitlementAccess);");
        await Assert.That(handlers).Contains("PolyRuntimeStorage.JoinAmbientTransaction(_db);");
        await Assert.That(handlers).Contains("PolyRuntimeStorage.RunCommitGroupTransactionAsync(_db, async () =>");
        await Assert.That(handlers).Contains("await entity.MutateAsync(_billingEntitlementAccess, ct).ConfigureAwait(false);");
        await Assert.That(handlers).Contains("await entity.LinkPositiveAsync(_billingEntitlementAccess, ct).ConfigureAwait(false)");

        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains(
            "public sealed class BillingEntitlementAccessAdapter : global::Poly.Generated.Billing.IBillingEntitlementAccess");
        await Assert.That(integration).Contains("PolyRuntimeStorage.JoinAmbientTransaction(db);");
        await Assert.That(integration).Contains("PolyRuntimeStorage.RequireAmbientTransaction(db, \"Entitlement.Bump\");");
        await Assert.That(integration).Contains(
            "PolyRuntimeStorage.RunCommitGroupTransactionAsync(db, async () => await actions.BumpAsync(Id, ct).ConfigureAwait(false), ct)");
        await Assert.That(integration).Contains(
            "public Task<DomainResult<string>> ReadTitleAsync(string Id, CancellationToken ct = default) =>");
        await Assert.That(integration).Contains(
            "private async Task<DomainResult<string>> ReadTitleAsyncCore(string Id, CancellationToken ct = default)");
        await Assert.That(integration).Contains("db.Set<global::Billing.Entitlement>()");
        await Assert.That(integration).Contains(".SingleOrDefaultAsync(x => x.Id == Id, ct)");
        await Assert.That(integration).Contains("return DomainResult<bool>.Success(row.Positive());");
        await Assert.That(integration).Contains(
            "PolyRuntimeTracing.TraceCrossDomainCallAsync(\"Billing\", \"Entitlement\", \"Positive\", ct, () =>");
        await Assert.That(integration).DoesNotContain("OperationsAdapter");

        var host = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceHost.cs").Text;
        await Assert.That(host).DoesNotContain("OperationsAdapter");
        await Assert.That(host).DoesNotContain("GetAwaiter().GetResult()");

        var generatedSources = plan.Files.Select(file => file.Text)
            .Concat(compiled.Documents.SelectMany(document => document.Files.Select(file => file.Source)))
            .ToList();
        foreach (var source in generatedSources) {
            await Assert.That(source).DoesNotContain("GetAwaiter().GetResult()");
            await Assert.That(source).DoesNotContain("__BindOperation_");
            await Assert.That(source).DoesNotContain("OperationContractResults");
            await Assert.That(source).DoesNotContain("OperationsAdapter");
        }

        // The generated workspace compiles with warnings as errors.
        var directory = HostingTestSupport.TempDir();
        var aliasesByDomain = WorkspaceCSharpGenerator.ContractAliasesByDomain(compiled.Documents);
        var mergedAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new List<(string FileName, string Source)>();
        foreach (var unit in compiled.Documents) {
            var domainName = unit.DomainName!;
            var aliases = aliasesByDomain[domainName];
            foreach (var (name, target) in aliases)
                mergedAliases.TryAdd(name, target);
            var output = ProjectOutput.Plan(unit, directory, workspace: new WorkspaceDomainProjection(
                ["../Poly.Runtime/Poly.Runtime.csproj", "../Contracts/Contracts.csproj"],
                aliases.Keys.ToHashSet(StringComparer.Ordinal), aliases)) switch {
                    ProjectOutput planned => planned,
                    ProjectOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
                    _ => throw new InvalidOperationException("Unexpected output plan."),
                };
            output.Write();
            foreach (var path in output.WrittenFiles.Where(file =>
                file.EndsWith(".cs", StringComparison.Ordinal)
                && !string.Equals(Path.GetFileName(file), "GlobalUsings.cs", StringComparison.Ordinal)))
                files.Add(($"{domainName}/{Path.GetFileName(path)}", File.ReadAllText(path)));
        }
        if (mergedAliases.Count > 0)
            files.Add(("GlobalUsings.cs", WorkspaceCSharpGenerator.ContractAliasSource(mergedAliases)));
        var workspace = WorkspaceOutput.Plan(compiled.Documents, directory) switch {
            WorkspaceOutput planned => planned,
            WorkspaceOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
            _ => throw new InvalidOperationException("Unexpected workspace plan."),
        };
        workspace.Write();
        foreach (var path in workspace.WrittenFiles.Where(file => file.EndsWith(".cs", StringComparison.Ordinal)))
            files.Add((Path.GetRelativePath(directory, path), File.ReadAllText(path)));
        var errors = ExportedCSharp.CompileWithWarningsAsErrors("CrossDomainDirectCallWorkspace", files);
        await Assert.That(errors).IsEmpty().Because(string.Join("\n", errors.Select(error => error.ToString())));
    }

    [Test]
    public async Task OutboundContractOperation_RemainsSurfaceExport_WithoutDeadOperationsInterface() {
        const string Billing = """
            domain Billing

            ChargeRequest: public value {
              Amount: Number
            }

            Ledger: public entity key(Id) {
              Id: Text
              Charge: public action (request: ChargeRequest) { }
            }
            """;
        const string Shop = """
            domain Shop
            uses billing

            Order: entity {
              Id: Text
              Pay: action (request: ChargeRequest) { }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("billing.poly", Billing),
                new WorkspaceDocument("shop.poly", Shop),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var billing = compiled.Documents.Single(document => Path.GetFileName(document.File) == "billing.poly");
        var contract = new Poly.DomainModeling.ContractFill.InternalDomainProducer().Produce(billing.Domain!);
        var endpoint = contract.Endpoints.Single();
        await Assert.That(endpoint.Name).IsEqualTo("Charge");
        await Assert.That(endpoint.Kind).IsEqualTo(Poly.DomainModeling.Ontology.Contract.ContractEndpointKind.Operation);
        await Assert.That(endpoint.Direction).IsEqualTo(Poly.DomainModeling.Ontology.Contract.ContractEndpointDirection.Outbound);

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var contracts = plan.Files.Single(file => file.RelativePath == "Contracts/Billing.cs").Text;
        await Assert.That(contracts).Contains("public readonly record struct ChargeRequest");
        await Assert.That(contracts).DoesNotContain("IBillingOperations");
        await Assert.That(contracts).DoesNotContain("is not bound in this workspace");
        var aliases = WorkspaceCSharpGenerator.ContractAliasesByDomain(compiled.Documents);
        await Assert.That(aliases.Values.SelectMany(map => map.Keys).Any(name => name.EndsWith("Operations", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task HttpHost_DirectCrossDomainAccess_RequiresAccessDependencyAtConstruction() {
        const string httpMcp = """
            domain Mcp
            uses sqlite
            uses http
            uses billing

            Quota: public entity {
              Id: Text
              entitlement: Entitlement optional
              Mutate: public action { invoke entitlement.Bump }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("billing.poly", Billing),
                new WorkspaceDocument("mcp.poly", httpMcp),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var mcpFiles = Document(compiled, "mcp.poly").Files;
        var handlers = mcpFiles.Single(file => file.FileName == "McpHandlers.cs").Source;
        await Assert.That(handlers).Contains(
            "public QuotaActions(McpDbContext db, IBillingEntitlementAccess billingEntitlementAccess)");
        await Assert.That(handlers).Contains("ArgumentNullException.ThrowIfNull(billingEntitlementAccess);");
        await Assert.That(handlers).DoesNotContain("IBillingEntitlementAccess? billingEntitlementAccess = null");
        await Assert.That(handlers).DoesNotContain("No IBillingEntitlementAccess is wired");

        // The standalone per-domain host explicitly composes an unavailable port instead of a null.
        var program = mcpFiles.Single(file => file.FileName == "Program.cs").Source;
        await Assert.That(program).Contains(
            "builder.Services.AddScoped<IBillingEntitlementAccess, UnavailableBillingEntitlementAccess>();");
        var standalone = mcpFiles.Single(file => file.FileName == "McpHostAccess.cs").Source;
        await Assert.That(standalone).Contains(
            "internal sealed class UnavailableBillingEntitlementAccess : IBillingEntitlementAccess");
        await Assert.That(standalone).Contains("DomainFailure.MissingHandler(");
        await Assert.That(standalone).DoesNotContain("? billingEntitlementAccess = null");
    }

    [Test]
    public async Task WorkspaceHost_AccessAdapterWithCrossDomainPort_ChecksPortAtComposition() {
        const string ledger = """
            domain Ledger
            uses sqlite

            Account: internal entity key(Id) {
              Id: Text
              Total: Number default(0)
              Add: internal action { assign Total to Total + 1 }
            }
            """;
        const string billing = """
            domain Billing
            uses sqlite
            uses ledger

            Entitlement: internal entity key(Id) {
              Id: Text
              account: Account optional
              Bump: internal action { invoke account.Add }
            }
            """;
        const string mcp = """
            domain Mcp
            uses sqlite
            uses http
            uses billing

            Quota: public entity {
              Id: Text
              entitlement: Entitlement optional
              Mutate: public action { invoke entitlement.Bump }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("ledger.poly", ledger),
                new WorkspaceDocument("billing.poly", billing),
                new WorkspaceDocument("mcp.poly", mcp),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains(
            "global::Poly.Generated.Ledger.ILedgerAccountAccess ledgerAccountAccess)");
        await Assert.That(integration).DoesNotContain("ILedgerAccountAccess?");
        await Assert.That(integration).DoesNotContain("ledgerAccountAccess = null");
        await Assert.That(integration).Contains("ArgumentNullException.ThrowIfNull(ledgerAccountAccess);");
    }
    [Test]
    public async Task DirectCrossDomain_TrimsAccessSurface_ThreadsCt_AndSkipsKeyFieldQuery() {
        const string mcp = """
            domain Mcp
            uses sqlite
            uses billing

            Quota: entity {
              Id: Text
              entitlement: Entitlement optional
              Last: Text default("")
              LastId: Text default("")
              Flag: Boolean default(false)
              ReadKey: action {
                assign LastId to entitlement.Id
                assign LastId to entitlement.Id
                assign LastId to entitlement.Id
              }
              ViewIt: action (request: UsageCharge) {
                invoke entitlement.View(request: request)
              }
              Mutate: action { invoke entitlement.Bump }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("billing.poly", Billing),
                new WorkspaceDocument("mcp.poly", mcp),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);

        var billingContract = plan.Files.Single(file => file.RelativePath == "Contracts/Billing.cs").Text;
        await Assert.That(billingContract).DoesNotContain("ReadIdAsync");
        await Assert.That(billingContract).DoesNotContain("CheckPositiveAsync");
        await Assert.That(billingContract).Contains(
            "Task<DomainResult> ViewAsync(string Id, UsageCharge request, CancellationToken ct = default);");

        var quota = Document(compiled, "mcp.poly").Files.Single(file => file.FileName == "Quota.cs").Source;
        await Assert.That(quota).Contains("public DomainResult ReadKey()");
        await Assert.That(quota).DoesNotContain("billingEntitlementAccess.ReadIdAsync");
        await Assert.That(quota).Contains(
            "public async Task<DomainResult> ViewItAsync(UsageCharge request, IBillingEntitlementAccess billingEntitlementAccess, CancellationToken ct = default)");
        await Assert.That(quota).Contains(
            "await billingEntitlementAccess.ViewAsync(this.EntitlementId!, request, ct)");
        await Assert.That(quota).Contains("public async Task<DomainResult> MutateAsync(IBillingEntitlementAccess billingEntitlementAccess, CancellationToken ct = default)");
        await Assert.That(quota).Contains("await billingEntitlementAccess.BumpAsync(this.EntitlementId!, ct)");

        var handlers = Document(compiled, "mcp.poly").Files.Single(file => file.FileName == "McpHandlers.cs").Source;
        await Assert.That(handlers).Contains("await entity.ViewItAsync(request, _billingEntitlementAccess, ct).ConfigureAwait(false)");
        await Assert.That(handlers).Contains("await entity.MutateAsync(_billingEntitlementAccess, ct).ConfigureAwait(false)");
        var viewHandler = handlers[handlers.IndexOf("ViewItAsync(string id", StringComparison.Ordinal)..];
        viewHandler = viewHandler[..viewHandler.IndexOf("\n    }\n", StringComparison.Ordinal)];
        await Assert.That(viewHandler).Contains("_db.Quotas.AsNoTracking().SingleOrDefaultAsync");
        var mutateHandler = handlers[handlers.IndexOf("MutateAsync(string id", StringComparison.Ordinal)..];
        mutateHandler = mutateHandler[..mutateHandler.IndexOf("\n    }\n", StringComparison.Ordinal)];
        await Assert.That(mutateHandler).DoesNotContain(".AsNoTracking()");

        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains("public sealed class BillingEntitlementAccessAdapter");
        await Assert.That(integration).DoesNotContain("CheckPositiveAsync");
        var nullGuard = integration.IndexOf("if (Id is null)", StringComparison.Ordinal);
        var openContext = integration.IndexOf("using var db = _dbContextFactory();", StringComparison.Ordinal);
        await Assert.That(nullGuard).IsGreaterThan(0);
        await Assert.That(openContext).IsGreaterThan(nullGuard);
        await Assert.That(integration).DoesNotContain("CrossDomainReadCache");
    }

    [Test]
    public async Task DirectCrossDomain_CompositeKeyPolicies_OnlyEmitReferencedByKeyQueriesAndAdapters() {
        const string producer = """
            domain Producer
            uses sqlite

            Seat: internal entity key(Org, Num) {
              Org: Text
              Num: Text
              Used: Number default(0)
              Available: policy { Used < 5 }
              Use: internal action { assign Used to Used + 1 }
            }

            RefDoc: internal entity key(A, B) {
              A: Text
              B: Text
              Sha: Text default("")
              Ok: policy { Length(Sha) > 0 }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Ticket: entity {
              Id: Text
              Flag: Boolean default(false)
              Check: action (seatRef: SeatRef) {
                if (seatRef.Available) { assign Flag to true }
              }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("producer.poly", producer),
                new WorkspaceDocument("consumer.poly", consumer),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var producerHandlers = Document(compiled, "producer.poly").Files
            .Single(file => file.FileName == "ProducerHandlers.cs").Source;
        await Assert.That(producerHandlers).DoesNotContain("AvailableByKeyAsync");
        await Assert.That(producerHandlers).DoesNotContain("OkByKeyAsync");
        var contracts = plan.Files.Single(file => file.RelativePath == "Contracts/Producer.cs").Text;
        await Assert.That(contracts).Contains("public interface IProducerSeatAccess");
        await Assert.That(contracts).DoesNotContain("IProducerRefDocAccess");
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains("ProducerSeatAccessAdapter");
        await Assert.That(integration).DoesNotContain("RefDocAccessAdapter");
    }

    [Test]
    public async Task WorkspaceWithOnlyCrossDomainActions_EmitsNoCrossDomainReadCache() {
        const string mcp = """
            domain Mcp
            uses sqlite
            uses billing

            Quota: entity {
              Id: Text
              entitlement: Entitlement optional
              Mutate: action { invoke entitlement.Bump }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("billing.poly", Billing),
                new WorkspaceDocument("mcp.poly", mcp),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var sources = plan.Files.Select(file => file.Text)
            .Concat(compiled.Documents.SelectMany(document => document.Files.Select(file => file.Source)))
            .ToList();
        foreach (var source in sources) {
            await Assert.That(source).DoesNotContain("CrossDomainReadCache");
            await Assert.That(source).DoesNotContain("CrossDomainReadScope");
            await Assert.That(source).DoesNotContain("BeginScope");
        }
    }

    [Test]
    public async Task WorkspaceScopesCacheOnlyForActionsThatReachAFieldOrPolicyRead() {
        const string mcp = """
            domain Mcp
            uses sqlite
            uses billing

            Quota: entity {
              Id: Text
              entitlement: Entitlement optional
              Last: Text default("")
              Flag: Boolean default(false)
              Read: action {
                assign Last to entitlement.Title
                if (entitlement.Positive) { assign Flag to true }
              }
              Bump: action { invoke entitlement.Bump }
            }
            """;
        var compiled = HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("billing.poly", Billing),
                new WorkspaceDocument("mcp.poly", mcp),
            ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var handlers = Document(compiled, "mcp.poly").Files
            .Single(file => file.FileName == "McpHandlers.cs").Source;
        string Handler(string name) {
            var body = handlers[handlers.IndexOf(name, StringComparison.Ordinal)..];
            return body[..body.IndexOf("\n    }\n", StringComparison.Ordinal)];
        }
        await Assert.That(Handler("ReadAsync(")).Contains("using (CrossDomainReadCache.BeginScope())");
        await Assert.That(Handler("BumpAsync(")).DoesNotContain("CrossDomainReadCache.BeginScope()");

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var runtime = plan.Files.Single(file => file.RelativePath == "Poly.Runtime/Poly.Runtime.cs").Text;
        await Assert.That(runtime).Contains("public static class CrossDomainReadCache");
        await Assert.That(runtime).Contains("CrossDomainReadCache.Invalidate();");
        await Assert.That(runtime).Contains("public static string CacheKey(");
        await Assert.That(runtime).Contains("public static bool TryGet<T>(");
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains("CrossDomainReadCache.CacheKey(");
        await Assert.That(integration).Contains("CrossDomainReadCache.TryGet<global::Billing.Entitlement>(");
        await Assert.That(integration).Contains("CrossDomainReadCache.Set(__cacheKey, __loaded)");
        await Assert.That(integration).Contains("CrossDomainReadCache.Invalidate()");
    }

}