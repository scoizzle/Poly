using System.Reflection;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Poly.DomainModeling.Runtime;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Save-time uniqueness parity: the SQLite unique index, the generated in-memory commit check
/// and the simulator's unit-of-work check agree on duplicate creates, duplicates in one operation,
/// failure precedence and transaction rollback. Create emits no uniqueness probe on the module.
/// The in-memory check is exercised directly through the generated runtime on a pending change
/// set so this suite needs no additional provider package.
/// </summary>
public sealed class UniquenessParityIntegrationTests {
    private const string Fixture = """
        domain UniqueParity
        uses sqlite

        Tag: public entity key(Id) {
          Id: Text unique prefixed("tag_")
          code: Text unique length(1, 32)
        }

        Child: public entity key(Id) {
          Id: Text unique prefixed("ch_")
          code: Text unique length(1, 32)
          parent: Parent
        }

        Parent: public entity key(Id) {
          Id: Text unique prefixed("par_")
          tag: Text length(2, 2) default("ok")
          children: many Child

          Add: public action (code: Text) -> Child {
            create in children { code: code }
          }

          AddTwo: public action (code: Text) {
            create in children { code: code }
            create in children { code: code }
          }

          AddThenFail: public action (code: Text, nextTag: Text) {
            create in children { code: code }
            assign tag to nextTag
          }

          MutateThenDuplicate: public action (code: Text, nextTag: Text) {
            assign tag to nextTag
            create in children { code: code }
          }
        }
        """;

    private sealed record Outcome(bool Success, string? Kind, string? Path, string? Message) {
        public static Outcome Of(ModuleOutcome outcome) =>
            new(outcome.Succeeded, outcome.Failure?.Kind.ToString(), outcome.Failure?.ElementPath,
                outcome.Succeeded ? null : outcome.Error);
    }

    private static Outcome OfResult(object result) {
        var success = (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;
        var error = result.GetType().GetProperty("Error")!.GetValue(result);
        if (success || error is null)
            return new Outcome(success, null, null, null);
        return new Outcome(false,
            error.GetType().GetProperty("Kind")!.GetValue(error)?.ToString(),
            error.GetType().GetProperty("ElementPath")!.GetValue(error) as string,
            error.GetType().GetProperty("Message")!.GetValue(error) as string);
    }

    private static object NewHandler(EfModel model, DbContext db, string name) {
        var type = model.Assembly.GetTypes().Single(type => type.Name == name);
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [db], null)!;
    }

    private static async Task<object> InvokeHandler(EfModel model, DbContext db, string handler, string method,
        params object?[] args) {
        var instance = NewHandler(model, db, handler);
        var info = instance.GetType().GetMethod(method,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        var parameters = info.GetParameters();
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
        var task = (Task)info.Invoke(instance, call)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private sealed class SharedSqlite : IAsyncDisposable {
        private readonly SqliteConnection _connection;
        private readonly Type _contextType;
        private readonly DbContextOptions _options;
        private bool _created;

        public SharedSqlite(EfModel model) {
            _connection = new SqliteConnection("Data Source=:memory:");
            _connection.Open();
            _contextType = model.Db.GetType();
            var builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(_contextType);
            var builder = (DbContextOptionsBuilder)Activator.CreateInstance(builderType)!;
            builder.UseSqlite(_connection);
            _options = builder.Options;
        }

        public DbContext NewContext() => (DbContext)Activator.CreateInstance(_contextType, _options)!;

        public async Task<DbContext> NewCreatedContextAsync() {
            var context = NewContext();
            if (!_created) {
                await context.Database.EnsureCreatedAsync();
                _created = true;
            }
            return context;
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }

    private static async Task<Outcome> InMemoryCheckAsync(EfModel model, DbContext context) {
        var runtime = model.Assembly.GetTypes().FirstOrDefault(type => type.FullName == "Poly.Runtime.PolyRuntimeStorage")
            ?? AppDomain.CurrentDomain.GetAssemblies()
                .SelectMany(assembly => SafeTypes(assembly))
                .First(type => type.FullName == "Poly.Runtime.PolyRuntimeStorage");
        var support = model.Assembly.GetTypes().First(type => type.Name.EndsWith("HandlerSupport", StringComparison.Ordinal));
        var columns = (string[])support.GetField("UniqueColumns",
            BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var indexes = (string[])support.GetField("UniqueIndexes",
            BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var method = runtime.GetMethod("InMemoryUniqueFailureAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var task = (Task)method.Invoke(null, [context, columns, indexes, CancellationToken.None])!;
        await task;
        var failure = task.GetType().GetProperty("Result")!.GetValue(task);
        if (failure is null)
            return new Outcome(true, null, null, null);
        var type = failure.GetType();
        return new Outcome(false,
            type.GetProperty("Kind")!.GetValue(failure)?.ToString(),
            type.GetProperty("ElementPath")!.GetValue(failure) as string,
            type.GetProperty("Message")!.GetValue(failure) as string);
    }

    private static IEnumerable<Type> SafeTypes(Assembly assembly) {
        try {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex) {
            return ex.Types.Where(type => type is not null)!;
        }
    }

    private static async Task<string> SeedParentSqlite(EfModel model) {
        var parent = GeneratedEntity.Create(model, "Parent");
        model.Db.Add(parent);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        return (string)GeneratedEntity.Property(parent, "Id")!;
    }

    private static string? Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static int CountRows(EfModel model, DbContext db, string entityName) {
        var clr = model.Assembly.GetTypes().Single(type => type.Name == entityName);
        var method = typeof(DbContext).GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .Single(candidate => candidate.Name == "Set" && candidate.IsGenericMethodDefinition
                && candidate.GetGenericArguments().Length == 1 && candidate.GetParameters().Length == 0)
            .MakeGenericMethod(clr);
        var set = (System.Collections.IEnumerable)method.Invoke(db, null)!;
        var count = 0;
        foreach (var _ in set)
            count++;
        return count;
    }

    private static (ModuleInstanceExecutor Executor, ModuleInstance Parent) SimulatorParent() {
        var (_, _, executor) = EvolvedDomain.Executable(
            Fixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal));
        var created = executor.Create("Parent", new Dictionary<string, object?>());
        if (!created.Succeeded)
            throw new InvalidOperationException(created.Error);
        return (executor, created.Instance!);
    }

    private static Outcome SimulateCreate(ModuleInstanceExecutor executor, string entity,
        IReadOnlyDictionary<string, object?> values) =>
        Outcome.Of(executor.Create(entity, values));

    private static Outcome SimulateInvoke(ModuleInstanceExecutor executor, ModuleInstance instance, string action,
        IReadOnlyDictionary<string, object?> values) =>
        Outcome.Of(executor.Invoke(instance, action, values));

    [Test]
    public async Task DuplicateRootCreate_AgreesAcrossSqliteInMemoryCheckAndSimulator() {
        using var model = EfModel.Create(Fixture, "UniqueParityRootCreate").EnsureSchema();
        Outcome sqliteFirst;
        Outcome sqliteSecond;
        using (var first = model.NewContext())
            sqliteFirst = OfResult(await InvokeHandler(model, first, "TagActions", "CreateAsync", "A"));
        using (var second = model.NewContext())
            sqliteSecond = OfResult(await InvokeHandler(model, second, "TagActions", "CreateAsync", "A"));

        await using var database = new SharedSqlite(model);
        Outcome memoryFirst;
        Outcome memorySecond;
        using (var first = await database.NewCreatedContextAsync()) {
            first.Add(GeneratedEntity.Create(model, "Tag", ("code", "A")));
            memoryFirst = await InMemoryCheckAsync(model, first);
            await first.SaveChangesAsync();
        }
        using (var second = database.NewContext()) {
            second.Add(GeneratedEntity.Create(model, "Tag", ("code", "A")));
            memorySecond = await InMemoryCheckAsync(model, second);
        }

        var (executor, _) = SimulatorParent();
        var simulateFirst = SimulateCreate(executor, "Tag", new Dictionary<string, object?> { ["code"] = "A" });
        var simulateSecond = SimulateCreate(executor, "Tag", new Dictionary<string, object?> { ["code"] = "A" });

        await Assert.That(sqliteFirst.Success).IsTrue();
        await Assert.That(memoryFirst.Success).IsTrue();
        await Assert.That(simulateFirst.Success).IsTrue();
        await Assert.That(sqliteSecond).IsEqualTo(memorySecond);
        await Assert.That(simulateSecond).IsEqualTo(sqliteSecond);
        await Assert.That(sqliteSecond.Success).IsFalse();
        await Assert.That(sqliteSecond.Kind).IsEqualTo("Unique");
        await Assert.That(sqliteSecond.Path).IsEqualTo("Tag.code");
        await Assert.That(sqliteSecond.Message).IsEqualTo(
            "Unique constraint violated: 'code' value is already used on another 'Tag'.");
    }

    [Test]
    public async Task DuplicateChildCreate_AgreesAcrossSqliteInMemoryCheckAndSimulator_AndHasNoModuleCreateProbe() {
        var module = PrintedModule.Source(Fixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal));
        await Assert.That(module).DoesNotContain("ExistsWithCode");
        await Assert.That(module).DoesNotContain("db.Exists(");

        using var model = EfModel.Create(Fixture, "UniqueParityChildCreate").EnsureSchema();
        var sqliteParent = await SeedParentSqlite(model);
        Outcome sqliteFirst;
        Outcome sqliteSecond;
        using (var first = model.NewContext())
            sqliteFirst = OfResult(await InvokeHandler(model, first, "ParentActions", "AddAsync", sqliteParent, "dup"));
        using (var second = model.NewContext())
            sqliteSecond = OfResult(await InvokeHandler(model, second, "ParentActions", "AddAsync", sqliteParent, "dup"));

        await using var database = new SharedSqlite(model);
        Outcome memoryFirst;
        Outcome memorySecond;
        using (var first = await database.NewCreatedContextAsync()) {
            var memoryParent = GeneratedEntity.Create(model, "Parent");
            first.Add(memoryParent);
            await first.SaveChangesAsync();
            first.Add(GeneratedEntity.Create(model, "Child", ("code", "dup"), ("parent", memoryParent)));
            memoryFirst = await InMemoryCheckAsync(model, first);
            await first.SaveChangesAsync();
        }
        using (var second = database.NewContext()) {
            var memoryParent = GeneratedEntity.LoadSingle(model, second, "Parent");
            second.Add(GeneratedEntity.Create(model, "Child", ("code", "dup"), ("parent", memoryParent)));
            memorySecond = await InMemoryCheckAsync(model, second);
        }

        var (executor, parent) = SimulatorParent();
        var simulateFirst = SimulateInvoke(executor, parent, "Add",
            new Dictionary<string, object?> { ["code"] = "dup" });
        var simulateSecond = SimulateInvoke(executor, parent, "Add",
            new Dictionary<string, object?> { ["code"] = "dup" });

        await Assert.That(sqliteFirst.Success).IsTrue();
        await Assert.That(memoryFirst.Success).IsTrue();
        await Assert.That(simulateFirst.Success).IsTrue();
        await Assert.That(sqliteSecond).IsEqualTo(memorySecond);
        await Assert.That(simulateSecond).IsEqualTo(sqliteSecond);
        await Assert.That(sqliteSecond.Success).IsFalse();
        await Assert.That(sqliteSecond.Kind).IsEqualTo("Unique");
        await Assert.That(sqliteSecond.Path).IsEqualTo("Child.code");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Children")).IsEqualTo("1");
        await Assert.That(executor.LinkedTargets("children", parent).Count).IsEqualTo(1);
    }

    [Test]
    public async Task DuplicatePlusLaterGuardFailure_ReturnsLaterGuardFailureFirst() {
        using var model = EfModel.Create(Fixture, "UniqueParityPrecedence").EnsureSchema();
        var parentId = await SeedParentSqlite(model);
        using (var seed = model.NewContext())
            await Assert.That(OfResult(await InvokeHandler(model, seed, "ParentActions", "AddAsync",
                parentId, "dup")).Success).IsTrue();
        Outcome sqlite;
        using (var context = model.NewContext())
            sqlite = OfResult(await InvokeHandler(model, context, "ParentActions", "AddThenFailAsync",
                parentId, "dup", "x"));

        var (executor, parent) = SimulatorParent();
        await Assert.That(SimulateInvoke(executor, parent, "Add",
            new Dictionary<string, object?> { ["code"] = "dup" }).Success).IsTrue();
        var simulate = SimulateInvoke(executor, parent, "AddThenFail",
            new Dictionary<string, object?> { ["code"] = "dup", ["nextTag"] = "x" });

        await Assert.That(simulate).IsEqualTo(sqlite);
        await Assert.That(sqlite.Success).IsFalse();
        await Assert.That(sqlite.Kind).IsEqualTo("Length");
        await Assert.That(sqlite.Path).IsEqualTo("Parent.tag");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Children")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT tag FROM Parents")).IsEqualTo("ok");
        await Assert.That(parent.Bag["tag"]).IsEqualTo("ok");
    }

    [Test]
    public async Task DuplicatesWithinOneUnitOfWork_FailUniqueAcrossSqliteInMemoryCheckAndSimulator() {
        using var model = EfModel.Create(Fixture, "UniqueParitySameUnit").EnsureSchema();
        var sqliteParent = await SeedParentSqlite(model);
        Outcome sqlite;
        using (var context = model.NewContext())
            sqlite = OfResult(await InvokeHandler(model, context, "ParentActions", "AddTwoAsync",
                sqliteParent, "same"));

        await using var database = new SharedSqlite(model);
        Outcome memory;
        using (var context = await database.NewCreatedContextAsync()) {
            var unitParent = GeneratedEntity.Create(model, "Parent");
            context.Add(unitParent);
            await context.SaveChangesAsync();
            context.Add(GeneratedEntity.Create(model, "Child", ("code", "same"), ("parent", unitParent)));
            context.Add(GeneratedEntity.Create(model, "Child", ("code", "same"), ("parent", unitParent)));
            memory = await InMemoryCheckAsync(model, context);
        }

        var (executor, parent) = SimulatorParent();
        var simulate = SimulateInvoke(executor, parent, "AddTwo",
            new Dictionary<string, object?> { ["code"] = "same" });

        await Assert.That(memory).IsEqualTo(sqlite);
        await Assert.That(simulate).IsEqualTo(sqlite);
        await Assert.That(sqlite.Success).IsFalse();
        await Assert.That(sqlite.Kind).IsEqualTo("Unique");
        await Assert.That(sqlite.Path).IsEqualTo("Child.code");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Children")).IsEqualTo("0");
        await Assert.That(executor.LinkedTargets("children", parent).Count).IsEqualTo(0);
    }

    [Test]
    public async Task UniquenessFailure_RollsBackTheTransactionGroupAcrossSqliteAndSimulator() {
        using var model = EfModel.Create(Fixture, "UniqueParityRollback").EnsureSchema();
        var sqliteParent = await SeedParentSqlite(model);
        using (var seed = model.NewContext())
            await Assert.That(OfResult(await InvokeHandler(model, seed, "ParentActions", "AddAsync",
                sqliteParent, "dup")).Success).IsTrue();
        Outcome sqlite;
        using (var context = model.NewContext())
            sqlite = OfResult(await InvokeHandler(model, context, "ParentActions", "MutateThenDuplicateAsync",
                sqliteParent, "dup", "zz"));

        var (executor, parent) = SimulatorParent();
        await Assert.That(SimulateInvoke(executor, parent, "Add",
            new Dictionary<string, object?> { ["code"] = "dup" }).Success).IsTrue();
        var simulate = SimulateInvoke(executor, parent, "MutateThenDuplicate",
            new Dictionary<string, object?> { ["code"] = "dup", ["nextTag"] = "zz" });

        await Assert.That(simulate).IsEqualTo(sqlite);
        await Assert.That(sqlite.Success).IsFalse();
        await Assert.That(sqlite.Kind).IsEqualTo("Unique");
        await Assert.That(Scalar(model, "SELECT tag FROM Parents")).IsEqualTo("ok");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Children")).IsEqualTo("1");
        await Assert.That(parent.Bag["tag"]).IsEqualTo("ok");
        await Assert.That(executor.LinkedTargets("children", parent).Count).IsEqualTo(1);
    }

    [Test]
    public async Task InMemoryCheck_SkipsDeletedRowWhenReinsertingSameUniqueValue() {
        using var model = EfModel.Create(Fixture, "UniqueParityDeleteReinsert").EnsureSchema();
        await using var database = new SharedSqlite(model);
        using var context = await database.NewCreatedContextAsync();
        var existing = GeneratedEntity.Create(model, "Tag", ("code", "reuse"));
        context.Add(existing);
        await context.SaveChangesAsync();

        context.Remove(existing);
        var replacement = GeneratedEntity.Create(model, "Tag", ("code", "reuse"));
        context.Add(replacement);
        var check = await InMemoryCheckAsync(model, context);
        await Assert.That(check.Success).IsTrue();
        await context.SaveChangesAsync();
        await Assert.That(CountRows(model, context, "Tag")).IsEqualTo(1);
    }

    [Test]
    public async Task Simulator_CreateInChildDuplicateUnderNonTargetParent_IsUnique() {
        const string fixture = """
            domain UniqueRelay
            uses sqlite

            Child: public entity key(Id) {
              Id: Text unique prefixed("ch_")
              code: Text unique length(1, 32)
              parent: Parent
            }

            Parent: public entity key(Id) {
              Id: Text unique prefixed("par_")
              children: many Child
              Add: public action (code: Text) {
                create in children { code: code }
              }
            }

            Relay: public entity key(Id) {
              Id: Text unique prefixed("rel_")
              target: Parent
              RelayAdd: public action (code: Text) {
                invoke target.Add(code: code)
              }
            }
            """;
        var (_, _, executor) = EvolvedDomain.Executable(
            fixture.Replace("uses sqlite", "uses persistence", StringComparison.Ordinal));
        var parent = executor.Create("Parent", new Dictionary<string, object?>());
        await Assert.That(parent.Succeeded).IsTrue();
        var relay = executor.Create("Relay", new Dictionary<string, object?> { ["target"] = parent.Instance!.Id });
        await Assert.That(relay.Succeeded).IsTrue();
        var first = executor.Invoke(parent.Instance, "Add", new Dictionary<string, object?> { ["code"] = "dup" });
        await Assert.That(first.Succeeded).IsTrue();

        var second = executor.Invoke(relay.Instance!, "RelayAdd", new Dictionary<string, object?> { ["code"] = "dup" });
        var outcome = Outcome.Of(second);
        await Assert.That(outcome.Success).IsFalse();
        await Assert.That(outcome.Kind).IsEqualTo("Unique");
        await Assert.That(outcome.Path).IsEqualTo("Child.code");
    }
}
