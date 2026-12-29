using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// #1657: a DateTime inside a value or contract record is NOT a top-level DateTime slot. Comparisons,
/// event payloads and Host bridges must normalize every nested DateTime through the shared
/// shape-driven walker, so the simulator, printed module, Host payload and EF/SQLite row agree.
/// </summary>
public sealed class NestedValueDateTimeNormalizationIntegrationTests {
    private const string ComparisonFixture = """
        domain ClockCompare
        uses temporal
        uses persistence

        Inner: value { At: DateTime }
        Stamp: value { Inner: Inner Label: Text }

        ClockRecord: entity key(Id) {
          Id: Text unique prefixed("clk_")
          StoredAt: DateTime
          Store: action (request: Stamp) { assign StoredAt to request.Inner.At }
          SameRecord: action (first: Stamp, second: Stamp) require first == second { }
          SameInstant: action (request: Stamp) require request.Inner.At == StoredAt { }
        }
        """;

    private const string Authoring = """
        domain Authoring
        uses temporal
        uses sqlite

        public value Stamp { at: DateTime }
        public value ProposalAcceptedPayload { detail: Stamp documentId: Text }
        public entity Proposal key(Id) {
          Id: Text
          published: Boolean default(false)
          Open: stage {
            public action Accept (request: ProposalAcceptedPayload) {
              assign published to true
              transition to Accepted
            }
          }
          Accepted: stage { }
        }
        ProposalAccepted: event ProposalAcceptedPayload on Proposal.Accepted
        """;

    private const string Realtime = """
        domain Realtime
        uses temporal
        uses sqlite
        uses authoring
        DocumentFeed: entity key(Id) {
          Id: Text unique prefixed("feed_")
          proposal: Proposal optional
          storedAt: DateTime
          documentId: Text default("")
          Accept: action (request: ProposalAcceptedPayload) {
            assign storedAt to request.detail.at
            assign documentId to request.documentId
          }
        }
        ObserveProposalAccepted: bind Authoring ProposalAccepted to Accept request
        """;

    private static readonly DateTime WholeSecondUtc = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

    private static DateTime Normalize(DateTime value) => value.Kind switch {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value,
    };

    private static Dictionary<string, object?> StampValue(DateTime at) => new() {
        ["Inner"] = new Dictionary<string, object?> { ["At"] = at },
        ["Label"] = "stamp",
    };

    [Test]
    public async Task NestedDateTime_ComparisonsNormalizeRecordAndMemberReads_InLoweredModuleAndHosts() {
        var printedSource = PrintedModule.Source(ComparisonFixture);
        await Assert.That(printedSource).Contains("DateTimeInstant.ToUtc(first.Inner.At)");
        await Assert.That(printedSource).Contains("DateTimeInstant.ToUtc(second.Inner.At)");
        await Assert.That(printedSource).Contains("DateTimeInstant.ToUtc(request.Inner.At)");
        await Assert.That(printedSource).Contains(" with {");

        var local = DateTime.SpecifyKind(WholeSecondUtc.ToLocalTime(), DateTimeKind.Local);
        var unspecified = DateTime.SpecifyKind(WholeSecondUtc, DateTimeKind.Unspecified);
        var scenario = ParityScenario.FromDsl(ComparisonFixture, "NestedValueDateTimeCompare");
        var (simulate, printedOutcomes) = scenario.Run(side => {
            var record = side.Create("ClockRecord", ("StoredAt", WholeSecondUtc))!;
            side.Use(record);
            side.Invoke("Store", ("request", StampValue(local)));
            side.Invoke("SameInstant", ("request", StampValue(local)));
            side.Invoke("SameInstant", ("request", StampValue(unspecified)));
            side.Invoke("SameRecord",
                ("first", StampValue(local)),
                ("second", StampValue(unspecified)));
        });
        var differences = ParityScenario.Differences(simulate, printedOutcomes)
            .Where(difference => !difference.Contains("'Id' differs", StringComparison.Ordinal))
            .ToList();
        await Assert.That(differences).IsEmpty();
        await Assert.That(printedOutcomes[2].Success).IsTrue().Because($"Local nested member must compare as its UTC instant: {printedOutcomes[2].Message}");
        await Assert.That(printedOutcomes[3].Success).IsTrue().Because($"Unspecified nested member must compare as its UTC instant: {printedOutcomes[3].Message}");
        await Assert.That(printedOutcomes[4].Success).IsTrue().Because($"Record equality must normalize nested DateTime leaves: {printedOutcomes[4].Message}");
    }

    private static WorkspaceCompiler Workspace() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static (Assembly Assembly, Dictionary<string, string> Files) CompileWorkspaceAssembly(
        WorkspaceCompileResult compiled, string probeSource) {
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
        files.Add(("Probe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private const string ProbeSource = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using Authoring;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Poly.Generated.Authoring;
        using Poly.Generated.Contracts;
        using Poly.Generated.Host;
        using Poly.Runtime;
        using Realtime;

        namespace NestedTemporalProbe;
        public static class Probe {
            private sealed class Port : IStoragePort {
                public bool Exists(string entity, string property, string value) => false;
                public bool ExistsKey(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values) => false;
            }

            public static string Run(DateTime input) {
                using var authoringConnection = new SqliteConnection("Data Source=:memory:");
                authoringConnection.Open();
                var authoringOptions = new DbContextOptionsBuilder<AuthoringDbContext>().UseSqlite(authoringConnection).Options;
                using (var db = new AuthoringDbContext(authoringOptions)) {
                    db.Database.EnsureCreated();
                    var created = Proposal.Create("p1", new Port());
                    if (!created.IsSuccess) return "create:" + created.ErrorMessage;
                    db.Set<Proposal>().Add(created.Value!);
                    db.SaveChanges();
                }

                using var realtimeConnection = new SqliteConnection("Data Source=:memory:");
                realtimeConnection.Open();
                var realtimeOptions = new DbContextOptionsBuilder<RealtimeDbContext>().UseSqlite(realtimeConnection).Options;
                using (var db = new RealtimeDbContext(realtimeOptions)) {
                    db.Database.EnsureCreated();
                    var feed = DocumentFeed.Create(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), "p1");
                    if (!feed.IsSuccess) return "feed:" + feed.ErrorMessage;
                    db.Set<DocumentFeed>().Add(feed.Value!);
                    db.SaveChanges();
                }

                var handler = new RealtimeObserveProposalAcceptedEventHandler(realtimeOptions);
                using (var db = new AuthoringDbContext(authoringOptions)) {
                    var proposal = db.Set<Proposal>().Single(p => p.Id == "p1");
                    var request = new ProposalAcceptedPayload { Detail = new Stamp { At = input }, DocumentId = "doc_action" };
                    var result = proposal.Accept(request, handler);
                    if (!result.IsSuccess) return "accept:" + result.ErrorMessage;
                }

                DateTime? seen = null;
                var dispatcher = new AuthoringProposalAcceptedEventDispatcher {
                    RealtimeObserveProposalAcceptedHandler = envelope => {
                        seen = envelope.Payload.Detail.At;
                        return ContractCallResult.Success();
                    },
                };
                var dispatch = dispatcher.Handle("p1", 1, new Stamp { At = input }, "doc_dispatch");
                if (!dispatch.IsSuccess) return "dispatch:" + dispatch.ErrorMessage;

                using (var db = new RealtimeDbContext(realtimeOptions)) {
                    var feed = DocumentFeed.Create(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), "p2");
                    if (!feed.IsSuccess) return "feed2:" + feed.ErrorMessage;
                    db.Set<DocumentFeed>().Add(feed.Value!);
                    db.SaveChanges();
                }
                var envelope = new EventEnvelope<ProposalAcceptedPayload>(
                    "k", "authoring", "ProposalAccepted", "k",
                    new ProposalAcceptedPayload { Detail = new Stamp { At = input }, DocumentId = "doc_envelope" },
                    "p2");
                var envelopeHandler = new RealtimeObserveProposalAcceptedEventHandler(realtimeOptions);
                var envelopeResult = envelopeHandler.Handle(envelope);
                if (!envelopeResult.Succeeded) return "envelope:" + envelopeResult.ErrorMessage;

                using (var db = new RealtimeDbContext(realtimeOptions)) {
                    var first = db.Set<DocumentFeed>().Single(f => f.ProposalId == "p1");
                    var second = db.Set<DocumentFeed>().Single(f => f.ProposalId == "p2");
                    if (seen is null) return "missing-seen";
                    return string.Join("|",
                        first.StoredAt.Ticks.ToString(), first.StoredAt.Kind.ToString(), first.DocumentId,
                        second.StoredAt.Ticks.ToString(), second.StoredAt.Kind.ToString(), second.DocumentId,
                        seen.Value.Ticks.ToString(), seen.Value.Kind.ToString());
                }
            }
        }
        """;

    [Test]
    [Arguments(DateTimeKind.Local)]
    [Arguments(DateTimeKind.Unspecified)]
    public async Task NestedDateTime_EventPayloadAndHostBridges_NormalizeThroughEfSqliteReload(DateTimeKind kind) {
        var compiled = Workspace().Compile([
            new WorkspaceDocument("authoring.poly", Authoring),
            new WorkspaceDocument("realtime.poly", Realtime),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var plan = WorkspaceCSharpGenerator.Plan(compiled.Documents);
        var integration = plan.Files.Single(file => file.RelativePath == "Host/WorkspaceIntegration.cs").Text;
        await Assert.That(integration).Contains("Detail = detail with { At = DateTimeInstant.ToUtc(detail.At) }");
        await Assert.That(integration).Contains("Detail = envelope.Payload.Detail with { At = DateTimeInstant.ToUtc(envelope.Payload.Detail.At) }");
        var (assembly, files) = CompileWorkspaceAssembly(compiled, ProbeSource);
        await Assert.That(files["Authoring/Proposal.cs"])
            .Contains("request.Detail with { At = DateTimeInstant.ToUtc(request.Detail.At) }");
        var run = assembly.GetType("NestedTemporalProbe.Probe")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        var input = kind == DateTimeKind.Local
            ? DateTime.SpecifyKind(WholeSecondUtc.ToLocalTime(), DateTimeKind.Local)
            : DateTime.SpecifyKind(WholeSecondUtc, DateTimeKind.Unspecified);
        var actual = (string)run.Invoke(null, [input])!;
        var expected = Normalize(input);
        var expectedValue = $"{expected.Ticks}|{DateTimeKind.Utc}";
        await Assert.That(actual).IsEqualTo(string.Join("|",
            expectedValue, "doc_action",
            expectedValue, "doc_envelope",
            expectedValue));
    }

    [Test]
    public async Task NestedDateTime_SimulatorEventPropagation_StoresTheUtcInstant() {
        var compiled = Workspace().Compile([
            new WorkspaceDocument("authoring.poly", Authoring),
            new WorkspaceDocument("realtime.poly", Realtime),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var simulator = new WorkspaceSimulator(compiled);
        var proposal = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p1" });
        var feed = simulator.Create("realtime", "DocumentFeed", new Dictionary<string, object?> {
            ["storedAt"] = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            ["proposalId"] = "p1",
        });
        await Assert.That(proposal.Succeeded && feed.Succeeded).IsTrue().Because($"{proposal.Message} {feed.Message}");

        var input = DateTime.SpecifyKind(WholeSecondUtc.ToLocalTime(), DateTimeKind.Local);
        var accept = simulator.Invoke("authoring", proposal.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> {
                ["detail"] = new Dictionary<string, object?> { ["at"] = input },
                ["documentId"] = "doc_sim",
            },
        });
        await Assert.That(accept.Succeeded).IsTrue().Because(accept.Message ?? "");
        var stored = simulator.FindInstance("realtime", feed.InstanceId!)!.Properties["storedAt"];
        var storedDate = stored as DateTime? ?? throw new InvalidOperationException($"storedAt was {stored?.GetType().Name ?? "null"}");
        var expected = Normalize(input);
        await Assert.That(storedDate.Ticks).IsEqualTo(expected.Ticks);
        await Assert.That(storedDate.Kind).IsEqualTo(DateTimeKind.Utc);
        await Assert.That(simulator.FindInstance("realtime", feed.InstanceId!)!.Properties["documentId"]).IsEqualTo("doc_sim");
    }
}
