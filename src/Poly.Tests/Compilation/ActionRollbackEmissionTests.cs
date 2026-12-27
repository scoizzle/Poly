using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// Wave 10 action rollback emission:
/// #1650 read-only actions on contract-event entities emit no wrapper and no event-version bump;
/// #1648 collection snapshots restore membership/order and in-place child state;
/// #1637 snapshots are typed, emitted only for post-mutation fallible actions, taken after validation,
/// and related targets are captured only when the action actually mutates them.
/// </summary>
public sealed class ActionRollbackEmissionTests {
    private const string Rollback = """
        domain Rollback

        Kid: entity key(Id) {
          Id: Text unique prefixed("kid_")
          Value: Number default(0)

          Set: action (next: Number) { assign Value to next }
        }

        Bag: entity key(Id) {
          Id: Text unique prefixed("bag_")
          Flag: Boolean default(false)
          SafeCount: Number default(0)
          kids: many Kid
          NegativeCount: policy { SafeCount < 0 }

          Safe: action {
            assign Flag to true
            assign SafeCount to 1
          }
          Risky: action {
            assign Flag to true
            assign SafeCount to SafeCount + 1
          }
          GuardedWrite: action (limit: Number) require limit > 0 {
            assign Flag to true
            assign SafeCount to SafeCount + limit
          }
          Fail: action require NegativeCount {
            assign Flag to false
          }
          MutateKids: action (next: Number) {
            for kids as k invoke k.Set(next: next)
            assign Flag to true
            invoke Fail
          }
          Add: action () -> Kid {
            create in kids { }
          }
        }
        """;

    private const string ReadOnlyParameter = """
        domain Params

        Peer: entity key(Id) {
          Id: Text unique prefixed("peer_")
          Active: Boolean default(true)
          Label: Text default("")
          kids: many Child
        }

        Child: entity key(Id) {
          Id: Text unique prefixed("child_")
          peer: Peer
        }

        Holder: entity key(Id) {
          Id: Text unique prefixed("holder_")
          Flag: Boolean default(false)
          Count: Number default(0)

          ReadOnlyParam: action (peer: Peer) {
            assign Flag to true
            assign Count to Count + 1
          }
          LinkPeer: action (peer: Peer) {
            create Child { peer: peer }
            assign Count to Count + 1
          }
        }
        """;

    private const string Events = """
        domain Events

        public value CheckedPayload { completed: Boolean }

        public entity Report key(Id) {
          Id: Text unique prefixed("report_")
          completed: Boolean default(false)

          public action Check () { }
          public action Complete () require not completed { assign completed to true }
        }

        Checked: event CheckedPayload on Report.Complete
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
        files.Add(("RollbackProbe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static string RunProbe(Assembly assembly) =>
        assembly.GetType("RollbackProbe.Probe")!.GetMethod("Run")!.Invoke(null, null) as string ?? "";

    private static string MethodSlice(string source, string methodMarker) {
        var start = source.IndexOf(methodMarker, StringComparison.Ordinal);
        if (start < 0)
            return "";
        var next = source.IndexOf("\n    public ", start + methodMarker.Length, StringComparison.Ordinal);
        return next < 0 ? source[start..] : source[start..next];
    }

    [Test]
    public async Task InPlaceChildMutationRollback_RestoresChildren_AndSimulatorAgrees() {
        var compiled = Compile(("rollback.poly", Rollback));
        const string probe = """
            using System;
            using System.Linq;
            using Rollback;
            using Poly.Runtime;

            namespace RollbackProbe;
            public static class Probe {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);
                public static string Run() {
                    var bag = Must(Bag.Create());
                    Must(bag.Add());
                    Must(bag.Add());
                    var failed = bag.MutateKids(next: 42);
                    if (failed.IsSuccess)
                        return "mutate succeeded";
                    if (bag.Flag)
                        return "failed mutate left Flag";
                    if (bag.Kids.Count != 2)
                        return "failed mutate changed kids count=" + bag.Kids.Count;
                    if (bag.Kids.Any(kid => kid.Value != 0))
                        return "failed mutate left child value dirty: " + string.Join(",", bag.Kids.Select(kid => kid.Value));
                    return "ok";
                }
            }
            """;
        var (assembly, files) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
        // The snapshot is typed: no object-slot array and no boxing of values.
        var bag = files["Rollback/Bag.cs"];
        await Assert.That(bag).Contains("internal __BagActionState CaptureActionState()");
        await Assert.That(bag).DoesNotContain("object?[]");
        await Assert.That(bag).DoesNotContain("new object");

        var simulator = new WorkspaceSimulator(compiled);
        var created = simulator.Create("rollback", "Bag");
        await Assert.That(created.Succeeded).IsTrue().Because(created.Message ?? "");
        var first = simulator.Invoke("rollback", created.InstanceId!, "Add", new Dictionary<string, object?>());
        var second = simulator.Invoke("rollback", created.InstanceId!, "Add", new Dictionary<string, object?>());
        await Assert.That(first.Succeeded && second.Succeeded).IsTrue().Because($"{first.Message} {second.Message}");
        var failedStep = simulator.Invoke("rollback", created.InstanceId!, "MutateKids",
            new Dictionary<string, object?> { ["next"] = 42L });
        await Assert.That(failedStep.Succeeded).IsFalse();
        var bagAfter = simulator.FindInstance("rollback", created.InstanceId!)!;
        static object? Property(IReadOnlyDictionary<string, object?> properties, string name) =>
            properties.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        await Assert.That(Convert.ToBoolean(Property(bagAfter.Properties, "flag"))).IsFalse();
        var kids = simulator.Instances("rollback").Where(instance => instance.EntityName == "Kid").ToList();
        await Assert.That(kids.Count).IsEqualTo(2);
        await Assert.That(kids.All(kid => Convert.ToInt64(Property(kid.Properties, "value")) == 0L)).IsTrue();
    }

    [Test]
    public async Task CollectionSnapshot_RestoresRemovedAndReorderedMembership_PreservingListIdentity() {
        var compiled = Compile(("rollback.poly", Rollback));
        const string probe = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Reflection;
            using Rollback;
            using Poly.Runtime;

            namespace RollbackProbe;
            public static class Probe {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);
                public static string Run() {
                    var bag = Must(Bag.Create());
                    Must(bag.Add());
                    Must(bag.Add());
                    Must(bag.Add());
                    var field = typeof(Bag).GetField("_kids", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var list = (List<Kid>)field.GetValue(bag)!;
                    var originalIds = bag.Kids.Select(kid => kid.Id).ToList();
                    var state = typeof(Bag).GetMethod("CaptureActionState", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(bag, null)!;
                    list.RemoveAt(0);
                    list.Reverse();
                    list.Add(Must(Kid.Create()));
                    typeof(Bag).GetMethod("RestoreActionState", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(bag, new[] { state });
                    if (!ReferenceEquals(list, field.GetValue(bag)))
                        return "collection identity changed";
                    var restoredIds = bag.Kids.Select(kid => kid.Id).ToList();
                    if (!restoredIds.SequenceEqual(originalIds))
                        return "membership/order not restored: " + string.Join(",", restoredIds) + " vs " + string.Join(",", originalIds);
                    return "ok";
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        await Assert.That(RunProbe(assembly)).IsEqualTo("ok");
    }

    [Test]
    public async Task ReadOnlyParameterTarget_IsNotCaptured_AndLinkedPeerIs() {
        var compiled = Compile(("params.poly", ReadOnlyParameter));
        const string probe = """
            using Params;
            namespace RollbackProbe;
            public static class Probe { public static string Run() => "ok"; }
            """;
        var (_, files) = CompileWorkspaceAssembly(compiled, probe);
        var holder = files["Params/Holder.cs"];
        await Assert.That(holder).Contains("internal __HolderActionState CaptureActionState()");
        // ReadOnlyParam never mutates peer: only this entity's state is captured (no related target locals).
        var readOnly = MethodSlice(holder, "public DomainResult ReadOnlyParam(");
        await Assert.That(readOnly).Contains("this.CaptureActionState()");
        await Assert.That(readOnly).DoesNotContain("__savedTarget");
        await Assert.That(readOnly).DoesNotContain("CaptureActionState();\n        if (__savedTarget");
        // LinkPeer wires peer into a created child, so the peer inverse collection is a real mutation target.
        var linker = MethodSlice(holder, "public DomainResult LinkPeer(");
        await Assert.That(linker).Contains("__savedTargetState0");
        await Assert.That(holder).DoesNotContain("object?[]");
        await Assert.That(holder).DoesNotContain("new object");
    }

    [Test]
    public async Task NoWrapperForInfallibleAssigns_GuardRunsBeforeCapture_AndReadOnlyContractActionNeedsNoWrapper() {
        var compiled = Compile(("rollback.poly", Rollback));
        const string probe = """
            namespace RollbackProbe;
            public static class Probe { public static string Run() => "ok"; }
            """;
        var (_, rollbackFiles) = CompileWorkspaceAssembly(compiled, probe);
        var bag = rollbackFiles["Rollback/Bag.cs"];
        var safe = MethodSlice(bag, "public DomainResult Safe(");
        await Assert.That(safe).DoesNotContain("CaptureActionState");
        await Assert.That(safe).DoesNotContain("__BodyOfSafe");
        var risky = MethodSlice(bag, "public DomainResult Risky(");
        await Assert.That(risky).Contains("CaptureActionState");
        var guardedWrite = MethodSlice(bag, "public DomainResult GuardedWrite(");
        var guardLine = guardedWrite
            .Split('\n')
            .FirstOrDefault(line => line.Contains("blocked by guard", StringComparison.Ordinal));
        await Assert.That(guardLine).IsNotNull();
        var guardPos = guardedWrite.IndexOf(guardLine!, StringComparison.Ordinal);
        var capturePos = guardedWrite.IndexOf("this.CaptureActionState()", StringComparison.Ordinal);
        await Assert.That(guardPos).IsGreaterThanOrEqualTo(0);
        await Assert.That(capturePos).IsGreaterThan(guardPos)
            .Because("validation runs before the rollback snapshot is captured");

        var eventsCompiled = Compile(("events.poly", Events));
        const string eventsProbe = """
            using System;
            using System.Collections.Generic;
            using Events;
            using Poly.Runtime;

            namespace RollbackProbe;
            public static class Probe {
                private sealed class Port : IStoragePort {
                    public bool Exists(string entity, string property, string value) => false;
                    public bool ExistsKey(string entity, System.Collections.Generic.IReadOnlyList<string> properties, System.Collections.Generic.IReadOnlyList<string> values) => false;
                }
                private sealed class Handler : ICheckedHandler {
                    public List<long> Versions = new();
                    public DomainResult Handle(string aggregateId, long version, bool completed) {
                        Versions.Add(version);
                        return DomainResult.Success();
                    }
                }
                private static T Must<T>(DomainResult<T> result) =>
                    result.IsSuccess ? result.Value : throw new Exception(result.ErrorMessage);
                public static string Run() {
                    var report = Must(Report.Create());
                    if (!report.Check().IsSuccess)
                        return "read-only check failed";
                    var handler = new Handler();
                    var completed = report.Complete(handler);
                    if (!completed.IsSuccess)
                        return "complete failed: " + completed.ErrorMessage;
                    if (handler.Versions.Count != 1 || handler.Versions[0] != 1)
                        return "read-only action bumped event version: " + string.Join(",", handler.Versions);
                    return "ok";
                }
            }
            """;
        var (eventsAssembly, eventFiles) = CompileWorkspaceAssembly(eventsCompiled, eventsProbe);
        await Assert.That(RunProbe(eventsAssembly)).IsEqualTo("ok");
        var reportSource = eventFiles["Events/Report.cs"];
        var check = MethodSlice(reportSource, "public DomainResult Check(");
        await Assert.That(check).DoesNotContain("CaptureActionState");
        await Assert.That(check).DoesNotContain("_eventVersion");
        await Assert.That(check).DoesNotContain("__BodyOfCheck");
        var handlerFile = eventFiles.FirstOrDefault(file =>
            file.Key.StartsWith("Events/", StringComparison.Ordinal) && file.Value.Contains("CheckAsync", StringComparison.Ordinal));
        await Assert.That(handlerFile.Key).IsNotNull();
        var checkHandler = MethodSlice(handlerFile.Value, "CheckAsync");
        await Assert.That(checkHandler).DoesNotContain("SaveChanges");
    }

    [Test]
    public async Task UnsupportedCollectionMutation_LinkAndUnlink_FailClosedAtAnalysis() {
        var compiled = Workspace().Compile([
            new WorkspaceDocument("link.poly", """
                domain Board
                Task: entity { Name: Text }
                Board: entity {
                  Note: Text optional
                  Backlog: many Task
                  Active: many Task
                  Move: action { for t in Backlog { link Active to t } }
                }
                """),
        ]);
        await Assert.That(compiled.Succeeded).IsFalse();
        var diagnostic = compiled.Diagnostics.First(d => d.Code == "DMEFF020");
        await Assert.That(diagnostic.Message).Contains("link Active to t");
    }
}
