using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>Wave 7A M8: generated workspace event dispatch derives a deterministic idempotency key.</summary>
public sealed class WorkspaceCodegenWave7Tests {
    private const string Authoring = """
        domain Authoring

        public value ProposalAcceptedPayload {
          documentId: Text
          revision: Number
        }

        public entity Proposal key(Id) {
          Id: Text
          Open: stage {
            public action Accept (request: ProposalAcceptedPayload) { transition to Accepted }
          }
          Accepted: stage { }
        }

        ProposalAccepted: event ProposalAcceptedPayload on Proposal.Accepted
        """;

    private const string Realtime = """
        domain Realtime
        uses authoring

        DocumentFeed: entity {
          Id: Text
          Accepted: action (request: ProposalAcceptedPayload) { }
        }

        ObserveProposalAccepted: bind Authoring ProposalAccepted to Accepted request
        """;

    private static WorkspaceCompiler Workspace() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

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
            files.Add(("Wave7Probe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    [Test]
    public async Task GeneratedEventDispatch_UsesDeterministicIdempotencyKey() {
        var compiled = Workspace().Compile([
            new WorkspaceDocument("authoring.poly", Authoring),
            new WorkspaceDocument("realtime.poly", Realtime),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains("KeyCodec.Canonical");
        await Assert.That(integration).DoesNotContain("Guid.NewGuid().ToString(\"N\")");

        const string probe = """
            using System;
            using System.Collections.Generic;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;

            namespace Wave7Probe;
            public static class Probe {
                public static string Run() {
                    var keys = new List<string>();
                    var dispatcher = new AuthoringProposalAcceptedEventDispatcher(new WorkspaceExecutionContext()) {
                        RealtimeObserveProposalAcceptedHandler = envelope => {
                            keys.Add(envelope.IdempotencyKey);
                            return ContractCallResult.Success();
                        },
                    };
                    var first = dispatcher.Handle("doc_1", 42);
                    var second = dispatcher.Handle("doc_1", 42);
                    if (!first.IsSuccess || !second.IsSuccess || keys.Count != 2)
                        return "dispatch failed";
                    if (String.IsNullOrEmpty(keys[0]))
                        return "empty idempotency key";
                    if (keys[0] != keys[1])
                        return "idempotency key changed across retries";
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var result = assembly.GetType("Wave7Probe.Probe")!.GetMethod("Run")!.Invoke(null, null) as string;
        await Assert.That(result).IsEqualTo("ok");
    }
}
