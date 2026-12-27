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
                    var dispatcher = new AuthoringProposalAcceptedEventDispatcher() {
                        RealtimeObserveProposalAcceptedHandler = envelope => {
                            keys.Add(envelope.IdempotencyKey);
                            return ContractCallResult.Success();
                        },
                    };
                    var first = dispatcher.Handle("p1", 1, "doc_1", 42);
                    var second = dispatcher.Handle("p1", 1, "doc_1", 42);
                    var otherAggregate = dispatcher.Handle("p2", 1, "doc_1", 42);
                    var laterTransition = dispatcher.Handle("p1", 2, "doc_1", 42);
                    if (!first.IsSuccess || !second.IsSuccess || !otherAggregate.IsSuccess || !laterTransition.IsSuccess || keys.Count != 4)
                        return "dispatch failed";
                    if (String.IsNullOrEmpty(keys[0]))
                        return "empty idempotency key";
                    if (keys[0] != keys[1])
                        return "idempotency key changed across retries";
                    if (keys[0] == keys[2])
                        return "two aggregates shared an idempotency key";
                    if (keys[0] == keys[3])
                        return "two transitions on one aggregate shared an idempotency key";
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var result = assembly.GetType("Wave7Probe.Probe")!.GetMethod("Run")!.Invoke(null, null) as string;
        await Assert.That(result).IsEqualTo("ok");
    }

    [Test]
    public async Task GeneratedEntityAction_KeyCarriesAggregateIdAndIncrementsPerTransition() {
        const string authoring = """
            domain Authoring
            public value Note { documentId: Text revision: Number }
            public entity Proposal key(Id) {
              Id: Text
              Revision: Number default(0)
              Open: stage {
                public action Accept (request: Note) {
                  assign Revision to request.revision
                  transition to Accepted
                }
              }
              Accepted: stage {
                public action Revise (request: Note) { assign Revision to request.revision }
              }
            }
            ProposalAccepted: event Note on Proposal.Accepted
            ProposalRevised: event Note on Proposal.Revise
            """;
        const string realtime = """
            domain Realtime
            uses authoring
            Feed: entity {
              Id: Text
              Accepted: action (request: Note) { }
              Revised: action (request: Note) { }
            }
            ObserveAccepted: bind Authoring ProposalAccepted to Accepted request
            ObserveRevised: bind Authoring ProposalRevised to Revised request
            """;
        var compiled = Workspace().Compile([
            new WorkspaceDocument("authoring.poly", authoring),
            new WorkspaceDocument("realtime.poly", realtime),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        const string probe = """
            using System.Collections.Generic;
            using Authoring;
            using Poly.Generated.Authoring;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;

            namespace KeyProbe;
            public static class Probe {
                public static string Run() {
                    var keys = new List<string>();
                    var acceptedDispatcher = new AuthoringProposalAcceptedEventDispatcher {
                        RealtimeObserveAcceptedHandler = envelope => {
                            keys.Add(envelope.IdempotencyKey);
                            return ContractCallResult.Success();
                        },
                    };
                    var revisedDispatcher = new AuthoringProposalRevisedEventDispatcher {
                        RealtimeObserveRevisedHandler = envelope => {
                            keys.Add(envelope.IdempotencyKey);
                            return ContractCallResult.Success();
                        },
                    };
                    var proposal = Proposal.Create("p1").Value!;
                    var note = new Note { DocumentId = "doc_1", Revision = 1 };
                    if (!proposal.Accept(note, acceptedDispatcher).IsSuccess) return "accept failed";
                    if (!proposal.Revise(note, revisedDispatcher).IsSuccess) return "revise 1 failed";
                    var secondNote = new Note { DocumentId = "doc_1", Revision = 2 };
                    if (!proposal.Revise(secondNote, revisedDispatcher).IsSuccess) return "revise 2 failed";
                    var other = Proposal.Create("p2").Value!;
                    if (!other.Accept(note, acceptedDispatcher).IsSuccess) return "other accept failed";
                    if (keys.Count != 4) return "wrong key count";
                    if (keys[1] == keys[2]) return "two transitions on one aggregate shared a key";
                    if (keys[0] == keys[3]) return "two aggregates shared a key";
                    if (!keys[0].Contains("p1") || !keys[3].Contains("p2")) return "aggregate id missing";
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var result = assembly.GetType("KeyProbe.Probe")!.GetMethod("Run")!.Invoke(null, null) as string;
        await Assert.That(result).IsEqualTo("ok");
    }
}
