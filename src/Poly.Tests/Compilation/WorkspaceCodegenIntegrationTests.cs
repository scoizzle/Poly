using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Extensions.CSharp;
using Poly.Tests.Hosting;

namespace Poly.Tests.Compilation;

/// <summary>
/// Workspace codegen regressions #1545/#1546/#1547: public domain API in workspace projects,
/// one shared runtime project/source, Contracts-owned types with matching enum nullability,
/// and the generated typed Host wiring for both operations and synchronous events.
/// </summary>
public sealed class WorkspaceCodegenIntegrationTests {
    private const string Billing = """
        domain Billing

        Meter: public enum { Documents, Writes }

        UsageCharge: public value {
          Meter: Meter
          Quantity: Number
        }

        Entitlement: public entity key(Id) {
          Id: Text
          Limit: Number
          View: public action (request: UsageCharge) { }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses billing

        Quota: entity {
          Id: Text
          entitlement: Entitlement optional
          LastLimit: Number default(0)
          Check: action (request: UsageCharge) {
            assign LastLimit to 5
            invoke entitlement.View(request: request)
          }
        }
        """;

    private static WorkspaceCompiler Workspace() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static CompileResult Document(WorkspaceCompileResult result, string name) =>
        result.Documents.Single(document => Path.GetFileName(document.File) == name);

    [Test]
    public async Task WorkspaceCompile_NonPublicDomainApi_EmitsPublicEntitiesFactoriesActionsAndDbContext() {
        const string limits = """
            domain Limits

            Kind: public enum { Soft, Hard }

            ResourceLimits: public entity key(Id) {
              Id: Text
              Max: Number
              Evaluate: action (entityCount: Number) { }
            }

            Hidden: entity {
              Name: Text
              Note: action { }
            }
            """;
        var workspace = Workspace().Compile([new WorkspaceDocument("limits.poly", limits)]);
        await Assert.That(workspace.Succeeded).IsTrue().Because(
            string.Join("; ", workspace.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var unit = Document(workspace, "limits.poly");
        string Source(string fileName) => unit.Files.Single(file => file.FileName == fileName).Source;

        await Assert.That(Source("ResourceLimits.cs")).Contains("public static DomainResult<ResourceLimits> Create(");
        await Assert.That(Source("ResourceLimits.cs")).Contains("public DomainResult Evaluate(");
        await Assert.That(Source("Hidden.cs")).Contains("public class Hidden");
        await Assert.That(Source("LimitsDbContext.cs")).Contains("public class LimitsDbContext");

        var single = HostCompilation.CreateCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile(limits, "limits.poly");
        await Assert.That(single.Succeeded).IsTrue().Because(
            string.Join("; ", single.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var singleResource = single.Files.Single(file => file.FileName == "ResourceLimits.cs").Source;
        await Assert.That(singleResource).Contains("internal DomainResult Evaluate(");
        await Assert.That(single.Files.Single(file => file.FileName == "Hidden.cs").Source)
            .Contains("internal class Hidden");
        await Assert.That(single.Files.Single(file => file.FileName == "Hidden.cs").Source)
            .Contains("internal static DomainResult<Hidden> Create(");
    }

    [Test]
    public async Task WorkspacePlan_OneSharedRuntime_ContractEnumNullability_AndTypedHostWiring() {
        const string workspaceSourceBilling = Billing;
        var compiled = Workspace().Compile([
            new WorkspaceDocument("billing.poly", workspaceSourceBilling),
            new WorkspaceDocument("mcp.poly", Mcp),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var paths = plan.Files.Select(file => file.RelativePath).ToList();
        await Assert.That(paths).Contains("Poly.Runtime/Poly.Runtime.csproj");
        await Assert.That(paths).Contains("Poly.Runtime/Poly.Runtime.cs");
        await Assert.That(paths.Count(path => path.EndsWith("Poly.Runtime.cs", StringComparison.Ordinal))).IsEqualTo(1);
        var runtime = plan.Files.Single(file => file.RelativePath == "Poly.Runtime/Poly.Runtime.cs").Text;
        await Assert.That(runtime).Contains("class DateTimeInstant");
        await Assert.That(runtime).Contains("public static DateTime ToUtc(DateTime value)");
        await Assert.That(plan.Files.Single(file => file.RelativePath == "PolyWorkspace.slnx").Text)
            .Contains("Poly.Runtime/Poly.Runtime.csproj");

        await Assert.That(plan.Files.Single(file => file.RelativePath == "Contracts/Contracts.csproj").Text)
            .Contains("../Poly.Runtime/Poly.Runtime.csproj");
        var billingContract = plan.Files.Single(file => file.RelativePath == "Contracts/Billing.cs").Text;
        await Assert.That(billingContract)
            .Contains("public required Meter? Meter { get; init; }");
        await Assert.That(billingContract).Contains("public required long Quantity { get; init; }");
        await Assert.That(billingContract).Contains("public interface IBillingEntitlementAccess");
        await Assert.That(billingContract).Contains("Task<DomainResult> ViewAsync(string Id, UsageCharge request, CancellationToken ct = default);");

        var host = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceHost.cs").Text;
        await Assert.That(host).DoesNotContain("OperationsAdapter");
        await Assert.That(host).DoesNotContain("EventDispatcher");
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).DoesNotContain("BillingContractOperations");
        await Assert.That(integration).Contains("public sealed class BillingEntitlementAccessAdapter : global::Poly.Generated.Billing.IBillingEntitlementAccess");
        await Assert.That(integration).Contains("public BillingEntitlementAccessAdapter(Func<global::Billing.BillingDbContext> dbContextFactory)");
        await Assert.That(integration).Contains("PolyRuntimeStorage.JoinAmbientTransaction(db);");
        await Assert.That(integration).DoesNotContain("OperationsAdapter");
        await Assert.That(integration).DoesNotContain("AttachTo(");
    }

    [Test]
    public async Task ProjectOutput_WorkspaceProjection_RemovesRuntimeAndContractDuplicates_AddsAliasesAndRefs() {
        var compiled = Workspace().Compile([
            new WorkspaceDocument("billing.poly", Billing),
            new WorkspaceDocument("mcp.poly", Mcp),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var aliasesByDomain = WorkspaceCSharpGenerator.ContractAliasesByDomain(compiled.Documents);
        var aliases = aliasesByDomain["Mcp"];
        await Assert.That(aliases["Meter"]).IsEqualTo("global::Poly.Generated.Billing.Meter");
        await Assert.That(aliases["UsageCharge"]).IsEqualTo("global::Poly.Generated.Billing.UsageCharge");
        await Assert.That(aliases["IBillingEntitlementAccess"]).IsEqualTo("global::Poly.Generated.Billing.IBillingEntitlementAccess");

        var unit = Document(compiled, "mcp.poly");
        var directory = HostingTestSupport.TempDir();
        var plan = ProjectOutput.Plan(
            unit,
            directory,
            workspace: new WorkspaceDomainProjection(
                ["../Poly.Runtime/Poly.Runtime.csproj", "../Contracts/Contracts.csproj"],
                aliases.Keys.ToHashSet(StringComparer.Ordinal),
                aliases));
        var output = plan switch {
            ProjectOutput planned => planned,
            ProjectOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
            _ => throw new InvalidOperationException("Unreachable output plan."),
        };
        output.Write();

        var domainDirectory = Path.Combine(directory, "Mcp");
        await Assert.That(File.Exists(Path.Combine(domainDirectory, "Poly.Runtime.cs"))).IsFalse();
        // Every scaffolding type was contract-owned, so no empty Poly.Types.cs is emitted (#1582).
        await Assert.That(File.Exists(Path.Combine(domainDirectory, "Poly.Types.cs"))).IsFalse();
        var aliasesFile = File.ReadAllText(Path.Combine(domainDirectory, "GlobalUsings.cs"));
        await Assert.That(aliasesFile).Contains("global using Meter = global::Poly.Generated.Billing.Meter;");
        await Assert.That(aliasesFile).Contains("global using UsageCharge = global::Poly.Generated.Billing.UsageCharge;");
        await Assert.That(aliasesFile).Contains("global using IBillingEntitlementAccess = global::Poly.Generated.Billing.IBillingEntitlementAccess;");
        var project = File.ReadAllText(Path.Combine(domainDirectory, "Mcp.csproj"));
        await Assert.That(project).Contains("../Poly.Runtime/Poly.Runtime.csproj");
        await Assert.That(project).Contains("../Contracts/Contracts.csproj");
    }

    [Test]
    public async Task WorkspaceCompile_SkipsPerDomainRuntimeSource_WhileStandaloneEmitKeepsIt() {
        var compiled = Workspace().Compile([
            new WorkspaceDocument("billing.poly", Billing),
            new WorkspaceDocument("mcp.poly", Mcp),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        foreach (var unit in compiled.Documents) {
            await Assert.That(unit.Files.Any(file => file.FileName == "Poly.Runtime.cs")).IsFalse();
            await Assert.That(unit.Catalog!.ToText()).DoesNotContain("Poly.Runtime.cs");
        }

        var single = HostCompilation.CreateCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds)
            .Compile(Billing, "billing.poly");
        await Assert.That(single.Succeeded).IsTrue().Because(
            string.Join("; ", single.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        await Assert.That(single.Files!.Any(file => file.FileName == "Poly.Runtime.cs")).IsTrue();
        await Assert.That(single.Catalog!.ToText()).Contains("Poly.Runtime.cs");
        await Assert.That(CSharpEmit.RuntimeSource()).IsSameReferenceAs(CSharpEmit.RuntimeSource());
    }
}
