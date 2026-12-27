using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Wave 7A: DbContext collection loads after insert, split queries for multi-collection auto-includes,
/// active-guard-only auto-includes, and unique-key reservations derived from the change tracker.
/// </summary>
public sealed class DbContextWave7Tests {
    private const string CollectionFixture = """
        domain Orders
        uses sqlite

        Order: entity key(Id) {
          Id: Text unique prefixed("ord_")
          items: many Item
          AddItem: action (name: Text) require none items where Name is name {
            create in items { Name: name }
          }
        }

        Item: entity {
          Name: Text
          order: Order
        }
        """;

    private const string SplitQueryFixture = """
        domain Archive
        uses sqlite

        Parent: entity key(Id) {
          Id: Text unique
          documents: many Doc
          backups: many Backup
          notes: many Note
          AddDoc: action (name: Text) require count documents < 100 {
            create in documents { Name: name }
          }
          AddBackup: action (name: Text) require count backups < 100 {
            create in backups { Name: name }
          }
          AddNote: action (body: Text) {
            create in notes { Body: body }
          }
          NeverInvoked: policy { count notes == 0 }
        }

        Doc: entity {
          Name: Text
          parent: Parent
        }

        Backup: entity {
          Name: Text
          parent: Parent
        }

        Note: entity {
          Body: Text
          parent: Parent
        }
        """;

    private const string PendingUniqueFixture = """
        domain Shards
        uses sqlite

        Shard: entity key(Id) {
          Id: Text unique prefixed("shrd_")
          documents: many ShardDocument
          AddDocument: action (documentIdText: Text) -> ShardDocument
            require Length(documentIdText) > 0
          {
            create in documents { documentId: documentIdText }
          }
        }

        ShardDocument: entity key(Id) {
          Id: Text unique prefixed("doc_")
          documentId: Text unique length(1, 128)
          shard: Shard
        }
        """;

    private static (bool Success, string? Kind, string? Message) ResultTuple(object result) {
        var type = result.GetType();
        var success = (bool)type.GetProperty("IsSuccess")!.GetValue(result)!;
        var error = type.GetProperty("Error")!.GetValue(result);
        var kind = error?.GetType().GetProperty("Kind")?.GetValue(error)?.ToString();
        var message = type.GetProperty("ErrorMessage")?.GetValue(result) as string;
        return (success, kind, message);
    }

    private static int ChildrenCount(object entity, string navigation) =>
        ((System.Collections.IEnumerable)GeneratedEntity.Property(entity, navigation)!).Cast<object>().Count();

    [Test]
    public async Task SecondSaveChangesAsync_OnNewAggregate_WithCollectionGuard_Succeeds() {
        using var model = EfModel.Create(CollectionFixture, "OrdersSecondSave").EnsureSchema();
        using var context = model.NewContext();
        var order = GeneratedEntity.Create(model, "Order");
        GeneratedEntity.Invoke(model, order, "AddItem", ("name", "first"));
        context.Add(order);
        await context.SaveChangesAsync();

        // EF does not mark a newly inserted aggregate's collection IsLoaded. Without the
        // generated save hook, this second guard read records a RequiredCollection entry
        // whose save-time check fails closed on the unloaded collection.
        GeneratedEntity.Invoke(model, order, "AddItem", ("name", "second"));
        await context.SaveChangesAsync();

        using var verify = model.NewContext();
        var loaded = GeneratedEntity.LoadSingle(model, verify, "Order");
        await Assert.That(ChildrenCount(loaded, "Items")).IsEqualTo(2);
    }

    [Test]
    public async Task MultiCollectionAutoInclude_ConfiguresSplitQuery_AndSkipsUnusedPolicyCollection() {
        using var model = EfModel.Create(SplitQueryFixture, "ArchiveSplit").EnsureSchema();
        using (var seed = model.NewContext()) {
            var parent = GeneratedEntity.Create(model, "Parent", ("Id", "p1"));
            seed.Add(parent);
            await seed.SaveChangesAsync();
            for (var i = 0; i < 40; i++)
                GeneratedEntity.Invoke(model, parent, "AddDoc", ("name", $"d{i}"));
            for (var i = 0; i < 25; i++)
                GeneratedEntity.Invoke(model, parent, "AddBackup", ("name", $"b{i}"));
            await seed.SaveChangesAsync();
        }

        await Assert.That(model.Entity("Parent").FindNavigation("Documents")!.IsEagerLoaded).IsTrue();
        await Assert.That(model.Entity("Parent").FindNavigation("Backups")!.IsEagerLoaded).IsTrue();
        await Assert.That(model.Entity("Parent").FindNavigation("Notes")!.IsEagerLoaded).IsFalse()
            .Because("the collection is read only by a policy no action invokes");

        using var context = model.NewContext();
        var options = context.Database.GetService<IDbContextOptions>();
        var relational = options.Extensions.OfType<RelationalOptionsExtension>().FirstOrDefault();
        await Assert.That(relational?.QuerySplittingBehavior).IsEqualTo(QuerySplittingBehavior.SplitQuery);

        var loaded = GeneratedEntity.LoadSingle(model, context, "Parent");
        await Assert.That(ChildrenCount(loaded, "Documents")).IsEqualTo(40);
        await Assert.That(ChildrenCount(loaded, "Backups")).IsEqualTo(25);
        await Assert.That(ChildrenCount(loaded, "Notes")).IsEqualTo(0);
    }

    [Test]
    public async Task FailedSave_ThenChangeTrackerClear_AllowsRecreatingNeverSavedUniqueKey() {
        using var model = EfModel.Create(PendingUniqueFixture, "ShardPendingClear").EnsureSchema();
        var first = GeneratedEntity.Create(model, "Shard");
        var second = GeneratedEntity.Create(model, "Shard");
        model.Db.AddRange(first, second);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var failing = model.NewContext();
        using var blocker = model.NewContext();
        var failingShard = GeneratedEntity.LoadAllWithInclude(model, failing, "Shard", "Documents")
            .OrderBy(shard => (string)GeneratedEntity.Property(shard, "Id")!)
            .First();
        var blockerShard = GeneratedEntity.LoadAllWithInclude(model, blocker, "Shard", "Documents")
            .OrderBy(shard => (string)GeneratedEntity.Property(shard, "Id")!)
            .Last();

        var failingResult = ResultTuple(GeneratedEntity.InvokeResult(model, failingShard,
            "AddDocument", ("documentIdText", "doc-1"), ("db", failing)));
        await Assert.That(failingResult.Success).IsTrue().Because(failingResult.Message ?? "");
        var blockerResult = ResultTuple(GeneratedEntity.InvokeResult(model, blockerShard,
            "AddDocument", ("documentIdText", "doc-1"), ("db", blocker)));
        await Assert.That(blockerResult.Success).IsTrue().Because(blockerResult.Message ?? "");

        await blocker.SaveChangesAsync();
        await Assert.ThrowsAsync<DbUpdateException>(() => failing.SaveChangesAsync());

        failing.ChangeTracker.Clear();
        using (var command = model.Connection.CreateCommand()) {
            command.CommandText = "DELETE FROM ShardDocuments";
            await command.ExecuteNonQueryAsync();
        }

        var reloaded = GeneratedEntity.LoadAllWithInclude(model, failing, "Shard", "Documents").First();
        var retry = ResultTuple(GeneratedEntity.InvokeResult(model, reloaded,
            "AddDocument", ("documentIdText", "doc-1"), ("db", failing)));
        await Assert.That(retry.Success).IsTrue()
            .Because("clearing the change tracker drops a reservation for an entity that was never saved: " + retry.Message);
        await failing.SaveChangesAsync();
        await Assert.That(ChildrenCount(reloaded, "Documents")).IsEqualTo(1);
    }
}
