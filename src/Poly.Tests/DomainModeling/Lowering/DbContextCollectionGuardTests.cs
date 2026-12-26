using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// #1580: collection guards and invariants read the in-memory collection navigation. EF leaves an unloaded
/// collection empty, so a plain query without Include made `none`/`count` guards pass vacuously. The generated
/// model auto-includes every collection navigation a policy or action names, so the guard sees the stored rows.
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

    private static object EnumValue(EfModel model, string typeName, string member) =>
        Enum.Parse(model.Assembly.GetTypes().Single(t => t.Name == typeName), member);

    private static bool Succeeded(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    [Test]
    public async Task GuardCollection_PlainQuery_LoadsAutoIncludedCollection_AndRefusesDuplicate() {
        using var model = EfModel.Create(Fixture, "PlatformTenant").EnsureSchema();
        var tenant = GeneratedEntity.Create(model, "Tenant", ("Code", "t1"));
        model.Db.Add(tenant);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var documents = EnumValue(model, "Meter", "Documents");
        using (var seed = model.NewContext()) {
            var loaded = GeneratedEntity.LoadWithInclude(model, seed, "Tenant", "Entitlements");
            GeneratedEntity.Invoke(model, loaded, "GrantEntitlement", ("meter", documents), ("limit", 10L));
            await seed.SaveChangesAsync();
        }

        await Assert.That(model.Entity("Tenant").FindNavigation("Entitlements")!.IsEagerLoaded).IsTrue();

        using var plain = model.NewContext();
        var plainTenant = GeneratedEntity.LoadSingle(model, plain, "Tenant");
        var duplicate = GeneratedEntity.InvokeResult(model, plainTenant, "GrantEntitlement",
            ("meter", documents), ("limit", 999L));
        await Assert.That(Succeeded(duplicate)).IsFalse()
            .Because("the stored Documents entitlement was auto-included, so none-where refuses");
        await Assert.That(((System.Collections.ICollection)GeneratedEntity.Property(plainTenant, "Entitlements")!).Count)
            .IsEqualTo(1);
    }

    [Test]
    public async Task EmptyGuardCollection_PlainQuery_AllowsTheFirstChildAdd() {
        using var model = EfModel.Create(Fixture, "PlatformTenantEmpty").EnsureSchema();
        var tenant = GeneratedEntity.Create(model, "Tenant", ("Code", "t2"));
        model.Db.Add(tenant);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var plain = model.NewContext();
        var plainTenant = GeneratedEntity.LoadSingle(model, plain, "Tenant");
        GeneratedEntity.Invoke(model, plainTenant, "GrantEntitlement",
            ("meter", EnumValue(model, "Meter", "Documents")), ("limit", 10L));
        await plain.SaveChangesAsync();
        await Assert.That(GeneratedEntity.Property(plainTenant, "Entitlements") is System.Collections.ICollection c
            ? c.Count : -1).IsEqualTo(1);
    }

    [Test]
    public async Task EnvelopeAppend_PlainQuery_SeesExistingOperation_AndRefusesSecondFirstAppend() {
        using var model = EfModel.Create(Fixture, "PlatformEnvelope").EnsureSchema();
        using (var seed = model.NewContext()) {
            var envelope = GeneratedEntity.Create(model, "Envelope", ("Code", "e1"));
            seed.Add(envelope);
            GeneratedEntity.Invoke(model, envelope, "Append", ("kind", EnumValue(model, "OpKind", "Create")));
            await seed.SaveChangesAsync();
        }

        await Assert.That(model.Entity("Envelope").FindNavigation("Ops")!.IsEagerLoaded).IsTrue();

        using var plain = model.NewContext();
        var loaded = GeneratedEntity.LoadSingle(model, plain, "Envelope");
        var result = GeneratedEntity.InvokeResult(model, loaded, "Append",
            ("kind", EnumValue(model, "OpKind", "Append")));
        await Assert.That(Succeeded(result)).IsFalse()
            .Because("the existing Create op is auto-included, so count ops == 0 refuses");
    }

    [Test]
    public async Task ShardExport_PlainQuery_SeesUnreadableDocument_AndRefusesExport() {
        using var model = EfModel.Create(Fixture, "PlatformShard").EnsureSchema();
        using (var seed = model.NewContext()) {
            var shard = GeneratedEntity.Create(model, "Shard", ("Code", "s1"));
            seed.Add(shard);
            await seed.SaveChangesAsync();
            GeneratedEntity.Invoke(model, shard, "AddDocument", ("name", "d1"), ("unreadable", true));
            await seed.SaveChangesAsync();
        }

        await Assert.That(model.Entity("Shard").FindNavigation("Documents")!.IsEagerLoaded).IsTrue();

        using var plain = model.NewContext();
        var loaded = GeneratedEntity.LoadSingle(model, plain, "Shard");
        var result = GeneratedEntity.InvokeResult(model, loaded, "ExportTenant", ("target", "archive"));
        await Assert.That(Succeeded(result)).IsFalse()
            .Because("the stored unreadable document is auto-included, so ClearToExport refuses");
        await Assert.That(GeneratedEntity.Property(loaded, "ExportedTo")).IsNull();
    }

    [Test]
    public async Task ShardExport_PlainQuery_WithOnlyReadableDocuments_Succeeds() {
        using var model = EfModel.Create(Fixture, "PlatformShardClean").EnsureSchema();
        using (var seed = model.NewContext()) {
            var shard = GeneratedEntity.Create(model, "Shard", ("Code", "s2"));
            seed.Add(shard);
            await seed.SaveChangesAsync();
            GeneratedEntity.Invoke(model, shard, "AddDocument", ("name", "d1"), ("unreadable", false));
            await seed.SaveChangesAsync();
        }

        using var plain = model.NewContext();
        var loaded = GeneratedEntity.LoadSingle(model, plain, "Shard");
        var result = GeneratedEntity.InvokeResult(model, loaded, "ExportTenant", ("target", "archive"));
        await Assert.That(Succeeded(result)).IsTrue().Because("no unreadable document exists");
        await plain.SaveChangesAsync();
        await Assert.That(GeneratedEntity.Property(loaded, "ExportedTo")).IsEqualTo("archive");
    }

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
        Other: entity {
          Code: Text unique
        }
        """;

    /// <summary>#1580: a self-referential collection cannot be auto-included (EF rejects auto-include cycles), so an
    /// unloaded guard collection read by the action fails closed at save instead of committing a vacuous guard; the
    /// marker stays pending so a retry still fails closed.</summary>
    [Test]
    public async Task SelfReferentialGuardCollection_Unloaded_FailsClosedAtSave_AndRetryStillRefuses() {
        using var model = EfModel.Create(SelfCycleFixture, "TreeCycle").EnsureSchema();
        using (var seed = model.NewContext()) {
            var root = GeneratedEntity.Create(model, "Folder", ("Code", "root"));
            seed.Add(root);
            await seed.SaveChangesAsync();
            GeneratedEntity.Invoke(model, root, "AddChild", ("code", "child"));
            await seed.SaveChangesAsync();
        }

        using var plain = model.NewContext();
        var loaded = GeneratedEntity.Find(model, plain, "Folder", 1);
        GeneratedEntity.InvokeResult(model, loaded, "Archive");
        var first = await Assert.ThrowsAsync<InvalidOperationException>(() => plain.SaveChangesAsync());
        await Assert.That(first).IsNotNull();
        var retry = await Assert.ThrowsAsync<InvalidOperationException>(() => plain.SaveChangesAsync());
        await Assert.That(retry).IsNotNull();

        using var verify = model.NewContext();
        var reloaded = GeneratedEntity.Find(model, verify, "Folder", 1);
        await Assert.That((bool)GeneratedEntity.Property(reloaded, "Archived")!).IsFalse();
    }

    /// <summary>#1580: an action whose guards do not read a cyclic collection is not rejected by the save check.</summary>
    [Test]
    public async Task SelfReferentialCollection_ActionWithoutCollectionGuard_SucceedsOnPlainQuery() {
        using var model = EfModel.Create(SelfCycleFixture, "TreeRename").EnsureSchema();
        using (var seed = model.NewContext()) {
            var root = GeneratedEntity.Create(model, "Folder", ("Code", "leaf"));
            seed.Add(root);
            await seed.SaveChangesAsync();
        }

        using var plain = model.NewContext();
        var loaded = GeneratedEntity.Find(model, plain, "Folder", 1);
        GeneratedEntity.Invoke(model, loaded, "Rename", ("code", "renamed"));
        await plain.SaveChangesAsync();
        await Assert.That(GeneratedEntity.Property(loaded, "Code")).IsEqualTo("renamed");
    }

    /// <summary>#1580: loading the cyclic guard collection explicitly lets a legitimate empty-leaf action succeed.</summary>
    [Test]
    public async Task SelfReferentialGuardCollection_ExplicitLoad_AllowsEmptyLeafArchive() {
        using var model = EfModel.Create(SelfCycleFixture, "TreeLeaf").EnsureSchema();
        using (var seed = model.NewContext()) {
            var root = GeneratedEntity.Create(model, "Folder", ("Code", "leaf2"));
            seed.Add(root);
            await seed.SaveChangesAsync();
        }

        using var plain = model.NewContext();
        var loaded = GeneratedEntity.Find(model, plain, "Folder", 1);
        GeneratedEntity.Invoke(model, loaded, "Archive");
        await Assert.ThrowsAsync<InvalidOperationException>(() => plain.SaveChangesAsync());
        await plain.Entry(loaded).Collection("Children").LoadAsync();
        await plain.SaveChangesAsync();
        await Assert.That((bool)GeneratedEntity.Property(loaded, "Archived")!).IsTrue();

        // A later unrelated save is unaffected by the cleared requirement marker.
        var other = GeneratedEntity.Create(model, "Other", ("Code", "o1"));
        plain.Add(other);
        await plain.SaveChangesAsync();
        await Assert.That(GeneratedEntity.Property(other, "Code")).IsEqualTo("o1");
    }

    /// <summary>#1580: loading the collection after a guard already read it as empty must not let the stale guard
    /// commit; the recorded read count catches the rows that appeared after the guard.</summary>
    [Test]
    public async Task SelfReferentialGuardCollection_LoadedAfterGuardRead_StillFailsClosed() {
        using var model = EfModel.Create(SelfCycleFixture, "TreeStale").EnsureSchema();
        using (var seed = model.NewContext()) {
            var root = GeneratedEntity.Create(model, "Folder", ("Code", "root"));
            seed.Add(root);
            await seed.SaveChangesAsync();
            GeneratedEntity.Invoke(model, root, "AddChild", ("code", "child"));
            await seed.SaveChangesAsync();
        }

        using var plain = model.NewContext();
        var loaded = GeneratedEntity.Find(model, plain, "Folder", 1);
        GeneratedEntity.InvokeResult(model, loaded, "Archive");
        await plain.Entry(loaded).Collection("Children").LoadAsync();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => plain.SaveChangesAsync());
        await Assert.That(failure).IsNotNull();
    }
}
