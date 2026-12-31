using System.Reflection;

using Microsoft.EntityFrameworkCore;

using Poly.Compilation;
using Poly.Extensions.Product;
using Poly.Tests.TestHelpers;

namespace Poly.Tests.Compilation;

/// <summary>
/// #1624: generated subscribers load only one-way watchers whose subscription needs restoration,
/// only the navigations those subscription effects read, with cancellation threaded through every
/// query, and inside the shared commit-group transaction when the action dispatches a subscription.
/// </summary>
public sealed class SubscriberLoaderCodegenTests {
    private const string AuthoringInverse = """
        domain AuthoringInverse
        uses sqlite

        Document: internal entity {
          revision: Number default(1)
          lastNote: Text optional
          proposals: many Proposal
          Propose: internal action (note: Text) -> Proposal {
            create in proposals { Note: note }
          }
          when proposals Accepted as p {
            assign revision to revision + 1
            assign lastNote to p Note
          }
        }

        Proposal: internal entity {
          Note: Text optional
          document: Document
          Open: stage {
            Accept: internal action { transition to Accepted }
          }
          Accepted: stage { }
        }
        """;

    private const string WatchBounded = """
        domain WatchBounded
        uses sqlite

        Owner: internal entity {
          Code: Text
          Closed: Number default(0)
          tickets: many Ticket
          notes: many Note
          profile: Profile optional
          Open: internal action (code: Text) -> Ticket { create in tickets { Code: code } }
          when tickets Done { assign Closed to Closed + count notes }
        }

        Ticket: internal entity {
          Code: Text
          note: Note optional
          Live: stage {
            Close: internal action { transition to Done }
          }
          Done: stage { }
        }

        Note: internal entity { Text: Text }
        Profile: internal entity { Bio: Text }
        """;

    private const string CascadeToOneWay = """
        domain CascadeToWatch
        uses sqlite

        A: internal entity {
          b: B
          Open: stage { }
          when b Closed { transition to Mid }
          Mid: stage { }
        }

        B: internal entity {
          Label: Text
          items: many A via b
          Open: stage {
            Go: internal action { transition to Closed }
          }
          Closed: stage { }
        }

        D: internal entity {
          Count: Number default(0)
          items: many A
          when items Mid { assign Count to Count + 1 }
        }
        """;

    private const string WatchReads = """
        domain WatchReads
        uses sqlite

        Owner: internal entity {
          Code: Text
          Closed: Number default(0)
          tickets: many Ticket
          notes: many Note
          AddNote: internal action (text: Text) { create in notes { Text: text } }
          Open: internal action (code: Text) -> Ticket { create in tickets { Code: code } }
          when tickets Done { assign Closed to Closed + count notes }
        }

        Ticket: internal entity {
          Code: Text
          Live: stage {
            Close: internal action { transition to Done }
          }
          Done: stage { }
        }

        Note: internal entity { Text: Text }
        """;

    private const string WatchCreatedTarget = """
        domain WatchCreate
        uses sqlite

        Owner: internal entity {
          Code: Text
          Closed: Number default(0)
          tickets: many Ticket
          notes: many Note
          AddNote: internal action (text: Text) { create in notes { Text: text } }
          Open: internal action (code: Text) -> Ticket { create in tickets { Code: code } }
          when tickets Done { assign Closed to Closed + count notes }
        }

        Ticket: internal entity {
          Code: Text
          Done: stage { }
        }

        Note: internal entity { Text: Text }
        """;

    private static string FileSource(string dsl, string fileName) {
        var result = new HostCompilation(ProductCatalog.Create, ProductCatalog.ImplicitIds)
            .AddHostId("http")
            .Compile(dsl, CompileMode.All, DbmsPack.Sqlite);
        if (!result.Success)
            throw new InvalidOperationException(result.Errors is null ? "compile failed" : string.Join("; ", result.Errors));
        return result.Files!.Single(file => file.FileName == fileName).Source;
    }

    private static string MethodSource(string source, string signature, string nextSignature) {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"Could not locate {signature}.");
        var end = source.IndexOf(nextSignature, start, StringComparison.Ordinal);
        return source[start..(end < 0 ? source.Length : end)];
    }

    private static object NewHandler(EfModel model, object db, string name) {
        var type = model.Assembly.GetTypes().Single(candidate => candidate.Name == name);
        return Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [db], null)!;
    }

    private static async Task<object> InvokeHandler(object handler, string methodName, params object?[] args) {
        var method = handler.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            ?? throw new InvalidOperationException($"No handler method {methodName}.");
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
                throw new InvalidOperationException($"Missing argument {parameters[i].Name} for {methodName}.");
        }
        var task = (Task)method.Invoke(handler, call)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static bool Succeeded(object? result) =>
        result is not null && (bool)result.GetType().GetProperty("IsSuccess")!.GetValue(result)!;

    private static string Scalar(EfModel model, string sql) {
        using var command = model.Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
    }

    [Test]
    public async Task InverseSubscriptionAction_EmitsNoSubscriberLoaderCallOrType() {
        var handlers = FileSource(AuthoringInverse, "AuthoringInverseHandlers.cs");
        var accept = MethodSource(handlers, "AcceptAsync(", "\n    }\n");
        await Assert.That(accept).DoesNotContain("SubscriberLoader");
        await Assert.That(accept).DoesNotContain("LoadAsync");
        await Assert.That(handlers).DoesNotContain("SubscriberLoader");
        await Assert.That(handlers).DoesNotContain("LoadAsync");
    }

    [Test]
    public async Task OneWayLoader_LoadsOnlySubscriptionReads_AndThreadsCancellation() {
        var handlers = FileSource(WatchBounded, "WatchBoundedHandlers.cs");
        var close = MethodSource(handlers, "CloseAsync(", "\n    }\n");
        var loader = MethodSource(handlers, "internal static class WatchBoundedSubscriberLoader", "\n}");
        await Assert.That(close).Contains("WatchBoundedSubscriberLoader.LoadAsync(_db, \"Owner.Tickets\", \"\", ct)");
        await Assert.That(loader).Contains("LoadAsync(WatchBoundedDbContext db, string moved, string cascaded, CancellationToken ct)");
        await Assert.That(loader).Contains(".Include(x => x.Tickets)");
        await Assert.That(loader).Contains(".Include(x => x.Notes)");
        await Assert.That(loader).DoesNotContain("x.Profile");
        await Assert.That(loader).DoesNotContain(".ThenInclude");
        await Assert.That(loader).Contains(".ToListAsync(ct)");
        await Assert.That(loader).Contains(".LoadAsync(ct)");
        await Assert.That(loader).DoesNotContain("watching.Contains");
        await Assert.That(loader).DoesNotContain(").Where(key =>");
    }

    [Test]
    public async Task InverseSubscriptionCascadeToCountedOneWayWatcher_StillLoadsCascadedToken() {
        var handlers = FileSource(CascadeToOneWay, "CascadeToWatchHandlers.cs");
        var go = MethodSource(handlers, "GoAsync(", "\n    }\n");
        await Assert.That(go).Contains("CascadeToWatchSubscriberLoader.LoadAsync(_db, \"\", \"D.Items\", ct)");
    }

    [Test]
    public async Task OneWaySubscriptionHandler_RestoresWatcherWithEffectReadNavigations() {
        using var model = EfModel.Create(WatchReads, "WatchReads").EnsureSchema();
        var owner = GeneratedEntity.Create(model, "Owner", ("Code", "o1"));
        model.Db.Add(owner);
        model.Db.SaveChanges();
        var ownerId = Convert.ToInt32(model.Db.Entry(owner).Property("Id").CurrentValue,
            System.Globalization.CultureInfo.InvariantCulture);
        model.Db.ChangeTracker.Clear();

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "OwnerActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddNoteAsync", ownerId, "first"))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddNoteAsync", ownerId, "second"))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(actions, "OpenAsync", ownerId, "t1"))).IsTrue();
        }
        var ticketId = Convert.ToInt32(Scalar(model, "SELECT Id FROM Tickets"), System.Globalization.CultureInfo.InvariantCulture);

        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "TicketActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "CloseAsync", ticketId))).IsTrue();
        }

        await Assert.That(Scalar(model, "SELECT Closed FROM Owners")).IsEqualTo("2");
    }

    [Test]
    public async Task CreatedTargetInWatchedStage_RestoresTrackedWatcherWithoutEnumerationFault() {
        using var model = EfModel.Create(WatchCreatedTarget, "WatchCreate").EnsureSchema();
        var owner = GeneratedEntity.Create(model, "Owner", ("Code", "o1"));
        model.Db.Add(owner);
        model.Db.SaveChanges();
        var ownerId = Convert.ToInt32(model.Db.Entry(owner).Property("Id").CurrentValue,
            System.Globalization.CultureInfo.InvariantCulture);
        model.Db.ChangeTracker.Clear();
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "OwnerActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddNoteAsync", ownerId, "first"))).IsTrue();
            await Assert.That(Succeeded(await InvokeHandler(actions, "AddNoteAsync", ownerId, "second"))).IsTrue();
        }
        using (var context = model.NewContext()) {
            var actions = NewHandler(model, context, "OwnerActions");
            await Assert.That(Succeeded(await InvokeHandler(actions, "OpenAsync", ownerId, "t1"))).IsTrue();
        }
        await Assert.That(Scalar(model, "SELECT Closed FROM Owners")).IsEqualTo("2");
    }
}
