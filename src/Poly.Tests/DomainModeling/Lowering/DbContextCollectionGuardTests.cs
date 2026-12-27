using System.Reflection;

using Microsoft.EntityFrameworkCore;

using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Plain POCO policies read the graph explicitly loaded by the generated per-aggregate actions/queries:
/// no global AutoInclude, no save-time fail-closed collection markers. A handler includes every
/// collection its guard/policy reads before evaluating.
/// </summary>
public class DbContextCollectionGuardTests {
    private const string Fixture = """
        domain Platform
        uses sqlite

        Meter: enum { Documents, Writes }
        Tenant: entity {
          Code: Text unique
          entitlements: many Entitlement
          GrantEntitlement: action (meter: Meter, limit: Number) require none entitlements where Meter is meter {
            create in entitlements { Meter: meter  Limit: limit }
          }
        }
        Entitlement: entity {
          Meter: Meter
          Limit: Number
        }

        OpKind: enum { Create, Append }
        Envelope: entity {
          Code: Text unique
          ops: many Op
          Append: action (kind: OpKind) require count ops == 0 {
            create in ops { Kind: kind }
          }
        }
        Op: entity {
          Kind: OpKind
        }

        Document: entity {
          Name: Text
          Unreadable: Boolean default(false)
        }
        Shard: entity {
          Code: Text unique
          documents: many Document
          ExportedTo: Text optional
          ClearToExport: policy { count documents where Unreadable is true == 0 }
          AddDocument: action (name: Text, unreadable: Boolean) {
            create in documents { Name: name  Unreadable: unreadable }
          }
          ExportTenant: action (target: Text) require ClearToExport {
            assign ExportedTo to target
          }
        }
        """;

    private const string SelfCycleFixture = """
        domain Tree
        uses sqlite

        Folder: entity {
          Code: Text unique
          Archived: Boolean default(false)
          children: many Folder
          AddChild: action (code: Text) { create in children { Code: code } }
          Rename: action (code: Text) { assign Code to code }
          Archive: action require count children == 0 { assign Archived to true }
        }
        """;

    private static object EnumValue(EfModel model, string typeName, string member) =>
        Enum.Parse(model.Assembly.GetTypes().Single(t => t.Name == typeName), member);

    private static bool Succeeded(object? result) =>
        result is not null && (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static object NewHandler(EfModel model, DbContext db, string name) {
        var type = model.Assembly.GetTypes().Single(t => t.Name == name);
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [db], null)!;
    }

    private static async Task<object?> InvokeHandler(object handler, string methodName, params object?[] args) {
        var method = handler.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            ?? throw new InvalidOperationException($"No method {methodName}.");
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
                call[i] = null;
        }
        var task = (Task)method.Invoke(handler, call)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }

    [Test]
    public async Task PlainQuery_HasNoAutoInclude_AndHandlerLoadsGuardCollection() {
        using var model = EfModel.Create(Fixture, "PlatformNoAutoInclude").EnsureSchema();
        await Assert.That(model.Entity("Tenant").FindNavigation("Entitlements")!.IsEagerLoaded).IsFalse();
        await Assert.That(model.Entity("Envelope").FindNavigation("Ops")!.IsEagerLoaded).IsFalse();
        var contextSource = model.Assembly.GetTypes()
            .Where(t => typeof(DbContext).IsAssignableFrom(t))
            .Select(t => t.Name)
            .ToList();
        await Assert.That(contextSource).IsNotEmpty();

        var tenant = GeneratedEntity.Create(model, "Tenant", ("Code", "t1"));
        model.Db.Add(tenant);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var documents = EnumValue(model, "Meter", "Documents");
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TenantActions");
            var first = await InvokeHandler(actions, "GrantEntitlementAsync", "t1", documents, 10L);
            await Assert.That(Succeeded(first)).IsTrue();
            var duplicate = await InvokeHandler(actions, "GrantEntitlementAsync", "t1", documents, 999L);
            await Assert.That(Succeeded(duplicate)).IsFalse()
                .Because("the handler includes the guarded collection before evaluating the policy");
        }
        using (var plain = model.NewContext()) {
            var reloaded = GeneratedEntity.Find(model, plain, "Tenant", 1);
            await Assert.That(GeneratedEntity.Property(reloaded, "Entitlements") is System.Collections.ICollection c ? c.Count : -1)
                .IsEqualTo(0);
        }
        using var verify = model.NewContext();
        var loaded = GeneratedEntity.LoadWithInclude(model, verify, "Tenant", "Entitlements");
        await Assert.That(GeneratedEntity.Property(loaded, "Entitlements") is System.Collections.ICollection c2 ? c2.Count : -1)
            .IsEqualTo(1);
    }

    [Test]
    public async Task EnvelopeAppend_HandlerIncludesExistingOperations_AndRefusesSecond() {
        using var model = EfModel.Create(Fixture, "PlatformEnvelope").EnsureSchema();
        using (var seed = model.NewContext()) {
            var envelope = GeneratedEntity.Create(model, "Envelope", ("Code", "e1"));
            seed.Add(envelope);
            seed.SaveChanges();
        }

        using var context = model.NewContext();
        var actions = NewHandler(model, context, "EnvelopeActions");
        var create = EnumValue(model, "OpKind", "Create");
        var append = EnumValue(model, "OpKind", "Append");
        var first = await InvokeHandler(actions, "AppendAsync", "e1", create);
        await Assert.That(Succeeded(first)).IsTrue();
        var second = await InvokeHandler(actions, "AppendAsync", "e1", append);
        await Assert.That(Succeeded(second)).IsFalse()
            .Because("the existing Create op is included before the count guard");
    }

    [Test]
    public async Task SelfReferentialArchive_HandlerExplicitlyLoadsChildren_AndRefusesWithChild() {
        using var model = EfModel.Create(SelfCycleFixture, "TreeCycle").EnsureSchema();
        using (var seed = model.NewContext()) {
            var root = GeneratedEntity.Create(model, "Folder", ("Code", "root"));
            seed.Add(root);
            seed.SaveChanges();
            GeneratedEntity.Invoke(model, root, "AddChild", ("code", "child"));
            seed.SaveChanges();
        }

        using var context = model.NewContext();
        var actions = NewHandler(model, context, "FolderActions");
        var result = await InvokeHandler(actions, "ArchiveAsync", "root");
        await Assert.That(Succeeded(result)).IsFalse()
            .Because("the handler explicitly loads the cyclic collection that no AutoInclude can load");

        using var verify = model.NewContext();
        var reloaded = GeneratedEntity.Find(model, verify, "Folder", 1);
        await Assert.That((bool)GeneratedEntity.Property(reloaded, "Archived")!).IsFalse();
    }

    [Test]
    public async Task SelfReferentialRename_HandlerWithoutCollectionGuard_StillWorks() {
        using var model = EfModel.Create(SelfCycleFixture, "TreeRename").EnsureSchema();
        using (var seed = model.NewContext()) {
            var root = GeneratedEntity.Create(model, "Folder", ("Code", "leaf"));
            seed.Add(root);
            seed.SaveChanges();
        }

        using var context = model.NewContext();
        var actions = NewHandler(model, context, "FolderActions");
        var result = await InvokeHandler(actions, "RenameAsync", "leaf", "renamed");
        await Assert.That(Succeeded(result)).IsTrue();

        using var verify = model.NewContext();
        var reloaded = GeneratedEntity.Find(model, verify, "Folder", 1);
        await Assert.That((string)GeneratedEntity.Property(reloaded, "Code")!).IsEqualTo("renamed");
    }

    [Test]
    public async Task ShardExport_HandlerIncludesDocuments_RefusesUnreadable_AndAllowsClean() {
        using var model = EfModel.Create(Fixture, "PlatformShard").EnsureSchema();
        using (var seed = model.NewContext()) {
            var shard = GeneratedEntity.Create(model, "Shard", ("Code", "s1"));
            seed.Add(shard);
            seed.SaveChanges();
            GeneratedEntity.Invoke(model, shard, "AddDocument", ("name", "d1"), ("unreadable", true));
            seed.SaveChanges();
        }

        using var context = model.NewContext();
        var actions = NewHandler(model, context, "ShardActions");
        var refused = await InvokeHandler(actions, "ExportTenantAsync", "s1", "archive");
        await Assert.That(Succeeded(refused)).IsFalse()
            .Because("the handler loads Documents before evaluating ClearToExport");

        using (var clean = model.NewContext()) {
            var shard = GeneratedEntity.Create(model, "Shard", ("Code", "s2"));
            clean.Add(shard);
            clean.SaveChanges();
            GeneratedEntity.Invoke(model, shard, "AddDocument", ("name", "d1"), ("unreadable", false));
            clean.SaveChanges();
        }
        using (var allow = model.NewContext()) {
            var allowActions = NewHandler(model, allow, "ShardActions");
            var allowed = await InvokeHandler(allowActions, "ExportTenantAsync", "s2", "archive");
            await Assert.That(Succeeded(allowed)).IsTrue();
        }
    }
}
