using Microsoft.EntityFrameworkCore;

using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Wave 6A: a child entity with a globally <c>unique</c> property created through its parent's
/// action (the internal action-state factory) checks and records the key through the storage port,
/// so a duplicate across two parent aggregates fails closed with <c>DomainFailureKind.Unique</c>
/// before any EF save instead of surfacing as a raw <c>DbUpdateException</c>.
/// </summary>
public sealed class DbContextUniqueChildTests {
    private const string Fixture = """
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
          formatVersion: Number range(1,) default(1)
          blocked: Boolean default(false)
          blockedReason: Text length(0, 256) default("")
          shard: Shard

          Block: action (reasonText: Text) {
            assign blocked to true
            assign blockedReason to reasonText
          }
        }
        """;

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    private static (bool Success, string? Kind, string? Message) ResultTuple(object result) {
        var type = result.GetType();
        var success = (bool)type.GetProperty("IsSuccess")!.GetValue(result)!;
        var error = type.GetProperty("Error")!.GetValue(result);
        var kind = error?.GetType().GetProperty("Kind")?.GetValue(error)?.ToString();
        var message = type.GetProperty("ErrorMessage")?.GetValue(result) as string;
        return (success, kind, message);
    }

    [Test]
    public async Task TwoParentAggregates_CreateSameUniqueChildKey_SecondFailsUniqueBeforeSave() {
        using var model = EfModel.Create(Fixture, "ShardUniqueChild").EnsureSchema();
        var first = GeneratedEntity.Create(model, "Shard");
        model.Db.Add(first);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var firstContext = model.NewContext()) {
            var firstShard = GeneratedEntity.LoadWithInclude(model, firstContext, "Shard", "Documents");
            var created = ResultTuple(GeneratedEntity.InvokeResult(model, firstShard, "AddDocument", ("documentIdText", "doc-1")));
            if (!created.Success)
                throw new InvalidOperationException("first AddDocument failed: " + created.Message);
            await firstContext.SaveChangesAsync();
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM ShardDocuments")).IsEqualTo("1");

        var second = GeneratedEntity.Create(model, "Shard");
        model.Db.Add(second);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var secondContext = model.NewContext()) {
            var shards = GeneratedEntity.LoadAllWithInclude(model, secondContext, "Shard", "Documents");
            var secondShard = shards.Single(shard =>
                !((System.Collections.IEnumerable)GeneratedEntity.Property(shard, "Documents")!).Cast<object>().Any());
            var duplicate = ResultTuple(GeneratedEntity.InvokeResult(model, secondShard, "AddDocument", ("documentIdText", "doc-1")));
            await Assert.That(duplicate.Success).IsFalse();
            await Assert.That(duplicate.Kind).IsEqualTo("Unique");
            await secondContext.SaveChangesAsync();
        }

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM ShardDocuments")).IsEqualTo("1");
    }
}
