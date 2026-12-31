using Poly.Compilation;
using Poly.DomainModeling.Analysis;
using Poly.DomainModeling.Compile;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;
using Poly.Extensions.Storage.Sqlite;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Generated workspace Host integration starts PolyRuntimeTracing spans around cross-domain
/// access-adapter calls and boundary outbox drains, completing success, failure and exception
/// outcomes without tagging field values or user-supplied text.
/// </summary>
public sealed class WorkspaceTracingCodegenTests {
    private sealed class AltStoreLibrary : IDomainLibrary, IStoreVendorLibrary, ILibrarySelectionRuleProvider {
        public string Id => "altstore";
        public string StoreVendorId => "altstore";

        public void Register(SessionBuilder builder) =>
            new SqliteLibrary(new DbContextArtifactContributor()).Register(builder);

        public IReadOnlyList<ILibrarySelectionRule> SelectionRules => [StorageLibrarySelectionRule.Instance];
    }

    private const string Billing = """
        domain Billing
        uses sqlite

        Account: internal entity key(Id) {
          Id: Text
          Active: Boolean default(true)
        }

        Entitlement: internal entity key(Id) {
          Id: Text
          Title: Text default("")
          Limit: Number default(0)
          account: Account
          Positive: policy { Limit > 0 }
          OwnerActive: policy { account.Active }
          Bump: internal action { assign Limit to Limit + 1 }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses sqlite
        uses billing

        Quota: entity key(Id) {
          Id: Text
          entitlement: Entitlement optional
          Flag: Boolean default(false)
          Last: Text default("")
          ReadLimit: action {
            assign Flag to entitlement.Positive
            assign Flag to entitlement.OwnerActive
            assign Last to entitlement.Title
            invoke entitlement.Bump
          }
        }
        """;

    private const string Producer = """
        domain Producer
        uses sqlite

        Run: internal entity key(Id) {
          Id: Text
          Title: Text default("")
          Draft: stage {
            Publish: internal action { transition to Published }
          }
          Published: stage { }
        }
        """;

    private const string BoundaryConsumer = """
        domain Consumer
        uses altstore
        uses producer

        Tracker: entity key(Id) {
          Id: Text length(1, 64)
          run: Run optional
          flag: Boolean default(false)
          seen: Text length(0, 128) default("")
          when run Published as r {
            assign flag to true
            assign seen to r Title
          }
        }
        """;

    private static WorkspaceCompileResult Compile(
        IReadOnlyList<WorkspaceDocument> documents,
        bool altStore = false) {
        var catalog = altStore ? ProductCatalog.Catalog.With(new AltStoreLibrary()) : ProductCatalog.Catalog;
        var compiled = HostCompilation.CreateWorkspaceCompiler(catalog, ProductCatalog.ImplicitIds).Compile(documents);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(d => d.IsError).Select(d => $"{d.Code}: {d.Message}")));
        return compiled;
    }

    private static IReadOnlyList<(string FileName, string Source)> GenerateFiles(WorkspaceCompileResult compiled, WorkspaceCSharpPlan plan) {
        var files = new List<(string FileName, string Source)>();
        foreach (var unit in compiled.Documents) {
            foreach (var file in unit.Files.Where(file => file.FileName != "Poly.Runtime.cs"))
                files.Add(($"{unit.DomainName}/{file.FileName}", file.Source));
        }
        foreach (var file in plan.Files.Where(file => file.RelativePath.EndsWith(".cs", StringComparison.Ordinal)))
            files.Add((file.RelativePath, file.Text));
        return files;
    }

    [Test]
    public async Task AccessAdapters_EmitCrossDomainTracingForActionsFieldsAndPolicies_AndCompile() {
        var compiled = Compile([
            new WorkspaceDocument("billing.poly", Billing),
            new WorkspaceDocument("mcp.poly", Mcp),
        ]);
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;

        await Assert.That(integration).Contains(
            "System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)");
        await Assert.That(integration).Contains("PolyRuntimeTracing.IsEnabled()");
        await Assert.That(integration).Contains(
            "? PolyRuntimeTracing.TraceCrossDomainCallAsync(\"Billing\", \"Entitlement\", \"Bump\", ct, () => BumpAsyncCore(Id, ct))");
        await Assert.That(integration).Contains(": BumpAsyncCore(Id, ct);");
        await Assert.That(integration).Contains(
            "private async Task<DomainResult> BumpAsyncCore(string Id, CancellationToken ct = default)");
        await Assert.That(integration).Contains(
            "PolyRuntimeTracing.TraceCrossDomainCallAsync(\"Billing\", \"Entitlement\", \"Title\", ct, () =>");
        await Assert.That(integration).Contains(
            "PolyRuntimeTracing.TraceCrossDomainCallAsync(\"Billing\", \"Entitlement\", \"Positive\", ct, () =>");
        await Assert.That(integration).Contains(
            "PolyRuntimeTracing.TraceCrossDomainCallAsync(\"Billing\", \"Entitlement\", \"OwnerActive\", ct, () =>");
        await Assert.That(integration).Contains("return __cached!;");
        await Assert.That(integration).Contains(
            "return DomainResult<bool>.Success(row.Positive());");
        await Assert.That(integration).Contains("return __result;");
        await Assert.That(integration).Contains(
            "return DomainResult<string>.Success(row.Title);");
        await Assert.That(integration).DoesNotContain("__activity");
        await Assert.That(integration).DoesNotContain("catch (Exception __exception)");
        await Assert.That(integration).DoesNotContain("PolyRuntimeTracing.Complete(");

        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors(
            "AccessAdapterTracingGenerated", GenerateFiles(compiled, plan));
        await Assert.That(diagnostics).IsEmpty().Because(string.Join("\n", diagnostics.Take(20)));
    }

    [Test]
    public async Task BoundaryAdapterDrainAsync_EmitsOutboxDrainTracing_AndCompiles() {
        var compiled = Compile([
            new WorkspaceDocument("producer.poly", Producer),
            new WorkspaceDocument("consumer.poly", BoundaryConsumer),
        ], altStore: true);
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;

        await Assert.That(integration).Contains(
            "using var activity = PolyRuntimeTracing.StartOutboxDrain(\"Producer\", \"Run\", \"");
        await Assert.That(integration).Contains(
            "if (activity.Activity is not null)");
        await Assert.That(integration).Contains(
            "var failedDelivery = deliveries.FirstOrDefault(delivery => !delivery.Succeeded);");
        await Assert.That(integration).Contains(
            "activity.CompleteOutcome(failedDelivery is null ? null : failedDelivery.Failure?.Kind.ToString() ?? \"failure\");");
        await Assert.That(integration).DoesNotContain("__activity");
        await Assert.That(integration).DoesNotContain("__failedDelivery");
        await Assert.That(integration).DoesNotContain("catch (Exception __exception)");
        await Assert.That(integration).DoesNotContain("PolyRuntimeTracing.Complete(");
        await Assert.That(integration).Contains(
            "public async Task<IReadOnlyList<SubscriptionOutboxDelivery>> DrainAsync(IReadOnlySet<string> skipIdempotencyKeys, CancellationToken ct = default)");

        var diagnostics = ExportedCSharp.CompileWithWarningsAsErrors(
            "BoundaryAdapterTracingGenerated", GenerateFiles(compiled, plan));
        await Assert.That(diagnostics).IsEmpty().Because(string.Join("\n", diagnostics.Take(20)));
    }
}