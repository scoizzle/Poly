using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Wave 6B workspace contract-port/handler hardening (#1564 / Audit H2): cross-domain seams are
/// compile-time method parameters threaded through callers, never public mutable properties on
/// generated EF entities; unwired null ports/handlers still fail closed and roll back.
/// </summary>
public sealed class WorkspaceCodegenWave6Tests {
    private const string Billing = """
        domain Billing

        public entity Entitlement key(Id) {
          Id: Text
          Limit: Number
          Used: Number
          WithinLimit: policy { Used <= Limit }
          public action CheckUsage (quantity: Number) require WithinLimit { }
        }
        """;

    private const string Mcp = """
        domain Mcp
        uses billing

        QuotaMeter: entity {
          Id: Text
          DelegateUsage: action (quantity: Number) { }
        }

        RecordMeterUsage: bind Billing CheckUsage to DelegateUsage quantity
        """;

    private const string Authoring = """
        domain Authoring

        public value AcceptedPayload {
          id: Text
        }

        public entity Proposal key(Id) {
          Id: Text
          Accepted: Boolean default(false)
          Open: stage {
            public action Accept (request: AcceptedPayload) {
              assign Accepted to true
              transition to Done
            }
          }
          Done: stage { }
        }

        Accepted: event AcceptedPayload on Proposal.Done
        """;

    private const string Realtime = """
        domain Realtime
        uses authoring

        DocumentFeed: entity {
          Id: Text
          Accepted: action (request: AcceptedPayload) { }
        }

        ObserveAccepted: bind Authoring Accepted to Accepted request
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
            files.Add(("Wave6Probe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static string RunProbe(Assembly assembly, string typeName = "Wave6Probe.Probe") {
        var result = assembly.GetType(typeName)!.GetMethod("Run")!.Invoke(null, null);
        return result as string ?? "";
    }

    [Test]
    public async Task EntitiesCarryNoPublicMutablePortOrHandlerProperties_AndParameterThreadedCallsFailClosed() {
        var compiled = Compile(
            ("billing.poly", Billing),
            ("mcp.poly", Mcp),
            ("authoring.poly", Authoring),
            ("realtime.poly", Realtime));
        const string probe = """
            using System;
            using System.Linq;
            using System.Reflection;
            using Authoring;
            using Billing;
            using Mcp;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;

            namespace Wave6Probe;
            public static class Probe
            {
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);

                public static string Run()
                {
                    var entities = typeof(Probe).Assembly.GetTypes()
                        .Where(type => !type.IsAbstract && typeof(IActionScoped).IsAssignableFrom(type))
                        .ToList();
                    foreach (var type in entities) {
                        var mutable = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                            .Where(property => property.SetMethod is { IsPublic: true })
                            .Select(property => property.Name)
                            .ToList();
                        if (mutable.Count > 0)
                            return $"{type.Name} still has public mutable properties: {string.Join(",", mutable)}";
                    }
                    foreach (var dispatcher in typeof(Probe).Assembly.GetTypes()
                        .Where(type => type.Name.EndsWith("EventDispatcher", StringComparison.Ordinal))) {
                        if (dispatcher.GetMethod("AttachTo", BindingFlags.Public | BindingFlags.Instance) is not null)
                            return $"{dispatcher.Name} still has AttachTo";
                    }

                    var quota = Must(QuotaMeter.Create(id: "q1"));
                    var unwired = quota.DelegateUsage(1, null);
                    if (unwired.IsSuccess || unwired.Error?.Kind != DomainFailureKind.MissingHandler)
                        return "unwired operation port did not fail closed";

                    var proposed = Must(Proposal.Create(id: "p1"));
                    var unwiredEvent = proposed.Accept(new AcceptedPayload { Id = "p1" }, null);
                    if (unwiredEvent.IsSuccess || unwiredEvent.Error?.Kind != DomainFailureKind.MissingHandler)
                        return "unwired event handler did not fail closed";
                    if (proposed.Accepted)
                        return "unwired event handler was not rolled back";

                    var entitlement = Must(Entitlement.Create(id: "e1", limit: 4, used: 1));
                    var allowed = quota.DelegateUsage(2, new BillingOperationsAdapter(new WorkspaceExecutionContext(), entitlement));
                    if (!allowed.IsSuccess)
                        return $"threaded operation port failed: {allowed.ErrorMessage}";
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        await Assert.That(files["Mcp/QuotaMeter.cs"]).Contains("IBillingOperations? billingOperations");
        await Assert.That(files["Mcp/QuotaMeter.cs"]).DoesNotContain("BillingOperations { get; set; }");
        await Assert.That(files["Authoring/Proposal.cs"]).Contains("IAcceptedHandler? acceptedHandler");
        await Assert.That(files["Authoring/Proposal.cs"]).DoesNotContain("AcceptedHandler { get; set; }");
        await Assert.That(files["Host/WorkspaceIntegration.cs"]).DoesNotContain("AttachTo");
    }
}
