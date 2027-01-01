using System.Collections;
using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// #1609 Slice 1: generated handlers own one standard EF Core unit of work. A failed action returns a
/// failure before SaveChanges; the request discards its scoped DbContext and a fresh context sees no
/// half-written state, even when the pure entity action mutated state before failing. Successful
/// actions save once and leave the context clean.
/// </summary>
public sealed class HandlerUnitOfWorkIntegrationTests {
    private const string Fixture = """
        domain Atomic
        uses sqlite

        Doc: public entity key(Id) {
          Id: Text unique prefixed("doc_")
          Title: Text default("v1")
          Rev: Number default(0)
          Gate: policy { Rev < 1 }
          Apply: public action (text: Text) require Gate {
            assign Title to text
            assign Rev to Rev + 1
          }
        }
        Half: public entity key(Id) {
          Id: Text unique prefixed("half_")
          Title: Text default("original")
          Count: Number range(0, 1) default(0)
          MutateThenFail: public action (text: Text, next: Number) {
            assign Title to text
            assign Count to next
          }
        }
        """;

    private const string SaveFailureFixture = """
        domain SaveFailure
        uses sqlite

        Tag: public entity key(Id) {
          Id: Text unique prefixed("tag_")
          code: Text unique length(1, 20)
          Rename: public action (nextCode: Text) {
            assign code to nextCode
          }
        }

        Doc: public entity key(Id) {
          Id: Text unique prefixed("doc_")
          title: Text default("v1")
          Apply: public action (nextTitle: Text) {
            assign title to nextTitle
          }
        }

        Plain: public entity {
          title: Text default("v1")
          ApplyPlain: public action (nextTitle: Text) {
            assign title to nextTitle
          }
        }
        """;

    private sealed class ThrowOnSaveOnce(Exception exception) : SaveChangesInterceptor {
        private bool _thrown;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) {
            await Task.CompletedTask;
            if (_thrown) {
                return result;
            }
            _thrown = true;
            throw exception;
        }
    }

    private sealed class RunSqlOnSave(string sql) : SaveChangesInterceptor {
        private bool _ran;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) {
            if (!_ran) {
                _ran = true;
                await using var command = eventData.Context!.Database.GetDbConnection().CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            return result;
        }
    }

    private static DbContext NewContextWithInterceptor(EfModel model, IInterceptor interceptor) {
        var contextType = model.Db.GetType();
        var builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType);
        var builder = (DbContextOptionsBuilder)Activator.CreateInstance(builderType)!;
        builder.UseSqlite(model.Connection);
        builder.AddInterceptors(interceptor);
        return (DbContext)Activator.CreateInstance(contextType, builder.Options)!;
    }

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
            else if (parameters[i].ParameterType == typeof(CancellationToken)) call[i] = CancellationToken.None;
            else throw new InvalidOperationException($"Missing argument {parameters[i].Name} for {methodName}.");
        }
        var task = (Task)method.Invoke(handler, call)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static bool Succeeded(object result) =>
        (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static string? FailureKindOf(object result) =>
        result.GetType().GetProperty("Error")!.GetValue(result)?.GetType().GetProperty("Kind")!.GetValue(
            result.GetType().GetProperty("Error")!.GetValue(result))?.ToString();

    private static string? Text(object entity, string property) =>
        GeneratedEntity.Property(entity, property) as string;

    [Test]
    public async Task Handler_FailedAction_DoesNotSaveAndFreshContextSeesOriginalState() {
        using var model = EfModel.Create(Fixture, "AtomicHandler").EnsureSchema();
        var doc = GeneratedEntity.Create(model, "Doc");
        var id = Text(doc, "Id")!;
        model.Db.Add(doc);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "DocActions");
            var applied = await InvokeHandler(actions, "ApplyAsync", id, "v2");
            await Assert.That(Succeeded(applied)).IsTrue();
            var failed = await InvokeHandler(actions, "ApplyAsync", id, "v3");
            await Assert.That(Succeeded(failed)).IsFalse();
            // The failed handler returned a domain failure without saving; the request discards this context.
        }

        using (var verify = model.NewContext()) {
            var persisted = GeneratedEntity.Find(model, verify, "Doc", 1);
            await Assert.That(Text(persisted, "Title")).IsEqualTo("v2");
            await Assert.That(Convert.ToInt64(GeneratedEntity.Property(persisted, "Rev"))).IsEqualTo(1L);
        }
    }

    [Test]
    public async Task Handler_SuccessfulAction_SavesOnceInStandardUnitOfWork() {
        using var model = EfModel.Create(Fixture, "AtomicHandlerSuccess").EnsureSchema();
        var doc = GeneratedEntity.Create(model, "Doc");
        var id = Text(doc, "Id")!;
        model.Db.Add(doc);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "DocActions");
            var applied = await InvokeHandler(actions, "ApplyAsync", id, "v2");
            await Assert.That(Succeeded(applied)).IsTrue();
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
        }

        using var verify = model.NewContext();
        var persisted = GeneratedEntity.Find(model, verify, "Doc", 1);
        await Assert.That(Text(persisted, "Title")).IsEqualTo("v2");
        await Assert.That(Convert.ToInt64(GeneratedEntity.Property(persisted, "Rev"))).IsEqualTo(1L);
    }
    [Test]
    public async Task Handler_MidActionFailureAfterMutation_DiscardsPendingChangeWithScopedContext() {
        using var model = EfModel.Create(Fixture, "AtomicHandlerMidAction").EnsureSchema();
        var half = GeneratedEntity.Create(model, "Half");
        var id = Text(half, "Id")!;
        model.Db.Add(half);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "HalfActions");
            var failed = await InvokeHandler(actions, "MutateThenFailAsync", id, "changed", 5L);
            await Assert.That(Succeeded(failed)).IsFalse();
            await Assert.That(FailureKindOf(failed)).IsEqualTo("Range");
            var tracked = context.ChangeTracker.Entries().Single(entry => entry.Entity.GetType().Name == "Half");
            // The failed action restores its in-memory mutation, and the scoped context persists nothing.
            await Assert.That(Text(tracked.Entity, "Title")).IsEqualTo("original");
            await Assert.That(tracked.State.ToString()).IsEqualTo("Unchanged");
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
            await Assert.That(context.ChangeTracker.Entries()
                .Any(entry => entry.State.ToString() is "Added" or "Modified" or "Deleted")).IsFalse();
            await Assert.That(Scalar(model, $"SELECT Title FROM Halfs WHERE Id = '{id}'")).IsEqualTo("original");
        }

        using var verify = model.NewContext();
        var persisted = GeneratedEntity.Find(model, verify, "Half", 1);
        await Assert.That(Text(persisted, "Title")).IsEqualTo("original");
        await Assert.That(Convert.ToInt64(GeneratedEntity.Property(persisted, "Count"))).IsEqualTo(0L);
    }

    [Test]
    public async Task Handler_MidActionFailureAfterMutation_InsideRolledBackTransaction_LeavesDatabaseOriginal() {
        using var model = EfModel.Create(Fixture, "AtomicHandlerMidActionTx").EnsureSchema();
        var half = GeneratedEntity.Create(model, "Half");
        var id = Text(half, "Id")!;
        model.Db.Add(half);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            await using var transaction = await context.Database.BeginTransactionAsync();
            var actions = NewHandler(model, context, "HalfActions");
            var failed = await InvokeHandler(actions, "MutateThenFailAsync", id, "changed", 5L);
            await Assert.That(Succeeded(failed)).IsFalse();
            await Assert.That(FailureKindOf(failed)).IsEqualTo("Range");
            await transaction.RollbackAsync();
        }

        using var verify = model.NewContext();
        var persisted = GeneratedEntity.Find(model, verify, "Half", 1);
        await Assert.That(Text(persisted, "Title")).IsEqualTo("original");
        await Assert.That(Convert.ToInt64(GeneratedEntity.Property(persisted, "Count"))).IsEqualTo(0L);

        using (var context = model.NewContext()) {
            await using var transaction = await context.Database.BeginTransactionAsync();
            var actions = NewHandler(model, context, "HalfActions");
            var applied = await InvokeHandler(actions, "MutateThenFailAsync", id, "saved", 1L);
            await Assert.That(Succeeded(applied)).IsTrue();
            await transaction.CommitAsync();
        }

        using var reread = model.NewContext();
        var committed = GeneratedEntity.Find(model, reread, "Half", 1);
        await Assert.That(Text(committed, "Title")).IsEqualTo("saved");
        await Assert.That(Convert.ToInt64(GeneratedEntity.Property(committed, "Count"))).IsEqualTo(1L);
    }

    [Test]
    public async Task Handler_SaveAsyncUniqueFailure_ClearsTrackedState_AndSameContextRetrySucceeds() {
        using var model = EfModel.Create(SaveFailureFixture, "SaveFailureUnique").EnsureSchema();
        var tag = GeneratedEntity.Create(model, "Tag", ("code", "orig"));
        var id = Text(tag, "Id")!;
        model.Db.Add(tag);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var interceptor = new RunSqlOnSave(
            "INSERT INTO Tags (Id, code, Version) VALUES ('tag_competing', 'dup', 0)");
        using (var context = NewContextWithInterceptor(model, interceptor)) {
            var actions = NewHandler(model, context, "TagActions");
            var failed = await InvokeHandler(actions, "RenameAsync", id, "dup");
            await Assert.That(Succeeded(failed)).IsFalse();
            await Assert.That(FailureKindOf(failed)).IsEqualTo("Unique");
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
            await Assert.That(context.ChangeTracker.Entries().Any()).IsFalse();
            // A later SaveChanges on the same context must not persist the failed rename.
            await Assert.That(await context.SaveChangesAsync()).IsEqualTo(0);

            var retryActions = NewHandler(model, context, "TagActions");
            var retried = await InvokeHandler(retryActions, "RenameAsync", id, "fresh");
            await Assert.That(Succeeded(retried)).IsTrue();
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
        }

        await Assert.That(Scalar(model, "SELECT code FROM Tags WHERE Id = '" + id + "'")).IsEqualTo("fresh");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Tags")).IsEqualTo("2");
    }

    [Test]
    public async Task Handler_SaveAsyncConcurrencyFailure_ClearsTrackedState_AndSameContextRetrySucceeds() {
        using var model = EfModel.Create(SaveFailureFixture, "SaveFailureConcurrency").EnsureSchema();
        var doc = GeneratedEntity.Create(model, "Doc", ("title", "v1"));
        var id = Text(doc, "Id")!;
        model.Db.Add(doc);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var interceptor = new RunSqlOnSave(
            "UPDATE Docs SET Version = Version + 1, title = 'raced' WHERE Id = '" + id + "'");
        using (var context = NewContextWithInterceptor(model, interceptor)) {
            var actions = NewHandler(model, context, "DocActions");
            var failed = await InvokeHandler(actions, "ApplyAsync", id, "v2");
            await Assert.That(Succeeded(failed)).IsFalse();
            await Assert.That(FailureKindOf(failed)).IsEqualTo("Conflict");
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
            await Assert.That(context.ChangeTracker.Entries().Any()).IsFalse();
            await Assert.That(await context.SaveChangesAsync()).IsEqualTo(0);
            await Assert.That(Scalar(model, "SELECT title FROM Docs WHERE Id = '" + id + "'")).IsEqualTo("raced");

            var retryActions = NewHandler(model, context, "DocActions");
            var retried = await InvokeHandler(retryActions, "ApplyAsync", id, "v3");
            await Assert.That(Succeeded(retried)).IsTrue();
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
        }

        await Assert.That(Scalar(model, "SELECT title FROM Docs WHERE Id = '" + id + "'")).IsEqualTo("v3");
    }

    [Test]
    public async Task Handler_SaveAsyncOtherDbUpdateFailure_ClearsTrackedState_AndRethrows() {
        using var model = EfModel.Create(SaveFailureFixture, "SaveFailureOtherDbUpdate").EnsureSchema();
        var plain = GeneratedEntity.Create(model, "Plain", ("title", "v1"));
        model.Db.Add(plain);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var interceptor = new RunSqlOnSave(
            "CREATE TRIGGER fail_plain_update BEFORE UPDATE ON Plains BEGIN SELECT RAISE(ABORT, 'boom'); END;");
        using (var context = NewContextWithInterceptor(model, interceptor)) {
            var actions = NewHandler(model, context, "PlainActions");
            var method = actions.GetType().GetMethod("ApplyPlainAsync")!;
            var keyType = method.GetParameters()[0].ParameterType;
            var key = Convert.ChangeType(1, keyType, System.Globalization.CultureInfo.InvariantCulture);
            await Assert.ThrowsAsync<DbUpdateException>(() => InvokeHandler(actions, "ApplyPlainAsync", key, "v2"));
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
            await Assert.That(context.ChangeTracker.Entries().Any()).IsFalse();
            await Assert.That(await context.SaveChangesAsync()).IsEqualTo(0);

            using (var drop = model.Connection.CreateCommand()) {
                drop.CommandText = "DROP TRIGGER fail_plain_update";
                await drop.ExecuteNonQueryAsync();
            }
            var retryActions = NewHandler(model, context, "PlainActions");
            var retried = await InvokeHandler(retryActions, "ApplyPlainAsync", key, "v3");
            await Assert.That(Succeeded(retried)).IsTrue();
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
        }

        await Assert.That(Scalar(model, "SELECT title FROM Plains WHERE Id = 1")).IsEqualTo("v3");
    }

    private static async Task AssertSaveFailureClearsTrackedState(Exception failure, string fixtureName) {
        using var model = EfModel.Create(SaveFailureFixture, fixtureName).EnsureSchema();
        var doc = GeneratedEntity.Create(model, "Doc", ("title", "v1"));
        var id = Text(doc, "Id")!;
        model.Db.Add(doc);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        var interceptor = new ThrowOnSaveOnce(failure);
        using (var context = NewContextWithInterceptor(model, interceptor)) {
            var actions = NewHandler(model, context, "DocActions");
            Exception? caught = null;
            try {
                await InvokeHandler(actions, "ApplyAsync", id, "v2");
            }
            catch (Exception ex) {
                caught = ex;
            }
            await Assert.That(caught).IsNotNull();
            await Assert.That(failure.GetType().IsInstanceOfType(caught)).IsTrue()
                .Because($"expected {failure.GetType().Name}, got {caught!.GetType().Name}: {caught.Message}");
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
            await Assert.That(context.ChangeTracker.Entries()
                .Any(entry => entry.State.ToString() is "Added" or "Modified" or "Deleted")).IsFalse();
            await Assert.That(await context.SaveChangesAsync()).IsEqualTo(0);
            await Assert.That(Scalar(model, "SELECT title FROM Docs WHERE Id = '" + id + "'")).IsEqualTo("v1");

            var retryActions = NewHandler(model, context, "DocActions");
            var retried = await InvokeHandler(retryActions, "ApplyAsync", id, "v3");
            await Assert.That(Succeeded(retried)).IsTrue();
            await Assert.That(context.ChangeTracker.HasChanges()).IsFalse();
        }

        await Assert.That(Scalar(model, "SELECT title FROM Docs WHERE Id = '" + id + "'")).IsEqualTo("v3");
    }

    [Test]
    public async Task Handler_SaveAsyncCancellation_ClearsTrackedState_AndSameContextRetrySucceeds() =>
        await AssertSaveFailureClearsTrackedState(
            new OperationCanceledException("cancelled"), "SaveFailureCancellation");

    [Test]
    public async Task Handler_SaveAsyncProviderFailure_ClearsTrackedState_AndSameContextRetrySucceeds() =>
        await AssertSaveFailureClearsTrackedState(
            new InvalidOperationException("provider boom"), "SaveFailureProvider");

}
