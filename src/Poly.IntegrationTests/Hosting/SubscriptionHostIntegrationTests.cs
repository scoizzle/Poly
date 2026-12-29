using System.Reflection;

using Poly.Compilation;
using Poly.Extensions.Product;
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

        public entity Run key(Id) {
          Id: Text
          Published: Boolean default(false)
          public action Publish { assign Published to true }
        }
        """;

    private const string Guards = """
        domain Guards
        uses sqlite

        public entity Gate key(Id) {
          Id: Text
          Allowed: Boolean default(false)
          Count: Number default(0)
          public action Block require Allowed { assign Count to Count + 1 }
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

            FirstTracker: entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Publish { assign flag to true }
            }

            Zapper: entity key(Id) {
              Id: Text
              run: Run optional
              gate: Gate optional
              when run Publish { invoke gate.Block }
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
                            if (!producer.Runs.Single(row => row.Id == "r1").Published)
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
                            if (producer.Runs.Single(row => row.Id == "r2").Published)
                                return "producer r2 was not rolled back";
                            if (consumerDb.FirstTrackers.Single(row => row.Id == "f2").Flag)
                                return "earlier subscriber r2 was not rolled back";
                            if (gateDb.Gates.Single(row => row.Id == "g2").Count != 0L)
                                return "failing direct call mutated target";
                            if (!consumerDb.FirstTrackers.Single(row => row.Id == "f1").Flag
                                || !producer.Runs.Single(row => row.Id == "r1").Published)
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

    private const string StagedProducer = """
        domain Producer
        uses sqlite

        public entity Run key(Id) {
          Id: Text
          Draft: stage {
            public action Publish { transition to Published }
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

            Tracker: entity key(Id) {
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
    public async Task BuiltHostSubscription_CycleBackstopExceedsAndRollsBack(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string cycle = """
            domain Cycle
            uses sqlite

            A: entity key(Id) {
              Id: Text
              b: B optional
              Count: Number default(0)
              when b Ping {
                if (Count >= 0) {
                  assign Count to Count + 1
                  invoke b.Ping
                }
              }
            }

            B: entity key(Id) {
              Id: Text
              Count: Number default(0)
              Ping: action { assign Count to Count + 1 }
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
                        var ping = await ProbeSupport.InvokeTaskAsync(bActions, "PingAsync", "b1");
                        if (ProbeSupport.Succeeded(ping))
                            return "ping should have failed";
                        if (ProbeSupport.FailureKind(ping) != "Cascade")
                            return "wrong failure kind: " + ProbeSupport.FailureKind(ping);
                    }
                    using (var db = new CycleDbContext(options))
                    {
                        if (db.As.Single().Count != 0L || db.Bs.Single().Count != 0L)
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

            public entity Run key(Id) {
              Id: Text
              SubscriptionVersion: Number default(7)
              Published: Boolean default(false)
              public action Publish { assign Published to true }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Publish { assign flag to true }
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
                        if (!run.Published)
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
    public async Task BuiltHostSubscription_SubscriptionWriteEnforcesStageRequire(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string producer = """
            domain Producer
            uses sqlite

            public entity Run key(Id) {
              Id: Text
              public action Touch { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses sqlite
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              flagged: Boolean default(false)
              NotFlagged: policy { flagged is false }
              Open: stage require NotFlagged { }
              when run Touch { assign flagged to true }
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
}
