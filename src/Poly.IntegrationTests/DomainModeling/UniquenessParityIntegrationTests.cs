using System.Reflection;

using Microsoft.EntityFrameworkCore;

using Poly.DomainModeling.Runtime;
using Poly.Tests.TestHelpers;

namespace Poly.IntegrationTests.DomainModeling;

/// <summary>
/// Save-time uniqueness parity: the SQLite unique index, the InMemory commit check and the
/// simulator's unit-of-work check agree on duplicate creates, duplicates in one operation,
/// failure precedence, and transaction rollback. Create emits no uniqueness probe on the module.
/// </summary>
public sealed class UniquenessParityIntegrationTests {
    private const string Fixture = """
        domain UniqueParity
        uses sqlite

        Tag: entity key(Id) {
          Id: Text unique prefixed("tag_")
          code: Text unique length(1, 32)
        }

        Child: entity key(Id) {
          Id: Text unique prefixed("ch_")
          code: Text unique length(1, 32)
          parent: Parent
        }

        Parent: entity key(Id) {
          Id: Text unique prefixed("par_")
          tag: Text length(2, 2) default("ok")
          children: many Child

          Add: action (code: Text) -> Child {
            create in children { code: code }
          }

          AddTwo: action (code: Text) {
            create in children { code: code }
            create in children { code: code }
          }

          AddThenFail: action (code: Text, nextTag: Text) {
            create in children { code: code }
            assign tag to nextTag
          }

          MutateThenDuplicate: action (code: Text, nextTag: Text) {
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
        var type = model.Assembly.GetTypes().Single(t => t.Name == name);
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

    private static DbContext NewInMemoryContext(EfModel model, string databaseName) {
        var contextType = model.Db.GetType();
        var builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(contextType);
        var builder = (DbContextOptionsBuilder)Activator.CreateInstance(builderType)!;
        builder.UseInMemoryDatabase(databaseName);
        return (DbContext)Activator.CreateInstance(contextType, builder.Options)!;
    }

    private static async Task<string> SeedParentSqlite(EfModel model) {
        var parent = GeneratedEntity.Create(model, "Parent");
        model.Db.Add(parent);
        await model.Db.SaveChangesAsync();
        model.Db.ChangeTracker.Clear();
        return (string)GeneratedEntity.Property(parent, "Id")!;
    }

    private static async Task<string> SeedParentInMemory(EfModel model, string databaseName) {
        var parent = GeneratedEntity.Create(model, "Parent");
        await using var db = NewInMemoryContext(model, databaseName);
        db.Add(parent);
        await db.SaveChangesAsync();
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
    public async Task DuplicateRootCreate_AgreesAcrossSqliteInMemoryAndSimulator() {
        using var model = EfModel.Create(Fixture, "UniqueParityRootCreate").EnsureSchema();
        Outcome sqliteFirst;
        Outcome sqliteSecond;
        using (var first = model.NewContext())
            sqliteFirst = OfResult(await InvokeHandler(model, first, "TagActions", "CreateAsync", "A"));
        using (var second = model.NewContext())
            sqliteSecond = OfResult(await InvokeHandler(model, second, "TagActions", "CreateAsync", "A"));

        var databaseName = "unique-parity-root-" + Guid.NewGuid().ToString("N");
        Outcome memoryFirst;
        Outcome memorySecond;
        using (var first = NewInMemoryContext(model, databaseName))
            memoryFirst = OfResult(await InvokeHandler(model, first, "TagActions", "CreateAsync", "A"));
        using (var second = NewInMemoryContext(model, databaseName))
            memorySecond = OfResult(await InvokeHandler(model, second, "TagActions", "CreateAsync", "A"));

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
    public async Task DuplicateChildCreate_AgreesAcrossHostsAndHasNoModuleCreateProbe() {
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

        var databaseName = "unique-parity-child-" + Guid.NewGuid().ToString("N");
        var memoryParent = await SeedParentInMemory(model, databaseName);
        Outcome memoryFirst;
        Outcome memorySecond;
        using (var first = NewInMemoryContext(model, databaseName))
            memoryFirst = OfResult(await InvokeHandler(model, first, "ParentActions", "AddAsync", memoryParent, "dup"));
        using (var second = NewInMemoryContext(model, databaseName))
            memorySecond = OfResult(await InvokeHandler(model, second, "ParentActions", "AddAsync", memoryParent, "dup"));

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
        using var memoryVerify = NewInMemoryContext(model, databaseName);
        await Assert.That(CountRows(model, memoryVerify, "Child")).IsEqualTo(1);
        await Assert.That(executor.LinkedTargets("children", parent).Count).IsEqualTo(1);
    }

    [Test]
    public async Task DuplicatePlusLaterGuardFailure_ReturnsLaterGuardFailureFirst() {
        using var model = EfModel.Create(Fixture, "UniqueParityPrecedence").EnsureSchema();
        var sqliteParent = await SeedParentSqlite(model);
        using (var seed = model.NewContext())
            await Assert.That(OfResult(await InvokeHandler(model, seed, "ParentActions", "AddAsync",
                sqliteParent, "dup")).Success).IsTrue();
        Outcome sqlite;
        using (var context = model.NewContext())
            sqlite = OfResult(await InvokeHandler(model, context, "ParentActions", "AddThenFailAsync",
                sqliteParent, "dup", "x"));

        var databaseName = "unique-parity-precedence-" + Guid.NewGuid().ToString("N");
        var memoryParent = await SeedParentInMemory(model, databaseName);
        using (var seed = NewInMemoryContext(model, databaseName))
            await Assert.That(OfResult(await InvokeHandler(model, seed, "ParentActions", "AddAsync",
                memoryParent, "dup")).Success).IsTrue();
        Outcome memory;
        using (var context = NewInMemoryContext(model, databaseName))
            memory = OfResult(await InvokeHandler(model, context, "ParentActions", "AddThenFailAsync",
                memoryParent, "dup", "x"));

        var (executor, parent) = SimulatorParent();
        await Assert.That(SimulateInvoke(executor, parent, "Add",
            new Dictionary<string, object?> { ["code"] = "dup" }).Success).IsTrue();
        var simulate = SimulateInvoke(executor, parent, "AddThenFail",
            new Dictionary<string, object?> { ["code"] = "dup", ["nextTag"] = "x" });

        await Assert.That(memory).IsEqualTo(sqlite);
        await Assert.That(simulate).IsEqualTo(sqlite);
        await Assert.That(sqlite.Success).IsFalse();
        await Assert.That(sqlite.Kind).IsEqualTo("Length");
        await Assert.That(sqlite.Path).IsEqualTo("Parent.tag");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Children")).IsEqualTo("1");
        await Assert.That(Scalar(model, "SELECT tag FROM Parents")).IsEqualTo("ok");
        using var memoryVerify = NewInMemoryContext(model, databaseName);
        await Assert.That(CountRows(model, memoryVerify, "Child")).IsEqualTo(1);
        var reloaded = GeneratedEntity.LoadSingle(model, memoryVerify, "Parent");
        await Assert.That(GeneratedEntity.Property(reloaded, "tag")).IsEqualTo("ok");
        await Assert.That(executor.LinkedTargets("children", parent).Count).IsEqualTo(1);
        await Assert.That(parent.Bag["tag"]).IsEqualTo("ok");
    }

    [Test]
    public async Task DuplicatesWithinOneUnitOfWork_FailUniqueAcrossHosts() {
        using var model = EfModel.Create(Fixture, "UniqueParitySameUnit").EnsureSchema();
        var sqliteParent = await SeedParentSqlite(model);
        Outcome sqlite;
        using (var context = model.NewContext())
            sqlite = OfResult(await InvokeHandler(model, context, "ParentActions", "AddTwoAsync",
                sqliteParent, "same"));

        var databaseName = "unique-parity-unit-" + Guid.NewGuid().ToString("N");
        var memoryParent = await SeedParentInMemory(model, databaseName);
        Outcome memory;
        using (var context = NewInMemoryContext(model, databaseName))
            memory = OfResult(await InvokeHandler(model, context, "ParentActions", "AddTwoAsync",
                memoryParent, "same"));

        var (executor, parent) = SimulatorParent();
        var simulate = SimulateInvoke(executor, parent, "AddTwo",
            new Dictionary<string, object?> { ["code"] = "same" });

        await Assert.That(memory).IsEqualTo(sqlite);
        await Assert.That(simulate).IsEqualTo(sqlite);
        await Assert.That(sqlite.Success).IsFalse();
        await Assert.That(sqlite.Kind).IsEqualTo("Unique");
        await Assert.That(sqlite.Path).IsEqualTo("Child.code");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Children")).IsEqualTo("0");
        using var memoryVerify = NewInMemoryContext(model, databaseName);
        await Assert.That(CountRows(model, memoryVerify, "Child")).IsEqualTo(0);
        await Assert.That(executor.LinkedTargets("children", parent).Count).IsEqualTo(0);
    }

    [Test]
    public async Task UniquenessFailure_RollsBackTheTransactionGroupAcrossHosts() {
        using var model = EfModel.Create(Fixture, "UniqueParityRollback").EnsureSchema();
        var sqliteParent = await SeedParentSqlite(model);
        using (var seed = model.NewContext())
            await Assert.That(OfResult(await InvokeHandler(model, seed, "ParentActions", "AddAsync",
                sqliteParent, "dup")).Success).IsTrue();
        Outcome sqlite;
        using (var context = model.NewContext())
            sqlite = OfResult(await InvokeHandler(model, context, "ParentActions", "MutateThenDuplicateAsync",
                sqliteParent, "dup", "zz"));

        var databaseName = "unique-parity-rollback-" + Guid.NewGuid().ToString("N");
        var memoryParent = await SeedParentInMemory(model, databaseName);
        using (var seed = NewInMemoryContext(model, databaseName))
            await Assert.That(OfResult(await InvokeHandler(model, seed, "ParentActions", "AddAsync",
                memoryParent, "dup")).Success).IsTrue();
        Outcome memory;
        using (var context = NewInMemoryContext(model, databaseName))
            memory = OfResult(await InvokeHandler(model, context, "ParentActions", "MutateThenDuplicateAsync",
                memoryParent, "dup", "zz"));

        var (executor, parent) = SimulatorParent();
        await Assert.That(SimulateInvoke(executor, parent, "Add",
            new Dictionary<string, object?> { ["code"] = "dup" }).Success).IsTrue();
        var simulate = SimulateInvoke(executor, parent, "MutateThenDuplicate",
            new Dictionary<string, object?> { ["code"] = "dup", ["nextTag"] = "zz" });

        await Assert.That(memory).IsEqualTo(sqlite);
        await Assert.That(simulate).IsEqualTo(sqlite);
        await Assert.That(sqlite.Success).IsFalse();
        await Assert.That(sqlite.Kind).IsEqualTo("Unique");
        await Assert.That(Scalar(model, "SELECT tag FROM Parents")).IsEqualTo("ok");
        await Assert.That(Scalar(model, "SELECT COUNT(*) FROM Children")).IsEqualTo("1");
        using var memoryVerify = NewInMemoryContext(model, databaseName);
        var reloaded = GeneratedEntity.LoadSingle(model, memoryVerify, "Parent");
        await Assert.That(GeneratedEntity.Property(reloaded, "tag")).IsEqualTo("ok");
        await Assert.That(CountRows(model, memoryVerify, "Child")).IsEqualTo(1);
        await Assert.That(parent.Bag["tag"]).IsEqualTo("ok");
        await Assert.That(executor.LinkedTargets("children", parent).Count).IsEqualTo(1);
    }
}
