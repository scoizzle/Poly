using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// #1644: the Host event bridge normalizes DateTime payload fields through <c>DateTimeInstant.ToUtc</c>
/// at the contract boundary, so a Local/Unspecified caller instant reaches the event handler as UTC.
/// </summary>
public sealed class Wave10HostTemporalParityTests {
    private const string Authoring = """
        domain Authoring

        public value ProposalAcceptedPayload {
          documentId: Text
          at: DateTime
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
            files.Add(("Wave10Probe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static DateTime Normalize(DateTime value) => value.Kind switch {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value,
    };

    [Test]
    public async Task HostEventBridge_NormalizesDateTimePayloadFields_OnLocalAndUnspecifiedInputs() {
        var compiled = Workspace().Compile([
            new WorkspaceDocument("authoring.poly", Authoring),
            new WorkspaceDocument("realtime.poly", Realtime),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        var handlerCount = integration.Split("At = DateTimeInstant.ToUtc(at)").Length - 1;
        await Assert.That(handlerCount).IsEqualTo(2)
            .Because("both the target event handler and the dispatcher bridge normalize the payload field");
        await Assert.That(integration).DoesNotContain("At = at,");

        const string probe = """
            using System;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;

            namespace Wave10Probe;
            public static class Probe {
                public static string Run(DateTime input) {
                    DateTime? seen = null;
                    var dispatcher = new AuthoringProposalAcceptedEventDispatcher {
                        RealtimeObserveProposalAcceptedHandler = envelope => {
                            seen = envelope.Payload.At;
                            return ContractCallResult.Success();
                        },
                    };
                    var result = dispatcher.Handle("p1", 1, "doc_1", input);
                    if (!result.IsSuccess)
                        return "failure";
                    if (seen is null)
                        return "missing payload";
                    return seen.Value.Ticks.ToString() + "|" + seen.Value.Kind;
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var run = assembly.GetType("Wave10Probe.Probe")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        var local = new DateTime(2026, 12, 4, 9, 30, 0, DateTimeKind.Local);
        var unspecified = new DateTime(2026, 12, 4, 15, 45, 0, DateTimeKind.Unspecified);
        foreach (var input in new[] { local, unspecified }) {
            var actual = (string)run.Invoke(null, [input])!;
            var expected = Normalize(input);
            await Assert.That(actual).IsEqualTo($"{expected.Ticks}|{DateTimeKind.Utc}");
        }
    }
}
