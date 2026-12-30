using System.Diagnostics;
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
/// Generated C# apps emit structured Poly.Generated ActivitySource spans (action, cross-domain
/// call, subscription, outbox drain and commit) with domain/entity/action/outcome tags, error
/// status for typed domain failures, correct parent/child nesting, and no user-supplied text.
/// </summary>
[NotInParallel]
public sealed class GeneratedAppTracingIntegrationTests {
    private const string ActionSecret = "S3CRET_USER_VALUE_7f3a";
    private const string MissingSecret = "S3CRET_MISSING_VALUE_5c1";
    private const string PolicySecret = "S3CRET_POLICY_VALUE_9a2";

    private sealed class AltStoreLibrary : IDomainLibrary, IStoreVendorLibrary, ILibrarySelectionRuleProvider {
        public string Id => "altstore";
        public string StoreVendorId => "altstore";

        public void Register(SessionBuilder builder) =>
            new SqliteLibrary(new DbContextArtifactContributor()).Register(builder);

        public IReadOnlyList<ILibrarySelectionRule> SelectionRules => [StorageLibrarySelectionRule.Instance];
    }

    private static WorkspaceCompiler Workspace(bool altStore = false) {
        var catalog = altStore ? ProductCatalog.Catalog.With(new AltStoreLibrary()) : ProductCatalog.Catalog;
        return HostCompilation.CreateWorkspaceCompiler(catalog, ProductCatalog.ImplicitIds);
    }

    private static WorkspaceCompileResult Compile(params (string File, string Source)[] documents) =>
        Compile(altStore: false, documents);

    private static WorkspaceCompileResult Compile(bool altStore, params (string File, string Source)[] documents) {
        var compiled = Workspace(altStore).Compile([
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
        files.Add(("GeneratedAppTracingProbe.cs", probeSource));
        var assembly = ExportedCSharp.CompileAndLoad(files);
        var texts = files
            .GroupBy(file => file.FileName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Source, StringComparer.Ordinal);
        return (assembly, texts);
    }

    private static async Task<string> RunProbe(WorkspaceCompileResult compiled, string probeSource) {
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probeSource);
        return await InvokeProbe(assembly, "Execute");
    }

    private static async Task<string> InvokeProbe(Assembly assembly, string methodName) {
        var method = assembly.GetType("GeneratedAppTracingProbe.Probe")!
            .GetMethod(methodName, BindingFlags.Public | BindingFlags.Static)!;
        var task = (Task<string>)method.Invoke(null, null)!;
        return await task;
    }

    private const string ProbeUsings = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Linq;
        using System.Reflection;
        using System.Diagnostics;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Poly.Generated.Host;
        using Poly.Runtime;
        using static GeneratedAppTracingProbe.ProbeSupport;

        """;

    private const string ProbeSupport = """
        namespace GeneratedAppTracingProbe;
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

            public static string FailureMessage(object result) =>
                result.GetType().GetProperty("ErrorMessage")?.GetValue(result) as string
                ?? result.GetType().GetProperty("Error")?.GetValue(result)?.GetType().GetProperty("Message")?.GetValue(result.GetType().GetProperty("Error")!.GetValue(result)) as string
                ?? "";
        }
        """;

    private sealed record CapturedEvent(string Name, IReadOnlyDictionary<string, string?> Tags);

    private sealed record CapturedActivity(
        string Name,
        string DisplayName,
        string TraceId,
        string SpanId,
        string ParentSpanId,
        IReadOnlyDictionary<string, string?> Tags,
        ActivityStatusCode Status,
        string? StatusDescription,
        IReadOnlyList<CapturedEvent> Events) {
        public string Dump() =>
            $"{DisplayName} (name={Name}) trace={TraceId} span={SpanId} parent={ParentSpanId} "
            + $"status={Status} description={StatusDescription ?? "<null>"} "
            + $"tags=[{string.Join(", ", Tags.Select(tag => $"{tag.Key}={tag.Value ?? "<null>"}"))}] "
            + $"events=[{string.Join(", ", Events.Select(item => $"{item.Name}[{string.Join(",", item.Tags.Select(tag => $"{tag.Key}={tag.Value ?? "<null>"}"))}]"))}]";
    }

    private sealed class ActivityCollector : IDisposable {
        private readonly object _lock = new();
        private readonly List<CapturedActivity> _activities = [];
        private readonly ActivityListener _listener;

        public ActivityCollector() {
            _listener = new ActivityListener {
                ShouldListenTo = source => string.Equals(source.Name, "Poly.Generated", StringComparison.Ordinal),
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => {
                    var captured = Snapshot(activity);
                    lock (_lock)
                        _activities.Add(captured);
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyList<CapturedActivity> Activities {
            get {
                lock (_lock)
                    return _activities.ToList();
            }
        }

        public void Dispose() => _listener.Dispose();

        private static CapturedActivity Snapshot(Activity activity) {
            static string? TagText(object? value) => value switch {
                null => null,
                string text => text,
                _ => value.ToString(),
            };
            var tags = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var tag in activity.TagObjects)
                tags[tag.Key] = TagText(tag.Value);
            var events = new List<CapturedEvent>();
            foreach (var item in activity.Events) {
                var eventTags = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var tag in item.Tags)
                    eventTags[tag.Key] = TagText(tag.Value);
                events.Add(new CapturedEvent(item.Name, eventTags));
            }
            return new CapturedActivity(
                activity.OperationName,
                activity.DisplayName,
                activity.TraceId.ToHexString(),
                activity.SpanId.ToHexString(),
                activity.ParentSpanId.ToHexString(),
                tags,
                activity.Status,
                activity.StatusDescription,
                events);
        }
    }

    private static string DumpAll(IReadOnlyList<CapturedActivity> activities) =>
        "Captured activities:\n" + string.Join("\n", activities.Select(activity => "  " + activity.Dump()));

    private static async Task<CapturedActivity> Single(
        IReadOnlyList<CapturedActivity> activities, string name) {
        var matches = activities.Where(activity => string.Equals(activity.Name, name, StringComparison.Ordinal)).ToList();
        await Assert.That(matches.Count).IsEqualTo(1).Because(DumpAll(activities));
        return matches[0];
    }

    private static async Task AssertTags(CapturedActivity activity, params (string Key, string Value)[] expected) {
        foreach (var (key, value) in expected) {
            await Assert.That(activity.Tags.ContainsKey(key)).IsTrue()
                .Because($"missing tag '{key}' on {activity.Dump()}");
            await Assert.That(activity.Tags[key]).IsEqualTo(value).Because(activity.Dump());
        }
    }

    private static async Task AssertNoSecret(CapturedActivity activity, string secret) {
        foreach (var tag in activity.Tags)
            await Assert.That((tag.Value ?? "").Contains(secret, StringComparison.Ordinal)).IsFalse()
                .Because($"secret leaked in tag '{tag.Key}' of {activity.Dump()}");
        if (activity.StatusDescription is not null)
            await Assert.That(activity.StatusDescription.Contains(secret, StringComparison.Ordinal)).IsFalse()
                .Because($"secret leaked in status description of {activity.Dump()}");
        foreach (var item in activity.Events) {
            await Assert.That(item.Name.Contains(secret, StringComparison.Ordinal)).IsFalse()
                .Because($"secret leaked in event name of {activity.Dump()}");
            foreach (var tag in item.Tags)
                await Assert.That((tag.Value ?? "").Contains(secret, StringComparison.Ordinal)).IsFalse()
                    .Because($"secret leaked in event tag '{tag.Key}' of {activity.Dump()}");
        }
    }

    [Test]
    [Timeout(600_000)]
    public async Task ActionSuccess_EmitsActionCommitSpans_WithParentingAndNoUserText(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string shop = """
            domain Shop
            uses sqlite

            public entity Item key(Id) {
              Id: Text
              Name: Text default("")
              Rename: action (name: Text) { assign Name to name }
            }
            """;
        var compiled = Compile(("shop.poly", shop));
        var probe = ProbeUsings + "using Shop;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = Path.Combine(Path.GetTempPath(), "poly_trace_action_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    try
                    {
                        var options = new DbContextOptionsBuilder<ShopDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "shop.sqlite")).Options;
                        using (var setup = new ShopDbContext(options))
                            setup.Database.EnsureCreated();
                        using (var seed = new ShopDbContext(options))
                        {
                            var created = Item.Create(id: "i1");
                            if (!created.IsSuccess) return "seed item: " + created.ErrorMessage;
                            seed.Items.Add(created.Value);
                            await seed.SaveChangesAsync();
                        }
                        using (var db = new ShopDbContext(options))
                        {
                            var rename = await new ItemActions(db).RenameAsync("i1", "S3CRET_USER_VALUE_7f3a");
                            if (!rename.IsSuccess) return "rename: " + rename.ErrorMessage;
                        }
                        using (var verify = new ShopDbContext(options))
                        {
                            if (verify.Items.Single(row => row.Id == "i1").Name != "S3CRET_USER_VALUE_7f3a")
                                return "rename not persisted";
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { Directory.Delete(directory, recursive: true); }
                        catch (IOException) { }
                    }
                }
            }
            """;
        using var collector = new ActivityCollector();
        var result = await RunProbe(compiled, probe);
        await Assert.That(result).IsEqualTo("ok").Because(result);
        var activities = collector.Activities;

        var action = await Single(activities, "Item.Rename");
        await AssertTags(action,
            ("domain", "Shop"), ("entity", "Item"), ("action", "Rename"), ("outcome", "success"));
        await Assert.That(action.Status).IsNotEqualTo(ActivityStatusCode.Error).Because(action.Dump());
        await AssertNoSecret(action, ActionSecret);

        var commit = await Single(activities, "commit.Item");
        await AssertTags(commit,
            ("domain", "Shop"), ("entity", "Item"), ("action", "commit"), ("outcome", "success"));
        await Assert.That(commit.Status).IsNotEqualTo(ActivityStatusCode.Error).Because(commit.Dump());
        await Assert.That(commit.ParentSpanId).IsEqualTo(action.SpanId)
            .Because($"commit must be a child of the action. {DumpAll(activities)}");
        await Assert.That(commit.TraceId).IsEqualTo(action.TraceId)
            .Because($"commit must share the action trace. {DumpAll(activities)}");
        await AssertNoSecret(commit, ActionSecret);

        foreach (var captured in activities)
            await AssertNoSecret(captured, ActionSecret);
    }

    [Test]
    [Timeout(600_000)]
    public async Task ActionFailure_EmitsErrorOutcomeAndStatus_WithDomainFailureCodeOnly(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string shop = """
            domain Shop
            uses sqlite

            public entity Item key(Id) {
              Id: Text
              Name: Text default("")
              Limit: Number default(0)
              Positive: policy { Limit > 0 }
              Rename: action (name: Text) { assign Name to name }
              Guarded: action (name: Text) require Positive { assign Name to name }
            }
            """;
        var compiled = Compile(("shop.poly", shop));
        var probe = ProbeUsings + "using Shop;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = Path.Combine(Path.GetTempPath(), "poly_trace_failure_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    try
                    {
                        var options = new DbContextOptionsBuilder<ShopDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "shop.sqlite")).Options;
                        using (var setup = new ShopDbContext(options))
                            setup.Database.EnsureCreated();
                        using (var seed = new ShopDbContext(options))
                        {
                            var created = Item.Create(id: "i1");
                            if (!created.IsSuccess) return "seed item: " + created.ErrorMessage;
                            seed.Items.Add(created.Value);
                            await seed.SaveChangesAsync();
                        }
                        using (var db = new ShopDbContext(options))
                        {
                            var missing = await new ItemActions(db).RenameAsync("missing", "S3CRET_MISSING_VALUE_5c1");
                            if (missing.IsSuccess) return "rename missing should fail";
                        }
                        using (var db = new ShopDbContext(options))
                        {
                            var denied = await new ItemActions(db).GuardedAsync("i1", "S3CRET_POLICY_VALUE_9a2");
                            if (denied.IsSuccess) return "guarded should fail";
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { Directory.Delete(directory, recursive: true); }
                        catch (IOException) { }
                    }
                }
            }
            """;
        using var collector = new ActivityCollector();
        var result = await RunProbe(compiled, probe);
        await Assert.That(result).IsEqualTo("ok").Because(result);
        var activities = collector.Activities;

        var missing = await Single(activities, "Item.Rename");
        await AssertTags(missing,
            ("domain", "Shop"), ("entity", "Item"), ("action", "Rename"), ("outcome", "MissingTarget"));
        await Assert.That(missing.Status).IsEqualTo(ActivityStatusCode.Error).Because(missing.Dump());
        await Assert.That(missing.StatusDescription).IsEqualTo("MissingTarget").Because(missing.Dump());
        await AssertNoSecret(missing, MissingSecret);

        var policy = await Single(activities, "Item.Guarded");
        await AssertTags(policy,
            ("domain", "Shop"), ("entity", "Item"), ("action", "Guarded"), ("outcome", "Policy"));
        await Assert.That(policy.Status).IsEqualTo(ActivityStatusCode.Error).Because(policy.Dump());
        await Assert.That(policy.StatusDescription).IsEqualTo("Policy").Because(policy.Dump());
        await AssertNoSecret(policy, PolicySecret);

        foreach (var captured in activities) {
            await AssertNoSecret(captured, MissingSecret);
            await AssertNoSecret(captured, PolicySecret);
        }
    }

    [Test]
    [Timeout(600_000)]
    public async Task NestedCrossDomainCall_EmitsCallProducerActionAndCommitSpans_WithCorrectParents(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string billing = """
            domain Billing
            uses sqlite

            public entity Entitlement key(Id) {
              Id: Text
              Limit: Number
              public action Bump { assign Limit to Limit + 1 }
            }
            """;
        const string mcp = """
            domain Mcp
            uses sqlite
            uses billing

            Quota: entity key(Id) {
              Id: Text
              entitlement: Entitlement optional
              Count: Number default(0)
              BumpLink: action {
                assign Count to Count + 1
                invoke entitlement.Bump
              }
            }
            """;
        var compiled = Compile(("billing.poly", billing), ("mcp.poly", mcp));
        var probe = ProbeUsings + "using Billing;\nusing Mcp;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = Path.Combine(Path.GetTempPath(), "poly_trace_cross_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    try
                    {
                        var connectionString = "Data Source=" + Path.Combine(directory, "shared.sqlite");
                        var billingOptions = new DbContextOptionsBuilder<BillingDbContext>()
                            .UseSqlite(connectionString).Options;
                        var mcpOptions = new DbContextOptionsBuilder<McpDbContext>()
                            .UseSqlite(connectionString).Options;
                        using (var connection = new SqliteConnection(connectionString))
                        {
                            connection.Open();
                            using (var billingSetup = new BillingDbContext(billingOptions))
                                ProbeSupport.ExecuteScript(connection, billingSetup.Database.GenerateCreateScript());
                            using (var mcpSetup = new McpDbContext(mcpOptions))
                                ProbeSupport.ExecuteScript(connection, mcpSetup.Database.GenerateCreateScript());
                        }
                        using (var db = new BillingDbContext(billingOptions))
                        {
                            var entitlement = Entitlement.Create(id: "e1", limit: 5);
                            if (!entitlement.IsSuccess) return "seed entitlement: " + entitlement.ErrorMessage;
                            db.Entitlements.Add(entitlement.Value);
                            await db.SaveChangesAsync();
                        }
                        using (var db = new McpDbContext(mcpOptions))
                        {
                            var quota = Quota.Create(id: "q1", entitlementId: "e1");
                            if (!quota.IsSuccess) return "seed quota: " + quota.ErrorMessage;
                            db.Quotas.Add(quota.Value);
                            await db.SaveChangesAsync();
                        }
                        var adapter = new BillingEntitlementAccessAdapter(billingOptions);
                        using (var db = new McpDbContext(mcpOptions))
                        {
                            var result = await new QuotaActions(db, adapter).BumpLinkAsync("q1");
                            if (!result.IsSuccess) return "BumpLink: " + result.ErrorMessage;
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { Directory.Delete(directory, recursive: true); }
                        catch (IOException) { }
                    }
                }
            }
            """;
        using var collector = new ActivityCollector();
        var result = await RunProbe(compiled, probe);
        await Assert.That(result).IsEqualTo("ok").Because(result);
        var activities = collector.Activities;

        var consumerAction = await Single(activities, "Quota.BumpLink");
        await AssertTags(consumerAction,
            ("domain", "Mcp"), ("entity", "Quota"), ("action", "BumpLink"), ("outcome", "success"));
        await Assert.That(consumerAction.Status).IsNotEqualTo(ActivityStatusCode.Error).Because(consumerAction.Dump());

        var call = await Single(activities, "call.Billing.Entitlement.Bump");
        await AssertTags(call,
            ("domain", "Billing"), ("entity", "Entitlement"), ("action", "Bump"), ("outcome", "success"));
        await Assert.That(call.Status).IsNotEqualTo(ActivityStatusCode.Error).Because(call.Dump());
        await Assert.That(call.ParentSpanId).IsEqualTo(consumerAction.SpanId)
            .Because($"cross-domain call must be a child of the consumer action. {DumpAll(activities)}");
        await Assert.That(call.TraceId).IsEqualTo(consumerAction.TraceId)
            .Because($"cross-domain call must share the consumer action trace. {DumpAll(activities)}");

        var producerAction = await Single(activities, "Entitlement.Bump");
        await AssertTags(producerAction,
            ("domain", "Billing"), ("entity", "Entitlement"), ("action", "Bump"), ("outcome", "success"));
        await Assert.That(producerAction.Status).IsNotEqualTo(ActivityStatusCode.Error).Because(producerAction.Dump());
        await Assert.That(producerAction.ParentSpanId).IsEqualTo(call.SpanId)
            .Because($"access-adapter call span must be the parent of the producer action. {DumpAll(activities)}");
        await Assert.That(producerAction.TraceId).IsEqualTo(consumerAction.TraceId)
            .Because($"producer action must share the consumer action trace. {DumpAll(activities)}");

        var commit = await Single(activities, "commit.Entitlement");
        await AssertTags(commit,
            ("domain", "Billing"), ("entity", "Entitlement"), ("action", "commit"), ("outcome", "success"));
        await Assert.That(commit.Status).IsNotEqualTo(ActivityStatusCode.Error).Because(commit.Dump());
        await Assert.That(commit.ParentSpanId).IsEqualTo(producerAction.SpanId)
            .Because($"commit must be a child of the producer action. {DumpAll(activities)}");
        await Assert.That(commit.TraceId).IsEqualTo(consumerAction.TraceId)
            .Because($"commit must share the consumer action trace. {DumpAll(activities)}");
    }

    [Test]
    [Timeout(600_000)]
    public async Task SameTargetSubscriptionDelivery_EmitsSubscriptionSpan_UnderProducerAction(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string producer = """
            domain Producer
            uses sqlite

            public entity Run key(Id) {
              Id: Text
              Title: Text default("")
              Draft: stage {
                public action Publish { transition to Published }
              }
              Published: stage { }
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
              when run Published { assign flag to true }
            }
            """;
        var compiled = Compile(("producer.poly", producer), ("consumer.poly", consumer));
        var probe = ProbeUsings + "using Producer;\nusing Consumer;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = Path.Combine(Path.GetTempPath(), "poly_trace_sub_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    try
                    {
                        var connectionString = "Data Source=" + Path.Combine(directory, "shared.sqlite");
                        var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                            .UseSqlite(connectionString).Options;
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                            .UseSqlite(connectionString).Options;
                        using (var connection = new SqliteConnection(connectionString))
                        {
                            connection.Open();
                            using (var producerSetup = new ProducerDbContext(producerOptions))
                                ProbeSupport.ExecuteScript(connection, producerSetup.Database.GenerateCreateScript());
                            using (var consumerSetup = new ConsumerDbContext(consumerOptions))
                                ProbeSupport.ExecuteScript(connection, consumerSetup.Database.GenerateCreateScript());
                        }
                        using (var db = new ProducerDbContext(producerOptions))
                        {
                            var run = Run.Create(id: "r1", title: "hello");
                            if (!run.IsSuccess) return "seed run: " + run.ErrorMessage;
                            db.Runs.Add(run.Value);
                            await db.SaveChangesAsync();
                        }
                        using (var db = new ConsumerDbContext(consumerOptions))
                        {
                            var tracker = Tracker.Create(id: "t1", runId: "r1", flag: false);
                            if (!tracker.IsSuccess) return "seed tracker: " + tracker.ErrorMessage;
                            db.Trackers.Add(tracker.Value);
                            await db.SaveChangesAsync();
                        }
                        var assembly = typeof(Run).Assembly;
                        var adapters = ProbeSupport.SubscriberAdapters(assembly, consumerOptions);
                        using (var db = new ProducerDbContext(producerOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapters.ToArray());
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "r1");
                            if (!ProbeSupport.Succeeded(publish))
                                return "publish: " + ProbeSupport.FailureKind(publish) + " " + ProbeSupport.FailureMessage(publish);
                        }
                        using (var db = new ConsumerDbContext(consumerOptions))
                        {
                            if (!db.Trackers.Single(row => row.Id == "t1").Flag)
                                return "subscription did not update tracked entity";
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { Directory.Delete(directory, recursive: true); }
                        catch (IOException) { }
                    }
                }
            }
            """;
        using var collector = new ActivityCollector();
        var result = await RunProbe(compiled, probe);
        await Assert.That(result).IsEqualTo("ok").Because(result);
        var activities = collector.Activities;

        var producerAction = await Single(activities, "Run.Publish");
        await AssertTags(producerAction,
            ("domain", "Producer"), ("entity", "Run"), ("action", "Publish"), ("outcome", "success"));
        await Assert.That(producerAction.Status).IsNotEqualTo(ActivityStatusCode.Error).Because(producerAction.Dump());

        var subscriptions = activities.Where(activity =>
            activity.Name.StartsWith("subscription.Tracker.", StringComparison.Ordinal)).ToList();
        await Assert.That(subscriptions.Count).IsEqualTo(1).Because(DumpAll(activities));
        var subscription = subscriptions[0];
        await Assert.That(subscription.Tags.ContainsKey("action")).IsTrue().Because(subscription.Dump());
        var subscriptionId = subscription.Tags["action"]!;
        await Assert.That(subscriptionId.StartsWith("sub:", StringComparison.Ordinal)).IsTrue()
            .Because(subscription.Dump());
        await Assert.That(subscription.Name).IsEqualTo("subscription.Tracker." + subscriptionId)
            .Because(subscription.Dump());
        await AssertTags(subscription,
            ("domain", "Consumer"), ("entity", "Tracker"), ("action", subscriptionId), ("outcome", "success"));
        await Assert.That(subscription.Status).IsNotEqualTo(ActivityStatusCode.Error).Because(subscription.Dump());
        await Assert.That(subscription.ParentSpanId).IsEqualTo(producerAction.SpanId)
            .Because($"subscription must nest under the producer action span. {DumpAll(activities)}");
        await Assert.That(subscription.TraceId).IsEqualTo(producerAction.TraceId)
            .Because($"subscription must share the producer action trace. {DumpAll(activities)}");
    }

    [Test]
    [Timeout(600_000)]
    public async Task BoundaryOutboxDrain_EmitsOutboxDrainSpan_WithNestedConsumerSubscription(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string producer = """
            domain Producer
            uses sqlite

            public entity Run key(Id) {
              Id: Text
              Title: Text default("")
              Draft: stage {
                public action Publish { transition to Published }
              }
              Published: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses altstore
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              when run Published { assign flag to true }
            }
            """;
        var compiled = Compile(altStore: true, ("producer.poly", producer), ("consumer.poly", consumer));
        var probe = ProbeUsings + "using Producer;\nusing Consumer;\n" + ProbeSupport + """
            public static class Probe
            {
                private static string _directory = "";
                private static DbContextOptions<ProducerDbContext> _producerOptions = null!;
                private static DbContextOptions<ConsumerDbContext> _consumerOptions = null!;
                private static ISubscriptionOutboxChannel _channel = null!;

                private static void Cleanup()
                {
                    try
                    {
                        if (_directory.Length > 0)
                            Directory.Delete(_directory, recursive: true);
                    }
                    catch (IOException) { }
                }

                public static async Task<string> Setup()
                {
                    var directory = Path.Combine(Path.GetTempPath(), "poly_trace_outbox_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    _directory = directory;
                    try
                    {
                        var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "producer.sqlite")).Options;
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "consumer.sqlite")).Options;
                        _producerOptions = producerOptions;
                        _consumerOptions = consumerOptions;
                        using (var setup = new ProducerDbContext(producerOptions))
                            setup.Database.EnsureCreated();
                        using (var setup = new ConsumerDbContext(consumerOptions))
                            setup.Database.EnsureCreated();
                        using (var producerSeed = new ProducerDbContext(producerOptions))
                        using (var consumerSeed = new ConsumerDbContext(consumerOptions))
                        {
                            var run = Run.Create(id: "r1", title: "hello");
                            if (!run.IsSuccess) return "seed run: " + run.ErrorMessage;
                            producerSeed.Runs.Add(run.Value);
                            var tracker = Tracker.Create(id: "t1", runId: "r1", flag: false);
                            if (!tracker.IsSuccess) return "seed tracker: " + tracker.ErrorMessage;
                            consumerSeed.Trackers.Add(tracker.Value);
                            await producerSeed.SaveChangesAsync();
                            await consumerSeed.SaveChangesAsync();
                        }
                        var assembly = typeof(Run).Assembly;
                        var adapterType = assembly.GetTypes().Single(type =>
                            type.Namespace == "Poly.Generated.Host"
                            && type.Name.EndsWith("SubscriberAdapter", StringComparison.Ordinal));
                        var adapter = adapterType.GetConstructor(new[] {
                            typeof(DbContextOptions<ProducerDbContext>),
                            typeof(DbContextOptions<ConsumerDbContext>),
                        })!.Invoke(new object[] { producerOptions, consumerOptions });
                        _channel = (ISubscriptionOutboxChannel)adapter;
                        using (var db = new ProducerDbContext(producerOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapter);
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "r1");
                            if (!ProbeSupport.Succeeded(publish))
                                return "publish: " + ProbeSupport.FailureKind(publish) + " " + ProbeSupport.FailureMessage(publish);
                        }
                        using (var producerDb = new ProducerDbContext(producerOptions))
                        {
                            if (producerDb.Runs.Single(row => row.Id == "r1").CurrentStage.ToString() != "Published")
                                return "producer not published";
                            if (producerDb.SubscriptionOutbox.Count() != 1)
                                return "outbox row not appended";
                        }
                        using (var consumerDb = new ConsumerDbContext(consumerOptions))
                        {
                            if (consumerDb.Trackers.Single(row => row.Id == "t1").Flag)
                                return "consumer updated before drain";
                        }
                        return "ok";
                    }
                    catch (Exception ex)
                    {
                        Cleanup();
                        return "setup exception: " + ex.GetType().FullName + ": " + ex.Message;
                    }
                }

                public static async Task<string> Drain()
                {
                    try
                    {
                        if (_channel is null) return "setup was not run";
                        var deliveries = await _channel.DrainAsync();
                        if (deliveries.Count != 1 || !deliveries[0].Succeeded)
                            return "drain failed: count=" + deliveries.Count;
                        using (var consumerDb = new ConsumerDbContext(_consumerOptions))
                        {
                            if (!consumerDb.Trackers.Single(row => row.Id == "t1").Flag)
                                return "consumer not updated after drain";
                        }
                        return "ok";
                    }
                    catch (Exception ex)
                    {
                        return "drain exception: " + ex.GetType().FullName + ": " + ex.Message;
                    }
                    finally
                    {
                        Cleanup();
                    }
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var setup = await InvokeProbe(assembly, "Setup");
        await Assert.That(setup).IsEqualTo("ok").Because(setup);
        using var collector = new ActivityCollector();
        var drained = await InvokeProbe(assembly, "Drain");
        await Assert.That(drained).IsEqualTo("ok").Because(drained);
        var activities = collector.Activities;

        var drain = await Single(activities, "outbox.drain");
        await Assert.That(drain.Tags.ContainsKey("action")).IsTrue().Because(drain.Dump());
        var subscriptionId = drain.Tags["action"]!;
        await Assert.That(subscriptionId.StartsWith("sub:", StringComparison.Ordinal)).IsTrue().Because(drain.Dump());
        await AssertTags(drain,
            ("domain", "Producer"), ("entity", "Run"), ("action", subscriptionId), ("outcome", "success"));
        await Assert.That(drain.Status).IsNotEqualTo(ActivityStatusCode.Error).Because(drain.Dump());

        var subscriptions = activities.Where(activity =>
            activity.Name.StartsWith("subscription.Tracker.", StringComparison.Ordinal)).ToList();
        await Assert.That(subscriptions.Count).IsEqualTo(1).Because(DumpAll(activities));
        var subscription = subscriptions[0];
        await Assert.That(subscription.Name).IsEqualTo("subscription.Tracker." + subscriptionId)
            .Because(subscription.Dump());
        await AssertTags(subscription,
            ("domain", "Consumer"), ("entity", "Tracker"), ("action", subscriptionId), ("outcome", "success"));
        await Assert.That(subscription.Status).IsNotEqualTo(ActivityStatusCode.Error).Because(subscription.Dump());
        await Assert.That(subscription.ParentSpanId).IsEqualTo(drain.SpanId)
            .Because($"consumer subscription must nest under outbox.drain. {DumpAll(activities)}");
        await Assert.That(subscription.TraceId).IsEqualTo(drain.TraceId)
            .Because($"consumer subscription must share the outbox drain trace. {DumpAll(activities)}");
    }
    private const string CancelSecret = "S3CRET_CANCEL_VALUE_3d4";
    private const string ExceptionSecret = "S3CRET_EXCEPTION_VALUE_8b6";

    [Test]
    [Timeout(600_000)]
    public async Task ActionCancellation_EmitsCanceledOutcomeWithoutErrorStatusAndTypeOnlyEvent(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string shop = """
            domain Shop
            uses sqlite

            public entity Item key(Id) {
              Id: Text
              Name: Text default("")
              Rename: action (name: Text) { assign Name to name }
            }
            """;
        var compiled = Compile(("shop.poly", shop));
        var probe = ProbeUsings + "using Shop;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = Path.Combine(Path.GetTempPath(), "poly_trace_cancel_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    try
                    {
                        var options = new DbContextOptionsBuilder<ShopDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "shop.sqlite")).Options;
                        using (var setup = new ShopDbContext(options))
                            setup.Database.EnsureCreated();
                        using (var seed = new ShopDbContext(options))
                        {
                            var created = Item.Create(id: "i1");
                            if (!created.IsSuccess) return "seed item: " + created.ErrorMessage;
                            seed.Items.Add(created.Value);
                            await seed.SaveChangesAsync();
                        }
                        using (var db = new ShopDbContext(options))
                        {
                            try
                            {
                                await new ItemActions(db).RenameAsync("i1", "S3CRET_CANCEL_VALUE_3d4",
                                    new CancellationToken(canceled: true));
                                return "rename should have been canceled";
                            }
                            catch (OperationCanceledException)
                            {
                            }
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { Directory.Delete(directory, recursive: true); }
                        catch (IOException) { }
                    }
                }
            }
            """;
        using var collector = new ActivityCollector();
        var result = await RunProbe(compiled, probe);
        await Assert.That(result).IsEqualTo("ok").Because(result);
        var activities = collector.Activities;

        var action = await Single(activities, "Item.Rename");
        await AssertTags(action,
            ("domain", "Shop"), ("entity", "Item"), ("action", "Rename"), ("outcome", "canceled"));
        await Assert.That(action.Status).IsNotEqualTo(ActivityStatusCode.Error).Because(action.Dump());
        await Assert.That(action.StatusDescription).IsNull().Because(action.Dump());
        var exceptionEvent = action.Events.SingleOrDefault(item => item.Name == "exception");
        await Assert.That(exceptionEvent).IsNotNull().Because(action.Dump());
        var eventTags = exceptionEvent!.Tags.ToList();
        await Assert.That(eventTags.Count).IsEqualTo(1).Because(action.Dump());
        await Assert.That(eventTags[0].Key).IsEqualTo("exception.type").Because(action.Dump());
        await Assert.That(eventTags[0].Value).Contains("CanceledException").Because(action.Dump());
        foreach (var captured in activities)
            await AssertNoSecret(captured, CancelSecret);
    }

    [Test]
    [Timeout(600_000)]
    public async Task ActionUnexpectedException_EmitsExceptionOutcomeWithErrorStatusAndTypeOnlyEvent(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string shop = """
            domain Shop
            uses sqlite

            public entity Item key(Id) {
              Id: Text
              Name: Text default("")
              Rename: action (name: Text) { assign Name to name }
            }
            """;
        var compiled = Compile(("shop.poly", shop));
        var probe = ProbeUsings + "using Shop;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = Path.Combine(Path.GetTempPath(), "poly_trace_exception_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    try
                    {
                        var options = new DbContextOptionsBuilder<ShopDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "shop.sqlite")).Options;
                        using (var setup = new ShopDbContext(options))
                            setup.Database.EnsureCreated();
                        using (var seed = new ShopDbContext(options))
                        {
                            var created = Item.Create(id: "i1");
                            if (!created.IsSuccess) return "seed item: " + created.ErrorMessage;
                            seed.Items.Add(created.Value);
                            await seed.SaveChangesAsync();
                        }
                        var disposed = new ShopDbContext(options);
                        disposed.Dispose();
                        try
                        {
                            await new ItemActions(disposed).RenameAsync("i1", "S3CRET_EXCEPTION_VALUE_8b6");
                            return "rename should have thrown";
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                        return "ok";
                    }
                    finally
                    {
                        try { Directory.Delete(directory, recursive: true); }
                        catch (IOException) { }
                    }
                }
            }
            """;
        using var collector = new ActivityCollector();
        var result = await RunProbe(compiled, probe);
        await Assert.That(result).IsEqualTo("ok").Because(result);
        var activities = collector.Activities;

        var action = await Single(activities, "Item.Rename");
        await AssertTags(action,
            ("domain", "Shop"), ("entity", "Item"), ("action", "Rename"), ("outcome", "exception"));
        await Assert.That(action.Status).IsEqualTo(ActivityStatusCode.Error).Because(action.Dump());
        await Assert.That(action.StatusDescription).IsEqualTo(typeof(ObjectDisposedException).FullName)
            .Because(action.Dump());
        var exceptionEvent = action.Events.SingleOrDefault(item => item.Name == "exception");
        await Assert.That(exceptionEvent).IsNotNull().Because(action.Dump());
        var eventTags = exceptionEvent!.Tags.ToList();
        await Assert.That(eventTags.Count).IsEqualTo(1).Because(action.Dump());
        await Assert.That(eventTags[0].Key).IsEqualTo("exception.type").Because(action.Dump());
        await Assert.That(eventTags[0].Value).IsEqualTo(typeof(ObjectDisposedException).FullName)
            .Because(action.Dump());
        foreach (var captured in activities)
            await AssertNoSecret(captured, ExceptionSecret);
    }

    [Test]
    [Timeout(600_000)]
    public async Task BoundaryOutboxDrain_FailedDelivery_EmitsFailureOutcomeAndErrorStatus(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string producer = """
            domain Producer
            uses sqlite

            public entity Run key(Id) {
              Id: Text
              Title: Text default("")
              Draft: stage {
                public action Publish { transition to Published }
              }
              Published: stage { }
            }
            """;
        const string consumer = """
            domain Consumer
            uses altstore
            uses producer

            Tracker: entity key(Id) {
              Id: Text
              run: Run optional
              flag: Boolean default(false)
              Never: policy { not flag }
              Blow: action require Never { }
              when run Published {
                assign flag to true
                invoke Blow
              }
            }
            """;
        var compiled = Compile(altStore: true, ("producer.poly", producer), ("consumer.poly", consumer));
        var probe = ProbeUsings + "using Producer;\nusing Consumer;\n" + ProbeSupport + """
            public static class Probe
            {
                private static string _directory = "";
                private static DbContextOptions<ProducerDbContext> _producerOptions = null!;
                private static DbContextOptions<ConsumerDbContext> _consumerOptions = null!;
                private static ISubscriptionOutboxChannel _channel = null!;

                private static void Cleanup()
                {
                    try
                    {
                        if (_directory.Length > 0)
                            Directory.Delete(_directory, recursive: true);
                    }
                    catch (IOException) { }
                }

                public static async Task<string> Setup()
                {
                    var directory = Path.Combine(Path.GetTempPath(), "poly_trace_drain_fail_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    _directory = directory;
                    try
                    {
                        var producerOptions = new DbContextOptionsBuilder<ProducerDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "producer.sqlite")).Options;
                        var consumerOptions = new DbContextOptionsBuilder<ConsumerDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "consumer.sqlite")).Options;
                        _producerOptions = producerOptions;
                        _consumerOptions = consumerOptions;
                        using (var setup = new ProducerDbContext(producerOptions))
                            setup.Database.EnsureCreated();
                        using (var setup = new ConsumerDbContext(consumerOptions))
                            setup.Database.EnsureCreated();
                        using (var producerSeed = new ProducerDbContext(producerOptions))
                        using (var consumerSeed = new ConsumerDbContext(consumerOptions))
                        {
                            var run = Run.Create(id: "r1", title: "hello");
                            if (!run.IsSuccess) return "seed run: " + run.ErrorMessage;
                            producerSeed.Runs.Add(run.Value);
                            var tracker = Tracker.Create(id: "t1", runId: "r1", flag: false);
                            if (!tracker.IsSuccess) return "seed tracker: " + tracker.ErrorMessage;
                            consumerSeed.Trackers.Add(tracker.Value);
                            await producerSeed.SaveChangesAsync();
                            await consumerSeed.SaveChangesAsync();
                        }
                        var assembly = typeof(Run).Assembly;
                        var adapterType = assembly.GetTypes().Single(type =>
                            type.Namespace == "Poly.Generated.Host"
                            && type.Name.EndsWith("SubscriberAdapter", StringComparison.Ordinal));
                        var adapter = adapterType.GetConstructor(new[] {
                            typeof(DbContextOptions<ProducerDbContext>),
                            typeof(DbContextOptions<ConsumerDbContext>),
                        })!.Invoke(new object[] { producerOptions, consumerOptions });
                        _channel = (ISubscriptionOutboxChannel)adapter;
                        using (var db = new ProducerDbContext(producerOptions))
                        {
                            var actions = ProbeSupport.Construct(typeof(RunActions), db, adapter);
                            var publish = await ProbeSupport.InvokeTaskAsync(actions, "PublishAsync", "r1");
                            if (!ProbeSupport.Succeeded(publish))
                                return "publish: " + ProbeSupport.FailureKind(publish) + " " + ProbeSupport.FailureMessage(publish);
                        }
                        return "ok";
                    }
                    catch (Exception ex)
                    {
                        Cleanup();
                        return "setup exception: " + ex.GetType().FullName + ": " + ex.Message;
                    }
                }

                public static async Task<string> Drain()
                {
                    try
                    {
                        if (_channel is null) return "setup was not run";
                        var deliveries = await _channel.DrainAsync();
                        if (deliveries.Count != 1)
                            return "drain count=" + deliveries.Count;
                        if (deliveries[0].Succeeded)
                            return "drain unexpectedly succeeded";
                        return "ok";
                    }
                    catch (Exception ex)
                    {
                        return "drain exception: " + ex.GetType().FullName + ": " + ex.Message;
                    }
                    finally
                    {
                        Cleanup();
                    }
                }
            }
            """;
        var (assembly, _) = CompileWorkspaceAssembly(compiled, probe);
        var setup = await InvokeProbe(assembly, "Setup");
        await Assert.That(setup).IsEqualTo("ok").Because(setup);
        using var collector = new ActivityCollector();
        var drained = await InvokeProbe(assembly, "Drain");
        await Assert.That(drained).IsEqualTo("ok").Because(drained);
        var activities = collector.Activities;

        var drain = await Single(activities, "outbox.drain");
        await AssertTags(drain,
            ("domain", "Producer"), ("entity", "Run"), ("outcome", "Policy"));
        await Assert.That(drain.Status).IsEqualTo(ActivityStatusCode.Error).Because(drain.Dump());
        await Assert.That(drain.StatusDescription).IsEqualTo("Policy").Because(drain.Dump());

        var subscriptions = activities.Where(activity =>
            activity.Name.StartsWith("subscription.Tracker.", StringComparison.Ordinal)).ToList();
        await Assert.That(subscriptions.Count).IsEqualTo(1).Because(DumpAll(activities));
        var subscription = subscriptions[0];
        await AssertTags(subscription,
            ("domain", "Consumer"), ("entity", "Tracker"), ("outcome", "Policy"));
        await Assert.That(subscription.Status).IsEqualTo(ActivityStatusCode.Error).Because(subscription.Dump());
        await Assert.That(subscription.ParentSpanId).IsEqualTo(drain.SpanId)
            .Because($"failed consumer subscription must nest under outbox.drain. {DumpAll(activities)}");
    }

    [Test]
    [Timeout(600_000)]
    public async Task AmbientParent_ActionAndCommitNestUnderRequestSpan(CancellationToken cancellationToken) {
        _ = cancellationToken;
        const string shop = """
            domain Shop
            uses sqlite

            public entity Item key(Id) {
              Id: Text
              Name: Text default("")
              Rename: action (name: Text) { assign Name to name }
            }
            """;
        var compiled = Compile(("shop.poly", shop));
        var probe = ProbeUsings + "using Shop;\n" + ProbeSupport + """
            public static class Probe
            {
                public static async Task<string> Execute()
                {
                    var directory = Path.Combine(Path.GetTempPath(), "poly_trace_parent_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(directory);
                    try
                    {
                        var options = new DbContextOptionsBuilder<ShopDbContext>()
                            .UseSqlite("Data Source=" + Path.Combine(directory, "shop.sqlite")).Options;
                        using (var setup = new ShopDbContext(options))
                            setup.Database.EnsureCreated();
                        using (var seed = new ShopDbContext(options))
                        {
                            var created = Item.Create(id: "i1");
                            if (!created.IsSuccess) return "seed item: " + created.ErrorMessage;
                            seed.Items.Add(created.Value);
                            await seed.SaveChangesAsync();
                        }
                        var outer = new Activity("request");
                        outer.Start();
                        try
                        {
                            using (var db = new ShopDbContext(options))
                            {
                                var rename = await new ItemActions(db).RenameAsync("i1", "S3CRET_USER_VALUE_7f3a");
                                if (!rename.IsSuccess) return "rename: " + rename.ErrorMessage;
                            }
                            return outer.SpanId.ToString() + "|" + outer.TraceId.ToString();
                        }
                        finally
                        {
                            outer.Stop();
                        }
                    }
                    finally
                    {
                        try { Directory.Delete(directory, recursive: true); }
                        catch (IOException) { }
                    }
                }
            }
            """;
        using var collector = new ActivityCollector();
        var result = await RunProbe(compiled, probe);
        var ids = result.Split('|');
        await Assert.That(ids.Length).IsEqualTo(2).Because(result);
        var activities = collector.Activities;

        var action = await Single(activities, "Item.Rename");
        await AssertTags(action,
            ("domain", "Shop"), ("entity", "Item"), ("action", "Rename"), ("outcome", "success"));
        await Assert.That(action.ParentSpanId).IsEqualTo(ids[0])
            .Because($"action must nest under the ambient request span. {DumpAll(activities)}");
        await Assert.That(action.TraceId).IsEqualTo(ids[1])
            .Because($"action must share the ambient request trace. {DumpAll(activities)}");

        var commit = await Single(activities, "commit.Item");
        await Assert.That(commit.ParentSpanId).IsEqualTo(action.SpanId)
            .Because($"commit must nest under the action. {DumpAll(activities)}");
        await Assert.That(commit.TraceId).IsEqualTo(ids[1])
            .Because($"commit must share the ambient request trace. {DumpAll(activities)}");

        await AssertNoSecret(action, ActionSecret);
        await AssertNoSecret(commit, ActionSecret);
    }

}