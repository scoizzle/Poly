using System.Reflection;

using Poly.Compilation;
using Poly.DomainModeling.Lowering;
using Poly.DomainModeling.Runtime;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Wave 10 correctness: #1645 required navigation presence guards run before guards/policies/effects
/// that read the navigation, and #1655 every non-optional reference/Text action parameter is guarded
/// at entry in the entity method and mirrored in the generated handler before any query.
/// </summary>
public sealed class WorkspaceCodegenWave10Tests {
    private const string RequiredNav = """
        domain RequiredNav

        Meter: enum { Documents, Writes }

        Tenant: entity key(Id) {
          Id: Text
        }

        Entitlement: entity key(Id) {
          Id: Text
          limit: Number range(0, )
          tenant: Tenant
        }

        UsageLedger: entity key(Id) {
          Id: Text
          meter: Meter
          total: Number range(0, ) default(0)
          entitlement: Entitlement
          tenant: Tenant

          WithinLimit: policy { total <= entitlement limit }

          RecordUsage: action (quantity: Number)
            require quantity >= 1
            require total + quantity <= entitlement limit
          {
            assign total to total + quantity
          }

          CheckNamed: action () require WithinLimit { }

          // A required navigation read in an effect condition (the Principal.Authorize path).
          Compare: action (other: Tenant)
          {
            if (tenant Id == other Id) {
              assign total to total
            }
          }
        }
        """;

    private const string ContractForwarding = """
        domain Cutover

        CutoverPlan: public entity key(Id) {
          Id: Text
          Ready: Boolean
          IsReady: policy { Ready }
          CheckReady: public action (sliceNameText: Text) require IsReady { }
        }
        """;

    private const string Deployment = """
        domain Deployment
        uses cutover
        uses persistence

        DeploymentProfile: entity key(Id) {
          Id: Text unique
          cutover: CutoverPlan optional
          AskCutover: action (request: Text) {
            invoke cutover.CheckReady(sliceNameText: request)
          }
        }
        """;

    private const string DefaultedChildAndFlow = """
        domain TextFlow
        uses persistence

        Parent: entity key(Id) {
          Id: Text
          Last: Text default("")
          children: many Child

          Flow: action (detail: Text) { assign Last to detail }
          AddChild: action (label: Text) { create in children { label: label } }
        }

        Child: entity key(Id) {
          Id: Text unique prefixed("chi_")
          label: Text default("")
          parent: Parent
        }
        """;


    private const string StagePolicyNav = """
        domain StagePolicyNav

        Tenant: entity key(Id) {
          Id: Text
          active: Boolean default(true)
        }

        Ledger: entity key(Id) {
          Id: Text
          total: Number range(0, ) default(0)
          tenant: Tenant

          Touch: action {
            assign total to total + 1
          }

          TenantActive: policy { tenant active }

          Inactive: stage {
            Activate: action { transition to Active }
          }

          Active: stage require TenantActive {
            Deactivate: action { transition to Inactive }
          }
        }
        """;

    private const string BranchNav = """
        domain BranchNav

        Tenant: entity key(Id) {
          Id: Text
        }

        Child: entity { }

        Note: entity key(Id) {
          Id: Text
          label: Text default("")
          tenant: Tenant
          children: many Child

          CopyIf: action (take: Boolean) {
            if (take) {
              assign label to tenant Id
            }
          }

          Seed: action {
            create in children { }
          }

          CopyInLoop: action {
            for c in children {
              assign label to tenant Id
            }
          }
        }
        """;

    private static WorkspaceCompiler Workspace() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) {
        var compiled = Workspace().Compile(
            [.. documents.Select(document => new WorkspaceDocument(document.File, document.Source))]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        return compiled;
    }

    private static (Assembly Assembly, Dictionary<string, string> Files) CompileWorkspaceAssembly(
        WorkspaceCompileResult compiled, string? probeSource = null) {
        var directory = HostingTestSupport.TempDir();
        var aliasesByDomain = WorkspaceCSharpGenerator.ContractAliasesByDomain(compiled.Documents);
        var mergedAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new List<(string FileName, string Source)>();
        foreach (var unit in compiled.Documents) {
            var domainName = unit.DomainName!;
            var aliases = aliasesByDomain[domainName];
            foreach (var (name, target) in aliases)
                mergedAliases.TryAdd(name, target);
            var plan = ProjectOutput.Plan(
                unit,
                directory,
                projectReferences: null,
                workspace: new WorkspaceDomainProjection(
                    ["../Poly.Runtime/Poly.Runtime.csproj", "../Contracts/Contracts.csproj"],
                    aliases.Keys.ToHashSet(StringComparer.Ordinal),
                    aliases));
            var output = plan switch {
                ProjectOutput planned => planned,
                ProjectOutputRefusal refusal => throw new InvalidOperationException(refusal.Message),
                _ => throw new InvalidOperationException("Unexpected output plan."),
            };
            output.Write();
            foreach (var path in output.WrittenFiles.Where(path =>
                path.EndsWith(".cs", StringComparison.Ordinal)
                && !string.Equals(Path.GetFileName(path), "GlobalUsings.cs", StringComparison.Ordinal)))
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
        foreach (var path in workspace.WrittenFiles.Where(path => path.EndsWith(".cs", StringComparison.Ordinal)))
            files.Add((Path.GetRelativePath(directory, path), File.ReadAllText(path)));
        if (probeSource is not null)
            files.Add(("Wave10Probe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static async Task<string> RunProbe(Assembly assembly) {
        var result = assembly.GetType("Wave10Probe.Probe")!.GetMethod("Run")!.Invoke(null, null);
        if (result is Task<string> pending)
            return await pending;
        return result as string ?? "";
    }

    [Test]
    public async Task RequiredNavigationReadByGuardOrPolicy_ReturnsPositionedRequired_AndMatchesModuleSimulator() {
        var compiled = Compile(("requirednav.poly", RequiredNav));
        const string probe = """
            using System;
            using System.Reflection;
            using Poly.Runtime;
            using RequiredNav;

            namespace Wave10Probe;
            public static class Probe
            {
                private sealed class Port : IStoragePort
                {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static string Run()
                {
                    var port = new Port();
                    var tenant = Must(Tenant.Create(id: "t1"));
                    var other = Must(Tenant.Create(id: "t2"));
                    var entitlement = Must(Entitlement.Create(id: "e1", limit: 10, tenant: tenant));
                    var ledger = Must(UsageLedger.Create(id: "l1", meter: Meter.Documents, tenant: tenant, entitlement: entitlement));
                    typeof(UsageLedger).GetProperty("Entitlement")!.GetSetMethod(true)!.Invoke(ledger, new object?[] { null });

                    var record = ledger.RecordUsage(1);
                    if (record.IsSuccess || record.Error?.Kind != DomainFailureKind.Required
                        || record.Error?.ElementPath != "UsageLedger.entitlement"
                        || record.Error?.Message != "'RecordUsage' requires a linked 'entitlement' on entity 'UsageLedger'.")
                        return $"quota guard returned {record.Error?.Kind}/{record.Error?.ElementPath}/{record.Error?.Message}";

                    var named = ledger.CheckNamed();
                    if (named.IsSuccess || named.Error?.Kind != DomainFailureKind.Required
                        || named.Error?.ElementPath != "UsageLedger.entitlement")
                        return $"named policy guard returned {named.Error?.Kind}/{named.Error?.ElementPath}";

                    typeof(UsageLedger).GetProperty("Tenant")!.GetSetMethod(true)!.Invoke(ledger, new object?[] { null });
                    var compare = ledger.Compare(other);
                    if (compare.IsSuccess || compare.Error?.Kind != DomainFailureKind.Required
                        || compare.Error?.ElementPath != "UsageLedger.tenant")
                        return $"effect condition returned {compare.Error?.Kind}/{compare.Error?.ElementPath}";
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(await RunProbe(assembly)).IsEqualTo("ok");

        var ledgerSource = compiled.Documents.Single(unit => unit.DomainName == "RequiredNav")
            .Files.Single(file => file.FileName == "UsageLedger.cs").Source;
        var recordStart = ledgerSource.IndexOf("RecordUsage(long quantity)", StringComparison.Ordinal);
        var recordGuard = ledgerSource.IndexOf(
            "if (this.Entitlement == null)", recordStart, StringComparison.Ordinal);
        var quotaRead = ledgerSource.IndexOf("this.Entitlement.Limit", recordGuard, StringComparison.Ordinal);
        var quantityGuard = ledgerSource.IndexOf("quantity >= 1", recordStart, StringComparison.Ordinal);
        await Assert.That(recordStart).IsGreaterThanOrEqualTo(0);
        await Assert.That(recordGuard).IsGreaterThan(quantityGuard);
        await Assert.That(quotaRead).IsGreaterThan(recordGuard);

        var namedStart = ledgerSource.IndexOf("CheckNamed()", StringComparison.Ordinal);
        var namedGuard = ledgerSource.IndexOf("if (this.Entitlement == null)", namedStart, StringComparison.Ordinal);
        var namedCall = ledgerSource.IndexOf("this.WithinLimit()", namedGuard, StringComparison.Ordinal);
        await Assert.That(namedStart).IsGreaterThanOrEqualTo(0);
        await Assert.That(namedGuard).IsGreaterThanOrEqualTo(namedStart);
        await Assert.That(namedCall).IsGreaterThan(namedGuard);

        var compareStart = ledgerSource.IndexOf("Compare(RequiredNav.Tenant other)", StringComparison.Ordinal);
        var compareGuard = ledgerSource.IndexOf("if (this.Tenant == null)", compareStart, StringComparison.Ordinal);
        var condition = ledgerSource.IndexOf("this.Tenant.Id", compareGuard, StringComparison.Ordinal);
        await Assert.That(compareStart).IsGreaterThanOrEqualTo(0);
        await Assert.That(compareGuard).IsGreaterThanOrEqualTo(compareStart);
        await Assert.That(condition).IsGreaterThan(compareGuard);

        // The simulator reads the same lowered body, so unsetting the modular link answers the same Required failure.
        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(RequiredNav));
        var simTenant = executor.Create("Tenant", new Dictionary<string, object?> { ["Id"] = "t1" }).Instance!;
        var simOther = executor.Create("Tenant", new Dictionary<string, object?> { ["Id"] = "t2" }).Instance!;
        var simEntitlement = executor.Create("Entitlement", new Dictionary<string, object?> {
            ["Id"] = "e1", ["limit"] = 10L, ["tenant"] = simTenant.Id,
        }).Instance!;
        var simLedger = executor.Create("UsageLedger", new Dictionary<string, object?> {
            ["Id"] = "l1", ["meter"] = "Documents", ["tenant"] = simTenant.Id, ["entitlement"] = simEntitlement.Id,
        }).Instance!;
        simLedger.Bag["Entitlement"] = null;
        var simulated = executor.Invoke(simLedger, "RecordUsage", new Dictionary<string, object?> { ["quantity"] = 1L });
        await Assert.That(simulated.Succeeded).IsFalse();
        await Assert.That(simulated.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(simulated.Failure.ElementPath).IsEqualTo("UsageLedger.entitlement");
        await Assert.That(simulated.Failure.Message).IsEqualTo(
            "'RecordUsage' requires a linked 'entitlement' on entity 'UsageLedger'.");

        var simulatedNamed = executor.Invoke(simLedger, "CheckNamed", new Dictionary<string, object?>());
        await Assert.That(simulatedNamed.Succeeded).IsFalse();
        await Assert.That(simulatedNamed.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(simulatedNamed.Failure.ElementPath).IsEqualTo("UsageLedger.entitlement");

        simLedger.Bag["Tenant"] = null;
        var simulatedCompare = executor.Invoke(simLedger, "Compare", new Dictionary<string, object?> { ["other"] = simOther.Id });
        await Assert.That(simulatedCompare.Succeeded).IsFalse();
        await Assert.That(simulatedCompare.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(simulatedCompare.Failure.ElementPath).IsEqualTo("UsageLedger.tenant");
    }

    [Test]
    public async Task NonOptionalTextParameters_GuardedAtEntry_ForContractForwardChildCreateAndFlowThrough() {
        var compiled = Compile(
            ("cutover.poly", ContractForwarding),
            ("deployment.poly", Deployment),
            ("textflow.poly", DefaultedChildAndFlow));
        const string probe = """
            using System;
            using System.Threading.Tasks;
            using Deployment;
            using Poly.Runtime;
            using TextFlow;

            namespace Wave10Probe;
            public static class Probe
            {
                private sealed class Port : IStoragePort
                {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                private static string Check(DomainResult result, string path, string message)
                {
                    if (result.IsSuccess || result.Error?.Kind != DomainFailureKind.Required
                        || result.Error?.ElementPath != path || result.Error?.Message != message)
                        return $"{path}: got {result.Error?.Kind}/{result.Error?.ElementPath}/{result.Error?.Message}";
                    return "ok";
                }

                public static async Task<string> Run()
                {
                    var port = new Port();
                    var profile = Must(DeploymentProfile.Create(id: "d1"));
                    var cutover = Check(await profile.AskCutoverAsync(null, null!), "DeploymentProfile.AskCutover", "'request' is required.");
                    if (cutover != "ok") return cutover;

                    var parent = Must(Parent.Create(id: "p1"));
                    var flow = Check(parent.Flow(null), "Parent.Flow", "'detail' is required.");
                    if (flow != "ok") return flow;
                    if (parent.Last != "") return "null flow-through mutated Last";
                    var child = Check(parent.AddChild(null), "Parent.AddChild", "'label' is required.");
                    if (child != "ok") return child;
                    if (parent.Children.Count != 0) return "null child label created a child";
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(await RunProbe(assembly)).IsEqualTo("ok");

        // Handlers mirror the entry guard before any query.
        var deploymentHandlers = files.Single(pair => pair.Key.EndsWith("DeploymentHandlers.cs", StringComparison.Ordinal)).Value;
        var handlerStart = deploymentHandlers.IndexOf("AskCutoverAsync", StringComparison.Ordinal);
        var handlerGuard = deploymentHandlers.IndexOf("DeploymentProfile.__ValidateAskCutover(request)", handlerStart, StringComparison.Ordinal);
        var handlerQuery = deploymentHandlers.IndexOf(".SingleOrDefaultAsync", handlerStart, StringComparison.Ordinal);
        await Assert.That(handlerGuard).IsGreaterThanOrEqualTo(0);
        await Assert.That(handlerGuard).IsLessThan(handlerQuery);
        var deploymentSource = files.Single(pair => pair.Key.EndsWith("/DeploymentProfile.cs", StringComparison.Ordinal)).Value;
        await Assert.That(deploymentSource).Contains(
            "DomainFailure.Required(\"'request' is required.\", \"DeploymentProfile.AskCutover\", null, \"Deployment.DeploymentProfile.AskCutover.request.Required\")");

        var parentHandlers = files.Single(pair => pair.Key.EndsWith("Handlers.cs", StringComparison.Ordinal)
            && pair.Value.Contains("Parent.__ValidateFlow")).Value;
        foreach (var expected in new[] {
            "Parent.__ValidateFlow(detail)",
            "Parent.__ValidateAddChild(label)",
        })
            await Assert.That(parentHandlers).Contains(expected);

        var parentSource = files.Single(pair => pair.Key.EndsWith("/Parent.cs", StringComparison.Ordinal)).Value;
        await Assert.That(parentSource).Contains(
            "DomainFailure.Required(\"'detail' is required.\", \"Parent.Flow\", null, \"TextFlow.Parent.Flow.detail.Required\")");
        await Assert.That(parentSource).Contains(
            "DomainFailure.Required(\"'label' is required.\", \"Parent.AddChild\", null, \"TextFlow.Parent.AddChild.label.Required\")");

        // The lowered module answers the same entry guard for the contract-bound action.
        var deploymentDomain = compiled.Documents.Single(document => document.DomainName == "Deployment").Domain!;
        var deploymentExecutor = new ModuleInstanceExecutor(deploymentDomain);
        var moduleProfile = deploymentExecutor.Create("DeploymentProfile",
            new Dictionary<string, object?> { ["Id"] = "d2" }).Instance!;
        var moduleCutover = deploymentExecutor.Invoke(moduleProfile, "AskCutover",
            new Dictionary<string, object?> { ["request"] = null });
        await Assert.That(moduleCutover.Succeeded).IsFalse();
        await Assert.That(moduleCutover.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(moduleCutover.Failure.ElementPath).IsEqualTo("DeploymentProfile.AskCutover");

        // Simulator parity: the lowered module answers the same Required guards for null Text arguments.
        var simulator = new WorkspaceSimulator(compiled);
        var simParent = simulator.Create("textflow", "Parent", new Dictionary<string, object?> { ["Id"] = "p2" });
        await Assert.That(simParent.Succeeded).IsTrue().Because(simParent.Message ?? "");
        var simFlow = simulator.Invoke("textflow", simParent.InstanceId!, "Flow",
            new Dictionary<string, object?> { ["detail"] = null });
        await Assert.That(simFlow.Succeeded).IsFalse();
        await Assert.That(simFlow.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(simFlow.Failure.ElementPath).IsEqualTo("Parent.Flow");

        var simChild = simulator.Invoke("textflow", simParent.InstanceId!, "AddChild",
            new Dictionary<string, object?> { ["label"] = null });
        await Assert.That(simChild.Succeeded).IsFalse();
        await Assert.That(simChild.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(simChild.Failure.ElementPath).IsEqualTo("Parent.AddChild");
    }

    [Test]
    public async Task StagePolicyRequiredNavigationGuard_OnlyFailsInActiveStage_AndMatchesModuleSimulator() {
        var compiled = Compile(("stagenav.poly", StagePolicyNav));
        const string probe = """
            using System;
            using System.Reflection;
            using Poly.Runtime;
            using StagePolicyNav;

            namespace Wave10Probe;
            public static class Probe
            {
                private sealed class Port : IStoragePort
                {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                private static void ClearTenant(Ledger ledger) =>
                    typeof(Ledger).GetProperty("Tenant")!.GetSetMethod(true)!.Invoke(ledger, new object?[] { null });

                public static string Run()
                {
                    var port = new Port();
                    var tenant = Must(Tenant.Create(id: "t1", active: true));

                    var inactive = Must(Ledger.Create(id: "l1", tenant: tenant));
                    ClearTenant(inactive);
                    var touchInactive = inactive.Touch();
                    if (!touchInactive.IsSuccess)
                        return $"inactive stage failed: {touchInactive.Error?.Kind}/{touchInactive.Error?.ElementPath}";

                    var active = Must(Ledger.Create(id: "l2", tenant: tenant));
                    var activate = active.Activate();
                    if (!activate.IsSuccess) return $"activate failed: {activate.Error?.Kind}/{activate.Error?.ElementPath}";
                    ClearTenant(active);
                    var touchActive = active.Touch();
                    if (touchActive.IsSuccess || touchActive.Error?.Kind != DomainFailureKind.Required
                        || touchActive.Error?.ElementPath != "Ledger.tenant"
                        || touchActive.Error?.Message != "'Touch' requires a linked 'tenant' on entity 'Ledger'.")
                        return $"active stage returned {touchActive.Error?.Kind}/{touchActive.Error?.ElementPath}/{touchActive.Error?.Message}";
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(await RunProbe(assembly)).IsEqualTo("ok");

        var ledgerSource = compiled.Documents.Single(unit => unit.DomainName == "StagePolicyNav")
            .Files.Single(file => file.FileName == "Ledger.cs").Source;
        var touchStart = ledgerSource.IndexOf("Touch()", StringComparison.Ordinal);
        var touchGuard = ledgerSource.IndexOf("if (this.Tenant == null)", touchStart, StringComparison.Ordinal);
        await Assert.That(touchStart).IsGreaterThanOrEqualTo(0);
        await Assert.That(touchGuard).IsGreaterThan(touchStart);

        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(StagePolicyNav));
        var simTenant = executor.Create("Tenant", new Dictionary<string, object?> {
            ["Id"] = "t1", ["active"] = true,
        }).Instance!;
        var simInactive = executor.Create("Ledger", new Dictionary<string, object?> {
            ["Id"] = "l1", ["tenant"] = simTenant.Id,
        }).Instance!;
        simInactive.Bag["Tenant"] = null;
        var simTouchInactive = executor.Invoke(simInactive, "Touch", new Dictionary<string, object?>());
        await Assert.That(simTouchInactive.Succeeded).IsTrue().Because(simTouchInactive.Failure?.Message ?? "");

        var simActive = executor.Create("Ledger", new Dictionary<string, object?> {
            ["Id"] = "l2", ["tenant"] = simTenant.Id,
        }).Instance!;
        var simActivate = executor.Invoke(simActive, "Activate", new Dictionary<string, object?>());
        await Assert.That(simActivate.Succeeded).IsTrue().Because(simActivate.Failure?.Message ?? "");
        simActive.Bag["Tenant"] = null;
        var simTouchActive = executor.Invoke(simActive, "Touch", new Dictionary<string, object?>());
        await Assert.That(simTouchActive.Succeeded).IsFalse();
        await Assert.That(simTouchActive.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(simTouchActive.Failure.ElementPath).IsEqualTo("Ledger.tenant");
        await Assert.That(simTouchActive.Failure.Message).IsEqualTo(
            "'Touch' requires a linked 'tenant' on entity 'Ledger'.");
    }

    [Test]
    public async Task ConditionalBranchAndLoopRequiredNavigationGuard_OnlyFailsWhenTaken_AndMatchesModuleSimulator() {
        var compiled = Compile(("branchnav.poly", BranchNav));
        const string probe = """
            using System;
            using System.Reflection;
            using Poly.Runtime;
            using BranchNav;

            namespace Wave10Probe;
            public static class Probe
            {
                private sealed class Port : IStoragePort
                {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }

                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                private static void ClearTenant(Note note) =>
                    typeof(Note).GetProperty("Tenant")!.GetSetMethod(true)!.Invoke(note, new object?[] { null });

                private static string CheckRequired(DomainResult result, string action)
                {
                    if (result.IsSuccess || result.Error?.Kind != DomainFailureKind.Required
                        || result.Error?.ElementPath != "Note.tenant"
                        || result.Error?.Message != $"'{action}' requires a linked 'tenant' on entity 'Note'.")
                        return $"{action}: got {result.Error?.Kind}/{result.Error?.ElementPath}/{result.Error?.Message}";
                    return "ok";
                }

                public static string Run()
                {
                    var port = new Port();
                    var tenant = Must(Tenant.Create(id: "t1"));
                    var note = Must(Note.Create(id: "n1", tenant: tenant));
                    ClearTenant(note);

                    var skipped = note.CopyIf(false);
                    if (!skipped.IsSuccess) return $"untaken branch failed: {skipped.Error?.Kind}/{skipped.Error?.ElementPath}";
                    var taken = CheckRequired(note.CopyIf(true), "CopyIf");
                    if (taken != "ok") return taken;

                    var emptyLoop = note.CopyInLoop();
                    if (!emptyLoop.IsSuccess) return $"empty loop failed: {emptyLoop.Error?.Kind}/{emptyLoop.Error?.ElementPath}";
                    var seed = note.Seed();
                    if (!seed.IsSuccess) return $"seed failed: {seed.Error?.Kind}/{seed.Error?.ElementPath}";
                    var loopBody = CheckRequired(note.CopyInLoop(), "CopyInLoop");
                    if (loopBody != "ok") return loopBody;
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(await RunProbe(assembly)).IsEqualTo("ok");

        var executor = new ModuleInstanceExecutor(StorageDomain.Lowered(BranchNav));
        var simTenant = executor.Create("Tenant", new Dictionary<string, object?> { ["Id"] = "t1" }).Instance!;
        var simNote = executor.Create("Note", new Dictionary<string, object?> {
            ["Id"] = "n1", ["tenant"] = simTenant.Id,
        }).Instance!;
        simNote.Bag["Tenant"] = null;

        var simSkipped = executor.Invoke(simNote, "CopyIf", new Dictionary<string, object?> { ["take"] = false });
        await Assert.That(simSkipped.Succeeded).IsTrue().Because(simSkipped.Failure?.Message ?? "");
        var simTaken = executor.Invoke(simNote, "CopyIf", new Dictionary<string, object?> { ["take"] = true });
        await Assert.That(simTaken.Succeeded).IsFalse();
        await Assert.That(simTaken.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(simTaken.Failure.ElementPath).IsEqualTo("Note.tenant");

        var simEmptyLoop = executor.Invoke(simNote, "CopyInLoop", new Dictionary<string, object?>());
        await Assert.That(simEmptyLoop.Succeeded).IsTrue().Because(simEmptyLoop.Failure?.Message ?? "");
        var simSeed = executor.Invoke(simNote, "Seed", new Dictionary<string, object?>());
        await Assert.That(simSeed.Succeeded).IsTrue().Because(simSeed.Failure?.Message ?? "");
        var simLoop = executor.Invoke(simNote, "CopyInLoop", new Dictionary<string, object?>());
        await Assert.That(simLoop.Succeeded).IsFalse();
        await Assert.That(simLoop.Failure!.Kind).IsEqualTo(FailureKind.Required);
        await Assert.That(simLoop.Failure.ElementPath).IsEqualTo("Note.tenant");
    }
}
