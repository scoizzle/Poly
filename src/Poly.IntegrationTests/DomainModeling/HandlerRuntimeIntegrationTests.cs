using System.Reflection;

using Poly.Compilation;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Wave 8 Slice 1 proof at the generated SQLite boundary: per-aggregate handlers load exactly the graph
/// their policies/guards/effects read (A1/A2/A3), append-only child inserts do not bump the root (A5),
/// generated runtime/entities contain no ActionScope or process-wide markers (A6/A7), and DbContext
/// storage-port existence checks query the DbSet without a ChangeTracker scan (A8).
/// </summary>
public sealed class HandlerRuntimeIntegrationTests {
    private const string Fixture = """
        domain Simpler
        uses sqlite

        Precondition: entity {
          blocked: Boolean default(false)
          profile: Profile
        }
        Profile: entity key(Id) {
          Id: Text unique prefixed("prof_")
          status: Text default("new")
          preconditions: many Precondition
          Ready: policy { none preconditions where blocked == true }
          AddPrecondition: action (blockedFlag: Boolean) {
            create in preconditions { blocked: blockedFlag }
          }
          Evaluate: action {
            if (Ready) { assign status to "ready" } else { assign status to "blocked" }
          }
        }

        Contradiction: entity {
          open: Boolean default(false)
          document: Document
        }
        Document: entity key(Id) {
          Id: Text unique prefixed("doc_")
          contradictions: many Contradiction
          AddContradiction: action (openFlag: Boolean) {
            create in contradictions { open: openFlag }
          }
          ProduceAllowed: policy { none contradictions where open == true }
        }

        Entitlement: entity {
          Closed: Boolean default(false)
          Active: policy { not Closed }
        }
        PeriodWindow: entity key(Id) {
          Id: Text unique prefixed("pw_")
          entitlement: Entitlement
          recorded: Boolean default(false)
          RecordInWindow: action require entitlement Active { assign recorded to true }
        }

        AuditLog: entity key(Id) {
          Id: Text unique prefixed("log_")
          entries: many AuditEntry
          Record: action (message: Text) { create in entries { Message: message } }
        }
        AuditEntry: entity {
          Message: Text
        }
        """;

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Sources = new(() => {
        var result = new PolyCompiler(ProductCatalog.Catalog,
                new SessionOptions(ProductCatalog.Catalog, ProductCatalog.ImplicitIds))
            .Compile(Fixture, "Simpler.poly");
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join("; ", result.Diagnostics.Where(d => d.IsError).Select(d => d.Message)));
        return result.Files.ToDictionary(file => file.FileName, file => file.Source, StringComparer.Ordinal);
    });

    private static object NewHandler(EfModel model, object db, string name) {
        var type = model.Assembly.GetTypes().Single(t => t.Name == name);
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [db], null)!;
    }

    private static async Task<object> InvokeHandler(object handler, string methodName, params object?[] args) {
        var method = handler.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            ?? throw new InvalidOperationException($"No handler method {methodName}.");
        var parameters = method.GetParameters();
        var call = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++) {
            if (i < args.Length)
                call[i] = args[i];
            else if (parameters[i].HasDefaultValue)
                call[i] = parameters[i].DefaultValue;
            else if (parameters[i].ParameterType == typeof(CancellationToken))
                call[i] = CancellationToken.None;
            else
                throw new InvalidOperationException($"Missing argument {parameters[i].Name} for {methodName}.");
        }
        var task = (Task)method.Invoke(handler, call)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static bool Succeeded(object? result) =>
        result is not null && (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static string? Text(object entity, string property) =>
        GeneratedEntity.Property(entity, property) as string;

    private static bool Flag(object entity, string property) =>
        (bool)GeneratedEntity.Property(entity, property)!;

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private static string MethodSource(string source, string signature, string nextSignature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        if (start < 0 || end < 0)
            throw new InvalidOperationException($"Could not locate {signature}..{nextSignature}.");
        return source[start..end];
    }

    [Test]
    public async Task A1_ActionReadingPolicyInIfEffect_HandlerLoadsCollectionOnReload() {
        using var model = EfModel.Create(Fixture, "SimplerA1").EnsureSchema();
        var profile = GeneratedEntity.Create(model, "Profile");
        var id = Text(profile, "Id")!;
        model.Db.Add(profile);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ProfileActions");
            var added = await InvokeHandler(actions, "AddPreconditionAsync", id, true);
            await Assert.That(Succeeded(added)).IsTrue();
            await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Preconditions WHERE blocked = 1")).IsEqualTo("1");
        }

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "ProfileActions");
            var evaluated = await InvokeHandler(actions, "EvaluateAsync", id);
            await Assert.That(Succeeded(evaluated)).IsTrue();
        }

        using var verify = model.NewContext();
        var reloaded = GeneratedEntity.Find(model, verify, "Profile", 1);
        await Assert.That(Text(reloaded, "status")).IsEqualTo("blocked");
        await Assert.That(Sources.Value["SimplerHandlers.cs"]).Contains(
            ".Include(x => x.Preconditions).SingleOrDefaultAsync(x => x.Id == id");
    }

    [Test]
    public async Task A2_PublicPolicyQuery_LoadsCollectionAndAnswersAfterReload() {
        using var model = EfModel.Create(Fixture, "SimplerA2").EnsureSchema();
        var dirty = GeneratedEntity.Create(model, "Document");
        var clean = GeneratedEntity.Create(model, "Document");
        var dirtyId = Text(dirty, "Id")!;
        var cleanId = Text(clean, "Id")!;
        model.Db.AddRange(dirty, clean);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "DocumentActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddContradictionAsync", dirtyId, true))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddContradictionAsync", cleanId, false))).IsTrue();
        }

        using (var context = model.NewContext()) {
            var queries = NewHandler(model, context, "DocumentQueries");
            var dirtyAllowed = (bool)(await InvokeHandler(queries, "ProduceAllowedAsync", dirtyId))!;
            var cleanAllowed = (bool)(await InvokeHandler(queries, "ProduceAllowedAsync", cleanId))!;
            await Assert.That(dirtyAllowed).IsFalse();
            await Assert.That(cleanAllowed).IsTrue();
        }
        var handlers = Sources.Value["SimplerHandlers.cs"];
        var query = MethodSource(handlers, "ProduceAllowedAsync(string id", "\n    }\n}");
        await Assert.That(query).Contains(".Include(x => x.Contradictions)");
    }

    [Test]
    public async Task A3_ReferenceNavigationGuard_HandlerIncludesNavAndActionSucceeds() {
        using var model = EfModel.Create(Fixture, "SimplerA3").EnsureSchema();
        var entitlement = GeneratedEntity.Create(model, "Entitlement");
        var window = GeneratedEntity.Create(model, "PeriodWindow", ("entitlement", entitlement));
        var id = Text(window, "Id")!;
        model.Db.AddRange(entitlement, window);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "PeriodWindowActions");
            var result = await InvokeHandler(actions, "RecordInWindowAsync", id);
            await Assert.That(Succeeded(result)).IsTrue();
        }
        using var verify = model.NewContext();
        var reloaded = GeneratedEntity.Find(model, verify, "PeriodWindow", 1);
        await Assert.That(Flag(reloaded, "recorded")).IsTrue();
        await Assert.That(Sources.Value["SimplerHandlers.cs"]).Contains(
            ".Include(x => x.Entitlement).SingleOrDefaultAsync(x => x.Id == id");
    }

    [Test]
    public async Task A5_AppendOnlyHandler_InsertsChildWithZeroParentUpdates() {
        using var model = EfModel.Create(Fixture, "SimplerA5").EnsureSchema();
        var log = GeneratedEntity.Create(model, "AuditLog");
        var id = Text(log, "Id")!;
        model.Db.Add(log);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "AuditLogActions");
            var result = await InvokeHandler(actions, "RecordAsync", id, "hello");
            await Assert.That(Succeeded(result)).IsTrue();
        }

        await Assert.That(Scalar(model, "SELECT Version FROM AuditLogs")).IsEqualTo("0");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM AuditEntries")).IsEqualTo("1");
        var handlers = Sources.Value["SimplerHandlers.cs"];
        var record = MethodSource(handlers, "RecordAsync(string id, string message", "\n    }\n}");
        await Assert.That(record).DoesNotContain("BumpVersions");
        await Assert.That(record).DoesNotContain(".Include(x => x.Entries)");
        await Assert.That(record.Split("SaveChangesAsync(").Length - 1).IsEqualTo(1);
    }

    [Test]
    public async Task A5_ConcurrentAppendOnlyHandlers_BothSaveWithoutParentUpdate() {
        using var model = EfModel.Create(Fixture, "SimplerA5Concurrent").EnsureSchema();
        var log = GeneratedEntity.Create(model, "AuditLog");
        var id = Text(log, "Id")!;
        model.Db.Add(log);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var first = model.NewContext();
        using var second = model.NewContext();
        var firstResult = await InvokeHandler(NewHandler(model, first, "AuditLogActions"), "RecordAsync", id, "one");
        var secondResult = await InvokeHandler(NewHandler(model, second, "AuditLogActions"), "RecordAsync", id, "two");
        await Assert.That(Succeeded(firstResult)).IsTrue();
        await Assert.That(Succeeded(secondResult)).IsTrue();
        await Assert.That(Scalar(model, "SELECT Version FROM AuditLogs")).IsEqualTo("0");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM AuditEntries")).IsEqualTo("2");
    }

    [Test]
    public async Task A6_A7_GeneratedSources_HaveNoActionScopeSnapshotsOrProcessWideMarkers() {
        var all = string.Join("\n", Sources.Value.Values);
        foreach (var forbidden in new[] {
            "ActionScope", "IActionScoped", "ConditionalWeakTable", "RequiredCollection", "PendingTouched",
            "FrameState", "__Snapshot", "__Restore", "SnapshotState", "Savepoint", "__CreateWithState",
        })
            await Assert.That(all).DoesNotContain(forbidden);

        var context = Sources.Value["SimplerDbContext.cs"];
        await Assert.That(context).DoesNotContain("_reservedKeys");
        await Assert.That(context).DoesNotContain("AutoInclude");
        await Assert.That(context).DoesNotContain("OnConfiguring");
        var entities = Sources.Value["AuditLog.cs"];
        await Assert.That(entities).DoesNotContain("ActionScope");
        await Assert.That(entities).DoesNotContain("__Snapshot");
    }

    [Test]
    public async Task A8_StoragePortExists_UsesDbSetAnyWithoutChangeTrackerScan() {
        using var model = EfModel.Create(Fixture, "SimplerA8").EnsureSchema();
        var profile = GeneratedEntity.Create(model, "Profile");
        var id = Text(profile, "Id")!;
        model.Db.Add(profile);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var exists = model.Db.GetType().GetMethod("Exists")!;
        await Assert.That((bool)exists.Invoke(model.Db, ["Simpler.Profile", "Id", id])!).IsTrue();
        await Assert.That((bool)exists.Invoke(model.Db, ["Simpler.Profile", "Id", "prof_missing"])!).IsFalse();

        var context = Sources.Value["SimplerDbContext.cs"];
        var method = MethodSource(context, "public bool Exists(", "public bool TryReserve(");
        await Assert.That(method).Contains("this.Profiles.Any(e => e.Id == value)");
        await Assert.That(method).DoesNotContain("ChangeTracker");
        await Assert.That(method).DoesNotContain(".Entries(");
        await Assert.That(method).DoesNotContain("_reservedKeys");
        await Assert.That(Sources.Value["AuditEntry.cs"]).DoesNotContain("ActionScope");
    }
}
