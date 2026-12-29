using System.Reflection;

using Microsoft.EntityFrameworkCore;

using Poly.Tests.TestHelpers;

namespace Poly.Tests.DomainModeling.Lowering;

/// <summary>
/// Wave 6A: a child entity with a globally <c>unique</c> property created through its parent's
/// action carries no create-time probe; the database unique index refuses the duplicate at save
/// and the generated handler maps it to <c>DomainFailureKind.Unique</c>.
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

    private static object NewHandler(EfModel model, object db, string name) {
        var type = model.Assembly.GetTypes().Single(t => t.Name == name);
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [db], null)!;
    }

    private static async Task<object> InvokeHandler(object handler, string methodName, params object?[] args) {
        var method = handler.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        var parameters = method.GetParameters();
        var call = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++) {
            if (i < args.Length) call[i] = args[i];
            else if (parameters[i].HasDefaultValue) call[i] = parameters[i].DefaultValue;
            else call[i] = null;
        }
        var task = (Task)method.Invoke(handler, call)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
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
    public async Task TwoParentAggregates_CreateSameUniqueChildKey_SecondFailsUniqueAtSave() {
        using var model = EfModel.Create(Fixture, "ShardUniqueChild").EnsureSchema();
        var first = GeneratedEntity.Create(model, "Shard");
        var firstId = (string)GeneratedEntity.Property(first, "Id")!;
        model.Db.Add(first);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var firstContext = model.NewContext()) {
            var actions = NewHandler(model, firstContext, "ShardActions");
            var created = ResultTuple(await InvokeHandler(actions, "AddDocumentAsync", firstId, "doc-1"));
            if (!created.Success)
                throw new InvalidOperationException("first AddDocument failed: " + created.Message);
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM ShardDocuments")).IsEqualTo("1");

        var second = GeneratedEntity.Create(model, "Shard");
        var secondId = (string)GeneratedEntity.Property(second, "Id")!;
        model.Db.Add(second);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var secondContext = model.NewContext()) {
            var actions = NewHandler(model, secondContext, "ShardActions");
            var duplicate = ResultTuple(await InvokeHandler(actions, "AddDocumentAsync", secondId, "doc-1"));
            await Assert.That(duplicate.Success).IsFalse();
            await Assert.That(duplicate.Kind).IsEqualTo("Unique");
            await Assert.That(duplicate.Message).Contains("Unique constraint violated: 'documentId'");
        }

        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM ShardDocuments")).IsEqualTo("1");
    }
}
