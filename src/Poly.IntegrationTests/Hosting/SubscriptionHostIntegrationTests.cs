using System.Reflection;

using Poly.Compilation;
using Poly.DomainModeling.Compile;
using Poly.Extensions.Product;
using Poly.Extensions.Storage;
using Poly.Extensions.Storage.Sqlite;
using Poly.Tests.Hosting;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.Hosting;

/// <summary>
/// Generated Host subscription paths end to end over EF SQLite: atomic delivery and rollback
/// across same-target connections in one ambient transaction (including a cross-domain direct
/// call inside the subscriber), the cycle backstop, create-time firing, and stage invariant
/// enforcement on a subscription write. Probes locate generated subscription adapters by their
/// generated shape instead of pinning generated interface/class spellings.
/// </summary>
public sealed class SubscriptionHostIntegrationTests {
    private static WorkspaceCompiler Workspace() =>
        HostCompilation.CreateWorkspaceCompiler(ProductCatalog.Catalog, ProductCatalog.ImplicitIds);

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) {
        var compiled = Workspace().Compile([
            .. documents.Select(document => new WorkspaceDocument(document.File, document.Source)),
        ]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(diagnostic => diagnostic.IsError)
                    .Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")));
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
                && !string.Equals(Path.GetFileName(path), "GlobalUsings.cs", StringComparison.Ordinal)
                // An actor domain's ASP.NET authorization wiring is host-only; this in-process probe has no web references.
                && !string.Equals(Path.GetFileName(path), $"{domainName}Authorization.cs", StringComparison.Ordinal)))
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
        files.Add(("SubscriptionIntegrationProbe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static async Task<string> RunProbe(WorkspaceCompileResult compiled, string probeSource) {
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probeSource);
        var method = assembly.GetType("SubscriptionIntegrationProbe.Probe")!
            .GetMethod("Execute", BindingFlags.Public | BindingFlags.Static)!;
        var task = (Task<string>)method.Invoke(null, null)!;
        return await task;
    }

    private const string ProbeUsings = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Linq;
        using System.Reflection;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Poly.Generated.Host;
        using Poly.Runtime;
        using static SubscriptionIntegrationProbe.ProbeSupport;

        """;

    private const string ProbeSupport = """
        namespace SubscriptionIntegrationProbe;
        internal static class ProbeSupport
        {
            public static void ExecuteScript(SqliteConnection connection, string script)
            {
                using var command = connection.CreateCommand();
                command.CommandText = script;
                command.ExecuteNonQuery();
            }

            public static object Construct(Type type, object primary, params object[] deps)
            {
                foreach (var ctor in type.GetConstructors().OrderByDescending(c => c.GetParameters().Length))
                {
                    var parameters = ctor.GetParameters();
                    var args = new object?[parameters.Length];
                    var ok = true;
                    for (var index = 0; index < parameters.Length; index++)
                    {
                        var parameter = parameters[index];
                        if (parameter.ParameterType.IsInstanceOfType(primary))
                        {
                            args[index] = primary;
                            continue;
                        }
                        var dependency = deps.FirstOrDefault(candidate => parameter.ParameterType.IsInstanceOfType(candidate));
                        if (dependency is not null)
                        {
                            args[index] = dependency;
                            continue;
                        }
                        if (parameter.HasDefaultValue)
                        {
                            args[index] = parameter.DefaultValue;
                            continue;
                        }
                        ok = false;
                        break;
                    }
                    if (ok)
                        return ctor.Invoke(args);
                }
                throw new InvalidOperationException("No usable constructor for " + type.FullName);
            }

            public static List<object> SubscriberAdapters(Assembly assembly, object options, params object[] deps) =>
                assembly.GetTypes()
                    .Where(type => type.Namespace == "Poly.Generated.Host"
                        && type.Name.EndsWith("SubscriberAdapter", StringComparison.Ordinal))
                    .OrderBy(type => type.Name, StringComparer.Ordinal)
                    .Select(type => Construct(type, options, deps))
                    .ToList();

            public static async Task<object> InvokeTaskAsync(object target, string name, params object?[] leading)
            {
                var method = target.GetType().GetMethods()
                    .FirstOrDefault(candidate => candidate.Name == name
                        && candidate.GetParameters().Length >= leading.Length
                        && Enumerable.Range(0, leading.Length).All(index =>
                            leading[index] is null
                            || candidate.GetParameters()[index].ParameterType.IsInstanceOfType(leading[index])));
                if (method is null)
                    throw new InvalidOperationException("No method " + name + " on " + target.GetType().FullName);
                var parameters = method.GetParameters();
                var args = new object?[parameters.Length];
                Array.Copy(leading, args, leading.Length);
                for (var index = leading.Length; index < parameters.Length; index++)
                {
                    if (parameters[index].HasDefaultValue)
                        args[index] = parameters[index].DefaultValue;
                    else if (parameters[index].ParameterType == typeof(CancellationToken))
                        args[index] = CancellationToken.None;
                    else
                        throw new InvalidOperationException("No argument for " + parameters[index].Name);
                }
                var task = (Task)method.Invoke(target, args)!;
                await task.ConfigureAwait(false);
                return task.GetType().GetProperty("Result")?.GetValue(task) ?? task;
            }

            public static bool Succeeded(object result) =>
                (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

            public static string FailureKind(object result)
            {
                var error = result.GetType().GetProperty("Error")!.GetValue(result);
                return error?.GetType().GetProperty("Kind")!.GetValue(error)?.ToString() ?? "";
            }

            public static string ErrorMessage(object result) =>
                result.GetType().GetProperty("ErrorMessage")?.GetValue(result) as string
                ?? result.GetType().GetProperty("Error")?.GetValue(result)?.GetType().GetProperty("Message")?.GetValue(result.GetType().GetProperty("Error")!.GetValue(result)) as string
                ?? "";
        }
        """;

    private const string Producer = """
        domain Producer
        uses sqlite

        Run: internal entity key(Id) {
          Id: Text
          Draft: stage {
            Publish: internal action { transition to Published }
          }
          Published: stage { }
        }
        """;

    private const string Guards = """
        domain Guards
        uses sqlite

        Gate: internal entity key(Id) {
          Id: Text
          Allowed: Boolean default(false)
          Count: Number default(0)
          Block: internal action require Allowed { assign Count to Count + 1 }
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostSubscription_AtomicDeliveryRollback_AndCrossDomainDirectCall(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer
            uses guards

            FirstTracker: public entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }

            Zapper: public entity key(Id) {
              Id: Text
              run: Run optional
              gate: Gate optional
              when run Published { invoke gate.Block }
            }
            """;
        var compiled = Compile(
            ("producer.poly", Producer),
            ("guards.poly", Guards),
            ("consumer.poly", consumer));
        var probe = ProbeUsings + "using Consumer;\nusing Guards;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "poly_sub_host_" + Guid.NewGuid().ToString("N"));
                    System.IO.Directory.CreateDirectory(directory);
                    try
                    {
                        var path = System.IO.Path.Combine(directory, "shared.sqlite");
                        var connectionString = "Data Source=" + path;
                        var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connectionString).Options;
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connectionString).Options;
                        var guardOptions = new DbContextOptionsBuilder<GuardsDbContext>().UseSqlite(connectionString).Options;
                        using var setupConnection = new SqliteConnection(connectionString);
                        setupConnection.Open();
                        using (var setup = new ProducerDbContext(producerOptions))
                            ProbeSupport.ExecuteScript(setupConnection, setup.Database.GenerateCreateScript());
                        using (var setup = new ConsumerDbContext(consumerOptions))
                            ProbeSupport.ExecuteScript(setupConnection, setup.Database.GenerateCreateScript());
                        using (var setup = new GuardsDbContext(guardOptions))
                            ProbeSupport.ExecuteScript(setupConnection, setup.Database.GenerateCreateScript());
                        setupConnection.Close();

                        var assembly = typeof(Run).Assembly;
                        var guardAccessType = assembly.GetTypes().Single(type =>
                            type.Namespace == "Poly.Generated.Host"
                            && type.Name.EndsWith("GateAccessAdapter", StringComparison.Ordinal));
                        var guardAccess = Activator.CreateInstance(guardAccessType, guardOptions)!;

                        using (var db = new ProducerDbContext(producerOptions))
                        {
                            var run1 = await ProbeSupport.InvokeTaskAsync(Construct(typeof(RunActions), db), "CreateAsync", "r1");
                            if (!ProbeSupport.Succeeded(run1)) return "seed run1: " + ProbeSupport.ErrorMessage(run1);
                            var run2 = await ProbeSupport.InvokeTaskAsync(Construct(typeof(RunActions), db), "CreateAsync", "r2");
                            if (!ProbeSupport.Succeeded(run2)) return "seed run2: " + ProbeSupport.ErrorMessage(run2);
                        }
                        using (var db = new GuardsDbContext(guardOptions))
                        {
                            var gate1 = await ProbeSupport.InvokeTaskAsync(Construct(typeof(GateActions), db), "CreateAsync", "g1", true);
                            if (!ProbeSupport.Succeeded(gate1)) return "seed gate1: " + ProbeSupport.ErrorMessage(gate1);
                            var gate2 = await ProbeSupport.InvokeTaskAsync(Construct(typeof(GateActions), db), "CreateAsync", "g2", false);
                            if (!ProbeSupport.Succeeded(gate2)) return "seed gate2: " + ProbeSupport.ErrorMessage(gate2);
                        }
                        using (var db = new ConsumerDbContext(consumerOptions))
                        {
                            var first1 = await ProbeSupport.InvokeTaskAsync(
                                Construct(typeof(FirstTrackerActions), db), "CreateAsync", "f1", "r1", false);
                            if (!ProbeSupport.Succeeded(first1)) return "seed first1: " + ProbeSupport.ErrorMessage(first1);
                            var first2 = await ProbeSupport.InvokeTaskAsync(
                                Construct(typeof(FirstTrackerActions), db), "CreateAsync", "f2", "r2", false);
                            if (!ProbeSupport.Succeeded(first2)) return "seed first2: " + ProbeSupport.ErrorMessage(first2);
                            var zapper1 = await ProbeSupport.InvokeTaskAsync(
                                Construct(typeof(ZapperActions), db, guardAccess), "CreateAsync", "z1", "r1", "g1");
                            if (!ProbeSupport.Succeeded(zapper1)) return "seed zapper1: " + ProbeSupport.ErrorMessage(zapper1);
                            var zapper2 = await ProbeSupport.InvokeTaskAsync(
                                Construct(typeof(ZapperActions), db, guardAccess), "CreateAsync", "z2", "r2", "g2");
                            if (!ProbeSupport.Succeeded(zapper2)) return "seed zapper2: " + ProbeSupport.ErrorMessage(zapper2);
                        }

                        var adapters = ProbeSupport.SubscriberAdapters(assembly, consumerOptions, guardAccess);

                        using (var db = new ProducerDbContext(producerOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapters.ToArray());
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "r1");
                            if (!ProbeSupport.Succeeded(publish))
                                return "publish r1 failed: " + ProbeSupport.FailureKind(publish) + " " + ProbeSupport.ErrorMessage(publish);
                        }
                        using (var producer = new ProducerDbContext(producerOptions))
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        using (var gateDb = new GuardsDbContext(guardOptions))
                        {
                            if (producer.Runs.Single(row => row.Id == "r1").CurrentStage.ToString() != "Published")
                                return "producer r1 not committed";
                            if (!consumerDb.FirstTrackers.Single(row => row.Id == "f1").Flag)
                                return "first subscriber r1 not committed";
                            if (gateDb.Gates.Single(row => row.Id == "g1").Count != 1L)
                                return "cross-domain direct call not committed";
                        }

                        using (var db = new ProducerDbContext(producerOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapters.ToArray());
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "r2");
                            if (ProbeSupport.Succeeded(publish))
                                return "publish r2 should have failed";
                            if (ProbeSupport.FailureKind(publish) != "Policy")
                                return "wrong failure kind: " + ProbeSupport.FailureKind(publish);
                        }
                        using (var producer = new ProducerDbContext(producerOptions))
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        using (var gateDb = new GuardsDbContext(guardOptions))
                        {
                            if (producer.Runs.Single(row => row.Id == "r2").CurrentStage.ToString() != "Draft")
                                return "producer r2 was not rolled back";
                            if (consumerDb.FirstTrackers.Single(row => row.Id == "f2").Flag)
                                return "earlier subscriber r2 was not rolled back";
                            if (gateDb.Gates.Single(row => row.Id == "g2").Count != 0L)
                                return "failing direct call mutated target";
                            if (!consumerDb.FirstTrackers.Single(row => row.Id == "f1").Flag
                                || producer.Runs.Single(row => row.Id == "r1").CurrentStage.ToString() != "Published")
                                return "earlier committed group changed";
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { System.IO.Directory.Delete(directory, recursive: true); }
                        catch (System.IO.IOException) { }
                    }
                }
            }
            """;
        await Assert.That(await RunProbe(compiled, probe)).IsEqualTo("ok");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostSubscription_HandlerReadsActor_RunsWithOriginatingPrincipal(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Employee: actor {
              Email: Text key
            }

            Tracker: public entity key(Id) {
              Id: Text
              run: Run optional
              ClosedBy: Text optional
              when run Published { assign ClosedBy to actor.Id }
            }
            """;
        var compiled = Compile(
            ("producer.poly", Producer),
            ("consumer.poly", consumer));
        var probe = ProbeUsings + "using Consumer;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        foreach (var id in new[] { "r1", "r2" })
                        {
                            var run = await ProbeSupport.InvokeTaskAsync(Construct(typeof(RunActions), db), "CreateAsync", id);
                            if (!ProbeSupport.Succeeded(run)) return "seed " + id + ": " + ProbeSupport.ErrorMessage(run);
                        }
                    }
                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        foreach (var (id, runId) in new[] { ("t1", "r1"), ("t2", "r2") })
                        {
                            var tracker = await ProbeSupport.InvokeTaskAsync(
                                Construct(typeof(TrackerActions), db), "CreateAsync", id, runId, null);
                            if (!ProbeSupport.Succeeded(tracker)) return "seed " + id + ": " + ProbeSupport.ErrorMessage(tracker);
                        }
                    }

                    var adapters = ProbeSupport.SubscriberAdapters(typeof(Run).Assembly, consumerOptions);
                    var alice = new Principal("alice");
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = ProbeSupport.Construct(typeof(RunActions), db, adapters.ToArray());
                        var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "r1", alice);
                        if (!ProbeSupport.Succeeded(publish))
                            return "publish r1 failed: " + ProbeSupport.FailureKind(publish) + " " + ProbeSupport.ErrorMessage(publish);
                    }
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = ProbeSupport.Construct(typeof(RunActions), db, adapters.ToArray());
                        var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "r2");
                        if (ProbeSupport.Succeeded(publish))
                            return "publish r2 without a principal should have failed";
                        if (ProbeSupport.FailureKind(publish) != "Unauthenticated")
                            return "wrong failure kind: " + ProbeSupport.FailureKind(publish);
                    }
                    using (var producer = new ProducerDbContext(producerOptions))
                    using (var consumerDb = new ConsumerDbContext(consumerOptions))
                    {
                        if (consumerDb.Trackers.Single(row => row.Id == "t1").ClosedBy != "alice")
                            return "subscriber did not read the originating principal";
                        if (producer.Runs.Single(row => row.Id == "r1").CurrentStage.ToString() != "Published")
                            return "producer r1 not committed";
                        if (consumerDb.Trackers.Single(row => row.Id == "t2").ClosedBy is not null)
                            return "unauthenticated subscriber wrote";
                        if (producer.Runs.Single(row => row.Id == "r2").CurrentStage.ToString() != "Draft")
                            return "producer r2 was not rolled back";
                    }
                    return "ok";
                }
            }
            """;
        await Assert.That(await RunProbe(compiled, probe)).IsEqualTo("ok");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostSubscription_TwoHopChainAndRoundTrip_CarryOriginatingPrincipal(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string mid = """
            domain Mid
            uses sqlite
            uses producer

            Mid: internal entity key(Id) {
              Id: Text
              run: Run optional
              Draft: stage {
                when run Published { transition to Observed }
              }
              Observed: stage { }
            }
            """;
        const string leaf = """
            domain Leaf
            uses sqlite
            uses mid

            Employee: actor {
              Email: Text key
            }

            Leaf: public entity key(Id) {
              Id: Text
              mid: Mid optional
              ClosedBy: Text optional
              when mid Observed { assign ClosedBy to actor.Id }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Employee: actor {
              Email: Text key
            }

            Desk: public entity key(Id) {
              Id: Text
              run: Run
              Go: public action { invoke run.Publish }
            }

            Tracker: public entity key(Id) {
              Id: Text
              run: Run optional
              ClosedBy: Text optional
              when run Published { assign ClosedBy to actor.Id }
            }
            """;
        var twoHop = Compile(("producer.poly", Producer), ("mid.poly", mid), ("leaf.poly", leaf));
        var twoHopProbe = ProbeUsings + "using Leaf;\nusing Mid;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                private static object Adapter(Assembly assembly, string name, params object[] args) =>
                    Activator.CreateInstance(assembly.GetTypes().Single(type =>
                        type.Namespace == "Poly.Generated.Host" && type.Name == name), args)!;

                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                    var midOptions = new DbContextOptionsBuilder<MidDbContext>().UseSqlite(connection).Options;
                    var leafOptions = new DbContextOptionsBuilder<LeafDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new MidDbContext(midOptions))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new LeafDbContext(leafOptions))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    var assembly = typeof(Run).Assembly;
                    var leafAdapter = Adapter(assembly, "LeafMidObservedSubscriberAdapter", leafOptions);
                    var midAdapter = ProbeSupport.Construct(assembly.GetTypes().Single(type =>
                        type.Namespace == "Poly.Generated.Host" && type.Name == "MidDraftRunPublishedSubscriberAdapter"),
                        midOptions, leafAdapter);
                    foreach (var (runId, midId, leafId) in new[] { ("r1", "m1", "l1"), ("r2", "m2", "l2") })
                    {
                        using (var db = new ProducerDbContext(producerOptions))
                        {
                            var run = await ProbeSupport.InvokeTaskAsync(Construct(typeof(RunActions), db), "CreateAsync", runId);
                            if (!ProbeSupport.Succeeded(run)) return "seed " + runId + ": " + ProbeSupport.ErrorMessage(run);
                        }
                        using (var db = new MidDbContext(midOptions))
                        {
                            var created = await ProbeSupport.InvokeTaskAsync(Construct(typeof(MidActions), db), "CreateAsync", midId, runId);
                            if (!ProbeSupport.Succeeded(created)) return "seed " + midId + ": " + ProbeSupport.ErrorMessage(created);
                        }
                        using (var db = new LeafDbContext(leafOptions))
                        {
                            var created = await ProbeSupport.InvokeTaskAsync(Construct(typeof(LeafActions), db), "CreateAsync", leafId, midId, null);
                            if (!ProbeSupport.Succeeded(created)) return "seed " + leafId + ": " + ProbeSupport.ErrorMessage(created);
                        }
                    }

                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var publish = await ProbeSupport.InvokeTaskAsync(
                            ProbeSupport.Construct(typeof(RunActions), db, midAdapter), "PublishAsync", "r1", new Principal("alice"));
                        if (!ProbeSupport.Succeeded(publish))
                            return "publish r1 failed: " + ProbeSupport.FailureKind(publish) + " " + ProbeSupport.ErrorMessage(publish);
                    }
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var publish = await ProbeSupport.InvokeTaskAsync(
                            ProbeSupport.Construct(typeof(RunActions), db, midAdapter), "PublishAsync", "r2");
                        if (ProbeSupport.Succeeded(publish))
                            return "publish r2 without a principal should have failed";
                        if (ProbeSupport.FailureKind(publish) != "Unauthenticated")
                            return "wrong failure kind: " + ProbeSupport.FailureKind(publish);
                    }
                    using (var producer = new ProducerDbContext(producerOptions))
                    using (var midDb = new MidDbContext(midOptions))
                    using (var leafDb = new LeafDbContext(leafOptions))
                    {
                        if (leafDb.Leafs.Single(row => row.Id == "l1").ClosedBy != "alice")
                            return "second-hop subscriber did not read the originating principal";
                        if (midDb.Mids.Single(row => row.Id == "m1").CurrentStage.ToString() != "Observed")
                            return "first hop r1 not committed";
                        if (leafDb.Leafs.Single(row => row.Id == "l2").ClosedBy is not null
                            || midDb.Mids.Single(row => row.Id == "m2").CurrentStage.ToString() != "Draft"
                            || producer.Runs.Single(row => row.Id == "r2").CurrentStage.ToString() != "Draft")
                            return "unauthenticated chain was not rolled back";
                    }
                    return "ok";
                }
            }
            """;
        await Assert.That(await RunProbe(twoHop, twoHopProbe)).IsEqualTo("ok");

        var roundTrip = Compile(("producer.poly", Producer), ("consumer.poly", consumer));
        var roundTripProbe = ProbeUsings + "using Consumer;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                private static object Adapter(Assembly assembly, string name, params object[] args) =>
                    Activator.CreateInstance(assembly.GetTypes().Single(type =>
                        type.Namespace == "Poly.Generated.Host" && type.Name == name), args)!;

                public static async Task<string> Execute()
                {
                    var directory = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "poly_sub_actor_" + Guid.NewGuid().ToString("N"));
                    System.IO.Directory.CreateDirectory(directory);
                    try
                    {
                        var connectionString = "Data Source=" + System.IO.Path.Combine(directory, "shared.sqlite");
                        var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connectionString).Options;
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connectionString).Options;
                        using (var setupConnection = new SqliteConnection(connectionString))
                        {
                            setupConnection.Open();
                            using (var setup = new ProducerDbContext(producerOptions))
                                ProbeSupport.ExecuteScript(setupConnection, setup.Database.GenerateCreateScript());
                            using (var setup = new ConsumerDbContext(consumerOptions))
                                ProbeSupport.ExecuteScript(setupConnection, setup.Database.GenerateCreateScript());
                        }

                        var assembly = typeof(Run).Assembly;
                        var trackerAdapter = Adapter(assembly, "TrackerRunPublishedSubscriberAdapter", consumerOptions);
                        var runAccess = ProbeSupport.Construct(assembly.GetTypes().Single(type =>
                            type.Namespace == "Poly.Generated.Host" && type.Name == "ProducerRunAccessAdapter"),
                            producerOptions, trackerAdapter);
                        foreach (var (runId, deskId, trackerId) in new[] { ("r1", "d1", "t1"), ("r2", "d2", "t2") })
                        {
                            using (var db = new ProducerDbContext(producerOptions))
                            {
                                var run = await ProbeSupport.InvokeTaskAsync(Construct(typeof(RunActions), db), "CreateAsync", runId);
                                if (!ProbeSupport.Succeeded(run)) return "seed " + runId + ": " + ProbeSupport.ErrorMessage(run);
                            }
                            using (var db = new ConsumerDbContext(consumerOptions))
                            {
                                var desk = await ProbeSupport.InvokeTaskAsync(Construct(typeof(DeskActions), db, runAccess), "CreateAsync", deskId, runId);
                                if (!ProbeSupport.Succeeded(desk)) return "seed " + deskId + ": " + ProbeSupport.ErrorMessage(desk);
                                var tracker = await ProbeSupport.InvokeTaskAsync(Construct(typeof(TrackerActions), db), "CreateAsync", trackerId, runId, null);
                                if (!ProbeSupport.Succeeded(tracker)) return "seed " + trackerId + ": " + ProbeSupport.ErrorMessage(tracker);
                            }
                        }

                        using (var db = new ConsumerDbContext(consumerOptions))
                        {
                            var go = await ProbeSupport.InvokeTaskAsync(
                                ProbeSupport.Construct(typeof(DeskActions), db, runAccess), "GoAsync", "d1", new Principal("alice"));
                            if (!ProbeSupport.Succeeded(go))
                                return "go d1 failed: " + ProbeSupport.FailureKind(go) + " " + ProbeSupport.ErrorMessage(go);
                        }
                        using (var db = new ConsumerDbContext(consumerOptions))
                        {
                            var go = await ProbeSupport.InvokeTaskAsync(
                                ProbeSupport.Construct(typeof(DeskActions), db, runAccess), "GoAsync", "d2");
                            if (ProbeSupport.Succeeded(go))
                                return "go d2 without a principal should have failed";
                            if (ProbeSupport.FailureKind(go) != "Unauthenticated")
                                return "wrong failure kind: " + ProbeSupport.FailureKind(go);
                        }
                        using (var producer = new ProducerDbContext(producerOptions))
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single(row => row.Id == "t1").ClosedBy != "alice")
                                return "round-trip subscriber did not read the originating principal";
                            if (producer.Runs.Single(row => row.Id == "r1").CurrentStage.ToString() != "Published")
                                return "producer r1 not committed";
                            if (consumerDb.Trackers.Single(row => row.Id == "t2").ClosedBy is not null
                                || producer.Runs.Single(row => row.Id == "r2").CurrentStage.ToString() != "Draft")
                                return "unauthenticated round trip was not rolled back";
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { System.IO.Directory.Delete(directory, recursive: true); }
                        catch (System.IO.IOException) { }
                    }
                }
            }
            """;
        await Assert.That(await RunProbe(roundTrip, roundTripProbe)).IsEqualTo("ok");
    }

    private sealed class AltStoreLibrary : IDomainLibrary, IStoreVendorLibrary, ILibrarySelectionRuleProvider {
        public string Id => "altstore";
        public string StoreVendorId => "altstore";

        public void Register(SessionBuilder builder) =>
            new SqliteLibrary(new DbContextArtifactContributor()).Register(builder);

        public IReadOnlyList<ILibrarySelectionRule> SelectionRules => [StorageLibrarySelectionRule.Instance];
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostBoundarySubscription_OutboxWriteDrainFailureRetryAndHopCap(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Title: Text default("")
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage {
                Reopen: internal action { transition to Draft }
              }
            }
            """;
        const string consumer = """
            domain Consumer
            uses altstore
            uses producer

            Tracker: public entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              flag: Boolean default(false)
              seen: Text length(0, 128) default("")
              Blocked: Boolean default(false)
              Allowed: policy { not Blocked }
              Check: public action require Allowed { }
              Block: public action { assign Blocked to true }
              Unblock: public action { assign Blocked to false }
              when run Published as r {
                assign flag to true
                assign seen to r Title
                invoke Check
              }
            }
            """;
        var catalog = ProductCatalog.Catalog.With(new AltStoreLibrary());
        var compiled = HostCompilation.CreateWorkspaceCompiler(catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("producer.poly", producer),
                new WorkspaceDocument("consumer.poly", consumer),
            ]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(d => d.IsError).Select(d => $"{d.Code}: {d.Message}")));

        var probe = ProbeUsings + "using Consumer;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "poly_outbox_host_" + Guid.NewGuid().ToString("N"));
                    System.IO.Directory.CreateDirectory(directory);
                    try
                    {
                        var producerPath = System.IO.Path.Combine(directory, "producer.sqlite");
                        var consumerPath = System.IO.Path.Combine(directory, "consumer.sqlite");
                        var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                            .UseSqlite("Data Source=" + producerPath).Options;
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                            .UseSqlite("Data Source=" + consumerPath).Options;
                        using (var setup = new ProducerDbContext(producerOptions))
                            setup.Database.EnsureCreated();
                        using (var setup = new ConsumerDbContext(consumerOptions))
                            setup.Database.EnsureCreated();

                        using (var producerSeed = new ProducerDbContext(producerOptions))
                        using (var consumerSeed = new ConsumerDbContext(consumerOptions))
                        {
                            foreach (var (id, title) in new[] { ("r1", "hello"), ("r2", "retry"), ("r3", "slow") })
                            {
                                var run = Run.Create(id: id, title: title);
                                if (!run.IsSuccess) return "seed run " + id + ": " + run.ErrorMessage;
                                producerSeed.Runs.Add(run.Value);
                            }
                            foreach (var (id, runId) in new[] { ("t1", "r1"), ("t2", "r1"), ("t3", "other"), ("t4", "r2"), ("t5", "r3") })
                            {
                                var tracker = Tracker.Create(id: id, runId: runId);
                                if (!tracker.IsSuccess) return "seed tracker " + id + ": " + tracker.ErrorMessage;
                                consumerSeed.Trackers.Add(tracker.Value);
                            }
                            producerSeed.SaveChanges();
                            consumerSeed.SaveChanges();
                        }
                        using (var db = new ConsumerDbContext(consumerOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(TrackerActions), db);
                            var block = await ProbeSupport.InvokeTaskAsync(actions, "BlockAsync", "t4");
                            if (!ProbeSupport.Succeeded(block)) return "block t4: " + ProbeSupport.ErrorMessage(block);
                        }

                        var assembly = typeof(Run).Assembly;
                        var adapterType = assembly.GetTypes().Single(type =>
                            type.Namespace == "Poly.Generated.Host"
                            && type.Name.EndsWith("SubscriberAdapter", StringComparison.Ordinal));
                        var adapter = adapterType.GetConstructor(new[] {
                            typeof(DbContextOptions<ProducerDbContext>),
                            typeof(DbContextOptions<ConsumerDbContext>),
                        })!.Invoke(new object[] { producerOptions, consumerOptions });
                        var channel = (ISubscriptionOutboxChannel)adapter;

                        using (var db = new ProducerDbContext(producerOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapter);
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "r1");
                            if (!ProbeSupport.Succeeded(publish))
                                return "publish r1: " + ProbeSupport.FailureKind(publish) + " " + ProbeSupport.ErrorMessage(publish);
                        }
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            if (producerDb.Runs.Single(row => row.Id == "r1").CurrentStage.ToString() != "Published")
                                return "producer r1 not committed";
                            var row = producerDb.SubscriptionOutbox.Single();
                            if (string.IsNullOrEmpty(row.SubscriptionId)) return "empty subscription id";
                            if (row.ConsumerDomain != "Consumer" || row.ConsumerEntity != "Tracker")
                                return "wrong consumer facts";
                            if (row.ProducerEntity != "Run" || row.ProducerKey != "r1" || row.ProducerVersion != 1)
                                return "wrong producer facts";
                            if (row.Hop != 0 || row.Delivered || row.DeadLettered || row.Attempts != 0)
                                return $"wrong row state hop={row.Hop} delivered={row.Delivered} dead={row.DeadLettered} attempts={row.Attempts}";
                            if (!row.CarriedFieldsJson.Contains("hello"))
                                return "carried fields missing Title: " + row.CarriedFieldsJson;
                            if (row.CarriedFieldsJson.Contains("published"))
                                return "outbox carried an entity snapshot: " + row.CarriedFieldsJson;
                            var expectedKey = KeyCodec.Canonical("producer", row.SubscriptionId, "Run", "r1", 1);
                            if (row.IdempotencyKey != expectedKey)
                                return $"idempotency key mismatch: {row.IdempotencyKey} vs {expectedKey}";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single(row => row.Id == "t1").Flag)
                                return "consumer t1 updated before drain";
                            if (consumerDb.Trackers.Single(row => row.Id == "t2").Flag)
                                return "consumer t2 updated before drain";
                        }
                        using (var db = new ProducerDbContext(producerOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapter);
                            var missing = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "missing");
                            if (ProbeSupport.Succeeded(missing)) return "publish missing should fail";
                        }
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            if (producerDb.SubscriptionOutbox.Count() != 1)
                                return "failed producer action wrote an outbox row";
                        }

                        var drained = await channel.DrainAsync();
                        if (drained.Count != 1 || !drained[0].Succeeded || drained[0].DeadLettered)
                            return $"drain r1 failed: count={drained.Count}";
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var row = producerDb.SubscriptionOutbox.Single();
                            if (!row.Delivered || row.DeadLettered || row.LastError != null)
                                return "outbox row not marked delivered";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            var t1 = consumerDb.Trackers.Single(row => row.Id == "t1");
                            var t2 = consumerDb.Trackers.Single(row => row.Id == "t2");
                            var t3 = consumerDb.Trackers.Single(row => row.Id == "t3");
                            if (!t1.Flag || !t2.Flag) return "receiver expansion did not update both trackers";
                            if (t1.Seen != "hello" || t2.Seen != "hello") return "carried Title not applied";
                            if (t3.Flag || t3.Seen != "") return "unrelated receiver row was updated";
                        }
                        var redelivered = await channel.DrainAsync();
                        if (redelivered.Count != 0) return "drained row redelivered";

                        string duplicateSubscriptionId;
                        using (var reader = new ProducerDbContext(producerOptions))
                            duplicateSubscriptionId = reader.SubscriptionOutbox.AsNoTracking().Single().SubscriptionId;
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var countBefore = producerDb.SubscriptionOutbox.Count();
                            var duplicate = new global::Producer.SubscriptionOutboxEntry
                            {
                                SubscriptionId = duplicateSubscriptionId,
                                ConsumerDomain = "Consumer",
                                ConsumerEntity = "Tracker",
                                ConsumerStage = null,
                                RelationshipName = "run",
                                ProducerEntity = "Run",
                                ProducerKey = "r1",
                                ProducerVersion = 1,
                                IdempotencyKey = KeyCodec.Canonical("producer", duplicateSubscriptionId, "Run", "r1", 1),
                                CarriedFieldsJson = "{}",
                                Hop = 0,
                                Delivered = false,
                                DeadLettered = false,
                                Attempts = 0,
                                LastError = null,
                            };
                            producerDb.SubscriptionOutbox.Add(duplicate);
                            var rejected = false;
                            try
                            {
                                await producerDb.SaveChangesAsync();
                            }
                            catch (DbUpdateException)
                            {
                                rejected = true;
                            }
                            if (!rejected) return "duplicate outbox row was accepted";
                            producerDb.ChangeTracker.Clear();
                            if (producerDb.SubscriptionOutbox.Count() != countBefore) return "outbox count changed";
                        }

                        // Consumer failure: producer stays committed, row remains pending with attempts/error.
                        using (var db = new ProducerDbContext(producerOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapter);
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "r2");
                            if (!ProbeSupport.Succeeded(publish)) return "publish r2: " + ProbeSupport.ErrorMessage(publish);
                        }
                        var failed = await channel.DrainAsync();
                        if (failed.Count != 1 || failed[0].Succeeded || failed[0].DeadLettered || failed[0].Failure is null)
                            return $"r2 drain should fail retryably: count={failed.Count}";
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            if (producerDb.Runs.Single(row => row.Id == "r2").CurrentStage.ToString() != "Published")
                                return "producer r2 rolled back after consumer failure";
                            var row = producerDb.SubscriptionOutbox.Single(candidate => candidate.ProducerKey == "r2");
                            if (row.Delivered || row.DeadLettered || row.Attempts != 1 || string.IsNullOrEmpty(row.LastError))
                                return $"r2 row state del={row.Delivered} dead={row.DeadLettered} att={row.Attempts} err={row.LastError}";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            var tracker = consumerDb.Trackers.Single(row => row.Id == "t4");
                            if (tracker.Flag || tracker.Seen != "") return "failed consumer delivery was not rolled back";
                            if (consumerDb.SubscriptionInbox.Count() != 1)
                                return "failed consumer delivery left an inbox receipt";
                            var actions = ProbeSupport.Construct(typeof(TrackerActions), consumerDb);
                            var unblock = await ProbeSupport.InvokeTaskAsync(actions, "UnblockAsync", "t4");
                            if (!ProbeSupport.Succeeded(unblock)) return "unblock t4: " + ProbeSupport.ErrorMessage(unblock);
                        }
                        var retried = await WorkspaceSubscriptionOutbox.DrainAsync(new ISubscriptionOutboxChannel[] { channel });
                        if (retried.Count != 1 || !retried[0].Succeeded)
                            return $"r2 retry failed: count={retried.Count}";
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.SubscriptionInbox.Count() != 2)
                                return "retried delivery did not record its inbox receipt";
                        }
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var row = producerDb.SubscriptionOutbox.Single(candidate => candidate.ProducerKey == "r2");
                            if (!row.Delivered || row.Attempts != 1 || row.LastError != null)
                                return "r2 row not delivered after retry";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            var tracker = consumerDb.Trackers.Single(row => row.Id == "t4");
                            if (!tracker.Flag || tracker.Seen != "retry") return "r2 receiver not updated after retry";
                        }

                        // Hop cap: a row past 64 hops is dead-lettered loudly and never delivered.
                        using (var db = new ProducerDbContext(producerOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapter);
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "r3");
                            if (!ProbeSupport.Succeeded(publish)) return "publish r3: " + ProbeSupport.ErrorMessage(publish);
                        }
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var row = producerDb.SubscriptionOutbox.Single(candidate => candidate.ProducerKey == "r3");
                            row.Hop = 65;
                            await producerDb.SaveChangesAsync();
                        }
                        var dead = await channel.DrainAsync();
                        if (dead.Count != 1 || dead[0].Succeeded || !dead[0].DeadLettered
                            || dead[0].Failure is null || dead[0].Failure.Kind != DomainFailureKind.Cascade
                            || !(dead[0].Message ?? "").Contains("hop limit 64"))
                            return $"r3 should dead-letter: count={dead.Count}";
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var row = producerDb.SubscriptionOutbox.Single(candidate => candidate.ProducerKey == "r3");
                            if (!row.DeadLettered || row.Delivered || !(row.LastError ?? "").Contains("hop limit 64"))
                                return "r3 row not dead-lettered";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single(row => row.Id == "t5").Flag)
                                return "dead-lettered delivery updated consumer";
                        }
                        if ((await channel.DrainAsync()).Count != 0) return "dead-lettered row drained again";
                        return "ok";
                    }
                    finally
                    {
                        try { System.IO.Directory.Delete(directory, recursive: true); }
                        catch (System.IO.IOException) { }
                    }
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var method = assembly.GetType("SubscriptionIntegrationProbe.Probe")!
            .GetMethod("Execute", BindingFlags.Public | BindingFlags.Static)!;
        var task = (Task<string>)method.Invoke(null, null)!;
        await Assert.That(await task).IsEqualTo("ok");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostBoundarySubscription_NestedChainDrainsHopByHop(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string alpha = """
            domain Alpha
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Title: Text default("")
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage {
                Reopen: internal action { transition to Draft }
              }
            }
            """;
        const string beta = """
            domain Beta
            uses altstore
            uses alpha

            Middle: internal entity key(Id) {
              Id: Text
              run: Run optional
              Bumps: Number default(0)
              TitleSeen: Text default("")
              Idle: stage {
                Bump: internal action { transition to Bumped }
              }
              Bumped: stage { }
              when run Published as r {
                assign TitleSeen to r Title
                assign Bumps to Bumps + 1
                transition to Bumped
              }
            }
            """;
        const string gamma = """
            domain Gamma
            uses sqlite
            uses beta

            Tracker: public entity key(Id) {
              Id: Text
              middle: Middle optional
              Flag: Boolean default(false)
              Seen: Number default(0)
              when middle Bumped as m {
                assign Flag to true
                assign Seen to m Bumps
              }
            }
            """;
        var catalog = ProductCatalog.Catalog.With(new AltStoreLibrary());
        var compiled = HostCompilation.CreateWorkspaceCompiler(catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("alpha.poly", alpha),
                new WorkspaceDocument("beta.poly", beta),
                new WorkspaceDocument("gamma.poly", gamma),
            ]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(d => d.IsError).Select(d => $"{d.Code}: {d.Message}")));
        var probe = ProbeUsings + "using Alpha;\nusing Beta;\nusing Gamma;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "poly_outbox_chain_" + Guid.NewGuid().ToString("N"));
                    System.IO.Directory.CreateDirectory(directory);
                    try
                    {
                        var alphaOptions = new DbContextOptionsBuilder<AlphaDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "alpha.sqlite")).Options;
                        var betaOptions = new DbContextOptionsBuilder<BetaDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "beta.sqlite")).Options;
                        var gammaOptions = new DbContextOptionsBuilder<GammaDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "gamma.sqlite")).Options;
                        using (var setup = new AlphaDbContext(alphaOptions)) setup.Database.EnsureCreated();
                        using (var setup = new BetaDbContext(betaOptions)) setup.Database.EnsureCreated();
                        using (var setup = new GammaDbContext(gammaOptions)) setup.Database.EnsureCreated();
                        using (var alphaDb = new AlphaDbContext(alphaOptions))
                        using (var betaDb = new BetaDbContext(betaOptions))
                        using (var gammaDb = new GammaDbContext(gammaOptions))
                        {
                            var run = Run.Create(id: "r1", title: "hi");
                            if (!run.IsSuccess) return "seed run: " + run.ErrorMessage;
                            alphaDb.Runs.Add(run.Value);
                            var middle = Middle.Create(id: "m1", runId: "r1");
                            if (!middle.IsSuccess) return "seed middle: " + middle.ErrorMessage;
                            betaDb.Middles.Add(middle.Value);
                            var tracker = Tracker.Create(id: "t1", middleId: "m1");
                            if (!tracker.IsSuccess) return "seed tracker: " + tracker.ErrorMessage;
                            gammaDb.Trackers.Add(tracker.Value);
                            alphaDb.SaveChanges();
                            betaDb.SaveChanges();
                            gammaDb.SaveChanges();
                        }

                        var assembly = typeof(Run).Assembly;
                        var channelTypes = assembly.GetTypes()
                            .Where(type => typeof(ISubscriptionOutboxChannel).IsAssignableFrom(type) && !type.IsInterface)
                            .ToList();
                        Type ChannelType(Type producerOptions, Type consumerOptions) =>
                            channelTypes.Single(type => type.GetConstructors().Any(ctor =>
                                ctor.GetParameters().Any(parameter => parameter.ParameterType == producerOptions)
                                && ctor.GetParameters().Any(parameter => parameter.ParameterType == consumerOptions)));
                        var betaToGammaType = ChannelType(
                            typeof(DbContextOptions<BetaDbContext>), typeof(DbContextOptions<GammaDbContext>));
                        var betaToGamma = betaToGammaType.GetConstructor(new[] {
                            typeof(DbContextOptions<BetaDbContext>), typeof(DbContextOptions<GammaDbContext>),
                        })!.Invoke(new object[] { betaOptions, gammaOptions });
                        var alphaToBetaType = ChannelType(
                            typeof(DbContextOptions<AlphaDbContext>), typeof(DbContextOptions<BetaDbContext>));
                        var alphaToBeta = alphaToBetaType.GetConstructors()
                            .Single(ctor => ctor.GetParameters().Length == 3
                                && ctor.GetParameters()[0].ParameterType == typeof(DbContextOptions<AlphaDbContext>))
                            .Invoke(new object[] { alphaOptions, betaOptions, betaToGamma });

                        using (var db = new AlphaDbContext(alphaOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, alphaToBeta);
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "r1");
                            if (!ProbeSupport.Succeeded(publish)) return "publish: " + ProbeSupport.ErrorMessage(publish);
                        }
                        using (var betaDb = new BetaDbContext(betaOptions))
                        {
                            var row = betaDb.Middles.Single();
                            if (row.Bumps != 0 || row.TitleSeen != "") return "beta updated before drain";
                            if (betaDb.SubscriptionOutbox.Count() != 0) return "beta outbox written before drain";
                        }
                        var alphaChannel = (ISubscriptionOutboxChannel)alphaToBeta;
                        var betaChannel = (ISubscriptionOutboxChannel)betaToGamma;
                        var firstPass = await alphaChannel.DrainAsync();
                        if (firstPass.Count != 1 || !firstPass[0].Succeeded)
                            return $"alpha drain failed: {firstPass.Count}";
                        using (var alphaDb = new AlphaDbContext(alphaOptions))
                        {
                            var row = alphaDb.SubscriptionOutbox.Single();
                            if (!row.Delivered || row.Hop != 0) return "alpha outbox row state";
                        }
                        using (var betaDb = new BetaDbContext(betaOptions))
                        {
                            var middle = betaDb.Middles.Single();
                            if (middle.Bumps != 1 || middle.TitleSeen != "hi")
                                return $"beta state count={middle.Bumps} title={middle.TitleSeen}";
                            var row = betaDb.SubscriptionOutbox.Single();
                            if (row.Delivered || row.DeadLettered || row.Hop != 1)
                                return "nested beta outbox row was not persisted pending after consumer commit";
                        }
                        var deliveries = await WorkspaceSubscriptionOutbox.DrainAsync(
                            new ISubscriptionOutboxChannel[] { alphaChannel, betaChannel });
                        if (deliveries.Count != 1 || !deliveries.All(delivery => delivery.Succeeded))
                            return $"chain drain failed: {deliveries.Count}";
                        if (firstPass.Concat(deliveries).Select(delivery => delivery.Hop).OrderBy(hop => hop)
                                .SequenceEqual(new[] { 0, 1 }) is false) {
                            return "chain hops: " + string.Join(",", firstPass.Concat(deliveries).Select(delivery => delivery.Hop));
                        }
                        using (var betaDb = new BetaDbContext(betaOptions))
                        {
                            var row = betaDb.SubscriptionOutbox.Single();
                            if (!row.Delivered || row.Hop != 1) return "beta outbox row state";
                        }
                        using (var gammaDb = new GammaDbContext(gammaOptions))
                        {
                            var tracker = gammaDb.Trackers.Single();
                            if (!tracker.Flag || tracker.Seen != 1) return $"gamma state flag={tracker.Flag} seen={tracker.Seen}";
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { System.IO.Directory.Delete(directory, recursive: true); }
                        catch (System.IO.IOException) { }
                    }
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var method = assembly.GetType("SubscriptionIntegrationProbe.Probe")!
            .GetMethod("Execute", BindingFlags.Public | BindingFlags.Static)!;
        var task = (Task<string>)method.Invoke(null, null)!;
        await Assert.That(await task).IsEqualTo("ok");
    }

    private const string StagedProducer = """
        domain Producer
        uses sqlite

        Run: internal entity key(Id) {
          Id: Text
          Draft: stage {
            Publish: internal action { transition to Published }
          }
          Published: stage { }
        }
        """;

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostSubscription_CreationInSubscribedStageFiresConsumer(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: public entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Draft { assign flag to true }
              when run Published { assign flag to false }
            }
            """;
        var compiled = Compile(
            ("producer.poly", StagedProducer),
            ("consumer.poly", consumer));
        var probe = ProbeUsings + "using Consumer;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        var tracker = await ProbeSupport.InvokeTaskAsync(
                            ProbeSupport.Construct(typeof(TrackerActions), db), "CreateAsync", "t1", "r1", false);
                        if (!ProbeSupport.Succeeded(tracker)) return "create tracker: " + ProbeSupport.ErrorMessage(tracker);
                    }
                    var assembly = typeof(Run).Assembly;
                    var adapters = ProbeSupport.SubscriberAdapters(assembly, consumerOptions);
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = ProbeSupport.Construct(typeof(RunActions), db, adapters.ToArray());
                        var run = await ProbeSupport.InvokeTaskAsync(actions, "CreateAsync", "r1");
                        if (!ProbeSupport.Succeeded(run))
                            return "create run: " + ProbeSupport.FailureKind(run) + " " + ProbeSupport.ErrorMessage(run);
                    }
                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        if (!db.Trackers.Single().Flag)
                            return "create in subscribed stage did not fire consumer";
                    }
                    return "ok";
                }
            }
            """;
        await Assert.That(await RunProbe(compiled, probe)).IsEqualTo("ok");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostSubscription_CreateHookCollision_DoesNotRetryMintedId(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text unique prefixed("run_")
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: public entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Draft { assign flag to true }
            }
            """;
        var compiled = Compile(
            ("producer.poly", producer),
            ("consumer.poly", consumer));
        var probe = ProbeUsings + "using Consumer;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                private sealed class SqliteException(string message) : Exception(message)
                {
                    public int SqliteExtendedErrorCode { get; } = 2067;
                }

                private sealed class FailRunSave : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
                {
                    public int Attempts { get; private set; }

                    public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
                        Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
                        Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
                        CancellationToken cancellationToken = default)
                    {
                        Attempts++;
                        throw new DbUpdateException("save failed",
                            new SqliteException("SQLite Error 19: 'UNIQUE constraint failed: Runs.id'."));
                    }
                }

                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var interceptor = new FailRunSave();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                        .UseSqlite(connection).AddInterceptors(interceptor).Options;
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                        .UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    var assembly = typeof(Run).Assembly;
                    var adapters = ProbeSupport.SubscriberAdapters(assembly, consumerOptions);
                    using var db = new ProducerDbContext(producerOptions);
                    var actions = ProbeSupport.Construct(typeof(RunActions), db, adapters.ToArray());
                    var run = await ProbeSupport.InvokeTaskAsync(actions, "CreateAsync");
                    if (ProbeSupport.Succeeded(run))
                        return "create unexpectedly retried and succeeded";
                    if (ProbeSupport.FailureKind(run) != "Unique")
                        return "failure kind was " + ProbeSupport.FailureKind(run);
                    if (interceptor.Attempts != 1)
                        return "save was retried " + interceptor.Attempts + " times";
                    return "ok";
                }
            }
            """;
        await Assert.That(await RunProbe(compiled, probe)).IsEqualTo("ok");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostSubscription_CycleBackstopExceedsAndRollsBack(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string cycle = """
            domain Cycle
            uses sqlite

            A: public entity key(Id) {
              Id: Text
              b: B optional
              Count: Number default(0)
              when b One {
                if (Count >= 0) {
                  assign Count to Count + 1
                  invoke b.Toggle
                  invoke b.Toggle
                }
              }
            }

            B: public entity key(Id) {
              Id: Text
              Idle: stage {
                Toggle: public action { transition to One }
              }
              One: stage {
                Toggle: public action { transition to Idle }
              }
            }
            """;
        var compiled = Compile(("cycle.poly", cycle));
        var probe = ProbeUsings + "using Cycle;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var options = new DbContextOptionsBuilder<CycleDbContext>().UseSqlite(connection).Options;
                    using (var setup = new CycleDbContext(options))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    var assembly = typeof(A).Assembly;
                    var adapters = ProbeSupport.SubscriberAdapters(assembly, options);
                    using (var db = new CycleDbContext(options))
                    {
                        var bActions = ProbeSupport.Construct(typeof(BActions), db, adapters.ToArray());
                        var aActions = ProbeSupport.Construct(typeof(AActions), db, adapters.ToArray());
                        var b = await ProbeSupport.InvokeTaskAsync(bActions, "CreateAsync", "b1");
                        if (!ProbeSupport.Succeeded(b)) return "create b: " + ProbeSupport.ErrorMessage(b);
                        var a = await ProbeSupport.InvokeTaskAsync(aActions, "CreateAsync", "a1", "b1", null);
                        if (!ProbeSupport.Succeeded(a)) return "create a: " + ProbeSupport.ErrorMessage(a);
                        var toggle = await ProbeSupport.InvokeTaskAsync(bActions, "ToggleAsync", "b1");
                        if (ProbeSupport.Succeeded(toggle))
                            return "toggle should have failed";
                        if (ProbeSupport.FailureKind(toggle) != "Cascade")
                            return "wrong failure kind: " + ProbeSupport.FailureKind(toggle);
                    }
                    using (var db = new CycleDbContext(options))
                    {
                        if (db.As.Single().Count != 0L || db.Bs.Single().CurrentStage.ToString() != "Idle")
                            return "cycle writes were not rolled back";
                    }
                    return "ok";
                }
            }
            """;
        await Assert.That(await RunProbe(compiled, probe)).IsEqualTo("ok");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostSubscription_UserSubscriptionVersionProperty_KeepsColumnAndPersistsInternalVersion(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              SubscriptionVersion: Number default(7)
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage {
                Reopen: internal action { transition to Draft }
              }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: public entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """;
        var compiled = Compile(
            ("producer.poly", producer),
            ("consumer.poly", consumer));
        var probe = ProbeUsings + "using Consumer;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var run = await ProbeSupport.InvokeTaskAsync(
                            ProbeSupport.Construct(typeof(RunActions), db), "CreateAsync", "r1", 7L);
                        if (!ProbeSupport.Succeeded(run)) return "create run: " + ProbeSupport.ErrorMessage(run);
                    }
                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        var tracker = await ProbeSupport.InvokeTaskAsync(
                            ProbeSupport.Construct(typeof(TrackerActions), db), "CreateAsync", "t1", "r1", false);
                        if (!ProbeSupport.Succeeded(tracker)) return "create tracker: " + ProbeSupport.ErrorMessage(tracker);
                    }
                    var assembly = typeof(Run).Assembly;
                    var adapters = ProbeSupport.SubscriberAdapters(assembly, consumerOptions);
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = ProbeSupport.Construct(typeof(RunActions), db, adapters.ToArray());
                        var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "r1");
                        if (!ProbeSupport.Succeeded(publish))
                            return "publish: " + ProbeSupport.FailureKind(publish) + " " + ProbeSupport.ErrorMessage(publish);
                    }
                    using (var verify = new ProducerDbContext(producerOptions))
                    {
                        var run = verify.Runs.Single(row => row.Id == "r1");
                        if (run.SubscriptionVersion != 7)
                            return "user property changed: " + run.SubscriptionVersion;
                        if (run.CurrentStage.ToString() != "Published")
                            return "producer not committed";
                        using var command = connection.CreateCommand();
                        command.CommandText = "SELECT SubscriptionVersion2 FROM Runs WHERE Id = 'r1'";
                        var stored = Convert.ToInt64(command.ExecuteScalar());
                        if (stored != 1L)
                            return "internal version=" + stored;
                    }
                    using (var verify = new ConsumerDbContext(consumerOptions))
                    {
                        if (!verify.Trackers.Single().Flag)
                            return "consumer did not fire";
                    }
                    return "ok";
                }
            }
            """;
        await Assert.That(await RunProbe(compiled, probe)).IsEqualTo("ok");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostBoundarySubscription_RedeliveryDedupesByReceipt_ZeroReceiverBoundedBatchAndCancellation(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Title: Text default("")
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage {
                Reopen: internal action { transition to Draft }
              }
            }
            """;
        const string consumer = """
            domain Consumer
            uses altstore
            uses producer

            Tracker: public entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              Count: Number default(0)
              when run Published { assign Count to Count + 1 }
            }
            """;
        var catalog = ProductCatalog.Catalog.With(new AltStoreLibrary());
        var compiled = HostCompilation.CreateWorkspaceCompiler(catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("producer.poly", producer),
                new WorkspaceDocument("consumer.poly", consumer),
            ]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(d => d.IsError).Select(d => $"{d.Code}: {d.Message}")));
        var probe = ProbeUsings + "using Consumer;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "poly_outbox_dedupe_" + Guid.NewGuid().ToString("N"));
                    System.IO.Directory.CreateDirectory(directory);
                    try
                    {
                        var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "producer.sqlite")).Options;
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "consumer.sqlite")).Options;
                        using (var setup = new ProducerDbContext(producerOptions)) setup.Database.EnsureCreated();
                        using (var setup = new ConsumerDbContext(consumerOptions)) setup.Database.EnsureCreated();

                        using (var producerSeed = new ProducerDbContext(producerOptions))
                        using (var consumerSeed = new ConsumerDbContext(consumerOptions))
                        {
                            foreach (var id in new[] { "r1", "rzero", "rcancel" })
                            {
                                var run = Run.Create(id: id, title: id);
                                if (!run.IsSuccess) return "seed run " + id + ": " + run.ErrorMessage;
                                producerSeed.Runs.Add(run.Value);
                            }
                            var tracker = Tracker.Create(id: "t1", runId: "r1");
                            if (!tracker.IsSuccess) return "seed tracker: " + tracker.ErrorMessage;
                            consumerSeed.Trackers.Add(tracker.Value);
                            producerSeed.SaveChanges();
                            consumerSeed.SaveChanges();
                        }

                        var assembly = typeof(Run).Assembly;
                        var adapterType = assembly.GetTypes().Single(type =>
                            type.Namespace == "Poly.Generated.Host"
                            && type.Name.EndsWith("SubscriberAdapter", StringComparison.Ordinal));
                        var handleMethod = adapterType.GetMethod("HandleAsync")!;
                        if (handleMethod.GetCustomAttribute<System.Runtime.CompilerServices.AsyncStateMachineAttribute>() is not null)
                            return "boundary HandleAsync is an async state machine";
                        if (!handleMethod.ReturnType.IsGenericType
                            || handleMethod.ReturnType.GetGenericTypeDefinition() != typeof(Task<>))
                            return "boundary HandleAsync return type is not Task<T>";
                        var adapter = adapterType.GetConstructor(new[] {
                            typeof(DbContextOptions<ProducerDbContext>),
                            typeof(DbContextOptions<ConsumerDbContext>),
                        })!.Invoke(new object[] { producerOptions, consumerOptions });
                        var channel = (ISubscriptionOutboxChannel)adapter;

                        async Task Publish(string runId)
                        {
                            using var db = new ProducerDbContext(producerOptions);
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapter);
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", runId);
                            if (!ProbeSupport.Succeeded(publish))
                                throw new InvalidOperationException("publish " + runId + ": " + ProbeSupport.ErrorMessage(publish));
                        }

                        await Publish("r1");

                        using (var cts = new CancellationTokenSource())
                        {
                            cts.Cancel();
                            try
                            {
                                await channel.DrainAsync(cts.Token);
                                return "canceled drain did not throw";
                            }
                            catch (OperationCanceledException)
                            {
                            }
                            catch (Exception ex)
                            {
                                return "canceled drain threw " + ex.GetType().Name;
                            }
                        }
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var row = producerDb.SubscriptionOutbox.Single(candidate => candidate.ProducerKey == "r1");
                            if (row.Delivered) return "canceled drain marked row delivered";
                        }

                        var drained = await channel.DrainAsync();
                        if (drained.Count != 1 || !drained[0].Succeeded || drained[0].AlreadyDelivered)
                            return $"first drain unexpected: count={drained.Count}";
                        string r1Key;
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var row = producerDb.SubscriptionOutbox.Single(candidate => candidate.ProducerKey == "r1");
                            if (!row.Delivered) return "first drain did not mark delivered";
                            r1Key = row.IdempotencyKey;
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single().Count != 1L) return "consumer counter not applied once";
                            var inbox = consumerDb.SubscriptionInbox.Single();
                            if (inbox.IdempotencyKey != r1Key) return "inbox key mismatch";
                            if (inbox.SubscriptionId.Length == 0 || inbox.ProducerEntity != "Run"
                                || inbox.ProducerKey != "r1" || inbox.ProducerVersion != 1L)
                                return "inbox producer facts mismatch";
                        }

                        // Simulate a crash after the consumer transaction committed but before the producer row was marked.
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var row = producerDb.SubscriptionOutbox.Single(candidate => candidate.ProducerKey == "r1");
                            row.Delivered = false;
                            await producerDb.SaveChangesAsync();
                        }
                        var redrained = await channel.DrainAsync();
                        if (redrained.Count != 1 || !redrained[0].Succeeded || !redrained[0].AlreadyDelivered)
                            return $"redelivery unexpected: count={redrained.Count}";
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            if (!producerDb.SubscriptionOutbox.Single(candidate => candidate.ProducerKey == "r1").Delivered)
                                return "redelivery did not mark producer row delivered";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single().Count != 1L) return "redelivery reapplied non-idempotent counter";
                            if (consumerDb.SubscriptionInbox.Count() != 1) return "redelivery duplicated inbox receipt";
                        }

                        await Publish("rzero");
                        var zeroDrained = await channel.DrainAsync();
                        if (zeroDrained.Count != 1 || !zeroDrained[0].Succeeded || zeroDrained[0].AlreadyDelivered)
                            return $"zero receiver drain unexpected: count={zeroDrained.Count}";
                        string rzeroKey;
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var row = producerDb.SubscriptionOutbox.Single(candidate => candidate.ProducerKey == "rzero");
                            if (!row.Delivered) return "zero receiver row not delivered";
                            rzeroKey = row.IdempotencyKey;
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single().Count != 1L) return "zero receiver changed an unrelated tracker";
                            if (consumerDb.SubscriptionInbox.Count() != 2) return "zero receiver did not record receipt";
                            if (!consumerDb.SubscriptionInbox.Any(entry => entry.IdempotencyKey == rzeroKey))
                                return "zero receiver receipt key missing";
                        }

                        string subscriptionId;
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            subscriptionId = producerDb.SubscriptionOutbox.AsNoTracking().First().SubscriptionId;
                            for (var index = 0; index < 102; index++)
                            {
                                var key = "missing-" + index.ToString("D3");
                                producerDb.SubscriptionOutbox.Add(new global::Producer.SubscriptionOutboxEntry
                                {
                                    SubscriptionId = subscriptionId,
                                    ConsumerDomain = "Consumer",
                                    ConsumerEntity = "Tracker",
                                    ConsumerStage = null,
                                    RelationshipName = "run",
                                    ProducerEntity = "Run",
                                    ProducerKey = key,
                                    ProducerVersion = 1,
                                    IdempotencyKey = KeyCodec.Canonical("producer", subscriptionId, "Run", key, 1L),
                                    CarriedFieldsJson = "{}",
                                    Hop = 0,
                                    Delivered = false,
                                    DeadLettered = false,
                                    Attempts = 0,
                                    LastError = null,
                                });
                            }
                            await producerDb.SaveChangesAsync();
                        }
                        var bounded = await channel.DrainAsync();
                        if (bounded.Count != 100) return "bounded drain count=" + bounded.Count;
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var remaining = producerDb.SubscriptionOutbox.Count(row =>
                                !row.Delivered && !row.DeadLettered && row.ProducerKey.StartsWith("missing-"));
                            if (remaining != 2) return "bounded drain remaining=" + remaining;
                        }
                        var rest = await WorkspaceSubscriptionOutbox.DrainAsync(new ISubscriptionOutboxChannel[] { channel });
                        if (rest.Count != 2 || !rest.All(delivery => delivery.Succeeded))
                            return "bounded workspace drain count=" + rest.Count;
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.SubscriptionInbox.Count() != 104)
                                return "bounded inbox total=" + consumerDb.SubscriptionInbox.Count();
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { System.IO.Directory.Delete(directory, recursive: true); }
                        catch (System.IO.IOException) { }
                    }
                }
            }
            """;
        await Assert.That(await RunProbe(compiled, probe)).IsEqualTo("ok");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostBoundarySubscription_OrderingHoldbackAndDeadLetterRelease(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Title: Text default("")
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage {
                Reopen: internal action { transition to Draft }
              }
            }
            """;
        const string consumer = """
            domain Consumer
            uses altstore
            uses producer

            Tracker: public entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              Count: Number default(0)
              Blocked: Boolean default(false)
              Allowed: policy { not Blocked }
              Check: public action require Allowed { }
              Block: public action { assign Blocked to true }
              Unblock: public action { assign Blocked to false }
              when run Published {
                assign Count to Count + 1
                invoke Check
              }
            }
            """;
        var catalog = ProductCatalog.Catalog.With(new AltStoreLibrary());
        var compiled = HostCompilation.CreateWorkspaceCompiler(catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("producer.poly", producer),
                new WorkspaceDocument("consumer.poly", consumer),
            ]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(d => d.IsError).Select(d => $"{d.Code}: {d.Message}")));
        var probe = ProbeUsings + "using Consumer;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "poly_outbox_order_" + Guid.NewGuid().ToString("N"));
                    System.IO.Directory.CreateDirectory(directory);
                    try
                    {
                        var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "producer.sqlite")).Options;
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "consumer.sqlite")).Options;
                        using (var setup = new ProducerDbContext(producerOptions)) setup.Database.EnsureCreated();
                        using (var setup = new ConsumerDbContext(consumerOptions)) setup.Database.EnsureCreated();

                        using (var producerSeed = new ProducerDbContext(producerOptions))
                        using (var consumerSeed = new ConsumerDbContext(consumerOptions))
                        {
                            foreach (var id in new[] { "r1", "r2" })
                            {
                                var run = Run.Create(id: id, title: id);
                                if (!run.IsSuccess) return "seed run " + id + ": " + run.ErrorMessage;
                                producerSeed.Runs.Add(run.Value);
                            }
                            foreach (var (id, runId) in new[] { ("t1", "r1"), ("t2", "r2") })
                            {
                                var tracker = Tracker.Create(id: id, runId: runId);
                                if (!tracker.IsSuccess) return "seed tracker " + id + ": " + tracker.ErrorMessage;
                                consumerSeed.Trackers.Add(tracker.Value);
                            }
                            producerSeed.SaveChanges();
                            consumerSeed.SaveChanges();
                        }
                        using (var db = new ConsumerDbContext(consumerOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(TrackerActions), db);
                            var block = await ProbeSupport.InvokeTaskAsync(actions, "BlockAsync", "t1");
                            if (!ProbeSupport.Succeeded(block)) return "block t1: " + ProbeSupport.ErrorMessage(block);
                        }

                        var assembly = typeof(Run).Assembly;
                        var adapterType = assembly.GetTypes().Single(type =>
                            type.Namespace == "Poly.Generated.Host"
                            && type.Name.EndsWith("SubscriberAdapter", StringComparison.Ordinal));
                        var adapter = adapterType.GetConstructor(new[] {
                            typeof(DbContextOptions<ProducerDbContext>),
                            typeof(DbContextOptions<ConsumerDbContext>),
                        })!.Invoke(new object[] { producerOptions, consumerOptions });
                        var channel = (ISubscriptionOutboxChannel)adapter;

                        async Task Publish(string runId)
                        {
                            using var db = new ProducerDbContext(producerOptions);
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapter);
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", runId);
                            if (!ProbeSupport.Succeeded(publish))
                                throw new InvalidOperationException("publish " + runId + ": " + ProbeSupport.ErrorMessage(publish));
                        }

                        await Publish("r1");
                        using (var reopenDb = new ProducerDbContext(producerOptions))
                            await ProbeSupport.InvokeTaskAsync(ProbeSupport.Construct(typeof(RunActions), reopenDb), "ReopenAsync", "r1");
                        await Publish("r1");
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            if (producerDb.SubscriptionOutbox.Count(row => row.ProducerKey == "r1") != 2)
                                return "two publishes did not produce two versions";
                        }

                        var first = await channel.DrainAsync();
                        if (first.Count != 1 || first[0].Succeeded || first[0].DeadLettered)
                            return $"blocked first drain unexpected: count={first.Count}";
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var rows = producerDb.SubscriptionOutbox
                                .Where(row => row.ProducerKey == "r1")
                                .OrderBy(row => row.ProducerVersion)
                                .ToList();
                            if (rows[0].Attempts != 1 || rows[0].Delivered)
                                return $"first row state attempts={rows[0].Attempts}";
                            if (rows[1].Attempts != 0 || rows[1].Delivered)
                                return $"second row was attempted while first failed: attempts={rows[1].Attempts}";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single(row => row.Id == "t1").Count != 0L)
                                return "blocked delivery changed consumer";
                        }

                        using (var db = new ConsumerDbContext(consumerOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(TrackerActions), db);
                            var unblock = await ProbeSupport.InvokeTaskAsync(actions, "UnblockAsync", "t1");
                            if (!ProbeSupport.Succeeded(unblock)) return "unblock t1: " + ProbeSupport.ErrorMessage(unblock);
                        }
                        var retry = await channel.DrainAsync();
                        if (retry.Count != 2 || !retry.All(delivery => delivery.Succeeded)
                            || retry[0].ProducerVersion >= retry[1].ProducerVersion)
                            return $"ordered retry unexpected: count={retry.Count}";
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single(row => row.Id == "t1").Count != 2L)
                                return "ordered retry did not apply both versions";
                        }

                        await Publish("r2");
                        using (var reopenDb = new ProducerDbContext(producerOptions))
                            await ProbeSupport.InvokeTaskAsync(ProbeSupport.Construct(typeof(RunActions), reopenDb), "ReopenAsync", "r2");
                        await Publish("r2");
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var firstRow = producerDb.SubscriptionOutbox.Single(row =>
                                row.ProducerKey == "r2" && row.ProducerVersion == 1);
                            firstRow.Hop = 65;
                            await producerDb.SaveChangesAsync();
                        }
                        var deadLetter = await channel.DrainAsync();
                        if (deadLetter.Count != 2
                            || deadLetter[0].Succeeded || !deadLetter[0].DeadLettered
                            || !deadLetter[1].Succeeded)
                            return $"dead-letter release unexpected: count={deadLetter.Count}";
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var firstRow = producerDb.SubscriptionOutbox.Single(row =>
                                row.ProducerKey == "r2" && row.ProducerVersion == 1);
                            var secondRow = producerDb.SubscriptionOutbox.Single(row =>
                                row.ProducerKey == "r2" && row.ProducerVersion == 2);
                            if (!firstRow.DeadLettered || firstRow.Delivered)
                                return "first r2 row not dead-lettered";
                            if (!secondRow.Delivered)
                                return "second r2 row blocked by dead-lettered predecessor";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single(row => row.Id == "t2").Count != 1L)
                                return "dead-letter release did not deliver second row";
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { System.IO.Directory.Delete(directory, recursive: true); }
                        catch (System.IO.IOException) { }
                    }
                }
            }
            """;
        await Assert.That(await RunProbe(compiled, probe)).IsEqualTo("ok");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostBoundarySubscription_MultiChannelProgressWithFailureAndNestedRow(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string alpha = """
            domain Alpha
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Title: Text default("")
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage {
                Reopen: internal action { transition to Draft }
              }
            }
            """;
        const string beta = """
            domain Beta
            uses altstore
            uses alpha

            Middle: internal entity key(Id) {
              Id: Text
              run: Run optional
              Bumps: Number default(0)
              TitleSeen: Text default("")
              Idle: stage {
                Bump: internal action { transition to Bumped }
              }
              Bumped: stage { }
              when run Published as r {
                assign TitleSeen to r Title
                assign Bumps to Bumps + 1
                transition to Bumped
              }
            }
            """;
        const string gamma = """
            domain Gamma
            uses sqlite
            uses beta

            Tracker: public entity key(Id) {
              Id: Text length(1, 64)
              middle: Middle optional
              Count: Number default(0)
              Blocked: Boolean default(false)
              Allowed: policy { not Blocked }
              Check: public action require Allowed { }
              Block: public action { assign Blocked to true }
              Unblock: public action { assign Blocked to false }
              when middle Bumped {
                assign Count to Count + 1
                invoke Check
              }
            }
            """;
        var catalog = ProductCatalog.Catalog.With(new AltStoreLibrary());
        var compiled = HostCompilation.CreateWorkspaceCompiler(catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("alpha.poly", alpha),
                new WorkspaceDocument("beta.poly", beta),
                new WorkspaceDocument("gamma.poly", gamma),
            ]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(d => d.IsError).Select(d => $"{d.Code}: {d.Message}")));
        var probe = ProbeUsings + "using Alpha;\nusing Beta;\nusing Gamma;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "poly_outbox_multichannel_" + Guid.NewGuid().ToString("N"));
                    System.IO.Directory.CreateDirectory(directory);
                    try
                    {
                        var alphaOptions = new DbContextOptionsBuilder<AlphaDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "alpha.sqlite")).Options;
                        var betaOptions = new DbContextOptionsBuilder<BetaDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "beta.sqlite")).Options;
                        var gammaOptions = new DbContextOptionsBuilder<GammaDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "gamma.sqlite")).Options;
                        using (var setup = new AlphaDbContext(alphaOptions)) setup.Database.EnsureCreated();
                        using (var setup = new BetaDbContext(betaOptions)) setup.Database.EnsureCreated();
                        using (var setup = new GammaDbContext(gammaOptions)) setup.Database.EnsureCreated();

                        using (var alphaDb = new AlphaDbContext(alphaOptions))
                        using (var betaDb = new BetaDbContext(betaOptions))
                        using (var gammaDb = new GammaDbContext(gammaOptions))
                        {
                            foreach (var id in new[] { "r1", "rFail", "rSuccess" })
                            {
                                var run = Run.Create(id: id, title: id);
                                if (!run.IsSuccess) return "seed run " + id + ": " + run.ErrorMessage;
                                alphaDb.Runs.Add(run.Value);
                            }
                            foreach (var (id, runId) in new[] { ("mFail", "rFail"), ("mSuccess", "rSuccess"), ("m1", "r1") })
                            {
                                var middle = Middle.Create(id: id, runId: runId);
                                if (!middle.IsSuccess) return "seed middle " + id + ": " + middle.ErrorMessage;
                                betaDb.Middles.Add(middle.Value);
                            }
                            foreach (var (id, middleId) in new[] { ("tFail", "mFail"), ("tSuccess", "mSuccess"), ("t1", "m1") })
                            {
                                var tracker = Tracker.Create(id: id, middleId: middleId);
                                if (!tracker.IsSuccess) return "seed tracker " + id + ": " + tracker.ErrorMessage;
                                gammaDb.Trackers.Add(tracker.Value);
                            }
                            alphaDb.SaveChanges();
                            betaDb.SaveChanges();
                            gammaDb.SaveChanges();
                        }

                        var assembly = typeof(Run).Assembly;
                        var channelTypes = assembly.GetTypes()
                            .Where(type => typeof(ISubscriptionOutboxChannel).IsAssignableFrom(type) && !type.IsInterface)
                            .ToList();
                        Type ChannelType(Type producerOptions, Type consumerOptions) =>
                            channelTypes.Single(type => type.GetConstructors().Any(ctor =>
                                ctor.GetParameters().Any(parameter => parameter.ParameterType == producerOptions)
                                && ctor.GetParameters().Any(parameter => parameter.ParameterType == consumerOptions)));
                        var betaToGammaType = ChannelType(
                            typeof(DbContextOptions<BetaDbContext>), typeof(DbContextOptions<GammaDbContext>));
                        var betaToGamma = betaToGammaType.GetConstructor(new[] {
                            typeof(DbContextOptions<BetaDbContext>), typeof(DbContextOptions<GammaDbContext>),
                        })!.Invoke(new object[] { betaOptions, gammaOptions });
                        var alphaToBetaType = ChannelType(
                            typeof(DbContextOptions<AlphaDbContext>), typeof(DbContextOptions<BetaDbContext>));
                        var alphaToBeta = alphaToBetaType.GetConstructors()
                            .Single(ctor => ctor.GetParameters().Length == 3
                                && ctor.GetParameters()[0].ParameterType == typeof(DbContextOptions<AlphaDbContext>))
                            .Invoke(new object[] { alphaOptions, betaOptions, betaToGamma });

                        using (var betaDb = new BetaDbContext(betaOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(MiddleActions), betaDb, betaToGamma);
                            foreach (var id in new[] { "mFail", "mSuccess" })
                            {
                                var bump = await ProbeSupport.InvokeTaskAsync(actions, "BumpAsync", id);
                                if (!ProbeSupport.Succeeded(bump)) return "bump " + id + ": " + ProbeSupport.ErrorMessage(bump);
                            }
                        }
                        using (var gammaDb = new GammaDbContext(gammaOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(TrackerActions), gammaDb);
                            var block = await ProbeSupport.InvokeTaskAsync(actions, "BlockAsync", "tFail");
                            if (!ProbeSupport.Succeeded(block)) return "block tFail: " + ProbeSupport.ErrorMessage(block);
                        }
                        using (var betaDb = new BetaDbContext(betaOptions))
                        {
                            if (betaDb.SubscriptionOutbox.Count() != 2)
                                return "expected two pending beta rows before drain";
                        }

                        using (var alphaDb = new AlphaDbContext(alphaOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(RunActions), alphaDb, alphaToBeta);
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "r1");
                            if (!ProbeSupport.Succeeded(publish)) return "publish r1: " + ProbeSupport.ErrorMessage(publish);
                        }

                        var deliveries = await WorkspaceSubscriptionOutbox.DrainAsync(
                            new ISubscriptionOutboxChannel[] { alphaToBeta as ISubscriptionOutboxChannel, betaToGamma as ISubscriptionOutboxChannel });
                        if (deliveries.Count != 4)
                            return "deliveries count=" + deliveries.Count;
                        if (!deliveries.Any(delivery => delivery.Succeeded && delivery.ProducerKey == "r1"))
                            return "alpha channel did not progress";
                        if (!deliveries.Any(delivery => delivery.Succeeded && delivery.ProducerKey == "m1"))
                            return "nested beta row created during delivery did not drain in the same call";
                        if (deliveries.Count(delivery => !delivery.Succeeded && !delivery.DeadLettered && delivery.ProducerKey == "mFail") != 1)
                            return "failed row was not reported exactly once";

                        using (var betaDb = new BetaDbContext(betaOptions))
                        {
                            var failed = betaDb.SubscriptionOutbox.Single(row => row.ProducerKey == "mFail");
                            if (failed.Delivered || failed.DeadLettered || failed.Attempts != 1)
                                return $"failed row retried or wrong state: attempts={failed.Attempts}";
                            var nested = betaDb.SubscriptionOutbox.Single(row => row.ProducerKey == "m1");
                            if (!nested.Delivered || nested.Hop != 1) return "nested beta row not delivered with hop 1";
                            var success = betaDb.SubscriptionOutbox.Single(row => row.ProducerKey == "mSuccess");
                            if (!success.Delivered) return "successful beta row not delivered";
                            var middle = betaDb.Middles.Single(row => row.Id == "m1");
                            if (middle.Bumps != 1 || middle.TitleSeen != "r1")
                                return $"beta middle state bumps={middle.Bumps} title={middle.TitleSeen}";
                        }
                        using (var gammaDb = new GammaDbContext(gammaOptions))
                        {
                            if (gammaDb.Trackers.Single(row => row.Id == "tFail").Count != 0L)
                                return "blocked gamma tracker changed";
                            if (gammaDb.Trackers.Single(row => row.Id == "tSuccess").Count != 1L)
                                return "successful gamma tracker not updated";
                            if (gammaDb.Trackers.Single(row => row.Id == "t1").Count != 1L)
                                return "nested gamma tracker not updated";
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { System.IO.Directory.Delete(directory, recursive: true); }
                        catch (System.IO.IOException) { }
                    }
                }
            }
            """;
        await Assert.That(await RunProbe(compiled, probe)).IsEqualTo("ok");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostSubscription_SubscriptionWriteEnforcesStageRequire(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Draft: stage {
                Touch: internal action { transition to Touched }
              }
              Touched: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: public entity key(Id) {
              Id: Text
              run: Run optional
              flagged: Boolean default(false)
              NotFlagged: policy { flagged is false }
              Open: stage require NotFlagged { }
              when run Touched { assign flagged to true }
            }
            """;
        var compiled = Compile(
            ("producer.poly", producer),
            ("consumer.poly", consumer));
        var probe = ProbeUsings + "using Consumer;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>().UseSqlite(connection).Options;
                    var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>().UseSqlite(connection).Options;
                    using (var setup = new ProducerDbContext(producerOptions))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());
                    using (var setup = new ConsumerDbContext(consumerOptions))
                        ProbeSupport.ExecuteScript(connection, setup.Database.GenerateCreateScript());

                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var run = await ProbeSupport.InvokeTaskAsync(
                            ProbeSupport.Construct(typeof(RunActions), db), "CreateAsync", "r1");
                        if (!ProbeSupport.Succeeded(run)) return "create run: " + ProbeSupport.ErrorMessage(run);
                    }
                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        var tracker = await ProbeSupport.InvokeTaskAsync(
                            ProbeSupport.Construct(typeof(TrackerActions), db), "CreateAsync", "t1", "r1", false);
                        if (!ProbeSupport.Succeeded(tracker)) return "create tracker: " + ProbeSupport.ErrorMessage(tracker);
                    }
                    var assembly = typeof(Run).Assembly;
                    var adapters = ProbeSupport.SubscriberAdapters(assembly, consumerOptions);
                    using (var db = new ProducerDbContext(producerOptions))
                    {
                        var actions = ProbeSupport.Construct(typeof(RunActions), db, adapters.ToArray());
                        var touch = await ProbeSupport.InvokeTaskAsync(actions, "TouchAsync", "r1");
                        if (ProbeSupport.Succeeded(touch))
                            return "touch should have failed the stage invariant";
                        if (ProbeSupport.FailureKind(touch) != "Policy")
                            return "wrong failure kind: " + ProbeSupport.FailureKind(touch);
                    }
                    using (var db = new ConsumerDbContext(consumerOptions))
                    {
                        if (db.Trackers.Single().Flagged)
                            return "subscription write was not rolled back";
                    }
                    return "ok";
                }
            }
            """;
        await Assert.That(await RunProbe(compiled, probe)).IsEqualTo("ok");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostBoundarySubscription_BlockedProducerKeyDoesNotStarveOtherKeys(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage {
                Reopen: internal action { transition to Draft }
              }
            }
            """;
        const string consumer = """
            domain Consumer
            uses altstore
            uses producer

            Tracker: public entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              flag: Boolean default(false)
              Blocked: Boolean default(false)
              Allowed: policy { not Blocked }
              Check: public action require Allowed { }
              Block: public action { assign Blocked to true }
              Unblock: public action { assign Blocked to false }
              when run Published {
                assign flag to true
                invoke Check
              }
            }
            """;
        var catalog = ProductCatalog.Catalog.With(new AltStoreLibrary());
        var compiled = HostCompilation.CreateWorkspaceCompiler(catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("producer.poly", producer),
                new WorkspaceDocument("consumer.poly", consumer),
            ]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(d => d.IsError).Select(d => $"{d.Code}: {d.Message}")));
        var probe = ProbeUsings + "using Consumer;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "poly_outbox_starve_" + Guid.NewGuid().ToString("N"));
                    System.IO.Directory.CreateDirectory(directory);
                    try
                    {
                        var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "producer.sqlite")).Options;
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "consumer.sqlite")).Options;
                        using (var setup = new ProducerDbContext(producerOptions)) setup.Database.EnsureCreated();
                        using (var setup = new ConsumerDbContext(consumerOptions)) setup.Database.EnsureCreated();
                        using (var producerSeed = new ProducerDbContext(producerOptions))
                        using (var consumerSeed = new ConsumerDbContext(consumerOptions))
                        {
                            foreach (var id in new[] { "a", "b" })
                            {
                                var run = Run.Create(id: id);
                                if (!run.IsSuccess) return "seed run " + id + ": " + run.ErrorMessage;
                                producerSeed.Runs.Add(run.Value);
                            }
                            foreach (var (id, runId) in new[] { ("tA", "a"), ("tB", "b") })
                            {
                                var tracker = Tracker.Create(id: id, runId: runId);
                                if (!tracker.IsSuccess) return "seed tracker " + id + ": " + tracker.ErrorMessage;
                                consumerSeed.Trackers.Add(tracker.Value);
                            }
                            producerSeed.SaveChanges();
                            consumerSeed.SaveChanges();
                        }
                        using (var db = new ConsumerDbContext(consumerOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(TrackerActions), db);
                            var block = await ProbeSupport.InvokeTaskAsync(actions, "BlockAsync", "tA");
                            if (!ProbeSupport.Succeeded(block)) return "block tA: " + ProbeSupport.ErrorMessage(block);
                        }

                        var assembly = typeof(Run).Assembly;
                        var adapterType = assembly.GetTypes().Single(type =>
                            type.Namespace == "Poly.Generated.Host"
                            && type.Name.EndsWith("SubscriberAdapter", StringComparison.Ordinal));
                        var adapter = adapterType.GetConstructor(new[] {
                            typeof(DbContextOptions<ProducerDbContext>),
                            typeof(DbContextOptions<ConsumerDbContext>),
                        })!.Invoke(new object[] { producerOptions, consumerOptions });
                        var channel = (ISubscriptionOutboxChannel)adapter;

                        async Task Publish(string runId)
                        {
                            using var db = new ProducerDbContext(producerOptions);
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapter);
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", runId);
                            if (!ProbeSupport.Succeeded(publish))
                                throw new InvalidOperationException("publish " + runId + ": " + ProbeSupport.ErrorMessage(publish));
                        }

                        const int batch = 100;
                        for (var index = 0; index < batch + 1; index++)
                        {
                            await Publish("a");
                            if (index < batch)
                            {
                                using var reopenDb = new ProducerDbContext(producerOptions);
                                await ProbeSupport.InvokeTaskAsync(ProbeSupport.Construct(typeof(RunActions), reopenDb), "ReopenAsync", "a");
                            }
                        }
                        await Publish("b");

                        var deliveries = await WorkspaceSubscriptionOutbox.DrainAsync(
                            new ISubscriptionOutboxChannel[] { channel });
                        if (deliveries.Count != 2)
                            return "starved drain count=" + deliveries.Count;
                        var failed = deliveries.Where(delivery => !delivery.Succeeded && !delivery.DeadLettered).ToList();
                        if (failed.Count != 1 || failed[0].ProducerKey != "a")
                            return "blocked key a was not reported once";
                        if (!deliveries.Any(delivery => delivery.Succeeded && delivery.ProducerKey == "b"))
                            return "producer key b was starved by blocked key a";

                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var aRows = producerDb.SubscriptionOutbox
                                .Where(row => row.ProducerKey == "a")
                                .OrderBy(row => row.ProducerVersion)
                                .ToList();
                            if (aRows.Count != batch + 1)
                                return "missing a rows: " + aRows.Count;
                            if (aRows[0].Attempts != 1 || aRows[0].Delivered || aRows[0].DeadLettered)
                                return $"a head state attempts={aRows[0].Attempts} delivered={aRows[0].Delivered} dead={aRows[0].DeadLettered}";
                            if (aRows.Skip(1).Any(row => row.Attempts != 0 || row.Delivered || row.DeadLettered))
                                return "later a versions were attempted while a was held back";
                            if (!producerDb.SubscriptionOutbox.Single(row => row.ProducerKey == "b").Delivered)
                                return "b row was not marked delivered";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single(row => row.Id == "tA").Flag)
                                return "blocked tA was updated";
                            if (!consumerDb.Trackers.Single(row => row.Id == "tB").Flag)
                                return "tB was not updated";
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { System.IO.Directory.Delete(directory, recursive: true); }
                        catch (System.IO.IOException) { }
                    }
                }
            }
            """;
        await Assert.That(await RunProbe(compiled, probe)).IsEqualTo("ok");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostBoundarySubscription_DeterministicExceptionRecordsAttemptsRethrowsAndDeadLettersAtCap(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Title: Text default("")
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage {
                Reopen: internal action { transition to Draft }
              }
            }
            """;
        const string consumer = """
            domain Consumer
            uses altstore
            uses producer

            Tracker: public entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              seen: Text length(0, 128) default("")
              when run Published as r { assign seen to r Title }
            }
            """;
        var catalog = ProductCatalog.Catalog.With(new AltStoreLibrary());
        var compiled = HostCompilation.CreateWorkspaceCompiler(catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("producer.poly", producer),
                new WorkspaceDocument("consumer.poly", consumer),
            ]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(d => d.IsError).Select(d => $"{d.Code}: {d.Message}")));
        var probe = ProbeUsings + "using Consumer;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "poly_outbox_throw_" + Guid.NewGuid().ToString("N"));
                    System.IO.Directory.CreateDirectory(directory);
                    try
                    {
                        var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "producer.sqlite")).Options;
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "consumer.sqlite")).Options;
                        using (var setup = new ProducerDbContext(producerOptions)) setup.Database.EnsureCreated();
                        using (var setup = new ConsumerDbContext(consumerOptions)) setup.Database.EnsureCreated();
                        using (var producerSeed = new ProducerDbContext(producerOptions))
                        using (var consumerSeed = new ConsumerDbContext(consumerOptions))
                        {
                            foreach (var (id, title) in new[] { ("a", "bad"), ("b", "good") })
                            {
                                var run = Run.Create(id: id, title: title);
                                if (!run.IsSuccess) return "seed run " + id + ": " + run.ErrorMessage;
                                producerSeed.Runs.Add(run.Value);
                            }
                            foreach (var (id, runId) in new[] { ("tA", "a"), ("tB", "b") })
                            {
                                var tracker = Tracker.Create(id: id, runId: runId);
                                if (!tracker.IsSuccess) return "seed tracker " + id + ": " + tracker.ErrorMessage;
                                consumerSeed.Trackers.Add(tracker.Value);
                            }
                            producerSeed.SaveChanges();
                            consumerSeed.SaveChanges();
                        }

                        var assembly = typeof(Run).Assembly;
                        var adapterType = assembly.GetTypes().Single(type =>
                            type.Namespace == "Poly.Generated.Host"
                            && type.Name.EndsWith("SubscriberAdapter", StringComparison.Ordinal));
                        var adapter = adapterType.GetConstructor(new[] {
                            typeof(DbContextOptions<ProducerDbContext>),
                            typeof(DbContextOptions<ConsumerDbContext>),
                        })!.Invoke(new object[] { producerOptions, consumerOptions });
                        var channel = (ISubscriptionOutboxChannel)adapter;

                        async Task Publish(string runId)
                        {
                            using var db = new ProducerDbContext(producerOptions);
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapter);
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", runId);
                            if (!ProbeSupport.Succeeded(publish))
                                throw new InvalidOperationException("publish " + runId + ": " + ProbeSupport.ErrorMessage(publish));
                        }

                        await Publish("a");
                        await Publish("b");
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var bad = producerDb.SubscriptionOutbox.Single(row => row.ProducerKey == "a");
                            bad.CarriedFieldsJson = "{not valid json";
                            await producerDb.SaveChangesAsync();
                        }

                        const int attempts = 10;
                        for (var attempt = 1; attempt <= attempts; attempt++)
                        {
                            var threw = false;
                            try
                            {
                                await channel.DrainAsync();
                            }
                            catch (System.Text.Json.JsonException)
                            {
                                threw = true;
                            }
                            if (!threw) return "attempt " + attempt + " did not propagate the delivery exception";
                            using var producerDb = new ProducerDbContext(producerOptions);
                            var row = producerDb.SubscriptionOutbox.Single(candidate => candidate.ProducerKey == "a");
                            if (row.Attempts != attempt)
                                return $"attempt {attempt} recorded {row.Attempts}";
                            if (string.IsNullOrEmpty(row.LastError))
                                return "attempt " + attempt + " did not record LastError";
                            if (row.Delivered)
                                return "failed exception delivery marked row delivered";
                            if (attempt < attempts && row.DeadLettered)
                                return "row dead-lettered before the attempt cap";
                            if (attempt == attempts && !row.DeadLettered)
                                return "row was not dead-lettered at the attempt cap";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single(row => row.Id == "tA").Seen != "")
                                return "failed consumer delivery was not rolled back";
                            if (consumerDb.Trackers.Single(row => row.Id == "tB").Seen != "")
                                return "later key delivered before the poisoned key dead-lettered";
                        }

                        var final = await channel.DrainAsync();
                        if (final.Count != 1 || !final[0].Succeeded || final[0].ProducerKey != "b")
                            return "poisoned key release did not deliver b: count=" + final.Count;
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            if (!producerDb.SubscriptionOutbox.Single(row => row.ProducerKey == "b").Delivered)
                                return "b row not delivered after poisoned key dead-lettered";
                            var bad = producerDb.SubscriptionOutbox.Single(row => row.ProducerKey == "a");
                            if (!bad.DeadLettered || bad.Delivered)
                                return "poisoned a row state changed unexpectedly";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single(row => row.Id == "tB").Seen != "good")
                                return "b receiver was not updated";
                        }
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            var rolled = await PolyRuntimeStorage.RunCommitGroupTransactionAsync(producerDb, async () =>
                            {
                                producerDb.SubscriptionOutbox.Add(new SubscriptionOutboxEntry
                                {
                                    SubscriptionId = "sub:test",
                                    ConsumerDomain = "Consumer",
                                    ConsumerEntity = "Tracker",
                                    RelationshipName = "run",
                                    ProducerEntity = "Run",
                                    ProducerKey = "rolled",
                                    ProducerVersion = 99,
                                    IdempotencyKey = "rolled-key",
                                    CarriedFieldsJson = "{}",
                                    Hop = 0,
                                    Delivered = false,
                                    DeadLettered = false,
                                    Attempts = 0,
                                    LastError = null,
                                });
                                await producerDb.SaveChangesAsync();
                                return DomainResult.Failure(DomainFailure.Constraint("forced rollback"));
                            }, CancellationToken.None);
                            if (rolled.IsSuccess) return "forced rollback unexpectedly succeeded";
                            if (producerDb.ChangeTracker.HasChanges())
                                return "failed commit group retained tracked changes";
                            await producerDb.SaveChangesAsync();
                        }
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            if (producerDb.SubscriptionOutbox.Any(row => row.IdempotencyKey == "rolled-key"))
                                return "rolled back outbox row persisted through a reused context";
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { System.IO.Directory.Delete(directory, recursive: true); }
                        catch (System.IO.IOException) { }
                    }
                }
            }
            """;
        await Assert.That(await RunProbe(compiled, probe)).IsEqualTo("ok");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BuiltHostBoundarySubscription_StrayCancellationRecordsAttemptsAndDeadLettersAtCap(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string producer = """
            domain Producer
            uses sqlite

            Run: internal entity key(Id) {
              Id: Text
              Title: Text default("")
              Draft: stage {
                Publish: internal action { transition to Published }
              }
              Published: stage {
                Reopen: internal action { transition to Draft }
              }
            }
            """;
        const string consumer = """
            domain Consumer
            uses altstore
            uses producer

            Tracker: public entity key(Id) {
              Id: Text length(1, 64)
              run: Run optional
              seen: Text length(0, 128) default("")
              when run Published as r { assign seen to r Title }
            }
            """;
        var catalog = ProductCatalog.Catalog.With(new AltStoreLibrary());
        var compiled = HostCompilation.CreateWorkspaceCompiler(catalog, ProductCatalog.ImplicitIds)
            .Compile([
                new WorkspaceDocument("producer.poly", producer),
                new WorkspaceDocument("consumer.poly", consumer),
            ]);
        if (!compiled.Succeeded)
            throw new InvalidOperationException(string.Join("; ",
                compiled.Diagnostics.Where(d => d.IsError).Select(d => $"{d.Code}: {d.Message}")));
        var probe = ProbeUsings + "using Consumer;\nusing Producer;\n" + ProbeSupport + """
            public static class Probe
            {
                private sealed class StrayCancellationInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
                {
                    public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
                        Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
                        Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
                        CancellationToken cancellationToken = default)
                    {
                        if (eventData.Context is { } context
                            && context.ChangeTracker.Entries<SubscriptionInboxEntry>()
                                .Any(entry => entry.Entity.ProducerKey == "a"))
                            throw new TaskCanceledException("downstream timeout");
                        return base.SavingChangesAsync(eventData, result, cancellationToken);
                    }
                }

                public static async Task<string> Execute()
                {
                    var directory = System.IO.Path.Combine(
                        System.IO.Path.GetTempPath(), "poly_outbox_cancel_" + Guid.NewGuid().ToString("N"));
                    System.IO.Directory.CreateDirectory(directory);
                    try
                    {
                        var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "producer.sqlite")).Options;
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "consumer.sqlite")).Options;
                        var interceptedConsumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                            .UseSqlite("Data Source=" + System.IO.Path.Combine(directory, "consumer.sqlite"))
                            .AddInterceptors(new StrayCancellationInterceptor())
                            .Options;
                        using (var setup = new ProducerDbContext(producerOptions)) setup.Database.EnsureCreated();
                        using (var setup = new ConsumerDbContext(consumerOptions)) setup.Database.EnsureCreated();
                        using (var producerSeed = new ProducerDbContext(producerOptions))
                        using (var consumerSeed = new ConsumerDbContext(consumerOptions))
                        {
                            foreach (var (id, title) in new[] { ("a", "bad"), ("b", "good") })
                            {
                                var run = Run.Create(id: id, title: title);
                                if (!run.IsSuccess) return "seed run " + id + ": " + run.ErrorMessage;
                                producerSeed.Runs.Add(run.Value);
                            }
                            foreach (var (id, runId) in new[] { ("tA", "a"), ("tB", "b") })
                            {
                                var tracker = Tracker.Create(id: id, runId: runId);
                                if (!tracker.IsSuccess) return "seed tracker " + id + ": " + tracker.ErrorMessage;
                                consumerSeed.Trackers.Add(tracker.Value);
                            }
                            producerSeed.SaveChanges();
                            consumerSeed.SaveChanges();
                        }

                        var assembly = typeof(Run).Assembly;
                        var adapterType = assembly.GetTypes().Single(type =>
                            type.Namespace == "Poly.Generated.Host"
                            && type.Name.EndsWith("SubscriberAdapter", StringComparison.Ordinal));
                        var adapter = adapterType.GetConstructor(new[] {
                            typeof(DbContextOptions<ProducerDbContext>),
                            typeof(DbContextOptions<ConsumerDbContext>),
                        })!.Invoke(new object[] { producerOptions, interceptedConsumerOptions });
                        var channel = (ISubscriptionOutboxChannel)adapter;

                        async Task Publish(string runId)
                        {
                            using var db = new ProducerDbContext(producerOptions);
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapter);
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", runId);
                            if (!ProbeSupport.Succeeded(publish))
                                throw new InvalidOperationException("publish " + runId + ": " + ProbeSupport.ErrorMessage(publish));
                        }

                        await Publish("a");
                        await Publish("b");

                        const int attempts = 10;
                        for (var attempt = 1; attempt <= attempts; attempt++)
                        {
                            var threw = false;
                            try
                            {
                                await channel.DrainAsync();
                            }
                            catch (TaskCanceledException)
                            {
                                threw = true;
                            }
                            if (!threw) return "attempt " + attempt + " did not propagate the stray cancellation";
                            using var producerDb = new ProducerDbContext(producerOptions);
                            var row = producerDb.SubscriptionOutbox.Single(candidate => candidate.ProducerKey == "a");
                            if (row.Attempts != attempt)
                                return $"attempt {attempt} recorded {row.Attempts}";
                            if (string.IsNullOrEmpty(row.LastError))
                                return "attempt " + attempt + " did not record LastError";
                            if (row.Delivered)
                                return "failed cancellation delivery marked row delivered";
                            if (attempt < attempts && row.DeadLettered)
                                return "row dead-lettered before the attempt cap";
                            if (attempt == attempts && !row.DeadLettered)
                                return "row was not dead-lettered at the attempt cap";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single(row => row.Id == "tA").Seen != "")
                                return "failed consumer delivery was not rolled back";
                            if (consumerDb.Trackers.Single(row => row.Id == "tB").Seen != "")
                                return "later key delivered before the poisoned key dead-lettered";
                        }

                        var final = await channel.DrainAsync();
                        if (final.Count != 1 || !final[0].Succeeded || final[0].ProducerKey != "b")
                            return "poisoned key release did not deliver b: count=" + final.Count;
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            if (!producerDb.SubscriptionOutbox.Single(row => row.ProducerKey == "b").Delivered)
                                return "b row not delivered after poisoned key dead-lettered";
                            var bad = producerDb.SubscriptionOutbox.Single(row => row.ProducerKey == "a");
                            if (!bad.DeadLettered || bad.Delivered)
                                return "poisoned a row state changed unexpectedly";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single(row => row.Id == "tB").Seen != "good")
                                return "b receiver was not updated";
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { System.IO.Directory.Delete(directory, recursive: true); }
                        catch (System.IO.IOException) { }
                    }
                }
            }
            """;
        await Assert.That(await RunProbe(compiled, probe)).IsEqualTo("ok");
    }
}
