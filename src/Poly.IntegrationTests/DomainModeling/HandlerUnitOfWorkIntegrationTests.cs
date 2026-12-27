using System.Collections;
using System.Reflection;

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

        Doc: entity key(Id) {
          Id: Text unique prefixed("doc_")
          Title: Text default("v1")
          Rev: Number default(0)
          Gate: policy { Rev < 1 }
          Apply: action (text: Text) require Gate {
            assign Title to text
            assign Rev to Rev + 1
          }
        }
        Half: entity key(Id) {
          Id: Text unique prefixed("half_")
          Title: Text default("original")
          Count: Number range(0, 1) default(0)
          MutateThenFail: action (text: Text, next: Number) {
            assign Title to text
            assign Count to next
          }
        }
        """;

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
            var tracked = context.ChangeTracker.Entries().Single(entry => entry.Entity.GetType().Name == "Half");
            // #1627: the failed action restores its in-memory mutation, and the scoped context persists nothing.
            await Assert.That(Text(tracked.Entity, "Title")).IsEqualTo("original");
            await Assert.That(tracked.State.ToString()).IsEqualTo("Unchanged");
        }

        using var verify = model.NewContext();
        var persisted = GeneratedEntity.Find(model, verify, "Half", 1);
        await Assert.That(Text(persisted, "Title")).IsEqualTo("original");
        await Assert.That(Convert.ToInt64(GeneratedEntity.Property(persisted, "Count"))).IsEqualTo(0L);
    }

}
