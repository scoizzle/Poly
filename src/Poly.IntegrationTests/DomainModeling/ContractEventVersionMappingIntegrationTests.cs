using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Contract-event producer event-version mapping at the SQLite boundary: the idiomatic defaults
/// (<c>_eventVersion</c> / <c>EventVersion</c>) survive reload and match the simulator, and
/// user members/columns that collide with either name are preserved while the internal field
/// and column take deterministic suffixed names.
/// </summary>
public sealed class ContractEventVersionMappingIntegrationTests {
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

    private static string RealtimeConsumer(string authoring) => """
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

    private static async Task<(Assembly Assembly, Dictionary<string, string> Files)> Compile(
        string authoring, string? probe = null) {
        var compiled = Workspace().Compile([
            new WorkspaceDocument("authoring.poly", authoring),
            new WorkspaceDocument("realtime.poly", RealtimeConsumer(authoring)),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        if (probe is null)
            return (typeof(ContractEventVersionMappingIntegrationTests).Assembly, []);
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        return (assembly, files);
    }

    private static string RunProbe(Assembly assembly) =>
        assembly.GetType("VersionProbe.Probe")!.GetMethod("Run")!.Invoke(null, null) as string ?? "";

    private const string EntityActions = """
          Open: stage {
            public action Accept (request: Note) { transition to Accepted }
          }
          Accepted: stage {
            public action Revise (request: Note) { }
          }
        """;

    private static string Authoring(string member, string extra = "") => $$"""
        domain Authoring
        public value Note {
          documentId: Text
          revision: Number
        }
        public entity Proposal key(Id) {
          Id: Text
          {{member}}
        {{EntityActions}}
        }
        ProposalAccepted: event Note on Proposal.Accepted
        ProposalRevised: event Note on Proposal.Revise
        {{extra}}
        """;

    private static string UserPropertyProbe(string propertyExpression, string column) => $$"""
        using System.Collections.Generic;
        using System.Linq;
        using Authoring;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Poly.Generated.Authoring;
        using Poly.Generated.Contracts;
        using Poly.Generated.Host;
        using Poly.Runtime;

        namespace VersionProbe;
        public static class Probe {
            private sealed class Port : IStoragePort {
                public bool Exists(string entity, string property, string value) => false;
                public bool ExistsKey(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values) => false;
            }
            public static string Run() {
                var keys = new List<string>();
                var accepted = new AuthoringProposalAcceptedEventDispatcher {
                    RealtimeObserveAcceptedHandler = envelope => {
                        keys.Add(envelope.IdempotencyKey);
                        return ContractCallResult.Success();
                    },
                };
                var revised = new AuthoringProposalRevisedEventDispatcher {
                    RealtimeObserveRevisedHandler = envelope => {
                        keys.Add(envelope.IdempotencyKey);
                        return ContractCallResult.Success();
                    },
                };
                using var connection = new SqliteConnection("Data Source=:memory:");
                connection.Open();
                var options = new DbContextOptionsBuilder<AuthoringDbContext>().UseSqlite(connection).Options;
                using (var seed = new AuthoringDbContext(options)) {
                    seed.Database.EnsureCreated();
                    var columns = new List<string>();
                    using (var command = connection.CreateCommand()) {
                        command.CommandText = "PRAGMA table_info('Proposals')";
                        using var reader = command.ExecuteReader();
                        while (reader.Read()) columns.Add(reader.GetString(1));
                    }
                    if (!columns.Contains("{{column}}"))
                        return "missing internal column {{column}}: " + string.Join(",", columns);
                    if (columns.Any(c => c.StartsWith("Proposal_", System.StringComparison.Ordinal)))
                        return "EF renamed a user column: " + string.Join(",", columns);
                    var created = Proposal.Create("p1", new Port());
                    if (!created.IsSuccess) return "create failed: " + created.ErrorMessage;
                    seed.Set<Proposal>().Add(created.Value!);
                    seed.SaveChanges();
                }
                using (var context = new AuthoringDbContext(options)) {
                    var proposal = context.Set<Proposal>().Single(p => p.Id == "p1");
                    if ({{propertyExpression}} != 7)
                        return "user property lost: " + {{propertyExpression}};
                    var result = proposal.Accept(new Note { DocumentId = "doc_1", Revision = 1 }, accepted);
                    if (!result.IsSuccess) return "accept failed: " + result.ErrorMessage;
                    context.SaveChanges();
                }
                using (var context = new AuthoringDbContext(options)) {
                    var proposal = context.Set<Proposal>().Single(p => p.Id == "p1");
                    if ({{propertyExpression}} != 7)
                        return "user property changed after reload: " + {{propertyExpression}};
                    var result = proposal.Revise(new Note { DocumentId = "doc_2", Revision = 2 }, revised);
                    if (!result.IsSuccess) return "revise failed: " + result.ErrorMessage;
                    context.SaveChanges();
                }
                using (var context = new AuthoringDbContext(options)) {
                    var proposal = context.Set<Proposal>().Single(p => p.Id == "p1");
                    if ({{propertyExpression}} != 7)
                        return "user property changed after second reload: " + {{propertyExpression}};
                }
                if (keys.Count != 2) return "wrong key count";
                if (!keys[0].EndsWith(":1", System.StringComparison.Ordinal)) return "first version wrong: " + keys[0];
                if (!keys[1].EndsWith(":2", System.StringComparison.Ordinal)) return "second version wrong: " + keys[1];
                return "ok";
            }
        }
        """;

    [Test]
    public async Task UserEventVersionProperty_KeepsItsColumnAndInternalColumnUsesSuffix() {
        var authoring = Authoring("EventVersion: Number default(7)");
        var (assembly, files) = await Compile(authoring, UserPropertyProbe("proposal.EventVersion", "EventVersion2"));
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        await Assert.That(files["Authoring/Proposal.cs"]).Contains("this._eventVersion");
        await Assert.That(files["Authoring/AuthoringDbContext.cs"]).Contains("HasColumnName(\"EventVersion2\")");
    }

    [Test]
    public async Task UserLowercaseEventVersionProperty_KeepsItsColumnAndInternalColumnUsesCaseInsensitiveSuffix() {
        var authoring = Authoring("eventVersion: Number default(7)");
        var (assembly, files) = await Compile(authoring, UserPropertyProbe("proposal.EventVersion", "EventVersion2"));
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        await Assert.That(files["Authoring/AuthoringDbContext.cs"]).Contains("HasColumnName(\"EventVersion2\")");
    }

    [Test]
    public async Task UserUnderscoreEventVersionProperty_IsNotReservedAndInternalFieldUsesSuffix() {
        var authoring = Authoring("_eventVersion: Number default(7)");
        var (assembly, files) = await Compile(authoring, UserPropertyProbe("proposal._eventVersion", "EventVersion"));
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        await Assert.That(files["Authoring/Proposal.cs"]).Contains("private long _eventVersion2;");
        await Assert.That(files["Authoring/AuthoringDbContext.cs"]).Contains("HasColumnName(\"EventVersion\")");
        await Assert.That(files["Authoring/AuthoringDbContext.cs"]).Contains("HasField(\"_eventVersion2\")");
    }

    [Test]
    public async Task UserEventVersionCollectionBackingField_CollidesWithGeneratedFieldAndTakesSuffix() {
        var authoring = Authoring("eventVersion: many Note2\n          AddNote: action { create in eventVersion { } }", """
        Note2: entity { text: Text default("") }
        """);
        var compiled = Workspace().Compile([
            new WorkspaceDocument("authoring.poly", authoring),
            new WorkspaceDocument("realtime.poly", RealtimeConsumer(authoring)),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var (assembly, files) = CompileWorkspaceAssembly(compiled, """
            using System.Collections.Generic;
            using System.Linq;
            using Authoring;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Authoring;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;

            namespace VersionProbe;
            public static class Probe {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values) => false;
                }
                public static string Run() {
                    var keys = new List<string>();
                    var accepted = new AuthoringProposalAcceptedEventDispatcher {
                        RealtimeObserveAcceptedHandler = envelope => {
                            keys.Add(envelope.IdempotencyKey);
                            return ContractCallResult.Success();
                        },
                    };
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var options = new DbContextOptionsBuilder<AuthoringDbContext>().UseSqlite(connection).Options;
                    using (var seed = new AuthoringDbContext(options)) {
                        seed.Database.EnsureCreated();
                        var created = Proposal.Create("p1", new Port());
                        if (!created.IsSuccess) return "create failed: " + created.ErrorMessage;
                        if (!created.Value!.AddNote().IsSuccess) return "add note failed";
                        seed.Set<Proposal>().Add(created.Value);
                        seed.SaveChanges();
                    }
                    using (var context = new AuthoringDbContext(options)) {
                        var proposal = context.Set<Proposal>().Include(p => p.EventVersion).Single(p => p.Id == "p1");
                        if (proposal.EventVersion.Count != 1) return "collection lost: " + proposal.EventVersion.Count;
                        var result = proposal.Accept(new Note { DocumentId = "doc_1", Revision = 1 }, accepted);
                        if (!result.IsSuccess) return "accept failed: " + result.ErrorMessage;
                        context.SaveChanges();
                    }
                    using (var context = new AuthoringDbContext(options)) {
                        var proposal = context.Set<Proposal>().Include(p => p.EventVersion).Single(p => p.Id == "p1");
                        if (proposal.EventVersion.Count != 1) return "collection lost after reload: " + proposal.EventVersion.Count;
                    }
                    if (keys.Count != 1 || !keys[0].EndsWith(":1", System.StringComparison.Ordinal))
                        return "event version wrong: " + string.Join(",", keys);
                    return string.Join("\n", keys);
                }
            }
            """);
        var generatedKeys = RunProbe(assembly).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await Assert.That(generatedKeys.Length).IsEqualTo(1);
        await Assert.That(generatedKeys[0]).IsEqualTo("9:authoring16:ProposalAccepted8:Proposal2:p11:1");
        await Assert.That(files["Authoring/Proposal.cs"]).Contains("private long _eventVersion2;");
        await Assert.That(files["Authoring/Proposal.cs"]).Contains("private readonly List<Note2> _eventVersion = new List<Note2>();");

        var simulator = new WorkspaceSimulator(compiled);
        var proposalStep = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p1" });
        var feedStep = simulator.Create("realtime", "Feed", new Dictionary<string, object?> { ["Id"] = "p1" });
        await Assert.That(proposalStep.Succeeded && feedStep.Succeeded).IsTrue();
        var addNoteStep = simulator.Invoke("authoring", proposalStep.InstanceId!, "AddNote");
        var acceptStep = simulator.Invoke("authoring", proposalStep.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_1", ["revision"] = 1L },
        });
        await Assert.That(addNoteStep.Succeeded && acceptStep.Succeeded).IsTrue()
            .Because($"{addNoteStep.Message} {acceptStep.Message}");
        var simulatorKeys = new[] { acceptStep.Events.Single().IdempotencyKey };
        await Assert.That(simulatorKeys.SequenceEqual(generatedKeys, StringComparer.Ordinal)).IsTrue();
    }

    [Test]
    public async Task DefaultNames_RemainUnderscoreEventVersionAndEventVersion_AndMatchSimulator() {
        var compiled = Workspace().Compile([
            new WorkspaceDocument("authoring.poly", Authoring("Revision: Number default(0)")),
            new WorkspaceDocument("realtime.poly", RealtimeConsumer(Authoring("Revision: Number default(0)"))),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        const string probe = """
            using System.Collections.Generic;
            using System.Linq;
            using Authoring;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Authoring;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;

            namespace VersionProbe;
            public static class Probe {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values) => false;
                }
                public static string Run() {
                    var keys = new List<string>();
                    var accepted = new AuthoringProposalAcceptedEventDispatcher {
                        RealtimeObserveAcceptedHandler = envelope => {
                            keys.Add(envelope.IdempotencyKey);
                            return ContractCallResult.Success();
                        },
                    };
                    var revised = new AuthoringProposalRevisedEventDispatcher {
                        RealtimeObserveRevisedHandler = envelope => {
                            keys.Add(envelope.IdempotencyKey);
                            return ContractCallResult.Success();
                        },
                    };
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var options = new DbContextOptionsBuilder<AuthoringDbContext>().UseSqlite(connection).Options;
                    using (var seed = new AuthoringDbContext(options)) {
                        seed.Database.EnsureCreated();
                        using var command = connection.CreateCommand();
                        command.CommandText = "PRAGMA table_info('Proposals')";
                        var columns = new List<string>();
                        using (var reader = command.ExecuteReader())
                            while (reader.Read()) columns.Add(reader.GetString(1));
                        if (!columns.Contains("EventVersion"))
                            return "missing EventVersion: " + string.Join(",", columns);
                        var created = Proposal.Create("p1", new Port());
                        if (!created.IsSuccess) return "create failed";
                        seed.Set<Proposal>().Add(created.Value!);
                        seed.SaveChanges();
                    }
                    using (var context = new AuthoringDbContext(options)) {
                        var proposal = context.Set<Proposal>().Single(p => p.Id == "p1");
                        var result = proposal.Accept(new Note { DocumentId = "doc_1", Revision = 1 }, accepted);
                        if (!result.IsSuccess) return "accept failed: " + result.ErrorMessage;
                        context.SaveChanges();
                    }
                    using (var context = new AuthoringDbContext(options)) {
                        var proposal = context.Set<Proposal>().Single(p => p.Id == "p1");
                        var result = proposal.Revise(new Note { DocumentId = "doc_2", Revision = 2 }, revised);
                        if (!result.IsSuccess) return "revise failed: " + result.ErrorMessage;
                        context.SaveChanges();
                    }
                    using (var context = new AuthoringDbContext(options)) {
                        var proposal = context.Set<Proposal>().Single(p => p.Id == "p1");
                        var result = proposal.Revise(new Note { DocumentId = "doc_3", Revision = 3 }, revised);
                        if (!result.IsSuccess) return "revise 2 failed: " + result.ErrorMessage;
                        context.SaveChanges();
                    }
                    return string.Join("\n", keys);
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(files["Authoring/Proposal.cs"]).Contains("private long _eventVersion;");
        await Assert.That(files["Authoring/AuthoringDbContext.cs"]).Contains("HasColumnName(\"EventVersion\")");
        await Assert.That(files["Authoring/AuthoringDbContext.cs"]).Contains("HasField(\"_eventVersion\")");
        var keyText = RunProbe(assembly);
        var reloadKeys = keyText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await Assert.That(reloadKeys.Length).IsEqualTo(3);
        await Assert.That(reloadKeys.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(3);
        await Assert.That(reloadKeys[0]).IsEqualTo("9:authoring16:ProposalAccepted8:Proposal2:p11:1");
        await Assert.That(reloadKeys[1]).IsEqualTo("9:authoring15:ProposalRevised8:Proposal2:p11:2");
        await Assert.That(reloadKeys[2]).IsEqualTo("9:authoring15:ProposalRevised8:Proposal2:p11:3");

        var simulator = new WorkspaceSimulator(compiled);
        var proposalStep = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p1" });
        var feedStep = simulator.Create("realtime", "Feed", new Dictionary<string, object?> { ["Id"] = "p1" });
        await Assert.That(proposalStep.Succeeded && feedStep.Succeeded).IsTrue();
        var acceptStep = simulator.Invoke("authoring", proposalStep.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_1", ["revision"] = 1L },
        });
        var reviseFirstStep = simulator.Invoke("authoring", proposalStep.InstanceId!, "Revise", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_2", ["revision"] = 2L },
        });
        var reviseSecondStep = simulator.Invoke("authoring", proposalStep.InstanceId!, "Revise", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_3", ["revision"] = 3L },
        });
        await Assert.That(acceptStep.Succeeded && reviseFirstStep.Succeeded && reviseSecondStep.Succeeded).IsTrue()
            .Because($"{acceptStep.Message} {reviseFirstStep.Message} {reviseSecondStep.Message}");
        var simulatorKeys = new[] {
            acceptStep.Events.Single().IdempotencyKey,
            reviseFirstStep.Events.Single().IdempotencyKey,
            reviseSecondStep.Events.Single().IdempotencyKey,
        };
        await Assert.That(simulatorKeys.SequenceEqual(reloadKeys, StringComparer.Ordinal)).IsTrue();
    }

    [Test]
    public async Task NonHookActionsBetweenContractEvents_KeepGeneratedAndSimulatorKeysInParity() {
        const string authoring = """
            domain Authoring
            public value Note {
              documentId: Text
              revision: Number
            }
            public entity Proposal key(Id) {
              Id: Text
              Revision: Number default(0)
              Open: stage {
                public action Accept (request: Note) { transition to Accepted }
              }
              Accepted: stage {
                public action Revise (request: Note) { }
                Check: action () { }
                Touch: action () { assign Revision to 1 }
              }
            }
            ProposalAccepted: event Note on Proposal.Accepted
            ProposalRevised: event Note on Proposal.Revise
            """;
        const string probe = """
            using System.Collections.Generic;
            using System.Linq;
            using Authoring;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Authoring;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;

            namespace VersionProbe;
            public static class Probe {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values) => false;
                }
                public static string Run() {
                    var keys = new List<string>();
                    var accepted = new AuthoringProposalAcceptedEventDispatcher {
                        RealtimeObserveAcceptedHandler = envelope => {
                            keys.Add(envelope.IdempotencyKey);
                            return ContractCallResult.Success();
                        },
                    };
                    var revised = new AuthoringProposalRevisedEventDispatcher {
                        RealtimeObserveRevisedHandler = envelope => {
                            keys.Add(envelope.IdempotencyKey);
                            return ContractCallResult.Success();
                        },
                    };
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var options = new DbContextOptionsBuilder<AuthoringDbContext>().UseSqlite(connection).Options;
                    using (var seed = new AuthoringDbContext(options)) {
                        seed.Database.EnsureCreated();
                        var created = Proposal.Create("p1", new Port());
                        if (!created.IsSuccess) return "create failed: " + created.ErrorMessage;
                        seed.Set<Proposal>().Add(created.Value!);
                        seed.SaveChanges();
                    }
                    using (var context = new AuthoringDbContext(options)) {
                        var proposal = context.Set<Proposal>().Single(p => p.Id == "p1");
                        var result = proposal.Accept(new Note { DocumentId = "doc_1", Revision = 1 }, accepted);
                        if (!result.IsSuccess) return "accept failed: " + result.ErrorMessage;
                        var check = proposal.Check();
                        if (!check.IsSuccess) return "check failed: " + check.ErrorMessage;
                        var touch = proposal.Touch();
                        if (!touch.IsSuccess) return "touch failed: " + touch.ErrorMessage;
                        var second = Proposal.Create("p2", new Port());
                        if (!second.IsSuccess) return "second create failed: " + second.ErrorMessage;
                        context.Set<Proposal>().Add(second.Value!);
                        context.SaveChanges();
                    }
                    using (var context = new AuthoringDbContext(options)) {
                        var proposal = context.Set<Proposal>().Single(p => p.Id == "p1");
                        var result = proposal.Revise(new Note { DocumentId = "doc_2", Revision = 2 }, revised);
                        if (!result.IsSuccess) return "revise 1 failed: " + result.ErrorMessage;
                        var check = proposal.Check();
                        if (!check.IsSuccess) return "check 2 failed: " + check.ErrorMessage;
                        context.SaveChanges();
                    }
                    using (var context = new AuthoringDbContext(options)) {
                        var proposal = context.Set<Proposal>().Single(p => p.Id == "p1");
                        var result = proposal.Revise(new Note { DocumentId = "doc_3", Revision = 3 }, revised);
                        if (!result.IsSuccess) return "revise 2 failed: " + result.ErrorMessage;
                        context.SaveChanges();
                    }
                    return string.Join("\n", keys);
                }
            }
            """;
        var compiled = Workspace().Compile([
            new WorkspaceDocument("authoring.poly", authoring),
            new WorkspaceDocument("realtime.poly", RealtimeConsumer(authoring)),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var generatedKeys = RunProbe(assembly).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await Assert.That(generatedKeys.Length).IsEqualTo(3);
        await Assert.That(generatedKeys[0]).IsEqualTo("9:authoring16:ProposalAccepted8:Proposal2:p11:1");
        await Assert.That(generatedKeys[1]).IsEqualTo("9:authoring15:ProposalRevised8:Proposal2:p11:2");
        await Assert.That(generatedKeys[2]).IsEqualTo("9:authoring15:ProposalRevised8:Proposal2:p11:3");

        var simulator = new WorkspaceSimulator(compiled);
        var proposalStep = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p1" });
        var feedStep = simulator.Create("realtime", "Feed", new Dictionary<string, object?> { ["Id"] = "p1" });
        await Assert.That(proposalStep.Succeeded && feedStep.Succeeded).IsTrue();
        var acceptStep = simulator.Invoke("authoring", proposalStep.InstanceId!, "Accept", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_1", ["revision"] = 1L },
        });
        var checkStep = simulator.Invoke("authoring", proposalStep.InstanceId!, "Check");
        var touchStep = simulator.Invoke("authoring", proposalStep.InstanceId!, "Touch");
        var secondStep = simulator.Create("authoring", "Proposal", new Dictionary<string, object?> { ["Id"] = "p2" });
        var reviseFirstStep = simulator.Invoke("authoring", proposalStep.InstanceId!, "Revise", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_2", ["revision"] = 2L },
        });
        var secondCheckStep = simulator.Invoke("authoring", proposalStep.InstanceId!, "Check");
        var reviseSecondStep = simulator.Invoke("authoring", proposalStep.InstanceId!, "Revise", new Dictionary<string, object?> {
            ["request"] = new Dictionary<string, object?> { ["documentId"] = "doc_3", ["revision"] = 3L },
        });
        await Assert.That(acceptStep.Succeeded && checkStep.Succeeded && touchStep.Succeeded
            && secondStep.Succeeded && reviseFirstStep.Succeeded && secondCheckStep.Succeeded
            && reviseSecondStep.Succeeded).IsTrue()
            .Because($"{acceptStep.Message} {checkStep.Message} {touchStep.Message} {secondStep.Message} "
                + $"{reviseFirstStep.Message} {secondCheckStep.Message} {reviseSecondStep.Message}");
        await Assert.That(checkStep.Events.Count).IsEqualTo(0);
        await Assert.That(touchStep.Events.Count).IsEqualTo(0);
        await Assert.That(secondCheckStep.Events.Count).IsEqualTo(0);
        var simulatorKeys = new[] {
            acceptStep.Events.Single().IdempotencyKey,
            reviseFirstStep.Events.Single().IdempotencyKey,
            reviseSecondStep.Events.Single().IdempotencyKey,
        };
        await Assert.That(simulatorKeys.SequenceEqual(generatedKeys, StringComparer.Ordinal)).IsTrue();
    }

    [Test]
    public async Task ReadOnlyAction_OnContractEventEntity_DoesNotBumpEventVersion_OrSave() {
        const string authoring = """
            domain Authoring
            public value Note {
              documentId: Text
              revision: Number
            }
            public entity Proposal key(Id) {
              Id: Text
              Revision: Number default(0)
              Open: stage {
                public action Accept (request: Note) { transition to Accepted }
              }
              Accepted: stage {
                public action Revise (request: Note) { }
                Check: action () { }
              }
            }
            ProposalAccepted: event Note on Proposal.Accepted
            ProposalRevised: event Note on Proposal.Revise
            """;
        const string probe = """
            using System.Collections.Generic;
            using System.Linq;
            using Authoring;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Poly.Generated.Authoring;
            using Poly.Generated.Contracts;
            using Poly.Generated.Host;
            using Poly.Runtime;

            namespace VersionProbe;
            public static class Probe {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, IReadOnlyList<string> properties, IReadOnlyList<string> values) => false;
                }
                private static long EventVersion(SqliteConnection connection) {
                    using var command = connection.CreateCommand();
                    command.CommandText = "SELECT EventVersion FROM Proposals WHERE Id = 'p1'";
                    return System.Convert.ToInt64(command.ExecuteScalar());
                }
                public static string Run() {
                    var keys = new List<string>();
                    var accepted = new AuthoringProposalAcceptedEventDispatcher {
                        RealtimeObserveAcceptedHandler = envelope => {
                            keys.Add(envelope.IdempotencyKey);
                            return ContractCallResult.Success();
                        },
                    };
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var options = new DbContextOptionsBuilder<AuthoringDbContext>().UseSqlite(connection).Options;
                    using (var seed = new AuthoringDbContext(options)) {
                        seed.Database.EnsureCreated();
                        var created = Proposal.Create("p1", new Port());
                        if (!created.IsSuccess) return "create failed: " + created.ErrorMessage;
                        seed.Set<Proposal>().Add(created.Value!);
                        seed.SaveChanges();
                    }
                    using (var context = new AuthoringDbContext(options)) {
                        var proposal = context.Set<Proposal>().Single(p => p.Id == "p1");
                        var result = proposal.Accept(new Note { DocumentId = "doc_1", Revision = 1 }, accepted);
                        if (!result.IsSuccess) return "accept failed: " + result.ErrorMessage;
                        context.SaveChanges();
                    }
                    if (EventVersion(connection) != 1) return "accept version wrong: " + EventVersion(connection);
                    using (var context = new AuthoringDbContext(options)) {
                        var proposal = context.Set<Proposal>().Single(p => p.Id == "p1");
                        var check = proposal.Check();
                        if (!check.IsSuccess) return "direct check failed: " + check.ErrorMessage;
                        context.SaveChanges();
                    }
                    if (EventVersion(connection) != 1)
                        return "read-only action changed event version: " + EventVersion(connection);
                    if (keys.Count != 1 || !keys[0].EndsWith(":1", System.StringComparison.Ordinal))
                        return "event key wrong: " + string.Join(",", keys);
                    return "ok";
                }
            }
            """;
        var compiled = Workspace().Compile([
            new WorkspaceDocument("authoring.poly", authoring),
            new WorkspaceDocument("realtime.poly", RealtimeConsumer(authoring)),
        ]);
        await Assert.That(compiled.Succeeded).IsTrue().Because(
            string.Join("; ", compiled.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        var proposalSource = files["Authoring/Proposal.cs"];
        var checkStart = proposalSource.IndexOf("public DomainResult Check(", StringComparison.Ordinal);
        await Assert.That(checkStart).IsGreaterThanOrEqualTo(0);
        var checkEnd = proposalSource.IndexOf("\n    public ", checkStart + 1, StringComparison.Ordinal);
        var checkMethod = checkEnd < 0 ? proposalSource[checkStart..] : proposalSource[checkStart..checkEnd];
        await Assert.That(checkMethod).DoesNotContain("CaptureActionState");
        await Assert.That(checkMethod).DoesNotContain("_eventVersion");
        var handlerFile = files.FirstOrDefault(file =>
            file.Key.StartsWith("Authoring/", StringComparison.Ordinal) && file.Value.Contains("CheckAsync", StringComparison.Ordinal));
        await Assert.That(handlerFile.Key).IsNotNull();
        var handlerStart = handlerFile.Value.IndexOf("CheckAsync", StringComparison.Ordinal);
        var handlerEnd = handlerFile.Value.IndexOf("\n    }\n", handlerStart, StringComparison.Ordinal);
        var checkHandler = handlerEnd < 0 ? handlerFile.Value[handlerStart..] : handlerFile.Value[handlerStart..(handlerEnd + 7)];
        await Assert.That(checkHandler).DoesNotContain("SaveChanges");
    }
}
