using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Poly-minted ids are generated with UUID v7 and saved without a create-time probe. A database unique
/// collision on a minted column reassigns a fresh v7 id and updates every tracked reference in the unit
/// of work, bounded so a persistent collision fails cleanly as a typed Unique failure.
/// </summary>
public sealed class MintedIdCollisionRetryIntegrationTests {
    private const string Fixture = """
        domain MintRetry
        uses sqlite

        Account: entity key(Id) {
          Id: Text unique prefixed("acct_")
          Code: Text unique length(1, 40)
          Label: Text
        }

        Note: entity key(Id) {
          Id: Text unique prefixed("note_")
          AccountId: Text
          Label: Text
        }

        Token: entity key(Id) {
          Id: Uuid unique default(Guid)
          Code: Text unique length(1, 40)
          Label: Text
        }
        """;

    private sealed class SqliteException(string message) : Exception(message) {
        public int SqliteExtendedErrorCode { get; } = 2067;
    }

    private sealed class SqlException(string message) : Exception(message) {
        public int Number { get; } = 2601;
    }

    private sealed class FailFirstAccountInsert(
        Action<string> onCollide,
        string message = "SQLite Error 19: 'UNIQUE constraint failed: Accounts.id'.") : SaveChangesInterceptor {
        private bool _failed;

        public string? CollidedId { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) {
            if (!_failed) {
                _failed = true;
                var entry = eventData.Context!.ChangeTracker.Entries()
                    .First(candidate => candidate.State == EntityState.Added
                        && candidate.Entity.GetType().Name == "Account");
                CollidedId = (string)entry.Property("Id").CurrentValue!;
                onCollide(CollidedId);
                throw new DbUpdateException("save failed", new SqliteException(message));
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailEveryAccountInsert : SaveChangesInterceptor {
        public int Attempts { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) {
            if (!eventData.Context!.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Added))
                return ValueTask.FromResult(result);
            Attempts++;
            throw new DbUpdateException("save failed",
                new SqliteException("SQLite Error 19: 'UNIQUE constraint failed: Accounts.id'."));
        }
    }

    private sealed class InsertCompetingAccountRowOnce : SaveChangesInterceptor {
        private bool _ran;

        public string? CompetingId { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) {
            if (!_ran) {
                _ran = true;
                var entry = eventData.Context!.ChangeTracker.Entries()
                    .First(candidate => candidate.State == EntityState.Added
                        && candidate.Entity.GetType().Name == "Account");
                CompetingId = (string)entry.Property("Id").CurrentValue!;
                await using var command = eventData.Context.Database.GetDbConnection().CreateCommand();
                command.CommandText =
                    "INSERT INTO Accounts (id, code, label, Version) VALUES ($id, 'competing', 'competing', 0)";
                var parameter = command.CreateParameter();
                parameter.ParameterName = "$id";
                parameter.Value = CompetingId;
                command.Parameters.Add(parameter);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class FailFirstTokenInsert : SaveChangesInterceptor {
        private bool _failed;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) {
            if (!_failed) {
                _failed = true;
                throw new DbUpdateException("save failed",
                    new SqliteException("SQLite Error 19: 'UNIQUE constraint failed: Tokens.id'."));
            }
            return ValueTask.FromResult(result);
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

    private static string? FailureKind(object result) {
        var error = result.GetType().GetProperty("Error")!.GetValue(result);
        return error?.GetType().GetProperty("Kind")!.GetValue(error)?.ToString();
    }

    private static string? ElementPath(object result) {
        var error = result.GetType().GetProperty("Error")!.GetValue(result);
        return error?.GetType().GetProperty("ElementPath")!.GetValue(error) as string;
    }

    private static string? Text(object entity, string property) =>
        GeneratedEntity.Property(entity, property)?.ToString();

    private static void Set(object entity, string property, object? value) =>
        entity.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(entity, value);

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    [Test]
    public async Task MintedIdCollision_ReassignsVersion7_AndUpdatesTrackedReferences() {
        using var model = EfModel.Create(Fixture, "MintedRetrySuccess").EnsureSchema();
        string? collided = null;
        object? trackedNote = null;
        using (var context = NewContextWithInterceptor(model, new FailFirstAccountInsert(id => {
                collided = id;
                Set(trackedNote!, "AccountId", id);
                Set(trackedNote!, "Label", "ref " + id + " suffix");
            }))) {
            trackedNote = GeneratedEntity.Create(model, "Note", ("AccountId", "pending"), ("Label", "pending"));
            context.Add(trackedNote);
            var actions = NewHandler(model, context, "AccountActions");
            var created = await InvokeHandler(actions, "CreateAsync", "acct-code", "label");

            await Assert.That(Succeeded(created)).IsTrue();
            await Assert.That(collided).IsNotNull();
            var entity = created.GetType().GetProperty("Value")!.GetValue(created)!;
            var newId = Text(entity, "Id")!;
            await Assert.That(newId).IsNotEqualTo(collided);
            await Assert.That(newId.StartsWith("acct_", StringComparison.Ordinal)).IsTrue();
            await Assert.That(newId["acct_".Length + 12]).IsEqualTo('7');
            await Assert.That(Text(trackedNote!, "AccountId")).IsEqualTo(newId);
            await Assert.That(Text(trackedNote!, "Label")).IsEqualTo("ref " + newId + " suffix");
            // The returned entity is the persisted row; the old minted id never reached the database.
            await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Accounts")).IsEqualTo("1");
            await Assert.That(Scalar(model, "SELECT Id FROM Accounts")).IsEqualTo(newId);
            await Assert.That(newId).IsNotEqualTo(collided);
        }

        await Assert.That(Scalar(model, "SELECT AccountId FROM Notes")).IsEqualTo(Scalar(model, "SELECT Id FROM Accounts"));
        await Assert.That(Scalar(model, "SELECT Label FROM Notes")).IsEqualTo("ref " + Scalar(model, "SELECT Id FROM Accounts") + " suffix");
    }

    [Test]
    public async Task MintedIdCollision_RealDatabaseUniqueConstraint_RetriesWithFreshVersion7() {
        using var model = EfModel.Create(Fixture, "MintedRetryRealConstraint").EnsureSchema();
        var interceptor = new InsertCompetingAccountRowOnce();
        using (var context = NewContextWithInterceptor(model, interceptor)) {
            var actions = NewHandler(model, context, "AccountActions");
            var created = await InvokeHandler(actions, "CreateAsync", "acct-code", "label");
            await Assert.That(Succeeded(created)).IsTrue();
            var entity = created.GetType().GetProperty("Value")!.GetValue(created)!;
            var newId = Text(entity, "Id")!;
            await Assert.That(interceptor.CompetingId).IsNotNull();
            await Assert.That(newId).IsNotEqualTo(interceptor.CompetingId);
            await Assert.That(newId.StartsWith("acct_", StringComparison.Ordinal)).IsTrue();
            await Assert.That(newId["acct_".Length + 12]).IsEqualTo('7');
            await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Accounts WHERE Id = '" + newId + "'")).IsEqualTo("1");
        }
    }

    [Test]
    public async Task MintedIdCollision_Persistent_FailsCleanlyAsTypedUniqueAfterBoundedRetries() {
        using var model = EfModel.Create(Fixture, "MintedRetryBounded").EnsureSchema();
        var interceptor = new FailEveryAccountInsert();
        using var context = NewContextWithInterceptor(model, interceptor);
        var actions = NewHandler(model, context, "AccountActions");
        var failed = await InvokeHandler(actions, "CreateAsync", "acct-code", "label");

        await Assert.That(Succeeded(failed)).IsFalse();
        await Assert.That(FailureKind(failed)).IsEqualTo("Unique");
        await Assert.That(ElementPath(failed)).IsEqualTo("Account.Id");
        await Assert.That(interceptor.Attempts).IsEqualTo(6);
        await Assert.That(context.ChangeTracker.Entries().Any()).IsFalse();
        await Assert.That(await context.SaveChangesAsync()).IsEqualTo(0);
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Accounts")).IsEqualTo("0");
    }

    [Test]
    public async Task CallerSuppliedUniqueCollision_DoesNotRetry_ReturnsTypedUnique() {
        using var model = EfModel.Create(Fixture, "MintedRetryCallerUnique").EnsureSchema();
        var existing = GeneratedEntity.Create(model, "Account", ("Code", "dup"), ("Label", "existing"));
        model.Db.Add(existing);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();

        using var context = model.NewContext();
        var actions = NewHandler(model, context, "AccountActions");
        var failed = await InvokeHandler(actions, "CreateAsync", "dup", "second");

        await Assert.That(Succeeded(failed)).IsFalse();
        await Assert.That(FailureKind(failed)).IsEqualTo("Unique");
        await Assert.That(ElementPath(failed)).IsEqualTo("Account.Code");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Accounts")).IsEqualTo("1");
    }

    [Test]
    public async Task DefaultGuidMintedCollision_ReassignsVersion7Guid() {
        using var model = EfModel.Create(Fixture, "MintedRetryGuid").EnsureSchema();
        using (var context = NewContextWithInterceptor(model, new FailFirstTokenInsert())) {
            var actions = NewHandler(model, context, "TokenActions");
            var created = await InvokeHandler(actions, "CreateAsync", "tok-code", "label", null);
            await Assert.That(Succeeded(created)).IsTrue();
            var entity = created.GetType().GetProperty("Value")!.GetValue(created)!;
            var id = (Guid)GeneratedEntity.Property(entity, "Id")!;
            await Assert.That(id).IsNotEqualTo(Guid.Empty);
            await Assert.That(id.ToString("N")[12]).IsEqualTo('7');
        }
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Tokens")).IsEqualTo("1");
    }

    [Test]
    public async Task UniqueFailure_MatchesMintedColumnInSqlServerMessage() {
        using var model = EfModel.Create(Fixture, "MintedRetrySqlServerMessage").EnsureSchema();
        var support = model.Assembly.GetTypes().Single(type => type.Name == "MintRetryHandlerSupport");
        var columns = (string[])support.GetField("UniqueColumns",
            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var indexes = (string[])support.GetField("UniqueIndexes",
            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var runtimeStorage = model.Assembly.GetTypes().Single(type => type.Name == "PolyRuntimeStorage");
        var uniqueFailure = runtimeStorage.GetMethod("UniqueFailure",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var ex = new DbUpdateException("save failed",
            new SqlException("Cannot insert duplicate key row in object 'dbo.Accounts' with unique index 'IX_Accounts_id'."));
        var result = uniqueFailure.Invoke(null, [ex, columns, indexes]);
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.GetType().GetProperty("ElementPath")!.GetValue(result) as string).IsEqualTo("Account.Id");
    }
}
